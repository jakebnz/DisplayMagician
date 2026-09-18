using DisplayMagician.GameLibraries;
using DisplayMagicianShared;
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DisplayMagician
{
    /// <summary>
    /// Reactive counterpart to the active Big Picture Game Shortcut path.
    ///
    /// When armed, this watches for Steam Big Picture opening and closing that DisplayMagician did
    /// *not* launch itself (opened via the controller Guide button, or the Big Picture button in the
    /// Steam client) and applies a chosen Display Profile (and optionally an audio device) while Big
    /// Picture is up, reverting when it closes. The user never touches DisplayMagician.
    ///
    /// It is deliberately minimal and Big-Picture-specific. The only generalisation seam is the
    /// <c>isTargetActive</c> / <c>isProtectedAppRunning</c> delegates supplied to the constructor, so a
    /// future generic "triggers" framework (issue #289 etc.) could reuse the state machine without a
    /// rewrite - but no generic configuration surface is added here.
    ///
    /// Detection is NOT reimplemented: it delegates to <see cref="SteamBigPicture.IsBigPictureRunning"/>.
    /// Apply/revert reuse the same primitives the Game Shortcut path uses
    /// (<see cref="ProfileRepository.ApplyProfile"/> and the audio helpers on <see cref="ShortcutRepository"/>).
    /// </summary>
    public class BigPictureWatcher : IDisposable
    {
        private enum WatcherState
        {
            Idle,               // Big Picture not up (as far as we're concerned); nothing applied by us
            PendingActivate,    // Big Picture detected; waiting out the activate grace period
            Active,             // We applied our profile/audio; Big Picture is up
            PendingRevert,      // Big Picture gone; waiting out the revert grace period before reverting
            Yielded             // Big Picture is up but another DisplayMagician task owns display state
                                // (e.g. a Big Picture Game Shortcut). We stand down and do not revert.
        }

        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        // ---- Win32 SetWinEventHook interop ------------------------------------------------------
        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint EVENT_OBJECT_CREATE = 0x8000;
        private const uint EVENT_OBJECT_HIDE = 0x8003; // range 0x8000-0x8003 covers create/destroy/show/hide
        private const int OBJID_WINDOW = 0;
        private const int CHILDID_SELF = 0;

        // Keep a reference so the delegate isn't garbage-collected while the hook is installed.
        private readonly WinEventDelegate _winEventProc;
        private IntPtr _hookHandle = IntPtr.Zero;

        // ---- State ------------------------------------------------------------------------------
        // Everything below (except the background apply/revert task body) runs on the UI thread that
        // owns the message pump, so no locking is required: WinEvent OUTOFCONTEXT callbacks and
        // WinForms timer ticks are both delivered on that single thread.
        private readonly Control _syncControl;              // used to marshal completion back to the UI thread
        private readonly Func<bool> _isTargetActive;        // "is Big Picture up right now?"
        private readonly Func<bool> _isProtectedAppRunning; // "is a game running we must not revert underneath?"

        private WatcherState _state = WatcherState.Idle;
        private bool _operationInProgress = false;          // an apply or revert task is running
        private DateTime _suppressEventsUntil = DateTime.MinValue; // ignore events after our own change settles
        private DateTime _lastWindowEventUtc = DateTime.MinValue;  // when the last relevant window event arrived
        private static readonly uint _ownPid = (uint)Environment.ProcessId;
        private const int DebounceMs = 300;

        private readonly System.Windows.Forms.Timer _debounceTimer;
        private readonly System.Windows.Forms.Timer _graceTimer;

        // Captured when we activate, used when we revert.
        private ProfileItem _rollbackProfile = null;
        private string _rollbackAudioDeviceFullName = null;

        // Set when something outside the state machine (currently the shutdown guard) has demanded an
        // immediate revert. While this is set the normal "wait out the grace period / don't revert
        // while a game is running" rules are bypassed - see RequestImmediateRevert.
        private bool _immediateRevertRequested = false;
        private Action _immediateRevertCallback = null;

        /// <summary>Raised (on the UI thread) whenever the watcher's armed state or applied state changes,
        /// so the caller can refresh the tray menu / notify icon.</summary>
        public event Action StateChanged;

        public BigPictureWatcher(Control syncControl, Func<bool> isTargetActive = null, Func<bool> isProtectedAppRunning = null)
        {
            _syncControl = syncControl ?? throw new ArgumentNullException(nameof(syncControl));
            _isTargetActive = isTargetActive ?? SteamBigPicture.IsBigPictureRunning;
            _isProtectedAppRunning = isProtectedAppRunning ?? SteamBigPicture.IsSteamGameRunning;
            _winEventProc = WinEventProc;

            // A short debounce collapses window-event storms (create/destroy/show/hide fire in bursts,
            // especially during a topology change) into a single, coarse re-evaluation. This keeps the
            // (comparatively expensive) window enumeration off the hot path and avoids the CPU-time
            // complaints that polling has caused in this project's history.
            _debounceTimer = new System.Windows.Forms.Timer { Interval = DebounceMs };
            _debounceTimer.Tick += DebounceTimer_Tick;

            _graceTimer = new System.Windows.Forms.Timer();
            _graceTimer.Tick += GraceTimer_Tick;
        }

        /// <summary>True while the watcher is armed (hook installed).</summary>
        public bool IsArmed => _hookHandle != IntPtr.Zero;

        /// <summary>True while a profile applied by the watcher is currently in effect.</summary>
        public bool HasAppliedProfile => _state == WatcherState.Active || _state == WatcherState.PendingRevert;

        /// <summary>
        /// Reverts a watcher-applied profile right now, bypassing the revert grace period and the
        /// "never revert while a game is running" guard.
        ///
        /// This exists for the shutdown path (<see cref="ShutdownProfileGuard"/>): the machine is going
        /// down anyway, so waiting out a grace period is pointless, and any game still running is about
        /// to be closed by Windows regardless - whereas leaving the TV topology applied would persist
        /// across the reboot and bring the machine back up with the desk monitors disconnected.
        ///
        /// Must be called on the UI thread. Returns true if a revert is now in flight - the caller
        /// should keep holding the shutdown until <paramref name="onCompleted"/> fires - or false if
        /// there was nothing to revert (in which case the callback is never invoked).
        /// </summary>
        public bool RequestImmediateRevert(Action onCompleted)
        {
            if (!HasAppliedProfile)
                return false;

            _immediateRevertRequested = true;
            _immediateRevertCallback = onCompleted;

            // Stop the normal state machine so no new evaluation re-enters while we tear down.
            _debounceTimer.Stop();
            _graceTimer.Stop();

            if (_operationInProgress)
            {
                // An apply or revert is already running. Whichever it is, its completion handler will
                // pick up the pending request and chain into (or finish) the revert for us.
                logger.Info($"BigPictureWatcher/RequestImmediateRevert: An operation is already in progress; the revert will follow it.");
                return true;
            }

            _state = WatcherState.PendingRevert;
            BeginRevert();
            return true;
        }

        /// <summary>
        /// Arms or disarms the watcher globally (the tray toggle calls this). Persists the choice to
        /// the settings store. Disarming while a watcher-applied profile is in effect reverts it first
        /// so the toggle always leaves the system in a clean state.
        /// </summary>
        public void SetArmed(bool armed, bool persist = true)
        {
            if (armed == IsArmed)
            {
                if (persist) PersistEnabledSetting(armed);
                return;
            }

            if (armed)
                Arm();
            else
                Disarm();

            if (persist)
                PersistEnabledSetting(armed);

            RaiseStateChanged();
        }

        private static void PersistEnabledSetting(bool enabled)
        {
            try
            {
                if (Program.AppProgramSettings != null && Program.AppProgramSettings.ReactiveBigPictureEnabled != enabled)
                {
                    Program.AppProgramSettings.ReactiveBigPictureEnabled = enabled;
                    Program.AppProgramSettings.SaveSettings();
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"BigPictureWatcher/PersistEnabledSetting: Could not persist ReactiveBigPictureEnabled={enabled}.");
            }
        }

        private void Arm()
        {
            if (IsArmed)
                return;

            _hookHandle = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE, IntPtr.Zero, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT);
            if (_hookHandle == IntPtr.Zero)
            {
                logger.Error($"BigPictureWatcher/Arm: SetWinEventHook failed; the reactive Big Picture watcher could not be armed.");
                return;
            }

            logger.Info($"BigPictureWatcher/Arm: Reactive Big Picture watcher armed.");

            // Reconcile to a sane state on launch/arm. If Big Picture is already up we did NOT apply it,
            // so we mark ourselves Yielded and will simply return to Idle once it closes - we never
            // revert a topology we didn't create, which keeps boot/known-state behaviour safe.
            _state = _isTargetActive() ? WatcherState.Yielded : WatcherState.Idle;
            logger.Debug($"BigPictureWatcher/Arm: Reconciled initial state to {_state}.");
        }

        private void Disarm()
        {
            if (!IsArmed)
                return;

            // Stop reacting to events immediately.
            UnhookWinEvent(_hookHandle);
            _hookHandle = IntPtr.Zero;
            _debounceTimer.Stop();
            _graceTimer.Stop();

            logger.Info($"BigPictureWatcher/Disarm: Reactive Big Picture watcher disarmed.");

            // If we currently hold an applied profile, revert it so disarming leaves a clean state.
            if (HasAppliedProfile && !_operationInProgress)
            {
                logger.Info($"BigPictureWatcher/Disarm: A watcher-applied profile was in effect; reverting it now.");
                BeginRevert();
            }
            else
            {
                _state = WatcherState.Idle;
            }
        }

        // ---- Event plumbing ---------------------------------------------------------------------

        private void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (!IsArmed)
                return;

            // Only top-level window events matter; skip child accessibility objects (list items,
            // tooltips, etc.), which arrive in vastly greater numbers.
            if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || hwnd == IntPtr.Zero)
                return;

            // CRITICAL: never react to our own process's window events. WinForms Timer.Stop()/Start()
            // destroy and recreate a hidden native window, which raises the very CREATE/DESTROY events
            // this hook listens for - reacting to them creates an infinite feedback loop that pins the
            // UI thread (this hung the app at startup before this guard existed).
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == _ownPid)
                return;

            // Coalesce the burst: note the event time and make sure the debounce timer is running.
            // The callback itself must do nothing that generates window events, so we never call
            // Stop()/Start() to "restart" the timer here - the tick handler checks the timestamp.
            _lastWindowEventUtc = DateTime.UtcNow;
            if (!_debounceTimer.Enabled)
                _debounceTimer.Start();
        }

        private void DebounceTimer_Tick(object sender, EventArgs e)
        {
            // Still inside the burst? Keep the timer running and check again next tick.
            if ((DateTime.UtcNow - _lastWindowEventUtc).TotalMilliseconds < DebounceMs)
                return;

            _debounceTimer.Stop();
            Evaluate();
        }

        /// <summary>
        /// Re-evaluate "is Big Picture up right now?" using the detection helper and drive the state
        /// machine from the answer. Never acts directly on raw window events.
        /// </summary>
        private void Evaluate()
        {
            if (!IsArmed)
                return;

            // Don't reinterpret our own side effects (applying a profile shuffles windows around, which
            // itself generates window events) while an operation is running or still settling.
            if (_operationInProgress || DateTime.UtcNow < _suppressEventsUntil)
                return;

            bool up;
            try
            {
                up = _isTargetActive();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"BigPictureWatcher/Evaluate: Exception while detecting Big Picture. Skipping this evaluation.");
                return;
            }

            switch (_state)
            {
                case WatcherState.Idle:
                    if (up)
                    {
                        if (AnotherDisplayTaskOwnsState())
                        {
                            // A DisplayMagician Big Picture Game Shortcut (or another task) already owns
                            // the display change and its own revert. Stand down; do not double-apply.
                            logger.Debug($"BigPictureWatcher/Evaluate: Big Picture is up but another DisplayMagician task owns display state. Yielding.");
                            _state = WatcherState.Yielded;
                        }
                        else
                        {
                            logger.Debug($"BigPictureWatcher/Evaluate: Big Picture detected. Entering PendingActivate ({Program.AppProgramSettings.ReactiveBigPictureActivateGraceMs}ms grace).");
                            _state = WatcherState.PendingActivate;
                            StartGraceTimer(Program.AppProgramSettings.ReactiveBigPictureActivateGraceMs);
                        }
                    }
                    break;

                case WatcherState.PendingActivate:
                    if (!up)
                    {
                        // Dismissed before the grace elapsed (e.g. accidental Guide press). Do nothing.
                        logger.Debug($"BigPictureWatcher/Evaluate: Big Picture gone before activate grace elapsed. Back to Idle.");
                        _graceTimer.Stop();
                        _state = WatcherState.Idle;
                    }
                    break;

                case WatcherState.Active:
                    if (!up)
                    {
                        logger.Debug($"BigPictureWatcher/Evaluate: Big Picture closed. Entering PendingRevert ({Program.AppProgramSettings.ReactiveBigPictureRevertGraceMs}ms grace).");
                        _state = WatcherState.PendingRevert;
                        StartGraceTimer(Program.AppProgramSettings.ReactiveBigPictureRevertGraceMs);
                    }
                    break;

                case WatcherState.PendingRevert:
                    if (up)
                    {
                        // Reappeared before the grace elapsed (title flicker during topology change).
                        logger.Debug($"BigPictureWatcher/Evaluate: Big Picture reappeared before revert grace elapsed. Back to Active.");
                        _graceTimer.Stop();
                        _state = WatcherState.Active;
                    }
                    break;

                case WatcherState.Yielded:
                    if (!up)
                    {
                        // The owning task finished (and did its own revert). Return to Idle.
                        logger.Debug($"BigPictureWatcher/Evaluate: Big Picture closed while yielded. Back to Idle.");
                        _state = WatcherState.Idle;
                    }
                    break;
            }
        }

        private void StartGraceTimer(int intervalMs)
        {
            _graceTimer.Stop();
            _graceTimer.Interval = Math.Max(250, intervalMs);
            _graceTimer.Start();
        }

        private void GraceTimer_Tick(object sender, EventArgs e)
        {
            _graceTimer.Stop();

            if (_operationInProgress)
                return;

            // A revert demanded from outside (shutdown) ignores the usual "is Big Picture back?" and
            // "is a game running?" deferrals - it only ever retries until the semaphore frees up.
            if (_immediateRevertRequested)
            {
                if (_state == WatcherState.PendingRevert)
                    BeginRevert();
                return;
            }

            bool up;
            try
            {
                up = _isTargetActive();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"BigPictureWatcher/GraceTimer_Tick: Exception while detecting Big Picture. Aborting this grace check.");
                return;
            }

            if (_state == WatcherState.PendingActivate)
            {
                if (!up)
                {
                    _state = WatcherState.Idle;
                    return;
                }

                if (AnotherDisplayTaskOwnsState())
                {
                    logger.Debug($"BigPictureWatcher/GraceTimer_Tick: Another DisplayMagician task owns display state at activate time. Yielding.");
                    _state = WatcherState.Yielded;
                    return;
                }

                BeginActivate();
            }
            else if (_state == WatcherState.PendingRevert)
            {
                if (up)
                {
                    _state = WatcherState.Active;
                    return;
                }

                // Highest-risk guard: never revert while a game launched from the Big Picture session
                // is still running. If Big Picture's window vanished because a game went fullscreen,
                // yanking the topology out from under it can hard-lock the machine. Wait it out.
                if (_isProtectedAppRunning())
                {
                    logger.Info($"BigPictureWatcher/GraceTimer_Tick: Big Picture window is gone but a Steam game is still running. Deferring revert until the game exits.");
                    StartGraceTimer(Program.AppProgramSettings.ReactiveBigPictureRevertGraceMs);
                    return;
                }

                BeginRevert();
            }
        }

        /// <summary>
        /// True if another DisplayMagician background task (a Game Shortcut run or a manual profile
        /// apply) currently holds the shared task semaphore. If a Big Picture Game Shortcut launched
        /// Big Picture, that task holds the semaphore for the whole session, so this returns true and
        /// the watcher yields - preventing both from fighting over display state.
        /// </summary>
        private static bool AnotherDisplayTaskOwnsState()
        {
            return Program.AppBackgroundTaskSemaphoreSlim.CurrentCount == 0;
        }

        // ---- Apply / revert ---------------------------------------------------------------------

        private void BeginActivate()
        {
            // Take the shared task lock so we serialise with shortcut runs / manual profile applies.
            if (!Program.AppBackgroundTaskSemaphoreSlim.Wait(0))
            {
                logger.Debug($"BigPictureWatcher/BeginActivate: Could not acquire the task semaphore; another task is running. Yielding.");
                _state = WatcherState.Yielded;
                return;
            }

            ProfileItem targetProfile = ResolveTargetProfile();
            if (targetProfile == null)
            {
                logger.Warn($"BigPictureWatcher/BeginActivate: No valid Display Profile configured for reactive Big Picture switching (ReactiveBigPictureProfileUUID='{Program.AppProgramSettings.ReactiveBigPictureProfileUUID}'). Doing nothing.");
                Program.AppBackgroundTaskSemaphoreSlim.Release();
                _state = WatcherState.Idle;
                return;
            }

            // Capture what to roll back to (matches the shortcut path's "whatever was active when it opened").
            _rollbackProfile = ProfileRepository.CurrentProfile;
            _rollbackAudioDeviceFullName = TryGetCurrentDefaultPlaybackDeviceFullName();

            if (_rollbackProfile != null && _rollbackProfile.Equals(targetProfile))
            {
                // Already on the target profile; nothing to change, but still mark Active so we own the
                // (no-op) revert bookkeeping consistently.
                logger.Info($"BigPictureWatcher/BeginActivate: Already on the '{targetProfile.Name}' profile; no display change needed.");
            }

            bool changeAudio = Program.AppProgramSettings.ReactiveBigPictureChangeAudioDevice
                               && !string.IsNullOrWhiteSpace(Program.AppProgramSettings.ReactiveBigPictureAudioDevice);
            string targetAudioDevice = Program.AppProgramSettings.ReactiveBigPictureAudioDevice;
            bool useAsComms = Program.AppProgramSettings.ReactiveBigPictureUseAsCommsAudioDevice;

            _operationInProgress = true;
            logger.Info($"BigPictureWatcher/BeginActivate: Applying '{targetProfile.Name}' profile for reactive Big Picture.");
            RaiseStateChanged();

            Task.Run(() =>
            {
                try
                {
                    ProfileRepository.ApplyProfile(targetProfile);

                    if (changeAudio)
                    {
                        // Apply audio AFTER the profile, polling for the endpoint to appear. When the
                        // profile enables a display that was disconnected (the TV), its audio endpoint
                        // doesn't exist until the display is live - see #413/#418.
                        ShortcutRepository.TrySetDefaultPlaybackDeviceWithRetry(targetAudioDevice, useAsComms);
                    }
                }
                catch (Exception ex)
                {
                    logger.Error(ex, $"BigPictureWatcher/BeginActivate: Exception while applying the reactive Big Picture profile/audio.");
                }
            }).ContinueWith(_ => MarshalToUi(() => OnActivateCompleted()));
        }

        private void OnActivateCompleted()
        {
            _operationInProgress = false;
            _suppressEventsUntil = DateTime.UtcNow.AddSeconds(3); // ignore our own topology-change events
            SafeRelease();
            _state = WatcherState.Active;
            RaiseStateChanged();

            // If a shutdown came in while we were still applying, tear straight back down again.
            if (_immediateRevertRequested)
            {
                _state = WatcherState.PendingRevert;
                BeginRevert();
                return;
            }

            // Big Picture may have already closed while we were applying - re-evaluate on the next
            // tick (timestamp in the past means the debounce is treated as already elapsed).
            _lastWindowEventUtc = DateTime.MinValue;
            if (!_debounceTimer.Enabled)
                _debounceTimer.Start();
        }

        private void BeginRevert()
        {
            if (!Program.AppBackgroundTaskSemaphoreSlim.Wait(0))
            {
                // Something else is using the display right now; try again after another grace period.
                logger.Debug($"BigPictureWatcher/BeginRevert: Could not acquire the task semaphore; will retry after the revert grace period.");
                _state = WatcherState.PendingRevert;
                StartGraceTimer(Program.AppProgramSettings.ReactiveBigPictureRevertGraceMs);
                return;
            }

            ProfileItem rollbackProfile = _rollbackProfile;
            string rollbackAudioDevice = _rollbackAudioDeviceFullName;
            bool changeAudio = Program.AppProgramSettings.ReactiveBigPictureChangeAudioDevice
                               && !string.IsNullOrWhiteSpace(rollbackAudioDevice);
            bool useAsComms = Program.AppProgramSettings.ReactiveBigPictureUseAsCommsAudioDevice;

            _operationInProgress = true;
            logger.Info($"BigPictureWatcher/BeginRevert: Reverting reactive Big Picture profile{(rollbackProfile != null ? $" to '{rollbackProfile.Name}'" : string.Empty)}.");
            RaiseStateChanged();

            Task.Run(() =>
            {
                try
                {
                    // Switch audio back FIRST, while the original device still exists, before the profile
                    // change tears down the TV endpoint. TrySet...WithRetry tolerates a missing device.
                    if (changeAudio)
                        ShortcutRepository.TrySetDefaultPlaybackDeviceWithRetry(rollbackAudioDevice, useAsComms, maxAttempts: 6);

                    if (rollbackProfile != null)
                        ProfileRepository.ApplyProfile(rollbackProfile);
                }
                catch (Exception ex)
                {
                    logger.Error(ex, $"BigPictureWatcher/BeginRevert: Exception while reverting the reactive Big Picture profile/audio.");
                }
            }).ContinueWith(_ => MarshalToUi(() => OnRevertCompleted()));
        }

        private void OnRevertCompleted()
        {
            _operationInProgress = false;
            _suppressEventsUntil = DateTime.UtcNow.AddSeconds(3);
            SafeRelease();
            _rollbackProfile = null;
            _rollbackAudioDeviceFullName = null;

            // After a revert we're back to watching from scratch. If Big Picture is somehow up again,
            // the next evaluation will pick it up.
            _state = _isTargetActive() ? WatcherState.Yielded : WatcherState.Idle;
            RaiseStateChanged();

            // Let whoever demanded the revert (the shutdown guard) know the display is back to normal.
            if (_immediateRevertRequested)
            {
                Action callback = _immediateRevertCallback;
                _immediateRevertRequested = false;
                _immediateRevertCallback = null;

                try
                {
                    callback?.Invoke();
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, $"BigPictureWatcher/OnRevertCompleted: Exception in the immediate-revert completion callback.");
                }
            }
        }

        private static ProfileItem ResolveTargetProfile()
        {
            string uuid = Program.AppProgramSettings?.ReactiveBigPictureProfileUUID;
            if (string.IsNullOrWhiteSpace(uuid))
                return null;

            ProfileItem profile = ProfileRepository.GetProfile(uuid);
            if (profile == null || !profile.IsPossible)
                return null;

            return profile;
        }

        private static string TryGetCurrentDefaultPlaybackDeviceFullName()
        {
            try
            {
                return ShortcutRepository.AudioController?.DefaultPlaybackDevice?.FullName;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"BigPictureWatcher/TryGetCurrentDefaultPlaybackDeviceFullName: Could not read the current default playback device.");
                return null;
            }
        }

        private static void SafeRelease()
        {
            try
            {
                Program.AppBackgroundTaskSemaphoreSlim.Release();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"BigPictureWatcher/SafeRelease: Exception releasing the task semaphore.");
            }
        }

        private void MarshalToUi(Action action)
        {
            try
            {
                if (_syncControl == null || _syncControl.IsDisposed)
                    return;

                if (_syncControl.InvokeRequired)
                    _syncControl.BeginInvoke(action);
                else
                    action();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"BigPictureWatcher/MarshalToUi: Exception marshalling watcher continuation to the UI thread.");
            }
        }

        private void RaiseStateChanged()
        {
            try
            {
                StateChanged?.Invoke();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"BigPictureWatcher/RaiseStateChanged: Exception in StateChanged handler.");
            }
        }

        public void Dispose()
        {
            // On app shutdown we unhook cleanly but do NOT force a revert - the user may still be using
            // Big Picture, and the OS persists the topology anyway.
            if (IsArmed)
            {
                UnhookWinEvent(_hookHandle);
                _hookHandle = IntPtr.Zero;
            }
            _debounceTimer?.Stop();
            _debounceTimer?.Dispose();
            _graceTimer?.Stop();
            _graceTimer?.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
