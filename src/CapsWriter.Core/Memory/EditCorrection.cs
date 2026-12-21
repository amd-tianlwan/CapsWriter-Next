using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Text;

namespace CapsWriter.Core.Memory;

/// <summary>Evidence attached only after an edit was successfully pasted over its original selection.</summary>
public sealed partial record EditCorrection(string Id, EditMode Mode, IReadOnlyList<AppliedEdit> Changes)
{
    [GeneratedRegex("识别错|听错|错别字|拼写|纠错|纠正|修正|写错|typo|misrecogn|misspell|\\bspell|\\bcorrect|\\bfix", RegexOptions.IgnoreCase)]
    private static partial Regex CorrectionWords();

    [GeneratedRegex("润色|改写|重写|正式|语气|polish|rewrite|formal", RegexOptions.IgnoreCase)]
    private static partial Regex RewriteWords();

    public static EditCorrection? From(string instruction, EditRunResult result)
    {
        if (!result.Changed || result.Failed || result.Stopped || result.FinalVerdict != EditVerdict.Ok ||
            result.Mode is not (EditMode.Replace or EditMode.Rewrite)) return null;
        var intent = EditIntent.Of(instruction);
        if (intent.Translate || intent.Shorten || intent.Expand || intent.Question && !intent.Command) return null;
        bool correction = CorrectionWords().IsMatch(instruction);
        if (result.Mode == EditMode.Rewrite && !correction || RewriteWords().IsMatch(instruction) && !correction) return null;
        return new(Guid.NewGuid().ToString("N"), result.Mode, result.Applied.Take(GlossaryBudgetPolicy.CandidateEntries).ToArray());
    }

    [JsonIgnore]
    public bool Valid => Guid.TryParseExact(Id, "N", out _) && Mode is EditMode.Replace or EditMode.Rewrite &&
        Changes is not null && Changes.Count <= GlossaryBudgetPolicy.CandidateEntries &&
        Changes.All(c => c is not null && c.Find is not null && c.Replace is not null && c.Count > 0);

    internal bool Supports(string alias, string term, string source, string output)
    {
        if (!Valid || !LexicalPair(alias, term) || Count(source, alias) <= Count(output, alias) || Count(output, term) <= Count(source, term)) return false;
        return Mode == EditMode.Rewrite ? LocallyPaired(source, output, alias, term) :
            Changes.Any(c => LocallyPaired(c.Find, c.Replace, alias, term));
    }

    [GeneratedRegex("[0-9０-９]+|[零〇一二三四五六七八九十百千万亿两]+", RegexOptions.CultureInvariant)]
    private static partial Regex Numbers();

    [GeneratedRegex("^(?:今天|明天|后天|昨天|前天|大后天|大前天|今晚|明晚|昨晚|今早|明早|上午|下午|中午|晚上|早上|早晨|傍晚|凌晨|本周|这周|下周|上周|本月|这月|下月|上月|今年|明年|去年|(?:周|星期|礼拜)[一二三四五六日天]|(?:上|下|本|这)(?:周|星期|礼拜)[一二三四五六日天]|today|tomorrow|yesterday|tonight|morning|afternoon|evening|monday|tuesday|wednesday|thursday|friday|saturday|sunday)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DateWords();

    [GeneratedRegex("[A-Za-z0-9]+(?:[._+/#-][A-Za-z0-9]+)*|[\\p{L}\\p{N}]|[^\\s]", RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    private static bool LexicalPair(string alias, string term)
    {
        static string Letters(string s) => string.Concat(s.Where(char.IsLetter)).ToLowerInvariant();
        static string Shape(string s) => Regex.Replace(Numbers().Replace(s, "#"), "[^\\p{L}#]", "").ToLowerInvariant();
        static bool HasWord(string s) => Numbers().Replace(s, "").Any(char.IsLetter);
        return !DateWords().IsMatch(alias.Trim()) && !DateWords().IsMatch(term.Trim()) &&
            HasWord(alias) && HasWord(term) && Shape(alias) != Shape(term) &&
            Letters(alias).Length > 0 && Letters(term).Length > 0;
    }

    private static bool LocallyPaired(string source, string output, string alias, string term)
    {
        var a = Tokens().Matches(source).Select(m => m.Value).ToArray();
        var b = Tokens().Matches(output).Select(m => m.Value).ToArray();
        var oldWord = Tokens().Matches(alias).Select(m => m.Value).ToArray();
        var newWord = Tokens().Matches(term).Select(m => m.Value).ToArray();
        if (a.Length > 2048 || b.Length > 2048 || oldWord.Length == 0 || newWord.Length == 0) return false;
        var ids = a.Concat(b).Distinct(StringComparer.Ordinal).Select((word, i) => (word, i)).ToDictionary(p => p.word, p => p.i, StringComparer.Ordinal);
        var changes = new SequenceMatcher(a.Select(t => ids[t]).ToArray(), b.Select(t => ids[t]).ToArray()).GetOpcodes();
        bool Boundary(int x, int y) => changes.Any(c => c.Tag == OpTag.Equal
            ? x >= c.I1 && x <= c.I2 && y == c.J1 + x - c.I1
            : x == c.I1 && y == c.J1 || x == c.I2 && y == c.J2);
        for (int x = 0; x + oldWord.Length <= a.Length; x++)
        {
            if (!a.AsSpan(x, oldWord.Length).SequenceEqual(oldWord)) continue;
            for (int y = 0; y + newWord.Length <= b.Length; y++)
            {
                if (!b.AsSpan(y, newWord.Length).SequenceEqual(newWord)) continue;
                if (Boundary(x, y) && Boundary(x + oldWord.Length, y + newWord.Length) &&
                    changes.Any(c => c.Tag != OpTag.Equal && c.I1 >= x && c.I2 <= x + oldWord.Length &&
                        c.J1 >= y && c.J2 <= y + newWord.Length)) return true;
            }
        }
        return false;
    }

    private static int Count(string text, string word) => word.Length == 0 ? 0 :
        Regex.Matches(text, "(?<![A-Za-z0-9])" + Regex.Escape(word) + "(?![A-Za-z0-9])", RegexOptions.CultureInvariant).Count;
}
