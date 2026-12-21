using CapsWriter.Asr;
using CapsWriter.Asr.Decoder;

namespace CapsWriter.Tests;

public class PauseSegmenterTests
{
    private const int Rate = SegmentBuffer.SampleRate;

    /// <summary>
    /// 0.3 s of faint noise as after pressing the key, then parts in seconds that alternate between speech (a 0.1 tone)
    /// and pauses (faint noise), starting with speech.
    /// </summary>
    internal static float[] Speech(params double[] parts)
    {
        var random = new Random(7);
        var audio = new List<float>();
        foreach (var (seconds, speech) in parts.Select((s, i) => (s, i % 2 == 0)).Prepend((0.3, false)))
        {
            int n = (int)Math.Round(seconds * Rate);
            for (int i = 0; i < n; i++)
                audio.Add(speech
                    ? (float)(0.1 * Math.Sin(2 * Math.PI * 220 * audio.Count / Rate))
                    : (float)((random.NextDouble() - 0.5) * 0.002));
        }
        return [.. audio];
    }

    private static readonly SegmentationProfile Profile = new() { MinSegmentSeconds = 6, PauseSeconds = 0.5, MaxSegmentSeconds = 20, OverlapSeconds = 2 };

    [Fact]
    public void CutsOnlyInLongEnoughPausesAfterTheMinimumLength()
    {
        // Pauses at 3.3 s (segment too short), 8.1 s (pause too short), 12.4 s (cut), 16.0 s (too soon after the cut), 20.7 s (cut).
        var audio = Speech(3, 0.8, 4, 0.3, 4, 0.6, 3, 0.7, 4, 0.6, 3);
        var segments = PauseSegmenter.Plan(audio, Profile);
        Assert.Equal([SegmentCut.Pause, SegmentCut.Pause, SegmentCut.Final], segments.Select(s => s.Cut));
        Assert.InRange(segments[0].End / (double)Rate, 12.4, 13.0);
        Assert.InRange(segments[1].End / (double)Rate, 20.7, 21.3);
        for (int i = 1; i < segments.Count; i++)
        {
            Assert.Equal(segments[i - 1].End, segments[i].Start);
            Assert.False(segments[i].OverlapsPrevious);
        }
        Assert.Equal(audio, segments.SelectMany(s => s.Samples));
        Assert.All(segments.Take(2), s => Assert.InRange(s.ReadyAt - s.End, 0, (long)(0.5 * Rate)));
    }

    [Fact]
    public void SpeechWithoutPausesIsCutAtTheLimitWithAnOverlap()
    {
        var audio = Speech(50);
        var segments = PauseSegmenter.Plan(audio, Profile);
        Assert.True(segments.Count >= 3);
        Assert.All(segments.SkipLast(1), s => Assert.Equal(SegmentCut.Limit, s.Cut));
        Assert.All(segments, s => Assert.True(s.Seconds <= Profile.MaxSegmentSeconds + 0.02, $"{s.Seconds}s"));
        for (int i = 1; i < segments.Count; i++)
        {
            Assert.True(segments[i].OverlapsPrevious);
            Assert.Equal(segments[i - 1].End - 2 * Rate, segments[i].Start);
        }
        Assert.Equal(audio.Length, segments[^1].End);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void StreamingInAnyBlocksCutsTheSameAsTheWholeClip(int seed)
    {
        var audio = Speech(2.2, 0.9, 5.1, 0.45, 3.3, 1.4, 7.7, 0.2, 11.0, 0.6, 26, 0.8, 1.2, 1.5);
        var plan = PauseSegmenter.Plan(audio, Profile);
        var segmenter = new PauseSegmenter(Profile);
        var streamed = new List<AudioSegment>();
        var random = new Random(seed);
        for (int at = 0; at < audio.Length;)
        {
            int length = Math.Min(audio.Length - at, random.Next(1, 9000));
            streamed.AddRange(segmenter.Append(audio.AsSpan(at, length)));
            at += length;
        }
        streamed.Add(segmenter.TakeFinal());
        Assert.Equal(plan.Count, streamed.Count);
        for (int i = 0; i < plan.Count; i++)
        {
            Assert.Equal(plan[i].Start, streamed[i].Start);
            Assert.Equal(plan[i].Cut, streamed[i].Cut);
            Assert.Equal(plan[i].ReadyAt, streamed[i].ReadyAt);
            Assert.Equal(plan[i].OverlapsPrevious, streamed[i].OverlapsPrevious);
            Assert.Equal(plan[i].Samples, streamed[i].Samples);
        }
        Assert.Contains(plan, s => s.Cut == SegmentCut.Limit);
        Assert.Contains(plan, s => s.Cut == SegmentCut.Pause);
    }

    [Fact]
    public void ASilentTailIsMarkedAndAPausePointIsKeptForShortSegments()
    {
        var withTail = PauseSegmenter.Plan(Speech(7, 1.2), Profile);
        Assert.Equal(SegmentCut.Pause, withTail[0].Cut);
        Assert.True(withTail[^1].Silent);
        Assert.False(PauseSegmenter.Plan(Speech(7, 1.2, 0.5), Profile)[^1].Silent);

        var segmenter = new PauseSegmenter(Profile);
        Assert.Empty(segmenter.Append(Speech(2, 0.7)));
        Assert.InRange(segmenter.PausePoint / (double)Rate, 2.5, 2.6);
        Assert.Equal(2.3 * Rate, segmenter.LastSpeechEnd, 0.5);
    }

    [Fact]
    public void AShorterRecognitionPauseMarksAPointWithoutCutting()
    {
        var segmenter = new PauseSegmenter(Profile with { RecognizeAtPauses = true, RecognizeAfterSeconds = 0.2 });
        Assert.Empty(segmenter.Append(Speech(7, 0.3)));
        Assert.InRange(segmenter.PausePoint / (double)Rate, 7.3, 7.45);
    }

    [Theory]
    [InlineData(5, 30, 2, true)] [InlineData(10, 10, 2, false)] [InlineData(5, 20, 18, false)] [InlineData(-1, 20, 2, false)] [InlineData(5, 79, 2, false)]
    public void ProfilesThatCannotProgressOrFitTheModelAreRefused(double min, double max, double overlap, bool valid)
    {
        var profile = new SegmentationProfile { MinSegmentSeconds = min, MaxSegmentSeconds = max, OverlapSeconds = overlap };
        if (valid) _ = new PauseSegmenter(profile);
        else Assert.Throws<ArgumentOutOfRangeException>(() => new PauseSegmenter(profile));
    }
}

public class PauseSessionTests
{
    private sealed class Engine(Func<int, string> text) : IAsrEngine
    {
        public readonly List<(int Samples, string? Context)> Calls = [];
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
        {
            lock (Calls) Calls.Add((audio.Length, context));
            return new SegmentResult { Text = text(audio.Length), Decode = new DecodeResult() };
        }
        public void Warmup() { }
        public void Dispose() { }
        public int Count { get { lock (Calls) return Calls.Count; } }
    }

