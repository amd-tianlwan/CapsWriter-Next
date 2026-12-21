using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Dictation;

namespace CapsWriter.Tests;

/// <summary>What the settings pages write: only the part each page shows changes.</summary>
public sealed class SettingsEditsTests
{
    private static HotkeySettings Hotkeys() => new()
    {
        Bindings =
        [
            new HotkeyBinding { Key = "x2", Mode = HotkeyMode.Hold, Suppress = true },
            new HotkeyBinding { Key = "alt_gr", Mode = HotkeyMode.Toggle, Suppress = false },
            new HotkeyBinding { Key = "f9", Mode = HotkeyMode.Hold, Suppress = true },
        ],
    };

    [Fact]
    public void ThePrimaryHotkeyIsTheFirstKeyboardBinding()
    {
        Assert.Equal("alt_gr", SettingsEdits.PrimaryBinding(Hotkeys())!.Key);
        Assert.Null(SettingsEdits.PrimaryBinding(new HotkeySettings { Bindings = [new HotkeyBinding { Key = "x2" }] }));
    }

    [Fact]
    public void ChangingTheHotkeyKeepsItsModeAndTheOtherBindings()
    {
        var hotkeys = Hotkeys();
        SettingsEdits.SetPrimaryKey(hotkeys, "alt_gr", "caps_lock", HotkeyMode.Hold);
        Assert.Equal(["x2", "caps_lock", "f9"], hotkeys.Bindings.Select(b => b.Key));
        var primary = hotkeys.Bindings[1];
        Assert.Equal((HotkeyMode.Toggle, false), (primary.Mode, primary.Suppress));
    }

    [Fact]
    public void ChoosingAKeyThatAnotherBindingUsesLeavesOneBinding()
    {
        var hotkeys = Hotkeys();
        SettingsEdits.SetPrimaryKey(hotkeys, "alt_gr", "f9", HotkeyMode.Hold);
        Assert.Equal(["x2", "f9"], hotkeys.Bindings.Select(b => b.Key));
        Assert.Equal(HotkeyMode.Toggle, hotkeys.Bindings[1].Mode);
    }

    [Fact]
    public void WithoutAKeyboardHotkeyOneIsAdded()
    {
        var hotkeys = new HotkeySettings { Bindings = [new HotkeyBinding { Key = "x2" }] };
        SettingsEdits.SetPrimaryKey(hotkeys, "", "ctrl_r", HotkeyMode.Toggle);
        Assert.Equal(["ctrl_r", "x2"], hotkeys.Bindings.Select(b => b.Key));
        Assert.Equal((HotkeyMode.Toggle, true), (hotkeys.Bindings[0].Mode, hotkeys.Bindings[0].Suppress));
    }

    [Fact]
    public void TheModeOnlyChangesThePrimaryHotkey()
    {
        var hotkeys = Hotkeys();
        SettingsEdits.SetPrimaryMode(hotkeys, HotkeyMode.Hold);
        Assert.Equal([HotkeyMode.Hold, HotkeyMode.Hold, HotkeyMode.Hold], hotkeys.Bindings.Select(b => b.Mode));
        SettingsEdits.SetPrimaryMode(hotkeys, HotkeyMode.Toggle);
        Assert.Equal([HotkeyMode.Hold, HotkeyMode.Toggle, HotkeyMode.Hold], hotkeys.Bindings.Select(b => b.Mode));
    }

    [Fact]
    public void TheMouseSwitchDisablesInsteadOfDeleting()
    {
        var hotkeys = Hotkeys();
        Assert.True(SettingsEdits.MouseButtonOn(hotkeys));
        SettingsEdits.SetMouseButton(hotkeys, false);
        Assert.False(SettingsEdits.MouseButtonOn(hotkeys));
        Assert.Equal(3, hotkeys.Bindings.Count);
        SettingsEdits.SetMouseButton(hotkeys, true);
        Assert.True(SettingsEdits.MouseButtonOn(hotkeys));

        var none = new HotkeySettings { Bindings = [new HotkeyBinding { Key = "alt_gr" }] };
        SettingsEdits.SetMouseButton(none, false);
        Assert.Single(none.Bindings);
        SettingsEdits.SetMouseButton(none, true);
        Assert.Equal(("x2", HotkeyMode.Hold), (none.Bindings[1].Key, none.Bindings[1].Mode));
    }

