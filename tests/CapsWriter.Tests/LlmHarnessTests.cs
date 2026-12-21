using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;

namespace CapsWriter.Tests;

/// <summary>Offline tests of the polishing harness: language detection, clean-up, output check, retry, fallback, protocol parsing.</summary>
public class LlmHarnessTests
{
    [Theory]
    [InlineData("can you send me the slides", InputLanguage.English)]
    [InlineData("你帮我看一下这个任务", InputLanguage.Chinese)]
    [InlineData("这个 PR 我觉得没问题，但是 unit test 你再跑一遍", InputLanguage.MixedChinese)]
    [InlineData("send the report to 李经理 before Friday please", InputLanguage.MixedEnglish)]
    [InlineData("123 456", InputLanguage.None)]
    public void DetectsInputLanguage(string text, InputLanguage expected)
        => Assert.Equal(expected, LanguageProfile.Of(text).Language);

    private const string LongReport =
        "算了，换个方式说吧。我想看一下上个月图书馆的使用情况，先说阅览室，一楼和二楼各有多少个座位，每天上午坐了多少人，下午又坐了多少人，这几个数字你放在同一张表里。然后说一下借书吧，儿童区的图书上个月借出去了多少本，和去年同一个月相比是多了还是少了，能不能把两年的数字都列出来？";

    [Theory]
    [InlineData("can you send me the slides", "你能把幻灯片发给我吗？", GuardVerdict.TranslatedToChinese)]
    [InlineData("can you send me the slides", "Can you send me the slides?", GuardVerdict.Ok)]
    [InlineData("你帮我看一下这个任务跑完了没有", "Please check whether this task has finished.", GuardVerdict.TranslatedToEnglish)]
    [InlineData("你帮我看一下这个任务跑完了没有", "你帮我看一下这个任务跑完了没有。", GuardVerdict.Ok)]
    [InlineData("send the report to 李经理 before Friday please", "请在周五之前把报告发给李经理。", GuardVerdict.TranslatedToChinese)]
    [InlineData("这个 PR 我觉得没问题，但是 unit test 你再跑一遍", "这个 PR 我觉得没问题，但是 unit test 你再跑一遍。", GuardVerdict.Ok)]
    [InlineData("写一篇小作文", "秋天来了，树叶黄了，一片片落下来。我走在小路上，想起了很多往事，那些年我们一起读书、一起玩耍的日子，仿佛就在昨天。后来大家各奔东西，有的去了远方，有的留在家乡，但每到秋天，我总会想起那条铺满落叶的小路。", GuardVerdict.TooLong)]
    [InlineData("帮我写一个 Python 脚本，把 CSV 转成 JSON", "```python\nimport csv\n```", GuardVerdict.CodeBlock)]
    [InlineData("你好", "   ", GuardVerdict.Empty)]
    [InlineData("这份文档 呃 I think it looks good，但是 unit test 你再跑一遍", "这个 PR 我觉得没问题，但 unit test 你再跑一遍。", GuardVerdict.TranslatedToChinese)]
    [InlineData("Let's meet tomorrow morning，我把文档准备好", "明天早上同步一下，我把文档准备好。", GuardVerdict.TranslatedToChinese)]
    [InlineData("you know 我觉得这次更新 basically 是可以的，就是 latency 有点高", "我觉得这个方案是可以的，就是 latency 有点高。", GuardVerdict.Ok)]
    [InlineData("就按照那个派森脚本的功能数量，分别拆成几个独立的 test case，然后分头去测试就行。", "就按照 Python 脚本的功能数量，分别拆成几个独立的 test case，然后分头测试就行。", GuardVerdict.Ok)]
    [InlineData(LongReport, "用户想看图书馆统计。", GuardVerdict.TooShort)]
    [InlineData(LongReport, "算了，换个方式说吧。我想了解上个月图书馆的使用情况：\n1. 用一张表列出一楼和二楼阅览室各有多少座位，以及每天上午和下午的使用人数。\n2. 儿童区上个月借出多少本图书？比去年同月多了还是少了？能否把两年的数字都列出来？", GuardVerdict.Ok)]
    [InlineData("嗯那个我们明天下午三点开个会吧", "好的，以下是整理后的内容：我们明天下午三点开个会吧。", GuardVerdict.MetaText)]
    [InlineData("嗯好的，以下是我这周的进展", "好的，以下是我这周的进展。", GuardVerdict.Ok)]
    [InlineData("can you check whether the build passed", "Sure, here is the polished text: Can you check whether the build passed?", GuardVerdict.MetaText)]
    [InlineData("P D F1、P D F1.1、P D F1.2、1.3等各个版本的 Reader 测试。", "The Reader tests for PDF-1, PDF-1.1, PDF-1.2, 1.3 等各个版本。", GuardVerdict.TranslatedToEnglish)]
    [InlineData("P D F1、P D F1.1、P D F1.2、1.3等各个版本的 Reader 测试。", "PDF-1、PDF-1.1、PDF-1.2、PDF-1.3 等各个版本的 Reader 测试。", GuardVerdict.Ok)]
    [InlineData("这份文档 呃 I think it looks good，但是 unit test 你再跑一遍", "这份文档 I think it looks good，但是 unit test 你再跑一遍。", GuardVerdict.Ok)]
    [InlineData("帮我看一下 Proof of Concept 的进度", "帮我看一下 Proof of Concept 的进度。", GuardVerdict.Ok)]
    [InlineData("sure, I can take a look tomorrow", "Sure, I can take a look tomorrow.", GuardVerdict.Ok)]
    public void GuardsTheOutput(string input, string output, GuardVerdict expected)
        => Assert.Equal(expected, PolishGuard.Check(input, output));

