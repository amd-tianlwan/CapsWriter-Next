using CapsWriter.Core.Text;

namespace CapsWriter.Core.Config;

/// <summary>Everything the user can configure. Saved by the app as config.json next to the exe.</summary>
public sealed class AppConfig
{
    /// <summary>
    /// 2: the LLM roles and their toast timeout are gone (ignored when an older file is read); appearance added.
    /// 4: local voice hotkeys choose dictation or editing from the selection; separate edit bindings are removed.
    /// 3: hotkeys can edit the selected text; older files get an edit key paired with their dictation key.
    /// 5: bounded machine-local diagnostic logs and dictation-history retention.
    /// 6: dictations are cut in their pauses by the app's own profile; recognition.segmentSeconds and overlapSeconds
    ///    are gone (ignored when an older file is read).
    /// 7: chat contacts (relation and usual address by chat name) and the model for long chat messages.
    /// 8: results are pasted everywhere except in output.typeApps; output.paste and pasteApps are gone (ignored when
    ///    an older file is read).
    /// 9: recognition.filterOtherVoices; older files get it switched on.
    /// 10: chat.learned, the relations judged from the user's own messages; chat.contacts now holds only what the
    ///    user set by hand and is read as before.
    /// </summary>
    public const int CurrentSchemaVersion = 11;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public bool SetupCompleted { get; set; }
    public GeneralSettings General { get; set; } = new();
    public HotkeySettings Hotkeys { get; set; } = new();
    public MicrophoneSettings Microphone { get; set; } = new();
    public RecognitionSettings Recognition { get; set; } = new();
    public LlmSettings Llm { get; set; } = new();
    public ChatSettings Chat { get; set; } = new();
    public OutputSettings Output { get; set; } = new();
    public HotwordSettings Hotwords { get; set; } = new();
    public GlossarySettings Glossary { get; set; } = new();
    public FileTranscriptionSettings FileTranscription { get; set; } = new();
    public AdvancedSettings Advanced { get; set; } = new();
    public RetentionSettings Retention { get; set; } = new();
}

/// <summary>Machine-local diagnostic/history limits; diaries, recordings and models are never pruned here.</summary>
public sealed class RetentionSettings
{
    public long LogMaxBytes { get; set; } = 5 * 1024 * 1024;
    public int LogFileCount { get; set; } = 6;
    public int LogDays { get; set; } = 14;
    public int LogEntryMaxBytes { get; set; } = 32 * 1024;
    public int LogQueueEntries { get; set; } = 512;
    public int HistoryDays { get; set; } = 90;
    public int HistoryMaxItems { get; set; } = 10000;
    public long HistoryMaxBytes { get; set; } = 20 * 1024 * 1024;

    public RetentionSettings Clone() => (RetentionSettings)MemberwiseClone();

    public void Normalize()
    {
        LogMaxBytes = LogMaxBytes <= 0 ? 5 * 1024 * 1024 : Math.Clamp(LogMaxBytes, 64 * 1024, 64 * 1024 * 1024);
        LogFileCount = LogFileCount <= 0 ? 6 : Math.Min(LogFileCount, 20);
        LogDays = LogDays <= 0 ? 14 : Math.Min(LogDays, 365);
        LogEntryMaxBytes = Math.Clamp(LogEntryMaxBytes <= 0 ? 32 * 1024 : LogEntryMaxBytes, 512, (int)Math.Min(LogMaxBytes, 64 * 1024));
        LogQueueEntries = Math.Clamp(LogQueueEntries <= 0 ? 512 : LogQueueEntries, 16, 4096);
        HistoryDays = HistoryDays <= 0 ? 90 : Math.Min(HistoryDays, 3650);
        HistoryMaxItems = HistoryMaxItems <= 0 ? 10000 : Math.Min(HistoryMaxItems, 100000);
        HistoryMaxBytes = HistoryMaxBytes <= 0 ? 20 * 1024 * 1024 : Math.Clamp(HistoryMaxBytes, 64 * 1024, 200 * 1024 * 1024);
    }
}

