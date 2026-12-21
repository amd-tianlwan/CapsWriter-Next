using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Input;
using Event = CapsWriter.Platform.Input.InputSender.ReplayEvent;

namespace CapsWriter.Tests;

public sealed class HotkeyReplayTests
{
    private sealed class Trigger : IDictationTrigger
    {
        public int Begins, Cancels;
        public void Begin(EditRequest? edit = null) => Begins++;
        public void Finish() { }
        public void Cancel() => Cancels++;
    }

    [Fact]
    public void CtrlThreeIsReplayedWithCtrlEvenWhenTheUserAlreadyReleasedIt()
    {
        Assert.Equal(new Event[]
        {
            new(0xA2, false), new(0x33, false), new(0x33, true), new(0xA2, true),
        }, InputSender.PlanReplay(KeyChord.Parse("ctrl+3")!, ModifierKeys.None));
    }

    [Fact]
    public void ReplayingDoesNotReleaseModifiersTheUserStillHolds()
    {
        Assert.Equal(new Event[]
        {
            new(0x33, false), new(0x33, true),
        }, InputSender.PlanReplay(KeyChord.Parse("ctrl+3")!, ModifierKeys.Ctrl));
    }

    [Fact]
    public void OnlyMissingModifiersArePressedAndReleased()
    {
        Assert.Equal(new Event[]
        {
            new(0xA0, false), new(0xA4, false), new(0x5B, false),
            new(0x33, false), new(0x33, true),
            new(0x5B, true), new(0xA4, true), new(0xA0, true),
        }, InputSender.PlanReplay(KeyChord.Parse("ctrl+shift+alt+win+3")!, ModifierKeys.Ctrl));
    }

    [Fact]
    public void AnUnmodifiedKeyDoesNotChangeHeldModifiers()
    {
        Assert.Equal(new Event[]
        {
            new(0x77, false), new(0x77, true),
        }, InputSender.PlanReplay(KeyChord.Parse("f8")!, ModifierKeys.Ctrl | ModifierKeys.Shift));
    }

    [Theory]
    [InlineData("ctrl+x1", 1)]
    [InlineData("ctrl+x2", 2)]
    public void MouseBindingsReplayTheirModifiersAroundTheClick(string chord, int button)
    {
        Assert.Equal(new Event[]
        {
            new(0xA2, false), new(button, false, true), new(button, true, true), new(0xA2, true),
        }, InputSender.PlanReplay(KeyChord.Parse(chord)!, ModifierKeys.None));
    }

    [Theory]
    [InlineData("ctrl+3")]
    [InlineData("shift+f8")]
    [InlineData("ctrl+x2")]
    public async Task ServicePassesTheCompleteConfiguredChordToTheReplaySender(string binding)
    {
        var sent = new TaskCompletionSource<KeyChord>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new HotkeyService(new Trigger())
        {
            ReplayChord = chord => sent.SetResult(chord),
        };
        service.Configure(new HotkeySettings { Bindings = [new() { Key = binding, Mode = HotkeyMode.Hold, Suppress = true }] });

        ((IHotkeyActions)service).Reemit(0);

        Assert.Equal(KeyChord.Parse(binding), await sent.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task AShortCtrlThreePressStillReplaysCtrlAfterItsPhysicalRelease()
    {
        var trigger = new Trigger();
        var held = ModifierKeys.Ctrl;
        var sent = new TaskCompletionSource<KeyChord>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new HotkeyService(trigger)
        {
            ReadModifiers = () => held,
            ReplayChord = chord => sent.SetResult(chord),
        };
        service.Configure(new HotkeySettings
        {
            ThresholdSeconds = 60,
            Bindings = [new() { Key = "ctrl+3", Mode = HotkeyMode.Hold, Suppress = true }],
        });

        Assert.True(service.OnKey(0x33, true));
        held = ModifierKeys.None;
        Assert.True(service.OnKey(0x33, false));

        Assert.Equal(KeyChord.Parse("ctrl+3"), await sent.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, trigger.Begins);
        Assert.Equal(1, trigger.Cancels);
    }
}
