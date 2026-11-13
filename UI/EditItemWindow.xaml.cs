using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using MyLaunchpad.Core;

namespace MyLaunchpad.UI
{
    public partial class EditItemWindow : Window
    {
        // ---- elements from EditItemWindow.xaml (filled by XamlLoader) ----
        private Image IconPreview = null!;
        private Button ChangeIconButton = null!;
        private Button ResetIconButton = null!;
        private TextBlock TypeText = null!;
        private TextBox NameBox = null!;
        private TextBlock TargetLabel = null!;
        private TextBox TargetBox = null!;
        private Button BrowseTargetButton = null!;
        private TextBlock ArgsLabel = null!;
        private TextBox ArgsBox = null!;
        private TextBlock WorkDirLabel = null!;
        private TextBox WorkDirBox = null!;
        private Button BrowseDirButton = null!;
        private CheckBox AdminBox = null!;
        private Button OkButton = null!;

        private readonly LaunchItem _item;
        private BitmapSource? _newIcon;
        private bool _resetIcon;

        public EditItemWindow(LaunchItem item)
        {
            Title = "編輯項目";
            Width = 560;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Topmost = true;
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft JhengHei UI");
            FontSize = 14;
            XamlLoader.Load(this, "EditItemWindow.xaml");
            _item = item;

            NameBox.Text = item.Name;
            TargetBox.Text = item.Type == ItemType.Shortcut && !string.IsNullOrEmpty(item.SourceLink) && string.IsNullOrEmpty(item.Target)
                ? item.SourceLink : item.Target;
            ArgsBox.Text = item.Args;
            WorkDirBox.Text = item.WorkingDir;
            AdminBox.IsChecked = item.RunAsAdmin;
            IconPreview.Source = IconService.Get(item.Icon) ?? IconService.MakeLetterIcon(item.Name, item.Type);

            TypeText.Text = item.Type switch
            {
                ItemType.App => "程式",
                ItemType.Shortcut => "捷徑" + (item.SourceLink != null ? "（來源：" + item.SourceLink + "）" : ""),
                ItemType.Uwp => "Microsoft Store 應用",
                ItemType.Url => "網址",
                ItemType.Path => "檔案或資料夾",
                ItemType.Folder => "資料夾（啟動器內的分組）",
                _ => "",
            };

            bool exeLike = item.Type is ItemType.App or ItemType.Shortcut;
            bool hasTarget = item.Type != ItemType.Folder;
            TargetLabel.Text = item.Type switch { ItemType.Url => "網址", ItemType.Uwp => "應用 ID", _ => "目標" };
            Show(TargetLabel, hasTarget); Show(TargetBox, hasTarget);
            Show(BrowseTargetButton, item.Type is ItemType.App or ItemType.Shortcut or ItemType.Path);
            Show(ArgsLabel, exeLike || item.Type == ItemType.Path); Show(ArgsBox, exeLike || item.Type == ItemType.Path);
            Show(WorkDirLabel, exeLike); Show(WorkDirBox, exeLike); Show(BrowseDirButton, exeLike);
            Show(AdminBox, exeLike);
            Show(ResetIconButton, hasTarget);
            TargetBox.IsReadOnly = item.Type == ItemType.Uwp;

            ChangeIconButton.Click += (_, _) => PickIcon();
            ResetIconButton.Click += (_, _) =>
            {
                _resetIcon = true;
                _newIcon = null;
                IconPreview.Source = PreviewDefaultIcon();
            };
            BrowseTargetButton.Click += (_, _) => BrowseTarget();
            BrowseDirButton.Click += (_, _) =>
            {
                var d = new Microsoft.Win32.OpenFolderDialog { Title = "選擇工作目錄" };
                if (d.ShowDialog(this) == true) WorkDirBox.Text = d.FolderName;
            };
            OkButton.Click += (_, _) => Commit();
            Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
        }

