using CapsWriter.Asr;
using CapsWriter.Platform.Audio;

namespace CapsWriter.Tests;

public sealed class PracticeRecorderLifecycleTests
{
    private sealed class Audio : IAudioSource
    {
        public event Action<float[], int>? Block;
        public int Leases;
        private sealed class Lease(Audio owner) : IDisposable { public void Dispose() => Interlocked.Decrement(ref owner.Leases); }
        public IDisposable Acquire() { Interlocked.Increment(ref Leases); return new Lease(this); }
        public void Push() => Block?.Invoke(Enumerable.Repeat(0.05f, 48000).ToArray(), 1);
    }

    private sealed class Engine : IAsrEngine
    {
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default) => new();
        public void Warmup() { }
        public void Dispose() { }
    }

    private static DictationRecorder Create(Audio source, AsrWorker worker) => new(source, worker, () => new RecorderSettings
    {
        SaveAudio = false,
        BaseDir = Path.GetTempPath(),
        TempDir = Path.GetTempPath(),
        Asr = new(),
    });

    [Fact]
    public async Task CancellationAcknowledgementDrainsTheTailRecordingAndItsLease()
    {
        using var worker = new AsrWorker(() => new Engine());
        var source = new Audio();
        using var recorder = Create(source, worker);
        int finished = 0;
        recorder.Finished += _ => Interlocked.Increment(ref finished);
        recorder.Begin();
        recorder.Finish();
        await recorder.CancelAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(recorder.IsRecording);
        Assert.Equal(0, source.Leases);
        await Task.Delay(350);
        Assert.Equal(0, Volatile.Read(ref finished));
    }

    [Fact]
    public async Task AcknowledgementWaitsUntilAnAlreadyFinalizedRecordingWasHandedOff()
    {
        using var worker = new AsrWorker(() => new Engine());
        using var release = new ManualResetEventSlim();
        var source = new Audio();
        using var recorder = Create(source, worker);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool handedOff = false;
        recorder.Finished += _ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            handedOff = true;
        };
        recorder.Begin();
        recorder.Finish();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cancellation = recorder.CancelAndWaitAsync();
        Assert.False(cancellation.IsCompleted);
        release.Set();
        await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(handedOff);
        Assert.Equal(0, source.Leases);
    }

    [Fact]
    public async Task CancellationAfterDisposalDoesNotHang()
    {
        using var worker = new AsrWorker(() => new Engine());
        var recorder = Create(new Audio(), worker);
        recorder.Dispose();
        await recorder.CancelAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class BlockingEngine : IAsrEngine
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
        {
            Entered.TrySetResult();
            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            if (cancel.IsCancellationRequested) Cancelled.TrySetResult();
            cancel.ThrowIfCancellationRequested();
            return new();
        }
        public void Warmup() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task AFinishedRecordingCanCancelItsRecognitionWithoutDisposingTheSharedWorker()
    {
        var engine = new BlockingEngine();
        using var worker = new AsrWorker(() => engine);
        var source = new Audio();
        using var recorder = Create(source, worker);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<RecordingInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.Started += (_, _, _) => started.TrySetResult();
        recorder.Finished += info => finished.TrySetResult(info);
        recorder.Begin();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        source.Push();
        recorder.Finish();
        var recording = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await engine.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(recording.CancelRecognition);
        recording.CancelRecognition();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recording.Recognition);
        await engine.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AsrState.Ready, worker.State);
        Assert.Equal(0, source.Leases);
    }
}
