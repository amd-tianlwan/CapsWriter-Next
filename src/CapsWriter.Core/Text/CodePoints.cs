using System.Text;

namespace CapsWriter.Core.Text;

/// <summary>Helpers for algorithms ported from Python, where string indices count code points, not UTF-16 units.</summary>
public static class CodePoints
{
    public static int[] From(string s)
    {
        var list = new int[s.Length];
        int n = 0;
        foreach (var rune in s.EnumerateRunes())
            list[n++] = rune.Value;
        return n == list.Length ? list : list.AsSpan(0, n).ToArray();
    }

    public static string ToString(ReadOnlySpan<int> cps)
    {
        var sb = new StringBuilder(cps.Length);
        foreach (var cp in cps)
            sb.Append(char.ConvertFromUtf32(cp));
        return sb.ToString();
    }

    public static int Length(string s)
    {
        int n = 0;
        foreach (var _ in s.EnumerateRunes())
            n++;
        return n;
    }

    /// <summary>Python s[start:end] with code point indices (non-negative, clamped).</summary>
    public static string Slice(string s, int start, int end)
    {
        var cps = From(s);
        start = Math.Clamp(start, 0, cps.Length);
        end = Math.Clamp(end, start, cps.Length);
        return ToString(cps.AsSpan(start, end - start));
    }

    /// <summary>True when every character is in the Basic Multilingual Plane, so UTF-16 indices are code point indices.</summary>
    public static bool IsBmp(string s)
    {
        foreach (var c in s)
        {
            if (char.IsSurrogate(c))
                return false;
        }
        return true;
    }
}
