using CapsWriter.Asr;
using CapsWriter.Asr.Decoder;

namespace CapsWriter.Tests;

public class AsrRecoveryTests
{
    private static readonly QwenAsrOptions Options = new() { ModelDirectory = "unused" };
    private sealed class Transport(Func<SegmentResult> decode) : IAsrTransport
    {
        public int Disposals;
        public Exception? StopFailure;
        public readonly List<float[]> Audio = [];
        public AsrEngineInfo Info => new(true, true, "test");
        public SegmentResult Decode(float[] audio, string? context, string? language, TimeSpan timeout, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Audio.Add(audio.ToArray());
            Assert.InRange(timeout.TotalSeconds, 0.001, 360);
            return decode();
        }
        public void Dispose() { Disposals++; if (StopFailure is { } failure) throw failure; }
    }
    private static SegmentResult Good() => new() { Text = "成功" };
    private static SegmentResult Broken() => throw new AsrInferenceException("device removed");

    [Fact]
    public void PolicyAllowsOneGpuRebuildThenStickyCpu()
    {
        var policy = new AsrRecoveryPolicy(true);
        Assert.Equal(AsrBackendMode.Gpu, policy.Mode);
        Assert.False(policy.GpuRebuildUsed);
        Assert.True(policy.TryRecover());
        Assert.True(policy.GpuRebuildUsed);
        Assert.Equal(AsrBackendMode.Gpu, policy.Mode);
        Assert.True(policy.TryRecover());
        Assert.Equal(AsrBackendMode.Cpu, policy.Mode);
        Assert.False(policy.TryRecover());
        Assert.False(new AsrRecoveryPolicy(false).TryRecover());
    }

    [Fact]
    public void FailedSegmentIsRetainedAndGpuIsRebuiltBeforeCpu()
    {
        var children = new[] { new Transport(Broken), new Transport(Broken), new Transport(Good) };
        var modes = new List<bool>();
        var recovery = new List<string?>();
        using (var engine = new AsrProcessEngine(Options, (o, _) =>
        {
            modes.Add(o.UseDirectML || o.UseGpuDecoder);
            return children[modes.Count - 1];
        }, recovery: recovery.Add))
        {
            float[] samples = [0.1f, 0.2f, 0.3f];
            Assert.Equal("成功", engine.DecodeSegment(samples, "hint", "auto").Text);
            Assert.Equal("成功", engine.DecodeSegment(samples, "hint", "auto").Text);
            Assert.Equal([true, true, false], modes);
            foreach (var child in children) Assert.Equal(samples, child.Audio[0]);
            Assert.Equal(2, recovery.Count(r => r is not null));
        }
        Assert.All(children, c => Assert.Equal(1, c.Disposals));
    }

    [Fact]
    public void LaterGpuFaultAfterSuccessfulRebuildGoesStraightToCpu()
    {
        int recoveredCalls = 0;
        var children = new Queue<IAsrTransport>([
            new Transport(Broken), new Transport(() => ++recoveredCalls == 1 ? Good() : Broken()), new Transport(Good)]);
        var modes = new List<bool>();
        using var engine = new AsrProcessEngine(Options, (o, _) => { modes.Add(o.UseGpuDecoder); return children.Dequeue(); });
        engine.DecodeSegment([0f], "", "auto");
        engine.DecodeSegment([0f], "", "auto");
        Assert.Equal([true, true, false], modes);
    }

    [Fact]
    public void StartupFailureUsesTheSameBoundedRecoveryBudget()
    {
        var modes = new List<bool>();
        using var engine = new AsrProcessEngine(Options, (o, timeout) =>
        {
            Assert.InRange(timeout.TotalSeconds, 0.001, 120);
            modes.Add(o.UseGpuDecoder);
            if (o.UseGpuDecoder) throw new IOException("worker exited");
            return new Transport(Good);
        });
        Assert.Equal([true, true, false], modes);
        Assert.Equal("成功", engine.DecodeSegment([0f], "", "auto").Text);
    }

