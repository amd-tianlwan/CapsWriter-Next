using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed partial class DictationPipelineTests
{
    private const string PositionWarning = "窗口或输入位置变了";

    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData(" ", false)]
    [InlineData("\r\n\t", true)]
    public async Task EmptySpeechCannotCopyAWarningSelectionOrPreviousResult(string empty, bool selectedWarning)
    {
        var server = new FakeServer(_ => FakeServer.Sse("must not be requested"));
        using var pipeline = Create(server, c => c.Llm.Enabled = false);
        await pipeline.ProcessAsync(Recognized("先前真实说出的内容"));
        var previous = pipeline.LastOutput;
        int historyCount = History.Count;
        _output.Events.Clear();
        _store.Update(c => c.Llm.Enabled = true);
        pipeline.ProbeFocus = () => throw new InvalidOperationException("Empty speech must not inspect the focus");
        var selection = selectedWarning
            ? new SelectedText { Text = PositionWarning, Replaceable = true, App = "ChatGPT.exe" }
            : SelectedText.Unknown(PositionWarning);
        await pipeline.ProcessAsync(new RecordingInfo(Start, 4, Task.FromResult(new AsrSessionResult
        {
            Text = empty, RawText = PositionWarning,
        }), null, new EditRequest(selection)) { RecordingId = 42 });
        Assert.Empty(_output.Events);
        Assert.Equal(0, server.Calls);
        Assert.Equal(previous, pipeline.LastOutput);
        Assert.Equal(historyCount, History.Count);
        var update = _updates[^1];
        Assert.Equal(DictationStage.Done, update.Stage);
        Assert.Equal("没有识别到语音", update.Display);
        Assert.Empty(update.Text);
        Assert.False(update.Copied);
        Assert.DoesNotContain(PositionWarning, update.Detail);
    }

    [Fact]
    public async Task NoSpeechDoesNotWaitForASelectionQueryAndCancelsAReadThatHasNotStarted()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        using var pipeline = Create(server);
        bool read = false;
        var edit = new EditRequest(() =>
        {
            read = true;
            return Task.FromResult(SelectedText.Unknown(PositionWarning));
        }, TimeSpan.FromMinutes(5));
        await pipeline.ProcessAsync(new RecordingInfo(Start, 1, Task.FromResult(new AsrSessionResult
        {
            Text = "", RawText = "",
        }), null, edit)).WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => edit.Selection);
        Assert.False(read);
        Assert.Empty(_output.Events);
        Assert.Empty(History);
        Assert.Equal(0, server.Calls);
    }

    [Fact]
    public async Task ARecognitionHintEchoCannotBecomeClipboardContentThroughAnUnknownSelection()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        using var pipeline = Create(server, c =>
        {
            c.Recognition.GlossaryAsContext = false;
            c.Recognition.Context = "alpha, beta";
        });
        await pipeline.ProcessAsync(new RecordingInfo(Start, 5, Task.FromResult(new AsrSessionResult
        {
            Text = "alpha, beta", RawText = "alpha, beta",
        }), null, new EditRequest(SelectedText.Unknown(PositionWarning))));
        Assert.Empty(_output.Events);
        Assert.Empty(History);
        Assert.Equal(0, server.Calls);
        Assert.Empty(_updates[^1].Text);
        Assert.False(_updates[^1].Copied);
    }

    [Fact]
    public async Task AnActiveSelectionReadCanFinishCleanupButCannotReviveAnEmptyRecording()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        using var pipeline = Create(server);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<SelectedText>(TaskCreationOptions.RunContinuationsAsynchronously);
        var edit = new EditRequest(() => { started.SetResult(); return finished.Task; }, TimeSpan.Zero);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await pipeline.ProcessAsync(new RecordingInfo(Start, 1, Task.FromResult(new AsrSessionResult
        {
            Text = "", RawText = "",
        }), null, edit) { RecordingId = 43 }).WaitAsync(TimeSpan.FromSeconds(2));
        finished.SetResult(new SelectedText { Text = PositionWarning, Replaceable = true });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => edit.Selection);
        Assert.Empty(_output.Events);
        Assert.Empty(History);
        Assert.Equal(0, server.Calls);
        Assert.Empty(_updates[^1].Text);
        Assert.False(_updates[^1].Copied);
    }

    [Fact]
    public async Task DiagnosticHistoryAndStateLogsKeepTheRecordingIdentityAcrossAnUnreadableSelection()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        using var pipeline = Create(server, c => c.Llm.Enabled = false);
        var logs = new List<string>();
        pipeline.Log = logs.Add;
        await pipeline.ProcessAsync(Recognized("普通听写内容") with { RecordingId = 51 });
        await pipeline.ProcessAsync(new RecordingInfo(Start, 1, Task.FromResult(new AsrSessionResult
        {
            Text = "需要复制的真实语音内容", RawText = "需要复制的真实语音内容",
        }), null, new EditRequest(SelectedText.Unknown(PositionWarning))) { RecordingId = 52 });
        Assert.Equal([51L, 52L], History.Select(item => item.RecordingId));
        Assert.All(History, item => Assert.False(string.IsNullOrEmpty(item.SessionId)));
        Assert.Contains(logs, line => line.Contains("recording=51, stage=Done"));
        Assert.Contains(logs, line => line.Contains("Selection unavailable") && line.Contains("dictating: recording=52"));
    }
}
