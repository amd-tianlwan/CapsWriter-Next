using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Input;

namespace CapsWriter.Tests;

public sealed class HotkeyCaptureTests
{
    private sealed class Trigger : IDictationTrigger
    {
        public int Begins;
        public void Begin(EditRequest? edit = null) => Begins++;
        public void Finish() { }
        public void Cancel() { }
    }

    private static HotkeyService Service(Trigger? trigger = null) => new(trigger ?? new Trigger())
    {
        // Suppressed modifier presses never reach Windows' asynchronous key state.
        ReadModifiers = () => ModifierKeys.None,
    };

    public static IEnumerable<object[]> Combinations()
    {
        yield return [new[] { 0xA2 }, "ctrl+3"];
        yield return [new[] { 0xA3 }, "ctrl+3"];
        yield return [new[] { 0xA0 }, "shift+3"];
        yield return [new[] { 0xA1 }, "shift+3"];
        yield return [new[] { 0xA4 }, "alt+3"];
        yield return [new[] { 0xA5 }, "alt+3"];
        yield return [new[] { 0x5B }, "win+3"];
        yield return [new[] { 0x5C }, "win+3"];
        yield return [new[] { 0xA2, 0xA0, 0xA4, 0x5B }, "ctrl+shift+alt+win+3"];
    }

    [Theory]
    [MemberData(nameof(Combinations))]
    public async Task SuppressedModifiersAreRecordedWithTheMainKey(int[] modifiers, string expected)
    {
        using var service = Service();
        var captured = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => captured.SetResult(chord));
        foreach (int vk in modifiers)
            Assert.True(service.OnKey(vk, true));
        Assert.True(service.OnKey(0x33, true));
        Assert.Equal(expected, (await captured.Task.WaitAsync(TimeSpan.FromSeconds(2)))!.ToString());
    }

    [Fact]
    public async Task AModifierAlreadyHeldBeforeCaptureIsIncluded()
    {
        using var service = Service();
        service.ReadModifiers = () => ModifierKeys.Ctrl;
        var captured = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => captured.SetResult(chord));
        service.OnKey(0x33, true);
        Assert.Equal("ctrl+3", (await captured.Task.WaitAsync(TimeSpan.FromSeconds(2)))!.ToString());
    }

    [Fact]
    public async Task ReleasingOneSideKeepsTheOtherModifierHeld()
    {
        using var service = Service();
        var captured = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => captured.SetResult(chord));
        service.OnKey(0xA2, true);
        service.OnKey(0xA3, true);
        service.OnKey(0xA3, false);
        service.OnKey(0x33, true);
        Assert.Equal("ctrl+3", (await captured.Task.WaitAsync(TimeSpan.FromSeconds(2)))!.ToString());
    }

    [Theory]
    [InlineData(0xA3, "ctrl_r")]
    [InlineData(0xA5, "alt_gr")]
    public async Task AModifierPressedAloneStillRecordsOnRelease(int vk, string expected)
    {
        using var service = Service();
        var captured = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => captured.SetResult(chord));
        Assert.True(service.OnKey(vk, true));
        Assert.False(captured.Task.IsCompleted);
        Assert.True(service.OnKey(vk, false));
        Assert.Equal(expected, (await captured.Task.WaitAsync(TimeSpan.FromSeconds(2)))!.ToString());
    }

    [Fact]
    public async Task CapturedKeyRepeatsAndReleasesCannotStartDictation()
    {
        var trigger = new Trigger();
        using var service = Service(trigger);
        var captured = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => captured.SetResult(chord));
        service.OnKey(0x33, true);
        var chord = await captured.Task.WaitAsync(TimeSpan.FromSeconds(2));
        service.Configure(new HotkeySettings { Bindings = [new() { Key = chord!.ToString(), Mode = HotkeyMode.Toggle, Suppress = true }] });

        Assert.True(service.OnKey(0x33, true));
        Assert.True(service.OnKey(0x33, false));
        Assert.Equal(0, trigger.Begins);
        Assert.True(service.OnKey(0x33, true));
        Assert.Equal(1, trigger.Begins);
    }

    [Fact]
    public async Task AMissedCapturedReleaseDoesNotBlockFutureHotkeyPresses()
    {
        double now = 0;
        var trigger = new Trigger();
        using var service = Service(trigger);
        service.ReadSeconds = () => now;
        var captured = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => captured.SetResult(chord));
        service.OnKey(0x33, true);
        await captured.Task.WaitAsync(TimeSpan.FromSeconds(2));
        service.Configure(new HotkeySettings { Bindings = [new() { Key = "3", Mode = HotkeyMode.Toggle, Suppress = true }] });

        now = HotkeyStateMachine.MissedReleaseSeconds + 0.1;
        Assert.True(service.OnKey(0x33, true));
        Assert.Equal(1, trigger.Begins);
    }

    [Fact]
    public async Task CancellingClearsModifiersBeforeTheNextCapture()
    {
        using var service = Service();
        var cancelled = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => cancelled.SetResult(chord));
        service.OnKey(0xA2, true);
        service.OnKey(0x1B, true);
        Assert.Null(await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(service.OnKey(0xA2, false));
        Assert.True(service.OnKey(0x1B, false));

        var captured = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => captured.SetResult(chord));
        service.OnKey(0x33, true);
        Assert.Equal("3", (await captured.Task.WaitAsync(TimeSpan.FromSeconds(2)))!.ToString());
    }
}
