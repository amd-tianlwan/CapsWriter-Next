using CapsWriter.Asr;
using CapsWriter.Core.Output;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;

namespace CapsWriter.Tests;

public sealed partial class DictationPipelineTests
{
    [Fact]
    public async Task OlderQueuedResultsKeepTheirIdentityAndCannotReplaceTheNewestIndicator()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("unused")), c => c.Llm.Enabled = false);
        var pending = new TaskCompletionSource<AsrSessionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var display = new RecordingDisplayState();
        var shown = new List<string>();
        pipeline.Updated += update =>
        {
            if (update.Stage == DictationStage.Done && display.CanDisplay(update.RecordingId))
                shown.Add(update.Text);
        };

        display.Begin(1);
        display.Finish(1);
        var first = pipeline.ProcessAsync(new RecordingInfo(Start, 1, pending.Task, null) { RecordingId = 1 });
        display.Begin(2);
        display.Finish(2);
        var second = pipeline.ProcessAsync(Recognized("第二句话") with { RecordingId = 2 });

        pending.SetResult(new AsrSessionResult { Text = "第一句话", RawText = "第一句话" });
        await Task.WhenAll(first, second);

        Assert.Equal(["paste:第一句话", "paste:第二句话"], _output.Events);
        Assert.Equal(["第二句话"], shown);
        Assert.Equal([1L, 1L, 2L, 2L], _updates.Select(update => update.RecordingId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierFailedOrCancelledRecognitionCannotReplaceTheNewestIndicator(bool cancelled)
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("unused")), c => c.Llm.Enabled = false);
        var pending = new TaskCompletionSource<AsrSessionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var display = new RecordingDisplayState();
        var visible = new List<DictationUpdate>();
        pipeline.Updated += update =>
        {
            if (display.CanDisplay(update.RecordingId))
                visible.Add(update);
        };

        display.Begin(1);
        display.Finish(1);
        var first = pipeline.ProcessAsync(new RecordingInfo(Start, 1, pending.Task, null) { RecordingId = 1 });
        display.Begin(2);
        display.Finish(2);
        visible.Clear();
        var second = pipeline.ProcessAsync(Recognized("当前这句话") with { RecordingId = 2 });
        if (cancelled)
            pending.SetCanceled();
        else
            pending.SetException(new InvalidOperationException("recognition failed"));
        await Task.WhenAll(first, second);

        Assert.Equal(["paste:当前这句话"], _output.Events);
        Assert.All(visible, update => Assert.Equal(2, update.RecordingId));
        Assert.Equal("当前这句话", visible[^1].Text);
        Assert.Contains(_updates, update => update.RecordingId == 1
            && update.Stage == (cancelled ? DictationStage.Cancelled : DictationStage.Failed));
    }

    [Fact]
    public async Task AnEditRetainsItsRecordingIdentityThroughEveryStage()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)));
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")) with { RecordingId = 3 });

        Assert.Contains(_updates, update => update.Stage == DictationStage.Editing);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
        Assert.All(_updates, update => Assert.Equal(3, update.RecordingId));
    }

    [Fact]
    public async Task AnImmediatelyCompletedPipelineResultIsRetainedUntilRecordingFinishedArrives()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("unused")), c => c.Llm.Enabled = false);
        var display = new RecordingDisplayState();
        DictationUpdate? deferred = null;
        display.Begin(1);
        pipeline.Updated += update =>
        {
            if (update.Stage is DictationStage.Done or DictationStage.Failed or DictationStage.Cancelled)
                display.Complete(update.RecordingId);
            if (display.IsCurrent(update.RecordingId))
                deferred = update;
        };

        await pipeline.ProcessAsync(Recognized("即时识别的结果") with { RecordingId = 1 });
        Assert.True(display.IsRecording);
        Assert.NotNull(deferred);
        Assert.Equal(DictationStage.Done, deferred.Stage);
        Assert.False(display.CanDisplay(deferred.RecordingId));

        Assert.True(display.Finish(1));
        Assert.Equal(0, display.Pending);
        Assert.True(display.CanDisplay(deferred.RecordingId));
        Assert.Equal("即时识别的结果", deferred.Text);
    }
}

public sealed class RecorderIdentityTests
{
    private sealed class SilentSource : CapsWriter.Platform.Audio.IAudioSource
    {
        public event Action<float[], int>? Block { add { } remove { } }
        public IDisposable Acquire() => new Lease();
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    [Fact]
    public async Task ConsecutiveRecordingsCarryDistinctIdsFromStartToFinish()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-recorder-id-" + Guid.NewGuid().ToString("N"));
        using var worker = new AsrWorker(() => throw new InvalidOperationException("no model in unit tests"));
        using var recorder = new DictationRecorder(new SilentSource(), worker, () => new RecorderSettings
        {
            BaseDir = dir,
            TempDir = dir,
            SaveAudio = false,
            Asr = new AsrSessionOptions(),
        });
        var starts = new List<long>();
        var first = new TaskCompletionSource<RecordingInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<RecordingInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.Started += (id, _, _) => starts.Add(id);
        recorder.Finished += info =>
        {
            if (!first.TrySetResult(info))
                second.TrySetResult(info);
        };

        recorder.Begin();
        recorder.Finish();
        var firstInfo = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        recorder.Begin();
        recorder.Finish();
        var secondInfo = await second.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(firstInfo.RecordingId > 0);
        Assert.True(secondInfo.RecordingId > firstInfo.RecordingId);
        Assert.Equal([firstInfo.RecordingId, secondInfo.RecordingId], starts);
    }
}
