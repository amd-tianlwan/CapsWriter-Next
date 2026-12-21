using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CapsWriter.App.Services;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Core.Llm;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Practice;
using CoreModifiers = CapsWriter.Core.Input.ModifierKeys;

namespace CapsWriter.App.Wizard;

public partial class WizardWindow
{
    private const string CommandSample = "我们计划在明天下午讨论模型推理优化的进展，并确认下一步的实验安排。";
    private PracticeSession? _practice;
    private readonly PracticeStartGate _practiceStart = new();
    private readonly PracticeHotkeyState _practiceHotkeys = new();
    private CancellationTokenSource? _practiceStop;
    private Task? _practiceSetup;
    private Task _practiceCleanup = Task.CompletedTask;
    private int _practiceGeneration;
    private bool _practiceLoading, _updatingPractice;
    private TextBox PracticeBox => _step == 5 ? CommandText : DictationText;

    private void InitializePracticePage()
    {
        string key = KeyChord.TryParse(_hotkey, out var chord) ? chord!.DisplayName : _hotkey;
        string hint = SelectedMode == HotkeyMode.Hold ? $"按住 {key} 说话，松开结束；也可以点击“开始说话”。" : $"按一下 {key} 开始，再按一下结束；也可以点击“开始说话”。";
        if (MouseSwitch.IsChecked == true)
            hint += SelectedMouseMode == HotkeyMode.Hold ? " 鼠标前进侧键：按住说话，松开结束。" : " 鼠标前进侧键：按一下开始，再按一下结束。";
        DictationHint.Text = CommandHint.Text = hint;
        if (_step == 5 && CommandText.Text.Length == 0)
        {
            CommandText.Text = CommandSample;
            CommandBefore.Text = CommandSample;
            CommandText.SelectAll();
        }
        SetPracticeStatus(_preparing ? "等待语音模型准备完成，练习也可以跳过。" : "准备好了，试着说一句吧。" );
        if (_step == 5 && ServiceProblem() is { } problem)
            SetPracticeStatus(problem);
        UpdatePracticeButtons();
    }

