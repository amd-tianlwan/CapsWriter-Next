using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Text;

/// <summary>
/// Chinese inverse text normalization: Chinese numerals to Arabic digits
/// (port of the old core/tools/chinese_itn package; same regexes, token reducers and quirks).
/// </summary>
/// <remarks>
/// Like the original, <see cref="Convert"/> throws for inputs the original would crash on
/// (e.g. "一 二 三"); <see cref="TextFormatter"/> then keeps the text unconverted, as the old server did.
/// </remarks>
public static class ChineseItn
{
    private static readonly List<(string Cn, string? Mapped)> UnitMapping;
    private static readonly string[] SortedUnits;
    private static readonly string[] Idioms;
    private static readonly Regex MainPattern;
    private static readonly Regex UnitAtEnd;
    private static readonly Regex LettersAtEnd = new("[a-zA-Z]+$", RegexOptions.CultureInvariant);
    private static readonly Regex WanTerm = new("(?<![一二两三四五六七八九零幺十百千万亿])[百千万][一二三四五六七八九]", RegexOptions.CultureInvariant);
    private static readonly Regex Lexer;

    private static readonly Dictionary<char, char> NumMapper = new()
    {
        ['零'] = '0', ['一'] = '1', ['幺'] = '1', ['二'] = '2', ['两'] = '2', ['三'] = '3', ['四'] = '4',
        ['五'] = '5', ['六'] = '6', ['七'] = '7', ['八'] = '8', ['九'] = '9', ['点'] = '.',
    };

    private static readonly Dictionary<string, long> ValueMapper = new()
    {
        ["零"] = 0, ["一"] = 1, ["幺"] = 1, ["二"] = 2, ["两"] = 2, ["三"] = 3, ["四"] = 4, ["五"] = 5,
        ["六"] = 6, ["七"] = 7, ["八"] = 8, ["九"] = 9, ["十"] = 10, ["百"] = 100,
        ["千"] = 1000, ["万"] = 10000, ["亿"] = 100000000,
    };

    private static readonly HashSet<char> DigitChars = ValueMapper.Where(kv => kv.Value <= 9).Select(kv => kv.Key[0]).ToHashSet();
    private static readonly HashSet<char> UnitChars = ValueMapper.Where(kv => kv.Value > 9).Select(kv => kv.Key[0]).ToHashSet();

    private static readonly string[] LexerRules =
    [
        "PERCENT_PREFIX", "百分之|千分之",
        "FRACTION_SEP", "分之",
        "RATIO_SEP", "比",
        "DOT", "点",
        "YEAR_SUF", "年",
        "MONTH_SUF", "月",
        "DAY_SUF", "日|号",
        "MINUTE_SUF", "分(?=[零幺一二三四五六七八九十]|秒|$)",
        "SECOND_SUF", "秒",
        "ZERO", "零",
        "DIGIT", "[一二两三四五六七八九幺]",
        "TEN", "十",
        "HUNDRED", "百",
        "THOUSAND", "千",
        "TEN_THOUSAND", "万",
        "HUNDRED_MILLION", "亿",
        "WHITESPACE", @"\s+",
        "OTHER", ".",
    ];

    private static readonly string[] LexerNames;

