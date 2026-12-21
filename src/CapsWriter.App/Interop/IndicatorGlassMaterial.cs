using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CapsWriter.Core.Logging;

namespace CapsWriter.App.Interop;

/// <summary>A separate native material behind the layered text, with the same geometry and opacity.</summary>
internal sealed partial class IndicatorGlassMaterial
{
    private const string BackingClass = "CapsWriterNext.IndicatorGlass";
    private const uint Popup = 0x80000000, Alpha = 2, NoActivate = 0x10, NoOwnerZOrder = 0x200;
    private const int AccentPolicyAttribute = 19, WindowPosChanged = 0x0047;
    private static readonly SetComposition? Composition = ResolveComposition();
    private static readonly WindowProcedure Procedure = BackingProcedure;
    private static readonly DependencyPropertyDescriptor OpacityDescriptor =
        DependencyPropertyDescriptor.FromProperty(UIElement.OpacityProperty, typeof(UIElement));
    private static ushort _class;
    private readonly Window _window;
    private readonly UIElement? _opacitySource;
    private HwndSource? _source;
    private CompositionGlassVisual? _visual;
    private double _inset, _cornerRadius;
    private bool _syncing, _rendering, _disposed;
    private (int Width, int Height, int RadiusX, int RadiusY)? _region;
    private byte _alpha;
    private bool _geometryPending;
    private (int X, int Y, int Width, int Height)? _bounds;

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy { public int State, Flags; public uint Tint; public int Animation; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionData { public int Attribute; public nint Data; public nuint Size; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public WindowProcedure Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Menu;
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int SetComposition(nint window, ref CompositionData data);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WindowClass windowClass);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string? name);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint owner, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetLayeredWindowAttributes(nint window, uint color, byte alpha, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowRgn(nint window, nint region);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out Win32.RECT rectangle);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);

    [LibraryImport("gdi32.dll")]
    private static partial int GetRgnBox(nint region, out Win32.RECT rectangle);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint value);

    public bool Active { get; private set; }
    public nint BackingHandle { get; private set; }
    public byte BackingAlpha => _alpha;
    public float VisualOpacity => _visual?.Opacity ?? 0;
    public Size VisualSize => _visual is { } visual ? new Size(visual.Size.X, visual.Size.Y) : default;
    public string Backend => Active ? "composition-host-backdrop" : "tinted-fallback";
    public string Clip => _visual?.DescribeClip() ?? "none";
    public event Action? AvailabilityChanged;

    internal static bool TryApplyLightWindowBlur(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            return handle != 0 && SetAccent(handle, 3, 0);
        }
        catch (Exception) { return false; }
    }

    internal static void RemoveWindowBlur(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle != 0) SetAccent(handle, 0, 0);
        }
        catch (Exception) { }
    }

    public IndicatorGlassMaterial(Window window, double inset, double cornerRadius, UIElement? opacitySource = null)
    {
        _window = window;
        _opacitySource = opacitySource;
        _inset = inset;
        _cornerRadius = cornerRadius;
        window.SizeChanged += (_, _) => Sync();
        window.LocationChanged += (_, _) => Sync();
        window.DpiChanged += (_, _) => { _region = null; Sync(); };
        window.IsVisibleChanged += (_, _) => { UpdateRendering(); Sync(); };
        window.Closed += (_, _) => Dispose();
        OpacityDescriptor.AddValueChanged(window, OpacityChanged);
        if (_opacitySource is not null) OpacityDescriptor.AddValueChanged(_opacitySource, OpacityChanged);
    }

    private static nint BackingProcedure(nint window, uint message, nint wParam, nint lParam) =>
        message == 0x0021 ? 3 : DefWindowProc(window, message, wParam, lParam);

    private static SetComposition? ResolveComposition()
    {
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return null;
            var user = GetModuleHandle("user32.dll");
            return user != 0 && NativeLibrary.TryGetExport(user, "SetWindowCompositionAttribute", out var address)
                ? Marshal.GetDelegateForFunctionPointer<SetComposition>(address) : null;
        }
        catch (Exception) { return null; }
    }

    public void Apply(bool enabled, bool dark)
    {
        if (_disposed) return;
        var foreground = new WindowInteropHelper(_window).Handle;
        if (foreground == 0) return;
        try
        {
            if (_source is null)
            {
                _source = HwndSource.FromHwnd(foreground);
                _source?.AddHook(WindowMessage);
                // WPF owns this HWND's per-pixel alpha. Native effects and constant alpha belong only to the backing.
                SetAccent(foreground, 0, 0);
                SetWindowRgn(foreground, 0, redraw: true);
            }
            if (!enabled) { Disable(); return; }
            if (BackingHandle == 0)
            {
                if (_class == 0)
                {
                    var definition = new WindowClass { Procedure = Procedure, Instance = GetModuleHandle(null), Name = BackingClass };
                    _class = RegisterClass(ref definition);
                    if (_class == 0) throw new InvalidOperationException("The glass window class could not be registered.");
                }
                uint style = (uint)(Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOOLWINDOW) | 8 | 0x00200000;
                // No owner: owned windows would always cover their owner, including its text.
                BackingHandle = CreateWindowEx(style, BackingClass, "", Popup, -32000, -32000, 1, 1, 0, 0, GetModuleHandle(null), 0);
                if (BackingHandle == 0) throw new InvalidOperationException("The glass backing could not be created.");
                SetLayeredWindowAttributes(BackingHandle, 0, 255, Alpha);
            }
            _visual ??= new CompositionGlassVisual(BackingHandle);
            Active = true;
            UpdateRendering();
            Sync();
        }
        catch (Exception ex)
        {
            Disable();
            FileLog.Warn($"Indicator glass is unavailable: {ex.Message}");
        }
    }

    public void UpdateGeometry(double inset, double cornerRadius)
    {
        _inset = inset;
        _cornerRadius = cornerRadius;
        _geometryPending = false;
        Sync();
    }

    public void BeginGeometryUpdate(System.Drawing.Rectangle bounds, double cornerRadius)
    {
        _cornerRadius = cornerRadius;
        // WPF can reenter Rendering while processing the foreground HWND resize.
        // Prepare its backing first so such a frame never samples the previous size.
        Sync(bounds);
        _geometryPending = true;
    }

    private nint WindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WindowPosChanged) Sync();
        return 0;
    }

    private void OpacityChanged(object? sender, EventArgs args) => Sync();
    private void Render(object? sender, EventArgs args) => Sync();

    private void UpdateRendering()
    {
        bool render = !_disposed && Active && _window.IsVisible;
        if (_rendering == render) return;
        _rendering = render;
        if (render) CompositionTarget.Rendering += Render;
        else CompositionTarget.Rendering -= Render;
    }

    private void Sync(System.Drawing.Rectangle? nextBounds = null)
    {
        if (_disposed || _syncing || _geometryPending || BackingHandle == 0) return;
        _syncing = true;
        try
        {
            // The body can yield to the pointer while its separate action window remains visible.
            byte opacity = Active && _window.IsVisible
                ? (byte)Math.Round(Math.Clamp(_window.Opacity * (_opacitySource?.Opacity ?? 1), 0, 1) * 255) : (byte)0;
            if (opacity != _alpha)
            {
                if (_visual is not null) _visual.Opacity = opacity / 255f;
                _alpha = opacity;
            }
            if (opacity == 0) { ShowWindow(BackingHandle, 0); _bounds = null; return; }
            var foreground = new WindowInteropHelper(_window).Handle;
            var bounds = nextBounds ?? Win32.PixelBounds(_window);
            var dpi = VisualTreeHelper.GetDpi(_window);
            int x = (int)Math.Round(_inset * dpi.DpiScaleX), y = (int)Math.Round(_inset * dpi.DpiScaleY);
            int width = bounds.Width - 2 * x, height = bounds.Height - 2 * y;
            if (width <= 0 || height <= 0) { ShowWindow(BackingHandle, 0); return; }
            int radiusX = (int)Math.Round(_cornerRadius * 2 * dpi.DpiScaleX), radiusY = (int)Math.Round(_cornerRadius * 2 * dpi.DpiScaleY);
            var dimensions = (width, height, radiusX, radiusY);
            if (_region != dimensions)
            {
                nint region = CreateRoundRectRgn(0, 0, width, height, radiusX, radiusY);
                if (region == 0) throw new InvalidOperationException("The glass shape could not be created.");
                if (SetWindowRgn(BackingHandle, region, redraw: true) == 0)
                {
                    DeleteObject(region);
                    throw new InvalidOperationException("The glass shape could not be applied.");
                }
                _region = dimensions; // The window manager owns the region after SetWindowRgn succeeds.
                _visual?.Resize(width, height, radiusX / 2f, radiusY / 2f);
            }
            var placement = (bounds.Left + x, bounds.Top + y, width, height);
            // Keep z-order repairs, but do not resize/reposition an unchanged backing every render.
            if (_bounds != placement || GetWindow(foreground, 2) != BackingHandle)
            {
                if (!SetWindowPos(BackingHandle, foreground, placement.Item1, placement.Item2, width, height, NoActivate | NoOwnerZOrder | 0x40))
                    throw new InvalidOperationException("The glass position could not be synchronized.");
                _bounds = placement;
            }
        }
        catch (Exception ex)
        {
            Disable();
            FileLog.Warn($"Indicator glass synchronization failed: {ex.Message}");
        }
        finally { _syncing = false; }
    }

    private void Disable()
    {
        bool changed = Active;
        Active = false;
        UpdateRendering();
        _alpha = 0;
        _bounds = null;
        if (BackingHandle != 0)
            ShowWindow(BackingHandle, 0);
        try { if (_visual is not null) _visual.Opacity = 0; }
        catch (Exception) { }
        if (changed) AvailabilityChanged?.Invoke();
    }

    internal string DescribeRegion()
    {
        if (BackingHandle == 0) return "none";
        nint region = CreateRoundRectRgn(0, 0, 1, 1, 0, 0);
        if (region == 0) return "allocation-failed";
        try
        {
            int kind = GetWindowRgn(BackingHandle, region);
            GetRgnBox(region, out var shape);
            GetWindowRect(BackingHandle, out var bounds);
            return $"kind={kind}; shape={shape.Left},{shape.Top},{shape.Right},{shape.Bottom}; bounds={bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom}; alpha={_alpha}";
        }
        finally { DeleteObject(region); }
    }

    private static unsafe bool SetAccent(nint handle, int state, uint tint)
    {
        if (Composition is null) return false;
        var policy = new AccentPolicy { State = state, Tint = tint };
        var data = new CompositionData { Attribute = AccentPolicyAttribute, Data = (nint)(&policy), Size = (nuint)sizeof(AccentPolicy) };
        return Composition(handle, ref data) != 0;
    }

    private void Dispose()
    {
        if (_disposed) return;
        Disable();
        _disposed = true;
        OpacityDescriptor.RemoveValueChanged(_window, OpacityChanged);
        if (_opacitySource is not null) OpacityDescriptor.RemoveValueChanged(_opacitySource, OpacityChanged);
        try { _source?.RemoveHook(WindowMessage); }
        catch (ObjectDisposedException) { }
        try { _visual?.Dispose(); }
        finally
        {
            _visual = null;
            if (BackingHandle != 0) DestroyWindow(BackingHandle);
            BackingHandle = 0;
            _region = null;
        }
    }
}
