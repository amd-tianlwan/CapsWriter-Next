using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CapsWriter.App.Controls;
using CapsWriter.App.Indicator;
using CapsWriter.App.Interop;
using CapsWriter.App.Settings;
using CapsWriter.App.Toast;
using CapsWriter.Core.Config;
using CapsWriter.Core.Output;
using Ellipse = System.Windows.Shapes.Ellipse;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;
using WindowCornerPreference = Wpf.Ui.Controls.WindowCornerPreference;

namespace CapsWriter.App.Services;

/// <summary>Captures real DWM materials over a synthetic scene, activating only its own samples and restoring focus.</summary>
internal static class GlassDiagnostics
{
    internal sealed record IndicatorBackingSnapshot(string Material, long Handle, int X, int Y, int Width, int Height,
        int ExpectedX, int ExpectedY, int ExpectedWidth, int ExpectedHeight, int AlignmentError, bool Visible,
        bool NoActivate, bool ClickThrough, bool BehindForeground, bool RoundedRegion, string Region, string Clip,
        int Alpha, int ExpectedAlpha, bool AlphaKnown, double VisualOpacity, double ExpectedVisualOpacity, double VisualWidth, double VisualHeight)
    {
        public bool Valid => Material != "composition-host-backdrop" ? !Visible :
            AlignmentError <= 1 && NoActivate && ClickThrough && BehindForeground &&
            Clip.StartsWith("composition-rounded-geometry", StringComparison.Ordinal) && AlphaKnown &&
            Math.Abs(VisualWidth - Width) <= 1 && Math.Abs(VisualHeight - Height) <= 1 &&
            Math.Abs(Alpha - ExpectedAlpha) <= 1 && Math.Abs(VisualOpacity - ExpectedVisualOpacity) <= 1d / 255 &&
            (ExpectedVisualOpacity <= 1d / 255 ? !Visible || VisualOpacity <= 1d / 255 : Visible);
    }

