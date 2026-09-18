using System;
using System.Drawing;
using System.Windows.Forms;
using System.Reflection;
using DisplayMagicianShared;
using System.Runtime.InteropServices;
using Windows.UI.Notifications;
using AutoUpdaterDotNET;
using Newtonsoft.Json;
using System.Net;
using Windows.Data.Xml.Dom;
using Microsoft.Toolkit.Uwp.Notifications;
//using WK.Libraries.HotkeyListenerNS;
using System.Collections.Generic;
using NHotkey.WindowsForms;
using NHotkey;
using System.Linq;
using System.Diagnostics;
using DisplayMagician.Processes;

namespace DisplayMagician.UIForms
{
    public partial class MainForm : Form
    {

        private bool allowVisible;     // ContextMenu's Show command used
        private bool allowClose;       // ContextMenu's Exit command used
        private List<string> hotkeyDisplayProfiles = new List<string>() { };
        private List<string> hotkeyShortcuts = new List<string>() { };

        // Reactive Big Picture profile switching (watcher + its tray toggle & pickers)
        private BigPictureWatcher _bigPictureWatcher;
        private ToolStripMenuItem _reactiveBigPictureToolStripMenuItem;
        private ToolStripMenuItem _reactiveBigPictureProfileMenu;
        private ToolStripMenuItem _reactiveBigPictureAudioMenu;
        private ShutdownProfileGuard _shutdownGuard;

        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        public MainForm(Form formToOpen = null)
        {
            InitializeComponent();
            btn_setup_display_profiles.Parent = splitContainer1.Panel1;
            btn_setup_game_shortcuts.Parent = splitContainer1.Panel2;
            lbl_version.Text = string.Format(lbl_version.Text, Program.AppVersion);

            // Refresh all possible profiles and shortcuts
            ProfileRepository.IsPossibleRefresh();
            ShortcutRepository.IsValidRefresh();

            // Update the system tray menus
            notifyIcon.Visible = true;
            notifyIcon.ContextMenuStrip = mainContextMenuStrip;

            // Set up the reactive Big Picture watcher and its tray toggle before we build the menus
            InitialiseBigPictureWatcher();

            RefreshNotifyIconMenus();


            try
            {
                if (Program.AppProgramSettings.HotkeyMainWindow != Keys.None)
                    HotkeyManager.Current.AddOrReplace("HotkeyMainWindow", Program.AppProgramSettings.HotkeyMainWindow, OnWindowHotkeyPressed);
            }
            catch (HotkeyAlreadyRegisteredException ex)
            {
                logger.Warn(ex, $"MainForm/MainForm: The '{Program.HotkeyToString(Program.AppProgramSettings.HotkeyMainWindow)}' Hotkey to open the Main Window is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.");
                MessageBox.Show(
                                $"The '{Program.HotkeyToString(Program.AppProgramSettings.HotkeyMainWindow)}' Hotkey you set to open the Main Window is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.", @"DisplayMagician Hotkey Registration Error",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Error);
            }

            try
            {
                if (Program.AppProgramSettings.HotkeyDisplayProfileWindow != Keys.None)
                    HotkeyManager.Current.AddOrReplace("HotkeyDisplayProfileWindow", Program.AppProgramSettings.HotkeyDisplayProfileWindow, OnWindowHotkeyPressed);

            }
            catch (HotkeyAlreadyRegisteredException ex)
            {
                logger.Warn(ex, $"MainForm/MainForm: The '{Program.HotkeyToString(Program.AppProgramSettings.HotkeyDisplayProfileWindow)}' Hotkey to open the Display Profile Window is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.");
                MessageBox.Show(
                                $"The '{Program.HotkeyToString(Program.AppProgramSettings.HotkeyDisplayProfileWindow)}' Hotkey you set to open the Display Profile Window is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.", @"DisplayMagician Hotkey Registration Error",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Error);
            }

            try
            {
                if (Program.AppProgramSettings.HotkeyShortcutLibraryWindow != Keys.None)
                    HotkeyManager.Current.AddOrReplace("HotkeyShortcutLibraryWindow", Program.AppProgramSettings.HotkeyShortcutLibraryWindow, OnWindowHotkeyPressed);

            }
            catch (HotkeyAlreadyRegisteredException ex)
            {
                logger.Warn(ex, $"MainForm/MainForm: The '{Program.HotkeyToString(Program.AppProgramSettings.HotkeyShortcutLibraryWindow)}' Hotkey to open the Shortcut Library Window is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.");
                MessageBox.Show(
                                $"The '{Program.HotkeyToString(Program.AppProgramSettings.HotkeyShortcutLibraryWindow)}' Hotkey you set to open the Shortcut Library Window is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.", @"DisplayMagician Hotkey Registration Error",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Error);
            }

            // Add all the Profile Hotkeys that are set
            foreach (ProfileItem myProfile in ProfileRepository.AllProfiles)
            {
                if (myProfile.Hotkey != Keys.None)
                {
                    try
                    {
                        HotkeyManager.Current.AddOrReplace(myProfile.UUID, myProfile.Hotkey, OnWindowHotkeyPressed);
                        hotkeyDisplayProfiles.Add(myProfile.UUID);
                    }
                    catch (HotkeyAlreadyRegisteredException ex)
                    {
                        logger.Warn(ex, $"MainForm/MainForm: The '{Program.HotkeyToString(myProfile.Hotkey)}' Hotkey you set to run the {myProfile.Name} Display Profile is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.");
                        MessageBox.Show(
                                        $"The '{Program.HotkeyToString(myProfile.Hotkey)}' Hotkey you set to run the {myProfile.Name} Display Profile is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.", $"DisplayMagician Hotkey Registration Error",
                                        MessageBoxButtons.OK,
                                        MessageBoxIcon.Error);
                    }
                }
            }

            // Add all the Shortcut Hotkeys that are set
            foreach (ShortcutItem myShortcut in ShortcutRepository.AllShortcuts)
            {
                if (myShortcut.Hotkey != Keys.None)
                {
                    try
                    {
                        HotkeyManager.Current.AddOrReplace(myShortcut.UUID, myShortcut.Hotkey, OnWindowHotkeyPressed);
                        hotkeyShortcuts.Add(myShortcut.UUID);
                    }
                    catch (HotkeyAlreadyRegisteredException ex)
                    {
                        logger.Warn(ex, $"MainForm/MainForm: The '{Program.HotkeyToString(myShortcut.Hotkey)}' Hotkey you set to run the {myShortcut.Name} Shortcut is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.");
                        MessageBox.Show(
                                        $"The '{Program.HotkeyToString(myShortcut.Hotkey)}' Hotkey you set to run the {myShortcut.Name} Shortcut is already registered by something else! We cannot use that Hotkey. Please choose another Hotkey, or stop the other application from using it.", $"DisplayMagician Hotkey Registration Error",
                                        MessageBoxButtons.OK,
                                        MessageBoxIcon.Error);
                    }
                }
            }

            // Shut down the splash screen
            if (Program.AppProgramSettings.ShowSplashScreen && Program.AppSplashScreen != null && !Program.AppSplashScreen.Disposing && !Program.AppSplashScreen.IsDisposed)
                Program.AppSplashScreen.Invoke(new Action(() => Program.AppSplashScreen.Close()));

            if (Program.AppProgramSettings.MinimiseOnStart)
            {
                // Make the form minimised on start 
                allowVisible = false;
                // Hide the application to notification area when the form is closed
                allowClose = false;
                cb_minimise_notification_area.Checked = true;
                // Change the exit_button text to say 'Close'
                btn_exit.Text = "&Close";

                if (Program.AppProgramSettings.ShowMinimiseMessageInActionCenter)
                {
                    // Remind the user that DisplayMagician is running the in background
                    // Construct the toast content
                    ToastContentBuilder tcBuilder = new ToastContentBuilder()
                    .AddText("DisplayMagician is minimised...", hintMaxLines: 1)
                    .AddText("DisplayMagician will wait in the background until you need it.")
                    .AddButton(new ToastButton()
                        .SetContent("Open")
                        .AddArgument("action", "open")
                        .SetBackgroundActivation())
                    .AddButton(new ToastButton()
                        .SetContent("Exit")
                        .AddArgument("action", "exit")
                        .SetBackgroundActivation())
                    .AddAudio(new Uri("ms-winsoundevent:Notification.Default"), false, true)
                    .SetToastDuration(ToastDuration.Short);
                    ToastContent toastContent = tcBuilder.Content;
                    // Make sure to use Windows.Data.Xml.Dom
                    var doc = new Windows.Data.Xml.Dom.XmlDocument();
                    doc.LoadXml(toastContent.GetContent());

                    // And create the toast notification
                    var toast = new ToastNotification(doc);

                    // Remove any other Notifications from us
                    ToastNotificationManagerCompat.History.Clear();

                    // And then show it
                    ToastNotificationManagerCompat.CreateToastNotifier().Show(toast);
                }

            }
            else
            {
                // Make the form show to the user on startup
                allowVisible = true;
                // Really close the application when the form is closed
                allowClose = true;
            }

            if (Program.AppProgramSettings.MinimiseOnStart && Program.AppProgramSettings.StartOnBootUp)
            {
                cb_minimise_notification_area.Checked = true;
            }
            else
            {
                cb_minimise_notification_area.Checked = false;
            }

            // Set the notifyIcon text with the current profile
            if (notifyIcon != null)
            {
                string shortProfileName = ProfileRepository.CurrentProfile.Name;
                if (shortProfileName.Length >= 64)
                {
                    shortProfileName = ProfileRepository.CurrentProfile.Name.Substring(0, 45);

                }
                notifyIcon.Text = $"DisplayMagician ({shortProfileName})";
                Application.DoEvents();
            }

            // If we've been handed a Form of some kind, then open it straight away
            if (formToOpen is DisplayProfileForm)
            {
                var displayProfileForm = new DisplayProfileForm();
                displayProfileForm.ShowDialog(this);
            }
            else if (formToOpen is ShortcutLibraryForm)
            {
                var shortcutLibraryForm = new ShortcutLibraryForm();
                shortcutLibraryForm.ShowDialog(this);
            }
            else
            {
                // Make this window top most if we're not minimised
                if (!Program.AppProgramSettings.MinimiseOnStart)
                {
                    if (Program.AppMainForm is Form)
                        // Center the MainAppForm
                        Utils.CenterOnPrimaryScreen(Program.AppMainForm);
                    {
                        // Center the MainAppForm
                        Utils.CenterOnPrimaryScreen(Program.AppMainForm);
                    }
                    // Bring the window back to the front            
                    Utils.ActivateCenteredOnPrimaryScreen(this);

                }
            }

            // Start the donation animation if it's time to do so
            if (Utils.TimeToRunDonationAnimation())
            {
                Utils.AddAnimation(btn_donate);
            }

            // Start the donation animation if it's time to do so
            if (Utils.TimeToShowDonationForm())
            {
                DonationForm donationForm = new DonationForm();
                donationForm.NumberofStarts = Program.AppProgramSettings.NumberOfTimesRun;
                donationForm.ShowDialog(this);
                // Update the settings to record the donation has been shown
                Program.AppProgramSettings.LastDonationFormDate = DateTime.UtcNow;
                Program.AppProgramSettings.SaveSettings();
            }


        }

