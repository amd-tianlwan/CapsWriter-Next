using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CapsWriter.App.Indicator;
using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Platform.Audio;

namespace CapsWriter.App.Settings.Pages;

/// <summary>One chat of the list: who it is with, the address in effect, and where the relation comes from.</summary>
public sealed class ChatRow(KnownChat chat)
{
    public KnownChat Chat { get; } = chat;
    public string Name => Chat.Chat;
    public string Relation => ChatContacts.RelationName(Chat.Relation);
    public string EditName => "修改 " + Chat.Chat;

    public string Sub
    {
        get
        {
            string address = Chat.Relation == ChatRelation.Group ? "" : Chat.Address.Length > 0 ? Chat.Address : Chat.UsualAddress;
            string source = Chat.Set ? "你改过"
                : Chat.Relation == ChatRelation.Group ? "按名字看是群聊"
                : Chat.Read > 0 ? $"自动判断：{Chat.Reason}（看了 {Chat.Read} 条消息）"
                : Chat.Sent < ChatContactLearner.MinMessages ? $"消息还少（{Chat.Sent} 条），先按同事"
                : "还没判断，先按同事";
            return address.Length > 0 ? $"称呼“{address}” · {source}" : source;
        }
    }
}

/// <summary>语音输入: hotkey and how it works, mouse side button, microphone, AI polishing, chat contacts, indicator position.</summary>
public partial class VoicePage : UserControl
{
    private sealed record MicItem(string? Name, string Label)
    {
        public override string ToString() => Label;
    }

    private SettingsContext _ctx = null!;
    private bool _loading, _capturing;
    private string _primaryKey = "";
    private IDisposable? _meter;
    private DateTime _lastLevel;

