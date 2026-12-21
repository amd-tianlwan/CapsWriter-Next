using CapsWriter.Core.Llm;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

/// <summary>Which scene a dictation is tidied up for, from the program, its window title and the focused control.</summary>
public sealed class SceneClassifierTests
{
    private static SceneFocus Edit(string cls = "", bool terminal = false) => new("Edit", cls, false, terminal);

    [Theory]
    // The focus classes are the ones the app logged in these programs.
    [InlineData("ms-teams.exe", "Chat | 陈悦 | Microsoft Teams", "Edit", "fui-Primitive ck ck-content ck-editor__editable", SceneKind.Chat, "聊天（Teams）")]
    [InlineData("OUTLOOK.EXE", "RE: GEAK workflow - Message (HTML)", "Document", "", SceneKind.Email, "邮件（Outlook）")]
    [InlineData("olk.exe", "Mail - Tianle Wang - Outlook", "Document", "", SceneKind.Email, "邮件（Outlook）")]
    [InlineData("WeiXin.exe", "微信", "Edit", "", SceneKind.Chat, "聊天（微信）")]
    [InlineData("Cursor.exe", "DictationPipeline.cs - CapsWriter-Next - Cursor", "Edit", "tiptap ProseMirror ui-prompt-input-editor__input", SceneKind.Ai, "AI 指令（Cursor 的 AI 对话框）")]
    [InlineData("Cursor.exe", "DictationPipeline.cs - CapsWriter-Next - Cursor", "Edit", "native-edit-context", SceneKind.Code, "代码编辑器（Cursor 的代码编辑区）")]
    // Copilot Chat's input is a Monaco editor as well: in VS Code, Monaco counts as the chat.
    [InlineData("Code.exe", "README.md - Visual Studio Code", "Edit", "native-edit-context", SceneKind.Ai, "AI 指令（VS Code 的 AI 对话框）")]
    [InlineData("Windsurf.exe", "main.py - Windsurf", "Edit", "inputarea monaco-mouse-cursor-text", SceneKind.Code, "代码编辑器（Windsurf 的代码编辑区）")]
    [InlineData("ChatGPT.exe", "Codex", "Edit", "ProseMirror ProseMirror-focused", SceneKind.Ai, "AI 指令（Codex / ChatGPT）")]
    [InlineData("chrome.exe", "Google - Google Chrome", "ComboBox", "gLFyf", SceneKind.Search, "搜索框（Google）")]
    [InlineData("chrome.exe", "YouTube - Google Chrome", "ComboBox", "ytSearchboxComponentInput yt-searchbox-input title", SceneKind.Search, "搜索框（YouTube）")]
    [InlineData("msedge.exe", "Inbox (3) - tianle@example.com - Gmail - Microsoft\u200B Edge", "Document", "", SceneKind.Email, "邮件（Gmail）")]
    [InlineData("chrome.exe", "ChatGPT - Google Chrome", "Edit", "ProseMirror", SceneKind.Ai, "AI 指令（ChatGPT 网页版）")]
    [InlineData("chrome.exe", "Chat | Microsoft Teams - Google Chrome", "Edit", "ck-editor__editable", SceneKind.Chat, "聊天（Teams 网页版）")]
    [InlineData("chrome.exe", "#general | 朋友 | Slack - Google Chrome", "Edit", "", SceneKind.Chat, "聊天（Slack 网页版）")]
    [InlineData("chrome.exe", "Discord | #general | 游戏群 - Google Chrome", "Edit", "", SceneKind.Chat, "聊天（Discord 网页版）")]
    [InlineData("chrome.exe", "Telegram Web - Google Chrome", "Edit", "", SceneKind.Chat, "聊天（Telegram 网页版）")]
    [InlineData("chrome.exe", "How to install Slack on Linux - Google Chrome", "Edit", "", SceneKind.Unknown, "")]
    [InlineData("chrome.exe", "vLLM V1 release notes - Google Chrome", "Document", "", SceneKind.Unknown, "")]
    [InlineData("notepad.exe", "无标题 - 记事本", "Document", "RichEditD2DPT", SceneKind.Unknown, "")]
    [InlineData("SearchHost.exe", "搜索", "Edit", "", SceneKind.Search, "搜索框（Windows 搜索）")]
    [InlineData("ms-teams.exe", "Search | Microsoft Teams", "Edit", "fui-SearchBox__input", SceneKind.Search, "搜索框（Teams）")]
    public void ProgramsTitlesAndControlsGiveTheirScene(string app, string title, string control, string cls, SceneKind kind, string label)
    {
        var scene = SceneClassifier.Classify(app, title, new SceneFocus(control, cls, false, false));
        Assert.Equal((kind, label), (scene.Kind, scene.Label));
    }