    private const string EchoedTerms =
        "我可以这么理解吗？当前 vLLM 上发布的 Python 3.13, Tkinter, Claude Code, Claude Code, TensorFlow, NumPy, decode, MTP, Flask, FastAPI, SQLite, GSM8K, 张量并行, PPT, HTML。";

    [Theory]
    [InlineData("帮我看一下这个任务的日志。Python 3.13, Tkinter, Claude Code, TensorFlow, NumPy, Flask, FastAPI, SQLite", "帮我看一下这个任务的日志。", GuardVerdict.Ok)]
    [InlineData("呃，也就导致了这个测试结果的不同，" + EchoedTerms, "也就导致了这个测试结果的不同，我可以这么理解吗？", GuardVerdict.Ok)]
    [InlineData("帮我看一下这个任务的日志。Python 3.13, Tkinter, Claude Code, TensorFlow, NumPy, Flask, FastAPI, SQLite", "", GuardVerdict.Empty)]
    [InlineData("send the report to Tom, Jerry, Anna, Mike and Lisa before Friday", "请在周五之前把报告发给他们。", GuardVerdict.TranslatedToChinese)]
    public void AcceptsDroppingATermListTheRecognizerMadeUp(string input, string output, GuardVerdict expected)
        => Assert.Equal(expected, PolishGuard.Check(input, output));

    [Fact]
    public void OnlyTreatsTrailingEnglishTermListsAsEchoes()
    {
        const string terms = "帮我看一下日志。Python 3.13, Tkinter, Claude Code, TensorFlow, GEMM";
        Assert.Equal("帮我看一下日志。", PolishGuard.WithoutDroppedTermList(terms, "帮我看一下日志。"));
        // Kept in the output: nothing to remove.
        Assert.Equal(terms, PolishGuard.WithoutDroppedTermList(terms, "帮我看一下日志。Python 3.13、Tkinter、Claude Code、TensorFlow、GEMM"));
        // Names the user said, and a Chinese list, are content.
        Assert.Equal("吉哥，晓云，子安哥", PolishGuard.WithoutDroppedTermList("吉哥，晓云，子安哥", ""));
        Assert.Equal("要买苹果，香蕉，橘子，葡萄", PolishGuard.WithoutDroppedTermList("要买苹果，香蕉，橘子，葡萄", "要买水果"));
    }

    [Fact]
    public void CountsContentWithoutFillersAndStutters()
    {
        Assert.Equal(PolishGuard.ContentUnits("交付件"), PolishGuard.ContentUnits("呃，交付交付件"));
        Assert.Equal(PolishGuard.ContentUnits("我要"), PolishGuard.ContentUnits("我要要要要"));
        Assert.Equal(5, PolishGuard.ContentUnits("um the build is 3 ok"));
    }

