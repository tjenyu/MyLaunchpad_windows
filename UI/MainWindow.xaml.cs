using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using MyLaunchpad.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Page = MyLaunchpad.Core.Page;
using Path = System.IO.Path;

namespace MyLaunchpad.UI
{
    public partial class MainWindow : Window
    {
        // ---- elements from MainWindow.xaml (filled by XamlLoader) ----
        private Grid Root = null!;
        private Image BackdropImage = null!;
        private ScaleTransform ContentScale = null!;
        private Rectangle Dim = null!;
        private Grid ContentRoot = null!;
        private TextBlock SearchHint = null!;
        private TextBox SearchBox = null!;
        private Button DoneButton = null!;
        private Button AddButton = null!;
        private Button SettingsButton = null!;
        private Grid PagesViewport = null!;
        private StackPanel PagesHost = null!;
        private TranslateTransform PagesShift = null!;
        private Canvas SearchCanvas = null!;
        private TextBlock EmptyHint = null!;
        private StackPanel EmptyPanel = null!;
        private Button QuickSetupButton = null!;
        private TextBlock NoResults = null!;
        private StackPanel Dots = null!;
        private Grid FolderOverlay = null!;
        private Rectangle FolderDim = null!;
        private Border FolderPanel = null!;
        private TextBox FolderName = null!;
        private WrapPanel FolderItems = null!;
        private Canvas DragLayer = null!;
        private Border Toast = null!;
        private TextBlock ToastText = null!;

        // ---------------- state ----------------
        private Config _cfg;
        private readonly Func<string, bool> _registerHotkey;

        private int _page;
        private int _cols = 7, _rows = 5;
        private double _vpW, _vpH, _cellW, _cellH, _originX, _originY;
        private bool _layoutDirty = true;

        private bool _editMode;
        private int _modalDepth;
        private int _menusOpen;
        private bool _hiding;
        private LaunchItem? _openFolder;

        private readonly List<Canvas> _pageCanvases = new();
        private readonly Dictionary<string, Tile> _tiles = new();
        private readonly Dictionary<string, Tile> _folderTiles = new();

        private List<LaunchItem> _results = new();
        private int _sel;

        // pointer interaction
        private enum PressKind { None, Tile, Background, Drag }
        private PressKind _press = PressKind.None;
        private Point _pressPt;
        private DateTime _pressTime;
        private Tile? _pressTile;
        private bool _pressInFolder;
        private bool _longPressFired;
        private bool _swiping;
        private readonly DispatcherTimer _longPressTimer = new() { Interval = TimeSpan.FromMilliseconds(550) };

        // dragging
        private string? _dragId;
        private bool _dragFromFolder;
        private FrameworkElement? _ghost;
        private string? _mergeTargetId;
        private int _edgeDir;
        private readonly DispatcherTimer _edgeTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
        // Icons only make room after the pointer rests on a slot for a moment, so passing over an icon
        // on the way to another one does not shuffle everything (and folders can still be made).
        private readonly DispatcherTimer _reorderTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private int _reorderCandidate = -1;
        private DateTime _lastWheel;
        private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };

        private static readonly SolidColorBrush ShadowBrush = CreateFrozen(Color.FromArgb(150, 0, 0, 0));
        private static SolidColorBrush CreateFrozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        private int IconSize => Math.Clamp(_cfg.Settings.IconSize, 40, 160);
        private int Capacity => _cols * _rows;
        private bool Searching => SearchBox.Text.Trim().Length > 0;

        private sealed class Tile
        {
            public LaunchItem Item = null!;
            public Grid Root = null!;
            public Grid IconHost = null!;
            public ScaleTransform Scale = null!;
            public RotateTransform Rotate = null!;
            public Border DeleteBadge = null!;
            public Border Highlight = null!;
            public bool InFolder;
        }

