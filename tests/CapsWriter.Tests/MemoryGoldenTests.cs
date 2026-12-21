using System.Text.Json.Nodes;
using CapsWriter.Core.Config;
using CapsWriter.Core.Memory;

namespace CapsWriter.Tests;

public class MemoryGoldenTests
{
    [Fact]
    public void HistoryRoundTripsAcrossMachines()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            var a = new DictationHistory(dir, "LAPTOP A");
            var b = new DictationHistory(dir, "desk/top");
            a.Record("第一句", "第一句。", raw: "第一句", app: "Code.exe");
            b.Record("second", "Second.", raw: "secnd");
            a.Record("", "ignored");
            File.AppendAllText(a.FilePath, "not json\n{\"asr\": \"x\"}\n");

            Assert.EndsWith("history-LAPTOP_A.jsonl", a.FilePath);
            Assert.EndsWith("history-desk_top.jsonl", b.FilePath);
            var line = File.ReadAllLines(a.FilePath)[0];
            Assert.Matches("^\\{\"t\": \"\\d{4}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\d\", \"asr\": \"第一句\", \"out\": \"第一句。\", \"app\": \"Code.exe\"\\}$", line);

            var items = new DictationHistory(dir, "other").Load();
            Assert.Equal(2, items.Count);
            Assert.Contains(items, i => i.Asr == "second" && i.Raw == "secnd");
            Assert.Single(new DictationHistory(dir).Load(limit: 1));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ConfigStoreSavesAtomicallyWithBackups()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-config-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "config.json");
            var store = ConfigStore.Load(path);
            Assert.False(store.Current.SetupCompleted);
            var before = store.Current;
            int changes = 0;
            store.Changed += _ => changes++;

            store.Update(c => { c.SetupCompleted = true; c.Llm.Model = "deepseek-flash"; });
            store.Update(c => c.Hotwords.Entries.Add(new HotwordEntry { Word = "GEAK", Aliases = ["极客"] }));
            store.Update(c => { });

            Assert.False(before.SetupCompleted);
            Assert.Equal(3, changes);
            var reloaded = ConfigStore.Load(path);
            Assert.True(reloaded.Current.SetupCompleted);
            Assert.Equal("GEAK", Assert.Single(reloaded.Current.Hotwords.Entries).Word);
            Assert.Contains("\"setupCompleted\": true", File.ReadAllText(path));
            Assert.Contains("极客", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(store.BackupDir, "config-*.json"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    private static IEnumerable<(string Path, string Value)> Leaves(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                    foreach (var leaf in Leaves(child, $"{path}.{key}"))
                        yield return leaf;
                break;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                    foreach (var leaf in Leaves(array[i], $"{path}[{i}]"))
                        yield return leaf;
                break;
            default:
                yield return (path, node?.ToJsonString() ?? "null");
                break;
        }
    }

    /// <summary>A synthetic version 1 config exercises migration without any user data.</summary>
    [Fact]
    public void UpgradingAnOldConfigKeepsEveryValue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-upgrade-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "config.json");
            File.Copy(Path.Combine(Golden.Dir, "sample_config_v1.json"), path);
            var before = JsonNode.Parse(File.ReadAllText(path));
            Assert.Equal(1, before!["schemaVersion"]!.GetValue<int>());

            var store = ConfigStore.Load(path);
            store.Update(_ => { });
            var after = JsonNode.Parse(File.ReadAllText(path))!;

            Assert.Equal(AppConfig.CurrentSchemaVersion, after["schemaVersion"]!.GetValue<int>());
            Assert.Null(after["roles"]);
            Assert.Null(after["llm"]!["toastFirstTokenSeconds"]);
            Assert.Equal("System", after["general"]!["theme"]!.GetValue<string>());
            Assert.Null(after["output"]!["paste"]);
            Assert.Null(after["output"]!["pasteApps"]);
            Assert.Equal(new OutputSettings().TypeApps, after["output"]!["typeApps"]!.AsArray().Select(a => a!.GetValue<string>()));

            string[] removed = ["$.schemaVersion", "$.roles", "$.llm.toastFirstTokenSeconds", "$.recognition.segmentSeconds", "$.recognition.overlapSeconds",
                "$.output.paste", "$.output.pasteApps"];
            var afterLeaves = Leaves(after, "$").ToDictionary(l => l.Path, l => l.Value);
            var differences = Leaves(before, "$")
                .Where(l => !removed.Any(r => l.Path == r || l.Path.StartsWith(r + ".", StringComparison.Ordinal) || l.Path.StartsWith(r + "[", StringComparison.Ordinal)))
                .Where(l => !afterLeaves.TryGetValue(l.Path, out var value) || value != l.Value)
                .Select(l => $"{l.Path}: {l.Value} -> {afterLeaves.GetValueOrDefault(l.Path, "(missing)")}")
                .ToList();
            Assert.True(differences.Count == 0, string.Join("\n", differences.Take(20)));
            Assert.Equal(2, store.Current.Glossary.Entries.Count);
            Assert.Single(store.Current.Hotwords.Rules);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void HistoryMarksUnpolishedOutputs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            var history = new DictationHistory(dir, "TEST");
            history.Record("嗯明天开会", "明天开会。", app: "Code.exe");
            history.Record("好的", "好的", polished: false);
            Assert.EndsWith(", \"p\": false}", File.ReadAllLines(history.FilePath)[1]);

            var all = history.Load();
            Assert.Equal([true, false], all.Select(i => i.Polished));
            Assert.Equal(["明天开会。"], history.Load(polishedOnly: true).Select(i => i.Output));
            Assert.Single(history.Load(limit: 1, polishedOnly: true));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LearnerKeepsOnlyRealMisrecognitions()
    {
        var entries = new[]
        {
            """{"term": "小 batch", "aliases": ["小批量", "小批次"], "note": "x"}""",
            """{"term": "单 batch", "aliases": ["单脉时", "单 Bench", "单批量"]}""",
            """{"term": "batch", "aliases": [], "note": "已有"}""",
            """{"term": "PR2", "note": "新服务器"}""",
            """{"term": "CUDA", "aliases": ["Kuda"], "asr": true}""",
            """{"term": "劣化", "aliases": ["裂化"]}""",
            """{"term": "Harness", "aliases": ["锐思"]}""",
        }.Select(e => JsonNode.Parse(e)!.AsObject());

        var kept = GlossaryLearner.Filter(entries);

        Assert.Equal(["单 batch", "CUDA", "劣化", "Harness"], kept.Select(e => e["term"]!.GetValue<string>()));
        // 单脉时 sounds like 单 batch (a misrecognition); 单批量 is how one says it in Chinese.
        Assert.Equal(["单脉时", "单 Bench"], kept[0]["aliases"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.True(kept[1]["asr"]!.GetValue<bool>());
    }

    [Fact]
    public void ChineseWordingsLearnedEarlierStayOutOfThePrompt()
    {
        var glossary = new GlossarySettings
        {
            Learned =
            [
                new GlossaryEntry { Names = ["小 batch"], Aliases = ["小批量"] },
                new GlossaryEntry { Names = ["多 batch"], Aliases = ["多横"] },
                new GlossaryEntry { Names = ["GEAK"], Aliases = ["GFM"] },
            ],
        };
        var prompt = Glossary.PolishPrompt(glossary);
        Assert.DoesNotContain("小批量", prompt);
        Assert.Contains("多 batch <- 多横", prompt);
        Assert.Contains("GEAK <- GFM", prompt);
        Assert.Contains("小批量", Glossary.Prompt(glossary));
    }
}
