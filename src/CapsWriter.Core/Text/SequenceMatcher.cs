namespace CapsWriter.Core.Text;

public readonly record struct MatchBlock(int A, int B, int Size);

/// <summary>Port of CPython's difflib.SequenceMatcher (no isjunk callback) over integer sequences.</summary>
public sealed class SequenceMatcher
{
    private readonly int[] _a;
    private readonly int[] _b;
    private readonly Dictionary<int, List<int>> _b2j = new();
    private List<MatchBlock>? _matchingBlocks;

    public SequenceMatcher(int[] a, int[] b, bool autoJunk = true)
    {
        _a = a;
        _b = b;
        for (int i = 0; i < b.Length; i++)
        {
            if (!_b2j.TryGetValue(b[i], out var list))
                _b2j[b[i]] = list = new List<int>();
            list.Add(i);
        }

        // "Popular" elements (more than 1% of a long b) are treated as junk.
        if (autoJunk && b.Length >= 200)
        {
            int nTest = b.Length / 100 + 1;
            var popular = _b2j.Where(kv => kv.Value.Count > nTest).Select(kv => kv.Key).ToList();
            foreach (var elt in popular)
                _b2j.Remove(elt);
        }
    }

    public static SequenceMatcher ForStrings(string a, string b, bool autoJunk = true)
        => new(CodePoints.From(a), CodePoints.From(b), autoJunk);

    public MatchBlock FindLongestMatch(int alo, int ahi, int blo, int bhi)
    {
        int besti = alo, bestj = blo, bestsize = 0;
        var j2len = new Dictionary<int, int>();
        for (int i = alo; i < ahi; i++)
        {
            var newj2len = new Dictionary<int, int>();
            if (_b2j.TryGetValue(_a[i], out var js))
            {
                foreach (int j in js)
                {
                    if (j < blo)
                        continue;
                    if (j >= bhi)
                        break;
                    int k = (j2len.TryGetValue(j - 1, out var prev) ? prev : 0) + 1;
                    newj2len[j] = k;
                    if (k > bestsize)
                    {
                        besti = i - k + 1;
                        bestj = j - k + 1;
                        bestsize = k;
                    }
                }
            }
            j2len = newj2len;
        }

        // Popular elements are the only junk here: extend by non-junk first, then suck up junk on both sides.
        while (besti > alo && bestj > blo && !IsJunk(_b[bestj - 1]) && _a[besti - 1] == _b[bestj - 1])
        {
            besti--;
            bestj--;
            bestsize++;
        }
        while (besti + bestsize < ahi && bestj + bestsize < bhi && !IsJunk(_b[bestj + bestsize]) && _a[besti + bestsize] == _b[bestj + bestsize])
            bestsize++;
        while (besti > alo && bestj > blo && IsJunk(_b[bestj - 1]) && _a[besti - 1] == _b[bestj - 1])
        {
            besti--;
            bestj--;
            bestsize++;
        }
        while (besti + bestsize < ahi && bestj + bestsize < bhi && IsJunk(_b[bestj + bestsize]) && _a[besti + bestsize] == _b[bestj + bestsize])
            bestsize++;

        return new MatchBlock(besti, bestj, bestsize);
    }

    // difflib only treats isjunk() hits as bjunk; popular elements are removed from b2j but not added to bjunk.
    private static bool IsJunk(int _) => false;

    public IReadOnlyList<MatchBlock> GetMatchingBlocks()
    {
        if (_matchingBlocks != null)
            return _matchingBlocks;

        int la = _a.Length, lb = _b.Length;
        var queue = new Stack<(int alo, int ahi, int blo, int bhi)>();
        queue.Push((0, la, 0, lb));
        var blocks = new List<MatchBlock>();
        while (queue.Count > 0)
        {
            var (alo, ahi, blo, bhi) = queue.Pop();
            var x = FindLongestMatch(alo, ahi, blo, bhi);
            int i = x.A, j = x.B, k = x.Size;
            if (k > 0)
            {
                blocks.Add(x);
                if (alo < i && blo < j)
                    queue.Push((alo, i, blo, j));
                if (i + k < ahi && j + k < bhi)
                    queue.Push((i + k, ahi, j + k, bhi));
            }
        }
        blocks.Sort((p, q) => p.A != q.A ? p.A.CompareTo(q.A) : p.B != q.B ? p.B.CompareTo(q.B) : p.Size.CompareTo(q.Size));

        int i1 = 0, j1 = 0, k1 = 0;
        var nonAdjacent = new List<MatchBlock>();
        foreach (var (i2, j2, k2) in blocks)
        {
            if (i1 + k1 == i2 && j1 + k1 == j2)
            {
                k1 += k2;
            }
            else
            {
                if (k1 > 0)
                    nonAdjacent.Add(new MatchBlock(i1, j1, k1));
                (i1, j1, k1) = (i2, j2, k2);
            }
        }
        if (k1 > 0)
            nonAdjacent.Add(new MatchBlock(i1, j1, k1));
        nonAdjacent.Add(new MatchBlock(la, lb, 0));
        _matchingBlocks = nonAdjacent;
        return nonAdjacent;
    }

    public List<Opcode> GetOpcodes()
    {
        int i = 0, j = 0;
        var answer = new List<Opcode>();
        foreach (var (ai, bj, size) in GetMatchingBlocks())
        {
            OpTag? tag = null;
            if (i < ai && j < bj)
                tag = OpTag.Replace;
            else if (i < ai)
                tag = OpTag.Delete;
            else if (j < bj)
                tag = OpTag.Insert;
            if (tag is { } t)
                answer.Add(new Opcode(t, i, ai, j, bj));
            (i, j) = (ai + size, bj + size);
            if (size > 0)
                answer.Add(new Opcode(OpTag.Equal, ai, i, bj, j));
        }
        return answer;
    }
}

public enum OpTag
{
    Equal,
    Replace,
    Delete,
    Insert,
}

public readonly record struct Opcode(OpTag Tag, int I1, int I2, int J1, int J2);
