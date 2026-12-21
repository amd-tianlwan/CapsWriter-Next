using System.Text.RegularExpressions;

namespace CapsWriter.Core.Text;

/// <summary>Spacing between Chinese and Latin text (old core/tools/format_tools.adjust_space).</summary>
public static partial class SpaceAdjuster
{
    [GeneratedRegex(@"
        ([\u4e00-\u9fa5])?
        (
            [a-z0-9+#]
            [a-z0-9\s'.,!+#/_:@%&?-]*
            [a-z0-9+#%]
            |
            [a-z0-9]
        )
        ([\u4e00-\u9fa5])?", RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex EnInZh();

    [GeneratedRegex("[a-zA-Z]")]
    private static partial Regex AsciiLetter();

    public static string Adjust(string text)
    {
        for (int i = 0; i < 3; i++)
        {
            var next = EnInZh().Replace(text, Replacer);
            if (next == text)
                break;
            text = next;
        }
        return text;
    }

    private static string Replacer(Match m)
    {
        var left = m.Groups[1].Value;
        var raw = m.Groups[2].Value;
        var right = m.Groups[3].Value;
        var center = MergeParts(PyText.SplitWhitespace(PyText.Strip(raw)));
        bool hasAlpha = AsciiLetter().IsMatch(center);
        if (left.Length > 0 && hasAlpha)
            left += " ";
        if (right.Length > 0 && hasAlpha)
            right = " " + right;
        return left + center + right;
    }

    /// <summary>"C O M F Y" becomes "COMFY", "F P16" becomes "FP16".</summary>
    private static string MergeParts(List<string> words)
    {
        if (words.Count <= 1)
            return words.Count == 1 ? words[0] : "";
        if (words.All(w => CodePoints.Length(w) == 1 || PyText.IsDigit(w)))
            return string.Concat(words);
        if (words.Count == 2 && CodePoints.Length(words[0]) == 1 && PyText.IsAlpha(words[0]) && PyText.IsAlpha(CodePoints.Slice(words[1], 0, 1)))
            return words[0] + words[1];
        return string.Join(' ', words);
    }
}
