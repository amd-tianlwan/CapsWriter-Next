using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CapsWriter.App.Indicator;
using CapsWriter.App.Interop;
using CapsWriter.Core.Config;
using CapsWriter.Core.Output;

namespace CapsWriter.App.Services;

/// <summary>Native hit tests against a separate process, without moving the cursor or sending desktop input.</summary>
internal static partial class IndicatorInteractionDiagnostics
{
    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(Win32.POINT point);
    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    internal static void StartUnderlay(string[] args, int index)
    {
        if (args.Length < index + 6) throw new ArgumentException("Underlay bounds are required.");
        string report = args[index + 1];
        int Number(int offset) => int.Parse(args[index + offset], CultureInfo.InvariantCulture);
        int x = Number(2), y = Number(3), width = Number(4), height = Number(5);
        var window = new Window
        {
            Title = "CapsWriter 交互测试（临时窗口）", WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, ShowActivated = false, ShowInTaskbar = false,
            Topmost = true, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -30000, Top = 0, Width = 460, Height = 180,
            Background = new SolidColorBrush(Color.FromRgb(232, 234, 238)),
            Content = new TextBlock
            {
                Text = "胶囊交互测试 · 下方应用\n点击、选字和滚动应由下方应用接收", Margin = new Thickness(22),
                Foreground = Brushes.Black, TextWrapping = TextWrapping.Wrap,
            },
        };
        new WindowInteropHelper(window).EnsureHandle();
        Win32.MakeOverlay(window, clickThrough: false);
        Win32.SetBounds(window, x, y, width, height);
        window.Show();
        Win32.SetBounds(window, x, y, width, height);
        File.WriteAllText(report, new WindowInteropHelper(window).Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
        var lifetime = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            if (!File.Exists(report + ".stop") && lifetime.Elapsed < TimeSpan.FromSeconds(90)) return;
            timer.Stop();
            window.Close();
            Application.Current.Shutdown();
        };
        timer.Start();
    }

