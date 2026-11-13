using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyLaunchpad.Core
{
    /// <summary>Extracts large icons through the shell and caches them as PNG files.</summary>
    public static class IconService
    {
        private static readonly Dictionary<string, (DateTime stamp, BitmapSource img)> Cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Returns a 256px (or the largest available) icon for a file, folder or shell parsing name.
        /// Falls back to reading the icon straight out of the file, then to the small associated icon.
        /// </summary>
        public static BitmapSource? ExtractFromShell(string parsingName, int size = 256)
        {
            var img = ExtractViaFactory(parsingName, size);
            if (img != null && img.PixelWidth >= 16)
            {
                if (!IsPadded(img)) return img;
                // The program has no large icon, so Windows centred a small one on a big empty canvas.
                // Reading the icon straight out of the file gives one scaled to fill the whole size.
                var fromFile = ExtractFromFile(parsingName, size);
                if (fromFile != null && !IsPadded(fromFile)) return fromFile;
                return TrimPadding(img);
            }
            img = ExtractFromFile(parsingName, size);
            if (img != null) return TrimPadding(img);
            try
            {
                if (File.Exists(parsingName))
                {
                    using var ico = System.Drawing.Icon.ExtractAssociatedIcon(parsingName);
                    if (ico != null) return FromHIcon(ico.Handle, destroy: false);
                }
            }
            catch (Exception ex) { Log.Write("Associated icon failed: " + ex.Message); }
            return null;
        }

        /// <summary>Visible part (alpha above a small threshold) of an image, or null when it is fully transparent.</summary>
        private static Int32Rect? ContentBounds(BitmapSource src, out byte[] px, out int stride)
        {
            var b = src.Format == PixelFormats.Pbgra32 || src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
            int w = b.PixelWidth, h = b.PixelHeight;
            stride = w * 4;
            px = new byte[stride * h];
            b.CopyPixels(px, stride, 0);
            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    if (px[row + x * 4 + 3] <= 12) continue;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
            }
            if (maxX < 0) return null;
            return new Int32Rect(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        /// <summary>True when the drawing covers less than about two thirds of the canvas.</summary>
        public static bool IsPadded(BitmapSource src)
        {
            try
            {
                var r = ContentBounds(src, out _, out _);
                if (r == null) return false;
                int side = Math.Max(r.Value.Width, r.Value.Height);
                return side < Math.Min(src.PixelWidth, src.PixelHeight) * 0.66;
            }
            catch { return false; }
        }

        /// <summary>Crops empty transparent margins so a small icon fills its tile like the others.</summary>
        public static BitmapSource TrimPadding(BitmapSource src)
        {
            try
            {
                var r = ContentBounds(src, out _, out _);
                if (r == null) return src;
                var c = r.Value;
                int full = Math.Min(src.PixelWidth, src.PixelHeight);
                int side = Math.Max(c.Width, c.Height);
                if (side >= full * 0.66) return src;
                // Keep a thin margin (about 6%) like normal Windows icons have, and stay square.
                int target = Math.Min(full, (int)Math.Ceiling(side * 1.12));
                int cx = c.X + c.Width / 2, cy = c.Y + c.Height / 2;
                int x = Math.Clamp(cx - target / 2, 0, src.PixelWidth - target);
                int y = Math.Clamp(cy - target / 2, 0, src.PixelHeight - target);
                BitmapSource cropped = new CroppedBitmap(src, new Int32Rect(x, y, target, target));
                // Scale up to 256 with high-quality resampling so it does not look blocky on screen.
                var dv = new DrawingVisual();
                RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
                using (var dc = dv.RenderOpen()) dc.DrawImage(cropped, new Rect(0, 0, 256, 256));
                var rtb = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.Freeze();
                return rtb;
            }
            catch (Exception ex)
            {
                Log.Write("Trim icon failed: " + ex.Message);
                return src;
            }
        }

        /// <summary>Reads an icon resource from an .exe, .dll or .ico at the requested size.</summary>
        private static BitmapSource? ExtractFromFile(string path, int size)
        {
            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (!File.Exists(path) || ext is not (".exe" or ".dll" or ".ico")) return null;
                foreach (int s in new[] { size, 128, 64, 48 })
                {
                    var handles = new IntPtr[1];
                    uint n = Native.PrivateExtractIcons(path, 0, s, s, handles, null, 1, 0);
                    if (n >= 1 && n != 0xFFFFFFFF && handles[0] != IntPtr.Zero)
                    {
                        var img = FromHIcon(handles[0], destroy: true);
                        if (img != null && img.PixelWidth >= 16) return img;
                    }
                }
            }
            catch (Exception ex) { Log.Write("Extract icon from file failed: " + path + " " + ex.Message); }
            return null;
        }

        private static BitmapSource? FromHIcon(IntPtr hIcon, bool destroy)
        {
            try
            {
                var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            catch { return null; }
            finally { if (destroy) Native.DestroyIcon(hIcon); }
        }

        private static BitmapSource? ExtractViaFactory(string parsingName, int size)
        {
            IntPtr hbm = IntPtr.Zero;
            try
            {
                var iid = typeof(Native.IShellItemImageFactory).GUID;
                int hr = Native.SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out object obj);
                if (hr != 0 || obj is not Native.IShellItemImageFactory factory) return null;
                try
                {
                    hr = factory.GetImage(new Native.SIZE(size, size), Native.SIIGBF.ICONONLY | Native.SIIGBF.BIGGERSIZEOK, out hbm);
                    if (hr != 0 || hbm == IntPtr.Zero)
                        hr = factory.GetImage(new Native.SIZE(size, size), Native.SIIGBF.RESIZETOFIT, out hbm);
                    if (hr != 0 || hbm == IntPtr.Zero) return null;
                    return HBitmapToSource(hbm);
                }
                finally { Marshal.ReleaseComObject(factory); }
            }
            catch (Exception ex)
            {
                Log.Write("Icon extract failed for " + parsingName + ": " + ex.Message);
                return null;
            }
            finally
            {
                if (hbm != IntPtr.Zero) Native.DeleteObject(hbm);
            }
        }

        private static BitmapSource? HBitmapToSource(IntPtr hbm)
        {
            if (Native.GetObject(hbm, Marshal.SizeOf<Native.BITMAP>(), out var bmp) == 0) return null;
            int w = bmp.bmWidth, h = Math.Abs(bmp.bmHeight);
            if (w <= 0 || h <= 0) return null;
            var bmi = new Native.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // ask for top-down rows
                biPlanes = 1,
                biBitCount = 32,
            };
            var bits = new byte[w * h * 4];
            IntPtr hdc = Native.GetDC(IntPtr.Zero);
            try
            {
                if (Native.GetDIBits(hdc, hbm, 0, (uint)h, bits, ref bmi, 0) == 0) return null;
            }
            finally { Native.ReleaseDC(IntPtr.Zero, hdc); }

            // Some icons come without an alpha channel: treat them as fully opaque.
            bool anyAlpha = false;
            for (int i = 3; i < bits.Length; i += 4) if (bits[i] != 0) { anyAlpha = true; break; }
            if (!anyAlpha) for (int i = 3; i < bits.Length; i += 4) bits[i] = 255;

            var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, bits, w * 4);
            src.Freeze();
            return src;
        }

        /// <summary>Icon of the program that opens http links (used for web addresses).</summary>
        public static BitmapSource? ExtractBrowserIcon()
        {
            try
            {
                uint len = 1024;
                var sb = new StringBuilder((int)len);
                if (Native.AssocQueryString(0, Native.ASSOCSTR_EXECUTABLE, "http", "open", sb, ref len) == 0 && File.Exists(sb.ToString()))
                    return ExtractFromShell(sb.ToString());
            }
            catch (Exception ex) { Log.Write("Browser icon: " + ex.Message); }
            return null;
        }

        /// <summary>Loads any image (png, jpg, ico, bmp) from disk, or a program's icon for exe/dll.</summary>
        public static BitmapSource? LoadImageFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".exe" or ".dll" or ".lnk") return ExtractFromShell(path);
            try
            {
                var decoder = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                BitmapFrame best = decoder.Frames[0];
                foreach (var f in decoder.Frames) if (f.PixelWidth > best.PixelWidth) best = f; // largest frame of an .ico
                BitmapSource src = best;
                if (src.PixelWidth > 256 || src.PixelHeight > 256)
                {
                    double s = 256.0 / Math.Max(src.PixelWidth, src.PixelHeight);
                    src = new TransformedBitmap(src, new ScaleTransform(s, s));
                }
                src.Freeze();
                return src;
            }
            catch (Exception ex)
            {
                Log.Write("Load image failed: " + path + " " + ex.Message);
                return null;
            }
        }

        /// <summary>Draws a rounded tile with the first letter of the name, for items without an icon.</summary>
        public static BitmapSource MakeLetterIcon(string name, ItemType type)
        {
            const int S = 256;
            string letter = string.IsNullOrWhiteSpace(name) ? "?" : char.ConvertFromUtf32(char.ConvertToUtf32(name.Trim(), 0)).ToUpperInvariant();
            if (type == ItemType.Url) letter = "\uE774"; // globe glyph
            int hash = 0; foreach (char c in name) hash = hash * 31 + c;
            var palette = new[] { "#4F7DF3", "#E8665C", "#3DB17D", "#9C6ADE", "#F0A23B", "#2FA7C9", "#D9558F" };
            var color = (Color)ColorConverter.ConvertFromString(palette[Math.Abs(hash) % palette.Length]);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRoundedRectangle(new SolidColorBrush(color), null, new Rect(16, 16, S - 32, S - 32), 52, 52);
                var family = type == ItemType.Url ? "Segoe Fluent Icons, Segoe MDL2 Assets" : "Segoe UI, Microsoft JhengHei UI";
                var ft = new FormattedText(letter, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                    120, Brushes.White, 1.0);
                dc.DrawText(ft, new Point((S - ft.Width) / 2, (S - ft.Height) / 2));
            }
            var rtb = new RenderTargetBitmap(S, S, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        /// <summary>Saves an icon to the icon folder and returns its file name.</summary>
        public static string SavePng(BitmapSource img, string id)
        {
            string name = id + "-" + DateTime.UtcNow.Ticks.ToString("x") + ".png";
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(img));
            using var fs = File.Create(Path.Combine(ConfigStore.IconDir, name));
            enc.Save(fs);
            return name;
        }

        /// <summary>Gets the best icon for an item (shell icon, browser icon or a letter tile) and stores it.</summary>
        public static string CreateIconFor(LaunchItem it)
        {
            BitmapSource? img = it.Type switch
            {
                ItemType.Uwp => ExtractFromShell(@"shell:AppsFolder\" + it.Target),
                ItemType.Url => ExtractBrowserIcon(),
                ItemType.Shortcut => (File.Exists(it.Target) || Directory.Exists(it.Target)) ? ExtractFromShell(it.Target)
                                     : (it.SourceLink != null && File.Exists(it.SourceLink) ? ExtractFromShell(it.SourceLink) : null),
                ItemType.Folder => null,
                _ => ExtractFromShell(it.Target),
            };
            // A shortcut can carry its own icon that differs from the target's; prefer it when present.
            if (it.Type == ItemType.Shortcut && it.SourceLink != null && File.Exists(it.SourceLink))
                img = ExtractFromShell(it.SourceLink) ?? img;
            if (it.Type == ItemType.Shortcut && File.Exists(it.Target) && (img == null || IsPadded(img)))
            {
                var fromTarget = ExtractFromFile(it.Target, 256);
                if (fromTarget != null && !IsPadded(fromTarget)) img = fromTarget;
            }
            if (img != null) img = TrimPadding(img);
            img ??= MakeLetterIcon(it.Name, it.Type);
            return SavePng(img, it.Id);
        }

        /// <summary>Loads a cached icon for display.</summary>
        public static BitmapSource? Get(string? iconFile)
        {
            if (string.IsNullOrEmpty(iconFile)) return null;
            string path = Path.Combine(ConfigStore.IconDir, iconFile);
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return null;
                if (Cache.TryGetValue(path, out var c) && c.stamp == fi.LastWriteTimeUtc) return c.img;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bi.UriSource = new Uri(path);
                bi.EndInit();
                bi.Freeze();
                // Icons saved by v1.0 may still carry big empty margins: crop them on load.
                BitmapSource shown = IsPadded(bi) ? TrimPadding(bi) : bi;
                Cache[path] = (fi.LastWriteTimeUtc, shown);
                return shown;
            }
            catch (Exception ex)
            {
                Log.Write("Icon load failed: " + path + " " + ex.Message);
                return null;
            }
        }
    }
}
