using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class IndicatorDismissalTests
{
    [Theory]
    [InlineData(0, IndicatorDismissalPhase.Waiting, 2780)]
    [InlineData(2779, IndicatorDismissalPhase.Waiting, 1)]
    [InlineData(2780, IndicatorDismissalPhase.Fading, 220)]
    [InlineData(2900, IndicatorDismissalPhase.Fading, 100)]
    [InlineData(2999, IndicatorDismissalPhase.Fading, 1)]
    [InlineData(3000, IndicatorDismissalPhase.Hide, 0)]
    [InlineData(5000, IndicatorDismissalPhase.Hide, 0)]
    public void FadeAndLateTicksShareTheThreeSecondDeadline(int elapsed, IndicatorDismissalPhase phase, int remaining)
    {
        var dismissal = new IndicatorDismissal();
        dismissal.Begin(TimeSpan.FromSeconds(10), 7);
        Assert.Equal(new IndicatorDismissalStep(phase, TimeSpan.FromMilliseconds(remaining)),
            dismissal.Check(TimeSpan.FromMilliseconds(10_000 + elapsed), 7, IndicatorPresentation.FadeOutMilliseconds));
    }

    [Fact]
    public void ReducedMotionHidesAtTheSameDeadlineWithoutFading()
    {
        var dismissal = new IndicatorDismissal();
        dismissal.Begin(TimeSpan.Zero, 1);
        Assert.Equal(new IndicatorDismissalStep(IndicatorDismissalPhase.Waiting, TimeSpan.FromMilliseconds(1)),
            dismissal.Check(TimeSpan.FromMilliseconds(2999), 1, 0));
        Assert.Equal(IndicatorDismissalPhase.Hide, dismissal.Check(TimeSpan.FromSeconds(3), 1, 0).Phase);
    }

    [Fact]
    public void CheckingTheDeadlineRepeatedlyDoesNotRestartIt()
    {
        var dismissal = new IndicatorDismissal();
        dismissal.Begin(TimeSpan.Zero, 1);
        for (int i = 0; i < 30; i++)
            dismissal.Check(TimeSpan.FromMilliseconds(i * 100), 1, 220);
        Assert.Equal(IndicatorDismissalPhase.Hide, dismissal.Check(TimeSpan.FromSeconds(3), 1, 220).Phase);
    }

    [Fact]
    public void OldResultsCannotDismissANewerPresentation()
    {
        var dismissal = new IndicatorDismissal();
        dismissal.Begin(TimeSpan.Zero, 1);
        Assert.Equal(IndicatorDismissalPhase.None, dismissal.Check(TimeSpan.FromSeconds(3), 2, 220).Phase);
        dismissal.Begin(TimeSpan.FromSeconds(2), 2);
        Assert.Equal(IndicatorDismissalPhase.None, dismissal.Check(TimeSpan.FromSeconds(4), 1, 220).Phase);
        Assert.Equal(IndicatorDismissalPhase.Waiting, dismissal.Check(TimeSpan.FromSeconds(4), 2, 220).Phase);
        Assert.Equal(IndicatorDismissalPhase.Hide, dismissal.Check(TimeSpan.FromSeconds(5), 2, 220).Phase);
    }

    [Fact]
    public void RecordingBusyAndHiddenStatesCancelThePreviousDeadline()
    {
        var dismissal = new IndicatorDismissal();
        dismissal.Begin(TimeSpan.Zero, 1);
        dismissal.Cancel();
        Assert.Equal(IndicatorDismissalPhase.None, dismissal.Check(TimeSpan.FromSeconds(10), 1, 220).Phase);
    }
}
