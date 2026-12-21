using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

/// <summary>
/// What a reorganized dictation (<see cref="PolishProfile.Reorganizes"/>) still has to be: every check of a polished
/// text, and what moving the content around tends to lose or add. A result that fails is not typed; the dictation
/// is tidied up in the order it was said instead.
/// </summary>
public static partial class Reorganizing
{
    [GeneratedRegex("[A-Za-z][A-Za-z0-9]+")]
    private static partial Regex LatinTerm();

    // Fillers, and version tags ("v2"), which are corrected with the name they belong to.
    [GeneratedRegex(@"^(?:um+|uh+|er+|ah+|oh+|eh+|hmm+|mm+|[a-z]\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Filler();

    [GeneratedRegex("(?:懂|明白|理解)我(?:说的|的)?意思(?:了)?[吗吧没么]")]
    private static partial Regex AsksWhetherUnderstood();

    [GeneratedRegex(@"^(?:可以|好的|好|行|没问题|收到|OK|okay)[，,。.！!]", RegexOptions.IgnoreCase)]
    private static partial Regex OpensWithReply();

    [GeneratedRegex(@"^(?:[，,。\s]|呃|嗯|啊|额|哦|那个|就是)*")]
    private static partial Regex LeadingNoise();

    // The model is not asked to check its reorganized text against the dictation in a second request: tried on 120
    // real dictations, it changed 10 results, mostly by writing fillers and taken-back words in again ("假设这个
    // tree 有 10 行，假设这个 tree 有 100 行"), and what the judge found missing stayed the same.
    public static GuardVerdict Check(string input, string text)
    {
        var verdict = PolishGuard.Check(input, text);
        if (verdict != GuardVerdict.Ok)
            return verdict;
        return Explain(input, text).Length > 0 ? GuardVerdict.Reorganization : GuardVerdict.Ok;
    }

    [GeneratedRegex(@"(?<=[A-Za-z][\s-]?)\d+(?:\.\d+)*")]
    private static partial Regex VersionInAName();

    /// <summary>
    /// A number of the dictation that the result lacks. The number in a name ("v 2.6 Flash", heard for another model)
    /// belongs to the term and is corrected with it, and digits read out one by one are heard as one number
    /// ("2486" is "2、4、8、6").
    /// </summary>
    internal static string? MissingNumber(string input, string text)
    {
        string source = VersionInAName().Replace(input, "");
        while (TeamsMessage.MissingNumber(source, text) is { } number)
        {
            bool spelled = number.Length >= 3 && number.All(char.IsAsciiDigit) &&
                Regex.IsMatch(text, string.Join(@"\s?[、，,]\s?", number.Select(d => d.ToString())));
            if (!spelled)
                return number;
            source = source.Replace(number, "", StringComparison.Ordinal);
        }
        return null;
    }

    /// <summary>What the result lacks or adds, for the log; empty when nothing.</summary>
    public static string Explain(string input, string text) =>
        MissingNumber(input, text) is { } number ? $"少了数字 {number}" :
        TeamsMessage.DropsNegation(input, text) ? "少了否定" :
        !TeamsMessage.KeepsOpenEnd(input, text) ? "把没说完的半句说完了" :
        TeamsMessage.AddsQuestion(input, text) ? "加了问句" :
        DropsTerms(input, text) ? "少了英文术语" :
        DropsTheClosingQuestion(input, text) ? "少了“懂我的意思吗”" :
        AddsAReply(input, text) ? "开头加了答复" :
        RepeatsTheOpening(text) ? "列表里重复了前面写过的话" : "";

    [GeneratedRegex(@"^\s*\d+[.、]\s*")]
    private static partial Regex ItemNumber();

    /// <summary>
    /// A list item that says again what the lines before the list say: the opening took one of the items, and the
    /// list was filled up with it.
    /// </summary>
    internal static bool RepeatsTheOpening(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        int first = Array.FindIndex(lines, l => ItemNumber().IsMatch(l));
        if (first <= 0)
            return false;
        string opening = Squashed(string.Join("\n", lines[..first]));
        foreach (var line in lines[first..].Where(l => ItemNumber().IsMatch(l)))
        {
            string item = Squashed(ItemNumber().Replace(line, ""));
            if (item.Length < 8)
                continue;
            int said = Enumerable.Range(0, item.Length - 1).Count(i => opening.Contains(item.Substring(i, 2), StringComparison.Ordinal));
            // Lower, and short items made of the opening's words ("角色不需要暴露给用户") are taken for repeats.
            if (said >= 0.8 * (item.Length - 1))
                return true;
        }
        return false;
    }

    private static string Squashed(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static HashSet<string> Terms(string text) =>
        LatinTerm().Matches(text).Select(m => m.Value.ToLowerInvariant()).Where(t => !Filler().IsMatch(t)).ToHashSet();

    /// <summary>
    /// English terms of a Chinese dictation that the result lacks. A misheard term comes back corrected, as a term
    /// the dictation does not have, and two ways it was heard become one ("Flooded SL" and "flaxl" are FlyDSL); two
    /// more terms gone than new ones came means some were dropped with their sentence.
    /// </summary>
    internal static bool DropsTerms(string input, string text)
    {
        if (LanguageProfile.Of(input).Language is not (InputLanguage.Chinese or InputLanguage.MixedChinese))
            return false;
        string squashedInput = Squashed(input), squashedText = Squashed(text);
        int missing = Terms(input).Count(t => !squashedText.Contains(t, StringComparison.Ordinal));
        int corrected = Terms(text).Count(t => !squashedInput.Contains(t, StringComparison.Ordinal));
        return missing >= corrected + 2;
    }

    /// <summary>
    /// "你懂我的意思吗？" at the end asks for an answer; it goes easily when the rest becomes a list. In the middle
    /// of the dictation it is a filler.
    /// </summary>
    internal static bool DropsTheClosingQuestion(string input, string text)
    {
        string spoken = input.TrimEnd(' ', '。', '？', '?', '！', '!', '，', ',', '\n');
        var asked = AsksWhetherUnderstood().Matches(spoken).LastOrDefault();
        return asked is not null && asked.Index + asked.Length >= spoken.Length - 4 && !text.Contains("意思", StringComparison.Ordinal);
    }

    /// <summary>The result opens with an answer ("可以，") that the dictation does not open with.</summary>
    internal static bool AddsAReply(string input, string text)
    {
        var reply = OpensWithReply().Match(text.TrimStart());
        if (!reply.Success)
            return false;
        string word = reply.Value[..^1], spoken = LeadingNoise().Replace(input, "");
        return !spoken[..Math.Min(spoken.Length, 12)].Contains(word, StringComparison.OrdinalIgnoreCase);
    }
}
