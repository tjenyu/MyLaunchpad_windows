using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyLaunchpad.Core
{
    /// <summary>
    /// Takes the launcher's background: a sharp copy of the screen (what the window starts out showing)
    /// and a blurred, small copy that fades in over it. The blur is computed once here instead of
    /// being re-rendered on the graphics card every frame.
    /// </summary>
    public static class ScreenCapture
    {
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr prev);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref Native.BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

        private const uint SRCCOPY = 0x00CC0020;
        private const int HALFTONE = 4;

        public sealed class Result
        {
            public BitmapSource? Sharp;
            public BitmapSource? Blurred;
        }

        // Everything below is allocated once per screen size and reused on every open. Allocating a new
        // full-screen bitmap each time (about 33 MB on a 4K screen) made memory grow and, after a while,
        // triggered large garbage collections right when the launcher was opening.
        private static IntPtr _bigDc, _bigBmp, _bigOld, _bigBits;
        private static int _bigW, _bigH;
        private static IntPtr _smallDc, _smallBmp, _smallOld, _smallBits;
        private static int _smallW, _smallH;
        private static WriteableBitmap? _sharp, _blurred;
        private static byte[] _px = Array.Empty<byte>(), _tmp = Array.Empty<byte>();

        /// <param name="blur">The blur setting (0–80): roughly the blur radius in screen pixels.</param>
        public static Result Capture(System.Drawing.Rectangle b, int blur)
        {
            var result = new Result();
            int w = Math.Max(1, b.Width), h = Math.Max(1, b.Height);
            IntPtr screen = GetDC(IntPtr.Zero);
            try
            {
                // 1. Full-size copy straight into memory we can read (one GDI call, no extra conversions).
                if (!EnsureDib(screen, ref _bigDc, ref _bigBmp, ref _bigOld, ref _bigBits, ref _bigW, ref _bigH, w, h)) return result;
                if (!BitBlt(_bigDc, 0, 0, w, h, screen, b.X, b.Y, SRCCOPY)) return result;
                if (_sharp == null || _sharp.PixelWidth != w || _sharp.PixelHeight != h)
                    _sharp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                _sharp.WritePixels(new Int32Rect(0, 0, w, h), _bigBits, w * 4 * h, w * 4);
                result.Sharp = _sharp;

                if (blur <= 0) { result.Blurred = _sharp; return result; }

                // 2. Shrink it (the graphics driver averages pixels for us), then blur the small copy.
                //    Blurring a picture 1/8 the size is ~60x less work, and once blurred it scales back up smoothly.
                int factor = Math.Clamp(blur / 4, 2, 8);
                int sw = Math.Max(1, w / factor), sh = Math.Max(1, h / factor);
                if (!EnsureDib(screen, ref _smallDc, ref _smallBmp, ref _smallOld, ref _smallBits, ref _smallW, ref _smallH, sw, sh)) return result;
                SetStretchBltMode(_smallDc, HALFTONE);
                SetBrushOrgEx(_smallDc, 0, 0, IntPtr.Zero);
                StretchBlt(_smallDc, 0, 0, sw, sh, _bigDc, 0, 0, w, h, SRCCOPY);

                int n = sw * sh * 4;
                if (_px.Length != n) { _px = new byte[n]; _tmp = new byte[n]; }
                Marshal.Copy(_smallBits, _px, 0, n);
                // Three box blurs in a row look like a Gaussian blur; pick the box size for the requested strength.
                double sigma = blur / 2.5 / factor;
                int r = Math.Max(1, (int)Math.Round(Math.Sqrt(sigma * sigma + 0.25) - 0.5));
                for (int pass = 0; pass < 3; pass++)
                {
                    BoxBlurH(_px, _tmp, sw, sh, r);
                    BoxBlurV(_tmp, _px, sw, sh, r);
                }
                if (_blurred == null || _blurred.PixelWidth != sw || _blurred.PixelHeight != sh)
                    _blurred = new WriteableBitmap(sw, sh, 96, 96, PixelFormats.Bgr32, null);
                _blurred.WritePixels(new Int32Rect(0, 0, sw, sh), _px, sw * 4, 0);
                result.Blurred = _blurred;
                return result;
            }
            catch (Exception ex)
            {
                Log.Write("Screen capture failed: " + ex.Message);
                return result;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        /// <summary>Keeps one memory DC + DIB of the given size, recreating it only when the size changes.</summary>
        private static bool EnsureDib(IntPtr screen, ref IntPtr dc, ref IntPtr bmp, ref IntPtr old, ref IntPtr bits,
                                      ref int curW, ref int curH, int w, int h)
        {
            if (bmp != IntPtr.Zero && curW == w && curH == h) return true;
            if (dc != IntPtr.Zero)
            {
                if (old != IntPtr.Zero) SelectObject(dc, old);
                if (bmp != IntPtr.Zero) DeleteObject(bmp);
                DeleteDC(dc);
            }
            dc = bmp = old = bits = IntPtr.Zero;
            curW = curH = 0;
            dc = CreateCompatibleDC(screen);
            if (dc == IntPtr.Zero) return false;
            bmp = Dib(screen, w, h, out bits);
            if (bmp == IntPtr.Zero) { DeleteDC(dc); dc = IntPtr.Zero; return false; }
            old = SelectObject(dc, bmp);
            curW = w; curH = h;
            return true;
        }

        private static IntPtr Dib(IntPtr dc, int w, int h, out IntPtr bits)
        {
            var bmi = new Native.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // top-down rows
                biPlanes = 1,
                biBitCount = 32,
            };
            return CreateDIBSection(dc, ref bmi, 0, out bits, IntPtr.Zero, 0);
        }

        /// <summary>Horizontal running-sum box blur on BGRA rows, edges clamped.</summary>
        private static void BoxBlurH(byte[] src, byte[] dst, int w, int h, int r)
        {
            int win = 2 * r + 1;
            for (int y = 0; y < h; y++)
            {
                int row = y * w * 4;
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int k = -r; k <= r; k++) sum += src[row + Math.Clamp(k, 0, w - 1) * 4 + c];
                    for (int x = 0; x < w; x++)
                    {
                        dst[row + x * 4 + c] = (byte)(sum / win);
                        int add = Math.Min(x + r + 1, w - 1), rem = Math.Max(x - r, 0);
                        sum += src[row + add * 4 + c] - src[row + rem * 4 + c];
                    }
                }
                for (int x = 0; x < w; x++) dst[row + x * 4 + 3] = 255;
            }
        }

        /// <summary>Vertical running-sum box blur on BGRA columns, edges clamped.</summary>
        private static void BoxBlurV(byte[] src, byte[] dst, int w, int h, int r)
        {
            int win = 2 * r + 1, stride = w * 4;
            for (int x = 0; x < w; x++)
            {
                int col = x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int k = -r; k <= r; k++) sum += src[Math.Clamp(k, 0, h - 1) * stride + col + c];
                    for (int y = 0; y < h; y++)
                    {
                        dst[y * stride + col + c] = (byte)(sum / win);
                        int add = Math.Min(y + r + 1, h - 1), rem = Math.Max(y - r, 0);
                        sum += src[add * stride + col + c] - src[rem * stride + col + c];
                    }
                }
                for (int y = 0; y < h; y++) dst[y * stride + col + 3] = 255;
            }
        }

        // ---------------- Monitor DPI ----------------

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);

        /// <summary>Scale factor (1.0 = 100%) of the monitor containing the given screen rectangle.</summary>
        public static double ScaleFor(System.Drawing.Rectangle b)
        {
            try
            {
                var mon = MonitorFromPoint(new POINT { X = b.X + b.Width / 2, Y = b.Y + b.Height / 2 }, 2 /* nearest */);
                if (GetDpiForMonitor(mon, 0 /* effective */, out uint dx, out _) == 0 && dx > 0) return dx / 96.0;
            }
            catch { }
            return 1.0;
        }
    }
}
