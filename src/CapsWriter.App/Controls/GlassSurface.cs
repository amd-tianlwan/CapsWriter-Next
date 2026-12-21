using System.Windows;
using System.Windows.Controls;

namespace CapsWriter.App.Controls;

/// <summary>A material surface whose highlights and shadow never rasterize its content.</summary>
public sealed class GlassSurface : ContentControl
{
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(CornerRadius), typeof(GlassSurface), new PropertyMetadata(new CornerRadius(24)));

    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }
}

/// <summary>The decorative backdrop is separate from interactive content and never takes input.</summary>
public sealed class GlassBackdrop : Control
{
    protected override Size MeasureOverride(Size constraint)
    {
        base.MeasureOverride(constraint);
        // Decorative material layers must never set the minimum size of their containing window.
        return new Size(0, 0);
    }
}
