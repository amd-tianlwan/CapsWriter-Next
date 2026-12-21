using System.Net;
using System.Text;
using System.Text.Json;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;

namespace CapsWriter.Tests;

public sealed partial class DictationPipelineTests
{
    private const string CorrectVlm = """{"edits":[{"find":"VLM","replace":"vLLM"}]}""";
    private const string LongInstruction = "呃，我我我，先用 32，不对，改 64。用 VLM 测一下，跑 make test --dry-run。\n注意，先别合并，等我确认！";

    [Theory]
    [InlineData("Codex.exe")]
    [InlineData("Wave.exe")]
    [InlineData("Cursor.exe")]
    public async Task AgentAppliesOnlyVerifiedCorrectionsAfterRetry(string app)
    {
        var server = new FakeServer(_ => FakeServer.Sse("""{"edits":[{"find":"先别合并","replace":"马上合并"}]}"""), _ => FakeServer.Sse(CorrectVlm));
        using var pipeline = Create(server, c => c.Llm.OutputMode = LlmOutputMode.Streaming, app: app);
        await pipeline.ProcessAsync(Recognized(LongInstruction));
        var expected = LongInstruction.Replace("呃，我我我，", "我").Replace("VLM", "vLLM");
        Assert.Equal(2, server.Calls);
        Assert.Contains("json_object", server.Bodies[0]);
        Assert.Equal(["paste:" + expected], _output.Events);
        Assert.Equal(expected, Assert.Single(History).Output);
    }

    [Theory]
    [InlineData("{\"edits\":[")]
    [InlineData("{\"edits\":[{\"find\":\"用\",\"replace\":\"弄\"}]}")]
    [InlineData("{\"edits\":[{\"find\":\"我我我\",\"replace\":\"大家\"}]}")]
    [InlineData("{\"edits\":[{\"find\":\"32\",\"replace\":\"64\"}]}")]
    [InlineData("{\"edits\":[{\"find\":\"不对\",\"replace\":\"\"}]}")]
    public async Task InvalidOrAmbiguousPatchesFallBackToTheEntireInput(string reply)
    {
        var server = new FakeServer(_ => FakeServer.Sse(reply));
        using var pipeline = Create(server, c => c.Llm.OutputMode = LlmOutputMode.Streaming, app: "Codex.exe");
        await pipeline.ProcessAsync(Recognized(LongInstruction));
        Assert.Equal(2, server.Calls);
        Assert.Equal(["paste:" + LongInstruction], _output.Events);
        Assert.False(Assert.Single(History).Polished);
    }