    static ChineseItn()
    {
        UnitMapping = new List<(string, string?)>();
        using (var doc = JsonDocument.Parse(EmbeddedResources.ReadText("itn_units.json")))
        {
            foreach (var p in doc.RootElement.EnumerateObject())
                UnitMapping.Add((p.Name, p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.GetString()));
        }
        // Longest first; OrderBy is stable, like Python's sorted.
        SortedUnits = UnitMapping.Select(u => u.Cn).OrderByDescending(u => u.Length).ToArray();
        var commonUnits = string.Join("|", SortedUnits.Select(Regex.Escape));

        Idioms = JsonSerializer.Deserialize<string[]>(EmbeddedResources.ReadText("itn_idioms.json")) ?? [];

        MainPattern = new Regex($@"
([a-z]\s*)?
(
  (?:
    [正负]?
    (
      [几零幺一二两三四五六七八九十百千万点比]
      |[零一二三四五六七八九十][ ]
      |(?<=[一二两三四五六七八九十])[年月日号分]
      |(分之)
    )+
    (
      (?<=[一二两三四五六七八九十])([a-zA-Z年月日号]|{commonUnits})
      |(?<=[一二两三四五六七八九十]\s)[a-zA-Z]
    )?
    (?(1)
    |(?(5)
      |(
        [零幺一二两三四五六七八九十百千万亿点比]
        |(分之)
      )
    )+
    )
  )
  |
  (?:
    [正负][零幺一二两三四五六七八九十百千万点]
  )
)
", RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant);

        UnitAtEnd = new Regex($"({commonUnits})$", RegexOptions.CultureInvariant);

        var names = new List<string>();
        var sb = new StringBuilder();
        for (int i = 0; i < LexerRules.Length; i += 2)
        {
            if (sb.Length > 0)
                sb.Append('|');
            sb.Append("(?<").Append(LexerRules[i]).Append('>').Append(LexerRules[i + 1]).Append(')');
            names.Add(LexerRules[i]);
        }
        LexerNames = names.ToArray();
        Lexer = new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
    }

    public static string Convert(string text) => MainPattern.Replace(text, m => Replace(m, text));

    // ------------------------------------------------------------------ values

    private readonly record struct Value(long? Int, string? Str)
    {
        public static Value Of(long v) => new(v, null);
        public static Value Of(string s) => new(null, s);
        public bool IsZero => Int == 0 || Str == "0";
        public override string ToString() => Int?.ToString() ?? Str!;
    }

    private sealed record Token(string Type, long Value, string Char, int Pos);

    private static readonly HashSet<string> BasicNumericTypes =
        ["DIGIT", "TEN", "HUNDRED", "THOUSAND", "TEN_THOUSAND", "HUNDRED_MILLION", "ZERO", "DOT"];

    private static readonly HashSet<string> OmittedUnitTypes = ["HUNDRED", "THOUSAND", "TEN_THOUSAND"];

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        foreach (Match m in Lexer.Matches(text))
        {
            string type = "OTHER";
            foreach (var name in LexerNames)
            {
                if (m.Groups[name].Success)
                {
                    type = name;
                    break;
                }
            }
            if (type == "WHITESPACE")
                continue;
            tokens.Add(new Token(type, ValueMapper.GetValueOrDefault(m.Value, 0), m.Value, m.Index));
        }
        return tokens;
    }

    private static bool AllNumeric(IEnumerable<Token> tokens) => tokens.All(t => BasicNumericTypes.Contains(t.Type));

    // ------------------------------------------------------------------ main replacement

    private static string Replace(Match match, string input)
    {
        var g2 = match.Groups[2];
        int lPos = Math.Max(g2.Index - 2, 0), rPos = g2.Index + g2.Length;
        string head = match.Groups[1].Success ? match.Groups[1].Value : "";
        string original = g2.Value;
        string final;

        if (Idioms.Any(idiom =>
            {
                int at = input.IndexOf(idiom, StringComparison.Ordinal);
                return at >= lPos && at < rPos && CodePoints.Length(original) <= CodePoints.Length(idiom);
            }))
        {
            final = original;
        }
        else if (original.Contains('几'))
        {
            final = original;
        }
        else if (WanTerm.IsMatch(original))
        {
            final = original;
        }
        else if (original.Length >= 2 && original.All(UnitChars.Contains) && !original.Any(DigitChars.Contains))
        {
            final = original;
        }
        else if (original.StartsWith('点'))
        {
            // A leading "点" is the verb (点击, 点名), never a decimal point.
            final = original;
        }
        else
        {
            string sign = "";
            string parsed = original;
            if (original.Length > 0 && (original[0] == '正' || original[0] == '负'))
            {
                sign = original[0] == '正' ? "+" : "-";
                parsed = original[1..];
            }

            if (parsed == "一" && sign.Length > 0)
            {
                final = sign + "1";
            }
            else
            {
                var tokens = Tokenize(parsed);
                final = TryReducePercent(tokens) is { } a ? sign + a
                    : TryReduceFraction(tokens) is { } b ? sign + b
                    : TryReduceRatio(tokens) is { } c ? sign + c
                    : TryReduceDateTime(tokens) is { } d ? sign + d
                    : TryReduceRange(parsed) is { } e ? sign + e
                    : TryReduceNumerical(parsed) is { } f ? sign + f
                    : original;
            }
        }

        return head.Length > 0 ? head + final : final;
    }

