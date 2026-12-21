using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Input;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class SharedToggleHotkeyTests
{
    private sealed class Trigger : IDictationTrigger
    {
        public readonly List<EditRequest?> Requests = [];
        public int Finishes, Cancels;
        public void Begin(EditRequest? edit = null) => Requests.Add(edit);
        public void Finish() => Finishes++;
        public void Cancel() => Cancels++;
    }

    [Theory]
    [InlineData("alt_gr", 0xA5, false)]
    [InlineData("alt_gr", 0xA5, true)]
    [InlineData("ctrl+3", 0x33, false)]
    [InlineData("ctrl+3", 0x33, true)]
    public async Task RealKeyboardAndMouseHandlersShareOneRecordingAndKeepItsOriginalSelection(string key, int vk, bool mouseStarts)
    {
        double now = 0;
        int targetReads = 0;
        var target = new SelectionTarget(100);
        var trigger = new Trigger();
        using var service = new HotkeyService(trigger)
        {
            ReadSeconds = () => now,
            ReadModifiers = () => key.StartsWith("ctrl+") ? ModifierKeys.Ctrl : ModifierKeys.None,
            CaptureTarget = () => { targetReads++; return target; },
            ReadSelection = captured => Task.FromResult(new SelectedText { Text = "原来的选区", Window = captured.Window }),
            ReplayChord = _ => throw new InvalidOperationException("A toggle press must not be replayed"),
        };
        service.Configure(new HotkeySettings
        {
            Bindings = [new() { Key = key, Mode = HotkeyMode.Toggle }, new() { Key = "x2", Mode = HotkeyMode.Toggle }],
        });
        bool Send(bool mouse, bool down) => mouse ? service.OnMouse(2, down) : service.OnKey(vk, down);

        Assert.True(Send(mouseStarts, true));
        now = 0.05;
        Assert.True(Send(mouseStarts, false));
        Assert.True(service.IsRecording);
        target = new SelectionTarget(200);
        now = 2;
        Assert.True(Send(!mouseStarts, true));
        Assert.False(service.IsRecording);
        now = 2.05;
        Assert.True(Send(!mouseStarts, false));

        var request = Assert.Single(trigger.Requests);
        Assert.NotNull(request);
        Assert.Equal(1, targetReads);
        Assert.Equal(1, trigger.Finishes);
        Assert.Equal(0, trigger.Cancels);
        Assert.Equal((nint)100, (await request.Selection.WaitAsync(TimeSpan.FromSeconds(3))).Window);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQuickCrossDeviceStopCancelsItsDeferredSelectionRead(bool mouseStarts)
    {
        double now = 0;
        var trigger = new Trigger();
        using var service = new HotkeyService(trigger)
        {
            ReadSeconds = () => now,
            ReadModifiers = () => ModifierKeys.None,
            CaptureTarget = () => new SelectionTarget(100),
            ReadSelection = _ => throw new InvalidOperationException("A cancelled tap must not read the desktop"),
        };
        service.Configure(new HotkeySettings
        {
            ThresholdSeconds = 60,
            Bindings = [new() { Key = "alt_gr", Mode = HotkeyMode.Toggle }, new() { Key = "x2", Mode = HotkeyMode.Toggle }],
        });
        bool Send(bool mouse, bool down) => mouse ? service.OnMouse(2, down) : service.OnKey(0xA5, down);
        Send(mouseStarts, true);
        now = 0.05;
        Send(mouseStarts, false);
        now = 0.1;
        Assert.True(Send(!mouseStarts, true));
        now = 0.15;
        Send(!mouseStarts, false);
        Assert.False(service.IsRecording);
        Assert.Equal(1, trigger.Cancels);
        Assert.Equal(0, trigger.Finishes);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Assert.Single(trigger.Requests)!.Selection);
    }
}
