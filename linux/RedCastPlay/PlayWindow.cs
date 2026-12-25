// RedCast Play (Linux) - the panel window. A port of PlayForm from the Windows RedCastPlay.cs: same controls, same
// worker thread, same adb and scrcpy steps and the same order of Start / Stop / restore. Only the window toolkit changed
// (Windows Forms -> Avalonia) and the few Windows calls (close scrcpy's window, find other cast programs).
// All adb calls go through Adb(), all scrcpy starts through LaunchScrcpy().
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace RedCastPlay
{
    public class PlayWindow : Window
    {
        [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int sig);
        const int SIGTERM = 15;

        readonly string dir, adbPath, scrcpyPath, settingsPath, restorePath, serverPath, stockServerPath;
        readonly object adbLock = new object();
        readonly object procLock = new object();
        readonly BlockingCollection<Action> work = new BlockingCollection<Action>();
        volatile Process scrcpy;            // the one scrcpy this panel started, or null
        string[] remembered;                // originals of the cooling keys Start changed, null = not changed (worker thread only)
        string rememberedId;                // PhoneId() of the phone "remembered" belongs to, null = file from an older version (worker thread only)
        volatile string serial;             // adb's name for the connection this panel uses, null = let adb decide (written by the worker thread only)
        string phoneId;                     // the own serial number of the phone behind "serial", null = not read (worker thread only)
        volatile PhoneKind kind = PhoneKind.Unknown;   // of the phone in "serial" (written by the worker thread only)
        string confId;                      // PhoneId() of the phone redcast.conf was written to (worker thread only)
        string[] startValues;               // phone values read at the last Start (worker thread only)
        int runAudioUid = -1;               // the game's uid of the running session with "only the game's sound", -1 = all sound (worker thread only)
        bool confOnPhone;                   // redcast.conf may exist on the phone and must be removed (worker thread only)
        volatile bool closing, statusPending, srvStatusPending, keepGameRun, windowGone;
        volatile bool autoRun;              // started with --start: no questions after the game, the panel closes when it ends
        volatile bool fixMenusPending;      // an overlay check, question or system UI restart is queued or open
        volatile bool picking;              // the panel's own "scrcpy --list-apps" is running or queued: counts as panel-owned scrcpy
        bool closeReady, starting, updatingUi, coolingRead, coolingFailed, askingClose;
        List<AppEntry> appCache;            // last fetched user apps (UI thread only)
        DateTime appCacheTime = DateTime.MinValue;
        string appCacheSerial;              // the phone appCache came from (UI thread only)
        readonly List<string> logLines = new List<string>();

        TextBox txtApp, txtExtra, logBox;
        Button btnStart, btnStop, btnPick;
        ComboBox cmbRes, cmbPump;
        CheckBox chkVsync, chkMouse, chkKeyboard, chkFull, chkPad, chkScreenOff, chkKeep, chkOwnScreen, chkFan, chkFanMax, chkLiquid, chkAuto, chkStatus, chkFanLocked, chkPhonePads, chkBypass, chkVpad, chkGameAudio;
        ComboBox cmbTrigLeft, cmbTrigRight;
        TextBlock lblTrigLeft, lblTrigRight;
        Button btnSrvStatus, btnFixMenus, btnWifi;
        CheckBox chkPerf;
        ComboBox cmbPerfMode;
        NumericUpDown numFps, numBitrate;
        Border grpDisplay, grpCool, grpServer, grpCooler;
        CheckBox chkCooler, chkCoolerPower;
        RadioButton radCoolerSmart, radCoolerFixed;
        NumericUpDown numCoolerLevel;
        bool coolerTicked;                  // last seen state of chkCooler (UI thread only)
        TextBlock lblStatus, lblPump, lblNote;
        DispatcherTimer statusTimer;
        PadReader pad;                      // game controllers for the panel itself (UI thread only)
        DispatcherTimer padTimer;
        long padRepeatAt;                   // when a held direction repeats next (UI thread only)
        bool padSaid;
        bool padStopFired;                  // the Stop hold was acted on and the buttons are still down (UI thread only)
        bool padTyping;                     // Steam's on-screen keyboard is open for a text box: the controller belongs to it (UI thread only)
        static readonly bool padDebug = Environment.GetEnvironmentVariable("REDCAST_PAD_DEBUG") == "1";   // log every press (for finding faults)
        readonly List<PosixSignalRegistration> signals = new List<PosixSignalRegistration>();

        const string NotAvailable = "not available on this phone";
        const string CouldNotRead = "could not read the phone (check the USB connection; it is read again on Start)";
        const string NotReadYet = "phone not read yet (connect it; it is read again on Start)";

        public PlayWindow(string dir, string adbPath, string scrcpyPath, List<string> unknownArgs)
        {
            this.dir = dir;
            this.adbPath = adbPath;
            this.scrcpyPath = scrcpyPath;
            string settingsDir = SettingsDir();
            settingsPath = Path.Combine(settingsDir, "settings.txt");
            restorePath = Path.Combine(settingsDir, "restore.txt");
            serverPath = Path.Combine(dir, "scrcpy-server-redcast");
            // scrcpy's own server, next to the real scrcpy program (the one in PATH is usually a link to it).
            string realScrcpy = scrcpyPath;
            try { FileSystemInfo t = File.ResolveLinkTarget(scrcpyPath, true); if (t != null) realScrcpy = t.FullName; } catch { }
            stockServerPath = Path.Combine(Path.GetDirectoryName(realScrcpy) ?? "", "scrcpy-server");
            BuildUi();
            PlayOptions o = new PlayOptions();
            try { if (File.Exists(settingsPath)) o = Logic.TextToOptions(File.ReadAllText(settingsPath)); }
            catch (Exception ex) { Log("could not read " + settingsPath + ": " + ex.Message); }
            ShowOptions(o);
            if (!string.IsNullOrWhiteSpace(App.AppFromArg)) txtApp.Text = App.AppFromArg.Trim();
            ApplyCooling(new string[] { "", "", "", "", "" }, false);
            foreach (string a in unknownArgs) Log("ignored argument: " + a);
            try
            {
                if (File.Exists(restorePath))
                {
                    string restoreText = File.ReadAllText(restorePath);
                    remembered = Logic.TextToRestore(restoreText);
                    rememberedId = Logic.RestoreSerial(restoreText);
                    if (remembered != null) Log("found cooling values from an unfinished session, restoring");
                    else File.Delete(restorePath);
                }
            }
            catch (Exception ex) { Log("could not read " + restorePath + ": " + ex.Message); }

            Thread worker = new Thread(WorkerLoop);
            worker.IsBackground = true; worker.Name = "adb worker";
            worker.Start();

            Opened += delegate
            {
                StartPad();
                Log("scrcpy: " + scrcpyPath);
                Log("adb: " + adbPath);
                work.Add(delegate
                {
                    bool scrcpyUp = ProcessRunning("scrcpy");   // detect only, never touched
                    SelectPhone(false);
                    string st = FirstLine(Adb("get-state"));
                    bool ready = st == "device", bad = false;
                    string[] v = ready ? ReadCooling(out bad) : null;
                    if (remembered != null)
                    {
                        if (scrcpyUp) Log("a scrcpy is still running: cooling restore postponed");
                        else if (RestoreCooling() && ready) v = ReadCooling(out bad);
                    }
                    if (ready)
                    {
                        // Leftover server config from an earlier session (crash): remove it once when no scrcpy is using it.
                        if (!scrcpyUp && Logic.UseRedCastServer(ServerInstalled(), kind))
                        {
                            string rm = Adb(Logic.ConfRemoveCommand).Trim();
                            if (rm.Length > 0) Log("server options file NOT removed (adb: " + FirstLine(rm) + ")");
                        }
                        UI(delegate { ApplyCooling(v, true, bad); });
                        if (!bad) Log(kind == PhoneKind.Other ? "phone found; not a RedMagic, so the RedMagic-only options are off" : "phone found, cooling settings read");
                    }
                    else if (st.IndexOf("more than one", StringComparison.Ordinal) < 0) Log("no phone ready (adb: " + st + "); cooling controls stay off until a game starts");
                    // --start (a launcher entry for one game): Start by itself, with the saved settings.
                    if (App.AutoStart) UI(delegate { if (!closing) { autoRun = true; Log("started with --start: starting the game"); OnStart(); } });
                });
            };
            Closing += OnWindowClosing;
            Closed += delegate { windowGone = true; if (pad != null) pad.Stop(); if (padTimer != null) padTimer.Stop(); };

            // Closing the terminal or logging out: close the panel the normal way (Stop, restore cooling), no questions.
            foreach (PosixSignal sig in new PosixSignal[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP })
            {
                signals.Add(PosixSignalRegistration.Create(sig, delegate(PosixSignalContext ctx)
                {
                    ctx.Cancel = true;
                    keepGameRun = true;   // no "Stop closes the game?" question: nobody is there to answer it
                    UI(delegate { Close(); });
                }));
            }
        }

        // ---------------- UI ----------------
        void BuildUi()
        {
            Title = "RedCast Play";
            Width = 470;
            SizeToContent = SizeToContent.Height;
            CanResize = false;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            StackPanel root = new StackPanel { Margin = new Thickness(10), Spacing = 8 };

            StackPanel game;
            Border grpGame = Group(root, "Game", out game);
            game.Children.Add(Lbl("App name (start of the name is enough)"));
            txtApp = new TextBox { Width = 190 };
            btnPick = new Button { Content = "Pick..." };
            Tip(btnPick, "Choose the game from the apps installed on the phone.");
            btnPick.Click += delegate { OnPick(); };
            btnStart = new Button { Content = "Start", MinWidth = 70, HorizontalContentAlignment = HorizontalAlignment.Center };
            btnStop = new Button { Content = "Stop", MinWidth = 70, HorizontalContentAlignment = HorizontalAlignment.Center, IsEnabled = false };
            btnStart.Click += delegate { OnStart(); };
            btnStop.Click += delegate { OnStop(); };
            game.Children.Add(Row(txtApp, btnPick, btnStart, btnStop));

            StackPanel display;
            grpDisplay = Group(root, "Display", out display);
            cmbRes = Combo(Logic.Resolutions, 120);
            chkFull = Chk("Fullscreen");
            display.Children.Add(Row(Lbl("Resolution"), cmbRes, chkFull));
            chkPad = Chk("PC gamepad (DualSense, Xbox...)");
            chkScreenOff = Chk("Phone screen off while playing");
            chkKeep = Chk("Keep the game open on the phone after Stop");
            Tip(chkKeep, "Off: scrcpy closes the game when the stream stops. On: the game moves to the phone's screen at Stop; some games (Warframe) restart themselves when moved.");
            chkOwnScreen = Chk("Play on the phone's own screen (Stop leaves the game exactly as it is)");
            Tip(chkOwnScreen, "Shows the phone's own screen instead of a separate game screen. The game is never moved, so you can press Stop and keep playing on the phone. The picture has the phone's shape (black bars), and the resolution setting is not used.");
            chkOwnScreen.IsCheckedChanged += delegate { UpdateOwnScreenEnabled(); };
            chkMouse = Chk("Lock the mouse to the game window (Left Alt releases it)");
            Tip(chkMouse, "The game gets a real mouse, like RedCast v1. Click into the game window to grab the mouse; press Left Alt to let go.");
            chkKeyboard = Chk("Real keyboard for the game (key presses can't land on the phone)");
            Tip(chkKeyboard, "The game gets its own virtual keyboard tied to the game screen. Off: scrcpy types like the system, and if the phone's own screen grabs focus, keys can land there.");
            chkVsync = Chk("Sync the picture to the monitor (no tearing, adds up to one frame of delay)");
            Tip(chkVsync, "Off: lowest delay, but a horizontal tear line can appear while the picture moves.");
            foreach (Control c in new Control[] { chkPad, chkScreenOff, chkKeep, chkOwnScreen, chkMouse, chkKeyboard, chkVsync }) display.Children.Add(c);
            numFps = Num(0, 240);
            Tip(numFps, "0 = no limit");
            numBitrate = Num(1, 200);
            display.Children.Add(Row(Lbl("Max fps"), numFps, Lbl("Bitrate Mbit/s"), numBitrate));
            txtExtra = new TextBox { Width = 270 };
            display.Children.Add(Row(Lbl("Extra scrcpy options"), txtExtra));

            StackPanel cool;
            grpCool = Group(root, "Cooling", out cool);
            chkFan = Chk("Fan");
            chkFanMax = Chk("Fan at maximum");
            cool.Children.Add(Row(chkFan, chkFanMax));
            chkLiquid = Chk("Liquid cooling");
            lblPump = Lbl("Pump speed");
            cmbPump = Combo(Logic.PumpSpeeds, 100);
            cool.Children.Add(Row(chkLiquid, lblPump, cmbPump));
            chkAuto = Chk("Cooling on while a game runs, restore after");
            chkBypass = Chk("Charge bypass (power the phone directly, battery rests)");
            Tip(chkBypass, "Works only while a charger is connected and the battery is above 20 %.");
            cool.Children.Add(chkAuto);
            cool.Children.Add(chkBypass);
            chkBypass.IsCheckedChanged += delegate
            {
                if (updatingUi) return;
                try
                {
                    SaveSettings();     // saved preference, applied at Start; also written to the phone right away
                    bool on = chkBypass.IsChecked == true;
                    work.Add(delegate { ToggleBypass(on); });
                }
                catch (Exception ex) { Log("charge bypass: " + ex.Message); }
            };
            chkFan.IsCheckedChanged += delegate { if (!updatingUi) { bool on = chkFan.IsChecked == true; work.Add(delegate { Put(0, on ? "1" : "0", "fan " + (on ? "on" : "off")); }); } };
            chkFanMax.IsCheckedChanged += delegate
            {
                if (updatingUi) return;
                SaveSettings();     // always a saved preference; the phone is only written while a game from this panel runs
                if (!IsRunning() && !starting) return;   // while starting the item is queued behind StartSequence and re-checks
                bool on = chkFanMax.IsChecked == true;
                work.Add(delegate { FanModeDuringGame(on); });
            };
            chkLiquid.IsCheckedChanged += delegate { if (!updatingUi) { bool on = chkLiquid.IsChecked == true; work.Add(delegate { Put(2, on ? "1" : "0", "liquid cooling " + (on ? "on" : "off")); }); } };
            cmbPump.SelectionChanged += delegate
            {
                if (updatingUi || cmbPump.SelectedIndex < 0) return;
                string sp = (string)cmbPump.SelectedItem;
                work.Add(delegate { Put(3, sp, "pump speed " + sp); });
            };

            // RedCast server options. These stay enabled while a game runs (grpDisplay is the one that locks).
            StackPanel server;
            grpServer = Group(root, "RedCast server", out server);
            chkFanLocked = Chk("Keep the fan running while the phone is locked");
            chkPhonePads = Chk("Controllers connected to the phone play the game");
            chkVpad = Chk("Shoulder triggers act as gamepad buttons");
            Tip(chkVpad, "Creates a gamepad on the game screen. The triggers only react while a game session runs.");
            chkGameAudio = Chk("Only the game's sound on this PC (other phone sounds stay on the phone)");
            Tip(chkGameAudio, "Notifications, calls and other apps keep playing on the phone; only the game started here is heard on the PC. Applies at the next Start. The first Start of a game reads the phone's app list once, which takes a few seconds.");
            lblTrigLeft = Lbl("Left");
            cmbTrigLeft = Combo(Logic.Triggers, 95);
            lblTrigRight = Lbl("Right");
            cmbTrigRight = Combo(Logic.Triggers, 95);
            btnSrvStatus = new Button { Content = "Server status" };
            chkPerf = Chk("Performance mode for the game");
            Tip(chkPerf, "Makes the phone treat the game on the game screen like a cast game, so its performance mode applies. A RedMagic cast that is already running is left alone.");
            cmbPerfMode = Combo(new string[] { "Game's own setting", "Eco", "Balance", "Rise", "Diablo (not supported yet)" }, 190);   // same order as Logic.PerfModes; the server treats diablo as "game" for now
            TextBlock lblNoServer = Lbl("Needs scrcpy-server-redcast next to RedCast Play (not installed)");
            lblNoServer.Foreground = Brushes.Gray;
            server.Children.Add(lblNoServer);
            server.Children.Add(chkFanLocked);
            server.Children.Add(chkPhonePads);
            server.Children.Add(chkVpad);
            StackPanel trigRow = Row(lblTrigLeft, cmbTrigLeft, lblTrigRight, cmbTrigRight, btnSrvStatus);
            trigRow.Margin = new Thickness(18, 0, 0, 0);
            server.Children.Add(trigRow);
            server.Children.Add(Row(chkPerf, cmbPerfMode));
            server.Children.Add(chkGameAudio);
            bool serverThere = ServerInstalled();
            foreach (Control c in new Control[] { chkFanLocked, chkPhonePads, btnSrvStatus, chkVpad, cmbTrigLeft, cmbTrigRight, lblTrigLeft, lblTrigRight, chkPerf, cmbPerfMode })
                c.IsVisible = serverThere;
            lblNoServer.IsVisible = !serverThere;
            EventHandler<EventArgs> serverChanged = delegate
            {
                if (updatingUi) return;
                try
                {
                    UpdateTrigEnabled();
                    UpdatePerfEnabled();
                    SaveSettings();     // always a saved preference; the phone is only written while a game from this panel runs
                    UpdateNote();
                    if (!IsRunning() && !starting) return;   // while starting the item is queued behind StartSequence and re-checks
                    PlayOptions so = ReadOptions();
                    work.Add(delegate { if (IsRunning()) WriteServerConf(so); });
                }
                catch (Exception ex) { Log("server options: " + ex.Message); }
            };
            chkFanLocked.IsCheckedChanged += delegate(object s, Avalonia.Interactivity.RoutedEventArgs e) { serverChanged(s, e); };
            chkPhonePads.IsCheckedChanged += delegate(object s, Avalonia.Interactivity.RoutedEventArgs e) { serverChanged(s, e); };
            chkVpad.IsCheckedChanged += delegate(object s, Avalonia.Interactivity.RoutedEventArgs e) { serverChanged(s, e); };
            cmbTrigLeft.SelectionChanged += delegate(object s, SelectionChangedEventArgs e) { serverChanged(s, e); };
            cmbTrigRight.SelectionChanged += delegate(object s, SelectionChangedEventArgs e) { serverChanged(s, e); };
            chkPerf.IsCheckedChanged += delegate(object s, Avalonia.Interactivity.RoutedEventArgs e) { serverChanged(s, e); };
            cmbPerfMode.SelectionChanged += delegate(object s, SelectionChangedEventArgs e) { serverChanged(s, e); };
            btnSrvStatus.Click += delegate
            {
                if (srvStatusPending || closing) return;
                srvStatusPending = true;
                work.Add(delegate
                {
                    try { ReadServerStatus(); }
                    finally { srvStatusPending = false; }
                });
            };

            // Clip-on cooler options: same enable/hide rules as the RedCast server group (it needs the same server file).
            StackPanel cooler;
            grpCooler = Group(root, "Clip-on cooler", out cooler);
            chkCooler = Chk("Control the clip-on cooler");
            chkCoolerPower = Chk("Cooler on");
            radCoolerSmart = new RadioButton { Content = "Smart (follows phone temperature)", GroupName = "coolerMode" };
            radCoolerFixed = new RadioButton { Content = "Fixed level", GroupName = "coolerMode" };
            numCoolerLevel = Num(0, Logic.CoolerMaxLevel);
            numCoolerLevel.Value = Logic.CoolerMaxLevel;
            TextBlock lblCoolerNote = new TextBlock
            {
                Text = "Pair and connect the cooler in its own app first. After a phone restart, open any game on the phone screen once.",
                TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, FontSize = 11
            };
            TextBlock lblNoCooler = Lbl("Needs scrcpy-server-redcast next to RedCast Play (not installed)");
            lblNoCooler.Foreground = Brushes.Gray;
            cooler.Children.Add(lblNoCooler);
            cooler.Children.Add(Row(chkCooler, chkCoolerPower));
            cooler.Children.Add(radCoolerSmart);
            cooler.Children.Add(Row(radCoolerFixed, numCoolerLevel));
            cooler.Children.Add(lblCoolerNote);
            foreach (Control c in new Control[] { chkCooler, chkCoolerPower, radCoolerSmart, radCoolerFixed, numCoolerLevel, lblCoolerNote })
                c.IsVisible = serverThere;
            lblNoCooler.IsVisible = !serverThere;
            radCoolerSmart.IsChecked = true;
            UpdateCoolerEnabled();
            EventHandler<EventArgs> coolerChanged = delegate(object sender, EventArgs ev)
            {
                if (updatingUi) return;
                try
                {
                    RadioButton rb = sender as RadioButton;
                    if (rb != null && rb.IsChecked != true) return;      // a radio pair fires twice: react to the one that became checked
                    UpdateCoolerEnabled();
                    SaveSettings();
                    bool justTicked = chkCooler.IsChecked == true && !coolerTicked;
                    coolerTicked = chkCooler.IsChecked == true;
                    if (!IsRunning() && !starting) return;      // while starting the item is queued behind StartSequence and re-checks
                    PlayOptions co = ReadOptions();
                    work.Add(delegate
                    {
                        if (!IsRunning()) return;
                        if (justTicked) StartCoolerService();
                        WriteServerConf(co);
                    });
                }
                catch (Exception ex) { Log("cooler options: " + ex.Message); }
            };
            chkCooler.IsCheckedChanged += delegate(object s, Avalonia.Interactivity.RoutedEventArgs e) { coolerChanged(s, e); };
            chkCoolerPower.IsCheckedChanged += delegate(object s, Avalonia.Interactivity.RoutedEventArgs e) { coolerChanged(s, e); };
            radCoolerSmart.IsCheckedChanged += delegate(object s, Avalonia.Interactivity.RoutedEventArgs e) { coolerChanged(s, e); };
            radCoolerFixed.IsCheckedChanged += delegate(object s, Avalonia.Interactivity.RoutedEventArgs e) { coolerChanged(s, e); };
            numCoolerLevel.ValueChanged += delegate(object s, NumericUpDownValueChangedEventArgs e) { coolerChanged(s, e); };

            lblNote = new TextBlock { Text = "Note: the phone's fan stops while the phone is locked.", Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(4, 0, 0, 0) };
            root.Children.Add(lblNote);

            btnFixMenus = new Button { Content = "Fix invisible phone menus" };
            Tip(btnFixMenus, "Restarts the phone's system UI. Use it when the power menu freezes the phone or the Game Cube opens but stays invisible (a phone fault seen after sessions). The panel also checks for this when a game stops.");
            btnFixMenus.Click += delegate { OnFixMenus(); };
            btnWifi = new Button { Content = "Phone over Wi-Fi..." };
            Tip(btnWifi, "Connect the phone without the cable: switch a plugged-in phone to Wi-Fi, connect again to the last address, or pair with a code. The cable gives the steadier picture.");
            btnWifi.Click += delegate { OnWifi(); };
            root.Children.Add(Row(btnFixMenus, btnWifi));
            chkStatus = Chk("Show phone status");
            lblStatus = new TextBlock { Text = "Phone status: off", Margin = new Thickness(4, 0, 0, 0) };
            root.Children.Add(chkStatus);
            root.Children.Add(lblStatus);
            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            statusTimer.Tick += delegate { PollStatus(); };
            chkStatus.IsCheckedChanged += delegate
            {
                if (chkStatus.IsChecked == true) { lblStatus.Text = "Phone status: reading..."; statusTimer.Start(); PollStatus(); }
                else { statusTimer.Stop(); lblStatus.Text = "Phone status: off"; }
            };

            root.Children.Add(new TextBlock
            {
                Text = "Gamepad: d-pad or left stick moves, Cross / A presses, Circle / B goes back. Cross / A on a text box opens Steam's keyboard. While a game runs only one thing works: hold Create + Options (View + Menu) for two seconds to Stop.",
                Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 0, 0, 0)
            });

            logBox = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 170,
                FontFamily = new FontFamily("monospace"), FontSize = 11
            };
            ScrollViewer.SetVerticalScrollBarVisibility(logBox, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
            root.Children.Add(logBox);

            Content = new ScrollViewer { Content = root, MaxHeight = 1040 };
        }

        bool ServerInstalled()
        {
            try { return File.Exists(serverPath); } catch { return false; }
        }

        // The two trigger lists are usable only while the trigger checkbox is ticked.
        void UpdateTrigEnabled()
        {
            bool on = chkVpad.IsChecked == true;
            cmbTrigLeft.IsEnabled = on; cmbTrigRight.IsEnabled = on;
            lblTrigLeft.IsEnabled = on; lblTrigRight.IsEnabled = on;
            lblTrigLeft.Opacity = on ? 1 : 0.5; lblTrigRight.Opacity = on ? 1 : 0.5;
        }

        // The performance-mode list is usable only while its checkbox is ticked.
        void UpdatePerfEnabled()
        {
            cmbPerfMode.IsEnabled = chkPerf.IsChecked == true;
        }

        // The other cooler controls work only while cooler control is ticked; the level box only in fixed mode.
        void UpdateCoolerEnabled()
        {
            bool on = chkCooler.IsChecked == true;
            chkCoolerPower.IsEnabled = on;
            radCoolerSmart.IsEnabled = on;
            radCoolerFixed.IsEnabled = on;
            numCoolerLevel.IsEnabled = on && radCoolerFixed.IsChecked == true;
        }

        // The fan note is shown only when the fan will stop on lock: no RedCast server, or "keep the fan running" unticked.
        // With the phone's own screen there is no separate screen to size or to keep: those two only grey out, their values stay.
        void UpdateOwnScreenEnabled()
        {
            bool own = On(chkOwnScreen);
            cmbRes.IsEnabled = !own;
            chkKeep.IsEnabled = !own;
        }

        void UpdateNote()
        {
            lblNote.IsVisible = kind != PhoneKind.Other && (!ServerInstalled() || chkFanLocked.IsChecked != true);
        }

        // The RedMagic-only groups. Only whether they can be used follows the phone, never their ticks: SaveSettings() stores the ticks.
        void UpdatePhoneKindUi()
        {
            bool other = kind == PhoneKind.Other;
            string suffix = other ? " (RedMagic phones only)" : "";
            SetGroupTitle(grpCool, "Cooling" + suffix);
            SetGroupTitle(grpServer, "RedCast server" + suffix);
            SetGroupTitle(grpCooler, "Clip-on cooler" + suffix);
            SetAvailable(chkFanMax, !other);
            SetAvailable(chkAuto, !other);
            bool serverUsable = Logic.UseRedCastServer(ServerInstalled(), kind) && !closing;
            grpServer.IsEnabled = serverUsable;
            grpCooler.IsEnabled = serverUsable;
            grpCool.IsEnabled = !closing;
            UpdateNote();
            UpdateFixMenusEnabled();
        }

        static void SetGroupTitle(Border group, string text)
        {
            ((TextBlock)((StackPanel)group.Child).Children[0]).Text = text;
        }

        // The system UI restart is a RedMagic fix: off for other phones, and never while a game from this panel runs.
        void UpdateFixMenusEnabled()
        {
            btnFixMenus.IsEnabled = !IsRunning() && !starting && !closing && !fixMenusPending && kind != PhoneKind.Other;
            // Switching to Wi-Fi restarts the phone's adb service, which would cut a running game off.
            btnWifi.IsEnabled = !IsRunning() && !starting && !closing && !picking;
        }

        static string SettingsDir()
        {
            // ~/.config/RedCastPlay (Windows: %AppData%\RedCastPlay)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RedCastPlay");
        }

        // ---- small builders (Windows Forms placed controls by pixel; here they flow in rows) ----
        static Border Group(StackPanel root, string text, out StackPanel body)
        {
            body = new StackPanel { Spacing = 4 };
            StackPanel inner = new StackPanel { Spacing = 6 };
            inner.Children.Add(new TextBlock { Text = text, FontWeight = FontWeight.SemiBold });
            inner.Children.Add(body);
            Border b = new Border
            {
                BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(70, 128, 128, 128)),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 8), Child = inner
            };
            root.Children.Add(b);
            return b;
        }
        static StackPanel Row(params Control[] items)
        {
            StackPanel r = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (Control c in items) { c.VerticalAlignment = VerticalAlignment.Center; r.Children.Add(c); }
            return r;
        }
        static TextBlock Lbl(string text) { return new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }; }
        static CheckBox Chk(string text) { return new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 400 } }; }
        static ComboBox Combo(string[] items, double width) { return new ComboBox { ItemsSource = items, Width = width }; }
        static NumericUpDown Num(int min, int max)
        {
            return new NumericUpDown { Minimum = min, Maximum = max, Increment = 1, FormatString = "0", Width = 120, Value = min };
        }
        static void Tip(Control c, string text) { ToolTip.SetTip(c, text); }
        static bool On(CheckBox c) { return c.IsChecked == true; }
        static int Val(NumericUpDown n) { return (int)(n.Value ?? n.Minimum); }
        static decimal Clamp(NumericUpDown n, int v) { return Math.Max(n.Minimum, Math.Min(n.Maximum, v)); }

        void ShowOptions(PlayOptions o)
        {
            txtApp.Text = o.AppName;
            int i = Array.IndexOf(Logic.Resolutions, o.Resolution);
            cmbRes.SelectedIndex = i < 0 ? 0 : i;
            chkFull.IsChecked = o.Fullscreen;
            chkPad.IsChecked = o.Gamepad;
            chkScreenOff.IsChecked = o.ScreenOff;
            numFps.Value = Clamp(numFps, o.MaxFps);
            numBitrate.Value = Clamp(numBitrate, o.BitrateMbit);
            txtExtra.Text = o.Extra;
            chkAuto.IsChecked = o.AutoCooling;
            chkKeep.IsChecked = o.KeepGame;
            chkOwnScreen.IsChecked = o.OwnScreen;
            UpdateOwnScreenEnabled();
            chkMouse.IsChecked = o.MouseLock;
            chkKeyboard.IsChecked = o.KeyboardUhid;
            chkVsync.IsChecked = o.Vsync;
            bool was = updatingUi;
            updatingUi = true;
            try
            {
                chkFanMax.IsChecked = o.FanMax; chkFanLocked.IsChecked = o.FanLocked; chkPhonePads.IsChecked = o.PhonePads; chkBypass.IsChecked = o.ChargeBypass;
                chkVpad.IsChecked = o.Vpad;
                chkGameAudio.IsChecked = o.GameAudio;
                int tl = Array.IndexOf(Logic.Triggers, o.TrigLeft), tr = Array.IndexOf(Logic.Triggers, o.TrigRight);
                cmbTrigLeft.SelectedIndex = tl < 0 ? Array.IndexOf(Logic.Triggers, "LT") : tl;
                cmbTrigRight.SelectedIndex = tr < 0 ? Array.IndexOf(Logic.Triggers, "RT") : tr;
                chkPerf.IsChecked = o.Perf;
                int pm = Array.IndexOf(Logic.PerfModes, Logic.SafePerfMode(o.PerfMode));
                cmbPerfMode.SelectedIndex = pm < 0 ? 0 : pm;
                chkCooler.IsChecked = o.Cooler;
                chkCoolerPower.IsChecked = o.CoolerPower;
                if (o.CoolerMode == "fixed") radCoolerFixed.IsChecked = true; else radCoolerSmart.IsChecked = true;
                numCoolerLevel.Value = Clamp(numCoolerLevel, Logic.ClampCoolerLevel(o.CoolerLevel));
            }
            finally { updatingUi = was; }
            coolerTicked = On(chkCooler);
            UpdateCoolerEnabled();
            UpdateTrigEnabled();
            UpdatePerfEnabled();
            UpdateNote();
        }

        PlayOptions ReadOptions()
        {
            PlayOptions o = new PlayOptions();
            o.AppName = (txtApp.Text ?? "").Trim();
            o.Resolution = cmbRes.SelectedItem == null ? Logic.Resolutions[0] : (string)cmbRes.SelectedItem;
            o.Fullscreen = On(chkFull);
            o.Gamepad = On(chkPad);
            o.ScreenOff = On(chkScreenOff);
            o.MaxFps = Val(numFps);
            o.BitrateMbit = Val(numBitrate);
            o.Extra = (txtExtra.Text ?? "").Trim();
            o.AutoCooling = On(chkAuto);
            o.KeepGame = On(chkKeep);
            o.OwnScreen = On(chkOwnScreen);
            o.MouseLock = On(chkMouse);
            o.KeyboardUhid = On(chkKeyboard);
            o.Vsync = On(chkVsync);
            o.FanMax = On(chkFanMax);
            o.FanLocked = On(chkFanLocked);
            o.PhonePads = On(chkPhonePads);
            o.ChargeBypass = On(chkBypass);
            o.Vpad = On(chkVpad);
            o.GameAudio = On(chkGameAudio);
            o.TrigLeft = cmbTrigLeft.SelectedItem == null ? "LT" : Logic.SafeTrigger((string)cmbTrigLeft.SelectedItem);
            o.TrigRight = cmbTrigRight.SelectedItem == null ? "RT" : Logic.SafeTrigger((string)cmbTrigRight.SelectedItem);
            o.Perf = On(chkPerf);
            o.PerfMode = cmbPerfMode.SelectedIndex < 0 ? "game" : Logic.PerfModes[cmbPerfMode.SelectedIndex];
            o.Cooler = On(chkCooler);
            o.CoolerPower = On(chkCoolerPower);
            o.CoolerMode = radCoolerFixed.IsChecked == true ? "fixed" : "smart";
            o.CoolerLevel = Logic.ClampCoolerLevel(Val(numCoolerLevel));
            return o;
        }

        void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
                File.WriteAllText(settingsPath, Logic.OptionsToText(ReadOptions()), new UTF8Encoding(false));
            }
            catch (Exception ex) { Log("could not save settings: " + ex.Message); }
        }

        // v = values of Logic.CoolKeys; read = false before the phone was ever read.
        void ApplyCooling(string[] v, bool read) { ApplyCooling(v, read, false); }

        // failed = the read itself failed (adb error or timeout), as opposed to a read that returned nothing for a key.
        void ApplyCooling(string[] v, bool read, bool failed)
        {
            if (read) { coolingRead = true; coolingFailed = failed; }
            updatingUi = true;
            try
            {
                SetAvailable(chkFan, Logic.Has(v[0]));
                chkFan.IsChecked = Logic.IsOn(v[0]);
                SetAvailable(chkLiquid, Logic.Has(v[2]));
                chkLiquid.IsChecked = Logic.IsOn(v[2]);
                SetAvailable(cmbPump, Logic.Has(v[3]));
                lblPump.Opacity = cmbPump.IsEnabled ? 1 : 0.5;
                cmbPump.SelectedIndex = Array.IndexOf(Logic.PumpSpeeds, v[3].Trim());
                // The box is the saved preference: only its availability follows the phone, never its tick.
                SetAvailable(chkBypass, v.Length > Logic.BypassIndex && Logic.Has(v[Logic.BypassIndex]));
                UpdatePhoneKindUi();
            }
            finally { updatingUi = false; }
        }

        // Disabled controls keep their normal tooltip; an unavailable one shows why instead.
        readonly Dictionary<Control, object> normalTips = new Dictionary<Control, object>();
        void SetAvailable(Control c, bool available)
        {
            if (!normalTips.ContainsKey(c)) normalTips[c] = ToolTip.GetTip(c);
            c.IsEnabled = available;
            ToolTip.SetTip(c, available ? normalTips[c] : (coolingFailed ? CouldNotRead : (coolingRead ? NotAvailable : NotReadYet)));
            ToolTip.SetShowOnDisabled(c, true);
        }

        void SetRunningUi()
        {
            bool running = IsRunning();
            btnStart.IsEnabled = !running && !starting && !closing && !picking;
            btnStop.IsEnabled = running && !closing;
            btnPick.IsEnabled = !running && !starting && !closing && !picking;
            grpDisplay.IsEnabled = !running && !starting;
            txtApp.IsEnabled = !running && !starting;
            if (closing)
            {
                UpdatePhoneKindUi();
                btnSrvStatus.IsEnabled = false;
            }
            UpdateFixMenusEnabled();
        }

        void Log(string line)
        {
            string text = DateTime.Now.ToString("HH:mm:ss") + "  " + line;
            Console.WriteLine(text);   // also in the terminal, so nothing is lost when the window is gone
            if (!Dispatcher.UIThread.CheckAccess())
            {
                // Off the UI thread: when the window is gone the line is dropped instead of touching controls.
                if (windowGone) return;
                UI(delegate { AppendLog(text); });
                return;
            }
            AppendLog(text);
        }

        void AppendLog(string text)
        {
            if (logBox == null || windowGone) return;
            logLines.Add(text);
            if (logLines.Count > 250) logLines.RemoveRange(0, logLines.Count - 200);
            logBox.Text = string.Join("\n", logLines);
            logBox.CaretIndex = logBox.Text.Length;   // keeps the newest line in view
        }

        void UI(Action a)
        {
            if (windowGone) return;
            Dispatcher.UIThread.Post(delegate { if (!windowGone) a(); });
        }

        void Warn(string message)
        {
            Log(message);
            UI(delegate { var _ = Dialogs.Message(this, message, true, false); });
        }

        // ---------------- Start / Stop / Close ----------------
        async void OnStart()
        {
            if (starting || IsRunning() || picking)
            {
                await Dialogs.Message(this, "scrcpy is already running from this panel.", false, false);
                return;
            }
            PlayOptions o = ReadOptions();
            string why = Logic.CheckAppName(o.AppName);
            if (why != null) { await Dialogs.Message(this, why, true, false); return; }
            string badExtra = Logic.CheckExtra(o.Extra);
            if (badExtra != null) { await Dialogs.Message(this, badExtra, true, false); return; }
            SaveSettings();
            keepGameRun = o.KeepGame || o.OwnScreen;   // on the phone's own screen Stop never closes the game
            starting = true;
            SetRunningUi();
            work.Add(delegate
            {
                try { StartSequence(o); }
                finally { UI(delegate { starting = false; SetRunningUi(); }); }
            });
        }

        // Worker thread.
        void StartSequence(PlayOptions o)
        {
            string other = OtherCastRunning();
            if (other != null) { Warn(other + " Only one cast program at a time: close it first."); return; }
            if (!SelectPhone(true)) { Log("start cancelled: no phone chosen"); return; }
            string st = FirstLine(Adb("get-state"));
            if (st != "device") { Warn("No phone ready over adb (adb says: " + st + "). Connect the phone by USB and allow USB debugging, or switch on Wireless debugging on the phone and use \"Phone over Wi-Fi...\"."); return; }

            bool badRead;
            string[] v = ReadCooling(out badRead);
            // Retry an earlier restore that did not complete; the values it wrote are the ones to remember now.
            if (remembered != null && RestoreCooling()) v = ReadCooling(out badRead);
            startValues = (string[])v.Clone();
            UI(delegate { ApplyCooling(v, true, badRead); });
            if (kind == PhoneKind.Other) Log("not a RedMagic phone: cooling, charge bypass and the RedCast server are skipped");
            else if ((o.AutoCooling || o.ChargeBypass) && !CanRemember()) Log("cooling left alone: another phone's cooling values still wait to be restored");
            else if (o.AutoCooling || o.ChargeBypass)
            {
                // Keys Start will change: fan on, liquid cooling on, the fan mode only when "Fan at maximum" is ticked
                // (all three only with auto cooling), and charge bypass whenever it is ticked.
                bool[] change = new bool[Logic.CoolKeys.Length];
                change[0] = o.AutoCooling && CanChange(v[0]);
                change[2] = o.AutoCooling && CanChange(v[2]);
                change[1] = o.AutoCooling && o.FanMax && CanChange(v[1]);
                change[Logic.BypassIndex] = o.ChargeBypass && CanChange(v[Logic.BypassIndex]);
                if (o.ChargeBypass && !change[Logic.BypassIndex]) Log("charge bypass not available on this phone");
                StartRemembering();
                bool any = false;
                for (int i = 0; i < change.Length; i++)
                {
                    // Values that are already remembered (failed earlier restore) are never overwritten with the current phone values.
                    if (change[i] && remembered[i] == null) remembered[i] = v[i].Trim();
                    if (remembered[i] != null) any = true;
                }
                if (!any) remembered = null;
                SaveRestoreFile();      // on disk before the first change
                if (remembered != null) Log("cooling remembered: " + Describe(remembered));
                if (change[0]) Put(0, "1", "fan on (game)");
                if (change[1]) Put(1, "0", "fan at maximum (game)");
                if (change[2]) Put(2, "1", "liquid cooling on (game)");
                if (change[Logic.BypassIndex]) WriteBypass(true);
                bool badNow;
                string[] now = ReadCooling(out badNow);
                UI(delegate { ApplyCooling(now, true, badNow); });
            }
            if (closing) { RestoreCooling(); return; }

            if (Logic.UseRedCastServer(ServerInstalled(), kind))
            {
                if (o.Cooler) StartCoolerService();     // before the config, so the phone side can reach the cooler service
                o.AudioUid = -1;
                if (o.GameAudio)
                {
                    if (Logic.ExtraHasAudio(o.Extra)) Log("only the game's sound: off for this run, the Extra options choose the sound");
                    else o.AudioUid = FindGameUid(o.AppName);
                }
                if (closing) { RestoreCooling(); return; }
                runAudioUid = o.AudioUid;
                if (!WriteServerConf(o)) { o.AudioUid = -1; runAudioUid = -1; }   // a failure is logged, the launch goes on (with all sound)
            }

            // The window may have been closed while the steps above ran: do not launch, undo what was done.
            if (closing) { RestoreCooling(); RemoveServerConf(); return; }

            string args = Logic.BuildScrcpyArgs(o);
            if (o.MouseLock && Logic.ExtraHasMouse(o.Extra)) Log("mouse mode taken from Extra options");
            if (o.KeyboardUhid && Logic.ExtraHasKeyboard(o.Extra)) Log("keyboard mode taken from Extra options");
            Log("picture sync to monitor: " + (Logic.VsyncEnv(o) != null ? "on" : "off"));
            Log("starting scrcpy " + args);
            try { LaunchScrcpy(args, Logic.VsyncEnv(o)); }
            catch (Exception ex)
            {
                lock (procLock) scrcpy = null;
                Warn("scrcpy could not be started: " + ex.Message);
                RestoreCooling();
                RemoveServerConf();
                RefreshCooling();
            }
        }

        const string StopWarning = "Stopping closes the game on the phone. Unsaved progress is lost. Stop?";

        async void OnStop()
        {
            if (IsRunning() && !keepGameRun && !await Dialogs.Message(this, StopWarning, true, true)) return;
            StopNow();
        }

        // UI thread. Stop without the question (the button asked it already; the controller hold is deliberate enough).
        void StopNow()
        {
            if (!btnStop.IsEnabled) return;     // a Stop is already on its way
            btnStop.IsEnabled = false;
            work.Add(delegate
            {
                StopScrcpy();
                RestoreCooling();
                RemoveServerConf();
                RefreshCooling();
                UI(SetRunningUi);
            });
        }

        const string FixMenusQuestion = "Restart the phone's system UI?\n\nThis clears the fault where the power menu or the Game Cube opens invisibly and the phone seems frozen. The phone screen flickers once.";

        // The button. Not while a game from this panel runs: the restart would hit the running session.
        async void OnFixMenus()
        {
            if (fixMenusPending || closing || IsRunning() || starting || kind == PhoneKind.Other) return;
            fixMenusPending = true;
            SetRunningUi();
            bool yes = false;
            try { yes = await Dialogs.Message(this, FixMenusQuestion, true, true); }
            catch (Exception ex) { Log("fix menus: " + ex.Message); }
            if (!yes || closing) { fixMenusPending = false; SetRunningUi(); return; }
            work.Add(delegate
            {
                try { RestartSystemUi(true); }
                finally { fixMenusPending = false; UI(SetRunningUi); }
            });
        }

        // ---------------- phone over Wi-Fi ----------------
        string WifiPath() { return Path.Combine(SettingsDir(), "wifi.txt"); }

        // UI thread.
        async void OnWifi()
        {
            if (IsRunning() || starting || closing || picking) return;
            string last = "";
            try { if (File.Exists(WifiPath())) last = File.ReadAllText(WifiPath()).Trim(); } catch { }
            if (!Logic.IsSafeEndpoint(last)) last = "";
            try
            {
                await Dialogs.Wifi(this, last, delegate(string what, string a, string b, Action<string> done)
                {
                    work.Add(delegate
                    {
                        string text;
                        try { text = WifiAction(what, a, b); }
                        catch (Exception ex) { text = "Failed: " + ex.Message; }
                        Log("Wi-Fi: " + text);
                        UI(delegate { done(text); });
                    });
                }, delegate(Action<List<PhoneEntry>> done)
                {
                    work.Add(delegate
                    {
                        List<PhoneEntry> list = null;
                        try { list = WirelessCandidates(true); }
                        catch (Exception ex) { Log("Wi-Fi search: " + ex.Message); }
                        UI(delegate { done(list); });
                    });
                });
            }
            catch (Exception ex) { Log("Wi-Fi: " + ex.Message); }
            // Show whichever phone is there now.
            if (!closing && !IsRunning() && !starting) work.Add(delegate { SelectPhone(false); RefreshCooling(); });
        }

        // Worker thread. Returns the line shown in the window and the log.
        string WifiAction(string what, string a, string b)
        {
            if (IsRunning() || starting) return "Stop the game first.";
            if (what == "switch")
            {
                // Only a phone on the cable can be switched: its adb name is not an address.
                List<PhoneEntry> usb = ReadyPhones().FindAll(delegate(PhoneEntry e) { return !Logic.IsSafeEndpoint(e.Serial) && e.Serial.IndexOf("._adb-tls-connect.", StringComparison.Ordinal) < 0; });
                if (usb.Count == 0) return "No phone on the cable. Plug it in and allow USB debugging, or use step 2 or 3.";
                if (usb.Count > 1) return "More than one phone is on a cable. Leave only the one to switch plugged in.";
                string ip = Logic.ParseWlanAddress(Adb(Logic.WlanAddressCommand, usb[0].Serial));
                if (ip == null) return "The phone is not on Wi-Fi. Turn Wi-Fi on and join the same network as this PC.";
                string endpoint = ip + ":" + Logic.TcpipPort.ToString(CultureInfo.InvariantCulture);
                string t = Adb("tcpip " + Logic.TcpipPort.ToString(CultureInfo.InvariantCulture), usb[0].Serial).Trim();
                if (t.StartsWith("error", StringComparison.OrdinalIgnoreCase)) return "The phone did not switch (adb: " + FirstLine(t) + ").";
                string c = "";
                for (int i = 0; i < 5; i++)      // the phone's adb service needs a moment to come back
                {
                    Thread.Sleep(1500);
                    c = Adb("connect " + endpoint, null);
                    if (Logic.ConnectSucceeded(c)) break;
                }
                if (!Logic.ConnectSucceeded(c)) return "Switched, but connecting to " + endpoint + " failed (adb: " + FirstLine(c) + "). Is the PC on the same network?";
                SaveWifi(endpoint);
                return "Connected over Wi-Fi (" + endpoint + "). You can unplug the cable.";
            }
            if (what == "connect")
            {
                if (!Logic.IsSafeEndpoint(a)) return "Type the address as numbers with a port, for example 192.168.1.5:5555.";
                string c = Adb("connect " + a, null);
                if (!Logic.ConnectSucceeded(c)) return "Could not connect to " + a + " (adb: " + FirstLine(c) + ").";
                SaveWifi(a);
                return "Connected over Wi-Fi (" + a + ").";
            }
            if (what == "pair")
            {
                if (!Logic.IsSafeEndpoint(a)) return "Type the pairing address as numbers with a port, for example 192.168.1.5:37123.";
                if (!Logic.IsPairCode(b)) return "The pairing code is six digits.";
                string p = Adb("pair " + a + " " + b, null);
                if (!Logic.PairSucceeded(p)) return "Pairing failed (adb: " + FirstLine(p) + "). The code changes each time the phone shows it.";
                return "Paired. Now use step 2 with the address from the Wireless debugging screen (its port differs from the pairing one).";
            }
            return "Unknown request.";
        }

        void SaveWifi(string endpoint)
        {
            try
            {
                Directory.CreateDirectory(SettingsDir());
                File.WriteAllText(WifiPath(), endpoint + "\n", new UTF8Encoding(false));
            }
            catch (Exception ex) { Log("could not save " + WifiPath() + ": " + ex.Message); }
        }

        // Worker thread, after a game stopped: look for the hidden-overlays fault and offer the fix.
        void CheckOverlays()
        {
            if (closing || fixMenusPending || IsRunning() || starting || kind == PhoneKind.Other) return;
            if (FirstLine(Adb("get-state")) != "device") return;
            Thread.Sleep(1500);   // the phone removes the game screen a moment after scrcpy is gone
            if (!Logic.OverlaysHidden(Adb("shell dumpsys SurfaceFlinger"))) return;
            Log("phone: the overlay layer is hidden (power menu and Game Cube would open invisibly)");
            if (autoRun) { Log("phone: not fixed by itself; use \"Fix invisible phone menus\" in RedCast Play"); return; }
            fixMenusPending = true;
            UI(async delegate
            {
                SetRunningUi();
                bool yes = false;
                try
                {
                    yes = await Dialogs.Message(this, "The phone hid its overlay windows when the game stopped (a phone fault). The power menu would now freeze the phone and the Game Cube would stay invisible.\n\nRestart the phone's system UI to fix it? The phone screen flickers once.", true, true);
                }
                catch (Exception ex) { Log("fix menus: " + ex.Message); }
                if (!yes || closing || IsRunning() || starting)
                {
                    if (!yes) Log("phone: left as is; use \"Fix invisible phone menus\" before opening the power menu");
                    fixMenusPending = false; SetRunningUi();
                    return;
                }
                work.Add(delegate
                {
                    try { RestartSystemUi(false); }
                    finally { fixMenusPending = false; UI(SetRunningUi); }
                });
            });
        }

        // Worker thread. The same fix the RedCast viewer uses: the system UI comes back by itself within a few seconds.
        // choose = from the button: the phone is picked and read first (the panel may have been opened before it was plugged in).
        // After a game the phone is the one the game ran on.
        void RestartSystemUi(bool choose)
        {
            if (IsRunning() || starting) { Log("fix menus: stop the game first"); return; }
            if (choose && !SelectPhone(true)) { Log("fix menus: no phone chosen"); return; }
            if (closing) return;
            if (FirstLine(Adb("get-state")) != "device") { Log("fix menus: phone not connected"); return; }
            if (choose)
            {
                bool bad;
                string[] v = ReadCooling(out bad);      // also tells what kind of phone this is
                UI(delegate { ApplyCooling(v, true, bad); });
            }
            if (kind == PhoneKind.Other) { Log("fix menus: only for RedMagic phones, nothing done"); return; }
            Adb("shell am crash com.android.systemui");
            for (int i = 0; i < 6; i++)
            {
                Thread.Sleep(1500);
                if (Adb("shell pidof com.android.systemui").Trim().Length > 0) break;
            }
            Thread.Sleep(1500);
            Log(Logic.OverlaysHidden(Adb("shell dumpsys SurfaceFlinger"))
                ? "phone: overlays still hidden after the system UI restart; restart the phone"
                : "phone: system UI restarted, menus are visible");
        }

        void OnWindowClosing(object sender, WindowClosingEventArgs e)
        {
            if (closeReady) return;
            if (e.CloseReason == WindowCloseReason.OSShutdown)
            {
                // No dialog, no cancel. Unrestored cooling values stay in restore.txt and are restored at the next panel start.
                closing = true; closeReady = true;
                try { SaveSettings(); statusTimer.Stop(); } catch { }
                return;
            }
            e.Cancel = true;
            if (closing || askingClose) return;
            BeginClose();
        }

        async void BeginClose()
        {
            if ((IsRunning() || starting) && !keepGameRun)
            {
                askingClose = true;
                bool yes;
                try { yes = await Dialogs.Message(this, StopWarning, true, true); }
                finally { askingClose = false; }
                if (!yes) return;
            }
            closing = true;
            SaveSettings();
            statusTimer.Stop();
            SetRunningUi();
            Log("closing: stopping scrcpy and restoring cooling first...");
            work.Add(delegate
            {
                try { StopScrcpy(); RestoreCooling(); RemoveServerConf(); }
                catch (Exception ex) { Log("while closing: " + ex.Message); }
                UI(delegate { closeReady = true; Close(); });
            });
        }

        // ---- Game controller for the panel: the d-pad or left stick moves the focus, Cross / A presses, Circle / B goes back ----

        void StartPad()
        {
            pad = new PadReader(Log);
            pad.Start();
            padTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            padTimer.Tick += delegate { PadTick(); };
            padTimer.Start();
        }

        void PadTick()
        {
            if (pad == null || windowGone) return;
            // Create + Options (View + Menu) held for two seconds = Stop. This is the one thing the controller does
            // while a game runs: the Stop button itself cannot be reached from the game without a keyboard.
            long chord = pad.ChordHeldMs();
            if (chord == 0) padStopFired = false;
            else if (chord >= Logic.PadStopHoldMs && !padStopFired)
            {
                padStopFired = true;
                if (IsRunning() && !closing)
                {
                    Log("gamepad: Create + Options held for two seconds: stopping the game");
                    StopNow();
                }
            }
            int press;
            bool any = false;
            while (pad.TryNext(out press)) { any = true; PadPress(press); }
            long now = Environment.TickCount64, heldMs;
            int held = pad.Held(out heldMs);
            if (any || held == Logic.PadNone) { padRepeatAt = now + 450; return; }
            if (heldMs >= 450 && now >= padRepeatAt) { padRepeatAt = now + 110; PadPress(held); }   // a held direction repeats
        }

        // One of this program's windows that is in front, or null.
        static Window ActivePanelWindow()
        {
            IClassicDesktopStyleApplicationLifetime life = Application.Current == null ? null : Application.Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (life == null) return null;
            foreach (Window w in life.Windows) if (w.IsActive && w.IsVisible) return w;
            return null;
        }

        static int PadFocusKind(IInputElement focus)
        {
            for (Visual v = focus as Visual; v != null; v = v.GetVisualParent())
            {
                if (v is ComboBoxItem) return Logic.PadOnComboOpen;
                ComboBox cb = v as ComboBox;
                if (cb != null) return cb.IsDropDownOpen ? Logic.PadOnComboOpen : Logic.PadOnComboClosed;
                if (v is ListBox) return Logic.PadOnList;
                if (v is NumericUpDown) return Logic.PadOnSpinner;
            }
            return Logic.PadOnOther;
        }

        // The text box that has the focus and can be typed in, or null.
        static TextBox PadTextBox(IInputElement focus)
        {
            for (Visual v = focus as Visual; v != null; v = v.GetVisualParent())
            {
                TextBox t = v as TextBox;
                if (t != null) return t.IsReadOnly || !t.IsEffectivelyEnabled ? null : t;
            }
            return null;
        }

        // Shows or hides Steam's on-screen keyboard. False when Steam is not running (it is never started for this).
        static bool SteamKeyboard(bool show)
        {
            try
            {
                Process[] running = Process.GetProcessesByName("steam");
                bool up = running.Length > 0;
                foreach (Process p in running) p.Dispose();
                if (!up) return false;
                ProcessStartInfo psi = new ProcessStartInfo("steam", show ? "steam://open/keyboard" : "steam://close/keyboard");
                psi.UseShellExecute = false; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                Process q = Process.Start(psi);
                if (q != null)
                {
                    q.OutputDataReceived += delegate { }; q.ErrorDataReceived += delegate { };
                    q.BeginOutputReadLine(); q.BeginErrorReadLine();
                    q.EnableRaisingEvents = true;
                    q.Exited += delegate { try { q.Dispose(); } catch { } };
                }
                return true;
            }
            catch { return false; }
        }

        void PadPress(int press)
        {
            // While a game runs the controller belongs to the game, and with another program in front it is not ours either.
            if (closing || starting || IsRunning()) return;
            Window w = ActivePanelWindow();
            if (w == null) return;
            if (!padSaid) { padSaid = true; Log("gamepad in use: d-pad or left stick moves, Cross / A presses, Circle / B goes back"); }
            IInputElement focus = w.FocusManager == null ? null : w.FocusManager.GetFocusedElement();
            Visual fv = focus as Visual;
            if (fv != null)
            {
                Window home = TopLevel.GetTopLevel(fv) as Window;
                if (home != null && home != w) focus = null;      // the focus sits in a window behind this one
            }
            TextBox box = PadTextBox(focus);
            if (padTyping)
            {
                // The controller drives Steam's keyboard now. Circle / B puts it away and gives the controller back.
                if (box != null && press != Logic.PadBack) return;
                padTyping = false;
                SteamKeyboard(false);
                if (press == Logic.PadBack) return;
            }
            int key = Logic.PadKeyFor(press, PadFocusKind(focus));
            if (key == Logic.PadKeyNone) return;
            if (key == Logic.PadKeyEnter && box != null)
            {
                // A text box: typing needs a keyboard, and Steam has one for controllers.
                if (SteamKeyboard(true)) { padTyping = true; Log("text box: Steam's keyboard is open; Circle / B closes it"); }
                else Log("text box: no on-screen keyboard (Steam is not running); use a keyboard");
                return;
            }
            bool move = key == Logic.PadKeyNext || key == Logic.PadKeyPrevious;
            if (move || (focus == null && key != Logic.PadKeyEnter && key != Logic.PadKeyEscape))
            {
                IInputElement from = focus;
                if (from == null) from = w;
                IInputElement next = KeyboardNavigationHandler.GetNext(from, key == Logic.PadKeyPrevious ? NavigationDirection.Previous : NavigationDirection.Next);
                if (padDebug) Log("pad " + press + ": focus " + (focus == null ? "nothing" : focus.GetType().Name) + " -> " + (next == null ? "nothing" : next.GetType().Name));
                if (next == null) return;
                next.Focus(NavigationMethod.Tab);       // the keyboard way, so the focus frame is drawn
                Control c = next as Control;
                if (c != null) c.BringIntoView();
                return;
            }
            Key k = key == Logic.PadKeyUp ? Key.Up : key == Logic.PadKeyDown ? Key.Down : key == Logic.PadKeyLeft ? Key.Left
                : key == Logic.PadKeyRight ? Key.Right : key == Logic.PadKeyEnter ? Key.Enter : Key.Escape;
            Avalonia.Interactivity.Interactive target = focus as Avalonia.Interactivity.Interactive;
            if (target == null) target = w;
            if (padDebug) Log("pad " + press + ": key " + k + " to " + target.GetType().Name);
            // The same key events a keyboard would give, so every control reacts the way it already does.
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = k });
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = k });
        }

        bool IsRunning()
        {
            Process p = scrcpy;
            if (p == null) return false;
            try { return !p.HasExited; } catch { return false; }
        }

        // Worker thread. Graceful first (SIGTERM: scrcpy closes its window and ends the stream), Kill only as the last resort.
        // Windows asked the window to close (WM_CLOSE); on Linux the same clean shutdown is SIGTERM.
        void StopScrcpy()
        {
            Process p = scrcpy;
            if (p == null || !IsRunning()) return;
            Log("asking scrcpy to close its window");
            try { if (kill(p.Id, SIGTERM) != 0) Log("could not signal scrcpy (errno " + Marshal.GetLastPInvokeError() + ")"); }
            catch (Exception ex) { Log("could not signal scrcpy: " + ex.Message); }
            if (!p.WaitForExit(5000))
            {
                Log("scrcpy did not close within 5 s; it had to be ended (Kill)");
                try { p.Kill(); p.WaitForExit(3000); }
                catch (Exception ex) { Log("could not end scrcpy: " + ex.Message); }
            }
        }

        // ---------------- the one scrcpy helper ----------------
        void LaunchScrcpy(string args, string vsyncEnv)
        {
            ProcessStartInfo psi = new ProcessStartInfo(scrcpyPath, args);
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = dir;
            psi.Environment["ADB"] = adbPath;   // the same adb as the panel (two different adb versions fight over the adb server)
            if (vsyncEnv != null) psi.Environment["SDL_RENDER_VSYNC"] = vsyncEnv;
            else psi.Environment.Remove("SDL_RENDER_VSYNC");   // do not inherit it from the panel's own environment
            SetPhone(psi, serial);
            if (kind == PhoneKind.Other)
            {
                // scrcpy's own server. Named here as the --list-apps helper does, because scrcpy may come from PATH.
                if (File.Exists(stockServerPath)) psi.Environment["SCRCPY_SERVER_PATH"] = stockServerPath;
                else psi.Environment.Remove("SCRCPY_SERVER_PATH");
            }
            else if (ServerInstalled())
            {
                psi.Environment["SCRCPY_SERVER_PATH"] = serverPath;
                Log("using the RedCast server");
            }
            Process p = new Process();
            p.StartInfo = psi;
            p.EnableRaisingEvents = true;
            DataReceivedEventHandler line = delegate(object s, DataReceivedEventArgs e)
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                Log("scrcpy: " + e.Data);
                // A controller connected to the phone: Create + Options held for two seconds (seen by the RedCast server).
                if (Logic.IsStopRequest(e.Data)) UI(delegate
                {
                    if (!IsRunning() || closing) return;
                    Log("controller on the phone: Create + Options held for two seconds: stopping the game");
                    StopNow();
                });
            };
            p.OutputDataReceived += line;
            p.ErrorDataReceived += line;
            p.Exited += OnScrcpyExited;
            lock (procLock) scrcpy = p;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            UI(SetRunningUi);
        }

        void OnScrcpyExited(object sender, EventArgs e)
        {
            Process p = (Process)sender;
            string code = "?";
            try { code = p.ExitCode.ToString(CultureInfo.InvariantCulture); } catch { }
            Log("scrcpy ended (exit code " + code + ")");
            if (!closing)
                work.Add(delegate
                {
                    RestoreCooling(); RemoveServerConf(); RefreshCooling(); CheckOverlays();
                    if (autoRun) UI(delegate { if (!closing) { Log("the game ended: closing"); Close(); } });
                });
            UI(delegate
            {
                lock (procLock) { if (scrcpy == p) scrcpy = null; }
                SetRunningUi();
            });
        }

        // ---------------- cooling (worker thread) ----------------
        // failed = true when adb itself failed (an "error:" result, including a timeout); the values are then all "".
        string[] ReadCooling(out bool failed)
        {
            string cmd = "shell \"";
            for (int i = 0; i < Logic.CoolKeys.Length; i++)
                cmd += "echo @" + i + "@$(settings get " + Logic.CoolTables[i] + " " + Logic.CoolKeys[i] + " 2>/dev/null); ";
            string outp = Adb(cmd + Logic.KindQuery + "\"");
            failed = outp.TrimStart().StartsWith("error:", StringComparison.Ordinal);
            if (failed)
            {
                Log("could not read the phone (adb: " + FirstLine(outp) + ")");
                return Logic.ParseMarked("", Logic.CoolKeys.Length);
            }
            string[] all = Logic.ParseMarked(outp, Logic.CoolKeys.Length + 3);
            PhoneKind k = Logic.Classify(all[0], all[5], all[6]);
            if (k != PhoneKind.Unknown) kind = k;       // an unclear answer keeps what is already known about this phone
            if (Logic.IsSafeSerial(all[7])) phoneId = all[7];
            Array.Resize(ref all, Logic.CoolKeys.Length);
            return all;
        }

        // Worker thread. Decides which phone the panel talks to; never called while a game from this panel runs.
        // One ready phone is taken as it is. With several, ask = true shows the list (false = the user cancelled it).
        bool SelectPhone(bool ask)
        {
            List<PhoneEntry> ready = ReadyPhones();
            if (ready.Count == 0)
            {
                // Nothing on the cable: look for the phone over Wi-Fi.
                bool cancelled;
                if (TryWireless(ask, out cancelled)) ready = ReadyPhones();
                else if (cancelled) return false;
            }
            if (ready.Count > 1)
            {
                foreach (PhoneEntry e in ready) ReadId(e);
                ready = Logic.OnePerPhone(ready);
            }
            string chosen = ready.Count == 1 ? ready[0].Serial : null;
            if (ready.Count > 1)
            {
                if (ask)
                {
                    chosen = AskPhone(ready);
                    if (chosen == null) return false;
                }
                else Log(ready.Count.ToString(CultureInfo.InvariantCulture) + " phones connected: Start and Pick ask which one to use");
            }
            if (chosen != serial) { serial = chosen; phoneId = null; kind = PhoneKind.Unknown; }
            return true;
        }

        // Worker thread. Phones that can be reached without the cable: the ones announcing Wireless debugging on this
        // network, and (only when the user asked for a phone) the address used last time.
        List<PhoneEntry> WirelessCandidates(bool withLast)
        {
            List<PhoneEntry> list = Logic.ParseMdnsServices(Adb("mdns services"));
            if (!withLast) return list;
            string last = "";
            try { if (File.Exists(WifiPath())) last = File.ReadAllText(WifiPath()).Trim(); } catch { }
            string host = Logic.EndpointHost(last);
            // The same phone announces a new port every time Wireless debugging is switched on: its old address is left out.
            if (host.Length > 0 && !list.Exists(delegate(PhoneEntry x) { return Logic.EndpointHost(x.Serial) == host; }))
            {
                PhoneEntry e = new PhoneEntry();
                e.Serial = last; e.State = "wifi"; e.Model = "address used last time";
                list.Add(e);
            }
            return list;
        }

        // Worker thread. No phone on the cable: connects to the one found over Wi-Fi, or with several shows the list
        // (ask = false never shows it). True = a phone is connected now. cancelled = the user closed the list.
        bool TryWireless(bool ask, out bool cancelled)
        {
            cancelled = false;
            if (closing || windowGone) return false;
            List<PhoneEntry> found = WirelessCandidates(ask);
            if (found.Count == 0) return false;
            string endpoint = found[0].Serial;
            if (found.Count > 1)
            {
                if (!ask) { Log(found.Count.ToString(CultureInfo.InvariantCulture) + " phones found over Wi-Fi: Start and Pick ask which one to use"); return false; }
                Log("no phone on the cable: " + found.Count.ToString(CultureInfo.InvariantCulture) + " found over Wi-Fi, asking which one");
                endpoint = AskPhone(found);
                if (endpoint == null) { cancelled = true; return false; }
            }
            if (!Logic.IsSafeEndpoint(endpoint)) return false;
            Log("no phone on the cable: connecting over Wi-Fi to " + endpoint);
            string c = Adb("connect " + endpoint).Trim();
            if (!Logic.ConnectSucceeded(c))
            {
                Log("Wi-Fi connect failed (adb: " + FirstLine(c) + "). A phone that was never paired with this PC needs \"Phone over Wi-Fi...\" > step 3 once.");
                return false;
            }
            // adb lists a new connection as "offline" for a moment.
            for (int i = 0; i < 15 && !closing; i++)
            {
                if (ReadyPhones().Count > 0) { SaveWifi(endpoint); return true; }
                Thread.Sleep(200);
            }
            Log("Wi-Fi: connected to " + endpoint + " but the phone does not answer yet");
            return false;
        }

        List<PhoneEntry> ReadyPhones()
        {
            return Logic.ParseDevices(Adb("devices -l")).FindAll(delegate(PhoneEntry e) { return e.State == "device"; });
        }

        void ReadId(PhoneEntry e)
        {
            string id = FirstLine(Adb(Logic.IdCommand, e.Serial));
            if (Logic.IsSafeSerial(id)) e.Id = id;
        }

        // Worker thread. The phone in use, the same on cable and Wi-Fi. A phone that does not tell its serial number goes by its connection.
        string PhoneId()
        {
            return phoneId ?? serial;
        }

        // Worker thread. The connection that reaches this phone now, null = not connected.
        string FindConnection(string id)
        {
            if (id == PhoneId() && FirstLine(Adb("get-state")) == "device") return serial;
            foreach (PhoneEntry e in ReadyPhones())
            {
                if (e.Serial == id) return e.Serial;
                ReadId(e);
                if (e.Id == id) return e.Serial;
            }
            return null;
        }

        // Worker thread; the list itself runs on the UI thread and this waits for it. null = cancelled or the window is gone.
        string AskPhone(List<PhoneEntry> phones)
        {
            if (closing || windowGone) return null;
            string chosen = null, current = serial;
            ManualResetEventSlim answered = new ManualResetEventSlim(false);
            Dispatcher.UIThread.Post(async delegate
            {
                try { if (!closing && !windowGone) chosen = await Dialogs.PickPhone(this, phones, current, delegate { return closing; }); }
                catch (Exception ex) { Log("which phone: " + ex.Message); }
                finally { answered.Set(); }
            });
            while (!answered.Wait(200)) { if (windowGone) return null; }
            return chosen;
        }

        // remembered holds one phone's values at a time: false while another phone's values still wait to be restored.
        bool CanRemember()
        {
            return remembered == null || rememberedId == PhoneId();
        }

        void StartRemembering()
        {
            if (remembered != null) return;
            remembered = new string[Logic.CoolKeys.Length];
            rememberedId = PhoneId();
        }

        void RefreshCooling()
        {
            if (closing) return;
            string st = FirstLine(Adb("get-state"));
            if (st != "device") return;
            bool bad;
            string[] v = ReadCooling(out bad);
            UI(delegate { ApplyCooling(v, true, bad); });
        }

        // True when the write went through: settings put prints nothing on success, any output (including "error: ...") is a failure.
        bool Put(int index, string value, string what)
        {
            if (!Logic.IsSafeValue(value)) { Log("not written (odd value): " + Logic.CoolKeys[index] + " = " + value); return false; }
            string outp = Adb("shell settings put " + Logic.CoolTables[index] + " " + Logic.CoolKeys[index] + " " + value).Trim();
            Log("phone: " + what + (outp.Length > 0 ? "  (adb: " + FirstLine(outp) + ")" : ""));
            return outp.Length == 0;
        }

        // Worker thread. Writes charge bypass; after writing "1" reads it back once and unticks the box when the phone refused.
        bool WriteBypass(bool on)
        {
            int idx = Logic.BypassIndex;
            bool ok = Put(idx, on ? "1" : "0", "charge bypass " + (on ? "on" : "off"));
            if (!on) return ok;
            if (ok)
            {
                string back = FirstLine(Adb("shell settings get " + Logic.CoolTables[idx] + " " + Logic.CoolKeys[idx]));
                if (back == "1") return true;
                Log("the phone refused charge bypass (charger connected? battery above 20 %?)");
            }
            UI(delegate
            {
                bool was = updatingUi;
                updatingUi = true;
                try { chkBypass.IsChecked = false; }
                finally { updatingUi = was; }
                SaveSettings();
            });
            return false;
        }

        // Worker thread. The box was toggled: written at once. While a game from this panel runs the original value is
        // remembered (and restored after); with no game it is a plain phone switch and is not restored.
        void ToggleBypass(bool on)
        {
            int idx = Logic.BypassIndex;
            if (IsRunning() && startValues != null && CanChange(startValues[idx]))
            {
                if (!CanRemember()) { Log("charge bypass left alone: another phone's values still wait to be restored"); return; }
                StartRemembering();
                if (remembered[idx] == null) remembered[idx] = startValues[idx].Trim();
                SaveRestoreFile();
            }
            WriteBypass(on);
        }

        // ---------------- app list (Pick...) ----------------
        // UI thread.
        void OnPick()
        {
            try
            {
                if (picking || starting || closing || IsRunning()) return;
                StartFetch(true, delegate(List<AppEntry> r) { if (r != null) ShowPickDialog(r); });
            }
            catch (Exception ex) { Log("pick: " + ex.Message); }
        }

        // UI thread. Queues one fetch on the worker; done(list or null) runs on the UI thread afterwards.
        // choosePhone = from the Pick button: asks which phone when several are connected, and may answer from the last list.
        void StartFetch(bool choosePhone, Action<List<AppEntry>> done)
        {
            List<AppEntry> cached = choosePhone && (DateTime.UtcNow - appCacheTime).TotalMinutes < 5 ? appCache : null;
            string cachedSerial = appCacheSerial;
            picking = true;
            SetRunningUi();
            if (cached == null) Log("reading the app list from the phone...");
            work.Add(delegate
            {
                List<AppEntry> r = null;
                bool fromCache = false;
                try
                {
                    if (choosePhone && !SelectPhone(true)) Log("app list not read: no phone chosen");
                    else
                    {
                        fromCache = cached != null && serial != null && serial == cachedSerial;
                        if (cached != null && !fromCache) Log("reading the app list from the phone...");
                        r = fromCache ? cached : FetchApps();
                    }
                }
                catch (Exception ex) { Log("app list: " + ex.Message); }
                string from = serial;
                UI(delegate
                {
                    picking = false;
                    SetRunningUi();
                    try
                    {
                        if (r != null && !fromCache) { appCache = r; appCacheTime = DateTime.UtcNow; appCacheSerial = from; }
                        if (done != null && !closing) done(r);
                    }
                    catch (Exception ex) { Log("pick: " + ex.Message); }
                });
            });
        }

        // Worker thread. User apps sorted by label, or null (reason logged) when nothing usable came back.
        List<AppEntry> FetchApps()
        {
            string st = FirstLine(Adb("get-state"));
            if (st != "device") { Log("app list not read: no phone ready over adb (adb says: " + st + ")"); return null; }
            string other = OtherCastRunning();
            if (other != null) { Log("app list not read: " + other); return null; }
            string failure;
            string text = RunListApps(out failure);
            if (failure != null) { Log("app list not read: " + failure); return null; }
            List<AppEntry> users = new List<AppEntry>();
            foreach (AppEntry e in Logic.ParseAppList(text)) if (!e.IsSystem) users.Add(e);
            users.Sort(delegate(AppEntry x, AppEntry y) { return string.Compare(x.Label, y.Label, StringComparison.CurrentCultureIgnoreCase); });
            if (users.Count == 0) { Log("no apps found"); return null; }
            Log("app list: " + users.Count.ToString(CultureInfo.InvariantCulture) + " apps");
            return users;
        }

        // Worker thread. The small helper for the one-off "scrcpy --list-apps" (stock server, own child only, 40 s limit).
        string RunListApps(out string failure)
        {
            failure = null;
            lock (adbLock)
            {
                Process p = null;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(scrcpyPath, "--list-apps");
                    psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
                    psi.WorkingDirectory = dir;
                    psi.Environment["ADB"] = adbPath;
                    SetPhone(psi, serial);
                    // The stock server is used for this call.
                    if (File.Exists(stockServerPath)) psi.Environment["SCRCPY_SERVER_PATH"] = stockServerPath;
                    else psi.Environment.Remove("SCRCPY_SERVER_PATH");
                    StringBuilder sb = new StringBuilder();
                    object sbLock = new object();
                    DataReceivedEventHandler line = delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) lock (sbLock) sb.Append(e.Data).Append('\n');
                    };
                    p = new Process();
                    p.StartInfo = psi;
                    p.OutputDataReceived += line;
                    p.ErrorDataReceived += line;
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    DateTime t0 = DateTime.UtcNow;
                    while (!p.WaitForExit(200))
                    {
                        bool timedOut = (DateTime.UtcNow - t0).TotalMilliseconds > 40000;
                        if (timedOut || closing)
                        {
                            try { p.Kill(); p.WaitForExit(3000); } catch { }
                            failure = timedOut ? "scrcpy --list-apps did not answer within 40 s (it was ended)" : "cancelled (closing)";
                            return "";
                        }
                    }
                    p.WaitForExit();    // lets the asynchronous output readers finish
                    string result;
                    lock (sbLock) result = sb.ToString();
                    if (p.ExitCode != 0 && Logic.ParseAppList(result).Count == 0)
                        failure = "scrcpy --list-apps failed (exit code " + p.ExitCode.ToString(CultureInfo.InvariantCulture) + "): " + FirstLine(result);
                    return result;
                }
                catch (Exception ex) { failure = "scrcpy --list-apps could not run: " + ex.Message; return ""; }
                finally { if (p != null) p.Dispose(); }
            }
        }

        // UI thread. Modal list of the user apps; OK puts the chosen label into the app-name box.
        async void ShowPickDialog(List<AppEntry> apps)
        {
            if (closing || windowGone) return;
            string chosen = await Dialogs.PickApp(this, apps, delegate(Action<List<AppEntry>> done)
            {
                if (picking || closing) { done(null); return; }
                StartFetch(false, done);
            });
            if (chosen != null && !closing)
            {
                txtApp.Text = chosen;
                SaveSettings();
            }
        }

        // A key Start may change: the phone has it and its current value can be written back later.
        static bool CanChange(string v)
        {
            return Logic.Has(v) && Logic.IsSafeValue(v.Trim());
        }

        // restore.txt mirrors "remembered": written before Start changes anything, removed after a full restore.
        void SaveRestoreFile()
        {
            try
            {
                if (remembered == null) { if (File.Exists(restorePath)) File.Delete(restorePath); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(restorePath));
                File.WriteAllText(restorePath, (rememberedId == null ? "" : "serial=" + rememberedId + "\r\n") + Logic.RestoreToText(remembered), new UTF8Encoding(false));
            }
            catch (Exception ex) { Log("could not save " + restorePath + ": " + ex.Message); }
        }

        // Worker thread. The remembered values are cleared only when every write went through; true = done.
        // They go back only to the phone they came from, whichever phone the panel is using now.
        bool RestoreCooling()
        {
            if (remembered == null) return false;
            if (rememberedId == null)
            {
                // A file from before the serial was saved: it can only have come from a RedMagic.
                if (kind != PhoneKind.RedMagic) { Log("cooling NOT restored yet: connect the RedMagic (kept for a later attempt)"); return false; }
                rememberedId = PhoneId();
            }
            string connection = FindConnection(rememberedId);
            if (connection == null)
            {
                Log("cooling NOT restored: the phone it belongs to is not connected (kept for a later attempt)");
                return false;
            }
            string current = serial;
            serial = connection;
            try { return RestoreRemembered(); }
            finally { serial = current; }
        }

        bool RestoreRemembered()
        {
            string[] r = remembered;
            List<string> failed = new List<string>();
            for (int i = 0; i < r.Length; i++)
            {
                if (r[i] == null) continue;
                string v = Logic.RestoreValueFor(Logic.CoolKeys[i], r[i]);
                if (!Put(i, v, "restore " + Logic.CoolKeys[i] + " = " + v)) failed.Add(Logic.CoolKeys[i]);
            }
            if (failed.Count == 0)
            {
                remembered = null;
                SaveRestoreFile();
                Log("cooling restored");
                return true;
            }
            Log("cooling NOT restored, failed: " + string.Join(", ", failed.ToArray()) + " (kept for a later attempt)");
            return false;
        }

        // Worker thread. "Fan at maximum" changed while a game from this panel runs: write it and remember the original once.
        void FanModeDuringGame(bool on)
        {
            if (!IsRunning() || startValues == null) return;
            if (!CanChange(startValues[1])) { Log("fan mode not available on this phone"); return; }
            if (!CanRemember()) { Log("fan mode left alone: another phone's values still wait to be restored"); return; }
            StartRemembering();
            if (remembered[1] == null) remembered[1] = startValues[1].Trim();
            SaveRestoreFile();
            Put(1, on ? "0" : "1", on ? "fan at maximum" : "fan smart");
        }

        // ---------------- RedCast server config (worker thread) ----------------
        // True when the write went through (the command prints nothing on success; any output, including "error: ...", is a failure).
        bool WriteServerConf(PlayOptions o)
        {
            if (kind == PhoneKind.Other) return false;
            bool smart = o.CoolerMode != "fixed";
            // A change of another server option while the game runs writes the file again: the sound line stays as Start made it.
            if (!Logic.IsAppUid(o.AudioUid) && IsRunning()) o.AudioUid = runAudioUid;
            Log("server options: fan while locked " + (o.FanLocked ? "ON" : "OFF") + ", phone controllers " + (o.PhonePads ? "ON" : "OFF")
                + ", triggers " + (o.Vpad ? "ON (left " + Logic.SafeTrigger(o.TrigLeft) + ", right " + Logic.SafeTrigger(o.TrigRight) + ")" : "OFF")
                + ", " + Logic.PerfSummary(o.Perf, o.PerfMode)
                + ", " + Logic.CoolerSummary(o.Cooler, o.CoolerPower, smart, o.CoolerLevel)
                + ", only the game's sound " + (Logic.IsAppUid(o.AudioUid) ? "ON" : "OFF"));
            string cmd = Logic.BuildConfCommand(Logic.BuildServerConf(o.FanLocked, o.PhonePads, o.Vpad, o.TrigLeft, o.TrigRight,
                o.Cooler, o.CoolerPower, smart, o.CoolerLevel, o.Perf, o.PerfMode, o.AudioUid));
            if (cmd == null) { Log("server options NOT written (config text refused)"); return false; }
            confId = PhoneId();
            confOnPhone = true;     // even a failed write may have left the tmp file
            string outp = Adb(cmd).Trim();
            if (outp.Length > 0) { Log("server options NOT written (adb: " + FirstLine(outp) + ")"); return false; }
            return true;
        }

        string PackagesPath() { return Path.Combine(SettingsDir(), "packages.txt"); }

        // Worker thread. The uid of the game called "name" on the phone in use, -1 (reason logged) when it is not clear.
        // The game's package is remembered in packages.txt ("name<TAB>package"), so the slow app list is read once per game.
        int FindGameUid(string name)
        {
            string n = (name ?? "").Trim();
            if (n.Length == 0) return -1;
            try
            {
                string package = null;
                bool remembered = false;
                try
                {
                    if (File.Exists(PackagesPath()))
                        foreach (string line in File.ReadAllLines(PackagesPath()))
                        {
                            string[] p = line.Split('\t');
                            if (p.Length == 2 && string.Equals(p[0], n, StringComparison.OrdinalIgnoreCase) && Logic.IsSafePackage(p[1])) { package = p[1]; remembered = true; }
                        }
                }
                catch { }
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (package == null)
                    {
                        Log("only the game's sound: reading the phone's app list to find \"" + n + "\"...");
                        package = Logic.FindPackage(FetchApps(), n);
                        remembered = false;
                        if (package == null)
                        {
                            Log("only the game's sound: OFF for this run, no single app called \"" + n + "\" in the phone's app list (use Pick to take the exact name)");
                            return -1;
                        }
                    }
                    int uid = Logic.ParsePackageUid(Adb(Logic.PackageUidCommand(package)), package);
                    if (uid >= 0)
                    {
                        if (!remembered)
                        {
                            try
                            {
                                Directory.CreateDirectory(SettingsDir());
                                File.AppendAllText(PackagesPath(), n + "\t" + package + "\n", new UTF8Encoding(false));
                            }
                            catch (Exception ex) { Log("could not save " + PackagesPath() + ": " + ex.Message); }
                        }
                        Log("only the game's sound: \"" + n + "\" is " + package);
                        return uid;
                    }
                    if (!remembered) break;
                    package = null;     // the remembered package is not on this phone (any more): look it up again
                }
                Log("only the game's sound: OFF for this run, the phone did not tell the game's id");
            }
            catch (Exception ex) { Log("only the game's sound: OFF for this run (" + ex.Message + ")"); }
            return -1;
        }

        // Worker thread. Fixed command, no user text. Errors are logged and never stop the caller.
        void StartCoolerService()
        {
            if (kind == PhoneKind.Other) return;
            Log("cooler: asked the cooler app to keep its control service running");
            string outp = Adb(Logic.CoolerServiceCommand).Trim();
            if (outp.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                Log("cooler: the cooler app did not accept the request (adb: " + FirstLine(outp) + ")");
        }

        // After scrcpy has ended and the cooling restore. Only when this panel wrote a config and the phone is connected; never fatal.
        void RemoveServerConf()
        {
            if (!confOnPhone) return;
            string connection = FindConnection(confId);
            if (connection == null) { Log("server options file NOT removed: phone not connected"); return; }
            string outp = Adb(Logic.ConfRemoveCommand, connection).Trim();
            if (outp.Length > 0) { Log("server options file NOT removed (adb: " + FirstLine(outp) + ")"); return; }
            confOnPhone = false;
        }

        // One-off read of the server's status file into the log.
        void ReadServerStatus()
        {
            string outp = Adb(Logic.StatusCommand).Trim();
            if (outp.IndexOf("No such file", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Log("no status file (the RedCast server is not running)");
                return;
            }
            if (outp.StartsWith("error:")) { Log("server status not read (adb: " + FirstLine(outp) + ")"); return; }
            if (outp.Length == 0) { Log("server status: the status file is empty"); return; }
            Log("server status:");
            foreach (string l in outp.Split('\n'))
            {
                string t = l.Trim();
                if (t.Length > 0) Log("  " + t);
            }
        }

        static string Describe(string[] v)
        {
            List<string> parts = new List<string>();
            for (int i = 0; i < v.Length; i++)
                if (v[i] != null) parts.Add(Logic.CoolKeys[i] + "=" + (v[i].Length == 0 ? "(none)" : v[i]));
            return string.Join(", ", parts.ToArray());
        }

        // ---------------- status line ----------------
        void PollStatus()
        {
            if (chkStatus.IsChecked != true || statusPending || closing) return;
            statusPending = true;
            work.Add(delegate
            {
                try
                {
                    string outp = Adb("shell \"echo @0@$(settings get global game_fan_off_on 2>/dev/null); dumpsys thermalservice\"");
                    string text;
                    if (outp.TrimStart().StartsWith("error: adb timed out")) text = "adb did not answer in time";
                    else if (outp.IndexOf("@0@") < 0) text = "phone not connected";
                    else text = Logic.FormatStatus(Logic.ParseMarked(outp, 1)[0], Logic.ParseThermal(outp));
                    UI(delegate { if (chkStatus.IsChecked == true) lblStatus.Text = text; });
                }
                finally { statusPending = false; }
            });
        }

        // ---------------- other cast programs ----------------
        // Detection only: true when a process with this name exists (never touched).
        static bool ProcessRunning(string name)
        {
            try
            {
                Process[] ps = Process.GetProcessesByName(name);
                bool any = ps.Length > 0;
                foreach (Process x in ps) x.Dispose();
                return any;
            }
            catch { return false; }
        }

        // Windows also looked for SmartCast Studio (Windows-only) and for a RedCast console window; on Linux the RedCast
        // viewer is its own program named RedCast.
        string OtherCastRunning()
        {
            if (ProcessRunning("scrcpy")) return "Another scrcpy is running (not started by this panel).";
            if (ProcessRunning("RedCast")) return "RedCast is running.";
            return null;
        }

        // ---------------- plumbing ----------------
        void WorkerLoop()
        {
            foreach (Action a in work.GetConsumingEnumerable())
            {
                try { a(); }
                catch (Exception ex)
                {
                    try { Log("error: " + ex.Message); } catch { }
                }
            }
        }

        // adb and scrcpy both take the phone from ANDROID_SERIAL. null leaves the choice to them.
        static void SetPhone(ProcessStartInfo psi, string phoneSerial)
        {
            if (phoneSerial != null) psi.Environment["ANDROID_SERIAL"] = phoneSerial;
        }

        string Adb(string arguments) { return Adb(arguments, serial); }

        // The one adb helper: output captured, never two at once.
        string Adb(string arguments, string phoneSerial)
        {
            lock (adbLock)
            {
                // Never waits forever: 15 s (30 s for dumpsys), then only this adb client is killed (never the adb server).
                int limitMs = arguments.IndexOf("dumpsys", StringComparison.OrdinalIgnoreCase) >= 0 ? 30000 : 15000;
                Process p = null;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(adbPath, arguments);
                    psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    psi.RedirectStandardInput = true;
                    SetPhone(psi, phoneSerial);
                    psi.WorkingDirectory = dir;
                    p = Process.Start(psi);
                    try { p.StandardInput.Close(); } catch { }
                    Task<string> outT = p.StandardOutput.ReadToEndAsync();
                    Task<string> errT = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(limitMs))
                    {
                        try { p.Kill(); p.WaitForExit(2000); } catch { }
                        return "error: adb timed out after " + (limitMs / 1000).ToString(CultureInfo.InvariantCulture) + " s";
                    }
                    string output = outT.Wait(3000) ? outT.Result : "";
                    string err = errT.Wait(3000) ? errT.Result : "";
                    return output + err;
                }
                catch (Exception ex) { return "error: adb failed: " + ex.Message; }
                finally { if (p != null) p.Dispose(); }
            }
        }

        static string FirstLine(string s)
        {
            foreach (string l in (s ?? "").Split('\n')) { string t = l.Trim(); if (t.Length > 0) return t; }
            return "";
        }
    }
}
