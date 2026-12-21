using System.Text.RegularExpressions;
using CapsWriter.Core.Config;

namespace CapsWriter.Core.Llm;

/// <summary>Who a chat message goes to, as the polishing request says it.</summary>
public sealed record ChatRecipient(string Name, ChatRelation Relation, string Address = "")
{
    public const string Prefix = "收件人：";

    public string RelationName => ChatContacts.RelationName(Relation);

    /// <summary>"收件人：Lin, Ji（领导，平时称呼“吉哥”）" or "收件人：群聊“性能组”".</summary>
    public string Line => Relation == ChatRelation.Group
        ? $"{Prefix}群聊“{Name}”"
        : $"{Prefix}{Name}（{RelationName}{(Address.Length > 0 ? $"，平时称呼“{Address}”" : "")}）";
}

/// <summary>
/// One chat of the settings page, with the relation a message there gets now. <paramref name="Address"/> is what the
/// user set, <paramref name="UsualAddress"/> what the earlier messages show and applies while nothing is set.
/// <paramref name="Set"/>: the user chose the relation. Otherwise <paramref name="Read"/> messages were read to
/// judge it for <paramref name="Reason"/>, or none yet (0) and the name decides. <paramref name="Sent"/>: the
/// messages of this chat in the history.
/// </summary>
public sealed record KnownChat(string Chat, ChatRelation Relation, string Address, string UsualAddress, bool Set,
    string Reason = "", int Read = 0, int Sent = 0)
{
    public override string ToString() => Chat;
}

/// <summary>The user's polished messages of one chat of the history, oldest first.</summary>
public sealed record SentMessages(string Chat, IReadOnlyList<Memory.HistoryItem> Items);

/// <summary>
/// Resolves the chat of a scene (pure; unit tested): what the user set, otherwise what was judged from the user's
/// messages there, otherwise a colleague or a group by the chat's name.
/// </summary>
public static partial class ChatContacts
{
    // "Lin, Ji", "Taylor, Jamie (Demo-Team)", or a short Chinese name.
    [GeneratedRegex(@"^(?:[\p{L}'’.\-]+(?: [\p{L}'’.\-]+)*, [\p{L}'’.\-]+(?: [\p{L}'’.\-]+)*(?: \([^()]*\))?|[\u3400-\u9fff·]{2,4})$")]
    private static partial Regex PersonName();

    [GeneratedRegex(@"\s*\([^()]*\)$")]
    private static partial Regex Department();

    /// <summary>"Lin, Ji (Demo-Team)" as it leaves this computer: "Lin, Ji".</summary>
    public static string WithoutDepartment(string chat) => Department().Replace(chat, "");

    public static string RelationName(ChatRelation relation) => relation switch
    {
        ChatRelation.Manager => "领导",
        ChatRelation.CrossTeam => "跨团队同事",
        ChatRelation.Group => "群聊",
        _ => "同事",
    };

    // Short Chinese names of groups: "性能组", "发布讨论", "周会".
    [GeneratedRegex("(?:组|群|会|部|队|讨论|同步|交接|项目|团队)$")]
    private static partial Regex GroupWord();

    /// <summary>A chat named like one person; anything else (a topic, several names) is taken for a group.</summary>
    public static bool LooksLikePerson(string chat) => PersonName().IsMatch(chat.Trim()) && !GroupWord().IsMatch(chat.Trim());

    public static ChatRelation DefaultRelation(string chat) => LooksLikePerson(chat) ? ChatRelation.Colleague : ChatRelation.Group;