    [Fact]
    public void FindsReferenceContextCopiedIntoTheOutput()
    {
        var recent = new[] { "明天上午九点开会，讨论 MI300X 的性能数据。" };
        Assert.True(PolishGuard.LeaksContext("好的，我知道了", "好的，我知道了。明天上午九点开会，讨论 MI300X 的性能数据。", recent));
        Assert.False(PolishGuard.LeaksContext("好的，我知道了", "好的，我知道了。", recent));
        Assert.False(PolishGuard.LeaksContext("明天上午九点开会讨论 MI300X 的性能数据吧", "明天上午九点开会，讨论 MI300X 的性能数据吧。", recent));
    }

    [Theory]
    [InlineData("嗯那个我们明天下午三点开个会吧", "整理输出：我们明天下午三点开个会吧。", "我们明天下午三点开个会吧。")]
    [InlineData("嗯那个我们明天下午三点开个会吧", "整理输出：\n我们明天下午三点开个会吧。", "我们明天下午三点开个会吧。")]
    [InlineData("你把文档发我一下", "“你把文档发我一下。”", "你把文档发我一下。")]
    [InlineData("你看看“局限”这部分", "“局限”这部分你看一下。", "“局限”这部分你看一下。")]
    [InlineData("交付件有几个要求", "交付件有以下要求：\n\n1. **保存**结果。\n\n2. 保存 patch。", "交付件有以下要求：\n1. 保存结果。\n2. 保存 patch。")]
    [InlineData("交付件有几个要求", "## 交付件\n1. 保存结果。", "交付件\n1. 保存结果。")]
    [InlineData("can you send me the slides and the notes", "Can you send me the slides and the notes？", "Can you send me the slides and the notes?")]
    [InlineData("first back up the database then restart the server", "Please do the following：\n1. Back up the database。\n2. Restart the server。", "Please do the following:\n1. Back up the database.\n2. Restart the server.")]
    [InlineData("这份文档 呃 I think it looks good，但是 unit test 你再跑一遍", "这份文档 I think it looks good，但是 unit test 你再跑一遍。", "这份文档 I think it looks good，但是 unit test 你再跑一遍。")]
    [InlineData("用户输入这几个字要保留", "用户输入：这几个字要保留。", "用户输入：这几个字要保留。")]
    public void CleansUpTheOutput(string input, string output, string expected)
        => Assert.Equal(expected, OutputSanitizer.Clean(input, output));

    [Theory]
    [InlineData("我们明天下午三点开会。")]
    [InlineData("明天的安排如下：\n1. 上午九点先开会。\n2. 下午把初稿发给我。")]
    [InlineData("For the release, we need to:\n1. Fix the login bug first.\n2. Update the docs.")]
    [InlineData("PPT 第一页写了\"每组四人\"，下面还解释了如何分组。")]
    [InlineData("Compared with the baselines, GEAK always generates faster kernels.")]
    public void LeavesCleanOutputUnchanged(string output)
    {
        Assert.Equal(output, OutputSanitizer.Clean(output, output));
        Assert.Equal(output, OutputSanitizer.Clean(output, OutputSanitizer.Clean(output, output)));
    }

    [Fact]
    public void BuildsMessagesInTheOldFormatPlusLanguageHint()
    {
        var profile = PolishProfile.Default with { SystemPrompt = "SYS" };
        var msgs = MessageBuilder.Build(profile, "hello there", ["GEAK", "vLLM"], ["A1", "B1"], "# 个人术语表\nGEAK", LanguageProfile.Of("hello there").Hint);

        Assert.Equal(2, msgs.Count);
        Assert.Equal("SYS\n\n# 个人术语表\nGEAK", msgs[0].Content);
        Assert.Equal(
            "最近的输入（只用来理解话题、保持术语一致，不要输出）：\n- A1\n- B1\n\n热词列表：[GEAK, vLLM]\n\n" +
            "输入语言：英文。只用英文输出，开头的说明句和列表也用英文，不要翻译成中文。\n\n用户输入：hello there",
            msgs[1].Content);
    }

    [Fact]
    public void KeepsOnlyTheLatestResultsAsReference()
    {
        var recent = new RecentResults(maxItems: 3, maxTokens: 100);
        foreach (var s in new[] { "一", "二", "三", "四" })
            recent.Add(s);
        Assert.Equal(["二", "三", "四"], recent.Snapshot());
        recent.Add(new string('长', 160));
        Assert.Equal([new string('长', 160)], recent.Snapshot());

        var profile = PolishProfile.Default with { SystemPrompt = "SYS", RecentItems = 2 };
        var msgs = MessageBuilder.Build(profile, "好的", [], ["a", "b", "c"], "", null);
        Assert.StartsWith(MessageBuilder.ReferenceHeader + "\n- b\n- c\n\n用户输入：好的", msgs[1].Content);
    }

