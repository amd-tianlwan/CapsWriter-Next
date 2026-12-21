using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class CorrectionLearningTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "cw-correction-" + Guid.NewGuid().ToString("N"));
    private const string Reply = "{\"entries\":[{\"term\":\"vLLM\",\"aliases\":[\"VLM\"],\"asr\":true}]}";
    private ConfigStore Store(bool automatic = true)
    {
        var cfg = new AppConfig();
        cfg.Llm.BaseUrl = "https://example.invalid";
        cfg.Llm.ApiKey = "test-key";
        cfg.Llm.LearnModel = cfg.Llm.Model;
        cfg.Llm.LearnDaily = automatic;
        return ConfigStore.Transient(cfg);
    }

    internal static EditRunResult Replacement(string before = "VLM", string after = "vLLM") => new()
    { Mode = EditMode.Replace, Changed = true, Text = "用 " + after + " 跑一下", Applied = [new(before, after, 1)] };

    private DictationHistory History() => new(_home, "TEST");
    private static void Record(DictationHistory history, long id = 1, string before = "VLM", string after = "vLLM")
    {
        var instruction = $"把识别错的 {before} 改成 {after}";
        history.Record(instruction, "用 " + after + " 跑一下", polished: false, source: "用 " + before + " 跑一下",
            recordingId: id, correction: EditCorrection.From(instruction, Replacement(before, after)));
    }

    [Fact]
    public async Task CorrectionLearnsEvenWhenTheDailyCursorHasAlreadyAdvancedAndNeverFeedsPolishing()
    {
        var store = Store();
        var history = History();
        Record(history);
        Directory.CreateDirectory(_home);
        File.WriteAllText(Path.Combine(_home, "learn_state.json"), "{\"last_ts\":\"2099-01-01\",\"last_run\":\"2099-01-01\"}");
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion(Reply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var result = await learner.LearnAsync();
        Assert.Equal(["vLLM"], result.Changed);
        Assert.Empty(history.Load(polishedOnly: true));
        var item = Assert.Single(history.Load());
        Assert.True(item.Correction!.Valid);
        Assert.Equal("VLM", Assert.Single(item.Correction.Changes).Find);
        Assert.Contains("vLLM <- VLM", Glossary.PolishPrompt(store.Current.Glossary));
        Assert.Empty(Glossary.AsrContext(store.Current));
        store.Update(c => c.Recognition.GlossaryAsContext = true);
        Assert.Equal("vLLM", Glossary.AsrContext(store.Current));
        await learner.LearnAsync();
        Assert.Equal(1, server.Calls);
        Assert.Single(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(_home, "learn_edit_state.json")))!);
    }

    [Fact]
    public async Task SeparateCorrectionsWithTheSameTimestampAreBothConsumed()
    {
        var store = Store();
        var history = History();
        Record(history, 1);
        Record(history, 2, "库达", "CUDA");
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion(
            "{\"entries\":[{\"term\":\"vLLM\",\"aliases\":[\"VLM\"]},{\"term\":\"CUDA\",\"aliases\":[\"库达\"]}]}"));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        Assert.Equal(2, (await learner.LearnAsync()).Changed.Count);
        Assert.Equal(2, JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(_home, "learn_edit_state.json")))!.Count);
        await learner.LearnAsync();
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task InvalidResponseKeepsEvidencePendingUntilTheNextAttempt()
    {
        var store = Store();
        var history = History();
        Record(history);
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion("{\"entries\":\"invalid\"}"),
            _ => GlossaryLearningHarnessTests.Completion(Reply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        await Assert.ThrowsAsync<LlmException>(() => learner.LearnAsync());
        Assert.Empty(store.Current.Glossary.Learned);
        Assert.False(File.Exists(Path.Combine(_home, "learn_edit_state.json")));
        Assert.Equal(["vLLM"], (await learner.LearnAsync()).Changed);
    }

    [Fact]
    public async Task CandidatesMustMatchTheActualChangedWordsInTheSameEvidenceRecord()
    {
        var store = Store();
        var history = History();
        Record(history, 1);
        Record(history, 2, "库达", "CUDA");
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion(
            "{\"entries\":[{\"term\":\"vLLM\",\"aliases\":[\"VLM\",\"库达\",\"hallucinated\"]},{\"term\":\"Invented\",\"aliases\":[\"VLM\"]}]}"));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        await learner.LearnAsync();
        Assert.Equal(["VLM"], Assert.Single(store.Current.Glossary.Learned).Aliases);
    }

    [Theory]
    [InlineData("3", "4")]
    [InlineData("三点", "四点")]
    [InlineData("明天", "后天")]
    [InlineData("今天", "明天")]
    [InlineData("星期一", "星期三")]
    [InlineData("DeepSeek-V4-Flash", "DeepSeek-V5-Flash")]
    [InlineData("v1.3.5", "v1.3.6")]
    [InlineData("，", "。")]
    public void NumericDatePunctuationAndVersionChangesCannotBecomeLearnedAliases(string alias, string term)
    {
        var evidence = new EditCorrection(Guid.NewGuid().ToString("N"), EditMode.Replace, [new(alias, term, 1)]);
        Assert.False(evidence.Supports(alias, term, alias, term));
    }

    [Theory]
    [InlineData(EditMode.Rewrite)]
    [InlineData(EditMode.Replace)]
    public void MultipleChangesCannotBeCrossPairedEvenInsideOneBroadReplacement(EditMode mode)
    {
        const string source = "VLM 跑在库达上";
        const string output = "vLLM 跑在 CUDA 上";
        var evidence = new EditCorrection(Guid.NewGuid().ToString("N"), mode, [new(source, output, 1)]);
        Assert.True(evidence.Supports("VLM", "vLLM", source, output));
        Assert.True(evidence.Supports("库达", "CUDA", source, output));
        Assert.False(evidence.Supports("VLM", "CUDA", source, output));
        Assert.False(evidence.Supports("库达", "vLLM", source, output));
    }

    [Fact]
    public void LocalAlignmentKeepsFullNamesAndPhoneticFrameworkNamesAvailable()
    {
        var name = new EditCorrection(Guid.NewGuid().ToString("N"), EditMode.Rewrite, []);
        Assert.True(name.Supports("王天乐", "Tianle Wang", "请找王天乐确认", "请找 Tianle Wang 确认"));
        Assert.True(name.Supports("千问", "Qwen", "用千问跑一下", "用 Qwen 跑一下"));
    }

    [Fact]
    public async Task MoreThanFifteenPendingCorrectionsAreConsumedInBudgetedBatchesWithoutLosingTheTail()
    {
        var store = Store();
        var history = History();
        for (int i = 0; i < 20; i++) Record(history, i + 1, $"错词{i}", $"Tool{i}");
        static string Response(int start, int count) => new JsonObject { ["entries"] = new JsonArray(
            Enumerable.Range(start, count).Select(i => (JsonNode)new JsonObject
            { ["term"] = $"Tool{i}", ["aliases"] = new JsonArray($"错词{i}") }).ToArray()) }.ToJsonString();
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion(Response(0, 15)),
            _ => GlossaryLearningHarnessTests.Completion(Response(15, 5)));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        Assert.Equal(15, (await learner.LearnAutomaticCorrectionsAsync()).Changed.Count);
        Assert.Equal(15, JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(_home, "learn_edit_state.json")))!.Count);
        Assert.Equal(5, (await learner.LearnAutomaticCorrectionsAsync()).Changed.Count);
        Assert.Empty((await learner.LearnAutomaticCorrectionsAsync()).Changed);
        Assert.Equal(2, server.Calls);
        Assert.Contains(store.Current.Glossary.Learned, e => e.Names.Contains("Tool19"));
        Assert.Equal(20, JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(_home, "learn_edit_state.json")))!.Count);
    }

    [Fact]
    public async Task AResponseAtTheOutputQuotaKeepsUncoveredWordsInTheSameEditPending()
    {
        var store = Store();
        var history = History();
        var changes = Enumerable.Range(0, 20).Select(i => new AppliedEdit($"错词{i}", $"Tool{i}", 1)).ToArray();
        history.Record("纠正这些识别错误", string.Join(" ", changes.Select(c => c.Replace)), polished: false,
            source: string.Join(" ", changes.Select(c => c.Find)), correction: new(Guid.NewGuid().ToString("N"), EditMode.Replace, changes));
        static string Response(int start, int count) => new JsonObject { ["entries"] = new JsonArray(
            Enumerable.Range(start, count).Select(i => (JsonNode)new JsonObject
            { ["term"] = $"Tool{i}", ["aliases"] = new JsonArray($"错词{i}") }).ToArray()) }.ToJsonString();
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion(Response(0, 15)),
            _ => GlossaryLearningHarnessTests.Completion(Response(15, 5)));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        Assert.Equal(15, (await learner.LearnAutomaticCorrectionsAsync()).Changed.Count);
        Assert.Empty(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(_home, "learn_edit_state.json")))!);
        Assert.Equal(5, (await learner.LearnAutomaticCorrectionsAsync()).Changed.Count);
        Assert.Single(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(_home, "learn_edit_state.json")))!);
        Assert.Equal(20, store.Current.Glossary.Learned.Count);
    }

    [Fact]
    public async Task StructurallyInvalidEntriesKeepTheirEvidencePendingInsteadOfCountingAsNoNewTerms()
    {
        var store = Store();
        var history = History();
        Record(history);
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion("{\"entries\":[{\"term\":42,\"aliases\":[\"VLM\"]}]}"));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        await Assert.ThrowsAsync<LlmException>(() => learner.LearnAsync());
        Assert.False(File.Exists(Path.Combine(_home, "learn_edit_state.json")));
    }

    [Fact]
    public async Task LegacyEditsAndCopiedAnswersAreNotRetrospectivelyTreatedAsCorrections()
    {
        var store = Store();
        var history = History();
        history.Record("把 VLM 改成 vLLM", "用 vLLM 跑", polished: false, source: "用 VLM 跑", recordingId: 1);
        history.Record("解释这句话", "意思是显存带宽瓶颈", polished: false, source: "memory bound", recordingId: 2);
        var server = new FakeServer(_ => throw new Exception("No learning request expected"));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        await learner.LearnAsync();
        Assert.Equal(0, server.Calls);
    }

    [Theory]
    [InlineData("翻译成英文", EditMode.Rewrite, false)]
    [InlineData("总结一下", EditMode.Rewrite, false)]
    [InlineData("润色得更自然", EditMode.Rewrite, false)]
    [InlineData("解释这句话", EditMode.Answer, false)]
    [InlineData("不用改", EditMode.Keep, false)]
    [InlineData("纠正术语拼写错误", EditMode.Rewrite, true)]
    [InlineData("把 VLM 改成 vLLM", EditMode.Replace, true)]
    public void OnlyAppliedReplacementOrCorrectionRewriteCanProduceLearningEvidence(string instruction, EditMode mode, bool expected)
    {
        var result = Replacement() with { Mode = mode };
        Assert.Equal(expected, EditCorrection.From(instruction, result) is not null);
        Assert.Null(EditCorrection.From(instruction, result with { Failed = true }));
        Assert.Null(EditCorrection.From(instruction, result with { Stopped = true }));
        Assert.Null(EditCorrection.From(instruction, result with { Changed = false }));
    }

    [Fact]
    public async Task DisablingAutomaticLearningLeavesPendingCorrectionsAvailableForManualLearning()
    {
        var store = Store(automatic: false);
        var history = History();
        Record(history);
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion(Reply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        Assert.Empty((await learner.LearnAutomaticCorrectionsAsync()).Changed);
        Assert.Equal(0, server.Calls);
        Assert.Equal(["vLLM"], (await learner.LearnAsync()).Changed);
    }

    private sealed class GatedServer : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls, Active, MaximumActive;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            MaximumActive = Math.Max(MaximumActive, ++Active);
            try
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
                return GlossaryLearningHarnessTests.Completion(Reply);
            }
            finally { Active--; }
        }
    }

    [Fact]
    public async Task TurningTheSwitchOffDuringTheRequestDoesNotApplyOrConsumeItsResult()
    {
        var store = Store();
        var history = History();
        Record(history);
        using var server = new GatedServer();
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var learning = learner.LearnAutomaticCorrectionsAsync();
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        store.Update(c => c.Llm.LearnDaily = false);
        server.Release.TrySetResult();
        Assert.Empty((await learning).Changed);
        Assert.Empty(store.Current.Glossary.Learned);
        Assert.False(File.Exists(Path.Combine(_home, "learn_edit_state.json")));
        await learner.LearnAsync();
        Assert.Single(store.Current.Glossary.Learned);
    }

    [Fact]
    public async Task ManualAndImmediateLearningShareOneQueueAndDoNotReprocessTheSameEvidence()
    {
        var store = Store();
        var history = History();
        Record(history);
        using var server = new GatedServer();
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var immediate = learner.LearnAutomaticCorrectionsAsync();
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var manual = learner.LearnAsync();
        Assert.False(manual.IsCompleted);
        server.Release.TrySetResult();
        await Task.WhenAll(immediate, manual);
        Assert.Equal(1, server.Calls);
        Assert.Equal(1, server.MaximumActive);
        Assert.Single(store.Current.Glossary.Learned);
    }

    public void Dispose() { if (Directory.Exists(_home)) Directory.Delete(_home, true); }
}

