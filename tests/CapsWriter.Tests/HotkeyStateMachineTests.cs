using CapsWriter.Core.Config;
using CapsWriter.Core.Input;

namespace CapsWriter.Tests;

/// <summary>
/// The hotkey logic for every way a key gets pressed: hold and toggle, short and long presses, key repeat, double
/// taps, a release that never arrives, two hotkeys, settings saved during a dictation, and random press sequences.
/// </summary>
public class HotkeyStateMachineTests
{
    private sealed class Harness : IHotkeyActions
    {
        public double Time;
        public readonly List<(string Action, double At)> Calls = [];
        public readonly List<string> Messages = [];
        private readonly List<(double Due, Action Action)> _timers = [];
        public readonly HotkeyStateMachine Machine;

        public Harness(params HotkeyRule[] rules)
        {
            Machine = new HotkeyStateMachine(() => Time, (delay, action) => _timers.Add((Time + delay.TotalSeconds, action)), this)
            {
                Log = Messages.Add,
            };
            Machine.SetRules(rules, 0.3);
        }

        public List<string> Log => Calls.Select(c => c.Action).ToList();

        public double At(string action) => Calls.Single(c => c.Action == action).At;

        /// <summary>Moves the clock, running due timers at their own time.</summary>
        public void Advance(double to)
        {
            if (to < Time - 1e-9)
                throw new ArgumentException($"events must come in order: {to} is before {Time}");
            while (_timers.Where(t => t.Due <= to).OrderBy(t => t.Due).FirstOrDefault() is { Action: not null } next)
            {
                _timers.Remove(next);
                Time = Math.Max(Time, next.Due);
                next.Action();
            }
            Time = Math.Max(Time, to);
        }

        public bool Down(string key, double at, ModifierKeys mods = ModifierKeys.None)
        {
            Advance(at);
            return Machine.OnKey(key, KeyAction.Down, mods);
        }

        public bool Up(string key, double at, ModifierKeys mods = ModifierKeys.None)
        {
            Advance(at);
            return Machine.OnKey(key, KeyAction.Up, mods);
        }

        /// <summary>
        /// A press held for <paramref name="held"/> seconds with key repeat like a real keyboard (first repeat after
        /// 0.5 s, then every 33 ms). Returns how many of its events were blocked and how many there were.
        /// </summary>
        public (int Blocked, int Events) Press(string key, double at, double held, bool repeat = true, bool release = true)
        {
            int blocked = 0, events = 0;
            void Count(bool b)
            {
                events++;
                if (b)
                    blocked++;
            }
            Count(Down(key, at));
            if (repeat)
            {
                for (double t = at + 0.5; t < at + held; t += 0.033)
                    Count(Down(key, t));
            }
            if (release)
                Count(Up(key, at + held));
            return (blocked, events);
        }

        public void Launch(int rule) => Calls.Add(($"launch{rule}", Time));
        public void Finish(int rule) => Calls.Add(($"finish{rule}", Time));
        public void Cancel(int rule) => Calls.Add(($"cancel{rule}", Time));
        public void Reemit(int rule) => Calls.Add(($"reemit{rule}", Time));
        public void RestoreToggleKey(int rule) => Calls.Add(($"restore{rule}", Time));
    }

    private static HotkeyRule Rule(string key, HotkeyMode mode = HotkeyMode.Hold, bool suppress = true) =>
        new(KeyChord.Parse(key)!, mode, suppress);

    private static HotkeyRule Toggle(string key = "alt_gr", bool suppress = true) => Rule(key, HotkeyMode.Toggle, suppress);

    // ------------------------------------------------------------------ hold to talk

