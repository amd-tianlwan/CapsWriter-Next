namespace CapsWriter.Core.Config;

/// <summary>Accessibility and platform support take priority over translucent materials.</summary>
public static class GlassAppearance
{
    // WPF-UI also reports legacy Mica as Acrylic support; desktop acrylic needs the documented DWM API.
    public static bool SupportsDesktopAcrylic(Version windowsVersion) => windowsVersion >= new Version(10, 0, 22621);

    public static bool RequiresOpaqueSurfaces(bool highContrast, bool transparencyEnabled, bool acrylicSupported) =>
        highContrast || !transparencyEnabled || !acrylicSupported;
}
