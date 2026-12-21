using System.Xml.Linq;

namespace CapsWriter.Tests;

public sealed class CapsuleContrastTests
{
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void TrayMenuIsOpaqueAndTextRemainsReadableOverEveryExtremeBackdrop(string theme)
    {
        var palette = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Themes", $"Glass.{theme}.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var brushes = palette.Root!.Elements().Where(e => e.Name.LocalName == "SolidColorBrush")
            .Where(e => new[] { "GlassMenuBrush", "GlassTextBrush", "GlassSecondaryTextBrush", "GlassSelectedBrush", "GlassSelectedTextBrush" }
                .Contains((string)e.Attribute(x + "Key")!))
            .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => Parse((string)e.Attribute("Color")!));
        var tint = brushes["GlassMenuBrush"];
        Assert.Equal(255, tint.A);
        double[] opaqueSurface = [tint.R, tint.G, tint.B];
        foreach (int backdrop in Enumerable.Range(0, 8))
        {
            double[] background = [backdrop % 2 * 255, (backdrop / 2) % 2 * 255, backdrop / 4 * 255];
            var surface = Composite(tint, background);
            Assert.Equal(opaqueSurface, surface);
            foreach (string key in new[] { "GlassTextBrush", "GlassSecondaryTextBrush" })
                AssertReadable(brushes[key], surface, $"{theme}/{key}/{backdrop}");
            AssertReadable(brushes["GlassSelectedTextBrush"], Composite(brushes["GlassSelectedBrush"], surface),
                $"{theme}/selected/{backdrop}");
        }
    }

    /// <summary>A tooltip opens as its own window over the page, with nothing blurred behind it.</summary>
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void ToolTipsAreOpaqueAndReadable(string theme)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var shared = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Themes", "Shared.xaml"));
        var style = shared.Root!.Elements().Single(e => e.Name.LocalName == "Style" && (string?)e.Attribute("TargetType") == "ToolTip");
        string Brush(string property)
        {
            var value = (string)style.Elements().Single(e => (string?)e.Attribute("Property") == property).Attribute("Value")!;
            Assert.StartsWith("{DynamicResource ", value);
            return value["{DynamicResource ".Length..^1];
        }
        var palette = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Themes", $"Glass.{theme}.xaml"));
        var colors = palette.Root!.Elements().Where(e => e.Name.LocalName == "SolidColorBrush")
            .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => (string)e.Attribute("Color")!);
        var fill = Parse(colors[Brush("Background")]);
        Assert.Equal(255, fill.A);
        double[] surface = [fill.R, fill.G, fill.B];
        Assert.Equal(Brush("Foreground"), Brush("TextElement.Foreground"));
        AssertReadable(Parse(colors[Brush("Foreground")]), surface, $"{theme}/tooltip");
        // The outline has to show on the fill itself, whatever is behind the tooltip.
        var outline = Composite(Parse(colors[Brush("BorderBrush")]), surface);
        Assert.True(Math.Abs(Luminance(outline[0], outline[1], outline[2]) - Luminance(surface[0], surface[1], surface[2])) > 0.02, $"{theme}/tooltip outline");
    }

    private static double[] Composite((int A, int R, int G, int B) foreground, double[] background)
    {
        double alpha = foreground.A / 255d;
        return [foreground.R * alpha + background[0] * (1 - alpha),
            foreground.G * alpha + background[1] * (1 - alpha), foreground.B * alpha + background[2] * (1 - alpha)];
    }

    private static void AssertReadable((int A, int R, int G, int B) text, double[] background, string label)
    {
        double surface = Luminance(background[0], background[1], background[2]);
        double foreground = Luminance(text.R, text.G, text.B);
        double contrast = (Math.Max(foreground, surface) + 0.05) / (Math.Min(foreground, surface) + 0.05);
        Assert.True(contrast >= 4.5, $"{label}: {contrast:F2}:1");
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void CapsuleTextMeetsContrastOnEveryExtremeBackdrop(string theme)
    {
        var palette = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Themes", $"Glass.{theme}.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var brushes = palette.Root!.Elements().Where(e => e.Name.LocalName == "SolidColorBrush")
            .Where(e => new[] { "GlassCapsuleBrush", "GlassOverlayBrush", "GlassOverlayTextBrush", "GlassOverlaySecondaryTextBrush" }
                .Contains((string)e.Attribute(x + "Key")!))
            .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => Parse((string)e.Attribute("Color")!));
        var tint = brushes["GlassCapsuleBrush"];
        Assert.Equal(204, tint.A);
        Assert.Equal(31, brushes["GlassOverlayBrush"].A);
        foreach (string key in new[] { "GlassOverlayTextBrush", "GlassOverlaySecondaryTextBrush" })
        foreach (int backdrop in Enumerable.Range(0, 8))
        {
            double[] background = [backdrop % 2 * 255, (backdrop / 2) % 2 * 255, backdrop / 4 * 255];
            double alpha = tint.A / 255d;
            double luminance = Luminance(tint.R * alpha + background[0] * (1 - alpha),
                tint.G * alpha + background[1] * (1 - alpha), tint.B * alpha + background[2] * (1 - alpha));
            var text = brushes[key];
            double foreground = Luminance(text.R, text.G, text.B);
            double contrast = (Math.Max(foreground, luminance) + 0.05) / (Math.Min(foreground, luminance) + 0.05);
            Assert.True(contrast >= 4.5, $"{theme}/{key}/{backdrop}: {contrast:F2}:1");
        }
    }

    private static (int A, int R, int G, int B) Parse(string color)
    {
        if (color == "Transparent") return (0, 255, 255, 255);
        string value = color.TrimStart('#');
        if (value.Length == 6) value = "FF" + value;
        return (Convert.ToInt32(value[..2], 16), Convert.ToInt32(value[2..4], 16),
            Convert.ToInt32(value[4..6], 16), Convert.ToInt32(value[6..8], 16));
    }

    private static double Luminance(double r, double g, double b)
    {
        static double Linear(double channel) => channel / 255 <= 0.04045
            ? channel / 255 / 12.92 : Math.Pow((channel / 255 + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }
}
