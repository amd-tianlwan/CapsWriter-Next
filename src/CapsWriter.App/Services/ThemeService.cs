using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CapsWriter.App.Interop;
using CapsWriter.Core.Config;
using CapsWriter.Core.Logging;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace CapsWriter.App.Services;

/// <summary>Glass materials follow the selected theme and the Windows accessibility preferences.</summary>
internal static class ThemeService
{
    private sealed class WindowMaterialState { public string Backend = "opaque"; }
    private static readonly ConditionalWeakTable<FluentWindow, WindowMaterialState> Attached = new();
    private static readonly ConditionalWeakTable<Window, IndicatorGlassMaterial> Indicators = new();
    private static ResourceDictionary? _palette;
    private static bool _watching;

    public static AppTheme Setting { get; private set; } = AppTheme.System;
    public static WindowBackdropType Backdrop { get; private set; } = WindowBackdropType.None;
    public static bool ReducedTransparency { get; private set; }

    /// <summary>The theme that is applied now.</summary>
    public static ApplicationTheme Applied => Resolve(Setting);

    public static void Apply(AppTheme setting)
    {
        bool acrylic = OperatingSystem.IsWindows() && GlassAppearance.SupportsDesktopAcrylic(Environment.OSVersion.Version);
        ApplyCore(setting, SystemParameters.HighContrast, ReadPersonalizationFlag("EnableTransparency", fallback: true), acrylic);
    }

    /// <summary>Renders accessibility fallbacks in the isolated UI diagnostics without changing Windows preferences.</summary>
    internal static void ApplyPreview(AppTheme setting, bool highContrast, bool transparencyEnabled, bool acrylicSupported = true) =>
        ApplyCore(setting, highContrast, transparencyEnabled, acrylicSupported);

    private static void ApplyCore(AppTheme setting, bool highContrast, bool transparencyEnabled, bool acrylicSupported)
    {
        Setting = setting;
        try
        {
            WatchPreferences();
            ReducedTransparency = GlassAppearance.RequiresOpaqueSurfaces(highContrast, transparencyEnabled, acrylicSupported);
            Backdrop = ReducedTransparency ? WindowBackdropType.None : WindowBackdropType.Acrylic;
            // The invisible main window must never give a native backdrop to the layered overlays.
            ApplicationThemeManager.Apply(Applied, WindowBackdropType.None, updateAccent: true);
            ApplyPalette(highContrast);
            foreach (var window in Application.Current.Windows.OfType<FluentWindow>())
                Attach(window);
            foreach (Window window in Application.Current.Windows)
                if (Indicators.TryGetValue(window, out var material)) UpdateIndicator(window, material);
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Applying the {setting} theme failed: {ex.Message}");
        }
    }