    // ------------------------------------------------------------------ reducers

    private static string? TryReducePercent(List<Token> tokens)
    {
        if (tokens.Count == 0 || tokens[0].Type != "PERCENT_PREFIX")
            return null;
        var valTokens = tokens.Skip(1).ToList();
        if (valTokens.Count == 0 || !AllNumeric(valTokens))
            return null;
        var vals = ParseTokens(valTokens);
        if (vals != null && vals.Count == 1)
            return vals[0] + (tokens[0].Char == "百分之" ? "%" : "‰");
        return null;
    }

    private static string? ReduceBinaryOp(List<Token> tokens, string sepType, Func<string, string, string> format)
    {
        var indices = Enumerable.Range(0, tokens.Count).Where(i => tokens[i].Type == sepType).ToList();
        if (indices.Count != 1)
            return null;
        int idx = indices[0];
        var left = tokens.Take(idx).ToList();
        var right = tokens.Skip(idx + 1).ToList();
        if (left.Count == 0 || right.Count == 0 || !AllNumeric(left) || !AllNumeric(right))
            return null;
        var lv = ParseTokens(left);
        var rv = ParseTokens(right);
        if (lv is { Count: 1 } && rv is { Count: 1 })
            return format(lv[0].ToString(), rv[0].ToString());
        return null;
    }

    private static string? TryReduceFraction(List<Token> tokens) => ReduceBinaryOp(tokens, "FRACTION_SEP", (l, r) => $"{r}/{l}");

    private static string? TryReduceRatio(List<Token> tokens) => ReduceBinaryOp(tokens, "RATIO_SEP", (l, r) => $"{l}:{r}");

    private static string? TryReduceTime(List<Token> tokens)
    {
        var dot = Enumerable.Range(0, tokens.Count).Where(i => tokens[i].Type == "DOT").ToList();
        var min = Enumerable.Range(0, tokens.Count).Where(i => tokens[i].Type == "MINUTE_SUF").ToList();
        if (dot.Count != 1 || min.Count != 1)
            return null;
        int dotIdx = dot[0], minIdx = min[0];
        if (dotIdx >= minIdx)
            return null;

        var hourTokens = tokens.Take(dotIdx).ToList();
        var minuteTokens = tokens.Skip(dotIdx + 1).Take(minIdx - dotIdx - 1).ToList();
        var secondTokens = tokens.Skip(minIdx + 1).ToList();
        if (hourTokens.Count == 0 || minuteTokens.Count == 0 || !AllNumeric(hourTokens) || !AllNumeric(minuteTokens))
            return null;

        bool hasSecond = false;
        string secStr = "";
        if (secondTokens.Count > 0)
        {
            if (secondTokens[^1].Type != "SECOND_SUF")
                return null;
            var secValTokens = secondTokens.Take(secondTokens.Count - 1).ToList();
            if (secValTokens.Count == 0 || !AllNumeric(secValTokens))
                return null;
            var secVals = ParseTokens(secValTokens);
            if (secVals == null || (secVals.Count != 1 && secVals.Count != 2))
                return null;
            if (secVals.Count == 2 && secVals[0].IsZero)
                secVals = [secVals[1]];
            if (secVals.Count != 1)
                return null;
            secStr = ZFill(secVals[0].ToString(), 2);
            hasSecond = true;
        }

        var hourVals = ParseTokens(hourTokens);
        var minVals = ParseTokens(minuteTokens);
        if (minVals is { Count: 2 } && minVals[0].IsZero)
            minVals = [minVals[1]];
        if (hourVals is { Count: 1 } && minVals is { Count: 1 })
        {
            var h = ZFill(hourVals[0].ToString(), 2);
            var m = ZFill(minVals[0].ToString(), 2);
            return hasSecond ? $"{h}:{m}:{secStr}" : $"{h}:{m}";
        }
        return null;
    }

