using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using MyLaunchpad.Core;

namespace MyLaunchpad.UI
{
    /// <summary>
    /// A normal window (it stays open while you work in File Explorer) that collects many items by drag and drop,
    /// lets you check, rename and group them, then adds them to the launcher in one go.
    /// </summary>
    public partial class QuickSetupWindow : Window
    {
        // ---- elements from QuickSetupWindow.xaml (filled by XamlLoader) ----
        private Button OpenUserStartButton = null!;
        private Button OpenCommonStartButton = null!;
        private Button OpenDesktopButton = null!;
        private Button AddStoreButton = null!;
        private Button AddUrlButton = null!;
        private Button AddFilesButton = null!;
        private DockPanel ListPanel = null!;
        private ListBox StageList = null!;
        private StackPanel EmptyPanel = null!;
        private Border DropHighlight = null!;
        private CheckBox ExpandBox = null!;
        private CheckBox SkipJunkBox = null!;
        private CheckBox GroupFoldersBox = null!;
        private Button SelectAllButton = null!;
        private Button SelectNoneButton = null!;
        private Button ClearButton = null!;
        private Button OkButton = null!;
        private Button CloseButton = null!;
        private TextBlock StatusText = null!;

        public sealed class Row : INotifyPropertyChanged
        {
            public LaunchItem Item { get; init; } = null!;
            public string Name { get => Item.Name; set { Item.Name = value; OnChanged(); } }
            private string _group = "";
            public string Group { get => _group; set { _group = value ?? ""; OnChanged(); } }
            public string Detail { get; init; } = "";
            private bool _checked = true;
            public bool IsChecked { get => _checked; set { _checked = value; OnChanged(); } }
            private BitmapSource? _icon;
            public BitmapSource? Icon { get => _icon; set { _icon = value; OnChanged(); } }
            public event PropertyChangedEventHandler? PropertyChanged;
            private void OnChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
        }

        private readonly Config _cfg;
        private readonly Func<IList<(LaunchItem item, string group)>, ImportResult> _commit;
        private readonly ObservableCollection<Row> _rows = new();
        private readonly ConcurrentQueue<Row> _iconQueue = new();
        private int _iconWorker;
        private volatile bool _closed;
        private BitmapSource? _browserIcon;
        private bool _browserIconLoaded;

        /// <summary>True once items were added to the launcher.</summary>
        public bool Committed { get; private set; }

        public QuickSetupWindow(Config cfg, Func<IList<(LaunchItem item, string group)>, ImportResult> commit)
        {
            _cfg = cfg;
            _commit = commit;

            Title = "快速建立 - MyLaunchpad";
            var wa = SystemParameters.WorkArea;
            Width = Math.Min(940, wa.Width * 0.6);
            Height = Math.Min(720, wa.Height * 0.9);
            // Sit on the left so File Explorer fits beside it.
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = wa.Left + 24;
            Top = wa.Top + (wa.Height - Height) / 2;
            MinWidth = 640;
            MinHeight = 420;
            ShowInTaskbar = true;
            AllowDrop = true;
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft JhengHei UI");
            FontSize = 14;
            try
            {
                using var s = typeof(QuickSetupWindow).Assembly.GetManifestResourceStream("app.ico");
                if (s != null) Icon = BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }
            catch { }
            XamlLoader.Load(this, "QuickSetupWindow.xaml");

            StageList.ItemsSource = _rows;
            _rows.CollectionChanged += (_, _) => UpdateState();
            StageList.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnListButton));

            OpenUserStartButton.Click += (_, _) => OpenFolder(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
            OpenCommonStartButton.Click += (_, _) => OpenFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
            OpenDesktopButton.Click += (_, _) => OpenFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddStoreButton.Click += (_, _) => AddStoreApps();
            AddUrlButton.Click += (_, _) => AddUrl();
            AddFilesButton.Click += (_, _) => AddFiles();
            SelectAllButton.Click += (_, _) => { foreach (var r in _rows) r.IsChecked = true; UpdateState(); };
            SelectNoneButton.Click += (_, _) => { foreach (var r in _rows) r.IsChecked = false; UpdateState(); };
            ClearButton.Click += (_, _) => { _rows.Clear(); StatusText.Text = ""; };
            OkButton.Click += (_, _) => Commit();
            CloseButton.Click += (_, _) => Close();

            PreviewDragEnter += OnDragOver;
            PreviewDragOver += OnDragOver;
            PreviewDragLeave += (_, e) =>
            {
                var p = e.GetPosition(this);
                if (p.X <= 0 || p.Y <= 0 || p.X >= ActualWidth || p.Y >= ActualHeight) DropHighlight.Visibility = Visibility.Collapsed;
            };
            PreviewDrop += OnDrop;

            Closing += OnClosing;
            Closed += (_, _) => _closed = true;
            UpdateState();
        }