        private static void Show(UIElement e, bool visible) => e.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        private BitmapSource? PreviewDefaultIcon()
        {
            var tmp = new LaunchItem { Type = _item.Type, Name = NameBox.Text, Target = TargetBox.Text, SourceLink = _item.SourceLink };
            return tmp.Type switch
            {
                ItemType.Uwp => IconService.ExtractFromShell(@"shell:AppsFolder\" + tmp.Target),
                ItemType.Url => IconService.ExtractBrowserIcon(),
                ItemType.Shortcut when tmp.SourceLink != null && File.Exists(tmp.SourceLink) => IconService.ExtractFromShell(tmp.SourceLink),
                _ => File.Exists(tmp.Target) || Directory.Exists(tmp.Target) ? IconService.ExtractFromShell(tmp.Target) : null,
            } ?? IconService.MakeLetterIcon(tmp.Name, tmp.Type);
        }

        private void PickIcon()
        {
            var d = new Microsoft.Win32.OpenFileDialog
            {
                Title = "選擇圖示",
                Filter = "圖片或程式|*.png;*.ico;*.jpg;*.jpeg;*.bmp;*.gif;*.exe;*.dll|所有檔案|*.*",
            };
            if (d.ShowDialog(this) != true) return;
            var img = IconService.LoadImageFile(d.FileName);
            if (img == null) { MessageBox.Show(this, "無法讀取這個圖示檔", "編輯項目"); return; }
            _newIcon = img;
            _resetIcon = false;
            IconPreview.Source = img;
        }

        private void BrowseTarget()
        {
            var d = new Microsoft.Win32.OpenFileDialog
            {
                Title = "選擇目標",
                Filter = "程式與捷徑|*.exe;*.lnk;*.bat;*.cmd|所有檔案|*.*",
                DereferenceLinks = false,
            };
            if (d.ShowDialog(this) != true) return;
            TargetBox.Text = d.FileName;
        }

        private void Commit()
        {
            var name = NameBox.Text.Trim();
            if (name.Length == 0) { MessageBox.Show(this, "請輸入名稱", "編輯項目"); return; }
            _item.Name = name;

            if (_item.Type != ItemType.Folder && _item.Type != ItemType.Uwp)
            {
                var target = TargetBox.Text.Trim().Trim('"');
                if (_item.Type == ItemType.Url)
                {
                    var u = Importer.FromUrl(name, target, out var err);
                    if (u == null) { MessageBox.Show(this, err, "編輯項目"); return; }
                    _item.Target = u.Target;
                }
                else if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(target)
                         && !string.Equals(target, _item.SourceLink, StringComparison.OrdinalIgnoreCase))
                {
                    // A new shortcut was chosen: read its target and arguments.
                    var info = ShellLinkHelper.Read(target);
                    _item.Type = ItemType.Shortcut;
                    _item.SourceLink = target;
                    _item.Target = info?.Target ?? "";
                    if (ArgsBox.Text == _item.Args) ArgsBox.Text = info?.Args ?? "";
                    if (WorkDirBox.Text == _item.WorkingDir) WorkDirBox.Text = info?.WorkingDir ?? "";
                }
                else if (!string.Equals(target, _item.Target, StringComparison.OrdinalIgnoreCase)
                         && !(_item.Type == ItemType.Shortcut && string.Equals(target, _item.SourceLink, StringComparison.OrdinalIgnoreCase)))
                {
                    _item.Target = target;
                    if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { _item.Type = ItemType.App; _item.SourceLink = null; }
                }
            }
            _item.Args = ArgsBox.Text.Trim();
            _item.WorkingDir = WorkDirBox.Text.Trim().Trim('"');
            _item.RunAsAdmin = AdminBox.IsChecked == true;

            try
            {
                if (_newIcon != null) _item.Icon = IconService.SavePng(_newIcon, _item.Id);
                else if (_resetIcon && _item.Type != ItemType.Folder) _item.Icon = IconService.CreateIconFor(_item);
            }
            catch (Exception ex) { Log.Write("Save icon: " + ex.Message); }

            DialogResult = true;
        }
    }
}
