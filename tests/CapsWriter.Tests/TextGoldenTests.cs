using System.Globalization;
using System.Text.Json;
using CapsWriter.Core.Text;
using CapsWriter.Core.Text.Hotwords;

namespace CapsWriter.Tests;

public class TextGoldenTests
{
    private static string R(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    private static int[] Ints(JsonElement e) => e.EnumerateArray().Select(x => x.GetInt32()).ToArray();

    private static string Show(int[] a) => "[" + string.Join(",", a) + "]";

    [Fact]
    public void TraditionalConversionMatchesOldCode()
        => Golden.AssertAll(Golden.Load("zhconv.json").EnumerateArray(),
            c => (c.Str("out"), Zhconv.Convert(c.Str("in"), c.Str("locale")), $"{c.Str("locale")}: {c.Str("in")}"));

    [Fact]
    public void TrailingPunctuationMatchesOldCode()
        => Golden.AssertAll(Golden.Load("strip_punc.json").EnumerateArray(), c =>
        {
            var text = c.Str("in");
            var actual = TrailingPunctuation.Strip(text, c.Str("trash_punc"), c.GetProperty("thresh").GetInt32(), c.GetProperty("force").GetBoolean());
            var units = TrailingPunctuation.CountSemanticUnits(text);
            return ($"{c.Str("out")} | {c.GetProperty("units").GetInt32()}", $"{actual} | {units}",
                $"{text} [{c.Str("trash_punc")}, {c.GetProperty("thresh")}, force={c.GetProperty("force")}]");
        });

    [Theory]
    [InlineData("rules_default.json")]
    public void RegexRulesMatchOldCode(string file)
    {
        var golden = Golden.Load(file);
        var corrector = new RuleCorrector(RuleCorrector.ParseRuleFile(golden.Str("rules")));
        Golden.AssertAll(golden.GetProperty("cases").EnumerateArray(),
            c => (c.Str("out"), corrector.Substitute(c.Str("in")), c.Str("in")));
    }

    [Fact]
    public void PhonemesMatchOldCode()
        => Golden.AssertAll(Golden.Load("phonemes.json").EnumerateArray(), c =>
        {
            var expected = string.Join(" ", c.GetProperty("phonemes").EnumerateArray().Select(p =>
                $"{p[0].GetString()}/{p[1].GetString()}/{p[2].GetInt32()}{p[3].GetInt32()}/{p[4].GetInt32()}-{p[5].GetInt32()}"));
            var actual = string.Join(" ", Phonemes.Of(c.Str("in")).Select(p =>
                $"{p.Value}/{Phoneme.LangName(p.Lang)}/{(p.WordStart ? 1 : 0)}{(p.WordEnd ? 1 : 0)}/{p.CharStart}-{p.CharEnd}"));
            return (expected, actual, c.Str("in"));
        });

    [Fact]
    public void RapidFuzzPrimitivesMatchOldCode()
        => Golden.AssertAll(Golden.Load("rapidfuzz.json").GetProperty("cases").EnumerateArray(), c =>
        {
            var a = Ints(c.GetProperty("a"));
            var b = Ints(c.GetProperty("b"));
            double cutoff = c.GetProperty("cutoff").GetDouble();
            var al = c.GetProperty("alignment");
            var osaCutoff = c.GetProperty("osa_cutoff");

            string expected = string.Join(" | ",
                R(c.GetProperty("partial_ratio").GetDouble()),
                al.ValueKind == JsonValueKind.Null ? "none"
                    : $"{R(al[0].GetDouble())} {al[1].GetInt32()} {al[2].GetInt32()} {al[3].GetInt32()} {al[4].GetInt32()}",
                c.GetProperty("osa").GetInt32().ToString(),
                c.GetProperty("osa_with_cutoff").GetInt32().ToString());

            var actualAl = RapidFuzz.PartialRatioAlignment(a, b, cutoff);
            string actual = string.Join(" | ",
                R(RapidFuzz.PartialRatio(a, b, cutoff)),
                actualAl is not { } x ? "none" : $"{R(x.Score)} {x.SrcStart} {x.SrcEnd} {x.DestStart} {x.DestEnd}",
                RapidFuzz.Osa(a, b).ToString(),
                (osaCutoff.ValueKind == JsonValueKind.Null ? RapidFuzz.Osa(a, b) : RapidFuzz.Osa(a, b, osaCutoff.GetInt32())).ToString());
            return (expected, actual, $"a={Show(a)} b={Show(b)} cutoff={R(cutoff)} osa_cutoff={osaCutoff}");
        });

    [Fact]
    public void RapidFuzzExtractMatchesOldCode()
        => Golden.AssertAll(Golden.Load("rapidfuzz.json").GetProperty("extract").EnumerateArray(), c =>
        {
            var query = Ints(c.GetProperty("query"));
            var props = c.GetProperty("choices").EnumerateObject().ToList();
            var choices = props.Select(p => Ints(p.Value)).ToList();
            double cutoff = c.GetProperty("cutoff").GetDouble();
            string expected = string.Join(" ", c.GetProperty("result").EnumerateArray().Select(r => $"{r[0].GetString()}:{R(r[1].GetDouble())}"));
            string actual = string.Join(" ", RapidFuzz.Extract(query, choices, cutoff).Select(r => $"{props[r.Index].Name}:{R(r.Score)}"));
            return (expected, actual, $"query={Show(query)} cutoff={R(cutoff)}");
        });

    [Theory]
    [InlineData("hotwords_demo.json")]
    public void HotwordsMatchOldCode(string file)
    {
        var golden = Golden.Load(file);
        var corrector = new PhonemeCorrector(PhonemeCorrector.ParseHotwordFile(golden.Str("hotwords")),
            golden.GetProperty("threshold").GetDouble(), golden.GetProperty("similar").GetDouble());

        static string Format(IEnumerable<(string, string, double)> items) =>
            string.Join("; ", items.Select(m => $"{m.Item1}->{m.Item2}@{R(m.Item3)}"));

        Golden.AssertAll(golden.GetProperty("cases").EnumerateArray(), c =>
        {
            static IEnumerable<(string, string, double)> Read(JsonElement list) =>
                list.EnumerateArray().Select(m => (m[0].GetString()!, m[1].GetString()!, m[2].GetDouble()));

            var expected = $"{c.Str("out")}\n      matches: {Format(Read(c.GetProperty("matches")))}\n      similars: {Format(Read(c.GetProperty("similars")))}";
            var r = corrector.Correct(c.Str("in"), 10);
            var actual = $"{r.Text}\n      matches: {Format(r.Matches.Select(m => (m.Original, m.Hotword, m.Score)))}\n      similars: {Format(r.Similars.Select(m => (m.Original, m.Hotword, m.Score)))}";
            return (expected, actual, c.Str("in"));
        });
    }

    [Fact]
    public void SettingsEntriesBehaveLikeHotTxt()
    {
        var golden = Golden.Load("hotwords_demo.json");
        var entries = PhonemeCorrector.ParseHotwordFile(golden.Str("hotwords")).Select(d => new CapsWriter.Core.Config.HotwordEntry
        {
            Word = d.Target,
            Aliases = d.Variants.Skip(1).ToList(),
            Blacklist = d.Blacklist.ToList(),
        }).ToList();
        var processor = new TextProcessor();
        processor.Update(new CapsWriter.Core.Config.HotwordSettings { Entries = entries, Rules = [] });
        Assert.True(processor.HotwordCount > 10);
        Golden.AssertAll(golden.GetProperty("cases").EnumerateArray(),
            c => (c.Str("out"), processor.Try(c.Str("in")).Hotwords.Text, c.Str("in")));

        processor.Update(new CapsWriter.Core.Config.HotwordSettings { Entries = [], Rules = [] });
        Assert.Equal(0, processor.HotwordCount);
    }

    [Fact]
    public void SmartSplitMatchesOldCode()
        => Golden.AssertAll(Golden.Load("smart_split.json").EnumerateArray(),
            c => (c.Str("out"), SmartSplit.Split(c.Str("in")), c.Str("in")));

    [Fact]
    public void SrtAndJsonMatchOldCode()
        => Golden.AssertAll(Golden.Load("srt.json").EnumerateArray(), c =>
        {
            var text = c.Str("text");
            double duration = c.GetProperty("duration").GetDouble();
            var tokens = CodePoints.From(text.Replace(" ", "")).Select(char.ConvertFromUtf32).ToList();
            var timestamps = Enumerable.Range(0, tokens.Count).Select(i => i * duration / tokens.Count).ToList();
            var words = tokens.Zip(timestamps, (t, ts) => (t.Replace("@", ""), ts)).ToList();
            var srt = SrtWriter.Generate(words, PyText.SplitLines(SmartSplit.Split(text)));
            return ($"{c.Str("json")}\n{c.Str("srt")}", $"{TranscriptJson.Serialize(timestamps, tokens)}\n{srt}", text);
        });

    [Fact]
    public void TokenSyncMatchesOldCode()
        => Golden.AssertAll(Golden.Load("token_sync.json").EnumerateArray(), c =>
        {
            static string Show(IEnumerable<string> tokens, IEnumerable<double> ts) =>
                string.Join(" ", tokens.Zip(ts, (t, s) => $"{t}@{R(s)}"));

            var tokens = c.GetProperty("tokens").EnumerateArray().Select(t => t.GetString()!).ToList();
            var timestamps = c.GetProperty("timestamps").EnumerateArray().Select(t => t.GetDouble()).ToList();
            var expected = Show(c.GetProperty("out_tokens").EnumerateArray().Select(t => t.GetString()!),
                c.GetProperty("out_timestamps").EnumerateArray().Select(t => t.GetDouble()));
            var (outTokens, outTs) = TokenSync.Sync(tokens, timestamps, c.Str("formatted"));
            return (expected, Show(outTokens, outTs), $"{string.Concat(tokens)} => {c.Str("formatted")}");
        });

    [Fact]
    public void FloatReprMatchesPython()
    {
        Assert.Equal("0.0", PyRepr.Float(0.0));
        Assert.Equal("1.0", PyRepr.Float(1.0));
        Assert.Equal("0.1", PyRepr.Float(0.1));
        Assert.Equal("1e-05", PyRepr.Float(0.00001));
        Assert.Equal("0.0001", PyRepr.Float(0.0001));
        Assert.Equal("1000000000000000.0", PyRepr.Float(1e15));
        Assert.Equal("1e+16", PyRepr.Float(1e16));
        Assert.Equal("1.5e+16", PyRepr.Float(1.5e16));
        Assert.Equal("-2.5", PyRepr.Float(-2.5));
        Assert.Equal("0.30000000000000004", PyRepr.Float(0.1 + 0.2));
    }

    [Fact]
    public void TimedeltaRoundingMatchesPython()
    {
        Assert.Equal(370000, PyTimedelta.Microseconds(0.37));
        Assert.Equal(1234500, PyTimedelta.Microseconds(1.2345));
        Assert.Equal(0, PyTimedelta.Microseconds(0.0000005));
        Assert.Equal(2, PyTimedelta.Microseconds(0.0000015));
    }

    [Fact]
    public void PythonRoundIsExact()
    {
        Assert.Equal(0.963, PyMath.Round(1 - 3.0 / 80, 3));
        Assert.Equal(0.938, PyMath.Round(0.9375, 3));
        Assert.Equal(2.67, PyMath.Round(2.675, 2));
        Assert.Equal(0.667, PyMath.Round(2.0 / 3, 3));
        Assert.Equal(-2.0, PyMath.Round(-2.5, 0));
    }

    [Fact]
    public void SplitLinesMatchesPython()
    {
        Assert.Equal(["a", "b", "", "c"], PyText.SplitLines("a\r\nb\n\rc"));
        Assert.Equal(["a"], PyText.SplitLines("a\n"));
        Assert.Empty(PyText.SplitLines(""));
        Assert.Equal([""], PyText.SplitLines("\n"));
        Assert.Equal(["x", "y"], PyText.SplitLines("x\u2028y"));
    }
}