    internal static async Task RunAsync(string folder)
    {
        var checks = new List<string>();
        bool checkedAnimations = false;
        string timing = "";
        double slowestActions = 0;
        ThemeService.Apply(AppTheme.Light);
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        foreach (var position in new[] { IndicatorPosition.BottomCenter, IndicatorPosition.TopCenter })
        {
            var area = screen.WorkingArea;
            var dpiProbe = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 1, Height = 1 };
            new WindowInteropHelper(dpiProbe).EnsureHandle();
            Win32.MoveTo(dpiProbe, area.Left, area.Top);
            double dpi = GetDpiForWindow(new WindowInteropHelper(dpiProbe).Handle) / 96d;
            dpiProbe.Close();
            if (dpi <= 0) dpi = 1;
            int width = (int)Math.Round(410 * dpi), height = (int)Math.Round(144 * dpi);
            var origin = IndicatorLayout.Place(new(area.Left, area.Top, area.Width, area.Height), width, height, position);
            string name = $"monitor-{checks.Count}-{position}";
            string ready = Path.Combine(folder, name + ".underlay");
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in new[] { "--interaction-underlay", ready,
                (origin.X - 16).ToString(CultureInfo.InvariantCulture), (origin.Y - 16).ToString(CultureInfo.InvariantCulture),
                (width + 32).ToString(CultureInfo.InvariantCulture), (height + 32).ToString(CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(argument);
            using var underlay = Process.Start(start)!;
            var window = new IndicatorWindow
            {
                DiagnosticAnimations = false, DiagnosticMonitor = screen, Position = position,
                DiagnosticPointer = new IndicatorPoint(area.Left - 1000, area.Top - 1000),
                // The checks inspect each result at the pace of this machine; only the last one times the dismissal.
                DiagnosticDismissal = false,
            };
            try
            {
                nint underlayHandle = 0;
                // The file exists while the underlay still holds it open for writing.
                await Until(() =>
                {
                    try
                    {
                        if (!long.TryParse(File.ReadAllText(ready), NumberStyles.Integer, CultureInfo.InvariantCulture, out long handle))
                            return false;
                        underlayHandle = (nint)handle;
                        return underlayHandle != 0;
                    }
                    catch (IOException) { return false; }
                }, "The independent underlay did not start.");
                IndicatorPoint Outside() => new(area.Left - 1000, area.Top - 1000);
                void AssertNoOverlayFocus()
                {
                    nint foreground = Win32.GetForegroundWindow();
                    Require(foreground == 0 || foreground != underlayHandle && foreground != window.ActionsHandle
                        && foreground != new WindowInteropHelper(window).Handle, "A diagnostic overlay took focus.");
                }
                void Pointer(IndicatorPoint point)
                {
                    window.DiagnosticPointer = point;
                    window.RefreshPointerAvoidance();
                    AssertNoOverlayFocus();
                }
                IndicatorPoint Body()
                {
                    var frame = window.InspectFrame();
                    return new(frame.X + frame.Width / 2, frame.Y + frame.Height * 2 / 3);
                }
                void NativeHit(IndicatorPoint point, nint expected, string label)
                {
                    nint hit = WindowFromPoint(new Win32.POINT { X = point.X, Y = point.Y });
                    if (GetAncestor(hit, 2) != expected)
                        throw new InvalidOperationException($"{label} hit {hit}, expected root {expected}, at {point}.");
                }
                void VerifyActionGeometry()
                {
                    var actions = window.ActionsVisual as CapsuleActionsView;
                    Require(actions is not null, "The detached action controls are missing.");
                    Rect Actual(Rect local) => local.IsEmpty ? Rect.Empty
                        : new Rect(actions!.PointToScreen(local.TopLeft), actions.PointToScreen(local.BottomRight));
                    Require(SameBounds(window.CopyScreenBounds, Actual(actions!.CopyBounds(actions)))
                        && SameBounds(window.DismissScreenBounds, Actual(actions.DismissBounds(actions))),
                        "The detached buttons do not match the capsule's physical layout.");
                }
                // The detached controls are set up for a result only after its layout is valid, which takes a
                // frame or a pointer poll; neither is certain to have happened after a fixed delay.
                async Task ActionsShown()
                {
                    var waited = Stopwatch.StartNew();
                    await Idle();
                    try
                    {
                        await Until(() => !window.CopyScreenBounds.IsEmpty && !window.DismissScreenBounds.IsEmpty,
                            "The action controls of a completed result did not appear.");
                    }
                    catch (InvalidOperationException ex)
                    {
                        throw new InvalidOperationException($"{ex.Message} {window.DescribeActionsForDiagnostics()}", ex);
                    }
                    slowestActions = Math.Max(slowestActions, waited.Elapsed.TotalMilliseconds);
                }

                window.ShowRecording("");
                await Idle();
                Pointer(Body());
                Require(!window.IsPointerAvoiding && !window.PointerPolling && window.BodyOpacity > 0.99,
                    "Recording must remain visible without pointer polling.");
                window.ShowBusy("识别中");
                await Idle();
                Pointer(Body());
                Require(!window.IsPointerAvoiding && !window.PointerPolling && window.BodyOpacity > 0.99,
                    "Processing must remain visible without pointer polling.");
                window.ShowMessage("用于交互检查的错误提示", true);
                await Idle();
                Pointer(Body());
                Require(!window.IsPointerAvoiding && !window.PointerPolling && window.BodyOpacity > 0.99,
                    "Error messages must remain visible.");

                Pointer(Outside());
                window.ShowResult("检查 vLLM 推理性能和 GPU kernel 的优化结果。", "", true);
                await ActionsShown();
                Require(window.PointerPolling, "A completed result must poll the pointer.");
                AssertNoOverlayFocus();
                NativeHit(Body(), underlayHandle, "The first body click");
                NativeHit(Center(window.CopyScreenBounds), window.ActionsHandle, "Copy");
                NativeHit(Center(window.DismissScreenBounds), window.ActionsHandle, "Dismiss");
                var copy = window.CopyScreenBounds;
                var dismiss = window.DismissScreenBounds;
                VerifyActionGeometry();
                NativeHit(new((int)Math.Floor((copy.Right + dismiss.Left) / 2), (int)Math.Floor(copy.Top + copy.Height / 2)),
                    underlayHandle, "The gap between buttons");
                Pointer(Center(copy));
                Require(!window.IsPointerAvoiding, "Entering a button directly must not hide the body.");
                Save(window, Path.Combine(folder, name + "-normal.png"));
                Pointer(Body());
                Require(window.IsPointerAvoiding && window.BodyOpacity < 0.01 && window.ActionsOpacity > 0.99,
                    "Only the body should disappear on hover.");
                Require(ThemeService.IndicatorVisualOpacity(window) < 0.01,
                    "The native glass must disappear with the body.");
                Require(SameBounds(copy, window.CopyScreenBounds) && SameBounds(dismiss, window.DismissScreenBounds),
                    "Avoidance moved the action buttons.");
                VerifyActionGeometry();
                NativeHit(Body(), underlayHandle, "A hidden body");
                NativeHit(Center(copy), window.ActionsHandle, "Copy while avoiding");
                Save(window, Path.Combine(folder, name + "-avoiding.png"));
                Pointer(Center(dismiss));
                Require(window.IsPointerAvoiding, "Moving from the body to a button must keep the body hidden.");
                Pointer(Outside());
                Require(!window.IsPointerAvoiding && window.BodyOpacity > 0.99, "Leaving must restore the body.");
                Require(SameBounds(copy, window.CopyScreenBounds) && SameBounds(dismiss, window.DismissScreenBounds),
                    "Restoring the body moved the action buttons.");

                foreach (Action show in new Action[]
                {
                    () => window.ShowPasted("结果已粘贴", ""), () => window.ShowCopied("结果已复制"),
                })
                {
                    show();
                    await Idle();
                    // The body's bounds follow the new result's layout, which may settle after the delay.
                    await Until(() => { Pointer(Body()); return window.IsPointerAvoiding; },
                        "Pasted and copied results must support avoidance.");
                    Pointer(Outside());
                }
                Pointer(Body());
                window.ShowRecording("");
                await Idle();
                Require(!window.IsPointerAvoiding && !window.PointerPolling && window.BodyOpacity > 0.99
                    && !IsWindowVisible(window.ActionsHandle), "A new recording must clear avoidance and hide the actions.");

                int copies = 0;
                window.CopyRequested += () => { copies++; window.ConfirmCopied(); };
                Pointer(Outside());
                window.ShowResult("可复制的完整结果", "", true);
                await ActionsShown();
                AssertNoOverlayFocus();
                window.InvokeCopyActionForDiagnostics();
                Require(copies == 1 && !window.IsVisible && !IsWindowVisible(window.ActionsHandle),
                    "Copy must use the current result and hide every overlay immediately " +
                    $"(copies={copies}, window={window.IsVisible}, actions={IsWindowVisible(window.ActionsHandle)}).");
                window.ShowResult("可关闭的结果", "", true);
                await ActionsShown();
                AssertNoOverlayFocus();
                window.InvokeDismissActionForDiagnostics();
                Require(!window.IsVisible && !window.PointerPolling && !IsWindowVisible(window.ActionsHandle),
                    "Dismiss must hide every overlay and stop polling.");

                if (!checkedAnimations)
                {
                    checkedAnimations = true;
                    window.DiagnosticAnimations = true;
                    Pointer(Outside());
                    window.ShowResult("动画与退出时限检查", "", true);
                    await Idle(300);
                    Pointer(Body());
                    await Idle(190);
                    Require(window.BodyOpacity < 0.02 && window.ActionsOpacity > 0.97,
                        "Avoidance animation must not fade the action window.");
                    Pointer(Outside());
                    await Idle(230);
                    Require(window.BodyOpacity > 0.98, "The restore animation did not finish.");
                    Pointer(Body());
                    window.ShowBusy("处理新的语音");
                    await Idle(300);
                    Require(window.BodyOpacity > 0.98 && !window.IsPointerAvoiding && !window.PointerPolling,
                        "An old hover animation modified a newer busy state.");
                    Pointer(Outside());
                    window.DiagnosticDismissal = true;
                    var deadline = Stopwatch.StartNew();
                    window.ShowResult("三秒后自动关闭", "", true);
                    // Timed when the window hides: the waits below can return long after it happened.
                    TimeSpan? hidden = null;
                    window.IsVisibleChanged += (_, _) => { if (!window.IsVisible) hidden ??= deadline.Elapsed; };
                    while (deadline.Elapsed < TimeSpan.FromMilliseconds(2700))
                    {
                        Require(window.IsVisible, "The result disappeared before the three-second deadline.");
                        Pointer((int)deadline.Elapsed.TotalMilliseconds % 400 < 200 ? Body() : Outside());
                        await Idle(50);
                    }
                    await Until(() => hidden is not null, "Hover extended the three-second dismissal deadline.", 5000);
                    Require(hidden >= TimeSpan.FromMilliseconds(2950) && hidden <= TimeSpan.FromMilliseconds(3200)
                        && !IsWindowVisible(window.ActionsHandle),
                        $"The result or its buttons missed the three-second dismissal deadline ({hidden?.TotalMilliseconds:F0} ms).");
                    timing = $"dismissed-after-ms={hidden?.TotalMilliseconds:F0}";
                }
                AssertNoOverlayFocus();
                checks.Add($"{screen.DeviceName}; position={position}; dpi={dpi.ToString(CultureInfo.InvariantCulture)}; " +
                    "cross-process=True; first-click=True; buttons=True; gap-through=True; completed-only=True; copy=True; dismiss=True; noactivate=True");
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"{name} on {screen.DeviceName}: {ex.Message}", ex);
            }
            finally
            {
                window.Close();
                File.WriteAllText(ready + ".stop", "stop");
                if (!underlay.HasExited && !underlay.WaitForExit(3000)) underlay.Kill();
            }
        }
        checks.Add("animations=True; dismissal-deadline=True; desktop-input=False");
        // Not asserted: how slow this run's dispatcher was, for telling a slow machine from a regression.
        checks.Add(string.Create(CultureInfo.InvariantCulture, $"timing: {timing}; slowest-actions-ms={slowestActions:F0}; slowest-idle-ms={_slowestIdle:F0}"));
        File.WriteAllLines(Path.Combine(folder, "interaction-check.txt"), checks);
    }