        // ---------------- Drag and drop ----------------

        private static bool HasUsableData(IDataObject d) =>
            d.GetDataPresent(DataFormats.FileDrop) || d.GetDataPresent("UniformResourceLocatorW") ||
            d.GetDataPresent("UniformResourceLocator") || d.GetDataPresent(DataFormats.UnicodeText);

        private void OnDragOver(object sender, DragEventArgs e)
        {
            // Let text boxes in the list take dropped text normally.
            if (e.OriginalSource is DependencyObject d && FindAncestor<TextBox>(d) != null && !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            bool ok = HasUsableData(e.Data);
            e.Effects = ok ? DragDropEffects.Copy | DragDropEffects.Link : DragDropEffects.None;
            DropHighlight.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            DropHighlight.Visibility = Visibility.Collapsed;
            if (e.OriginalSource is DependencyObject d && FindAncestor<TextBox>(d) != null && !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            try
            {
                if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                {
                    StagePaths(files, fromDialog: false);
                    return;
                }
                string? url = ReadUrl(e.Data);
                if (url != null)
                {
                    var it = Importer.FromUrl("", url, out var err);
                    if (it == null) { StatusText.Text = err ?? "無法使用這個網址"; return; }
                    var added = Stage(it, "", out var why);
                    StatusText.Text = added != null ? "已加入清單：" + it.Name : why;
                    if (added != null) QueueIcons(new[] { added });
                    return;
                }
                StatusText.Text = "這個項目無法直接拖入。Microsoft Store 應用請按上方「Microsoft Store 應用…」。";
            }
            catch (Exception ex)
            {
                Log.Write("Quick setup drop failed: " + ex);
                StatusText.Text = "拖入失敗：" + ex.Message;
            }
        }

        private static string? ReadUrl(IDataObject d)
        {
            string? text = null;
            try
            {
                if (d.GetData("UniformResourceLocatorW") is MemoryStream w) text = Encoding.Unicode.GetString(w.ToArray());
                else if (d.GetData("UniformResourceLocator") is MemoryStream a) text = Encoding.Default.GetString(a.ToArray());
                else text = d.GetData(DataFormats.UnicodeText) as string;
            }
            catch { }
            text = text?.Trim('\0', ' ', '\r', '\n', '\t');
            if (string.IsNullOrEmpty(text)) return null;
            text = text.Split('\n')[0].Trim();
            return Uri.TryCreate(text, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") ? text : null;
        }

        // ---------------- Staging ----------------

        /// <summary>Adds paths passed on the command line ("--setup path..."), the same way as a drop.</summary>
        public void StageExternal(IReadOnlyList<string> paths)
        {
            if (paths.Count > 0) StagePaths(paths, fromDialog: false);
        }

        private void StagePaths(IReadOnlyList<string> paths, bool fromDialog)
        {
            var oldCursor = Cursor;
            Cursor = Cursors.Wait;
            try
            {
                int added = 0, dup = 0, junk = 0, bad = 0;
                var fresh = new List<Row>();
                var cleaned = paths.Select(p => p.Trim().Trim('"')).Where(p => p.Length > 0).ToList();
                // One folder on its own is treated as a root (its subfolders become groups);
                // several dropped folders each become a group named after the folder.
                bool singleRoot = cleaned.Count == 1;

                void One(string path, string group, bool filterJunk)
                {
                    var it = Importer.FromPath(path, out _);
                    if (it == null) { bad++; return; }
                    if (filterJunk && SkipJunkBox.IsChecked == true && Importer.IsJunk(path, it)) { junk++; return; }
                    var row = Stage(it, group, out _);
                    if (row == null) { dup++; return; }
                    fresh.Add(row);
                    added++;
                }

                foreach (var p in cleaned)
                {
                    if (Directory.Exists(p) && ExpandBox.IsChecked == true && !fromDialog)
                    {
                        var files = Importer.ExpandFolder(p);
                        if (files.Count == 0) { One(p, "", false); continue; } // nothing inside to launch: add the folder itself
                        string folderName = new DirectoryInfo(p).Name;
                        bool grouping = GroupFoldersBox.IsChecked == true;
                        foreach (var (f, g) in files)
                        {
                            string group = !grouping ? "" : singleRoot ? g : folderName;
                            One(f, group, filterJunk: true);
                        }
                    }
                    else One(p, "", false);
                }

                var parts = new List<string>();
                parts.Add(added > 0 ? $"已加入清單 {added} 個" : "沒有新的項目");
                if (dup > 0) parts.Add($"{dup} 個重複已略過");
                if (junk > 0) parts.Add($"{junk} 個解除安裝/說明檔已略過");
                if (bad > 0) parts.Add($"{bad} 個無法讀取");
                StatusText.Text = string.Join("，", parts);
                if (fresh.Count > 0) StageList.ScrollIntoView(fresh[0]);
                QueueIcons(fresh);
            }
            finally { Cursor = oldCursor; }
        }

        /// <summary>Adds one item to the list. Returns null when it is already in the launcher or in the list.</summary>
        private Row? Stage(LaunchItem it, string group, out string reason)
        {
            reason = "";
            if (Importer.IsDuplicate(_cfg, it)) { reason = "「" + it.Name + "」已在啟動器中"; return null; }
            if (_rows.Any(r => Importer.SameTarget(r.Item, it))) { reason = "「" + it.Name + "」已在清單中"; return null; }
            var row = new Row { Item = it, Group = group, Detail = DetailOf(it) };
            _rows.Add(row);
            return row;
        }

        private static string DetailOf(LaunchItem it) => it.Type switch
        {
            ItemType.Uwp => "Microsoft Store 應用",
            ItemType.Url => it.Target,
            ItemType.Shortcut => string.IsNullOrEmpty(it.Target) ? it.SourceLink ?? "" : it.Target + (string.IsNullOrEmpty(it.Args) ? "" : " " + it.Args),
            _ => it.Target,
        };

        private void OnListButton(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is Button b && b.Tag is Row r)
            {
                _rows.Remove(r);
                e.Handled = true;
            }
        }

        private void UpdateState()
        {
            bool any = _rows.Count > 0;
            EmptyPanel.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            ListPanel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            int n = _rows.Count(r => r.IsChecked);
            OkButton.Content = n > 0 ? $"加入啟動器（{n}）" : "加入啟動器";
            OkButton.IsEnabled = n > 0;
            SelectAllButton.IsEnabled = SelectNoneButton.IsEnabled = ClearButton.IsEnabled = any;
            foreach (var r in _rows)
            {
                r.PropertyChanged -= OnRowChanged;
                r.PropertyChanged += OnRowChanged;
            }
        }

        private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Row.IsChecked))
            {
                int n = _rows.Count(r => r.IsChecked);
                OkButton.Content = n > 0 ? $"加入啟動器（{n}）" : "加入啟動器";
                OkButton.IsEnabled = n > 0;
            }
        }

        // ---------------- Icons (loaded in the background) ----------------

        private void QueueIcons(IEnumerable<Row> rows)
        {
            foreach (var r in rows) _iconQueue.Enqueue(r);
            if (Interlocked.CompareExchange(ref _iconWorker, 1, 0) != 0) return;
            var t = new Thread(IconWorker) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA); // shell icon calls want a single-threaded apartment
            t.Start();
        }

        private void IconWorker()
        {
            while (true)
            {
                while (!_closed && _iconQueue.TryDequeue(out var r))
                {
                    BitmapSource? img = null;
                    try
                    {
                        var it = r.Item;
                        if (it.Type == ItemType.Url)
                        {
                            if (!_browserIconLoaded) { _browserIcon = IconService.ExtractBrowserIcon(); _browserIconLoaded = true; }
                            img = _browserIcon;
                        }
                        else
                        {
                            string src = it.Type switch
                            {
                                ItemType.Uwp => @"shell:AppsFolder\" + it.Target,
                                ItemType.Shortcut => it.SourceLink ?? it.Target,
                                _ => it.Target,
                            };
                            img = IconService.ExtractFromShell(src, 48);
                        }
                        img ??= IconService.MakeLetterIcon(it.Name, it.Type);
                        if (!img.IsFrozen) img.Freeze();
                    }
                    catch (Exception ex) { Log.Write("Preview icon: " + ex.Message); }
                    if (img != null) Dispatcher.BeginInvoke(() => r.Icon = img);
                }
                Interlocked.Exchange(ref _iconWorker, 0);
                // Something may have been queued just as we were finishing.
                if (_closed || _iconQueue.IsEmpty || Interlocked.CompareExchange(ref _iconWorker, 1, 0) != 0) return;
            }
        }

        // ---------------- Other sources ----------------

        private static void OpenFolder(string path)
        {
            try
            {
                if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) { Log.Write("Open folder: " + ex.Message); }
        }

        private void AddStoreApps()
        {
            var dlg = new AppPickerWindow(_cfg) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.Selected.Count == 0) return;
            var fresh = new List<Row>();
            int dup = 0;
            foreach (var e in dlg.Selected)
            {
                var row = Stage(Importer.FromAppsFolder(e), "", out _);
                if (row != null) fresh.Add(row); else dup++;
            }
            StatusText.Text = $"已加入清單 {fresh.Count} 個 Store 應用" + (dup > 0 ? $"，{dup} 個重複已略過" : "");
            if (fresh.Count > 0) StageList.ScrollIntoView(fresh[0]);
            QueueIcons(fresh);
        }

        private void AddUrl()
        {
            var dlg = new AddUrlWindow { Owner = this };
            if (dlg.ShowDialog() != true) return;
            var it = Importer.FromUrl(dlg.ItemName, dlg.Url, out var err);
            if (it == null) { StatusText.Text = err ?? "網址格式不正確"; return; }
            var row = Stage(it, "", out var why);
            StatusText.Text = row != null ? "已加入清單：" + it.Name : why;
            if (row != null) { StageList.ScrollIntoView(row); QueueIcons(new[] { row }); }
        }

        private void AddFiles()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "選擇要加入的程式或檔案（可多選）",
                Filter = "程式與捷徑|*.exe;*.lnk;*.url;*.bat;*.cmd;*.ps1;*.msc|所有檔案|*.*",
                Multiselect = true,
                DereferenceLinks = false,
            };
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            if (Directory.Exists(programs)) dlg.InitialDirectory = programs;
            if (dlg.ShowDialog(this) != true) return;
            StagePaths(dlg.FileNames, fromDialog: true);
        }

        // ---------------- Finish ----------------

        private void Commit()
        {
            var chosen = _rows.Where(r => r.IsChecked).ToList();
            foreach (var r in chosen)
                if (string.IsNullOrWhiteSpace(r.Name)) r.Name = Path.GetFileNameWithoutExtension(r.Item.Target) is { Length: > 0 } n ? n : "未命名";
            if (chosen.Count == 0) { StatusText.Text = "請至少勾選一個項目"; return; }

            var oldCursor = Cursor;
            Cursor = Cursors.Wait;
            OkButton.IsEnabled = false;
            StatusText.Text = $"正在加入 {chosen.Count} 個項目，擷取圖示中…";
            // Let the status text paint before the (synchronous) icon extraction starts.
            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
            try
            {
                foreach (var r in chosen) r.Item.Name = r.Name.Trim();
                _commit(chosen.Select(r => (r.Item, r.Group.Trim())).ToList());
                Committed = true;
                Close();
            }
            catch (Exception ex)
            {
                Log.Write("Quick setup commit failed: " + ex);
                StatusText.Text = "加入失敗：" + ex.Message;
                OkButton.IsEnabled = true;
            }
            finally { Cursor = oldCursor; }
        }

        private void OnClosing(object? sender, CancelEventArgs e)
        {
            if (Committed) return;
            int n = _rows.Count(r => r.IsChecked);
            if (n == 0) return;
            if (MessageBox.Show(this, $"清單中還有 {n} 個勾選的項目尚未加入啟動器，確定要關閉嗎？", "快速建立",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                e.Cancel = true;
        }

        private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
        {
            while (d != null)
            {
                if (d is T t) return t;
                d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return null;
        }
    }
}
