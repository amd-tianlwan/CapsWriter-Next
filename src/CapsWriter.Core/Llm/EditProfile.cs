namespace CapsWriter.Core.Llm;

/// <summary>
/// How an edit instruction for the selected text is sent: prompt, sampling and limits. Fixed in code like
/// <see cref="PolishProfile"/>, so what the edit evaluation (tests/CapsWriter.LlmEval) measures is exactly what runs.
/// </summary>
public sealed record EditProfile
{

    private static readonly Lazy<string> DefaultPrompt = new(() => EmbeddedResources.ReadText("edit_prompt.md").Replace("\r\n", "\n").Trim());

    /// <summary>The prompt of the shipped profile (Resources/edit_prompt.md).</summary>
    public static string Prompt => DefaultPrompt.Value;

    public static EditProfile Default { get; } = new();

    public string SystemPrompt { get; init; } = Prompt;
    public double Temperature { get; init; } = 0;
    /// <summary>Longer selections are refused: the result would take minutes to write and the user should split them.</summary>
    public int MaxSelectionChars { get; init; } = 10000;

    /// <summary>Room for a rewrite of the whole selection (translations grow), within what all providers accept.</summary>
    public static int MaxTokensFor(string selection) => Math.Clamp(TokenEstimator.Estimate(selection) * 2 + 800, 1500, 8192);
}

/// <summary>An edit just made to the same text: what was said, how it was understood, what changed ("月姐 → 陈姐", "改写了全文").</summary>
public sealed record PreviousEdit(string Instruction, string Task, string Change);

/// <summary>What surrounds an edit instruction: where the text is, what was said there lately, and what was just done to it.</summary>
public sealed record EditContext(DictationScene? Scene, IReadOnlyList<string> Recent, IReadOnlyList<PreviousEdit> Previous)
{
    public static EditContext None { get; } = new(null, [], []);
}

/// <summary>The chat messages of one edit request: the system prompt with the glossary, then the selection, the instruction and its context.</summary>
public static class EditMessages
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static List<ChatMessage> Build(EditProfile profile, string selection, string instruction, string glossaryPrompt, string? feedback = null,
        EditContext? context = null)
    {
        var system = string.IsNullOrWhiteSpace(glossaryPrompt) ? profile.SystemPrompt : profile.SystemPrompt.TrimEnd() + "\n\n" + glossaryPrompt;
        var c = context ?? EditContext.None;
        var user = System.Text.Json.JsonSerializer.Serialize(new
        {
            selection,
            instruction,
            scene = c.Scene is { Kind: not SceneKind.Unknown } scene ? scene.Label : null,
            recent = c.Recent.Count > 0 ? c.Recent : null,
            previous = c.Previous.Count > 0 ? c.Previous.Select(p => new { instruction = p.Instruction, task = p.Task, change = p.Change }).ToList() : null,
            feedback,
        }, Json);
        return [new ChatMessage("system", system), new ChatMessage("user", user)];
    }
}
