using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CapsWriter.App.Interop;

internal static partial class Win32
{
    private const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_LAYERED = 0x80000;
    private const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtr(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hWnd, out RECT rect);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out POINT point);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
    }

    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    /// <summary>The DWM system backdrop of a window: 0 auto, 1 none, 2 Mica, 3 acrylic, 4 tabbed; -1 when unknown.</summary>
    public static int SystemBackdrop(nint hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, out int value, sizeof(int)) == 0 ? value : -1;

    /// <summary>Makes a window that never takes focus, stays out of Alt+Tab and (optionally) lets clicks through.</summary>
    public static void MakeOverlay(Window window, bool clickThrough)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        style |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        if (clickThrough)
            style |= WS_EX_TRANSPARENT | WS_EX_LAYERED;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)style);
    }

    /// <summary>Turns letting mouse clicks through an overlay window on or off (it never takes focus either way).</summary>
    public static void SetClickThrough(Window window, bool clickThrough)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0)
            return;
        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        style = clickThrough ? style | WS_EX_TRANSPARENT : style & ~(long)WS_EX_TRANSPARENT;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)style);
    }

    /// <summary>Moves a window (physical pixels) without activating it.</summary>
    public static void MoveTo(Window window, int x, int y)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        SetWindowPos(hwnd, 0, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>Commits both dimensions and the anchor in one nonactivating native resize.</summary>
    public static void SetBounds(Window window, int x, int y, int width, int height)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (GetWindowRect(hwnd, out var current) && current.Left == x && current.Top == y
            && current.Right - current.Left == width && current.Bottom - current.Top == height) return;
        SetWindowPos(hwnd, 0, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    public static (int Width, int Height) PixelSize(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        return GetWindowRect(hwnd, out var r) ? (r.Right - r.Left, r.Bottom - r.Top) : (0, 0);
    }

    public static System.Drawing.Rectangle PixelBounds(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        return GetWindowRect(hwnd, out var r) ? System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : default;
    }

    /// <summary>Working area (physical pixels) of the monitor with the focused window, or the cursor's monitor.</summary>
    public static System.Drawing.Rectangle ActiveWorkArea()
    {
        var foreground = GetForegroundWindow();
        if (foreground != 0)
            return System.Windows.Forms.Screen.FromHandle(foreground).WorkingArea;
        GetCursorPos(out var p);
        return System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y)).WorkingArea;
    }
}
