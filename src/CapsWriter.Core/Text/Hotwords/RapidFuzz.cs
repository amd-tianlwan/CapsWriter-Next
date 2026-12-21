using System.Numerics;

namespace CapsWriter.Core.Text.Hotwords;

/// <summary>
/// The rapidfuzz 3.14.5 primitives the hotword retriever relies on (fuzz.partial_ratio, partial_ratio_alignment,
/// process.extract, distance.OSA), ported with the same cutoff arithmetic and tie-breaking.
/// </summary>
public static class RapidFuzz
{
    public readonly record struct ScoreAlignment(double Score, int SrcStart, int SrcEnd, int DestStart, int DestEnd)
    {
        public ScoreAlignment Swapped() => new(Score, DestStart, DestEnd, SrcStart, SrcEnd);
    }

    private static double NormSimToNormDist(double scoreCutoff, double imprecision = 0.00001) =>
        Math.Min(1.0, 1.0 - scoreCutoff + imprecision);

    /// <summary>fuzz.partial_ratio(a, b, score_cutoff=cutoff).</summary>
    public static double PartialRatio(ReadOnlySpan<int> a, ReadOnlySpan<int> b, double scoreCutoff = 0) =>
        Alignment(a, b, scoreCutoff).Score;

    /// <summary>fuzz.partial_ratio_alignment: null when the score is below the cutoff.</summary>
    public static ScoreAlignment? PartialRatioAlignment(ReadOnlySpan<int> a, ReadOnlySpan<int> b, double scoreCutoff = 0)
    {
        var res = Alignment(a, b, scoreCutoff);
        return res.Score >= scoreCutoff ? res : null;
    }

    private static ScoreAlignment Alignment(ReadOnlySpan<int> s1, ReadOnlySpan<int> s2, double scoreCutoff)
    {
        int len1 = s1.Length, len2 = s2.Length;
        if (len1 > len2)
            return Alignment(s2, s1, scoreCutoff).Swapped();

        if (scoreCutoff > 100)
            return new ScoreAlignment(0, 0, len1, 0, len1);
        if (len1 == 0 || len2 == 0)
            return new ScoreAlignment(len1 == len2 ? 100.0 : 0.0, 0, len1, 0, len1);

        var alignment = PartialRatioImpl(s1, s2, scoreCutoff);
        if (alignment.Score != 100 && len1 == len2)
        {
            scoreCutoff = Math.Max(scoreCutoff, alignment.Score);
            var alignment2 = PartialRatioImpl(s2, s1, scoreCutoff);
            if (alignment2.Score > alignment.Score)
                return alignment2.Swapped();
        }
        return alignment;
    }

    /// <summary>fuzz_detail::partial_ratio_impl, which requires len(s1) &lt;= len(s2).</summary>
    private static ScoreAlignment PartialRatioImpl(ReadOnlySpan<int> s1, ReadOnlySpan<int> s2, double scoreCutoff)
    {
        int len1 = s1.Length, len2 = s2.Length;
        var indel = new IndelCache(s1);
        double resScore = 0;
        int destStart = 0, destEnd = len1;

        if (len2 > len1)
        {
            int maximum = len1 * 2;
            double normCutoffSim = NormSimToNormDist(scoreCutoff / 100);
            long cutoffDist = (long)Math.Ceiling(maximum * normCutoffSim);
            long bestDist = long.MaxValue;
            var scores = new long[len2 - len1];
            Array.Fill(scores, long.MaxValue);
            var windows = new List<(int First, int Second)> { (0, len2 - len1 - 1) };
            var newWindows = new List<(int First, int Second)>();

            while (windows.Count > 0)
            {
                foreach (var (first, second) in windows)
                {
                    if (scores[first] == long.MaxValue)
                    {
                        scores[first] = indel.Distance(s2.Slice(first, len1));
                        if (scores[first] < cutoffDist)
                        {
                            cutoffDist = bestDist = scores[first];
                            destStart = first;
                            destEnd = first + len1;
                            if (bestDist == 0)
                                return new ScoreAlignment(100, 0, len1, destStart, destEnd);
                        }
                    }
                    if (scores[second] == long.MaxValue)
                    {
                        scores[second] = indel.Distance(s2.Slice(second, len1));
                        if (scores[second] < cutoffDist)
                        {
                            cutoffDist = bestDist = scores[second];
                            destStart = second;
                            destEnd = second + len1;
                            if (bestDist == 0)
                                return new ScoreAlignment(100, 0, len1, destStart, destEnd);
                        }
                    }

                    long cellDiff = second - first;
                    if (cellDiff == 1)
                        continue;

                    long knownEdits = Math.Abs(scores[first] - scores[second]);
                    long maxScoreImprovement = (cellDiff - knownEdits / 2) / 2 * 2;
                    long minScore = Math.Min(scores[first], scores[second]) - maxScoreImprovement;
                    if (minScore < cutoffDist)
                    {
                        int center = (int)(cellDiff / 2);
                        newWindows.Add((first, first + center));
                        newWindows.Add((first + center, second));
                    }
                }
                (windows, newWindows) = (newWindows, windows);
                newWindows.Clear();
            }

            if (bestDist != long.MaxValue)
            {
                double score = 1.0 - ((double)bestDist / maximum);
                score *= 100;
                if (score >= scoreCutoff)
                    scoreCutoff = resScore = score;
            }
        }

        for (int i = 1; i < len1; i++)
        {
            var subseq = s2[..i];
            if (!indel.Contains(subseq[^1]))
                continue;
            double lsRatio = indel.Ratio(subseq, scoreCutoff);
            if (lsRatio > resScore)
            {
                scoreCutoff = resScore = lsRatio;
                destStart = 0;
                destEnd = i;
                if (resScore == 100.0)
                    return new ScoreAlignment(resScore, 0, len1, destStart, destEnd);
            }
        }

        for (int i = len2 - len1; i < len2; i++)
        {
            var subseq = s2[i..];
            if (!indel.Contains(subseq[0]))
                continue;
            double lsRatio = indel.Ratio(subseq, scoreCutoff);
            if (lsRatio > resScore)
            {
                scoreCutoff = resScore = lsRatio;
                destStart = i;
                destEnd = len2;
                if (resScore == 100.0)
                    return new ScoreAlignment(resScore, 0, len1, destStart, destEnd);
            }
        }

        return new ScoreAlignment(resScore, 0, len1, destStart, destEnd);
    }

