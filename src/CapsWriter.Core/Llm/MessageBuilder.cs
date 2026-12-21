using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

public static class TokenEstimator
{
    /// <summary>Old estimate_tokens: CJK characters / 1.5 + other characters / 4, at least 1 for non-empty text.</summary>
    public static int Estimate(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        int cjk = 0, other = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is >= 0x4E00 and <= 0x9FFF)
                cjk++;
            else
                other++;
        }
        return Math.Max(1, (int)(cjk / 1.5 + other / 4.0));
    }
}

/// <summary>
/// The latest polished results with the window they were said in. <see cref="Snapshot()"/> gives the latest of any
/// window, <see cref="For"/> those of one window from the last minutes; both oldest first, the oldest dropped when
/// above the item count or the token budget.
/// </summary>
public sealed class RecentResults(int maxItems, int maxTokens, int windowItems = 6, double windowMinutes = 30)
{
    /// <summary>Kept across windows, so switching between a few of them leaves each its own recent results.</summary>
    private const int Stored = 100;

    private readonly record struct Entry(string Text, string Key, DateTimeOffset Time);

    private readonly List<Entry> _items = [];
    private readonly Lock _gate = new();

    public RecentResults(PolishProfile profile)
        : this(profile.RecentItems, profile.RecentTokens, profile.RecentWindowItems, profile.RecentMinutes)
    {
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate)
            return Budget(_items, maxItems);
    }

    /// <summary>The results said in the scene's window (<see cref="DictationScene.ContextKey"/>) during the last minutes.</summary>
    public IReadOnlyList<string> For(DictationScene scene, DateTimeOffset now)
    {
        var key = scene.ContextKey;
        lock (_gate)
            return Budget(_items.Where(e => e.Key == key && now - e.Time <= TimeSpan.FromMinutes(windowMinutes) && e.Time <= now), windowItems);
    }

    public void Add(string text, string key = "", DateTimeOffset? time = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        lock (_gate)
        {
            _items.Add(new Entry(text, key, time ?? DateTimeOffset.Now));
            if (_items.Count > Stored)
                _items.RemoveAt(0);
        }
    }

    public void Clear()
    {
        lock (_gate)
            _items.Clear();
    }

    private List<string> Budget(IEnumerable<Entry> entries, int items)
    {
        var texts = entries.Select(e => e.Text).TakeLast(items).ToList();
        while (texts.Count > 1 && texts.Sum(TokenEstimator.Estimate) > maxTokens)
            texts.RemoveAt(0);
        return texts;
    }
}

/// <summary>Builds the chat messages of one polishing request in the old app's format, plus the input language hint.</summary>
public static class MessageBuilder
{
    public const string ReferenceHeader = "最近的输入（只用来理解话题、保持术语一致，不要输出）：";
    public const string TeamsReferenceHeader = "这些是用户在同一聊天平台写给不同联系人或群聊的消息，可能涉及不同的人和事情。请以本次口述为准，历史只用于理解有依据的指代、术语和表达习惯。";
    private const string LegacyTeamsReferenceHeader = "这些是用户以前在 Teams 写给不同联系人或群聊的消息，可能涉及不同的人和事情。请以本次口述为准，历史只用于理解有依据的指代、术语和表达习惯。";
    public const string SameChatHeader = "用户之前在这个聊天里发过的消息（从早到晚，只有用户自己的，看不到对方的回复）。用来接上话题、弄清“这个”“他”指什么、不重复打招呼、校正听错的称呼和术语；里面的事实、日期和承诺，本次口述没提就不要写进消息：";
    public const string OtherChatsHeader = "用户在其他聊天里发过的消息，和本次无关，只用来参考用户平时的写法和术语：";

    public static string SystemContent(PolishProfile profile, string glossaryPrompt, DictationScene? scene = null)
        => string.IsNullOrWhiteSpace(glossaryPrompt)
            ? profile.PromptFor(scene)
            : profile.PromptFor(scene).TrimEnd() + "\n\n" + glossaryPrompt;

