using CapsWriter.Asr;
using CapsWriter.Core.Llm;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class CodexStandbyTests
{
    [Fact]
    public async Task StandbyRechecksLoginWithoutStartingAThread()
    {
        var output = new StringWriter();
        var rpc = new CodexRpc(new StringReader("""
            {"id":1,"result":{"account":{"type":"chatgpt"}}}
            {"id":2,"result":{"account":null}}
            """), output, ".");
        await rpc.CheckLoginAsync(default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.CheckLoginAsync(default));
        string[] calls = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, calls.Length);
        Assert.All(calls, call =>
        {
            Assert.Contains("account/read", call);
            Assert.DoesNotContain("thread/start", call);
            Assert.DoesNotContain("turn/start", call);
        });
    }
}

public sealed partial class DictationPipelineTests
{
    private DirectRecording CandidateRecording(AsrWorker worker, DictationPipeline pipeline,
        RecordingCodex fake, EditRequest? edit = null, DirectProfile? profile = null) =>
        new(worker, new(), fake, _store.Current, profile ?? DirectProfile.Default with { RaceFinal = false },
            edit?.Selection, pipeline.CandidateContext);

    private static async Task StartCandidate(DirectRecording recording, RecordingCodex client)
    {
        recording.Append([.. Quiet(200), .. Sound(800)]);
        await recording.Preparation!.WaitAsync(Limit);
        recording.Append(Quiet(200));
        await client.Started.Task.WaitAsync(Limit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexCandidateIsPrivateAndReusedEvenInFlight(bool edit)
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new RecordingCodex((_, _, ct) => reply.Task.WaitAsync(ct));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        var request = new EditRequest(Selected(edit ? "用 VLM 跑一下" : "") with { Window = 0 });
        using var recording = CandidateRecording(worker, pipeline, fake, request);
        await StartCandidate(recording, fake);
        Assert.Empty(_output.Events);
        Assert.Empty(History);
        Assert.Empty(pipeline.RecentResults);
        Assert.All(fake.Primed, i => Assert.DoesNotContain("private-note", i));
        Assert.Equal(edit, fake.Calls.Single().Request.Text.Contains("用 VLM 跑一下"));
        recording.Finish();
        recording.Append(Quiet(80));
        var processing = pipeline.ProcessAsync(Captured(recording, request));
        reply.SetResult(edit ? "{\"raw\":\"把 VLM 改成 vLLM\",\"edit\":" + FixVlm + "}" : Said("准确", "准确。"));
        await processing.WaitAsync(Limit);
        Assert.Single(fake.Calls);
        Assert.Equal([edit ? "replace:用 vLLM 跑一下" : "paste:准确。"], _output.Events);
    }

    [Theory]
    [InlineData("tail")]
    [InlineData("context")]
    [InlineData("target")]
    [InlineData("failed")]
    public async Task CodexCandidateRequiresCompleteInput(string reason)
    {
        var fake = new RecordingCodex((n, _, _) => n == 1 && reason == "failed" ?
            Task.FromException<string>(new IOException("failed")) :
            Task.FromResult(n == 1 ? Said("八张", "八张") : Said("四张先别部署", "四张，先别部署。")));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var recording = CandidateRecording(worker, pipeline, fake);
        await StartCandidate(recording, fake);
        recording.Finish();
        if (reason == "tail") recording.Append([.. Quiet(40), 0.001f]);
        if (reason == "context") pipeline.ForegroundTitle = () => "another title";
        if (reason == "target") pipeline.CaptureTarget = () => new SelectionTarget(98);
        await pipeline.ProcessAsync(Captured(recording)).WaitAsync(Limit);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal(["paste:四张，先别部署。"], _output.Events);
        Assert.Single(History);
    }

    [Fact]
    public async Task CodexCandidateCanBeReplacedWithoutWaitingForStaleReply()
    {
        var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new RecordingCodex((n, _, _) => n == 1 ? late.Task : Task.FromResult(Said("四张", "四张")));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var recording = CandidateRecording(worker, pipeline, fake);
        await StartCandidate(recording, fake);
        recording.Append(Sound(520));
        await recording.Preparation!.WaitAsync(Limit);
        recording.Append(Quiet(300));
        await recording.PendingCandidate!.WaitAsync(Limit);
        Assert.Empty(_output.Events);
        recording.Finish();
        await pipeline.ProcessAsync(Captured(recording)).WaitAsync(Limit);
        late.SetResult(Said("八张", "八张"));
        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal(["paste:四张"], _output.Events);
        Assert.Single(History);
    }

    [Fact]
    public async Task CodexCandidateNotSubmittedForUneditableSelection()
    {
        var fake = new RecordingCodex((_, _, _) => throw new InvalidOperationException());
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        var request = new EditRequest(Selected("terminal", false) with { Window = 0 });
        using var recording = CandidateRecording(worker, pipeline, fake, request);
        recording.Append(Sound(800));
        await recording.Preparation!.WaitAsync(Limit);
        recording.Append(Quiet(500));
        Assert.Null(recording.PendingCandidate);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public void CodexCandidateQuietTailDistinguishesSilenceFromSubFrameSound()
    {
        Assert.True(CandidatePause.QuietTail(Quiet(400), -90));
        Assert.False(CandidatePause.QuietTail([.. Quiet(20), 0.00004f], -90));
        Assert.True(CandidatePause.QuietTail([.. Quiet(5), 0.00004f], -62));
        Assert.False(CandidatePause.QuietTail([.. Quiet(5), 0.001f], -62));
        Assert.False(CandidatePause.QuietTail([float.NaN], -62));
    }

    [Fact]
    public async Task CodexCandidateAtReleaseUsesOnlyAnUnchangedDigitalTail()
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("完整", "完整。")));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var recording = CandidateRecording(worker, pipeline, fake);
        recording.Append([.. Quiet(200), .. Sound(780)]);
        await recording.Preparation!.WaitAsync(Limit);
        Assert.Empty(fake.Calls);
        recording.Finish();
        await recording.PendingCandidate!.WaitAsync(Limit);
        Assert.Empty(_output.Events);
        recording.Append(Quiet(80));
        await pipeline.ProcessAsync(Captured(recording)).WaitAsync(Limit);
        Assert.Single(fake.Calls);
        Assert.Equal(["paste:完整。"], _output.Events);
    }

    [Fact]
    public async Task CodexCandidateEditUsesTheCommittedPrefixAndTheLastCorrectionOnce()
    {
        var fake = new RecordingCodex((n, _, _) => Task.FromResult(n == 1 ?
            Said("把 VLM 改成 vLM") : "{\"raw\":\"不对，改成 vLLM\",\"edit\":" + FixVlm + "}"));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        var edit = new EditRequest(Selected("用 VLM 跑一下") with { Window = 0 });
        var options = DirectProfile.Default with { Cuts = Early.Cuts, EditCuts = Early.Cuts };
        using var recording = CandidateRecording(worker, pipeline, fake, edit, options);
        recording.ConfirmEdit();
        recording.Append([.. FirstClause(), .. Sound(400)]);
        await recording.PendingPreview!.WaitAsync(Limit);
        recording.Append(Sound(100));
        await recording.Preparation!.WaitAsync(Limit);
        recording.Append(Quiet(220));
        await recording.PendingCandidate!.WaitAsync(Limit);
        Assert.Empty(History);
        recording.Finish();
        await pipeline.ProcessAsync(Captured(recording, edit) with { Seconds = 19 }).WaitAsync(Limit);
        Assert.Equal(2, fake.Calls.Count);
        Assert.DoesNotContain("用 VLM 跑一下", fake.Calls.First().Request.Text);
        var last = fake.Calls.Last().Request;
        Assert.Contains("用 VLM 跑一下", last.Text);
        Assert.Contains("vLM", last.Text);
        Assert.Contains("最后一段", last.Instructions);
        Assert.Contains(last.Instructions, fake.Primed);
        Assert.Equal(["replace:用 vLLM 跑一下"], _output.Events);
    }

    [Fact]
    public async Task CodexProtectedTerminalCanOnlySpeculateOnDictation()
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("只检查", "只检查。")));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        pipeline.CaptureTarget = () => new SelectionTarget(8);
        pipeline.ForegroundAppName = () => "wave.exe";
        var terminal = SelectedText.Unknown("终端里读不到选区", 8, "wave.exe") with
        {
            Scene = new(SceneKind.Terminal, "wave.exe", "", "")
        };
        Assert.Null(pipeline.CandidateContext(_store.Current, terminal with { PreserveClipboard = true }));
        Assert.Null(pipeline.CandidateContext(_store.Current, terminal with { Window = 7 }));
        var edit = new EditRequest(terminal);
        using var recording = CandidateRecording(worker, pipeline, fake, edit);
        await StartCandidate(recording, fake);
        Assert.DoesNotContain("selection", fake.Calls.Single().Request.Text);
        Assert.Null(pipeline.CandidateContext(_store.Current, terminal)!.Edit);
        Assert.Empty(_output.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CodexParallelFinalUsesOneCompleteReplyAndCancelsTheOther(bool hasDraft)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new RecordingCodex(async (n, _, ct) =>
        {
            if (n == 1)
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                await Task.Delay(Timeout.Infinite, ct);
            }
            return Said("先别提交", "先别提交。");
        });
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var recording = CandidateRecording(worker, pipeline, fake, profile: DirectProfile.Default with { RaceFinal = true });
        if (hasDraft) await StartCandidate(recording, fake);
        else
        {
            recording.Append([.. Quiet(200), .. Sound(820)]);
            await recording.Preparation!.WaitAsync(Limit);
        }
        recording.Finish();
        recording.Append(Quiet(80));
        await pipeline.ProcessAsync(Captured(recording)).WaitAsync(Limit);
        await cancelled.Task.WaitAsync(Limit);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal(["paste:先别提交。"], _output.Events);
        Assert.Single(History);
    }

    [Fact]
    public async Task CodexParallelFinalSurvivesAnInvalidFastReplyWithoutUsingIt()
    {
        var bad = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var good = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new RecordingCodex((n, _, ct) =>
        {
            if (n == 2) started.TrySetResult();
            return (n == 1 ? good.Task : bad.Task).WaitAsync(ct);
        });
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var recording = CandidateRecording(worker, pipeline, fake, profile: DirectProfile.Default);
        recording.Append([.. Quiet(200), .. Sound(800)]);
        await recording.Preparation!.WaitAsync(Limit);
        recording.Finish();
        var process = pipeline.ProcessAsync(Captured(recording));
        await started.Task.WaitAsync(Limit);
        bad.SetResult("truncated");
        Assert.Empty(_output.Events);
        good.SetResult(Said("四张卡", "四张卡。"));
        await process.WaitAsync(Limit);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal(["paste:四张卡。"], _output.Events);
        Assert.Single(History);
    }

    [Fact]
    public async Task CodexCandidateDoesNotSendWhitespaceOversizeOrMovedSelection()
    {
        var fake = new RecordingCodex((_, _, _) => throw new InvalidOperationException());
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        pipeline.CaptureTarget = () => new SelectionTarget(8, 4);
        foreach (var selection in new[]
        {
            Selected("   ") with { Window = 8 },
            Selected(new string('a', EditProfile.Default.MaxSelectionChars + 1)) with { Window = 8 },
            Selected("changed") with { Window = 8, Control = 9 },
            Selected("changed") with { Window = 7 },
            SelectedText.Unknown("unknown")
        })
        {
            using var recording = CandidateRecording(worker, pipeline, fake, new(selection), DirectProfile.Default);
            recording.Append([.. Quiet(200), .. Sound(800)]);
            await recording.Preparation!.WaitAsync(Limit);
            recording.Append(Quiet(400));
            recording.Finish();
            Assert.Null(recording.PendingCandidate);
        }
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task CodexCandidateUncertainVoiceGoesThroughTheFinalFilterOnly()
    {
        var fake = new RecordingCodex((_, _, _) => Task.FromResult(Said("确认过的语音", "确认过的语音。")));
        var filter = new CheckingFilter();
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var recording = new DirectRecording(worker, new() { VoiceFilter = () => filter },
            fake, _store.Current, DirectProfile.Default with { RaceFinal = false }, candidateContext: pipeline.CandidateContext);
        recording.Append([.. Quiet(200), .. Sound(800)]);
        await recording.Preparation!.WaitAsync(Limit);
        recording.Append(Quiet(400));
        recording.Finish();
        Assert.Empty(fake.Calls);
        Assert.Empty(filter.Ranges);
        await pipeline.ProcessAsync(Captured(recording)).WaitAsync(Limit);
        Assert.Single(filter.Ranges);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task CodexCandidateIsCancelledByServiceChange()
    {
        var fake = new RecordingCodex(async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return ""; });
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var recording = CandidateRecording(worker, pipeline, fake);
        await StartCandidate(recording, fake);
        var task = recording.PendingCandidate!;
        _store.Update(c => c.Llm.UseCodex = false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Limit));
        recording.Append(Sound(400));
        Assert.Empty(_output.Events);
        Assert.Empty(History);
    }

    [Fact]
    public async Task CodexCancelStopsSpeculationWithoutPublishingAnything()
    {
        var fake = new RecordingCodex(async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return ""; });
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        using var recording = CandidateRecording(worker, pipeline, fake);
        await StartCandidate(recording, fake);
        var task = recording.PendingCandidate!;
        recording.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Limit));
        Assert.Empty(_output.Events);
        Assert.Empty(History);
    }
}
