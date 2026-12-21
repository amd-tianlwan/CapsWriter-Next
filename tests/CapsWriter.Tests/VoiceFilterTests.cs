using CapsWriter.Asr;
using CapsWriter.Asr.Decoder;
using CapsWriter.Asr.Voice;

namespace CapsWriter.Tests;

public class IslandTrackerTests
{
    /// <summary>Feeds runs of frames (count, sound) and returns every part in the order it became certain.</summary>
    private static List<IslandTracker.Part> Feed(IslandTracker tracker, params (int Frames, bool Sound)[] runs)
    {
        var parts = new List<IslandTracker.Part>();
        foreach (var (frames, sound) in runs)
            for (int i = 0; i < frames; i++)
                parts.AddRange(tracker.Add(sound));
        return parts;
    }

    [Fact]
    public void SoundAcrossAShortPauseIsOneIsland()
    {
        var parts = Feed(new IslandTracker(), (20, false), (50, true), (10, false), (40, true), (40, false));
        var island = Assert.Single(parts);
        Assert.Equal((20, 120), (island.Start, island.End));
        // The pause inside is not sound: the level of the island leaves it out.
        Assert.Equal([20, 70, 80, 120], island.Bursts);
    }

    [Fact]
    public void APauseOfThreeTenthsOfASecondSeparatesIslands()
    {
        var parts = Feed(new IslandTracker(), (50, true), (IslandTracker.GapFrames, false), (40, true), (40, false));
        Assert.Equal([(0, 50), (65, 105)], parts.Select(p => (p.Start, p.End)));
    }

    [Fact]
    public void ClicksAndBlipsAreNotIslands()
    {
        // A 40 ms click, then 0.2 s of sound: neither reaches the length of an island, and the click does not bridge the pause.
        var parts = Feed(new IslandTracker(), (30, true), (8, false), (2, true), (8, false), (30, true), (30, false), (10, true), (60, false));
        Assert.Equal([(0, 30), (48, 78)], parts.Select(p => (p.Start, p.End)));
    }

    [Fact]
    public void AnIslandIsCertainOnlyOnceNothingCanJoinIt()
    {
        var tracker = new IslandTracker();
        Assert.Empty(Feed(tracker, (50, true), (19, false)));
        var island = Assert.Single(Feed(tracker, (1, false)));
        Assert.Equal((0, 50), (island.Start, island.End));
    }

    [Fact]
    public void LongSpeechIsHandedOutInPartsWhileItContinues()
    {
        var tracker = new IslandTracker();
        var parts = Feed(tracker, (10, false), (700, true));
        Assert.Equal([(10, 310), (310, 610)], parts.Select(p => (p.Start, p.End)));
        var rest = Assert.Single(Feed(tracker, (30, false)));
        Assert.Equal((610, 710), (rest.Start, rest.End));
    }

    [Fact]
    public void ACutSplitsTheOpenIsland()
    {
        var tracker = new IslandTracker();
        Assert.Empty(Feed(tracker, (10, false), (100, true)));
        var before = Assert.Single(tracker.CutAt(60));
        Assert.Equal((10, 60), (before.Start, before.End));
        Assert.Empty(tracker.CutAt(60));
        var after = Assert.Single(Feed(tracker, (30, false)));
        Assert.Equal((60, 110), (after.Start, after.End));
    }
}

public class VoiceDetectorTests
{
    private const int Rate = SegmentBuffer.SampleRate;
    private static readonly VoiceDetectorSettings Settings = VoiceDetectorSettings.Default;

    private static VoiceIsland Island(double start, double seconds, double level, float? score, VoiceVerdict? verdict = null) =>
        new() { Start = (long)(start * Rate), End = (long)((start + seconds) * Rate), LevelDb = level, Score = score, Verdict = verdict };

    [Fact]
    public void TheReferenceIsTheMedianLevelOfTheIslandsThatSurelyAreTheUsers()
    {
        VoiceIsland[] islands =
        [
            Island(0, 3, -20, 0.7f), Island(4, 3, -24, 0.6f), Island(8, 3, -22, 0.55f),
            Island(12, 3, -40, 0.2f),   // somebody else
            Island(16, 1, -10, 0.9f),   // too short to count
        ];
        Assert.Equal(-22, VoiceDetector.Reference(islands, Settings));
        Assert.Null(VoiceDetector.Reference(islands[3..], Settings));
    }

