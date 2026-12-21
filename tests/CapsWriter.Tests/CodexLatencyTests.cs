using System.Diagnostics;
using System.Text.Json;
using CapsWriter.Asr;
using CapsWriter.Asr.Decoder;
using CapsWriter.Asr.Voice;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed partial class DictationPipelineTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrestartedThreadIsPrivateMatchingAndSingleUse(bool same)
    {
        var replies = new List<string>();
        int id = 0;
        void Thread(string key) => replies.Add(JsonSerializer.Serialize(new
        {
            id = ++id, result = new { model = "m", reasoningEffort = "low", thread = new { id = key } }
        }));
        void Turn(string threadId)
        {
            replies.Add(JsonSerializer.Serialize(new { id = ++id, result = new { turn = new { id = "t" } } }));
            replies.Add(JsonSerializer.Serialize(new { method = "item/agentMessage/delta", @params = new { threadId, delta = "secret" } }));
            replies.Add(JsonSerializer.Serialize(new
            {
                method = "item/completed", @params = new { threadId, item = new { type = "agentMessage", text = "ok" } }
            }));
            replies.Add(JsonSerializer.Serialize(new
            {
                method = "turn/completed", @params = new { threadId, turn = new { id = "t", status = "completed" } }
            }));
        }
        Thread("initial");
        if (!same) Thread("changed");
        Turn(same ? "initial" : "changed");
        Thread("next");
        Turn("next");
        var sent = new StringWriter();
        var timing = new List<string>();
        var rpc = new CodexRpc(new StringReader(string.Join('\n', replies)), sent, ".", timing.Add);
        var settings = new CodexSettings("m", "low", false);
        await rpc.PrimeAsync(settings, "static", default);
        Assert.DoesNotContain("secret", sent.ToString());
        Assert.DoesNotContain("turn/start", sent.ToString());
        await rpc.AskAsync(settings, new(same ? "static" : "other", "secret", [1]), default);
        await rpc.AskAsync(settings, new("static", "secret"), default);
        var turns = sent.ToString().Split('\n').Where(line => line.Contains("turn/start")).ToArray();
        Assert.Equal(2, turns.Length);
        Assert.Contains(same ? "initial" : "changed", turns[0]);
        Assert.Contains("next", turns[1]);
        Assert.DoesNotContain(timing, s => s.Contains("secret"));
        Assert.Contains(timing, s => s.Contains("firstMs="));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaticPrimeDoesNotIncludePrivateTermsAndCanFailBeforeRelease(bool fail)
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("跑一下", "跑一下"))) { FailPrime = fail };
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        var selection = Selected("") with { Scene = new(SceneKind.Ai, "writer.exe", "private-title", "private-target") };
        var edit = new EditRequest(selection);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, DirectProfile.Default, edit.Selection);
        audio.Append(Sound(900));
        await pipeline.ProcessAsync(Captured(audio, edit));
        Assert.Equal(fail ? 2 : 1, fake.Prepared);
        var prompt = Assert.Single(fake.Primed);
        Assert.Equal(CodexSpeech.Build(null, SpeechMode.Polish, [], SceneKind.Ai).Instructions, prompt);
        Assert.DoesNotContain("private-", prompt);
        Assert.DoesNotContain("ROCm", prompt);
        Assert.True(Assert.Single(fake.Calls).Warm);
        Assert.Equal(["paste:跑一下"], _output.Events);
    }

    private sealed class TestTransport(PendingDecode engine) : IAsrTransport
    {
        public AsrEngineInfo Info => engine.Info;
        public SegmentResult Decode(float[] audio, string? context, string? language, TimeSpan timeout, CancellationToken cancellation) =>
            engine.DecodeSegment(audio, context, language, cancellation);
        public void Dispose() { }
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task InFlightCheckRebuildsTransportOnlyOnHardStop(bool softStop, int expectedStarts)
    {
        int starts = 0;
        using var engine = new PendingDecode();
        using var worker = new AsrWorker(() => new AsrProcessEngine(new QwenAsrOptions { ModelDirectory = "unused" }, (_, _) =>
        {
            Interlocked.Increment(ref starts);
            return new TestTransport(engine);
        }));
        var filter = new DirectVoiceFilter(worker, new() { VoiceFilter = () => new CheckingFilter() });
        filter.Append(Sound(1800));
        using var stop = new CancellationTokenSource();
        using var superseded = new CancellationTokenSource();
        var pending = filter.SelectAsync(new AudioSegment(Sound(1300), 0, SegmentCut.Pause), stop.Token, superseded.Token);
        await engine.Started.Task.WaitAsync(Limit);
        if (softStop)
        {
            superseded.Cancel();
            engine.Continue.Set();
        }
        else
        {
            stop.Cancel();
            Assert.True(SpinWait.SpinUntil(() => engine.Interrupted, Limit));
            engine.Continue.Set();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit));
        await filter.SelectAsync(new AudioSegment(Sound(1800), 0, SegmentCut.Final), default).WaitAsync(Limit);
        Assert.Equal(expectedStarts, starts);
    }

    private sealed class CheckingFilter : IVoiceFilter
    {
        public List<int> Ranges { get; } = [];
        public void Append(ReadOnlySpan<float> samples) { }
        public FilteredAudio Apply(AudioSegment segment)
        {
            Ranges.Add(segment.Samples.Length);
            return new(segment.Samples, false, [new VoiceSuspect(new float[9000])]);
        }
        public VoiceSuspect? NextSuspect() => null;
        public string Describe() => "checking";
    }

    private sealed class PendingDecode : IAsrEngine
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Continue = new();
        public List<int> Lengths { get; } = [];
        public bool Interrupted;
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> samples, string? context, string? language, CancellationToken cancel = default)
        {
            Lengths.Add(samples.Length);
            Started.TrySetResult();
            try { Continue.Wait(Limit, cancel); }
            catch (OperationCanceledException) { Interrupted = true; throw; }
            return new() { Text = samples.Length == 9000 ? "旁人" : "口述" };
        }
        public void Warmup() { }
        public void Dispose() => Continue.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseLetsOneDecodeFinishButAbandonStopsIt(bool abandon)
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("完整口述")));
        using var pipeline = DirectPipeline(fake, false);
        var engine = new PendingDecode();
        var filter = new CheckingFilter();
        using var worker = new AsrWorker(() => engine);
        using var audio = new DirectRecording(worker, new() { VoiceFilter = () => filter }, fake, _store.Current, Early);
        float[] input = [.. FirstClause(), .. Sound(600)];
        audio.Append(input);
        await engine.Started.Task.WaitAsync(Limit);
        var preview = audio.PendingPreview!;
        audio.Finish();
        if (abandon)
        {
            audio.Dispose();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preview.WaitAsync(Limit));
            Assert.True(SpinWait.SpinUntil(() => engine.Interrupted, Limit));
            Assert.Empty(fake.Calls);
            Assert.Empty(_output.Events);
            return;
        }
        var processing = pipeline.ProcessAsync(Captured(audio));
        engine.Continue.Set();
        await processing.WaitAsync(Limit);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preview);
        Assert.False(engine.Interrupted);
        Assert.Equal(2, filter.Ranges.Count);
        Assert.True(filter.Ranges[0] < input.Length);
        Assert.Equal(input.Length, filter.Ranges[1]);
        Assert.Equal([filter.Ranges[0], input.Length, 9000], engine.Lengths);
        Assert.Equal(input.Length, Assert.Single(fake.Calls).Samples);
        Assert.Equal(1, fake.Prepared);
        Assert.Equal(["paste:完整口述"], _output.Events);
    }

    [Theory]
    [InlineData("valid", 1)]
    [InlineData("bad", 2)]
    [InlineData("unchanged", 2)]
    [InlineData("silent", 1)]
    public async Task CombinedEditChecksThePlanAndRequiresSpeech(string mode, int count)
    {
        var fake = new RecordingCodex((_, r, _) => Task.FromResult(r.Audio == null ? FixVlm : JsonSerializer.Serialize(new
        {
            raw = mode == "silent" ? "" : "把 VLM 改成 vLLM",
            edit = JsonSerializer.Deserialize<JsonElement>(mode switch
            {
                "bad" => "{}",
                "unchanged" => """{"mode":"rewrite","text":"用 VLM 跑一下"}""",
                _ => FixVlm
            })
        })));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early with { CombineEdit = true });
        audio.Append(Sound(700));
        Assert.Empty(fake.Calls);
        await pipeline.ProcessAsync(Captured(audio, new(Selected("用 VLM 跑一下"))));
        Assert.Equal(count, fake.Calls.Count);
        Assert.Contains("用 VLM 跑一下", fake.Calls.First().Request.Text);
        if (count == 2) Assert.Contains("feedback", fake.Calls.Last().Request.Text);
        if (mode == "silent") Assert.Empty(_output.Events);
        else Assert.Equal(["replace:用 vLLM 跑一下"], _output.Events);
    }

    [Theory]
    [InlineData("只告诉我开会是星期几，别修改原文。", true)]
    [InlineData("请只回答开会日期，不要改原文。", true)]
    [InlineData("把“只告诉我”换成“通知我”。", false)]
    [InlineData("星期几改成具体日期。", false)]
    public void RecognizesAnExplicitRequestForAnAnswer(string spoken, bool answer)
    {
        var plan = EditRunner.Interpret("周五下午三点开会。", spoken, """{"mode":"answer","text":"星期五。"}""");
        Assert.Equal(answer ? EditVerdict.Ok : EditVerdict.AnsweredInstead, plan.FinalVerdict);
    }

    [Fact]
    public async Task RejectedCombinedReplyGetsOnlyOneCheckedRetry()
    {
        var fake = new RecordingCodex((_, r, _) => Task.FromResult(r.Audio == null ? "{}" :
            """{"raw":"把 VLM 改成 vLLM","edit":null}"""));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early with { CombineEdit = true });
        audio.Append(Sound(900));
        await pipeline.ProcessAsync(Captured(audio, new(Selected("用 VLM 跑一下"))));
        Assert.Equal(2, fake.Calls.Count);
        Assert.Null(fake.Calls.Last().Request.Audio);
        Assert.Contains("feedback", fake.Calls.Last().Request.Text);
        Assert.Empty(_output.Events);
        Assert.Equal(DictationStage.Failed, _updates.Last().Stage);
    }

    [Theory]
    [InlineData(11, "paste:")]
    [InlineData(31, "copy:")]
    public async Task SlowCodexKeepsTheOnlyResultAndStillHonorsLateProtection(int seconds, string action)
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("完整的口述")));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, DirectProfile.Default);
        audio.Append(Sound(900));
        await pipeline.ProcessAsync(Captured(audio) with
        {
            ReleasedAt = Stopwatch.GetTimestamp() - seconds * Stopwatch.Frequency
        });
        Assert.Single(fake.Calls);
        Assert.Equal(0, _local.Calls);
        Assert.Equal([action + "完整的口述"], _output.Events);
        Assert.Single(History);
    }

    [Theory]
    [InlineData(ReplaceOutcome.SelectionChanged)]
    [InlineData(ReplaceOutcome.WindowChanged)]
    [InlineData(ReplaceOutcome.ClipboardChanged)]
    public async Task CombinedEditsRespectTheFinalTargetCheck(ReplaceOutcome changed)
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(
            "{\"raw\":\"把 VLM 改成 vLLM\",\"edit\":" + FixVlm + "}"));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early with { CombineEdit = true });
        audio.Append(Sound(750));
        _output.Replace = changed;
        await pipeline.ProcessAsync(Captured(audio, new(Selected("用 VLM 跑一下"))));
        Assert.Single(fake.Calls);
        if (changed == ReplaceOutcome.ClipboardChanged) Assert.Empty(_output.Events);
        else Assert.Equal(["copy:用 vLLM 跑一下"], _output.Events);
    }

    [Fact]
    public async Task UneditableSelectionIsNeverIncludedWithAudio()
    {
        var fake = new RecordingCodex((_, r, _) => Task.FromResult(r.Audio == null ? FixVlm : Said("把 VLM 改成 vLLM")));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early with { CombineEdit = true });
        audio.Append(Sound(750));
        _output.Replace = ReplaceOutcome.NotEditable;
        await pipeline.ProcessAsync(Captured(audio, new(Selected("用 VLM 跑一下", replaceable: false, note: "终端"))));
        Assert.Equal(2, fake.Calls.Count);
        Assert.DoesNotContain("用 VLM 跑一下", fake.Calls.First().Request.Text);
        Assert.Equal(["copy:用 vLLM 跑一下"], _output.Events);
    }

    [Theory]
    [InlineData(9999, true)]
    [InlineData(10000, false)]
    public async Task OnlyShortUnsegmentedCommandsCanIncludeASelection(int ms, bool combined)
    {
        var fake = new RecordingCodex((_, r, _) => Task.FromResult(r.Audio == null ? FixVlm :
            "{\"raw\":\"把 VLM 改成 vLLM\",\"edit\":" + FixVlm + "}"));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        var edit = new EditRequest(Selected("用 VLM 跑一下"));
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, DirectProfile.Default, edit.Selection);
        audio.ConfirmEdit();
        audio.Append(Sound(ms));
        Assert.Empty(fake.Calls);
        audio.Finish();
        await pipeline.ProcessAsync(Captured(audio, edit) with { Seconds = ms / 1000.0 });
        Assert.Equal(combined ? 1 : 2, fake.Calls.Count);
        Assert.Equal(combined, fake.Calls.First().Request.Text.Contains("用 VLM 跑一下"));
        Assert.DoesNotContain("用 VLM 跑一下", Assert.Single(fake.Primed));
        Assert.Equal(["replace:用 vLLM 跑一下"], _output.Events);
    }

    [Fact]
    public async Task InterruptedPreviewReconnectsOnceForBothEditingSteps()
    {
        var fake = new RecordingCodex(async (n, r, ct) =>
        {
            if (n == 1) await Task.Delay(Timeout.Infinite, ct);
            return r.Audio == null ? FixVlm : Said("把 VLM 改成 vLLM");
        });
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        using var audio = new DirectRecording(worker, new(), fake, _store.Current, Early with { Reconnect = true, CombineEdit = true });
        audio.Append([.. FirstClause(), .. Sound(300)]);
        await fake.Started.Task.WaitAsync(Limit);
        await pipeline.ProcessAsync(Captured(audio, new(Selected("用 VLM 跑一下"))));
        Assert.Equal(2, fake.Prepared);
        Assert.Equal(3, fake.Calls.Count);
        Assert.All(fake.Calls, call => Assert.True(call.Warm));
        Assert.All(fake.Calls.Take(2), c => Assert.DoesNotContain("用 VLM 跑一下", c.Request.Text));
        Assert.Equal(["replace:用 vLLM 跑一下"], _output.Events);
    }
}
