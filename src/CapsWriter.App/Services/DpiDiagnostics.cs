using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;

namespace CapsWriter.App.Services;

internal static partial class DpiDiagnostics
{
    internal sealed record Sample(double WpfDpi, double TargetDpi, uint WindowDpi, int MonitorScale, bool PerMonitorV2, bool OnScreen)
    {
        public bool Matches => Math.Abs(WpfDpi - WindowDpi) < 0.5 && Math.Abs(TargetDpi - WindowDpi) < 0.5
            && (!OnScreen || Math.Abs(WindowDpi - MonitorScale * 0.96) < 0.5) && PerMonitorV2;
    }

    public static Sample Measure(Visual visual)
    {
        var source = PresentationSourceFor(visual);
        var handle = source?.Handle ?? 0;
        int scale = 0;
        GetScaleFactorForMonitor(MonitorFromWindow(handle, 2), out scale);
        GetWindowRect(handle, out var rect);
        var bounds = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
        bool onScreen = bounds.IntersectsWith(System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));
        return new(VisualTreeHelper.GetDpi(visual).PixelsPerInchX,
            (source?.CompositionTarget?.TransformToDevice.M11 ?? 0) * 96, GetDpiForWindow(handle), scale,
            AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(handle), -4), onScreen);
    }

    public static void SaveNative(Visual visual, string path)
    {
        var source = PresentationSourceFor(visual);
        if (source is null || !GetWindowRect(source.Handle, out var rect))
            return;
        using var bitmap = new System.Drawing.Bitmap(Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top),
            System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        var dc = graphics.GetHdc();
        bool captured;
        try { captured = PrintWindow(source.Handle, dc, 2); }
        finally { graphics.ReleaseHdc(dc); }
        if (captured)
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static HwndSource? PresentationSourceFor(Visual visual) =>
        System.Windows.PresentationSource.FromVisual(visual) as HwndSource;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out Rect rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PrintWindow(nint window, nint dc, uint flags);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32.dll")]
    private static partial nint GetWindowDpiAwarenessContext(nint window);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AreDpiAwarenessContextsEqual(nint first, nint second);
    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint window, uint flags);
    [LibraryImport("shcore.dll")]
    private static partial int GetScaleFactorForMonitor(nint monitor, out int scale);
}
