using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

/// <summary>Where a dictation goes; the polish prompt tidies each kind its own way (section "按场景整理").</summary>
public enum SceneKind
{
    /// <summary>Not recognized: tidied up as before.</summary>
    Unknown,
    /// <summary>A message to people: Teams, WeChat, Slack and their web versions.</summary>
    Chat,
    /// <summary>An email: Outlook, Gmail.</summary>
    Email,
    /// <summary>A search box: one short query.</summary>
    Search,
    /// <summary>An instruction to an AI assistant: the chat of Cursor or VS Code, Codex, Claude, ChatGPT.</summary>
    Ai,
    /// <summary>A terminal (Wave, Windows Terminal, an editor's terminal panel), usually Claude Code or Codex.</summary>
    Terminal,
    /// <summary>The code area of an editor.</summary>
    Code,
}

/// <summary>What the focus looked like when the recording started (from UI Automation); any of it may be missing.</summary>
public sealed record SceneFocus(string? ControlType, string? ElementClass, bool? ReadOnly, bool Terminal, ChatIdentity? ChatIdentity = null);

/// <summary>The scene of one dictation: its kind, the program, the window title without the program's suffix, and a label.</summary>
public sealed record DictationScene(SceneKind Kind, string App, string Title, string Where)
{
    public static DictationScene None { get; } = new(SceneKind.Unknown, "", "", "");

    /// <summary>A scene as the dictation history recorded it (kind name, program, title), enough for its <see cref="ContextKey"/>.</summary>
    public static DictationScene FromRecord(string? kind, string? app, string? title, string? surface = null, string? chatKey = null)
    {
        var scene = new DictationScene(Enum.TryParse<SceneKind>(kind, out var k) ? k : SceneKind.Unknown, app ?? "", title ?? "", "");
        if (scene.Kind is not (SceneKind.Chat or SceneKind.Unknown)) return scene;
        // An old cleaned browser title may no longer identify the service. Do not guess from the contact's name.
        var source = SceneClassifier.RecordedChatSource(scene.App, scene.Title, surface);
        if (source == null) return scene;
        var restored = SceneClassifier.ChatScene(scene.App, scene.Title, source, null);
        var storedKey = ChatIdentity.StoredKey(chatKey);
        return restored with { ChatConversation = storedKey != null && restored.ChatConversation != null &&
            storedKey != restored.ChatConversation ? null : storedKey ?? restored.ChatConversation };
    }

    public bool IsTeams => Kind == SceneKind.Chat && Where is "Teams" or "Teams 网页版";

    public string? ChatPlatform => Kind == SceneKind.Chat ? SceneClassifier.PlatformKey(Where) : null;

    public string? ChatConversation { get; internal init; }

    /// <summary>The chat as its window title names it ("Lin, Ji (Demo-Team)", a group's name); null when the title names none.</summary>
    public string? ChatName => Kind == SceneKind.Chat ? SceneClassifier.ChatName(Title) : null;

    /// <summary>The kind as the polish prompt names it.</summary>
    public string KindName => Kind switch
    {
        SceneKind.Chat => "聊天",
        SceneKind.Email => "邮件",
        SceneKind.Search => "搜索框",
        SceneKind.Ai => "AI 指令",
        SceneKind.Terminal => "终端",
        SceneKind.Code => "代码编辑器",
        _ => "",
    };

    /// <summary>"聊天（Teams）"; empty when not recognized.</summary>
    public string Label => Kind == SceneKind.Unknown ? "" : Where.Length > 0 ? $"{KindName}（{Where}）" : KindName;

    /// <summary>
    /// The results that may serve as context for each other: one conversation for chat and email (the window title
    /// names it), one program otherwise (an editor's title changes with the open file).
    /// </summary>
    public string ContextKey => (Kind is SceneKind.Chat or SceneKind.Email && Title.Length > 0 ? App + "\n" + Title : App).ToLowerInvariant();

    /// <summary>The line of the LLM log: the label and the window ("聊天（Teams） · 窗口：Chat | 陈悦").</summary>
    public string LogLine => (Label, Title) switch
    {
        ({ Length: > 0 } label, { Length: > 0 } title) => $"{label} · 窗口：{title}",
        ({ Length: > 0 } label, _) => label,
        (_, { Length: > 0 } title) => $"{App} · 窗口：{title}",
        _ => App,
    };
}