        public MainWindow(Config cfg, Func<string, bool> registerHotkey)
        {
            Title = "MyLaunchpad";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 0; Top = 0; Width = 800; Height = 600;
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 16, 20));
            AllowDrop = true;
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft JhengHei UI");
            UseLayoutRounding = true;
            XamlLoader.Load(this, "MainWindow.xaml");
            _cfg = cfg;
            _registerHotkey = registerHotkey;

            _longPressTimer.Tick += (_, _) => OnLongPress();
            _edgeTimer.Tick += (_, _) => OnEdgeTimer();
            _reorderTimer.Tick += (_, _) => ApplyReorder();
            _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };

            SearchBox.TextChanged += (_, _) => OnSearchChanged();
            AddButton.Click += (_, _) => OpenAddMenu(AddButton);
            SettingsButton.Click += (_, _) => OpenSettings();
            DoneButton.Click += (_, _) => SetEditMode(false);
            QuickSetupButton.Click += (_, _) => OpenQuickSetup();
            FolderDim.MouseLeftButtonUp += (_, e) => { if (_press != PressKind.Drag) { CloseFolder(); e.Handled = true; } };
            FolderName.LostFocus += (_, _) => CommitFolderName();
            FolderName.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitFolderName(); SearchBox.Focus(); e.Handled = true; } };

            PreviewMouseLeftButtonDown += OnPreviewDown;
            PreviewMouseMove += OnPreviewMove;
            PreviewMouseLeftButtonUp += OnPreviewUp;
            PreviewMouseWheel += OnWheel;
            PreviewKeyDown += OnKey;
            PreviewTextInput += OnTextInput;
            MouseRightButtonUp += OnRightClick;
            Deactivated += (_, _) =>
            {
                if (_warming) return;
                // A context menu or dialog of our own does not count as leaving the launcher.
                if (_modalDepth == 0 && _menusOpen == 0 && IsVisible && !_hiding) HideLauncher();
            };
            Drop += OnDrop;
            DragOver += (_, e) => { e.Effects = DragDropEffects.Copy; e.Handled = true; };
            SizeChanged += (_, _) =>
            {
                if (!IsVisible || _warming) return;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    // Only rebuild if the real size differs from the size the icons were laid out for.
                    if (IsVisible && !_warming && (Math.Abs(PagesViewport.ActualWidth - _vpW) > 2 || Math.Abs(PagesViewport.ActualHeight - _vpH) > 2))
                    {
                        _layoutDirty = true;
                        RefreshAll();
                    }
                });
            };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(() => { _layoutDirty = true; ScheduleRewarm(); });
            // After sleep, unlocking or a remote-desktop reconnect the graphics device is rebuilt on the next draw;
            // do that now, off screen, instead of on the next open.
            Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) =>
            {
                if (e.Mode == Microsoft.Win32.PowerModes.Resume) Dispatcher.BeginInvoke(ScheduleRewarm);
            };
            Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
            {
                if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock or Microsoft.Win32.SessionSwitchReason.ConsoleConnect
                    or Microsoft.Win32.SessionSwitchReason.RemoteConnect or Microsoft.Win32.SessionSwitchReason.SessionLogon)
                    Dispatcher.BeginInvoke(ScheduleRewarm);
            };

            SourceInitialized += (_, _) =>
            {
                // Keep the launcher out of Alt+Tab.
                var h = new WindowInteropHelper(this).Handle;
                Native.SetWindowLong(h, Native.GWL_EXSTYLE, Native.GetWindowLong(h, Native.GWL_EXSTYLE) | Native.WS_EX_TOOLWINDOW);
            };
        }

        public void ReplaceConfig(Config cfg)
        {
            _cfg = cfg;
            _page = 0;
            _layoutDirty = true;
            _contentDirty = true;
            if (IsVisible) RefreshAll();
        }

        // =====================================================================
        // Show / hide
        // =====================================================================

        public void Toggle()
        {
            if (_warming) EndWarmUp();
            if (IsVisible && !_hiding) HideLauncher(); else ShowLauncher();
        }

        // Screen the launcher is laid out for (pixels) and that screen's scale factor.
        private Drawing.Rectangle _screen = Forms.Screen.PrimaryScreen?.Bounds ?? new Drawing.Rectangle(0, 0, 1920, 1080);
        private double _dpiScale = 1;
        private string _builtKey = "";
        private bool _contentDirty = true;
        private bool _warming;
        private int _showGeneration;
        private readonly ImageBrush _screenBrush = new() { Stretch = Stretch.Fill };
        private DateTime _lastOpen = DateTime.Now;

        public void ShowLauncher()
        {
            if (_warming) EndWarmUp();
            if (IsVisible && !_hiding) { Activate(); return; }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            double idleMin = (DateTime.Now - _lastOpen).TotalMinutes;
            _lastOpen = DateTime.Now;
            long wsBefore = Environment.WorkingSet;
            int gcBefore = GC.CollectionCount(2);
            _hiding = false;
            int gen = ++_showGeneration;

            var b = Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
            _screen = b;
            _dpiScale = ScreenCapture.ScaleFor(b);

            // Everything heavy happens before the window appears, so the animation never loses frames to it.
            StopAnimations();
            var shot = ScreenCapture.Capture(b, Math.Clamp(_cfg.Settings.Blur, 0, 80));
            long captureMs = timer.ElapsedMilliseconds;
            // The window first looks exactly like the screen; then the blurred copy, the dimming and the icons fade in.
            if (shot.Sharp != null) { _screenBrush.ImageSource = shot.Sharp; Background = _screenBrush; }
            else Background = new SolidColorBrush(Color.FromRgb(16, 16, 20));
            BackdropImage.Source = shot.Blurred;
            BackdropImage.Opacity = 0;
            Dim.Opacity = 0;
            ContentRoot.Opacity = 0;
            ContentScale.ScaleX = ContentScale.ScaleY = 1.06;

            SetEditMode(false);
            CloseFolder();
            if (SearchBox.Text.Length > 0) SearchBox.Text = "";
            EnsureBuilt();
            long buildMs = timer.ElapsedMilliseconds - captureMs;
            // While zooming, draw the icons once into a bitmap and scale that, instead of redrawing every icon each frame.
            ContentRoot.CacheMode = new BitmapCache();

            var helper = new WindowInteropHelper(this);
            helper.EnsureHandle();
            Native.SetWindowPos(helper.Handle, Native.HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, Native.SWP_NOACTIVATE);
            Show();
            Native.SetWindowPos(helper.Handle, Native.HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, Native.SWP_SHOWWINDOW);
            Activate();
            Native.ForceForeground(helper.Handle);
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
            long showMs = timer.ElapsedMilliseconds - captureMs - buildMs;

            // Record where the time went when an open is slow (time until the first frame is on screen).
            AfterFrames(1, () =>
            {
                long total = timer.ElapsedMilliseconds;
                if (total <= 150) return;
                long firstFrameMs = total - captureMs - buildMs - showMs;
                Log.Write($"Slow open: total {total} ms = capture {captureMs} + build {buildMs} + show {showMs} + first frame {firstFrameMs}; " +
                          $"idle {idleMin:F0} min, memory {wsBefore >> 20}→{Environment.WorkingSet >> 20} MB, full GCs {GC.CollectionCount(2) - gcBefore}");
            });

            // Start the animation only once the first frame is on screen, so it plays from its first frame.
            AfterFrames(2, () =>
            {
                if (gen != _showGeneration || _hiding || !IsVisible) return;
                var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
                var dur = TimeSpan.FromMilliseconds(260);
                BackdropImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
                Dim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.36, dur) { EasingFunction = ease });
                ContentRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
                var zoom = new DoubleAnimation(1.06, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease };
                zoom.Completed += (_, _) =>
                {
                    // Back to live drawing for sharp text and hover effects.
                    if (gen == _showGeneration && !_hiding) ContentRoot.CacheMode = null;
                    // Everything an open needs has just been used: ask Windows to keep it in memory while hidden.
                    Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, ProcessTuning.KeepResident);
                };
                ContentScale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
                ContentScale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
            });
        }

        public void HideLauncher(bool instant = false)
        {
            if (!IsVisible || _hiding) return;
            CancelDrag();
            CommitFolderName();
            if (instant)
            {
                FinishHide();
                return;
            }
            _hiding = true;
            int gen = ++_showGeneration;
            ContentRoot.CacheMode = new BitmapCache();
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseIn };
            var dur = TimeSpan.FromMilliseconds(160);
            var fade = new DoubleAnimation(0, dur) { EasingFunction = ease };
            fade.Completed += (_, _) => { if (_hiding && gen == _showGeneration) FinishHide(); };
            ContentRoot.BeginAnimation(OpacityProperty, fade);
            // Fading out the blur and dimming reveals the sharp screenshot, which matches the real desktop underneath.
            Dim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, dur) { EasingFunction = ease });
            BackdropImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, dur) { EasingFunction = ease });
            var zoom = new DoubleAnimation(1.04, dur) { EasingFunction = ease };
            ContentScale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
            ContentScale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        }

        private void FinishHide()
        {
            _hiding = false;
            _showGeneration++;
            Hide();
            StopAnimations();
            ContentRoot.CacheMode = null;
            SetEditMode(false);
            CloseFolder();
            // The screenshot bitmaps are kept and reused by the next open (allocating new ones each time
            // made memory grow until a large clean-up landed in the middle of an open).
            // Rebuild the icons while nothing is on screen (this also refreshes "file missing" marks),
            // so the next open has nothing to build.
            _contentDirty = true;
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => { if (!IsVisible) EnsureBuilt(); });
        }

        private void StopAnimations()
        {
            BackdropImage.BeginAnimation(OpacityProperty, null);
            Dim.BeginAnimation(OpacityProperty, null);
            ContentRoot.BeginAnimation(OpacityProperty, null);
            ContentScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ContentScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }

        /// <summary>Runs an action after the given number of rendered frames.</summary>
        private static void AfterFrames(int frames, Action action)
        {
            EventHandler? h = null;
            h = (_, _) =>
            {
                if (--frames > 0) return;
                CompositionTarget.Rendering -= h;
                action();
            };
            CompositionTarget.Rendering += h;
        }

        /// <summary>
        /// Called once after start-up: builds the icons and draws the launcher once off screen, so the graphics
        /// device, shaders and fonts are ready and the first real open is as smooth as the later ones.
        /// </summary>
        public void WarmUp()
        {
            if (IsVisible) return;
            try
            {
                _screen = Forms.Screen.PrimaryScreen?.Bounds ?? _screen;
                _dpiScale = ScreenCapture.ScaleFor(_screen);
                EnsureBuilt();
                _warming = true;
                ShowActivated = false;
                ContentRoot.Opacity = 1;
                var helper = new WindowInteropHelper(this);
                helper.EnsureHandle();
                Left = -32000; Top = -32000;
                Native.SetWindowPos(helper.Handle, IntPtr.Zero, -32000, -32000, _screen.Width, _screen.Height, Native.SWP_NOACTIVATE);
                Show();
                Native.SetWindowPos(helper.Handle, IntPtr.Zero, -32000, -32000, _screen.Width, _screen.Height, Native.SWP_NOACTIVATE);
                ContentRoot.CacheMode = new BitmapCache();
                AfterFrames(3, () => { if (_warming) EndWarmUp(); });
            }
            catch (Exception ex)
            {
                Log.Write("Warm-up failed: " + ex.Message);
                EndWarmUp();
            }
        }

        private DispatcherTimer? _rewarmTimer;

        /// <summary>Warms up again a few seconds after the PC wakes or is unlocked (once things have settled).</summary>
        private void ScheduleRewarm()
        {
            _rewarmTimer?.Stop();
            _rewarmTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(4) };
            _rewarmTimer.Tick += (_, _) =>
            {
                _rewarmTimer!.Stop();
                if (!IsVisible && !_hiding && !ProcessTuning.FullScreenAppRunning()) WarmUp();
            };
            _rewarmTimer.Start();
        }

        private void EndWarmUp()
        {
            _warming = false;
            Hide();
            ContentRoot.CacheMode = null;
            ShowActivated = true;
        }

        // =====================================================================
        // Layout & rendering
        // =====================================================================

        /// <summary>Size of the icon area on the target screen, in device-independent units (works while hidden).</summary>
        private (double w, double h) ScreenViewport()
        {
            double scale = _dpiScale > 0 ? _dpiScale : 1;
            var m = PagesViewport.Margin;
            return (_screen.Width / scale - m.Left - m.Right, _screen.Height / scale - m.Top - m.Bottom);
        }

        private string LayoutKey() =>
            $"{_screen.Width}x{_screen.Height}@{_dpiScale:F2}|{_cfg.Settings.IconSize}|{_cfg.Settings.Columns}x{_cfg.Settings.Rows}";

        /// <summary>Builds the pages for the target screen if anything changed since the last build. Cheap otherwise.</summary>
        private void EnsureBuilt()
        {
            if (!_contentDirty && !_layoutDirty && LayoutKey() == _builtKey) return;
            var (w, h) = ScreenViewport();
            ComputeLayout(w, h);
            _layoutDirty = false;
            _cfg.Normalize(Capacity);
            RebuildPages();
        }

        private void ComputeLayout(double vpW, double vpH)
        {
            _vpW = Math.Max(200, vpW);
            _vpH = Math.Max(150, vpH);
            int s = IconSize;
            double minCellW = s * 1.9, minCellH = s + 58;
            _cols = _cfg.Settings.Columns > 0 ? _cfg.Settings.Columns : Math.Clamp((int)((_vpW - 80) / minCellW), 3, 9);
            _rows = _cfg.Settings.Rows > 0 ? _cfg.Settings.Rows : Math.Clamp((int)(_vpH / minCellH), 2, 6);
            _cellW = Math.Min((_vpW - 80) / _cols, s * 2.6);
            _cellH = Math.Min(_vpH / _rows, s + 90);
            _originX = (_vpW - _cols * _cellW) / 2;
            _originY = (_vpH - _rows * _cellH) / 2;
        }

        /// <summary>Recomputes the grid if needed, then rebuilds every page and the search view.</summary>
        private void RefreshAll()
        {
            if (_layoutDirty)
            {
                if (IsVisible && !_warming && PagesViewport.ActualWidth > 0) ComputeLayout(PagesViewport.ActualWidth, PagesViewport.ActualHeight);
                else { var (w, h) = ScreenViewport(); ComputeLayout(w, h); }
                _layoutDirty = false;
            }
            if (_press != PressKind.Drag) _cfg.Normalize(Capacity);
            RebuildPages();
            if (Searching) RenderSearch();
            if (_openFolder != null) RenderFolder();
        }

        private void RebuildPages()
        {
            _builtKey = LayoutKey();
            _contentDirty = false;
            PagesHost.Children.Clear();
            _pageCanvases.Clear();
            _tiles.Clear();
            for (int p = 0; p < _cfg.Pages.Count; p++)
            {
                var canvas = new Canvas { Width = _vpW, Height = _vpH, Background = Brushes.Transparent };
                _pageCanvases.Add(canvas);
                PagesHost.Children.Add(canvas);
                var items = _cfg.Pages[p].Items;
                for (int i = 0; i < items.Count; i++)
                {
                    var t = BuildTile(items[i], _cellW, _cellH, false);
                    _tiles[items[i].Id] = t;
                    var pos = CellPos(i);
                    Canvas.SetLeft(t.Root, pos.X);
                    Canvas.SetTop(t.Root, pos.Y);
                    canvas.Children.Add(t.Root);
                }
            }
            _page = Math.Clamp(_page, 0, _cfg.Pages.Count - 1);
            PagesShift.BeginAnimation(TranslateTransform.XProperty, null);
            PagesShift.X = -_page * _vpW;
            BuildDots();

            bool empty = !_cfg.AllTopLevel().Any();
            EmptyHint.Text = "還沒有任何項目\n按右上角 ＋ 或在空白處按右鍵加入程式\n也可以在檔案總管對檔案按右鍵 → 傳送到 → MyLaunchpad";
            EmptyPanel.Visibility = empty && !Searching ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Moves existing tiles of one page to their slots (used while dragging).</summary>
        private void LayoutPage(int page, bool animate)
        {
            if (page < 0 || page >= _cfg.Pages.Count) return;
            var items = _cfg.Pages[page].Items;
            for (int i = 0; i < items.Count; i++)
            {
                if (!_tiles.TryGetValue(items[i].Id, out var t)) continue;
                var pos = CellPos(i);
                if (animate)
                {
                    var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                    t.Root.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(pos.X, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
                    t.Root.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(pos.Y, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
                }
                else
                {
                    t.Root.BeginAnimation(Canvas.LeftProperty, null);
                    t.Root.BeginAnimation(Canvas.TopProperty, null);
                    Canvas.SetLeft(t.Root, pos.X);
                    Canvas.SetTop(t.Root, pos.Y);
                }
            }
        }

        private Point CellPos(int index) =>
            new(_originX + (index % _cols) * _cellW, _originY + (index / _cols) * _cellH);

        /// <summary>Distance from the top of a cell to the centre of its icon.</summary>
        private double IconCenterY(double cellH) => (cellH - (IconSize + 26)) / 2 + IconSize / 2.0;

        private void BuildDots()
        {
            Dots.Children.Clear();
            if (_cfg.Pages.Count <= 1 || Searching) return;
            for (int i = 0; i < _cfg.Pages.Count; i++)
            {
                int target = i;
                var dot = new Ellipse
                {
                    Width = 9, Height = 9, Margin = new Thickness(6, 0, 6, 0), Cursor = Cursors.Hand,
                    Fill = new SolidColorBrush(Color.FromArgb(i == _page ? (byte)240 : (byte)90, 255, 255, 255)),
                };
                var hit = new Border { Background = Brushes.Transparent, Padding = new Thickness(0, 8, 0, 8), Child = dot, Tag = "dot" };
                hit.MouseLeftButtonUp += (_, e) => { GoToPage(target); e.Handled = true; };
                Dots.Children.Add(hit);
            }
        }

        private void GoToPage(int page, bool animate = true)
        {
            page = Math.Clamp(page, 0, _cfg.Pages.Count - 1);
            _page = page;
            double to = -page * _vpW;
            if (animate)
            {
                var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                PagesShift.BeginAnimation(TranslateTransform.XProperty, a);
            }
            else
            {
                PagesShift.BeginAnimation(TranslateTransform.XProperty, null);
                PagesShift.X = to;
            }
            BuildDots();
        }

        private Tile BuildTile(LaunchItem item, double cellW, double cellH, bool inFolder)
        {
            int s = IconSize;
            var t = new Tile { Item = item, InFolder = inFolder };
            var root = new Grid { Width = cellW, Height = cellH, Background = Brushes.Transparent, Tag = t };
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

            var host = new Grid { Width = s, Height = s, RenderTransformOrigin = new Point(0.5, 0.5), HorizontalAlignment = HorizontalAlignment.Center };
            t.Scale = new ScaleTransform(1, 1);
            t.Rotate = new RotateTransform(0);
            var tg = new TransformGroup();
            tg.Children.Add(t.Scale);
            tg.Children.Add(t.Rotate);
            host.RenderTransform = tg;

            t.Highlight = new Border
            {
                Margin = new Thickness(-10), CornerRadius = new CornerRadius(s * 0.3),
                Background = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), Visibility = Visibility.Collapsed,
            };
            host.Children.Add(t.Highlight);

            bool missing = !item.IsFolder && Launcher.IsMissing(item);
            if (item.IsFolder) host.Children.Add(BuildFolderPreview(item, s));
            else
            {
                var img = new Image { Source = IconFor(item), Width = s, Height = s, Opacity = missing ? 0.4 : 1 };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                host.Children.Add(img);
            }

            if (missing)
            {
                host.Children.Add(new Border
                {
                    Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = new SolidColorBrush(Color.FromRgb(240, 150, 40)),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -4, -4),
                    Child = new TextBlock { Text = "!", Foreground = Brushes.White, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                    ToolTip = "找不到目標檔案",
                });
            }

            t.DeleteBadge = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Tag = "delete", Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Color.FromRgb(225, 225, 228)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)), BorderThickness = new Thickness(0.5),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(-8, -8, 0, 0),
                Visibility = _editMode ? Visibility.Visible : Visibility.Collapsed,
                Child = new TextBlock { Text = "\uE711", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(60, 60, 64)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                ToolTip = "從啟動器移除",
            };
            host.Children.Add(t.DeleteBadge);

            // A second, dark copy of the text one pixel lower works as a shadow without a per-icon effect,
            // which would have to be re-rendered every animation frame.
            double maxW = Math.Max(40, cellW - 10);
            var nameShadow = new TextBlock
            {
                Text = item.Name, Foreground = ShadowBrush, FontSize = 13, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = maxW, HorizontalAlignment = HorizontalAlignment.Center,
                RenderTransform = new TranslateTransform(0, 1), IsHitTestVisible = false,
            };
            var nameText = new TextBlock
            {
                Text = item.Name, Foreground = Brushes.White, FontSize = 13, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = maxW, HorizontalAlignment = HorizontalAlignment.Center,
            };
            var name = new Grid { Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            name.Children.Add(nameShadow);
            name.Children.Add(nameText);
            stack.Children.Add(host);
            stack.Children.Add(name);
            root.Children.Add(stack);
            root.ToolTip = BuildToolTip(item);
            ToolTipService.SetInitialShowDelay(root, 900);

            root.MouseEnter += (_, _) => { if (_press != PressKind.Drag && !_editMode) AnimateScale(t, 1.07); };
            root.MouseLeave += (_, _) => { if (_press != PressKind.Drag && !_editMode) AnimateScale(t, 1.0); };

            t.Root = root;
            t.IconHost = host;
            if (item.Id == _dragId) root.Opacity = 0;
            if (_editMode) StartJiggle(t);
            return t;
        }

        private static string BuildToolTip(LaunchItem it) => it.Type switch
        {
            ItemType.Folder => it.Name + $"（{it.Items?.Count ?? 0} 個項目）",
            ItemType.Uwp => it.Name + "\nMicrosoft Store 應用",
            ItemType.Url => it.Name + "\n" + it.Target,
            _ => it.Name + "\n" + it.Target + (string.IsNullOrEmpty(it.Args) ? "" : " " + it.Args),
        };

        private readonly Dictionary<string, BitmapSource> _letterIcons = new();
        private BitmapSource IconFor(LaunchItem it)
        {
            var img = IconService.Get(it.Icon);
            if (img != null) return img;
            if (!_letterIcons.TryGetValue(it.Id, out var l)) _letterIcons[it.Id] = l = IconService.MakeLetterIcon(it.Name, it.Type);
            return l;
        }

        private FrameworkElement BuildFolderPreview(LaunchItem folder, int s)
        {
            var grid = new UniformGrid { Columns = 3, Rows = 3, Margin = new Thickness(s * 0.12) };
            foreach (var child in (folder.Items ?? new()).Take(9))
            {
                var img = new Image { Source = IconFor(child), Margin = new Thickness(s * 0.03) };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                grid.Children.Add(img);
            }
            return new Border
            {
                Width = s, Height = s, CornerRadius = new CornerRadius(s * 0.24),
                Background = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), BorderThickness = new Thickness(1),
                Child = grid,
            };
        }

        private static void AnimateScale(Tile t, double to)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(120));
            t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }

        // =====================================================================
        // Edit mode
        // =====================================================================

        private void SetEditMode(bool on)
        {
            if (_editMode == on) return;
            _editMode = on;
            DoneButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            foreach (var t in _tiles.Values.Concat(_folderTiles.Values))
            {
                t.DeleteBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on) StartJiggle(t); else StopJiggle(t);
                AnimateScale(t, 1.0);
            }
        }

        private static readonly Random Rng = new();
        private static void StartJiggle(Tile t)
        {
            var a = new DoubleAnimation(-1.8, 1.8, TimeSpan.FromMilliseconds(120 + Rng.Next(40)))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromMilliseconds(Rng.Next(120)),
            };
            t.Rotate.BeginAnimation(RotateTransform.AngleProperty, a);
        }

        private static void StopJiggle(Tile t)
        {
            t.Rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            t.Rotate.Angle = 0;
        }

        // =====================================================================
        // Pointer input
        // =====================================================================

        private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
        {
            while (d != null)
            {
                if (d is T t) return t;
                d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return null;
        }

        private static Tile? TileFrom(DependencyObject? d)
        {
            while (d != null)
            {
                if (d is FrameworkElement fe && fe.Tag is Tile t) return t;
                d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return null;
        }

        private static bool IsDeleteBadge(DependencyObject? d)
        {
            while (d != null)
            {
                if (d is FrameworkElement fe)
                {
                    if (fe.Tag is string s && s == "delete") return true;
                    if (fe.Tag is Tile) return false;
                }
                d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return false;
        }

        /// <summary>True for buttons, text boxes, page dots and the search bar: clicks there are not launcher clicks.</summary>
        private static bool IsControl(DependencyObject? d)
        {
            while (d != null)
            {
                if (d is ButtonBase or TextBoxBase or ScrollBar) return true;
                if (d is FrameworkElement fe && fe.Tag is string tag && (tag == "dot" || tag == "control")) return true;
                d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return false;
        }

        private void OnPreviewDown(object sender, MouseButtonEventArgs e)
        {
            var src = e.OriginalSource as DependencyObject;
            if (IsControl(src)) return;

            if (_editMode && IsDeleteBadge(src))
            {
                var dt = TileFrom(src);
                if (dt != null) RemoveItem(dt.Item);
                e.Handled = true;
                return;
            }

            var tile = TileFrom(src);
            _pressPt = e.GetPosition(Root);
            _pressTime = DateTime.Now;
            _longPressFired = false;
            _swiping = false;

            if (tile != null)
            {
                _press = PressKind.Tile;
                _pressTile = tile;
                _pressInFolder = tile.InFolder;
                if (!_editMode && !Searching) _longPressTimer.Start();
                e.Handled = true;
            }
            else if (_openFolder != null)
            {
                _press = PressKind.None; // the dim area closes the folder in its own handler
            }
            else
            {
                _press = PressKind.Background;
                _pressTile = null;
            }
        }

        private void OnLongPress()
        {
            _longPressTimer.Stop();
            if (_press != PressKind.Tile) return;
            _longPressFired = true;
            SetEditMode(true);
        }

        private void OnPreviewMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            var pt = e.GetPosition(Root);
            var d = pt - _pressPt;

            switch (_press)
            {
                case PressKind.Tile:
                    if (d.Length < 7) return;
                    _longPressTimer.Stop();
                    bool held = (DateTime.Now - _pressTime).TotalMilliseconds > 300;
                    if (Searching) { _press = PressKind.None; return; }
                    if (_editMode || held)
                    {
                        if (!_editMode) SetEditMode(true);
                        BeginDrag(_pressTile!, pt);
                    }
                    else if (!_pressInFolder)
                    {
                        _press = PressKind.Background; // a quick flick on an icon swipes pages
                        _swiping = true;
                    }
                    break;

                case PressKind.Background:
                    if (Searching || _cfg.Pages.Count < 1) return;
                    if (Math.Abs(d.X) > 7) _swiping = true;
                    if (_swiping)
                    {
                        double x = -_page * _vpW + d.X;
                        if ((_page == 0 && d.X > 0) || (_page == _cfg.Pages.Count - 1 && d.X < 0)) x = -_page * _vpW + d.X * 0.3;
                        PagesShift.BeginAnimation(TranslateTransform.XProperty, null);
                        PagesShift.X = x;
                    }
                    break;

                case PressKind.Drag:
                    UpdateDrag(pt);
                    break;
            }
        }

        private void OnPreviewUp(object sender, MouseButtonEventArgs e)
        {
            _longPressTimer.Stop();
            var pt = e.GetPosition(Root);
            var d = pt - _pressPt;
            var kind = _press;
            _press = PressKind.None;

            switch (kind)
            {
                case PressKind.Tile:
                    e.Handled = true;
                    if (_longPressFired) return;
                    var t = _pressTile!;
                    if (t.Item.IsFolder) OpenFolder(t.Item);
                    else if (!_editMode) RunItem(t.Item);
                    break;

                case PressKind.Background:
                    if (_swiping)
                    {
                        if (d.X < -80) GoToPage(_page + 1);
                        else if (d.X > 80) GoToPage(_page - 1);
                        else GoToPage(_page);
                    }
                    else if (d.Length < 7 && !IsControl(e.OriginalSource as DependencyObject))
                    {
                        if (_editMode) SetEditMode(false);
                        else HideLauncher();
                    }
                    _swiping = false;
                    break;

                case PressKind.Drag:
                    e.Handled = true;
                    EndDrag();
                    break;
            }
        }

        private void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (_openFolder != null || Searching || _press == PressKind.Drag) return;
            if ((DateTime.Now - _lastWheel).TotalMilliseconds < 280) return;
            _lastWheel = DateTime.Now;
            GoToPage(_page + (e.Delta < 0 ? 1 : -1));
            e.Handled = true;
        }

        // =====================================================================
        // Dragging (reorder, change page, make folders, drag out of folders)
        // =====================================================================

        private void BeginDrag(Tile t, Point pt)
        {
            _press = PressKind.Drag;
            _dragId = t.Item.Id;
            _dragFromFolder = t.InFolder;
            _mergeTargetId = null;

            int s = IconSize;
            var dpi = VisualTreeHelper.GetDpi(this);
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(s * dpi.DpiScaleX), (int)Math.Ceiling(s * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            StopJiggle(t);
            t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            t.Scale.ScaleX = t.Scale.ScaleY = 1;
            t.IconHost.Children.OfType<Border>().Where(b => b.Tag as string == "delete").ToList().ForEach(b => b.Visibility = Visibility.Collapsed);
            rtb.Render(t.IconHost);
            _ghost = new Image { Source = rtb, Width = s * 1.12, Height = s * 1.12, Opacity = 0.92 };
            DragLayer.Children.Add(_ghost);
            t.Root.Opacity = 0;
            MoveGhost(pt);
            Mouse.Capture(Root, CaptureMode.SubTree);
        }

        private void MoveGhost(Point pt)
        {
            if (_ghost == null) return;
            Canvas.SetLeft(_ghost, pt.X - _ghost.Width / 2);
            Canvas.SetTop(_ghost, pt.Y - _ghost.Height / 2);
        }

        private void UpdateDrag(Point pt)
        {
            MoveGhost(pt);
            if (_dragId == null) return;

            if (_dragFromFolder && _openFolder != null)
            {
                var pp = Mouse.GetPosition(FolderPanel);
                bool inside = pp.X >= -20 && pp.Y >= -20 && pp.X <= FolderPanel.ActualWidth + 20 && pp.Y <= FolderPanel.ActualHeight + 20;
                if (!inside) { DragOutOfFolder(); return; }
                ReorderInFolder();
                return;
            }

            // Page edges flip pages after a short hold.
            int dir = pt.X < 60 ? -1 : pt.X > Root.ActualWidth - 60 ? 1 : 0;
            if (dir != _edgeDir)
            {
                _edgeDir = dir;
                _edgeTimer.Stop();
                if (dir != 0) _edgeTimer.Start();
            }
            if (dir != 0) return;

            var loc = _cfg.Locate(_dragId);
            if (loc == null) return;
            var list = _cfg.Pages[_page].Items;
            if (!ReferenceEquals(loc.Value.owner, list)) return;

            var vp = Mouse.GetPosition(PagesViewport);
            int c = (int)Math.Floor((vp.X - _originX) / _cellW);
            int r = (int)Math.Floor((vp.Y - _originY) / _cellH);
            if (c < 0 || r < 0 || c >= _cols || r >= _rows) { SetMergeTarget(null); return; }
            int idx = r * _cols + c;
            int from = list.FindIndex(i => i.Id == _dragId);

            // Over the middle of another icon → it becomes a folder target.
            bool draggingFolder = from >= 0 && list[from].IsFolder;
            if (idx < list.Count && idx != from && !draggingFolder)
            {
                var cell = CellPos(idx);
                var center = new Point(cell.X + _cellW / 2, cell.Y + IconCenterY(_cellH));
                if ((vp - center).Length < IconSize * 0.33)
                {
                    _reorderTimer.Stop();
                    _reorderCandidate = -1;
                    SetMergeTarget(list[idx].Id);
                    return;
                }
            }
            SetMergeTarget(null);

            idx = Math.Min(idx, list.Count - 1);
            if (idx == from || from < 0) { _reorderTimer.Stop(); _reorderCandidate = -1; return; }
            if (idx != _reorderCandidate)
            {
                _reorderCandidate = idx;
                _reorderTimer.Stop();
                _reorderTimer.Start();
            }
        }

        private void ApplyReorder()
        {
            _reorderTimer.Stop();
            int idx = _reorderCandidate;
            _reorderCandidate = -1;
            if (_press != PressKind.Drag || _dragId == null || _mergeTargetId != null || idx < 0) return;
            var list = _cfg.Pages[_page].Items;
            int from = list.FindIndex(i => i.Id == _dragId);
            if (from < 0 || idx == from || idx >= list.Count) return;
            var item = list[from];
            list.RemoveAt(from);
            list.Insert(idx, item);
            LayoutPage(_page, true);
        }

        private void SetMergeTarget(string? id)
        {
            if (_mergeTargetId == id) return;
            if (_mergeTargetId != null && _tiles.TryGetValue(_mergeTargetId, out var old))
            {
                old.Highlight.Visibility = Visibility.Collapsed;
                AnimateScale(old, 1.0);
            }
            _mergeTargetId = id;
            if (id != null && _tiles.TryGetValue(id, out var t))
            {
                t.Highlight.Visibility = Visibility.Visible;
                AnimateScale(t, 1.12);
            }
        }

        private void OnEdgeTimer()
        {
            if (_press != PressKind.Drag || _dragId == null || _edgeDir == 0) { _edgeTimer.Stop(); return; }
            var loc = _cfg.Locate(_dragId);
            if (loc == null) return;
            int target = _page + _edgeDir;
            if (target < 0) return;
            var current = _cfg.Pages[_page].Items;
            if (target >= _cfg.Pages.Count)
            {
                if (current.Count <= 1) return; // already alone on the last page
                _cfg.Pages.Add(new Page());
            }
            var item = current.First(i => i.Id == _dragId);
            current.Remove(item);
            var dest = _cfg.Pages[target].Items;
            if (dest.Count >= Capacity)
            {
                // Full page: the dragged icon takes the last slot, the icon there moves on to the next page.
                var bumped = dest[^1];
                dest.RemoveAt(dest.Count - 1);
                if (target + 1 >= _cfg.Pages.Count) _cfg.Pages.Add(new Page());
                _cfg.Pages[target + 1].Items.Insert(0, bumped);
            }
            dest.Add(item);
            // Drop the page we left if it is now empty.
            if (current.Count == 0 && _cfg.Pages.Count > 1)
            {
                _cfg.Pages.RemoveAt(_page);
                if (target > _page) target--;
            }
            _page = target;
            SetMergeTarget(null);
            RebuildPages();
            PagesShift.X = -(_page - _edgeDir) * _vpW;
            GoToPage(_page);
        }

        private void ReorderInFolder()
        {
            if (_openFolder?.Items == null || _dragId == null) return;
            var list = _openFolder.Items;
            int from = list.FindIndex(i => i.Id == _dragId);
            if (from < 0) return;
            for (int i = 0; i < FolderItems.Children.Count; i++)
            {
                if (FolderItems.Children[i] is not FrameworkElement fe) continue;
                var p = Mouse.GetPosition(fe);
                if (p.X >= 0 && p.Y >= 0 && p.X <= fe.ActualWidth && p.Y <= fe.ActualHeight)
                {
                    if (i != from && i < list.Count)
                    {
                        var it = list[from];
                        list.RemoveAt(from);
                        list.Insert(i, it);
                        RenderFolder();
                    }
                    return;
                }
            }
        }

        private void DragOutOfFolder()
        {
            if (_openFolder?.Items == null || _dragId == null) return;
            var item = _openFolder.Items.FirstOrDefault(i => i.Id == _dragId);
            if (item == null) return;
            _openFolder.Items.Remove(item);
            var folder = _openFolder;
            CloseFolder();
            _dragFromFolder = false;
            // Put it right after the folder it came from.
            var loc = _cfg.Locate(folder.Id);
            var list = loc?.owner ?? _cfg.Pages[_page].Items;
            int idx = list.IndexOf(folder);
            list.Insert(idx < 0 ? list.Count : idx + 1, item);
            if (folder.Items!.Count == 1 && idx >= 0) list[idx] = folder.Items[0];
            else if (folder.Items.Count == 0 && idx >= 0) list.RemoveAt(idx);
            // Over capacity: the last icon on this page moves on.
            if (list.Count > Capacity)
            {
                int pi = _cfg.Pages.FindIndex(p => ReferenceEquals(p.Items, list));
                var bumped = list.Last(i => i.Id != _dragId);
                list.Remove(bumped);
                if (pi + 1 >= _cfg.Pages.Count) _cfg.Pages.Add(new Page());
                _cfg.Pages[pi + 1].Items.Insert(0, bumped);
            }
            RebuildPages();
        }

        private void EndDrag()
        {
            _reorderTimer.Stop();
            _reorderCandidate = -1;
            _edgeTimer.Stop();
            _edgeDir = 0;
            Mouse.Capture(null);
            string? id = _dragId;
            string? merge = _mergeTargetId;
            SetMergeTarget(null);
            _dragId = null;
            if (_ghost != null) { DragLayer.Children.Remove(_ghost); _ghost = null; }
            if (id == null) return;

            if (merge != null) MergeIntoFolder(id, merge);

            bool wasFolder = _dragFromFolder;
            _dragFromFolder = false;
            SaveAndRefresh();
            if (wasFolder && _openFolder != null) RenderFolder();
        }

        private void CancelDrag()
        {
            if (_press == PressKind.Drag) EndDrag();
            _press = PressKind.None;
            _longPressTimer.Stop();
        }

        private void MergeIntoFolder(string draggedId, string targetId)
        {
            var src = _cfg.Locate(draggedId);
            var target = _cfg.Find(targetId);
            var tloc = _cfg.Locate(targetId);
            if (src == null || target == null || tloc == null || draggedId == targetId) return;
            var dragged = src.Value.owner.First(i => i.Id == draggedId);
            src.Value.owner.Remove(dragged);

            if (target.IsFolder)
            {
                target.Items ??= new();
                target.Items.Add(dragged);
            }
            else
            {
                var list = tloc.Value.owner;
                int idx = list.IndexOf(target);
                var folder = new LaunchItem { Type = ItemType.Folder, Name = "資料夾", Items = new() { target, dragged } };
                list[idx] = folder;
            }
        }

        // =====================================================================
        // Folders
        // =====================================================================

        private void OpenFolder(LaunchItem folder)
        {
            _openFolder = folder;
            FolderName.Text = folder.Name;
            FolderOverlay.Visibility = Visibility.Visible;
            RenderFolder();
            FolderPanel.RenderTransformOrigin = new Point(0.5, 0.5);
            var st = new ScaleTransform(0.85, 0.85);
            FolderPanel.RenderTransform = st;
            var a = new DoubleAnimation(0.85, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
            FolderOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
        }

        private void RenderFolder()
        {
            if (_openFolder == null) return;
            FolderItems.Children.Clear();
            _folderTiles.Clear();
            var items = _openFolder.Items ?? new();
            int perRow = Math.Clamp((int)Math.Ceiling(Math.Sqrt(Math.Max(1, items.Count))), 3, 6);
            FolderItems.MaxWidth = perRow * _cellW + 1;
            foreach (var it in items)
            {
                var t = BuildTile(it, _cellW, _cellH, true);
                _folderTiles[it.Id] = t;
                FolderItems.Children.Add(t.Root);
            }
        }

        private void CommitFolderName()
        {
            if (_openFolder == null) return;
            var name = FolderName.Text.Trim();
            if (name.Length > 0 && name != _openFolder.Name)
            {
                _openFolder.Name = name;
                Save();
                RebuildPages();
            }
        }

        private void CloseFolder()
        {
            if (_openFolder == null) { FolderOverlay.Visibility = Visibility.Collapsed; return; }
            CommitFolderName();
            _openFolder = null;
            _folderTiles.Clear();
            FolderItems.Children.Clear();
            FolderOverlay.Visibility = Visibility.Collapsed;
            if (_press != PressKind.Drag) SaveAndRefresh();
        }

        // =====================================================================
        // Search & keyboard
        // =====================================================================

        private void OnSearchChanged()
        {
            SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (Searching)
            {
                if (_editMode) SetEditMode(false);
                if (_openFolder != null) CloseFolder();
                var q = SearchBox.Text.Trim();
                _results = _cfg.AllLaunchable()
                    .Where(i => i.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                    .OrderBy(i => i.Name.StartsWith(q, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
                    .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Take(Capacity).ToList();
                _sel = 0;
                RenderSearch();
            }
            else
            {
                SearchCanvas.Visibility = Visibility.Collapsed;
                NoResults.Visibility = Visibility.Collapsed;
                PagesHost.Visibility = Visibility.Visible;
                EmptyPanel.Visibility = _cfg.AllTopLevel().Any() ? Visibility.Collapsed : Visibility.Visible;
                BuildDots();
            }
        }

        private void RenderSearch()
        {
            PagesHost.Visibility = Visibility.Collapsed;
            EmptyPanel.Visibility = Visibility.Collapsed;
            SearchCanvas.Visibility = Visibility.Visible;
            SearchCanvas.Children.Clear();
            Dots.Children.Clear();
            NoResults.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            for (int i = 0; i < _results.Count; i++)
            {
                var t = BuildTile(_results[i], _cellW, _cellH, false);
                if (i == _sel) t.Highlight.Visibility = Visibility.Visible;
                var pos = CellPos(i);
                Canvas.SetLeft(t.Root, pos.X);
                Canvas.SetTop(t.Root, pos.Y);
                SearchCanvas.Children.Add(t.Root);
            }
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (FolderName.IsKeyboardFocused && e.Key != Key.Escape) return;
            switch (e.Key)
            {
                case Key.Escape:
                    if (_press == PressKind.Drag) CancelDrag();
                    else if (_openFolder != null) CloseFolder();
                    else if (SearchBox.Text.Length > 0) SearchBox.Text = "";
                    else if (_editMode) SetEditMode(false);
                    else HideLauncher();
                    e.Handled = true;
                    break;
                case Key.Enter:
                    if (Searching && _results.Count > 0) { RunItem(_results[Math.Clamp(_sel, 0, _results.Count - 1)]); e.Handled = true; }
                    break;
                case Key.Left: case Key.Right: case Key.Up: case Key.Down:
                    if (Searching)
                    {
                        if (_results.Count == 0) break;
                        int step = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -_cols, _ => _cols };
                        _sel = Math.Clamp(_sel + step, 0, _results.Count - 1);
                        RenderSearch();
                        e.Handled = true;
                    }
                    else if (_openFolder == null && (e.Key == Key.Left || e.Key == Key.Right))
                    {
                        GoToPage(_page + (e.Key == Key.Right ? 1 : -1));
                        e.Handled = true;
                    }
                    break;
                case Key.PageDown: GoToPage(_page + 1); e.Handled = true; break;
                case Key.PageUp: GoToPage(_page - 1); e.Handled = true; break;
            }
        }

        private void OnTextInput(object sender, TextCompositionEventArgs e)
        {
            // Typing anywhere goes to the search box.
            if (Keyboard.FocusedElement is TextBoxBase) return;
            if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
            SearchBox.Focus();
            SearchBox.Text += e.Text;
            SearchBox.CaretIndex = SearchBox.Text.Length;
            e.Handled = true;
        }

        // =====================================================================
        // Actions
        // =====================================================================

        private void RunItem(LaunchItem it, bool admin = false)
        {
            if (it.IsFolder) { OpenFolder(it); return; }
            if (Launcher.IsMissing(it))
            {
                if (Ask($"找不到「{it.Name}」的目標檔案。\n要重新指定路徑嗎？", "項目失效")) Relink(it);
                return;
            }
            HideLauncher(instant: true);
            var err = Launcher.Launch(it, admin);
            if (err != null) MessageBox.Show(err, "MyLaunchpad", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void RemoveItem(LaunchItem it)
        {
            var loc = _cfg.Locate(it.Id);
            if (loc == null) return;
            loc.Value.owner.Remove(it);
            SaveAndRefresh();
            ConfigStore.CleanupIcons(_cfg);
            if (_openFolder != null)
            {
                if (_cfg.Find(_openFolder.Id) == null) CloseFolder(); else RenderFolder();
            }
        }

        private void DuplicateItem(LaunchItem it)
        {
            var loc = _cfg.Locate(it.Id);
            if (loc == null) return;
            var copy = it.CloneWithNewId();
            copy.Name = it.Name + " (2)";
            int idx = loc.Value.owner.IndexOf(it);
            loc.Value.owner.Insert(idx + 1, copy);
            SaveAndRefresh();
            if (_openFolder != null) RenderFolder();
            EditItem(copy); // usually done to give the copy different arguments
        }

        private void EditItem(LaunchItem it)
        {
            var dlg = new EditItemWindow(it);
            if (ShowModal(dlg) == true)
            {
                SaveAndRefresh();
                if (_openFolder != null) { FolderName.Text = _openFolder.Name; RenderFolder(); }
            }
        }

        private void Relink(LaunchItem it)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "重新指定「" + it.Name + "」的路徑",
                Filter = "程式與捷徑|*.exe;*.lnk;*.url;*.bat;*.cmd|所有檔案|*.*",
                DereferenceLinks = false,
            };
            try
            {
                var dir = Path.GetDirectoryName(it.Target);
                if (dir != null && Directory.Exists(dir)) dlg.InitialDirectory = dir;
            }
            catch { }
            if (ShowModalDialog(() => dlg.ShowDialog(this)) != true) return;
            var fresh = Importer.FromPath(dlg.FileName, out var err);
            if (fresh == null) { ShowToast(err ?? "無法使用這個檔案"); return; }
            it.Type = fresh.Type;
            it.Target = fresh.Target;
            it.Args = fresh.Args;
            it.WorkingDir = fresh.WorkingDir;
            it.SourceLink = fresh.SourceLink;
            it.Icon = IconService.CreateIconFor(it);
            SaveAndRefresh();
            ConfigStore.CleanupIcons(_cfg);
            ShowToast("已更新「" + it.Name + "」");
        }

        private void DissolveFolder(LaunchItem folder)
        {
            var loc = _cfg.Locate(folder.Id);
            if (loc == null) return;
            var list = loc.Value.owner;
            int idx = list.IndexOf(folder);
            list.RemoveAt(idx);
            list.InsertRange(idx, folder.Items ?? new());
            SaveAndRefresh();
        }

        private void MoveOutOfFolder(LaunchItem it)
        {
            var loc = _cfg.Locate(it.Id);
            if (loc?.folder == null) return;
            var folder = loc.Value.folder;
            folder.Items!.Remove(it);
            var floc = _cfg.Locate(folder.Id);
            var list = floc?.owner ?? _cfg.Pages[^1].Items;
            int idx = list.IndexOf(folder);
            list.Insert(idx < 0 ? list.Count : idx + 1, it);
            SaveAndRefresh();
            if (_openFolder != null)
            {
                if ((folder.Items?.Count ?? 0) < 2) CloseFolder(); else RenderFolder();
            }
        }

        // ---------------- Import ----------------

        private void AddFiles()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "選擇要加入的程式或檔案（可多選）",
                Filter = "程式與捷徑|*.exe;*.lnk;*.url;*.bat;*.cmd;*.ps1;*.msc|所有檔案|*.*",
                Multiselect = true,
                DereferenceLinks = false, // keep .lnk files as shortcuts
            };
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            if (Directory.Exists(programs)) dlg.InitialDirectory = programs;
            if (ShowModalDialog(() => dlg.ShowDialog(this)) != true) return;
            ImportPaths(dlg.FileNames);
        }

        private void AddFolderPath()
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "選擇要加入的資料夾", Multiselect = true };
            if (ShowModalDialog(() => dlg.ShowDialog(this)) != true) return;
            ImportPaths(dlg.FolderNames);
        }

        private void AddUrl()
        {
            var dlg = new AddUrlWindow();
            if (ShowModal(dlg) != true) return;
            var it = Importer.FromUrl(dlg.ItemName, dlg.Url, out var err);
            var r = Importer.AddAll(_cfg, new[] { (it, dlg.Url, err) });
            AfterImport(r);
        }

        private void AddStoreApps()
        {
            var dlg = new AppPickerWindow(_cfg);
            if (ShowModal(dlg) != true || dlg.Selected.Count == 0) return;
            Cursor = Cursors.Wait;
            try
            {
                var r = Importer.AddAll(_cfg, dlg.Selected.Select(e => ((LaunchItem?)Importer.FromAppsFolder(e), e.Name, (string?)null)).ToList());
                AfterImport(r);
            }
            finally { Cursor = null; }
        }

        public void ImportPaths(IEnumerable<string> paths)
        {
            Cursor = Cursors.Wait;
            try { AfterImport(Importer.ImportPaths(_cfg, paths)); }
            finally { Cursor = null; }
        }

        private void AfterImport(ImportResult r)
        {
            SaveAndRefresh();
            if (r.Added.Count > 0)
            {
                var last = r.Added[^1];
                int page = _cfg.Pages.FindIndex(p => p.Items.Any(i => i.Id == last.Id));
                if (page >= 0) GoToPage(page);
            }
            ShowToast(r.Summary(), r.Skipped.Count > 0 ? 7 : 4);
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                ImportPaths(files);
            }
            else if (e.Data.GetData(DataFormats.UnicodeText) is string text && Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https"))
            {
                var it = Importer.FromUrl("", text, out var err);
                AfterImport(Importer.AddAll(_cfg, new[] { (it, text, err) }));
            }
            e.Handled = true;
        }

        // ---------------- Menus ----------------

        private void OnRightClick(object sender, MouseButtonEventArgs e)
        {
            if (_press == PressKind.Drag) return;
            var src = e.OriginalSource as DependencyObject;
            if (FindAncestor<TextBoxBase>(src) != null) return;
            var tile = TileFrom(src);
            var menu = tile != null ? BuildItemMenu(tile) : BuildBackgroundMenu();
            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;
            TrackMenu(menu);
            menu.IsOpen = true;
            e.Handled = true;
        }

        private ContextMenu BuildItemMenu(Tile tile)
        {
            var it = tile.Item;
            var m = new ContextMenu();
            if (it.IsFolder)
            {
                m.Items.Add(Mi("開啟", () => OpenFolder(it)));
                m.Items.Add(Mi("重新命名…", () => { OpenFolder(it); FolderName.Focus(); FolderName.SelectAll(); }));
                m.Items.Add(new Separator());
                m.Items.Add(Mi("解散資料夾", () => DissolveFolder(it)));
                m.Items.Add(Mi("移除資料夾與內容", () => RemoveItem(it)));
                return m;
            }
            m.Items.Add(Mi("開啟", () => RunItem(it)));
            if (Launcher.CanRunAsAdmin(it)) m.Items.Add(Mi("以系統管理員身分執行", () => RunItem(it, admin: true)));
            if (Launcher.HasLocation(it)) m.Items.Add(Mi("開啟檔案位置", () => { HideLauncher(true); Launcher.OpenLocation(it); }));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("編輯…", () => EditItem(it)));
            m.Items.Add(Mi("複製項目（可設定不同參數）", () => DuplicateItem(it)));
            if (Launcher.IsMissing(it)) m.Items.Add(Mi("重新指定路徑…", () => Relink(it)));
            if (tile.InFolder || _cfg.Locate(it.Id)?.folder != null) m.Items.Add(Mi("移出資料夾", () => MoveOutOfFolder(it)));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("從啟動器移除", () => RemoveItem(it)));
            return m;
        }

        private ContextMenu BuildBackgroundMenu()
        {
            var m = new ContextMenu();
            AddImportItems(m.Items);
            m.Items.Add(new Separator());
            m.Items.Add(Mi(_editMode ? "完成排列" : "排列圖示", () => SetEditMode(!_editMode)));
            m.Items.Add(Mi("設定…", OpenSettings));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("結束 MyLaunchpad", () => Application.Current.Shutdown()));
            return m;
        }

        private void AddImportItems(ItemCollection items)
        {
            items.Add(Mi("快速建立（一次拖放多個）…", OpenQuickSetup));
            items.Add(new Separator());
            items.Add(Mi("新增程式或檔案…", AddFiles));
            items.Add(Mi("新增 Microsoft Store 應用…", AddStoreApps));
            items.Add(Mi("新增網址…", AddUrl));
            items.Add(Mi("新增資料夾路徑…", AddFolderPath));
        }

        private void OpenAddMenu(FrameworkElement anchor)
        {
            var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
            AddImportItems(m.Items);
            TrackMenu(m);
            m.IsOpen = true;
        }

        private void TrackMenu(ContextMenu m)
        {
            m.Opened += (_, _) => _menusOpen++;
            m.Closed += (_, _) =>
            {
                _menusOpen = Math.Max(0, _menusOpen - 1);
                // If the menu closed because the person clicked another app, hide as usual.
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (_menusOpen == 0 && _modalDepth == 0 && IsVisible && !IsActive) HideLauncher();
                });
            };
        }

        private static MenuItem Mi(string header, Action a)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => a();
            return mi;
        }

        public void OpenSettings()
        {
            if (!IsVisible) ShowLauncher();
            var dlg = new SettingsWindow(_cfg, _registerHotkey);
            if (ShowModal(dlg) == true)
            {
                if (dlg.ImportedConfig != null) _cfg = dlg.ImportedConfig;
                _layoutDirty = true;
                SaveAndRefresh();
                (Application.Current as App)?.OnConfigReplaced(_cfg);
            }
        }

        // ---------------- Quick setup (drag many items in from File Explorer) ----------------

        private QuickSetupWindow? _quickSetup;
        private ImportResult? _pendingImport;

        public void OpenQuickSetup() => OpenQuickSetup(Array.Empty<string>());

        public void OpenQuickSetup(IReadOnlyList<string> paths)
        {
            if (_quickSetup != null)
            {
                if (_quickSetup.WindowState == WindowState.Minimized) _quickSetup.WindowState = WindowState.Normal;
                _quickSetup.Activate();
                _quickSetup.StageExternal(paths);
                return;
            }
            // The launcher hides as soon as another window is clicked, so the drop target is a normal window
            // that can sit beside File Explorer.
            HideLauncher(instant: true);
            var w = new QuickSetupWindow(_cfg, CommitQuickSetup);
            _quickSetup = w;
            w.Closed += (_, _) =>
            {
                _quickSetup = null;
                if (!w.Committed) return;
                // Give the setup window time to disappear so it is not in the launcher's background snapshot.
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    ShowLauncher();
                    var r = _pendingImport;
                    _pendingImport = null;
                    if (r == null) return;
                    if (r.Added.Count > 0)
                    {
                        var firstId = r.Added[0].Id;
                        int page = _cfg.Pages.FindIndex(p => p.Items.Any(i => i.Id == firstId || (i.Items?.Any(c => c.Id == firstId) ?? false)));
                        if (page >= 0) GoToPage(page, animate: false);
                    }
                    ShowToast(r.Summary(), r.Skipped.Count > 0 ? 7 : 5);
                };
                t.Start();
            };
            w.Show();
            w.Activate();
            w.StageExternal(paths);
        }

        private ImportResult CommitQuickSetup(IList<(LaunchItem item, string group)> staged)
        {
            var r = Importer.AddStaged(_cfg, staged);
            _pendingImport = r;
            _layoutDirty = true;
            SaveAndRefresh();
            return r;
        }

        public void OpenAddFiles()
        {
            if (!IsVisible) ShowLauncher();
            AddFiles();
        }

        // ---------------- helpers ----------------

        private bool? ShowModal(Window w)
        {
            _modalDepth++;
            try { w.Owner = this; return w.ShowDialog(); }
            finally { _modalDepth--; if (IsVisible) { Activate(); SearchBox.Focus(); } }
        }

        private bool? ShowModalDialog(Func<bool?> show)
        {
            _modalDepth++;
            try { return show(); }
            finally { _modalDepth--; if (IsVisible) { Activate(); SearchBox.Focus(); } }
        }

        private bool Ask(string text, string title)
        {
            _modalDepth++;
            try { return MessageBox.Show(this, text, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes; }
            finally { _modalDepth--; if (IsVisible) Activate(); }
        }

        private void Save()
        {
            try { ConfigStore.Save(_cfg); }
            catch (Exception ex) { Log.Write("Save failed: " + ex); ShowToast("儲存設定失敗：" + ex.Message); }
        }

        private void SaveAndRefresh()
        {
            _cfg.Normalize(Capacity);
            Save();
            if (IsVisible) RefreshAll();
            else
            {
                _contentDirty = true;
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => { if (!IsVisible) EnsureBuilt(); });
            }
        }

        public void ShowToast(string text, int seconds = 4)
        {
            ToastText.Text = text;
            Toast.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
            _toastTimer.Start();
        }
    }
}
