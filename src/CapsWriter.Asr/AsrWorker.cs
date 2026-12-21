using System.Collections.Concurrent;
using System.Diagnostics;

namespace CapsWriter.Asr;

public enum AsrState { Loading, Ready, Failed, Recovering }

public sealed record AsrSessionOptions
{
    public string Context { get; init; } = "";
    public string Language { get; init; } = "auto";
    public double ContextMinSeconds { get; init; } = 2.0;
    public bool ConvertNumbers { get; init; } = true;
    public bool AdjustSpacing { get; init; } = true;
    public int SegmentSeconds { get; init; } = 60;
    public int OverlapSeconds { get; init; } = 4;
    /// <summary>How the recording is cut; null cuts fixed windows of <see cref="SegmentSeconds"/>.</summary>
    public SegmentationProfile? Segmentation { get; init; }
    public bool IsFile { get; init; }
    /// <summary>Creates the filter that takes other people's speech out of one recording; null recognizes it as it is.</summary>
    public Func<Voice.IVoiceFilter?>? VoiceFilter { get; init; }
}

public sealed record AsrSessionResult
{
    public required string Text { get; init; }
    public required string RawText { get; init; }
    public double AudioSeconds { get; init; }
    public double LatencySeconds { get; init; }
    public int Segments { get; init; }
}

/// <summary>Serializes recognition and releases the engine on the same thread that runs it.</summary>
public sealed class AsrWorker : IDisposable
{
    private sealed record Job(Action Run, Action<Exception> Fail);
    private readonly BlockingCollection<Job> _dictation = new();
    private readonly BlockingCollection<Job> _files = new();
    private readonly Thread _thread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<CancellationToken, IAsrEngine> _load;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lifecycle = new();
    private readonly TimeSpan _shutdownWait;
    private IAsrEngine? _engine;
    private volatile bool _disposed;
    private Exception? _loadError;

    public AsrState State { get; private set; } = AsrState.Loading;
    public string? Error { get; private set; }
    public string? Detail { get; private set; }
    public IAsrEngine? Engine => _engine;
    public Task Ready => _ready.Task;
    public event Action<AsrState>? StateChanged;
    public Action<string>? Log { get; set; }

    public AsrWorker(Func<IAsrEngine> load, TimeSpan? shutdownWait = null)
        : this(_ => load(), shutdownWait) { }

    public AsrWorker(Func<CancellationToken, IAsrEngine> load, TimeSpan? shutdownWait = null)
    {
        _shutdownWait = shutdownWait ?? TimeSpan.FromSeconds(10);
        _load = load;
        _thread = new Thread(Run) { IsBackground = true, Name = "asr-worker" };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            try
            {
                var watch = Stopwatch.StartNew();
                _engine = _load(_stop.Token);
                Log?.Invoke($"Speech model ready in {watch.Elapsed.TotalSeconds:F1}s ({_engine.Info})");
                SetRecovery(null);
                _ready.TrySetResult();
            }
            catch (Exception ex)
            {
                lock (_lifecycle)
                    _loadError = ex;
                Error = ex.Message;
                if (!_disposed) SetState(AsrState.Failed);
                _ready.TrySetException(ex);
            }
            var queues = new[] { _dictation, _files };
            while (!_disposed)
            {
                Job? job;
                try
                {
                    if (!_dictation.TryTake(out job) && BlockingCollection<Job>.TakeFromAny(queues, out job) < 0) break;
                }
                catch (ArgumentException) when (_disposed) { break; }
                if (job is null)
                    continue;
                try
                {
                    if (_loadError is { } failed)
                        throw new AsrInferenceException("语音模型没有加载成功", failed);
                    job.Run();
                }
                catch (Exception ex)
                {
                    if (!_disposed && ex is not OperationCanceledException)
                    {
                        Error = ex.Message;
                        Detail = null;
                        SetState(AsrState.Failed);
                    }
                    Log?.Invoke($"Recognition job failed: {ex}");
                    job.Fail(ex);
                }
            }
        }
        finally
        {
            try { _engine?.Dispose(); }
            catch (Exception ex) { Log?.Invoke($"ASR engine disposal failed: {ex.Message}"); }
            var stopped = new ObjectDisposedException(nameof(AsrWorker));
            while (_dictation.TryTake(out var job)) job.Fail(stopped);
            while (_files.TryTake(out var job)) job.Fail(stopped);
            _ready.TrySetException(stopped);
            _dictation.Dispose();
            _files.Dispose();
        }
    }

    public void SetRecovery(string? detail)
    {
        Detail = detail;
        if (detail is null) Error = null;
        SetState(detail is null ? AsrState.Ready : AsrState.Recovering);
    }

    private void SetState(AsrState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    internal void Post(Action run, bool isFile, Action<Exception> fail)
    {
        lock (_lifecycle)
        {
            if (_disposed)
            {
                fail(new ObjectDisposedException(nameof(AsrWorker)));
                return;
            }
            (isFile ? _files : _dictation).Add(new Job(run, fail));
        }
    }

    internal IAsrEngine RequireEngine() => _engine ?? throw new AsrInferenceException(Error ?? "语音模型没有加载成功");
    public AsrSession StartSession(AsrSessionOptions options) => new(this, options);

    public void WarmupIfIdle(TimeSpan idle)
    {
        if (_engine is { } e && DateTime.UtcNow - e.LastUsedUtc > idle)
            Post(() => RequireEngine().Warmup(), false, ex => Log?.Invoke($"ASR warmup failed: {ex.Message}"));
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            _dictation.CompleteAdding();
            _files.CompleteAdding();
        }
        _stop.Cancel();
        if (_engine is IInterruptibleAsrEngine remote) remote.Interrupt();
        // Native engine disposal belongs to Run.finally, even when an in-process diagnostic call is slow.
        if (Thread.CurrentThread != _thread)
            _thread.Join(_shutdownWait);
    }
}
