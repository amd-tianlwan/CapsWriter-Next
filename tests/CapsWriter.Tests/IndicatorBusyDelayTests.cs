using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class IndicatorBusyDelayTests
{
    [Fact]
    public void ShortRecognitionAndPolishingStagesOnlyRevealTheLatestLabel()
    {
        var busy = new IndicatorBusyDelay();
        busy.Queue("识别中", TimeSpan.Zero);
        busy.Queue("润色中", TimeSpan.FromMilliseconds(70));
        Assert.False(busy.TryTake(TimeSpan.FromMilliseconds(80), out _));
        Assert.True(busy.TryTake(TimeSpan.FromMilliseconds(90), out string text));
        Assert.Equal("润色中", text);
        Assert.False(busy.IsPending);
    }

    [Fact]
    public void AResultOrNewRecordingCancelsThePendingBusyState()
    {
        var busy = new IndicatorBusyDelay();
        busy.Queue("识别中", TimeSpan.Zero);
        busy.Cancel();
        Assert.False(busy.TryTake(TimeSpan.FromSeconds(1), out _));
        busy.Queue("修改中", TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromMilliseconds(90), busy.Remaining(TimeSpan.FromSeconds(2)));
        Assert.True(busy.TryTake(TimeSpan.FromSeconds(3), out string text));
        Assert.Equal("修改中", text);
    }
}
