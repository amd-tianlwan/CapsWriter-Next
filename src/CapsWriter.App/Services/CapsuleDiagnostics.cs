using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CapsWriter.App.Indicator;
using CapsWriter.Core.Config;
using CapsWriter.Core.Output;

namespace CapsWriter.App.Services;

/// <summary>Isolated layout and contrast samples; these never create a visible window.</summary>
internal static class CapsuleDiagnostics
{
    public static void Render(string folder)
    {
        Directory.CreateDirectory(folder);
        var report = new List<string>();
        var tooltipReport = new List<string>();
        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            ThemeService.Apply(theme);
            CheckTooltipStates(theme, tooltipReport);
            foreach (double scale in new[] { 1d, 1.25, 1.5, 2 })
            foreach (bool bottom in new[] { false, true })
            {
                var capsule = new CapsuleView { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                capsule.ShowResult("明天下午三点开会，检查 vLLM 推理性能和 GPU kernel 的优化结果。", "", true);
                capsule.StopAnimations();
                var parent = new Canvas { Width = 410, Height = 144 };
                parent.Children.Add(capsule);
                // Reproduce physical-pixel rounding at each DPI without changing the desktop's DPI settings.
                for (int step = 0; step <= 30; step++)
                {
                    double t = step / 30d;
                    double width = Math.Round((232 + 178 * t) * scale) / scale - 36;
                    double height = Math.Round((80 + 64 * t) * scale) / scale - 36;
                    capsule.SetViewport(width, height, bottom);
                    Canvas.SetLeft(capsule, 18 + (374 - width) / 2);
                    Canvas.SetTop(capsule, 18 + (bottom ? 108 - height : 0));
                    parent.Measure(new Size(410, 144));
                    parent.Arrange(new Rect(0, 0, 410, 144));
                    parent.UpdateLayout();
                    RequireNoTooltips(capsule);
                    if (Math.Abs(capsule.ContentLayoutWidth - 340) > 0.5 || Math.Abs(capsule.ContentLayoutHeight - 80) > 0.5)
                        throw new InvalidOperationException("The result header or copy button reflowed during expansion.");
                    var origin = capsule.ContentOrigin(parent);
                    if (Math.Abs(origin.X - 19) * scale > 1 || Math.Abs(origin.Y - 19) * scale > 1)
                        throw new InvalidOperationException("The fixed result content moved during expansion.");
                }
                foreach (var sample in new[] { CapsuleSample.Recording, CapsuleSample.Done, CapsuleSample.Copied })
                foreach (string background in new[] { "black", "white", "pattern" })
                {
                    capsule.ShowSample(sample);
                    capsule.SetViewport(capsule.NaturalWidth(), capsule.NaturalHeight(), bottom);
                    Canvas.SetLeft(capsule, (410 - capsule.NaturalWidth()) / 2);
                    Canvas.SetTop(capsule, 18);
                    parent.Background = Background(background);
                    parent.Measure(new Size(410, 144));
                    parent.Arrange(new Rect(0, 0, 410, 144));
                    parent.UpdateLayout();
                    RequireNoTooltips(capsule);
                    var bitmap = new RenderTargetBitmap((int)(410 * scale), (int)(144 * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                    bitmap.Render(parent);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    string name = FormattableString.Invariant($"{theme}-{scale}-{(bottom ? "bottom" : "top")}-{sample}-{background}.png");
                    using var file = File.Create(Path.Combine(folder, name));
                    png.Save(file);
                }
                report.Add(FormattableString.Invariant($"{theme}; scale={scale}; bottom={bottom}; fixed-layout=True; frames=31; mode=offscreen-rounded-geometry"));
            }
        }
        File.WriteAllLines(Path.Combine(folder, "capsule-layout.txt"), report);
        File.WriteAllLines(Path.Combine(folder, "capsule-tooltips.txt"), tooltipReport);
    }

    private static void CheckTooltipStates(AppTheme theme, List<string> report)
    {
        var capsule = new CapsuleView();
        const string result = "明天下午三点开会，检查 vLLM 推理性能。";
        foreach (var (name, show) in new (string, Action)[]
        {
            ("recording", () => capsule.ShowRecording("修改选中的文字", edit: true)),
            ("note", () => capsule.SetNote("没读到选区，按听写输出", warn: true)),
            ("busy", () => capsule.ShowBusy("润色中")),
            ("result", () => capsule.ShowResult(result, "已重试", canCopy: true)),
            ("pasted", () => capsule.ShowPasted(result, "请检查输入位置")),
            ("copied", () => capsule.ShowCopied(result, "窗口切换了")),
            ("message", () => capsule.ShowMessage("已复制上一次结果", error: false)),
            ("error", () => capsule.ShowMessage("润色服务连不上，已保留识别原文", error: true)),
        })
        {
            show();
            capsule.StopAnimations();
            capsule.Measure(new Size(410, 144));
            capsule.Arrange(new Rect(0, 0, capsule.NaturalWidth(), capsule.NaturalHeight()));
            capsule.UpdateLayout();
            int elements = RequireNoTooltips(capsule);
            report.Add($"{theme}; state={name}; elements={elements}; tooltips=0; visible-window=False");
        }
        var actions = new CapsuleActionsView { CopyVisible = true, DismissVisible = true };
        actions.UseDetachedSurface();
        actions.Measure(new Size(180, 80));
        actions.Arrange(new Rect(new Point(0, 0), actions.DesiredSize));
        actions.UpdateLayout();
        report.Add($"{theme}; state=actions; elements={RequireNoTooltips(actions)}; tooltips=0; visible-window=False");
    }

    private static int RequireNoTooltips(DependencyObject element)
    {
        if (element is FrameworkElement { ToolTip: not null } control)
            throw new InvalidOperationException($"The capsule {control.GetType().Name} {control.Name} still has a tooltip.");
        int count = element is FrameworkElement ? 1 : 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            count += RequireNoTooltips(VisualTreeHelper.GetChild(element, i));
        return count;
    }

    private static Brush Background(string name)
    {
        if (name == "black") return Brushes.Black;
        if (name == "white") return Brushes.White;
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, 12, 12))));
        drawing.Children.Add(new GeometryDrawing(Brushes.Black, null, new RectangleGeometry(new Rect(0, 0, 6, 12))));
        return new DrawingBrush(drawing) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 12, 12) };
    }
}
