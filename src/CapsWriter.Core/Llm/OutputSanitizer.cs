using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

/// <summary>
/// Deterministic clean-up of a polished text before it is checked and output: labels copied from the prompt
/// examples, wrapping quotes, Markdown emphasis and headings, blank lines, and Chinese punctuation in English
/// dictation. Text that is already clean comes back unchanged.
/// </summary>
public static partial class OutputSanitizer
{
    private static readonly string[] Labels = ["整理输出", "整理后的文本", "整理后", "整理结果", "用户输入"];

    private static readonly (char Open, char Close)[] Quotes = [('“', '”'), ('"', '"'), ('「', '」'), ('『', '』'), ('‘', '’')];

    [GeneratedRegex(@"^[ \t]{0,3}#{1,6}[ \t]+", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*")]
    private static partial Regex Bold();

    [GeneratedRegex(@"\n[ \t]*(?:\n[ \t]*)+")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex TrailingSpaces();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex DoubleSpaces();

    [GeneratedRegex(@" +([,.?!:;)])")]
    private static partial Regex SpaceBeforePunctuation();

    public static string Clean(string input, string output)
    {
        var text = (output ?? "").Replace("\r\n", "\n").Trim();
        if (text.Length == 0)
            return text;
        text = StripLabel(input, text);
        text = StripQuotes(input, text);
        if (!input.Contains("**"))
            text = Bold().Replace(text, "$1");
        if (!Heading().IsMatch(input))
            text = Heading().Replace(text, "");
        text = TrailingSpaces().Replace(text, "\n");
        text = BlankLines().Replace(text, "\n");
        if (LanguageProfile.Of(input).Language == InputLanguage.English)
            text = AsciiPunctuation(text);
        return text.Trim();
    }

    /// <summary>Lines of the request that a reply may echo in front of the result: "场景：聊天（Teams）".</summary>
    private static readonly string[] LabelLines = [PolishProfile.PrefixScene, PolishProfile.PrefixWindow];

    /// <summary>Removes a leading "整理输出：" style label (the prompt examples use them) unless the dictation itself says it.</summary>
    public static string StripLabel(string input, string text)
    {
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var line in LabelLines)
            {
                if (input.Contains(line, StringComparison.Ordinal) || !text.StartsWith(line, StringComparison.Ordinal))
                    continue;
                int newline = text.IndexOf('\n');
                text = newline < 0 ? "" : text[(newline + 1)..].TrimStart();
                changed = true;
            }
            foreach (var label in Labels)
            {
                if (input.Contains(label, StringComparison.Ordinal))
                    continue;
                foreach (var colon in new[] { '：', ':' })
                {
                    var prefix = label + colon;
                    if (text.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        text = text[prefix.Length..].TrimStart();
                        changed = true;
                    }
                }
            }
        }
        return text;
    }

    internal static string StripQuotes(string input, string text)
    {
        var trimmedInput = input.Trim();
        foreach (var (open, close) in Quotes)
        {
            if (text.Length < 3 || text[0] != open || text[^1] != close)
                continue;
            var inner = text[1..^1];
            // "a" 和 "b" must not become a" 和 "b.
            if (inner.Contains(close) || (open != close && inner.Contains(open)))
                continue;
            if (trimmedInput.Length > 0 && trimmedInput[0] == open)
                continue;
            return inner.Trim();
        }
        return text;
    }

    private static string AsciiPunctuation(string text)
    {
        if (!text.Any(c => c is '，' or '。' or '？' or '！' or '：' or '；' or '（' or '）' or '“' or '”' or '‘' or '’' or '、'))
            return text;
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            sb.Append(c switch
            {
                '，' or '、' => ", ",
                '。' => ". ",
                '？' => "? ",
                '！' => "! ",
                '：' => ": ",
                '；' => "; ",
                '（' => " (",
                '）' => ") ",
                '“' or '”' => "\"",
                '‘' or '’' => "'",
                _ => c.ToString(),
            });
        }
        var result = SpaceBeforePunctuation().Replace(sb.ToString(), "$1");
        result = DoubleSpaces().Replace(result, " ");
        result = TrailingSpaces().Replace(result, "\n");
        return string.Join("\n", result.Split('\n').Select(l => l.Trim()));
    }
}