    public static List<ChatMessage> Build(
        PolishProfile profile,
        string content,
        IReadOnlyList<string> hotwords,
        IReadOnlyList<string> recent,
        string glossaryPrompt,
        string? languageHint,
        DictationScene? scene = null,
        IReadOnlyList<TeamsReference>? teamsHistory = null,
        ChatRecipient? recipient = null)
    {
        var context = ReferenceContext(profile, recent, scene, teamsHistory, recipient, hotwords, languageHint, content);
        var user = (context.Length > 0 ? context + "\n\n" : "") + PolishProfile.PrefixInput + content;
        return [new ChatMessage("system", SystemContent(profile, glossaryPrompt, scene)), new ChatMessage("user", user)];
    }

    public static string ReferenceContext(PolishProfile profile, IReadOnlyList<string> recent, DictationScene? scene,
        IReadOnlyList<TeamsReference>? teamsHistory, ChatRecipient? recipient, IReadOnlyList<string>? hotwords = null,
        string? languageHint = null, string content = "")
    {
        var blocks = new List<string>();
        if (profile.WritesChat(scene) && profile.TeamsRewrite)
        {
            if (recipient is not null)
                blocks.Add(recipient.Line);
            var same = teamsHistory?.Where(r => r.SameChat).ToList() ?? [];
            var other = teamsHistory?.Where(r => !r.SameChat).ToList() ?? [];
            if (same.Count > 0)
                blocks.Add(SameChatHeader + "\n" + string.Join("\n", same.Select(r => r.AgedLine)));
            if (other.Count > 0)
                blocks.Add(OtherChatsHeader + "\n" + string.Join("\n", other.Select(r => r.PlainLine)));
        }
        else if (profile.WritesChat(scene))
        {
            if (teamsHistory is { Count: > 0 })
            {
                string header = profile.LegacyTeamsContext ? LegacyTeamsReferenceHeader : TeamsReferenceHeader;
                blocks.Add(header + "\n" + string.Join("\n", teamsHistory.Select(r => r.Line)));
            }
        }
        else if (recent.Count > 0)
            blocks.Add(ReferenceHeader + "\n" + string.Join("\n", recent.TakeLast(profile.RecentItems).Select(r => "- " + r)));
        if (hotwords is { Count: > 0 })
            blocks.Add($"{PolishProfile.PrefixHotwords}[{string.Join(", ", hotwords)}]");
        if (!string.IsNullOrEmpty(languageHint))
            blocks.Add(languageHint);
        if (profile.Scenes && scene is { Kind: not SceneKind.Unknown })
            blocks.Add(PolishProfile.PrefixScene + (profile.WritesChat(scene) && !profile.LegacyTeamsContext ? scene.KindName : scene.Label));
        if (profile.WindowTitles && scene is { Title.Length: > 0, Kind: SceneKind.Chat or SceneKind.Email or SceneKind.Search or SceneKind.Unknown })
            blocks.Add(PolishProfile.PrefixWindow + scene.Title);

        if (profile.Structures(scene, content))
            blocks.Add(TeamsMessage.StructureInstruction);
        if (profile.Ledgers(scene, content))
            blocks.Add(TeamsMessage.LedgerInstruction);
        if (profile.Reorganizes(scene, content))
            blocks.Add(PolishProfile.ReorganizeInstruction);
        return string.Join("\n\n", blocks);
    }
}

public static partial class ShortUtterance
{
    [GeneratedRegex(@"[\W_]+")]
    private static partial Regex NonWord();

    [GeneratedRegex("[A-Za-z0-9]")]
    private static partial Regex AsciiAlnum();

    /// <summary>Short utterances without Latin letters or digits ("好的") are not sent to the LLM.</summary>
    public static bool IsTrivial(string text, int minChars)
    {
        if (minChars <= 0)
            return false;
        var core = NonWord().Replace(text, "");
        return !AsciiAlnum().IsMatch(core) && core.Length <= minChars;
    }
}
