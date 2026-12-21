using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CapsWriter.App.Services;
using Wpf.Ui.Controls;

namespace CapsWriter.App.Settings;

/// <summary>Settings in five pages (语音输入、词典、语音记录、文件转录、通用). Every change applies right away.</summary>
public partial class SettingsWindow : FluentWindow
{
    private readonly AppHost _host;
    private readonly SettingsContext _ctx;
    private readonly DispatcherTimer _messageTimer;
    private Action? _messageAction;

    internal Action? RunWizard { get; set; }
    internal Action? RunPractice { get; set; }
    internal Action<string[]>? TranscribeFiles { get; set; }

    internal SettingsWindow(AppHost host, string? page)
    {
        InitializeComponent();
        _host = host;
        _ctx = new SettingsContext(host, Dispatcher)
        {
            ShowMessage = ShowMessage,
            RunWizard = () => RunWizard?.Invoke(),
            RunPractice = () => RunPractice?.Invoke(),
            Transcribe = files => TranscribeFiles?.Invoke(files),
        };
        _messageTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _messageTimer.Tick += (_, _) =>
        {
            _messageTimer.Stop();
            if (!Message.IsMouseOver)
                HideMessage();
            else
                _messageTimer.Start();
        };

        Voice.Init(_ctx);
        Dictionary.Init(_ctx);
        History.Init(_ctx);
        Files.Init(_ctx);
        General.Init(_ctx);
        SelectPage(page);

        ThemeService.Attach(this);
        Deactivated += (_, _) => Voice.StopMeter();
        Closing += (_, _) => _ctx.Flush();
        Closed += (_, _) =>
        {
            _messageTimer.Stop();
            Voice.StopMeter();
            History.Listen(false);
            host.Hotkeys?.CancelCapture();
            _ctx.Detach();
        };
    }

    /// <summary>Shows a page by its tag (voice, dictionary, history, files, general); unknown or none keeps the current one.</summary>
    public void SelectPage(string? page)
    {
        page = page switch
        {
            "glossary" or "learned" => "dictionary",
            "hotwords" or "recognition" or "microphone" or "llm" => "voice",
            _ => page,
        };
        if (Tabs.Items.OfType<TabItem>().FirstOrDefault(t => Equals(t.Tag, page)) is { } tab)
            Tabs.SelectedItem = tab;
    }

    internal string? SelectedPage => (Tabs.SelectedItem as TabItem)?.Tag as string;

    internal Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        dialog.DialogHostEx = DialogHost;
        return dialog.ShowAsync();
    }

    private void ShowMessage(string text, bool error, string? action, Action? onAction)
    {
        MessageText.Text = text;
        MessageIcon.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        _messageAction = onAction;
        MessageAction.Content = action;
        MessageAction.Visibility = action is not null && onAction is not null ? Visibility.Visible : Visibility.Collapsed;
        Message.Visibility = Visibility.Visible;
        _messageTimer.Stop();
        _messageTimer.Interval = TimeSpan.FromMilliseconds(onAction is not null ? 4500 : error ? 5000 : 2200);
        _messageTimer.Start();
    }

    internal void ShowMessageForTest(string text, bool error, string? action) =>
        ShowMessage(text, error, action, action is null ? null : () => { });

    private void HideMessage()
    {
        Message.Visibility = Visibility.Collapsed;
        _messageAction = null;
    }

    private void OnMessageAction(object sender, RoutedEventArgs e)
    {
        var action = _messageAction;
        HideMessage();
        action?.Invoke();
    }
}
