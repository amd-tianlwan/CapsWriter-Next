using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Input;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class HotkeySuspensionTests
{
    private sealed class Trigger : IDictationTrigger
    {
        public int Begins, Finishes, Cancels;
        public EditRequest? Edit;
        public void Begin(EditRequest? edit = null) { Begins++; Edit = edit; }
        public void Finish() => Finishes++;
        public void Cancel() => Cancels++;
    }

    [Fact]
    public async Task SuspendingCancelsTheCurrentRecordingAndAbandonsItsSelectionRead()
    {
        var trigger = new Trigger();
        using var service = new HotkeyService(trigger)
        {
            ReadModifiers = () => ModifierKeys.None,
            CaptureTarget = () => new SelectionTarget(100),
            ReadSelection = _ => throw new InvalidOperationException("A paused recording must not inspect the desktop"),
        };
        service.Configure(new HotkeySettings { ThresholdSeconds = 60, Bindings = [new() { Key = "f8" }] });
        Assert.True(service.OnKey(0x77, true));
        using var suspension = service.Suspend();
        Assert.Equal(1, trigger.Cancels);
        Assert.Equal(0, trigger.Finishes);
        Assert.False(service.IsRecording);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => trigger.Edit!.Selection);
        Assert.False(service.OnKey(0x77, true));
        service.ExternalStart();
        Assert.Equal(1, trigger.Begins);
    }

    [Fact]
    public void NestedSuspensionsRestoreOnlyTheLatestSettingsAfterTheLastLease()
    {
        var trigger = new Trigger();
        using var service = new HotkeyService(trigger) { ReadModifiers = () => ModifierKeys.None };
        service.Configure(new HotkeySettings { Bindings = [new() { Key = "f8" }] });
        var outer = service.Suspend();
        var inner = service.Suspend();
        service.Configure(new HotkeySettings { Bindings = [new() { Key = "f9" }] });
        outer.Dispose();
        outer.Dispose();
        Assert.False(service.OnKey(0x78, true));
        service.ExternalStart();
        Assert.Equal(0, trigger.Begins);
        inner.Dispose();
        Assert.False(service.OnKey(0x77, true));
        Assert.True(service.OnKey(0x78, true));
        Assert.Equal(1, trigger.Begins);
    }

    [Fact]
    public void SuspendingRemoteRecordingCancelsItAndRemoteStartResumesAfterward()
    {
        var trigger = new Trigger();
        using var service = new HotkeyService(trigger);
        service.Configure(new HotkeySettings());
        service.ExternalStart();
        var lease = service.Suspend();
        Assert.Equal(1, trigger.Cancels);
        Assert.Equal(0, trigger.Finishes);
        service.ExternalStart();
        Assert.Equal(1, trigger.Begins);
        lease.Dispose();
        service.ExternalStart();
        Assert.Equal(2, trigger.Begins);
    }

    [Fact]
    public async Task ShortcutCaptureRemainsAvailableDuringSuspension()
    {
        using var service = new HotkeyService(new Trigger()) { ReadModifiers = () => ModifierKeys.None };
        service.Configure(new HotkeySettings());
        using var lease = service.Suspend();
        var captured = new TaskCompletionSource<KeyChord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeginCapture(chord => captured.TrySetResult(chord));
        Assert.True(service.OnKey(0x77, true));
        Assert.Equal(KeyChord.Parse("f8"), await captured.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(service.OnKey(0x77, false));
    }
}