    [Fact]
    public void CpuFailureIsFinalAndDoesNotRestartGpu()
    {
        int starts = 0;
        using var engine = new AsrProcessEngine(Options, (_, _) => { starts++; return new Transport(Broken); });
        Assert.Throws<AsrInferenceException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Equal(3, starts);
    }

    [Fact]
    public void CpuOnlyStartupFailureDoesNotRetry()
    {
        int starts = 0;
        Assert.Throws<IOException>(() => new AsrProcessEngine(Options with { UseDirectML = false, UseGpuDecoder = false }, (_, _) =>
        { starts++; throw new IOException("cpu failed"); }));
        Assert.Equal(1, starts);
    }

    [Fact]
    public void InvalidRequestDoesNotConsumeRecoveryOrRestart()
    {
        int starts = 0;
        using var engine = new AsrProcessEngine(Options, (_, _) => { starts++; return new Transport(() => throw new ArgumentException("bad shape")); });
        Assert.Throws<ArgumentException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Equal(1, starts);
    }

    [Fact]
    public void ValidRequestAfterRejectedInputUsesTheSameHealthyTransport()
    {
        int calls = 0, starts = 0;
        var child = new Transport(() => ++calls == 1 ? throw new AsrInputException("bad hint") : Good());
        using var engine = new AsrProcessEngine(Options, (_, _) => { starts++; return child; });
        Assert.Throws<AsrInputException>(() => engine.DecodeSegment([0f], "oversized hint", "auto"));
        Assert.Equal("成功", engine.DecodeSegment([0f], "", "auto").Text);
        Assert.Equal(1, starts);
        Assert.Equal(0, child.Disposals);
    }