    [Theory]
    [InlineData("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n")]
    [InlineData("")]
    public async Task EvenValidJsonInAnIncompleteStreamMustBeRetried(string tail)
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"edits\\\":[]}\"}}]}\n\n" + tail, Encoding.UTF8, "text/event-stream"),
        }, _ => FakeServer.Sse(CorrectVlm));
        using var pipeline = Create(server, app: "Wave.exe");
        await pipeline.ProcessAsync(Recognized(LongInstruction));
        Assert.Equal(2, server.Calls);
        Assert.Equal(LongInstruction.Replace("呃，我我我，", "我").Replace("VLM", "vLLM"), pipeline.LastOutput);
    }

    [Fact]
    public void ExactAnchorsDisambiguateAndProtectCommandsAndNumbers()
    {
        const string text = "用 VLM 和 VLM 测 v1.2 --dry-run，我我我在试一次";
        Assert.Equal("用 VLM 和 vLLM 测 v1.2 --dry-run，我再试一次。", AgentProofreading.Apply(text,
            """{"edits":[{"find":"VLM","before":"和 ","replace":"vLLM"},{"find":"在","replace":"再"},{"find":"一次","replace":"一次。"}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply(text, """{"edits":[{"find":".","replace":","}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply(text, """{"edits":[{"find":"dry","replace":"Dry"}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply("不合并", """{"edits":[{"find":"不","replace":"部"}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply("never merge", """{"edits":[{"find":"never","replace":"ever"}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply("先跑 make test --dry-run", """{"edits":[{"find":"test","replace":"text"}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply("执行命令 mytool status", """{"edits":[{"find":"mytool","replace":"mytools"}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply("先跑三份", """{"edits":[{"find":"三","replace":"伞"}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply("我我我", """{"edits":[{"before":"我我","find":"我","replace":"窝"}]}""", "", out _));
        Assert.Null(AgentProofreading.Apply("use four", """{"edits":[{"find":"four","replace":"your"}]}""", "", out _));
        Assert.Equal("用vLLM测v1.2", AgentProofreading.Apply("用VLM测v1.2", CorrectVlm, "", out _));
    }

    [Fact]
    public void ContextualTermsAndDisfluenciesAreCorrectedWithoutTouchingTheOtherClauses()
    {
        const string glossary = "GEAK <- Geek, B 克\nMono Kernel <- Monocle";
        const string text = "呃，我我我，先用 32，不对，改 64。变量 D 可为空。提交这个 PR 以后，这个 D 可要能支持 Monocle 的性能优化。先别合并。";
        const string reply = """{"edits":[{"find":"呃，","replace":""},{"find":"我我我，","replace":"我"}]}""";
        Assert.Equal("我先用 32，不对，改 64。变量 D 可为空。提交这个 PR 以后，这个 GEAK 要能支持 Mono Kernel 的性能优化。先别合并。",
            AgentProofreading.Apply(text, reply, glossary, out _));
        Assert.Equal("请你来安排这个分支，慢慢来，看看结果。", AgentProofreading.Apply("请你来呃安排这个。分支，慢慢来，看看结果。",
            """{"edits":[]}""", "", out _));
        const string none = """{"edits":[]}""";
        foreach (var keep in new[] { "变量 D 可为空。", "这个 D 可要能支持普通业务。", "运行 `这个 D 可要能支持 Monocle`" })
            Assert.Equal(keep, AgentProofreading.Apply(keep, none, glossary, out _));
        Assert.Equal(text.Replace("呃，我我我，", "我"), AgentProofreading.Apply(text, none, glossary + "\n另一项 <- P 克", out _));
    }

    [Fact]
    public void ProofreadingValidatesProviderCompletionMarkers()
    {
        Assert.Equal((null, false), ChatClient.ParseOpenAiChunk("""{"choices":[],"usage":{"total_tokens":9}}""", requireComplete: true));
        Assert.Throws<LlmException>(() => ChatClient.ParseOpenAiChunk("""{"choices":[{"finish_reason":4}]}""", requireComplete: true));
        Assert.Throws<LlmException>(() => ChatClient.ParseOllamaLine("""{"done":true,"done_reason":"length"}""", requireComplete: true));
    }

    [Fact]
    public async Task ShortAgentDictationCanStillCorrectAHomophone()
    {
        var server = new FakeServer(_ => FakeServer.Sse("""{"edits":[{"find":"在","replace":"再"}]}"""));
        using var pipeline = Create(server, app: "Wave.exe");
        await pipeline.ProcessAsync(Recognized("在试试"));
        Assert.Equal("再试试", pipeline.LastOutput);
    }

    [Fact]
    public async Task LongAgentInstructionRetainsEveryCharacterOutsideTheCorrection()
    {
        var repeated = string.Concat(Enumerable.Repeat("我先用 32，不对，改 64。走完前一步才跑 make test --dry-run。\n", 80));
        string input = repeated + "再用 VLM 对一次数字。\r\n\r\n先别合并，等我确认！";
        using var pipeline = Create(new FakeServer(_ => FakeServer.Sse(CorrectVlm)), app: "Codex.exe");
        await pipeline.ProcessAsync(Recognized(input));
        Assert.Equal(["paste:" + input.Replace("VLM", "vLLM", StringComparison.Ordinal)], _output.Events);
    }

    [Fact]
    public async Task SamplesDistinguishCheckedUnchangedFromFallbackServiceFailureAndDisabled()
    {
        using var pipeline = Create(new FakeServer(_ => FakeServer.Sse("""{"edits":[]}"""),
            _ => FakeServer.Sse("""{"edits":[{"find":"32","replace":"64"}]}"""),
            _ => FakeServer.Sse("""{"edits":[{"find":"32","replace":"64"}]}""")), app: "Wave.exe");
        await pipeline.ProcessAsync(Recognized("先用 32。") with { RecordingId = 1 });
        await pipeline.ProcessAsync(Recognized("先用 32。") with { RecordingId = 2 });
        _store.Update(c => c.Llm.ApiKey = "");
        await pipeline.ProcessAsync(Recognized("先用 32。") with { RecordingId = 3 });
        _store.Update(c => c.Llm.Enabled = false);
        await pipeline.ProcessAsync(Recognized("先用 32。") with { RecordingId = 4 });
        var rows = pipeline.Samples.Search("Wave").OrderBy(s => s.Number).ToArray();
        Assert.Equal(new[] { SampleStatus.Unchanged, SampleStatus.FellBack, SampleStatus.ServiceFailed, SampleStatus.Disabled }, rows.Select(s => s.Status));
        Assert.All(rows, s => { Assert.Equal("先用 32。", s.Raw); Assert.Equal(typeof(PolishProfile).Assembly.GetName().Version!.ToString(3), s.Version); });
        Assert.Equal(rows[0].Input, rows[0].Output);
    }

    [Fact]
    public async Task SilentAndFailedOrdinaryRecordingsAreAvailableForDiagnosis()
    {
        using var pipeline = Create(new FakeServer(_ => FakeServer.Sse("unused")), app: "Wave.exe");
        await pipeline.ProcessAsync(Recognized("") with { RecordingId = 1 });
        await pipeline.ProcessAsync(Recognized("") with
            { RecordingId = 2, Recognition = Task.FromException<CapsWriter.Asr.AsrSessionResult>(new IOException("识别出错")) });
        var samples = pipeline.Samples.Search("Wave");
        Assert.Equal(SampleStatus.RecognitionFailed, samples[0].Status);
        Assert.Equal("识别出错", samples[0].Detail);
        Assert.Equal(SampleStatus.NoSpeech, samples[1].Status);
        Assert.Empty(History);
    }

    [Fact]
    public void TeamsCanRemoveRepeatedClausesWithoutLosingAUniqueDeadlineOrNegation()
    {
        string repeated = string.Concat(Enumerable.Repeat("请在 16:00 前核对日志，", 12)) + "先别给客户。";
        Assert.Equal(GuardVerdict.TooShort, PolishGuard.Check(repeated, "请在 16:00 前核对日志，先别给客户。"));
        Assert.Equal(GuardVerdict.Ok, TeamsMessage.Check(repeated, "请在 16:00 前核对日志，先别给客户。"));
        Assert.Equal(GuardVerdict.TooShort, TeamsMessage.Check(repeated, "请核对日志，先别给客户。"));
        Assert.Equal(GuardVerdict.TooShort, TeamsMessage.Check(repeated, "请在 16:00 前发给客户。"));
    }

    [Fact]
    public void StructuredTeamsFormatsIndependentRequestsAndChecksHistoricalDates()
    {
        Assert.Equal("两件事请分别确认。\n1. 小林今天核一下 8 组数据。\n2. 小陈明早更新说明。\n目前只拿到 32 组。",
            TeamsMessage.ReadStructure("""{"lead":"两件事请分别确认。","items":["1. 小林今天核一下 8 组数据。","- 小陈明早更新说明。"],"background":"目前只拿到 32 组。"}"""));
        Assert.False(TeamsMessage.KeepsNumbers("缺 8 组", "请核实缺的 8 组。", "请核实数据。"));
        Assert.Null(TeamsMessage.ReadStructure("""{"lead":"未完成","items":["单项"]}"""));
        TeamsReference[] history = [new("其他项目周六 17:30 发版。", false)];
        Assert.True(TeamsMessage.BorrowsDate("我还在等回复", "我周六会发。", history));
        Assert.False(TeamsMessage.BorrowsDate("星期六我再确认", "我周六再确认。", history));
        Assert.Equal("收到", TeamsMessage.KeepAcknowledgement("收到", "收到，谢谢。"));
    }

    [Theory]
    [InlineData("ms-teams.exe")]
    [InlineData("Slack.exe")]
    [InlineData("WeiXin.exe")]
    public async Task LongChatMessageRetriesMalformedStructureWithoutDeliveringJson(string app)
    {
        const string input = "昨天只拿到一台机器，另外一台能不能到还没有确认。我知道大家在等，但今天不能把日期定下来。请先帮我核对另一台什么时候能到，如果下午还没回信，也请告诉我一声，我好更新排期。";
        var server = new FakeServer(_ => FakeServer.Sse("""{"lead":"不完整"}"""), _ => FakeServer.Sse(
            """{"lead":"请先确认另一台机器什么时候能到，如果下午还没回信，也请告诉我一声，我好更新排期。","items":[],"background":"昨天只拿到一台，另一台还没确认。我知道大家在等，但今天还不能定日期。"}"""), _ => FakeServer.Sse("""{"keep":true}"""));
        using var pipeline = Create(server, c => c.Llm.OutputMode = LlmOutputMode.Streaming, app: app, profile: Sections);
        await pipeline.ProcessAsync(Recognized(input));
        Assert.Equal(3, server.Calls);
        Assert.Contains("json_object", server.Bodies[0]);
        Assert.StartsWith("请先确认", pipeline.LastOutput);
        Assert.Contains("\n昨天只拿到一台", pipeline.LastOutput);
        Assert.DoesNotContain("{", Assert.Single(_output.Events));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongTeamsReviewCanClarifyButCannotDropANumber(bool drop)
    {
        const string text = "昨天的日志我重新看过一遍了，第一批是 32 组，第二批是 64 组，这两批都还需要再核实。麻烦今天下班以前把结果发给我，不确定的话也先告诉我一声，客户那边由我来回复。";
        const string draft = """{"lead":"麻烦今天下班前核实两批并告诉我结果，不确定也请说一声。","items":[],"background":"昨天我又看过日志，第一批 32 组，第二批 64 组；客户由我回复。"}""";
        var revised = """{"lead":"请在今天下班前核实第一批 32 组和第二批 64 组，即使没确认也告诉我一声。","items":[],"background":"昨天我又看过日志，客户由我回复。"}""";
        if (drop) revised = revised.Replace("64 组", "数据");
        using var pipeline = Create(new FakeServer(_ => FakeServer.Sse(draft), _ => FakeServer.Sse(revised)), app: "Teams.exe", profile: Sections);
        await pipeline.ProcessAsync(Recognized(text));
        Assert.Contains("64", pipeline.LastOutput);
        Assert.StartsWith(drop ? "麻烦" : "请在", pipeline.LastOutput);
        Assert.Single(_output.Events);
    }

    /// <summary>The comparator of the evaluation: 1.5.7, long messages as lead, items and background.</summary>
    private static readonly PolishProfile Sections = PolishProfile.Default with { TeamsRewrite = false };
    private static readonly PolishProfile LedgerFirst = PolishProfile.Default with { TeamsLedger = true };

    private const string Explanation = "方案决策准确性指的是选对方案的概率，比如说有5个方向只有一个是对的。然后 Opus 的准确率是0.65，DeepSeek 是0.61，加了 Skills 以后 Opus 到1.0，DeepSeek 到0.87。然后还有一个问题是它每次切换的时候都需要。";
    private const string ExplanationMessage = "方案决策准确性指选对方案的概率，比如 5 个方向里只有一个是对的。\\n加 Skills 前后：\\nOpus：0.65 → 1.0\\nDeepSeek：0.61 → 0.87\\n还有一个问题：它每次切换的时候都需要……";
    private static string LedgerReply(string message, string unfinished = "它每次切换的时候都需要") =>
        $$"""{"kind":"说明","reply":"","points":["方案决策准确性指选对方案的概率","Opus 0.65，加 Skills 后 1.0","DeepSeek 0.61，加 Skills 后 0.87"],"unfinished":"{{unfinished}}","message":"{{message}}"}""";

    [Fact]
    public async Task LongChatMessageIsWrittenLedgerFirstAndCheckedAgainstTheLedger()
    {
        // A draft without its ledger is asked for again; the complete one is reviewed and kept.
        var server = new FakeServer(_ => FakeServer.Sse("""{"message":"只有正文"}"""),
            _ => FakeServer.Sse(LedgerReply(ExplanationMessage)), _ => FakeServer.Sse("""{"keep":true}"""));
        using var pipeline = Create(server, app: "ms-teams.exe", title: "聊天 | Project discussion | Microsoft Teams", profile: LedgerFirst);
        await pipeline.ProcessAsync(Recognized(Explanation));
        Assert.Equal(3, server.Calls);
        Assert.Contains("json_object", server.Bodies[0]);
        Assert.Contains("收件人：群聊“Project discussion”", UserMessage(server.Bodies[0]));
        Assert.Contains("unfinished", UserMessage(server.Bodies[0]));
        Assert.Equal(ExplanationMessage.Replace("\\n", "\n"), pipeline.LastOutput);
        Assert.True(Assert.Single(History).Polished);
    }

    [Theory]
    [InlineData("方案决策准确性指选对方案的概率。Opus：0.65 → 1.0，DeepSeek：0.61 → 0.87。它每次切换都需要重新加载，你怎么看？", GuardVerdict.CompletedSentence)]
    [InlineData("方案决策准确性指选对方案的概率。Opus：0.65 → 1.0，DeepSeek 到 0.87。它每次切换的时候都需要……", GuardVerdict.DroppedFact)]
    public async Task ALedgerMessageThatCompletesTheSentenceOrDropsANumberIsAskedForAgain(string bad, GuardVerdict verdict)
    {
        var server = new FakeServer(_ => FakeServer.Sse(LedgerReply(bad)), _ => FakeServer.Sse(LedgerReply(ExplanationMessage)),
            // The review may not take the open end or a number away either.
            _ => FakeServer.Sse(JsonSerializer.Serialize(new { message = bad })));
        using var pipeline = Create(server, app: "ms-teams.exe", profile: LedgerFirst);
        await pipeline.ProcessAsync(Recognized(Explanation));
        Assert.Equal(3, server.Calls);
        Assert.Contains(PolishGuard.RetryNote(verdict), UserMessage(server.Bodies[1]));
        Assert.Equal(ExplanationMessage.Replace("\\n", "\n"), pipeline.LastOutput);
    }

    [Fact]
    public void ChatChecksCoverNumbersNegationAddedQuestionsAndUnfinishedSentences()
    {
        const string spoken = "这边针对 expert skill 的实验做出来了，这个实验表明，确实有帮助模型决策的能力。针对于，他每次好像换的时候都需要。";
        Assert.True(TeamsMessage.EndsUnfinished(spoken));
        Assert.True(TeamsMessage.EndsUnfinished("这个是 PR 的验证报告，看一下这个是否，嗯。"));
        Assert.False(TeamsMessage.EndsUnfinished("我再补一些相关实验，把结果贴出来。"));
        Assert.False(TeamsMessage.EndsUnfinished("就是这样的。"));
        Assert.True(TeamsMessage.EndsUnfinished("鸡哥，我想问一下，多拜是支持和？"));
        // A measure word or the end of a word is not a sentence left open.
        Assert.False(TeamsMessage.EndsUnfinished("后边可能还会拿上你跟阿 Sir 再去对齐一把。"));
        Assert.False(TeamsMessage.EndsUnfinished("今天办公室里面挺暖和。"));
        Assert.False(TeamsMessage.EndsUnfinished("这个评审我明天也参与。"));
        Assert.False(TeamsMessage.EndsUnfinished("这个功能我们现在不需要。"));
        // Only looking unfinished does not force "……": the message may stop on the same word.
        Assert.Equal(GuardVerdict.Ok, TeamsMessage.CheckRewrite("这几个数据我这边其实全部都需要。", "这几个数据我全部都需要。"));
        Assert.Equal(GuardVerdict.CompletedSentence, TeamsMessage.CheckRewrite("这几个数据我这边其实全部都需要。", "这几个数据我全部都需要重新核对一遍。"));
        Assert.Equal(GuardVerdict.CompletedSentence, TeamsMessage.CheckRewrite(spoken, "expert skill 的实验做出来了，确实能帮模型做决策。不过它每次切换的时候好像都需要重新加载。"));
        Assert.Equal(GuardVerdict.Ok, TeamsMessage.CheckRewrite(spoken, "expert skill 的实验做出来了，确实能帮模型做决策。\n不过它每次切换的时候好像都需要……"));
        Assert.Equal(GuardVerdict.AddedQuestion, TeamsMessage.CheckRewrite("实验做出来了，确实有帮助。", "实验做出来了，确实有帮助。你那边怎么看？"));
        Assert.Equal(GuardVerdict.Ok, TeamsMessage.CheckRewrite("实验做出来了，你看这个行不行", "实验做出来了，你看行吗？"));

        Assert.Equal(["0.65", "632", "16:00"], TeamsMessage.RequiredNumbers("准确率0.65，PR 632，2个模型，今天 16:00 前"));
        Assert.Equal(["64"], TeamsMessage.RequiredNumbers("先用 32，不对，改 64"));
        Assert.Equal(["20", "06"], TeamsMessage.RequiredNumbers("不是 lab20-05，是 lab20-06"));
        Assert.Null(TeamsMessage.MissingNumber("一共 8,000 条，11:30 开始", "一共 8000 条，11 点半开始。"));
        Assert.Equal("0.61", TeamsMessage.MissingNumber("Opus 0.65，DeepSeek 0.61", "Opus 是 0.65，DeepSeek 略低。"));
        Assert.Equal(GuardVerdict.DroppedFact, TeamsMessage.CheckRewrite("这个 PR 632 今天先别合", "这个 PR 今天先别合。"));
        Assert.Equal(GuardVerdict.DroppedFact, TeamsMessage.CheckRewrite("这个数今天先不能对外发", "这个数今天可以对外发。"));
        Assert.Equal(GuardVerdict.Ok, TeamsMessage.CheckRewrite("不好意思，刚才忘了，没问题", "抱歉，刚才忘了，可以。"));

        // A rambling dictation may shrink a lot, as long as its numbers and terms are still there.
        const string rambling = "那个 GEAK 的 workflow 呢我昨天又看了一遍，然后今天早上我又把 GEAK 的 workflow 翻了一遍，反正这个 workflow 我来来回回看了好多遍，" +
            "看来看去呢它还是原来那个样子，就是说它基本上没有什么变化，我是觉得它跟原来是一样的，PR 632 今天先别合。";
        Assert.Equal(GuardVerdict.TooShort, PolishGuard.Check(rambling, "GEAK 的 workflow 我反复看了很多遍，还是老样子。PR 632 今天先别合。"));
        Assert.Equal(GuardVerdict.Ok, TeamsMessage.CheckRewrite(rambling, "GEAK 的 workflow 我反复看了很多遍，还是老样子。PR 632 今天先别合。"));
        Assert.Equal(GuardVerdict.TooShort, TeamsMessage.CheckRewrite(rambling, "先别合。"));
    }

    [Fact]
    public void TheRecipientsUsualAddressReplacesAMisheardOneButIsNeverAdded()
    {
        var manager = new ChatRecipient("Lin, Ji", ChatRelation.Manager, "吉哥");
        Assert.Equal("吉哥，同步一下当前状态。", TeamsMessage.FormatRewrite("及格。当前，呃，我跟你同步一下当前状态", "吉哥，同步一下当前状态。", [], manager));
        Assert.Equal("同步一下当前状态。", TeamsMessage.FormatRewrite("我跟你同步一下当前状态", "吉哥，同步一下当前状态。", [], manager));
        Assert.Equal("吉哥，我问了方越。", TeamsMessage.FormatRewrite("七哥，我问方月", "吉哥，我问了方越。", [], manager));
        TeamsReference[] earlier = [new("悦姐，上次的报告我看过了。", true)];
        Assert.Equal("今天方便吗？", TeamsMessage.FormatRewrite("今天方便吗？", "悦姐，今天方便吗？", earlier, null));
        Assert.Equal("好的，我今天发。", TeamsMessage.FormatRewrite("好的，我今天发", "吉哥，好的，我今天发。", [], manager));
        Assert.Equal("结果出来了。", TeamsMessage.FormatRewrite("然后，结果出来了", "吉哥，结果出来了。", [], manager));
        Assert.Equal("收到", TeamsMessage.FormatRewrite("收到", "收到，谢谢。", [], manager));
        // The name of the recipient line is not an address either, unless the user said it.
        var colleague = new ChatRecipient("吴哲", ChatRelation.Colleague);
        Assert.Equal("同步一下数据。", TeamsMessage.FormatRewrite("我给你同步一下数据啊", "吴哲，同步一下数据。", [], colleague));
        Assert.Equal("吴哲，同步一下数据。", TeamsMessage.FormatRewrite("吴哲我给你同步一下数据啊", "吴哲，同步一下数据。", [], colleague));
        // Called, but heard as another word of the same length: the corrected name stays.
        Assert.Equal("吴哲，同步一下数据。", TeamsMessage.FormatRewrite("吴者，我给你同步一下数据啊", "吴哲，同步一下数据。", [], colleague));
        Assert.Equal("同步一下数据。", TeamsMessage.FormatRewrite("然后，我给你同步一下数据啊", "吴哲，同步一下数据。", [], colleague));
        // Another way to call the person is the user's choice and comes back.
        Assert.Equal("哲哥，Hello，同步一下数据。", TeamsMessage.FormatRewrite("哲哥，Hello，我给你同步一下数据啊", "吴哲，Hello，同步一下数据。", [], colleague));
        Assert.Equal("我看了，数据没问题。", TeamsMessage.FormatRewrite("我看了，数据没问题", "吴哲，我看了，数据没问题。", [], colleague));
        Assert.Equal("the report is ready.", TeamsMessage.FormatRewrite("the report is ready", "Ji, the report is ready.", [], manager));
        Assert.Equal("the report is ready.", TeamsMessage.FormatRewrite("the report is ready", "Lin, Ji: the report is ready.", [], manager));
        Assert.Equal("Ji, the report is ready.", TeamsMessage.FormatRewrite("hi Ji the report is ready", "Ji, the report is ready.", [], manager));
        Assert.Equal("性能组的数据我看了。", TeamsMessage.FormatRewrite("性能组的数据我看了", "性能组的数据我看了。", [], new ChatRecipient("性能组", ChatRelation.Group)));
        // The model's line breaks stay as they are: no heuristic split of a rewritten message.
        string oneLine = new string('甲', 90) + "。" + new string('乙', 90) + "。";
        Assert.Equal(oneLine, TeamsMessage.FormatRewrite(oneLine, oneLine, [], null));
    }

    [Fact]
    public void AMessageDoesNotWriteAgainWhatTheChatAlreadyHas()
    {
        TeamsReference[] earlier =
        [
            new("目前实验的结论是", true),
            new("老哥，这个接口看起来跟之前对的差异比较大。", true),
            new("别的群里说过：下周的评审材料我来准备。", false),
        ];
        string input = "而在真实 Kernel Lane 的加速比条件下，加速比的提升不高的主要原因是在这个阶段即便选错了，UT 测试也会反馈。";
        Assert.True(TeamsMessage.RepeatsEarlier(input, "目前实验的结论是：在真实 Kernel Lane 的加速比条件下，提升不高的主要原因是在这个阶段即便选错了，UT 测试也会反馈。", earlier));
        Assert.False(TeamsMessage.RepeatsEarlier(input, "在真实 Kernel Lane 的加速比条件下，提升不高的主要原因是在这个阶段即便选错了，UT 测试也会反馈。", earlier));
        // Said again in this dictation, even heard a little differently: it belongs to this message.
        Assert.False(TeamsMessage.RepeatsEarlier("这个接口看起来跟之前对的差一比较大，所以我做了个表", "这个接口看起来跟之前对的差异比较大，所以我做了个表。", earlier));
        // Other chats only lend their wording; their dates are checked elsewhere.
        Assert.False(TeamsMessage.RepeatsEarlier("材料好了", "下周的评审材料我来准备。", earlier));
        Assert.False(TeamsMessage.RepeatsEarlier("材料好了", "材料好了。", null));
        Assert.Contains("之前", PolishGuard.RetryNote(GuardVerdict.RepeatedEarlier));
    }

    [Fact]
    public void ChatContactsResolveTheRecipientFromTheWindowTitle()
    {
        var settings = new ChatSettings();
        var liu = SceneClassifier.Classify("ms-teams.exe", "聊天 | Lin, Ji (Demo-Team) | Microsoft Teams", null);
        Assert.Equal("Lin, Ji (Demo-Team)", liu.ChatName);
        // The department stays on this computer.
        Assert.Equal("收件人：Lin, Ji（同事）", ChatContacts.Resolve(settings, liu)!.Line);
        Assert.Equal("收件人：Lin, Ji（同事，平时称呼“吉哥”）", ChatContacts.Resolve(settings, liu, "吉哥")!.Line);
        SettingsEdits.SetChatContact(settings, "Lin, Ji (Demo-Team)", ChatRelation.Manager, "");
        Assert.Equal("收件人：Lin, Ji（领导，平时称呼“吉哥”）", ChatContacts.Resolve(settings, liu, "吉哥")!.Line);
        SettingsEdits.SetChatContact(settings, "lin, ji (demo-team)", ChatRelation.Manager, "吉总");
        Assert.Equal("收件人：Lin, Ji（领导，平时称呼“吉总”）", ChatContacts.Resolve(settings, liu, "吉哥")!.Line);
        Assert.Single(settings.Contacts);
        // What the user chose stays, also when it is what the name says by itself; only taking it back removes it.
        SettingsEdits.SetChatContact(settings, "Lin, Ji (Demo-Team)", ChatRelation.Colleague, "");
        Assert.Equal(ChatRelation.Colleague, Assert.Single(settings.Contacts).Relation);
        SettingsEdits.ClearChatContact(settings, " lin, ji (Demo-Team) ");
        Assert.Empty(settings.Contacts);

        var group = SceneClassifier.Classify("ms-teams.exe", "聊天 | Client and API review | Microsoft Teams", null);
        Assert.Equal("收件人：群聊“Client and API review”", ChatContacts.Resolve(settings, group, "吉哥")!.Line);
        // An address is of no use in a group, whatever was typed.
        SettingsEdits.SetChatContact(settings, "Client and API review", ChatRelation.Group, "各位");
        Assert.Equal("", Assert.Single(settings.Contacts).Address);
        SettingsEdits.ClearChatContact(settings, "Client and API review");
        Assert.True(ChatContacts.LooksLikePerson("Lee, Jamie"));
        Assert.True(ChatContacts.LooksLikePerson("陈悦"));
        Assert.False(ChatContacts.LooksLikePerson("Kernel agent weekly sync"));
        Assert.False(ChatContacts.LooksLikePerson("性能组"));
        foreach (var title in new[] { "Microsoft Teams", "聊天 | Microsoft Teams", "" })
            Assert.Null(ChatContacts.Resolve(settings, SceneClassifier.Classify("ms-teams.exe", title, null)));
        Assert.Null(SceneClassifier.Classify("WeChat.exe", "微信", null).ChatName);
        Assert.Null(SceneClassifier.Classify("Cursor.exe", "聊天 | 某人", null).ChatName);
    }

    [Fact]
    public void TheRelationJudgedFromTheMessagesAppliesUntilTheUserSetsOne()
    {
        var settings = new ChatSettings();
        var liu = SceneClassifier.Classify("ms-teams.exe", "聊天 | Lin, Ji (Demo-Team) | Microsoft Teams", null);
        SettingsEdits.SetLearnedContact(settings, new LearnedContact { Chat = "lin, ji (demo-team)", Relation = ChatRelation.Manager, Address = "吉哥", Reason = "经常汇报进展", Messages = 23 });
        Assert.Equal("收件人：Lin, Ji（领导，平时称呼“吉哥”）", ChatContacts.Resolve(settings, liu)!.Line);
        // The address of the recent messages is newer than the one found when the chat was judged.
        Assert.Equal("收件人：Lin, Ji（领导，平时称呼“吉总”）", ChatContacts.Resolve(settings, liu, "吉总")!.Line);
        Assert.Equal("收件人：Lin, Ji（领导，平时称呼“吉哥”）", ChatContacts.Resolve(settings, liu, "")!.Line);

        // The user's choice wins, and comes back out when it is taken back.
        SettingsEdits.SetChatContact(settings, "Lin, Ji (Demo-Team)", ChatRelation.Colleague, "");
        Assert.Equal("收件人：Lin, Ji（同事，平时称呼“吉哥”）", ChatContacts.Resolve(settings, liu)!.Line);
        SettingsEdits.SetChatContact(settings, "Lin, Ji (Demo-Team)", ChatRelation.CrossTeam, "林老师");
        Assert.Equal("收件人：Lin, Ji（跨团队同事，平时称呼“林老师”）", ChatContacts.Resolve(settings, liu, "吉总")!.Line);
        SettingsEdits.ClearChatContact(settings, "Lin, Ji (Demo-Team)");
        Assert.Equal(ChatRelation.Manager, ChatContacts.RelationOf(settings, "Lin, Ji (Demo-Team)"));

        // A later judgement replaces the earlier one.
        SettingsEdits.SetLearnedContact(settings, new LearnedContact { Chat = "Lin, Ji (Demo-Team)", Relation = ChatRelation.Colleague });
        Assert.Equal("Lin, Ji (Demo-Team)", Assert.Single(settings.Learned).Chat);
        Assert.Equal("收件人：Lin, Ji（同事）", ChatContacts.Resolve(settings, liu)!.Line);

        // A chat named like a group is one, whatever a stored judgement says.
        var group = SceneClassifier.Classify("ms-teams.exe", "聊天 | 性能组 | Microsoft Teams", null);
        settings.Learned.Add(new LearnedContact { Chat = "性能组", Relation = ChatRelation.Manager, Address = "吉哥" });
        Assert.Equal("收件人：群聊“性能组”", ChatContacts.Resolve(settings, group)!.Line);
    }

    [Fact]
    public void TheSettingsPageListsTheChatsOfTheHistoryLatestFirstThenThoseOnlySet()
    {
        static HistoryItem Row(string title, string output, string app = "ms-teams.exe", string? scene = "Chat", string? source = null, bool polished = true) =>
            new("2026-11-20T10:00:00", output, output, null, app, polished, Source: source, Scene: scene, Title: title);
        var settings = new ChatSettings();
        SettingsEdits.SetChatContact(settings, "Chen, Yue", ChatRelation.CrossTeam, "悦姐");
        SettingsEdits.SetChatContact(settings, "lin, ji (demo-team)", ChatRelation.Manager, "");
        SettingsEdits.SetLearnedContact(settings, new LearnedContact { Chat = "Chen, Ming", Relation = ChatRelation.Colleague, Address = "老哥", Reason = "直接讨论接口细节", Messages = 12 });
        SettingsEdits.SetLearnedContact(settings, new LearnedContact { Chat = "Lin, Ji (Demo-Team)", Relation = ChatRelation.Colleague, Reason = "被用户改过的那一条不显示", Messages = 9 });
        SettingsEdits.SetLearnedContact(settings, new LearnedContact { Chat = "Zhou, Ning", Relation = ChatRelation.CrossTeam, Reason = "介绍自己的团队并客气地请教", Messages = 6 });
        var chats = ChatContacts.Known(settings,
        [
            Row("聊天 | Lin, Ji (Demo-Team)", "吉哥，报告发你了。"),
            Row("聊天 | Project discussion", "大家好，同步一下。"),
            Row("聊天 | Lin, Ji (Demo-Team)", "吉哥，PR 合了。"),
            Row("聊天 | Lin, Ji (Demo-Team)", "七哥，还有一件事。"),
            Row("聊天 | Chen, Ming", "接口变了。"),
            Row("聊天 | Wu, Zhe", "没润色过的不算发过的消息", polished: false),
            Row("", "没有标题"),
            Row("聊天 | 某人", "对选中文字的修改", source: "原文"),
            Row("Chat | 乙", "认不出是哪个聊天服务的网页", app: "msedge.exe"),
            Row("周报 - Message (HTML)", "邮件", app: "OUTLOOK.EXE", scene: "Email"),
        ]);
        Assert.Equal(
        [
            new KnownChat("Wu, Zhe", ChatRelation.Colleague, "", "", false),
            // Judged: its reason and how much was read; the address found then, while the messages here share none.
            new KnownChat("Chen, Ming", ChatRelation.Colleague, "", "老哥", false, "直接讨论接口细节", 12, 1),
            new KnownChat("Lin, Ji (Demo-Team)", ChatRelation.Manager, "", "吉哥", true, Sent: 3),
            new KnownChat("Project discussion", ChatRelation.Group, "", "", false, Sent: 1),
            new KnownChat("Chen, Yue", ChatRelation.CrossTeam, "悦姐", "", true),
            new KnownChat("Zhou, Ning", ChatRelation.CrossTeam, "", "", false, "介绍自己的团队并客气地请教", 6),
        ], chats);
    }

    [Fact]
    public void TheSameChatIsToldByItsNameAndItsUsualAddressComesFromEarlierMessages()
    {
        var history = new TeamsHistory();
        var now = DateTimeOffset.Now;
        var liu = SceneClassifier.Classify("ms-teams.exe", "聊天 | Lin, Ji (Demo-Team) | Microsoft Teams", null);
        var group = SceneClassifier.Classify("ms-teams.exe", "聊天 | Project discussion | Microsoft Teams", null);
        var untitled = SceneClassifier.Classify("ms-teams.exe", "Microsoft Teams", null);
        history.Add("吉哥，上周的报告发你了。", liu, now.AddDays(-9));
        history.Add("吉哥，PR 今天能合入。", liu, now.AddHours(-3));
        history.Add("七哥，我问了方越。", liu, now.AddMinutes(-40));
        history.Add("吉哥，想问一下。", liu, now.AddMinutes(-1));
        for (int i = 0; i < 8; i++) history.Add($"群里的第 {i} 条", group, now.AddMinutes(-30 + i));
        history.Add("没有标题的窗口", untitled, now.AddMinutes(-5));

        var references = history.For(liu, now, 90, 3200, PolishProfile.Default);
        // Oldest first; the message of nine days ago is past the same-chat window and counts with the others.
        Assert.Equal(["吉哥，PR 今天能合入。", "七哥，我问了方越。", "吉哥，想问一下。"], references.Where(r => r.SameChat).Select(r => r.Text));
        Assert.Equal(["- [3 小时前] 吉哥，PR 今天能合入。", "- [40 分钟前] 七哥，我问了方越。", "- [刚才] 吉哥，想问一下。"], references.Where(r => r.SameChat).Select(r => r.AgedLine));
        Assert.Equal(PolishProfile.Default.TeamsOtherItems, references.Count(r => !r.SameChat));
        Assert.Equal("没有标题的窗口", references.Last(r => !r.SameChat).Text);
        Assert.Equal("吉哥", history.UsualAddress(liu, now, 90));
        Assert.Null(history.UsualAddress(group, now, 90));
        // A window without a chat name has no same chat.
        Assert.DoesNotContain(history.For(untitled, now, 90, 3200, PolishProfile.Default), r => r.SameChat);
        // The comparators keep telling the same chat by its verified identifier only.
        Assert.DoesNotContain(history.For(liu, now, 90, 3200), r => r.SameChat);
        Assert.Equal("昨天", TeamsHistory.AgeLabel(TimeSpan.FromHours(30)));
        Assert.Equal("3 天前", TeamsHistory.AgeLabel(TimeSpan.FromDays(3.5)));
    }

    [Fact]
    public async Task LongChatMessagesGoToTheirOwnModelAndMayThink()
    {
        string message = ExplanationMessage.Replace("\\n", "\n");
        var server = new FakeServer(_ => FakeServer.Sse(message), _ => FakeServer.Sse("收到"));
        using var pipeline = Create(server, c => SettingsEdits.SetChatModel(c.Llm, "deepseek-v4-pro"), app: "ms-teams.exe",
            profile: PolishProfile.Default with { TeamsThinking = true });
        await pipeline.ProcessAsync(Recognized(Explanation));
        await pipeline.ProcessAsync(Recognized("收到"));
        var requests = server.Bodies.Select(b => System.Text.Json.Nodes.JsonNode.Parse(b)!).ToArray();
        Assert.Equal("deepseek-v4-pro", requests[0]["model"]!.GetValue<string>());
        Assert.Null(requests[0]["thinking"]);
        Assert.Equal(PolishProfile.Default.ThinkingMaxTokens, requests[0]["max_tokens"]!.GetValue<int>());
        Assert.Equal(_store.Current.Llm.Model, requests[1]["model"]!.GetValue<string>());
        Assert.Equal("disabled", requests[1]["thinking"]!["type"]!.GetValue<string>());
        var llm = new LlmSettings { Model = "deepseek-flash", ChatModel = "deepseek-v4-pro" };
        SettingsEdits.SetChatModel(llm, " DeepSeek-Flash ");
        Assert.Equal("", llm.ChatModel);
    }

    [Fact]
    public async Task ReasoningKeepsAThinkingRequestAliveUntilTheAnswerStarts()
    {
        static string Chunk(string field, string text) => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new Dictionary<string, string> { [field] = text } } } }) + "\n\n";
        string message = ExplanationMessage.Replace("\\n", "\n");
        var body = new SlowStream([Chunk("reasoning_content", "先"), Chunk("reasoning_content", "想"), Chunk("reasoning_content", "一想"),
            Chunk("content", message), "data: [DONE]\n\n"], TimeSpan.FromMilliseconds(400));
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
        var scene = SceneClassifier.Classify("ms-teams.exe", "Chat | 林吉 | Microsoft Teams", null);
        var request = new LlmRunRequest
        {
            Service = new LlmService("deepseek", "https://example.invalid", "key", "deepseek-flash"),
            Content = Explanation,
            Scene = scene,
            // Shorter than the whole of the thinking, longer than the gap between two pieces of it.
            FirstTokenSeconds = 0.9, IdleSeconds = 0.9, TotalSeconds = 20,
        };
        var runner = new LlmRunner(new ChatClient(server));
        var plain = await runner.RunAsync(request);
        Assert.Equal(LlmErrorKind.Timeout, plain.Error);
        body.Rewind();
        var thinking = await runner.RunAsync(request with { Profile = PolishProfile.Default with { TeamsThinking = true } });
        Assert.Null(thinking.Error);
        Assert.Equal(message, thinking.Text);
    }

    /// <summary>A response body that arrives piece by piece.</summary>
    private sealed class SlowStream(string[] pieces, TimeSpan gap) : Stream
    {
        private int _next;
        public void Rewind() => _next = 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_next >= pieces.Length) return 0;
            await Task.Delay(gap, cancellationToken);
            var bytes = Encoding.UTF8.GetBytes(pieces[_next++]);
            bytes.CopyTo(buffer);
            return bytes.Length;
        }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void AllChatPlatformsSendIdenticalMessagesWithIdenticalHistory()
    {
        const string input = "收到，请确认后告诉我。";
        TeamsReference[] history = [new("这一项昨天已复核。", true), new("还有一件事待核实。", false)];
        var requests = new[] { "ms-teams.exe", "WeiXin.exe", "Slack.exe" }.Select(app =>
            MessageBuilder.Build(PolishProfile.Default, input, [], [], "", null,
                SceneClassifier.Classify(app, "", null), history)).ToArray();
        Assert.Contains("场景：聊天\n\n", requests[0][1].Content);
        Assert.Equal(requests[0].ToArray(), requests[1].ToArray());
        Assert.Equal(requests[0].ToArray(), requests[2].ToArray());
    }

    [Fact]
    public void TeamsNeverUsesGenericHistoryEvenWhenOnlyItIsAvailable()
    {
        var scene = SceneClassifier.Classify("msedge.exe", "Chat | Outlook 项目群 | Microsoft Teams - Microsoft Edge", null);
        Assert.True(scene.IsTeams);
        var messages = MessageBuilder.Build(PolishProfile.Default, "收到", [], ["其他应用的上下文"], "", null, scene);
        Assert.DoesNotContain("其他应用的上下文", messages[^1].Content);
    }

    [Fact]
    public void LongTeamsParagraphBreaksAtTheRequestWithoutChangingContent()
    {
        const string reason = "我昨天又看了一遍日志，目前还没查清是上游数据晚了还是测试配置出了问题。我们只知道 v1.2 的记录从下午才开始，上午那部分还得核实。";
        const string action = "麻烦你先确认一下备份，把缺的时间段告诉我。如果备份里也没有，今天先别把这份结果发给客户。";
        Assert.Equal(reason + "\n" + action, TeamsMessage.Format(reason + action, reason + action, []));
        Assert.Equal(reason + "\n" + action, TeamsMessage.Format(reason + action, reason + "\n" + action, []));
        Assert.Equal("好，收到。", TeamsMessage.Format("好，收到。", "好，收到。", []));
    }

    [Fact]
    public void TeamsDropsBorrowedAddressButKeepsAnAddressSpokenInThisMessage()
    {
        TeamsReference[] earlier = [new("悦姐，上次的报告我看过了。", true)];
        Assert.Equal("今天方便吗？", TeamsMessage.Format("今天方便吗？", "悦姐，今天方便吗？", earlier));
        Assert.Equal("悦姐，今天方便吗？", TeamsMessage.Format("月姐今天方便吗", "悦姐，今天方便吗？", earlier));
    }

    [Fact]
    public void ProofreadingRetryIdentifiesAllInvalidEditsAndShowsTheVerifiedSubset()
    {
        const string reply = """{"edits":[{"find":"32","replace":"64"},{"find":"先别合并","replace":"马上合并"},{"find":"VLM","replace":"vLLM"}]}""";
        Assert.Null(AgentProofreading.Apply(LongInstruction, reply, "", out var reason));
        Assert.Contains("32", reason);
        Assert.Contains("先别合并", reason);
        Assert.Contains("""{"find":"VLM","replace":"vLLM"}""", reason);
    }

    [Theory]
    [InlineData(false, LlmOutputMode.Streaming)]
    [InlineData(true, LlmOutputMode.Streaming)]
    [InlineData(true, LlmOutputMode.WhenComplete)]
    public async Task NotepadReceivesExactlyOnePastePerDictation(bool polish, LlmOutputMode mode)
    {
        string[] texts = ["我爱你", "慢慢来，看看窗外", new string('甲', 180) + "长行结束", "第一段\n第二段\n最后一段"];
        var server = new FakeServer(req => FakeServer.Sse(UserMessage(req.Content!.ReadAsStringAsync().Result).Split(PolishProfile.PrefixInput)[^1]));
        using var pipeline = Create(server, c => { c.Llm.Enabled = polish; c.Llm.OutputMode = mode; }, app: "Notepad.exe");
        foreach (string text in texts) await pipeline.ProcessAsync(Recognized(text));
        Assert.Equal(texts.Select(s => "paste:" + s), _output.Events);
    }

    /// <summary>
    /// 11/26: a 327-character single line typed into Wave arrived scrambled (Wave forwards each key as its own
    /// unordered RPC). Every program now gets each result as one paste, whatever its length and line count.
    /// </summary>
    [Theory]
    [MemberData(nameof(OnePasteCases))]
    public async Task EveryProgramReceivesExactlyOnePastePerDictation(string app, bool polish, LlmOutputMode mode)
    {
        string[] texts = ["慢慢来，看看窗外", new string('甲', 320) + "长行结束", "第一段\n第二段\n最后一段"];
        var server = new FakeServer(req => FakeServer.Sse(UserMessage(req.Content!.ReadAsStringAsync().Result).Split(PolishProfile.PrefixInput)[^1]));
        var logged = new List<string>();
        using var pipeline = Create(server, c => { c.Llm.Enabled = polish; c.Llm.OutputMode = mode; }, app: app);
        pipeline.Log = logged.Add;
        foreach (string text in texts) await pipeline.ProcessAsync(Recognized(text));
        Assert.Equal(texts.Select(s => "paste:" + s), _output.Events);
        Assert.Equal(["chars=8, lines=1", "chars=324, lines=1", "chars=12, lines=3"],
            logged.Where(l => l.StartsWith("Output: paste, app=" + app, StringComparison.Ordinal)).Select(l => l.Split(", ", 3)[2].Split(", outcome")[0]));
    }

    public static TheoryData<string, bool, LlmOutputMode> OnePasteCases()
    {
        var cases = new TheoryData<string, bool, LlmOutputMode>();
        foreach (string app in new[] { "Wave.exe", "Cursor.exe", "Code.exe", "WindowsTerminal.exe", "writer.exe" })
        {
            cases.Add(app, false, LlmOutputMode.WhenComplete);
            cases.Add(app, false, LlmOutputMode.Streaming);
        }
        // With polishing, terminals and AI editors go through proofreading, which answers in JSON; the plain echo is for the others.
        cases.Add("writer.exe", true, LlmOutputMode.WhenComplete);
        cases.Add("writer.exe", true, LlmOutputMode.Streaming);
        return cases;
    }

    [Theory]
    [InlineData("Wave.exe", LlmOutputMode.WhenComplete)]
    [InlineData("Wave.exe", LlmOutputMode.Streaming)]
    [InlineData("Cursor.exe", LlmOutputMode.Streaming)]
    [InlineData("WindowsTerminal.exe", LlmOutputMode.Streaming)]
    public async Task ProofreadAgentInputIsPastedOnceWhetherItHasOneLineOrSeveral(string app, LlmOutputMode mode)
    {
        string line = string.Concat(Enumerable.Range(1, 20).Select(i => $"第 {i} 个问题要在三分钟内给我反馈，")) + "用 VLM 测一下。";
        string[] texts = [line, "第一步，用 VLM 测。\n第二步，刷新网页。\n\n第三步，给我反馈。"];
        using var pipeline = Create(new FakeServer(_ => FakeServer.Sse(CorrectVlm)), c => c.Llm.OutputMode = mode, app: app);
        foreach (string text in texts) await pipeline.ProcessAsync(Recognized(text));
        Assert.Equal(texts.Select(s => "paste:" + s.Replace("VLM", "vLLM")), _output.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeamsReferencesSurviveUnrelatedTrafficAndRestart(bool rewrite)
    {
        var history = new DictationHistory(Path.Combine(_dir, "history"), "TEST");
        for (int i = 0; i < 24; i++)
            history.Record($"历史消息{i:D2}", $"历史消息{i:D2}", app: "Teams.exe", title: "Chat | 甲", scene: "Chat");
        const string id = "19:test12345@thread.v2";
        history.Record("网页对话", "网页对话", app: "msedge.exe", scene: "Chat", title: "Chat | 乙", surface: "teams",
            chatKey: ChatIdentity.FromEvidence(id)!.Key);
        history.Record("无法辨认的网页", "无法辨认的网页", app: "msedge.exe", scene: "Chat", title: "Chat | 乙");
        history.Record("未通过的结果", "未通过的结果", app: "Teams.exe", polished: false);
        for (int i = 0; i < 110; i++)
            history.Record($"其他应用{i}", $"其他应用{i}", app: "Codex.exe", scene: "Ai");
        var server = new FakeServer(_ => FakeServer.Sse("收到"));
        using var pipeline = Create(server, c => c.Llm.HistoryPreload = 20, app: "ms-teams.exe", title: $"Chat | {id} | Microsoft Teams",
            profile: rewrite ? null : Sections);
        await pipeline.ProcessAsync(Recognized("收到"));
        var user = UserMessage(Assert.Single(server.Bodies));
        if (rewrite)
        {
            // The message of the same chat is found behind any number of others; a few of those show how the user writes.
            Assert.Contains(MessageBuilder.SameChatHeader + "\n- [刚才] 网页对话", user);
            Assert.Contains(MessageBuilder.OtherChatsHeader + "\n- 历史消息19", user);
            Assert.DoesNotContain("历史消息18", user);
            Assert.DoesNotContain("收件人", user);
        }
        else
        {
            Assert.Contains(MessageBuilder.TeamsReferenceHeader, user);
            Assert.Contains("[同一聊天] 网页对话", user);
            Assert.Contains("[其他或未知聊天] 历史消息05", user);
            Assert.DoesNotContain("历史消息04", user);
        }
        Assert.DoesNotContain("其他应用", user);
        Assert.DoesNotContain("无法辨认", user);
        Assert.DoesNotContain("未通过的结果", user);
        Assert.Equal("teams", History.Last(h => h.Asr == "收到").Surface);
        Assert.Equal(ChatIdentity.FromEvidence(id)!.Key, History.Last(h => h.Asr == "收到").ChatKey);
        Assert.DoesNotContain(id, user);
    }

    [Fact]
    public void TeamsHistoryUsesOnlyCompleteMessagesInsideTimeAndTokenLimits()
    {
        var history = new TeamsHistory();
        var now = DateTimeOffset.Now;
        var scene = SceneClassifier.Classify("ms-teams.exe", "Microsoft Teams", null);
        history.Add("expired", scene, now.AddDays(-91));
        history.Add("今天的事", scene, now.AddDays(-1));
        history.Add(new string('甲', 8000), scene, now);
        foreach (var profile in new[] { null, PolishProfile.Default })
        {
            var reference = Assert.Single(history.For(scene, now, 90, 3200, profile));
            Assert.Equal(("今天的事", false, TimeSpan.FromDays(1)), (reference.Text, reference.SameChat, reference.Age));
        }
    }

    [Theory]
    [InlineData("WeChat.exe", "微信")]
    [InlineData("Telegram.exe", "Telegram")]
    [InlineData("msedge.exe", "朋友 | WhatsApp - Microsoft Edge")]
    public async Task ShortChatAcknowledgementsUseChatPolishingAndKeepTheirOriginalTone(string app, string title)
    {
        var server = new FakeServer(_ => FakeServer.Sse("收到，谢谢您。"));
        using var pipeline = Create(server, c => c.Llm.MinChars = 12, app: app, title: title);
        await pipeline.ProcessAsync(Recognized("收到"));
        Assert.Equal("收到", pipeline.LastOutput);
        Assert.Single(server.Bodies);
        var scene = SceneClassifier.Classify(app, title, null);
        Assert.Equal(scene.ChatPlatform, Assert.Single(History).Surface);
        Assert.True(PolishProfile.Default.LongChat(scene, new string('字', 75)));
        Assert.False(PolishProfile.Default.LongChat(scene, new string('字', 74)));
        Assert.False(PolishProfile.Default.Structures(scene, new string('字', 75)));
        Assert.True(Sections.Structures(scene, new string('字', 75)));
        Assert.False(Sections.Structures(scene, new string('字', 74)));
        Assert.False(Sections.LongChat(scene, new string('字', 75)));
    }

    [Fact]
    public async Task DesktopAndWebShareHistoryOnlyWithinTheSameChatServiceAfterRestart()
    {
        var history = new DictationHistory(Path.Combine(_dir, "history"), "TEST");
        const string link = "https://app.slack.com/client/T00000001/C00000001";
        history.Record("上次留下的资料", "上次留下的资料", app: "Slack.exe", scene: "Chat", title: "#general | 项目甲 | Slack",
            chatKey: ChatIdentity.FromEvidence(link)!.Key);
        history.Record("别组的进展", "别组的进展", app: "chrome.exe", scene: "Chat", title: "#general | 项目乙 | Slack", surface: "slack");
        history.Record("没有发的草稿", "没有发的草稿", app: "Slack.exe", scene: "Chat", polished: false);
        history.Record("另一个编辑请求", "另一个编辑请求", app: "Slack.exe", scene: "Chat", source: "edit");
        history.Record("平台不明的网页", "平台不明的网页", app: "chrome.exe", scene: "Chat", title: "#general");
        for (int i = 0; i < 25; i++)
            history.Record($"家里消息{i:D2}", $"家里消息{i:D2}", app: "WeiXin.exe", scene: "Chat", title: "微信");
        var server = new FakeServer(_ => FakeServer.Sse("收到"));
        using var pipeline = Create(server, c => c.Llm.HistoryPreload = 20, app: "chrome.exe", title: link + " - Google Chrome");
        await pipeline.ProcessAsync(Recognized("收到"));
        var slack = UserMessage(server.Bodies[^1]);
        Assert.Contains(MessageBuilder.SameChatHeader + "\n- [刚才] 上次留下的资料", slack);
        Assert.Contains(MessageBuilder.OtherChatsHeader + "\n- 别组的进展", slack);
        Assert.DoesNotContain("项目甲", slack);
        Assert.DoesNotContain("C00000001", slack);
        Assert.DoesNotContain("家里消息", slack);
        Assert.DoesNotContain("平台不明", slack);
        Assert.DoesNotContain("另一个编辑请求", slack);
        Assert.DoesNotContain("没有发的草稿", slack);
        pipeline.ForegroundAppName = () => "WeChat.exe";
        pipeline.ForegroundTitle = () => "微信";
        await pipeline.ProcessAsync(Recognized("收到"));
        var wechat = UserMessage(server.Bodies[^1]);
        Assert.Contains(MessageBuilder.OtherChatsHeader + "\n- 家里消息20", wechat);
        Assert.DoesNotContain("家里消息19", wechat);
        Assert.DoesNotContain(MessageBuilder.SameChatHeader, wechat);
        Assert.DoesNotContain("上次留下的资料", wechat);
        Assert.DoesNotContain("别组的进展", wechat);
    }

    [Fact]
    public async Task BrowserChatNeverEntersTheBrowserAgentsContextEvenAfterRestart()
    {
        const string slack = "https://app.slack.com/client/T00000001/C00000001 - Google Chrome";
        const string secret = "这个项目的内部预算只有三万元。";
        const string unknown = "另一段平台来源不明的私聊。";
        const string instruction = "看一下这个文件，列出其中的日期。";
        const string agentReply = """{"edits":[]}""";
        var liveServer = new FakeServer(_ => FakeServer.Sse(secret), _ => FakeServer.Sse(agentReply));
        using (var pipeline = Create(liveServer, app: "chrome.exe", title: slack))
        {
            await pipeline.ProcessAsync(Recognized(secret));
            Assert.Equal("slack", Assert.Single(History).Surface);
            pipeline.ForegroundTitle = () => "Claude - Google Chrome";
            await pipeline.ProcessAsync(Recognized(instruction));
            Assert.DoesNotContain(secret, UserMessage(liveServer.Bodies[1]));
        }

        new DictationHistory(Path.Combine(_dir, "history"), "TEST").Record(unknown, unknown, app: "chrome.exe", scene: "Chat");
        var restoredServer = new FakeServer(_ => FakeServer.Sse(agentReply), _ => FakeServer.Sse("收到"));
        using var restored = Create(restoredServer, c => c.Llm.HistoryPreload = 20, app: "chrome.exe", title: "Claude - Google Chrome");
        await restored.ProcessAsync(Recognized(instruction));
        string agent = UserMessage(restoredServer.Bodies[0]);
        Assert.Contains("场景：AI 指令", agent);
        Assert.DoesNotContain(secret, agent);
        Assert.DoesNotContain(unknown, agent);
        restored.ForegroundTitle = () => slack;
        await restored.ProcessAsync(Recognized("收到"));
        Assert.Contains(secret, UserMessage(restoredServer.Bodies[1]));
        Assert.DoesNotContain(unknown, UserMessage(restoredServer.Bodies[1]));
    }

    [Fact]
    public async Task CrossApplicationTrafficDoesNotEvictLiveTeamsContextAndClearResetsIt()
    {
        var server = new FakeServer(req => FakeServer.Sse(UserMessage(req.Content!.ReadAsStringAsync().Result).Split(PolishProfile.PrefixInput)[^1]));
        using var pipeline = Create(server, c => { c.General.SaveAudio = false; c.Llm.MinChars = 0; });
        string app = "msedge.exe", title = "Chat | 甲 | Microsoft Teams - Microsoft Edge";
        pipeline.ForegroundAppName = () => app;
        pipeline.ForegroundTitle = () => title;
        await pipeline.ProcessAsync(Recognized("第一条 Teams 消息"));
        app = "writer.exe"; title = "笔记";
        for (int i = 0; i < 101; i++) await pipeline.ProcessAsync(Recognized($"编辑器里的第 {i} 条"));
        app = "Teams.exe"; title = "Chat | 乙 | Microsoft Teams";
        await pipeline.ProcessAsync(Recognized("新的对话"));
        var user = UserMessage(server.Bodies[^1]);
        Assert.Contains(MessageBuilder.OtherChatsHeader + "\n- 第一条 Teams 消息", user);
        Assert.DoesNotContain("编辑器里的", user);
        pipeline.ClearHistory();
        await pipeline.ProcessAsync(Recognized("收到"));
        Assert.DoesNotContain(MessageBuilder.OtherChatsHeader, UserMessage(server.Bodies[^1]));
        Assert.DoesNotContain(MessageBuilder.SameChatHeader, UserMessage(server.Bodies[^1]));
    }
}
