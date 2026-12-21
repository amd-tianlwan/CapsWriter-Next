using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text.Hotwords;

namespace CapsWriter.Tests;

public sealed class GlossaryLearningHarnessTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "cw-glossary-budget-" + Guid.NewGuid().ToString("N"));
    public GlossaryLearningHarnessTests() => Directory.CreateDirectory(_home);
    public void Dispose() => Directory.Delete(_home, true);
    internal static HttpResponseMessage Completion(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(new JsonObject { ["choices"] = new JsonArray(new JsonObject
        { ["message"] = new JsonObject { ["content"] = text } }) }.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    [Fact]
    public async Task LearningRequestUsesABoundedRelevantDictionaryAndCodeEnforcesTheOutputQuota()
    {
        var cfg = new AppConfig { Glossary = GlossaryBudgetTests.Large(10000) };
        cfg.Llm.BaseUrl = "https://example.invalid";
        cfg.Llm.ApiKey = "fake-test-key";
        cfg.Llm.LearnModel = cfg.Llm.Model;
        var store = ConfigStore.Transient(cfg);
        var history = new DictationHistory(_home, "TEST");
        history.Record("Heard09999", "Use Tool09999 for the next test.");
        var reply = new JsonObject { ["entries"] = new JsonArray(Enumerable.Range(0, 30).Select(i => (JsonNode)new JsonObject
        { ["term"] = $"NewTool{i}", ["aliases"] = new JsonArray($"wrong{i}") }).ToArray()) }.ToJsonString();
        var server = new FakeServer(_ => Completion(reply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var result = await learner.LearnAsync();
        Assert.Equal(15, result.Changed.Count);
        Assert.Equal(15, store.Current.Glossary.Learned.Count);
        var user = JsonNode.Parse(Assert.Single(server.Bodies))!["messages"]![1]!["content"]!.GetValue<string>();
        var dictionary = user["现有术语表：\n\n".Length..user.IndexOf("\n\n最近的听写记录：", StringComparison.Ordinal)];
        Assert.Contains("Tool09999", dictionary);
        Assert.True(GlossaryBudgetPolicy.FitsPrompt(dictionary, 200));
        Assert.DoesNotContain("Tool05000", dictionary);
    }

    [Fact]
    public async Task OverlongModelJsonIsRejectedWithoutChangingVocabularyOrAdvancingLearningState()
    {
        var cfg = new AppConfig();
        cfg.Llm.BaseUrl = "https://example.invalid";
        cfg.Llm.LearnModel = cfg.Llm.Model;
        var store = ConfigStore.Transient(cfg);
        var history = new DictationHistory(_home, "TEST");
        history.Record("wrong", "corrected");
        var server = new FakeServer(_ => Completion(new string('x', GlossaryBudgetPolicy.ModelJsonBytes + 1)));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var exception = await Assert.ThrowsAsync<LlmException>(() => learner.LearnAsync());
        Assert.Equal(LlmErrorKind.InvalidResponse, exception.Kind);
        Assert.Empty(store.Current.Glossary.Learned);
        Assert.False(File.Exists(Path.Combine(_home, "learn_state.json")));
    }

    [Fact]
    public void TenThousandLocalPhoneticHotwordsKeepTheTailEntryAvailable()
    {
        var definitions = Enumerable.Range(0, 10000).Select(i => new HotwordDefinition($"Target{i:D5}", [$"Target{i:D5}", $"Alias{i:D5}"], [])).ToArray();
        var corrector = new PhonemeCorrector(definitions);
        Assert.Equal(10000, corrector.Count);
        var result = corrector.Correct("Alias09999");
        Assert.Equal("Target09999", result.Text);
        Assert.Contains(result.Matches, match => match.Hotword == "Target09999");
        Assert.Equal(10000, definitions.Length);
    }
}

public sealed partial class DictationPipelineTests
{
    [Fact]
    public async Task PolishingHarnessSelectsDictionaryTermsFromTheActualDictation()
    {
        const string input = "Use Tool09999 for the next benchmark.";
        var server = new FakeServer(_ => FakeServer.Sse(input));
        using var pipeline = Create(server, c => c.Glossary = GlossaryBudgetTests.Large(10000));
        await pipeline.ProcessAsync(Recognized(input));
        var system = JsonNode.Parse(Assert.Single(server.Bodies))!["messages"]![0]!["content"]!.GetValue<string>();
        Assert.Contains("Tool09999 <- Heard09999", system);
        Assert.DoesNotContain("Tool05000", system);
        Assert.True(system.Length <= PolishProfile.Default.SystemPrompt.Length + GlossaryBudgetPolicy.PromptChars + 2);
        Assert.Contains(_output.Events, value => value.Contains("Tool09999", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EditHarnessSelectsDictionaryTermsFromTheActualSelection()
    {
        const string reply = "{\"mode\":\"replace\",\"edits\":[{\"find\":\"today\",\"replace\":\"tomorrow\"}]}";
        var server = new FakeServer(_ => FakeServer.Sse(reply));
        using var pipeline = Create(server, c => c.Glossary = GlossaryBudgetTests.Large(10000));
        await pipeline.ProcessAsync(Instruction("把 today 改成 tomorrow", Selected("Use Tool09999 today.")));
        var system = JsonNode.Parse(Assert.Single(server.Bodies))!["messages"]![0]!["content"]!.GetValue<string>();
        Assert.Contains("Tool09999 <- Heard09999", system);
        Assert.DoesNotContain("Tool05000", system);
        Assert.Contains(_output.Events, value => value.StartsWith("replace:", StringComparison.Ordinal) && value.Contains("tomorrow", StringComparison.Ordinal));
    }
}
