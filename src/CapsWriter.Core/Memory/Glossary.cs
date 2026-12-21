using System.Text.RegularExpressions;
using CapsWriter.Core.Config;

namespace CapsWriter.Core.Memory;

/// <summary>
/// The personal glossary: appended to the polishing prompt, and its starred terms can serve as the recognition
/// hint (old personal_memory.py). Line format: "name / name &lt;- alias, alias | note", "* " marks hint terms.
/// </summary>
public static partial class Glossary
{
    public const int AsrTermLimit = 80;

    [GeneratedRegex("[,，、。;；:：!！?？]+")]
    private static partial Regex EchoSeparators();

    public static string FormatEntry(GlossaryEntry e, bool star)
    {
        var line = (star ? "* " : "") + string.Join(" / ", e.Names);
        if (e.Aliases.Count > 0)
            line += " <- " + string.Join(", ", e.Aliases);
        if (e.Note.Length > 0)
            line += " | " + e.Note;
        return line;
    }

    /// <summary>parse_entry: null for comments, headings and empty lines.</summary>
    public static GlossaryEntry? ParseLine(string line, string group = "")
    {
        var s = line.Trim();
        if (s.Length == 0 || s.StartsWith('#'))
            return null;
        bool star = s.StartsWith('*');
        s = s.TrimStart('*').Trim();
        int bar = s.IndexOf('|');
        var head = bar >= 0 ? s[..bar] : s;
        var note = bar >= 0 ? s[(bar + 1)..].Trim() : "";
        int arrow = head.IndexOf("<-", StringComparison.Ordinal);
        var namesPart = arrow >= 0 ? head[..arrow] : head;
        var aliasPart = arrow >= 0 ? head[(arrow + 2)..] : "";
        var names = namesPart.Split(" / ").Select(n => n.Trim()).Where(n => n.Length > 0).ToList();
        var aliases = aliasPart.Split(',').Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
        if (names.Count == 0)
            return null;
        return new GlossaryEntry { Group = group, Names = names, Aliases = aliases, Note = note, AsrHint = star };
    }

    /// <summary>Reads a glossary in the old Markdown format ("## " lines are groups).</summary>
    public static List<GlossaryEntry> ParseMarkdown(string text)
    {
        var entries = new List<GlossaryEntry>();
        var group = "";
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                group = line[3..].Trim();
                continue;
            }
            if (ParseLine(line, group) is { } entry)
                entries.Add(entry);
        }
        return entries;
    }

    private static List<string> PromptLines(IEnumerable<GlossaryEntry> entries)
    {
        var lines = new List<string>();
        string? group = null;
        foreach (var e in entries)
        {
            if (e.Group.Length > 0 && e.Group != group)
            {
                lines.Add("");
                lines.Add("## " + e.Group);
            }
            group = e.Group;
            lines.Add(FormatEntry(e, star: false));
        }
        return lines;
    }

    /// <summary>
    /// The glossary as the polishing request carries it: <see cref="Prompt"/> without learned misrecognitions that are
    /// only the Chinese way of saying the term (learned before the learner checked for them, e.g. "小批量" for
    /// "小 batch"), so polishing does not replace words the user really says.
    /// </summary>
    public static string PolishPrompt(GlossarySettings g, string? text = null, string? selection = null)
        => GlossaryBudgetPolicy.RequestPrompt(g, text, selection, polish: true);

    public static string AgentPrompt(GlossarySettings glossary, string text) =>
        GlossaryBudgetPolicy.RequestPrompt(glossary, text, polish: true, agent: true);

    /// <summary>Text appended to the system prompt of roles with the glossary enabled (old personal_memory.py).</summary>
    public static string Prompt(GlossarySettings g)
    {
        var parts = new List<string>();
        var main = PromptLines(g.Entries.Where(e => e.Enabled));
        if (main.Count > 0)
            parts.Add("# 个人术语表\n\n格式：正确写法 <- 常见误识别 | 说明\n" + string.Join("\n", main));
        var learned = PromptLines(g.Learned.Where(e => e.Enabled)).Where(l => l.Length > 0).ToList();
        if (learned.Count > 0)
            parts.Add("# 自动学习的新词\n\n" + string.Join("\n", learned));
        return string.Join("\n\n", parts);
    }

    /// <summary>Correct spellings of the terms marked as recognition hints, at most <see cref="AsrTermLimit"/>.</summary>
    public static List<string> AsrTerms(GlossarySettings g)
    {
        var terms = new List<string>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        int chars = 0;
        foreach (var e in g.Entries.Concat(g.Learned).Where(e => e.Enabled && e.AsrHint))
        {
            foreach (var name in e.Names)
            {
                if (terms.Count == AsrTermLimit) return terms;
                if (name.Length == 0 || name.Length > GlossaryBudgetPolicy.TermChars || !known.Add(name)) continue;
                int cost = name.Length + (terms.Count == 0 ? 0 : 2);
                if (chars + cost > GlossaryBudgetPolicy.AsrChars) continue;
                terms.Add(name);
                chars += cost;
            }
        }
        return terms;
    }

    /// <summary>The recognition hint for the next recording: the starred glossary terms or the configured context.</summary>
    public static string AsrContext(AppConfig config) =>
        config.Recognition.GlossaryAsContext ? string.Join(", ", AsrTerms(config.Glossary)) : GlossaryBudgetPolicy.Clip(config.Recognition.Context, GlossaryBudgetPolicy.AsrChars);

    /// <summary>
    /// Whether the recognized text only repeats some hint terms in order (Qwen3-ASR sometimes does this when nothing
    /// was said); such results are dropped.
    /// </summary>
    public static bool IsContextEcho(string text, string context)
    {
        var terms = (context ?? "").Split(',').Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).ToList();
        var parts = EchoSeparators().Split(text ?? "")
            .Select(p => p.Trim().TrimEnd('.').ToLowerInvariant())
            .Where(p => p.Length > 0)
            .ToList();
        if (parts.Count < 2 || terms.Count == 0)
            return false;
        var position = new Dictionary<string, int>();
        for (int i = 0; i < terms.Count; i++)
            position[terms[i]] = i;
        if (parts.Any(p => !position.ContainsKey(p)))
            return false;
        var indices = parts.Select(p => position[p]).ToList();
        for (int i = 1; i < indices.Count; i++)
        {
            if (indices[i - 1] >= indices[i])
                return false;
        }
        return true;
    }
}