    /// <summary>
    /// The chats of the dictation history, latest first, each with the messages the user sent there (the polished
    /// results; what the other side wrote is never in the history).
    /// </summary>
    public static IReadOnlyList<SentMessages> Sent(IEnumerable<Memory.HistoryItem> history)
    {
        var messages = new Dictionary<string, List<Memory.HistoryItem>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var item in history)
        {
            if (item.Source is not null) continue;
            var scene = DictationScene.FromRecord(item.Scene, item.App, item.Title, item.Surface, item.ChatKey);
            if (scene.ChatPlatform is null || scene.ChatName is not { } chat) continue;
            if (!messages.TryGetValue(chat, out var list)) messages[chat] = list = [];
            else order.RemoveAll(c => string.Equals(c, chat, StringComparison.OrdinalIgnoreCase));
            order.Add(chat);
            if (item.Polished) list.Add(item);
        }
        order.Reverse();
        return order.Select(chat => new SentMessages(chat, messages[chat])).ToList();
    }

    /// <summary>
    /// The chats the settings page lists: those of the dictation history, latest first, then the ones only the
    /// settings know. Each with what a message there gets now, and the address the user's messages there open with.
    /// </summary>
    public static IReadOnlyList<KnownChat> Known(ChatSettings settings, IEnumerable<Memory.HistoryItem> history)
    {
        var chats = Sent(history);
        var sent = chats.ToDictionary(s => s.Chat, s => s.Items, StringComparer.OrdinalIgnoreCase);
        var order = chats.Select(s => s.Chat).ToList();
        foreach (var chat in settings.Contacts.Select(c => c.Chat).Concat(settings.Learned.Select(c => c.Chat)))
            if (!order.Contains(chat, StringComparer.OrdinalIgnoreCase)) order.Add(chat);
        return order.Select(chat =>
        {
            var contact = Find(settings, chat);
            var learned = contact is null ? Learned(settings, chat) : null;
            var relation = RelationOf(settings, chat);
            var items = sent.GetValueOrDefault(chat) ?? [];
            string usual = relation == ChatRelation.Group ? "" : TeamsMessage.UsualAddress(items.Select(i => i.Output)) ?? Learned(settings, chat)?.Address ?? "";
            return new KnownChat(chat, relation, contact?.Address ?? "", usual, contact is not null, learned?.Reason ?? "", learned?.Messages ?? 0, items.Count);
        }).ToList();
    }

    public static ChatContact? Find(ChatSettings settings, string? chat) => chat is not { Length: > 0 } ? null
        : settings.Contacts.FirstOrDefault(c => string.Equals(c.Chat, chat, StringComparison.OrdinalIgnoreCase));

    /// <summary>What the user's messages to this chat said about it; null for a chat not judged yet, and for a group.</summary>
    public static LearnedContact? Learned(ChatSettings settings, string? chat) => chat is not { Length: > 0 } || !LooksLikePerson(chat) ? null
        : settings.Learned.FirstOrDefault(c => string.Equals(c.Chat, chat, StringComparison.OrdinalIgnoreCase));

    /// <summary>The relation a message to this chat gets: set by the user, judged from the messages, or by the name.</summary>
    public static ChatRelation RelationOf(ChatSettings settings, string chat) =>
        Find(settings, chat)?.Relation ?? Learned(settings, chat)?.Relation ?? DefaultRelation(chat);

    /// <summary>
    /// The recipient of a message in this scene. The relation as <see cref="RelationOf"/>; the address the user set,
    /// otherwise the one the user's recent messages there open with, otherwise the one found when the chat was judged.
    /// Null when the window title names no chat. The department in parentheses stays on this computer.
    /// </summary>
    public static ChatRecipient? Resolve(ChatSettings settings, DictationScene scene, string? usualAddress = null)
    {
        if (scene.ChatName is not { } chat) return null;
        var contact = Find(settings, chat);
        var relation = RelationOf(settings, chat);
        string address = relation == ChatRelation.Group ? "" : contact is { Address.Length: > 0 } ? contact.Address
            : usualAddress is { Length: > 0 } ? usualAddress : Learned(settings, chat)?.Address ?? "";
        string name = relation == ChatRelation.Group ? chat : Department().Replace(chat, "");
        return new ChatRecipient(name, relation, address);
    }
}
