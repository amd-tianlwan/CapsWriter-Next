using System.Globalization;
using System.Text;

namespace CapsWriter.Core.Text;

/// <summary>Python str method semantics needed by the ported algorithms.</summary>
public static class PyText
{
    /// <summary>str.isspace for one code point (bidi class WS/B/S or category Zs).</summary>
    public static bool IsSpace(int cp) => cp switch
    {
        >= 0x09 and <= 0x0D => true,
        >= 0x1C and <= 0x20 => true,
        0x85 or 0xA0 or 0x1680 or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000 => true,
        >= 0x2000 and <= 0x200A => true,
        _ => false,
    };

    /// <summary>str.splitlines() without keepends.</summary>
    public static List<string> SplitLines(string s)
    {
        var lines = new List<string>();
        int start = 0, i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c is '\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or '\u2028' or '\u2029')
            {
                lines.Add(s[start..i]);
                if (c == '\r' && i + 1 < s.Length && s[i + 1] == '\n')
                    i++;
                start = ++i;
            }
            else
            {
                i++;
            }
        }
        if (start < s.Length)
            lines.Add(s[start..]);
        return lines;
    }

    public static string Strip(string s)
    {
        var cps = CodePoints.From(s);
        int start = 0, end = cps.Length;
        while (start < end && IsSpace(cps[start]))
            start++;
        while (end > start && IsSpace(cps[end - 1]))
            end--;
        return start == 0 && end == cps.Length ? s : CodePoints.ToString(cps.AsSpan(start, end - start));
    }

    /// <summary>str.split() without arguments.</summary>
    public static List<string> SplitWhitespace(string s)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        foreach (var rune in s.EnumerateRunes())
        {
            if (IsSpace(rune.Value))
            {
                if (sb.Length > 0)
                {
                    parts.Add(sb.ToString());
                    sb.Clear();
                }
            }
            else
            {
                sb.Append(rune.ToString());
            }
        }
        if (sb.Length > 0)
            parts.Add(sb.ToString());
        return parts;
    }

    /// <summary>str.rstrip() without arguments.</summary>
    public static string RStrip(string s)
    {
        var cps = CodePoints.From(s);
        int end = cps.Length;
        while (end > 0 && IsSpace(cps[end - 1]))
            end--;
        return end == cps.Length ? s : CodePoints.ToString(cps.AsSpan(0, end));
    }

    /// <summary>str.rstrip(chars).</summary>
    public static string RStrip(string s, string chars)
    {
        var set = CodePoints.From(chars).ToHashSet();
        var cps = CodePoints.From(s);
        int end = cps.Length;
        while (end > 0 && set.Contains(cps[end - 1]))
            end--;
        return end == cps.Length ? s : CodePoints.ToString(cps.AsSpan(0, end));
    }

    public static bool IsDigit(string s)
    {
        if (s.Length == 0)
            return false;
        foreach (var rune in s.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat != UnicodeCategory.DecimalDigitNumber && !IsOtherDigit(rune.Value))
                return false;
        }
        return true;
    }

    // Digits that Python's isdigit accepts outside category Nd (superscripts, circled digits, ...).
    private static bool IsOtherDigit(int cp)
        => cp is 0xB2 or 0xB3 or 0xB9 || (cp >= 0x2070 && cp <= 0x2079) || (cp >= 0x2080 && cp <= 0x2089) || (cp >= 0x2460 && cp <= 0x2468)
           || (cp >= 0x2474 && cp <= 0x247C) || (cp >= 0x2488 && cp <= 0x2490) || (cp >= 0x24F5 && cp <= 0x24FD) || cp == 0x24FF
           || (cp >= 0x2776 && cp <= 0x277E) || (cp >= 0x2780 && cp <= 0x2788) || (cp >= 0x278A && cp <= 0x2792);

    public static bool IsAlpha(string s)
    {
        if (s.Length == 0)
            return false;
        foreach (var rune in s.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune))
                return false;
        }
        return true;
    }

    public static bool IsLower(int cp) => Rune.IsValid(cp) && Rune.IsLower(new Rune(cp));

    public static bool IsUpper(int cp) => Rune.IsValid(cp) && Rune.IsUpper(new Rune(cp));

    public static bool IsAlphaChar(int cp) => Rune.IsValid(cp) && Rune.IsLetter(new Rune(cp));

    public static bool IsDigitChar(int cp) => Rune.IsValid(cp) && IsDigit(char.ConvertFromUtf32(cp));
}
