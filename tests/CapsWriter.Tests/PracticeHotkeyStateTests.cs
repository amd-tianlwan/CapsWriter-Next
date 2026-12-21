using CapsWriter.Core.Config;
using CapsWriter.Platform.Practice;
using Source = CapsWriter.Platform.Practice.PracticeHotkeyState.Source;
using Transition = CapsWriter.Platform.Practice.PracticeHotkeyState.Transition;

namespace CapsWriter.Tests;

public sealed class PracticeHotkeyStateTests
{
    [Theory]
    [InlineData(Source.Keyboard)]
    [InlineData(Source.Mouse)]
    public void HoldEndsOnReleaseAndToggleEndsOnTheNextPress(Source source)
    {
        var state = new PracticeHotkeyState();
        Assert.Equal(Transition.Start, state.Press(source, HotkeyMode.Hold));
        Assert.Equal(Transition.None, state.Press(source, HotkeyMode.Hold));
        Assert.Equal(Transition.Finish, state.Release(source));
        Assert.Equal(Transition.None, state.Release(source));
        Assert.Equal(Transition.Start, state.Press(source, HotkeyMode.Toggle));
        int request = state.Request;
        Assert.Equal(Transition.None, state.Release(source));
        Assert.True(state.IsCurrent(request));
        Assert.Equal(Transition.Finish, state.Press(source, HotkeyMode.Toggle));
        Assert.Equal(Transition.None, state.Release(source));
        Assert.False(state.IsCurrent(request));
    }

    [Theory]
    [InlineData(Source.Keyboard, HotkeyMode.Hold, HotkeyMode.Toggle)]
    [InlineData(Source.Keyboard, HotkeyMode.Toggle, HotkeyMode.Hold)]
    [InlineData(Source.Mouse, HotkeyMode.Hold, HotkeyMode.Toggle)]
    [InlineData(Source.Mouse, HotkeyMode.Toggle, HotkeyMode.Hold)]
    public void MixedModesCannotFinishOrTakeOverEachOthersPendingRecording(Source owner, HotkeyMode mode, HotkeyMode otherMode)
    {
        var other = owner == Source.Mouse ? Source.Keyboard : Source.Mouse;
        var state = new PracticeHotkeyState();
        Assert.Equal(Transition.Start, state.Press(owner, mode));
        int request = state.Request;
        Assert.Equal(Transition.None, state.Press(other, otherMode));
        Assert.Equal(Transition.None, state.Release(other));
        Assert.True(state.IsCurrent(request));
        Assert.Equal(mode == HotkeyMode.Hold ? Transition.Finish : Transition.None, state.Release(owner));
        if (mode == HotkeyMode.Toggle)
            Assert.Equal(Transition.Finish, state.Press(owner, mode));
    }

    [Theory]
    [InlineData(Source.Keyboard)]
    [InlineData(Source.Mouse)]
    public async Task ToggleInputsCanFinishEachOthersPendingStartWithoutLateCapture(Source starter)
    {
        var stopper = starter == Source.Mouse ? Source.Keyboard : Source.Mouse;
        var state = new PracticeHotkeyState();
        var gate = new PracticeStartGate();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        Assert.Equal(Transition.Start, state.Press(starter, HotkeyMode.Toggle));
        int request = state.Request;
        var pending = gate.TryStartAsync(() => ready.Task, () => state.IsCurrent(request), () => starts++);
        Assert.Equal(Transition.None, state.Release(starter));
        Assert.Equal(Transition.Finish, state.Press(stopper, HotkeyMode.Toggle));
        gate.Cancel();
        Assert.Equal(Transition.None, state.Release(stopper));
        ready.SetResult(true);
        Assert.False(await pending);
        Assert.Equal(0, starts);
        Assert.Equal(Transition.Start, state.Press(stopper, HotkeyMode.Toggle));
    }

    [Theory]
    [InlineData(Source.Keyboard)]
    [InlineData(Source.Mouse)]
    public void ToggleInputsCanFinishEachOtherBeforeTheStartingInputIsReleased(Source starter)
    {
        var stopper = starter == Source.Mouse ? Source.Keyboard : Source.Mouse;
        var state = new PracticeHotkeyState();
        Assert.Equal(Transition.Start, state.Press(starter, HotkeyMode.Toggle));
        Assert.Equal(Transition.Finish, state.Press(stopper, HotkeyMode.Toggle));
        Assert.Equal(Transition.None, state.Press(stopper, HotkeyMode.Toggle));
        Assert.Equal(Transition.None, state.Release(starter));
        Assert.Equal(Transition.None, state.Release(stopper));
    }

    [Theory]
    [InlineData(HotkeyMode.Hold)]
    [InlineData(HotkeyMode.Toggle)]
    public async Task EndingAnInputDuringLoadingPreventsALateStart(HotkeyMode mode)
    {
        var state = new PracticeHotkeyState();
        var gate = new PracticeStartGate();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(Transition.Start, state.Press(Source.Mouse, mode));
        int request = state.Request;
        int starts = 0;
        var pending = gate.TryStartAsync(() => ready.Task, () => state.IsCurrent(request), () => starts++);
        var released = state.Release(Source.Mouse);
        Assert.Equal(Transition.Finish, mode == HotkeyMode.Hold ? released : state.Press(Source.Mouse, mode));
        gate.Cancel();
        ready.SetResult(true);
        Assert.False(await pending);
        Assert.Equal(0, starts);
    }

    [Fact]
    public void AStaleLoadCannotClearANewerInputAndResetAllowsTheNextPress()
    {
        var state = new PracticeHotkeyState();
        state.Press(Source.Mouse, HotkeyMode.Hold);
        int stale = state.Request;
        state.Release(Source.Mouse);
        Assert.Equal(Transition.Start, state.Press(Source.Keyboard, HotkeyMode.Toggle));
        int current = state.Request;
        state.Complete(stale);
        Assert.True(state.IsCurrent(current));
        state.Reset();
        Assert.False(state.IsCurrent(current));
        Assert.Equal(Transition.Start, state.Press(Source.Keyboard, HotkeyMode.Hold));
    }
}