    [Theory]
    // Much quieter than the user and unlike the voice: somebody further away.
    [InlineData(2.0, -34.0, 0.40f, VoiceVerdict.Mute)]
    // Quiet but like the voice: the user speaking softly.
    [InlineData(2.0, -34.0, 0.50f, VoiceVerdict.Keep)]
    // A short island has to be less like the voice: its comparison is less steady.
    [InlineData(1.0, -34.0, 0.40f, VoiceVerdict.Keep)]
    [InlineData(1.0, -34.0, 0.28f, VoiceVerdict.Mute)]
    // At the user's level the voice alone never mutes, however unlike it is.
    [InlineData(4.0, -24.0, 0.05f, VoiceVerdict.Keep)]
    [InlineData(1.0, -24.0, 0.05f, VoiceVerdict.Keep)]
    // 7 dB below is still the user's range.
    [InlineData(2.0, -29.0, 0.10f, VoiceVerdict.Keep)]
    public void AnIslandIsJudgedByLevelAndVoice(double seconds, double level, float score, VoiceVerdict expected) =>
        Assert.Equal(expected, VoiceDetector.Decide(Island(0, seconds, level, score), reference: -22, Settings));

    [Theory]
    [InlineData(-45.0)]
    [InlineData(-31.0)]
    [InlineData(-22.0)]
    public void AnIslandTooShortToCompareStaysWhateverItsLevel(double level) =>
        Assert.Equal(VoiceVerdict.Keep, VoiceDetector.Decide(Island(0, 0.4, level, score: null), reference: -22, Settings));

    [Theory]
    [InlineData(0.05f)]
    [InlineData(0.30f)]
    public void WithoutAnyIslandThatSurelyIsTheUsersNothingIsMuted(float score) =>
        Assert.Equal(VoiceVerdict.Keep, VoiceDetector.Decide(Island(0, 2, -45, score), reference: null, Settings));

    [Fact]
    public void AMutedIslandMutesItsWholePauseUpToTheGuard()
    {
        VoiceIsland[] islands =
        [
            Island(0, 3, -22, 0.7f, VoiceVerdict.Keep), Island(4, 1, -40, 0.1f, VoiceVerdict.Mute), Island(6, 3, -22, 0.7f, VoiceVerdict.Keep),
        ];
        var plan = VoiceDetector.Plan(islands, 0, 9 * Rate, Settings)!;
        int guard = (int)(Settings.GuardSeconds * Rate);
        Assert.DoesNotContain(true, plan[..(3 * Rate + guard)]);
        Assert.DoesNotContain(false, plan[(3 * Rate + guard)..(6 * Rate - guard)]);
        Assert.DoesNotContain(true, plan[(6 * Rate - guard)..]);
    }

    [Fact]
    public void AMutedIslandAtAnEndMutesToThatEnd()
    {
        VoiceIsland[] islands = [Island(1, 1, -40, 0.1f, VoiceVerdict.Mute), Island(3, 3, -22, 0.7f, VoiceVerdict.Keep), Island(7, 1, -40, 0.1f, VoiceVerdict.Mute)];
        var plan = VoiceDetector.Plan(islands, 0, 9 * Rate, Settings)!;
        Assert.True(plan[0]);
        Assert.False(plan[4 * Rate]);
        Assert.True(plan[^1]);
        // Only the part inside the segment is planned.
        var later = VoiceDetector.Plan(islands, 8 * Rate, 9 * Rate, Settings)!;
        Assert.Equal(Rate, later.Length);
        Assert.DoesNotContain(false, later);
        Assert.Null(VoiceDetector.Plan(islands, 3 * Rate, 6 * Rate, Settings));
    }

    [Fact]
    public void NothingToMuteGivesNoPlan() =>
        Assert.Null(VoiceDetector.Plan([Island(0, 3, -22, 0.7f, VoiceVerdict.Keep)], 0, 3 * Rate, Settings));
}

public class HeardWordsTests
{
    [Fact]
    public void ChineseCharactersCountOneByOneAndLatinWordsWhole()
    {
        Assert.Equal(["明", "天", "还", "开", "会", "deepseek", "v4", "1"], HeardWords.Tokens("明天还开会，DeepSeek V4.1。"));
    }