    [Fact]
    public void MouseAndKeyboardModesAreIndependentAndDisabledBindingsKeepTheirMode()
    {
        var hotkeys = Hotkeys();
        hotkeys.Bindings.Add(new() { Key = "x1", Mode = HotkeyMode.Hold });
        SettingsEdits.SetMouseMode(hotkeys, HotkeyMode.Toggle);
        SettingsEdits.SetPrimaryMode(hotkeys, HotkeyMode.Hold);
        Assert.Equal([HotkeyMode.Toggle, HotkeyMode.Hold, HotkeyMode.Hold, HotkeyMode.Hold], hotkeys.Bindings.Select(b => b.Mode));
        SettingsEdits.SetMouseButton(hotkeys, false);
        Assert.False(SettingsEdits.MouseBinding(hotkeys)!.Enabled);
        Assert.Equal(HotkeyMode.Toggle, SettingsEdits.MouseBinding(hotkeys)!.Mode);
        SettingsEdits.SetMouseButton(hotkeys, true);
        Assert.Equal((HotkeyMode.Toggle, true, true), (SettingsEdits.MouseBinding(hotkeys)!.Mode,
            SettingsEdits.MouseBinding(hotkeys)!.Enabled, SettingsEdits.MouseBinding(hotkeys)!.Suppress));
        SettingsEdits.SetMouseMode(hotkeys, HotkeyMode.Hold);
        Assert.Equal(HotkeyMode.Hold, SettingsEdits.PrimaryBinding(hotkeys)!.Mode);
    }

    [Fact]
    public void AMissingMouseBindingIsOnlyAddedWhenEnabledAndDefaultsToHold()
    {
        var hotkeys = new HotkeySettings { Bindings = [new() { Key = "alt_gr", Mode = HotkeyMode.Toggle }] };
        SettingsEdits.SetMouseMode(hotkeys, HotkeyMode.Toggle);
        Assert.Null(SettingsEdits.MouseBinding(hotkeys));
        SettingsEdits.SetMouseButton(hotkeys, true);
        Assert.Equal(HotkeyMode.Hold, SettingsEdits.MouseBinding(hotkeys)!.Mode);
        Assert.Equal(HotkeyMode.Toggle, SettingsEdits.PrimaryBinding(hotkeys)!.Mode);
    }