    private string? ServiceProblem()
    {
        var cfg = new LlmSettings();
        WizardService.Save(cfg);
        if (cfg.UseCodex) return null;
        if (!Uri.TryCreate(cfg.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return "命令模式需要有效的 AI 服务地址，请配置服务，或跳过本次练习。";
        if (string.IsNullOrWhiteSpace(cfg.Model))
            return "请先填写 AI 服务的模型名称，或跳过本次练习。";
        return LlmService.From(cfg).HasKey ? null : "命令模式需要 AI 服务。请填写 API key 或选择本机服务，也可以跳过练习。";
    }

    private void SetPracticeStatus(string text)
    {
        if (_step == 5) CommandStatus.Text = text;
        else DictationStatus.Text = text;
    }

    private void UpdatePracticeButtons()
    {
        bool ready = !_preview && !_closing && !_preparing && !_copying && !_preparationFailed && ModelReady;
        bool recording = _practice?.IsRecording == true;
        bool busy = _practiceLoading || (_practice?.IsBusy == true && !recording);
        DictationRecord.IsEnabled = ready && !busy;
        CommandRecord.IsEnabled = ready && !busy && ServiceProblem() is null;
        DictationRecord.Content = CommandRecord.Content = recording ? "结束录音" : _practiceLoading ? "加载语音模型…" : "开始说话";
    }

    private async Task<bool> EnsurePracticeAsync()
    {
        await _practiceCleanup;
        if (_practiceLoading || _preview || _closing || _step is not (4 or 5) || _preparing || _copying || _preparationFailed || !ModelReady) return false;
        if (_practice is not null) return true;
        _practiceLoading = true;
        int generation = _practiceGeneration;
        _practiceStop?.Dispose();
        _practiceStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var cancellation = _practiceStop.Token;
        SetPracticeStatus("正在加载语音模型，首次加载可能需要一点时间…");
        UpdatePracticeButtons();
        _practiceSetup = CreatePracticeAsync(generation, cancellation);
        await _practiceSetup;
        return _practice is not null && generation == _practiceGeneration && !_closing;
    }

    private async Task CreatePracticeAsync(int generation, CancellationToken cancellation)
    {
        AsrWorker? owned = null;
        try
        {
            if (_host is not null)
                await _hostQuiet.WaitAsync(cancellation);
            var config = FormSnapshot();
            var asr = _host?.Asr;
            if (asr is not null && (!string.Equals(Path.GetFullPath(AppPaths.ModelDir(config)), Path.GetFullPath(AppPaths.ModelDir(_host!.Config.Current)), StringComparison.OrdinalIgnoreCase)
                || config.Recognition.UseDirectML != _host.Config.Current.Recognition.UseDirectML
                || config.Recognition.UseGpuDecoder != _host.Config.Current.Recognition.UseGpuDecoder))
            {
                SetPracticeStatus("模型设置将在完成向导并重启后生效。可以先跳过练习，重启后从“语音输入”页体验。");
                return;
            }
            if (asr?.State == AsrState.Failed)
            {
                ShowPracticeModelFailure();
                SetPracticeStatus("当前语音模型加载失败。可返回模型页修复，完成后重启软件，再从“语音输入”页体验。");
                return;
            }
            if (asr is null)
            {
                string nativeDirectory = await Task.Run(AppPaths.PrepareNativeLibraries, cancellation);
                AsrWorker? worker = null;
                worker = new AsrWorker(stop => SpeechEngineFactory.Load(config, nativeDirectory, stop, detail => worker?.SetRecovery(detail)));
                owned = asr = worker;
            }
            cancellation.ThrowIfCancellationRequested();
            if (!_micStarted)
            {
                _mic.Start(SelectedPriority());
                _micStarted = true;
            }
            _mic.SetPriority(SelectedPriority());
            var session = new PracticeSession(_mic, asr, config, WizardService.Runner,
                AppPaths.TempDir, ownsAsr: owned is not null);
            _practice = session;
            owned = null;
            session.Document.SetText(PracticeBox.Text);
            session.Document.SetSelection(PracticeBox.SelectionStart, PracticeBox.SelectionLength);
            session.Updated += update => Dispatcher.BeginInvoke(() =>
            {
                if (generation != _practiceGeneration || _closing || !ReferenceEquals(session, _practice)) return;
                if (update.Stage is DictationStage.Cancelled or DictationStage.Failed)
                {
                    _practiceStart.Cancel();
                    _practiceHotkeys.End();
                }
                SetPracticeStatus(update.Stage switch
                {
                    DictationStage.Recording => "正在听，请说话…",
                    DictationStage.Recognizing => "正在识别…",
                    DictationStage.Polishing => "正在整理听写…",
                    DictationStage.Editing => "AI 正在执行修改要求…",
                    DictationStage.Cancelled => "已取消，可以重新练习。",
                    DictationStage.Failed => update.Detail,
                    _ => string.IsNullOrWhiteSpace(update.Detail) ? "完成了，可以继续或再试一次。" : update.Detail,
                });
                if (_step == 5) CommandAnswer.Text = update.Answer || update.Copied ? update.Text : "";
                SyncPracticeDocument(session);
                UpdatePracticeButtons();
            });
            session.Level += level => Dispatcher.BeginInvoke(() =>
            {
                if (generation != _practiceGeneration || _closing) return;
                double value = Math.Clamp((20 * Math.Log10(Math.Max(level, 1e-6)) + 60) / 50, 0, 1);
                if (_step == 5) CommandLevel.Value = value; else DictationLevel.Value = value;
            });
            session.Document.Changed += () => Dispatcher.BeginInvoke(() =>
            {
                if (generation == _practiceGeneration && !_closing && ReferenceEquals(session, _practice)) SyncPracticeDocument(session);
            });
            await session.Ready.WaitAsync(cancellation);
            if (generation == _practiceGeneration) SetPracticeStatus("模型已就绪，试着说一句吧。" );
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _practiceModelFailed = _practice?.Ready.IsFaulted == true;
            RepairButton.Visibility = _practiceModelFailed ? Visibility.Visible : Visibility.Collapsed;
            if (_practiceModelFailed) ShowPracticeModelFailure();
            if (generation == _practiceGeneration) SetPracticeStatus("语音练习暂时无法启动：" + ex.Message + "。可返回模型页修复，或跳过练习。" );
            if (_practice is not null)
            {
                await _practice.DisposeAsync();
                _practice = null;
            }
        }
        finally
        {
            if (owned is not null) await Task.Run(owned.Dispose);
            _practiceLoading = false;
            if (!_closing) UpdatePracticeButtons();
        }
    }

    private void SyncPracticeDocument(PracticeSession session)
    {
        _updatingPractice = true;
        try
        {
            var box = PracticeBox;
            var snapshot = session.Document.Snapshot;
            if (box.Text != snapshot.Text) box.Text = snapshot.Text;
            box.Select(snapshot.SelectionStart, snapshot.SelectionLength);
        }
        finally { _updatingPractice = false; }
    }

    private void ShowPracticeModelFailure()
    {
        _practiceModelFailed = true;
        RepairButton.Visibility = PreparationBanner.Visibility = Visibility.Visible;
        PreparationText.Text = "语音模型加载失败，可以查看模型准备并重新下载修复";
        PreparationProgress.IsIndeterminate = false;
        PreparationProgress.Value = 0;
    }

    private void OnPracticeTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingPractice || _practice is null || _step is not (4 or 5) || !ReferenceEquals(sender, PracticeBox)) return;
        _practice.Document.SetText(PracticeBox.Text);
        _practice.Document.SetSelection(PracticeBox.SelectionStart, PracticeBox.SelectionLength);
    }