    [Theory]
    // The other speaker's sentence is in the result.
    [InlineData("优化到底是，明天还开会，怎么去？", "明天还开会。", 5)]
    // One character in common is chance.
    [InlineData("这是第一点。", "我的。", 0)]
    // The words have to follow each other as they were heard.
    [InlineData("的我", "我的", 0)]
    [InlineData("please review the report", "The report is late.", 2)]
    [InlineData("", "明天还开会。", 0)]
    [InlineData("优化到底是怎么去？", "", 0)]
    public void SharedCountsTheWordsOfARunFoundInWhatWasHeard(string text, string heard, int expected) =>
        Assert.Equal(expected, HeardWords.Shared(text, heard));

    [Fact]
    public void TheMutedResultIsTakenOnlyWhenItHasFewerOfTheHeardWords()
    {
        const string heard = "明天还开会。";
        Assert.True(HeardWords.Confirms("优化到底是，明天还开会，怎么去？", heard, "优化到底是，怎么去？"));
        // Muting did not take the words out.
        Assert.False(HeardWords.Confirms("优化到底是，明天还开会，怎么去？", heard, "优化到底是明天还开会，怎么去"));
        // The words were never in the result: the unmuted one stays, whatever the muted one says.
        Assert.False(HeardWords.Confirms("优化到底是，怎么去？", heard, "优化到底怎么去？"));
    }
}

public class VoiceFilterTests
{
    private const int Rate = SegmentBuffer.SampleRate;
    private static readonly float[] UserVoice = [1, 0];

    /// <summary>The pitch stands in for the voice: a 220 Hz tone is the user (cosine 1), a 900 Hz one somebody else (0).</summary>
    internal sealed class PitchEmbedder : ISpeakerEmbedder
    {
        public Exception? Fail;

        public float[]? Embed(ReadOnlySpan<float> audio)
        {
            if (Fail is not null) throw Fail;
            if (audio.Length < SpeakerEmbedder.MinSeconds * Rate) return null;
            int crossings = 0;
            for (int i = 1; i < audio.Length; i++)
                if (audio[i - 1] < 0 != audio[i] < 0) crossings++;
            double hz = crossings * Rate / (2.0 * audio.Length);
            return hz < 500 ? [1, 0] : [0, 1];
        }
    }

    /// <summary>
    /// Parts as (seconds, kind): 'u' the user, 'o' somebody 14 dB quieter, 'O' somebody as loud, '-' a pause. 0.3 s
    /// of pause come first, as after pressing the key.
    /// </summary>
    internal static float[] Recording(params (double Seconds, char Kind)[] parts)
    {
        var random = new Random(7);
        var audio = new List<float>();
        foreach (var (seconds, kind) in parts.Prepend((0.3, '-')))
        {
            int n = (int)Math.Round(seconds * Rate);
            for (int i = 0; i < n; i++)
            {
                double noise = (random.NextDouble() - 0.5) * 0.002;
                audio.Add((float)(kind switch
                {
                    'u' => 0.1 * Math.Sin(2 * Math.PI * 220 * audio.Count / Rate),
                    'o' => 0.02 * Math.Sin(2 * Math.PI * 900 * audio.Count / Rate),
                    'O' => 0.1 * Math.Sin(2 * Math.PI * 900 * audio.Count / Rate),
                    _ => 0,
                } + noise));
            }
        }
        return [.. audio];
    }

    private static FilteredAudio Run(VoiceFilter filter, float[] audio)
    {
        for (int at = 0; at < audio.Length; at += 800)
            filter.Append(audio.AsSpan(at, Math.Min(800, audio.Length - at)));
        return filter.Apply(new AudioSegment(audio, 0, SegmentCut.Final));
    }

