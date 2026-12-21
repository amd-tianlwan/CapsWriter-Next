using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

/// <summary>The whole post-recording flow with a fake LLM endpoint and a recording output (nothing is really typed).</summary>
public sealed partial class DictationPipelineTests : IDisposable
{
    private sealed class RecordingOutput : ITextOutput
    {
        public readonly List<string> Events = [];
        public Action? AfterType { get; set; }
        public bool RejectPaste { get; set; }

        public Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default)
        {
            if (text.Length > 0)
                Events.Add((paste ?? TextOutput.ShouldPaste(output, app)) ? $"paste:{text}" : $"type:{text}");
            return Task.CompletedTask;
        }

        public Task TypeAsync(string text, CancellationToken ct = default)
        {
            Events.Add($"type:{text}");
            AfterType?.Invoke();
            return Task.CompletedTask;
        }

        public Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default)
        {
            if (ClipboardBusy)
                throw new System.Runtime.InteropServices.ExternalException("Requested Clipboard operation did not succeed.", unchecked((int)0x800401D0));
            Events.Add(restoreClipboard ? $"paste:{text}" : $"paste+keep:{text}");
            return Task.CompletedTask;
        }

        public async Task<OutputDeliveryOutcome> PasteIfAsync(Func<Task<bool>> allowed, string text, bool restoreClipboard, CancellationToken ct = default)
        {
            if (!await allowed()) return OutputDeliveryOutcome.FocusChanged;
            if (RejectPaste) return OutputDeliveryOutcome.ClipboardChanged;
            await PasteAsync(text, restoreClipboard, ct);
            return OutputDeliveryOutcome.Delivered;
        }

        public bool ClipboardBusy { get; set; }
        public uint? ClipboardSequence { get; set; }

        public Task CopyAsync(string text, CancellationToken ct = default)
        {
            if (ClipboardBusy)
                throw new System.Runtime.InteropServices.ExternalException("Requested Clipboard operation did not succeed.", unchecked((int)0x800401D0));
            Events.Add($"copy:{text}");
            return Task.CompletedTask;
        }

        /// <summary>What replacing the selection comes to (the real one checks the window and the selection).</summary>
        public ReplaceOutcome Replace { get; set; } = ReplaceOutcome.Replaced;

        public Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default)
        {
            if (Replace == ReplaceOutcome.Replaced)
                Events.Add($"replace:{text}");
            return Task.FromResult(Replace);
        }
    }

    private static Func<FocusResult> Focus(FocusKind kind, int delayMs = 0) => () =>
    {
        if (delayMs > 0)
            Thread.Sleep(delayMs);
        return new FocusResult(kind, "测试", new FocusFacts());
    };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cw-pipeline-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingOutput _output = new();
    private readonly List<string> _notes = [];
    private readonly List<DictationUpdate> _updates = [];
    private ConfigStore _store = null!;
    private static readonly DateTime Start = new(2026, 10, 29, 9, 30, 15);

    private DictationPipeline Create(FakeServer server, Action<AppConfig>? configure = null, string app = "writer.exe", ITextOutput? textOutput = null,
        string title = "", PolishProfile? profile = null)
    {
        _store = ConfigStore.Load(Path.Combine(_dir, "config.json"));
        _store.Update(c =>
        {
            c.Llm.Enabled = true;
            c.Llm.ApiKey = "test-key";
            c.Llm.BaseUrl = "https://example.invalid";
            // Generous: a busy test host must not turn these into timeout tests.
            c.Llm.FirstTokenSeconds = 10;
            c.Llm.HistoryPreload = 0;
            c.General.SaveAudio = true;
            configure?.Invoke(c);
        });
        var processor = new TextProcessor();
        processor.Update(_store.Current.Hotwords);
        var pipeline = new DictationPipeline(_store, processor, textOutput ?? _output, new LlmRunner(new ChatClient(server)),
            new DictationHistory(Path.Combine(_dir, "history"), "TEST"), _dir, profile)
        {
            ForegroundAppName = () => app,
            ForegroundTitle = () => title,
        };
        pipeline.Notify += _notes.Add;
        pipeline.Updated += _updates.Add;
        return pipeline;
    }

    private static RecordingInfo Recognized(string text) =>
        new(Start, 3.0, Task.FromResult(new AsrSessionResult { Text = text, RawText = text }), null);

    private string Diary => File.ReadAllText(Path.Combine(_dir, "2026", "10", "29.md"));

    /// <summary>The user message of a chat request the fake server received (the system prompt mentions every field).</summary>
    private static string UserMessage(string body) =>
        System.Text.Json.Nodes.JsonNode.Parse(body)!["messages"]![1]!["content"]!.GetValue<string>();

    private List<HistoryItem> History => new DictationHistory(Path.Combine(_dir, "history")).Load();

    [Fact]
    public async Task WithoutLlmTypesTheProcessedText()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        var pipeline = Create(server, c => c.Llm.Enabled = false);
        await pipeline.ProcessAsync(Recognized("你好，这是一个测试。"));
        Assert.Equal(["paste:你好，这是一个测试"], _output.Events);
        Assert.Equal(0, server.Calls);
        Assert.EndsWith("09:30:15 你好，这是一个测试\r\n\r\n", Diary);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
        var item = Assert.Single(History);
        Assert.Equal(("你好，这是一个测试", false), (item.Output, item.Polished));
    }

    [Fact]
    public async Task PolishesAndRemembers()
    {
        var server = new FakeServer(_ => FakeServer.Sse("Can you send me ", "the slides?"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized("can you send me the slides"));

        Assert.Equal(["paste:Can you send me the slides?"], _output.Events);
        var item = Assert.Single(History);
        Assert.Equal(("can you send me the slides", "Can you send me the slides?"), (item.Asr, item.Output));
        Assert.Equal("writer.exe", item.App);
        var log = File.ReadAllText(Path.Combine(_dir, "2026", "10", "29-默认.md"));
        Assert.Contains("#### [09:30:15]\r\n\r\n**场景**：writer.exe\r\n\r\n**输入**：can you send me the slides\r\n\r\n**输出**：Can you send me the slides?\r\n\r\n---\r\n\r\n", log);
        Assert.Contains("can you send me the slides", Diary);
        Assert.Contains("输入语言：英文", server.Bodies[0]);
        Assert.Equal(["Can you send me the slides?"], pipeline.RecentResults);
    }

    [Fact]
    public async Task UtterancesThatStartLikeACommandAreOnlyPolished()
    {
        var server = new FakeServer(_ => FakeServer.Sse("翻译一下这段话，然后发给 Tom。"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized("翻译一下这段话然后发给 Tom"));
        Assert.Equal(["paste:翻译一下这段话，然后发给 Tom。"], _output.Events);
        Assert.Equal(1, server.Calls);
        Assert.Contains("用户输入：翻译一下这段话然后发给 Tom", server.Bodies[0]);
    }

    [Fact]
    public async Task CleansUpLabelsBeforeTyping()
    {
        var server = new FakeServer(_ => FakeServer.Sse("整理输出：明天下午三点开会，", "会上过一遍上周的数据。"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized("嗯明天下午三点开会啊，会上过一下上周的数据"));
        Assert.Equal(["paste:明天下午三点开会，会上过一遍上周的数据。"], _output.Events);
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task ShortChineseUtterancesSkipTheLlm()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized("好的。"));
        Assert.Equal(["paste:好的"], _output.Events);
        Assert.Equal(0, server.Calls);
        Assert.False(Assert.Single(History).Polished);
        Assert.Empty(pipeline.RecentResults);
    }

    [Fact]
    public async Task MultiLineResultsArePastedInOneOperation()
    {
        var server = new FakeServer(_ => FakeServer.Sse("今天要做三件事：\n1. 写周报\n", "2. 开组会\n3. 回邮件"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized("今天呢要做三件事先写周报然后开组会最后回一下邮件"));
        Assert.Equal(["paste:今天要做三件事：\n1. 写周报\n2. 开组会\n3. 回邮件"], _output.Events);
    }

    [Fact]
    public async Task TranslatedResultsFallBackToTheOriginal()
    {
        var server = new FakeServer(_ => FakeServer.Sse("你能把幻灯片发给我吗？"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized("can you send me the slides from the meeting please"));
        Assert.Equal(["paste:can you send me the slides from the meeting please"], _output.Events);
        Assert.Equal(2, server.Calls);
        var item = Assert.Single(History);
        Assert.Equal(("can you send me the slides from the meeting please", false), (item.Output, item.Polished));
        Assert.Empty(pipeline.RecentResults);
        Assert.Contains("翻译成了中文", _updates[^1].Detail);
    }

    [Theory]
    [InlineData("然后用 Fly DSL run 一下 baseline，看看性能", "然后用 FlyDSL run 一下 baseline，看看性能。")]
    [InlineData("把 VLM 的 benchmark result 发给我", "把 vLLM 的 benchmark result 发给我。")]
    public async Task CorrectedTermsAreTypedPolished(string input, string polished)
    {
        var server = new FakeServer(_ => FakeServer.Sse(polished));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized(input));
        Assert.Equal(1, server.Calls);
        var item = Assert.Single(History);
        Assert.True(item.Polished);
        Assert.Equal(TextProcessor.StripTrailing(polished, _store.Current.Output, "writer.exe"), item.Output);
        Assert.Equal("", _updates[^1].Detail);
        Assert.Equal([$"paste:{item.Output}"], _output.Events);
    }

    [Fact]
    public async Task AReorganizedResultThatLostANumberIsReplacedByTheOneInTheOrderSaid()
    {
        const string said = "这个周报我看了一下，有几个地方要改。性能那一页的图太小了看不清，一共 12 张图，然后第一页的标题太长。对了性能那一页，除了图小，数据也没有标单位。还有标题那个，你改成不超过十五个字。最后加一页下周计划。";
        const string inOrder = "这个周报我看了一下，有几个地方要改。性能那一页的图太小了看不清，一共 12 张图，第一页的标题太长。性能那一页除了图小，数据也没有标单位。标题改成不超过十五个字。最后加一页下周计划。";
        var server = new FakeServer(
            _ => FakeServer.Sse("周报有几处要改：\n1. 性能那一页的图太小了看不清，数据也没有标单位。\n2. 第一页的标题太长，改成不超过十五个字。\n3. 最后加一页下周计划。"),
            _ => FakeServer.Sse(inOrder));
        var logged = new List<string>();
        var pipeline = Create(server, c => c.Llm.OutputMode = LlmOutputMode.Streaming);
        pipeline.Log = logged.Add;
        await pipeline.ProcessAsync(Recognized(said));
        Assert.Equal(2, server.Calls);
        Assert.Equal(inOrder, Assert.Single(History).Output);
        Assert.Equal("重排后和原话对不上，已按原话顺序整理", _updates[^1].Detail);
        Assert.Contains(logged, l => l.Contains("少了数字 12"));
    }

    [Fact]
    public async Task ARetriedResultIsTypedOnceAndSaysSo()
    {
        var server = new FakeServer(_ => FakeServer.Sse("你能把幻灯片发给我吗？"), _ => FakeServer.Sse("Can you send me the slides?"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized("can you send me the slides"));
        Assert.Equal(["paste:Can you send me the slides?"], _output.Events);
        Assert.Equal(2, server.Calls);
        Assert.Equal("重试后通过检查", _updates[^1].Detail);
        Assert.True(Assert.Single(History).Polished);
    }

    [Fact]
    public async Task AnEmptyRecordingTypesNothing()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(new RecordingInfo(Start, 0, Task.FromResult(new AsrSessionResult { Text = "", RawText = "" }), null));
        Assert.Empty(_output.Events);
        Assert.Equal(0, server.Calls);
        Assert.Empty(History);
        Assert.Equal((DictationStage.Done, ""), (_updates[^1].Stage, _updates[^1].Text));
    }

    [Fact]
    public async Task MissingApiKeyOutputsTheOriginalAndTellsTheUser()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        var pipeline = Create(server, c => c.Llm.ApiKey = "");
        await pipeline.ProcessAsync(Recognized("帮我看一下这个任务跑完了没有。"));
        Assert.Equal(["paste:帮我看一下这个任务跑完了没有。"], _output.Events);
        Assert.Equal(0, server.Calls);
        Assert.Contains(_notes, n => n.Contains("API key"));
    }

    [Fact]
    public async Task AuthenticationErrorsOutputTheOriginalAndNotify()
    {
        var server = new FakeServer(_ => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized) { Content = new StringContent("{}") });
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Recognized("帮我看一下这个任务跑完了没有"));
        Assert.Equal(["paste:帮我看一下这个任务跑完了没有"], _output.Events);
        Assert.Contains(_notes, n => n.Contains("API key 不对"));
    }

    [Fact]
    public async Task StopKeyAbortsAPendingResult()
    {
        var server = new FakeServer(_ => FakeServer.Sse("这句永远不会出现")) { Delay = TimeSpan.FromSeconds(1.5) };
        var pipeline = Create(server);
        var run = pipeline.ProcessAsync(Recognized("帮我看一下这个任务跑完了没有"));
        await Task.Delay(300);
        pipeline.Stop();
        await run;
        Assert.Empty(_output.Events);
        Assert.Empty(History);
    }

    [Fact]
    public async Task StreamingModeTypesAsItArrivesInProgramsThatAreTyped()
    {
        var server = new FakeServer(_ => FakeServer.Sse("Can you send me ", "the slides from ", "yesterday's meeting?"));
        var pipeline = Create(server, StreamTyped);
        await pipeline.ProcessAsync(Recognized("can you send me the slides from yesterday's meeting"));
        Assert.Equal("Can you send me the slides from yesterday's meeting?", string.Concat(_output.Events.Select(e => e["type:".Length..])));
        Assert.All(_output.Events, e => Assert.StartsWith("type:", e));
        Assert.Single(History);
    }

    /// <summary>Streaming types as it arrives only where results are typed at all (<see cref="OutputSettings.TypeApps"/>).</summary>
    private static void StreamTyped(AppConfig c)
    {
        c.Llm.OutputMode = LlmOutputMode.Streaming;
        c.Output.TypeApps = ["writer.exe"];
    }

    [Fact]
    public async Task StreamingModeStillPastesTheWholeResultOnceEverywhereElse()
    {
        var server = new FakeServer(_ => FakeServer.Sse("Can you send me ", "the slides from ", "yesterday's meeting?"));
        var pipeline = Create(server, c => c.Llm.OutputMode = LlmOutputMode.Streaming);
        await pipeline.ProcessAsync(Recognized("can you send me the slides from yesterday's meeting"));
        Assert.Equal(["paste:Can you send me the slides from yesterday's meeting?"], _output.Events);
    }

    [Theory]
    [InlineData("WeiXin.exe")]
    [InlineData("chrome.exe")]
    [InlineData("WINWORD.EXE")]
    public async Task EveryProgramGetsThePolishedTextPasted(string app)
    {
        var server = new FakeServer(_ => FakeServer.Sse("明天下午三点开会。"));
        var pipeline = Create(server, app: app);
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        Assert.StartsWith("paste:明天下午三点开会", Assert.Single(_output.Events));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProgramsInTypeAppsGetSingleLinesTypedAndTheLogSaysHowEachResultWentIn(bool polish)
    {
        var logged = new List<string>();
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")), c => { c.Llm.Enabled = polish; c.Output.TypeApps = ["WRITER.EXE"]; });
        pipeline.Log = logged.Add;
        await pipeline.ProcessAsync(Recognized("明天下午三点开会。") with { RecordingId = 7 });
        Assert.Equal(["type:明天下午三点开会"], _output.Events);
        Assert.Contains("Output: typed, app=writer.exe, chars=8, lines=1, outcome=Delivered, recording=7", logged);

        _output.Events.Clear();
        _store.Update(c => c.Output.TypeApps = []);
        await pipeline.ProcessAsync(Recognized("明天下午三点开会。") with { RecordingId = 8 });
        Assert.Equal(["paste:明天下午三点开会"], _output.Events);
        Assert.Contains("Output: paste, app=writer.exe, chars=8, lines=1, outcome=Delivered, recording=8", logged);
    }

    [Fact]
    public async Task EchoedRecognitionHintsAreDropped()
    {
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        var pipeline = Create(server, c =>
        {
            c.Recognition.GlossaryAsContext = true;
            c.Glossary.Entries = [new() { Names = ["GEAK"], AsrHint = true }, new() { Names = ["vLLM"], AsrHint = true }];
        });
        await pipeline.ProcessAsync(Recognized("GEAK, vLLM."));
        Assert.Empty(_output.Events);
        Assert.Equal(0, server.Calls);
    }

    [Fact]
    public async Task ResultsComeOutInRecordingOrder()
    {
        var slow = new TaskCompletionSource<AsrSessionResult>();
        var server = new FakeServer(_ => FakeServer.Sse("unused"));
        var pipeline = Create(server, c => c.Llm.Enabled = false);
        var first = pipeline.ProcessAsync(new RecordingInfo(Start, 1, slow.Task, null));
        var second = pipeline.ProcessAsync(Recognized("第二句话"));
        await Task.Delay(100);
        slow.SetResult(new AsrSessionResult { Text = "第一句话", RawText = "第一句话" });
        await Task.WhenAll(first, second);
        Assert.Equal(["paste:第一句话", "paste:第二句话"], _output.Events);
    }

    [Theory]
    [InlineData(true, "paste:明天下午三点开会", DictationPipeline.UnconfirmedNoteClipboardKept)]
    [InlineData(false, "paste+keep:明天下午三点开会", DictationPipeline.UnconfirmedNote)]
    public async Task WithoutAConfirmedTextFieldThePolishedResultIsPastedAndTheClipboardRestoredWhenAskedTo(bool restore, string delivery, string note)
    {
        var server = new FakeServer(_ => FakeServer.Sse("明天下午三点开会。"));
        var pipeline = Create(server, c => c.Output.RestoreClipboard = restore);
        pipeline.ProbeFocus = Focus(FocusKind.NoTextField);
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        Assert.Equal([delivery], _output.Events);
        var done = _updates[^1];
        Assert.Equal((DictationStage.Done, true, false, note), (done.Stage, done.Unconfirmed, done.Copied, done.Detail));
        Assert.Equal("明天下午三点开会", pipeline.LastOutput);
        Assert.True(Assert.Single(History).Polished);
    }

    [Fact]
    public async Task WithoutAConfirmedTextFieldEveryOutputPathPastesTheWholeResultOnce()
    {
        var plain = Create(new FakeServer(_ => FakeServer.Sse("unused")), c => c.Llm.Enabled = false);
        plain.ProbeFocus = Focus(FocusKind.NoTextField);
        await plain.ProcessAsync(Recognized("你好，这是一个测试。"));

        var lines = Create(new FakeServer(_ => FakeServer.Sse("今天要做三件事：\n1. 写周报\n", "2. 开组会\n3. 回邮件")));
        lines.ProbeFocus = Focus(FocusKind.NoTextField);
        await lines.ProcessAsync(Recognized("今天呢要做三件事先写周报然后开组会最后回一下邮件"));

        var streaming = Create(new FakeServer(_ => FakeServer.Sse("Can you send me ", "the slides?")), StreamTyped);
        streaming.ProbeFocus = Focus(FocusKind.NoTextField, delayMs: 50);
        await streaming.ProcessAsync(Recognized("can you send me the slides"));

        var fallback = Create(new FakeServer(_ => FakeServer.Sse("你能把幻灯片发给我吗？")));
        fallback.ProbeFocus = Focus(FocusKind.NoTextField);
        await fallback.ProcessAsync(Recognized("can you send me the slides from the meeting please"));

        var typed = Create(new FakeServer(_ => FakeServer.Sse("unused")), c => { c.Llm.Enabled = false; c.Output.RestoreClipboard = false; c.Output.TypeApps = ["writer.exe"]; });
        typed.ProbeFocus = Focus(FocusKind.NoTextField);
        await typed.ProcessAsync(Recognized("你好，这是一个测试。"));

        Assert.Equal(
        [
            "paste:你好，这是一个测试",
            "paste:今天要做三件事：\n1. 写周报\n2. 开组会\n3. 回邮件",
            "paste:Can you send me the slides?",
            "paste:can you send me the slides from the meeting please",
            "paste+keep:你好，这是一个测试",
        ], _output.Events);
        Assert.All(_updates.Where(u => u.Stage == DictationStage.Done), u => Assert.True(u.Unconfirmed && !u.Copied));
    }

    [Fact]
    public async Task WithoutAConfirmedTextFieldChatAppsGetOnePasteAndStoppedResultsNothing()
    {
        var paste = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")), app: "WeiXin.exe");
        paste.ProbeFocus = Focus(FocusKind.NoTextField);
        await paste.ProcessAsync(Recognized("明天下午三点开个会"));
        Assert.Equal(["paste:明天下午三点开会"], _output.Events);

        _output.Events.Clear();
        var stopped = Create(new FakeServer(_ => FakeServer.Sse("这句永远不会出现")) { Delay = TimeSpan.FromSeconds(1.5) });
        stopped.ProbeFocus = Focus(FocusKind.NoTextField);
        var run = stopped.ProcessAsync(Recognized("帮我看一下这个任务跑完了没有"));
        await Task.Delay(300);
        stopped.Stop();
        await run;
        Assert.Empty(_output.Events);
        Assert.False(_updates[^1].Copied);
    }

    [Fact]
    public async Task ABusyClipboardDoesNotFailTheDictation()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")));
        pipeline.ProbeFocus = Focus(FocusKind.NoTextField);
        _output.ClipboardBusy = true;
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        Assert.Empty(_output.Events);
        Assert.Equal((DictationStage.Done, false), (_updates[^1].Stage, _updates[^1].Copied));
        Assert.Equal("明天下午三点开会", Assert.Single(History).Output);
    }

    /// <summary>10/30, a new computer: the model came down from OneDrive 13 minutes after these were said.</summary>
    [Fact]
    public async Task AResultRecognizedLongAfterItsRecordingIsCopiedNotTyped()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("测试语音识别。")));
        pipeline.ProbeFocus = Focus(FocusKind.TextField);
        RecordingInfo Late(double latency) =>
            new(Start, 5.8, Task.FromResult(new AsrSessionResult { Text = "测试语音识别", RawText = "测试语音识别", LatencySeconds = latency }), null);

        await pipeline.ProcessAsync(Late(802.6));
        Assert.Equal(["copy:测试语音识别"], _output.Events);
        Assert.True(_updates[^1].Copied);
        Assert.Equal("测试语音识别", Assert.Single(History).Output);

        _output.Events.Clear();
        await pipeline.ProcessAsync(Late(DictationPipeline.LateSeconds - 1));
        Assert.Equal(["paste:测试语音识别"], _output.Events);
    }

    [Fact]
    public async Task TextFieldsAndUnclearFocusGetTheResultWithoutACopy()
    {
        var server = new FakeServer(_ => FakeServer.Sse("明天下午三点开会。"));
        var pipeline = Create(server);
        pipeline.ProbeFocus = Focus(FocusKind.TextField, delayMs: 100);
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        pipeline.ProbeFocus = Focus(FocusKind.Unknown);
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        pipeline.ProbeFocus = () => throw new InvalidOperationException("UI Automation is broken");
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        Assert.Equal(["paste:明天下午三点开会", "paste:明天下午三点开会", "paste:明天下午三点开会"], _output.Events);
        Assert.All(_updates.Where(u => u.Stage == DictationStage.Done), u => Assert.False(u.Copied));
    }

    [Fact]
    public async Task TheSceneOfADictationGoesIntoTheHistoryAndTheLlmLog()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")), app: "ms-teams.exe", title: "Chat | 陈悦 | Microsoft Teams");
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        var item = Assert.Single(History);
        Assert.Equal(("Chat", "Chat | 陈悦"), (item.Scene, item.Title));
        Assert.Contains("**场景**：聊天（Teams） · 窗口：Chat | 陈悦\r\n\r\n**输入**：", File.ReadAllText(Path.Combine(_dir, "2026", "10", "29-默认.md")));
    }

    [Fact]
    public async Task EditorAndTerminalTitlesStayOutOfTheHistory()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")), app: "Cursor.exe", title: "secret-plan.md - Project - Cursor");
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        var item = Assert.Single(History);
        Assert.Equal(("Ai", null), (item.Scene, item.Title));
    }

    [Fact]
    public async Task TheSceneCapturedAtRecordingStartIsKeptUnlessTheResultGoesToAnotherProgram()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")), app: "ms-teams.exe", title: "Chat | 林吉 | Microsoft Teams");
        var started = new SelectedText { App = "ms-teams.exe", Scene = SceneClassifier.Classify("ms-teams.exe", "Chat | 陈悦 | Microsoft Teams", null) };
        await pipeline.ProcessAsync(Instruction("明天下午三点开个会", started));
        Assert.Equal("Chat | 陈悦", History[^1].Title);

        var elsewhere = started with { Scene = SceneClassifier.Classify("OUTLOOK.EXE", "RE: 周报 - Message (HTML)", null) };
        await pipeline.ProcessAsync(Instruction("后天上午十点再开一次会", elsewhere));
        Assert.Equal(("Chat", "Chat | 林吉"), (History[^1].Scene, History[^1].Title));
    }

    [Fact]
    public async Task ChatRequestNamesTheRecipientAndKeepsTheSameChatApartFromTheOthers()
    {
        var server = new FakeServer(_ => FakeServer.Sse("悦姐，Hello，我看这个 GEAK 的 Contributor 里边。"), _ => FakeServer.Sse("吉哥，那台机器你还在用吗？"),
            _ => FakeServer.Sse("你是不是对 GEAK 很熟？"));
        var pipeline = Create(server, c => SettingsEdits.SetChatContact(c.Chat, "林吉", ChatRelation.Manager, "吉哥"), app: "ms-teams.exe");
        string title = "Chat | 陈悦 | Microsoft Teams";
        pipeline.ForegroundTitle = () => title;
        await pipeline.ProcessAsync(Recognized("哎悦姐 Hello 我看这个 Geek 的 Contributor 里边"));
        title = "Chat | 林吉 | Microsoft Teams";
        await pipeline.ProcessAsync(Recognized("吉哥那台机器你还在用吗"));
        title = "Chat | 陈悦 | Microsoft Teams";
        await pipeline.ProcessAsync(Recognized("你是不是对这个 Geek 很熟啊"));

        var users = server.Bodies.Select(UserMessage).ToList();
        Assert.StartsWith("收件人：陈悦（同事）\n\n", users[0]);
        Assert.Contains("场景：聊天\n\n用户输入：", users[0]);
        Assert.DoesNotContain("最近的输入", users[0]);
        Assert.StartsWith("收件人：林吉（领导，平时称呼“吉哥”）\n\n" + MessageBuilder.OtherChatsHeader + "\n- 悦姐，Hello，我看这个 GEAK 的 Contributor 里边。", users[1]);
        Assert.DoesNotContain(MessageBuilder.SameChatHeader, users[1]);
        Assert.Contains(MessageBuilder.SameChatHeader + "\n- [刚才] 悦姐，Hello，我看这个 GEAK 的 Contributor 里边。", users[2]);
        Assert.Contains(MessageBuilder.OtherChatsHeader + "\n- 吉哥，那台机器", users[2]);
    }

    [Fact]
    public async Task ChatRequestUsesTheRelationJudgedFromEarlierMessagesAndEachSentMessageAsksForAnotherLook()
    {
        var server = new FakeServer(_ => FakeServer.Sse("那台机器你还在用吗？"), _ => FakeServer.Sse("第二页的数字再核对一下。"));
        var pipeline = Create(server, c => SettingsEdits.SetLearnedContact(c.Chat,
            new LearnedContact { Chat = "林吉", Relation = ChatRelation.Manager, Address = "吉哥", Reason = "经常汇报进展", Messages = 12 }), app: "ms-teams.exe");
        int sent = 0;
        pipeline.ChatMessageSent += () => sent++;
        string title = "Chat | 林吉 | Microsoft Teams";
        pipeline.ForegroundTitle = () => title;
        await pipeline.ProcessAsync(Recognized("那台机器你还在用吗"));
        Assert.StartsWith("收件人：林吉（领导，平时称呼“吉哥”）\n\n", UserMessage(server.Bodies[0]));
        Assert.Equal(1, sent);

        // Not a chat: nothing to look at again.
        title = "report.md - Cursor";
        pipeline.ForegroundAppName = () => "Cursor.exe";
        await pipeline.ProcessAsync(Recognized("第二页的数字再核对一下"));
        Assert.Equal(1, sent);
    }

    [Fact]
    public async Task ComparatorProfileLabelsReferencesFromDifferentChatsWithoutSendingWindowTitles()
    {
        var server = new FakeServer(_ => FakeServer.Sse("悦姐，Hello，我看这个 GEAK 的 Contributor 里边。"), _ => FakeServer.Sse("吉哥，那台机器你还在用吗？"),
            _ => FakeServer.Sse("你是不是对 GEAK 很熟？"));
        var pipeline = Create(server, app: "ms-teams.exe", profile: PolishProfile.Default with { TeamsRewrite = false });
        string title = "Chat | 陈悦 | Microsoft Teams";
        pipeline.ForegroundTitle = () => title;
        await pipeline.ProcessAsync(Recognized("哎悦姐 Hello 我看这个 Geek 的 Contributor 里边"));
        title = "Chat | 林吉 | Microsoft Teams";
        await pipeline.ProcessAsync(Recognized("吉哥那台机器你还在用吗"));
        title = "Chat | 陈悦 | Microsoft Teams";
        await pipeline.ProcessAsync(Recognized("你是不是对这个 Geek 很熟啊"));

        var users = server.Bodies.Select(UserMessage).ToList();
        Assert.Contains("场景：聊天\n\n用户输入：", users[0]);
        Assert.DoesNotContain("最近的输入", users[0]);
        Assert.Contains("[其他或未知聊天] 悦姐，Hello，我看这个 GEAK 的 Contributor 里边。", users[1]);
        Assert.Contains("[其他或未知聊天] 悦姐，Hello，我看这个 GEAK 的 Contributor 里边。", users[2]);
        Assert.DoesNotContain("[同一聊天]", users[2]);
        Assert.Contains("[其他或未知聊天] 吉哥，那台机器", users[2]);
        Assert.DoesNotContain("陈悦", string.Concat(server.Bodies));
    }

    // ------------------------------------------------------------------ edit instructions for the selected text

    private static SelectedText Selected(string text, bool replaceable = true, string note = "") =>
        new() { Text = text, Window = 7, App = "Code.exe", Replaceable = replaceable, Note = note };

    private static RecordingInfo Instruction(string said, SelectedText selection) =>
        new(Start, 2.0, Task.FromResult(new AsrSessionResult { Text = said, RawText = said }), null, new EditRequest(selection));

    private const string FixVlm = """{"task": "把 VLM 改成 vLLM", "mode": "replace", "edits": [{"find": "VLM", "replace": "vLLM"}]}""";

    [Fact]
    public async Task AnEditReplacesTheSelection()
    {
        var server = new FakeServer(_ => FakeServer.Sse(FixVlm));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM。", Selected("用 VLM 跑一下，VLM 很快")));

        Assert.Equal(["replace:用 vLLM 跑一下，vLLM 很快"], _output.Events);
        var done = _updates[^1];
        Assert.Equal((DictationStage.Done, "VLM → vLLM ×2", "已修改", false), (done.Stage, done.Display, done.Detail, done.Copied));
        Assert.Contains(_updates, u => u.Stage == DictationStage.Editing);
        Assert.Equal("用 vLLM 跑一下，vLLM 很快", pipeline.LastOutput);

        // The instruction went through the same processing as a dictation (a short one loses its final punctuation).
        var item = Assert.Single(History);
        Assert.Equal(("把 VLM 改成 vLLM", "用 vLLM 跑一下，vLLM 很快", "用 VLM 跑一下，VLM 很快", false), (item.Asr, item.Output, item.Source, item.Polished));
        Assert.Contains("**输出**：用 vLLM 跑一下，vLLM 很快", File.ReadAllText(Path.Combine(_dir, "2026", "10", "29-修改.md")));
        Assert.False(File.Exists(Path.Combine(_dir, "2026", "10", "29.md")));
        Assert.Contains("instruction", server.Bodies[0]);
    }

    [Fact]
    public async Task AnInstructionRightAfterAnEditOfTheSameTextCarriesThatEdit()
    {
        var server = new FakeServer(_ => FakeServer.Sse(FixVlm));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        Assert.Equal(["replace:用 vLLM 跑一下"], _output.Events);
        Assert.DoesNotContain("previous", UserMessage(server.Bodies[0]));

        int before = server.Bodies.Count;
        await pipeline.ProcessAsync(Instruction("不对，改回去", Selected("用 vLLM 跑一下")));
        var input = System.Text.Json.Nodes.JsonNode.Parse(UserMessage(server.Bodies[before]))!;
        Assert.Equal("把 VLM 改成 vLLM", input["previous"]![0]!["instruction"]!.GetValue<string>());
        Assert.Equal("VLM → vLLM", input["previous"]![0]!["change"]!.GetValue<string>());

        before = server.Bodies.Count;
        await pipeline.ProcessAsync(Instruction("不对，改回去", Selected("用 vLLM 跑一下") with { Window = 8 }));
        Assert.DoesNotContain("previous", UserMessage(server.Bodies[before]));
    }

    [Fact]
    public async Task AppliedCorrectionsKeepTheirEvidenceWithoutFeedingPolishingContext()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)));
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        Assert.Empty(pipeline.RecentResults);
        Assert.Empty(new DictationHistory(Path.Combine(_dir, "history")).Load(polishedOnly: true));
        Assert.NotNull(Assert.Single(History).Correction);
    }

    [Theory]
    [InlineData(ReplaceOutcome.WindowChanged, "窗口切换了")]
    [InlineData(ReplaceOutcome.SelectionChanged, "选中的文字变了")]
    [InlineData(ReplaceOutcome.NotEditable, "这里不能直接修改")]
    public async Task AResultThatCannotReplaceTheSelectionIsCopied(ReplaceOutcome outcome, string why)
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)));
        _output.Replace = outcome;
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        Assert.Equal(["copy:用 vLLM 跑一下"], _output.Events);
        Assert.Equal((true, why), (_updates[^1].Copied, _updates[^1].Detail));
    }

    [Fact]
    public async Task ATerminalSelectionIsCopiedAndSaysWhy()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("""{"mode": "rewrite", "text": "Run make again."}""")));
        _output.Replace = ReplaceOutcome.NotEditable;
        await pipeline.ProcessAsync(Instruction("翻译成英文", Selected("再跑一遍 make", replaceable: false, note: "终端")));
        Assert.Equal(["copy:Run make again."], _output.Events);
        Assert.Equal("终端里不能直接修改", _updates[^1].Detail);
    }

    [Fact]
    public async Task AnAnswerIsCopiedAndTheSelectionStays()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("""{"mode": "answer", "text": "意思是瓶颈变成了显存带宽。"}""")));
        await pipeline.ProcessAsync(Instruction("这句话是什么意思", Selected("长上下文下会变成 memory bound。")));
        Assert.Equal(["copy:意思是瓶颈变成了显存带宽。"], _output.Events);
        Assert.Equal((true, true, "意思是瓶颈变成了显存带宽。"), (_updates[^1].Answer, _updates[^1].Copied, _updates[^1].Text));
        Assert.Equal("长上下文下会变成 memory bound。", Assert.Single(History).Source);
    }

    [Fact]
    public async Task NothingToChangeTouchesNothing()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("""{"mode": "keep", "text": "选中的文字里没有 SGLang。"}""")));
        await pipeline.ProcessAsync(Instruction("把 SGLang 改成 vLLM", Selected("明天开会")));
        Assert.Empty(_output.Events);
        Assert.Equal((DictationStage.Done, "选中的文字里没有 SGLang。", "没有修改", ""), (_updates[^1].Stage, _updates[^1].Display, _updates[^1].Detail, _updates[^1].Text));
        Assert.Empty(History);
    }

    [Fact]
    public async Task NoSelectionAndAnUnreadableSelectionBothDictate()
    {
        var server = new FakeServer(_ => FakeServer.Sse("把 VLM 改成 vLLM"));
        var pipeline = Create(server, c => c.Llm.Enabled = false);
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("")));
        Assert.Equal(["paste:把 VLM 改成 vLLM"], _output.Events);
        _output.Events.Clear();
        await pipeline.ProcessAsync(Instruction("翻译成英文", SelectedText.Unknown("无法判断选区")));
        Assert.Equal(["paste:翻译成英文"], _output.Events);
        Assert.False(_updates[^1].Copied);
        Assert.Equal(0, server.Calls);
        _output.Events.Clear();
        await pipeline.ProcessAsync(Instruction("", Selected("用 VLM 跑一下")));
        Assert.Empty(_output.Events);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
        Assert.Equal("没有识别到语音", _updates[^1].Display);
    }

    [Fact]
    public async Task AnUnreadableSelectionIsPolishedAndTypedLikeADictation()
    {
        var server = new FakeServer(_ => FakeServer.Sse("明天下午三点开会。"));
        var pipeline = Create(server);
        await pipeline.ProcessAsync(Instruction("嗯明天下午三点开个会", SelectedText.Unknown("无法读取选区")));
        Assert.Equal(["paste:明天下午三点开会"], _output.Events);
        Assert.Equal(1, server.Calls);
        Assert.DoesNotContain("instruction", server.Bodies[0]);
        Assert.Equal((DictationStage.Done, false, false), (_updates[^1].Stage, _updates[^1].Copied, _updates[^1].Unconfirmed));
        var item = Assert.Single(History);
        Assert.Equal(("明天下午三点开会", true), (item.Output, item.Polished));
    }

    [Fact]
    public async Task AnUnreadableSelectionWithABusyClipboardStillKeepsTheResult()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")));
        pipeline.ProbeFocus = Focus(FocusKind.NoTextField);
        _output.ClipboardBusy = true;
        await pipeline.ProcessAsync(Instruction("明天下午三点开个会", SelectedText.Unknown("无法读取选区")));
        Assert.Empty(_output.Events);
        Assert.Equal("明天下午三点开会", pipeline.LastOutput);
        Assert.Equal(pipeline.LastOutput, _updates[^1].Text);
        Assert.False(_updates[^1].Copied);
        Assert.Equal(pipeline.LastOutput, Assert.Single(History).Output);
    }

    [Fact]
    public async Task AMixedQueueDoesNotConfuseTheModes()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)), c => c.Llm.Enabled = false);
        await Task.WhenAll(
            pipeline.ProcessAsync(Instruction("普通语音", Selected(""))),
            pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下"))),
            pipeline.ProcessAsync(Instruction("保留这句话", SelectedText.Unknown("无法判断选区"))));
        Assert.Equal(["paste:普通语音", "replace:用 vLLM 跑一下", "paste:保留这句话"], _output.Events);
    }

    [Fact]
    public async Task EditsWorkWithPolishingOffAndNeedAKey()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)), c => c.Llm.Enabled = false);
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        Assert.Equal(["replace:用 vLLM 跑一下"], _output.Events);

        _output.Events.Clear();
        var noKey = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)), c => c.Llm.ApiKey = "");
        await noKey.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        Assert.Empty(_output.Events);
        Assert.Contains(_notes, n => n.Contains("API key"));
    }

    [Fact]
    public async Task AFailedEditLeavesTheSelectionAlone()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("好的，我已经改好了。")));
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        Assert.Empty(_output.Events);
        Assert.Equal((DictationStage.Failed, "没有修改：AI 返回的格式不对"), (_updates[^1].Stage, _updates[^1].Detail));
        Assert.Empty(History);
    }

    [Fact]
    public async Task StopAbortsAnEditAndACancelledRecordingDoesNothing()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)) { Delay = TimeSpan.FromSeconds(1.5) });
        var run = pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        await Task.Delay(300);
        pipeline.Stop();
        await run;
        Assert.Equal(DictationStage.Cancelled, _updates[^1].Stage);

        var abandoned = new EditRequest(() => Task.FromResult(Selected("x")), TimeSpan.FromSeconds(10));
        abandoned.Abandon();
        await pipeline.ProcessAsync(new RecordingInfo(Start, 2, Task.FromResult(new AsrSessionResult { Text = "翻译", RawText = "翻译" }), null, abandoned));
        Assert.Equal(DictationStage.Cancelled, _updates[^1].Stage);
        Assert.Empty(_output.Events);
    }

    [Fact]
    public void StartupContextSkipsResultsInTheWrongLanguage()
    {
        var history = new DictationHistory(Path.Combine(_dir, "history"), "TEST");
        history.Record("The train arrives at eight in the morning.", "火车早上八点到站。");
        history.Record("VLM 当前的方案主要是大 batch", "vLLM 当前的方案主要是针对大 batch。");
        history.Record("好的", "好的", polished: false);
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("unused")), c => c.Llm.HistoryPreload = 20);
        Assert.Equal(["vLLM 当前的方案主要是针对大 batch。"], pipeline.RecentResults);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }
}
