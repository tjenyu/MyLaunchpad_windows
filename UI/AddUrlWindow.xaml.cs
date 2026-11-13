using System;
using System.Windows;
using System.Windows.Controls;

namespace MyLaunchpad.UI
{
    public partial class AddUrlWindow : Window
    {
        // ---- elements from AddUrlWindow.xaml (filled by XamlLoader) ----
        private TextBox UrlBox = null!;
        private TextBox NameBox = null!;
        private Button OkButton = null!;

        public string Url => UrlBox.Text.Trim();
        public string ItemName => NameBox.Text.Trim();

        public AddUrlWindow()
        {
            Title = "新增網址";
            Width = 460;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Topmost = true;
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft JhengHei UI");
            FontSize = 14;
            XamlLoader.Load(this, "AddUrlWindow.xaml");
            try
            {
                var clip = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
                if (Uri.TryCreate(clip, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")) UrlBox.Text = clip;
            }
            catch { }
            OkButton.Click += (_, _) =>
            {
                if (Url.Length == 0) { MessageBox.Show(this, "請輸入網址", "新增網址"); return; }
                DialogResult = true;
            };
            Loaded += (_, _) => { UrlBox.Focus(); UrlBox.SelectAll(); };
        }
    }
}
