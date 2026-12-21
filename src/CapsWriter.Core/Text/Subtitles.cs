using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Text;

/// <summary>Python's \s for str patterns (str.isspace characters); .NET's \s lacks U+001C..U+001F.</summary>
internal static class PyRegex
{
    public const string SpaceClass = @"[\t\n\x0B\f\r\x1C-\x20\x85\xA0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000]";
}

/// <summary>Splits a transcript into subtitle lines (old ResultHandler.smart_split).</summary>
public static partial class SmartSplit
{
    private const string S = PyRegex.SpaceClass;

    [GeneratedRegex("([。？]|[.?!](?:" + S + "+|$))")]
    private static partial Regex StrongPunctuation();

    [GeneratedRegex("(?:^|" + S + ")(?:[A-Z]|Dr|Mr|Mrs|Ms|Prof|St|Jr|Sr|vs|etc)\\." + S + "*$")]
    private static partial Regex Abbreviation();

    [GeneratedRegex("([，,](?:" + S + "+|$))")]
    private static partial Regex WeakPunctuation();

    [GeneratedRegex(S + "+")]
    private static partial Regex Whitespace();

    private static bool IsCjk(int cp) => cp is >= 0x4E00 and <= 0x9FFF;

    /// <summary>CJK characters count one each, other whitespace-separated words one each.</summary>
    public static int CountUnits(string text)
    {
        int cjk = 0;
        foreach (var r in text.EnumerateRunes())
        {
            if (IsCjk(r.Value))
                cjk++;
        }
        int words = Whitespace().Split(text).Count(w => w.Length > 0 && !w.EnumerateRunes().All(r => IsCjk(r.Value)));
        return cjk + words;
    }

    public static string Split(string text, int minUnits = 3)
    {
        var sentences = new List<string>();
        var buffer = "";
        foreach (var part in StrongPunctuation().Split(text))
        {
            var clean = PyText.Strip(part);
            if (clean.Length > 0 && "。？.?!".Contains(clean, StringComparison.Ordinal))
            {
                buffer += part;
                if (Abbreviation().IsMatch(buffer))
                    continue;
                sentences.Add(buffer);
                buffer = "";
            }
            else
            {
                buffer += part;
            }
        }
        if (PyText.Strip(buffer).Length > 0)
            sentences.Add(buffer);

        var lines = new List<string>();
        foreach (var sent in sentences)
        {
            var parts = WeakPunctuation().Split(sent);
            var segs = new List<string>();
            for (int i = 0; i < parts.Length; i += 2)
                segs.Add(parts[i] + (i + 1 < parts.Length ? parts[i + 1] : ""));
            for (int i = 0; i < segs.Count; i++)
            {
                var seg = segs[i];
                lines.Add(seg);
                if (i + 1 >= segs.Count)
                    continue;
                var trimmed = PyText.RStrip(seg);
                if (!(trimmed.EndsWith('，') || trimmed.EndsWith(',')))
                    continue;
                if (CountUnits(seg) > minUnits && CountUnits(segs[i + 1]) > minUnits)
                    continue;
                segs[i + 1] = seg + segs[i + 1];
                lines.RemoveAt(lines.Count - 1);
            }
        }
        return string.Join("\n", lines);
    }
}

public sealed record Subtitle(int Index, string Content, double Start, double End);

/// <summary>SRT generation from subtitle lines and per-token start times (old srt_from_txt + the srt package).</summary>
public static partial class SrtWriter
{
    [GeneratedRegex("[" + "，。！？；：、「」『』（）《》【】\\[\\]{},.!?;:\"'" + "\\d]|" + PyRegex.SpaceClass)]
    private static partial Regex Ignorable();

    private const string LineTrim = "，。？！,.?!\r\n ";

    /// <summary>generate_srt_file: trims line-end punctuation, aligns lines to tokens and composes the SRT text.</summary>
    public static string Generate(IReadOnlyList<(string Word, double Start)> words, IEnumerable<string> lines, double? durationSeconds = null)
    {
        var trimmed = lines.Select(l => PyText.RStrip(l, LineTrim)).ToList();
        var subtitles = MatchLines(trimmed, words);
        if (durationSeconds is > 0)
            return Compose(subtitles.Select(s => s with { End = Math.Min(s.End, durationSeconds.Value) }));
        return Compose(subtitles);
    }