    [Theory]
    [InlineData('o', false)]
    [InlineData('u', true)]
    public void CandidateChecksLeaveOpenIslandsAndFinalDecisionUntouched(char second, bool eligible)
    {
        var audio = Recording((3, 'u'), (0.6, '-'), (1.5, second), (0.6, '-'), (3, 'u'), (0.4, '-'));
        var expected = Run(new VoiceFilter(new PitchEmbedder(), UserVoice), audio);
        var filter = new VoiceFilter(new PitchEmbedder(), UserVoice);
        int size = (int)(5.56 * Rate);
        filter.Append(audio.AsSpan(0, size));
        filter.WaitForComparisons();
        var first = Assert.Single(filter.Islands);
        for (int i = 0; i < 3; i++)
            Assert.Equal(eligible, filter.CanSendOriginal(0, size));
        Assert.Same(first, Assert.Single(filter.Islands));
        Assert.Null(first.Verdict);
        filter.Append(audio.AsSpan(size));
        var actual = filter.Apply(new AudioSegment(audio, 0, SegmentCut.Final));
        Assert.Equal(expected.Samples, actual.Samples);
        Assert.Equal(expected.Suspects.Count, actual.Suspects.Count);
    }

    private static double Rms(ReadOnlySpan<float> audio)
    {
        double sum = 0;
        foreach (float v in audio) sum += v * (double)v;
        return Math.Sqrt(sum / audio.Length);
    }

    [Fact]
    public void ARecordingOfOnlyTheUserIsHandedOnAsItIs()
    {
        var audio = Recording((3, 'u'), (0.6, '-'), (2, 'u'), (0.4, '-'));
        var filter = new VoiceFilter(new PitchEmbedder(), UserVoice);
        var result = Run(filter, audio);
        Assert.Same(audio, result.Samples);
        Assert.False(result.Voiceless);
        Assert.Empty(result.Suspects);
        Assert.All(filter.Islands, i => Assert.Equal(VoiceVerdict.Keep, i.Verdict));
    }

    [Fact]
    public void AQuieterVoiceInThePauseBecomesRoomNoise()
    {
        var audio = Recording((3, 'u'), (0.6, '-'), (1.5, 'o'), (0.6, '-'), (3, 'u'), (0.4, '-'));
        var filter = new VoiceFilter(new PitchEmbedder(), UserVoice);
        var result = Run(filter, audio);
        Assert.NotSame(audio, result.Samples);
        Assert.False(result.Voiceless);
        Assert.Equal([VoiceVerdict.Keep, VoiceVerdict.Mute, VoiceVerdict.Keep], filter.Islands.Select(i => i.Verdict!.Value));
        // The other voice (3.9 s to 5.4 s) is gone, at the level of the room.
        Assert.InRange(Rms(result.Samples.AsSpan((int)(4.0 * Rate), Rate)), 0.0002, 0.002);
        Assert.InRange(Rms(audio.AsSpan((int)(4.0 * Rate), Rate)), 0.01, 0.02);
        // The user's speech is the recording, sample for sample.
        Assert.Equal(audio[..(int)(3.3 * Rate)], result.Samples[..(int)(3.3 * Rate)]);
        Assert.Equal(audio[(int)(6.1 * Rate)..(int)(9.0 * Rate)], result.Samples[(int)(6.1 * Rate)..(int)(9.0 * Rate)]);
        // The other voice by itself, for the recognizer to listen to: its island (1.5 s) with 0.2 s of the pause on either side.
        var suspect = Assert.Single(result.Suspects);
        Assert.Null(suspect.Heard);
        Assert.InRange(suspect.Clip.Length / (double)Rate, 1.85, 1.95);
        Assert.InRange(Rms(suspect.Clip.AsSpan((int)(0.5 * Rate), Rate / 2)), 0.01, 0.02);
        Assert.InRange(Rms(suspect.Clip.AsSpan(0, Rate / 10)), 0.0002, 0.002);
    }

    [Fact]
    public void ASuspectIsHandedOutOnceWhileTheRecordingContinues()
    {
        var audio = Recording((3, 'u'), (0.6, '-'), (1.5, 'o'), (0.6, '-'), (3, 'u'), (0.4, '-'));
        var filter = new VoiceFilter(new PitchEmbedder(), UserVoice);
        // Up to the user's first words: nothing of anybody else yet.
        filter.Append(audio.AsSpan(0, (int)(3.8 * Rate)));
        filter.WaitForComparisons();
        Assert.Null(filter.NextSuspect());
        // The other voice has ended and the user speaks again.
        filter.Append(audio.AsSpan((int)(3.8 * Rate), (int)(2.7 * Rate)));
        filter.WaitForComparisons();
        var suspect = filter.NextSuspect();
        Assert.NotNull(suspect);
        Assert.Null(filter.NextSuspect());
        // The segment's check gets the same one, with what the recognizer heard in it meanwhile.
        suspect.Heard = "你看";
        filter.Append(audio.AsSpan((int)(6.5 * Rate)));
        var result = filter.Apply(new AudioSegment(audio, 0, SegmentCut.Final));
        Assert.Same(suspect, Assert.Single(result.Suspects));
    }

