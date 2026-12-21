using System.Text.RegularExpressions;
using CapsWriter.Core.Config;
using CapsWriter.Core.Text.Hotwords;

namespace CapsWriter.Core.Llm;

internal static partial class AgentTermCorrections
{
    internal sealed record Correction(int Start, string Heard, string Spelling);

    // A short mixed transcription alone is ambiguous. Require the subject of a technical relation and
    // an independently identified glossary term as its object, both in this clause.
    [GeneratedRegex(@"(?:这个|那个|让|要求)[ \t]*(?<term>[A-Za-z][ \t]?[\u4e00-\u9fff])[ \t]*(?:要能|需要|必须|能够|应该|要|能)?支持[ \t]*", RegexOptions.CultureInvariant)]
    private static partial Regex Relation();

    [GeneratedRegex(@"^(?<initial>[A-Za-z])[ \t]?(?<syllable>[\u4e00-\u9fff])$")]
    private static partial Regex MixedAlias();

    public static List<Correction> Find(string input, List<GlossaryEntry> glossary)
    {
        var result = new List<Correction>();
        foreach (Match relation in Relation().Matches(input))
        {
            var term = relation.Groups["term"];
            var mixed = MixedAlias().Match(term.Value);
            bool SoundsLike(string alias)
            {
                var candidate = MixedAlias().Match(alias);
                if (!candidate.Success) return false;
                char a = char.ToUpperInvariant(candidate.Value[0]), b = char.ToUpperInvariant(term.Value[0]);
                // B, D, G, etc. share the long "ee" sound when dictated as a letter.
                if (a != b && !("BCDGPTVZ".Contains(a) && "BCDGPTVZ".Contains(b))) return false;
                static IEnumerable<string> Sounds(Match m) => Phonemes.Of(m.Groups["syllable"].Value)
                    .Where(p => !p.IsTone).Select(p => p.Value);
                return Sounds(candidate).SequenceEqual(Sounds(mixed));
            }
            var candidates = glossary.Where(e => e.Aliases.Any(SoundsLike))
                .Select(e => e.Names[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (candidates.Length != 1) continue;
            string subject = candidates[0];
            int at = relation.Index + relation.Length;
            var objects = glossary.Where(e => e.Names[0] != subject)
                .SelectMany(e => e.Names.Concat(e.Aliases).Where(n => n.Length >= 3 && n.Any(char.IsAsciiLetter) &&
                    input.AsSpan(at).StartsWith(n, StringComparison.OrdinalIgnoreCase) &&
                    (at + n.Length == input.Length || !char.IsAsciiLetterOrDigit(input[at + n.Length])))
                    .Select(n => (Name: e.Names[0], Heard: n)))
                .OrderByDescending(x => x.Heard.Length).ToArray();
            if (objects.Length == 0) continue;
            var best = objects.Where(o => o.Heard.Length == objects[0].Heard.Length).Distinct().ToArray();
            if (best.Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) continue;
            result.Add(new(term.Index, term.Value, subject));
            var heard = input.Substring(at, best[0].Heard.Length);
            if (heard != best[0].Name) result.Add(new(at, heard, best[0].Name));
        }
        return result;
    }
}