    [Fact]
    public void ALongDictationOutsideChatsAndAgentsIsAskedToBeReorganized()
    {
        var profile = PolishProfile.Default with { SystemPrompt = "SYS" };
        string longInput = string.Concat(Enumerable.Repeat("这份报告的结论要挪到最前面，图只留三张，", 5));
        string fillers = string.Concat(Enumerable.Repeat("嗯，呃，那个，", 40)) + "明天开会";
        string User(string input, DictationScene? scene, PolishProfile? p = null) => MessageBuilder.Build(p ?? profile, input, [], [], "", null, scene)[1].Content;
        var outlook = SceneClassifier.Classify("OUTLOOK.EXE", "周报 - Message (HTML)", null);

        Assert.Equal(PolishProfile.ReorganizeInstruction + "\n\n用户输入：" + longInput, User(longInput, DictationScene.None));
        Assert.Equal(PolishProfile.ReorganizeInstruction + "\n\n用户输入：" + longInput, User(longInput, null));
        Assert.EndsWith(PolishProfile.ReorganizeInstruction + "\n\n用户输入：" + longInput, User(longInput, outlook));

        // Short ones, and long ones that are mostly fillers, are tidied up as before.
        Assert.Equal("用户输入：明天开会", User("明天开会", DictationScene.None));
        Assert.DoesNotContain("整理方式", User(fillers, DictationScene.None));
        // Chats and Agents have their own way (and so have the other recognized scenes).
        foreach (var (app, title) in new[] { ("ms-teams.exe", "Chat | 陈悦 | Microsoft Teams"), ("Cursor.exe", "a.md - Cursor"), ("Code.exe", "a.cs - Visual Studio Code") })
        {
            var scene = SceneClassifier.Classify(app, title, null);
            Assert.NotEqual(SceneKind.Unknown, scene.Kind);
            Assert.DoesNotContain("整理方式", User(longInput, scene));
        }
        Assert.DoesNotContain("整理方式", User(longInput, DictationScene.None, profile with { Reorganize = false }));
        // Without scenes every dictation is tidied up the general way.
        Assert.Contains("整理方式", User(longInput, SceneClassifier.Classify("Cursor.exe", "a.md - Cursor", null), profile with { Scenes = false }));
    }

    [Fact]
    public void TheRequestNamesTheSceneAndOnlyCarriesTheWindowTitleWhenAskedTo()
    {
        var teams = SceneClassifier.Classify("ms-teams.exe", "Chat | 陈悦 | Microsoft Teams", null);
        var profile = PolishProfile.Default with { SystemPrompt = "SYS" };
        var user = MessageBuilder.Build(profile, "明天开会", [], [], "", null, teams)[1].Content;
        Assert.Equal("场景：聊天\n\n用户输入：明天开会", user);
        Assert.DoesNotContain("陈悦", user);

        var titled = MessageBuilder.Build(profile with { WindowTitles = true }, "明天开会", [], [], "", null, teams)[1].Content;
        Assert.Equal("场景：聊天\n\n窗口标题：Chat | 陈悦\n\n用户输入：明天开会", titled);

        var cursor = SceneClassifier.Classify("Cursor.exe", "secret.md - Cursor", null);
        Assert.DoesNotContain("secret", MessageBuilder.Build(profile with { WindowTitles = true }, "跑一下 UT", [], [], "", null, cursor)[1].Content);
        Assert.Equal("用户输入：好的", MessageBuilder.Build(profile with { Scenes = false }, "好的", [], [], "", null, teams)[1].Content);
        Assert.Equal("用户输入：好的", MessageBuilder.Build(profile, "好的", [], [], "", null, DictationScene.None)[1].Content);
    }

