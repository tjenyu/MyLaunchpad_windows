using System;
using System.Runtime.InteropServices;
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

        /// <param name="blur">The blur setting (0–80): roughly the blur radius in screen pixels.</param>
        public static Result Capture(System.Drawing.Rectangle b, int blur)
        {
            var result = new Result();
            int w = Math.Max(1, b.Width), h = Math.Max(1, b.Height);
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr bigDc = IntPtr.Zero, bigBmp = IntPtr.Zero, oldBig = IntPtr.Zero;
            IntPtr smallDc = IntPtr.Zero, smallBmp = IntPtr.Zero, oldSmall = IntPtr.Zero;
            try
            {
                // 1. Full-size copy straight into memory we can read (one GDI call, no extra conversions).
                bigDc = CreateCompatibleDC(screen);
                bigBmp = Dib(screen, w, h, out IntPtr bigBits);
                if (bigBmp == IntPtr.Zero) return result;
                oldBig = SelectObject(bigDc, bigBmp);
                if (!BitBlt(bigDc, 0, 0, w, h, screen, b.X, b.Y, SRCCOPY)) return result;
                var sharp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, bigBits, w * 4 * h, w * 4);
                sharp.Freeze();
                result.Sharp = sharp;

                if (blur <= 0) { result.Blurred = sharp; return result; }

                // 2. Shrink it (the graphics driver averages pixels for us), then blur the small copy.
                //    Blurring a picture 1/8 the size is ~60x less work, and once blurred it scales back up smoothly.
                int factor = Math.Clamp(blur / 4, 2, 8);
                int sw = Math.Max(1, w / factor), sh = Math.Max(1, h / factor);
                smallDc = CreateCompatibleDC(screen);
                smallBmp = Dib(screen, sw, sh, out IntPtr smallBits);
                if (smallBmp == IntPtr.Zero) return result;
                oldSmall = SelectObject(smallDc, smallBmp);
                SetStretchBltMode(smallDc, HALFTONE);
                SetBrushOrgEx(smallDc, 0, 0, IntPtr.Zero);
                StretchBlt(smallDc, 0, 0, sw, sh, bigDc, 0, 0, w, h, SRCCOPY);

                var px = new byte[sw * sh * 4];
                Marshal.Copy(smallBits, px, 0, px.Length);
                // Three box blurs in a row look like a Gaussian blur; pick the box size for the requested strength.
                double sigma = blur / 2.5 / factor;
                int r = Math.Max(1, (int)Math.Round(Math.Sqrt(sigma * sigma + 0.25) - 0.5));
                var tmp = new byte[px.Length];
                for (int pass = 0; pass < 3; pass++)
                {
                    BoxBlurH(px, tmp, sw, sh, r);
                    BoxBlurV(tmp, px, sw, sh, r);
                }
                var blurred = BitmapSource.Create(sw, sh, 96, 96, PixelFormats.Bgr32, null, px, sw * 4);
                blurred.Freeze();
                result.Blurred = blurred;
                return result;
            }
            catch (Exception ex)
            {
                Log.Write("Screen capture failed: " + ex.Message);
                return result;
            }
            finally
            {
                if (oldSmall != IntPtr.Zero) SelectObject(smallDc, oldSmall);
                if (smallBmp != IntPtr.Zero) DeleteObject(smallBmp);
                if (smallDc != IntPtr.Zero) DeleteDC(smallDc);
                if (oldBig != IntPtr.Zero) SelectObject(bigDc, oldBig);
                if (bigBmp != IntPtr.Zero) DeleteObject(bigBmp);
                if (bigDc != IntPtr.Zero) DeleteDC(bigDc);
                ReleaseDC(IntPtr.Zero, screen);
            }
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