    [Theory]
    [InlineData("Wave.exe", "Wave", "终端（Wave）")]
    [InlineData("WindowsTerminal.exe", "pwsh", "终端（WindowsTerminal）")]
    [InlineData("Cursor.exe", "x.cs - Cursor", "终端（Cursor 的终端面板）")]
    public void TerminalsAreTerminalsWhateverElseTheyLookLike(string app, string title, string label)
    {
        var scene = SceneClassifier.Classify(app, title, Edit("xterm-helper-textarea", terminal: true));
        Assert.Equal((SceneKind.Terminal, label), (scene.Kind, scene.Label));
    }

    [Theory]
    [InlineData("chrome.exe", "Wikipedia - Google Chrome", "ComboBox", "", false, false, SceneKind.Search, "搜索框（Chrome）")]
    [InlineData("chrome.exe", "Jupyter - Google Chrome", "Edit", "xterm-helper-textarea", false, true, SceneKind.Terminal, "终端（Chrome）")]
    [InlineData("ms-teams.exe", "Chat | 林吉 | Microsoft Teams", "ComboBox", "", true, false, SceneKind.Chat, "聊天（Teams）")]
    [InlineData("ms-teams.exe", "Chat | 林吉 | Microsoft Teams", "Edit", null, false, false, SceneKind.Chat, "聊天（Teams）")]
    [InlineData("OUTLOOK.EXE", "Inbox - Outlook", "Edit", "searchBox", false, false, SceneKind.Search, "搜索框（Outlook）")]
    [InlineData("notepad.exe", "笔记", "ComboBox", "", false, false, SceneKind.Search, "搜索框（notepad）")]
    [InlineData("tool", "x", "ComboBox", "", false, false, SceneKind.Search, "搜索框（tool）")]
    public void SearchBoxesAndTerminalsAreToldByTheControlFirst(string app, string title, string control, string? cls, bool readOnly, bool terminal,
        SceneKind kind, string label)
    {
        var scene = SceneClassifier.Classify(app, title, new SceneFocus(control, cls, readOnly, terminal));
        Assert.Equal((kind, label), (scene.Kind, scene.Label));
    }

    [Fact]
    public void RecordedScenesComeBackWithTheirKindAndWindow()
    {
        var chat = DictationScene.FromRecord("Chat", "ms-teams.exe", "Chat | 陈悦");
        Assert.Equal((SceneKind.Chat, "聊天（Teams）"), (chat.Kind, chat.Label));
        Assert.Equal(SceneClassifier.Classify("ms-teams.exe", "Chat | 陈悦 | Microsoft Teams", null).ContextKey, chat.ContextKey);
        var unknown = DictationScene.FromRecord(null, null, null);
        Assert.Equal((SceneKind.Unknown, "", "", ""), (unknown.Kind, unknown.App, unknown.Title, unknown.KindName));
        Assert.Equal(SceneKind.Unknown, DictationScene.FromRecord("Bogus", "x.exe", "").Kind);
    }

