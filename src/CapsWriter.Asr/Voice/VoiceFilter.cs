using System.Diagnostics;

namespace CapsWriter.Asr.Voice;

/// <summary>
/// A segment with other people's speech muted. <paramref name="Samples"/> is the segment's own array when nothing
/// was muted. <paramref name="Voiceless"/>: everything that sounded in it was somebody else. <paramref name="Suspects"/>:
/// the muted stretches by themselves, for the recognizer to say whether there are words in them; empty when nothing
/// was muted.
/// </summary>
public sealed record FilteredAudio(float[] Samples, bool Voiceless, IReadOnlyList<VoiceSuspect> Suspects)
{
    public static FilteredAudio AsRecorded(float[] samples) => new(samples, false, []);
}

/// <summary>Takes other people's speech out of one recording before it is recognized.</summary>
public interface IVoiceFilter
{
    /// <summary>The recording as it arrives, 16 kHz mono; called before the same audio is cut into segments.</summary>
    void Append(ReadOnlySpan<float> samples);

    /// <summary>
    /// The segment for the recognizer. May wait for the voice comparison of the last sound in it; called on the
    /// recognition thread.
    /// </summary>
    FilteredAudio Apply(AudioSegment segment);

    /// <summary>
    /// A stretch that looks like somebody else's and that the recognizer has not been asked to listen to: handed
    /// out once, so it can be listened to while the recording continues. Null when there is none.
    /// </summary>
    VoiceSuspect? NextSuspect();

    /// <summary>What was found and done so far, for the log.</summary>
    string Describe();
}

/// <summary>
/// Finds the islands of sound while the recording arrives (<see cref="IslandTracker"/>, on a speech detector that
/// also hears a faint second speaker), compares each with the user's voice in the background, and when a segment
/// goes to the recognizer replaces what <see cref="VoiceDetector"/> calls somebody else by room noise at the
/// recording's own level. A segment without such a stretch is untouched.
/// </summary>
public sealed class VoiceFilter : IVoiceFilter
{
    private const int Rate = SegmentBuffer.SampleRate;
    private const int Frame = SpeechActivity.FrameSamples;
    private const int Fade = Rate / 100;
    // A suspect takes this much of the pause around its island: less than the pause that separates islands, so it
    // never reaches the speech next to it.
    private const double SuspectPadSeconds = 0.2;

    private sealed record Entry(VoiceIsland Island, Task Scored);

    private readonly ISpeakerEmbedder _embedder;
    private readonly float[] _voice;
    private readonly VoiceDetectorSettings _settings;
    private readonly Lock _gate = new();
    private readonly SpeechActivity _activity = new(levelShare: 0);
    private readonly IslandTracker _tracker = new();
    private readonly List<double> _power = [];
    private readonly List<Entry> _entries = [];
    private readonly Random _random = new(5);
    private float[] _audio = new float[Rate * 16];
    private int _length;
    private double _quietPower;
    private long _quietFrames;
    private Task _scoring = Task.CompletedTask;
    private long _scoringTicks, _waitTicks;
    private volatile string? _failure;

    public VoiceFilter(ISpeakerEmbedder embedder, float[] voice, VoiceDetectorSettings? settings = null)
    {
        _embedder = embedder;
        _voice = voice;
        _settings = settings ?? VoiceDetectorSettings.Default;
    }

    /// <summary>The islands found so far, in order.</summary>
    public IReadOnlyList<VoiceIsland> Islands
    {
        get { lock (_gate) return [.. _entries.Select(e => e.Island)]; }
    }

