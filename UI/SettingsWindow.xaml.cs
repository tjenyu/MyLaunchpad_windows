using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyLaunchpad.Core;

namespace MyLaunchpad.UI
{
    public partial class SettingsWindow : Window
    {
        // ---- elements from SettingsWindow.xaml (filled by XamlLoader) ----
        private Button ResetHotkeyButton = null!;
        private TextBox HotkeyBox = null!;
        private Slider IconSizeSlider = null!;
        private TextBlock IconSizeText = null!;
        private Slider BlurSlider = null!;
        private TextBlock BlurText = null!;
        private ComboBox ColsBox = null!;
        private ComboBox RowsBox = null!;
        private CheckBox StartupBox = null!;
        private CheckBox SendToBox = null!;
        private Button ExportButton = null!;
        private Button ImportButton = null!;
        private Button OpenDataButton = null!;
        private TextBlock DataPathText = null!;
        private Button OkButton = null!;

        private readonly Config _cfg;
        private readonly Func<string, bool> _registerHotkey;

        /// <summary>Set when a backup was imported; the caller swaps in this config.</summary>
        public Config? ImportedConfig { get; private set; }

        public SettingsWindow(Config cfg, Func<string, bool> registerHotkey)
        {
            Title = "MyLaunchpad 設定";
            Width = 520;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Topmost = true;
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft JhengHei UI");
            FontSize = 14;
            XamlLoader.Load(this, "SettingsWindow.xaml");
            _cfg = cfg;
            _registerHotkey = registerHotkey;
            var s = cfg.Settings;

            HotkeyBox.Text = s.Hotkey;
            HotkeyBox.PreviewKeyDown += OnHotkeyKey;
            ResetHotkeyButton.Click += (_, _) => HotkeyBox.Text = "Alt+Space";

            IconSizeSlider.ValueChanged += (_, _) => IconSizeText.Text = ((int)IconSizeSlider.Value).ToString();
            BlurSlider.ValueChanged += (_, _) => BlurText.Text = ((int)BlurSlider.Value).ToString();
            IconSizeSlider.Value = Math.Clamp(s.IconSize, 48, 128);
            BlurSlider.Value = Math.Clamp(s.Blur, 0, 60);

            ColsBox.Items.Add("自動"); for (int i = 3; i <= 10; i++) ColsBox.Items.Add(i.ToString());
            RowsBox.Items.Add("自動"); for (int i = 2; i <= 7; i++) RowsBox.Items.Add(i.ToString());
            ColsBox.SelectedItem = s.Columns > 0 ? s.Columns.ToString() : "自動";
            RowsBox.SelectedItem = s.Rows > 0 ? s.Rows.ToString() : "自動";
            if (ColsBox.SelectedIndex < 0) ColsBox.SelectedIndex = 0;
            if (RowsBox.SelectedIndex < 0) RowsBox.SelectedIndex = 0;

            StartupBox.IsChecked = s.StartWithWindows;
            SendToBox.IsChecked = StartupRegistration.HasSendTo;

            DataPathText.Text = "設定位置：" + ConfigStore.DataDir + (ConfigStore.IsPortable ? "（免安裝模式）" : "");
            ExportButton.Click += (_, _) => Export();
            ImportButton.Click += (_, _) => Import();
            OpenDataButton.Click += (_, _) => Process.Start(new ProcessStartInfo(ConfigStore.DataDir) { UseShellExecute = true });
            OkButton.Click += (_, _) => Commit();
        }

        private void OnHotkeyKey(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.Tab or Key.Escape && Keyboard.Modifiers == ModifierKeys.None) { e.Handled = false; return; }
            var text = HotkeyManager.Format(Keyboard.Modifiers, key);
            if (text != null) HotkeyBox.Text = text;
        }

        private void Export()
        {
            var d = new Microsoft.Win32.SaveFileDialog
            {
                Title = "匯出備份", Filter = "MyLaunchpad 備份|*.json",
                FileName = "MyLaunchpad-備份-" + DateTime.Now.ToString("yyyyMMdd") + ".json",
            };
            if (d.ShowDialog(this) != true) return;
            try
            {
                ConfigStore.ExportBackup(ImportedConfig ?? _cfg, d.FileName);
                MessageBox.Show(this, "已匯出到\n" + d.FileName, "匯出備份");
            }
            catch (Exception ex) { MessageBox.Show(this, "匯出失敗：" + ex.Message, "匯出備份"); }
        }

        private void Import()
        {
            var d = new Microsoft.Win32.OpenFileDialog { Title = "匯入備份", Filter = "MyLaunchpad 備份|*.json|所有檔案|*.*" };
            if (d.ShowDialog(this) != true) return;
            if (MessageBox.Show(this, "匯入會取代目前所有項目與設定，確定嗎？", "匯入備份", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                ImportedConfig = ConfigStore.ImportBackup(d.FileName);
                var s = ImportedConfig.Settings;
                HotkeyBox.Text = s.Hotkey;
                IconSizeSlider.Value = Math.Clamp(s.IconSize, 48, 128);
                BlurSlider.Value = Math.Clamp(s.Blur, 0, 60);
                ColsBox.SelectedItem = s.Columns > 0 ? s.Columns.ToString() : "自動";
                RowsBox.SelectedItem = s.Rows > 0 ? s.Rows.ToString() : "自動";
                StartupBox.IsChecked = s.StartWithWindows;
                MessageBox.Show(this, "已讀取備份，按「儲存」套用。", "匯入備份");
            }
            catch (Exception ex) { MessageBox.Show(this, "匯入失敗：" + ex.Message, "匯入備份"); }
        }

        private void Commit()
        {
            var target = ImportedConfig ?? _cfg;
            var s = target.Settings;
            string oldHotkey = _cfg.Settings.Hotkey;
            string newHotkey = HotkeyBox.Text.Trim();

            if (!HotkeyManager.TryParse(newHotkey, out _, out _))
            {
                MessageBox.Show(this, "快捷鍵格式不正確", "設定");
                return;
            }
            if (!string.Equals(newHotkey, oldHotkey, StringComparison.OrdinalIgnoreCase) || ImportedConfig != null)
            {
                if (!_registerHotkey(newHotkey))
                {
                    _registerHotkey(oldHotkey);
                    MessageBox.Show(this, $"{newHotkey} 已被其他程式使用，請換一組。", "設定");
                    return;
                }
            }

            s.Hotkey = newHotkey;
            s.IconSize = (int)IconSizeSlider.Value;
            s.Blur = (int)BlurSlider.Value;
            s.Columns = int.TryParse(ColsBox.SelectedItem as string, out var c) ? c : 0;
            s.Rows = int.TryParse(RowsBox.SelectedItem as string, out var r) ? r : 0;
            s.StartWithWindows = StartupBox.IsChecked == true;

            try { StartupRegistration.Apply(s.StartWithWindows); }
            catch (Exception ex) { MessageBox.Show(this, "設定開機啟動失敗：" + ex.Message, "設定"); }
            try
            {
                if (SendToBox.IsChecked == true && !StartupRegistration.HasSendTo) StartupRegistration.AddSendTo();
                if (SendToBox.IsChecked != true && StartupRegistration.HasSendTo) StartupRegistration.RemoveSendTo();
            }
            catch (Exception ex) { MessageBox.Show(this, "設定「傳送到」失敗：" + ex.Message, "設定"); }

            DialogResult = true;
        }
    }
}