public enum IndicatorPosition
{
    BottomCenter,
    TopCenter,
}

public enum AppTheme
{
    /// <summary>Light or dark like the Windows app setting.</summary>
    System,
    Light,
    Dark,
}

public sealed class GeneralSettings
{
    public bool AutoStart { get; set; } = true;
    public AppTheme Theme { get; set; } = AppTheme.System;
    public bool TraditionalConvert { get; set; }
    public string TraditionalLocale { get; set; } = "zh-hant";
    /// <summary>Save recordings as mp3 and write the daily diary.</summary>
    public bool SaveAudio { get; set; } = true;
    public int AudioNameLength { get; set; } = 20;
    public IndicatorPosition IndicatorPosition { get; set; } = IndicatorPosition.BottomCenter;
}

public enum HotkeyMode
{
    /// <summary>Hold to talk, release to finish.</summary>
    Hold,
    /// <summary>Press once to start, again to finish.</summary>
    Toggle,
}

public enum HotkeyAction
{
    /// <summary>A local voice binding: selection edits, otherwise dictation.</summary>
    Dictate,
    /// <summary>Legacy schema-3 binding, retained for deserialization and removed by normalization.</summary>
    Edit,
}

public sealed class HotkeyBinding
{
    /// <summary>Key name as used by the old app ("alt_gr", "caps_lock", "f8", "x2"), optionally with modifiers ("ctrl+space").</summary>
    public string Key { get; set; } = "";
    public HotkeyMode Mode { get; set; } = HotkeyMode.Hold;
    /// <summary>Block the key itself; a short press is re-sent so the key keeps working.</summary>
    public bool Suppress { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public HotkeyAction Action { get; set; } = HotkeyAction.Dictate;

    public HotkeyBinding Clone() => (HotkeyBinding)MemberwiseClone();
}

public sealed class HotkeySettings
{
    public List<HotkeyBinding> Bindings { get; set; } =
    [
        new() { Key = "alt_gr", Mode = HotkeyMode.Hold, Suppress = true },
        new() { Key = "x2", Mode = HotkeyMode.Hold, Suppress = true },
    ];

    /// <summary>Presses shorter than this are treated as normal key presses.</summary>
    public double ThresholdSeconds { get; set; } = 0.3;