    [Fact]
    public void AVoiceAsLoudAsTheUsersStaysHoweverUnlikeItIs()
    {
        // The user with a cold, or on another microphone, sounds like this to the comparison: muting would lose the dictation.
        var audio = Recording((3, 'u'), (0.6, '-'), (2, 'O'), (0.6, '-'), (3, 'u'), (0.4, '-'));
        var filter = new VoiceFilter(new PitchEmbedder(), UserVoice);
        var result = Run(filter, audio);
        Assert.Same(audio, result.Samples);
        Assert.All(filter.Islands, i => Assert.Equal(VoiceVerdict.Keep, i.Verdict));
    }

    [Fact]
    public void WithoutTheUsersVoiceInTheRecordingNothingIsMuted()
    {
        // Nothing to compare the level with: whoever this is, the recording is recognized as it is.
        var audio = Recording((2, 'o'), (0.5, '-'), (2, 'O'), (0.5, '-'));
        var filter = new VoiceFilter(new PitchEmbedder(), UserVoice);
        var result = Run(filter, audio);
        Assert.Same(audio, result.Samples);
        Assert.False(result.Voiceless);
    }

    [Fact]
    public void ASegmentWithOnlyTheQuieterVoiceIsVoiceless()
    {
        // The user's sentence went to the recognizer in an earlier segment; what follows the cut is somebody else.
        var audio = Recording((3, 'u'), (0.6, '-'), (2, 'o'), (0.5, '-'));
        var filter = new VoiceFilter(new PitchEmbedder(), UserVoice);
        filter.Append(audio);
        int cut = (int)(3.6 * Rate);
        var head = audio[..cut];
        var first = filter.Apply(new AudioSegment(head, 0, SegmentCut.Pause));
        Assert.Same(head, first.Samples);
        Assert.False(first.Voiceless);
        var tail = filter.Apply(new AudioSegment(audio[cut..], cut, SegmentCut.Final));
        Assert.True(tail.Voiceless);
        Assert.Empty(tail.Suspects);
    }

    [Fact]
    public void TheVerdictsDoNotDependOnHowTheRecordingIsCut()
    {
        var audio = Recording((3, 'u'), (0.6, '-'), (1.5, 'o'), (0.6, '-'), (3, 'u'), (0.6, '-'), (1, 'o'), (0.5, '-'));
        var whole = Run(new VoiceFilter(new PitchEmbedder(), UserVoice), audio).Samples;

        // Cut in the first pause, in the middle of the other voice, and at the end.
        var filter = new VoiceFilter(new PitchEmbedder(), UserVoice);
        int[] cuts = [(int)(3.6 * Rate), (int)(4.64 * Rate), audio.Length];
        var pieces = new List<float>();
        int fed = 0, from = 0;
        foreach (int cut in cuts)
        {
            // The audio a little beyond the cut has arrived when the segment is cut, as in a pause.
            int arrived = Math.Min(audio.Length, cut + Rate / 2);
            filter.Append(audio.AsSpan(fed, arrived - fed));
            fed = arrived;
            pieces.AddRange(filter.Apply(new AudioSegment(audio[from..cut], from, SegmentCut.Pause)).Samples);
            from = cut;
        }
        Assert.Equal(audio.Length, pieces.Count);
        // Muted where the whole recording is muted: the two differ only in the random room noise.
        var cutUp = pieces.ToArray();
        for (double second = 0.5; second < audio.Length / (double)Rate - 0.5; second += 0.5)
        {
            int at = (int)(second * Rate);
            double a = Rms(whole.AsSpan(at, Rate / 10)), b = Rms(cutUp.AsSpan(at, Rate / 10));
            Assert.True(Math.Abs(20 * Math.Log10(a / b)) < 6, $"{second}s: {a} against {b}");
        }
    }