    /// <summary>
    /// lines_match_words: maps each line to a token range through a SequenceMatcher alignment of the texts without
    /// punctuation, spaces and digits. A line ends 0.1 s before the next line starts, at most 1 s after its last token.
    /// </summary>
    public static List<Subtitle> MatchLines(IReadOnlyList<string> lines, IReadOnlyList<(string Word, double Start)> words)
    {
        var subtitles = new List<Subtitle>();
        if (words.Count == 0)
            return subtitles;

        var tokenChars = new List<int>();
        var tokenIndices = new List<int>();
        for (int i = 0; i < words.Count; i++)
        {
            foreach (var cp in CodePoints.From(Clean(words[i].Word.ToLowerInvariant())))
            {
                tokenChars.Add(cp);
                tokenIndices.Add(i);
            }
        }
        var allLines = string.Concat(lines.Select(PyText.Strip));
        var cleanLines = CodePoints.From(Clean(allLines.ToLowerInvariant()));
        var sm = new SequenceMatcher(tokenChars.ToArray(), cleanLines);
        var charToWord = new Dictionary<int, int>();
        foreach (var m in sm.GetMatchingBlocks())
        {
            for (int i = 0; i < m.Size; i++)
                charToWord[m.B + i] = tokenIndices[m.A + i];
        }

        var ranges = new List<(int Start, int End, string Text)>();
        int offset = 0, lastWord = 0;
        foreach (var line in lines)
        {
            int lineLen = CodePoints.Length(Clean(line.ToLowerInvariant()));
            if (lineLen == 0)
                continue;
            var found = Enumerable.Range(offset, lineLen).Where(charToWord.ContainsKey).Select(i => charToWord[i]).ToList();
            int startIdx, endIdx;
            if (found.Count > 0)
            {
                startIdx = found.Min();
                endIdx = found.Max();
                lastWord = endIdx;
            }
            else
            {
                startIdx = Math.Min(lastWord + 1, words.Count - 1);
                endIdx = startIdx;
            }
            ranges.Add((startIdx, endIdx, PyText.Strip(line)));
            offset += lineLen;
        }

        for (int k = 0; k < ranges.Count; k++)
        {
            var (startIdx, endIdx, text) = ranges[k];
            double t1 = words[startIdx].Start;
            double lastStart = words[endIdx].Start;
            double t2;
            if (k + 1 < ranges.Count)
            {
                double nextStart = words[ranges[k + 1].Start].Start;
                t2 = Math.Min(nextStart - 0.1, lastStart + 1.0);
            }
            else
            {
                var bare = Clean(text);
                int cjk = bare.EnumerateRunes().Count(r => r.Value is >= 0x4E00 and <= 0x9FFF);
                int enWords = PyText.SplitWhitespace(bare).Count(w => w.Length > 0 && !w.EnumerateRunes().All(r => r.Value is >= 0x4E00 and <= 0x9FFF));
                t2 = lastStart + Math.Max(cjk * 0.2 + enWords * 0.35, 0.1);
            }
            t2 = Math.Max(t2, t1 + 0.1);
            subtitles.Add(new Subtitle(subtitles.Count + 1, text, t1, t2));
        }
        return subtitles;
    }

    private static string Clean(string s) => Ignorable().Replace(s, "");

    /// <summary>srt.compose: sorts by time, skips empty or invalid entries, renumbers from 1.</summary>
    public static string Compose(IEnumerable<Subtitle> subtitles)
    {
        var sorted = subtitles
            .Select(s => (Sub: s, Start: PyTimedelta.Microseconds(s.Start), End: PyTimedelta.Microseconds(s.End)))
            .OrderBy(s => s.Start).ThenBy(s => s.End).ThenBy(s => s.Sub.Index)
            .ToList();
        var sb = new StringBuilder();
        int index = 0;
        foreach (var (sub, start, end) in sorted)
        {
            if (PyText.Strip(sub.Content).Length == 0 || start < 0 || start >= end)
                continue;
            index++;
            sb.Append(index).Append('\n')
              .Append(Timestamp(start)).Append(" --> ").Append(Timestamp(end)).Append('\n')
              .Append(LegalContent(sub.Content)).Append("\n\n");
        }
        return sb.ToString();
    }

    private static string LegalContent(string content)
    {
        if (content.Length > 0 && content[0] != '\n' && !content.Contains("\n\n", StringComparison.Ordinal))
            return content;
        return Regex.Replace(content.Trim('\n'), "\n\n+", "\n");
    }

