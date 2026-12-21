using CapsWriter.Core.Input;
using CapsWriter.Core.Llm;

namespace CapsWriter.Core.Config;

/// <summary>
/// The changes the settings pages make, applied to a copy of the settings when they are saved. Each one touches only
/// what the page shows, so settings that are no longer on screen (other hotkeys, glossary groups) stay as they were.
/// </summary>
public static class SettingsEdits
{
    public const string MouseKey = "x2";

    /// <summary>Copies only fields shown by the shared service panel.</summary>
    public static void SetService(LlmSettings target, LlmSettings service)
    {
        target.UseCodex = service.UseCodex;
        target.Codex = service.Codex;
        target.Provider = service.Provider;
        target.BaseUrl = service.BaseUrl;
        target.ApiKey = service.ApiKey;
        target.Model = service.Model;
        target.LearnModel = service.LearnModel;
    }

    /// <summary>A deliberate provider change resets both model choices to that provider's presets.</summary>
    public static void SetServiceProvider(LlmSettings service, LlmProvider provider)
    {
        service.Provider = provider.Id;
        if (provider.BaseUrl.Length > 0) service.BaseUrl = provider.BaseUrl;
        service.Model = provider.DefaultModel;
        service.LearnModel = provider.LearnModel;
    }

    /// <summary>
    /// The relation and usual address the user chose for one chat. It is kept whatever it says, also when it equals
    /// what was judged from the messages: a later judgement must not change what the user decided.
    /// </summary>
    public static void SetChatContact(ChatSettings chat, string name, ChatRelation relation, string address)
    {
        name = name.Trim();
        address = relation == ChatRelation.Group ? "" : address.Trim();
        if (name.Length is 0 or > ChatSettings.MaxNameChars) return;
        if (address.Length > ChatSettings.MaxAddressChars) address = address[..ChatSettings.MaxAddressChars];
        chat.Contacts.RemoveAll(c => string.Equals(c.Chat, name, StringComparison.OrdinalIgnoreCase));
        chat.Contacts.Insert(0, new ChatContact { Chat = name, Relation = relation, Address = address });
        if (chat.Contacts.Count > ChatSettings.MaxContacts)
            chat.Contacts.RemoveRange(ChatSettings.MaxContacts, chat.Contacts.Count - ChatSettings.MaxContacts);
    }

