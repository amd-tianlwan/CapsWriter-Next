namespace CapsWriter.Core.Llm;

/// <summary>
/// How a dictation is sent for polishing: prompt, sampling and context. Fixed in code, not in config.json, so what
/// the evaluation suite (tests/CapsWriter.LlmEval) measures is exactly what runs.
/// </summary>
public sealed record PolishProfile
{
    public const string PrefixHotwords = "热词列表：";
    public const string PrefixInput = "用户输入：";
    public const string PrefixScene = "场景：";
    public const string PrefixWindow = "窗口标题：";

    private static readonly Lazy<string> DefaultPrompt = new(() => EmbeddedResources.ReadText("polish_prompt.md").Replace("\r\n", "\n").Trim());

    /// <summary>The prompt of the shipped profile (Resources/polish_prompt.md).</summary>
    public static string Prompt => DefaultPrompt.Value;

    private static readonly Lazy<string> TeamsPrompt = new(() => EmbeddedResources.ReadText("teams_prompt.md").Trim());
    private static readonly Lazy<string> ProofreadingPrompt = new(() => EmbeddedResources.ReadText("agent_proofread.md").Trim());

    public bool Proofreads(DictationScene? scene) => Scenes && scene?.Kind is SceneKind.Ai or SceneKind.Terminal;

    public bool WritesChat(DictationScene? scene) => Scenes && TeamsStyle && scene?.Kind == SceneKind.Chat;

    public string PromptFor(DictationScene? scene) => Proofreads(scene) ? ProofreadPromptOverride ?? ProofreadingPrompt.Value :
        WritesChat(scene) ? TeamsPromptOverride ?? TeamsPrompt.Value : SystemPrompt;

    /// <summary>
    /// Proofreading for an Agent or a terminal also takes out what was said twice by mistake, corrects every place of
    /// one wrong word at once and accepts the sounds commonly mixed up. Off only for the comparator of the evaluation (1.5.7).
    /// </summary>
    public bool ProofreadRecall { get; init; } = true;
    public string? ProofreadPromptOverride { get; init; }

    /// <summary>A chat dictation of this many characters is a long message: it may take longer and gets the checks of one.</summary>
    public const int LongChatChars = 75;

    /// <summary>
    /// Chat messages are rewritten for their recipient: the request names who the chat is with and carries the user's
    /// earlier messages of the same chat. Off only for the comparators of the evaluation (1.5.7 and 1.5.5).
    /// </summary>
    public bool TeamsRewrite { get; init; } = true;

    /// <summary>1.5.7: long messages come back as lead, items and background and are reviewed once.</summary>
    public bool StructuredTeams { get; init; } = true;
    public bool Structures(DictationScene? scene, string input) =>
        WritesChat(scene) && !TeamsRewrite && StructuredTeams && input.Length >= LongChatChars;

    public bool LongChat(DictationScene? scene, string input) => WritesChat(scene) && TeamsRewrite && input.Length >= LongChatChars;

    /// <summary>
    /// Long messages are written ledger first: the model lists what the dictation says, then writes the message, the
    /// program checks the message against the list, and the model reviews it once.
    /// </summary>
    public bool TeamsLedger { get; init; }
    public bool Ledgers(DictationScene? scene, string input) => TeamsLedger && LongChat(scene, input);

    /// <summary>Long messages let the model think before it answers (slower; the first piece of text comes late).</summary>
    public bool TeamsThinking { get; init; }
    public bool Thinks(DictationScene? scene, string input) => TeamsThinking && LongChat(scene, input);
    public int ThinkingMaxTokens { get; init; } = 8192;

    /// <summary>The checks of a chat message apply (numbers, dates of other chats, a bare acknowledgement).</summary>
    public bool ChecksChat => TeamsRewrite || StructuredTeams;

    /// <summary>The user's earlier messages of the same chat that go into the request, and how far back.</summary>
    public int TeamsSameChatItems { get; init; } = 10;
    public int TeamsSameChatDays { get; init; } = 7;
    /// <summary>Messages of other chats, for the user's way of writing only.</summary>
    public int TeamsOtherItems { get; init; } = 5;

