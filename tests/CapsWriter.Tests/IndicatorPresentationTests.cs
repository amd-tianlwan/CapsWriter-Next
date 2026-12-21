using CapsWriter.Core.Config;
using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class IndicatorPresentationTests
{
    [Fact]
    public void ARecordingStaysOnItsMonitorUntilTheNextRecordingOrRemoval()
    {
        var left = new IndicatorMonitor("left", new(-1920, 0, 1920, 1040));
        var right = new IndicatorMonitor("right", new(0, 0, 2560, 1400));
        var anchor = new IndicatorAnchor();
        Assert.Equal(left.Area, anchor.Select(left, [right, left], false));
        Assert.Equal(left.Area, anchor.Select(right, [right, left], false));
        var resized = left with { Area = new(-1920, 0, 1920, 1000) };
        Assert.Equal(resized.Area, anchor.Select(right, [right, resized], false));
        Assert.Equal(right.Area, anchor.Select(right, [right, resized], true));
        Assert.Equal(resized.Area, anchor.Select(resized, [resized], false));
        Assert.Equal(right.Area, anchor.Select(right, [], false));
        Assert.Equal(right, anchor.Current);
    }

    [Theory]
    [InlineData(0, 0, 1920, 1040, 400, 80, IndicatorPosition.BottomCenter, 760, 886)]
    [InlineData(-2560, -200, 2560, 1400, 400, 80, IndicatorPosition.TopCenter, -1480, -84)]
    [InlineData(100, 50, 300, 100, 500, 150, IndicatorPosition.BottomCenter, 100, 50)]
    [InlineData(0, 0, 50, 10, 10, 10, IndicatorPosition.TopCenter, 20, 0)]
    public void PlacementUsesPhysicalWorkAreaAndClampsOversizeWindows(int left, int top, int width, int height,
        int pillWidth, int pillHeight, IndicatorPosition position, int x, int y)
        => Assert.Equal(new IndicatorPoint(x, y), IndicatorLayout.Place(new(left, top, width, height), pillWidth, pillHeight, position));

    [Fact]
    public void ChangingWidthKeepsTheCenterAndBottomAnchor()
    {
        var area = new IndicatorArea(-1920, 0, 1920, 1040);
        var a = IndicatorLayout.Place(area, 200, 80, IndicatorPosition.BottomCenter);
        var b = IndicatorLayout.Place(area, 800, 80, IndicatorPosition.BottomCenter);
        Assert.Equal(a.X + 100, b.X + 400);
        Assert.Equal(a.Y, b.Y);
    }

    [Theory]
    [InlineData(0, 1, 1, 1)]
    [InlineData(1, 0, 1, 1)]
    [InlineData(1, 1, -1, 1)]
    [InlineData(1, 1, 1, -1)]
    public void InvalidGeometryIsRejected(int width, int height, int pillWidth, int pillHeight)
        => Assert.Throws<ArgumentOutOfRangeException>(() => IndicatorLayout.Place(new(0, 0, width, height), pillWidth, pillHeight, IndicatorPosition.BottomCenter));

    [Theory]
    [InlineData(true, 220, 220, 220)]
    [InlineData(false, 0, 0, 0)]
    public void SystemAnimationPreferenceControlsEveryDuration(bool enabled, int appearance, int content, int width)
    {
        var state = new IndicatorPresentation();
        var first = state.Change(IndicatorVisualState.Recording, enabled);
        Assert.True(first.Appearing);
        Assert.False(first.Crossfade);
        Assert.False(first.PreserveSpinner);
        Assert.Equal(appearance, first.AppearanceMilliseconds);
        Assert.Equal(content, first.ContentMilliseconds);
        Assert.Equal(width, first.WidthMilliseconds);
        var second = state.Change(IndicatorVisualState.Busy, enabled);
        Assert.False(second.Appearing);
        Assert.Equal(enabled, second.Crossfade);
        Assert.False(state.IsCurrent(first.Generation));
        Assert.True(state.IsCurrent(second.Generation));
    }

    [Fact]
    public void BusyToBusyPreservesSpinnerButOtherStatesDoNot()
    {
        var state = new IndicatorPresentation();
        state.Change(IndicatorVisualState.Busy, true);
        Assert.True(state.Change(IndicatorVisualState.Busy, true).PreserveSpinner);
        Assert.False(state.Change(IndicatorVisualState.Result, true).PreserveSpinner);
        Assert.False(state.Change(IndicatorVisualState.Copied, true).PreserveSpinner);
        Assert.False(state.Change(IndicatorVisualState.Message, true).PreserveSpinner);
        Assert.False(state.Change(IndicatorVisualState.Hidden, true).Crossfade);
    }

    [Fact]
    public void HideInvalidatesAllPendingAnimationsAndNextRecordingAppearsAgain()
    {
        var state = new IndicatorPresentation();
        var fading = state.Change(IndicatorVisualState.Result, true);
        state.Hide();
        Assert.Equal(IndicatorVisualState.Hidden, state.State);
        Assert.False(state.IsCurrent(fading.Generation));
        var recording = state.Change(IndicatorVisualState.Recording, true);
        Assert.True(recording.Appearing);
        Assert.True(state.IsCurrent(recording.Generation));
        Assert.Equal(220, IndicatorPresentation.FadeOutMilliseconds);
    }

    [Fact]
    public void AStaleCompletionCannotAssignOpacityBeforeItsGenerationCheck()
    {
        var state = new IndicatorPresentation();
        var result = state.Change(IndicatorVisualState.Result, true);
        var recording = state.Change(IndicatorVisualState.Recording, true);
        double opacity = 1;
        int hides = 0;
        Assert.False(state.ApplyIfCurrent(result.Generation, () => { opacity = 0; hides++; }));
        Assert.Equal(1, opacity);
        Assert.Equal(0, hides);
        Assert.True(state.ApplyIfCurrent(recording.Generation, () => opacity = 0.5));
        Assert.Equal(0.5, opacity);
        state.Hide();
        Assert.False(state.ApplyIfCurrent(recording.Generation, () => opacity = 0));
        Assert.Equal(0.5, opacity);
    }

    [Theory]
    [InlineData(IndicatorVisualState.Hidden, false)]
    [InlineData(IndicatorVisualState.Recording, false)]
    [InlineData(IndicatorVisualState.Busy, false)]
    [InlineData(IndicatorVisualState.Result, true)]
    [InlineData(IndicatorVisualState.Copied, true)]
    [InlineData(IndicatorVisualState.Message, true)]
    public void DelayedHideTimersCannotFadeRecordingOrBusyStates(IndicatorVisualState state, bool expected)
    {
        var presentation = new IndicatorPresentation();
        presentation.Change(state, true);
        Assert.Equal(expected, presentation.CanFadeOut);
    }
}