    /// <summary>恢复自动判断: forgets what the user chose, so the chat follows its messages again.</summary>
    public static void ClearChatContact(ChatSettings chat, string name) =>
        chat.Contacts.RemoveAll(c => string.Equals(c.Chat, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Stores what the messages of one chat say about it, replacing the earlier judgement; latest first.</summary>
    public static void SetLearnedContact(ChatSettings chat, LearnedContact learned)
    {
        chat.Learned.RemoveAll(c => string.Equals(c.Chat, learned.Chat, StringComparison.OrdinalIgnoreCase));
        chat.Learned.Insert(0, learned);
        if (chat.Learned.Count > ChatSettings.MaxContacts)
            chat.Learned.RemoveRange(ChatSettings.MaxContacts, chat.Learned.Count - ChatSettings.MaxContacts);
    }

    /// <summary>The model for long chat messages; the polishing model itself is stored as empty.</summary>
    public static void SetChatModel(LlmSettings llm, string model)
    {
        model = model.Trim();
        llm.ChatModel = string.Equals(model, llm.Model, StringComparison.OrdinalIgnoreCase) ? "" : model;
    }

    /// <summary>The switch of the filter of other voices; the voice profile itself is not a setting.</summary>
    public static void SetVoiceFilter(RecognitionSettings recognition, bool on) => recognition.FilterOtherVoices = on;

    private static bool IsKeyboard(HotkeyBinding b) => KeyChord.TryParse(b.Key, out var chord) && !chord!.IsMouse;

    /// <summary>The keyboard hotkey the 语音输入 page edits: the first dictation binding that is not a mouse button.</summary>
    public static HotkeyBinding? PrimaryBinding(HotkeySettings hotkeys) =>
        hotkeys.Bindings.FirstOrDefault(b => b.Action == HotkeyAction.Dictate && IsKeyboard(b));

    /// <summary>Replaces the key of the edited binding, keeping its mode and suppression; other bindings stay.</summary>
    public static void SetPrimaryKey(HotkeySettings hotkeys, string oldKey, string newKey, HotkeyMode mode)
    {
        var binding = (oldKey.Length > 0 ? hotkeys.Bindings.FirstOrDefault(b => b.Key == oldKey && b.Action == HotkeyAction.Dictate) : null) ?? PrimaryBinding(hotkeys);
        hotkeys.Bindings.RemoveAll(b => b.Key == newKey && !ReferenceEquals(b, binding));
        if (binding is null)
        {
            hotkeys.Bindings.Insert(0, new HotkeyBinding { Key = newKey, Mode = mode, Suppress = true });
        }
        else
        {
            binding.Key = newKey;
            binding.Enabled = true;
        }
    }

    /// <summary>Changes the primary keyboard binding only.</summary>
    public static void SetPrimaryMode(HotkeySettings hotkeys, HotkeyMode mode)
    {
        if (PrimaryBinding(hotkeys) is { } binding)
            binding.Mode = mode;
    }

    /// <summary>鼠标侧键也能语音输入: enables or disables the side button binding, adding it the first time.</summary>
    public static void SetMouseButton(HotkeySettings hotkeys, bool on) => SetButton(hotkeys, MouseKey, HotkeyAction.Dictate, on);

    public static bool MouseButtonOn(HotkeySettings hotkeys) => ButtonOn(hotkeys, MouseKey, HotkeyAction.Dictate);

    public static HotkeyBinding? MouseBinding(HotkeySettings hotkeys) =>
        hotkeys.Bindings.FirstOrDefault(b => b.Key == MouseKey && b.Action == HotkeyAction.Dictate);

    public static void SetMouseMode(HotkeySettings hotkeys, HotkeyMode mode)
    {
        if (MouseBinding(hotkeys) is { } binding)
            binding.Mode = mode;
    }

    private static void SetButton(HotkeySettings hotkeys, string key, HotkeyAction action, bool on)
    {
        var binding = hotkeys.Bindings.FirstOrDefault(b => b.Key == key && b.Action == action);
        if (binding is not null)
            binding.Enabled = on;
        else if (on)
            hotkeys.Bindings.Add(new HotkeyBinding { Key = key, Mode = HotkeyMode.Hold, Suppress = true, Action = action });
    }

    private static bool ButtonOn(HotkeySettings hotkeys, string key, HotkeyAction action) =>
        hotkeys.Bindings.Any(b => b.Key == key && b.Action == action && b.Enabled);

    /// <summary>Glossary entries are told apart by their first spelling, ignoring case.</summary>
    public static bool SameTerm(GlossaryEntry entry, string name) =>
        entry.Names.Count > 0 && string.Equals(entry.Names[0], name, StringComparison.OrdinalIgnoreCase);

    public static GlossaryEntry Clone(GlossaryEntry e) => new()
    {
        Group = e.Group,
        Names = [.. e.Names],
        Aliases = [.. e.Aliases],
        Note = e.Note,
        AsrHint = e.AsrHint,
        Enabled = e.Enabled,
    };

    /// <summary>Adds a term at the top unless one with the same first spelling exists.</summary>
    public static void AddTerm(List<GlossaryEntry> list, GlossaryEntry entry, int index = 0)
    {
        if (entry.Names.Count == 0 || list.Any(x => SameTerm(x, entry.Names[0])))
            return;
        list.Insert(Math.Clamp(index, 0, list.Count), Clone(entry));
    }

    public static void RemoveTerm(List<GlossaryEntry> list, string name) => list.RemoveAll(x => SameTerm(x, name));

    /// <summary>Replaces the entry that had <paramref name="oldName"/> (or adds it, if something else removed it meanwhile).</summary>
    public static void ReplaceTerm(List<GlossaryEntry> list, string oldName, GlossaryEntry updated)
    {
        var index = list.FindIndex(x => SameTerm(x, oldName));
        if (index >= 0)
            list[index] = Clone(updated);
        else
            list.Insert(0, Clone(updated));
    }

    /// <summary>Moves a learned term into the dictionary, merging its misrecognitions into an entry of the same name.</summary>
    public static void AdoptLearned(GlossarySettings glossary, GlossaryEntry learned)
    {
        if (learned.Names.Count == 0)
            return;
        var name = learned.Names[0];
        RemoveTerm(glossary.Learned, name);
        var existing = glossary.Entries.FirstOrDefault(x => SameTerm(x, name));
        if (existing is null)
        {
            glossary.Entries.Insert(0, Clone(learned));
            return;
        }
        foreach (var alias in learned.Aliases)
        {
            if (!existing.Aliases.Contains(alias, StringComparer.OrdinalIgnoreCase))
                existing.Aliases.Add(alias);
        }
    }

    /// <summary>Splits what was typed into a list: spellings by "/", misrecognitions by commas or 、.</summary>
    public static List<string> SplitNames(string text) =>
        text.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    public static List<string> SplitAliases(string text) =>
        text.Split([',', '，', '、'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
}
