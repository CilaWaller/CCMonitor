using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// 用 BitBlt 抓屏幕矩形并直接变成 WriteableBitmap。
/// 设置页的悬浮条预览必须显示真实任务栏像素；用 XAML 重画一套永远会对不上。
/// </summary>
public static class ScreenCapture
{
    private const int SrcCopy = 0x00CC0020;
    private const int DibRgbColors = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RgbQuad
    {
        public byte Blue;
        public byte Green;
        public byte Red;
        public byte Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public RgbQuad Colors;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height,
        IntPtr src, int srcX, int srcY, int rop);
    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, int start, int lines,
        IntPtr bits, ref BitmapInfo info, int usage);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    /// <summary>
    /// 直接让窗口把自身渲染到内存 DC。任务栏条可能被任务栏盖住、或者
    /// 在副屏坐标上，BitBlt 抓到的是任务栏背景而不是条本身；PrintWindow
    /// 拿到的是这条的完整像素，和任务栏上看到的完全一致。
    /// </summary>
    public static WriteableBitmap? CaptureWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;

        RECT rect;
        if (!GetWindowRect(hwnd, out rect)) return null;
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0 || width > 8192 || height > 8192) return null;

        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, hBitmap = IntPtr.Zero, old = IntPtr.Zero;
        IntPtr pixels = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;
            memDc = CreateCompatibleDC(screenDc);
            hBitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (memDc == IntPtr.Zero || hBitmap == IntPtr.Zero) return null;
            old = SelectObject(memDc, hBitmap);
            if (!PrintWindow(hwnd, memDc, 2)) return null;

            int stride = width * 4;
            int bytes = stride * height;
            pixels = Marshal.AllocHGlobal(bytes);

            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    biSize = Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                    biSizeImage = bytes,
                },
            };
            int lines = GetDIBits(memDc, hBitmap, 0, height, pixels, ref info, DibRgbColors);
            if (lines == 0) return null;

            var data = new byte[bytes];
            Marshal.Copy(pixels, data, 0, bytes);

            var wb = new WriteableBitmap(width, height);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(data, 0, data.Length);
            }
            wb.Invalidate();
            return wb;
        }
        catch (Exception ex)
        {
            Program.Log("ScreenCapture.CaptureWindow", ex);
            return null;
        }
        finally
        {
            if (pixels != IntPtr.Zero) Marshal.FreeHGlobal(pixels);
            if (old != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, old);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static WriteableBitmap? Capture(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 8192 || height > 8192) return null;

        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, hBitmap = IntPtr.Zero, old = IntPtr.Zero;
        IntPtr pixels = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;
            memDc = CreateCompatibleDC(screenDc);
            hBitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (memDc == IntPtr.Zero || hBitmap == IntPtr.Zero) return null;
            old = SelectObject(memDc, hBitmap);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SrcCopy)) return null;

            int stride = width * 4;
            int bytes = stride * height;
            pixels = Marshal.AllocHGlobal(bytes);

            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    biSize = Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = width,
                    biHeight = -height, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                    biSizeImage = bytes,
                },
            };
            int lines = GetDIBits(memDc, hBitmap, 0, height, pixels, ref info, DibRgbColors);
            if (lines == 0) return null;

            var data = new byte[bytes];
            Marshal.Copy(pixels, data, 0, bytes);

            var wb = new WriteableBitmap(width, height);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(data, 0, data.Length);
            }
            wb.Invalidate();
            return wb;
        }
        catch (Exception ex)
        {
            Program.Log("ScreenCapture.Capture", ex);
            return null;
        }
        finally
        {
            if (pixels != IntPtr.Zero) Marshal.FreeHGlobal(pixels);
            if (old != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, old);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
