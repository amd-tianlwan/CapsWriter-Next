namespace CapsWriter.Core.Output;

public readonly record struct IndicatorCardSize(double Width, double Height);

/// <summary>The same glass surface grows from a compact input row into a two-line result card.</summary>
public static class IndicatorCardLayout
{
    public const double Inset = 18, CompactWidth = 196, CompactHeight = 44;
    public const double ExpandedWidth = 374, ExpandedHeight = 108, ResultLineHeight = 22;

    public static IndicatorCardSize Size(bool expanded, double availableWidth = double.PositiveInfinity) =>
        new(Math.Max(1, Math.Min(expanded ? ExpandedWidth : CompactWidth, availableWidth)),
            expanded ? ExpandedHeight : CompactHeight);

    public static double CornerRadius(double height) => 22 + 3 * Math.Clamp((height - CompactHeight) / (ExpandedHeight - CompactHeight), 0, 1);
}
