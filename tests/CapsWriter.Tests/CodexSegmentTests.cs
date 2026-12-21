using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;

namespace CapsWriter.Tests;

internal sealed class RecordingCodex(Func<int, CodexRequest, CancellationToken, Task<string>> respond) : ICodexClient
{
    public readonly record struct Call(bool Warm, CodexSettings Settings, CodexRequest Request)
    {
        public int Samples => Request.Audio is { } audio ? (audio.Length - 44) / 2 : 0;
    }
    public readonly ConcurrentQueue<Call> Calls = new();
    public readonly ConcurrentQueue<string> Primed = new();
    public bool FailPrime { get; init; }
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Prepared;
    public bool FailPreparation { get; init; }
    private int _number;

    public Task<IReadOnlyList<CodexModel>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<ICodexSession?> PrepareAsync(CodexSettings settings, CancellationToken ct)
    {
        Interlocked.Increment(ref Prepared);
        if (FailPreparation) throw new IOException("warmup failed");
        return Task.FromResult<ICodexSession?>(new Session(this, settings with { Model = "pinned", AutoUpgrade = false }));
    }

    private sealed class Session(RecordingCodex client, CodexSettings settings) : ICodexSession
    {
        public CodexSettings Settings => settings;
        public Task PrimeAsync(string instructions, CancellationToken ct)
        {
            client.Primed.Enqueue(instructions);
            return client.FailPrime ? Task.FromException(new IOException("thread failed")) : Task.CompletedTask;
        }
        public Task<CodexAnswer> AskAsync(CodexRequest request, CancellationToken ct) =>
            client.CallAsync(true, Settings, request, ct);
        public void Dispose() => client.Closed.TrySetResult();
    }

    public Task<CodexAnswer> AskAsync(CodexSettings settings, CodexRequest request, CancellationToken ct) =>
        CallAsync(false, settings, request, ct);

    private async Task<CodexAnswer> CallAsync(bool warm, CodexSettings settings, CodexRequest request, CancellationToken ct)
    {
        Calls.Enqueue(new(warm, settings, request));
        int n = Interlocked.Increment(ref _number);
        Started.TrySetResult();
        var text = await respond(n, request, ct);
        return new(text, settings.Model, settings.Effort, 12);
    }
}

public sealed partial class DictationPipelineTests
{
    private static readonly DirectProfile Early = new(true, new SegmentationProfile
        { MinSegmentSeconds = 1, MaxSegmentSeconds = 6, PauseSeconds = 0.5, OverlapSeconds = 1 });
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static float[] Sound(int ms) => Enumerable.Repeat(0.05f, 16 * ms).ToArray();
    private static float[] Quiet(int ms) => new float[16 * ms];
    private static float[] FirstClause() => [.. Quiet(250), .. Sound(1300), .. Quiet(700)];
    private static string Said(string raw, string? final = null) => JsonSerializer.Serialize(new { raw, final });

    private RecordingInfo Captured(DirectRecording audio, EditRequest? edit = null) =>
        Recognized("not the microphone") with { Snapshot = _store.Current, Direct = audio, Edit = edit };

