using CapsWriter.Core.Config;

namespace CapsWriter.Core.Text.Hotwords;

/// <summary>A hotword: the spelling to output, the spellings to listen for (target first) and words that veto it nearby.</summary>
public sealed record HotwordDefinition(string Target, IReadOnlyList<string> Variants, IReadOnlyCollection<string> Blacklist);

public readonly record struct HotwordMatch(string Original, string Hotword, double Score);

public sealed record CorrectionResult(string Text, IReadOnlyList<HotwordMatch> Matches, IReadOnlyList<HotwordMatch> Similars);

/// <summary>
/// Phoneme-based hotword replacement (port of hot_phoneme.PhonemeCorrector): FastRAG candidates, constrained fuzzy
/// search near each candidate, then conflict resolution and replacement. Immutable; rebuild to change hotwords.
/// </summary>
public sealed class PhonemeCorrector
{
    private sealed record Entry(string Target, List<List<Phoneme>> Variants, HashSet<string> Blacklist);

    private readonly record struct Match(int Start, int End, double Score, string Hotword);

    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, Entry> _byTarget = new(StringComparer.Ordinal);
    private readonly FastRag _rag;

    public double Threshold { get; }
    public double SimilarThreshold { get; }
    public int Count => _entries.Count;

    public PhonemeCorrector(IEnumerable<HotwordDefinition> hotwords, double threshold = 0.85, double similarThreshold = 0.6)
    {
        Threshold = threshold;
        SimilarThreshold = similarThreshold;
        foreach (var def in hotwords)
        {
            var variants = def.Variants.Select(Phonemes.Of).Where(p => p.Count > 0).ToList();
            if (variants.Count == 0)
                continue;
            var entry = new Entry(def.Target, variants, new HashSet<string>(def.Blacklist, StringComparer.Ordinal));
            if (_byTarget.TryGetValue(def.Target, out var old))
                _entries[_entries.IndexOf(old)] = entry;
            else
                _entries.Add(entry);
            _byTarget[def.Target] = entry;
        }

        _rag = new FastRag(Math.Min(threshold, similarThreshold) - 0.1);
        foreach (var entry in _entries)
        {
            foreach (var variant in entry.Variants)
                _rag.Add(entry.Target, variant);
        }
    }

    /// <summary>The old hot.txt format: "target | alias | ... ~~~ veto | words" per line, '#' comments.</summary>
    public static List<HotwordDefinition> ParseHotwordFile(string text)
    {
        var defs = new List<HotwordDefinition>();
        foreach (var raw in PyText.SplitLines(text))
        {
            var line = PyText.Strip(raw);
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var halves = line.Split("~~~", 2);
            var parts = halves[0].Split('|').Select(PyText.Strip).Where(p => p.Length > 0).ToList();
            if (parts.Count == 0)
                continue;
            var blacklist = halves.Length > 1
                ? halves[1].Split('|').Select(PyText.Strip).Where(p => p.Length > 0).ToList()
                : [];
            defs.Add(new HotwordDefinition(parts[0], parts, blacklist));
        }
        return defs;
    }

    public static List<HotwordDefinition> FromEntries(IEnumerable<HotwordEntry> entries)
    {
        var defs = new List<HotwordDefinition>();
        foreach (var e in entries)
        {
            if (!e.Enabled)
                continue;
            var parts = new[] { e.Word }.Concat(e.Aliases).Select(PyText.Strip).Where(p => p.Length > 0).ToList();
            if (parts.Count == 0)
                continue;
            defs.Add(new HotwordDefinition(parts[0], parts, e.Blacklist.Select(PyText.Strip).Where(p => p.Length > 0).ToList()));
        }
        return defs;
    }

    public CorrectionResult Correct(string text, int k = 10, int blacklistWindow = 5)
    {
        if (string.IsNullOrEmpty(text) || _entries.Count == 0)
            return new CorrectionResult(text, [], []);
        var cps = CodePoints.From(text);
        var input = Phonemes.Of(cps).ToArray();
        if (input.Length == 0)
            return new CorrectionResult(text, [], []);

        var fast = _rag.Search(input);
        var (matches, similars) = FindMatches(cps, fast, input);
        var (newText, final) = ResolveAndReplace(cps, matches, blacklistWindow);
        return new CorrectionResult(newText, final, similars.Take(k).ToList());
    }

    private (List<Match> Matches, List<HotwordMatch> Similars) FindMatches(
        int[] text, List<(string Hotword, double Score, int End)> fast, Phoneme[] input)
    {
        var matches = new List<Match>();
        var similars = new List<HotwordMatch>();

        var seen = new List<(string Hotword, List<int> Ends)>();
        var seenIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (hw, _, end) in fast)
        {
            if (!seenIndex.TryGetValue(hw, out var idx))
            {
                idx = seen.Count;
                seenIndex[hw] = idx;
                seen.Add((hw, []));
            }
            var ends = seen[idx].Ends;
            if (!ends.Any(p => Math.Abs(end - p) < 5))
                ends.Add(end);
        }

