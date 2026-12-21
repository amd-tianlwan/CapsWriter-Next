namespace CapsWriter.Core.Llm;

/// <summary>An earlier message of the user: whether it went to the same chat, and how long ago.</summary>
public sealed record TeamsReference(string Text, bool SameChat, TimeSpan? Age = null)
{
    /// <summary>The line of the reference block before recipients were sent (1.5.7 and earlier).</summary>
    public string Line => (SameChat ? "- [同一聊天] " : "- [其他或未知聊天] ") + Text.ReplaceLineEndings("\n  ");

    /// <summary>"- [35 分钟前] …" for the messages of the same chat.</summary>
    public string AgedLine => $"- [{TeamsHistory.AgeLabel(Age)}] " + Text.ReplaceLineEndings("\n  ");

    public string PlainLine => "- " + Text.ReplaceLineEndings("\n  ");
}

/// <summary>Recent successful dictations for each chat service, shared by its desktop and browser clients.</summary>
public sealed class TeamsHistory
{
    /// <summary>Kept per service, so the messages of one chat survive traffic in the others.</summary>
    public const int Stored = 200;

    private sealed record Entry(string Text, string? Conversation, string? Chat, DateTimeOffset Time);
    private readonly Dictionary<string, Queue<Entry>> _platforms = new();
    private readonly Lock _gate = new();

    public void Add(string text, DictationScene scene, DateTimeOffset time)
    {
        if (scene.ChatPlatform is not { } platform || string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            if (!_platforms.TryGetValue(platform, out var entries)) _platforms[platform] = entries = new();
            entries.Enqueue(new(text, scene.ChatConversation, scene.ChatName, time));
            if (entries.Count > Stored) entries.Dequeue();
        }
    }

    /// <summary>
    /// A verified conversation identifier decides when both sides have one. Otherwise the chat's name in the window
    /// title does (<paramref name="byName"/>): two chats of the same name then count as one.
    /// </summary>
    private static bool Same(DictationScene scene, Entry entry, bool byName)
    {
        if (scene.ChatConversation is { } conversation && entry.Conversation is { } other)
            return string.Equals(conversation, other, StringComparison.OrdinalIgnoreCase);
        return byName && scene.ChatName is { } chat && entry.Chat is { } name && string.Equals(chat, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The references of a request. With a profile that sends the recipient: the latest messages of the same chat
    /// (by identifier or name) from the last days, then a few of other chats for the user's way of writing. Without:
    /// the latest <see cref="PolishProfile.TeamsHistoryItems"/> of the service, the same chat told by identifier only.
    /// Oldest first, inside the token budget.
    /// </summary>
    public IReadOnlyList<TeamsReference> For(DictationScene scene, DateTimeOffset now, int retentionDays, int tokenBudget, PolishProfile? profile = null)
    {
        var selected = new List<(TeamsReference Reference, DateTimeOffset Time)>();
        if (scene.ChatPlatform is not { } platform) return [];
        bool rewrite = profile is { TeamsRewrite: true };
        tokenBudget -= TokenEstimator.Estimate((rewrite ? MessageBuilder.SameChatHeader + "\n" + MessageBuilder.OtherChatsHeader : MessageBuilder.TeamsReferenceHeader) + "\n") + 1;
        var oldest = now.AddDays(-retentionDays);
        var sameChatOldest = rewrite ? now.AddDays(-profile!.TeamsSameChatDays) : oldest;
        int sameLeft = rewrite ? profile!.TeamsSameChatItems : int.MaxValue, otherLeft = rewrite ? profile!.TeamsOtherItems : int.MaxValue;
        lock (_gate)
        {
            if (!_platforms.TryGetValue(platform, out var entries)) return [];
            foreach (var entry in rewrite ? entries.Reverse() : entries.Reverse().Take(PolishProfile.TeamsHistoryItems))
            {
                if (entry.Time < oldest || entry.Time > now) continue;
                bool same = Same(scene, entry, byName: rewrite);
                if (same && entry.Time < sameChatOldest) same = false;
                if ((same ? sameLeft : otherLeft) <= 0) continue;
                var item = new TeamsReference(entry.Text, same, now - entry.Time);
                // Round up per line so joining several fractional estimates cannot exceed the shared budget.
                int tokens = TokenEstimator.Estimate((rewrite && same ? item.AgedLine : item.Line) + "\n") + 1;
                if (tokens > tokenBudget) continue;
                selected.Add((item, entry.Time));
                tokenBudget -= tokens;
                if (same) sameLeft--;
                else otherLeft--;
            }
        }
        selected.Reverse();
        return selected.Select(s => s.Reference).ToList();
    }

    /// <summary>How the user's earlier messages in this chat addressed the other side (<see cref="TeamsMessage.UsualAddress"/>).</summary>
    public string? UsualAddress(DictationScene scene, DateTimeOffset now, int retentionDays)
    {
        if (scene.ChatPlatform is not { } platform) return null;
        var oldest = now.AddDays(-retentionDays);
        lock (_gate)
        {
            return _platforms.TryGetValue(platform, out var entries)
                ? TeamsMessage.UsualAddress(entries.Where(e => e.Time >= oldest && e.Time <= now && Same(scene, e, byName: true)).Select(e => e.Text).ToList())
                : null;
        }
    }

    public static string AgeLabel(TimeSpan? age) => age switch
    {
        null => "之前",
        { TotalMinutes: < 2 } => "刚才",
        { TotalMinutes: < 60 } a => $"{(int)a.TotalMinutes} 分钟前",
        { TotalHours: < 24 } a => $"{(int)a.TotalHours} 小时前",
        { TotalDays: < 2 } => "昨天",
        var a => $"{(int)a.Value.TotalDays} 天前",
    };

    public void Clear()
    {
        lock (_gate) _platforms.Clear();
    }
}