    /// <summary>Seconds the recognition waited in <see cref="Apply"/> for voice comparisons.</summary>
    public double WaitedSeconds => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _waitTicks)).TotalSeconds;

    /// <summary>Waits until every island found so far has been compared (replays that run faster than the recording).</summary>
    public void WaitForComparisons()
    {
        Task pending;
        lock (_gate) pending = _scoring;
        pending.Wait();
    }

    public void Append(ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            if (_length + samples.Length > _audio.Length)
                Array.Resize(ref _audio, Math.Max(_audio.Length * 2, _length + samples.Length));
            samples.CopyTo(_audio.AsSpan(_length));
            _length += samples.Length;
            _activity.Append(samples, OnFrame);
        }
    }

    private void OnFrame(double db, bool sound)
    {
        double power = Math.Pow(10, db / 10);
        _power.Add(power);
        if (!sound)
        {
            _quietPower += power;
            _quietFrames++;
        }
        foreach (var part in _tracker.Add(sound))
            Add(part);
    }

    private VoiceIsland DescribePart(IslandTracker.Part part)
    {
        double sum = 0;
        int frames = 0;
        for (int i = 0; i < part.Bursts.Length; i += 2)
        {
            for (int f = part.Bursts[i]; f < part.Bursts[i + 1]; f++)
                sum += _power[f];
            frames += part.Bursts[i + 1] - part.Bursts[i];
        }
        return new VoiceIsland
        {
            Start = (long)part.Start * Frame, End = (long)part.End * Frame,
            LevelDb = 10 * Math.Log10(sum / Math.Max(1, frames) + 1e-12),
        };
    }

    // A speculative cut must not close an island or cache a verdict. Bound the median
    // by the loudest possible reference, treating all outstanding scores as unknown.
    internal bool CanSendOriginal(long start, long end)
    {
        lock (_gate)
        {
            var open = _tracker.PeekAt((int)(end / Frame)).Select(DescribePart).ToArray();
            double loudest = double.NegativeInfinity;
            double quietest = double.PositiveInfinity;
            foreach (var item in _entries)
            {
                var island = item.Island;
                if (island.Start >= end) continue;
                if (island.Verdict == VoiceVerdict.Mute) return false;
                Consider(island, !item.Scored.IsCompleted);
            }
            foreach (var island in open) Consider(island, true);
            return quietest - loudest > _settings.QuietDb;

            void Consider(VoiceIsland island, bool pending)
            {
                if (island.Seconds >= 1.5 && (pending || island.Score >= _settings.Sure))
                    loudest = Math.Max(loudest, island.LevelDb);
                if (island.End > start && island.Verdict == null && island.Seconds >= SpeakerEmbedder.MinSeconds &&
                    (pending || island.Score <= (island.Seconds < 1.5 ? _settings.UnlikeShort : _settings.Unlike)))
                    quietest = Math.Min(quietest, island.LevelDb);
            }
        }
    }

    private void Add(IslandTracker.Part part)
    {
        var island = DescribePart(part);
        var scored = Task.CompletedTask;
        if (island.Seconds >= SpeakerEmbedder.MinSeconds)
        {
            var clip = _audio.AsSpan((int)island.Start, (int)(island.End - island.Start)).ToArray();
            // One comparison at a time, in order: the recognizer needs the cores too.
            scored = _scoring = _scoring.ContinueWith(_ =>
            {
                long started = Stopwatch.GetTimestamp();
                try
                {
                    if (_embedder.Embed(clip) is { } vector)
                        island.Score = SpeakerEmbedder.Cosine(vector, _voice);
                }
                catch (Exception ex)
                {
                    // Without a comparison the island stays as it is; the recording is recognized unfiltered there.
                    _failure ??= ex.Message;
                }
                Interlocked.Add(ref _scoringTicks, Stopwatch.GetTimestamp() - started);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        _entries.Add(new Entry(island, scored));
    }

    public VoiceSuspect? NextSuspect()
    {
        lock (_gate)
        {
            // As things stand: the level to compare with can still move, and the verdict is only final in Apply.
            var compared = _entries.Where(e => e.Scored.IsCompleted).Select(e => e.Island).ToList();
            double? reference = VoiceDetector.Reference(compared, _settings);
            foreach (var island in compared)
            {
                if (island.Suspect is null && (island.Verdict ?? VoiceDetector.Decide(island, reference, _settings)) == VoiceVerdict.Mute)
                    return island.Suspect = Suspect(island);
            }
            return null;
        }
    }

    private VoiceSuspect Suspect(VoiceIsland island)
    {
        int pad = (int)(SuspectPadSeconds * Rate);
        int start = (int)Math.Max(0, island.Start - pad), end = (int)Math.Min(_length, island.End + pad);
        return new VoiceSuspect(_audio.AsSpan(start, end - start).ToArray());
    }

    public FilteredAudio Apply(AudioSegment segment)
    {
        List<Entry> known;
        lock (_gate)
        {
            // An island still open where the recording is cut is split there, so the part before the cut is judged now.
            foreach (var part in _tracker.CutAt((int)(segment.End / Frame)))
                Add(part);
            known = [.. _entries.Where(e => e.Island.Start < segment.End)];
        }
        long started = Stopwatch.GetTimestamp();
        Task.WaitAll([.. known.Select(e => e.Scored)]);
        Interlocked.Add(ref _waitTicks, Stopwatch.GetTimestamp() - started);

        lock (_gate)
        {
            var islands = known.Select(e => e.Island).ToList();
            double? reference = VoiceDetector.Reference(islands, _settings);
            foreach (var island in islands.Where(i => i.Verdict is null))
                island.Verdict = VoiceDetector.Decide(island, reference, _settings);
            var plan = VoiceDetector.Plan(islands, segment.Start, segment.End, _settings);
            if (plan is null)
                return FilteredAudio.AsRecorded(segment.Samples);
            var inside = islands.Where(i => i.End > segment.Start).ToList();
            bool voiceless = inside.All(i => i.Verdict == VoiceVerdict.Mute);
            var suspects = voiceless ? [] : inside.Where(i => i.Verdict == VoiceVerdict.Mute).Select(i => i.Suspect ??= Suspect(i)).ToList();
            return new FilteredAudio(Mute(segment.Samples, plan), voiceless, suspects);
        }
    }

    /// <summary>The segment with the planned stretches as room noise, crossfaded over 10 ms.</summary>
    private float[] Mute(float[] samples, bool[] plan)
    {
        int n = samples.Length;
        var output = (float[])samples.Clone();
        double floor = _quietFrames > 0 ? Math.Sqrt(_quietPower / _quietFrames) : 0.0005;
        var prefix = new int[n + 1];
        for (int i = 0; i < n; i++)
            prefix[i + 1] = prefix[i] + (plan[i] ? 1 : 0);
        for (int i = 0; i < n; i++)
        {
            // The share of muted samples within the 10 ms around this one; beyond the ends the plan continues as it is there.
            int from = i - Fade / 2, to = i + Fade / 2;
            int count = prefix[Math.Min(n, to)] - prefix[Math.Max(0, from)];
            if (from < 0 && plan[0]) count += -from;
            if (to > n && plan[n - 1]) count += to - n;
            if (count == 0) continue;
            float share = count / (float)Fade;
            output[i] = (float)(samples[i] * (1 - share) + Gaussian() * floor * share);
        }
        return output;
    }

    private double Gaussian()
    {
        double u1 = 1 - _random.NextDouble(), u2 = _random.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    public string Describe()
    {
        lock (_gate)
        {
            var islands = _entries.Select(e => e.Island).ToList();
            var muted = islands.Where(i => i.Verdict == VoiceVerdict.Mute).ToList();
            return $"{islands.Count} islands, {muted.Count} of other voices ({muted.Sum(i => i.Seconds):F1}s), " +
                   $"compared in {Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _scoringTicks)).TotalSeconds:F2}s, recognition waited {WaitedSeconds:F2}s" +
                   (_failure is { } failure ? $", comparison failed: {failure}" : "");
        }
    }
}

/// <summary>
/// The recognizer's check of what the filter would mute, the same steps wherever a segment is recognized
/// (AsrSession, and the replay of the evaluation). Muting changes the audio of a segment, and the recognizer then
/// often writes other words of the segment differently (9 of 100 of the user's recordings without anybody else
/// changed that way). So the segment is recognized as recorded, the muted stretches by themselves, and the muted
/// audio only when the words heard in those stretches are in the result; its result is taken when it has fewer of them.
/// </summary>
public static class VoiceCheck
{
    public enum Outcome
    {
        /// <summary>Nothing to mute: one recognition, as without the filter.</summary>
        AsRecorded,
        /// <summary>Only other voices: not recognized, no text.</summary>
        Voiceless,
        /// <summary>The recognizer hears nothing in the muted stretches that is in the result.</summary>
        NotInResult,
        /// <summary>Their words are in the result, but muting did not take them out.</summary>
        Kept,
        /// <summary>The muted audio's result is the segment's.</summary>
        Muted,
    }

    /// <summary>The suspects nobody has listened to yet, as one clip with short silences in between.</summary>
    public static float[] Unheard(IReadOnlyList<VoiceSuspect> suspects)
    {
        var clip = new List<float>();
        foreach (var suspect in suspects.Where(s => s.Heard is null))
        {
            if (clip.Count > 0) clip.AddRange(new float[SegmentBuffer.SampleRate / 5]);
            clip.AddRange(suspect.Clip);
        }
        // The recognizer takes at most one segment's length.
        int limit = SegmentBuffer.SampleRate * 28;
        return clip.Count > limit ? [.. clip.Take(limit)] : [.. clip];
    }

    /// <summary>
    /// The result of a segment. <paramref name="recognize"/> gets the audio and whether it is the segment itself
    /// (with the segment's context) or suspects alone (without); <paramref name="text"/> gives a result's text, null
    /// when the recognition failed.
    /// </summary>
    public static T Recognize<T>(FilteredAudio audio, float[] recorded, Func<float[], bool, T> recognize, Func<T, string?> text, T nothing, out Outcome outcome)
    {
        if (audio.Voiceless)
        {
            outcome = Outcome.Voiceless;
            return nothing;
        }
        var result = recognize(recorded, true);
        outcome = Outcome.AsRecorded;
        if (audio.Suspects.Count == 0 || text(result) is not { } plain)
            return result;
        outcome = Outcome.NotInResult;
        var unheard = Unheard(audio.Suspects);
        if (unheard.Length >= TranscriptAssembler.MinSegmentSamples)
        {
            // One recognition for all of them: its text stands for the first, the others have nothing of their own.
            string? heardNow = text(recognize(unheard, false));
            foreach (var suspect in audio.Suspects.Where(s => s.Heard is null))
            {
                suspect.Heard = heardNow;
                heardNow = heardNow is null ? null : "";
            }
        }
        string heard = string.Join(" ", audio.Suspects.Select(s => s.Heard).Where(h => !string.IsNullOrEmpty(h)));
        if (HeardWords.Shared(plain, heard) == 0)
            return result;
        outcome = Outcome.Kept;
        var muted = recognize(audio.Samples, true);
        if (text(muted) is not { } mutedText || !HeardWords.Confirms(plain, heard, mutedText))
            return result;
        outcome = Outcome.Muted;
        return muted;
    }
}
