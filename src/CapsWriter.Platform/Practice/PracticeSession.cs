using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Practice;

/// <summary>Real recognition and editing with an isolated document, configuration and scratch history.</summary>
public sealed class PracticeSession : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly AsrWorker _asr;
    private readonly bool _ownsAsr;
    private readonly DictationRecorder _recorder;
    private readonly DictationPipeline _pipeline;
    private readonly PracticeTextOutput _output;
    private CancellationTokenSource? _run;
    private TaskCompletionSource _completion = Completed();
    private DictationUpdate? _terminal;
    private bool _disposed, _busy;
    private Task? _disposeTask;

    public PracticeDocument Document { get; } = new();
    internal DirectProfile DirectProfile { get; init; } = DirectProfile.Default;
    internal DictationScene? ReplayScene { get; init; }
    internal Action<string>? PipelineLog { init => _pipeline.Log = value; }
    public string ResultText => _output.ResultText;
    public string ScratchDirectory { get; }
    public Task Ready => _asr.Ready;
    public Task Completion { get { lock (_gate) return _completion.Task; } }
    public bool IsBusy { get { lock (_gate) return _busy; } }
    public bool IsRecording => _recorder.IsRecording;
    public event Action<DictationUpdate>? Updated;
    public event Action<float>? Level;

    public PracticeSession(IAudioSource microphone, AsrWorker asr, AppConfig config, LlmRunner runner, string scratchDirectory, bool ownsAsr = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchDirectory);
        _asr = asr;
        _ownsAsr = ownsAsr;
        ScratchDirectory = Path.Combine(Path.GetFullPath(scratchDirectory), "practice-" + Guid.NewGuid().ToString("N"));
        var practice = ConfigStore.Clone(config);
        practice.General.SaveAudio = false;
        practice.Advanced.UdpBroadcast = false;
        practice.Advanced.UdpControl = false;
        practice.Llm.HistoryPreload = 0;
        var settings = ConfigStore.Transient(practice);
        var processor = new TextProcessor();
        processor.Update(practice.Hotwords);
        _output = new PracticeTextOutput(Document);
        _pipeline = new DictationPipeline(settings, processor, _output, runner,
            new DictationHistory(Path.Combine(ScratchDirectory, "history"), "PRACTICE"), ScratchDirectory)
        {
            ForegroundAppName = () => "CapsWriter-Practice",
            ForegroundTitle = () => "",
            // Zero native handles ensure FocusGatedOutput never consults the desktop for a destination.
            ProbeFocus = () => new FocusResult(FocusKind.TextField, "练习区", new FocusFacts { App = "CapsWriter-Practice" }),
        };
        _recorder = new DictationRecorder(microphone, asr, () => new RecorderSettings
        {
            Snapshot = settings.Current,
            Codex = runner.Client.Codex,
            CandidateContext = _pipeline.CandidateContext,
            DirectProfile = DirectProfile,
            ThresholdSeconds = practice.Hotkeys.ThresholdSeconds,
            SaveAudio = false,
            BaseDir = ScratchDirectory,
            TempDir = ScratchDirectory,
            Asr = AsrOptionsFactory.From(practice, isFile: false),
        });
        _recorder.Started += (_, _, _) => Publish(new DictationUpdate(DictationStage.Recording));
        _recorder.Level += value => { if (IsCurrent()) Level?.Invoke(value); };
        _recorder.Cancelled += RecordingCancelled;
        _recorder.Finished += RecordingFinished;
        _pipeline.Updated += Publish;
    }

    private static TaskCompletionSource Completed()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        result.SetResult();
        return result;
    }

    public void Begin(bool edit = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_busy) throw new InvalidOperationException("练习正在处理中");
            if (edit && Document.SelectionLength == 0) throw new InvalidOperationException("请先选中练习区中的文字");
            _run?.Dispose();
            _run = new CancellationTokenSource();
            _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _terminal = null;
            _busy = true;
            var selection = _output.Begin();
            if (ReplayScene != null) selection = selection with { Scene = ReplayScene };
            try { _recorder.Begin(edit || ReplayScene != null ? new EditRequest(selection) : null); }
            catch
            {
                _recorder.Cancel();
                _output.Cancel();
                _run.Cancel();
                _busy = false;
                _completion.TrySetResult();
                throw;
            }
        }
    }

    public void Finish() { lock (_gate) if (!_disposed && _busy) _recorder.Finish(); }

    private bool IsCurrent() { lock (_gate) return !_disposed && _busy && _run?.IsCancellationRequested == false; }

    private void Publish(DictationUpdate update)
    {
        lock (_gate)
            if (!_disposed && _busy && _run?.IsCancellationRequested == false)
            {
                if (update.Stage is DictationStage.Done or DictationStage.Cancelled or DictationStage.Failed)
                    _terminal = update;
                else
                    Updated?.Invoke(update);
            }
    }

    private void RecordingCancelled()
    {
        lock (_gate)
        {
            _busy = false;
            try
            {
                if (!_disposed && _run?.IsCancellationRequested == false)
                    Updated?.Invoke(new DictationUpdate(DictationStage.Cancelled));
            }
            finally { _completion.TrySetResult(); }
        }
    }

    private void RecordingFinished(RecordingInfo info)
    {
        CancellationToken token;
        lock (_gate) token = _run?.Token ?? new CancellationToken(true);
        _ = ProcessAsync(info, token);
    }

    private async Task ProcessAsync(RecordingInfo info, CancellationToken token)
    {
        try { await _pipeline.ProcessAsync(info, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
            {
                _busy = false;
                try
                {
                    if (!_disposed && !token.IsCancellationRequested && _terminal is not null)
                        Updated?.Invoke(_terminal);
                }
                finally { _completion.TrySetResult(); }
            }
        }
    }

    public async Task CancelAsync()
    {
        Task completion;
        lock (_gate)
        {
            _output.Cancel();
            _run?.Cancel();
            _pipeline.Stop();
            _recorder.Cancel();
            completion = _completion.Task;
        }
        await completion.ConfigureAwait(false);
        await _pipeline.WaitForIdleAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            return new ValueTask(_disposeTask ??= Task.Run(DisposeCoreAsync));
        }
    }

    private async Task DisposeCoreAsync()
    {
        await CancelAsync().ConfigureAwait(false);
        _recorder.Dispose();
        _pipeline.Dispose();
        _run?.Dispose();
        if (_ownsAsr) await Task.Run(_asr.Dispose).ConfigureAwait(false);
        if (Directory.Exists(ScratchDirectory))
            Directory.Delete(ScratchDirectory, recursive: true);
    }
}
