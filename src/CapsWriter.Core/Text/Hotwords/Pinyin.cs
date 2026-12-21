using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Text.Hotwords;

/// <summary>
/// The parts of pypinyin 0.55.0 the hotword matcher needs: phrase segmentation (mmseg, no_non_phrases) and the
/// INITIALS / FINALS (strict=False) and TONE3 (neutral tone as 5) styles, with errors='ignore'.
/// </summary>
internal static partial class Pinyin
{
    private static readonly Lazy<Dictionary<int, string>> SingleDict = new(LoadSingle);
    private static readonly Lazy<(Dictionary<string, string[]> Phrases, HashSet<string> Prefixes)> PhraseDict = new(LoadPhrases);

    private static readonly string[] InitialsNotStrict =
        ["b", "p", "m", "f", "d", "t", "n", "l", "g", "k", "h", "j", "q", "x", "zh", "ch", "sh", "r", "z", "c", "s", "y", "w"];

    private static readonly Dictionary<string, string> PhoneticSymbols = new()
    {
        ["ā"] = "a1", ["á"] = "a2", ["ǎ"] = "a3", ["à"] = "a4",
        ["ē"] = "e1", ["é"] = "e2", ["ě"] = "e3", ["è"] = "e4",
        ["ō"] = "o1", ["ó"] = "o2", ["ǒ"] = "o3", ["ò"] = "o4",
        ["ī"] = "i1", ["í"] = "i2", ["ǐ"] = "i3", ["ì"] = "i4",
        ["ū"] = "u1", ["ú"] = "u2", ["ǔ"] = "u3", ["ù"] = "u4",
        ["ü"] = "v", ["ǖ"] = "v1", ["ǘ"] = "v2", ["ǚ"] = "v3", ["ǜ"] = "v4",
        ["ń"] = "n2", ["ň"] = "n3", ["ǹ"] = "n4",
        ["m\u0304"] = "m1", ["ḿ"] = "m2", ["m\u0300"] = "m4",
        ["ê\u0304"] = "ê1", ["ế"] = "ê2", ["ê\u030C"] = "ê3", ["ề"] = "ê4",
    };

    [GeneratedRegex("^([a-zêü]+)([1-5])([a-zêü]*)$")]
    private static partial Regex Tone3Pattern();

    private static Dictionary<int, string> LoadSingle()
    {
        using var doc = JsonDocument.Parse(EmbeddedResources.Open("pinyin_dict.json"));
        var dict = new Dictionary<int, string>();
        foreach (var p in doc.RootElement.EnumerateObject())
            dict[int.Parse(p.Name)] = p.Value.GetString()!.Split(',')[0];
        return dict;
    }

    private static (Dictionary<string, string[]>, HashSet<string>) LoadPhrases()
    {
        using var doc = JsonDocument.Parse(EmbeddedResources.Open("phrases_dict.json"));
        var phrases = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            // heteronym=False: the first reading of each character.
            phrases[p.Name] = p.Value.EnumerateArray().Select(c => c[0].GetString()!).ToArray();
            var cps = CodePoints.From(p.Name);
            for (int i = 1; i <= cps.Length; i++)
                prefixes.Add(CodePoints.ToString(cps.AsSpan(0, i)));
        }
        return (phrases, prefixes);
    }

    /// <summary>pypinyin.seg.mmseg.Seg(no_non_phrases=True).cut over a run of Han characters (code points).</summary>
    internal static List<string> Cut(int[] text)
    {
        var (phrases, prefixes) = PhraseDict.Value;
        var words = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            string lastValid = "";
            int lastValidLen = 0;
            bool broke = false;
            var word = new StringBuilder();
            for (int index = 0; start + index < text.Length; index++)
            {
                word.Append(char.ConvertFromUtf32(text[start + index]));
                var w = word.ToString();
                if (prefixes.Contains(w))
                {
                    if (phrases.ContainsKey(w))
                    {
                        lastValid = w;
                        lastValidLen = index + 1;
                    }
                }
                else
                {
                    if (lastValid.Length > 0)
                    {
                        words.Add(lastValid);
                        start += lastValidLen;
                    }
                    else
                    {
                        words.Add(char.ConvertFromUtf32(text[start]));
                        start += 1;
                    }
                    broke = true;
                    break;
                }
            }
            if (broke)
                continue;

            // The whole remainder is a prefix of some phrase.
            if (lastValid.Length > 0)
            {
                words.Add(lastValid);
                start += lastValidLen;
                continue;
            }
            var remain = CodePoints.ToString(text.AsSpan(start));
            if (!phrases.ContainsKey(remain))
            {
                for (int i = start; i < text.Length; i++)
                    words.Add(char.ConvertFromUtf32(text[i]));
            }
            else
            {
                words.Add(remain);
            }
            break;
        }
        return words;
    }

    /// <summary>
    /// Tone-marked readings for a run of Han characters, as pypinyin returns them with errors='ignore':
    /// characters without a reading are dropped, so the result can be shorter than the input.
    /// </summary>
    internal static List<string> Readings(int[] han)
    {
        var (phrases, _) = PhraseDict.Value;
        var single = SingleDict.Value;
        var readings = new List<string>();
        foreach (var word in Cut(han))
        {
            if (phrases.TryGetValue(word, out var phrase))
            {
                readings.AddRange(phrase);
                continue;
            }
            foreach (var rune in word.EnumerateRunes())
            {
                if (single.TryGetValue(rune.Value, out var r))
                    readings.Add(r);
            }
        }
        return readings;
    }

    internal static string Initial(string reading)
    {
        foreach (var i in InitialsNotStrict)
        {
            if (reading.StartsWith(i, StringComparison.Ordinal))
                return i;
        }
        return "";
    }

    internal static string Final(string reading)
    {
        var s = ToNoSymbol(reading).Replace("v", "ü");
        var initial = Initial(s);
        var final = s[initial.Length..];
        if (final.Length == 0)
            final = s;
        return final.Replace("ü", "v");
    }

    internal static string Tone3(string reading)
    {
        var tone2 = ToNumber(reading);
        var tone3 = Tone3Pattern().Replace(tone2, "$1$3$2");
        if (tone3.Length > 0 && !tone3.Any(char.IsAsciiDigit))
            tone3 += "5";
        return tone3;
    }

    private static string ToNumber(string reading)
    {
        var sb = new StringBuilder();
        foreach (var c in reading)
            sb.Append(PhoneticSymbols.TryGetValue(c.ToString(), out var to) ? to : c.ToString());
        var value = sb.ToString();
        foreach (var (symbol, to) in PhoneticSymbols)
        {
            if (symbol.Length > 1)
                value = value.Replace(symbol, to);
        }
        return value;
    }

    private static string ToNoSymbol(string reading)
    {
        var n = ToNumber(reading);
        var sb = new StringBuilder(n.Length);
        foreach (var c in n)
        {
            if (!char.IsDigit(c))
                sb.Append(c);
        }
        return sb.ToString();
    }
}