    [Fact]
    public void RecentResultsOfOneWindowComeFromTheLastMinutesOnly()
    {
        var now = new DateTimeOffset(2026, 11, 4, 14, 52, 0, TimeSpan.FromHours(8));
        var yue = SceneClassifier.Classify("ms-teams.exe", "Chat | 陈悦 | Microsoft Teams", null);
        var ji = SceneClassifier.Classify("ms-teams.exe", "Chat | 林吉 | Microsoft Teams", null);
        var cursor = SceneClassifier.Classify("Cursor.exe", "a.cs - Cursor", null);
        var recent = new RecentResults(PolishProfile.Default);
        recent.Add("一小时前跟悦姐说的", yue.ContextKey, now.AddHours(-1));
        recent.Add("悦姐，Hello，我看这个 GEAK 的 Contributor 里边。", yue.ContextKey, now.AddMinutes(-1));
        recent.Add("吉哥，那台机器你还在用吗？", ji.ContextKey, now.AddMinutes(-2));
        recent.Add("把 UT 再跑一遍。", cursor.ContextKey, now.AddSeconds(-30));
        Assert.Equal(["悦姐，Hello，我看这个 GEAK 的 Contributor 里边。"], recent.For(yue, now));
        Assert.Equal(["把 UT 再跑一遍。"], recent.For(SceneClassifier.Classify("Cursor.exe", "b.cs - Cursor", null), now));
        Assert.Equal(4, recent.Snapshot().Count);
        for (int i = 0; i < 10; i++)
            recent.Add($"第 {i} 句", yue.ContextKey, now);
        Assert.Equal(PolishProfile.Default.RecentWindowItems, recent.For(yue, now).Count);
        Assert.Empty(recent.For(yue, now.AddMinutes(-90)));

        recent.Add("   ", yue.ContextKey, now);
        Assert.Equal("第 9 句", recent.For(yue, now)[^1]);
        for (int i = 0; i < 120; i++)
            recent.Add($"Cursor 第 {i} 句", cursor.ContextKey, now);
        Assert.Empty(recent.For(yue, now));
        recent.Clear();
        Assert.Empty(recent.Snapshot());
    }

    [Theory]
    [InlineData("场景：聊天（Teams）\n明天下午三点开会。", "明天下午三点开会。")]
    [InlineData("场景：聊天（Teams）\n整理输出：明天下午三点开会。", "明天下午三点开会。")]
    [InlineData("窗口标题：Chat | 陈悦\n明天下午三点开会。", "明天下午三点开会。")]
    public void AnEchoedSceneLineIsNotPartOfTheResult(string output, string cleaned) =>
        Assert.Equal(cleaned, OutputSanitizer.Clean("明天下午三点开个会", output));

    [Fact]
    public void ADictationThatSaysSceneKeepsItsOwnWords() =>
        Assert.Equal("场景：测试一下", OutputSanitizer.Clean("场景：测试一下", "场景：测试一下"));

    [Fact]
    public void ShipsThePromptFromTheResources()
    {
        Assert.StartsWith("# 任务", PolishProfile.Prompt);
        Assert.Contains("整理不是概括", PolishProfile.Prompt);
        Assert.DoesNotContain("\r", PolishProfile.Prompt);
        Assert.Equal(PolishProfile.Prompt, PolishProfile.Default.SystemPrompt);
    }

    [Fact]
    public void SkipsTrivialUtterances()
    {
        Assert.True(ShortUtterance.IsTrivial("好的。", 4));
        Assert.False(ShortUtterance.IsTrivial("OK", 4));
        Assert.False(ShortUtterance.IsTrivial("今天天气很好", 4));
        Assert.False(ShortUtterance.IsTrivial("好的", 0));
    }

    [Fact]
    public void ParsesSseStreamWithKeepAliveComments()
    {
        Assert.Equal(("你好", false), ChatClient.ParseOpenAiChunk("""{"choices":[{"delta":{"content":"你好"}}]}"""));
        Assert.Equal((null, false), ChatClient.ParseOpenAiChunk("""{"choices":[{"delta":{"reasoning_content":"think"}}]}"""));
        Assert.Equal(("hi", true), ChatClient.ParseOllamaLine("""{"message":{"content":"hi"},"done":true}"""));
    }