    private static string? TryReduceDate(List<Token> tokens)
    {
        var yearIdx = Enumerable.Range(0, tokens.Count).Where(i => tokens[i].Type == "YEAR_SUF").ToList();
        var monthIdx = Enumerable.Range(0, tokens.Count).Where(i => tokens[i].Type == "MONTH_SUF").ToList();
        var dayIdx = Enumerable.Range(0, tokens.Count).Where(i => tokens[i].Type == "DAY_SUF").ToList();
        if (yearIdx.Count > 1 || monthIdx.Count > 1 || dayIdx.Count > 1)
            return null;
        if (yearIdx.Count == 0 && monthIdx.Count == 0 && dayIdx.Count == 0)
            return null;

        int y = yearIdx.Count > 0 ? yearIdx[0] : -1;
        int m = monthIdx.Count > 0 ? monthIdx[0] : -1;
        int d = dayIdx.Count > 0 ? dayIdx[0] : -1;
        var present = new[] { y, m, d }.Where(i => i != -1).ToList();
        if (!present.SequenceEqual(present.OrderBy(i => i)))
            return null;

        string? ParsePart(int start, int end)
        {
            var part = tokens.Skip(start).Take(end - start).ToList();
            if (part.Count == 0 || !AllNumeric(part))
                return null;
            var vals = ParseTokens(part);
            return vals is { Count: 1 } ? vals[0].ToString() : null;
        }

        int last = 0;
        var res = new StringBuilder();
        if (y != -1)
        {
            var yTokens = tokens.Skip(last).Take(y - last).ToList();
            if (yTokens.Count == 0 || !AllNumeric(yTokens))
                return null;
            string? yStr;
            if (yTokens.All(t => t.Type is "DIGIT" or "ZERO"))
                yStr = ConvertPureNum(string.Concat(yTokens.Select(t => t.Char)), strict: true);
            else
                yStr = ParsePart(last, y);
            if (yStr == null)
                return null;
            res.Append(yStr).Append('年');
            last = y + 1;
        }
        if (m != -1)
        {
            var mStr = ParsePart(last, m);
            if (mStr == null)
                return null;
            res.Append(mStr).Append('月');
            last = m + 1;
        }
        if (d != -1)
        {
            var dStr = ParsePart(last, d);
            if (dStr == null)
                return null;
            res.Append(dStr).Append(tokens[d].Char);
            last = d + 1;
        }
        return last == tokens.Count ? res.ToString() : null;
    }

    private static string? TryReduceDateTime(List<Token> tokens)
    {
        var idxs = Enumerable.Range(0, tokens.Count).Where(i => tokens[i].Type is "DAY_SUF" or "MONTH_SUF" or "YEAR_SUF").ToList();
        int split = idxs.Count > 0 ? idxs[^1] : -1;
        string? date = split != -1 ? TryReduceDate(tokens.Take(split + 1).ToList()) : "";
        string? time = split + 1 < tokens.Count ? TryReduceTime(tokens.Skip(split + 1).ToList()) : "";
        return date != null && time != null ? date + time : null;
    }

    private static string? TryReduceNumerical(string originalText)
    {
        var (strippedText, unit) = StripUnit(originalText);
        if (unit is "万" or "亿")
            strippedText = originalText;
        if (strippedText.Length == 0 || strippedText.EndsWith('点'))
            return null;
        var strippedTokens = Tokenize(strippedText);
        if (strippedTokens.Count == 0 || !AllNumeric(strippedTokens))
            return null;
        if (strippedTokens.All(t => t.Type is "DIGIT" or "ZERO" or "DOT"))
            return ConvertPureNum(originalText);
        return ParseSequence(originalText);
    }

    private static string? TryReduceRange(string original) => ParseRange(original);

    // ------------------------------------------------------------------ utils.py

    private static (string Stripped, string Unit) StripUnit(string original)
    {
        string stripped, unit;
        var m = UnitAtEnd.Match(original);
        if (m.Success)
        {
            var unitCn = m.Groups[1].Value;
            stripped = original[..m.Index];
            unit = MappedUnit(unitCn);
        }
        else
        {
            stripped = original;
            unit = "";
        }

        if (unit.Length == 0 && stripped.Length > 0)
        {
            var lm = LettersAtEnd.Match(stripped);
            if (lm.Success)
            {
                unit = lm.Value;
                stripped = stripped[..lm.Index];
            }
        }
        return (PyText.Strip(stripped), unit);
    }

    private static string MappedUnit(string unitCn)
    {
        foreach (var (cn, mapped) in UnitMapping)
        {
            if (cn == unitCn)
                return mapped ?? cn;
        }
        return unitCn;
    }

