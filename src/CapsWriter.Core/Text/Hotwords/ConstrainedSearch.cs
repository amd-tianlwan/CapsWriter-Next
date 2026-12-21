namespace CapsWriter.Core.Text.Hotwords;

/// <summary>Phoneme-weighted fuzzy substring search with word-boundary constraints (port of algo_calc).</summary>
internal static class ConstrainedSearch
{
    private static readonly string[][] SimilarPhonemes =
    [
        ["an", "ang"], ["en", "eng"], ["in", "ing"], ["ian", "iang"], ["uan", "uang"],
        ["z", "zh"], ["c", "ch"], ["s", "sh"],
        ["l", "n"],
        ["f", "h"],
        ["ai", "ei"], ["o", "uo"], ["e", "ie"],
        ["p", "t"], ["p", "b"], ["t", "d"], ["k", "g"],
    ];

    private static bool IsSimilar(string a, string b)
    {
        foreach (var set in SimilarPhonemes)
        {
            if (Array.IndexOf(set, a) >= 0 && Array.IndexOf(set, b) >= 0)
                return true;
        }
        return false;
    }

    private static int Lcs(string a, string b)
    {
        var s1 = CodePoints.From(a);
        var s2 = CodePoints.From(b);
        if (s1.Length < s2.Length)
            (s1, s2) = (s2, s1);
        int n = s2.Length;
        if (n == 0)
            return 0;
        var prev = new int[n + 1];
        var curr = new int[n + 1];
        for (int i = 1; i <= s1.Length; i++)
        {
            for (int j = 1; j <= n; j++)
                curr[j] = s1[i - 1] == s2[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], curr[j - 1]);
            (prev, curr) = (curr, prev);
        }
        return prev[n];
    }

    private static double Cost(in Phoneme h, in Phoneme x)
    {
        if (h.Lang != x.Lang)
            return 1.0;
        if (h.Value == x.Value)
            return 0.0;
        if (h.Lang == PhonemeLang.Zh)
            return h.IsTone || IsSimilar(h.Value, x.Value) ? 0.5 : 1.0;
        if (h.Lang == PhonemeLang.En)
        {
            int lcs = Lcs(h.Value, x.Value);
            return 1.0 - ((double)lcs / Math.Max(CodePoints.Length(h.Value), CodePoints.Length(x.Value)));
        }
        return 1.0;
    }

    /// <summary>
    /// Matches of <paramref name="hw"/> inside <paramref name="input"/> that start on a word start and end on a word end,
    /// as (score, start, end) phoneme indices, best first.
    /// </summary>
    public static List<(double Score, int Start, int End)> Search(IReadOnlyList<Phoneme> hw, ReadOnlySpan<Phoneme> input, double threshold)
    {
        var results = new List<(double Score, int Start, int End)>();
        int n = hw.Count, m = input.Length;
        if (n == 0 || m == 0)
            return results;

        var dp = new double[n + 1, m + 1];
        var path = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++)
        {
            for (int j = 0; j <= m; j++)
                dp[i, j] = double.PositiveInfinity;
        }
        for (int j = 0; j <= m; j++)
        {
            if (j == 0 || (j < m && input[j].WordStart))
            {
                dp[0, j] = 0.0;
                path[0, j] = j;
            }
        }

        double rowLimit = n * (1.0 - threshold) + 2;
        for (int i = 1; i <= n; i++)
        {
            var h = hw[i - 1];
            double rowMin = double.PositiveInfinity;
            for (int j = 1; j <= m; j++)
            {
                double cost = Cost(h, input[j - 1]);
                double match = dp[i - 1, j - 1] + cost;
                double del = dp[i - 1, j] + 1.0;
                double ins = dp[i, j - 1] + 1.0;
                if (match <= del)
                {
                    if (match <= ins)
                    {
                        dp[i, j] = match;
                        path[i, j] = path[i - 1, j - 1];
                    }
                    else
                    {
                        dp[i, j] = ins;
                        path[i, j] = path[i, j - 1];
                    }
                }
                else if (del <= ins)
                {
                    dp[i, j] = del;
                    path[i, j] = path[i - 1, j];
                }
                else
                {
                    dp[i, j] = ins;
                    path[i, j] = path[i, j - 1];
                }
                if (dp[i, j] < rowMin)
                    rowMin = dp[i, j];
            }
            if (rowMin > rowLimit)
                break;
        }

        for (int j = 1; j <= m; j++)
        {
            if (!input[j - 1].WordEnd)
                continue;
            double dist = dp[n, j];
            if (dist >= n * 0.8)
                continue;
            double score = 1.0 - (dist / n);
            if (score >= threshold)
                results.Add((score, path[n, j], j));
        }
        return results.OrderByDescending(r => r.Score).ToList();
    }
}
