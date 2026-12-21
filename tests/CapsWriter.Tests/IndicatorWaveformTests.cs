using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class IndicatorWaveformTests
{
    [Fact]
    public void RefreshRateDoesNotChangeTheEnvelope()
    {
        var atSixty = new IndicatorWaveform(1);
        var atOneTwenty = new IndicatorWaveform(1);
        atSixty.Push(1);
        atOneTwenty.Push(1);
        for (int i = 0; i < 6; i++) atSixty.Advance(TimeSpan.FromSeconds(1d / 60));
        for (int i = 0; i < 12; i++) atOneTwenty.Advance(TimeSpan.FromSeconds(1d / 120));
        Assert.InRange(atSixty[0], 0.8, 1);
        Assert.Equal(atSixty[0], atOneTwenty[0], 6);
    }

    [Fact]
    public void NewTargetsContinueFromTheCurrentValueWithoutJumpingOrOvershooting()
    {
        var wave = new IndicatorWaveform(1);
        wave.Push(1);
        wave.Advance(TimeSpan.FromMilliseconds(30));
        double before = wave[0];
        wave.Push(0);
        Assert.Equal(before, wave[0]);
        wave.Advance(TimeSpan.FromMilliseconds(30));
        Assert.InRange(wave[0], 0, before);
        double release = before - wave[0];
        Assert.True(release < before);
        wave.Advance(TimeSpan.FromSeconds(10));
        Assert.InRange(wave[0], 0, 0.0001);
    }

    [Fact]
    public void HistoryIsBoundedAndCanBeRenderedWithoutMotion()
    {
        var wave = new IndicatorWaveform(3);
        foreach (double level in new[] { 1d, -1, 0.5, 2, double.NaN }) wave.Push(level);
        wave.Snap();
        Assert.Equal(0.5, wave[0]);
        Assert.Equal(1, wave[1]);
        Assert.Equal(0, wave[2]);
        wave.Reset();
        for (int i = 0; i < wave.Count; i++) Assert.Equal(0, wave[i]);
    }
}
