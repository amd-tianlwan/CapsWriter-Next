using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;

namespace CapsWriter.Tests;

public class GlossaryBudgetTests
{
    internal static GlossarySettings Large(int count) => new()
    {
        Entries = Enumerable.Range(0, count).Select(i => new GlossaryEntry
        {
            Names = [$"Tool{i:D5}"], Aliases = [$"Heard{i:D5}"], Note = "A project tool", AsrHint = i < 3,
        }).ToList(),
    };

    private static JsonObject Entry(string term, params string[] aliases) => new()
    {
        ["term"] = term, ["aliases"] = new JsonArray(aliases.Select(a => (JsonNode)JsonValue.Create(a)).ToArray()),
        ["note"] = "a term", ["asr"] = true,
    };

    [Fact]
    public void AgentReservesGlossaryEvidenceForTheLastClauseOfALongInstruction()
    {
        var glossary = Large(600);
        glossary.Entries.Add(new() { Names = ["GEAK"], Aliases = ["B 克"] });
        glossary.Learned.Add(new() { Names = ["Mono Kernel"], Aliases = ["Monocle"] });
        string input = new string('长', 9000) + "我提交 PR 以后，这个 D 可要能支持 Monocle 的性能优化";
        string prompt = Glossary.AgentPrompt(glossary, input);
        Assert.Contains("GEAK <- B 克", prompt);
        Assert.Contains("Mono Kernel <- Monocle", prompt);
        Assert.EndsWith("这个 GEAK 要能支持 Mono Kernel 的性能优化", AgentProofreading.Apply(input, """{"edits":[]}""", prompt, out _));
    }

    [Fact]
    public void SmallDictionaryKeepsTheExistingPromptExactly()
    {
        var glossary = Large(3);
        Assert.Equal(Glossary.Prompt(glossary), Glossary.PolishPrompt(glossary, "use Tool00002"));
        Assert.Equal(Glossary.Prompt(glossary), GlossaryBudgetPolicy.RequestPrompt(glossary, "use Tool00002"));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(10000)]
    public void LargeDictionarySelectsCurrentTermAndCommonFallbackWithinEveryBudget(int count)
    {
        var glossary = Large(count);
        string relevant = $"Tool{count - 1:D5}";
        var prompt = Glossary.PolishPrompt(glossary, $"Use Heard{count - 1:D5} for this run.");
        Assert.Contains(relevant, prompt);
        Assert.Contains("Tool00000", prompt);
        Assert.InRange(prompt.Length, 1, GlossaryBudgetPolicy.PromptChars);
        Assert.InRange(TokenEstimator.Estimate(prompt), 1, GlossaryBudgetPolicy.PromptTokens);
        Assert.InRange(prompt.Split('\n').Count(line => line.StartsWith("Tool", StringComparison.Ordinal)), 1, GlossaryBudgetPolicy.PromptEntries);
        Assert.True(prompt.Length < Glossary.Prompt(glossary).Length / 2);
        Assert.Equal(count, glossary.Entries.Count);
    }

    [Fact]
    public void EditSelectionAlsoSelectsRareVocabulary()
    {
        var prompt = Glossary.PolishPrompt(Large(10000), "修改一下标点", "Use Tool09999 to benchmark.");
        Assert.Contains("Tool09999", prompt);
    }

