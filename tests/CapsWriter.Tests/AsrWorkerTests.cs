using CapsWriter.Asr;
using CapsWriter.Asr.Decoder;
using System.Buffers.Binary;

namespace CapsWriter.Tests;

public class AsrWorkerTests
{
    private sealed class Engine(Func<SegmentResult> decode) : IAsrEngine
    {
        public int Disposals;
        public int Calls;
        public int DecodeThread;
        public int DisposeThread;
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
        { Calls++; DecodeThread = Environment.CurrentManagedThreadId; cancel.ThrowIfCancellationRequested(); return decode(); }
        public void Warmup() { }
        public void Dispose() { Disposals++; DisposeThread = Environment.CurrentManagedThreadId; }
    }

    private static AsrSession Session(AsrWorker worker)
    {
        var session = worker.StartSession(new());
        session.Append(new float[1600]);
        return session;
    }

    [Fact]
    public async Task RuntimeFailureFailsTheSessionInsteadOfReturningEmptyText()
    {
        using var worker = new AsrWorker(() => new Engine(() => throw new AsrInferenceException("gpu removed")));
        var result = Session(worker).FinishAsync();
        await Assert.ThrowsAsync<AsrInferenceException>(() => result.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(AsrState.Failed, worker.State);
        Assert.Contains("gpu removed", worker.Error);
    }

    [Fact]
    public async Task FailedDecodeFlagIsNotTreatedAsSuccess()
    {
        using var worker = new AsrWorker(() => new Engine(() => new SegmentResult { Decode = new DecodeResult { Failed = true } }));
        await Assert.ThrowsAsync<AsrInferenceException>(() => Session(worker).FinishAsync().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task EmptySilenceIsStillASuccessfulEmptyResult()
    {
        using var worker = new AsrWorker(() => new Engine(() => new SegmentResult()));
        var session = Session(worker);
        var first = session.FinishAsync();
        Assert.Same(first, session.FinishAsync());
        Assert.Equal("", (await first.WaitAsync(TimeSpan.FromSeconds(5))).Text);
        Assert.Throws<InvalidOperationException>(() => session.Append([0f]));
    }

    [Fact]
    public async Task LoadFailureCompletesBothReadyAndRecordingWithErrors()
    {
        using var worker = new AsrWorker(() => throw new InvalidOperationException("load failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.Ready.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<AsrInferenceException>(() => Session(worker).FinishAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(AsrState.Failed, worker.State);
    }

    [Fact]
    public async Task CancelledSessionCannotPublishAResult()
    {
        using var worker = new AsrWorker(() => new Engine(() => new SegmentResult { Text = "should not appear" }));
        var session = Session(worker);
        session.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.FinishAsync());
    }

    [Fact]
    public async Task DisposalWaitsForNativeCallAndReleasesOnItsOwningThread()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var engine = new Engine(() => { entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); return new SegmentResult { Text = "ok" }; });
        var worker = new AsrWorker(() => engine, TimeSpan.FromMilliseconds(10));
        var result = Session(worker).FinishAsync();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var disposing = Task.Run(worker.Dispose);
        await disposing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, engine.Disposals);
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref engine.Disposals) == 1, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, engine.Disposals);
        Assert.Equal(engine.DecodeThread, engine.DisposeThread);
        try { await result; } catch (ObjectDisposedException) { }
        worker.Dispose();
        Assert.Equal(1, engine.Disposals);
    }

    [Fact]
    public async Task ShutdownCancelsInitialBackendLoadingBeforeItCanSpawnAnOrphan()
    {
        using var entered = new ManualResetEventSlim();
        var worker = new AsrWorker(cancellation =>
        {
            entered.Set();
            cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidOperationException("shutdown was not observed");
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        await Task.Run(worker.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.Ready);
    }

    [Fact]
    public async Task PostAfterDisposeFailsPromptlyInsteadOfHanging()
    {
        var worker = new AsrWorker(() => new Engine(() => new SegmentResult()));
        await worker.Ready;
        worker.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Session(worker).FinishAsync().WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task MiddleSegmentFailureDoesNotReturnEarlierPartialText()
    {
        int calls = 0;
        using var worker = new AsrWorker(() => new Engine(() => ++calls == 1 ? new SegmentResult { Text = "第一段" } : throw new AsrInferenceException("second segment")));
        var session = worker.StartSession(new AsrSessionOptions { SegmentSeconds = 1, OverlapSeconds = 0 });
        session.Append(new float[16000 * 3]);
        await Assert.ThrowsAsync<AsrInferenceException>(() => session.FinishAsync().WaitAsync(TimeSpan.FromSeconds(5)));
    }
}

public class AsrSegmentTests
{
    [Theory]
    [InlineData(0)] [InlineData(1600)] [InlineData(30 * 16000)] [InlineData(60 * 16000)]
    [InlineData(68 * 16000 - 1)] [InlineData(68 * 16000)] [InlineData(80 * 16000)] [InlineData(128 * 16000)]
    public void StreamingRandomBlocksMatchWholeClipPlanWithoutLosingSamples(int count)
    {
        var source = Enumerable.Range(0, count).Select(i => (float)i).ToArray();
        var buffer = new SegmentBuffer();
        var actual = new List<AudioSegment>();
        var random = new Random(count);
        for (int at = 0; at < count;)
        {
            int length = Math.Min(count - at, random.Next(1, 65536));
            actual.AddRange(buffer.Append(source.AsSpan(at, length)));
            at += length;
        }
        actual.Add(buffer.TakeFinal());
        var plan = SegmentBuffer.Plan(count);
        Assert.Equal(plan.Count, actual.Count);
        for (int i = 0; i < plan.Count; i++)
        {
            var (start, end) = plan[i];
            Assert.Equal(source.AsSpan(start, end - start).ToArray(), actual[i].Samples);
            Assert.Equal(start, actual[i].Start);
            Assert.Equal(i > 0, actual[i].OverlapsPrevious);
            Assert.Equal(i == plan.Count - 1 ? SegmentCut.Final : SegmentCut.Limit, actual[i].Cut);
        }
        Assert.Equal(count, buffer.TotalSamples);
    }

    [Fact]
    public void PauseCutSegmentsKeepWordsTheSpeakerRepeated()
    {
        var merged = new TranscriptAssembler();
        merged.Add("我们再看一下这个结果");
        merged.Add("这个结果还不错");
        Assert.Equal("我们再看一下这个结果还不错", merged.Text);

        var joined = new TranscriptAssembler();
        joined.Add("我们再看一下这个结果，", overlapsPrevious: false);
        joined.Add("这个结果还不错。", overlapsPrevious: false);
        Assert.Equal("我们再看一下这个结果，这个结果还不错。", joined.Text);

        var latin = new TranscriptAssembler();
        latin.Add("Run it on MI300X.", overlapsPrevious: false);
        latin.Add("Then compare", overlapsPrevious: false);
        Assert.Equal("Run it on MI300X. Then compare", latin.Text);
    }

    [Theory]
    [InlineData(PauseJoin.Keep, "我们讨论土地。供应计划。", "Run it on H100. Then compare.")]
    [InlineData(PauseJoin.Comma, "我们讨论土地，供应计划。", "Run it on H100, Then compare.")]
    [InlineData(PauseJoin.Drop, "我们讨论土地供应计划。", "Run it on H100 Then compare.")]
    public void TheFullStopBeforeAPauseCutFollowsTheJoin(PauseJoin join, string chinese, string english)
    {
        string Joined(params string[] texts)
        {
            var assembler = new TranscriptAssembler();
            foreach (var text in texts) assembler.Add(text, overlapsPrevious: false, join);
            return assembler.Text;
        }
        Assert.Equal(chinese, Joined("我们讨论土地。", "供应计划。"));
        Assert.Equal(english, Joined("Run it on H100.", "Then compare."));
        Assert.Equal("是这样吗？对。", Joined("是这样吗？", "对。"));
        Assert.Equal("等一下...好的。", Joined("等一下...", "好的。"));
    }

    [Fact]
    public async Task SessionLogsEverySegmentAndTheBacklogAtRelease()
    {
        var lines = new List<string>();
        using var worker = new AsrWorker(() => new SlowEngine()) { Log = line => { lock (lines) lines.Add(line); } };
        await worker.Ready;
        var session = worker.StartSession(new AsrSessionOptions { SegmentSeconds = 2, OverlapSeconds = 1 });
        session.Append(new float[16000 * 7]);
        var result = await session.FinishAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, result.Segments);
        lock (lines)
        {
            Assert.Contains(lines, line => line.StartsWith("ASR release: audio 7.0s, backlog ") && line.EndsWith("final 3.0s"));
            Assert.Contains(lines, line => line.StartsWith("ASR segment 1: 0.0-3.0s (Limit), waited ") && line.Contains("prefill 0.10s/40 tokens") && line.Contains("generate 0.20s/7 tokens"));
            Assert.Contains(lines, line => line.StartsWith("ASR segment 2: 2.0-5.0s (Limit)"));
            Assert.Contains(lines, line => line.StartsWith("ASR segment 3: 4.0-7.0s (Final)"));
        }
    }

    private sealed class SlowEngine : IAsrEngine
    {
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
        {
            Thread.Sleep(20);
            return new SegmentResult
            {
                Text = "段", AudioSeconds = audio.Length / 16000.0, EncodeSeconds = 0.05,
                Decode = new DecodeResult { PrefillSeconds = 0.1, PrefillTokens = 40, GenerateSeconds = 0.2, GeneratedTokens = 7 },
            };
        }
        public void Warmup() { }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(0, 0)] [InlineData(-1, 4)] [InlineData(60, -1)] [InlineData(80, 1)] [InlineData(int.MaxValue, int.MaxValue)]
    public void InvalidSegmentationCannotReachNativeOrLoopForever(int segment, int overlap)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SegmentBuffer(segment, overlap));
        Assert.Throws<ArgumentOutOfRangeException>(() => SegmentBuffer.Plan(100, segment, overlap));
    }
}

