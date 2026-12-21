namespace CapsWriter.Core.Text;

/// <summary>
/// Carries edits made to a transcript (hotwords, rules, punctuation) back into its token/timestamp lists so the
/// JSON and SRT of a transcribed file match the corrected text (old core/tools/token_sync.py).
/// </summary>
public static class TokenSync
{
    public static (List<string> Tokens, List<double> Timestamps) Sync(
        IReadOnlyList<string> rawTokens, IReadOnlyList<double> rawTimestamps, string formattedText)
    {
        int n = Math.Min(rawTokens.Count, rawTimestamps.Count);
        bool needMerge = rawTokens.Any(t => CodePoints.Length(t) > 1);

        var workTokens = new List<string>();
        var workTimestamps = new List<double>();
        for (int i = 0; i < n; i++)
        {
            if (needMerge)
            {
                foreach (var rune in rawTokens[i].EnumerateRunes())
                {
                    workTokens.Add(rune.ToString());
                    workTimestamps.Add(rawTimestamps[i]);
                }
            }
            else
            {
                workTokens.Add(rawTokens[i]);
                workTimestamps.Add(rawTimestamps[i]);
            }
        }

        var rawText = string.Concat(workTokens);
        if (formattedText == rawText || workTokens.Count == 0)
            return (rawTokens.ToList(), rawTimestamps.ToList());

        var charToTok = new List<int>();
        for (int idx = 0; idx < workTokens.Count; idx++)
        {
            int len = CodePoints.Length(workTokens[idx]);
            for (int k = 0; k < len; k++)
                charToTok.Add(idx);
        }

        var formatted = CodePoints.From(formattedText);
        var sm = new SequenceMatcher(CodePoints.From(rawText), formatted);
        var newTokens = new List<string>();
        var newTimestamps = new List<double>();
        var emitted = new HashSet<int>();

        foreach (var op in sm.GetOpcodes())
        {
            switch (op.Tag)
            {
                case OpTag.Equal:
                    for (int ri = op.I1; ri < op.I2; ri++)
                    {
                        int ti = charToTok[ri];
                        if (emitted.Add(ti))
                        {
                            newTokens.Add(workTokens[ti]);
                            newTimestamps.Add(workTimestamps[ti]);
                        }
                    }
                    break;

                case OpTag.Insert:
                {
                    if (op.J2 <= op.J1)
                        break;
                    double ts = newTimestamps.Count > 0 ? newTimestamps[^1] : workTimestamps.Count > 0 ? workTimestamps[0] : 0.0;
                    foreach (var token in TokenizeReplacement(formatted.AsSpan(op.J1, op.J2 - op.J1)))
                    {
                        newTokens.Add(token);
                        newTimestamps.Add(ts);
                    }
                    break;
                }

                case OpTag.Delete:
                    if (op.I1 < op.I2)
                    {
                        for (int ti = charToTok[op.I1]; ti < charToTok[op.I2 - 1] + 1; ti++)
                            emitted.Add(ti);
                    }
                    break;

                case OpTag.Replace:
                {
                    if (op.I1 >= op.I2)
                        break;
                    int tiStart = charToTok[op.I1], tiEnd = charToTok[op.I2 - 1] + 1;
                    for (int ti = tiStart; ti < tiEnd; ti++)
                        emitted.Add(ti);
                    if (op.J2 <= op.J1)
                        break;
                    double ts = workTimestamps[tiStart];
                    foreach (var token in TokenizeReplacement(formatted.AsSpan(op.J1, op.J2 - op.J1)))
                    {
                        newTokens.Add(token);
                        newTimestamps.Add(ts);
                    }
                    break;
                }
            }
        }

        return needMerge ? MergeAsciiTokens(newTokens, newTimestamps) : (newTokens, newTimestamps);
    }

    private static bool IsAsciiAlnum(int cp) => cp < 0x80 && char.IsAsciiLetterOrDigit((char)cp);

    private static bool IsAsciiAlnum(string token) => token.Length > 0 && token.All(c => c < 0x80 && char.IsAsciiLetterOrDigit(c));

    /// <summary>CJK and other characters become single tokens; runs of ASCII letters and digits stay together.</summary>
    public static List<string> TokenizeReplacement(ReadOnlySpan<int> text)
    {
        var tokens = new List<string>();
        int bufStart = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (IsAsciiAlnum(text[i]))
            {
                if (bufStart < 0)
                    bufStart = i;
                continue;
            }
            if (bufStart >= 0)
            {
                tokens.Add(CodePoints.ToString(text[bufStart..i]));
                bufStart = -1;
            }
            tokens.Add(char.ConvertFromUtf32(text[i]));
        }
        if (bufStart >= 0)
            tokens.Add(CodePoints.ToString(text[bufStart..]));
        return tokens;
    }

    private static (List<string>, List<double>) MergeAsciiTokens(List<string> tokens, List<double> timestamps)
    {
        var merged = new List<string>();
        var mergedTs = new List<double>();
        var buf = new System.Text.StringBuilder();
        double bufTs = 0;
        bool hasBuf = false;

        void Flush()
        {
            if (!hasBuf)
                return;
            merged.Add(buf.ToString());
            mergedTs.Add(bufTs);
            buf.Clear();
            hasBuf = false;
        }

        for (int i = 0; i < tokens.Count; i++)
        {
            if (IsAsciiAlnum(tokens[i]))
            {
                if (!hasBuf)
                {
                    bufTs = timestamps[i];
                    hasBuf = true;
                }
                buf.Append(tokens[i]);
            }
            else
            {
                Flush();
                merged.Add(tokens[i]);
                mergedTs.Add(timestamps[i]);
            }
        }
        Flush();
        return (merged, mergedTs);
    }
}