    [Theory]
    [InlineData("WeChat.exe", "微信", null, "wechat", null)]
    [InlineData("WeiXin.exe", "聊天 | 家庭群", null, "wechat", null)]
    [InlineData("Slack.exe", "#general | 朋友 | Slack", null, "slack", null)]
    [InlineData("chrome.exe", "#general | 朋友 | Slack", null, "slack", null)]
    [InlineData("msedge.exe", "聊天 | 家庭群", "whatsapp", "whatsapp", null)]
    [InlineData("msedge.exe", "聊天 | 家庭群", null, null, null)]
    [InlineData("Discord.exe", "Discord | #general | 项目一", null, "discord", null)]
    [InlineData("Slack.exe", "Home | 公司 | Slack", null, "slack", null)]
    [InlineData("chrome.exe", "Chat | Slack", null, "slack", null)]
    [InlineData("chrome.exe", "网页提到了 Slack", null, null, null)]
    public void RestoresOnlySupportedPlatformsAndSpecificConversations(string app, string title, string? surface, string? platform, string? conversation)
    {
        var scene = DictationScene.FromRecord("Chat", app, title, surface);
        Assert.Equal(platform, scene.ChatPlatform);
        Assert.Equal(conversation, scene.ChatConversation);
        Assert.Null(DictationScene.FromRecord("Search", app, title, surface).ChatPlatform);
    }

    [Fact]
    public void ChatClientUrlsIdentifyThePlatformWithoutGuessingAConversation()
    {
        foreach (var (url, platform) in new[]
        {
            ("https://web.whatsapp.com/", "whatsapp"),
            ("https://web.telegram.org/a/", "telegram"),
            ("https://app.slack.com/client/", "slack"),
            ("https://discord.com/channels/@me", "discord"),
            ("https://teams.cloud.microsoft/v2/", "teams")
        })
        {
            var scene = SceneClassifier.Classify("chrome.exe", url + " - Google Chrome", null);
            Assert.Equal((SceneKind.Chat, platform, "", null), (scene.Kind, scene.ChatPlatform, scene.Title, scene.ChatConversation));
            Assert.Equal(platform, DictationScene.FromRecord("Chat", "chrome.exe", url).ChatPlatform);
        }
        foreach (var url in new[] { "https://web.telegram.org.other.example/a/", "http://web.whatsapp.com/",
            "https://app.slack.com/client-help/", "https://discord.com/download", "https://web.whatsapp.com:8443/",
            "https://web.telegram.org@other.example/a/" })
            Assert.Equal(SceneKind.Unknown, SceneClassifier.Classify("chrome.exe", url + " - Google Chrome", null).Kind);
    }

    [Fact]
    public void SameDisplayNameNeedsAPlatformConversationIdAndIdsStayLocal()
    {
        const string firstId = "19:abcdef01@thread.v2", secondId = "19:abcdef02@thread.v2";
        const string title = "Chat | 同名同事 | Microsoft Teams";
        var first = SceneProbe.Of("Teams.exe", title, new FocusFacts { ChatIdentity = ChatIdentity.FromEvidence(firstId) });
        var second = SceneProbe.Of("Teams.exe", title, new FocusFacts { ChatIdentity = ChatIdentity.FromEvidence(secondId) });
        var unknown = SceneProbe.Of("Teams.exe", title, null);
        string link = "https://teams.microsoft.com/l/chat/19%3Aabcdef01%40thread.v2/conversations";
        var verified = SceneProbe.Of("chrome.exe", link + " - Google Chrome", null);
        Assert.NotNull(first.ChatConversation);
        Assert.NotEqual(first.ChatConversation, second.ChatConversation);
        Assert.Equal(first.ChatConversation, verified.ChatConversation);
        Assert.Null(unknown.ChatConversation);
        Assert.Null(SceneProbe.Of("Teams.exe", title, new FocusFacts { ChatIdentity = ChatIdentity.FromEvidence(firstId), TargetChanged = true }).ChatConversation);
        Assert.Null(SceneProbe.Of("Slack.exe", "Slack", new FocusFacts { ChatIdentity = ChatIdentity.FromEvidence(firstId) }).ChatConversation);
        Assert.Null(ChatIdentity.FromEvidence("https://app.slack.com.other.example/client/T00000001/C00000001"));
        var history = new TeamsHistory();
        var now = DateTimeOffset.Now;
        history.Add("早上的进展", first, now);
        Assert.True(Assert.Single(history.For(verified, now, 90, 3200)).SameChat);
        Assert.False(Assert.Single(history.For(second, now, 90, 3200)).SameChat);
        Assert.False(Assert.Single(history.For(unknown, now, 90, 3200)).SameChat);
        var messages = MessageBuilder.Build(PolishProfile.Default with { WindowTitles = true }, "收到", [], [], "", null, verified);
        Assert.DoesNotContain(messages, m => m.Content.Contains("abcdef01") || m.Content.Contains(first.ChatConversation!) || m.Content.Contains(link));
    }

