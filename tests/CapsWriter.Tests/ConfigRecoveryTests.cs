using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;

namespace CapsWriter.Tests;

public sealed class ConfigRecoveryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cw-config-recovery-" + Guid.NewGuid().ToString("N"));
    private string ConfigPath => Path.Combine(_directory, "config.json");
    public ConfigRecoveryTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void InvalidJsonIsPreservedAndDefaultsCanBeSaved()
    {
        const string corrupt = "{invalid json";
        File.WriteAllText(ConfigPath, corrupt);
        var warnings = new List<string>();
        var store = ConfigStore.Load(ConfigPath, warnings.Add);
        Assert.Single(warnings);
        var saved = Assert.Single(Directory.GetFiles(_directory, "config.json.broken-*"));
        Assert.Equal(corrupt, File.ReadAllText(saved));
        Assert.False(store.Current.SetupCompleted);
        store.Update(c => c.SetupCompleted = true);
        Assert.True(ConfigStore.Load(ConfigPath).Current.SetupCompleted);
    }

    [Fact]
    public void FailedChangeDoesNotPublishOrReplaceTheCurrentSnapshot()
    {
        var store = ConfigStore.Load(ConfigPath);
        store.Update(c => c.Llm.Model = "baseline");
        var original = store.Current;
        var bytes = File.ReadAllBytes(ConfigPath);
        var changes = 0;
        store.Changed += _ => changes++;
        Assert.Throws<InvalidOperationException>(() => store.Update(c =>
        {
            c.Llm.Model = "partially changed";
            throw new InvalidOperationException("abort");
        }));
        Assert.Same(original, store.Current);
        Assert.Equal("baseline", store.Current.Llm.Model);
        Assert.Equal(bytes, File.ReadAllBytes(ConfigPath));
        Assert.Equal(0, changes);
        Assert.False(File.Exists(ConfigPath + ".tmp"));
    }

    [Fact]
    public void MissingSectionsAndCollectionsAreNormalized()
    {
        File.WriteAllText(ConfigPath, """{"general":null,"microphone":{"devicePriority":null},"hotkeys":{"bindings":null},"hotwords":{"entries":null,"rules":null},"glossary":{"entries":null,"learned":null}}""");
        var store = ConfigStore.Load(ConfigPath);
        Assert.NotNull(store.Current.General);
        Assert.Empty(store.Current.Microphone.DevicePriority);
        Assert.Empty(store.Current.Hotkeys.Bindings);
        Assert.Empty(store.Current.Hotwords.Entries);
        Assert.Empty(store.Current.Hotwords.Rules);
        Assert.Empty(store.Current.Glossary.Entries);
        Assert.Empty(store.Current.Glossary.Learned);
        Assert.Equal(AppConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
    }

    [Fact]
    public void OlderFilesGetAnEmptyChatSectionAndBrokenContactsAreDropped()
    {
        File.WriteAllText(ConfigPath, """{"schemaVersion":6,"llm":{"model":"deepseek-flash"}}""");
        var store = ConfigStore.Load(ConfigPath);
        Assert.Equal(AppConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
        Assert.Empty(store.Current.Chat.Contacts);
        Assert.Equal("", store.Current.Llm.ChatModel);

        var longAddress = new string('称', ChatSettings.MaxAddressChars + 5);
        File.WriteAllText(ConfigPath, """
            {"schemaVersion":7,"llm":{"chatModel":" deepseek-v4-pro "},"chat":{"contacts":[
              {"chat":" Lin, Ji (Demo-Team) ","relation":"manager","address":" 吉哥 "},
              {"chat":"lin, ji (demo-team)","relation":"colleague"}, null, {"chat":""},
              {"chat":"性能组","relation":"group","address":"LONG"}]}}
            """.Replace("LONG", longAddress));
        store = ConfigStore.Load(ConfigPath);
        Assert.Equal("deepseek-v4-pro", store.Current.Llm.ChatModel);
        Assert.Equal([("Lin, Ji (Demo-Team)", ChatRelation.Manager, "吉哥"), ("性能组", ChatRelation.Group, longAddress[..ChatSettings.MaxAddressChars])],
            store.Current.Chat.Contacts.Select(c => (c.Chat, c.Relation, c.Address)));
        Assert.Empty(store.Current.Chat.Learned);
        store.Update(c => SettingsEdits.ClearChatContact(c.Chat, "性能组"));
        Assert.Equal("Lin, Ji (Demo-Team)", Assert.Single(ConfigStore.Load(ConfigPath).Current.Chat.Contacts).Chat);
    }

    [Fact]
    public void LearnedChatRelationsAreKeptApartFromTheUsersAndBrokenOnesAreRepaired()
    {
        var longReason = new string('因', ChatSettings.MaxReasonChars + 5);
        File.WriteAllText(ConfigPath, """
            {"schemaVersion":10,"chat":{"contacts":[{"chat":"Lin, Ji (Demo-Team)","relation":"manager"}],"learned":[
              {"chat":" Chen, Yue ","relation":"crossTeam","address":" 悦姐 ","reason":"介绍背景\n并请教","messages":12,"until":"2026-11-20T10:00:00"},
              {"chat":"chen, yue","relation":"manager"}, null, {"chat":""},
              {"chat":"Wu, Zhe","relation":"group","reason":"LONG","messages":-3},
              {"chat":"Lin, Ji (Demo-Team)","relation":"colleague"}]}}
            """.Replace("LONG", longReason));
        var store = ConfigStore.Load(ConfigPath);
        Assert.Equal([("Chen, Yue", ChatRelation.CrossTeam, "悦姐", "介绍背景 并请教", 12, "2026-11-20T10:00:00"),
                ("Wu, Zhe", ChatRelation.Colleague, "", longReason[..ChatSettings.MaxReasonChars], 0, ""),
                ("Lin, Ji (Demo-Team)", ChatRelation.Colleague, "", "", 0, "")],
            store.Current.Chat.Learned.Select(c => (c.Chat, c.Relation, c.Address, c.Reason, c.Messages, c.Until)));
        // The user's entry stands beside the judged one and decides.
        Assert.Equal(ChatRelation.Manager, ChatContacts.RelationOf(store.Current.Chat, "Lin, Ji (Demo-Team)"));
        store.Update(c => SettingsEdits.SetLearnedContact(c.Chat, new LearnedContact { Chat = "Wu, Zhe", Relation = ChatRelation.Manager, Reason = "汇报进展", Messages = 8 }));
        var reloaded = ConfigStore.Load(ConfigPath).Current.Chat;
        Assert.Equal(["Wu, Zhe", "Chen, Yue", "Lin, Ji (Demo-Team)"], reloaded.Learned.Select(c => c.Chat));
        Assert.Equal(ChatRelation.Manager, ChatContacts.RelationOf(reloaded, "Wu, Zhe"));
        Assert.Single(reloaded.Contacts);
    }

    [Fact]
    public void PasteSettingsOfOlderFilesAreDroppedAndEveryProgramIsPastedExceptTheTypedOnes()
    {
        File.WriteAllText(ConfigPath, """{"schemaVersion":7,"output":{"paste":false,"restoreClipboard":true,"pasteApps":["WeiXin.exe","Telegram.exe"],"trashPunc":"，。"}}""");
        var store = ConfigStore.Load(ConfigPath);
        Assert.Equal(AppConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
        Assert.True(store.Current.Output.RestoreClipboard);
        Assert.Equal("，。", store.Current.Output.TrashPunc);
        Assert.Equal(new OutputSettings().TypeApps, store.Current.Output.TypeApps);
        Assert.Contains("putty.exe", store.Current.Output.TypeApps);
        foreach (string app in new[] { "Cursor.exe", "ms-teams.exe", "Wave.exe", "Code.exe", "WeiXin.exe" })
            Assert.True(CapsWriter.Platform.Output.TextOutput.ShouldPaste(store.Current.Output, app));

        store.Update(c => c.Output.TypeApps = ["Cursor.exe"]);
        var saved = File.ReadAllText(ConfigPath);
        Assert.DoesNotContain("\"paste\"", saved);
        Assert.DoesNotContain("pasteApps", saved);
        Assert.Equal(["Cursor.exe"], ConfigStore.Load(ConfigPath).Current.Output.TypeApps);

        File.WriteAllText(ConfigPath, """{"schemaVersion":8,"output":{"typeApps":null}}""");
        Assert.Empty(ConfigStore.Load(ConfigPath).Current.Output.TypeApps);
    }

    [Fact]
    public void OlderFilesGetTheFilterOfOtherVoicesAndAChoiceToSwitchItOffIsKept()
    {
        File.WriteAllText(ConfigPath, """{"schemaVersion":8,"recognition":{"language":"zh"}}""");
        var store = ConfigStore.Load(ConfigPath);
        Assert.Equal(AppConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
        Assert.True(store.Current.Recognition.FilterOtherVoices);
        Assert.Equal("zh", store.Current.Recognition.Language);

        store.Update(c => SettingsEdits.SetVoiceFilter(c.Recognition, false));
        Assert.Contains("\"filterOtherVoices\": false", File.ReadAllText(ConfigPath));
        Assert.False(ConfigStore.Load(ConfigPath).Current.Recognition.FilterOtherVoices);
    }

    [Fact]
    public void DictationSegmentSettingsOfOlderFilesAreDroppedAndDictationUsesThePauseProfile()
    {
        File.WriteAllText(ConfigPath, """{"schemaVersion":5,"recognition":{"language":"zh","segmentSeconds":30,"overlapSeconds":2},"fileTranscription":{"segmentSeconds":50,"overlapSeconds":3}}""");
        var store = ConfigStore.Load(ConfigPath);
        Assert.Equal(AppConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
        Assert.Equal("zh", store.Current.Recognition.Language);
        store.Update(c => c.Llm.Model = "saved");
        var saved = File.ReadAllText(ConfigPath);
        Assert.DoesNotContain("\"segmentSeconds\": 30", saved);
        Assert.Contains("\"segmentSeconds\": 50", saved);

        var dictation = CapsWriter.Platform.Audio.AsrOptionsFactory.From(store.Current, isFile: false);
        Assert.Same(CapsWriter.Asr.SegmentationProfile.Dictation, dictation.Segmentation);
        var file = CapsWriter.Platform.Audio.AsrOptionsFactory.From(store.Current, isFile: true);
        Assert.Null(file.Segmentation);
        Assert.Equal((50, 3), (file.SegmentSeconds, file.OverlapSeconds));
    }

    [Fact]
    public void PruningOnlyRemovesOldConfigurationBackups()
    {
        var store = ConfigStore.Load(ConfigPath);
        store.Update(c => c.Llm.Model = "before");
        Directory.CreateDirectory(store.BackupDir);
        for (var i = 0; i < 40; i++)
            File.WriteAllText(Path.Combine(store.BackupDir, $"config-20000101-000000-{i:000}.json"), "{}");
        var exe = Path.Combine(store.BackupDir, "CapsWriter-Next-old.exe");
        File.WriteAllText(exe, "old binary sentinel");
        store.Update(c => c.Llm.Model = "after");
        Assert.Equal(ConfigStore.BackupsToKeep, Directory.GetFiles(store.BackupDir, "config-*.json").Length);
        Assert.Equal("old binary sentinel", File.ReadAllText(exe));
        Assert.Equal("after", ConfigStore.Load(ConfigPath).Current.Llm.Model);
    }
}
