using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

/// <summary>A replacement that was made, and how often.</summary>
public sealed record AppliedEdit(string Find, string Replace, int Count);

public sealed record EditApplication(string Text, IReadOnlyList<AppliedEdit> Applied, IReadOnlyList<string> Missing);

/// <summary>
/// Applies the replacements of an edit reply to the selection, so nothing but the replaced words can change. A find
/// matches as written, then ignoring spacing and full- or half-width punctuation, then ignoring case; a Latin word never
/// matches inside a longer one ("VLM" not in "VLMs", "3" not in "13"). Where a replacement puts Latin next to Chinese,
/// or the other way round, the spacing follows the selection's own style; the rest of the text is left as it is.
/// </summary>
public static partial class TextEdits
{
    [GeneratedRegex(@"^([ \t]*)(\d{1,3})([.、)）])(?!\d)", RegexOptions.Multiline)]
    private static partial Regex Numbered();

    /// <summary>
    /// A numbered list that was numbered 1, 2, 3 before and has a gap or a repeat after items were deleted or added
    /// ("1. 3." after deleting the second) is numbered again from its first number. A list with as many items as before
    /// (a number changed on purpose) or in another order stays as it is.
    /// </summary>
    public static string Renumber(string original, string edited)
    {
        static List<int> Numbers(string text) => Numbered().Matches(text).Select(m => int.Parse(m.Groups[2].Value)).ToList();
        static bool Consecutive(List<int> n) => n.Zip(n.Skip(1)).All(p => p.Second == p.First + 1);
        var before = Numbers(original);
        var after = Numbers(edited);
        if (before.Count < 2 || !Consecutive(before) || after.Count == 0 || after.Count == before.Count || Consecutive(after)
            || !after.Zip(after.Skip(1)).All(p => p.Second >= p.First))
            return edited;
        int next = before[0];
        return Numbered().Replace(edited, m => m.Groups[1].Value + next++ + m.Groups[3].Value);
    }

    private sealed record Span(int Start, int Length, string Replace, int Edit);

    private static readonly (char, char)[] Punctuation =
        [('，', ','), ('。', '.'), ('：', ':'), ('；', ';'), ('？', '?'), ('！', '!'), ('（', '('), ('）', ')')];