    /// <summary>Key that interrupts LLM output.</summary>
    public string StopKey { get; set; } = "esc";
}

public sealed class MicrophoneSettings
{
    /// <summary>Device name fragments, tried in order; the system default is used when none matches.</summary>
    public List<string> DevicePriority { get; set; } = [];
}

public sealed class RecognitionSettings
{
    /// <summary>Folder with the Qwen3-ASR-1.7B files; empty uses models\Qwen3-ASR\Qwen3-ASR-1.7B next to the exe.</summary>
    public string ModelDirectory { get; set; } = "";
    public string Language { get; set; } = "auto";
    public bool UseDirectML { get; set; } = true;
    public bool UseGpuDecoder { get; set; } = true;
    /// <summary>Recognition hint passed to Qwen3-ASR as its system prompt.</summary>
    public string Context { get; set; } = "";
    /// <summary>Use the glossary terms marked as recognition hints as the context.</summary>
    public bool GlossaryAsContext { get; set; }
    public double ContextMinSeconds { get; set; } = 2.0;
    public bool ConvertNumbers { get; set; } = true;
    public bool AdjustSpacing { get; set; } = true;
    /// <summary>Wake the GPU when recording starts after this many idle minutes (0 disables).</summary>
    public double WarmupIdleMinutes { get; set; } = 10;
    /// <summary>
    /// Dictation only: what other people say near the microphone is found by level and by the user's voice, and
    /// taken out of the result once the recognizer confirms their words are in it.
    /// </summary>
    public bool FilterOtherVoices { get; set; } = true;
}

public enum LlmOutputMode
{
    /// <summary>Wait for the whole result, check it, then output it at once.</summary>
    WhenComplete,
    /// <summary>Type while the result is generated (only the beginning can be checked).</summary>
    Streaming,
}

public sealed record CodexSettings(string Model = "gpt-6.3-astra", string Effort = "low", bool AutoUpgrade = true);

public sealed class LlmSettings
{
    public bool UseCodex { get; set; }
    public CodexSettings Codex { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationToken ServiceLifetime { get; internal set; }
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "deepseek";
    public string BaseUrl { get; set; } = "https://api.deepseek.com";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "deepseek-flash";
    public string LearnModel { get; set; } = "deepseek-flash";
    /// <summary>Model that writes long chat messages; empty uses <see cref="Model"/>.</summary>
    public string ChatModel { get; set; } = "";
    /// <summary>Utterances of at most this many characters without Latin letters or digits are not polished (0 polishes all).</summary>
    public int MinChars { get; set; } = 4;
    /// <summary>Request timeout in seconds; 0 uses the provider default.</summary>
    public double TimeoutSeconds { get; set; }
    public double FirstTokenSeconds { get; set; } = 5;
    public int HistoryPreload { get; set; } = 20;
    public bool LearnDaily { get; set; } = true;
    public LlmOutputMode OutputMode { get; set; } = LlmOutputMode.WhenComplete;
}

/// <summary>Who a chat is with, as far as the tone of a message depends on it.</summary>
public enum ChatRelation
{
    Colleague,
    Manager,
    /// <summary>Someone of another team, who needs the background spelled out.</summary>
    CrossTeam,
    Group,
}

public sealed class ChatContact
{
    /// <summary>The chat's name as its window title gives it ("Lin, Ji (Demo-Team)", a group's name).</summary>
    public string Chat { get; set; } = "";
    public ChatRelation Relation { get; set; } = ChatRelation.Colleague;
    /// <summary>How the user usually addresses this person ("吉哥"); empty when unknown.</summary>
    public string Address { get; set; } = "";

    public ChatContact Clone() => (ChatContact)MemberwiseClone();
}

/// <summary>What the messages the user sent to one chat say about it (<see cref="Memory.ChatContactLearner"/>).</summary>
public sealed class LearnedContact
{
    public string Chat { get; set; } = "";
    /// <summary>Never <see cref="ChatRelation.Group"/>: a group is told by the chat's name.</summary>
    public ChatRelation Relation { get; set; } = ChatRelation.Colleague;
    /// <summary>The address most of those messages open with; empty when they share none.</summary>
    public string Address { get; set; } = "";
    /// <summary>One sentence for the settings page: what the relation was read from.</summary>
    public string Reason { get; set; } = "";
    /// <summary>How many messages were read.</summary>
    public int Messages { get; set; }
    /// <summary>The time of the latest of them, as the history records it: the chat is read again after enough newer ones.</summary>
    public string Until { get; set; } = "";
}

public sealed class ChatSettings
{
    public const int MaxContacts = 500;
    public const int MaxNameChars = 80, MaxAddressChars = 20, MaxReasonChars = 80;

    /// <summary>The chats the user set by hand; they win over <see cref="Learned"/>.</summary>
    public List<ChatContact> Contacts { get; set; } = [];

    /// <summary>The chats judged from the user's own messages, latest first.</summary>
    public List<LearnedContact> Learned { get; set; } = [];