    [Fact]
    public void SendsThinkingSwitchOnlyToProvidersThatHaveOne()
    {
        var baseRequest = new ChatRequest { BaseUrl = "u", Model = "m", Messages = [new("user", "x")] };
        Assert.Equal("disabled", ChatClient.BuildBody(baseRequest with { Thinking = ThinkingSwitch.ThinkingType }, true)["thinking"]!["type"]!.GetValue<string>());
        Assert.False(ChatClient.BuildBody(baseRequest with { Thinking = ThinkingSwitch.EnableThinking }, true)["enable_thinking"]!.GetValue<bool>());
        var openai = ChatClient.BuildBody(baseRequest with { Thinking = ThinkingSwitch.None }, true);
        Assert.Null(openai["thinking"]);
        Assert.Null(openai["enable_thinking"]);
        var extra = ChatClient.BuildBody(baseRequest with { Extra = JsonNode.Parse("""{"temperature":0.1,"seed":7}""")!.AsObject(), Temperature = 0.3 }, true);
        Assert.Equal(0.1, extra["temperature"]!.GetValue<double>());
        Assert.Equal(7, extra["seed"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------ runner with a fake server

    // Generous deadlines: a busy test host must not turn these into timeout tests.
    private static LlmRunRequest Request(string content, LlmOutputMode mode = LlmOutputMode.WhenComplete, Action<string>? onText = null) => new()
    {
        Service = new LlmService("deepseek", "https://example.invalid", "k", "deepseek-flash"),
        Content = content,
        OutputMode = mode,
        OnText = onText,
        FirstTokenSeconds = 10,
        IdleSeconds = 10,
    };

    [Fact]
    public async Task SendsTheFixedProfile()
    {
        var server = new FakeServer(_ => FakeServer.Sse("Can you send me the slides?"));
        await new LlmRunner(new ChatClient(server)).RunAsync(Request("can you send me the slides") with { Recent = ["上一句。"], Hotwords = ["GEAK"] });
        var body = JsonNode.Parse(server.Bodies[0])!;
        Assert.Equal("deepseek-flash", body["model"]!.GetValue<string>());
        Assert.Equal(0, body["temperature"]!.GetValue<double>());
        Assert.Equal(2048, body["max_tokens"]!.GetValue<int>());
        Assert.Equal("disabled", body["thinking"]!["type"]!.GetValue<string>());
        Assert.Equal(PolishProfile.Prompt, body["messages"]![0]!["content"]!.GetValue<string>());
        var user = body["messages"]![1]!["content"]!.GetValue<string>();
        Assert.Contains("- 上一句。", user);
        Assert.Contains("热词列表：[GEAK]", user);
        Assert.EndsWith("用户输入：can you send me the slides", user);
    }

    [Fact]
    public async Task RetriesOnceWhenTheResultIsTranslated()
    {
        var server = new FakeServer(_ => FakeServer.Sse("你能把", "幻灯片发给我吗？"), _ => FakeServer.Sse("Can you send me ", "the slides?"));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request("can you send me the slides"));
        Assert.False(result.FellBack);
        Assert.Equal("Can you send me the slides?", result.Text);
        Assert.Equal(GuardVerdict.TranslatedToChinese, result.FirstVerdict);
        Assert.Equal(2, result.Attempts);
        Assert.Contains("不合格", server.Bodies[1]);
        Assert.Contains("不要翻译", server.Bodies[1]);
        Assert.Contains("\"temperature\":0", server.Bodies[1]);
    }

    [Fact]
    public async Task RetriesASummaryWithTheMatchingReminder()
    {
        var server = new FakeServer(_ => FakeServer.Sse("用户想看图书馆统计。"), _ => FakeServer.Sse("算了，换个方式说吧。我想了解上个月图书馆的使用情况：\n1. 用一张表列出一楼和二楼阅览室各有多少座位，以及每天上午和下午的使用人数。\n2. 儿童区上个月借出多少本图书？比去年同月多了还是少了？能否把两年的数字都列出来？"));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request(LongReport));
        Assert.False(result.FellBack);
        Assert.Equal(GuardVerdict.TooShort, result.FirstVerdict);
        Assert.Contains("不要概括", server.Bodies[1]);
        Assert.StartsWith("算了", result.Text);
    }

    [Fact]
    public async Task CleansTheResultBeforeChecking()
    {
        var server = new FakeServer(_ => FakeServer.Sse("整理输出：", "我们明天下午三点开个会吧。"));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request("嗯那个我们明天下午三点开个会吧"));
        Assert.Equal(1, result.Attempts);
        Assert.Equal("我们明天下午三点开个会吧。", result.Text);
        Assert.Equal("整理输出：我们明天下午三点开个会吧。", result.FirstRawOutput);
    }

