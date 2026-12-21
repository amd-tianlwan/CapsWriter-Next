using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.System;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace CapsWriter.App.Interop;

/// <summary>The compositor clips the actual desktop brush, including its blur, to one rounded geometry.</summary>
internal sealed partial class CompositionGlassVisual : IDisposable
{
    private static nint _dispatcherController;
    private readonly Compositor _compositor;
    private readonly DesktopWindowTarget _target;
    private readonly SpriteVisual _surface;
    private readonly CompositionBackdropBrush _backdrop;
    private readonly CompositionRoundedRectangleGeometry _shape;
    private readonly CompositionGeometricClip _clip;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct QueueOptions { public int Size, ThreadType, ApartmentType; }

    [LibraryImport("CoreMessaging.dll")]
    private static partial int CreateDispatcherQueueController(QueueOptions options, out nint controller);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);

    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        void CreateDesktopWindowTarget(nint window, [MarshalAs(UnmanagedType.Bool)] bool topmost, out nint target);
    }

    public CompositionGlassVisual(nint window)
    {
        // The UI thread owns one dispatcher queue for its lifetime; this creates no additional thread.
        if (DispatcherQueue.GetForCurrentThread() is null && _dispatcherController == 0)
        {
            var options = new QueueOptions { Size = Marshal.SizeOf<QueueOptions>(), ThreadType = 2, ApartmentType = 2 };
            Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out _dispatcherController));
        }
        int enabled = 1, none = 1;
        // https://learn.microsoft.com/windows/win32/api/dwmapi/ne-dwmapi-dwmwindowattribute
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(window, 17, in enabled, sizeof(int)));
        DwmSetWindowAttribute(window, 38, in none, sizeof(int));
        try
        {
            _compositor = new Compositor();
            var interop = _compositor.As<ICompositorDesktopInterop>();
            interop.CreateDesktopWindowTarget(window, topmost: false, out nint target);
            try { _target = MarshalInspectable<DesktopWindowTarget>.FromAbi(target); }
            finally { Marshal.Release(target); }
            _backdrop = _compositor.CreateHostBackdropBrush();
            _shape = _compositor.CreateRoundedRectangleGeometry();
            _clip = _compositor.CreateGeometricClip(_shape);
            _surface = _compositor.CreateSpriteVisual();
            _surface.Opacity = 0;
            _surface.Brush = _backdrop;
            _surface.Clip = _clip;
            _target.Root = _surface;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Resize(int width, int height, float radiusX, float radiusY)
    {
        _surface.Size = _shape.Size = new Vector2(width, height);
        _shape.CornerRadius = new Vector2(radiusX, radiusY);
    }

    public float Opacity
    {
        get => _surface.Opacity;
        set => _surface.Opacity = value;
    }

    public Vector2 Size => _surface.Size;

    public string DescribeClip() => $"composition-rounded-geometry; size={_shape.Size.X},{_shape.Size.Y}; radius={_shape.CornerRadius.X},{_shape.CornerRadius.Y}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _target.Root = null; } catch (Exception) { }
        try { _surface.Clip = null; _surface.Brush = null; } catch (Exception) { }
        Close(_surface);
        Close(_clip);
        Close(_shape);
        Close(_backdrop);
        Close(_target);
        Close(_compositor);
    }

    private static void Close(IDisposable? value)
    {
        try { value?.Dispose(); } catch (Exception) { }
    }
}