    public void Normalize()
    {
        Contacts ??= [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<ChatContact>();
        foreach (var contact in Contacts)
        {
            if (contact is null) continue;
            contact.Chat = (contact.Chat ?? "").Trim();
            contact.Address = (contact.Address ?? "").Trim();
            if (contact.Chat.Length is 0 or > MaxNameChars || !seen.Add(contact.Chat)) continue;
            if (contact.Address.Length > MaxAddressChars) contact.Address = contact.Address[..MaxAddressChars];
            if (!Enum.IsDefined(contact.Relation)) contact.Relation = ChatRelation.Colleague;
            kept.Add(contact);
            if (kept.Count == MaxContacts) break;
        }
        Contacts = kept;

        Learned ??= [];
        seen.Clear();
        var learned = new List<LearnedContact>();
        foreach (var contact in Learned)
        {
            if (contact is null) continue;
            contact.Chat = (contact.Chat ?? "").Trim();
            contact.Address = (contact.Address ?? "").Trim();
            contact.Reason = (contact.Reason ?? "").ReplaceLineEndings(" ").Trim();
            contact.Until = (contact.Until ?? "").Trim();
            if (contact.Chat.Length is 0 or > MaxNameChars || !seen.Add(contact.Chat)) continue;
            if (contact.Address.Length > MaxAddressChars) contact.Address = contact.Address[..MaxAddressChars];
            if (contact.Reason.Length > MaxReasonChars) contact.Reason = contact.Reason[..MaxReasonChars];
            if (!Enum.IsDefined(contact.Relation) || contact.Relation == ChatRelation.Group) contact.Relation = ChatRelation.Colleague;
            contact.Messages = Math.Max(0, contact.Messages);
            learned.Add(contact);
            if (learned.Count == MaxContacts) break;
        }
        Learned = learned;
    }
}

public sealed class EnterApp
{
    public string App { get; set; } = "";
    public double DelaySeconds { get; set; } = 0.5;
}

public sealed class OutputSettings
{
    /// <summary>Put the previous clipboard content back after a result was pasted.</summary>
    public bool RestoreClipboard { get; set; } = true;
    /// <summary>
    /// Programs that get results typed key by key instead of pasted: terminals whose Ctrl+V is not paste. Everything
    /// else gets one paste per result.
    /// </summary>
    public List<string> TypeApps { get; set; } = ["mintty.exe", "putty.exe", "wezterm-gui.exe", "alacritty.exe", "kitty.exe"];
    public List<EnterApp> EnterApps { get; set; } = [new() { App = "happ.exe", DelaySeconds = 0.5 }, new() { App = "hexin.exe", DelaySeconds = 0.5 }];
    public string TrashPunc { get; set; } = "，。,.";
    public int TrashPuncThreshold { get; set; } = 8;
    public List<string> TrashPuncApps { get; set; } = ["WeiXin.exe"];
}

public sealed class HotwordEntry
{
    public string Word { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    /// <summary>Do not replace when one of these words is nearby.</summary>
    public List<string> Blacklist { get; set; } = [];
    public bool Enabled { get; set; } = true;
}

public sealed class HotwordSettings
{
    public bool Enabled { get; set; } = true;
    public double Threshold { get; set; } = 0.85;
    public double SimilarThreshold { get; set; } = 0.6;
    public bool RulesEnabled { get; set; } = true;
    public List<HotwordEntry> Entries { get; set; } = [];
    public List<RegexRule> Rules { get; set; } = DefaultRules.Create();
}

public sealed class GlossaryEntry
{
    public string Group { get; set; } = "";
    /// <summary>Correct spellings (usually one).</summary>
    public List<string> Names { get; set; } = [];
    /// <summary>Common misrecognitions.</summary>
    public List<string> Aliases { get; set; } = [];
    public string Note { get; set; } = "";
    /// <summary>Also pass the term to Qwen3-ASR as a recognition hint (when enabled).</summary>
    public bool AsrHint { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class GlossarySettings
{
    public List<GlossaryEntry> Entries { get; set; } = [];
    public List<GlossaryEntry> Learned { get; set; } = [];
}

public sealed class FileTranscriptionSettings
{
    public bool SaveSrt { get; set; } = true;
    public bool SaveTxt { get; set; } = true;
    public bool SaveJson { get; set; } = true;
    public bool SaveMerge { get; set; }
    public int SegmentSeconds { get; set; } = 60;
    public int OverlapSeconds { get; set; } = 4;
}

public sealed class AdvancedSettings
{
    public bool UdpBroadcast { get; set; }
    public List<string> UdpTargets { get; set; } = ["127.255.255.255:6017"];
    public bool UdpControl { get; set; }
    public string UdpControlAddress { get; set; } = "127.0.0.1";
    public int UdpControlPort { get; set; } = 6018;
    public string LogLevel { get; set; } = "Info";
}