public sealed partial class DictationPipelineTests
{
    [Fact]
    public async Task AppliedCorrectionsAreQueuedWithoutWaitingForTheLearningRequest()
    {
        using var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)));
        _store.Update(c => c.Llm.LearnModel = c.Llm.Model);
        var learningServer = new FakeServer(_ => GlossaryLearningHarnessTests.Completion(
            "{\"entries\":[{\"term\":\"vLLM\",\"aliases\":[\"VLM\"]}]}")) { Delay = TimeSpan.FromMilliseconds(600) };
        using var client = new ChatClient(learningServer);
        using var learner = new GlossaryLearner(_store, new DictationHistory(Path.Combine(_dir, "history")), client);
        var learned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        learner.Learned += _ => learned.TrySetResult();
        learner.Start();
        pipeline.CorrectionRecorded += learner.NotifyCorrection;
        await pipeline.ProcessAsync(Instruction("把识别错的 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        Assert.Equal("replace:用 vLLM 跑一下", Assert.Single(_output.Events));
        Assert.NotNull(Assert.Single(History).Correction);
        Assert.False(learned.Task.IsCompleted);
        await learned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("vLLM", Assert.Single(_store.Current.Glossary.Learned).Names[0]);
        Assert.Empty(pipeline.RecentResults);
    }

    [Theory]
    [InlineData(ReplaceOutcome.WindowChanged)]
    [InlineData(ReplaceOutcome.SelectionChanged)]
    [InlineData(ReplaceOutcome.NotEditable)]
    public async Task ACorrectionOnlyCopiedInsteadOfAppliedIsNotQueuedForLearning(ReplaceOutcome outcome)
    {
        using var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)));
        _output.Replace = outcome;
        int queued = 0;
        pipeline.CorrectionRecorded += () => queued++;
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下")));
        Assert.Equal(0, queued);
        Assert.Null(Assert.Single(History).Correction);
    }
}
