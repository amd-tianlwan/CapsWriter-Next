using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CapsWriter.App.Controls;
using CapsWriter.App.Indicator;
using CapsWriter.App.Settings;
using CapsWriter.App.Toast;
using CapsWriter.App.Wizard;
using CapsWriter.Core.Config;
using CapsWriter.Core.Logging;

namespace CapsWriter.App.Services;

/// <summary>
/// Diagnostics for the interface without hotkeys, microphone or speech model (the host is never started):
/// <c>--render-ui &lt;folder&gt;</c> saves every page in light and dark as PNG; <c>--settings-only</c> opens just the
/// settings window for UI automation. Both should run with CAPSWRITER_HOME pointing at a scratch folder.
/// <c>--capsule-check &lt;folder&gt;</c> checks fixed result layouts at four render scales and saves contrast samples without visible windows.
/// WPF binding errors are written to binding-errors.txt next to the screenshots, or to the log.
/// </summary>
internal static class UiRenderer
{
    private static double Scale = 1.5;

    public static BindingErrors TrackBindingErrors()
    {
        var listener = new BindingErrors();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        return listener;
    }

    /// <summary>Checks and renders the real tray menu template without opening a popup or taking focus.</summary>
    public static async Task TrayMenuCheckAsync(string folder)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CAPSWRITER_HOME")))
            throw new InvalidOperationException("Tray menu diagnostics require an isolated CAPSWRITER_HOME.");
        Directory.CreateDirectory(folder);
        var errors = TrackBindingErrors();
        var report = new List<string>();
        var previousTheme = ThemeService.Setting;
        double previousScale = Scale;
        using var host = new AppHost(ConfigStore.Load(AppPaths.ConfigFile, _ => { }));
        using var tray = new Tray.TrayIcon(host, showIcon: false);
        try
        {
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            foreach (string appearance in new[] { "normal", "opaque", "high-contrast" })
            {
                ThemeService.ApplyPreview(theme, highContrast: appearance == "high-contrast", transparencyEnabled: appearance == "normal");
                var menu = tray.BuildMenu();
                menu.ApplyTemplate();
                menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                menu.Arrange(new Rect(new Point(0, 0), menu.DesiredSize));
                menu.UpdateLayout();
                await Idle(20);
                var background = menu.Background as SolidColorBrush;
                var surface = Descendants<Border>(menu).FirstOrDefault(border =>
                    ReferenceEquals(border.Background, menu.Background) && border.CornerRadius.TopLeft == 22);
                var templateBackground = surface?.Background as SolidColorBrush;
                if (background?.Color.A != 255 || templateBackground?.Color.A != 255 || menu.Opacity != 1 || surface?.Opacity != 1)
                    throw new InvalidOperationException($"The {theme}/{appearance} tray menu is not opaque in its applied template.");
                int rows = menu.Items.OfType<MenuItem>().Count();
                if (rows != 8)
                    throw new InvalidOperationException($"The {theme}/{appearance} tray menu has {rows} rows instead of 8.");
                report.Add($"{theme}; appearance={appearance}; menu-alpha={background.Color.A}; template-alpha={templateBackground.Color.A}; opacity={menu.Opacity}; rows={rows}; visible-window=False");
                if (appearance == "normal")
                {
                    string name = theme.ToString().ToLowerInvariant();
                    Scale = 1.5;
                    Save(menu, Path.Combine(folder, $"tray-menu-{name}.png"));
                    foreach (double scale in new[] { 1.25, 2.0 })
                    {
                        Scale = scale;
                        Save(menu, Path.Combine(folder, $"tray-pattern-{name}-{(int)(scale * 100)}.png"), backdrop: MenuBackdrop());
                    }
                }
            }
            File.WriteAllLines(Path.Combine(folder, "tray-menu-check.txt"), report);
            File.WriteAllLines(Path.Combine(folder, "binding-errors.txt"), errors.Messages);
            if (errors.Messages.Count > 0)
                throw new InvalidOperationException("Tray menu diagnostics reported WPF binding errors.");
        }
        finally
        {
            Scale = previousScale;
            ThemeService.Apply(previousTheme);
            PresentationTraceSources.DataBindingSource.Listeners.Remove(errors);
        }
    }

    public static async Task RenderAsync(string folder, double scale = 1.5)
    {
        Scale = scale;
        if (File.Exists(Path.Combine(folder, "dpi.txt")))
            File.WriteAllText(Path.Combine(folder, "dpi.txt"), "");
        Directory.CreateDirectory(folder);
        File.Delete(Path.Combine(folder, "render-error.txt"));
        File.WriteAllText(Path.Combine(folder, "layout-checks.txt"), "");
        var errors = TrackBindingErrors();
        var store = ConfigStore.Load(AppPaths.ConfigFile, _ => { });
        var host = new AppHost(store);
        var pages = new[] { "voice", "dictionary", "history", "files", "general" };
        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            ThemeService.Apply(theme);
            var name = theme.ToString().ToLowerInvariant();
            foreach (var page in pages)
            {
                var window = Open(host, page, height: 740);
                await window.History.ReloadAsync();
                RecordDpi(window, folder, $"settings-{page}-{name}");
                await Idle();
                CheckSettingsLayout(window, folder, $"settings-{page}-{name}-default");
                Save(window.Content as FrameworkElement, Path.Combine(folder, $"settings-{page}-{name}.png"));

                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                await Idle();
                CheckSettingsLayout(window, folder, $"settings-{page}-{name}-minimum");
                Save(window.Content as FrameworkElement, Path.Combine(folder, $"settings-{page}-minimum-{name}.png"));

                var tall = Open(host, page, height: 1060);
                await tall.History.ReloadAsync();
                await Idle();
                var scroller = (tall.Tabs.SelectedContent as ScrollViewer)!;
                Save(scroller.Content as FrameworkElement, Path.Combine(folder, $"page-{page}-{name}.png"), full: true);
                tall.Close();
                window.Close();
            }

            var compact = Open(host, "voice", height: 540);
            compact.Width = compact.MinWidth;
            await Idle();
            Save(compact.Content as FrameworkElement, Path.Combine(folder, $"settings-minimum-{name}.png"));
            compact.Close();

            var dictionary = Open(host, "dictionary", height: 740);
            if (dictionary.Dictionary.TermChips.Count > 0)
            {
                _ = dictionary.Dictionary.EditAsync(dictionary.Dictionary.TermChips[0]);
                await Idle(400);
                Save(dictionary.Content as FrameworkElement, Path.Combine(folder, $"dialog-edit-term-{name}.png"));
            }
            dictionary.Close();
            CheckToolTip(Path.Combine(folder, $"tooltip-{name}.png"), $"{theme}");

            var chats = Open(host, "voice", height: 740);
            // The chats are listed once the history was read in the background.
            for (int wait = 0; wait < 20 && chats.Voice.ChatRows.Count == 0; wait++)
                await Idle(100);
            if (chats.Voice.ChatRows.Count > 0)
            {
                _ = chats.Voice.EditChatAsync(chats.Voice.ChatRows[0]);
                await Idle(400);
                Save(chats.Content as FrameworkElement, Path.Combine(folder, $"dialog-edit-chat-{name}.png"));
            }
            chats.Close();

            var message = Open(host, "dictionary", height: 740);
            message.ShowMessageForTest("已删除“GEAK”", false, "撤销");
            await Idle();
            Save(message.Content as FrameworkElement, Path.Combine(folder, $"message-undo-{name}.png"));
            message.Close();

            var wizard = new WizardWindow(store.Current, hotkeys: null, preview: true)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -30000,
                Top = 0,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            wizard.Show();
            for (int step = 0; step < wizard.StepCount; step++)
            {
                wizard.ShowStep(step);
                await Idle();
                await CheckWizardLayoutAsync(wizard, folder, $"wizard-{step + 1}-{name}-default");
                Save(wizard.Content as FrameworkElement, Path.Combine(folder, $"wizard-{step + 1}-{name}.png"));
            }
            foreach (string scenario in new[] { "download", "download-error", "model-error", "recording", "dictation-result", "editing", "edit-result", "answer" })
            {
                wizard.PreviewScenario(scenario);
                await Idle();
                Save(wizard.Content as FrameworkElement, Path.Combine(folder, $"wizard-{scenario}-{name}.png"));
            }
            wizard.Width = wizard.MinWidth;
            wizard.Height = wizard.MinHeight;
            foreach (int step in new[] { 3, 4, 5 })
            {
                wizard.ShowStep(step);
                await Idle();
                await CheckWizardLayoutAsync(wizard, folder, $"wizard-{step + 1}-{name}-minimum");
                Save(wizard.Content as FrameworkElement, Path.Combine(folder, $"wizard-{step + 1}-minimum-{name}.png"));
            }
            wizard.PreviewScenario("editing");
            await Idle();
            Save(wizard.Content as FrameworkElement, Path.Combine(folder, $"wizard-minimum-{name}.png"));
            wizard.Close();

            foreach (var fallback in new[] { "opaque", "high-contrast" })
            {
                ThemeService.ApplyPreview(theme, highContrast: fallback == "high-contrast", transparencyEnabled: false);
                var accessible = Open(host, "voice", height: 740);
                await Idle();
                Save(accessible.Content as FrameworkElement, Path.Combine(folder, $"settings-{fallback}-{name}.png"));
                accessible.Close();
            }
            ThemeService.Apply(theme);

            var toast = new ToastWindow();
            toast.Configure("学到了 3 个新词：Python、PyTorch、Jupyter", error: false);
            Save(toast.Content as FrameworkElement, Path.Combine(folder, $"notification-{name}.png"), full: true, fixedWidth: toast.Width);
            var failed = new ToastWindow();
            failed.Configure("语音模型加载失败：找不到 qwen3_asr_llm.gguf\n请在设置里检查模型目录，详细信息见日志。", error: true);
            Save(failed.Content as FrameworkElement, Path.Combine(folder, $"notification-error-{name}.png"), full: true, fixedWidth: failed.Width);

            using (var tray = new Tray.TrayIcon(host, showIcon: false))
            {
                var area = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
                var menu = tray.OpenAt(area.Left + 40, area.Top + 40);
                await Idle(300);
                RecordDpi(menu, folder, $"tray-{name}");
                Save(PresentationSource.FromVisual(menu)?.RootVisual as FrameworkElement ?? menu, Path.Combine(folder, $"tray-menu-{name}.png"));
                double previousScale = Scale;
                try
                {
                    foreach (double menuScale in new[] { 1.25, 2.0 })
                    {
                        Scale = menuScale;
                        Save(PresentationSource.FromVisual(menu)?.RootVisual as FrameworkElement ?? menu,
                            Path.Combine(folder, $"tray-pattern-{name}-{(int)(menuScale * 100)}.png"), backdrop: MenuBackdrop());
                    }
                }
                finally { Scale = previousScale; }
                DpiDiagnostics.SaveNative(menu, Path.Combine(folder, $"tray-native-{name}.png"));
                menu.IsOpen = false;
            }
        }

        await CheckMonitorsAsync(host, folder);

        var capsules = new List<(string, Action<CapsuleView>)>
        {
            ("recording", c => c.ShowSample(CapsuleSample.Recording)),
            ("done", c => c.ShowSample(CapsuleSample.Done)),
            ("copied", c => c.ShowSample(CapsuleSample.Copied)),
            ("unconfirmed", c => c.ShowSample(CapsuleSample.Unconfirmed)),
            ("selection-unread", c => c.ShowRecording("没读到选区，按听写输出", edit: false)),
            ("busy", c => c.ShowBusy("润色中")),
            ("error", c => c.ShowMessage("润色服务连不上，已输出识别原文", true)),
            ("edit-recording", c => c.ShowRecording("修改选中的 42 字，说要怎么改", edit: true)),
            ("edit-done", c => c.ShowSample(CapsuleSample.Edit)),
            ("edit-copied", c => c.ShowCopied("Run the benchmark again on MI300X.", "终端里不能直接修改")),
            ("edit-nothing", c => c.ShowMessage("没有选中文字：先选中要修改的文字，再按语音快捷键说要怎么改", true)),
        };
        foreach (var (state, show) in capsules)
        {
            var capsule = new CapsuleView();
            var frame = new Border { Padding = new Thickness(24), Background = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xEE)), Child = capsule };
            show(capsule);
            capsule.StopAnimations();
            Save(frame, Path.Combine(folder, $"capsule-{state}.png"), full: true);
        }

        File.WriteAllLines(Path.Combine(folder, "binding-errors.txt"), errors.Messages);
        File.WriteAllText(Path.Combine(folder, "render-scale.txt"), $"Requested scale: {Scale}, native DPI is reported in dpi.txt");
        FileLog.Info("Render: screenshots written, disposing");
        host.Dispose();
        FileLog.Info("Render: disposed");
    }

    /// <summary>
    /// The tooltip of a learned term, in its applied template and without opening a popup: its fill hides what is
    /// behind it (rendered over a colour pattern) and a long note wraps inside the width limit.
    /// </summary>
    private static void CheckToolTip(string path, string name)
    {
        var tip = new System.Windows.Controls.ToolTip
        {
            Content = "Jupyter Notebook\n常见误识别：Jupiter Notebook、Jupyter Note book\n在浏览器中编写代码、做交互式实验、查看图表并记录结果的工具，支持在同一个文档里保留说明与输出。",
        };
        tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        tip.Arrange(new Rect(new Point(0, 0), tip.DesiredSize));
        tip.UpdateLayout();
        var surface = Descendants<Border>(tip).FirstOrDefault(border => border.Name == "Border");
        RequireLayout(surface is { Opacity: 1, Background: SolidColorBrush { Color.A: 255 } } && tip.Opacity == 1, $"tooltip-{name}", "the tooltip is not opaque in its applied template");
        RequireLayout(surface!.ActualWidth <= tip.MaxWidth + 0.5 && surface.ActualHeight > 60, $"tooltip-{name}", "a long tooltip does not wrap inside its width limit");
        Save(tip, path, full: true, backdrop: MenuBackdrop());
    }

    private static void CheckSettingsLayout(SettingsWindow window, string folder, string name)
    {
        var scroller = (ScrollViewer)window.Tabs.SelectedContent;
        int markers = 0;
        foreach (TabItem tab in window.Tabs.Items)
        {
            tab.ApplyTemplate();
            var marker = tab.Template.FindName("SelectionMarker", tab) as FrameworkElement;
            RequireLayout(marker is not null, name, "navigation has no current-page marker");
            bool shown = marker!.IsVisible && marker.ActualWidth >= 2 && marker.ActualHeight >= 16;
            RequireLayout(shown == tab.IsSelected, name, "navigation does not distinguish the current page");
            if (shown) markers++;
        }
        RequireLayout(markers == 1, name, "navigation must show exactly one current page");
        var (rows, editors) = CheckContentLayout(scroller, name);
        int hints = 0;
        if (window.SelectedPage is "voice" or "dictionary")
            RequireLayout(editors > 0, name, "the page has no visible input control");
        if (window.SelectedPage == "voice")
        {
            var scratch = Descendants<TextBox>(scroller).SingleOrDefault(box => box.Name == "ScratchText");
            RequireLayout(scratch is not null && scratch.IsVisible && !scratch.IsReadOnly
                && scratch.ActualWidth >= 160 && scratch.ActualHeight >= 80, name,
                "the voice page has no visible editable scratch input");
            scratch!.ApplyTemplate();
            var textViewport = scratch.Template.FindName("PART_ContentHost", scratch) as FrameworkElement;
            RequireLayout(textViewport is not null && textViewport.ActualWidth >= 140 && textViewport.ActualHeight >= 50, name,
                "the scratch input has no usable text viewport");
            var bounds = scratch.TransformToAncestor(scroller).TransformBounds(new Rect(scratch.RenderSize));
            RequireLayout(bounds.Top >= -1 && bounds.Bottom <= scroller.ViewportHeight + 1, name,
                "the scratch input is not fully visible when the voice page opens");
            if (CheckTextOrigin(scratch, name)) hints++;
        }
        File.AppendAllText(Path.Combine(folder, "layout-checks.txt"),
            $"{name}: Passed; rows={rows}; editors={editors}; hints={hints}; selected-markers={markers}\n");
    }

    /// <summary>The text starts just inside the padding, and an empty box's hint starts where the caret does.</summary>
    private static bool CheckTextOrigin(TextBox box, string name)
    {
        box.ApplyTemplate();
        box.UpdateLayout();
        var caret = box.GetRectFromCharacterIndex(0);
        RequireLayout(!caret.IsEmpty, name, $"{box.Name} has no caret position");
        double left = caret.Left - box.BorderThickness.Left - box.Padding.Left;
        double top = caret.Top - box.BorderThickness.Top - box.Padding.Top;
        // Fractional display scaling can round the border and padding down by one physical pixel.
        var dpi = VisualTreeHelper.GetDpi(box);
        RequireLayout(left >= -1 / dpi.DpiScaleX && left <= 3 && top >= -1 / dpi.DpiScaleY && top <= 3, name,
            $"the text of {box.Name} starts at {caret.Left:0.0},{caret.Top:0.0}, not just inside its padding");
        if (box.Text.Length > 0 || string.IsNullOrEmpty(TextHint.GetText(box)))
            return false;
        var hint = box.Template.FindName("Hint", box) as TextBlock;
        RequireLayout(hint is not null && hint.IsVisible, name, $"the empty {box.Name} shows no hint");
        var origin = hint!.TranslatePoint(new Point(0, 0), box);
        RequireLayout(Math.Abs(origin.X - caret.Left) <= 1 && Math.Abs(origin.Y - caret.Top) <= 1, name,
            $"the hint of {box.Name} starts at {origin.X:0.0},{origin.Y:0.0} but the caret at {caret.Left:0.0},{caret.Top:0.0}");
        return true;
    }

    private static async Task CheckWizardLayoutAsync(WizardWindow wizard, string folder, string name)
    {
        var scroller = Descendants<ScrollViewer>(wizard).First(view =>
            Descendants<SettingRow>(view).Any() && view.IsVisible);
        var (rows, editors) = CheckContentLayout(scroller, name);
        int practices = 0, hints = 0;
        foreach (var box in Descendants<TextBox>(scroller).Where(box => box.IsVisible && box.Name is "DictationText" or "CommandText"))
        {
            practices++;
            RequireLayout(!box.IsReadOnly && box.ActualWidth >= 160 && box.ActualHeight >= 90, name,
                "practice input has no usable editing area");
            box.ApplyTemplate();
            var content = box.Template.FindName("PART_ContentHost", box) as FrameworkElement;
            RequireLayout(content is not null && content.ActualWidth >= 140 && content.ActualHeight >= 60, name,
                "practice input has no visible text viewport");
            RequireLayout(box.BorderThickness.Left > 0 && box.BorderBrush is not null && box.Background is not null, name,
                "practice input has no visible outline or surface");
            box.BringIntoView();
            await Idle(1);
            var bounds = box.TransformToAncestor(scroller).TransformBounds(new Rect(box.RenderSize));
            RequireLayout(bounds.Top >= -1 && bounds.Bottom <= scroller.ViewportHeight + 1, name,
                "the practice input cannot be fully revealed by scrolling");
            if (CheckTextOrigin(box, name)) hints++;
        }
        scroller.ScrollToTop();
        await Idle(1);
        File.AppendAllText(Path.Combine(folder, "layout-checks.txt"),
            $"{name}: Passed; rows={rows}; editors={editors}; hints={hints}; practice-inputs={practices}\n");
    }

    private static (int Rows, int Editors) CheckContentLayout(ScrollViewer scroller, string name)
    {
        RequireLayout(scroller.ViewportWidth >= 300, name, "the settings content has no usable viewport");
        int rows = 0, editors = 0;
        foreach (var row in Descendants<SettingRow>(scroller).Where(row => row.IsVisible))
        {
            rows++;
            row.ApplyTemplate();
            var label = row.Template.FindName("Label", row) as FrameworkElement;
            var editor = row.Template.FindName("Editor", row) as FrameworkElement;
            RequireLayout(label is not null && label.ActualWidth >= 120 && label.ActualHeight >= 16, name,
                $"the label of {row.Name} is squeezed out by its control");
            RequireLayout(editor is not null && editor.ActualWidth >= 24 && editor.ActualHeight >= 20, name,
                $"the control of {row.Name} has no usable area");
            CheckHorizontalBounds(label!, scroller, name);
            CheckHorizontalBounds(editor!, scroller, name);
        }
        foreach (var control in Descendants<Control>(scroller).Where(control =>
            control.IsVisible && control is TextBox or PasswordBox or ComboBox))
        {
            editors++;
            RequireLayout(control.ActualWidth >= 100 && control.ActualHeight >= 28, name,
                $"input {control.Name} has no usable editing area");
            CheckHorizontalBounds(control, scroller, name);
        }
        return (rows, editors);
    }

    private static void CheckHorizontalBounds(FrameworkElement element, ScrollViewer scroller, string name)
    {
        var bounds = element.TransformToAncestor(scroller).TransformBounds(new Rect(element.RenderSize));
        RequireLayout(bounds.Left >= -1 && bounds.Right <= scroller.ViewportWidth + 1, name,
            $"{element.GetType().Name} {element.Name} extends outside the page ({bounds.Left:0.0}..{bounds.Right:0.0}, viewport {scroller.ViewportWidth:0.0})");
    }

    private static void RequireLayout(bool condition, string name, string problem)
    {
        if (!condition) throw new InvalidOperationException($"Layout check {name}: {problem}.");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T result) yield return result;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static async Task CheckMonitorsAsync(AppHost host, string folder)
    {
        // Fully transparent diagnostic windows exercise real HWND DPI transitions without taking focus.
        var window = new Window { Style = new Style(typeof(Window)), AllowsTransparency = true,
            Width = 320, Height = 240, Opacity = 0, ShowActivated = false,
            ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        window.Show();
        Interop.Win32.MakeOverlay(window, clickThrough: true);
        try
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            foreach (var screen in screens.Concat(screens.Reverse()))
            {
                Interop.Win32.MoveTo(window, screen.WorkingArea.Left + 40, screen.WorkingArea.Top + 40);
                await Idle(250);
                RecordDpi(window, folder, $"monitor-{screen.DeviceName}");
                using var tray = new Tray.TrayIcon(host, showIcon: false);
                var menu = tray.OpenAt(screen.WorkingArea.Left + 40, screen.WorkingArea.Top + 40, invisible: true);
                await Idle(200);
                RecordDpi(menu, folder, $"monitor-menu-{screen.DeviceName}");
                menu.IsOpen = false;
            }
        }
        finally { window.Close(); }
    }

    private static void RecordDpi(Visual visual, string folder, string name)
    {
        var sample = DpiDiagnostics.Measure(visual);
        File.AppendAllText(Path.Combine(folder, "dpi.txt"), $"{name}: {sample}; Matches={sample.Matches}\n");
        if (!sample.Matches)
            throw new InvalidOperationException($"DPI mismatch: {name}: {sample}");
    }

    private static SettingsWindow Open(AppHost host, string page, double height)
    {
        var window = new SettingsWindow(host, page)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -30000,
            Top = 0,
            Height = height,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        window.Show();
        return window;
    }

    private static async Task Idle(int ms = 150)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(ms);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Renders an element on the window background color (Mica is not captured by RenderTargetBitmap).</summary>
    private static void Save(FrameworkElement? element, string path, bool full = false, double fixedWidth = 0, Brush? backdrop = null)
    {
        if (element is null)
            return;
        Visual root = element;
        while (VisualTreeHelper.GetParent(root) is Visual parent)
            root = parent;
        if (root is FrameworkElement layoutRoot)
            layoutRoot.UpdateLayout();
        var allocated = element.RenderSize;
        if (!full && (allocated.Width <= 0 || allocated.Height <= 0) && Window.GetWindow(element) is { } owner)
            allocated = new Size(Math.Max(0, owner.ActualWidth), Math.Max(0, owner.ActualHeight));
        if (!full && (allocated.Width <= 0 || allocated.Height <= 0))
            throw new InvalidOperationException($"The {element.GetType().Name} has no layout for {Path.GetFileName(path)}.");
        var previous = VisualTreeHelper.GetDpi(root);
        // Text in Display mode must be laid out at the target DPI, not rasterized at one DPI then enlarged.
        VisualTreeHelper.SetRootDpi(root, new DpiScale(Scale, Scale));
        try
        {
            element.InvalidateMeasure();
            element.UpdateLayout();
            if (!full)
            {
                // A DPI change invalidates the HWND's layout asynchronously, including newly opened windows.
                element.Measure(allocated);
                element.Arrange(new Rect(new Point(0, 0), allocated));
                element.UpdateLayout();
            }
            SaveCore(element, path, full, fixedWidth > 0 ? fixedWidth : full && allocated.Width > 0 ? allocated.Width : 0, backdrop);
        }
        finally
        {
            VisualTreeHelper.SetRootDpi(root, previous);
            element.InvalidateMeasure();
            element.UpdateLayout();
        }
    }

    private static Brush MenuBackdrop()
    {
        var pattern = new DrawingGroup();
        using (var dc = pattern.Open())
        {
            Brush[] colors = [Brushes.Black, Brushes.White, Brushes.Red, Brushes.Cyan,
                Brushes.Blue, Brushes.Yellow, Brushes.Magenta, Brushes.Lime];
            for (int i = 0; i < colors.Length; i++)
                dc.DrawRectangle(colors[i], null, new Rect(i % 4 * 16, i / 4 * 16, 16, 16));
        }
        return new DrawingBrush(pattern) { Viewport = new Rect(0, 0, 64, 32), ViewportUnits = BrushMappingMode.Absolute,
            TileMode = TileMode.Tile, Stretch = Stretch.None };
    }

    private static void SaveCore(FrameworkElement? element, string path, bool full, double fixedWidth, Brush? backdrop = null)
    {
        if (element is null)
            return;
        if (full)
        {
            double w = fixedWidth > 0 ? fixedWidth : element.ActualWidth > 0 ? element.ActualWidth : 900;
            element.Measure(new Size(w, double.PositiveInfinity));
            element.Arrange(new Rect(new Point(0, 0), new Size(fixedWidth > 0 || element.ActualWidth > 0 ? w : element.DesiredSize.Width, element.DesiredSize.Height)));
            element.UpdateLayout();
        }
        double width = Math.Max(1, element.ActualWidth), height = Math.Max(1, full ? element.DesiredSize.Height : element.ActualHeight);
        var background = backdrop ?? Application.Current.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.White;
        var bounds = new Rect(0, 0, width, height);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(background, null, bounds);
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, Viewbox = bounds, ViewboxUnits = BrushMappingMode.Absolute },
                null, bounds);
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * Scale), (int)Math.Ceiling(height * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    /// <summary>
    /// Opens and closes the settings window (visiting every page) and the wizard (every step) <paramref name="rounds"/>
    /// times, writing handle counts and memory after each round as CSV, for the leak check of the UI tests.
    /// </summary>
    public static async Task StressAsync(string path, int rounds)
    {
        var errors = TrackBindingErrors();
        var store = ConfigStore.Load(AppPaths.ConfigFile, _ => { });
        var host = new AppHost(store);
        var lines = new List<string> { "round,handles,gdi,user,managed_kb,private_kb,open_windows" };
        var pages = new[] { "voice", "dictionary", "history", "files", "general" };
        for (int round = 1; round <= rounds; round++)
        {
            var settings = Open(host, "voice", height: 740);
            foreach (var page in pages)
            {
                settings.SelectPage(page);
                await Idle(60);
            }
            settings.Close();
            var wizard = new WizardWindow(store.Current, hotkeys: null, preview: true)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -30000,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            wizard.Show();
            for (int step = 0; step < wizard.StepCount; step++)
            {
                wizard.ShowStep(step);
                await Idle(30);
            }
            wizard.Close();
            await Idle(60);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var process = Process.GetCurrentProcess();
            lines.Add(string.Join(",", round, process.HandleCount, GetGuiResources(process.Handle, 0), GetGuiResources(process.Handle, 1),
                GC.GetTotalMemory(true) / 1024, process.PrivateMemorySize64 / 1024,
                Application.Current.Windows.OfType<Window>().Count(w => w != Application.Current.MainWindow)));
        }
        lines.Add("# binding errors: " + errors.Messages.Count);
        File.WriteAllLines(path, lines);
        host.Dispose();
    }

    /// <summary>
    /// Reapplying a theme must preserve the layered overlays' transparent exterior without adding a system backdrop.
    /// </summary>
    public static async Task OverlayCheckAsync(string path)
    {
        var store = ConfigStore.Load(AppPaths.ConfigFile, _ => { });
        var host = new AppHost(store);
        var indicator = new IndicatorWindow { Left = -30000, Top = -30000 };
        var toast = new ToastWindow { Left = -30000, Top = -30000 };
        indicator.Show();
        toast.Show();
        await Idle(200);
        var settings = Open(host, "voice", height: 740);
        await Idle(300);
        int settingsBackdrop = Interop.Win32.SystemBackdrop(new System.Windows.Interop.WindowInteropHelper(settings).Handle);
        string settingsMaterial = ThemeService.WindowMaterial(settings);
        int expectedBackdrop = settingsMaterial == "system-acrylic" ? 3 : 1;
        settings.Close();
        ThemeService.Apply(AppTheme.Dark);
        await Idle(200);
        string Describe(Window w)
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            var target = System.Windows.Interop.HwndSource.FromHwnd(handle)?.CompositionTarget;
            int backdrop = Interop.Win32.SystemBackdrop(handle);
            long style = GetWindowLongPtr(handle, -20);
            bool layered = (style & Interop.Win32.WS_EX_LAYERED) != 0;
            bool noActivate = (style & Interop.Win32.WS_EX_NOACTIVATE) != 0;
            bool clear = w.Background is SolidColorBrush { Color.A: 0 } && target?.BackgroundColor.A == 0;
            string material = w.AllowsTransparency && layered && noActivate && clear && backdrop is -1 or 0 or 1 ? "transparent" : "INVALID";
            return $"{w.GetType().Name}: {material} (background {w.Background}, render target {target?.BackgroundColor}, " +
                $"system backdrop {backdrop}, layered={layered}, noactivate={noActivate})";
        }
        string DescribeBacking()
        {
            var sample = GlassDiagnostics.InspectBacking(indicator);
            return $"material={sample.Material}; valid={sample.Valid}; visible={sample.Visible}; aligned={sample.AlignmentError <= 1}; " +
                $"noactivate={sample.NoActivate}; click-through={sample.ClickThrough}; behind-foreground={sample.BehindForeground}; " +
                $"alpha={sample.Alpha}; expected-alpha={sample.ExpectedAlpha}; visual-opacity={sample.VisualOpacity}; expected-visual-opacity={sample.ExpectedVisualOpacity}; " +
                $"visual-size={sample.VisualWidth},{sample.VisualHeight}; " +
                $"rounded={sample.RoundedRegion}; region={sample.Region}; clip={sample.Clip}";
        }
        File.WriteAllLines(path,
        [
            Describe(indicator),
            Describe(toast),
            $"SettingsWindow: system backdrop {settingsBackdrop}",
            $"main window: {Application.Current.MainWindow?.GetType().Name ?? "none"}",
            $"expected backdrop: {expectedBackdrop}",
            $"IndicatorBacking: {DescribeBacking()}",
            $"SettingsWindow: material {settingsMaterial}",
        ]);
        var fallbackReports = new List<string>();
        foreach (var (name, contrast, transparency, supported) in new[]
        {
            ("opaque", false, false, true),
            ("unsupported", false, true, false),
            ("high-contrast", true, true, true),
        })
        {
            ThemeService.ApplyPreview(AppTheme.Light, contrast, transparency, supported);
            var fallback = Open(host, "voice", height: 740);
            await Idle();
            var resources = Application.Current.Resources;
            Color ColorOf(string key) => ((SolidColorBrush)resources[key]).Color;
            fallbackReports.Add($"appearance {name}: backdrop={ThemeService.Backdrop}; reduced={ThemeService.ReducedTransparency}; " +
                $"canvas-alpha={ColorOf("GlassCanvasBrush").A}; surface-alpha={ColorOf("GlassSurfaceBrush").A}; " +
                $"capsule-alpha={ColorOf("GlassCapsuleBrush").A}; menu-alpha={ColorOf("GlassMenuBrush").A}; " +
                $"decorations={resources["GlassDecorationOpacity"]}; text={ColorOf("GlassTextBrush")}; " +
                $"overlay-text={ColorOf("GlassOverlayTextBrush")}; selected-text={ColorOf("GlassSelectedTextBrush")}; " +
                $"system-text={SystemColors.WindowTextColor}; system-selected-text={SystemColors.HighlightTextColor}; " +
                $"menu={ColorOf("GlassMenuBrush")}; system-window={SystemColors.WindowColor}");
            fallbackReports.Add($"appearance {name} overlays: {Describe(indicator)}; {Describe(toast)}");
            fallbackReports.Add($"appearance {name} backing: {DescribeBacking()}");
            Save(fallback.Content as FrameworkElement, Path.Combine(Path.GetDirectoryName(path)!, $"appearance-{name}.png"));
            fallback.Close();
        }
        File.AppendAllLines(path, fallbackReports);
        ThemeService.Apply(AppTheme.Dark);
        indicator.Close();
        toast.Close();
        host.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Interop.Win32.RECT rect);

    /// <summary>
    /// Shows the real indicator with a sample result where it normally appears, on an opaque backing so nothing behind it
    /// is captured, and saves what the screen shows at physical pixels (how sharp the text is on this monitor).
    /// </summary>
    public static async Task IndicatorSampleAsync(string path)
    {
        var window = new IndicatorWindow();
        window.Background = new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x34));
        var frames = new List<IndicatorFrame>();
        var dismissalChecks = new List<object>();
        var foreground = Interop.Win32.GetForegroundWindow();
        bool savedFirst = false;
        async Task VerifyCard(bool expanded)
        {
            var settling = Stopwatch.StartNew();
            while (settling.Elapsed < TimeSpan.FromSeconds(1))
            {
                var pending = window.InspectFrame();
                if (!pending.SizeAnimating && pending.Layers == 1) break;
                await Idle(25);
            }
            var frame = window.InspectFrame();
            double width = expanded ? 374 : 196, height = expanded ? 108 : 44;
            if (Math.Abs(frame.NaturalWidth - width) > 0.5 || Math.Abs(frame.NaturalHeight - height) > 0.5
                || Math.Abs(frame.WidthDip - width - 36) > 0.5 || Math.Abs(frame.HeightDip - height - 36) > 0.5)
                throw new InvalidOperationException($"Unexpected indicator size: {frame.WidthDip}x{frame.HeightDip}, expected {width + 36}x{height + 36}.");
            if (frame.Layers != 1)
                throw new InvalidOperationException("A completed transition retained an obsolete content layer.");
            if (frame.ResultHeight > 44.5 || expanded && (!frame.CopyFits || !frame.DismissFits || !frame.CanDismiss))
                throw new InvalidOperationException("The expanded card exceeded two result lines or clipped its result buttons.");
            if (!expanded && frame.CanDismiss)
                throw new InvalidOperationException("A recording or processing state exposed the dismiss button.");
            if (expanded && Math.Abs(frame.ResultLayoutWidth - (width - 34)) > 0.5)
                throw new InvalidOperationException("The result text did not retain its final layout width.");
        }
        void SaveFrame(string suffix)
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX)),
                Math.Max(1, (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY)), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + suffix + ".png"));
            encoder.Save(output);
        }
        void Rendered(object? sender, EventArgs args)
        {
            if (!window.IsVisible || window.Opacity <= 0) return;
            frames.Add(window.InspectFrame());
            if (!savedFirst)
            {
                savedFirst = true;
                SaveFrame("-first");
            }
        }
        CompositionTarget.Rendering += Rendered;
        try
        {
            window.ShowRecording("");
            window.SetElapsed(TimeSpan.FromSeconds(7));
            for (int i = 0; i < 24; i++) window.PushLevel(0.06f + i * 0.001f);
            await Idle(200);
            var beforeSelection = window.InspectFrame();
            window.SetRecordingMode("修改选中的 42 字，说要怎么改", edit: true);
            var afterSelection = window.InspectFrame();
            if (beforeSelection.Elapsed != afterSelection.Elapsed || beforeSelection.WaveTotalHeight != afterSelection.WaveTotalHeight)
                throw new InvalidOperationException("Selection detection reset the elapsed timer or waveform.");
            await Idle(220);
            if (window.InspectFrame().WaveTotalHeight < beforeSelection.WaveTotalHeight * 0.95)
                throw new InvalidOperationException("Selection detection discarded the waveform targets.");
            await VerifyCard(expanded: false);
            SaveFrame("-recording");
            window.ShowBusy("识别中");
            await Idle(165);
            SaveFrame("-middle");
            await Idle(160);
            if (window.InspectFrame().State != "Busy" || window.InspectFrame().PendingBusy)
                throw new InvalidOperationException("A sustained busy state was not presented after the debounce.");
            await VerifyCard(expanded: false);
            int spins = window.InspectFrame().SpinnerStarts;
            window.ShowBusy("润色中");
            await Idle(220);
            if (spins != window.InspectFrame().SpinnerStarts)
                throw new InvalidOperationException("Busy-to-busy transition restarted the spinner.");
            double widthBeforeResult = window.Width;
            double heightBeforeResult = window.Height;
            window.ShowResult("我们明天下午三点开个会吧 GEAK vLLM 1.2.4", "", canCopy: true);
            if (SystemParameters.ClientAreaAnimation && (Math.Abs(window.Width - widthBeforeResult) > 1 || Math.Abs(window.Height - heightBeforeResult) > 1))
                throw new InvalidOperationException("A result transition jumped to its target size.");
            await Idle(300);
            await VerifyCard(expanded: true);
            SaveFrame("-result");
            // Rapid updates must not allow a previous completion callback to hide a fresh recording.
            window.ShowCopied("测试复制结果");
            window.FadeOut();
            await Idle(45);
            window.ShowRecording("淡出期间开始新的录音");
            window.FadeOut(); // A stale hide timer must also be harmless in a recording state.
            await Idle(250);
            if (!window.IsVisible || window.Opacity < 0.99)
                throw new InvalidOperationException("An interrupted fade-out changed the new recording's opacity.");
            SaveFrame("-interrupted");
            window.HideNow();
            window.ShowRecording("新的录音");
            await Idle(250);
            if (!window.IsVisible || window.Opacity < 0.99)
                throw new InvalidOperationException("A stale animation hid the new recording.");
            window.ShowBusy("短暂识别中");
            window.ShowBusy("短暂润色中");
            window.ShowResult("快速识别完成", "", canCopy: true);
            await Idle(250);
            if (window.InspectFrame().State != "Result" || window.InspectFrame().PendingBusy)
                throw new InvalidOperationException("A cancelled short busy stage replaced the final result.");
            window.ConfirmCopied();
            if (window.IsVisible || window.InspectFrame().State != "Hidden")
                throw new InvalidOperationException("A successful copy did not immediately hide the result.");
            string longResult = string.Concat(Enumerable.Repeat("完整结果保留用于复制，卡片只显示两行。", 30));
            window.ShowResult(longResult, "已重试", canCopy: true);
            await Idle(300);
            await VerifyCard(expanded: true);
            if (window.InspectFrame().ResultLength != longResult.Length)
                throw new InvalidOperationException("The two-line preview truncated the underlying result text.");
            window.ShowCopied(longResult, "窗口切换了");
            await Idle(300);
            await VerifyCard(expanded: true);
            SaveFrame("-copied");
            window.ShowMessage("润色服务连接失败，已经保留完整识别结果。请稍后检查网络或在设置中重试。", error: true);
            await Idle(300);
            await VerifyCard(expanded: true);
            SaveFrame("-error");
            window.ShowResult("淡出竞态验证", "", canCopy: true);
            await Idle(300);
            window.FadeOut();
            await Idle(CapsWriter.Core.Output.IndicatorPresentation.FadeOutMilliseconds - 45);
            window.ShowBusy("淡出期间开始新的识别");
            if (window.InspectFrame().State != "Busy" || window.InspectFrame().PendingBusy)
                throw new InvalidOperationException("A busy update during result fade-out was deferred.");
            await Idle(250);
            if (!window.IsVisible || window.Opacity < 0.99 || window.InspectFrame().State != "Busy")
                throw new InvalidOperationException("A result fade-out hid a newer busy update.");
            window.HideNow();
            window.Position = IndicatorPosition.TopCenter;
            window.ShowBusy("上方定位验证");
            await Idle(220);
            SaveFrame("-top");
            window.ShowResult("上方展开验证", "", canCopy: true);
            await Idle(300);
            await VerifyCard(expanded: true);
            window.ShowBusy("上方收起验证");
            await Idle(300);
            await VerifyCard(expanded: false);
            window.DiagnosticAnimations = false;
            window.ShowResult("关闭动画验证", "", canCopy: true);
            window.UpdateLayout();
            await VerifyCard(expanded: true);
            if (window.InspectFrame().SizeAnimating)
                throw new InvalidOperationException("Reduced-motion presentation started a size animation.");
            window.ConfirmCopied();
            window.ShowRecording("");
            window.UpdateLayout();
            await VerifyCard(expanded: false);
            window.DiagnosticAnimations = null;
            window.ShowResult("关闭按钮验证", "", canCopy: false);
            await Idle(300);
            await VerifyCard(expanded: true);
            window.InvokeDismissActionForDiagnostics();
            if (window.IsVisible)
                throw new InvalidOperationException("The dismiss button did not immediately hide the result.");
            var narrow = new CapsuleView();
            narrow.ShowResult(longResult, "狭窄布局", canCopy: true);
            narrow.ConstrainWidth(250);
            narrow.SetViewport(250, 108);
            narrow.Measure(new Size(250, 108));
            narrow.Arrange(new Rect(0, 0, 250, 108));
            narrow.UpdateLayout();
            if (!narrow.CopyFits(narrow) || !narrow.DismissFits(narrow))
                throw new InvalidOperationException("The result buttons do not fit a narrow card.");
            narrow.StopAnimations();
            window.ShowResult("旧复制回调验证", "", canCopy: true);
            long oldPresentation = window.PresentationGeneration;
            window.ShowRecording("新的录音");
            if (window.IsCurrentResult(oldPresentation))
                throw new InvalidOperationException("A previous result still owns the new recording.");
            window.ConfirmCopied();
            await Idle(3100);
            if (!window.IsVisible || window.InspectFrame().State != "Recording")
                throw new InvalidOperationException("An old result deadline or copy completion hid the new recording.");
            foreach (var state in new[] { "result", "copied", "message", "reduced-motion" })
            {
                window.DiagnosticAnimations = state == "reduced-motion" ? false : true;
                var dismissalClock = Stopwatch.StartNew();
                double? hiddenMilliseconds = null;
                void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
                {
                    if (!window.IsVisible) hiddenMilliseconds = dismissalClock.Elapsed.TotalMilliseconds;
                }
                window.IsVisibleChanged += VisibilityChanged;
                switch (state)
                {
                    case "result": window.ShowResult("三秒自动隐藏", "", canCopy: true); break;
                    case "copied": window.ShowCopied(longResult, "带说明的复制结果"); break;
                    case "message": window.ShowMessage("错误提示也会自动隐藏", error: true); break;
                    default: window.ShowResult("关闭动画后也在三秒隐藏", "", canCopy: true); break;
                }
                // Plain delays: waiting for an idle dispatcher next to a still capsule can take a second longer
                // (see IndicatorWindow.TimerPriority), past the moment these checks are about.
                await Task.Delay(2400);
                if (!window.IsVisible)
                    throw new InvalidOperationException($"The {state} card disappeared before its deadline ({hiddenMilliseconds:F0} ms).");
                window.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                    { RoutedEvent = UIElement.MouseLeaveEvent });
                await Task.Delay(800);
                window.IsVisibleChanged -= VisibilityChanged;
                dismissalChecks.Add(new { State = state, HiddenMilliseconds = hiddenMilliseconds });
                if (window.IsVisible)
                    throw new InvalidOperationException($"The {state} card remained visible after three seconds.");
                if (hiddenMilliseconds is not (>= 2950 and <= 3200))
                    throw new InvalidOperationException($"The {state} card missed its three-second deadline ({hiddenMilliseconds:F0} ms).");
            }
            window.DiagnosticAnimations = null;
            if (frames.Count == 0 || frames.Any(f => Math.Abs(f.X - f.ExpectedX) > 1 || Math.Abs(f.Y - f.ExpectedY) > 1))
                throw new InvalidOperationException("A visible frame moved away from its work-area anchor.");
            if (frames.Any(f => f.ResultLength > 0 && f.ResultLayoutWidth > 0
                && Math.Abs(f.ResultLayoutWidth - Math.Max(1, f.NaturalWidth - 34)) > 0.5))
                throw new InvalidOperationException("The result text reflowed during the size transition.");
            if (frames.Any(f => f.SizeAnimating && f.ResultLength > 0 && f.ContentLayoutWidth > 0
                && (Math.Abs(f.ContentLayoutWidth - (f.NaturalWidth - 34)) > 0.5 || Math.Abs(f.ContentLayoutHeight - 80) > 0.5)))
                throw new InvalidOperationException("Result content was rearranged during a size animation.");
            if (frames.Any(f => !f.SizeAnimating && !f.DismissFits))
                throw new InvalidOperationException("A result dismiss button was clipped.");
            if (frames.Any(f => f.BackingAlignmentError > 1))
                throw new InvalidOperationException("The glass backing drifted from the content window.");
            if (frames.Any(f => f.ContentAnchorError > 1))
                throw new InvalidOperationException("The content moved from its fixed screen anchor.");
            if (frames.Any(f => f.SizeAnimating && (Math.Abs(f.ViewportWidth + 36 - f.WidthDip) * f.DpiScale > 1
                || Math.Abs(f.ViewportHeight + 36 - f.HeightDip) * f.DpiScale > 1)))
                throw new InvalidOperationException("The content viewport lagged behind a native size update.");
            if (SystemParameters.ClientAreaAnimation && frames.Any(f => !f.SizeAnimating
                && Math.Abs(f.TargetHeight - f.SizeFromHeight) > 1 && f.SizeElapsedMilliseconds < 205))
                throw new InvalidOperationException("A reentrant render advanced the size transition before its duration elapsed.");
            if (Interop.Win32.GetForegroundWindow() != foreground)
                throw new InvalidOperationException("The indicator changed the foreground window.");
        }
        finally
        {
            CompositionTarget.Rendering -= Rendered;
            File.WriteAllText(path + ".frames.json", System.Text.Json.JsonSerializer.Serialize(frames,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(path + ".dismissal.json", System.Text.Json.JsonSerializer.Serialize(dismissalChecks,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            window.HideNow();
        }
        window.Position = IndicatorPosition.BottomCenter;
        window.ShowResult("我们明天下午三点开个会吧 GEAK vLLM 1.1.1", "", canCopy: true);
        await Idle(700);
        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        using (var bitmap = new System.Drawing.Bitmap(w, h))
        {
            using (var g = System.Drawing.Graphics.FromImage(bitmap))
            {
                var dst = g.GetHdc();
                var src = GetDC(IntPtr.Zero);
                BitBlt(dst, 0, 0, w, h, src, r.Left, r.Top, 0x00CC0020 | 0x40000000);
                ReleaseDC(IntPtr.Zero, src);
                g.ReleaseHdc(dst);
            }
            bitmap.Save(path);
        }
        var dpi = VisualTreeHelper.GetDpi(window);
        File.WriteAllText(path + ".txt", $"{w}x{h} px at {r.Left},{r.Top}; DPI scale {dpi.DpiScaleX}");
        window.HideNow();
        window.Close();
    }

    /// <summary>Opens only the settings window, on a host that is never started; the app exits when it closes.</summary>
    public static void SettingsOnly(Application app)
    {
        var errors = TrackBindingErrors();
        var store = ConfigStore.Load(AppPaths.ConfigFile, _ => { });
        var host = new AppHost(store);
        var window = new SettingsWindow(host, null);
        window.RunPractice = () =>
        {
            var practice = new WizardWindow(store.Current, hotkeys: null, preview: true, practiceOnly: true) { Owner = window };
            practice.ShowDialog();
        };
        window.RunWizard = () =>
        {
            var wizard = new WizardWindow(store.Current, hotkeys: null, preview: true) { Owner = window };
            wizard.ShowDialog();
        };
        window.Closed += (_, _) =>
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            File.WriteAllLines(Path.Combine(AppPaths.LogDir, "binding-errors.txt"), errors.Messages);
            host.Dispose();
            app.Shutdown();
        };
        window.Show();
    }
}

/// <summary>Collects WPF data binding errors and warnings.</summary>
internal sealed class BindingErrors : TraceListener
{
    private readonly object _gate = new();
    private readonly List<string> _messages = [];
    private string _partial = "";

    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_gate)
                return [.. _messages];
        }
    }

    public override void Write(string? message)
    {
        lock (_gate)
            _partial += message;
    }

    public override void WriteLine(string? message)
    {
        lock (_gate)
        {
            _messages.Add(_partial + message);
            _partial = "";
        }
    }
}
