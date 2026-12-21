using System.Text.Json;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

internal sealed class FakeCodex(Func<CodexRequest, string> respond) : ICodexClient
{
    public readonly List<CodexRequest> Calls = [];
    public readonly List<CodexSettings> Settings = [];
    public Task<IReadOnlyList<CodexModel>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<CodexAnswer> AskAsync(CodexSettings settings, CodexRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Calls.Add(request);
        Settings.Add(settings);
        return Task.FromResult(new CodexAnswer(respond(request), settings.Model, settings.Effort, 12));
    }
}

internal sealed class LocalRecovery(string original) : IAsrEngine
{
    public int Calls;
    public int Samples;
    public DateTime LastUsedUtc => DateTime.UtcNow;
    public AsrEngineInfo Info => new(false, false, "mock");
    public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
    {
        Calls++;
        Samples += audio.Length;
        return new() { Text = original };
    }
    public void Warmup() { }
    public void Dispose() { }
}

public sealed class CodexTests
{
    [Fact]
    public void FollowsOnlyExplicitAvailableAudioUpgradeWithCompatibleEffort()
    {
        var s = new CodexSettings("old", "ultra");
        CodexModel old = new("old", "", ["low", "ultra"], "next", true);
        CodexModel next = new("next", "", ["ultra"], null, true);
        Assert.Equal("next", CodexModel.Resolve(s, [old, next]).Model);
        Assert.Equal(s, CodexModel.Resolve(s, [old, next with { Available = false }]));
        Assert.Equal(s, CodexModel.Resolve(s, [old, next with { Efforts = ["low"] }]));
        Assert.Equal(s, CodexModel.Resolve(s, [old with { Upgrade = null }, next]));
        Assert.Equal("old", CodexModel.Resolve(s with { AutoUpgrade = false }, [old, next]).Model);
        Assert.Throws<InvalidOperationException>(() => CodexModel.Resolve(s with { AutoUpgrade = false }, [next]));
        Assert.Throws<InvalidOperationException>(() => CodexModel.Resolve(s, [old with { Available = false }]));
    }