        protected override void WndProc(ref Message m)
        {
            // Windows asks every top-level window (hidden ones included, so this works while we're
            // minimised to the tray) for permission before ending the session. If the reactive Big
            // Picture watcher currently has a profile applied we hold the shutdown here while we put
            // the display topology back, otherwise the machine would boot up still in TV mode.
            if (m.Msg == ShutdownProfileGuard.WM_QUERYENDSESSION && _shutdownGuard != null)
            {
                bool allow = _shutdownGuard.AllowShutdown(Handle, m.LParam);
                // Note: deliberately not calling base.WndProc - WinForms would answer the message
                // itself (via the SessionEnding event) and overwrite our result.
                m.Result = allow ? new IntPtr(1) : IntPtr.Zero;
                return;
            }

            // wParam tells us whether the session really is ending, or whether the shutdown was
            // cancelled - in which case the guard needs to re-arm for next time.
            if (m.Msg == ShutdownProfileGuard.WM_ENDSESSION && _shutdownGuard != null)
            {
                _shutdownGuard.HandleEndSession(Handle, m.WParam != IntPtr.Zero);
            }

            base.WndProc(ref m);
        }

        protected override void SetVisibleCore(bool value)
        {
            if (!allowVisible)
            {
                value = false;
                if (!this.IsHandleCreated) CreateHandle();
            }
            base.SetVisibleCore(value);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!allowClose)
            {
                this.Hide();
                e.Cancel = true;
            }
            else
            {
                // Really closing - unhook the reactive Big Picture watcher cleanly.
                try
                {
                    _bigPictureWatcher?.Dispose();
                    _bigPictureWatcher = null;
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, $"MainForm/OnFormClosing: Exception disposing the reactive Big Picture watcher.");
                }
            }
            base.OnFormClosing(e);
        }

        private void btn_exit_Click(object sender, EventArgs e)
        {
            if (cb_minimise_notification_area.Checked && Program.AppProgramSettings.ShowMinimiseMessageInActionCenter)
            {
                // Tell the user that 
                // Construct the toast content
                ToastContentBuilder tcBuilder = new ToastContentBuilder()
                    .AddText("DisplayMagician is minimised...", hintMaxLines: 1)
                    .AddText("DisplayMagician will wait in the background until you need it.")
                    .AddButton(new ToastButton()
                        .SetContent("Open")
                        .AddArgument("action", "open")
                        .SetBackgroundActivation())
                    .AddButton(new ToastButton()
                        .SetContent("Exit")
                        .AddArgument("action", "exit")
                        .SetBackgroundActivation())
                    .AddAudio(new Uri("ms-winsoundevent:Notification.Default"), false, true)
                    .SetToastDuration(ToastDuration.Short);
                ToastContent toastContent = tcBuilder.Content;
                // Make sure to use Windows.Data.Xml.Dom
                var doc = new Windows.Data.Xml.Dom.XmlDocument();
                doc.LoadXml(toastContent.GetContent());

                // And create the toast notification
                var toast = new ToastNotification(doc);

                // Remove any other Notifications from us
                ToastNotificationManagerCompat.History.Clear();

                // And then show it
                ToastNotificationManagerCompat.CreateToastNotifier().Show(toast);
            }
            Application.Exit();
        }

        private void pb_display_profile_Click(object sender, EventArgs e)
        {
            btn_setup_display_profiles.PerformClick();
        }

        private void btn_setup_display_profiles_Click(object sender, EventArgs e)
        {
            logger.Trace($"MainForm/btn_setup_display_profiles_Click: User pressed the Display Profiles button (or selected the menu item)");
            DisplayProfileForm displayProfileForm = null;
            if (Application.OpenForms.OfType<DisplayProfileForm>().Any())
            {
                displayProfileForm = Application.OpenForms.OfType<DisplayProfileForm>().Single();
                displayProfileForm.Activate();
                displayProfileForm.Show();
                displayProfileForm.BringToFront();

            }
            else
            {
                displayProfileForm = new DisplayProfileForm();
                displayProfileForm.ShowDialog(this);
            }
        }

        private void pb_game_shortcut_Click(object sender, EventArgs e)
        {
            btn_setup_game_shortcuts.PerformClick();
        }

        private void btn_setup_game_shortcuts_Click(object sender, EventArgs e)
        {
            logger.Trace($"MainForm/btn_setup_game_shortcuts_Click: User pressed the Game Shortcuts button (or selected the menu item)");
            ShortcutLibraryForm shortcutLibraryForm = null;
            if (Application.OpenForms.OfType<ShortcutLibraryForm>().Any())
            {
                shortcutLibraryForm = Application.OpenForms.OfType<ShortcutLibraryForm>().Single();
                shortcutLibraryForm.Activate();
                shortcutLibraryForm.Show();
                shortcutLibraryForm.BringToFront();
            }
            else
            {
                shortcutLibraryForm = new ShortcutLibraryForm();
                shortcutLibraryForm.ShowDialog(this);
            }
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            EnableShortcutButtonIfProfiles();

            logger.Trace($"MainForm/MainForm_Load: User has run DisplayMagician {Program.AppProgramSettings.NumberOfTimesRun} times.");
            if (Program.AppProgramSettings.NumberOfTimesRun == 1)
            {
                lbl_donate.Text = $"You've used DisplayMagician 1 time.";
            }
            else
            {
                lbl_donate.Text = $"You've used DisplayMagician {Program.AppProgramSettings.NumberOfTimesRun} times.";
            }

            if (Program.AppProgramSettings.NumberOfDonations > 0 && Program.AppProgramSettings.LastDonationDate > DateTime.Parse("2024-01-01"))
            {
                logger.Trace($"MainForm/MainForm_Load: User has donated {Program.AppProgramSettings.NumberOfDonations} times.");
                lbl_donate.Text = $"You've used DisplayMagician {Program.AppProgramSettings.NumberOfTimesRun} times and donated - thank you!";
            }
            else
            {
                if (Program.AppProgramSettings.NumberOfTimesRun > 100)
                {
                    lbl_donate.BackColor = Color.Brown;
                    lbl_donate.Text = $"You've used DisplayMagician {Program.AppProgramSettings.NumberOfTimesRun} times without donating.";
                }
            }
            

            logger.Trace($"MainForm/MainForm_Load: Main Window has loaded.");
        }

        private void EnableShortcutButtonIfProfiles()
        {
            if (ProfileRepository.AllProfiles.Count > 0)
            {
                btn_setup_game_shortcuts.Visible = true;
                pb_game_shortcut.Enabled = true;
                lbl_create_profile.Visible = false;

                if (ShortcutRepository.AllShortcuts.Count > 0)
                    lbl_create_shortcut.Visible = false;
                else
                    lbl_create_shortcut.Visible = true;
            }
            else
            {
                btn_setup_game_shortcuts.Visible = false;
                pb_game_shortcut.Enabled = false;
                lbl_create_profile.Visible = true;
                lbl_create_shortcut.Visible = false;
            }

        }


        public void RefreshNotifyIconMenus()
        {
            // Clear all the profiles
            profileToolStripMenuItem.DropDownItems.Clear();
            // Prepare the heading shortcuts
            ToolStripMenuItem heading = new ToolStripMenuItem();
            heading.Text = "Display Profiles";
            Font headingFont = new Font(heading.Font, FontStyle.Italic);
            heading.Font = headingFont;
            heading.Enabled = false;
            profileToolStripMenuItem.DropDownItems.Add(heading);
            ToolStripSeparator separator = new ToolStripSeparator();
            profileToolStripMenuItem.DropDownItems.Add(separator);


            if (ProfileRepository.AllProfiles.Count > 0)
            {
                // Add the current slist of profiles into the NotifyIcon context menu
                foreach (ProfileItem profile in ProfileRepository.AllProfiles)
                {
                    ToolStripMenuItem profileMenuItem = new ToolStripMenuItem(profile.Name, profile.ProfileBitmap, runProfileToolStripMenuItem_Click);
                    if (!profile.IsPossible)
                    {
                        profileMenuItem.Enabled = false;
                    }
                    else if (profile.IsActive)
                    {
                        profileMenuItem.Enabled = true;
                        profileMenuItem.Font = new Font(profileMenuItem.Font, FontStyle.Bold);
                    }
                    else
                    {
                        profileMenuItem.Enabled = true;
                    }
                    profileToolStripMenuItem.DropDownItems.Add(profileMenuItem);
                }

            }

            // Clear all the shortcuts
            shortcutToolStripMenuItem.DropDownItems.Clear();
            // Prepare the heading shortcuts
            heading = new ToolStripMenuItem();
            heading.Text = "Game Shortcuts";
            heading.Font = headingFont;
            heading.Enabled = false;
            shortcutToolStripMenuItem.DropDownItems.Add(heading);
            separator = new ToolStripSeparator();
            shortcutToolStripMenuItem.DropDownItems.Add(separator);
            if (ShortcutRepository.AllShortcuts.Count > 0)
            {
                // Add the current list of profiles into the NotifyIcon context menu
                foreach (ShortcutItem shortcut in ShortcutRepository.AllShortcuts)
                {
                    ToolStripMenuItem shortcutMenuItem = new ToolStripMenuItem(shortcut.Name, shortcut.ShortcutBitmap, runShortcutToolStripMenuItem_Click);
                    shortcut.RefreshValidity();
                    if (shortcut.IsValid == ShortcutValidity.Warning || shortcut.IsValid == ShortcutValidity.Error)
                        shortcutMenuItem.Enabled = false;
                    else
                        shortcutMenuItem.Enabled = true;
                    shortcutToolStripMenuItem.DropDownItems.Add(shortcutMenuItem);
                }
            }

            // Keep the reactive Big Picture picker submenus in sync with the current profiles/devices
            RefreshReactiveBigPictureMenus();

            // Apply it by running the Application.DoEvents();
            Application.DoEvents();

        }

        private void runProfileToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var menuItem = sender as ToolStripMenuItem;
            ProfileItem profileToRun = null;
            if (menuItem != null)
            {
                foreach (ProfileItem profile in ProfileRepository.AllProfiles)
                {
                    if (profile.Name.Equals(menuItem.Text))
                    {
                        profileToRun = profile;
                        break;
                    }
                }

                // Run the shortcut if it's still there
                if (profileToRun != null)
                    //ProfileRepository.ApplyProfile(profileToRun);
                    Program.ApplyProfileTask(profileToRun);

                // Also refresh the right-click menu (if we have a main form loaded)
                if (Program.AppMainForm is Form)
                {
                    Program.AppMainForm.RefreshNotifyIconMenus();
                }
            }
        }

        private void runShortcutToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var menuItem = sender as ToolStripMenuItem;
            ShortcutItem shortcutToRun = null;
            if (menuItem != null)
            {
                foreach (ShortcutItem shortcut in ShortcutRepository.AllShortcuts)
                {
                    if (shortcut.Name.Equals(menuItem.Text))
                    {
                        shortcutToRun = shortcut;
                        break;
                    }
                }

                // Run the shortcut if it's still there
                if (shortcutToRun != null)
                    //ShortcutRepository.RunShortcut(shortcutToRun, notifyIcon);
                    Program.RunShortcutTask(shortcutToRun);

                // Also refresh the right-click menu (if we have a main form loaded)
                if (Program.AppMainForm is Form)
                {
                    Program.AppMainForm.RefreshNotifyIconMenus();
                }
            }
        }

        public void openApplicationWindow()
        {
            /*
            this.Restore();
            this.Show();
            this.Focus();
            this.BringToFront();
            this.TopMost = true;
            this.Activate();
            this.TopMost = false;*/

            allowVisible = true;
            // Center the form on the primary screen
            Utils.ActivateCenteredOnPrimaryScreen(this);
        }

        public void exitApplication()
        {
            allowClose = true;
            Application.Exit();
        }

        private void openApplicationWindowToolStripMenuItem_Click(object sender, EventArgs e)
        {
            openApplicationWindow();
        }

        private void exitToolStripMenuItem_Click(object sender, EventArgs e)
        {
            exitApplication();
        }

        // ---- Reactive Big Picture profile switching --------------------------------------------

        private void InitialiseBigPictureWatcher()
        {
            try
            {
                // Add the arm/disarm toggle to the system tray menu, just above the Exit item.
                _reactiveBigPictureToolStripMenuItem = new ToolStripMenuItem("Switch profile on Big Picture")
                {
                    CheckOnClick = true,
                    ToolTipText = "When enabled, DisplayMagician applies your chosen Display Profile whenever Steam Big Picture opens, and reverts when it closes."
                };
                _reactiveBigPictureToolStripMenuItem.Click += reactiveBigPictureToolStripMenuItem_Click;

                // Submenu to pick which Display Profile to apply while Big Picture is up.
                _reactiveBigPictureProfileMenu = new ToolStripMenuItem("Big Picture display profile");
                // Submenu to (optionally) pick which audio device to switch to while Big Picture is up.
                _reactiveBigPictureAudioMenu = new ToolStripMenuItem("Big Picture audio device");

                int exitIndex = mainContextMenuStrip.Items.IndexOf(exitToolStripMenuItem);
                if (exitIndex < 0)
                    exitIndex = mainContextMenuStrip.Items.Count;
                // Insert the toggle + pickers before the Exit item
                mainContextMenuStrip.Items.Insert(exitIndex, _reactiveBigPictureAudioMenu);
                mainContextMenuStrip.Items.Insert(exitIndex, _reactiveBigPictureProfileMenu);
                mainContextMenuStrip.Items.Insert(exitIndex, _reactiveBigPictureToolStripMenuItem);

                // Create the watcher, host it on this form (UI thread with the message pump), and let it
                // refresh the tray menu whenever its state changes.
                _bigPictureWatcher = new BigPictureWatcher(this);
                _bigPictureWatcher.StateChanged += BigPictureWatcher_StateChanged;

                // Guard against the machine being shut down while the Big Picture profile is applied -
                // that topology would otherwise persist across the reboot. See ShutdownProfileGuard.
                _shutdownGuard = new ShutdownProfileGuard(() => _bigPictureWatcher);

                // Arm it if the user previously enabled it (persisted setting). Don't re-persist here.
                if (Program.AppProgramSettings.ReactiveBigPictureEnabled)
                    _bigPictureWatcher.SetArmed(true, persist: false);

                _reactiveBigPictureToolStripMenuItem.Checked = _bigPictureWatcher.IsArmed;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"MainForm/InitialiseBigPictureWatcher: Could not set up the reactive Big Picture watcher.");
            }
        }

        private void reactiveBigPictureToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (_bigPictureWatcher == null)
                return;

            bool wantArmed = _reactiveBigPictureToolStripMenuItem.Checked;

            // Warn (but still allow) if there's no profile configured yet - it'll be a no-op until set.
            if (wantArmed && string.IsNullOrWhiteSpace(Program.AppProgramSettings.ReactiveBigPictureProfileUUID))
            {
                logger.Warn($"MainForm/reactiveBigPictureToolStripMenuItem_Click: Reactive Big Picture switching was armed but no Display Profile is configured (ReactiveBigPictureProfileUUID is empty). It will do nothing until a profile is chosen in Settings.");
            }

            _bigPictureWatcher.SetArmed(wantArmed);
            _reactiveBigPictureToolStripMenuItem.Checked = _bigPictureWatcher.IsArmed;
        }

        private void BigPictureWatcher_StateChanged()
        {
            // Marshalled to the UI thread by the watcher already, but guard anyway.
            if (InvokeRequired)
            {
                BeginInvoke((System.Windows.Forms.MethodInvoker)BigPictureWatcher_StateChanged);
                return;
            }

            if (_reactiveBigPictureToolStripMenuItem != null && _bigPictureWatcher != null)
                _reactiveBigPictureToolStripMenuItem.Checked = _bigPictureWatcher.IsArmed;
        }

        /// <summary>
        /// Rebuild the reactive Big Picture profile/audio picker submenus so they stay in sync with the
        /// available Display Profiles and audio devices, showing a checkmark on the current selection.
        /// </summary>
        private void RefreshReactiveBigPictureMenus()
        {
            if (_reactiveBigPictureProfileMenu == null || _reactiveBigPictureAudioMenu == null)
                return;

            if (_reactiveBigPictureToolStripMenuItem != null && _bigPictureWatcher != null)
                _reactiveBigPictureToolStripMenuItem.Checked = _bigPictureWatcher.IsArmed;

            // --- Display Profile picker ---
            _reactiveBigPictureProfileMenu.DropDownItems.Clear();
            string selectedProfileUUID = Program.AppProgramSettings.ReactiveBigPictureProfileUUID;
            foreach (ProfileItem profile in ProfileRepository.AllProfiles)
            {
                ToolStripMenuItem item = new ToolStripMenuItem(profile.Name)
                {
                    Tag = profile.UUID,
                    Checked = profile.UUID.Equals(selectedProfileUUID),
                    Enabled = profile.IsPossible
                };
                item.Click += reactiveBigPictureProfile_Click;
                _reactiveBigPictureProfileMenu.DropDownItems.Add(item);
            }

            // --- Audio device picker (optional) ---
            _reactiveBigPictureAudioMenu.DropDownItems.Clear();
            ToolStripMenuItem noAudioItem = new ToolStripMenuItem("(Don't change audio device)")
            {
                Tag = "",
                Checked = !Program.AppProgramSettings.ReactiveBigPictureChangeAudioDevice
                          || string.IsNullOrWhiteSpace(Program.AppProgramSettings.ReactiveBigPictureAudioDevice)
            };
            noAudioItem.Click += reactiveBigPictureAudio_Click;
            _reactiveBigPictureAudioMenu.DropDownItems.Add(noAudioItem);
            try
            {
                if (ShortcutRepository.AudioController != null)
                {
                    string selectedAudio = Program.AppProgramSettings.ReactiveBigPictureAudioDevice;
                    foreach (var device in ShortcutRepository.AudioController.GetPlaybackDevices(AudioSwitcher.AudioApi.DeviceState.Active | AudioSwitcher.AudioApi.DeviceState.Unplugged))
                    {
                        ToolStripMenuItem item = new ToolStripMenuItem(device.FullName)
                        {
                            Tag = device.FullName,
                            Checked = Program.AppProgramSettings.ReactiveBigPictureChangeAudioDevice
                                      && device.FullName.Equals(selectedAudio)
                        };
                        item.Click += reactiveBigPictureAudio_Click;
                        _reactiveBigPictureAudioMenu.DropDownItems.Add(item);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"MainForm/RefreshReactiveBigPictureMenus: Could not enumerate audio devices for the reactive Big Picture picker.");
            }
        }

        private void reactiveBigPictureProfile_Click(object sender, EventArgs e)
        {
            if (sender is ToolStripMenuItem item && item.Tag is string uuid)
            {
                Program.AppProgramSettings.ReactiveBigPictureProfileUUID = uuid;
                Program.AppProgramSettings.SaveSettings();
                logger.Info($"MainForm/reactiveBigPictureProfile_Click: Reactive Big Picture Display Profile set to '{item.Text}' ({uuid}).");
                RefreshReactiveBigPictureMenus();
            }
        }

        private void reactiveBigPictureAudio_Click(object sender, EventArgs e)
        {
            if (sender is ToolStripMenuItem item && item.Tag is string deviceFullName)
            {
                if (string.IsNullOrWhiteSpace(deviceFullName))
                {
                    Program.AppProgramSettings.ReactiveBigPictureChangeAudioDevice = false;
                    Program.AppProgramSettings.ReactiveBigPictureAudioDevice = "";
                    logger.Info($"MainForm/reactiveBigPictureAudio_Click: Reactive Big Picture audio switching disabled.");
                }
                else
                {
                    Program.AppProgramSettings.ReactiveBigPictureChangeAudioDevice = true;
                    Program.AppProgramSettings.ReactiveBigPictureAudioDevice = deviceFullName;
                    logger.Info($"MainForm/reactiveBigPictureAudio_Click: Reactive Big Picture audio device set to '{deviceFullName}'.");
                }
                Program.AppProgramSettings.SaveSettings();
                RefreshReactiveBigPictureMenus();
            }
        }

        private void cb_minimise_notification_area_CheckedChanged(object sender, EventArgs e)
        {
            if (cb_minimise_notification_area.Checked)
            {
                // Make the form minimised on start 
                allowVisible = false;
                // Hide the application to notification area when the form is closed
                allowClose = false;
                // Enable the MinimiseOnStart setting
                Program.AppProgramSettings.MinimiseOnStart = true;
                SettingsForm.SetBootMeUp(true);
                // Change the exit_button text to say 'Close'
                btn_exit.Text = "&Close";
            }
            else
            {
                // Make the form show to the user on startup
                allowVisible = true;
                // Really close the application when the form is closed
                allowClose = true;
                // Disable the MinimiseOnStart setting
                Program.AppProgramSettings.MinimiseOnStart = false;
                SettingsForm.SetBootMeUp(false);
                // Change the exit_button text to say 'Exit'
                btn_exit.Text = "&Exit";

            }
        }

        [DllImport("user32.dll")]
        private static extern int ShowWindow(IntPtr hWnd, uint Msg);

        private const uint SW_RESTORE = 0x09;

        public void Restore()
        {
            if (WindowState == FormWindowState.Minimized)
            {
                ShowWindow(Handle, SW_RESTORE);
            }
        }

        private void MainForm_Activated(object sender, EventArgs e)
        {
            EnableShortcutButtonIfProfiles();
        }

        private void btn_settings_Click(object sender, EventArgs e)
        {
            var settingsForm = new SettingsForm();
            settingsForm.ShowDialog(this);
            ProgramSettings mySettings = Program.AppProgramSettings;
            // if the MainForm settings are different to the changes made when
            // tweaking the settings in the settings page, then align them
            if (mySettings.MinimiseOnStart && !cb_minimise_notification_area.Checked)
                cb_minimise_notification_area.Checked = true;
            else if (!mySettings.MinimiseOnStart && cb_minimise_notification_area.Checked)
                cb_minimise_notification_area.Checked = false;
        }

        private void lbl_create_shortcut_Click(object sender, EventArgs e)
        {
            btn_setup_game_shortcuts.PerformClick();
        }

        private void lbl_create_profile_Click(object sender, EventArgs e)
        {
            btn_setup_display_profiles.PerformClick();
        }

        private void btn_donate_Click(object sender, EventArgs e)
        {
            string targetURL = "https://github.com/sponsors/terrymacdonald?frequency=one-time";
            ProcessUtils.StartProcess(targetURL, "", ProcessPriority.Normal);
            // Update the settings to say that user has donated.
            Utils.UserHasDonated();
            // revert the button back to a nice donated message
            lbl_donate.BackColor = Color.Black;
            lbl_donate.Text = $"You've used DisplayMagician {Program.AppProgramSettings.NumberOfTimesRun} times and donated - Thank you!";
        }

        private void notifyIcon_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            openApplicationWindow();
        }