    [Fact]
    public async Task ShortSpeechOrAPauseAtReleaseCostsOneRequest()
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("一整句", "一整句。")));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        audio.Append(FirstClause());
        Assert.Null(audio.PendingPreview);
        audio.Finish();
        audio.Append(Sound(300));
        Assert.Null(audio.PendingPreview);
        await pipeline.ProcessAsync(Captured(audio));
        await fake.Closed.Task.WaitAsync(Limit);
        Assert.Equal(1, fake.Prepared);
        Assert.True(Assert.Single(fake.Calls).Warm);
        Assert.Equal(["paste:一整句。"], _output.Events);
    }

    [Fact]
    public async Task OnlyTheTailIsTranscribedAtReleaseAndEveryPrefixIsAvailable()
    {
        var fake = new RecordingCodex((n, _, _) => Task.FromResult(n switch
        {
            1 => Said("先检查 ROCm。"),
            2 => Said("然后跑 16 轮。"),
            _ => Said("别发布。", "检查 ROCm，然后跑 16 轮。别发布。")
        }));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        float[] first = [.. FirstClause(), .. Sound(300)];
        float[] second = [.. Sound(1100), .. Quiet(700), .. Sound(300)];
        audio.Append(first);
        await audio.PendingPreview!.WaitAsync(Limit);
        audio.Append(second);
        await audio.PendingPreview!.WaitAsync(Limit);
        Assert.Empty(_output.Events);
        Assert.Empty(History);
        Assert.Empty(pipeline.RecentResults);
        await pipeline.ProcessAsync(Captured(audio));
        var requests = fake.Calls.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.All(requests, call => Assert.True(call.Warm && call.Settings.Model == "pinned"));
        Assert.Equal(1, fake.Prepared);
        Assert.Equal(first.Length + second.Length, requests.Sum(c => c.Samples));
        Assert.DoesNotContain("final 字段", requests[0].Request.Instructions);
        Assert.Contains("先检查 ROCm", requests[1].Request.Text);
        Assert.Contains("先检查 ROCm", requests[2].Request.Text);
        Assert.Contains("跑 16 轮", requests[2].Request.Text);
        Assert.Contains("整篇", requests[2].Request.Instructions);
        Assert.Equal(["paste:检查 ROCm，然后跑 16 轮。别发布。"], _output.Events);
        Assert.Equal("先检查 ROCm。然后跑 16 轮。别发布。", Assert.Single(History).Asr);
    }

    [Fact]
    public async Task ReleaseSupersedesUnfinishedPartWithoutWaitingOrSendingCommittedAudio()
    {
        var slow = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new RecordingCodex((n, _, ct) =>
        {
            if (n == 2) { pending.SetResult(ct); return slow.Task; }
            return Task.FromResult(n == 1 ? Said("第一句。") : Said("第二句。末尾。"));
        });
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        float[] first = [.. FirstClause(), .. Sound(300)];
        float[] second = [.. Sound(1100), .. Quiet(700), .. Sound(300)];
        audio.Append(first);
        await audio.PendingPreview!.WaitAsync(Limit);
        audio.Append(second);
        var old = audio.PendingPreview!;
        var token = await pending.Task.WaitAsync(Limit);
        try { await pipeline.ProcessAsync(Captured(audio)).WaitAsync(Limit); }
        finally { slow.TrySetResult(Said("过期的内容")); }
        Assert.True(token.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        var calls = fake.Calls.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.False(calls[2].Warm);
        Assert.Equal("pinned", calls[2].Settings.Model);
        Assert.False(calls[2].Settings.AutoUpgrade);
        Assert.Contains("第一句", calls[2].Request.Text);
        Assert.Equal(first.Length + second.Length, calls[0].Samples + calls[2].Samples);
        Assert.True(calls[2].Samples > calls[1].Samples);
        Assert.Equal(["paste:第一句。第二句。末尾。"], _output.Events);
        Assert.Single(History);
    }

    [Fact]
    public async Task RealRepetitionAcrossPauseSurvivesVerbatimMode()
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("I use ROCm.")));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        audio.Append([.. FirstClause(), .. Sound(300)]);
        await audio.PendingPreview!.WaitAsync(Limit);
        await pipeline.ProcessAsync(Captured(audio));
        Assert.Equal(["paste:I use ROCm. I use ROCm."], _output.Events);
        Assert.All(fake.Calls, c => Assert.DoesNotContain("private-", c.Request.Text));
        Assert.False(Assert.Single(History).Polished);
    }

    [Fact]
    public async Task ForcedCutDeduplicatesAndSendsAllWordsInEditExactlyOnce()
    {
        var fake = new RecordingCodex((n, req, _) => Task.FromResult(req.Audio == null ? FixVlm :
            n == 1 ? Said("把 VLM 改成") : Said("改成 vLLM")));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        audio.Append([.. Quiet(250), .. Sound(6100)]);
        await audio.PendingPreview!.WaitAsync(Limit);
        await pipeline.ProcessAsync(Captured(audio, new(Selected("用 VLM 跑一下"))));
        var calls = fake.Calls.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.All(calls.Take(2), c => Assert.DoesNotContain("用 VLM 跑一下", c.Request.Text));
        Assert.Equal(16000 * 735 / 100, calls.Sum(c => c.Samples));
        Assert.Null(calls[2].Request.Audio);
        Assert.True(calls[2].Warm);
        using var edit = JsonDocument.Parse(calls[2].Request.Text);
        Assert.Equal("把 VLM 改成 vLLM", edit.RootElement.GetProperty("instruction").GetString());
        Assert.Equal("pinned", calls[2].Settings.Model);
        Assert.Equal(["replace:用 vLLM 跑一下"], _output.Events);
    }

    [Fact]
    public async Task FailedPreviewCanBeReplacedByFullAudio()
    {
        var fake = new RecordingCodex((n, _, _) => n == 1 ? throw new IOException("preview failed") :
            Task.FromResult(Said("重发全部录音")));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        float[] input = [.. FirstClause(), .. Sound(300)];
        audio.Append(input);
        await Assert.ThrowsAsync<IOException>(() => audio.PendingPreview!);
        await pipeline.ProcessAsync(Captured(audio));
        Assert.Equal(input.Length, fake.Calls.Last().Samples);
        Assert.Equal(["paste:重发全部录音"], _output.Events);
        Assert.Equal(0, _local.Calls);
    }

    [Fact]
    public async Task CodexFinalFailureRecoversTheEntireRecordingWithoutOverlapsOrCachedText()
    {
        var fake = new RecordingCodex((n, _, _) => n == 1 ? Task.FromResult(Said("临时内容")) :
            throw new TimeoutException("Codex 请求超时"));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        var input = Sound(6600);
        audio.Append(input);
        await audio.PendingPreview!.WaitAsync(Limit);
        await pipeline.ProcessAsync(Captured(audio));
        Assert.Equal(input.Length, _local.Samples);
        Assert.Equal(["copy:本机恢复的原文"], _output.Events);
        Assert.Equal("本机恢复的原文", Assert.Single(History).Asr);
        Assert.Contains("超时", Assert.Single(_notes));
    }

    [Fact]
    public async Task CodexOnlyPolishesTheCachedTextIfThereIsNoAudibleTail()
    {
        var fake = new FakeCodex(_ => Said("", "不要发给团队。"));
        using var task = new CodexAudioTask(fake, new());
        const string prefix = "那个，不要发给团队。";
        await task.HearAsync(Quiet(1000), SpeechMode.Verbatim, [], SceneKind.Unknown, "", default, prefix);
        Assert.Empty(fake.Calls);
        var polished = await task.HearAsync([], SpeechMode.Polish, [], SceneKind.Chat, "参考消息", default, prefix);
        var request = Assert.Single(fake.Calls);
        Assert.Null(request.Audio);
        Assert.Contains(prefix, request.Text);
        Assert.Contains("参考消息", request.Text);
        Assert.Contains("聊天消息", request.Instructions);
        Assert.Equal(new SpeechText("", "不要发给团队。"), polished);
    }

    [Fact]
    public async Task CodexBacklogExceedingOneAudioRequestIsTranscribedInOrder()
    {
        var fake = new RecordingCodex((n, _, _) => Task.FromResult(n == 1
            ? Said("跑 ROCm 16 轮。") : Said("不要发布。", "跑 ROCm 16 轮。不要发布。")));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        var samples = Sound(76000);
        audio.Finish();
        audio.Append(samples);
        await pipeline.ProcessAsync(Captured(audio));
        var calls = fake.Calls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, c => Assert.InRange(c.Samples, 1, 68 * 16000));
        Assert.Equal(samples.Length + 16000, calls.Sum(c => c.Samples));
        Assert.Contains("跑 ROCm 16 轮", calls[1].Request.Text);
        Assert.Contains("整篇", calls[1].Request.Instructions);
        Assert.Equal(["paste:跑 ROCm 16 轮。不要发布。"], _output.Events);
        Assert.Single(History);
    }

    [Theory]
    [InlineData("先看 vLLM。", "vLLM 的结果", "先看 vLLM 的结果")]
    [InlineData("Test this", "is fine.", "Test this is fine.")]
    [InlineData("Test ROCm on Tuesday.", "ROCm needs a patch.", "Test ROCm on Tuesday. ROCm needs a patch.")]
    [InlineData("Not 12", "128 items", "Not 12 128 items")]
    public void CodexMatchesTheOverlapOnlyAtWordBoundaries(string previous, string next, string expected) =>
        Assert.Equal(expected, DirectRecording.JoinOverlap(previous, next));

    [Fact]
    public async Task CodexRpcSeparatesThreadsAndUsageWithinTheSameProcess()
    {
        const string data = """
            {"id":1,"result":{"thread":{"id":"a"},"model":"m","reasoningEffort":"low"}}
            {"id":2,"result":{"turn":{"id":"1"}}}
            {"method":"thread/tokenUsage/updated","params":{"threadId":"a","tokenUsage":{"last":{"totalTokens":13,"inputTokens":10,"cachedInputTokens":4,"outputTokens":3}}}}
            {"method":"item/completed","params":{"threadId":"a","item":{"type":"agentMessage","text":"first"}}}
            {"method":"turn/completed","params":{"threadId":"a","turn":{"status":"completed","id":"1"}}}
            {"id":3,"result":{"thread":{"id":"b"},"model":"m","reasoningEffort":"low"}}
            {"id":4,"result":{"turn":{"id":"2"}}}
            {"method":"item/completed","params":{"threadId":"b","item":{"type":"agentMessage","text":"second"}}}
            {"method":"item/completed","params":{"threadId":"a","item":{"type":"agentMessage","text":"late"}}}
            {"method":"turn/completed","params":{"threadId":"b","turn":{"status":"completed","id":"2"}}}
            """;
        var output = new StringWriter();
        var rpc = new CodexRpc(new StringReader(data), output, ".");
        var settings = new CodexSettings("m", "low", false);
        var first = await rpc.AskAsync(settings, new("", "one"), default);
        var second = await rpc.AskAsync(settings, new("", "two"), default);
        Assert.Equal("first", first.Text);
        Assert.Equal(new CodexUsage(10, 4, 3), first.Usage);
        Assert.Equal("second", second.Text);
        Assert.Null(second.Usage);
        Assert.Equal(2, output.ToString().Split('\n').Count(s => s.Contains("thread/start") && s.Contains("\"ephemeral\":true")));
    }

    [Fact]
    public async Task CodexFailedWarmupSkipsSilentInputAndDoesNotPreventNormalRecognition()
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("测试"))) { FailPreparation = true };
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var silence = new DirectRecording(worker, new(), fake, _store.Current, Early);
        silence.Append(Quiet(1500));
        await pipeline.ProcessAsync(Captured(silence));
        Assert.Empty(fake.Calls);
        Assert.Empty(_output.Events);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        audio.Append(Sound(1500));
        await pipeline.ProcessAsync(Captured(audio));
        Assert.False(Assert.Single(fake.Calls).Warm);
        Assert.Equal(["paste:测试"], _output.Events);
        Assert.Equal(0, _local.Calls);
    }

    [Theory]
    [InlineData("改成明天开会，地点照旧。", "会议改到明天，地点照旧。", "会议改到明天，地点照旧。")]
    [InlineData("不对，明天开会。", "明天开会。", "今天开会，不对，明天开会。")]
    public async Task CodexFocusChangeCopiesOnlyTheWholeCheckedResult(string correction, string final, string expected)
    {
        nint target = 10;
        var fake = new RecordingCodex((n, _, _) =>
        {
            if (n == 1) return Task.FromResult(Said("今天开会，"));
            target = 20;
            return Task.FromResult(Said(correction, final));
        });
        using var pipeline = DirectPipeline(fake);
        pipeline.CaptureTarget = () => new(target);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        audio.Append([.. FirstClause(), .. Sound(300)]);
        await audio.PendingPreview!.WaitAsync(Limit);
        await pipeline.ProcessAsync(Captured(audio));
        Assert.Equal(["copy:" + expected], _output.Events);
        Assert.Equal("今天开会，" + correction, Assert.Single(History).Asr);
    }

    private sealed class CodexMic : IAudioSource
    {
        private sealed class Lease(CodexMic source) : IDisposable
        {
            public void Dispose() => source.Released = true;
        }

        public bool Released;
        public event Action<float[], int>? Block;
        public IDisposable Acquire() => new Lease(this);
        public void Play(float[] audio)
        {
            var buffer = new float[audio.Length * 3];
            for (int i = 0; i < buffer.Length; i++) buffer[i] = audio[i / 3];
            Block?.Invoke(buffer, 1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexDefaultWaitsForLongerDictationButStartsSelectedEditsEarly(bool selected)
    {
        var fake = new RecordingCodex((n, req, _) => Task.FromResult(req.Audio is null ? FixVlm :
            selected ? Said(n == 1 ? "把 VLM" : "改成 vLLM") : Said("把 VLM 改成 vLLM")));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        var source = new CodexMic();
        using var recorder = new DictationRecorder(source, worker, () => new RecorderSettings
        {
            BaseDir = _dir, TempDir = _dir, SaveAudio = false, Asr = new(),
            Snapshot = _store.Current, Codex = fake, ThresholdSeconds = 0
        });
        var recorded = new TaskCompletionSource<RecordingInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.Finished += i => recorded.TrySetResult(i);
        recorder.Begin(new EditRequest(Selected(selected ? "用 VLM 跑一下" : "")));
        float[] input = [.. Quiet(250), .. Sound(10300), .. Quiet(700), .. Sound(2000)];
        source.Play(input);
        if (selected) await fake.Started.Task.WaitAsync(Limit);
        long before = Stopwatch.GetTimestamp();
        recorder.Finish();
        long after = Stopwatch.GetTimestamp();
        var info = await recorded.Task.WaitAsync(Limit);
        Assert.InRange(info.ReleasedAt, before, after);
        if (selected) await info.Direct!.PendingPreview!.WaitAsync(Limit);
        else Assert.Empty(fake.Calls);
        await pipeline.ProcessAsync(info);
        Assert.Equal(input.Length, fake.Calls.Sum(c => c.Samples));
        Assert.Equal(selected ? 3 : 1, fake.Calls.Count);
        Assert.Equal(selected ? "replace:用 vLLM 跑一下" : "paste:把 VLM 改成 vLLM", Assert.Single(_output.Events));
    }

    [Fact]
    public async Task CodexLateSelectionReconsidersBufferedSpeechExactlyOnce()
    {
        var fake = new RecordingCodex((n, _, _) => Task.FromResult(Said(n == 1 ? "第一句。" : "第二句。")));
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, new AppConfig(), DirectProfile.Default);
        float[] input = [.. Quiet(250), .. Sound(10300), .. Quiet(700), .. Sound(2000)];
        audio.Append(input);
        Assert.Null(audio.PendingPreview);
        audio.ConfirmEdit();
        audio.Append(Sound(300));
        await audio.PendingPreview!.WaitAsync(Limit);
        audio.ConfirmEdit();
        var transcript = await audio.RecognizeAsync(fake, new(), SpeechMode.Verbatim, [], SceneKind.Unknown, "", default);
        Assert.Equal("第一句。第二句。", transcript.Raw);
        Assert.Equal(input.Length + 4800, fake.Calls.Sum(c => c.Samples));
        Assert.Equal(2, fake.Calls.Count);
    }

    [Fact]
    public async Task CodexRecorderTapDoesNotStartAndCancellationClosesPendingSession()
    {
        var fake = new RecordingCodex(async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return ""; });
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        var source = new CodexMic();
        double threshold = 10;
        using var recorder = new DictationRecorder(source, worker, () => new RecorderSettings
        {
            BaseDir = _dir, TempDir = _dir, SaveAudio = false, Asr = new(),
            Snapshot = _store.Current, Codex = fake, DirectProfile = Early, ThresholdSeconds = threshold
        });
        int finished = 0;
        recorder.Finished += _ => finished++;
        recorder.Begin();
        source.Play(Sound(100));
        await recorder.CancelAndWaitAsync().WaitAsync(Limit);
        Assert.Equal(0, fake.Prepared);
        threshold = 0;
        source.Released = false;
        recorder.Begin();
        source.Play([.. FirstClause(), .. Sound(300)]);
        await fake.Started.Task.WaitAsync(Limit);
        await recorder.CancelAndWaitAsync().WaitAsync(Limit);
        await fake.Closed.Task.WaitAsync(Limit);
        Assert.True(source.Released);
        Assert.Equal(1, fake.Prepared);
        Assert.Equal(0, finished);
        Assert.Empty(_output.Events);
        Assert.Empty(History);
    }

    [Fact]
    public async Task SwitchingServiceRevokesTheLivePreviewAndPreventsAnyDelivery()
    {
        var fake = new RecordingCodex(async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return ""; });
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early);
        audio.Append([.. FirstClause(), .. Sound(300)]);
        var info = Captured(audio);
        await fake.Started.Task.WaitAsync(Limit);
        _store.Update(c => c.Llm.UseCodex = false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => audio.PendingPreview!.WaitAsync(Limit));
        await pipeline.ProcessAsync(info);
        Assert.Single(fake.Calls);
        Assert.Empty(_output.Events);
        Assert.Empty(History);
        Assert.Equal(0, _local.Calls);
    }
}