    /// <summary>Only normal Fluent windows receive the native desktop material.</summary>
    public static void Attach(FluentWindow window)
    {
        if (!Attached.TryGetValue(window, out _))
        {
            Attached.Add(window, new WindowMaterialState());
            window.SourceInitialized += (_, _) => UpdateWindow(window);
            // WPF-UI queues its own Acrylic application from SourceInitialized until Loaded.
            // Run after every handler in that routed event, so the final native material remains our light preset.
            window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (window.IsLoaded) UpdateWindow(window);
            });
        }
        UpdateWindow(window);
    }

    public static void AttachIndicator(Window window, double inset, double cornerRadius, UIElement? opacitySource = null)
    {
        if (!Indicators.TryGetValue(window, out var material))
        {
            material = new IndicatorGlassMaterial(window, inset, cornerRadius, opacitySource);
            Indicators.Add(window, material);
            var attached = material;
            attached.AvailabilityChanged += () => UpdateIndicatorColors(window, attached);
            window.SourceInitialized += (_, _) => UpdateIndicator(window, attached);
        }
        UpdateIndicator(window, material);
    }

    internal static string IndicatorMaterial(Window window) =>
        Indicators.TryGetValue(window, out var material) ? material.Backend : "tinted-fallback";

    internal static string WindowMaterial(FluentWindow window) =>
        Attached.TryGetValue(window, out var material) ? material.Backend : "opaque";

    internal static string RefreshIndicatorRegion(Window window) =>
        IndicatorRegion(window);

    internal static string IndicatorRegion(Window window) =>
        Indicators.TryGetValue(window, out var material) ? material.DescribeRegion() : "not-attached";

    internal static nint IndicatorBackingHandle(Window window) =>
        Indicators.TryGetValue(window, out var material) ? material.BackingHandle : 0;

    internal static byte IndicatorBackingAlpha(Window window) =>
        Indicators.TryGetValue(window, out var material) ? material.BackingAlpha : (byte)0;

    internal static float IndicatorVisualOpacity(Window window) =>
        Indicators.TryGetValue(window, out var material) ? material.VisualOpacity : 0;

    internal static Size IndicatorVisualSize(Window window) =>
        Indicators.TryGetValue(window, out var material) ? material.VisualSize : default;

    internal static string IndicatorClip(Window window) =>
        Indicators.TryGetValue(window, out var material) ? material.Clip : "none";

    internal static void BeginIndicatorGeometryUpdate(Window window, System.Drawing.Rectangle bounds, double cornerRadius)
    {
        if (Indicators.TryGetValue(window, out var material)) material.BeginGeometryUpdate(bounds, cornerRadius);
    }

    internal static void UpdateIndicatorGeometry(Window window, double inset, double cornerRadius)
    {
        if (Indicators.TryGetValue(window, out var material)) material.UpdateGeometry(inset, cornerRadius);
    }

    private static void UpdateIndicator(Window window, IndicatorGlassMaterial material)
    {
        material.Apply(!ReducedTransparency, Applied == ApplicationTheme.Dark);
        UpdateIndicatorColors(window, material);
    }

    private static void UpdateIndicatorColors(Window window, IndicatorGlassMaterial material)
    {
        window.Resources.Remove("GlassOverlayBrush");
        window.Resources.Remove("GlassCapsuleBrush");
        if (!material.Active)
        {
            window.Resources["GlassOverlayBrush"] = Application.Current.Resources["GlassOverlayFallbackBrush"];
            window.Resources["GlassCapsuleBrush"] = Application.Current.Resources["GlassOverlayFallbackBrush"];
        }
    }

    private static void UpdateWindow(FluentWindow window)
    {
        try
        {
            window.WindowBackdropType = Backdrop;
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == 0)
            {
                window.Background = ReducedTransparency ? OpaqueCanvas() : Brushes.Transparent;
                return;
            }

            // The Window overload queues Loaded callbacks and the background manager also changes owned overlays.
            // Only this normal window receives a backdrop; its layered notification windows keep their clear margins.
            if (Backdrop == WindowBackdropType.Acrylic)
            {
                WindowBackdrop.RemoveBackdrop(handle);
                WindowBackdrop.ApplyBackdrop(handle, WindowBackdropType.None);
                WindowBackdrop.RemoveBackground(window);
                if (IndicatorGlassMaterial.TryApplyLightWindowBlur(window))
                    Attached.GetValue(window, static _ => new()).Backend = "compat-light-blur";
                else if (WindowBackdrop.ApplyBackdrop(handle, Backdrop))
                    Attached.GetValue(window, static _ => new()).Backend = "system-acrylic";
                else
                    ApplyOpaqueWindow(window);
            }
            else
                ApplyOpaqueWindow(window);
        }
        catch (Exception ex)
        {
            ApplyOpaqueWindow(window);
            FileLog.Warn($"Theming a window failed: {ex.Message}");
        }
    }

    private static void ApplyOpaqueWindow(FluentWindow window)
    {
        Attached.GetValue(window, static _ => new()).Backend = "opaque";
        IndicatorGlassMaterial.RemoveWindowBlur(window);
        window.WindowBackdropType = WindowBackdropType.None;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != 0)
        {
            WindowBackdrop.RemoveBackdrop(handle);
            WindowBackdrop.ApplyBackdrop(handle, WindowBackdropType.None);
        }
        var brush = OpaqueCanvas();
        window.Background = brush;
        if (handle != 0 && HwndSource.FromHwnd(handle)?.CompositionTarget is { } target)
            target.BackgroundColor = brush.Color;
    }

    private static SolidColorBrush OpaqueCanvas() => OpaqueBrush("GlassCanvasBrush");

    private static SolidColorBrush OpaqueBrush(string key)
    {
        var canvas = (SolidColorBrush)Application.Current.Resources[key];
        return new SolidColorBrush(Color.FromRgb(canvas.Color.R, canvas.Color.G, canvas.Color.B));
    }

    private static void WatchPreferences()
    {
        if (_watching)
            return;
        _watching = true;
        SystemEvents.UserPreferenceChanged += (_, _) => Refresh();
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(SystemParameters.HighContrast) or nameof(SystemParameters.ClientAreaAnimation))
                Refresh();
        };
    }

    private static void Refresh()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(() => Apply(Setting));
    }

    private static void ApplyPalette(bool highContrast)
    {
        var resources = Application.Current.Resources;
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Themes/Glass.{(Applied == ApplicationTheme.Dark ? "Dark" : "Light")}.xaml"),
        };
        if (ReducedTransparency)
        {
            foreach (var key in new[] { "GlassCanvasBrush", "GlassSurfaceBrush", "GlassStrongBrush", "GlassMenuBrush", "GlassControlBrush", "GlassHoverBrush", "GlassSelectedBrush", "GlassOverlayBrush", "GlassCapsuleBrush", "GlassOverlayFallbackBrush", "GlassOverlayControlBrush", "GlassOverlayHoverBrush", "SettingsPanelBrush", "SettingsSidebarBrush", "SettingsInputBrush" })
            {
                if (palette[key] is SolidColorBrush brush)
                {
                    var color = brush.Color;
                    palette[key] = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
                }
            }
        }
        if (highContrast)
        {
            foreach (var key in new[] { "GlassCanvasBrush", "GlassSurfaceBrush", "GlassStrongBrush", "GlassMenuBrush", "GlassControlBrush", "GlassHoverBrush", "GlassOverlayBrush", "GlassCapsuleBrush", "GlassOverlayFallbackBrush", "GlassOverlayControlBrush" })
                palette[key] = SystemColors.WindowBrush;
            foreach (var key in new[] { "GlassTextBrush", "GlassSecondaryTextBrush", "GlassTertiaryTextBrush", "GlassOverlayTextBrush", "GlassOverlaySecondaryTextBrush", "GlassOverlayWarningBrush", "GlassOutlineBrush", "GlassHairlineBrush", "GlassOverlayOutlineBrush" })
                palette[key] = SystemColors.WindowTextBrush;
            foreach (var key in new[] { "GlassAccentBrush", "GlassFocusBrush", "GlassSelectedBrush" })
                palette[key] = SystemColors.HighlightBrush;
            palette["GlassAccentSoftBrush"] = SystemColors.WindowBrush;
            palette["GlassOverlayHoverBrush"] = SystemColors.WindowBrush;
            palette["GlassAccentTextBrush"] = SystemColors.HighlightTextBrush;
            palette["GlassSelectedTextBrush"] = SystemColors.HighlightTextBrush;
            foreach (var key in new[] { "SettingsPanelBrush", "SettingsSidebarBrush", "SettingsInputBrush" })
                palette[key] = SystemColors.WindowBrush;
            palette["SettingsInputBorderBrush"] = SystemColors.WindowTextBrush;
            palette["SettingsNavSelectedBrush"] = SystemColors.HighlightBrush;
            palette["SettingsNavSelectedTextBrush"] = SystemColors.HighlightTextBrush;
        }
        if (_palette is not null)
            resources.MergedDictionaries.Remove(_palette);
        else
        {
            var initial = resources.MergedDictionaries.FirstOrDefault(d => d.Source?.OriginalString.EndsWith("Glass.Light.xaml", StringComparison.Ordinal) == true);
            if (initial is not null)
                resources.MergedDictionaries.Remove(initial);
        }
        resources.MergedDictionaries.Add(palette);
        _palette = palette;
        resources["GlassDecorationOpacity"] = ReducedTransparency ? 0d : 1d;
        resources["GlassShadowOpacity"] = highContrast ? 0d : Applied == ApplicationTheme.Dark ? 0.12d : 0.06d;
        resources["GlassShadowColor"] = Applied == ApplicationTheme.Dark ? Color.FromRgb(0, 7, 20) : Color.FromRgb(36, 61, 102);
        // Existing pages and WPF-UI controls share the same semantic colors as the new surfaces.
        foreach (var (target, source) in new[]
        {
            ("TextFillColorPrimaryBrush", "GlassTextBrush"),
            ("TextFillColorSecondaryBrush", "GlassSecondaryTextBrush"),
            ("TextFillColorTertiaryBrush", "GlassTertiaryTextBrush"),
            ("AccentFillColorDefaultBrush", "GlassAccentBrush"),
            ("TextOnAccentFillColorPrimaryBrush", "GlassAccentTextBrush"),
            ("ApplicationBackgroundBrush", "GlassCanvasBrush"),
            ("CardBackgroundFillColorDefaultBrush", "GlassSurfaceBrush"),
            ("CardStrokeColorDefaultBrush", "GlassOutlineBrush"),
            ("DividerStrokeColorDefaultBrush", "GlassHairlineBrush"),
            ("ControlFillColorDefaultBrush", "GlassControlBrush"),
            ("ControlStrokeColorDefaultBrush", "GlassOutlineBrush"),
            ("ControlStrokeColorSecondaryBrush", "GlassHairlineBrush"),
            ("SubtleFillColorSecondaryBrush", "GlassAccentSoftBrush"),
            ("SubtleFillColorTertiaryBrush", "GlassHoverBrush"),
        })
            resources[target] = palette[source];
    }

    public static ApplicationTheme Resolve(AppTheme setting) => setting switch
    {
        AppTheme.Light => ApplicationTheme.Light,
        AppTheme.Dark => ApplicationTheme.Dark,
        _ => ReadPersonalizationFlag("AppsUseLightTheme", fallback: true) ? ApplicationTheme.Light : ApplicationTheme.Dark,
    };

    private static bool ReadPersonalizationFlag(string name, bool fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue(name) is int value ? value != 0 : fallback;
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Reading Windows appearance preference {name} failed: {ex.Message}");
            return fallback;
        }
    }
}