    [Theory]
    [InlineData(1, HotkeyMode.Hold)]
    [InlineData(5, HotkeyMode.Toggle)]
    [InlineData(AppConfig.CurrentSchemaVersion, HotkeyMode.Toggle)]
    public void MouseModeSurvivesOldConfigLoadingDisablingAndReload(int schema, HotkeyMode mode)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-mouse-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var config = new AppConfig { SchemaVersion = schema };
            config.Hotkeys.Bindings[1].Mode = mode;
            config.Glossary.Entries.Add(new() { Names = ["GEAK"] });
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(config, ConfigStore.JsonOptions));
            var store = ConfigStore.Load(path);
            Assert.Equal(mode, SettingsEdits.MouseBinding(store.Current.Hotkeys)!.Mode);
            store.Update(c =>
            {
                SettingsEdits.SetMouseMode(c.Hotkeys, HotkeyMode.Toggle);
                SettingsEdits.SetMouseButton(c.Hotkeys, false);
            });
            var reloaded = ConfigStore.Load(path);
            Assert.Equal((HotkeyMode.Toggle, false), (SettingsEdits.MouseBinding(reloaded.Current.Hotkeys)!.Mode,
                SettingsEdits.MouseBinding(reloaded.Current.Hotkeys)!.Enabled));
            reloaded.Update(c => SettingsEdits.SetMouseButton(c.Hotkeys, true));
            Assert.Equal(HotkeyMode.Toggle, SettingsEdits.MouseBinding(ConfigStore.Load(path).Current.Hotkeys)!.Mode);
            Assert.Equal("GEAK", Assert.Single(reloaded.Current.Glossary.Entries).Names[0]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AConfigWithoutAnExplicitMouseModeLoadsAsHold()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-mouse-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, """{"schemaVersion":6,"hotkeys":{"bindings":[{"key":"alt_gr","mode":"Toggle"},{"key":"x2"}]}}""");
            var config = ConfigStore.Load(path).Current;
            Assert.Equal(HotkeyMode.Hold, SettingsEdits.MouseBinding(config.Hotkeys)!.Mode);
            Assert.Equal(HotkeyMode.Toggle, SettingsEdits.PrimaryBinding(config.Hotkeys)!.Mode);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void OldEditBindingsAreRemovedWithoutChangingVoiceBindings(int schema)
    {
        var voice = new HotkeyBinding { Key = "alt_gr", Mode = HotkeyMode.Toggle, Suppress = false, Enabled = false };
        var config = new AppConfig { SchemaVersion = schema };
        config.Hotkeys.Bindings = [voice, new() { Key = "x2" }, new() { Key = "ctrl_r", Action = HotkeyAction.Edit },
            new() { Key = "x1", Action = HotkeyAction.Edit, Enabled = false }];
        var store = ConfigStore.Transient(config);
        Assert.Equal(AppConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
        Assert.Equal(["alt_gr", "x2"], store.Current.Hotkeys.Bindings.Select(b => b.Key));
        Assert.Equal((HotkeyMode.Toggle, false, false), (store.Current.Hotkeys.Bindings[0].Mode,
            store.Current.Hotkeys.Bindings[0].Suppress, store.Current.Hotkeys.Bindings[0].Enabled));
        Assert.Equal(2, ConfigStore.Transient(store.Current).Current.Hotkeys.Bindings.Count);
    }

    [Fact]
    public void NewSettingsUseOnlyTheExistingVoiceKeys()
    {
        Assert.Equal(["alt_gr", "x2"], new AppConfig().Hotkeys.Bindings.Select(b => b.Key));
        Assert.All(new AppConfig().Hotkeys.Bindings, b => Assert.Equal(HotkeyAction.Dictate, b.Action));
    }

    private static GlossaryEntry Term(string name, params string[] aliases) => new() { Names = [name], Aliases = [.. aliases], Group = "工作" };

    [Fact]
    public void TermsAreAddedOnceAndRemovedByName()
    {
        var list = new List<GlossaryEntry> { Term("GEAK") };
        SettingsEdits.AddTerm(list, Term("geak"));
        Assert.Single(list);
        SettingsEdits.AddTerm(list, Term("AVO"));
        Assert.Equal(["AVO", "GEAK"], list.Select(e => e.Names[0]));
        SettingsEdits.AddTerm(list, Term("TileRT"), index: 5);
        Assert.Equal("TileRT", list[^1].Names[0]);
        SettingsEdits.RemoveTerm(list, "avo");
        Assert.Equal(["GEAK", "TileRT"], list.Select(e => e.Names[0]));
    }

    [Fact]
    public void EditingATermKeepsItsGroupAndPlace()
    {
        var list = new List<GlossaryEntry> { Term("AVO"), Term("GEAK", "Geek"), Term("TileRT") };
        var updated = SettingsEdits.Clone(list[1]);
        updated.Names = ["GEAK", "GEAK v4"];
        updated.Aliases = ["Geek", "极客"];
        SettingsEdits.ReplaceTerm(list, "GEAK", updated);
        Assert.Equal(["AVO", "GEAK", "TileRT"], list.Select(e => e.Names[0]));
        Assert.Equal(["GEAK", "GEAK v4"], list[1].Names);
        Assert.Equal("工作", list[1].Group);

        SettingsEdits.ReplaceTerm(list, "Gone", Term("New"));
        Assert.Equal("New", list[0].Names[0]);
    }

    [Fact]
    public void AdoptingALearnedTermMergesItsMisrecognitions()
    {
        var glossary = new GlossarySettings
        {
            Entries = [Term("GEAK", "Geek")],
            Learned = [Term("GEAK", "geek", "GFM"), Term("Mono Kernel", "Model 2")],
        };
        SettingsEdits.AdoptLearned(glossary, glossary.Learned[0]);
        Assert.Equal(["Geek", "GFM"], glossary.Entries[0].Aliases);
        SettingsEdits.AdoptLearned(glossary, glossary.Learned[0]);
        Assert.Equal(["Mono Kernel", "GEAK"], glossary.Entries.Select(e => e.Names[0]));
        Assert.Empty(glossary.Learned);
    }

    [Fact]
    public void TypedListsAreSplit()
    {
        Assert.Equal(["CuTe", "CUTLASS"], SettingsEdits.SplitNames(" CuTe / CUTLASS /"));
        Assert.Equal(["Geek", "极客", "GAK", "B 克"], SettingsEdits.SplitAliases("Geek，极客、GAK, B 克,"));
        Assert.Empty(SettingsEdits.SplitNames("  "));
    }

    [Fact]
    public void HistoryIsGroupedByDayNewestFirst()
    {
        var items = new List<HistoryItem>
        {
            new("2025-12-31T23:00:00", "a", "去年", null, null),
            new("2026-10-27T09:00:00", "a", "周二", null, null),
            new("2026-10-28T10:00:00", "a", "昨天早上", null, null),
            new("bad", "a", "坏的时间", null, null),
            new("2026-10-29T08:00:00", "a", "今天早上", null, null),
            new("2026-10-29T16:13:00", "a", "今天下午", null, null),
        };
        var days = HistoryDays.Group(items, new DateTime(2026, 10, 29, 18, 0, 0), limit: 10);
        Assert.Equal(["今天", "昨天", "10月27日 周二", "2025年12月31日 周三"], days.Select(d => d.Label));
        Assert.Equal(["今天下午", "今天早上"], days[0].Items.Select(x => x.Item.Output));

        var limited = HistoryDays.Group(items, new DateTime(2026, 10, 29), limit: 3);
        Assert.Equal(["今天下午", "今天早上", "昨天早上"], limited.SelectMany(d => d.Items).Select(x => x.Item.Output));
    }
}

