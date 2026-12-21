using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;
using CapsWriter.Platform.Practice;

namespace CapsWriter.Tests;

public sealed class PracticePipelineLifecycleTests : IDisposable
{
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "cw-practice-lifecycle-" + Guid.NewGuid().ToString("N"));

    private DictationPipeline Create(PracticeDocument document, ITextOutput? destination = null)
    {
        var config = new AppConfig();
        config.General.SaveAudio = false;
        var output = new PracticeTextOutput(document);
        output.Begin();
        return new DictationPipeline(ConfigStore.Transient(config), new TextProcessor(), destination ?? output,
            new LlmRunner(new ChatClient(new FakeServer(_ => FakeServer.Sse("unused")))),
            new DictationHistory(Path.Combine(_scratch, "history")), _scratch)
        {
            ForegroundAppName = () => "Practice",
            ForegroundTitle = () => "",
            ProbeFocus = () => new FocusResult(FocusKind.TextField, "practice", new FocusFacts()),
        };
    }

    [Fact]
    public async Task IdleBarrierWaitsForAllAlreadySubmittedRecordings()
    {
        var document = new PracticeDocument();
        using var pipeline = Create(document);
        var recognition = new TaskCompletionSource<AsrSessionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1, recognition.Task, null));
        var second = pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1,
            Task.FromResult(new AsrSessionResult { Text = "第二条", RawText = "第二条" }), null));
        var idle = pipeline.WaitForIdleAsync();
        Assert.False(idle.IsCompleted);
        recognition.SetResult(new AsrSessionResult { Text = "第一条", RawText = "第一条" });
        await idle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("第一条第二条", document.Text);
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task CancellingRecognitionWaitReleasesThePipelineAndNeverPublishesTheLateText()
    {
        var document = new PracticeDocument();
        using var pipeline = Create(document);
        var recognition = new TaskCompletionSource<AsrSessionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var updates = new List<DictationUpdate>();
        pipeline.Updated += updates.Add;
        var process = pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1, recognition.Task, null), cancellation.Token);
        cancellation.Cancel();
        await process.WaitAsync(TimeSpan.FromSeconds(5));
        await pipeline.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        recognition.SetResult(new AsrSessionResult { Text = "迟到的结果", RawText = "迟到的结果" });
        Assert.Equal("", document.Text);
        Assert.Equal(DictationStage.Cancelled, updates[^1].Stage);
        Assert.DoesNotContain(updates, update => update.Stage == DictationStage.Done);
    }

    [Fact]
    public async Task EnteringPracticeRevokesBothActiveAndQueuedRecognitionButAllowsFutureDictation()
    {
        var document = new PracticeDocument();
        using var pipeline = Create(document);
        var recognition = new TaskCompletionSource<AsrSessionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int cancelledRecognitionSessions = 0;
        var active = pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1, recognition.Task, null)
        {
            CancelRecognition = () => Interlocked.Increment(ref cancelledRecognitionSessions),
        });
        var queued = pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1,
            Task.FromResult(new AsrSessionResult { Text = "旧的排队结果", RawText = "旧的排队结果" }), null)
        {
            CancelRecognition = () => Interlocked.Increment(ref cancelledRecognitionSessions),
        });
        await pipeline.CancelPendingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await active;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(2, Volatile.Read(ref cancelledRecognitionSessions));
        recognition.SetResult(new AsrSessionResult { Text = "旧的识别结果", RawText = "旧的识别结果" });
        Assert.Equal("", document.Text);
        await pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1,
            Task.FromResult(new AsrSessionResult { Text = "新的听写", RawText = "新的听写" }), null));
        Assert.Equal("新的听写", document.Text);
    }

    private sealed class WaitingOutput : ITextOutput
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
        public Task TypeAsync(string text, CancellationToken ct = default) => throw new InvalidOperationException();
        public Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default) => throw new InvalidOperationException();
        public Task CopyAsync(string text, CancellationToken ct = default) => throw new InvalidOperationException();
        public Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task EnteringPracticeAlsoCancelsOutputWaitingInItsDeliveryQueue()
    {
        var output = new WaitingOutput();
        using var pipeline = Create(new PracticeDocument(), output);
        var process = pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1,
            Task.FromResult(new AsrSessionResult { Text = "不要输出", RawText = "不要输出" }), null));
        await output.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pipeline.CancelPendingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await process;
    }

    [Fact]
    public async Task EnteringPracticeAbandonsADeferredSelectionLookupWithoutTouchingTheDesktop()
    {
        using var pipeline = Create(new PracticeDocument());
        var selection = new EditRequest(() => throw new InvalidOperationException("Selection lookup must stay cancelled"), TimeSpan.FromMinutes(1));
        var process = pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1,
            Task.FromResult(new AsrSessionResult { Text = "修改要求", RawText = "修改要求" }), null, selection));
        await pipeline.CancelPendingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await process;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => selection.Selection);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancellationDiscardsTemporaryAudioBothDuringRecognitionAndWhileQueued(bool queued, bool encodingCompleted)
    {
        using var pipeline = Create(new PracticeDocument());
        var recognition = new TaskCompletionSource<AsrSessionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = queued ? pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1, recognition.Task, null)) : Task.CompletedTask;
        string audioDirectory = Path.Combine(_scratch, "temporary-audio");
        var audio = new RecordingWriter(Path.Combine(_scratch, "saved-audio"), audioDirectory, DateTime.Now, 1);
        audio.Write(Enumerable.Repeat(0.05f, 4800).ToArray());
        if (encodingCompleted) audio.Complete();
        Assert.NotEmpty(Directory.EnumerateFiles(audioDirectory));
        using var cancellation = new CancellationTokenSource();
        var process = pipeline.ProcessAsync(new RecordingInfo(DateTime.Now, 1, recognition.Task, audio), cancellation.Token);
        cancellation.Cancel();
        if (queued) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process);
        else await process.WaitAsync(TimeSpan.FromSeconds(5));
        recognition.SetResult(new AsrSessionResult { Text = "", RawText = "" });
        await blocker.WaitAsync(TimeSpan.FromSeconds(5));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Directory.EnumerateFiles(audioDirectory).Any() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Empty(Directory.EnumerateFiles(audioDirectory));
        Assert.False(Directory.Exists(Path.Combine(_scratch, "saved-audio")));
    }

    public void Dispose() { if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true); }
}
