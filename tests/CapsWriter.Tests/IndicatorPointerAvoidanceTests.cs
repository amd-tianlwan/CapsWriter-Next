using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class IndicatorPointerAvoidanceTests
{
    private static readonly IndicatorArea Capsule = new(100, 200, 374, 108);
    private static readonly IndicatorArea Copy = new(346, 213, 80, 28);
    private static readonly IndicatorArea Dismiss = new(432, 213, 28, 28);

    private static bool Update(IndicatorPointerAvoidance avoidance, IndicatorPoint pointer,
        IndicatorVisualState state = IndicatorVisualState.Result, double dpiScale = 1) =>
        avoidance.Update(state, pointer, Capsule, Copy, Dismiss, dpiScale);

    private static IndicatorPointerAvoidance Avoiding()
    {
        var avoidance = new IndicatorPointerAvoidance();
        Assert.True(Update(avoidance, new(200, 260)));
        return avoidance;
    }

    [Theory]
    [InlineData(IndicatorVisualState.Hidden, false)]
    [InlineData(IndicatorVisualState.Recording, false)]
    [InlineData(IndicatorVisualState.Busy, false)]
    [InlineData(IndicatorVisualState.Result, true)]
    [InlineData(IndicatorVisualState.Copied, true)]
    [InlineData(IndicatorVisualState.Message, false)]
    public void OnlyFinishedDictationResultsAvoidThePointer(IndicatorVisualState state, bool expected)
    {
        var avoidance = new IndicatorPointerAvoidance();
        Assert.Equal(expected, Update(avoidance, new(200, 260), state));
        Assert.Equal(expected, avoidance.IsAvoiding);
    }

    [Theory]
    [InlineData(346, 213)]
    [InlineData(425, 240)]
    [InlineData(432, 213)]
    [InlineData(459, 240)]
    public void EnteringEitherButtonDirectlyKeepsTheBodyVisible(int x, int y)
    {
        var avoidance = new IndicatorPointerAvoidance();
        Assert.False(Update(avoidance, new(x, y)));
        Assert.False(avoidance.IsAvoiding);
    }

    [Theory]
    [InlineData(426, 220)]
    [InlineData(431, 220)]
    [InlineData(460, 220)]
    public void GapsAndPixelsBeyondTheButtonsBelongToTheBody(int x, int y)
        => Assert.True(Update(new IndicatorPointerAvoidance(), new(x, y)));

    [Theory]
    [InlineData(100, 200, true)]
    [InlineData(473, 307, true)]
    [InlineData(99, 200, false)]
    [InlineData(100, 199, false)]
    [InlineData(474, 200, false)]
    [InlineData(100, 308, false)]
    public void InitialBodyHitTestingIncludesLeftAndTopButExcludesRightAndBottom(int x, int y, bool expected)
        => Assert.Equal(expected, Update(new IndicatorPointerAvoidance(), new(x, y)));

    [Fact]
    public void MovingFromTheBodyOntoTheButtonsDoesNotRevealTheBody()
    {
        var avoidance = Avoiding();
        Assert.True(Update(avoidance, new(350, 220)));
        Assert.True(Update(avoidance, new(440, 220)));
        Assert.False(Update(avoidance, new(90, 260)));
        Assert.False(Update(avoidance, new(350, 220)));
    }

    [Theory]
    [InlineData(92, 260, true)]
    [InlineData(91, 260, false)]
    [InlineData(481, 260, true)]
    [InlineData(482, 260, false)]
    [InlineData(200, 192, true)]
    [InlineData(200, 191, false)]
    [InlineData(200, 315, true)]
    [InlineData(200, 316, false)]
    public void LeavingUsesTheOriginalBoundsWithAnEightPixelMarginAtNormalDpi(int x, int y, bool expected)
        => Assert.Equal(expected, Update(Avoiding(), new(x, y)));

    [Theory]
    [InlineData(1, 92, 91)]
    [InlineData(1.1, 91, 90)]
    [InlineData(1.25, 90, 89)]
    [InlineData(1.5, 88, 87)]
    [InlineData(2, 84, 83)]
    public void ExitHysteresisScalesFromDipAndRoundsOutward(double dpiScale, int insideX, int outsideX)
    {
        var avoidance = Avoiding();
        Assert.True(Update(avoidance, new(insideX, 260), dpiScale: dpiScale));
        Assert.False(Update(avoidance, new(outsideX, 260), dpiScale: dpiScale));
    }

    [Fact]
    public void NegativeMonitorCoordinatesUseTheSameBodyButtonsAndMargin()
    {
        var avoidance = new IndicatorPointerAvoidance();
        var bounds = new IndicatorArea(-1920, -300, 374, 108);
        var button = new IndicatorArea(-1674, -287, 80, 28);
        Assert.False(avoidance.Update(IndicatorVisualState.Copied, new(-1660, -280), bounds, button));
        Assert.True(avoidance.Update(IndicatorVisualState.Copied, new(-1850, -250), bounds, button));
        Assert.True(avoidance.Update(IndicatorVisualState.Copied, new(-1928, -250), bounds, button));
        Assert.False(avoidance.Update(IndicatorVisualState.Copied, new(-1929, -250), bounds, button));
    }

    [Fact]
    public void RectangleEndpointsDoNotOverflowAtThePhysicalCoordinateLimits()
    {
        var avoidance = new IndicatorPointerAvoidance();
        var bounds = new IndicatorArea(int.MaxValue - 2, int.MinValue, 10, 20);
        Assert.True(avoidance.Update(IndicatorVisualState.Result, new(int.MaxValue, int.MinValue + 1), bounds));
        Assert.True(avoidance.Update(IndicatorVisualState.Result, new(int.MaxValue - 10, int.MinValue), bounds));
        Assert.False(avoidance.Update(IndicatorVisualState.Result, new(int.MaxValue - 11, int.MinValue), bounds));
    }

    [Theory]
    [InlineData(IndicatorVisualState.Hidden)]
    [InlineData(IndicatorVisualState.Recording)]
    [InlineData(IndicatorVisualState.Busy)]
    [InlineData(IndicatorVisualState.Message)]
    public void OtherStatesClearAvoidanceBeforeTheNextResult(IndicatorVisualState state)
    {
        var avoidance = Avoiding();
        Assert.False(Update(avoidance, new(200, 260), state));
        Assert.False(avoidance.IsAvoiding);
        Assert.False(Update(avoidance, new(350, 220)));
    }

    [Theory]
    [InlineData(IndicatorVisualState.Result)]
    [InlineData(IndicatorVisualState.Copied)]
    public void ResetPreventsAnOldBodyHoverFromHidingANewPresentationOverAButton(IndicatorVisualState state)
    {
        var avoidance = Avoiding();
        avoidance.Reset();
        Assert.False(avoidance.IsAvoiding);
        Assert.False(Update(avoidance, new(350, 220), state));
        Assert.True(Update(avoidance, new(200, 260), state));
    }

    [Theory]
    [InlineData(0, 108)]
    [InlineData(374, 0)]
    [InlineData(-1, 108)]
    [InlineData(374, -1)]
    public void GeometryThatHasNotBeenLaidOutClearsAvoidance(int width, int height)
    {
        var avoidance = Avoiding();
        Assert.False(avoidance.Update(IndicatorVisualState.Result, new(200, 260), new(100, 200, width, height)));
        Assert.False(avoidance.IsAvoiding);
    }

    [Fact]
    public void AbsentOrEmptyButtonsDoNotExcludeAnyBodyPixels()
    {
        var avoidance = new IndicatorPointerAvoidance();
        Assert.True(avoidance.Update(IndicatorVisualState.Result, new(350, 220), Capsule));
        avoidance.Reset();
        Assert.True(avoidance.Update(IndicatorVisualState.Result, new(350, 220), Capsule,
            new(346, 213, 0, 28), new(432, 213, 28, 0)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void InvalidDpiIsRejected(double dpiScale)
        => Assert.Throws<ArgumentOutOfRangeException>(() => Update(new IndicatorPointerAvoidance(), new(200, 260), dpiScale: dpiScale));

    [Fact]
    public void RepeatedAvoidanceDoesNotExtendTheResultsThreeSecondDeadline()
    {
        var avoidance = new IndicatorPointerAvoidance();
        var dismissal = new IndicatorDismissal();
        dismissal.Begin(TimeSpan.Zero, 1);
        for (int elapsed = 0; elapsed < 3000; elapsed += IndicatorPointerAvoidance.PollMilliseconds)
            Update(avoidance, new(elapsed % 2 == 0 ? 200 : 350, 220));

        Assert.Equal(new IndicatorDismissalStep(IndicatorDismissalPhase.Fading, TimeSpan.FromMilliseconds(1)),
            dismissal.Check(TimeSpan.FromMilliseconds(2999), 1, IndicatorPresentation.FadeOutMilliseconds));
        Assert.Equal(IndicatorDismissalPhase.Hide,
            dismissal.Check(TimeSpan.FromSeconds(3), 1, IndicatorPresentation.FadeOutMilliseconds).Phase);
    }
}