    public static EditApplication Apply(string text, IReadOnlyList<TextEdit> edits)
    {
        bool spaced = SpacesAroundLatin(text);
        var spans = new List<Span>();
        var missing = new List<string>();
        for (int i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];
            if (edit.Find.Length == 0)
                continue;
            var found = Occurrences(text, edit.Find);
            if (found.Count == 0)
                missing.Add(edit.Find);
            spans.AddRange(found.Select(f => new Span(f.Start, f.Length, edit.Replace, i)));
        }
        spans.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));

        var counts = new int[edits.Count];
        var sb = new StringBuilder(text.Length + 16);
        int pos = 0;
        foreach (var s in spans)
        {
            if (s.Start < pos)
                continue;
            sb.Append(text, pos, s.Start - pos);
            pos = s.Start + s.Length;
            pos = Insert(sb, text, pos, s.Replace, spaced);
            counts[s.Edit]++;
        }
        sb.Append(text, pos, text.Length - pos);
        var applied = edits.Select((e, i) => new AppliedEdit(e.Find, e.Replace, counts[i])).Where(a => a.Count > 0).ToList();
        return new EditApplication(sb.ToString(), applied, missing);
    }

    /// <summary>Appends a replacement; returns the position in <paramref name="text"/> to continue from.</summary>
    private static int Insert(StringBuilder sb, string text, int pos, string replacement, bool spaced)
    {
        if (sb.Length > 0 && char.IsWhiteSpace(sb[^1]))
            replacement = replacement.TrimStart(' ');
        if (pos < text.Length && char.IsWhiteSpace(text[pos]))
            replacement = replacement.TrimEnd(' ');
        char after = pos < text.Length ? text[pos] : '\0';

        if (replacement.Length == 0)
        {
            // A deleted word leaves one space, and none between Chinese characters.
            if (sb.Length > 0 && sb[^1] == ' ' && after == ' ')
                pos++;
            if (sb.Length > 1 && sb[^1] == ' ' && Ideograph(sb[^2]) && pos < text.Length && Ideograph(text[pos]))
                sb.Length--;
            return pos;
        }
        if (spaced)
        {
            if (sb.Length > 0 && Ideograph(sb[^1]) && Latin(replacement[0]))
                sb.Append(' ');
            else if (sb.Length > 1 && sb[^1] == ' ' && Ideograph(sb[^2]) && Ideograph(replacement[0]))
                sb.Length--;
        }
        sb.Append(replacement);
        if (spaced)
        {
            if (Latin(replacement[^1]) && Ideograph(after))
                sb.Append(' ');
            else if (after == ' ' && Ideograph(replacement[^1]) && pos + 1 < text.Length && Ideograph(text[pos + 1]))
                pos++;
        }
        return pos;
    }

    private static bool Ideograph(char c) => LanguageProfile.IsCjk(c);

    private static bool Latin(char c) => char.IsAsciiLetterOrDigit(c);

    /// <summary>Whether the text puts a space between Chinese and Latin ("在 vLLM 上"); also when it has neither.</summary>
    public static bool SpacesAroundLatin(string text)
    {
        int spaced = 0, tight = 0;
        for (int i = 1; i < text.Length; i++)
        {
            if ((Ideograph(text[i - 1]) && Latin(text[i])) || (Latin(text[i - 1]) && Ideograph(text[i])))
                tight++;
            else if (text[i] == ' ' && i + 1 < text.Length
                     && ((Ideograph(text[i - 1]) && Latin(text[i + 1])) || (Latin(text[i - 1]) && Ideograph(text[i + 1]))))
                spaced++;
        }
        return spaced >= tight;
    }

    /// <summary>Where <paramref name="find"/> occurs: exactly, then ignoring spacing and punctuation width, then case.</summary>
    public static List<(int Start, int Length)> Occurrences(string text, string find)
    {
        var exact = new List<(int, int)>();
        for (int at = text.IndexOf(find, StringComparison.Ordinal); at >= 0; at = text.IndexOf(find, at + find.Length, StringComparison.Ordinal))
        {
            if (WholeWord(text, at, find.Length))
                exact.Add((at, find.Length));
        }
        if (exact.Count > 0)
            return exact;
        var loose = Matches(text, find, RegexOptions.None);
        return loose.Count > 0 || !find.Any(char.IsAsciiLetter) ? loose : Matches(text, find, RegexOptions.IgnoreCase);
    }

    private static List<(int Start, int Length)> Matches(string text, string find, RegexOptions options)
    {
        var pattern = new StringBuilder();
        for (int i = 0; i < find.Length; i++)
        {
            char c = find[i];
            if (char.IsWhiteSpace(c))
            {
                while (i + 1 < find.Length && char.IsWhiteSpace(find[i + 1]))
                    i++;
                pattern.Append(@"\s*");
                continue;
            }
            var pair = Punctuation.FirstOrDefault(p => p.Item1 == c || p.Item2 == c);
            pattern.Append(pair.Item1 != '\0' ? $"[{Regex.Escape(pair.Item1.ToString())}{Regex.Escape(pair.Item2.ToString())}]" : Regex.Escape(c.ToString()));
            if (i + 1 < find.Length && !char.IsWhiteSpace(find[i + 1]) && Ideograph(c) != Ideograph(find[i + 1]))
                pattern.Append(@"\s?");
        }
        return Regex.Matches(text, pattern.ToString(), options | RegexOptions.CultureInvariant)
            .Where(m => m.Length > 0 && WholeWord(text, m.Index, m.Length))
            .Select(m => (m.Index, m.Length))
            .ToList();
    }

    private static bool WholeWord(string text, int start, int length)
    {
        if (Latin(text[start]) && start > 0 && Latin(text[start - 1]))
            return false;
        int end = start + length;
        return !(Latin(text[end - 1]) && end < text.Length && Latin(text[end]));
    }
}