/// <summary>Tells the scene from the program, the window title and the focused control (pure; unit tested).</summary>
public static partial class SceneClassifier
{
    public const int MaxTitleChars = 80;

    private static readonly Dictionary<string, string> ChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ms-teams.exe"] = "Teams", ["Teams.exe"] = "Teams", ["WeiXin.exe"] = "微信", ["WeChat.exe"] = "微信",
        ["Telegram.exe"] = "Telegram", ["Slack.exe"] = "Slack", ["DingTalk.exe"] = "钉钉", ["Feishu.exe"] = "飞书",
        ["Lark.exe"] = "Lark", ["WhatsApp.exe"] = "WhatsApp", ["QQ.exe"] = "QQ", ["Discord.exe"] = "Discord", ["Signal.exe"] = "Signal",
    };

    private static readonly Dictionary<string, string> ChatPlatforms = ChatApps.Values.Distinct()
        .ToDictionary(PlatformId, name => name, StringComparer.OrdinalIgnoreCase);

    private static string PlatformId(string name) => name switch
    {
        "微信" => "wechat", "钉钉" => "dingtalk", "飞书" => "feishu", _ => name.ToLowerInvariant(),
    };

    internal static string? PlatformKey(string where)
    {
        string name = where.EndsWith(" 网页版", StringComparison.Ordinal) ? where[..^4] : where;
        string id = PlatformId(name);
        return ChatPlatforms.ContainsKey(id) ? id : null;
    }

    private static readonly Dictionary<string, string> EmailApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OUTLOOK.EXE"] = "Outlook", ["olk.exe"] = "Outlook", ["HxOutlook.exe"] = "Windows 邮件", ["Thunderbird.exe"] = "Thunderbird",
        ["Foxmail.exe"] = "Foxmail",
    };

    private static readonly Dictionary<string, string> AiApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ChatGPT.exe"] = "Codex / ChatGPT", ["Codex.exe"] = "Codex", ["Claude.exe"] = "Claude",
    };

    /// <summary>Editors with an AI chat, a code area and a terminal panel.</summary>
    private static readonly Dictionary<string, string> EditorApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cursor.exe"] = "Cursor", ["Code.exe"] = "VS Code", ["Code - Insiders.exe"] = "VS Code", ["Windsurf.exe"] = "Windsurf",
        ["VSCodium.exe"] = "VSCodium", ["Trae.exe"] = "Trae",
    };

    /// <summary>Editors whose chat input is a Monaco editor too (Copilot Chat), so Monaco there cannot mean the code area.</summary>
    private static readonly HashSet<string> MonacoChatApps = new(StringComparer.OrdinalIgnoreCase) { "Code.exe", "Code - Insiders.exe", "VSCodium.exe" };

    private static readonly Dictionary<string, string> BrowserApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome.exe"] = "Chrome", ["msedge.exe"] = "Edge", ["firefox.exe"] = "Firefox", ["brave.exe"] = "Brave",
        ["opera.exe"] = "Opera", ["vivaldi.exe"] = "Vivaldi", ["Arc.exe"] = "Arc",
    };

    private static readonly Dictionary<string, string> SearchApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SearchHost.exe"] = "Windows 搜索", ["SearchApp.exe"] = "Windows 搜索",
    };

    /// <summary>Web pages by what their title says, first match wins.</summary>
    private static readonly (string Word, SceneKind Kind, string Where)[] Sites =
    [
        ("Gmail", SceneKind.Email, "Gmail"),
        ("Outlook", SceneKind.Email, "Outlook 网页版"),
        ("ChatGPT", SceneKind.Ai, "ChatGPT 网页版"),
        ("Claude", SceneKind.Ai, "Claude 网页版"),
        ("Gemini", SceneKind.Ai, "Gemini 网页版"),
        ("DeepSeek", SceneKind.Ai, "DeepSeek 网页版"),
        ("Copilot", SceneKind.Ai, "Copilot 网页版"),
        ("Perplexity", SceneKind.Ai, "Perplexity"),
    ];

    private static readonly string[] SearchSites = ["Google", "Bing", "百度", "YouTube", "GitHub"];

    /// <summary>What browsers append to the page title.</summary>
    [GeneratedRegex(@"\s+[-–—|]\s+(Google Chrome|Microsoft\u200B?\s?Edge|Mozilla Firefox|Brave|Opera|Vivaldi|Arc)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex BrowserSuffix();

    /// <summary>What programs append to their window title; on a web page it names the site, so it stays for the site check.</summary>
    [GeneratedRegex(@"\s+[-–—|]\s+(Microsoft Teams|Cursor|Visual Studio Code)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ProgramSuffix();

    /// <summary>"(3) " in front of a title: unread messages, which change while the conversation stays the same.</summary>
    [GeneratedRegex(@"^\(\d+\+?\)\s*")]
    private static partial Regex UnreadCount();

    private static string PageTitle(string title)
    {
        var text = BrowserSuffix().Replace(title.Replace('\n', ' ').Replace('\r', ' ').Trim(), "").Trim();
        return UnreadCount().Replace(text, "").Trim();
    }

    private static readonly string[] WebChats = ["Microsoft Teams", "Slack", "WhatsApp", "Telegram", "Discord"];

    private static readonly string[] TitleSeparators = [" | ", " - ", " – ", " — "];

    private static string? WebChatSource(string page)
    {
        if (page.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(page, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
            bool InPath(string root) => uri.AbsolutePath == root || uri.AbsolutePath.StartsWith(root + "/", StringComparison.Ordinal);
            return uri.Host switch
            {
                "app.slack.com" when InPath("/client") => "Slack 网页版",
                "web.whatsapp.com" => "WhatsApp 网页版",
                "web.telegram.org" => "Telegram 网页版",
                "discord.com" when InPath("/channels") => "Discord 网页版",
                "teams.microsoft.com" or "teams.cloud.microsoft" when uri.AbsolutePath == "/" || InPath("/v2") || InPath("/l/chat") => "Teams 网页版",
                _ => null,
            };
        }
        var parts = page.Split(TitleSeparators, StringSplitOptions.TrimEntries);
        var name = parts[^1];
        if (name.EndsWith(" Web", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (parts.Length >= 2 && parts[0].Equals("Discord", StringComparison.OrdinalIgnoreCase)) name = "Discord";
        var match = WebChats.FirstOrDefault(w => w.Equals(name, StringComparison.OrdinalIgnoreCase));
        return match == null ? null : (match == "Microsoft Teams" ? "Teams" : match) + " 网页版";
    }

    internal static string? RecordedChatSource(string app, string title, string? surface)
    {
        if (ChatApps.TryGetValue(app, out var native)) return native;
        if (!BrowserApps.ContainsKey(app)) return null;
        if (!string.IsNullOrEmpty(surface)) return ChatPlatforms.TryGetValue(surface, out var name) ? name + " 网页版" : null;
        return WebChatSource(PageTitle(title));
    }

    public static bool MayExposeChatIdentity(string app) => ChatApps.ContainsKey(app) || BrowserApps.ContainsKey(app);

    /// <summary>What Teams puts in front of the chat's name: "聊天 | Lin, Ji".</summary>
    private static readonly string[] ChatViews = ["聊天", "Chat"];

    /// <summary>Titles that name the program or one of its views, not a chat.</summary>
    private static readonly HashSet<string> ProgramTitles = new(ChatApps.Values.Concat(WebChats).Concat(ChatViews)
        .Concat(["活动", "Activity", "日历", "Calendar", "团队", "Teams", "通话", "Calls", "WeChat", "Weixin"]), StringComparer.OrdinalIgnoreCase);

    /// <summary>The chat a cleaned window title names: "Lin, Ji (Demo-Team)" of "聊天 | Lin, Ji (Demo-Team)"; null for the program's own title.</summary>
    internal static string? ChatName(string title)
    {
        var name = title.Trim();
        foreach (var view in ChatViews)
        {
            if (name.StartsWith(view + " | ", StringComparison.OrdinalIgnoreCase))
            {
                name = name[(view.Length + 3)..].Trim();
                break;
            }
        }
        return name.Length == 0 || ProgramTitles.Contains(name) ? null : name;
    }

    internal static DictationScene ChatScene(string app, string rawTitle, string where, ChatIdentity? control)
    {
        string page = PageTitle(rawTitle);
        var platform = PlatformKey(where);
        var explicitIds = page.Split(TitleSeparators, StringSplitOptions.TrimEntries)
            .Select(ChatIdentity.FromEvidence).OfType<ChatIdentity>().Distinct().ToList();
        string title = explicitIds.Count > 0 || page.Contains("://", StringComparison.Ordinal) ? "" : CleanTitle(page);
        if (control != null && !explicitIds.Contains(control)) explicitIds.Add(control);
        return new(SceneKind.Chat, app, title, where)
        {
            ChatConversation = explicitIds.Count == 1 && explicitIds[0].Platform == platform ? explicitIds[0].Key : null,
        };
    }

    public static string CleanTitle(string title)
    {
        var text = ProgramSuffix().Replace(PageTitle(title), "").Trim();
        return text.Length > MaxTitleChars ? text[..MaxTitleChars] : text;
    }

    public static DictationScene Classify(string app, string windowTitle, SceneFocus? focus)
    {
        var title = CleanTitle(windowTitle);
        var page = PageTitle(windowTitle);
        DictationScene Scene(SceneKind kind, string where) => kind == SceneKind.Chat
            ? ChatScene(app, windowTitle, where, focus?.ChatIdentity) : new(kind, app, title, where);

        EditorApps.TryGetValue(app, out var editor);
        BrowserApps.TryGetValue(app, out var browser);
        if (focus is { Terminal: true })
            return Scene(SceneKind.Terminal, editor is null ? Named(app) : $"{editor} 的终端面板");
        if (SearchApps.TryGetValue(app, out var search))
            return Scene(SceneKind.Search, search);
        if (focus is not null && editor is null && IsSearchBox(focus))
            return Scene(SceneKind.Search, browser is null ? Named(app) : SearchSite(page) ?? browser);
        if (editor is not null)
            return IsCodeArea(focus) && !MonacoChatApps.Contains(app) ? Scene(SceneKind.Code, $"{editor} 的代码编辑区") : Scene(SceneKind.Ai, $"{editor} 的 AI 对话框");
        if (ChatApps.TryGetValue(app, out var chat))
            return Scene(SceneKind.Chat, chat);
        if (EmailApps.TryGetValue(app, out var email))
            return Scene(SceneKind.Email, email);
        if (AiApps.TryGetValue(app, out var ai))
            return Scene(SceneKind.Ai, ai);
        if (browser is not null)
        {
            if (WebChatSource(page) is { } webChat) return Scene(SceneKind.Chat, webChat);
            foreach (var (word, kind, where) in Sites)
                if (page.Contains(word, StringComparison.OrdinalIgnoreCase))
                    return Scene(kind, where);
        }
        return Scene(SceneKind.Unknown, "");
    }

    private static string Named(string app) =>
        ChatApps.GetValueOrDefault(app) ?? EmailApps.GetValueOrDefault(app) ?? AiApps.GetValueOrDefault(app) ?? BrowserApps.GetValueOrDefault(app) ??
        (app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app[..^4] : app);

    private static string? SearchSite(string title) =>
        SearchSites.FirstOrDefault(site => title.Contains(site, StringComparison.OrdinalIgnoreCase));

    /// <summary>An editable combo box (Google's and YouTube's search inputs are) or an edit whose class says search.</summary>
    private static bool IsSearchBox(SceneFocus focus) =>
        focus.ReadOnly != true && (focus.ControlType == "ComboBox" ||
            focus.ControlType == "Edit" && focus.ElementClass?.Contains("search", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Monaco, the code area of VS Code and Cursor: an EditContext element or its older input area.</summary>
    private static bool IsCodeArea(SceneFocus? focus) =>
        focus?.ElementClass is { } cls && (cls.Contains("native-edit-context", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("monaco", StringComparison.OrdinalIgnoreCase) || cls.Contains("inputarea", StringComparison.OrdinalIgnoreCase));
}
