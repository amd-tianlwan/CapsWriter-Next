using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class RecordingDisplayStateTests
{
    private const long First = 1;
    private const long Second = 2;

    [Fact]
    public void AnEarlierResultCannotReplaceTheNewestRecordingAfterRelease()
    {
        var state = new RecordingDisplayState();
        state.Begin(First);
        state.Finish(First);
        state.Begin(Second);
        state.Finish(Second);

        Assert.False(state.CanDisplay(First));
        Assert.True(state.CanDisplay(Second));
        Assert.False(state.CanDisplay(First));
    }

    [Fact]
    public void FinishingAnEarlierRecordingDoesNotStopTheCurrentRecording()
    {
        var state = new RecordingDisplayState();
        state.Begin(First);
        state.Begin(Second);

        Assert.False(state.Finish(First));
        Assert.True(state.IsRecording);
        Assert.False(state.CanDisplay(First));
        Assert.False(state.CanDisplay(Second));

        Assert.True(state.Finish(Second));
        Assert.True(state.CanDisplay(Second));
    }

    [Fact]
    public void CancellingTheNewestRecordingDoesNotBringBackAnEarlierResult()
    {
        var state = new RecordingDisplayState();
        state.Begin(First);
        state.Finish(First);
        state.Begin(Second);
        state.Cancel();

        Assert.False(state.IsRecording);
        Assert.False(state.CanDisplay(First));
    }

    [Fact]
    public void AResultWithoutTheCurrentRecordingIdentityCannotBeDisplayed()
    {
        var state = new RecordingDisplayState();
        state.Begin(Second);
        state.Finish(Second);

        Assert.False(state.CanDisplay(0));
        Assert.True(state.CanDisplay(Second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletionAndFinishedCanArriveInEitherOrder(bool completionFirst)
    {
        var state = new RecordingDisplayState();
        state.Begin(First);
        if (completionFirst)
            state.Complete(First);

        Assert.True(state.Finish(First));
        Assert.Equal(completionFirst ? 0 : 1, state.Pending);
        if (!completionFirst)
            state.Complete(First);

        Assert.Equal(0, state.Pending);
        Assert.True(state.CanDisplay(First));
    }

    [Fact]
    public void DuplicateCompletionAndFinishCannotCreateMorePendingWork()
    {
        var state = new RecordingDisplayState();
        state.Begin(First);
        Assert.True(state.Finish(First));
        state.Complete(First);
        state.Complete(First);

        Assert.False(state.Finish(First));
        Assert.Equal(0, state.Pending);
        Assert.True(state.CanDisplay(First));
    }

    [Fact]
    public void ACancelledRecordingCannotBecomePendingAfterALateFinish()
    {
        var state = new RecordingDisplayState();
        state.Begin(First);
        state.Cancel();

        Assert.False(state.Finish(First));
        state.Complete(First);
        Assert.Equal(0, state.Pending);
        Assert.False(state.IsRecording);
    }

    [Fact]
    public void CompletingAnOlderRecordingDoesNotClearTheNewestPendingResult()
    {
        var state = new RecordingDisplayState();
        state.Begin(First);
        state.Finish(First);
        state.Begin(Second);
        state.Finish(Second);
        Assert.Equal(2, state.Pending);

        state.Complete(First);
        Assert.Equal(1, state.Pending);
        Assert.False(state.CanDisplay(First));

        state.Complete(Second);
        Assert.Equal(0, state.Pending);
        Assert.True(state.CanDisplay(Second));
    }
}
