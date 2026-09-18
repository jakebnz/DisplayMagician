using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DisplayMagician
{
    /// <summary>
    /// Holds off a Windows shutdown, restart or logoff just long enough to put the display topology
    /// back to the profile that was active before the reactive Big Picture watcher changed it.
    ///
    /// Why this is needed: the topology written by SetDisplayConfig persists at the OS level across a
    /// reboot. If the machine is shut down while the Big Picture profile is applied - typically with
    /// the desk monitors disconnected and only the TV live - it boots back up in exactly that state,
    /// leaving the user staring at dead desk monitors. Reverting on the way down means the machine
    /// always comes back up in a sane, known configuration.
    ///
    /// How it works:
    ///   1. Windows sends WM_QUERYENDSESSION to our top-level window (hidden or not).
    ///   2. If a watcher-applied profile is in effect we register a shutdown block reason - so Windows
    ///      tells the user *why* it is waiting rather than just showing a stuck app - and return FALSE,
    ///      which holds the shutdown.
    ///   3. The revert runs asynchronously. We must NOT wait for it inside the message handler: the
    ///      revert completes back on the UI thread, so blocking here would deadlock it.
    ///   4. When the revert finishes we destroy the block reason, and the next WM_QUERYENDSESSION is
    ///      answered with TRUE so the shutdown proceeds.
    ///
    /// A hard safety cap (<see cref="MaxHoldSeconds"/>) guarantees we can never wedge a shutdown
    /// permanently - if the revert hangs, we let Windows carry on regardless.
    /// </summary>
    public class ShutdownProfileGuard
    {
        private enum GuardState
        {
            Idle,       // no session-end seen yet, or nothing to do
            Reverting,  // holding the shutdown while the display profile is restored
            Finished    // done (or given up) - shutdown is free to proceed
        }

        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        public const int WM_QUERYENDSESSION = 0x0011;
        public const int WM_ENDSESSION = 0x0016;

        // lParam flags on WM_QUERYENDSESSION.
        private const long ENDSESSION_CRITICAL = 0x40000000;
        private const long ENDSESSION_LOGOFF = 0x80000000;

        // The longest we are ever prepared to hold up a shutdown. A profile change plus an audio
        // endpoint switch is normally a few seconds; this only bites if something has hung.
        private const int MaxHoldSeconds = 20;

        private const string BlockReason = "DisplayMagician is restoring your previous display profile...";

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string pwszReason);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);

        // Read lazily rather than captured, because MainForm drops its watcher reference on close.
        private readonly Func<BigPictureWatcher> _watcherAccessor;
        private readonly System.Windows.Forms.Timer _safetyTimer;

        private GuardState _state = GuardState.Idle;
        private bool _blockReasonSet = false;
        private IntPtr _blockedWindow = IntPtr.Zero;

        public ShutdownProfileGuard(Func<BigPictureWatcher> watcherAccessor)
        {
            _watcherAccessor = watcherAccessor ?? throw new ArgumentNullException(nameof(watcherAccessor));

            _safetyTimer = new System.Windows.Forms.Timer { Interval = MaxHoldSeconds * 1000 };
            _safetyTimer.Tick += SafetyTimer_Tick;
        }

        /// <summary>
        /// Answers a WM_QUERYENDSESSION. Returns true to let the shutdown proceed, false to hold it
        /// while the display profile is restored. Called on the UI thread from MainForm.WndProc.
        /// </summary>
        public bool AllowShutdown(IntPtr hWnd, IntPtr lParam)
        {
            long flags = lParam.ToInt64();
            bool isLogoff = (flags & ENDSESSION_LOGOFF) != 0;

            // A critical shutdown can't be blocked - Windows tears us down whatever we return - so
            // don't pretend otherwise. The topology may survive into the next boot in this case.
            if ((flags & ENDSESSION_CRITICAL) != 0)
            {
                logger.Warn($"ShutdownProfileGuard/AllowShutdown: Windows requested a CRITICAL session end, which cannot be held. Unable to restore the display profile first.");
                Finish(hWnd);
                return true;
            }

            switch (_state)
            {
                case GuardState.Finished:
                    // Already restored (or gave up) - this is the retry that lets Windows carry on.
                    ReleaseBlockReason(hWnd);
                    logger.Debug($"ShutdownProfileGuard/AllowShutdown: Display profile already restored; allowing the {(isLogoff ? "logoff" : "shutdown")} to proceed.");
                    return true;

                case GuardState.Reverting:
                    logger.Debug($"ShutdownProfileGuard/AllowShutdown: Still restoring the display profile; continuing to hold the {(isLogoff ? "logoff" : "shutdown")}.");
                    return false;

                default:
                    BigPictureWatcher watcher = _watcherAccessor();
                    if (watcher == null || !watcher.HasAppliedProfile)
                    {
                        logger.Debug($"ShutdownProfileGuard/AllowShutdown: No reactive Big Picture profile is applied, so there is nothing to restore. Allowing the {(isLogoff ? "logoff" : "shutdown")}.");
                        _state = GuardState.Finished;
                        return true;
                    }

                    logger.Info($"ShutdownProfileGuard/AllowShutdown: {(isLogoff ? "Logoff" : "Shutdown")} requested while a reactive Big Picture profile is applied. Holding it while we restore the previous display profile.");

                    _blockedWindow = hWnd;
                    CreateBlockReason(hWnd);
                    _state = GuardState.Reverting;

                    // Never let a hung revert wedge the shutdown forever.
                    _safetyTimer.Stop();
                    _safetyTimer.Start();

                    if (!watcher.RequestImmediateRevert(OnRevertFinished))
                    {
                        // Raced with the watcher finishing on its own - nothing to wait for.
                        logger.Debug($"ShutdownProfileGuard/AllowShutdown: The watcher had nothing left to revert after all. Allowing the session to end.");
                        Finish(hWnd);
                        return true;
                    }

                    return false;
            }
        }

        /// <summary>
        /// Handles WM_ENDSESSION. <paramref name="sessionIsEnding"/> is the message's wParam: true means
        /// the session really is ending, false means the shutdown was cancelled (by the user, or by
        /// another application refusing it).
        ///
        /// The cancelled case matters: we must go back to <see cref="GuardState.Idle"/> so that the
        /// *next* shutdown is evaluated from scratch. Otherwise a cancelled shutdown would leave us
        /// stuck in Finished and we'd wave the real one straight through without restoring anything.
        /// </summary>
        public void HandleEndSession(IntPtr hWnd, bool sessionIsEnding)
        {
            if (sessionIsEnding)
            {
                logger.Info($"ShutdownProfileGuard/HandleEndSession: The session is ending.");
                Finish(hWnd);
                return;
            }

            logger.Info($"ShutdownProfileGuard/HandleEndSession: The session end was cancelled; re-arming so the next shutdown restores the display profile again.");
            _safetyTimer.Stop();
            ReleaseBlockReason(hWnd);
            _state = GuardState.Idle;
            _blockedWindow = IntPtr.Zero;
        }

        private void OnRevertFinished()
        {
            if (_state != GuardState.Reverting)
                return;

            logger.Info($"ShutdownProfileGuard/OnRevertFinished: Display profile restored; releasing the shutdown hold so Windows can continue.");
            Finish(_blockedWindow);
        }

        private void SafetyTimer_Tick(object sender, EventArgs e)
        {
            _safetyTimer.Stop();

            if (_state != GuardState.Reverting)
                return;

            logger.Warn($"ShutdownProfileGuard/SafetyTimer_Tick: Restoring the display profile took longer than {MaxHoldSeconds} seconds. Releasing the shutdown hold anyway so we don't block Windows indefinitely.");
            Finish(_blockedWindow);
        }

        private void Finish(IntPtr hWnd)
        {
            _safetyTimer.Stop();
            _state = GuardState.Finished;
            ReleaseBlockReason(hWnd);
        }

        private void CreateBlockReason(IntPtr hWnd)
        {
            if (_blockReasonSet || hWnd == IntPtr.Zero)
                return;

            try
            {
                _blockReasonSet = ShutdownBlockReasonCreate(hWnd, BlockReason);
                if (!_blockReasonSet)
                    logger.Warn($"ShutdownProfileGuard/CreateBlockReason: ShutdownBlockReasonCreate failed (error {Marshal.GetLastWin32Error()}). We will still hold the shutdown, but Windows won't show the reason.");
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"ShutdownProfileGuard/CreateBlockReason: Exception registering the shutdown block reason.");
            }
        }

        private void ReleaseBlockReason(IntPtr hWnd)
        {
            if (!_blockReasonSet)
                return;

            IntPtr target = hWnd != IntPtr.Zero ? hWnd : _blockedWindow;
            if (target == IntPtr.Zero)
            {
                _blockReasonSet = false;
                return;
            }

            try
            {
                ShutdownBlockReasonDestroy(target);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"ShutdownProfileGuard/ReleaseBlockReason: Exception destroying the shutdown block reason.");
            }

            _blockReasonSet = false;
        }
    }
}