    public VoicePage()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                StopMeter();
                StopEnrollment(use: false);
            }
        };
        Loaded += (_, _) =>
        {
            if (_ctx is null) return;
            _ctx.Host.Voice.Changed -= OnVoiceChanged;
            _ctx.Host.Voice.Changed += OnVoiceChanged;
            ShowVoiceStatus();
        };
        Unloaded += (_, _) =>
        {
            StopMeter();
            StopEnrollment(use: false);
            if (_ctx is not null) _ctx.Host.Voice.Changed -= OnVoiceChanged;
        };
    }

    private void OnClearScratch(object sender, RoutedEventArgs e)
    {
        ScratchText.Clear();
        ScratchText.Focus();
    }

    internal void Init(SettingsContext ctx)
    {
        _ctx = ctx;
        Service.Runner = ctx.Host.Llm;
        Service.Changed += OnServiceChanged;
        ctx.ExternalChange += () => Load(ctx.Current);
        // The page may already be on screen when it gets its context; Loaded and Unloaded keep the subscription to the window's life.
        ctx.Host.Voice.Changed -= OnVoiceChanged;
        ctx.Host.Voice.Changed += OnVoiceChanged;
        Load(ctx.Current);
        DoneSample.IsChecked = true;
    }

    private void Load(AppConfig cfg)
    {
        _loading = true;
        try
        {
            var primary = SettingsEdits.PrimaryBinding(cfg.Hotkeys);
            _primaryKey = primary?.Key ?? "";
            KeyText.Text = Display(_primaryKey);
            Select(ModeBox, (primary?.Mode ?? HotkeyMode.Hold).ToString());
            MouseSwitch.IsChecked = SettingsEdits.MouseButtonOn(cfg.Hotkeys);
            Select(MouseModeBox, (SettingsEdits.MouseBinding(cfg.Hotkeys)?.Mode ?? HotkeyMode.Hold).ToString());
            LoadMicrophones(cfg);
            VoiceFilterSwitch.IsChecked = cfg.Recognition.FilterOtherVoices;
            ShowVoiceStatus();
            AiSwitch.IsChecked = cfg.Llm.Enabled;
            Service.Load(cfg.Llm);
            Service.Visibility = Visibility.Visible;
            ChatModelRow.Visibility = cfg.Llm.UseCodex ? Visibility.Collapsed : Visibility.Visible;
            ChatModelBox.Text = cfg.Llm.ChatModel;
            _chatDraft = ConfigStore.Clone(cfg).Chat;
            LoadChats();
            Select(PositionBox, cfg.General.IndicatorPosition.ToString());
            UpdateHero();
        }
        finally
        {
            _loading = false;
        }
    }

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? box.Items[0];

    private static string SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    // ---- hotkeys

    private static string Display(string key) =>
        KeyChord.TryParse(key, out var chord) ? chord!.DisplayName : key.Length > 0 ? key : "未设置";

    private HotkeyMode SelectedMode() => SelectedTag(ModeBox) == nameof(HotkeyMode.Toggle) ? HotkeyMode.Toggle : HotkeyMode.Hold;

    private void UpdateHero()
    {
        if (_primaryKey.Length == 0)
        {
            HeroText.Text = "还没有设置语音输入快捷键";
            return;
        }
        var name = Display(_primaryKey);
        HeroText.Text = SelectedMode() == HotkeyMode.Toggle ? $"按一下 {name} 开始说话，再按一下结束" : $"按住 {name} 说话，松开自动成文";
    }

    private void OnRecordKey(object sender, RoutedEventArgs e)
    {
        var hotkeys = _ctx.Host.Hotkeys;
        if (hotkeys is null)
        {
            _ctx.ShowMessage("快捷键服务还没有启动，请稍后再试", true, null, null);
            return;
        }
        if (_capturing)
        {
            hotkeys.CancelCapture();
            return;
        }
        _capturing = true;
        KeyText.Text = "请按下新的快捷键…";
        RecordButton.Content = "取消";
        hotkeys.BeginCapture(chord => Dispatcher.BeginInvoke(() => OnCaptured(chord)));
    }

    private void OnCaptured(KeyChord? chord)
    {
        _capturing = false;
        RecordButton.Content = "修改";
        KeyText.Text = Display(_primaryKey);
        if (chord is null)
            return;
        if (chord.IsMouse)
        {
            _ctx.ShowMessage("鼠标侧键请用下面的开关设置", false, null, null);
            return;
        }
        var oldKey = _primaryKey;
        var newKey = chord.ToString();
        var mode = SelectedMode();
        _primaryKey = newKey;
        KeyText.Text = Display(newKey);
        UpdateHero();
        _ctx.Save(c => SettingsEdits.SetPrimaryKey(c.Hotkeys, oldKey, newKey, mode));
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        var mode = SelectedMode();
        UpdateHero();
        _ctx.Save(c => SettingsEdits.SetPrimaryMode(c.Hotkeys, mode));
    }

    private void OnMouseChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        bool on = MouseSwitch.IsChecked == true;
        _ctx.Save(c => SettingsEdits.SetMouseButton(c.Hotkeys, on));
    }

    private void OnMouseModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        var mode = SelectedTag(MouseModeBox) == nameof(HotkeyMode.Toggle) ? HotkeyMode.Toggle : HotkeyMode.Hold;
        _ctx.Save(c => SettingsEdits.SetMouseMode(c.Hotkeys, mode));
    }

    // ---- microphone

    private void LoadMicrophones(AppConfig cfg)
    {
        var devices = MicCapture.ListDevices();
        var systemDefault = devices.FirstOrDefault(d => d.IsDefault)?.Name;
        string followDefault = systemDefault is not null ? $"跟随系统默认（{systemDefault}）"
            : devices.Count == 0 ? "跟随系统默认（Windows 现在没有可用的麦克风）"
            : "跟随系统默认";
        var items = new List<MicItem> { new(null, followDefault) };
        items.AddRange(devices.Select(d => new MicItem(d.Name, d.Name)));
        var selected = items[0];
        if (cfg.Microphone.DevicePriority.FirstOrDefault() is { Length: > 0 } preferred)
        {
            selected = items.FirstOrDefault(i => i.Name is not null && i.Name.Contains(preferred, StringComparison.OrdinalIgnoreCase))
                ?? new MicItem(preferred, $"{preferred}（未连接）");
            if (!items.Contains(selected))
                items.Add(selected);
        }
        MicBox.ItemsSource = items;
        MicBox.SelectedItem = selected;
    }

    private void OnMicChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _ctx is null || MicBox.SelectedItem is not MicItem item)
            return;
        List<string> priority = item.Name is null ? [] : [item.Name];
        _ctx.Save(c => c.Microphone.DevicePriority = priority);
    }

    private void OnMicTest(object sender, RoutedEventArgs e)
    {
        if (_meter is not null)
        {
            StopMeter();
            return;
        }
        _meter = _ctx.Host.Mic.Acquire();
        _ctx.Host.Mic.Block += OnMicBlock;
        LevelRow.Visibility = Visibility.Visible;
        MicTestButton.Content = "停止";
    }

    /// <summary>Releases the microphone (the page or the window closes, or 停止).</summary>
    internal void StopMeter()
    {
        if (_meter is null)
            return;
        _ctx.Host.Mic.Block -= OnMicBlock;
        _meter.Dispose();
        _meter = null;
        Level.Value = 0;
        LevelRow.Visibility = Visibility.Collapsed;
        MicTestButton.Content = "测试";
    }

    private void OnMicBlock(float[] samples, int channels)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastLevel).TotalMilliseconds < 60 || samples.Length == 0)
            return;
        _lastLevel = now;
        double sum = 0;
        foreach (var s in samples)
            sum += s * s;
        double db = 20 * Math.Log10(Math.Max(Math.Sqrt(sum / samples.Length), 1e-6));
        Dispatcher.BeginInvoke(() =>
        {
            if (_meter is not null)
                Level.Value = Math.Clamp((db + 60) / 50, 0, 1);
        });
    }

    // ---- other voices

    private IDisposable? _enrolling;
    private readonly List<float> _enrolled = [];
    private CapsWriter.Core.Audio.Decimator? _enrollDecimator;
    private DateTime _lastEnrollUpdate;

    private void OnVoiceFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        bool on = VoiceFilterSwitch.IsChecked == true;
        _ctx.Save(c => SettingsEdits.SetVoiceFilter(c.Recognition, on));
    }

    private void OnVoiceChanged() => Dispatcher.BeginInvoke(ShowVoiceStatus);

    /// <summary>What the filter works with right now, in the row of the voice profile.</summary>
    private void ShowVoiceStatus()
    {
        if (_ctx is null || _enrolling is not null)
            return;
        var status = _ctx.Host.Voice.Status;
        VoiceprintRow.Description = VoiceStatusText(status);
        bool usable = status.State is VoiceFilterState.Ready or VoiceFilterState.TooLittle;
        VoiceLearnButton.IsEnabled = usable;
        VoiceEnrollButton.IsEnabled = usable;
    }

    internal static string VoiceStatusText(VoiceFilterStatus status) => status.State switch
    {
        VoiceFilterState.Loading => "正在加载…",
        VoiceFilterState.NoModel => "这台电脑上没有声纹模型，现在不过滤",
        VoiceFilterState.Learning => status.Profile is null ? "正在从最近保存的录音里学习你的声音，学完之前不过滤" : "正在重新学习，学完之前用原来的声纹",
        VoiceFilterState.TooLittle => $"保存的录音里语音太少（{status.Detail}），还学不出声纹；多用几天，或者点“录制”说一段",
        VoiceFilterState.Failed => "声纹不可用，现在不过滤：" + status.Detail,
        _ when status.Profile is { Source: "enrolled" } p => $"{p.Created:M 月 d 日}录制，{p.Seconds:0} 秒语音",
        _ when status.Profile is { } p => $"{p.Created:M 月 d 日}从最近 {p.Recordings} 条录音学得，{p.Seconds:0} 秒语音",
        _ => "还没有声纹",
    };

    private async void OnVoiceLearn(object sender, RoutedEventArgs e)
    {
        var voice = _ctx.Host.Voice;
        await voice.LearnAsync();
        var status = voice.Status;
        if (status.State == VoiceFilterState.Ready && status.Detail.Length == 0)
            _ctx.ShowMessage("声纹已更新", false, null, null);
        else if (status.State is VoiceFilterState.Ready or VoiceFilterState.TooLittle)
            _ctx.ShowMessage($"保存的录音里语音太少（{status.Detail}），声纹没有变", true, null, null);
        else
            _ctx.ShowMessage("重新学习没有成功：" + status.Detail, true, null, null);
    }

    private void OnVoiceEnroll(object sender, RoutedEventArgs e)
    {
        if (_enrolling is not null)
        {
            StopEnrollment(use: true);
            return;
        }
        StopMeter();
        lock (_enrolled) _enrolled.Clear();
        _enrollDecimator = new CapsWriter.Core.Audio.Decimator();
        _enrolling = _ctx.Host.Mic.Acquire();
        _ctx.Host.Mic.Block += OnEnrollBlock;
        VoiceEnrollButton.Content = "完成";
        VoiceLearnButton.IsEnabled = false;
        VoiceprintRow.Description = "正在录制：像平时听写那样说 20 秒左右，然后点“完成”";
    }

    private void OnEnrollBlock(float[] samples, int channels)
    {
        var mono = new float[samples.Length / channels];
        for (int f = 0; f < mono.Length; f++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++)
                sum += samples[f * channels + c];
            mono[f] = sum / channels;
        }
        double seconds;
        lock (_enrolled)
        {
            // The same 48 kHz to 16 kHz conversion as a dictation, so the voice is learned from what the filter will hear.
            if (_enrollDecimator is null) return;
            _enrolled.AddRange(_enrollDecimator.Process(mono));
            seconds = _enrolled.Count / (double)CapsWriter.Asr.SegmentBuffer.SampleRate;
        }
        var now = DateTime.UtcNow;
        if ((now - _lastEnrollUpdate).TotalMilliseconds < 500)
            return;
        _lastEnrollUpdate = now;
        Dispatcher.BeginInvoke(() =>
        {
            if (_enrolling is not null)
                VoiceprintRow.Description = $"正在录制：已录 {seconds:0} 秒，说 20 秒左右后点“完成”";
        });
    }

    /// <summary>Ends the enrollment recording; <paramref name="use"/> makes it the voice profile (完成), otherwise it is dropped.</summary>
    private async void StopEnrollment(bool use)
    {
        if (_enrolling is null)
            return;
        _ctx.Host.Mic.Block -= OnEnrollBlock;
        _enrolling.Dispose();
        _enrolling = null;
        float[] audio;
        lock (_enrolled)
        {
            audio = [.. _enrolled];
            _enrolled.Clear();
            _enrollDecimator = null;
        }
        VoiceEnrollButton.Content = "录制";
        if (!use)
        {
            ShowVoiceStatus();
            return;
        }
        VoiceprintRow.Description = "正在处理刚才的录音…";
        var voice = _ctx.Host.Voice;
        bool enrolled;
        try
        {
            enrolled = await Task.Run(() => voice.Enroll(audio));
        }
        catch (Exception ex)
        {
            CapsWriter.Core.Logging.FileLog.Warn($"Enrolling the voice failed: {ex}");
            enrolled = false;
        }
        ShowVoiceStatus();
        _ctx.ShowMessage(enrolled ? "声纹已更新" : $"这段录音里的语音不到 {VoiceFilterService.EnrollSeconds:0} 秒，声纹没有变；多说一会儿再试", !enrolled, null, null);
    }

    // ---- polishing and display

    private void OnRunPractice(object sender, RoutedEventArgs e)
    {
        StopMeter();
        _ctx.Flush();
        _ctx.RunPractice();
    }

    private void OnAiChanged(object sender, RoutedEventArgs e)
    {
        bool on = AiSwitch.IsChecked == true;
        Service.Visibility = Visibility.Visible;
        if (_loading || _ctx is null)
            return;
        _ctx.Save(c => c.Llm.Enabled = on);
        if (_ctx.Current.Llm.UseCodex) _ctx.Flush();
    }

    private void OnServiceChanged()
    {
        var typed = new LlmSettings();
        Service.Save(typed);
        ChatModelRow.Visibility = typed.UseCodex ? Visibility.Collapsed : Visibility.Visible;
        _ctx.Save(c => SettingsEdits.SetService(c.Llm, typed));
        if (typed.UseCodex != _ctx.Current.Llm.UseCodex || typed.UseCodex)
            _ctx.Flush();
    }

    // ---- chat messages

    /// <summary>The chat contacts as this page last saved them; the list below shows these, not the settings on disk.</summary>
    private ChatSettings _chatDraft = new();
    private List<HistoryItem>? _chatRows;
    private List<ChatRow> _chats = [];
    private bool _showAllChats;
    private const int CollapsedChats = 8;

    private void OnChatModelChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        var model = ChatModelBox.Text;
        _ctx.Save(c => SettingsEdits.SetChatModel(c.Llm, model));
    }

    /// <summary>Lists the chats of the dictation history (read once, in the background) and of the settings.</summary>
    private async void LoadChats()
    {
        if (_chatRows is null)
        {
            var history = _ctx.Host.History;
            try
            {
                _chatRows = await Task.Run(() => history.Load(filter: i => i.Source is null && i.Title is { Length: > 0 }));
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                _chatRows = [];
            }
        }
        _chats = ChatContacts.Known(_chatDraft, _chatRows).Select(c => new ChatRow(c)).ToList();
        ShowChats();
    }

    private void ShowChats()
    {
        Chats.ItemsSource = _showAllChats || _chats.Count <= CollapsedChats ? _chats : _chats.Take(CollapsedChats).ToList();
        ChatsEmpty.Visibility = _chats.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChatMoreButton.Visibility = _chats.Count > CollapsedChats ? Visibility.Visible : Visibility.Collapsed;
        ChatMoreButton.Content = _showAllChats ? "收起" : $"显示全部 {_chats.Count} 个";
    }

    private void OnChatMore(object sender, RoutedEventArgs e)
    {
        _showAllChats = !_showAllChats;
        ShowChats();
    }

    /// <summary>重新判断: reads the messages of every chat again, except the ones the user set.</summary>
    private async void OnChatJudge(object sender, RoutedEventArgs e)
    {
        _ctx.Flush();
        if (!LlmService.From(_ctx.Current.Llm).HasKey)
        {
            _ctx.ShowMessage("判断聊天对象要用 AI 润色的服务，请先在上面填写 API key", true, null, null);
            return;
        }
        ChatJudgeButton.IsEnabled = false;
        ChatJudgeButton.Content = "正在判断…";
        try
        {
            var contacts = _ctx.Host.Contacts;
            var (_, message) = await Task.Run(() => contacts.LearnAsync(force: true));
            _chatRows = null;
            _chatDraft = ConfigStore.Clone(_ctx.Current).Chat;
            LoadChats();
            _ctx.ShowMessage(message, false, null, null);
        }
        catch (Exception ex)
        {
            _ctx.ShowMessage("判断没有成功：" + ((ex as LlmException)?.UserMessage ?? ex.Message), true, null, null);
        }
        finally
        {
            ChatJudgeButton.IsEnabled = true;
            ChatJudgeButton.Content = "重新判断";
        }
    }

    private async void OnChatEdit(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ChatRow row)
            await EditChatAsync(row);
    }

    internal IReadOnlyList<ChatRow> ChatRows => _chats;

    /// <summary>The dialog of one chat: the relation and the address in effect, to change or to hand back to the messages.</summary>
    internal async Task EditChatAsync(ChatRow row)
    {
        if (Window.GetWindow(this) is not SettingsWindow window)
            return;
        var chat = row.Chat;
        var relation = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var value in new[] { ChatRelation.Colleague, ChatRelation.Manager, ChatRelation.CrossTeam, ChatRelation.Group })
            relation.Items.Add(new ComboBoxItem { Content = ChatContacts.RelationName(value), Tag = value.ToString() });
        Select(relation, chat.Relation.ToString());
        var address = new Wpf.Ui.Controls.TextBox
        {
            Text = chat.Address,
            MaxLength = ChatSettings.MaxAddressChars,
            PlaceholderText = chat.UsualAddress.Length > 0 ? $"留空就用“{chat.UsualAddress}”" : "例如 吉哥；可以不填",
            IsEnabled = chat.Relation != ChatRelation.Group,
        };
        relation.SelectionChanged += (_, _) => address.IsEnabled = SelectedTag(relation) != nameof(ChatRelation.Group);
        System.Windows.Automation.AutomationProperties.SetName(relation, "关系");
        System.Windows.Automation.AutomationProperties.SetName(address, "平时的称呼");
        var form = new StackPanel { Width = 380 };
        form.Children.Add(DialogLabel(row.Sub, top: 0));
        form.Children.Add(DialogLabel("关系（领导：结论先行；跨团队：更客气并交代背景；群聊：对大家说话）"));
        form.Children.Add(relation);
        form.Children.Add(DialogLabel("平时的称呼（开头的称呼被听错时按它改正）"));
        form.Children.Add(address);

        var dialog = new Wpf.Ui.Controls.ContentDialog
        {
            Title = chat.Chat,
            Content = form,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = Wpf.Ui.Controls.ContentDialogButton.Primary,
        };
        if (chat.Set)
            dialog.SecondaryButtonText = "恢复自动判断";
        var result = await window.ShowDialogAsync(dialog);
        string name = chat.Chat;
        if (result == Wpf.Ui.Controls.ContentDialogResult.Primary)
        {
            var chosen = Enum.TryParse<ChatRelation>(SelectedTag(relation), out var r) ? r : ChatRelation.Colleague;
            string typed = address.Text;
            SettingsEdits.SetChatContact(_chatDraft, name, chosen, typed);
            _ctx.Save(c => SettingsEdits.SetChatContact(c.Chat, name, chosen, typed));
            LoadChats();
        }
        else if (result == Wpf.Ui.Controls.ContentDialogResult.Secondary)
        {
            SettingsEdits.ClearChatContact(_chatDraft, name);
            _ctx.Save(c => SettingsEdits.ClearChatContact(c.Chat, name));
            LoadChats();
            // The chat may never have been judged: do it now, and the list reloads when the result is saved.
            _ctx.Flush();
            var contacts = _ctx.Host.Contacts;
            if (LlmService.From(_ctx.Current.Llm).HasKey)
                _ = Task.Run(async () =>
                {
                    try { await contacts.LearnAsync(); }
                    catch (Exception ex) when (ex is LlmException or OperationCanceledException or System.IO.IOException) { }
                });
        }
    }

    private static TextBlock DialogLabel(string text, double top = 12)
    {
        var label = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 4) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return label;
    }

    private void OnPositionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        var position = Enum.TryParse<IndicatorPosition>(SelectedTag(PositionBox), out var p) ? p : IndicatorPosition.BottomCenter;
        _ctx.Save(c => c.General.IndicatorPosition = position);
    }

    private void OnPreviewState(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<CapsuleSample>(tag, out var sample))
            Preview.ShowSample(sample);
    }
}
