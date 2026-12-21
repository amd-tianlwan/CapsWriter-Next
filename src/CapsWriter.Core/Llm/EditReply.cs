using System.Text.Json;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

public enum EditMode
{
    /// <summary>The reply was not the JSON object asked for.</summary>
    Unreadable,
    /// <summary>Some words are replaced; the rest of the selection stays as it is.</summary>
    Replace,
    /// <summary>The whole selection is rewritten (translated, polished, restructured).</summary>
    Rewrite,
    /// <summary>The instruction asked a question; the selection stays as it is.</summary>
    Answer,
    /// <summary>Nothing in the selection fits the instruction, or it is already done; the text says why.</summary>
    Keep,
}

/// <summary>One replacement the model asked for: every occurrence of <see cref="Find"/> in the selection.</summary>
public sealed record TextEdit(string Find, string Replace);

/// <summary>What the model returned for an edit instruction, read leniently (code fences, other key names, no mode).</summary>
public sealed partial record EditReply(EditMode Mode, string Task, IReadOnlyList<TextEdit> Edits, string Text)
{
    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    public static EditReply Unreadable { get; } = new(EditMode.Unreadable, "", [], "");

    public static EditReply Parse(string raw)
    {
        var json = raw.Trim();
        int open = json.IndexOf('{'), close = json.LastIndexOf('}');
        if (open < 0 || close <= open)
            return Unreadable;
        try
        {
            using var doc = JsonDocument.Parse(json[open..(close + 1)], Options);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Unreadable;
            var root = doc.RootElement;
            var edits = ReadEdits(root);
            var text = String(root, "text", "result", "output", "answer") ?? "";
            var mode = ReadMode(String(root, "mode", "action", "type")) switch
            {
                EditMode.Unreadable when edits.Count > 0 => EditMode.Replace,
                EditMode.Unreadable when text.Length > 0 => EditMode.Rewrite,
                var m => m,
            };
            return new EditReply(mode, String(root, "task") ?? "", edits, text);
        }
        catch (JsonException)
        {
            return Unreadable;
        }
    }

    private static EditMode ReadMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "replace" or "edit" or "edits" or "替换" => EditMode.Replace,
        "rewrite" or "重写" or "改写" => EditMode.Rewrite,
        "answer" or "回答" => EditMode.Answer,
        "keep" or "none" or "unchanged" or "不用改" or "不修改" => EditMode.Keep,
        _ => EditMode.Unreadable,
    };

    private static string? String(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        return null;
    }

    private static List<TextEdit> ReadEdits(JsonElement root)
    {
        var list = new List<TextEdit>();
        JsonElement array = default;
        foreach (var name in new[] { "edits", "replacements", "changes" })
        {
            if (root.TryGetProperty(name, out array))
                break;
        }
        if (array.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && String(item, "find", "from", "old") is { } find)
                list.Add(new TextEdit(find, String(item, "replace", "to", "new") ?? ""));
            else if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 2
                     && item[0].ValueKind == JsonValueKind.String && item[1].ValueKind == JsonValueKind.String)
                list.Add(new TextEdit(item[0].GetString()!, item[1].GetString()!));
        }
        return list;
    }

    private static readonly string[] Labels = ["修改后的文字", "修改后", "修改结果", "改写后", "润色后", "翻译结果", "翻译", "译文", "结果", "回答", "输出"];

    // A remark only counts with what it points at ("好的，以下是……", "Sure, here is the translation"): a translation of
    // "收到，明天见" rightly starts with "OK,".
    [GeneratedRegex(@"^(?:(?:好的|当然|没问题|可以)[，,。.!！]?\s*(?:以下|下面|这是|我(?:帮你|来|已经|把))|(?:以下|下面)(?:是|为)(?:修改|翻译|润色|改写|整理|精简|优化|调整)|这是(?:修改|翻译|润色|改写|整理|精简|优化|调整)|(?:修改|翻译|润色|改写|整理|精简)(?:后|好)?的?(?:文本|内容|结果|版本|文字)?(?:如下|是)[：:]|(?:sure|certainly|of course|okay|ok)\b[,.!]?\s*(?:here\b|below\b|i'll\b|i've\b|i\s+have\b)|here(?:'s| is| are)\s+(?:the|your|a)\s+(?:translat|polish|revis|rewrit|correct|edit|updat|improv|shorten|formal))", RegexOptions.IgnoreCase)]
    private static partial Regex MetaStart();

    /// <summary>Whether a rewritten text opens with a remark about itself ("好的，以下是翻译：") that the selection does not have.</summary>
    public static bool IsMeta(string selection, string text) =>
        MetaStart().IsMatch(text.TrimStart()) && !MetaStart().IsMatch(selection.TrimStart());

    /// <summary>
    /// Deterministic clean-up of a rewritten text: a leading label or remark line ("译文：", "好的，以下是修改后的内容："),
    /// wrapping quotes and a wrapping code fence the selection does not have.
    /// </summary>
    public static string Clean(string selection, string text)
    {
        text = text.Replace("\r\n", "\n").Trim();
        int newline = text.IndexOf('\n');
        if (newline > 0 && IsMeta(selection, text) && text[..newline].TrimEnd() is var line && (line.EndsWith('：') || line.EndsWith(':')))
            text = text[(newline + 1)..].Trim();
        foreach (var label in Labels)
        {
            foreach (var colon in new[] { '：', ':' })
            {
                if (text.StartsWith(label + colon, StringComparison.Ordinal) && !selection.TrimStart().StartsWith(label, StringComparison.Ordinal))
                    text = text[(label.Length + 1)..].TrimStart();
            }
        }
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal) && text.Length > 6 && !selection.Contains("```"))
        {
            int first = text.IndexOf('\n');
            int last = text.LastIndexOf("```", StringComparison.Ordinal);
            if (first > 0 && last > first)
                text = text[(first + 1)..last].Trim();
        }
        return OutputSanitizer.StripQuotes(selection, text);
    }
}
