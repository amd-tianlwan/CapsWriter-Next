using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Threading;
using CapsWriter.App.Services;
using CapsWriter.Asr;
using CapsWriter.Core.Output;
using CapsWriter.Platform.Dictation;

namespace CapsWriter.App.Indicator;

/// <summary>Drives the capsule from recorder and pipeline events (which arrive on worker threads).</summary>
internal sealed class IndicatorController
{
    private readonly AppHost _host;
    private readonly Dispatcher _ui;
    private readonly IndicatorWindow _window = new();
    private readonly DispatcherTimer _clock;
    private readonly Stopwatch _elapsed = new();
    private readonly RecordingDisplayState _display = new();
    private bool _waiting;
    private readonly IndicatorCopyState _copy = new();
    private EditRequest? _edit;
    private DictationUpdate? _deferredUpdate;

    public IndicatorController(AppHost host, Dispatcher ui)
    {
        _host = host;
        _ui = ui;
        _window.Position = host.Config.Current.General.IndicatorPosition;
        host.Config.Changed += c => Post(() => _window.Position = c.General.IndicatorPosition);
        _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Render, (_, _) => _window.SetElapsed(_elapsed.Elapsed), ui);

        var recorder = host.Recorder!;
        recorder.Started += (id, _, edit) => Post(() => OnStarted(id, edit));
        recorder.Level += level => Post(() => { if (_display.IsRecording) _window.PushLevel(level); });
        recorder.Cancelled += () => Post(OnCancelled);
        recorder.Finished += info => Post(() =>
        {
            if (!_display.Finish(info.RecordingId))
                return;
            StopClock();
            if (_deferredUpdate is { } update)
            {
                _deferredUpdate = null;
                ShowUpdate(update);
            }
            else
                ShowWaiting();
        });
        host.ModelDownloadChanged += () => Post(RefreshWaiting);
        host.AsrStateChanged += _ => Post(RefreshWaiting);
        host.Pipeline.Updated += u => Post(() => OnUpdate(u));
        host.Pipeline.Notify += m => Post(() => { if (!_display.IsRecording) ShowNotice(m, error: true); });
        _window.CopyRequested += async () =>
        {
            var text = _copy.Text;
            long generation = _copy.Generation;
            long presentation = _window.PresentationGeneration;
            if (text.Length == 0)
                return;
            try
            {
                await _host.Clipboard.SetTextAsync(text);
                if (_copy.IsCurrent(generation) && _window.IsCurrentResult(presentation)) _window.ConfirmCopied();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                if (_copy.IsCurrent(generation) && _window.IsCurrentResult(presentation))
                    ShowNotice("剪贴板被别的程序占用，请稍后从托盘复制上一次结果", error: true);
            }
        };
    }

    private void Post(Action action) => _ui.BeginInvoke(action);

    private void ShowNotice(string message, bool error)
    {
        _copy.Clear();
        _window.ShowMessage(message, error);
    }

    private void ShowBusy(string message)
    {
        _copy.Clear();
        _window.ShowBusy(message);
    }

    /// <summary>What the capsule says while recordings wait for their text: why, when the speech model is not there yet.</summary>
    private string Recognizing => _host.Config.Current.Llm.UseCodex ? "Codex 转录中"
        : _host.ModelDownloadPercent is { } percent ? $"等语音模型下载完再识别（{percent}%）"
        : _host.Asr?.State == AsrState.Loading ? "等语音模型加载完再识别"
        : _host.Asr?.State == AsrState.Recovering ? _host.Asr.Detail ?? "识别引擎恢复中"
        : _host.Asr?.Engine?.Info is { DirectML: false, GpuDecoder: false } ? "识别中（CPU）"
        : "识别中";

    private void ShowWaiting()
    {
        _waiting = true;
        ShowBusy(Recognizing);
    }

    /// <summary>The download moved on or the model became ready while recordings wait.</summary>
    private void RefreshWaiting()
    {
        if (_display.Pending > 0 && !_display.IsRecording && _waiting)
            ShowBusy(Recognizing);
    }

    private void OnStarted(long recordingId, EditRequest? edit)
    {
        _display.Begin(recordingId);
        _copy.BeginRecording(recordingId);
        _deferredUpdate = null;
        _waiting = false;
        _edit = edit;
        _elapsed.Restart();
        _clock.Start();
        string note = _host.Mic.DeviceName.Length == 0 ? "没有麦克风"
            : _host.ModelDownloadPercent is { } percent ? $"语音模型下载中 {percent}%，说完会排队识别"
            : _host.Asr?.State switch
            {
                AsrState.Loading => "模型加载中，说完会排队识别",
                AsrState.Recovering => _host.Asr.Detail ?? "识别引擎恢复中，说完会排队识别",
                AsrState.Failed => AppStatusPresentation.Describe(SpeechPresentationState.Failed, cpu: false),
                _ => edit is null ? "" : "正在判断选区",
            };
        _window.ShowRecording(note, edit: false);
        if (edit is not null && note == "正在判断选区")
            _ = ShowSelectionAsync(edit);
    }

    /// <summary>While the instruction is spoken: how much is selected, or that nothing is.</summary>
    private async Task ShowSelectionAsync(EditRequest edit)
    {
        Platform.Output.SelectedText selection;
        try
        {
            selection = await edit.Selection;
        }
        catch (Exception)
        {
            return; // cancelled, or failed: the pipeline reports it when the recording ends
        }
        if (!_display.IsRecording || _edit != edit)
            return;
        if (selection.Status == Platform.Output.SelectionStatus.Unavailable)
            _window.SetRecordingNote("没读到选区，按听写输出", warn: false);
        else if (selection.Status == Platform.Output.SelectionStatus.None)
            _window.SetRecordingMode("", edit: false);
        else
            _window.SetRecordingMode($"修改选中的 {selection.Text.Length} 字，说要怎么改", edit: true);
    }

    private void StopClock()
    {
        _clock.Stop();
        _elapsed.Stop();
    }

    private void OnCancelled()
    {
        _copy.Clear();
        _display.Cancel();
        _deferredUpdate = null;
        _waiting = false;
        StopClock();
        _window.HideNow();
    }

    private void OnUpdate(DictationUpdate u)
    {
        if (u.Stage is DictationStage.Done or DictationStage.Failed or DictationStage.Cancelled)
            _display.Complete(u.RecordingId);
        if (!_display.CanDisplay(u.RecordingId))
        {
            // The pipeline can finish synchronously before the recorder's Finished event reaches the dispatcher.
            if (_display.IsCurrent(u.RecordingId))
                _deferredUpdate = u;
            return;
        }
        ShowUpdate(u);
    }

    private void ShowUpdate(DictationUpdate u)
    {
        _copy.Clear();
        _waiting = false;
        switch (u.Stage)
        {
            case DictationStage.Recognizing:
                ShowWaiting();
                break;
            case DictationStage.Polishing:
                ShowBusy("润色中");
                break;
            case DictationStage.Editing:
                ShowBusy("修改中");
                break;
            case DictationStage.Done when u.Display is { } display:
                // An edit: what changed, or the answer, or why nothing changed.
                _copy.SetResult(u.RecordingId, u.Text);
                if (u.Copied)
                    _window.ShowCopied(display, u.Answer ? "" : u.Detail);
                else if (u.Text.Length == 0)
                    ShowNotice(display, error: false);
                else
                    _window.ShowResult(display, u.Detail, canCopy: _copy.Text.Length > 0);
                break;
            case DictationStage.Done:
                _copy.SetResult(u.RecordingId, u.Text);
                if (u.Text.Length == 0 && _host.Mic.DeviceName.Length == 0)
                    ShowNotice("没有麦克风，没录到声音。请在 Windows 声音设置里检查输入设备", error: true);
                else if (u.Unconfirmed)
                    _window.ShowPasted(u.Text, u.Detail);
                else if (u.Copied)
                    _window.ShowCopied(u.Text);
                else
                    _window.ShowResult(u.Text, u.Detail, canCopy: _copy.Text.Length > 0);
                break;
            case DictationStage.Failed:
                ShowNotice(u.Detail.Length > 0 ? u.Detail : "处理失败", error: true);
                break;
            case DictationStage.Cancelled:
                _window.HideNow();
                break;
        }
    }

    /// <summary>A short message in the capsule (e.g. "已复制").</summary>
    public void Show(string message, bool error = false) => Post(() => { if (!_display.IsRecording) ShowNotice(message, error); });
}
