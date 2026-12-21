using CapsWriter.Core.Config;

namespace CapsWriter.Tests;

public sealed class GlassAppearanceTests
{
    [Theory]
    [InlineData(6, 1, 7601, false)]
    [InlineData(10, 0, 19045, false)]
    [InlineData(10, 0, 22000, false)]
    [InlineData(10, 0, 22620, false)]
    [InlineData(10, 0, 22621, true)]
    [InlineData(10, 0, 26200, true)]
    public void AcrylicRequiresTheDesktopBackdropApi(int major, int minor, int build, bool expected)
    {
        Assert.Equal(expected, GlassAppearance.SupportsDesktopAcrylic(new Version(major, minor, build)));
    }

    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, true)]
    public void AccessibilityOrMissingPlatformSupportUsesOpaqueMaterials(
        bool highContrast, bool transparencyEnabled, bool acrylicSupported, bool expectedOpaque)
    {
        Assert.Equal(expectedOpaque, GlassAppearance.RequiresOpaqueSurfaces(highContrast, transparencyEnabled, acrylicSupported));
    }
}