    internal static IndicatorBackingSnapshot InspectBacking(Window window)
    {
        string material = ThemeService.IndicatorMaterial(window);
        nint native = ThemeService.IndicatorBackingHandle(window);
        var expected = Win32.PixelBounds(window);
        var dpi = VisualTreeHelper.GetDpi(window);
        expected.Inflate(-(int)Math.Round(18 * dpi.DpiScaleX), -(int)Math.Round(18 * dpi.DpiScaleY));
        var actual = native != 0 && GetWindowRect(native, out var bounds)
            ? System.Drawing.Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) : default;
        long style = native == 0 ? 0 : GetWindowLongPtr(native, -20);
        int alignment = native == 0 ? int.MaxValue : Math.Max(Math.Max(Math.Abs(actual.Left - expected.Left), Math.Abs(actual.Top - expected.Top)),
            Math.Max(Math.Abs(actual.Right - expected.Right), Math.Abs(actual.Bottom - expected.Bottom)));
        bool behind = false;
        var visited = new HashSet<nint>();
        for (nint candidate = GetWindow(new WindowInteropHelper(window).Handle, 2); candidate != 0 && visited.Add(candidate); candidate = GetWindow(candidate, 2))
        {
            if (candidate != native) continue;
            behind = true;
            break;
        }
        byte alpha = 0;
        bool alphaKnown = native != 0 && GetLayeredWindowAttributes(native, out _, out alpha, out uint flags) && (flags & 2) != 0;
        bool rounded = false;
        string regionDescription = "none";
        nint region = CreateRectRgn(0, 0, 0, 0);
        if (native != 0 && region != 0)
        {
            try
            {
                int kind = GetWindowRgn(native, region);
                GetRgnBox(region, out var rectangle);
                regionDescription = $"{kind}@{rectangle.Left},{rectangle.Top},{rectangle.Right},{rectangle.Bottom}";
                rounded = kind == 3 && !PtInRegion(region, 1, 1) &&
                    !PtInRegion(region, Math.Max(0, actual.Width - 2), 1) &&
                    PtInRegion(region, actual.Width / 2, actual.Height / 2);
            }
            finally { DeleteObject(region); }
        }
        else if (region != 0) DeleteObject(region);
        var visualSize = ThemeService.IndicatorVisualSize(window);
        return new(material, (long)native, actual.X, actual.Y, actual.Width, actual.Height,
            expected.X, expected.Y, expected.Width, expected.Height, alignment, native != 0 && IsWindowVisible(native),
            (style & Win32.WS_EX_NOACTIVATE) != 0, (style & Win32.WS_EX_TRANSPARENT) != 0, behind, rounded, regionDescription, ThemeService.IndicatorClip(window),
            alphaKnown ? alpha : -1, 255, alphaKnown, ThemeService.IndicatorVisualOpacity(window), window.Opacity, visualSize.Width, visualSize.Height);
    }

    public static async Task RenderAsync(string folder, bool indicatorsOnly = false, bool allMonitors = false, bool previewOnly = false)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CAPSWRITER_HOME")))
            throw new InvalidOperationException("Glass diagnostics require an isolated CAPSWRITER_HOME.");
        Directory.CreateDirectory(folder);
        var report = new List<string> { "Backgrounds are generated geometry; no wallpaper or user image is used." };
        if (previewOnly) report.Add("mode=preview-only; pixel-blur-validation=not-run; monitor-selection=diagnostic-override");
        report.Add($"environment: remote-session={SystemParameters.IsRemoteSession}; render-tier={RenderCapability.Tier >> 16}; " +
            $"high-contrast={SystemParameters.HighContrast}");
        var failures = new List<string>();
        nint foreground = Win32.GetForegroundWindow();
        report.Add($"original-foreground=0x{foreground:X}");
        var previousTheme = ThemeService.Setting;
        var area = Win32.ActiveWorkArea();
        var allowed = new HashSet<nint>();
        var backing = new Window
        {
            Title = "CapsWriter 玻璃材质验证背景",
            Style = new Style(typeof(Window)),
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = false,
            ShowInTaskbar = false,
            Topmost = true,
            Background = Brushes.White,
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        SettingsWindow? settings = null;
        FluentWindow? material = null;
        ToastWindow? toast = null;
        var store = ConfigStore.Load(AppPaths.ConfigFile, _ => { });
        var host = new AppHost(store);
        try
        {
            nint backingHandle = new WindowInteropHelper(backing).EnsureHandle();
            allowed.Add(backingHandle);
            Win32.MakeOverlay(backing, clickThrough: false);
            Win32.MoveTo(backing, area.Left + 16, area.Top + 16);
            double dpi = GetDpiForWindow(backingHandle) / 96d;
            int pixelWidth = Math.Min(area.Width - 32, (int)Math.Round(1080 * dpi));
            int pixelHeight = Math.Min(area.Height - 32, (int)Math.Round(820 * dpi));
            backing.Width = pixelWidth / dpi;
            backing.Height = pixelHeight / dpi;
            if (backing.Width < 836 || backing.Height < 596)
                throw new InvalidOperationException("The active display is too small for an enclosed settings sample.");
            backing.Content = Scene(false);
            backing.Show();
            await Settle();
            var capture = Win32.PixelBounds(backing);
            capture.Inflate(-1, -1);
            if (!area.Contains(capture))
                throw new InvalidOperationException("The synthetic scene extends beyond the active work area.");

            if (!indicatorsOnly && !previewOnly)
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                ThemeService.Apply(theme);
                string name = theme.ToString().ToLowerInvariant();
                settings = new SettingsWindow(host, "voice")
                {
                    Owner = backing,
                    Width = Math.Min(1000, backing.Width - 56),
                    Height = Math.Min(740, backing.Height - 56),
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Topmost = true,
                };
                nint handle = new WindowInteropHelper(settings).EnsureHandle();
                allowed.Add(handle);
                Win32.MoveTo(settings, capture.Left + (int)Math.Round(28 * dpi), capture.Top + (int)Math.Round(28 * dpi));
                settings.Show();
                await Settle();
                var sampleBounds = Win32.PixelBounds(settings);
                if (!capture.Contains(sampleBounds))
                    throw new InvalidOperationException("The sample window is not completely covered by the synthetic background.");
                backing.Content = Scene(false);
                await Settle();
                using var first = Capture(capture, backingHandle, allowed);
                first.Save(Path.Combine(folder, $"glass-settings-{name}-inactive.png"), System.Drawing.Imaging.ImageFormat.Png);
                backing.Content = Scene(true);
                await Settle();
                using var second = Capture(capture, backingHandle, allowed);
                second.Save(Path.Combine(folder, $"glass-settings-{name}-inactive-alternate.png"), System.Drawing.Imaging.ImageFormat.Png);
                var interior = sampleBounds;
                interior.Inflate(-24, -24);
                interior.Offset(-capture.Left, -capture.Top);
                double difference = MeanDifference(first, second, interior);
                string settingsBackend = ThemeService.WindowMaterial(settings);
                int settingsBackdrop = Win32.SystemBackdrop(handle);
                report.Add($"settings-{name}-inactive: material={settingsBackend}; backdrop={settingsBackdrop}; backend-consistent={WindowBackendConsistent(settingsBackend, settingsBackdrop)}; reduced-transparency={ThemeService.ReducedTransparency}; " +
                    $"interior-background-change={difference:F3}/255; expected=system-inactive-fallback; native-dpi={GetDpiForWindow(handle)}");
                await ActivateSample(settings);
                backing.Content = Scene(false);
                await Settle();
                using var activeFirst = Capture(capture, backingHandle, allowed);
                activeFirst.Save(Path.Combine(folder, $"glass-settings-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
                backing.Content = Scene(true);
                await Settle();
                using var activeSecond = Capture(capture, backingHandle, allowed);
                activeSecond.Save(Path.Combine(folder, $"glass-settings-{name}-alternate.png"), System.Drawing.Imaging.ImageFormat.Png);
                RecordTransmission(report, failures, $"settings-{name}-active", activeFirst, activeSecond, interior, handle, ThemeService.WindowMaterial(settings));
                settings.Close();
                settings = null;
                allowed.Remove(handle);

                backing.Content = Scene(false);
                material = MaterialSample(backing);
                nint materialHandle = new WindowInteropHelper(material).EnsureHandle();
                allowed.Add(materialHandle);
                Win32.MoveTo(material, capture.Left + (capture.Width - (int)Math.Round(material.Width * dpi)) / 2,
                    capture.Top + (capture.Height - (int)Math.Round(material.Height * dpi)) / 2);
                material.Show();
                await ActivateSample(material);
                if (!capture.Contains(Win32.PixelBounds(material)))
                    throw new InvalidOperationException("The material sample is not completely covered by its background.");
                using var sample = Capture(capture, backingHandle, allowed);
                sample.Save(Path.Combine(folder, $"glass-material-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
                backing.Content = Scene(true);
                await Settle();
                using var materialAlternate = Capture(capture, backingHandle, allowed);
                materialAlternate.Save(Path.Combine(folder, $"glass-material-{name}-alternate.png"), System.Drawing.Imaging.ImageFormat.Png);
                var materialInterior = Win32.PixelBounds(material);
                materialInterior.Inflate(-24, -24);
                materialInterior.Offset(-capture.Left, -capture.Top);
                RecordTransmission(report, failures, $"material-{name}-active", sample, materialAlternate, materialInterior, materialHandle, ThemeService.WindowMaterial(material));
                material.Close();
                material = null;
                allowed.Remove(materialHandle);

                await RestoreForeground(foreground);
                backing.Content = Scene(false);
                await Settle();

                toast = new ToastWindow
                {
                    Owner = backing, WindowStartupLocation = WindowStartupLocation.Manual,
                    ShowActivated = false, ShowInTaskbar = false, Topmost = true,
                };
                toast.Configure("语音识别完成，文字已准备好。", error: false);
                nint toastHandle = new WindowInteropHelper(toast).EnsureHandle();
                allowed.Add(toastHandle);
                Win32.MoveTo(toast, capture.Left + (capture.Width - (int)Math.Round(toast.Width * dpi)) / 2,
                    capture.Top + (capture.Height - (int)Math.Round(180 * dpi)) / 2);
                toast.Show();
                await Settle();
                var toastBounds = Win32.PixelBounds(toast);
                if (!capture.Contains(toastBounds))
                    throw new InvalidOperationException("The notification is not completely covered by its synthetic background.");
                using var toastFirst = Capture(capture, backingHandle, allowed);
                toastFirst.Save(Path.Combine(folder, $"glass-notification-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
                backing.Content = Scene(true);
                await Settle();
                using var toastSecond = Capture(capture, backingHandle, allowed);
                toastSecond.Save(Path.Combine(folder, $"glass-notification-{name}-alternate.png"), System.Drawing.Imaging.ImageFormat.Png);
                toastBounds.Inflate(-(int)Math.Round(28 * dpi), -(int)Math.Round(28 * dpi));
                toastBounds.Offset(-capture.Left, -capture.Top);
                report.Add($"notification-{name}-inactive: backdrop={Win32.SystemBackdrop(toastHandle)}; material=layered-tint; " +
                    $"interior-background-change={MeanDifference(toastFirst, toastSecond, toastBounds):F3}/255; native-blur=False");
                toast.Close();
                toast = null;
                allowed.Remove(toastHandle);
            }
            if (!previewOnly)
            {
                if (allMonitors)
                    await ProbeAllMonitors(folder, report, failures, backing, backingHandle, allowed, foreground);
                else
                    await ProbeIndicators(folder, report, failures, backing, backingHandle, allowed, area, foreground);
            }
            if (failures.Count == 0)
                await RenderPreviews(folder, report, backing, backingHandle, allowed, area, foreground);
        }
        finally
        {
            settings?.Close();
            material?.Close();
            toast?.Close();
            backing.Close();
            host.Dispose();
            ThemeService.Apply(previousTheme);
            await RestoreForeground(foreground);
            report.Add($"foreground-restored={Win32.GetForegroundWindow() == foreground}");
            File.WriteAllLines(Path.Combine(folder, "glass-report.txt"), report);
        }
        if (Win32.GetForegroundWindow() != foreground)
            throw new InvalidOperationException("The glass diagnostic could not restore the previous foreground window.");
        if (failures.Count > 0)
            throw new InvalidOperationException("Native background transmission was not verified: " + string.Join(", ", failures));
    }

    private static async Task ProbeIndicators(string folder, List<string> report, List<string> failures, Window backing,
        nint backingHandle, HashSet<nint> allowed, System.Drawing.Rectangle area, nint foreground, string suffix = "", bool compact = false,
        System.Windows.Forms.Screen? diagnosticMonitor = null)
    {
        await RestoreForeground(foreground);
        Win32.MoveTo(backing, area.Left, area.Top);
        await Settle();
        double dpi = GetDpiForWindow(backingHandle) / 96d;
        backing.Width = area.Width / dpi;
        backing.Height = area.Height / dpi;
        Win32.MoveTo(backing, area.Left, area.Top);
        await Settle();
        var covered = Win32.PixelBounds(backing);
        covered.Inflate(-1, -1);
        foreach (var theme in compact ? new[] { AppTheme.Light } : new[] { AppTheme.Light, AppTheme.Dark })
        {
            ThemeService.Apply(theme);
            string name = theme.ToString().ToLowerInvariant() + suffix;
            var indicator = new IndicatorWindow { Owner = backing, DiagnosticMonitor = diagnosticMonitor };
            nint handle = new WindowInteropHelper(indicator).EnsureHandle();
            allowed.Add(handle);
            var nativeHandles = new HashSet<nint>();
            var backingFrames = new List<IndicatorBackingSnapshot>();
            void AllowBacking()
            {
                nint native = ThemeService.IndicatorBackingHandle(indicator);
                if (native != 0) { nativeHandles.Add(native); allowed.Add(native); }
            }
            void Rendered(object? sender, EventArgs args)
            {
                if (indicator.IsVisible && indicator.Opacity >= 0.02)
                    backingFrames.Add(InspectBacking(indicator));
            }
            CompositionTarget.Rendering += Rendered;
            try
            {
                foreach (string state in compact ? new[] { "recording", "result-short" } : new[] { "recording", "busy", "result-short", "result-long" })
                {
                    void Present()
                    {
                        switch (state)
                        {
                            case "recording":
                                indicator.ShowRecording("");
                                indicator.SetElapsed(TimeSpan.FromSeconds(7));
                                for (int i = 0; i < 24; i++) indicator.PushLevel(0.04f + i * 0.001f);
                                break;
                            case "busy": indicator.ShowBusy("识别中"); break;
                            case "result-short": indicator.ShowResult("已完成", "", canCopy: true); break;
                            default: indicator.ShowResult("明天下午三点开会，讨论 MI300X 上 vLLM 推理优化的实验结果。", "", canCopy: true); break;
                        }
                    }
                    backing.Content = Scene(false);
                    Present();
                    AllowBacking();
                    await Settle();
                    var bounds = Win32.PixelBounds(indicator);
                    var capture = bounds;
                    capture.Inflate(12, 12);
                    if (!covered.Contains(capture))
                        throw new InvalidOperationException("The indicator is not enclosed by its synthetic background.");
                    var pattern = IndicatorPattern.Create(bounds, area, dpi);
                    indicator.HideNow();
                    backing.Content = PatternScene(false, pattern);
                    await Settle();
                    using var baseline = Capture(capture, backingHandle, allowed);
                    Present();
                    AllowBacking();
                    await Settle();
                    var shown = Win32.PixelBounds(indicator);
                    if (shown != bounds)
                        throw new InvalidOperationException("The indicator did not settle to its measured sample bounds.");
                    using var first = Capture(capture, backingHandle, allowed);
                    first.Save(Path.Combine(folder, $"glass-indicator-{state}-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
                    backing.Content = PatternScene(true, pattern);
                    await Settle();
                    using var second = Capture(capture, backingHandle, allowed);
                    second.Save(Path.Combine(folder, $"glass-indicator-{state}-{name}-alternate.png"), System.Drawing.Imaging.ImageFormat.Png);
                    baseline.Save(Path.Combine(folder, $"glass-indicator-{state}-{name}-background.png"), System.Drawing.Imaging.ImageFormat.Png);

                    var interior = bounds;
                    interior.Inflate(-(int)Math.Ceiling(25 * dpi), -(int)Math.Ceiling(23 * dpi));
                    interior.Offset(-capture.Left, -capture.Top);
                    double transmission = MeanDifference(first, second, interior);
                    double control = MeanDifference(first, second, new System.Drawing.Rectangle(0, 0, first.Width, 8));
                    double fineBaseline = PatternContrast(baseline, pattern, capture, fine: true);
                    double broadBaseline = PatternContrast(baseline, pattern, capture, fine: false);
                    double fine = PatternContrast(first, pattern, capture, fine: true);
                    double broad = PatternContrast(first, pattern, capture, fine: false);
                    double blurRatio = broad > 1 && fineBaseline > 1 && broadBaseline > 1
                        ? (fine / fineBaseline) / (broad / broadBaseline) : double.NaN;
                    bool blur = double.IsFinite(blurRatio) && blurRatio < 0.55 && broad > 2;
                    double paddingError = CornerDifference(first, baseline, bounds, capture, inset: 1, size: 4);
                    var body = bounds;
                    body.Inflate(-(int)Math.Round(18 * dpi), -(int)Math.Round(18 * dpi));
                    double roundEdgeError = CornerDifference(first, baseline, body, capture, inset: 1, size: 2);
                    long style = GetWindowLongPtr(handle, -20);
                    bool noActivate = (style & Win32.WS_EX_NOACTIVATE) != 0;
                    bool unchanged = Win32.GetForegroundWindow() == foreground;
                    string material = ThemeService.IndicatorMaterial(indicator);
                    var native = InspectBacking(indicator);
                    bool verified = !ThemeService.ReducedTransparency && material == "composition-host-backdrop" &&
                        transmission >= 1 && control >= 5 && blur && paddingError <= 3 && roundEdgeError <= 3 && noActivate && unchanged && native.Valid;
                    report.Add($"indicator-{state}-{name}: material={material}; backdrop={Win32.SystemBackdrop(handle)}; " +
                        $"foreground-unchanged={unchanged}; noactivate={noActivate}; click-through={(style & Win32.WS_EX_TRANSPARENT) != 0}; " +
                        $"width={bounds.Width}; height={bounds.Height}; interior-background-change={transmission:F3}/255; " +
                        $"control-background-change={control:F3}/255; fine-contrast={fine:F3}/{fineBaseline:F3}; " +
                        $"broad-contrast={broad:F3}/{broadBaseline:F3}; relative-fine-contrast={blurRatio:F3}; " +
                        $"blur-verified={blur}; padding-error={paddingError:F3}/255; round-edge-error={roundEdgeError:F3}/255; " +
                        $"glass-verified={verified}; backing=[{native}]");
                    if (!ThemeService.ReducedTransparency && !verified) failures.Add($"indicator-{state}-{name}");
                    if (state == "result-long")
                    {
                        backing.Content = PatternScene(false, pattern);
                        await Settle();
                        await ProbeIndicatorOpacity(folder, name, report, failures, indicator, material, baseline,
                            pattern, capture, backingHandle, allowed, foreground);
                    }
                    indicator.HideNow();
                }
                // Pixel baselines require isolated states; these uninterrupted changes separately exercise the shared backing during resizing.
                backing.Content = Scene(false);
                indicator.ShowRecording("");
                AllowBacking();
                await Settle();
                indicator.ShowResult("语音识别完成，展开后可以查看两行结果。", "", canCopy: true);
                await Settle();
                bool expandedLayout = PreviewFrameValid(indicator, expanded: true, area);
                File.WriteAllText(Path.Combine(folder, $"glass-indicator-expanded-layout-{name}.json"),
                    System.Text.Json.JsonSerializer.Serialize(new { Valid = expandedLayout, Frame = indicator.InspectFrame(), Backing = InspectBacking(indicator) },
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                indicator.ShowRecording("");
                await Settle();
                bool compactLayout = PreviewFrameValid(indicator, expanded: false, area);
                indicator.HideNow();
                var moving = backingFrames.FindAll(frame => frame.Material == "composition-host-backdrop");
                int invalidFrames = moving.FindAll(frame => !frame.Valid).Count;
                int compactHeight = (int)Math.Round(80 * dpi) - 2 * (int)Math.Round(18 * dpi);
                int expandedHeight = (int)Math.Round(144 * dpi) - 2 * (int)Math.Round(18 * dpi);
                int transitionFrames = moving.FindAll(frame => frame.ExpectedHeight > compactHeight + 1 && frame.ExpectedHeight < expandedHeight - 1).Count;
                report.Add($"indicator-motion-{name}: visible-frames={moving.Count}; invalid-backing-frames={invalidFrames}; " +
                    $"height-transition-frames={transitionFrames}; animations={SystemParameters.ClientAreaAnimation}; " +
                    $"expanded-layout-valid={expandedLayout}; compact-layout-valid={compactLayout}; " +
                    "frost-setting=8; native-frost=host-backdrop-system-preset-approximation; refraction=0");
                if (!ThemeService.ReducedTransparency && (moving.Count == 0 || invalidFrames > 0 || !expandedLayout || !compactLayout || SystemParameters.ClientAreaAnimation && transitionFrames == 0))
                    failures.Add($"indicator-motion-{name}");
                File.WriteAllText(Path.Combine(folder, $"glass-indicator-backing-frames-{name}.json"),
                    System.Text.Json.JsonSerializer.Serialize(backingFrames, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            finally
            {
                CompositionTarget.Rendering -= Rendered;
                indicator.HideNow();
                indicator.Close();
                allowed.Remove(handle);
                foreach (nint native in nativeHandles) allowed.Remove(native);
            }
        }
    }

    private static async Task RenderPreviews(string folder, List<string> report, Window backing, nint backingHandle, HashSet<nint> allowed,
        System.Drawing.Rectangle area, nint foreground)
    {
        foreach (string theme in new[] { "light", "dark" })
        foreach (string state in new[] { "recording", "result" })
            File.Delete(Path.Combine(folder, $"glass-preview-{state}-{theme}.png"));
        await RestoreForeground(foreground);
        Win32.MoveTo(backing, area.Left, area.Top);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        double dpi = GetDpiForWindow(backingHandle) / 96d;
        backing.Width = area.Width / dpi;
        backing.Height = area.Height / dpi;
        backing.Content = PreviewScene();
        await Task.Delay(80);
        var covered = Win32.PixelBounds(backing);
        covered.Inflate(-1, -1);
        var monitor = System.Windows.Forms.Screen.FromRectangle(area);
        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            ThemeService.Apply(theme);
            string name = theme.ToString().ToLowerInvariant();
            var indicator = new IndicatorWindow { Owner = backing, DiagnosticMonitor = monitor };
            nint handle = new WindowInteropHelper(indicator).EnsureHandle();
            allowed.Add(handle);
            nint native = 0;
            var timeline = new List<object>();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string phase = "created";
            void Record(string point) => timeline.Add(new
            {
                Milliseconds = watch.Elapsed.TotalMilliseconds, Phase = phase, Point = point,
                Frame = indicator.IsVisible ? indicator.InspectFrame() : null,
                ObservedForeground = (long)Win32.GetForegroundWindow(),
                indicator.Width, indicator.Height, indicator.ActualWidth, indicator.ActualHeight,
                Backing = InspectBacking(indicator),
            });
            void Rendered(object? sender, EventArgs args) => Record("rendering");
            CompositionTarget.Rendering += Rendered;
            try
            {
                foreach (string state in new[] { "recording", "result" })
                {
                    phase = state;
                    nint beforeForeground = Win32.GetForegroundWindow();
                    Record("before-show");
                    if (state == "recording")
                    {
                        indicator.ShowRecording("");
                        indicator.SetElapsed(TimeSpan.FromSeconds(7));
                        for (int i = 0; i < 24; i++) indicator.PushLevel(0.01f + (float)Math.Sin(i * 0.7) * 0.008f);
                    }
                    else
                        indicator.ShowResult("明天下午三点开会，讨论 MI300X 上 vLLM 推理优化的实验结果。", "", canCopy: true);
                    Record("after-show");
                    native = ThemeService.IndicatorBackingHandle(indicator);
                    if (native != 0) allowed.Add(native);
                    string trace = Path.Combine(folder, $"glass-preview-{state}-{name}.json");
                    await WaitForPreviewFrame(indicator, state == "result", trace, area);
                    DwmFlush();
                    var bounds = Win32.PixelBounds(indicator);
                    var crop = bounds;
                    crop.Inflate(52, 52);
                    if (!covered.Contains(crop))
                        throw new InvalidOperationException("The preview is not enclosed by its synthetic background.");
                    using var preview = Capture(crop, backingHandle, allowed);
                    if (Win32.PixelBounds(indicator) != bounds || !PreviewFrameValid(indicator, state == "result", area))
                        throw new InvalidOperationException("The preview changed its validated layout during capture.");
                    preview.Save(Path.Combine(folder, $"glass-preview-{state}-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
                    Record("captured");
                    nint afterForeground = Win32.GetForegroundWindow();
                    bool unchanged = beforeForeground == foreground && afterForeground == foreground;
                    report.Add($"preview-{state}-{name}: layout-validated=True; hwnd={bounds}; crop={crop}; " +
                        $"layers={indicator.InspectFrame().Layers}; foreground-unchanged={unchanged}; expected-foreground=0x{foreground:X}; " +
                        $"before-foreground=0x{beforeForeground:X}; after-foreground=0x{afterForeground:X}; foreground-change-attribution={(unchanged ? "not-applicable" : "undetermined")}");
                }
            }
            finally
            {
                CompositionTarget.Rendering -= Rendered;
                File.WriteAllText(Path.Combine(folder, $"glass-preview-timeline-{name}.json"),
                    System.Text.Json.JsonSerializer.Serialize(timeline, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                indicator.HideNow();
                indicator.Close();
                allowed.Remove(handle);
                if (native != 0) allowed.Remove(native);
            }
        }
    }

    private static bool PreviewFrameValid(IndicatorWindow indicator, bool expanded, System.Drawing.Rectangle area)
    {
        var frame = indicator.InspectFrame();
        var expected = IndicatorCardLayout.Size(expanded, area.Width / frame.DpiScale - 36);
        bool valid = frame.State == (expanded ? "Result" : "Recording") && frame.Layers == 1 &&
            Math.Abs(frame.NaturalWidth - expected.Width) < 0.5 && Math.Abs(frame.NaturalHeight - expected.Height) < 0.5 &&
            Math.Abs(frame.WidthDip - (expected.Width + 36)) < 0.5 && Math.Abs(frame.HeightDip - (expected.Height + 36)) < 0.5 &&
            Math.Abs(indicator.ActualWidth - (expected.Width + 36)) < 0.5 && Math.Abs(indicator.ActualHeight - (expected.Height + 36)) < 0.5 &&
            Math.Abs(frame.Width - (expected.Width + 36) * frame.DpiScale) <= 1 &&
            Math.Abs(frame.Height - (expected.Height + 36) * frame.DpiScale) <= 1 && frame.Opacity >= 0.99 &&
            frame.ContentOpacity >= 0.99 && frame.CopyFits && InspectBacking(indicator).Valid;
        return valid && (!expanded || frame.ResultLength > 0 && frame.ResultHeight is > 0 and <= 44.5 &&
            frame.ResultLayoutWidth > 0 && frame.ResultLayoutWidth <= expected.Width - 30 && frame.CopyLabel == "复制");
    }

    private static async Task WaitForPreviewFrame(IndicatorWindow indicator, bool expanded, string path, System.Drawing.Rectangle area)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var frames = new List<object>();
        bool valid = false;
        do
        {
            await Task.Delay(20);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var frame = indicator.InspectFrame();
            valid = PreviewFrameValid(indicator, expanded, area);
            frames.Add(new
            {
                Milliseconds = watch.Elapsed.TotalMilliseconds, Valid = valid, Frame = frame,
                indicator.Width, indicator.Height, indicator.ActualWidth, indicator.ActualHeight,
                Backing = InspectBacking(indicator),
            });
            if (valid) break;
        } while (watch.ElapsedMilliseconds < 350);
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { Expanded = expanded, Valid = valid, Samples = frames },
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        if (!valid)
            throw new InvalidOperationException($"The preview did not reach its required layout within 350 ms; see {Path.GetFileName(path)}.");
    }

    private static Grid PreviewScene()
    {
        var scene = new Grid
        {
            ClipToBounds = true,
            Background = new LinearGradientBrush(Color.FromRgb(0x8D, 0xD6, 0xE4), Color.FromRgb(0x2C, 0x62, 0x91), 65),
        };
        var shapes = new Canvas { Width = 1400, Height = 900 };
        var warm = new RadialGradientBrush();
        warm.GradientStops.Add(new GradientStop(Color.FromRgb(0xF2, 0xC4, 0x92), 0));
        warm.GradientStops.Add(new GradientStop(Color.FromArgb(0xD0, 0xDA, 0x9B, 0x6A), 0.55));
        warm.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0xDA, 0x9B, 0x6A), 1));
        var glow = new Ellipse { Width = 1200, Height = 1100, Fill = warm };
        Canvas.SetLeft(glow, 260);
        Canvas.SetTop(glow, 290);
        shapes.Children.Add(glow);
        var wave = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M0,620 C260,470 420,570 620,700 C770,800 880,710 1020,620 C1190,510 1320,620 1400,690 L1400,900 L0,900 Z"),
            Fill = new LinearGradientBrush(Color.FromArgb(0xC0, 0x55, 0xAC, 0xC8), Color.FromArgb(0x15, 0x1B, 0x56, 0x7F), 20),
        };
        shapes.Children.Add(wave);
        var light = new Ellipse
        {
            Width = 1050, Height = 530,
            Fill = new RadialGradientBrush(Color.FromArgb(0x78, 0xD4, 0xF2, 0xED), Colors.Transparent),
        };
        Canvas.SetLeft(light, -180);
        Canvas.SetTop(light, 520);
        shapes.Children.Add(light);
        scene.Children.Add(new Viewbox { Stretch = Stretch.Fill, Child = shapes });
        return scene;
    }

    private static async Task ProbeAllMonitors(string folder, List<string> report, List<string> failures, Window backing,
        nint backingHandle, HashSet<nint> allowed, nint foreground)
    {
        int index = 0;
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            index++;
            var area = screen.WorkingArea;
            Win32.MoveTo(backing, area.Left, area.Top);
            await Settle();
            double dpi = GetDpiForWindow(backingHandle) / 96d;
            backing.Width = area.Width / dpi;
            backing.Height = area.Height / dpi;
            backing.Content = Scene(false);
            await Settle();
            int nativeDpi = (int)GetDpiForWindow(backingHandle);
            report.Add($"monitor-{index}: device={screen.DeviceName}; native-dpi={nativeDpi}; area={area}; " +
                "monitor-selection=diagnostic-override; foreground-monitor-routing=not-verified; states=recording,result-short");
            await ProbeIndicators(folder, report, failures, backing, backingHandle, allowed, area, foreground,
                $"-monitor-{index}-dpi-{nativeDpi}", compact: true, diagnosticMonitor: screen);
        }
    }

    private static async Task ProbeIndicatorOpacity(string folder, string theme, List<string> report, List<string> failures,
        IndicatorWindow indicator, string material, System.Drawing.Bitmap baseline, IndicatorPattern pattern,
        System.Drawing.Rectangle capture, nint backingHandle, HashSet<nint> allowed, nint foreground)
    {
        var sample = new System.Drawing.Rectangle(pattern.X - capture.Left, pattern.SampleTop - capture.Top,
            pattern.QuarterWidth * 4, pattern.SampleHeight);
        try
        {
            indicator.BeginAnimation(UIElement.OpacityProperty, null);
            indicator.Opacity = 1;
            using var full = Capture(capture, backingHandle, allowed);
            double fullEffect = MeanDifference(full, baseline, sample);
            indicator.Opacity = 0.25;
            await Settle();
            using var quarter = Capture(capture, backingHandle, allowed);
            quarter.Save(Path.Combine(folder, $"glass-indicator-opacity-025-{theme}.png"), System.Drawing.Imaging.ImageFormat.Png);
            double quarterEffect = MeanDifference(quarter, baseline, sample);
            indicator.Opacity = 0;
            await Settle();
            using var zero = Capture(capture, backingHandle, allowed);
            zero.Save(Path.Combine(folder, $"glass-indicator-opacity-000-{theme}.png"), System.Drawing.Imaging.ImageFormat.Png);
            double zeroEffect = MeanDifference(zero, baseline, sample);
            double ratio = fullEffect > 1 ? quarterEffect / fullEffect : double.NaN;
            bool follows = zeroEffect <= 2 && double.IsFinite(ratio) && ratio is >= 0.10 and <= 0.40;
            report.Add($"indicator-opacity-{theme}: material={material}; full-effect={fullEffect:F3}/255; " +
                $"quarter-effect={quarterEffect:F3}/255; quarter-effect-ratio={ratio:F3}; zero-opacity-background-error={zeroEffect:F3}/255; " +
                $"opacity-follows-window={follows}; foreground-unchanged={Win32.GetForegroundWindow() == foreground}");
            if (material == "composition-host-backdrop" && !follows) failures.Add($"indicator-opacity-{theme}");
        }
        finally
        {
            indicator.BeginAnimation(UIElement.OpacityProperty, null);
            indicator.Opacity = 1;
        }
    }

    private static Grid PatternScene(bool alternate, IndicatorPattern pattern)
    {
        var scene = Scene(alternate);
        scene.Children.Add(new IndicatorPatternBand(pattern, alternate));
        return scene;
    }

    private sealed record IndicatorPattern(int X, int Y, int QuarterWidth, int Height, int SampleTop, int SampleHeight,
        int AreaLeft, int AreaTop, double Dpi)
    {
        public static IndicatorPattern Create(System.Drawing.Rectangle bounds, System.Drawing.Rectangle area, double dpi)
        {
            int available = bounds.Width - (int)Math.Ceiling(92 * dpi);
            int quarter = Math.Max(8, Math.Min(200, available) / 4);
            return new(bounds.Left + (bounds.Width - quarter * 4) / 2, bounds.Top + (int)Math.Round(18 * dpi),
                quarter, (int)Math.Round(44 * dpi), bounds.Top + (int)Math.Ceiling(23 * dpi),
                Math.Max(2, (int)Math.Floor(5 * dpi)), area.Left, area.Top, dpi);
        }
    }

    private sealed class IndicatorPatternBand(IndicatorPattern pattern, bool alternate) : FrameworkElement
    {
        protected override void OnRender(DrawingContext drawing)
        {
            base.OnRender(drawing);
            Brush dark = alternate ? Brushes.White : Brushes.Black, light = alternate ? Brushes.Black : Brushes.White;
            double x = (pattern.X - pattern.AreaLeft) / pattern.Dpi, y = (pattern.Y - pattern.AreaTop) / pattern.Dpi;
            double unit = 1 / pattern.Dpi, height = pattern.Height / pattern.Dpi;
            drawing.DrawRectangle(dark, null, new Rect(x, y, pattern.QuarterWidth * unit, height));
            drawing.DrawRectangle(light, null, new Rect(x + pattern.QuarterWidth * unit, y, pattern.QuarterWidth * unit, height));
            for (int pixel = 0; pixel < pattern.QuarterWidth * 2; pixel++)
                drawing.DrawRectangle(pixel % 2 == 0 ? dark : light, null,
                    new Rect(x + (pattern.QuarterWidth * 2 + pixel) * unit, y, unit, height));
        }
    }

    private static double PatternContrast(System.Drawing.Bitmap image, IndicatorPattern pattern,
        System.Drawing.Rectangle capture, bool fine)
    {
        double dark = 0, light = 0;
        int darkCount = 0, lightCount = 0;
        int start = fine ? pattern.QuarterWidth * 2 + 4 : pattern.QuarterWidth / 4;
        int end = fine ? pattern.QuarterWidth * 4 - 4 : pattern.QuarterWidth * 2 - pattern.QuarterWidth / 4;
        for (int y = pattern.SampleTop; y < pattern.SampleTop + pattern.SampleHeight; y++)
        for (int x = start; x < end; x++)
        {
            if (!fine && x >= pattern.QuarterWidth * 3 / 4 && x < pattern.QuarterWidth * 5 / 4) continue;
            var color = image.GetPixel(pattern.X + x - capture.Left, y - capture.Top);
            double value = (color.R + color.G + color.B) / 3d;
            bool isDark = fine ? x % 2 == 0 : x < pattern.QuarterWidth;
            if (isDark) { dark += value; darkCount++; }
            else { light += value; lightCount++; }
        }
        return darkCount == 0 || lightCount == 0 ? 0 : Math.Abs(light / lightCount - dark / darkCount);
    }

    private static double CornerDifference(System.Drawing.Bitmap first, System.Drawing.Bitmap second,
        System.Drawing.Rectangle bounds, System.Drawing.Rectangle capture, int inset, int size)
    {
        double maximum = 0;
        foreach (int x in new[] { bounds.Left + inset, bounds.Right - inset - size })
        foreach (int y in new[] { bounds.Top + inset, bounds.Bottom - inset - size })
        {
            long difference = 0;
            for (int row = 0; row < size; row++)
            for (int column = 0; column < size; column++)
            {
                var a = first.GetPixel(x + column - capture.Left, y + row - capture.Top);
                var b = second.GetPixel(x + column - capture.Left, y + row - capture.Top);
                difference += Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
            }
            maximum = Math.Max(maximum, difference / (size * size * 3d));
        }
        return maximum;
    }

    private static Grid Scene(bool alternate)
    {
        var scene = new Grid
        {
            ClipToBounds = true,
            Background = new LinearGradientBrush(alternate ? Color.FromRgb(0xCB, 0x62, 0x31) : Color.FromRgb(0x17, 0xAE, 0xD5),
                alternate ? Color.FromRgb(0x21, 0x52, 0x91) : Color.FromRgb(0x1A, 0x54, 0x81), 75),
        };
        var stripes = new UniformGrid { Columns = 9, Opacity = 0.52 };
        for (int i = 0; i < 9; i++)
            stripes.Children.Add(new Border { Background = i % 2 == 0 ? Brushes.Transparent : alternate ? Brushes.DarkViolet : Brushes.PaleGoldenrod });
        scene.Children.Add(stripes);
        scene.Children.Add(new Ellipse
        {
            Width = 530, Height = 530, Margin = new Thickness(-120, -120, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Fill = new SolidColorBrush(alternate ? Color.FromRgb(0xF4, 0xBD, 0x58) : Color.FromRgb(0x93, 0xE7, 0xF2)),
        });
        scene.Children.Add(new Ellipse
        {
            Width = 430, Height = 430, Margin = new Thickness(0, 0, -80, -90),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Fill = new SolidColorBrush(alternate ? Color.FromRgb(0x57, 0xCC, 0xB0) : Color.FromRgb(0xDF, 0xA0, 0x67)),
        });
        scene.Children.Add(new TextBlock
        {
            Text = "CAPSWRITER  ·  合成背景 / 原生材质验证", FontSize = 12, Foreground = Brushes.White,
            Margin = new Thickness(14, 0, 14, 8), VerticalAlignment = VerticalAlignment.Bottom,
        });
        return scene;
    }

    private static FluentWindow MaterialSample(Window owner)
    {
        var content = new Grid();
        content.Children.Add(new GlassBackdrop());
        var stack = new StackPanel { Margin = new Thickness(30), VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = "玻璃材质", FontSize = 26, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "GlassTextBrush");
        stack.Children.Add(title);
        var description = new TextBlock { Text = "背景透射 · 柔和模糊 · 细边高光", FontSize = 13, Margin = new Thickness(0, 10, 0, 0) };
        description.SetResourceReference(TextBlock.ForegroundProperty, "GlassSecondaryTextBrush");
        stack.Children.Add(description);
        content.Children.Add(stack);
        var window = new FluentWindow
        {
            Owner = owner, Width = 340, Height = 244, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ExtendsContentIntoTitleBar = true, WindowCornerPreference = WindowCornerPreference.Round,
            ShowActivated = false, ShowInTaskbar = false, Topmost = true,
            WindowStartupLocation = WindowStartupLocation.Manual, Content = content,
        };
        window.SetResourceReference(FrameworkElement.StyleProperty, "GlassWindowStyle");
        ThemeService.Attach(window);
        return window;
    }

    private static async Task Settle()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(350);
        DwmFlush();
    }

    private static async Task ActivateSample(Window window)
    {
        window.Activate();
        SetForegroundWindow(new WindowInteropHelper(window).Handle);
        await Settle();
        if (Win32.GetForegroundWindow() != new WindowInteropHelper(window).Handle)
            throw new InvalidOperationException("Windows did not activate the diagnostic sample; active acrylic cannot be verified.");
    }

    private static async Task RestoreForeground(nint foreground)
    {
        if (foreground == 0 || Win32.GetForegroundWindow() == foreground) return;
        SetForegroundWindow(foreground);
        await Task.Delay(100);
    }

    private static void RecordTransmission(List<string> report, List<string> failures, string sample,
        System.Drawing.Bitmap first, System.Drawing.Bitmap second, System.Drawing.Rectangle interior, nint handle, string backend)
    {
        nint foreground = Win32.GetForegroundWindow();
        bool active = foreground == handle;
        double difference = MeanDifference(first, second, interior);
        double control = MeanDifference(first, second, new System.Drawing.Rectangle(0, 0, first.Width, 16));
        int backdrop = Win32.SystemBackdrop(handle);
        bool consistent = WindowBackendConsistent(backend, backdrop);
        bool verified = active && consistent && difference >= 1 && control >= 10;
        report.Add($"{sample}: material={backend}; backdrop={backdrop}; backend-consistent={consistent}; active={active}; sample-window=0x{handle:X}; foreground=0x{foreground:X}; reduced-transparency={ThemeService.ReducedTransparency}; " +
            $"interior={interior}; interior-background-change={difference:F3}/255; control-background-change={control:F3}/255; " +
            $"transmission-verified={verified}");
        if (!ThemeService.ReducedTransparency && !verified) failures.Add(sample);
    }

    private static bool WindowBackendConsistent(string backend, int backdrop) => backend switch
    {
        "compat-light-blur" => backdrop is 0 or 1,
        "system-acrylic" => backdrop == 3,
        "opaque" => backdrop is -1 or 0 or 1,
        _ => false,
    };

    private static System.Drawing.Bitmap Capture(System.Drawing.Rectangle bounds, nint backing, HashSet<nint> allowed)
    {
        EnsureCovered(bounds, backing, allowed);
        var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                var destination = graphics.GetHdc();
                var desktop = GetDC(0);
                try
                {
                    if (!BitBlt(destination, 0, 0, bounds.Width, bounds.Height, desktop, bounds.Left, bounds.Top, 0x00CC0020 | 0x40000000))
                        throw new InvalidOperationException("The native material capture failed.");
                }
                finally
                {
                    ReleaseDC(0, desktop);
                    graphics.ReleaseHdc(destination);
                }
            }
            EnsureCovered(bounds, backing, allowed);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static void EnsureCovered(System.Drawing.Rectangle bounds, nint backing, HashSet<nint> allowed)
    {
        bool found = false;
        bool foreignWindow = false;
        // Reject unknown windows above the opaque scene before saving pixels.
        var visited = new HashSet<nint>();
        for (nint window = GetTopWindow(0); window != 0 && visited.Add(window); window = GetWindow(window, 2))
        {
            if (window == backing)
            {
                found = true;
                break;
            }
            if (allowed.Contains(window) || !IsWindowVisible(window)) continue;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            if (GetWindowRect(window, out var rect) && bounds.IntersectsWith(System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom)))
            {
                foreignWindow = true;
                break;
            }
        }
        if (!found || foreignWindow)
            throw new InvalidOperationException("An external window overlaps the diagnostic scene; capture was refused.");
        if (!IsWindowVisible(backing) || !GetWindowRect(backing, out var background) ||
            !System.Drawing.Rectangle.FromLTRB(background.Left, background.Top, background.Right, background.Bottom).Contains(bounds))
            throw new InvalidOperationException("The opaque synthetic scene does not cover the capture rectangle.");
    }

    private static double MeanDifference(System.Drawing.Bitmap first, System.Drawing.Bitmap second, System.Drawing.Rectangle bounds)
    {
        long difference = 0;
        int samples = 0;
        for (int y = bounds.Top; y < bounds.Bottom; y += 4)
        for (int x = bounds.Left; x < bounds.Right; x += 4)
        {
            var a = first.GetPixel(x, y);
            var b = second.GetPixel(x, y);
            difference += Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
            samples += 3;
        }
        return samples == 0 ? 0 : difference / (double)samples;
    }

    [DllImport("user32.dll")] private static extern nint GetTopWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Win32.RECT rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(nint window, out uint colorKey, out byte alpha, out uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(nint window, nint region);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int GetRgnBox(nint region, out Win32.RECT rectangle);
    [DllImport("gdi32.dll")] private static extern bool PtInRegion(nint region, int x, int y);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source, int sourceX, int sourceY, int operation);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
