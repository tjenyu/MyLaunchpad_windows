using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using MyLaunchpad.Core;
using MyLaunchpad.UI;
using Forms = System.Windows.Forms;

namespace MyLaunchpad
{
    public class App : Application
    {
        private SingleInstance? _single;
        private HotkeyManager? _hotkey;
        private Forms.NotifyIcon? _tray;
        private MainWindow? _main;
        private Config _cfg = new();

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ConfigStore.Init();
            foreach (var note in Program.StartupNotes) Log.Write(note);
            ProcessTuning.OptOutOfPowerThrottling();

            DispatcherUnhandledException += (_, ex) =>
            {
                Log.Write("Unhandled: " + ex.Exception);
                MessageBox.Show("發生錯誤：" + ex.Exception.Message + "\n\n詳細記錄在 " + Path.Combine(ConfigStore.DataDir, "log.txt"),
                    "MyLaunchpad", MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };

            _single = new SingleInstance();
            if (!_single.TryAcquire())
            {
                // Already running: pass our arguments (e.g. files from "Send to") to it and quit.
                SingleInstance.SendToRunning(e.Args);
                Shutdown();
                return;
            }

            bool firstRun = !File.Exists(ConfigStore.ConfigPath);
            _cfg = ConfigStore.Load();
            if (firstRun) ConfigStore.Save(_cfg);

            _hotkey = new HotkeyManager();
            _hotkey.Pressed += () => _main?.Toggle();

            _main = new MainWindow(_cfg, RegisterHotkey);
            SetupTray();

            bool hotkeyOk = RegisterHotkey(_cfg.Settings.Hotkey);

            _single.ArgsReceived += args => Dispatcher.BeginInvoke(() => HandleArgs(args));
            // Prepare the launcher off screen while the app is idle, so even the first open is smooth.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _main?.WarmUp());
            _single.StartListening();

            if (!hotkeyOk)
                _tray!.ShowBalloonTip(6000, "MyLaunchpad", $"快捷鍵 {_cfg.Settings.Hotkey} 已被其他程式使用，請到設定更換。", Forms.ToolTipIcon.Warning);
            else if (firstRun)
                _tray!.ShowBalloonTip(5000, "MyLaunchpad 已啟動", $"按 {_cfg.Settings.Hotkey} 或點系統匣圖示開啟。", Forms.ToolTipIcon.Info);

            // First run with nothing to add: open quick setup so the first batch can be dragged in.
            // Started at sign-in ("--tray"): stay in the tray. Otherwise open right away.
            if (firstRun && CommandLine.FilesToAdd(e.Args).Count == 0 && !CommandLine.Has(e.Args, "--setup") && !_cfg.AllTopLevel().Any())
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _main?.OpenQuickSetup());
            else if (!e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => HandleArgs(e.Args));
        }

        private bool RegisterHotkey(string text) => _hotkey != null && _hotkey.Register(text);

        private void HandleArgs(string[] args)
        {
            if (_main == null) return;
            if (CommandLine.Has(args, "--setup"))
            {
                _main.OpenQuickSetup(CommandLine.FilesAfter(args, "--setup"));
                return;
            }
            var files = CommandLine.FilesToAdd(args);
            if (args.Contains("--tray", StringComparer.OrdinalIgnoreCase) && files.Count == 0) return;
            _main.ShowLauncher();
            if (files.Count > 0) _main.ImportPaths(files);
        }

        public void OnConfigReplaced(Config cfg)
        {
            _cfg = cfg;
        }

        private void SetupTray()
        {
            System.Drawing.Icon icon;
            using (var s = typeof(App).Assembly.GetManifestResourceStream("app.ico"))
                icon = s != null ? new System.Drawing.Icon(s) : System.Drawing.SystemIcons.Application;

            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("開啟 MyLaunchpad", null, (_, _) => _main?.ShowLauncher());
            menu.Items.Add("快速建立（一次拖放多個）…", null, (_, _) => _main?.OpenQuickSetup());
            menu.Items.Add("新增程式或檔案…", null, (_, _) => _main?.OpenAddFiles());
            menu.Items.Add("設定…", null, (_, _) => _main?.OpenSettings());
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("結束", null, (_, _) => Shutdown());

            _tray = new Forms.NotifyIcon
            {
                Icon = icon,
                Text = "MyLaunchpad",
                Visible = true,
                ContextMenuStrip = menu,
            };
            _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _main?.Toggle(); };
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            _hotkey?.Dispose();
            _single?.Dispose();
            base.OnExit(e);
        }
    }
}