    [Fact]
    public void WithoutAutomationFactsTheProgramAloneDecides()
    {
        Assert.Equal(SceneKind.Chat, SceneClassifier.Classify("ms-teams.exe", "", null).Kind);
        Assert.Equal(SceneKind.Ai, SceneClassifier.Classify("Cursor.exe", "", null).Kind);
        Assert.Equal(SceneKind.Unknown, SceneClassifier.Classify("", "", null).Kind);
        Assert.Equal("", SceneClassifier.Classify("explorer.exe", "Downloads", null).Label);
    }

    [Fact]
    public void ThePlatformTellsTerminalsByProgramAndByXtermInput()
    {
        Assert.Equal(SceneKind.Terminal, SceneProbe.Of("Wave.exe", "", null).Kind);
        Assert.Equal(SceneKind.Terminal, SceneProbe.Of("Code.exe", "", new FocusFacts { ControlType = "Edit", ElementClass = "xterm-helper-textarea" }).Kind);
        Assert.Equal(SceneKind.Ai, SceneProbe.Of("Code.exe", "", new FocusFacts { ControlType = "Edit", ElementClass = "chat-input" }).Kind);
    }

    [Theory]
    [InlineData("Chat | 陈悦 | Microsoft Teams", "Chat | 陈悦")]
    [InlineData("(3) Inbox - Gmail - Google Chrome", "Inbox - Gmail")]
    [InlineData("README.md - CapsWriter-Next - Cursor", "README.md - CapsWriter-Next")]
    [InlineData("Mail - Outlook - Microsoft\u200B Edge", "Mail - Outlook")]
    [InlineData("  plain  ", "plain")]
    public void TitlesLoseTheProgramSuffixAndUnreadCounts(string title, string cleaned) =>
        Assert.Equal(cleaned, SceneClassifier.CleanTitle(title));

    [Fact]
    public void LongTitlesAreCut() =>
        Assert.Equal(SceneClassifier.MaxTitleChars, SceneClassifier.CleanTitle(new string('长', 300)).Length);

    [Fact]
    public void ContextIsSharedWithinAConversationForChatAndWithinAProgramOtherwise()
    {
        var yue = SceneClassifier.Classify("ms-teams.exe", "Chat | 陈悦 | Microsoft Teams", null);
        var ji = SceneClassifier.Classify("ms-teams.exe", "Chat | 林吉 | Microsoft Teams", null);
        var cursorA = SceneClassifier.Classify("Cursor.exe", "a.cs - Cursor", null);
        var cursorB = SceneClassifier.Classify("cursor.exe", "b.cs - Cursor", null);
        Assert.NotEqual(yue.ContextKey, ji.ContextKey);
        Assert.Equal(cursorA.ContextKey, cursorB.ContextKey);
    }

    [Fact]
    public void TheLogLineNamesTheSceneAndTheWindow()
    {
        Assert.Equal("聊天（Teams） · 窗口：Chat | 陈悦", SceneClassifier.Classify("ms-teams.exe", "Chat | 陈悦 | Microsoft Teams", null).LogLine);
        Assert.Equal("notepad.exe · 窗口：笔记", SceneClassifier.Classify("notepad.exe", "笔记", null).LogLine);
        Assert.Equal("", DictationScene.None.LogLine);
    }
}