    private static IndicatorPoint Center(Rect bounds) => new((int)Math.Floor(bounds.Left + bounds.Width / 2),
        (int)Math.Floor(bounds.Top + bounds.Height / 2));

    private static bool SameBounds(Rect expected, Rect actual) => !actual.IsEmpty
        && Math.Abs(expected.X - actual.X) <= 1 && Math.Abs(expected.Y - actual.Y) <= 1
        && Math.Abs(expected.Width - actual.Width) <= 1 && Math.Abs(expected.Height - actual.Height) <= 1;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Until(Func<bool> condition, string message, int timeout = 10000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds >= timeout) throw new InvalidOperationException(message);
            await Idle(25);
        }
    }

    private static double _slowestIdle;

    /// <summary>
    /// Waits until the dispatcher has nothing left to do. With a still capsule on screen this can take a second
    /// or more (see <see cref="IndicatorWindow.TimerPriority"/>), so nothing here may assume how long it took.
    /// </summary>
    private static async Task Idle(int milliseconds = 60)
    {
        var waited = Stopwatch.StartNew();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(milliseconds);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        _slowestIdle = Math.Max(_slowestIdle, waited.Elapsed.TotalMilliseconds - milliseconds);
    }

    private static void Save(IndicatorWindow window, string path)
    {
        var dpi = VisualTreeHelper.GetDpi(window);
        var bounds = Win32.PixelBounds(window);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(232, 234, 238)), null,
                new Rect(0, 0, window.ActualWidth, window.ActualHeight));
            context.DrawRectangle(new VisualBrush(window), null, new Rect(0, 0, window.ActualWidth, window.ActualHeight));
            if (window.ActionsVisual is { } actions && actions.IsVisible)
            {
                var origin = actions.PointToScreen(new Point());
                context.DrawRectangle(new VisualBrush(actions), null, new Rect((origin.X - bounds.Left) / dpi.DpiScaleX,
                    (origin.Y - bounds.Top) / dpi.DpiScaleY, actions.ActualWidth, actions.ActualHeight));
            }
        }
        var bitmap = new RenderTargetBitmap(Math.Max(1, bounds.Width), Math.Max(1, bounds.Height),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        png.Save(output);
    }
}
