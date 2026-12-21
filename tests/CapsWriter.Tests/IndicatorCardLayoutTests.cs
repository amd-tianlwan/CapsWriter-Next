using CapsWriter.Core.Config;
using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class IndicatorCardLayoutTests
{
    [Theory]
    [InlineData(false, 1000, 196, 44)]
    [InlineData(true, 1000, 374, 108)]
    [InlineData(false, 150, 150, 44)]
    [InlineData(true, 250, 250, 108)]
    [InlineData(true, 0, 1, 108)]
    public void CardSizesStayCompactOrTwoLineAndRespectTheAvailableWidth(bool expanded, double available, double width, double height)
        => Assert.Equal(new IndicatorCardSize(width, height), IndicatorCardLayout.Size(expanded, available));

    [Theory]
    [InlineData(0, 22)]
    [InlineData(44, 22)]
    [InlineData(76, 23.5)]
    [InlineData(108, 25)]
    [InlineData(200, 25)]
    public void CornersInterpolateContinuouslyAndClampDuringInterruptedMotion(double height, double expected)
        => Assert.Equal(expected, IndicatorCardLayout.CornerRadius(height));

    [Theory]
    [InlineData(IndicatorPosition.BottomCenter)]
    [InlineData(IndicatorPosition.TopCenter)]
    public void ExpandingKeepsTheScreenAnchorAndHorizontalCenter(IndicatorPosition position)
    {
        var area = new IndicatorArea(-1920, 0, 1920, 1040);
        var compact = IndicatorCardLayout.Size(false);
        var result = IndicatorCardLayout.Size(true);
        int margin = (int)(IndicatorCardLayout.Inset * 2);
        var a = IndicatorLayout.Place(area, (int)compact.Width + margin, (int)compact.Height + margin, position);
        var b = IndicatorLayout.Place(area, (int)result.Width + margin, (int)result.Height + margin, position);
        Assert.Equal(a.X + ((int)compact.Width + margin) / 2, b.X + ((int)result.Width + margin) / 2);
        if (position == IndicatorPosition.BottomCenter)
            Assert.Equal(a.Y + (int)compact.Height + margin, b.Y + (int)result.Height + margin);
        else
            Assert.Equal(a.Y, b.Y);
    }
}
