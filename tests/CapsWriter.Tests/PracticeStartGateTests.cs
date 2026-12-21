using System.Collections.Concurrent;
using CapsWriter.Platform.Practice;

namespace CapsWriter.Tests;

public sealed class PracticeStartGateTests
{
    [Fact]
    public async Task CaptureOnlyStartsAfterModelPreparationSucceeds()
    {
        var gate = new PracticeStartGate();
        var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var pending = gate.TryStartAsync(() => prepared.Task, () => true, () => starts++);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, starts);
        prepared.SetResult(true);
        Assert.True(await pending);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task CancellingAnUnfinishedLoadReturnsImmediatelyAndPreventsLateCapture()
    {
        var gate = new PracticeStartGate();
        var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var pending = gate.TryStartAsync(() => prepared.Task, () => true, () => starts++);
        gate.Cancel();
        Assert.False(prepared.Task.IsCompleted);
        prepared.SetResult(true);
        Assert.False(await pending);
        Assert.Equal(0, starts);
        Assert.True(await gate.TryStartAsync(() => Task.FromResult(true), () => true, () => starts++));
        Assert.Equal(1, starts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewRequestSupersedesTheOldLoadEvenWhenTheNewPreparationFails(bool newestReady)
    {
        var gate = new PracticeStartGate();
        var oldReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new List<string>();
        var oldRequest = gate.TryStartAsync(() => oldReady.Task, () => true, () => starts.Add("old"));
        var newRequest = gate.TryStartAsync(() => newReady.Task, () => true, () => starts.Add("new"));
        oldReady.SetResult(true);
        Assert.False(await oldRequest);
        newReady.SetResult(newestReady);
        Assert.Equal(newestReady, await newRequest);
        Assert.Equal(newestReady ? ["new"] : Array.Empty<string>(), starts);
    }

    [Fact]
    public async Task LosingFocusDuringLoadingPreventsBackgroundMicrophoneCapture()
    {
        var gate = new PracticeStartGate();
        var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool active = true;
        int starts = 0;
        var pending = gate.TryStartAsync(() => prepared.Task, () => active, () => starts++);
        active = false;
        prepared.SetResult(true);
        Assert.False(await pending);
        active = true;
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task AFailedPreparationNeverStartsCapture()
    {
        var gate = new PracticeStartGate();
        int starts = 0;
        Assert.False(await gate.TryStartAsync(() => Task.FromResult(false), () => true, () => starts++));
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.TryStartAsync(
            () => Task.FromException<bool>(new InvalidOperationException("model load failed")), () => true, () => starts++));
        Assert.Equal(0, starts);
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        public readonly TaskCompletionSource Posted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback d, object? state)
        {
            _callbacks.Enqueue((d, state));
            Posted.TrySetResult();
        }

        public void DispatchOne()
        {
            Assert.True(_callbacks.TryDequeue(out var callback));
            var previous = Current;
            SetSynchronizationContext(this);
            try { callback.Callback(callback.State); }
            finally { SetSynchronizationContext(previous); }
        }
    }

    [Fact]
    public async Task FocusValidationAndCaptureStayOnTheCallersUiContextAfterLoading()
    {
        var gate = new PracticeStartGate();
        var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new QueuedContext();
        SynchronizationContext? validationContext = null, startContext = null;
        Task<bool> pending;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            pending = gate.TryStartAsync(() => prepared.Task,
                () => { validationContext = SynchronizationContext.Current; return true; },
                () => startContext = SynchronizationContext.Current);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        prepared.SetResult(true);
        await context.Posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pending.IsCompleted);
        context.DispatchOne();
        Assert.True(await pending);
        Assert.Same(context, validationContext);
        Assert.Same(context, startContext);
    }
}
