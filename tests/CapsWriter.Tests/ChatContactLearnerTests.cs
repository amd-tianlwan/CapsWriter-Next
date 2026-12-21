using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;

namespace CapsWriter.Tests;

public sealed class ChatContactLearnerTests : IDisposable
{
    private const string Liu = "Lin, Ji (Demo-Team)";
    private static readonly string[] Reports =
    [
        "吉哥，同步一下进展：batch 32 那条线跑完了，比基线快 6%。",
        "这周的周报我晚上发你，你看一下有没有要改的。",
        "吉哥，机器的预约到周一就到期了，我想再续一周，你看行不行？",
        "你上次说的那个对比实验我做完了，结论在报告第二页。",
        "方向上是先做 TP4 还是 TP8，需要你定一下。",
    ];

    private readonly string _home = Path.Combine(Path.GetTempPath(), "cw-chat-contacts-" + Guid.NewGuid().ToString("N"));
    private readonly DateTime _start = DateTime.Now.AddDays(-2);
    private int _sent;

    public ChatContactLearnerTests() => Directory.CreateDirectory(_home);
    public void Dispose() => Directory.Delete(_home, true);

    /// <summary>Appends polished chat messages to the history, one second apart, as the app records them.</summary>
    private void Send(string chat, params string[] messages)
    {
        var lines = messages.Select(m => new JsonObject
        {
            ["t"] = _start.AddSeconds(++_sent).ToString("yyyy-MM-ddTHH:mm:ss"), ["asr"] = m, ["out"] = m,
            ["app"] = "ms-teams.exe", ["scene"] = "Chat", ["title"] = $"聊天 | {chat}",
        }.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        File.AppendAllText(Path.Combine(_home, "history-TEST.jsonl"), string.Join("\n", lines) + "\n", new UTF8Encoding(false));
    }

    private static ConfigStore Store(Action<AppConfig>? change = null)
    {
        var cfg = new AppConfig();
        cfg.Llm.Enabled = true;
        cfg.Llm.BaseUrl = "https://example.invalid";
        cfg.Llm.ApiKey = "fake-test-key";
        cfg.Llm.LearnModel = cfg.Llm.Model;
        change?.Invoke(cfg);
        return ConfigStore.Transient(cfg);
    }

    private static string Answer(string relation, string reason, params string[] evidence) => new JsonObject
    {
        ["relation"] = relation, ["reason"] = reason, ["evidence"] = new JsonArray(evidence.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()),
    }.ToJsonString();

    private static HttpResponseMessage Reply(string relation, string reason, params string[] evidence) =>
        GlossaryLearningHarnessTests.Completion(Answer(relation, reason, evidence));

    private ChatContactLearner Learner(ConfigStore store, FakeServer server, List<string>? log = null) =>
        new(store, new DictationHistory(_home, "TEST"), new ChatClient(server)) { Log = log is null ? null : log.Add };

    [Fact]
    public async Task AManagerIsReadFromTheUsersOwnMessagesAndStoredWithItsReasonAndAddress()
    {
        Send(Liu, Reports);
        var store = Store();
        var server = new FakeServer(_ => Reply("manager", "经常向对方汇报进展，并请对方决定机器和方向", Reports[0], "需要你定一下"));
        using var learner = Learner(store, server);

        var (chats, message) = await learner.LearnAsync();

        Assert.Equal([new ChatContactLearner.Judged(Liu, ChatRelation.Manager, true)], chats);
        Assert.Equal($"看了 1 个聊天的消息：{Liu} 是领导", message);
        var learned = Assert.Single(store.Current.Chat.Learned);
        Assert.Equal((Liu, ChatRelation.Manager, "吉哥", "经常向对方汇报进展，并请对方决定机器和方向", 5),
            (learned.Chat, learned.Relation, learned.Address, learned.Reason, learned.Messages));
        Assert.Equal(_start.AddSeconds(5).ToString("yyyy-MM-ddTHH:mm:ss"), learned.Until);
        Assert.Empty(store.Current.Chat.Contacts);
        var scene = SceneClassifier.Classify("ms-teams.exe", $"聊天 | {Liu} | Microsoft Teams", null);
        Assert.Equal("收件人：Lin, Ji（领导，平时称呼“吉哥”）", ChatContacts.Resolve(store.Current.Chat, scene)!.Line);

        // The request: the prompt of the code, the name without the department, every message, nothing else of the history.
        var body = JsonNode.Parse(Assert.Single(server.Bodies))!;
        Assert.Equal(ChatContactLearner.SystemPrompt, body["messages"]![0]!["content"]!.GetValue<string>());
        string user = body["messages"]![1]!["content"]!.GetValue<string>();
        Assert.StartsWith("聊天对象：Lin, Ji\n", user);
        Assert.DoesNotContain("Demo-Team", user);
        Assert.All(Reports, r => Assert.Contains("- " + r + "\n", user));
        Assert.Equal(0, body["temperature"]!.GetValue<double>());

        // Nothing new was sent: nothing is asked again.
        Assert.Empty((await learner.LearnAsync()).Chats);
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public void AManagerOrAnotherTeamNeedsTwoQuotedSentencesFromTwoDifferentMessages()
    {
        static ChatContactLearner.Judgement Read(string relation, params string[] evidence) =>
            ChatContactLearner.Read(Answer(relation, "依据", evidence), Reports)!;

        Assert.Equal((ChatRelation.Manager, "依据"), (Read("manager", Reports[1], Reports[4]).Relation, Read("manager", Reports[1], Reports[4]).Reason));
        Assert.Equal(ChatRelation.CrossTeam, Read("cross_team", "我想再续一周，你看行不行", "结论在报告第二页").Relation);
        // Spaces and punctuation may differ from the message; the words may not.
        Assert.Equal(ChatRelation.Manager, Read("manager", "同步一下进展,batch32那条线跑完了", "方向上是先做TP4还是TP8、需要你定一下").Relation);

        // Made up, only one of them real, both from one message, or too short to say anything: a colleague.
        foreach (var evidence in new string[][]
        {
            [],
            ["请领导批示下一步的工作安排", "向您汇报本周的全部工作"],
            [Reports[0], "向您汇报本周的全部工作"],
            ["同步一下进展", "batch 32 那条线跑完了"],
            ["吉哥", "周报", Reports[2]],
            [Reports[3], Reports[3]],
        })
        {
            var judged = Read("manager", evidence);
            Assert.Equal((ChatRelation.Colleague, ChatContactLearner.NoSign, ChatRelation.Manager), (judged.Relation, judged.Reason, judged.Stated));
        }

        // A colleague needs no evidence; the model's reason is shown, or a plain one.
        Assert.Equal((ChatRelation.Colleague, "依据"), (Read("colleague").Relation, Read("colleague").Reason));
        Assert.Equal(ChatContactLearner.NoSign, ChatContactLearner.Read("""{"relation":"colleague"}""", Reports)!.Reason);
        Assert.Equal("消息里多次向对方汇报或请示", ChatContactLearner.Read(Answer("manager", "", Reports[1], Reports[4]), Reports)!.Reason);
        Assert.Equal(ChatSettings.MaxReasonChars, ChatContactLearner.Read(Answer("colleague", new string('长', 200)), Reports)!.Reason.Length);

        // Not the answer that was asked for: nothing is read from it, a group least of all.
        foreach (var json in new[] { "", "好的，是领导", "[]", """{"relation":"group"}""", """{"relation":"boss","evidence":[]}""", """{"relation":1}""", """{"reason":"没有关系"}""" })
            Assert.Null(ChatContactLearner.Read(json, Reports));
    }

    [Fact]
    public async Task GroupsChatsTheUserSetAndChatsWithFewMessagesAreNotAsked()
    {
        Send("性能组", Reports);
        Send("Client and API review", Reports);
        Send("Chen, Yue", Reports);
        Send("Wu, Zhe", Reports[..(ChatContactLearner.MinMessages - 1)]);
        var store = Store(c => SettingsEdits.SetChatContact(c.Chat, "chen, yue", ChatRelation.CrossTeam, ""));
        var server = new FakeServer(_ => Reply("manager", "依据", Reports[0], Reports[4]));
        using var learner = Learner(store, server);

        var (chats, message) = await learner.LearnAsync(force: true);

        Assert.Empty(chats);
        Assert.Equal(0, server.Calls);
        Assert.Empty(store.Current.Chat.Learned);
        Assert.Contains("满 5 条", message);

        // One more message, and the chat is asked about; the others still are not.
        Send("Wu, Zhe", "数据我对过了，没问题。");
        Assert.Equal("Wu, Zhe", Assert.Single((await learner.LearnAsync()).Chats).Chat);
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task AChatIsReadAgainAfterTenNewMessagesOrOnRequest()
    {
        Send(Liu, Reports);
        var store = Store();
        var server = new FakeServer(
            _ => Reply("colleague", "直接讨论技术细节"),
            _ => Reply("manager", "经常汇报并请对方决定", Reports[0], Reports[4]),
            _ => Reply("manager", "仍然在汇报", Reports[1], Reports[2]));
        using var learner = Learner(store, server);

        var first = await learner.LearnAsync();
        Assert.Equal([new ChatContactLearner.Judged(Liu, ChatRelation.Colleague, false)], first.Chats);
        Assert.Equal("看了 1 个聊天的消息，都是同事", first.Message);

        Send(Liu, Enumerable.Range(1, ChatContactLearner.NewMessages - 1).Select(i => $"第 {i} 条新消息，接着说刚才的事。").ToArray());
        Assert.Empty((await learner.LearnAsync()).Chats);
        Send(Liu, "第十条新消息到了。");
        Assert.Equal([new ChatContactLearner.Judged(Liu, ChatRelation.Manager, true)], (await learner.LearnAsync()).Chats);
        var learned = Assert.Single(store.Current.Chat.Learned);
        Assert.Equal((ChatRelation.Manager, 15), (learned.Relation, learned.Messages));

        // The button of the settings page does not wait for new messages.
        Assert.Empty((await learner.LearnAsync()).Chats);
        Assert.Equal([new ChatContactLearner.Judged(Liu, ChatRelation.Manager, false)], (await learner.LearnAsync(force: true)).Chats);
        Assert.Equal("仍然在汇报", Assert.Single(store.Current.Chat.Learned).Reason);
        Assert.Equal(3, server.Calls);
    }

    [Fact]
    public async Task AManagerOnceFoundIsTakenBackOnlyWhenTwoRequestsInARowNoLongerSeeOne()
    {
        Send(Liu, Reports);
        var store = Store();
        var server = new FakeServer(
            _ => Reply("manager", "经常汇报并请对方决定", Reports[0], Reports[4]),
            // Asked again on request: a colleague this time, a manager when asked once more. The manager stays.
            _ => Reply("colleague", "这次没看出来"),
            _ => Reply("manager", "仍然在汇报", Reports[1], Reports[2]),
            // Twice a colleague: taken back.
            _ => Reply("colleague", "直接讨论技术细节"),
            _ => Reply("colleague", "语气随意"),
            // A colleague is not asked about twice.
            _ => Reply("colleague", "还是同事"));
        using var learner = Learner(store, server);

        await learner.LearnAsync();
        Assert.Equal(1, server.Calls);

        Assert.Equal([new ChatContactLearner.Judged(Liu, ChatRelation.Manager, false)], (await learner.LearnAsync(force: true)).Chats);
        Assert.Equal(3, server.Calls);
        Assert.Equal((ChatRelation.Manager, "仍然在汇报"), (store.Current.Chat.Learned[0].Relation, store.Current.Chat.Learned[0].Reason));

        Assert.Equal([new ChatContactLearner.Judged(Liu, ChatRelation.Colleague, true)], (await learner.LearnAsync(force: true)).Chats);
        Assert.Equal(5, server.Calls);
        Assert.Equal((ChatRelation.Colleague, "直接讨论技术细节"), (store.Current.Chat.Learned[0].Relation, store.Current.Chat.Learned[0].Reason));

        await learner.LearnAsync(force: true);
        Assert.Equal(6, server.Calls);
    }

    [Fact]
    public async Task WhatTheUserSetsWhileTheRequestRunsIsNotOverwritten()
    {
        Send(Liu, Reports);
        var store = Store();
        var server = new FakeServer(_ =>
        {
            store.Update(c => SettingsEdits.SetChatContact(c.Chat, Liu, ChatRelation.Colleague, "老林"));
            return Reply("manager", "依据", Reports[0], Reports[4]);
        });
        using var learner = Learner(store, server);

        Assert.Empty((await learner.LearnAsync()).Chats);
        Assert.Empty(store.Current.Chat.Learned);
        Assert.Equal(ChatRelation.Colleague, ChatContacts.RelationOf(store.Current.Chat, Liu));
    }

    [Fact]
    public async Task AFailingLearningModelFallsBackAndAFailedChatKeepsTheOnesAlreadyJudged()
    {
        Send("Wu, Zhe", Reports);
        Send(Liu, Reports);
        var store = Store(c => c.Llm.LearnModel = "learning-model");
        var log = new List<string>();
        // Latest chat first: Liu is answered by the polishing model after the learning model fails; then both fail on Sun.
        var server = new FakeServer(
            _ => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            _ => Reply("manager", "经常汇报并请对方决定", Reports[0], Reports[4]),
            _ => GlossaryLearningHarnessTests.Completion("不是 JSON"),
            _ => GlossaryLearningHarnessTests.Completion("""{"relation":"friend"}"""));
        using var learner = Learner(store, server, log);

        var failure = await Assert.ThrowsAsync<LlmException>(() => learner.LearnAsync());

        Assert.Equal(LlmErrorKind.InvalidResponse, failure.Kind);
        Assert.Equal(["learning-model", store.Current.Llm.Model, "learning-model", store.Current.Llm.Model],
            server.Bodies.Select(b => JsonNode.Parse(b)!["model"]!.GetValue<string>()));
        Assert.Equal((Liu, ChatRelation.Manager), (Assert.Single(store.Current.Chat.Learned).Chat, store.Current.Chat.Learned[0].Relation));
        Assert.Contains(log, l => l.Contains("falling back", StringComparison.Ordinal));
        // The log names no chat and quotes no message.
        Assert.DoesNotContain(log, l => l.Contains("Lin", StringComparison.Ordinal) || l.Contains("吉哥", StringComparison.Ordinal));

        // The failed chat is still due.
        Assert.Equal("Wu, Zhe", Assert.Single(ChatContactLearner.Due(store.Current.Chat, ChatContacts.Sent(new DictationHistory(_home, "TEST").Load()))).Chat);
    }

    [Fact]
    public void ARequestReadsTheLatestMessagesOldestFirst()
    {
        static HistoryItem Item(string text) => new("2026-11-20T10:00:00", text, text, null, "ms-teams.exe");
        var many = Enumerable.Range(1, ChatContactLearner.MaxMessages + 15).Select(i => Item($"第 {i} 条")).ToList();
        var latest = ChatContactLearner.Latest(many);
        Assert.Equal(ChatContactLearner.MaxMessages, latest.Count);
        Assert.Equal(("第 16 条", $"第 {many.Count} 条"), (latest[0], latest[^1]));

        // Long messages: as many of the latest as fit, and always the last one.
        var longOnes = Enumerable.Range(1, 6).Select(i => Item(i + new string('字', ChatContactLearner.MaxChars / 3))).ToList();
        Assert.Equal(["5", "6"], ChatContactLearner.Latest(longOnes).Select(t => t[..1]));
        Assert.Single(ChatContactLearner.Latest([Item(new string('字', ChatContactLearner.MaxChars * 2))]));
        Assert.Equal("- 第一行\n  第二行\n", ChatContactLearner.UserMessage("陈悦", ["第一行\r\n第二行"])["聊天对象：陈悦\n用户在这个聊天里发过的消息：\n".Length..]);
    }
}
