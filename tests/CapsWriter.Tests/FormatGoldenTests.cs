using CapsWriter.Core.Text;

namespace CapsWriter.Tests;

public class FormatGoldenTests
{
    [Fact]
    public void ChineseItnMatchesOldCode()
        => Golden.AssertAll(Golden.Load("itn.json").EnumerateArray(),
            c => (c.Str("out"), ChineseItn.Convert(c.Str("in")), c.Str("in")));

    [Fact]
    public void SpacingMatchesOldCode()
        => Golden.AssertAll(Golden.Load("space.json").EnumerateArray(),
            c => (c.Str("out"), SpaceAdjuster.Adjust(c.Str("in")), c.Str("in")));

    [Fact]
    public void ServerFormattingMatchesExamples()
        => Golden.AssertAll(Golden.Load("format.json").EnumerateArray(),
            c => (c.Str("out"), TextFormatter.Format(c.Str("in")), c.Str("in")));

    [Fact]
    public void SegmentMergeMatchesOldCode()
        => Golden.AssertAll(Golden.Load("merge.json").EnumerateArray(),
            c => (c.Str("out"), TextMerger.Merge(c.Str("prev"), c.Str("new")), $"prev={c.Str("prev")} | new={c.Str("new")}"));

    [Fact]
    public void ItnExamples()
    {
        Assert.Equal("15~16个", ChineseItn.Convert("十五六个"));
        Assert.Equal("192.168.1.1", ChineseItn.Convert("幺九二点幺六八点幺点幺"));
        Assert.Equal("一个", ChineseItn.Convert("一个"));
        Assert.Equal("十有八九", ChineseItn.Convert("十有八九"));
    }
}
