using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using CapsWriter.App.Services;
using CapsWriter.Asr;
using CapsWriter.Core.Output;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;

namespace CapsWriter.App.Tray;

/// <summary>The notification-area icon and its glass menu.</summary>
internal sealed partial class TrayIcon : IDisposable
{
    private readonly AppHost _host;
    private readonly System.Windows.Forms.NotifyIcon _icon;
    private ContextMenu? _menu;
    private Window? _anchor;

    public Action<string?>? OpenSettings { get; set; }
    public Action? TranscribeFiles { get; set; }
    public Action? Exit { get; set; }
    public Action<string, bool>? Notify { get; set; }

    /// <param name="showIcon">False only for screenshots of the menu.</param>
    public TrayIcon(AppHost host, bool showIcon = true)
    {
        _host = host;
        _icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "CapsWriter-Next",
            Visible = showIcon,
        };
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Right)
                ShowMenu();
        };
        _icon.DoubleClick += (_, _) => OpenSettings?.Invoke(null);
        host.AsrStateChanged += _ => System.Windows.Application.Current.Dispatcher.BeginInvoke(RefreshTooltip);
        host.ModelDownloadChanged += () => System.Windows.Application.Current.Dispatcher.BeginInvoke(RefreshTooltip);
        RefreshTooltip();
    }

    private static Icon LoadIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"));
        return resource is null ? SystemIcons.Application : new Icon(resource.Stream);
    }

    private string State => AppStatusPresentation.Describe(_host.Asr?.State switch
    {
        AsrState.Ready => SpeechPresentationState.Ready,
        AsrState.Recovering => SpeechPresentationState.Recovering,
        AsrState.Failed => SpeechPresentationState.Failed,
        _ => SpeechPresentationState.Loading,
    }, _host.Asr?.Engine?.Info is { DirectML: false, GpuDecoder: false }, _host.ModelDownloadPercent);

    private void RefreshTooltip()
    {
        _icon.Text = AppStatusPresentation.Tooltip(State, _host.Mic.DeviceName);
    }

    private static MenuItem Item(string header, SymbolRegular? symbol, Action click)
    {
        var item = new MenuItem { Header = header };
        if (symbol is { } s)
            item.Icon = new SymbolIcon { Symbol = s, FontSize = 16 };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>The menu items, newly built each time so the state and AI 润色 check are current.</summary>
    internal ContextMenu BuildMenu()
    {
        var status = new MenuItem { Header = $"CapsWriter-Next · {State}", IsEnabled = false };
        var polish = Item("AI 润色", SymbolRegular.Sparkle20, TogglePolish);
        var llm = _host.Config.Current.Llm;
        polish.InputGestureText = llm.UseCodex ? (llm.Enabled ? "Codex · 开" : "Codex · 原样转写") : llm.Enabled ? "开" : "关";
        var menu = new ContextMenu
        {
            FontFamily = (System.Windows.Media.FontFamily)System.Windows.Application.Current.FindResource("UiFont"),
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            Style = (Style)System.Windows.Application.Current.FindResource("GlassContextMenu"),
            Items =
            {
                status,
                new Separator(),
                Item("复制上一次结果", SymbolRegular.Copy20, CopyLast),
                Item("语音记录…", SymbolRegular.History20, () => OpenSettings?.Invoke("history")),
                Item("转录文件…", SymbolRegular.DocumentText20, () => TranscribeFiles?.Invoke()),
                new Separator(),
                polish,
                Item("词典…", SymbolRegular.Book20, () => OpenSettings?.Invoke("dictionary")),
                Item("设置…", SymbolRegular.Settings20, () => OpenSettings?.Invoke(null)),
                new Separator(),
                Item("退出", null, () => Exit?.Invoke()),
            },
        };
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        TextOptions.SetTextHintingMode(menu, TextHintingMode.Fixed);
        TextOptions.SetTextRenderingMode(menu, TextRenderingMode.Auto);
        RenderOptions.SetClearTypeHint(menu, ClearTypeHint.Enabled);
        return menu;
    }

    private void ShowMenu()
    {
        if (Interop.Win32.GetCursorPos(out var point))
            OpenAt(point.X, point.Y, activate: true);
    }

    internal ContextMenu OpenAt(int x, int y, bool activate = false, bool invisible = false)
    {
        if (_menu is { IsOpen: true })
            _menu.IsOpen = false;
        RefreshTooltip();
        if (_anchor is null)
        {
            // A real WPF placement target gives the popup its monitor's composition DPI, not the system DPI.
            _anchor = new Window
            {
                Style = new Style(typeof(Window)), AllowsTransparency = true, WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize, Width = 1, Height = 1, Opacity = 0,
                ShowActivated = false, ShowInTaskbar = false,
            };
            _anchor.Show();
            Interop.Win32.MakeOverlay(_anchor, clickThrough: true);
        }
        Interop.Win32.MoveTo(_anchor, x, y);
        _anchor.UpdateLayout();
        _menu = BuildMenu();
        _menu.PlacementTarget = _anchor;
        _menu.Placement = PlacementMode.RelativePoint;
        if (invisible)
            _menu.Opacity = 0;
        _menu.Opened += (sender, _) =>
        {
            if (activate && PresentationSource.FromVisual((ContextMenu)sender!) is HwndSource source)
                SetForegroundWindow(source.Handle);
            var dpi = DpiDiagnostics.Measure((ContextMenu)sender!);
            CapsWriter.Core.Logging.FileLog.Info($"Tray DPI: {dpi}; Matches={dpi.Matches}");
        };
        _menu.IsOpen = true;
        return _menu;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    private void TogglePolish()
    {
        var enabled = !_host.Config.Current.Llm.Enabled;
        _host.Config.Update(c => c.Llm.Enabled = enabled);
        Notify?.Invoke(enabled ? "AI 润色已开启" : _host.Config.Current.Llm.UseCodex
            ? "AI 润色已关闭，Codex 将原样转写并保留语法错误" : "AI 润色已关闭，直接输出识别结果", false);
    }

    private async void CopyLast()
    {
        var text = _host.Pipeline.LastOutput;
        if (text.Length == 0)
        {
            Notify?.Invoke("还没有可以复制的结果", false);
            return;
        }
        try
        {
            await _host.Clipboard.SetTextAsync(text);
            Notify?.Invoke("已复制上一次结果", false);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Notify?.Invoke("剪贴板被别的程序占用，请再试一次", true);
        }
    }

    public void Dispose()
    {
        if (_menu is not null)
            _menu.IsOpen = false;
        _anchor?.Close();
        _anchor = null;
        _icon.Visible = false;
        _icon.Dispose();
    }
}

internal static class Shell
{
    public static void Open(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            CapsWriter.Core.Logging.FileLog.Warn($"Opening {path} failed: {ex.Message}");
        }
    }
}