    private void OnPracticeSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingPractice || _practice is null || _step is not (4 or 5) || !ReferenceEquals(sender, PracticeBox)) return;
        _practice.Document.SetSelection(PracticeBox.SelectionStart, PracticeBox.SelectionLength);
    }

    private async Task<bool> BeginPracticeAsync(int? hotkeyRequest = null)
    {
        if (_step == 5 && ServiceProblem() is { } problem) { SetPracticeStatus(problem); return false; }
        int step = _step;
        return await _practiceStart.TryStartAsync(EnsurePracticeAsync,
            () => !_closing && IsActive && _step == step && _practice?.IsBusy == false
                && !_preparing && !_copying && !_preparationFailed && ModelReady
                && (!hotkeyRequest.HasValue || _practiceHotkeys.IsCurrent(hotkeyRequest.Value)),
            () =>
            {
                _practice!.Document.SetText(PracticeBox.Text);
                _practice.Document.SetSelection(PracticeBox.SelectionStart, PracticeBox.SelectionLength);
                if (_step == 5) { CommandBefore.Text = CommandText.Text; CommandAnswer.Text = ""; }
                _practice.Begin(edit: _step == 5 && PracticeBox.SelectionLength > 0);
                SetPracticeStatus("正在听，请说话…");
                UpdatePracticeButtons();
            });
    }

    private async void OnPracticeRecord(object sender, RoutedEventArgs e)
    {
        if (_practice?.IsRecording == true) FinishPractice();
        else
        {
            _practiceHotkeys.End();
            await BeginPracticeAsync();
        }
    }

    private void FinishPractice()
    {
        _practiceStart.Cancel();
        _practiceHotkeys.End();
        if (_practice?.IsRecording == true)
        {
            _practice.Finish();
            SetPracticeStatus("正在识别…");
        }
        else SetPracticeStatus("已取消，可以重新练习。");
        UpdatePracticeButtons();
    }

    private async void OnRetryPractice(object sender, RoutedEventArgs e)
    {
        int step = _step;
        LeavePractice();
        int generation = _practiceGeneration;
        await _practiceCleanup;
        if (_closing || generation != _practiceGeneration || step != _step) return;
        if (_step == 5) { CommandText.Text = CommandSample; CommandBefore.Text = CommandSample; CommandAnswer.Text = ""; CommandText.SelectAll(); }
        else DictationText.Clear();
        InitializePracticePage();
    }

    private void OnGoService(object sender, RoutedEventArgs e) => ShowStep(3);

    private bool MatchesPracticeKey(KeyEventArgs e)
    {
        if (_step is not (4 or 5) || _preview || !KeyChord.TryParse(_hotkey, out var chord)) return false;
        int vk = KeyInterop.VirtualKeyFromKey(e.Key == Key.System ? e.SystemKey : e.Key);
        var modifiers = CoreModifiers.None;
        if (Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control)) modifiers |= CoreModifiers.Ctrl;
        if (Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift)) modifiers |= CoreModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Alt)) modifiers |= CoreModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Windows)) modifiers |= CoreModifiers.Win;
        return KeyNames.FromVk(vk) == chord!.Key && (modifiers & ~KeyNames.ModifierOf(vk)) == chord.Modifiers;
    }

    private async void OnPracticeKeyDown(object sender, KeyEventArgs e)
    {
        if (_step is not (4 or 5)) return;
        if ((e.Key == Key.System ? e.SystemKey : e.Key) == Key.Escape) { CancelPracticeInput(); e.Handled = true; return; }
        if (!MatchesPracticeKey(e)) return;
        e.Handled = true;
        if (!e.IsRepeat) await HandlePracticeHotkeyAsync(PracticeHotkeyState.Source.Keyboard, SelectedMode);
    }

    private void OnPracticeKeyUp(object sender, KeyEventArgs e)
    {
        if (_step is not (4 or 5)) return;
        int vk = KeyInterop.VirtualKeyFromKey(e.Key == Key.System ? e.SystemKey : e.Key);
        if (!KeyChord.TryParse(_hotkey, out var chord) || KeyNames.FromVk(vk) != chord!.Key) return;
        e.Handled = true;
        if (_practiceHotkeys.Release(PracticeHotkeyState.Source.Keyboard) == PracticeHotkeyState.Transition.Finish) FinishPractice();
    }

    private async void OnPracticeMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_step is not (4 or 5) || MouseSwitch.IsChecked != true || e.ChangedButton != MouseButton.XButton2) return;
        e.Handled = true;
        await HandlePracticeHotkeyAsync(PracticeHotkeyState.Source.Mouse, SelectedMouseMode);
    }

    private void OnPracticeMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_step is not (4 or 5) || e.ChangedButton != MouseButton.XButton2) return;
        e.Handled = true;
        if (_practiceHotkeys.Release(PracticeHotkeyState.Source.Mouse) == PracticeHotkeyState.Transition.Finish) FinishPractice();
    }

    private async Task HandlePracticeHotkeyAsync(PracticeHotkeyState.Source source, HotkeyMode mode)
    {
        var transition = _practiceHotkeys.Press(source, mode);
        if (transition == PracticeHotkeyState.Transition.Finish) FinishPractice();
        else if (transition == PracticeHotkeyState.Transition.Start)
        {
            int request = _practiceHotkeys.Request;
            if (_practice?.IsRecording == true)
            {
                _practiceHotkeys.Complete(request);
                if (mode == HotkeyMode.Toggle) FinishPractice();
            }
            else if (!await BeginPracticeAsync(request)) _practiceHotkeys.Complete(request);
        }
    }

    private async void CancelPracticeInput()
    {
        _practiceStart.Cancel();
        _practiceHotkeys.Reset();
        if (_practice is not null) await _practice.CancelAsync();
        if (!_closing && _step is 4 or 5) UpdatePracticeButtons();
    }

    private void LeavePractice()
    {
        _practiceStart.Cancel();
        _practiceHotkeys.Reset();
        _practiceGeneration++;
        _practiceStop?.Cancel();
        _practiceCleanup = Task.WhenAll(_practiceCleanup, DisposePracticeAsync());
    }

    private async Task DisposePracticeAsync()
    {
        _practiceStop?.Cancel();
        if (_practiceSetup is { IsCompleted: false }) await _practiceSetup;
        var session = _practice;
        _practice = null;
        if (session is not null) await session.DisposeAsync();
    }
}
