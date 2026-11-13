using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using MyLaunchpad.Core;

namespace MyLaunchpad.UI
{
    public partial class AppPickerWindow : Window
    {
        // ---- elements from AppPickerWindow.xaml (filled by XamlLoader) ----
        private TextBox FilterBox = null!;
        private CheckBox OnlyStoreBox = null!;
        private TextBlock StatusText = null!;
        private Button OkButton = null!;
        private ListBox AppList = null!;

        public sealed class Row : INotifyPropertyChanged
        {
            public AppsFolderEntry Entry { get; init; } = null!;
            public string Name => Entry.Name;
            public bool CanAdd { get; init; } = true;
            public string Note => CanAdd ? "" : "（已加入）";
            private bool _checked;
            public bool IsChecked { get => _checked; set { _checked = value; OnChanged(); } }
            private BitmapSource? _icon;
            public BitmapSource? Icon { get => _icon; set { _icon = value; OnChanged(); } }
            public event PropertyChangedEventHandler? PropertyChanged;
            private void OnChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
        }

        private readonly List<Row> _rows = new();
        private readonly HashSet<string> _existing;
        private volatile bool _closed;
        private ICollectionView? _view;

        public List<AppsFolderEntry> Selected { get; } = new();

        public AppPickerWindow(Config cfg)
        {
            Title = "新增 Microsoft Store 應用";
            Width = 520;
            Height = 640;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Topmost = true;
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft JhengHei UI");
            FontSize = 14;
            XamlLoader.Load(this, "AppPickerWindow.xaml");
            _existing = new HashSet<string>(cfg.AllLaunchable().Where(i => i.Type == ItemType.Uwp).Select(i => i.Target), StringComparer.OrdinalIgnoreCase);
            StatusText.Text = "讀取中…";
            OkButton.IsEnabled = false;
            FilterBox.TextChanged += (_, _) => _view?.Refresh();
            OnlyStoreBox.Checked += (_, _) => _view?.Refresh();
            OnlyStoreBox.Unchecked += (_, _) => _view?.Refresh();
            OkButton.Click += (_, _) =>
            {
                Selected.AddRange(_rows.Where(r => r.IsChecked && r.CanAdd).Select(r => r.Entry));
                DialogResult = true;
            };
            Closed += (_, _) => _closed = true;
            Loaded += (_, _) => { FilterBox.Focus(); StartLoading(); };
        }

        private void StartLoading()
        {
            // Shell objects want a single-threaded apartment, so the list and icons load on their own STA thread.
            var t = new Thread(() =>
            {
                List<AppsFolderEntry> list;
                try { list = AppsFolder.List(); }
                catch (Exception ex)
                {
                    Log.Write("AppsFolder list failed: " + ex);
                    Dispatcher.BeginInvoke(() => StatusText.Text = "無法讀取應用清單：" + ex.Message);
                    return;
                }
                if (_closed) return;
                var rows = list.Select(e => new Row { Entry = e, CanAdd = !_existing.Contains(e.ParsingName) }).ToList();
                Dispatcher.Invoke(() => Populate(rows));
                // Visible order first: packaged apps, then the rest.
                foreach (var r in rows.OrderBy(r => r.Entry.IsPackaged ? 0 : 1))
                {
                    if (_closed) return;
                    var icon = IconService.ExtractFromShell(@"shell:AppsFolder\" + r.Entry.ParsingName, 48);
                    if (icon != null) Dispatcher.BeginInvoke(() => r.Icon = icon);
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        private void Populate(List<Row> rows)
        {
            _rows.AddRange(rows);
            _view = CollectionViewSource.GetDefaultView(_rows);
            _view.Filter = o =>
            {
                var r = (Row)o;
                if (OnlyStoreBox.IsChecked == true && !r.Entry.IsPackaged) return false;
                var q = FilterBox.Text.Trim();
                return q.Length == 0 || r.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase);
            };
            AppList.ItemsSource = _view;
            StatusText.Text = $"共 {_rows.Count(r => r.Entry.IsPackaged)} 個 Store 應用，{_rows.Count} 個應用";
            OkButton.IsEnabled = true;
        }
    }
}