#pragma warning disable CS3001 // Argument type is not CLS-compliant
        public void OnWindowHotkeyPressed(object sender, HotkeyEventArgs e)
#pragma warning restore CS3001 // Argument type is not CLS-compliant
        {
            if (e.Name == "HotkeyMainWindow")
                openApplicationWindow();
            else if (e.Name == "HotkeyDisplayProfileWindow")
                btn_setup_display_profiles.PerformClick();
            else if (e.Name == "HotkeyShortcutLibraryWindow")
                btn_setup_game_shortcuts.PerformClick();
            else if (hotkeyDisplayProfiles.Contains(e.Name))
            {
                string displayProfileUUID = e.Name;
                ProfileItem chosenProfile = ProfileRepository.GetProfile(displayProfileUUID);
                if (chosenProfile is ProfileItem)
                    //ProfileRepository.ApplyProfile(chosenProfile);
                    Program.ApplyProfileTask(chosenProfile);
            }
            else if (hotkeyShortcuts.Contains(e.Name))
            {
                string shortcutUUID = e.Name;
                ShortcutItem chosenShortcut = ShortcutRepository.GetShortcut(shortcutUUID);
                if (chosenShortcut is ShortcutItem)
                    //ShortcutRepository.RunShortcut(chosenShortcut);
                    Program.RunShortcutTask(chosenShortcut);
            }
        }

        private void btn_help_Click(object sender, EventArgs e)
        {
            string targetURL = @"https://github.com/terrymacdonald/DisplayMagician/wiki";
            ProcessUtils.StartProcess(targetURL, "", ProcessPriority.Normal);
        }

        public void UpdateNotifyIconText(string text)
        {
            if (notifyIcon != null)
            {
                string shortText = text;
                if (shortText.Length >= 64)
                {
                    shortText = text.Substring(0, 45);

                }
                notifyIcon.Text = shortText;
                Application.DoEvents();
            }
        }

        private void btn_fov_calc_Click(object sender, EventArgs e)
        {
            var fovCalcForm = new FovCalcForm();
            fovCalcForm.ShowDialog(this);
        }

        private void lbl_donate_Click(object sender, EventArgs e)
        {
            string targetURL = "https://github.com/sponsors/terrymacdonald?frequency=one-time";
            ProcessUtils.StartProcess(targetURL, "", ProcessPriority.Normal);
            // Update the settings to say that user has donated.
            Utils.UserHasDonated();
        }
    }
}