    [Fact]
    public void RequestBudgetNeverMutatesOrDeletesOversizedManualEntries()
    {
        var entry = new GlossaryEntry { Names = [new string('x', 100000)], Aliases = [new string('a', 100000)], Note = new string('注', 100000) };
        var glossary = new GlossarySettings { Entries = [entry] };
        var before = System.Text.Json.JsonSerializer.Serialize(glossary);
        Assert.True(GlossaryBudgetPolicy.FitsPrompt(Glossary.PolishPrompt(glossary), 1));
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(glossary));
    }

    [Fact]
    public void AsrHasBothTermAndCharacterCapsWithoutScanningAnUnboundedDuplicateList()
    {
        var glossary = Large(10000);
        foreach (var entry in glossary.Entries) entry.AsrHint = true;
        Assert.Equal(Glossary.AsrTermLimit, Glossary.AsrTerms(glossary).Count);
        glossary.Entries = Enumerable.Range(0, 100).Select(i => new GlossaryEntry { Names = [$"{i:D2}" + new string('字', 58)], AsrHint = true }).ToList();
        var cfg = new AppConfig { Glossary = glossary };
        cfg.Recognition.GlossaryAsContext = true;
        Assert.InRange(Glossary.AsrContext(cfg).Length, 1, GlossaryBudgetPolicy.AsrChars);
        cfg.Recognition.GlossaryAsContext = false;
        cfg.Recognition.Context = new string('字', 10000);
        Assert.InRange(Glossary.AsrContext(cfg).Length, 1, GlossaryBudgetPolicy.AsrChars);
        Assert.Equal(10000, cfg.Recognition.Context.Length);
    }

    [Fact]
    public void AsrCharacterLimitDoesNotSplitUnicodeSurrogatePairs()
    {
        var cfg = new AppConfig();
        cfg.Recognition.GlossaryAsContext = false;
        cfg.Recognition.Context = "x" + string.Concat(Enumerable.Repeat("🌐", 5000));
        string hint = Glossary.AsrContext(cfg);
        Assert.True(hint.Length <= GlossaryBudgetPolicy.AsrChars);
        Assert.DoesNotContain('\uFFFD', hint.EnumerateRunes().Select(r => (char)r.Value));
        Assert.False(char.IsHighSurrogate(hint[^1]));
    }

    [Fact]
    public void PromptBudgetsHandleEmptyDisabledVerboseAndChineseVocabulary()
    {
        var glossary = new GlossarySettings { Entries = [new() { Names = [] }, new() { Names = ["disabled"], Enabled = false }] };
        Assert.Equal("", Glossary.PolishPrompt(glossary));
        glossary.Entries = Enumerable.Range(0, 100).Select(i => new GlossaryEntry { Names = [$"词条{i}"], Note = new string('注', 256) }).ToList();
        var prompt = Glossary.PolishPrompt(glossary, "请使用词条99。");
        Assert.Contains("词条99", prompt);
        Assert.True(GlossaryBudgetPolicy.FitsPrompt(prompt, 100));
        Assert.False(GlossaryBudgetPolicy.FitsPrompt("x", 201));
        Assert.False(GlossaryBudgetPolicy.FitsPrompt(new string('x', 8001), 1));
        Assert.False(GlossaryBudgetPolicy.FitsPrompt(new string('字', 3500), 1));
    }

    [Fact]
    public void LearnedChineseWordingsAreFilteredWithoutDiscardingRealMisrecognitions()
    {
        var glossary = new GlossarySettings { Learned = [new() { Names = ["小 batch"], Aliases = ["小批量", "小脉时"] }] };
        var prompt = Glossary.PolishPrompt(glossary);
        Assert.DoesNotContain("小批量", prompt);
        Assert.Contains("小脉时", prompt);
        Assert.Equal(2, glossary.Learned[0].Aliases.Count);
    }

    [Fact]
    public void LatinTermsDoNotMatchInsideUnrelatedLongerIdentifiers()
    {
        var prompt = Glossary.PolishPrompt(Large(1000), "ATool00999X");
        Assert.DoesNotContain("Tool00999", prompt);
    }

    [Fact]
    public void StoredCanonicalWordsAndAliasesAreNeverTruncatedToInventAnotherSpelling()
    {
        string canonical = new string('A', 61);
        string alias = new string('B', 41);
        string emojiName = string.Concat(Enumerable.Repeat("🌐", 40));
        var glossary = new GlossarySettings { Entries = [new() { Names = [canonical, emojiName], Aliases = [alias] }] };
        var prompt = Glossary.PolishPrompt(glossary);
        Assert.Contains(canonical + " / " + emojiName + " <- " + alias, prompt);
        Assert.Equal(Glossary.Prompt(glossary), prompt);
        glossary.Entries[0].Names = [new string('z', GlossaryBudgetPolicy.PromptChars + 1)];
        Assert.Equal("", Glossary.PolishPrompt(glossary));
    }

    [Fact]
    public void EntryAndWordBoundaryDecisionsStayWithinTheirExactLimits()
    {
        var glossary = new GlossarySettings { Entries = Enumerable.Range(0, 1000).Select(i => new GlossaryEntry { Names = [$"T{i}"] }).ToList() };
        var prompt = Glossary.PolishPrompt(glossary);
        Assert.Equal(200, prompt.Split('\n').Count(line => line.StartsWith("T", StringComparison.Ordinal)));
        Assert.Contains("Tool00999", Glossary.PolishPrompt(Large(1000), "Tool00999"));
        Assert.Contains("Tool00999", Glossary.PolishPrompt(Large(1000), selection: "Tool00999"));
        Assert.NotEmpty(Glossary.PolishPrompt(new GlossarySettings { Entries = [new() { Names = ["", "A", "张量", "C++"], Aliases = [""] }] }, selection: "张量 C++ BA"));
        Assert.Equal("", GlossaryBudgetPolicy.Clip("x", 0));
        Assert.Equal("", GlossaryBudgetPolicy.Clip("🌐", 1));
    }

    [Fact]
    public void FullAutomaticDictionaryOnlyExtendsExistingEntriesAndLeavesManualWordsUntouched()
    {
        var manual = new GlossaryEntry { Names = ["Manual"], Aliases = ["original"], Note = "keep me" };
        var glossary = new GlossarySettings
        {
            Entries = [manual], Learned = Enumerable.Range(0, GlossaryBudgetPolicy.LearnedEntries)
                .Select(i => new GlossaryEntry { Names = [$"Learned{i}"], Aliases = [$"old{i}"] }).ToList(),
        };
        var changed = GlossaryLearner.Merge(glossary, [Entry("BrandNew", "misheard"), Entry("Learned0", "new alias"), Entry("Manual", "new manual alias")], DateTime.Today);
        Assert.Equal(["Learned0"], changed);
        Assert.Equal(GlossaryBudgetPolicy.LearnedEntries, glossary.Learned.Count);
        Assert.Contains("new alias", glossary.Learned[0].Aliases);
        Assert.Equal(["original"], manual.Aliases);
        Assert.Equal("keep me", manual.Note);
    }

    [Fact]
    public void LegacyOverLimitAutomaticDictionaryIsNotDeletedAndCannotGrow()
    {
        var glossary = new GlossarySettings { Learned = Enumerable.Range(0, 2100).Select(i => new GlossaryEntry { Names = [$"Old{i}"] }).ToList() };
        Assert.Empty(GlossaryLearner.Merge(glossary, [Entry("New", "wrong")], DateTime.Today));
        Assert.Equal(2100, glossary.Learned.Count);
    }

    [Fact]
    public void ModelCannotExceedFifteenChangesOrEightAliasesPerStoredEntry()
    {
        var glossary = new GlossarySettings();
        var entries = Enumerable.Range(0, 1000).Select(i => Entry($"Term{i}", Enumerable.Range(0, 100).Select(a => $"alias{i}x{a}").ToArray()));
        Assert.Equal(15, GlossaryLearner.Merge(glossary, entries, DateTime.Today).Count);
        Assert.Equal(15, glossary.Learned.Count);
        Assert.All(glossary.Learned, entry => Assert.Equal(8, entry.Aliases.Count));
        Assert.Empty(GlossaryLearner.Merge(glossary, [Entry("Term0", "different alias")], DateTime.Today));
    }

    [Fact]
    public void DuplicateAliasesAndRepeatedEntriesCannotGrowStorage()
    {
        var glossary = new GlossarySettings();
        var entry = Entry("Tool", "heard x", "Heard-X", "heard_x", "heard.x");
        Assert.Single(GlossaryLearner.Merge(glossary, [entry, entry, entry], DateTime.Today));
        Assert.Equal(["heard x"], Assert.Single(glossary.Learned).Aliases);
        Assert.Empty(GlossaryLearner.Merge(glossary, [entry], DateTime.Today));
    }

    [Fact]
    public void ModelJsonAndCandidateDepthAreBoundedBeforeMerge()
    {
        Assert.Empty(GlossaryLearner.ParseEntries(new string('x', GlossaryBudgetPolicy.ModelJsonBytes + 1)));
        Assert.Empty(GlossaryLearner.ParseEntries(new string('[', 30) + "0" + new string(']', 30)));
        var entries = new JsonArray(Enumerable.Range(0, 100).Select(i => (JsonNode)Entry($"Term{i}", $"wrong{i}")).ToArray());
        Assert.Equal(GlossaryBudgetPolicy.CandidateEntries, GlossaryLearner.ParseEntries(new JsonObject { ["entries"] = entries }.ToJsonString()).Count);
    }

    [Fact]
    public void ModelJsonCapCountsChineseUtf8BytesRatherThanOnlyUtf16Characters()
    {
        string json = new JsonObject { ["entries"] = new JsonArray(new JsonObject { ["term"] = "Term", ["aliases"] = new JsonArray("wrong"), ["note"] = new string('中', 23000) }) }
            .ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.True(json.Length < GlossaryBudgetPolicy.ModelJsonBytes);
        Assert.False(GlossaryBudgetPolicy.FitsModelJson(json));
        Assert.Empty(GlossaryLearner.ParseEntries(json));
        Assert.True(GlossaryBudgetPolicy.FitsModelJson("{\"entries\":[]}"));
        Assert.False(GlossaryBudgetPolicy.FitsModelJson(new string('x', GlossaryBudgetPolicy.ModelJsonBytes + 1)));
    }

    [Fact]
    public void LearnedFieldsHaveHardLengthsAndMalformedAliasesDoNotBecomeWords()
    {
        var bad = new JsonObject { ["term"] = new JsonObject { ["payload"] = "bad" }, ["aliases"] = new JsonArray("x") };
        var longTerm = Entry(new string('长', 61), "bad");
        var good = Entry("Good", new string('a', 1000), "valid alias");
        good["note"] = new string('n', 10000);
        var filtered = GlossaryLearner.Filter([bad, longTerm, good]);
        var glossary = new GlossarySettings();
        GlossaryLearner.Merge(glossary, filtered, DateTime.Today);
        var stored = Assert.Single(glossary.Learned);
        Assert.Equal("Good", Assert.Single(stored.Names));
        Assert.All(stored.Aliases, alias => Assert.True(alias.Length <= GlossaryBudgetPolicy.AliasChars));
        Assert.True(stored.Note.Length <= GlossaryBudgetPolicy.NoteChars + 24);
    }
}
