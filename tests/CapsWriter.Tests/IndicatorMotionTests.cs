using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class IndicatorMotionTests
{
    [Fact]
    public void RetargetingKeepsBothPositionAndVelocityContinuous()
    {
        var motion = new IndicatorMotion(200);
        motion.MoveTo(600);
        motion.Advance(TimeSpan.FromMilliseconds(60));
        double position = motion.Value, velocity = motion.Velocity;
        motion.MoveTo(170);
        Assert.Equal(position, motion.Value);
        Assert.Equal(velocity, motion.Velocity);
        motion.Advance(TimeSpan.FromMilliseconds(1));
        Assert.InRange(Math.Abs(motion.Value - position), 0, 6);
        motion.Advance(TimeSpan.FromSeconds(1));
        Assert.True(motion.IsSettled);
        Assert.Equal(170, motion.Value);
    }

    [Fact]
    public void WidthDoesNotDependOnDisplayRefreshRate()
    {
        var sixty = new IndicatorMotion(200);
        var oneTwenty = new IndicatorMotion(200);
        sixty.MoveTo(600);
        oneTwenty.MoveTo(600);
        for (int i = 0; i < 6; i++) sixty.Advance(TimeSpan.FromSeconds(1d / 60));
        for (int i = 0; i < 12; i++) oneTwenty.Advance(TimeSpan.FromSeconds(1d / 120));
        Assert.Equal(sixty.Value, oneTwenty.Value, 3);
        Assert.InRange(sixty.Value, 200, 600);
        sixty.Snap(170);
        Assert.Equal(170, sixty.Value);
        Assert.Equal(0, sixty.Velocity);
    }

    [Fact]
    public void PausedRenderingSettlesWithoutOvershooting()
    {
        var motion = new IndicatorMotion(800);
        motion.MoveTo(170);
        Assert.Equal(170, motion.Advance(TimeSpan.FromSeconds(5)));
        Assert.True(motion.IsSettled);
    }

    [Fact]
    public void BothDimensionsFinishAtTheChosenDurationAndRepeatedTargetsDoNotRestartThem()
    {
        var width = new IndicatorMotion(196);
        var height = new IndicatorMotion(44);
        width.MoveTo(374);
        height.MoveTo(108);
        width.Advance(TimeSpan.FromMilliseconds(100));
        height.Advance(TimeSpan.FromMilliseconds(100));
        Assert.InRange(width.Value, 196, 374);
        Assert.InRange(height.Value, 44, 108);
        width.MoveTo(374);
        height.MoveTo(108);
        width.Advance(TimeSpan.FromMilliseconds(120));
        height.Advance(TimeSpan.FromMilliseconds(120));
        Assert.Equal(374, width.Value);
        Assert.Equal(108, height.Value);
        Assert.True(width.IsSettled && height.IsSettled);
    }
}