    public string? TeamsPromptOverride { get; init; }
    // Preserve the historical reference header and scene label in the frozen Teams comparison.
    public bool LegacyTeamsContext { get; init; }

    // Disabled only when measuring the previous Teams behavior.
    public bool TeamsStyle { get; init; } = true;
    public const int TeamsHistoryItems = 20;

    /// <summary>A dictation with this much content (<see cref="PolishGuard.ContentUnits"/>) is long enough to be reorganized.</summary>
    public const int ReorganizeUnits = 60;
    public static readonly string ReorganizeInstruction = """
        整理方式：这段口述较长，按规则 5 重构，不要顺着原话逐句改写。
        - 第一行用一句话点明这段话要说的事：主题，或者用户最终要对方做什么、想问什么、结论是什么。用原话里的说法，只点题：不把后面的内容先说一遍，也不从并列的几项里挑一项放到第一行；原话开头对对方的答复或表态留在最前面（只留答复或表态本身，跟在后面的具体原因归到各自那一项），原话没有的不要加。
        - 管全局的背景、现状和原因用一两句话接着交代，不编号；只针对某一项的不满、顾虑和原因写进那一项，不放在前面。
        - 并列的几项要求、几个问题、几处要改的地方或先后的步骤，有两项以上就用编号列表逐条写：同一件事合到一条（对一件事不满意或担心的地方，和针对它提的要求、问题是同一件事：先说“文档太旧”，后面又说“文档要更新到最新版”，写成一条），步骤保持先后，前面已经写过的内容不在列表里再写一遍。只有一项时不用列表，不要为了凑列表把一句话拆开。
        - 原话里的每一条信息和每一个问题都要在；只改组织方式，不加原话没有的话，术语和名字拿不准的保持原样。
        """.ReplaceLineEndings("\n");

    /// <summary>
    /// Long dictations outside chats, Agents, search boxes and code editors are reorganized (core first, one matter
    /// in one item): the request says so next to the input, where the model heeds it more than a rule among many.
    /// Off only for the comparators of the evaluation (1.5.7 and before).
    /// </summary>
    public bool Reorganize { get; init; } = true;
    public bool Reorganizes(DictationScene? scene, string input) =>
        Reorganize && !Proofreads(scene) && !WritesChat(scene) &&
        (!Scenes || scene is null or { Kind: SceneKind.Unknown or SceneKind.Email }) &&
        PolishGuard.ContentUnits(input) >= ReorganizeUnits;

    public static PolishProfile Default { get; } = new();

    public string SystemPrompt { get; init; } = Prompt;
    /// <summary>0: in the evaluation, 0.3 sometimes left a short list of steps as one sentence; nothing else differed.</summary>
    public double Temperature { get; init; } = 0;
    public double TopP { get; init; } = 0.9;
    /// <summary>0 lets the provider decide.</summary>
    public int MaxTokens { get; init; } = 2048;
    /// <summary>At most this many recent polished results go into the request as reference.</summary>
    public int RecentItems { get; init; } = 10;
    /// <summary>Token budget of those recent results (old max_context_length 4000 × 0.8).</summary>
    public int RecentTokens { get; init; } = 3200;

    /// <summary>The request names the scene. All chat clients share the same label.</summary>
    public bool Scenes { get; init; } = true;

    /// <summary>
    /// The request also carries the window title (a chat partner, an email subject). Off until the scene evaluation
    /// shows it helps: titles leave the computer with it.
    /// </summary>
    public bool WindowTitles { get; init; }

    /// <summary>
    /// Recent results only come from the same window (one chat or email, one program otherwise) and from the last
    /// <see cref="RecentMinutes"/>; off, the latest results of any program serve, as before.
    /// </summary>
    public bool RecentFromSameWindow { get; init; } = true;
    public double RecentMinutes { get; init; } = 30;
    /// <summary>At most this many results of the same window.</summary>
    public int RecentWindowItems { get; init; } = 6;
}
