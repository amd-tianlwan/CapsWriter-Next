namespace CapsWriter.Core.Text.Hotwords;

/// <summary>
/// Coarse retrieval of hotword candidates (port of rag_fast_batch.FastRAG): partial_ratio over phoneme codes, then
/// repeated alignment with masking so a hotword can be found at several positions.
/// </summary>
internal sealed class FastRag
{
    private readonly double _threshold;
    private readonly Dictionary<string, int> _codes = new(StringComparer.Ordinal);
    private readonly List<string> _hotwords = [];
    private readonly List<int[]> _sequences = [];
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    public FastRag(double threshold) => _threshold = threshold;

    public int Count => _sequences.Count;

    public void Add(string hotword, IReadOnlyList<Phoneme> phonemes)
    {
        if (phonemes.Count == 0)
            return;
        var codes = Encode(phonemes);
        if (_keys.Add(hotword + "\u0000" + string.Join(",", codes)))
        {
            _hotwords.Add(hotword);
            _sequences.Add(codes);
        }
    }

    private int[] Encode(IReadOnlyList<Phoneme> phonemes)
    {
        var codes = new int[phonemes.Count];
        for (int i = 0; i < codes.Length; i++)
        {
            var value = phonemes[i].Value;
            if (!_codes.TryGetValue(value, out var code))
            {
                code = _codes.Count + 1;
                _codes[value] = code;
            }
            codes[i] = code;
        }
        return codes;
    }

    /// <summary>Candidates as (hotword, score, approximate end phoneme index), best first.</summary>
    public List<(string Hotword, double Score, int End)> Search(IReadOnlyList<Phoneme> input)
    {
        var results = new List<(string Hotword, double Score, int End)>();
        if (input.Count == 0 || _sequences.Count == 0)
            return results;

        // Only input-vs-hotword equality matters to every metric below, so phonemes that no hotword contains can share
        // code 0; this keeps searches read-only.
        var inputCodes = new int[input.Count];
        for (int i = 0; i < inputCodes.Length; i++)
            inputCodes[i] = _codes.GetValueOrDefault(input[i].Value);
        double prCutoff = _threshold * 100;

        foreach (var (index, _) in RapidFuzz.Extract(inputCodes, _sequences, prCutoff))
        {
            var hw = _hotwords[index];
            var hwCodes = _sequences[index];
            int hwLen = hwCodes.Length;
            int osaCutoff = (int)(hwLen * (1 - _threshold));
            var remaining = (int[])inputCodes.Clone();

            while (true)
            {
                var alignment = RapidFuzz.PartialRatioAlignment(remaining, hwCodes, prCutoff);
                if (alignment is not { } al)
                    break;
                bool masked = false;
                for (int i = al.SrcStart; i < al.SrcEnd; i++)
                {
                    if (remaining[i] == -1)
                    {
                        masked = true;
                        break;
                    }
                }
                if (masked)
                    break;

                int dist = RapidFuzz.Osa(inputCodes.AsSpan(al.SrcStart, al.SrcEnd - al.SrcStart), hwCodes, osaCutoff);
                if (dist <= osaCutoff)
                {
                    double score = 1.0 - ((double)dist / hwLen);
                    results.Add((hw, PyMath.Round(score, 3), al.SrcStart + hwLen));
                }
                for (int i = al.SrcStart; i < al.SrcEnd; i++)
                    remaining[i] = -1;
            }
        }

        // Deduplicate (hotword, end) keeping the best score at the first position, then sort stably by score.
        var order = new List<(string Hotword, int End)>();
        var best = new Dictionary<(string, int), double>();
        foreach (var (hw, score, end) in results)
        {
            var key = (hw, end);
            if (!best.TryGetValue(key, out var old))
            {
                order.Add(key);
                best[key] = score;
            }
            else if (score > old)
            {
                best[key] = score;
            }
        }
        return order.Select(k => (k.Hotword, best[k], k.End))
            .OrderByDescending(r => r.Item2)
            .ToList();
    }
}
