using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Text;

/// <summary>Removes the final punctuation mark of short results (old TextOutput.strip_punc).</summary>
public static partial class TrailingPunctuation
{
    [GeneratedRegex(@"[\u4e00-\u9fff\u3400-\u4dbf\uf900-\ufaff]|[a-zA-Z]+|\d+")]
    private static partial Regex SemanticUnit();

    /// <summary>Each CJK character, English word and number counts as one unit.</summary>
    public static int CountSemanticUnits(string text) => SemanticUnit().Count(text);

    /// <param name="marks">Characters to remove, e.g. "，。,."; empty disables stripping.</param>
    /// <param name="threshold">Texts with more units than this keep their punctuation; 0 always strips.</param>
    /// <param name="force">Strip regardless of the threshold (for the configured apps).</param>
    public static string Strip(string text, string marks, int threshold, bool force)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(marks))
            return text;
        if (!force && threshold > 0 && CountSemanticUnits(text) > threshold)
            return text;

        var cls = new StringBuilder();
        foreach (var rune in marks.EnumerateRunes())
            cls.Append(Regex.Escape(rune.ToString()).Replace("]", @"\]").Replace("-", @"\-"));
        return Regex.Replace(text, $"(?<=.)[{cls}]$", "");
    }
}