    [Fact]
    public void HoldRecordsUntilRelease()
    {
        var h = new Harness(Rule("alt_gr"));
        Assert.True(h.Down("alt_gr", 0));
        Assert.True(h.Down("alt_gr", 0.1));
        Assert.True(h.Down("alt_gr", 0.2));
        Assert.True(h.Up("alt_gr", 1.5));
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    [Fact]
    public void HoldWithKeyRepeatRecordsOnce()
    {
        var h = new Harness(Rule("alt_gr"));
        var (blocked, events) = h.Press("alt_gr", 0, 6);
        Assert.Equal(events, blocked);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.Equal(6, h.At("finish0"), 3);
        Assert.DoesNotContain(h.Messages, m => m.Contains("missed"));
    }

    [Fact]
    public void ShortHoldCancelsAndResendsSuppressedKey()
    {
        var h = new Harness(Rule("alt_gr"), Rule("f8", suppress: false));
        h.Down("alt_gr", 0);
        h.Up("alt_gr", 0.2);
        Assert.False(h.Down("f8", 1));
        Assert.False(h.Up("f8", 1.1));
        Assert.Equal(["launch0", "cancel0", "reemit0", "launch1", "cancel1"], h.Log);
    }

    [Fact]
    public void UnsuppressedCapsLockIsRestoredAfterDictation()
    {
        var h = new Harness(Rule("caps_lock", suppress: false));
        Assert.False(h.Down("caps_lock", 0));
        Assert.False(h.Up("caps_lock", 2));
        Assert.Equal(["launch0", "finish0", "restore0"], h.Log);
    }

    [Fact]
    public void HoldTapsInARowAreEachCancelled()
    {
        var h = new Harness(Rule("x2"));
        h.Press("x2", 0, 0.1, repeat: false);
        h.Press("x2", 0.2, 0.1, repeat: false);
        h.Press("x2", 0.4, 0.1, repeat: false);
        Assert.Equal(["launch0", "cancel0", "reemit0", "launch0", "cancel0", "reemit0", "launch0", "cancel0", "reemit0"], h.Log);
        Assert.False(h.Machine.IsRecording);
    }

    [Fact]
    public void HoldReleaseThatNeverArrivedFinishesOnTheNextPress()
    {
        var h = new Harness(Rule("x2"));
        h.Down("x2", 0);
        // The release went to an elevated window the hook cannot see.
        Assert.True(h.Down("x2", 20));
        Assert.Equal(["launch0", "finish0", "launch0"], h.Log);
        Assert.Contains(h.Messages, m => m.Contains("missed"));
        h.Up("x2", 25);
        Assert.Equal(["launch0", "finish0", "launch0", "finish0"], h.Log);
    }

    [Fact]
    public void HeldMouseButtonWithoutRepeatIsNotAMissedRelease()
    {
        var h = new Harness(Rule("x2"));
        h.Press("x2", 0, 30, repeat: false);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.Equal(30, h.At("finish0"), 3);
    }

    // ------------------------------------------------------------------ toggle with a suppressed key (the usual setup)

    [Theory]
    [InlineData("f9")]
    [InlineData("x2")]
    public void ToggleTapStartsAndSecondTapFinishes(string key)
    {
        var h = new Harness(Toggle(key));
        h.Down(key, 0);
        h.Up(key, 0.1);
        h.Advance(3);
        h.Down(key, 5);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.Equal(5, h.At("finish0"), 3);
        h.Up(key, 5.1);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.False(h.Machine.IsRecording);
    }

    [Fact]
    public void ToggleMouseIgnoresKeyboardReleaseAndRapidRestartTaps()
    {
        var h = new Harness(Rule("alt_gr"), Toggle("x2"));
        h.Press("x2", 0, 0.05, repeat: false);
        h.Press("alt_gr", 1, 0.5, repeat: false);
        Assert.Equal(["launch1"], h.Log);
        Assert.True(h.Machine.IsRecording);
        h.Press("x2", 2, 0.05, repeat: false);
        h.Press("x2", 2.1, 0.05, repeat: false);
        Assert.Equal(["launch1", "finish1"], h.Log);
        Assert.False(h.Machine.IsRecording);
        h.Press("alt_gr", 3, 1, repeat: false);
        Assert.Equal(["launch1", "finish1", "launch0", "finish0"], h.Log);
    }

    [Theory]
    [InlineData(0.05)]
    [InlineData(0.2)]
    [InlineData(0.25)]
    [InlineData(0.35)]
    [InlineData(0.6)]
    [InlineData(1.0)]
    [InlineData(4.0)]
    public void ToggleStopPressFinishesHoweverLongItIsHeld(double held)
    {
        var h = new Harness(Toggle());
        h.Press("alt_gr", 0, 0.1);
        var (blocked, events) = h.Press("alt_gr", 50, held);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.Equal(50, h.At("finish0"), 3);
        Assert.Equal(events, blocked);
        Assert.False(h.Machine.IsRecording);
    }

    [Theory]
    [InlineData(0.25)]
    [InlineData(0.35)]
    [InlineData(1.0)]
    [InlineData(5.0)]
    public void ToggleStartPressHeldLongKeepsRecording(double held)
    {
        var h = new Harness(Toggle());
        var (blocked, events) = h.Press("alt_gr", 0, held);
        Assert.Equal(events, blocked);
        Assert.Equal(["launch0"], h.Log);
        Assert.True(h.Machine.IsRecording);
        h.Press("alt_gr", 20, 0.1);
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    [Fact]
    public void ToggleDoubleAndTripleTapAtTheEndFinishOnce()
    {
        // Taps right after the one that finished are part of it, not the start of a second, empty dictation.
        var h = new Harness(Toggle());
        h.Press("alt_gr", 0, 0.1);
        var stop = h.Press("alt_gr", 53.7, 0.06);
        var second = h.Press("alt_gr", 53.83, 0.05);
        var third = h.Press("alt_gr", 53.96, 0.05);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.False(h.Machine.IsRecording);
        Assert.Equal(stop.Events + second.Events + third.Events, stop.Blocked + second.Blocked + third.Blocked);
        Assert.Equal(2, h.Messages.Count(m => m.Contains("double tap")));
    }

    [Fact]
    public void TogglePressAfterTheGuardStartsTheNextDictation()
    {
        var h = new Harness(Toggle());
        h.Press("alt_gr", 0, 0.1);
        h.Press("alt_gr", 10, 0.1);
        h.Press("alt_gr", 10 + HotkeyStateMachine.RestartGuardSeconds + 0.05, 0.1);
        Assert.Equal(["launch0", "finish0", "launch0"], h.Log);
        Assert.True(h.Machine.IsRecording);
    }

    [Fact]
    public void ToggleDoubleTapAtTheStartCancels()
    {
        var h = new Harness(Toggle());
        h.Press("alt_gr", 0, 0.08);
        h.Press("alt_gr", 0.16, 0.08);
        Assert.Equal(["launch0", "cancel0"], h.Log);
        // A third tap is still part of the same burst; a press a moment later starts normally.
        h.Press("alt_gr", 0.32, 0.08);
        Assert.Equal(["launch0", "cancel0"], h.Log);
        h.Press("alt_gr", 1.5, 0.08);
        Assert.Equal(["launch0", "cancel0", "launch0"], h.Log);
    }

    [Fact]
    public void ToggleReleaseThatNeverArrivedDoesNotSwallowTheStopPress()
    {
        var h = new Harness(Toggle());
        h.Down("alt_gr", 0);
        // No release (secure desktop, elevated window); a later press must still stop the recording.
        Assert.True(h.Down("alt_gr", 30));
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.True(h.Up("alt_gr", 30.1));
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.Contains(h.Messages, m => m.Contains("missed"));
    }

    [Fact]
    public void ToggleKeyRepeatIsNeitherAPressNorAMissedRelease()
    {
        var h = new Harness(Toggle());
        h.Press("alt_gr", 0, 3);
        h.Press("alt_gr", 10, 3);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.DoesNotContain(h.Messages, m => m.Contains("missed"));
    }

    [Fact]
    public void ToggleLogsWhatEachPressDid()
    {
        var h = new Harness(Toggle());
        h.Press("alt_gr", 0, 0.1);
        h.Press("alt_gr", 12.5, 0.1);
        h.Press("alt_gr", 12.7, 0.1);
        Assert.Equal(
        [
            "Hotkey alt_gr: recording",
            "Hotkey alt_gr: pressed again after 12.50 s, finished",
            "Hotkey alt_gr: pressed 0.20 s after finishing, ignored (double tap)",
        ], h.Messages);
    }

    // ------------------------------------------------------------------ toggle with a key that keeps its normal use

    [Fact]
    public void UnsuppressedToggleTapsWorkAndPassThrough()
    {
        var h = new Harness(Toggle("f9", suppress: false));
        Assert.False(h.Down("f9", 0));
        Assert.False(h.Up("f9", 0.1));
        Assert.False(h.Down("f9", 5));
        Assert.False(h.Up("f9", 5.1));
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.Equal(5.1, h.At("finish0"), 3);
    }

    [Fact]
    public void UnsuppressedToggleFirstPressHeldLongIsNormalUse()
    {
        var h = new Harness(Toggle("f9", suppress: false));
        h.Down("f9", 0);
        h.Advance(0.25);
        h.Up("f9", 1);
        Assert.Equal(["launch0", "cancel0"], h.Log);
        Assert.False(h.Machine.IsRecording);
    }

    [Fact]
    public void UnsuppressedToggleSecondPressHeldLongIsNormalUse()
    {
        var h = new Harness(Toggle("f9", suppress: false));
        h.Down("f9", 0);
        h.Up("f9", 0.1);
        h.Down("f9", 2);
        h.Advance(2.3);
        h.Up("f9", 3);
        Assert.True(h.Machine.IsRecording);
        h.Down("f9", 4);
        h.Up("f9", 4.05);
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    // ------------------------------------------------------------------ two hotkeys

    [Fact]
    public void SecondHotkeyPassesThroughWhileRecording()
    {
        var h = new Harness(Rule("alt_gr"), Rule("x2"));
        h.Down("alt_gr", 0);
        Assert.False(h.Down("x2", 0.5));
        Assert.False(h.Up("x2", 0.6));
        h.Up("alt_gr", 1);
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    [Fact]
    public void ToggleKeyAndMouseButtonDoNotDisturbEachOther()
    {
        // The user's setup: right Alt toggles, the forward side button is hold to talk.
        var h = new Harness(Toggle(), Rule("x2"));
        h.Press("alt_gr", 0, 0.1);
        Assert.False(h.Down("x2", 3));
        Assert.False(h.Up("x2", 4));
        h.Press("alt_gr", 8, 0.5);
        Assert.Equal(["launch0", "finish0"], h.Log);

        Assert.True(h.Down("x2", 12));
        var (blocked, _) = h.Press("alt_gr", 13, 0.1);
        Assert.Equal(0, blocked);
        Assert.True(h.Up("x2", 15));
        Assert.Equal(["launch0", "finish0", "launch1", "finish1"], h.Log);
        h.Press("alt_gr", 16, 0.1);
        Assert.Equal(["launch0", "finish0", "launch1", "finish1", "launch0"], h.Log);
    }

    // ------------------------------------------------------------------ dictation and edit on the same key

    [Theory]
    [InlineData("alt_gr", "x2")]
    [InlineData("x2", "alt_gr")]
    public void ToggleKeyboardAndMouseCanFinishEachOthersRecording(string starter, string stopper)
    {
        var h = new Harness(Toggle(starter), Toggle(stopper));
        h.Press(starter, 0, 0.05, repeat: false);
        var (blocked, events) = h.Press(stopper, 2, 2, repeat: stopper == "alt_gr");
        Assert.Equal(events, blocked);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.Equal(2, h.At("finish0"), 3);
        Assert.False(h.Machine.IsRecording);
    }

    [Theory]
    [InlineData("alt_gr", "x2")]
    [InlineData("x2", "alt_gr")]
    public void ReleasingTheStartingDeviceAfterACrossDeviceStopDoesNothing(string starter, string stopper)
    {
        var h = new Harness(Toggle(starter), Toggle(stopper));
        Assert.True(h.Down(starter, 0));
        Assert.True(h.Down(stopper, 1));
        Assert.True(h.Up(starter, 1.1));
        Assert.True(h.Up(stopper, 1.2));
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.False(h.Machine.IsRecording);
    }

    [Theory]
    [InlineData("alt_gr", "x2")]
    [InlineData("x2", "alt_gr")]
    public void ASharedToggleStopGuardsBothDevicesAgainstRapidRestart(string starter, string stopper)
    {
        var h = new Harness(Toggle(starter), Toggle(stopper));
        h.Press(starter, 0, 0.05, repeat: false);
        h.Press(stopper, 2, 0.05, repeat: false);
        h.Press(starter, 2.1, 0.05, repeat: false);
        h.Press(stopper, 2.2, 0.05, repeat: false);
        Assert.Equal(["launch0", "finish0"], h.Log);
        h.Press(stopper, 2.5, 0.05, repeat: false);
        h.Press(starter, 3, 0.05, repeat: false);
        Assert.Equal(["launch0", "finish0", "launch1", "finish1"], h.Log);
    }

    [Theory]
    [InlineData("alt_gr", "x2")]
    [InlineData("x2", "alt_gr")]
    public void AQuickCrossDeviceStopCancelsOnlyTheOriginalRecording(string starter, string stopper)
    {
        var h = new Harness(Toggle(starter), Toggle(stopper));
        h.Press(starter, 0, 0.05, repeat: false);
        h.Press(stopper, 0.1, 0.05, repeat: false);
        h.Press(starter, 0.2, 0.05, repeat: false);
        Assert.Equal(["launch0", "cancel0"], h.Log);
        Assert.False(h.Machine.IsRecording);
    }

    [Theory]
    [InlineData("alt_gr", "x2", 0.05)]
    [InlineData("x2", "alt_gr", 0.05)]
    [InlineData("alt_gr", "x2", 1.0)]
    [InlineData("x2", "alt_gr", 1.0)]
    public void AnUnsuppressedCrossDeviceStopRequiresAShortPress(string starter, string stopper, double held)
    {
        var h = new Harness(Toggle(starter), Toggle(stopper, suppress: false));
        h.Press(starter, 0, 0.05, repeat: false);
        var (blocked, _) = h.Press(stopper, 2, held, repeat: false);
        Assert.Equal(0, blocked);
        if (held > 0.3)
        {
            Assert.Equal(["launch0"], h.Log);
            Assert.True(h.Machine.IsRecording);
            h.Press(stopper, 4, 0.05, repeat: false);
        }
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.False(h.Machine.IsRecording);
    }

    [Fact]
    public void ADelayedCrossDeviceReleaseCannotStopANewerRecording()
    {
        HotkeyRule[] rules = [Toggle("alt_gr"), Toggle("x2", suppress: false)];
        var h = new Harness(rules);
        h.Machine.SetRules(rules, 3);
        h.Press("alt_gr", 0, 0.05, repeat: false);
        h.Down("x2", 4);
        h.Press("alt_gr", 4.1, 0.05, repeat: false);
        h.Press("alt_gr", 4.6, 0.05, repeat: false);
        h.Up("x2", 4.8);
        Assert.Equal(["launch0", "finish0", "launch0"], h.Log);
        Assert.True(h.Machine.IsRecording);
        h.Press("alt_gr", 8, 0.05, repeat: false);
        Assert.Equal(["launch0", "finish0", "launch0", "finish0"], h.Log);
    }

    [Fact]
    public void ToggleBindingsForDifferentActionsDoNotShareARecording()
    {
        var h = new Harness(Toggle(), Edit("x2"));
        h.Press("alt_gr", 0, 0.05, repeat: false);
        var (blocked, _) = h.Press("x2", 1, 0.05, repeat: false);
        Assert.Equal(0, blocked);
        Assert.Equal(["launch0"], h.Log);
        h.Press("alt_gr", 2, 0.05, repeat: false);
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    private static HotkeyRule Edit(string key = "shift+alt_gr", HotkeyMode mode = HotkeyMode.Toggle) =>
        new(KeyChord.Parse(key)!, mode, true, HotkeyAction.Edit);

    [Fact]
    public void ShiftWithTheDictationKeyStartsAnEditThatTheKeyAloneStops()
    {
        var h = new Harness(Toggle(), Edit());
        Assert.True(h.Down("alt_gr", 0, ModifierKeys.Shift));
        Assert.True(h.Up("alt_gr", 0.1));
        // Right Alt alone belongs to the dictation rule, but the edit is recording with that key: it stops the edit.
        Assert.True(h.Down("alt_gr", 4));
        Assert.True(h.Up("alt_gr", 4.1));
        Assert.Equal(["launch1", "finish1"], h.Log);
        h.Press("alt_gr", 8, 0.1);
        Assert.Equal(["launch1", "finish1", "launch0"], h.Log);
    }

    [Fact]
    public void ShiftWithTheKeyStopsADictationToo()
    {
        var h = new Harness(Toggle(), Edit());
        h.Press("alt_gr", 0, 0.1);
        Assert.True(h.Down("alt_gr", 3, ModifierKeys.Shift));
        h.Up("alt_gr", 3.1);
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    [Fact]
    public void ADoubleTapThatStopsAnEditDoesNotStartADictation()
    {
        var h = new Harness(Toggle(), Edit());
        Assert.True(h.Down("alt_gr", 0, ModifierKeys.Shift));
        h.Up("alt_gr", 0.1);
        h.Press("alt_gr", 5, 0.06);
        h.Press("alt_gr", 5.15, 0.05);
        Assert.Equal(["launch1", "finish1"], h.Log);
        Assert.False(h.Machine.IsRecording);
    }

    [Fact]
    public void HoldEditFinishesWhenTheKeyIsReleasedAfterShift()
    {
        var h = new Harness(Rule("alt_gr"), Edit(mode: HotkeyMode.Hold));
        Assert.True(h.Down("alt_gr", 0, ModifierKeys.Shift));
        Assert.True(h.Down("alt_gr", 0.6));
        Assert.True(h.Up("alt_gr", 2));
        Assert.Equal(["launch1", "finish1"], h.Log);
        // A short Shift + right Alt is a tap: cancelled and re-sent.
        h.Down("alt_gr", 5, ModifierKeys.Shift);
        h.Up("alt_gr", 5.1, ModifierKeys.Shift);
        Assert.Equal(["launch1", "finish1", "launch1", "cancel1", "reemit1"], h.Log);
    }

    [Fact]
    public void RemoteStartDictatesEvenWhenAnEditRuleComesFirst()
    {
        var h = new Harness(Edit(), Toggle());
        h.Machine.ExternalStart();
        h.Machine.ExternalStop();
        Assert.Equal(["launch1", "finish1"], h.Log);
    }

    // ------------------------------------------------------------------ settings saved during a dictation

    [Fact]
    public void SavingOtherSettingsKeepsTheDictationGoing()
    {
        var h = new Harness(Toggle(), Rule("x2"));
        h.Press("alt_gr", 0, 0.1);
        // The glossary learner or the settings window saved config.json: same hotkeys.
        h.Machine.SetRules([Toggle(), Rule("x2")], 0.3);
        Assert.True(h.Machine.IsRecording);
        h.Press("alt_gr", 30, 0.1);
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    [Fact]
    public void ChangingTheHotkeysFinishesTheDictation()
    {
        var h = new Harness(Toggle());
        h.Press("alt_gr", 0, 0.1);
        h.Machine.SetRules([Toggle("f9")], 0.3);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.False(h.Down("alt_gr", 5));
        h.Press("f9", 6, 0.1);
        Assert.Equal(["launch0", "finish0", "launch0"], h.Log);
    }

    [Fact]
    public void AStartFromBeforeARuleChangeIsNotCancelledLater()
    {
        var h = new Harness(Toggle("f9", suppress: false));
        h.Down("f9", 0);
        h.Machine.SetRules([Toggle("f10", suppress: false)], 0.3);
        h.Advance(1);
        h.Up("f9", 1);
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    // ------------------------------------------------------------------ combinations and remote control

    [Fact]
    public void ComboNeedsItsModifiers()
    {
        var h = new Harness(Rule("ctrl+space"));
        Assert.False(h.Down("space", 0));
        Assert.False(h.Up("space", 0.1));
        Assert.True(h.Down("space", 1, ModifierKeys.Ctrl));
        Assert.True(h.Up("space", 2, ModifierKeys.None));
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    [Fact]
    public void ToggleComboStartsAndStops()
    {
        var h = new Harness(Rule("ctrl+space", HotkeyMode.Toggle));
        Assert.True(h.Down("space", 0, ModifierKeys.Ctrl));
        Assert.True(h.Up("space", 0.1, ModifierKeys.Ctrl));
        Assert.False(h.Down("space", 2));
        Assert.False(h.Up("space", 2.1));
        Assert.True(h.Down("space", 5, ModifierKeys.Ctrl));
        Assert.True(h.Up("space", 5.5));
        Assert.Equal(["launch0", "finish0"], h.Log);
    }

    [Fact]
    public void ExternalStartAndStop()
    {
        var h = new Harness(Rule("alt_gr"));
        h.Machine.ExternalStart();
        h.Machine.ExternalStart();
        h.Machine.ExternalStop();
        var none = new Harness();
        none.Machine.ExternalStart();
        none.Machine.ExternalStop();
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.Equal(["launch-1", "finish-1"], none.Log);
    }

    [Fact]
    public void ToggleKeyStopsARemoteStart()
    {
        var h = new Harness(Toggle());
        h.Machine.ExternalStart();
        h.Press("alt_gr", 5, 0.1);
        Assert.Equal(["launch0", "finish0"], h.Log);
        Assert.False(h.Machine.IsRecording);
    }

    // ------------------------------------------------------------------ random press sequences

    private sealed record PressPlan(double Down, double Held, bool Repeat, bool LoseRelease);

    /// <summary>Realistic presses: gaps from a double tap to a long dictation, taps to long holds, sometimes a lost release.</summary>
    private static List<PressPlan> RandomPresses(int seed, int count)
    {
        var random = new Random(seed);
        var presses = new List<PressPlan>();
        double t = 1;
        for (int i = 0; i < count; i++)
        {
            double held = random.Next(4) switch
            {
                0 => 0.03 + random.NextDouble() * 0.1,
                1 => 0.1 + random.NextDouble() * 0.2,
                2 => 0.3 + random.NextDouble() * 0.7,
                _ => 1 + random.NextDouble() * 3,
            };
            bool lose = random.Next(12) == 0;
            presses.Add(new PressPlan(t, held, random.Next(5) > 0, lose));
            double gap = random.Next(4) switch
            {
                0 => 0.05 + random.NextDouble() * 0.4,
                1 => 0.4 + random.NextDouble(),
                2 => 2 + random.NextDouble() * 10,
                _ => 10 + random.NextDouble() * 60,
            };
            // After a lost release the key is silent until the next press, which comes later than any key repeat.
            t += held + (lose ? Math.Max(gap, HotkeyStateMachine.MissedReleaseSeconds + 0.1) : gap);
        }
        return presses;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomToggleSequencesFollowTheRules(int seed)
    {
        var h = new Harness(Toggle());
        var expected = new List<string>();
        bool recording = false;
        double start = 0, lastFinish = double.NegativeInfinity;
        int blocked = 0, events = 0;
        foreach (var p in RandomPresses(seed, 60))
        {
            // Reference model: a press stops a recording (cancel when too short to hold speech), is ignored right after a
            // finish, and otherwise starts one. Nothing depends on how long the key is held.
            if (recording)
            {
                expected.Add(p.Down - start < 0.3 ? "cancel0" : "finish0");
                recording = false;
                lastFinish = p.Down;
            }
            else if (p.Down - lastFinish >= HotkeyStateMachine.RestartGuardSeconds)
            {
                expected.Add("launch0");
                recording = true;
                start = p.Down;
            }
            var (b, e) = h.Press("alt_gr", p.Down, p.Held, p.Repeat, release: !p.LoseRelease);
            blocked += b;
            events += e;
            Assert.Equal(expected, h.Log);
            Assert.Equal(recording, h.Machine.IsRecording);
        }
        Assert.Equal(events, blocked);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomHoldSequencesFollowTheRules(int seed)
    {
        var h = new Harness(Rule("alt_gr"));
        var expected = new List<string>();
        bool held = false;
        foreach (var p in RandomPresses(seed, 60))
        {
            // A release that never arrived is handled when the next press comes.
            if (held)
                expected.Add("finish0");
            expected.Add("launch0");
            h.Press("alt_gr", p.Down, p.Held, p.Repeat, release: !p.LoseRelease);
            held = p.LoseRelease;
            if (!held)
                expected.AddRange(p.Held < 0.3 ? ["cancel0", "reemit0"] : ["finish0"]);
            Assert.Equal(expected, h.Log);
            Assert.Equal(held, h.Machine.IsRecording);
        }
    }

    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 40).Select(s => new object[] { s });

    [Fact]
    public void KeyNamesMatchOldConfig()
    {
        Assert.Equal("alt_gr", KeyNames.FromVk(0xA5));
        Assert.Equal(0xA5, KeyNames.ToVk(KeyChord.Parse("alt_r")!.Key));
        Assert.Equal("caps_lock", KeyChord.Parse("CapsLock")!.Key);
        Assert.Equal("ctrl+shift+f8", KeyChord.Parse("Shift+Ctrl+F8")!.ToString());
        Assert.True(KeyChord.Parse("x2")!.IsMouse);
        Assert.Equal("右 Alt", KeyChord.Parse("alt_gr")!.DisplayName);
        Assert.False(KeyChord.TryParse("hyper+q", out _));
    }
}