    [Fact]
    public void CancellationDoesNotRetryAndNextRequestCanStartFreshChild()
    {
        int starts = 0;
        using var engine = new AsrProcessEngine(Options, (_, _) => ++starts == 1 ? new Transport(() => throw new OperationCanceledException()) : new Transport(Good));
        Assert.Throws<OperationCanceledException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Equal("成功", engine.DecodeSegment([0f], "", "auto").Text);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task CancellingGpuRebuildFreesWorkerForTheNextRecording()
    {
        using var rebuilding = new ManualResetEventSlim();
        int starts = 0;
        var modes = new List<bool>();
        using var worker = new AsrWorker(() => new AsrProcessEngine(Options, (options, timeout, cancellation) =>
        {
            modes.Add(options.UseGpuDecoder);
            int number = ++starts;
            if (number == 2)
            {
                rebuilding.Set();
                cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                cancellation.ThrowIfCancellationRequested();
                throw new TimeoutException("test cancellation was not observed");
            }
            return new Transport(number == 1 ? Broken : Good);
        }));
        var first = worker.StartSession(new());
        first.Append(new float[1600]);
        var pending = first.FinishAsync();
        Assert.True(rebuilding.Wait(TimeSpan.FromSeconds(5)));
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var second = worker.StartSession(new());
        second.Append(new float[1600]);
        Assert.Equal("成功", (await second.FinishAsync().WaitAsync(TimeSpan.FromSeconds(2))).Text);
        Assert.Equal([true, true, true], modes);
        Assert.Equal(3, starts);
    }

    [Fact]
    public void DecodeFailureFlagNeverBecomesEmptySuccess()
    {
        using var engine = new AsrProcessEngine(Options with { UseDirectML = false, UseGpuDecoder = false },
            (_, _) => new Transport(() => new SegmentResult { Decode = new DecodeResult { Failed = true } }));
        Assert.Throws<AsrInferenceException>(() => engine.DecodeSegment([0f], "", "auto"));
    }

    [Fact]
    public void TeardownFailureBlocksAllReplacementModelsIncludingLaterRecordings()
    {
        int starts = 0;
        var child = new Transport(Broken) { StopFailure = new IOException("cannot confirm process exit") };
        using var engine = new AsrProcessEngine(Options, (_, _) => { starts++; return child; });
        var error = Assert.Throws<AsrTeardownException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Contains("停止自动恢复", error.Message);
        Assert.Throws<AsrTeardownException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Equal(1, starts);
        Assert.Equal(1, child.Disposals);
    }

    [Fact]
    public void TransportReportedTeardownFailureIsNeverTreatedAsRecoverableGpuError()
    {
        int starts = 0;
        var child = new Transport(() => throw new AsrTeardownException("worker is still alive"));
        using var engine = new AsrProcessEngine(Options, (_, _) => { starts++; return child; });
        Assert.Throws<AsrTeardownException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Throws<AsrTeardownException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Equal(1, starts);
    }

    [Fact]
    public void InvalidAudioNeverReachesTheChildOrConsumesRecovery()
    {
        var child = new Transport(Good);
        using var engine = new AsrProcessEngine(Options, (_, _) => child);
        Assert.Throws<AsrInputException>(() => engine.DecodeSegment([], "", "auto"));
        Assert.Throws<AsrInputException>(() => engine.DecodeSegment([float.NaN], "", "auto"));
        Assert.Throws<AsrInputException>(() => engine.DecodeSegment([float.PositiveInfinity], "", "auto"));
        Assert.Throws<AsrInputException>(() => engine.DecodeSegment(new float[80 * 16000 + 1], "", "auto"));
        Assert.Empty(child.Audio);
    }

    [Fact]
    public void DisposedSupervisorCannotStartAnotherChild()
    {
        int starts = 0;
        var child = new Transport(Good);
        var engine = new AsrProcessEngine(Options, (_, _) => { starts++; return child; });
        engine.Dispose();
        engine.Dispose();
        Assert.Throws<ObjectDisposedException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Equal(1, starts);
        Assert.Equal(1, child.Disposals);
    }

    private sealed class Clock : TimeProvider
    {
        public long Tick;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Tick;
    }

    [Fact]
    public void RecoveryCannotRefreshTheOverallDeadline()
    {
        var time = new Clock();
        int starts = 0;
        using var engine = new AsrProcessEngine(Options, (_, _) =>
        {
            starts++;
            return new Transport(() => { time.Tick += 601; throw new TimeoutException(); });
        }, time: time);
        Assert.Throws<TimeoutException>(() => engine.DecodeSegment([0f], "", "auto"));
        Assert.Equal(1, starts);
    }
}

public class DecodeLimitsTests
{
    [Theory]
    [InlineData(0, 2048, 2048, 2, 0)]
    [InlineData(1, 0, 2048, 2, 2)]
    [InlineData(1, 2048, 0, 2, 2)]
    [InlineData(1, 2048, 2048, 0, 0)]
    public void InvalidNativeDimensionsAreRejected(int total, int context, int batch, int embedding, int values)
        => Assert.Throws<ArgumentOutOfRangeException>(() => DecodeLimits.GenerationBudget(total, context, batch, embedding, values));

    [Fact]
    public void RequiresExactEmbeddingShape()
        => Assert.Throws<ArgumentException>(() => DecodeLimits.GenerationBudget(5, 2048, 2048, 2, 9));

    [Theory]
    [InlineData(1537, 2048, 2048)]
    [InlineData(513, 2048, 512)]
    public void RejectsBatchOrReservedContextOverflow(int total, int context, int batch)
        => Assert.Throws<AsrInputException>(() => DecodeLimits.GenerationBudget(total, context, batch, 2, total * 2));

    [Theory]
    [InlineData(1535)]
    [InlineData(1536)]
    public void PermitsTheExactContextBoundary(int total)
        => Assert.Equal(512, DecodeLimits.GenerationBudget(total, 2048, 2048, 2, total * 2));
}