/// <summary>Settings changes re-send the prompt-cache request only when the polishing service or the dictionary changed.</summary>
public sealed class PrimeCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cw-prime-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }

    [Fact]
    public async Task OnlyServiceAndDictionaryChangesPrimeAgain()
    {
        var store = ConfigStore.Load(Path.Combine(_dir, "config.json"));
        store.Update(c =>
        {
            c.Llm.Enabled = true;
            c.Llm.ApiKey = "test-key";
            c.Llm.BaseUrl = "https://example.invalid";
            c.Llm.HistoryPreload = 0;
        });
        var server = new FakeServer(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"好"}}]}""", System.Text.Encoding.UTF8, "application/json"),
        });
        var pipeline = new DictationPipeline(store, new TextProcessor(), new NullOutput(), new LlmRunner(new ChatClient(server)),
            new DictationHistory(Path.Combine(_dir, "history"), "TEST"), _dir);

        pipeline.PrimeCache();
        await WaitFor(() => server.Calls == 1);
        store.Update(c => c.General.SaveAudio = !c.General.SaveAudio);
        pipeline.PrimeCache();
        store.Update(c => c.General.IndicatorPosition = IndicatorPosition.TopCenter);
        pipeline.PrimeCache();
        Assert.Equal(1, pipeline.PrimeCount);

        store.Update(c => c.Glossary.Entries.Add(new GlossaryEntry { Names = ["ToolKit"] }));
        pipeline.PrimeCache();
        await WaitFor(() => server.Calls == 2);
        store.Update(c => c.Llm.ApiKey = "other-key");
        pipeline.PrimeCache();
        await WaitFor(() => server.Calls == 3);
        Assert.Equal(3, pipeline.PrimeCount);
        Assert.Equal(3, server.Calls);
        Assert.Contains("ToolKit", server.Bodies[1]);
    }

    private sealed class NullOutput : CapsWriter.Platform.Output.ITextOutput
    {
        public Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task TypeAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
        public Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default) => Task.CompletedTask;
        public Task CopyAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
        public Task<CapsWriter.Platform.Output.ReplaceOutcome> ReplaceSelectionAsync(CapsWriter.Platform.Output.SelectedText selection, string text, bool restoreClipboard,
            CancellationToken ct = default) => Task.FromResult(CapsWriter.Platform.Output.ReplaceOutcome.Replaced);
    }
}