    private static string ConvertPureNum(string original, bool strict = false)
    {
        var (stripped, unit) = StripUnit(original);
        if (stripped == "一" && !strict)
            return original;
        var sb = new StringBuilder();
        foreach (var c in stripped)
        {
            // The original raises KeyError for any other character; keep that behavior.
            if (!NumMapper.TryGetValue(c, out var digit))
                throw new KeyNotFoundException($"ITN: no digit for '{c}'");
            sb.Append(digit);
        }
        return sb + unit;
    }

    private static string ZFill(string s, int width)
    {
        if (s.Length >= width)
            return s;
        if (s.Length > 0 && (s[0] == '+' || s[0] == '-'))
            return s[0] + new string('0', width - s.Length) + s[1..];
        return new string('0', width - s.Length) + s;
    }

    // ------------------------------------------------------------------ sequence_parser.py

    private static long? InferOmittedUnitScale(List<Token> tokens, int i, int j)
    {
        var prev = j > i ? tokens[j - 1] : null;
        if (prev != null && OmittedUnitTypes.Contains(prev.Type) && (j + 1 >= tokens.Count || tokens[j + 1].Type == "DOT"))
            return prev.Value / 10;
        return null;
    }

    private static (long Value, int Consumed)? ParseAtomic(List<Token> tokens, int i)
    {
        int n = tokens.Count;
        if (i >= n)
            return null;
        var t = tokens[i];

        if (t.Type == "DIGIT")
        {
            long d = t.Value;
            if (i + 1 < n && tokens[i + 1].Type == "HUNDRED_MILLION")
                return (d * 100000000, 2);
            if (i + 1 < n && tokens[i + 1].Type == "TEN_THOUSAND")
                return (d * 10000, 2);
            if (i + 1 < n && tokens[i + 1].Type == "THOUSAND")
                return (d * 1000, 2);
            if (i + 1 < n && tokens[i + 1].Type == "HUNDRED")
            {
                long baseValue = d * 100;
                int consumed = 2;
                int j = i + 2;
                if (j < n && tokens[j].Type == "ZERO")
                {
                    if (j + 1 < n && tokens[j + 1].Type == "DIGIT")
                    {
                        baseValue += tokens[j + 1].Value;
                        consumed += 2;
                    }
                }
                else if (j < n && tokens[j].Type == "DIGIT")
                {
                    long tensD = tokens[j].Value;
                    if (j + 1 < n && tokens[j + 1].Type == "TEN")
                    {
                        baseValue += tensD * 10;
                        consumed += 2;
                        j += 2;
                        if (j < n && tokens[j].Type == "DIGIT")
                        {
                            baseValue += tokens[j].Value;
                            consumed += 1;
                        }
                    }
                    else
                    {
                        baseValue += tensD * 10;
                        consumed += 1;
                    }
                }
                return (baseValue, consumed);
            }

            if (i + 2 < n && tokens[i + 1].Type == "TEN" && tokens[i + 2].Type == "DIGIT")
            {
                if (!(i + 3 < n && tokens[i + 3].Type == "TEN"))
                    return (10 * d + tokens[i + 2].Value, 3);
            }

            if (i + 1 < n && tokens[i + 1].Type == "TEN")
            {
                if (!(i > 0 && tokens[i - 1].Type == "DIGIT"))
                    return (10 * d, 2);
            }

            return (d, 1);
        }

        if (t.Type == "TEN")
        {
            if (i + 2 < n && tokens[i + 1].Type == "DIGIT" && tokens[i + 2].Type == "HUNDRED_MILLION")
                return ((10 + tokens[i + 1].Value) * 100000000, 3);
            if (i + 1 < n && tokens[i + 1].Type == "HUNDRED_MILLION")
                return (10L * 100000000, 2);
            if (i + 1 < n && tokens[i + 1].Type == "DIGIT")
                return (10 + tokens[i + 1].Value, 2);
            return (10, 1);
        }

        if (t.Type == "ZERO")
            return (0, 1);

        if (t.Type is "HUNDRED" or "THOUSAND" or "TEN_THOUSAND" or "HUNDRED_MILLION")
            return (t.Value, 1);

        return null;
    }

