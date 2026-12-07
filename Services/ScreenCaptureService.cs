using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OcrTranslator.Platform.Win32;

namespace OcrTranslator.Services;

/// <summary>
/// 屏幕截图服务：截取鼠标所在显示器的物理像素（Win32 BitBlt，避免 System.Drawing 的 DPI 自动缩放）。
/// 性能优化：直接返回原生 GDI HBITMAP（零整屏 PNG 编解码），由 CaptureWindow 接管并在框选后只编码裁剪区。
/// </summary>
public sealed class ScreenCaptureService
{
    /// <summary>截取鼠标所在显示器，返回物理像素 HBITMAP 与物理坐标区域。</summary>
    public CapturedScreen CaptureAtCursor()
    {
        var sw = Stopwatch.StartNew();
        NativeMethods.GetCursorPos(out var pt);
        IntPtr hMonitor = NativeMethods.MonitorFromPoint(pt, 2);
        var mi = new NativeMethods.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };
        NativeMethods.GetMonitorInfo(hMonitor, ref mi);

        int left = mi.rcMonitor.left;
        int top = mi.rcMonitor.top;
        int width = mi.rcMonitor.right - mi.rcMonitor.left;
        int height = mi.rcMonitor.bottom - mi.rcMonitor.top;

        IntPtr hScreen = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr hMemDC = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            hMemDC = NativeMethods.CreateCompatibleDC(hScreen);
            hBitmap = NativeMethods.CreateCompatibleBitmap(hScreen, width, height);
            IntPtr hOldBmp = NativeMethods.SelectObject(hMemDC, hBitmap);
            NativeMethods.BitBlt(hMemDC, 0, 0, width, height, hScreen, left, top, NativeMethods.SRCCOPY);
            NativeMethods.SelectObject(hMemDC, hOldBmp);

            IntPtr resultBmp = hBitmap;
            hBitmap = IntPtr.Zero; // 所有权移交 CapturedScreen
            sw.Stop();
            Logger.Info("ScreenCapture", $"物理像素 BitBlt 完成: {width}x{height} ({sw.ElapsedMilliseconds}ms, 零PNG编解码)");
            return new CapturedScreen(resultBmp, left, top, width, height);
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) NativeMethods.DeleteObject(hBitmap);
            if (hMemDC != IntPtr.Zero) NativeMethods.DeleteDC(hMemDC);
            NativeMethods.ReleaseDC(IntPtr.Zero, hScreen);
        }
    }
}

/// <summary>一次屏幕截图的原生位图结果（未转交所有权时 Dispose 自动释放 HBITMAP）。</summary>
public sealed class CapturedScreen : IDisposable
{
    public IntPtr HBitmap { get; private set; }
    public int Left { get; }
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }

    public CapturedScreen(IntPtr hBitmap, int left, int top, int width, int height)
    {
        HBitmap = hBitmap;
        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    /// <summary>移交 HBITMAP 所有权给下游（如 CaptureWindow），移交后 Dispose 不再释放。</summary>
    public IntPtr DetachBitmap()
    {
        IntPtr h = HBitmap;
        HBitmap = IntPtr.Zero;
        return h;
    }

    public void Dispose()
    {
        if (HBitmap != IntPtr.Zero)
        {
            NativeMethods.DeleteObject(HBitmap);
            HBitmap = IntPtr.Zero;
        }
    }
}
