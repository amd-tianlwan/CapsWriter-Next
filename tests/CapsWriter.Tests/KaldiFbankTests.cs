using CapsWriter.Asr;
using CapsWriter.Asr.Voice;

namespace CapsWriter.Tests;

public class KaldiFbankTests
{
    private const int Rate = SegmentBuffer.SampleRate;

    /// <summary>Two tones and a slow sweep: the signal of tools/eval/tse-embed-reference.py --fbank.</summary>
    private static float[] Signal(int samples = 8000)
    {
        var audio = new float[samples];
        for (int n = 0; n < samples; n++)
        {
            audio[n] = (float)(0.3 * Math.Sin(2 * Math.PI * 220 * n / Rate) + 0.2 * Math.Sin(2 * Math.PI * 1730 * n / Rate)
                + 0.1 * Math.Sin(2 * Math.PI * (300 + 0.2 * n) * n / Rate));
        }
        return audio;
    }

    [Fact]
    public void MatchesTheKaldiFeaturesOfTorchaudio()
    {
        var features = new KaldiFbank().Compute(Signal(), out int frames);
        Assert.Equal(50, frames);
        Assert.Equal(frames * KaldiFbank.Bins, features.Length);
        // torchaudio.compliance.kaldi.fbank with 80 bins, snip_edges off, no dither, 20 Hz to 7600 Hz.
        (int Frame, int Bin, float Value)[] expected =
        [
            (0, 0, -3.8340f), (0, 40, 4.9421f), (3, 7, 2.0294f), (20, 16, -12.2851f), (20, 52, -15.0739f), (25, 79, -15.9424f), (49, 33, -0.9743f),
        ];
        foreach (var (frame, bin, value) in expected)
            Assert.InRange(features[frame * KaldiFbank.Bins + bin], value - 0.02f, value + 0.02f);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(79, 0)]
    [InlineData(80, 1)]
    [InlineData(16000, 100)]
    [InlineData(16079, 100)]
    public void FramesAreCentredOnEveryHop(int samples, int frames) => Assert.Equal(frames, KaldiFbank.FrameCount(samples));

    [Fact]
    public void SilenceStaysAtTheFloor()
    {
        var features = new KaldiFbank().Compute(new float[1600], out int frames);
        Assert.Equal(10, frames);
        Assert.All(features, v => Assert.Equal(Math.Log(1.1920929e-7), v, 3));
    }
}