    private static (long Value, int Consumed)? BuildNumber(List<Token> tokens, int i)
    {
        var atomic = ParseAtomic(tokens, i);
        if (atomic is null)
            return null;
        var (value, consumed) = atomic.Value;
        int n = tokens.Count;
        int j = i + consumed;

        if (j < n)
        {
            var nxt = tokens[j];
            if (nxt.Type == "TEN_THOUSAND" && value > 0 && value < 10000)
            {
                value *= 10000;
                consumed++;
                j++;
            }
            else if (nxt.Type == "HUNDRED_MILLION" && value > 0 && value < 100000000)
            {
                value *= 100000000;
                consumed++;
                j++;
            }
        }

        long? limit = value >= 10000 ? 10000 : value >= 1000 ? 1000 : null;
        if (limit is { } lim)
        {
            while (j < n)
            {
                if (tokens[j].Type == "ZERO")
                {
                    consumed++;
                    j++;
                    continue;
                }
                var chunk = ParseAtomic(tokens, j);
                if (chunk is null)
                    break;
                var (chunkVal, chunkCon) = chunk.Value;
                if (chunkVal >= lim)
                    break;
                var scale = InferOmittedUnitScale(tokens, i, j);
                if (scale is { } s)
                    chunkVal *= s;
                value += chunkVal;
                consumed += chunkCon;
                j += chunkCon;
            }
        }

        if (j < n)
        {
            var nxt = tokens[j];
            if (nxt.Type == "TEN_THOUSAND" && value > 0 && value < 10000)
            {
                value *= 10000;
                consumed++;
            }
            else if (nxt.Type == "HUNDRED_MILLION" && value > 0 && value < 100000000)
            {
                value *= 100000000;
                consumed++;
            }
        }
        return (value, consumed);
    }

    private static List<Value>? ParseTokens(List<Token> tokens)
    {
        if (tokens.Count == 0 || !AllNumeric(tokens))
            return null;
        var numbers = new List<Value>();
        int i = 0, n = tokens.Count;
        while (i < n)
        {
            var built = BuildNumber(tokens, i);
            if (built is null)
                return null;
            var (value, consumed) = built.Value;
            Value v = Value.Of(value);
            if (i + consumed < n && tokens[i + consumed].Type == "DOT")
            {
                int k = i + consumed + 1;
                var digits = new StringBuilder();
                while (k < n && tokens[k].Type is "DIGIT" or "ZERO")
                {
                    digits.Append(tokens[k].Value);
                    k++;
                }
                if (digits.Length > 0)
                {
                    v = Value.Of($"{value}.{digits}");
                    consumed = k - i;
                }
                else
                {
                    v = Value.Of($"{value}.");
                    consumed++;
                }
            }
            numbers.Add(v);
            i += consumed;
        }
        return numbers;
    }

    private static string? ParseSequence(string text)
    {
        var (stripped, unit) = StripUnit(text);
        if (unit is "万" or "亿")
        {
            stripped = text;
            unit = "";
        }
        if (stripped.Length == 0)
            return null;
        var tokens = Tokenize(stripped);
        if (tokens.Count == 0)
            return null;

        if (tokens[^1].Type == "OTHER")
        {
            int end = tokens.Count;
            while (end > 0 && tokens[end - 1].Type == "OTHER")
                end--;
            var other = string.Concat(tokens.Skip(end).Select(t => t.Char));
            tokens = tokens.Take(end).ToList();
            unit = other + unit;
        }
        if (tokens.Count == 0)
            return null;

        if (tokens[^1].Type is "TEN_THOUSAND" or "HUNDRED_MILLION")
        {
            var displayUnit = tokens[^1].Char;
            var nums = ParseTokens(tokens.Take(tokens.Count - 1).ToList());
            if (nums != null)
                return string.Join(' ', nums) + displayUnit + unit;
        }

        var numbers = ParseTokens(tokens);
        if (numbers == null)
            return null;
        return string.Join(' ', numbers) + unit;
    }

    // ------------------------------------------------------------------ ranges.py

    private static readonly HashSet<string> AllowedRangeTypes =
        ["DIGIT", "TEN", "HUNDRED", "THOUSAND", "TEN_THOUSAND", "HUNDRED_MILLION", "ZERO"];