public class AsrProtocolTests
{
    [Fact]
    public async Task RoundTripPreservesFloatBytesAndRequestIdentity()
    {
        using var stream = new MemoryStream();
        var command = new AsrCommand(1, "generation", 42, "decode", "提示词", "auto", [0, 1, 2, 255]);
        await AsrProtocol.WriteAsync(stream, command, CancellationToken.None);
        stream.Position = 0;
        var decoded = await AsrProtocol.ReadAsync<AsrCommand>(stream, CancellationToken.None);
        Assert.Equal(command.Generation, decoded.Generation);
        Assert.Equal(command.Id, decoded.Id);
        Assert.Equal(command.Audio, decoded.Audio);
    }

    [Theory]
    [InlineData(-1)] [InlineData(0)] [InlineData(AsrProtocol.MaxFrame + 1)]
    public async Task InvalidFrameLengthsAreRejectedBeforeAllocation(int length)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        using var stream = new MemoryStream(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => AsrProtocol.ReadAsync<AsrCommand>(stream, CancellationToken.None));
    }

    [Fact]
    public async Task TruncatedFrameFailsInsteadOfHanging()
    {
        using var stream = new MemoryStream([3, 0, 0, 0, 123]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => AsrProtocol.ReadAsync<AsrCommand>(stream, CancellationToken.None));
    }

    [Fact]
    public async Task ChildRejectsWrongGenerationWithoutRunningInference()
    {
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await AsrProtocol.WriteAsync(input, new AsrHello(1, "new", "unused", new() { ModelDirectory = "unused" }), CancellationToken.None);
        await AsrProtocol.WriteAsync(input, new AsrCommand(1, "old", 1, "decode", Audio: [0, 0, 0, 0]), CancellationToken.None);
        input.Position = 0;
        var engine = new Fake();
        Assert.Equal(3, await AsrChildHost.ServeAsync(input, output, _ => engine));
        Assert.Equal(0, engine.Calls);
        Assert.True(engine.Disposed);
    }

    [Fact]
    public async Task ChildKeepsEveryNativeCallAndDisposalOnOneThread()
    {
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await AsrProtocol.WriteAsync(input, new AsrHello(1, "same", "unused", new() { ModelDirectory = "unused" }), CancellationToken.None);
        await AsrProtocol.WriteAsync(input, new AsrCommand(1, "same", 1, "decode", Audio: new byte[6400]), CancellationToken.None);
        input.Position = 0;
        int creation = 0;
        Fake? engine = null;
        Assert.Equal(0, await AsrChildHost.ServeAsync(input, output, _ => { creation = Environment.CurrentManagedThreadId; return engine = new Fake(); }));
        Assert.Equal(creation, engine!.DecodeThread);
        Assert.Equal(creation, engine.DisposeThread);
        output.Position = 0;
        Assert.Null((await AsrProtocol.ReadAsync<AsrReady>(output, CancellationToken.None)).Error);
        var response = await AsrProtocol.ReadAsync<AsrReply>(output, CancellationToken.None);
        Assert.Equal(1, response.Id);
        Assert.Equal("test", response.Result!.Text);
    }

    [Fact]
    public async Task ChildReportsMalformedAudioAsInputErrorAndKeepsServing()
    {
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await AsrProtocol.WriteAsync(input, new AsrHello(1, "same", "unused", new() { ModelDirectory = "unused" }), CancellationToken.None);
        await AsrProtocol.WriteAsync(input, new AsrCommand(1, "same", 1, "decode", Audio: [1]), CancellationToken.None);
        await AsrProtocol.WriteAsync(input, new AsrCommand(1, "same", 2, "decode", Audio: new byte[6400]), CancellationToken.None);
        input.Position = 0;
        var engine = new Fake();
        Assert.Equal(0, await AsrChildHost.ServeAsync(input, output, _ => engine));
        output.Position = 0;
        await AsrProtocol.ReadAsync<AsrReady>(output, CancellationToken.None);
        Assert.True((await AsrProtocol.ReadAsync<AsrReply>(output, CancellationToken.None)).InvalidRequest);
        Assert.Equal("test", (await AsrProtocol.ReadAsync<AsrReply>(output, CancellationToken.None)).Result!.Text);
        Assert.Equal(1, engine.Calls);
    }

    [Fact]
    public async Task ChildLoadFailureIsExplicitAndNeverReady()
    {
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await AsrProtocol.WriteAsync(input, new AsrHello(1, "same", "unused", new() { ModelDirectory = "unused" }), CancellationToken.None);
        input.Position = 0;
        Assert.Equal(2, await AsrChildHost.ServeAsync(input, output, _ => throw new AsrInferenceException("startup failed")));
        output.Position = 0;
        var ready = await AsrProtocol.ReadAsync<AsrReady>(output, CancellationToken.None);
        Assert.Equal("startup failed", ready.Error);
        Assert.Null(ready.Info);
    }

    private sealed class Fake : IAsrEngine
    {
        public int Calls;
        public bool Disposed;
        public int DecodeThread;
        public int DisposeThread;
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "fake");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
        { Calls++; DecodeThread = Environment.CurrentManagedThreadId; return new() { Text = "test" }; }
        public void Warmup() { }
        public void Dispose() { Disposed = true; DisposeThread = Environment.CurrentManagedThreadId; }
    }
}