    private static string Timestamp(long microseconds)
    {
        long totalSeconds = microseconds / 1_000_000;
        long us = microseconds % 1_000_000;
        long hours = totalSeconds / 3600, minutes = totalSeconds % 3600 / 60, seconds = totalSeconds % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{seconds:00},{us / 1000:000}");
    }
}

/// <summary>datetime.timedelta(seconds=x) rounding to whole microseconds (CPython's C implementation).</summary>
public static class PyTimedelta
{
    public static long Microseconds(double seconds)
    {
        double intPart = Math.Truncate(seconds);
        double fracPart = seconds - intPart;
        long x = (long)intPart * 1_000_000;
        double leftover = 0;
        if (fracPart != 0.0)
        {
            double us = 1_000_000.0 * fracPart;
            double usInt = Math.Truncate(us);
            x += (long)usInt;
            leftover = us - usInt;
        }
        if (leftover != 0)
        {
            double whole = Math.Round(leftover, MidpointRounding.AwayFromZero);
            if (Math.Abs(whole - leftover) == 0.5)
            {
                int odd = (int)(x & 1);
                whole = 2.0 * Math.Round((leftover + odd) * 0.5, MidpointRounding.AwayFromZero) - odd;
            }
            x += (long)whole;
        }
        return x;
    }
}

/// <summary>The per-token JSON written next to transcribed files, byte-identical to the old json.dump output.</summary>
public static class TranscriptJson
{
    public static string Serialize(IReadOnlyList<double> timestamps, IReadOnlyList<string> tokens, double? durationSeconds = null)
    {
        var sb = new StringBuilder();
        sb.Append("{\"timestamps\": [");
        for (int i = 0; i < timestamps.Count; i++)
        {
            if (i > 0)
                sb.Append(", ");
            sb.Append(PyRepr.Float(timestamps[i]));
        }
        sb.Append("], \"tokens\": [");
        for (int i = 0; i < tokens.Count; i++)
        {
            if (i > 0)
                sb.Append(", ");
            PyRepr.JsonString(sb, tokens[i]);
        }
        sb.Append(']');
        if (durationSeconds is > 0)
            sb.Append(", \"durationSeconds\": ").Append(PyRepr.Float(durationSeconds.Value));
        sb.Append('}');
        return sb.ToString();
    }
}

public static class PyRepr
{
    /// <summary>repr(float): shortest round-trip digits, exponent form below 1e-4 or from 1e16.</summary>
    public static string Float(double x)
    {
        if (double.IsNaN(x))
            return "NaN";
        if (double.IsInfinity(x))
            return x > 0 ? "Infinity" : "-Infinity";
        if (x == 0)
            return double.IsNegative(x) ? "-0.0" : "0.0";

        var s = Math.Abs(x).ToString("R", CultureInfo.InvariantCulture);
        int ePos = s.IndexOfAny(['E', 'e']);
        var mantissa = ePos >= 0 ? s[..ePos] : s;
        int exp = ePos >= 0 ? int.Parse(s[(ePos + 1)..], CultureInfo.InvariantCulture) : 0;
        int dot = mantissa.IndexOf('.');
        var intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var all = intPart + (dot >= 0 ? mantissa[(dot + 1)..] : "");
        var digits = all.TrimStart('0');
        int leadingZeros = all.Length - digits.Length;
        int sciExp = intPart.Length - leadingZeros - 1 + exp;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0)
            digits = "0";

        string result;
        if (sciExp >= -4 && sciExp < 16)
        {
            if (sciExp >= 0)
            {
                result = digits.Length <= sciExp + 1
                    ? digits + new string('0', sciExp + 1 - digits.Length) + ".0"
                    : digits[..(sciExp + 1)] + "." + digits[(sciExp + 1)..];
            }
            else
            {
                result = "0." + new string('0', -sciExp - 1) + digits;
            }
        }
        else
        {
            var m = digits.Length == 1 ? digits : digits[0] + "." + digits[1..];
            result = m + "e" + (sciExp < 0 ? "-" : "+") + Math.Abs(sciExp).ToString("00", CultureInfo.InvariantCulture);
        }
        return x < 0 ? "-" + result : result;
    }

    /// <summary>json.dumps string escaping with ensure_ascii=False.</summary>
    public static void JsonString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
