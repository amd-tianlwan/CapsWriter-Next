using System.Globalization;
using System.Text;

namespace CapsWriter.Core.Text.Hotwords;

public enum PhonemeLang : byte
{
    Zh,
    En,
    Num,
    Other,
}

/// <summary>One phoneme with its position in the text (code point indices), as in the old algo_phoneme.Phoneme.</summary>
public readonly record struct Phoneme(string Value, PhonemeLang Lang, bool WordStart, bool WordEnd, int CharStart, int CharEnd)
{
    public bool IsTone => Value.Length > 0 && Value.All(char.IsDigit);

    public static string LangName(PhonemeLang lang) => lang switch
    {
        PhonemeLang.Zh => "zh",
        PhonemeLang.En => "en",
        PhonemeLang.Num => "num",
        _ => "other",
    };
}

/// <summary>Text to phoneme sequence (port of get_phoneme_info with ascii_split_char=True).</summary>
public static class Phonemes
{
    public static List<Phoneme> Of(string text) => Of(CodePoints.From(text));

    public static List<Phoneme> Of(int[] cps)
    {
        var seq = new List<Phoneme>();
        int pos = 0;
        while (pos < cps.Length)
        {
            int c = cps[pos];
            if (c is >= 0x4E00 and <= 0x9FFF)
            {
                pos = ProcessZh(cps, pos, seq);
            }
            else if (IsAsciiLetterAfterLower(c) || c is >= '0' and <= '9')
            {
                pos = ProcessEnNum(cps, pos, seq);
            }
            else
            {
                if (Rune.IsValid(c) && IsLetterCategory(Rune.GetUnicodeCategory(new Rune(c))))
                    seq.Add(new Phoneme(Lower(c), PhonemeLang.Other, true, true, pos, pos + 1));
                pos++;
            }
        }
        return seq;
    }

    private static bool IsLetterCategory(UnicodeCategory cat) => cat is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
        or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter;

    private static string Lower(int c) => char.ConvertFromUtf32(c).ToLowerInvariant();

    // 'a' <= char.lower() <= 'z'
    private static bool IsAsciiLetterAfterLower(int c)
    {
        var low = Lower(c);
        return string.CompareOrdinal(low, "a") >= 0 && string.CompareOrdinal(low, "z") <= 0;
    }

    private static int ProcessZh(int[] text, int pos, List<Phoneme> seq)
    {
        int start = pos, end = pos + 1;
        while (end < text.Length && text[end] is >= 0x4E00 and <= 0x9FFF)
            end++;
        var fragment = text.AsSpan(start, end - start).ToArray();
        var readings = Pinyin.Readings(fragment);

        int n = Math.Min(fragment.Length, readings.Count);
        for (int i = 0; i < n; i++)
        {
            int idx = start + i;
            var reading = readings[i];
            string init = Pinyin.Initial(reading), fin = Pinyin.Final(reading), tone = Pinyin.Tone3(reading);
            int before = seq.Count;
            if (init.Length > 0)
                seq.Add(new Phoneme(init, PhonemeLang.Zh, true, false, idx, idx + 1));
            if (fin.Length > 0)
                seq.Add(new Phoneme(fin, PhonemeLang.Zh, init.Length == 0, false, idx, idx + 1));
            if (tone.Length > 0 && char.IsDigit(tone[^1]))
                seq.Add(new Phoneme(tone[^1].ToString(), PhonemeLang.Zh, false, true, idx, idx + 1));
            if (seq.Count == before)
                seq.Add(new Phoneme(char.ConvertFromUtf32(fragment[i]), PhonemeLang.Zh, true, true, idx, idx + 1));
        }
        return end;
    }

    private static int ProcessEnNum(int[] text, int pos, List<Phoneme> seq)
    {
        int start = pos;
        while (pos < text.Length)
        {
            int c = text[pos];
            if (!(IsAsciiLetterAfterLower(c) || c is >= '0' and <= '9'))
                break;
            if (pos > start)
            {
                int prev = text[pos - 1];
                if ((PyText.IsLower(prev) && PyText.IsUpper(c)) ||
                    (PyText.IsAlphaChar(prev) && PyText.IsDigitChar(c)) ||
                    (PyText.IsDigitChar(prev) && PyText.IsAlphaChar(c)))
                    break;
            }
            pos++;
        }
        var token = CodePoints.ToString(text.AsSpan(start, pos - start)).ToLowerInvariant();
        var tokenCps = CodePoints.From(token);
        var lang = PyText.IsDigit(token) ? PhonemeLang.Num : PhonemeLang.En;
        for (int i = 0; i < tokenCps.Length; i++)
            seq.Add(new Phoneme(char.ConvertFromUtf32(tokenCps[i]), lang, i == 0, i == tokenCps.Length - 1, start + i, start + i + 1));
        return pos;
    }
}
