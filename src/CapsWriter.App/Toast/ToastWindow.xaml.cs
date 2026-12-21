using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CapsWriter.App.Interop;
using Wpf.Ui.Controls;

namespace CapsWriter.App.Toast;

/// <summary>
/// A notification card at the bottom right of the screen (learning results, configuration problems). Never takes
/// focus; stays while the mouse is over it.
/// </summary>
public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _close = new();
    private bool _closing;
    private int? _bottomOffset;

    public ToastWindow()
    {
        InitializeComponent();
        _close.Tick += (_, _) =>
        {
            if (!IsMouseOver)
                CloseAnimated();
        };
        SourceInitialized += (_, _) => Win32.MakeOverlay(this, clickThrough: false);
        SizeChanged += (_, _) =>
        {
            if (_bottomOffset is { } offset) MoveTo(offset);
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                CloseAnimated();
        };
    }

    public void Configure(string text, bool error)
    {
        Message.Text = text;
        Kind.Symbol = error ? SymbolRegular.ErrorCircle20 : SymbolRegular.Info20;
        Kind.SetResourceReference(ForegroundProperty, error ? "SystemFillColorCriticalBrush" : "AccentFillColorDefaultBrush");
    }

    /// <summary>Shows the card with its bottom edge <paramref name="bottomOffset"/> device pixels above the work area's.</summary>
    public void ShowAt(int bottomOffset, int durationMs)
    {
        Opacity = 0;
        _bottomOffset = bottomOffset;
        new WindowInteropHelper(this).EnsureHandle();
        MoveTo(bottomOffset);
        Show();
        MoveTo(bottomOffset);
        if (SystemParameters.ClientAreaAnimation)
        {
            var fadeIn = new DoubleAnimation(1, TimeSpan.FromMilliseconds(150));
            // Release the animation so text returns to WPF's static rendering quality.
            fadeIn.Completed += (_, _) =>
            {
                if (_closing)
                    return;
                BeginAnimation(OpacityProperty, null);
                Opacity = 1;
            };
            BeginAnimation(OpacityProperty, fadeIn);
        }
        else
            Opacity = 1;
        if (durationMs > 0)
        {
            _close.Interval = TimeSpan.FromMilliseconds(durationMs);
            _close.Start();
        }
    }

    /// <summary>Height in device pixels (for stacking several cards).</summary>
    public int PixelHeight => Win32.PixelSize(this).Height;

    public void MoveTo(int bottomOffset)
    {
        var area = Win32.ActiveWorkArea();
        var (w, h) = Win32.PixelSize(this);
        Win32.MoveTo(this, area.Right - w, area.Bottom - h - bottomOffset);
    }

    public void CloseAnimated()
    {
        if (_closing)
            return;
        _closing = true;
        _close.Stop();
        if (!SystemParameters.ClientAreaAnimation)
        {
            Close();
            return;
        }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    private void OnClose(object sender, RoutedEventArgs e) => CloseAnimated();

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_close.Interval > TimeSpan.Zero && !_closing)
        {
            _close.Stop();
            _close.Interval = TimeSpan.FromMilliseconds(Math.Min(_close.Interval.TotalMilliseconds, 2500));
            _close.Start();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _close.Stop();
        base.OnClosed(e);
    }
}