    private static (string Stripped, string Mapped) StripPhysicalUnit(string text)
    {
        foreach (var unitCn in SortedUnits)
        {
            if (text.EndsWith(unitCn, StringComparison.Ordinal))
                return (text[..^unitCn.Length], MappedUnit(unitCn));
        }
        return (text, "");
    }

    private static string? ParseRange(string text)
    {
        if (text.Contains('点'))
            return null;
        var (strippedText, mappedUnit) = StripPhysicalUnit(text);
        if (strippedText.Length == 0)
            return null;
        var tokens = Tokenize(strippedText);
        if (tokens.Count == 0 || !tokens.All(t => AllowedRangeTypes.Contains(t.Type)))
            return null;

        var runs = new List<(int Start, int End, List<Token> Run)>();
        var current = new List<Token>();
        int startIdx = -1;
        for (int idx = 0; idx < tokens.Count; idx++)
        {
            if (tokens[idx].Type == "DIGIT")
            {
                if (current.Count == 0)
                    startIdx = idx;
                current.Add(tokens[idx]);
            }
            else if (current.Count > 0)
            {
                runs.Add((startIdx, idx, current));
                current = new List<Token>();
            }
        }
        if (current.Count > 0)
            runs.Add((startIdx, tokens.Count, current));

        var len2 = runs.Where(r => r.Run.Count == 2).ToList();
        if (len2.Count != 1 || runs.Any(r => r.Run.Count > 2))
            return null;

        var (coreStart, coreEnd, core) = len2[0];
        long v1 = core[0].Value, v2 = core[1].Value;
        if (!(v1 < v2 && (v2 - v1 == 1 || (v1 == 3 && v2 == 5))))
            return null;

        var baseTokens = tokens.Take(coreStart).ToList();
        var suffixTokens = tokens.Skip(coreEnd).ToList();

        if (baseTokens.Count == 0)
        {
            if (suffixTokens.Count == 0)
                return $"{v1}~{v2}{mappedUnit}";

            var unitToken = suffixTokens[0];
            if (unitToken.Type is not ("TEN" or "HUNDRED" or "THOUSAND" or "TEN_THOUSAND" or "HUNDRED_MILLION"))
                return null;
            var suffixUnitTokens = suffixTokens.Skip(1).ToList();
            if (!suffixUnitTokens.All(t => t.Type is "TEN_THOUSAND" or "HUNDRED_MILLION"))
                return null;
            var unit = unitToken.Char;
            var suffixUnit = string.Concat(suffixUnitTokens.Select(t => t.Char));
            if (unit == "十")
                return $"{v1 * 10}~{v2 * 10}{suffixUnit}{mappedUnit}";
            if (unit is "万" or "亿")
                return $"{v1}~{v2}{unit}{suffixUnit}{mappedUnit}";
            if (unit == "千" && suffixUnit.Length > 0)
                return $"{v1}~{v2}{unit}{suffixUnit}{mappedUnit}";
            long mult = unitToken.Value;
            return $"{v1 * mult}~{v2 * mult}{suffixUnit}{mappedUnit}";
        }
        else
        {
            var baseStr = string.Concat(baseTokens.Select(t => t.Char));
            var baseVals = ParseTokens(baseTokens);
            if (baseVals is not { Count: 1 } || baseVals[0].Int is not { } baseValue)
                return null;

            long multiplier;
            string suffixStr;
            if (suffixTokens.Count > 0 && suffixTokens[0].Type == "TEN")
            {
                var suffixUnitTokens = suffixTokens.Skip(1).ToList();
                if (!suffixUnitTokens.All(t => t.Type is "TEN_THOUSAND" or "HUNDRED_MILLION"))
                    return null;
                multiplier = 10;
                suffixStr = string.Concat(suffixUnitTokens.Select(t => t.Char));
            }
            else
            {
                if (!suffixTokens.All(t => t.Type is "TEN_THOUSAND" or "HUNDRED_MILLION"))
                    return null;
                var lastChar = baseStr[^1].ToString();
                if (!ValueMapper.TryGetValue(lastChar, out var lastValue))
                    return null;
                multiplier = lastValue / 10;
                suffixStr = string.Concat(suffixTokens.Select(t => t.Char));
            }
            return $"{baseValue + v1 * multiplier}~{baseValue + v2 * multiplier}{suffixStr}{mappedUnit}";
        }
    }
}