    [Fact]
    public void OldJsonKeepsLocalModeAndModelLockSurvivesRestart()
    {
        var folder = Directory.CreateTempSubdirectory("capswriter-upgrade-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, """{"schemaVersion":10,"llm":{"enabled":true,"apiKey":"fake"}}""");
            var store = ConfigStore.Load(path);
            Assert.False(store.Current.Llm.UseCodex);
            Assert.True(store.Current.Llm.Enabled);
            Assert.Equal("low", store.Current.Llm.Codex.Effort);
            var pinned = new CodexSettings("future-compatible", "ultra", false);
            store.Update(c => { c.Llm.UseCodex = true; c.Llm.Codex = pinned; });
            var restored = ConfigStore.Load(path);
            Assert.True(restored.Current.Llm.UseCodex);
            Assert.Equal(pinned, restored.Current.Llm.Codex);
            Assert.Equal("fake", restored.Update(c => c.Llm.UseCodex = false).Llm.ApiKey);
            Assert.DoesNotContain("serviceLifetime", File.ReadAllText(path));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void SwitchingPreservesSharedDataAndCredentialsAndInvalidatesOnlyOldJobs()
    {
        var store = ConfigStore.Transient(new AppConfig { SchemaVersion = 10 });
        var cfg = store.Update(c =>
        {
            c.Llm.ApiKey = "test";
            c.Llm.LearnModel = "deepseek-v4-pro";
            c.Glossary.Learned.Add(new() { Names = ["vLLM"] });
            c.Chat.Contacts.Add(new() { Chat = "Alex" });
        });
        Assert.False(cfg.Llm.UseCodex);
        Assert.Equal(["deepseek-flash"], LlmService.From(cfg.Llm).LearningModels(cfg.Llm.LearnModel));
        var active = store.Update(c => c.Llm.UseCodex = true);
        Assert.True(cfg.Llm.ServiceLifetime.IsCancellationRequested);
        Assert.Empty(LlmService.From(active.Llm).ApiKey);
        store.Update(c => c.Llm.Enabled = false);
        Assert.False(active.Llm.ServiceLifetime.IsCancellationRequested);
        var restored = store.Update(c => c.Llm.UseCodex = false);
        Assert.True(active.Llm.ServiceLifetime.IsCancellationRequested);
        Assert.Equal("test", restored.Llm.ApiKey);
        Assert.Equal("vLLM", restored.Glossary.Learned.Single().Names.Single());
        Assert.Equal("Alex", restored.Chat.Contacts.Single().Chat);
    }

    [Fact]
    public void HintBudgetKeepsRecentAndPinnedSpellingsWithoutNotes()
    {
        var cfg = new AppConfig();
        cfg.Glossary.Entries = Enumerable.Range(0, 100).Select(i => new GlossaryEntry { Names = ["name" + i] }).ToList();
        cfg.Glossary.Entries.Add(new() { AsrHint = true, Names = ["pinned"] });
        cfg.Glossary.Learned.Add(new() { Names = ["ROCm"], Note = "internal", Aliases = ["rock em"] });
        var words = CodexSpeech.Spellings(cfg, null, ["在 ROCm 下运行"]);
        Assert.Equal(80, words.Length);
        Assert.Equal("ROCm", words[0]);
        Assert.Equal("pinned", words[1]);
        Assert.DoesNotContain("internal", words);
        Assert.DoesNotContain("rock em", words);
    }

    [Fact]
    public async Task ProtocolRejectsSwappedEffortToolsAndInvalidAudioResponses()
    {
        foreach (var data in new[] { """{"id":1,"result":{"model":"m","reasoningEffort":"low"}}""",
                                      """{"id":1,"result":{"model":"other","reasoningEffort":"ultra"}}""",
                                      """{"id":2,"method":"requestApproval"}""" })
        {
            var output = new StringWriter();
            var rpc = new CodexRpc(new StringReader(data), output, ".");
            await Assert.ThrowsAsync<InvalidDataException>(() => rpc.AskAsync(new("m","ultra"), new("system","prompt",[1]), default));
            Assert.DoesNotContain("turn/start", output.ToString());
        }
        Assert.Throws<InvalidDataException>(() => CodexSpeech.Parse("not-json", SpeechMode.Verbatim));
        Assert.Throws<InvalidDataException>(() => CodexSpeech.Parse("""{"raw":"a","final":""}""", SpeechMode.Polish));
        Assert.Equal("", CodexSpeech.Parse("""{"raw":""}""", SpeechMode.Verbatim).Final);
    }

    [Fact]
    public async Task CodexTextAndContactLearningNeverUseHttpOrRequireKey()
    {
        var server = new FakeServer(_ => throw new Exception("Unselected endpoint"));
        var fake = new FakeCodex(_ => """{"relation":"colleague","reason":"普通交流","evidence":[]}""");
        using var client = new ChatClient(server) { Codex = fake };
        var settings = new LlmSettings { UseCodex = true };
        await ChatContactLearner.JudgeAsync(client, settings, "Alex", ["你好"]);
        Assert.Null(Assert.Single(fake.Calls).Audio);
        Assert.Equal(0, server.Calls);
    }
}

public sealed partial class DictationPipelineTests
{
    private readonly FakeServer _http = new(_ => throw new Exception("Unexpected HTTP request"));
    private readonly LocalRecovery _local = new("本机恢复的原文");
    private DictationPipeline DirectPipeline(ICodexClient fake, bool polish = true)
    {
        _store = ConfigStore.Transient(new AppConfig());
        var cfg = _store.Update(c =>
        {
            c.Llm.UseCodex = true;
            c.Llm.Enabled = polish;
            c.Llm.ApiKey = "";
            c.General.SaveAudio = false;
            c.Glossary.Entries.Add(new() { Names = ["Alex"], Note = "private-note", Aliases = ["wrong-name"] });
            c.Glossary.Learned.Add(new() { Names = ["ROCm"] });
            c.Hotwords.Rules = [new("use", "used")];
        });
        var processor = new TextProcessor();
        processor.Update(cfg.Hotwords);
        var pipeline = new DictationPipeline(_store, processor, _output,
            new LlmRunner(new ChatClient(_http) { Codex = fake }), new DictationHistory(Path.Combine(_dir, "history"), "TEST"), _dir)
        {
            ForegroundAppName = () => "writer.exe", ForegroundTitle = () => "private-title",
            ProbeFocus = Focus(FocusKind.TextField)
        };
        pipeline.RecoveryNotice += _notes.Add;
        pipeline.Updated += _updates.Add;
        return pipeline;
    }

    private RecordingInfo Speech(AsrWorker worker, bool silence = false, EditRequest? edit = null)
    {
        var audio = new DirectRecording(worker, new());
        audio.Append(Enumerable.Repeat(silence ? 0f : 0.05f, 16000).ToArray());
        return Recognized("must not be used") with { Snapshot = _store.Current, Direct = audio, Edit = edit };
    }

    [Fact]
    public async Task PracticePreservesGrammarNoPostprocessingOrHistoryPrompt()
    {
        const string raw = "I, um, I use ROCm with Alex yesterday.";
        var fake = new FakeCodex(_ => JsonSerializer.Serialize(new { raw, final = "I used ROCm." }));
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        pipeline.Warmup();
        pipeline.PrimeCache();
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Equal(["paste:" + raw], _output.Events);
        var request = Assert.Single(fake.Calls);
        Assert.Equal(32044, request.Audio!.Length);
        Assert.Contains("ROCm", request.Text);
        Assert.Contains("Alex", request.Text);
        Assert.DoesNotContain("wrong-name", request.Text);
        Assert.DoesNotContain("private-", request.Text);
        Assert.False(Assert.Single(History).Polished);
        Assert.Empty(pipeline.RecentResults);
        Assert.Equal(0, _local.Calls + _http.Calls + pipeline.PrimeCount);
    }

    [Fact]
    public async Task DirectPolishSavesBothTextsAndUsesExistingWindowHistory()
    {
        var fake = new FakeCodex(_ => """{"raw":"那个我们明天开会","final":"我们明天开会。"}""");
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        pipeline.Warmup();
        pipeline.PrimeCache();
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Equal(["paste:我们明天开会。"], _output.Events);
        var entry = Assert.Single(History);
        Assert.Equal("那个我们明天开会", entry.Asr);
        Assert.True(entry.Polished);
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Contains(entry.Output, fake.Calls[1].Text);
        Assert.Equal(0, _local.Calls + _http.Calls + pipeline.PrimeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutageRecoversOnceWithoutMp3OrPaste(bool busy)
    {
        var fake = new FakeCodex(_ => throw new TimeoutException("Codex 请求超时"));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        _output.ClipboardBusy = busy;
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Equal(1, _local.Calls);
        Assert.Equal(0, _http.Calls);
        Assert.Equal("本机恢复的原文", pipeline.LastOutput);
        Assert.Contains("超时", Assert.Single(_notes));
        if (busy) { Assert.Empty(_output.Events); Assert.Contains("请点复制", _notes[0]); }
        else Assert.Equal(["copy:本机恢复的原文"], _output.Events);
        Assert.False(Assert.Single(History).Polished);
    }

    [Fact]
    public async Task ChatUsesSharedRecipientAndHistoryOnlyDuringPolish()
    {
        var fake = new FakeCodex(_ => """{"raw":"请帮我确认三点的会议","final":"请帮我确认三点的会议。"}""");
        using var pipeline = DirectPipeline(fake);
        pipeline.ForegroundAppName = () => "ms-teams.exe";
        pipeline.ForegroundTitle = () => "Chat | 陈悦 | Microsoft Teams";
        _store.Update(c => SettingsEdits.SetChatContact(c.Chat, "陈悦", ChatRelation.Manager, "陈姐"));
        using var worker = new AsrWorker(() => _local);
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Contains("陈悦（领导", fake.Calls[0].Text);
        _store.Update(c => c.Llm.UseCodex = false);
        _store.Update(c => c.Llm.UseCodex = true);
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Contains("请帮我确认三点的会议", fake.Calls[1].Text);
        _store.Update(c => c.Llm.Enabled = false);
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Contains("陈悦", fake.Calls[2].Text);
        Assert.DoesNotContain("领导", fake.Calls[2].Text);
        Assert.DoesNotContain("请帮我确认三点的会议", fake.Calls[2].Text);
        Assert.Equal(0, _local.Calls + _http.Calls);
    }

    [Fact]
    public async Task TerminalRequestDoesNotIncludeTitleOrPasteAnAlteredNumber()
    {
        var fake = new FakeCodex(_ => """{"raw":"请把 batch 设置为 16","final":"请把 batch 设置为 64"}""");
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        pipeline.ForegroundAppName = () => "WindowsTerminal.exe";
        await pipeline.ProcessAsync(Speech(worker));
        var request = Assert.Single(fake.Calls);
        Assert.Contains("局部校对", request.Instructions);
        Assert.DoesNotContain("private-title", request.Text);
        Assert.EndsWith("请把 batch 设置为 16", Assert.Single(_output.Events));
        Assert.False(Assert.Single(History).Polished);
    }

    [Fact]
    public async Task RecoveryRespectsClipboardChangesDuringTheRequest()
    {
        _output.ClipboardSequence = 10;
        var fake = new FakeCodex(_ =>
        {
            _output.ClipboardSequence++;
            throw new IOException("Codex 额度不足");
        });
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Empty(_output.Events);
        Assert.Equal("本机恢复的原文", pipeline.LastOutput);
        Assert.Contains("请点复制", Assert.Single(_notes));
        Assert.Contains("额度", _notes[0]);
    }

    [Fact]
    public async Task StopRejectsLateDirectResponseEvenIfClientIgnoresCancellation()
    {
        Action? stop = null;
        var fake = new FakeCodex(_ =>
        {
            stop!();
            return """{"raw":"太迟","final":"太迟。"}""";
        });
        using var pipeline = DirectPipeline(fake);
        stop = pipeline.Stop;
        using var worker = new AsrWorker(() => _local);
        await pipeline.ProcessAsync(Speech(worker));
        Assert.Single(fake.Calls);
        Assert.Empty(_output.Events);
        Assert.Empty(_notes);
        Assert.Equal(0, _local.Calls + _http.Calls);
        Assert.Equal(DictationStage.Cancelled, _updates.Last().Stage);
    }

    [Fact]
    public async Task SilenceSelectionFailureAndServiceSwitchDoNotRecoverOrOutput()
    {
        var fake = new FakeCodex(_ => throw new IOException("unavailable"));
        using var pipeline = DirectPipeline(fake);
        using var worker = new AsrWorker(() => _local);
        await pipeline.ProcessAsync(Speech(worker, silence: true));
        Assert.Empty(fake.Calls);
        await pipeline.ProcessAsync(Speech(worker, edit: new(Selected("选区"))));
        Assert.Single(fake.Calls);
        var queued = Speech(worker);
        _store.Update(c => c.Llm.UseCodex = false);
        await pipeline.ProcessAsync(queued);
        Assert.Single(fake.Calls);
        Assert.Empty(_notes);
        Assert.Empty(_output.Events);
        Assert.Equal(0, _local.Calls + _http.Calls);
    }

    [Fact]
    public async Task EditWithPolishOffUsesCodexForAudioAndTextWithoutKey()
    {
        var fake = new FakeCodex(r => r.Audio == null ? FixVlm : """{"raw":"把 VLM 改成 vLLM"}""");
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        await pipeline.ProcessAsync(Speech(worker, edit: new(Selected("用 VLM 跑一下"))));
        Assert.Equal(["replace:用 vLLM 跑一下"], _output.Events);
        Assert.Equal(2, fake.Calls.Count);
        Assert.False(fake.Settings[1].AutoUpgrade);
        Assert.Equal(0, _http.Calls + _local.Calls);
    }

    [Fact]
    public async Task ChangedWindowOrDelayedAnswerNeverPastes()
    {
        int call = 0;
        var fake = new FakeCodex(_ => """{"raw":"原话"}""");
        using var pipeline = DirectPipeline(fake, false);
        using var worker = new AsrWorker(() => _local);
        pipeline.CaptureTarget = () => new(++call);
        await pipeline.ProcessAsync(Speech(worker));
        pipeline.CaptureTarget = null;
        await pipeline.ProcessAsync(Speech(worker) with { ReleasedAt = System.Diagnostics.Stopwatch.GetTimestamp() - 31 * System.Diagnostics.Stopwatch.Frequency });
        Assert.Equal(["copy:原话", "copy:原话"], _output.Events);
    }
}
