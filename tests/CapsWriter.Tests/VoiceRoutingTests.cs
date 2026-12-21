using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Input;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class VoiceRoutingTests
{
    private sealed class Trigger : IDictationTrigger
    {
        public EditRequest? Request;
        public int Begins, Finishes, Cancels;
        public void Begin(EditRequest? edit = null) { Request = edit; Begins++; }
        public void Finish() => Finishes++;
        public void Cancel() => Cancels++;
    }

    public static IEnumerable<object[]> LocalModes()
    {
        foreach (var key in new[] { "alt_gr", "f8", "x2" })
        foreach (var mode in Enum.GetValues<HotkeyMode>())
        foreach (var status in Enum.GetValues<SelectionStatus>())
            yield return [key, mode, status];
    }

    [Theory]
    [MemberData(nameof(LocalModes))]
    public async Task EveryLocalBindingCapturesTheTargetAndCarriesItsSelection(string key, HotkeyMode mode, SelectionStatus status)
    {
        var trigger = new Trigger();
        var target = new SelectionTarget(100, 101);
        SelectionTarget seen = default;
        int reads = 0;
        using var service = new HotkeyService(trigger)
        {
            CaptureTarget = () => target,
            ReadSelection = t =>
            {
                seen = t;
                reads++;
                return Task.FromResult(status switch
                {
                    SelectionStatus.Selected => new SelectedText { Text = "原文", Window = t.Window },
                    SelectionStatus.None => SelectedText.None(""),
                    _ => SelectedText.Unknown("无法判断选区"),
                });
            },
        };
        service.Configure(new HotkeySettings { ThresholdSeconds = 0.02, Bindings = [new() { Key = key, Mode = mode }] });
        ((IHotkeyActions)service).Launch(0);
        Assert.Equal(1, trigger.Begins);
        Assert.Equal(0, reads);
        target = new(200, 201);
        var result = await trigger.Request!.Selection.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new SelectionTarget(100, 101), seen);
        Assert.Equal(status, result.Status);
        Assert.Equal(1, reads);
        ((IHotkeyActions)service).Finish(0);
        Assert.Equal(1, trigger.Finishes);
    }

    [Theory]
    [InlineData(HotkeyMode.Hold)]
    [InlineData(HotkeyMode.Toggle)]
    public async Task ATapCancelsTheDeferredSelectionRead(HotkeyMode mode)
    {
        var trigger = new Trigger();
        int reads = 0;
        using var service = new HotkeyService(trigger)
        {
            CaptureTarget = () => new(100),
            ReadSelection = _ => { reads++; return Task.FromResult(SelectedText.None("")); },
        };
        service.Configure(new HotkeySettings { ThresholdSeconds = 0.1, Bindings = [new() { Key = "alt_gr", Mode = mode }] });
        ((IHotkeyActions)service).Launch(0);
        var request = trigger.Request!;
        ((IHotkeyActions)service).Cancel(0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.Selection);
        Assert.Equal(0, reads);
        Assert.Equal(1, trigger.Cancels);
    }

    [Fact]
    public void RemoteStartRemainsOrdinaryDictation()
    {
        var trigger = new Trigger();
        using var service = new HotkeyService(trigger)
        {
            CaptureTarget = () => throw new InvalidOperationException("Remote start must not inspect the desktop"),
        };
        service.Configure(new HotkeySettings());
        service.ExternalStart();
        Assert.Equal(1, trigger.Begins);
        Assert.Null(trigger.Request);
        service.ExternalStop();
        Assert.Equal(1, trigger.Finishes);
    }

    [Fact]
    public async Task CancellationDuringAReadWaitsForItsClipboardCleanup()
    {
        var reading = new TaskCompletionSource<SelectedText>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new EditRequest(() => { started.SetResult(); return reading.Task; }, TimeSpan.Zero);
        await started.Task;
        request.Abandon();
        Assert.False(request.Selection.IsCompleted);
        reading.SetResult(new SelectedText { Text = "原文" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.Selection);
    }
}