        double searchThreshold = Math.Min(Threshold, SimilarThreshold) - 0.1;
        foreach (var (hw, ends) in seen)
        {
            foreach (var end in ends)
            {
                foreach (var variant in _byTarget[hw].Variants)
                {
                    int windowSize = variant.Count + 10;
                    int windowStart = Math.Max(0, end - windowSize);
                    int windowEnd = Math.Min(input.Length, end + 5);
                    if (windowEnd <= windowStart)
                        continue;
                    var found = ConstrainedSearch.Search(variant, input.AsSpan(windowStart, windowEnd - windowStart), searchThreshold);
                    foreach (var (score, s, e) in found)
                    {
                        int charStart = input[windowStart + s].CharStart;
                        int charEnd = input[windowStart + e - 1].CharEnd;
                        if (score >= Threshold)
                            matches.Add(new Match(charStart, charEnd, score, hw));
                        if (score >= SimilarThreshold)
                            similars.Add(new HotwordMatch(Slice(text, charStart, charEnd), hw, score));
                    }
                }
            }
        }

        var finalSimilars = new List<HotwordMatch>();
        var seenHw = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in similars.OrderByDescending(s => s.Score).ThenByDescending(s => CodePoints.Length(s.Hotword)))
        {
            if (seenHw.Add(s.Hotword))
                finalSimilars.Add(s);
        }
        return (matches, finalSimilars);
    }

    private (string Text, List<HotwordMatch> Matches) ResolveAndReplace(int[] text, List<Match> matches, int window)
    {
        var ordered = matches.OrderByDescending(m => m.Score).ThenByDescending(m => m.End - m.Start).ToList();
        var tokens = SemanticTokens(text);
        var final = new List<Match>();
        var occupied = new List<(int Start, int End)>();

        foreach (var m in ordered)
        {
            if (m.Score < Threshold)
                continue;
            if (IsBlacklisted(text, m, tokens, window))
                continue;
            bool overlap = occupied.Any(r => !(m.End <= r.Start || m.Start >= r.End));
            if (overlap)
                continue;
            if (Slice(text, m.Start, m.End) != m.Hotword)
                final.Add(m);
            occupied.Add((m.Start, m.End));
        }

        final = final.OrderByDescending(m => m.Start).ToList();
        var result = new List<int>(text);
        foreach (var m in final)
        {
            result.RemoveRange(m.Start, m.End - m.Start);
            result.InsertRange(m.Start, CodePoints.From(m.Hotword));
        }
        var infos = final.Select(m => new HotwordMatch(Slice(text, m.Start, m.End), m.Hotword, m.Score)).ToList();
        return (CodePoints.ToString(result.ToArray()), infos);
    }

    // re.finditer(r'[\u4e00-\u9fa5]|[a-zA-Z]+|[0-9]+')
    private static List<(int Start, int End)> SemanticTokens(int[] text)
    {
        var tokens = new List<(int, int)>();
        int i = 0;
        while (i < text.Length)
        {
            int c = text[i];
            if (c is >= 0x4E00 and <= 0x9FA5)
            {
                tokens.Add((i, i + 1));
                i++;
            }
            else if (c < 0x80 && char.IsAsciiLetter((char)c))
            {
                int start = i;
                while (i < text.Length && text[i] < 0x80 && char.IsAsciiLetter((char)text[i]))
                    i++;
                tokens.Add((start, i));
            }
            else if (c is >= '0' and <= '9')
            {
                int start = i;
                while (i < text.Length && text[i] is >= '0' and <= '9')
                    i++;
                tokens.Add((start, i));
            }
            else
            {
                i++;
            }
        }
        return tokens;
    }

    private bool IsBlacklisted(int[] text, Match m, List<(int Start, int End)> tokens, int window)
    {
        var blacklist = _byTarget[m.Hotword].Blacklist;
        if (blacklist.Count == 0)
            return false;

        int first = -1, last = -1;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!(tokens[i].End <= m.Start || tokens[i].Start >= m.End))
            {
                if (first < 0)
                    first = i;
                last = i;
            }
        }

        int winStart, winEnd;
        if (first >= 0)
        {
            winStart = tokens[Math.Max(0, first - window)].Start;
            winEnd = tokens[Math.Min(tokens.Count, last + 1 + window) - 1].End;
        }
        else
        {
            winStart = Math.Max(0, m.Start - window);
            winEnd = Math.Min(text.Length, m.End + window);
        }

        var context = Slice(text, winStart, winEnd).ToLowerInvariant();
        return blacklist.Any(b => context.Contains(b.ToLowerInvariant(), StringComparison.Ordinal));
    }

    private static string Slice(int[] text, int start, int end) =>
        end <= start ? "" : CodePoints.ToString(text.AsSpan(start, end - start));
}
