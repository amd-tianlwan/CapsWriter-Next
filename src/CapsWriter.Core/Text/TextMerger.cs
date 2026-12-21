namespace CapsWriter.Core.Text;

public static class Punctuation
{
    /// <summary>core.constants.Punctuation.ALL of the old app.</summary>
    public const string All = "，。！？；：、「」『』（）《》【】[]{},.!?;:\"'";

    private static readonly HashSet<int> AllSet = CodePoints.From(All).ToHashSet();

    public static bool Contains(int codePoint) => AllSet.Contains(codePoint);
}

/// <summary>
/// Joins the texts of two overlapping segments (old server merger/text_merger.merge_by_text):
/// finds the best overlap between the end of the previous text and the start of the new one.
/// </summary>
public static class TextMerger
{
    public static string Merge(string prevText, string newText)
    {
        if (string.IsNullOrEmpty(prevText))
            return newText;
        if (string.IsNullOrEmpty(newText))
            return prevText;

        var prev = CodePoints.From(prevText);
        var next = CodePoints.From(newText);

        int prevCleanLen = prev.Length;
        while (prevCleanLen > 0 && Punctuation.Contains(prev[prevCleanLen - 1]))
            prevCleanLen--;

        int newStart = 0;
        while (newStart < next.Length && Punctuation.Contains(next[newStart]))
            newStart++;

        if (prevCleanLen == 0 || newStart == next.Length)
            return prevText + newText;

        int tailLen = Math.Min(100, prevCleanLen);
        var tail = prev.AsSpan(prevCleanLen - tailLen, tailLen).ToArray();
        int headLen = Math.Min(100, next.Length - newStart);
        var head = next.AsSpan(newStart, headLen).ToArray();

        var best = FindBestOverlap(tail, head);
        if (best is null)
            return prevText + newText;

        var (posInTail, posInHead, size) = best.Value;
        int keepPrev = prevCleanLen - tailLen + posInTail + size;
        int skipNew = posInHead + size;
        return CodePoints.ToString(prev.AsSpan(0, keepPrev)) + CodePoints.ToString(next.AsSpan(newStart + skipNew));
    }

    private static (int A, int B, int Size)? FindBestOverlap(int[] tail, int[] head)
    {
        var matcher = new SequenceMatcher(tail, head, autoJunk: false);
        int tailEndThreshold = tail.Length / 4 * 3;
        int headStartThreshold = head.Length / 4;

        (int A, int B, int Size)? best = null;
        long bestScore = long.MinValue;
        foreach (var m in matcher.GetMatchingBlocks())
        {
            if (m.Size < 2 || m.A + m.Size <= tailEndThreshold || m.B > headStartThreshold)
                continue;
            // Length dominates (size squared); ending near the tail end and starting near the head start break ties.
            long score = (long)m.Size * m.Size + m.A - m.B;
            if (score > bestScore)
            {
                bestScore = score;
                best = (m.A, m.B, m.Size);
            }
        }
        return best;
    }
}
