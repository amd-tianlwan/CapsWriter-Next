using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;
using CapsWriter.Platform.Practice;

namespace CapsWriter.Tests;

public sealed class PracticeSessionTests : IDisposable
{
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "cw-practice-tests-" + Guid.NewGuid().ToString("N"));
    private const string FixVlm = """{"task":"把 VLM 改成 vLLM","mode":"replace","edits":[{"find":"VLM","replace":"vLLM"}]}""";

    private sealed class Audio : IAudioSource
    {
        private sealed class Lease(Audio owner) : IDisposable { public void Dispose() => Interlocked.Decrement(ref owner.Leases); }
        public int Leases;
        public event Action<float[], int>? Block;
        public IDisposable Acquire() { Interlocked.Increment(ref Leases); return new Lease(this); }
        public void Push() => Block?.Invoke(Enumerable.Repeat(0.05f, 48000).ToArray(), 1);
    }

    private sealed class Engine(string text) : IAsrEngine
    {
        public int Disposals;
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "practice-test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
            => new() { Text = text };
        public void Warmup() { }
        public void Dispose() => Disposals++;
    }

    private static AppConfig Config(bool ai = false) => new()
    {
        Hotkeys = new() { ThresholdSeconds = 0 },
        Llm = new() { Enabled = ai, Provider = "lmstudio", BaseUrl = "https://example.invalid", Model = "test-model", ApiKey = "" },
    };

    private PracticeSession Create(Audio audio, AsrWorker worker, FakeServer? server = null, AppConfig? config = null, bool ownsAsr = false) =>
        new(audio, worker, config ?? Config(), new LlmRunner(new ChatClient(server ?? new FakeServer(_ => FakeServer.Sse("unused")))), _scratch, ownsAsr);

    private static async Task Record(PracticeSession session, Audio audio, bool edit = false)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Updated(DictationUpdate update) { if (update.Stage == DictationStage.Recording) started.TrySetResult(); }
        session.Updated += Updated;
        session.Begin(edit);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Updated -= Updated;
        audio.Push();
        session.Finish();
    }

    [Fact]
    public async Task DictationUsesOnlyThePracticeDocumentAndCleansScratchWithoutChangingTheConfiguration()
    {
        var audio = new Audio();
        var engine = new Engine("你好，这是练习");
        using var worker = new AsrWorker(() => engine);
        var original = Config();
        original.General.SaveAudio = true;
        original.Advanced.UdpBroadcast = true;
        var before = System.Text.Json.JsonSerializer.Serialize(original);
        var session = Create(audio, worker, config: original);
        bool busyAtCompletion = true;
        session.Updated += update => { if (update.Stage == DictationStage.Done) busyAtCompletion = session.IsBusy; };
        session.Document.SetText("前文 ");
        session.Document.Select(session.Document.Text.Length, 0);
        await Record(session, audio);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("前文 你好，这是练习", session.Document.Text);
        Assert.Equal("你好，这是练习", session.ResultText);
        Assert.False(busyAtCompletion);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(original));
        Assert.Empty(Directory.GetFiles(session.ScratchDirectory, "*.mp3", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(session.ScratchDirectory, "config.json")));
        Assert.Equal(0, audio.Leases);
        await session.DisposeAsync();
        Assert.False(Directory.Exists(session.ScratchDirectory));
        Assert.Equal(0, engine.Disposals);
    }

    [Fact]
    public async Task EditingUsesThePracticeSelectionAndWorksWithKeylessLocalAiWhenPolishingIsOff()
    {
        var audio = new Audio();
        using var worker = new AsrWorker(() => new Engine("把 VLM 改成 vLLM"));
        var server = new FakeServer(_ => FakeServer.Sse(FixVlm));
        await using var session = Create(audio, worker, server);
        session.Document.SetText("前文。用 VLM 跑一下。后文。");
        session.Document.Select(3, 11);
        await Record(session, audio, edit: true);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("前文。用 vLLM 跑一下。后文。", session.Document.Text);
        Assert.Equal(1, server.Calls);
    }

    [Theory]
    [InlineData("这段什么意思", "{\"mode\":\"answer\",\"text\":\"表示用 vLLM 执行推理。\"}", "表示用 vLLM 执行推理。")]
    [InlineData("把 SGLang 改成 vLLM", "{\"mode\":\"keep\",\"text\":\"选中的文字里没有 SGLang。\"}", "")]
    public async Task AnswerAndKeepNeverReplaceThePracticeSource(string instruction, string json, string answer)
    {
        var audio = new Audio();
        using var worker = new AsrWorker(() => new Engine(instruction));
        await using var session = Create(audio, worker, new FakeServer(_ => FakeServer.Sse(json)));
        session.Document.SetText("用 vLLM 跑一下");
        session.Document.Select(0, session.Document.Text.Length);
        await Record(session, audio, edit: true);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("用 vLLM 跑一下", session.Document.Text);
        Assert.Equal(answer, session.ResultText);
    }

    [Fact]
    public async Task CancellingAnInFlightAiRequestIgnoresLateResultsAndReleasesTheMicrophone()
    {
        var audio = new Audio();
        using var worker = new AsrWorker(() => new Engine("把 VLM 改成 vLLM"));
        var server = new FakeServer(_ => FakeServer.Sse(FixVlm)) { Delay = TimeSpan.FromSeconds(30) };
        await using var session = Create(audio, worker, server);
        session.Document.SetText("用 VLM 跑一下");
        session.Document.Select(0, session.Document.Text.Length);
        var editing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Updated += update => { if (update.Stage == DictationStage.Editing) editing.TrySetResult(); };
        await Record(session, audio, edit: true);
        await editing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(session.IsBusy);
        Assert.Equal("用 VLM 跑一下", session.Document.Text);
        Assert.Equal("", session.ResultText);
        Assert.Equal(0, audio.Leases);
    }

    [Fact]
    public async Task CancellationDuringRecordingCanBeFollowedByAnotherPractice()
    {
        var audio = new Audio();
        using var worker = new AsrWorker(() => new Engine("再次练习"));
        await using var session = Create(audio, worker);
        session.Begin();
        await session.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, audio.Leases);
        await Record(session, audio);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("再次练习", session.Document.Text);
    }

    [Fact]
    public async Task ChangedSelectionKeepsTheNewPracticeTextAndRetainsTheEditResult()
    {
        var audio = new Audio();
        using var worker = new AsrWorker(() => new Engine("把 VLM 改成 vLLM"));
        var server = new FakeServer(_ => FakeServer.Sse(FixVlm)) { Delay = TimeSpan.FromMilliseconds(100) };
        await using var session = Create(audio, worker, server);
        session.Document.SetText("用 VLM 跑一下");
        session.Document.Select(0, session.Document.Text.Length);
        session.Updated += update => { if (update.Stage == DictationStage.Editing) session.Document.SetText("用户重新输入的内容"); };
        await Record(session, audio, edit: true);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("用户重新输入的内容", session.Document.Text);
        Assert.Equal("用 vLLM 跑一下", session.ResultText);
    }

    [Fact]
    public async Task DisposalIsIdempotentAndOnlyOwnedWorkersAreDisposed()
    {
        var engine = new Engine("unused");
        var worker = new AsrWorker(() => engine);
        await worker.Ready;
        var session = Create(new Audio(), worker, ownsAsr: true);
        session.Begin();
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.Equal(1, engine.Disposals);
        Assert.Throws<ObjectDisposedException>(() => session.Begin());
    }

    [Fact]
    public async Task EditingRequiresAPracticeSelection()
    {
        using var worker = new AsrWorker(() => new Engine("unused"));
        await using var session = Create(new Audio(), worker);
        Assert.Throws<InvalidOperationException>(() => session.Begin(edit: true));
    }

    public void Dispose() { if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true); }
}