    [Fact]
    public void AFailedComparisonLeavesTheRecordingAsItIs()
    {
        var audio = Recording((3, 'u'), (0.6, '-'), (1.5, 'o'), (0.6, '-'));
        var filter = new VoiceFilter(new PitchEmbedder { Fail = new InvalidOperationException("model gone") }, UserVoice);
        var result = Run(filter, audio);
        Assert.Same(audio, result.Samples);
        Assert.Contains("model gone", filter.Describe());
    }
}

public class VoiceFilterSessionTests
{
    /// <summary>The recognizer writes down what each array stands for, and remembers what it was given.</summary>
    private sealed class Engine(Func<float[], string> text) : IAsrEngine
    {
        public List<float[]> Heard = [];
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
        {
            var samples = audio.ToArray();
            Heard.Add(samples);
            return new SegmentResult { Text = text(samples) };
        }
        public void Warmup() { }
        public void Dispose() { }
    }

    private sealed class Filter(Func<AudioSegment, FilteredAudio> apply) : IVoiceFilter
    {
        public int Appended;
        public VoiceSuspect? Early;
        public Exception? FailAppend;
        public void Append(ReadOnlySpan<float> samples)
        {
            if (FailAppend is not null) throw FailAppend;
            Appended += samples.Length;
        }
        public FilteredAudio Apply(AudioSegment segment) => apply(segment);
        public VoiceSuspect? NextSuspect()
        {
            var suspect = Early;
            Early = null;
            return suspect;
        }
        public string Describe() => "test";
    }

    // The muted audio and the muted stretches by themselves are told apart by their lengths.
    private static readonly float[] Muted = new float[20000], Suspects = new float[9000];
    private static readonly int Recorded = (int)(2.3 * SegmentBuffer.SampleRate);

    private static async Task<(AsrSessionResult Result, Engine Engine, Filter Filter)> Dictate(Func<AudioSegment, FilteredAudio> apply,
        Func<float[], string>? text = null, bool isFile = false, VoiceSuspect? early = null)
    {
        var engine = new Engine(text ?? (_ => "ok"));
        using var worker = new AsrWorker(() => engine);
        var filter = new Filter(apply) { Early = early };
        var session = worker.StartSession(new AsrSessionOptions { VoiceFilter = () => filter, IsFile = isFile });
        session.Append(VoiceFilterTests.Recording((2, 'u')));
        return (await session.FinishAsync().WaitAsync(TimeSpan.FromSeconds(5)), engine, filter);
    }

    private static Func<float[], string> Texts(string recorded, string suspects, string muted) =>
        samples => samples.Length == Suspects.Length ? suspects : samples.Length == Muted.Length ? muted : recorded;

    [Fact]
    public async Task WithoutOtherVoicesTheRecordingIsRecognizedOnceAsItIs()
    {
        var (result, engine, filter) = await Dictate(segment => FilteredAudio.AsRecorded(segment.Samples));
        Assert.Equal("ok", result.RawText);
        Assert.Equal(Recorded, Assert.Single(engine.Heard).Length);
        Assert.Equal(Recorded, filter.Appended);
    }

    [Fact]
    public async Task OtherVoicesWhoseWordsAreInTheResultAreMuted()
    {
        var (result, engine, _) = await Dictate(_ => new FilteredAudio(Muted, false, [new VoiceSuspect(Suspects)]),
            Texts(recorded: "优化到底是，明天还开会，怎么去？", suspects: "明天还开会。", muted: "优化到底是，怎么去？"));
        Assert.Equal("优化到底是，怎么去？", result.RawText);
        Assert.Equal([Recorded, Suspects.Length, Muted.Length], engine.Heard.Select(h => h.Length));
    }

    [Fact]
    public async Task OtherVoicesTheRecognizerDoesNotWriteDownLeaveTheResultAsItIs()
    {
        // The muted audio would be recognized differently ("Monotone"), which is why it is not even tried.
        var (result, engine, _) = await Dictate(_ => new FilteredAudio(Muted, false, [new VoiceSuspect(Suspects)]),
            Texts(recorded: "Monocore 的工作", suspects: "", muted: "Monotone 的工作"));
        Assert.Equal("Monocore 的工作", result.RawText);
        Assert.Equal([Recorded, Suspects.Length], engine.Heard.Select(h => h.Length));
    }