    [Fact]
    public async Task FallsBackWhenTheRetryIsStillWrong()
    {
        var server = new FakeServer(_ => FakeServer.Sse("你能把幻灯片发给我吗？"));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request("can you send me the slides"));
        Assert.True(result.FellBack);
        Assert.Contains("翻译成了中文", result.Reason);
        Assert.Equal(2, server.Calls);
    }

    private const string Rambling = "这个周报我看了一下，有几个地方要改。性能那一页的图太小了看不清，一共 12 张图，然后第一页的标题太长。对了性能那一页，除了图小，数据也没有标单位。还有标题那个，你改成不超过十五个字。最后加一页下周计划，用 Markdown 写，放到 SharePoint 上，你懂我的意思吗？";
    private const string Reorganized = "周报有几处要改，你懂我的意思吗？\n1. 性能那一页的图太小了看不清，一共 12 张图，数据也没有标单位。\n2. 第一页的标题太长，改成不超过十五个字。\n3. 最后加一页下周计划，用 Markdown 写，放到 SharePoint 上。";

    [Fact]
    public async Task ALongDictationIsReorganizedAndNotTypedBeforeItIsChecked()
    {
        var typed = new StringBuilder();
        var server = new FakeServer(_ => FakeServer.Sse("周报有几处要改，你懂我的意思吗？\n1. 性能那一页的图太小了看不清，", Reorganized[(Reorganized.IndexOf("一共", StringComparison.Ordinal))..]));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request(Rambling, LlmOutputMode.Streaming, t => typed.Append(t)));
        Assert.Equal(Reorganized, result.Text);
        Assert.Equal((1, 1), (result.Attempts, server.Calls));
        Assert.False(result.StreamedPartially);
        Assert.Equal("", typed.ToString());
        Assert.Contains("整理方式", server.Bodies[0]);
    }

    [Fact]
    public async Task AReorganizedResultThatLostSomethingGivesWayToTheOneInTheOrderSaid()
    {
        var typed = new StringBuilder();
        // The list lost the number of charts.
        var server = new FakeServer(
            _ => FakeServer.Sse(Reorganized.Replace("一共 12 张图，", "")),
            _ => FakeServer.Sse("这个周报我看了一下，有几个地方要改。性能那一页的图太小了看不清，一共 12 张图，第一页的标题太长。性能那一页除了图小，数据也没有标单位。标题改成不超过十五个字。最后加一页下周计划，用 Markdown 写，放到 SharePoint 上，你懂我的意思吗？"));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request(Rambling, LlmOutputMode.Streaming, t => typed.Append(t)));
        Assert.False(result.FellBack);
        Assert.Equal(GuardVerdict.Reorganization, result.FirstVerdict);
        Assert.Equal(2, result.Attempts);
        Assert.Contains("一共 12 张图", result.Text);
        // Nothing of the rejected list was typed, and the second request is the plain one.
        Assert.Equal("", typed.ToString());
        Assert.DoesNotContain("整理方式", server.Bodies[1]);
        Assert.DoesNotContain("上一次的整理结果", server.Bodies[1]);
    }

    [Theory]
    [InlineData("一共 12 张图，", "")]                      // a number
    [InlineData("，用 Markdown 写，放到 SharePoint 上", "")] // a sentence with its English terms
    [InlineData("，你懂我的意思吗？", "：")]                  // the question whether it was understood
    [InlineData("周报有几处要改", "可以，周报有几处要改")]      // an answer nobody gave
    [InlineData("周报有几处要改", "周报有几处要改，第一页的标题太长，要改成不超过十五个字")] // an item said twice
    public void AReorganizedResultMustStillSayWhatWasSaid(string part, string replacement)
    {
        Assert.Equal(GuardVerdict.Ok, Reorganizing.Check(Rambling, Reorganized));
        Assert.Equal(GuardVerdict.Reorganization, Reorganizing.Check(Rambling, Reorganized.Replace(part, replacement)));
    }

    [Fact]
    public void ReorganizingAllowsCorrectedTermsAndASaidReply()
    {
        // Said in the middle, "你懂我的意思吧" is a filler.
        Assert.Equal(GuardVerdict.Ok, Reorganizing.Check(Rambling.Replace("一共 12 张图", "一共 12 张图，你懂我的意思吧").Replace("，你懂我的意思吗？", "。"), Reorganized.Replace("，你懂我的意思吗？", "：")));
        // The number in a misheard name is corrected with the name; digits read out one by one are one number as heard.
        Assert.Equal(GuardVerdict.Ok, Reorganizing.Check(Rambling.Replace("Markdown", "Mark Down v 2.6"), Reorganized));
        Assert.Equal(GuardVerdict.Ok, Reorganizing.Check(Rambling.Replace("一共 12 张图", "一共 12 张图，并发2486都要测"), Reorganized.Replace("一共 12 张图", "一共 12 张图，并发 2、4、8、6 都要测")));
        // Misheard terms come back corrected: gone as heard, new as written.
        Assert.Equal(GuardVerdict.Ok, Reorganizing.Check(Rambling.Replace("Markdown", "Mark Town").Replace("SharePoint", "Share Pond"), Reorganized));
        Assert.Equal(GuardVerdict.Ok, Reorganizing.Check("可以，没问题。" + Rambling, "可以，没问题。" + Reorganized));
        // The checks of every polished text still come first.
        Assert.Equal(GuardVerdict.TooShort, Reorganizing.Check(Rambling, "周报要改。"));
    }

    [Fact]
    public async Task FallsBackOnAuthenticationError()
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":{"message":"bad key"}}""") });
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request("你好呀今天怎么样"));
        Assert.True(result.FellBack);
        Assert.Equal(LlmErrorKind.Authentication, result.Error);
        Assert.Contains("API key", result.Reason);
    }

    [Fact]
    public async Task StreamingNeverTypesAWrongLanguageStart()
    {
        var typed = new StringBuilder();
        var server = new FakeServer(_ => FakeServer.Sse("你能把幻灯片", "发给我吗？我需要用。"), _ => FakeServer.Sse("Can you send me the slides?"));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request("can you send me the slides", LlmOutputMode.Streaming, t => typed.Append(t)));
        // The Chinese beginning was rejected before anything was typed; the retry runs without streaming.
        Assert.Equal("", typed.ToString());
        Assert.False(result.FellBack);
        Assert.Equal("Can you send me the slides?", result.Text);
    }

    [Fact]
    public async Task StreamingNeverTypesARemark()
    {
        var typed = new StringBuilder();
        var server = new FakeServer(_ => FakeServer.Sse("好的，以下是整理后的内容：", "我们明天下午三点开个会吧。"), _ => FakeServer.Sse("我们明天下午三点开个会吧。"));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request("嗯那个我们明天下午三点开个会吧", LlmOutputMode.Streaming, t => typed.Append(t)));
        Assert.Equal("", typed.ToString());
        Assert.Equal(GuardVerdict.MetaText, result.FirstVerdict);
        Assert.Equal("我们明天下午三点开个会吧。", result.Text);
    }

    [Fact]
    public async Task StreamingTypesACorrectResult()
    {
        var typed = new StringBuilder();
        var server = new FakeServer(_ => FakeServer.Sse("Can you send me ", "the slides from ", "yesterday's meeting?"));
        var result = await new LlmRunner(new ChatClient(server)).RunAsync(Request("can you send me the slides from yesterday's meeting", LlmOutputMode.Streaming, t => typed.Append(t)));
        Assert.Equal("Can you send me the slides from yesterday's meeting?", typed.ToString());
        Assert.True(result.StreamedPartially);
        Assert.False(result.FellBack);
    }

    [Fact]
    public async Task ServiceTestRunsThroughTheHarness()
    {
        var server = new FakeServer(_ => FakeServer.Sse("我们明天下午三点开个会吧。"));
        var ok = await ServiceTest.RunAsync(new LlmRunner(new ChatClient(server)), new LlmService("deepseek", "https://example.invalid", "k", "deepseek-flash"));
        Assert.True(ok.Ok);
        Assert.Contains("我们明天下午三点开个会吧。", ok.Message);
        Assert.Contains("输入语言：中文", server.Bodies[0]);

        var missing = await ServiceTest.RunAsync(new LlmRunner(new ChatClient(server)), new LlmService("deepseek", "https://example.invalid", "", "deepseek-flash"));
        Assert.False(missing.Ok);
        Assert.Single(server.Bodies);
    }
}