    /// <summary>
    /// process.extract(query, choices, scorer=fuzz.partial_ratio, score_cutoff=cutoff, limit=None): indices of the
    /// choices that reach the cutoff with their scores, best first, ties in choice order.
    /// </summary>
    public static List<(int Index, double Score)> Extract(ReadOnlySpan<int> query, IReadOnlyList<int[]> choices, double scoreCutoff)
    {
        var results = new List<(int Index, double Score)>();
        for (int i = 0; i < choices.Count; i++)
        {
            double score = PartialRatio(query, choices[i], scoreCutoff);
            if (score >= scoreCutoff)
                results.Add((i, score));
        }
        results.Sort((x, y) => x.Score != y.Score ? y.Score.CompareTo(x.Score) : x.Index.CompareTo(y.Index));
        return results;
    }

    /// <summary>Optimal string alignment distance (adjacent transpositions cost 1).</summary>
    public static int Osa(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        int n = a.Length, m = b.Length;
        if (n == 0)
            return m;
        if (m == 0)
            return n;
        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++)
            d[i, 0] = i;
        for (int j = 0; j <= m; j++)
            d[0, j] = j;
        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int v = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    v = Math.Min(v, d[i - 2, j - 2] + 1);
                d[i, j] = v;
            }
        }
        return d[n, m];
    }

    /// <summary>OSA.distance(a, b, score_cutoff=cutoff): cutoff + 1 when the distance exceeds the cutoff.</summary>
    public static int Osa(ReadOnlySpan<int> a, ReadOnlySpan<int> b, int scoreCutoff)
    {
        int dist = Osa(a, b);
        return dist <= scoreCutoff ? dist : scoreCutoff + 1;
    }

    /// <summary>Indel distance and normalized similarity against a fixed first sequence (CachedRatio).</summary>
    private readonly ref struct IndelCache
    {
        private readonly ReadOnlySpan<int> _s1;
        private readonly Dictionary<int, ulong>? _pattern;
        private readonly HashSet<int> _chars;

        public IndelCache(ReadOnlySpan<int> s1)
        {
            _s1 = s1;
            _chars = new HashSet<int>(s1.Length);
            foreach (var c in s1)
                _chars.Add(c);
            if (s1.Length <= 64)
            {
                _pattern = new Dictionary<int, ulong>(s1.Length);
                for (int i = 0; i < s1.Length; i++)
                {
                    _pattern.TryGetValue(s1[i], out var bits);
                    _pattern[s1[i]] = bits | (1UL << i);
                }
            }
        }

        public bool Contains(int c) => _chars.Contains(c);

        public long Distance(ReadOnlySpan<int> s2) => _s1.Length + s2.Length - 2L * Lcs(s2);

        /// <summary>CachedRatio.similarity: normalized Indel similarity × 100, 0 below the cutoff.</summary>
        public double Ratio(ReadOnlySpan<int> s2, double scoreCutoff)
        {
            double simCutoff = scoreCutoff / 100;
            double distCutoff = NormSimToNormDist(simCutoff);
            long maximum = _s1.Length + s2.Length;
            double normDist = maximum != 0 ? (double)Distance(s2) / maximum : 0.0;
            if (!(normDist <= distCutoff))
                normDist = 1.0;
            double normSim = 1.0 - normDist;
            return (normSim >= simCutoff ? normSim : 0.0) * 100;
        }

        private int Lcs(ReadOnlySpan<int> s2)
        {
            if (_pattern is not null)
            {
                // Hyyrö's bit-parallel LCS.
                int len1 = _s1.Length;
                if (len1 == 0)
                    return 0;
                ulong mask = len1 == 64 ? ulong.MaxValue : (1UL << len1) - 1;
                ulong v = mask;
                foreach (var c in s2)
                {
                    _pattern.TryGetValue(c, out var pm);
                    ulong u = v & pm;
                    v = ((v + u) | (v - u)) & mask;
                }
                return len1 - BitOperations.PopCount(v);
            }

            int m = s2.Length;
            var prev = new int[m + 1];
            var curr = new int[m + 1];
            for (int i = 1; i <= _s1.Length; i++)
            {
                for (int j = 1; j <= m; j++)
                    curr[j] = _s1[i - 1] == s2[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], curr[j - 1]);
                (prev, curr) = (curr, prev);
            }
            return prev[m];
        }
    }
}