    [Fact]
    public async Task MutingThatDoesNotTakeTheWordsOutIsNotUsed()
    {
        var (result, engine, _) = await Dictate(_ => new FilteredAudio(Muted, false, [new VoiceSuspect(Suspects)]),
            Texts(recorded: "优化到底是，明天还开会，怎么去？", suspects: "明天还开会。", muted: "优化到底，明天还开会怎么去"));
        Assert.Equal("优化到底是，明天还开会，怎么去？", result.RawText);
        Assert.Equal(3, engine.Heard.Count);
    }

    [Fact]
    public async Task WhatWasListenedToDuringTheRecordingIsNotListenedToAgain()
    {
        var suspect = new VoiceSuspect(Suspects);
        var (result, engine, _) = await Dictate(_ => new FilteredAudio(Muted, false, [suspect]),
            Texts(recorded: "优化到底是，明天还开会，怎么去？", suspects: "明天还开会。", muted: "优化到底是，怎么去？"), early: suspect);
        Assert.Equal("优化到底是，怎么去？", result.RawText);
        // The suspect first, while the recording continued; after the release only the recording and its muted version.
        Assert.Equal([Suspects.Length, Recorded, Muted.Length], engine.Heard.Select(h => h.Length));
        Assert.Equal("明天还开会。", suspect.Heard);
    }

    [Fact]
    public async Task SeveralSuspectsAreListenedToInOneGo()
    {
        VoiceSuspect[] suspects = [new(new float[4000]), new(new float[5000])];
        var (result, engine, _) = await Dictate(_ => new FilteredAudio(Muted, false, suspects),
            samples => samples.Length == Recorded ? "这是第一点。" : samples.Length == Muted.Length ? "不该用到" : "嗯。");
        Assert.Equal("这是第一点。", result.RawText);
        // Both clips with 0.2 s of silence between them.
        Assert.Equal([Recorded, 4000 + 3200 + 5000], engine.Heard.Select(h => h.Length));
        Assert.Equal(["嗯。", ""], suspects.Select(s => s.Heard));
    }

    [Fact]
    public async Task ASegmentOfOnlyOtherVoicesIsNotRecognized()
    {
        var (result, engine, _) = await Dictate(segment => new FilteredAudio(segment.Samples, Voiceless: true, []));
        Assert.Equal("", result.Text);
        Assert.Empty(engine.Heard);
    }

    [Fact]
    public async Task AFailingFilterDoesNotCostTheDictation()
    {
        var (result, engine, _) = await Dictate(_ => throw new InvalidOperationException("filter broke"));
        Assert.Equal("ok", result.RawText);
        Assert.Equal(Recorded, Assert.Single(engine.Heard).Length);
    }

    [Fact]
    public async Task AFilterThatFailsWhileRecordingIsDroppedAndTheRecordingRecognizedAsItIs()
    {
        var engine = new Engine(_ => "ok");
        using var worker = new AsrWorker(() => engine);
        var filter = new Filter(_ => throw new InvalidOperationException("must not be asked any more")) { FailAppend = new InvalidOperationException("filter broke") };
        var session = worker.StartSession(new AsrSessionOptions { VoiceFilter = () => filter });
        session.Append(VoiceFilterTests.Recording((2, 'u')));
        var result = await session.FinishAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ok", result.RawText);
        Assert.Equal(Recorded, Assert.Single(engine.Heard).Length);
    }

    [Fact]
    public async Task AFailingCheckKeepsTheResultOfTheRecording()
    {
        var (result, _, _) = await Dictate(_ => new FilteredAudio(Muted, false, [new VoiceSuspect(Suspects)]),
            samples => samples.Length == Suspects.Length ? throw new AsrInferenceException("gpu busy") : "ok");
        Assert.Equal("ok", result.RawText);
    }

    [Fact]
    public async Task FilesAreNotFiltered()
    {
        var (result, engine, filter) = await Dictate(_ => throw new InvalidOperationException("must not run"), isFile: true);
        Assert.Equal("ok", result.RawText);
        Assert.Equal(0, filter.Appended);
        Assert.Single(engine.Heard);
    }
}