    private static readonly SegmentationProfile Profile = new() { MinSegmentSeconds = 6, PauseSeconds = 0.5, MaxSegmentSeconds = 20, OverlapSeconds = 2 };

    private static async Task<(AsrSessionResult Result, Engine Engine)> RunAsync(SegmentationProfile profile, float[] audio, Func<int, string> text,
        Func<Engine, bool>? waitBeforeRelease = null)
    {
        var engine = new Engine(text);
        using var worker = new AsrWorker(() => engine);
        await worker.Ready;
        var session = worker.StartSession(new AsrSessionOptions { Segmentation = profile });
        for (int at = 0; at < audio.Length; at += 320)
            session.Append(audio.AsSpan(at, Math.Min(320, audio.Length - at)));
        if (waitBeforeRelease is not null)
            Assert.True(SpinWait.SpinUntil(() => waitBeforeRelease(engine), TimeSpan.FromSeconds(5)));
        var result = await session.FinishAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return (result, engine);
    }

    [Fact]
    public async Task PauseCutTextsAreJoinedSoRepeatedWordsStay()
    {
        var (result, engine) = await RunAsync(Profile, PauseSegmenterTests.Speech(7, 0.8, 4),
            samples => samples > 6 * SegmentBuffer.SampleRate ? "这个结果，" : "这个结果还不错。");
        Assert.Equal(2, engine.Count);
        Assert.Equal("这个结果，这个结果还不错。", result.RawText);
    }

    [Fact]
    public async Task ASilentTailAfterAPauseCutIsNotRecognized()
    {
        var (result, engine) = await RunAsync(Profile, PauseSegmenterTests.Speech(7, 1.6), _ => "第一段。");
        Assert.Equal(1, engine.Count);
        Assert.Equal("第一段。", result.RawText);
    }

    [Fact]
    public async Task APauseBeforeTheReleaseIsRecognizedOnceWhenOnlySilenceFollows()
    {
        var profile = Profile with { RecognizeAtPauses = true };
        var (result, engine) = await RunAsync(profile, PauseSegmenterTests.Speech(3, 1.0), _ => "说完了。", e => e.Count == 1);
        Assert.Equal(1, engine.Count);
        Assert.Equal("说完了。", result.RawText);
    }

    [Fact]
    public async Task SpeechAfterThePauseIsRecognizedAgainAfterTheRelease()
    {
        var profile = Profile with { RecognizeAtPauses = true };
        var audio = PauseSegmenterTests.Speech(3, 1.0, 1.5);
        var (result, engine) = await RunAsync(profile, audio, samples => samples == audio.Length ? "整段。" : "前半段。");
        Assert.Equal("整段。", result.RawText);
        Assert.Equal(audio.Length, engine.Calls[^1].Samples);
    }

    [Fact]
    public async Task PreviousTextGoesIntoTheContextOnlyWhenEnabled()
    {
        var audio = PauseSegmenterTests.Speech(7, 0.8, 4);
        var (_, plain) = await RunAsync(Profile, audio, _ => "前文。");
        Assert.All(plain.Calls, c => Assert.Equal("", c.Context));
        var (_, contextual) = await RunAsync(Profile with { PreviousTextAsContext = true }, audio, _ => "前文。");
        Assert.Equal("", contextual.Calls[0].Context);
        Assert.Equal("前文。", contextual.Calls[1].Context);
        Assert.Equal("提示\n前文。", AsrSession.ContextAfter("提示", "前文。"));
        Assert.Equal(100, AsrSession.ContextAfter("", new string('字', 300)).Length);
    }
}
