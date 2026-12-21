namespace CapsWriter.Asr.Voice;

public enum VoiceVerdict
{
    /// <summary>The user's speech, or nothing says otherwise: the audio stays as it is.</summary>
    Keep,
    /// <summary>Much quieter than the user and unlike the voice: somebody else.</summary>
    Mute,
}

/// <summary>
/// The thresholds, measured on the user's recordings and on mixtures of the official test sets
/// (docs/tse-evaluation.md; tools/eval/tse_speakers.py holds the same numbers for the evaluation).
/// </summary>
public sealed record VoiceDetectorSettings
{
    /// <summary>An island this many dB below the user's level is somebody further away, unless it sounds like the user.</summary>
    public double QuietDb { get; init; } = -8;
    /// <summary>The cosine from which an island of 1.5 s or more surely is the user: its level is what the others are compared with.</summary>
    public double Sure { get; init; } = 0.5;
    /// <summary>
    /// A quiet island with a cosine above this is the user speaking softly. Under 1.5 s the comparison is less
    /// steady (a third of the user's own short islands score 0.45 or less, one in a hundred 0.30 or less), so a short
    /// island has to be less like the voice: <see cref="UnlikeShort"/>.
    /// </summary>
    public double Unlike { get; init; } = 0.45;
    public double UnlikeShort { get; init; } = 0.30;
    /// <summary>Muting keeps this far from the speech that stays (seconds).</summary>
    public double GuardSeconds { get; init; } = 0.1;

    public static VoiceDetectorSettings Default { get; } = new();
}

/// <summary>One island of sound with what is known about it.</summary>
public sealed class VoiceIsland
{
    public required long Start { get; init; }
    public required long End { get; init; }
    /// <summary>dB of its sound, without the short pauses inside.</summary>
    public required double LevelDb { get; init; }
    /// <summary>Cosine to the user's voice; null when it is too short to compare.</summary>
    public float? Score { get; set; }
    /// <summary>Set once, when the audio around it goes to the recognizer.</summary>
    public VoiceVerdict? Verdict { get; set; }
    /// <summary>The island by itself for the recognizer to listen to, once it looks like somebody else's.</summary>
    public VoiceSuspect? Suspect { get; set; }

    public double Seconds => (End - Start) / (double)SegmentBuffer.SampleRate;
}

/// <summary>
/// A stretch that would be muted, as recorded, with a little of the pause around it. <see cref="Heard"/> is what the
/// recognizer writes for it alone: null until it has listened, empty when there are no words in it.
/// </summary>
public sealed class VoiceSuspect(float[] clip)
{
    public float[] Clip { get; } = clip;
    public string? Heard { get; set; }
}

/// <summary>
/// Whose voice an island is, by level and voice together. The user's own islands are within a few dB of each other
/// (5th percentile 4.6 dB below the median on the user's recordings), a speaker further from the microphone is
/// 4 to 14 dB quieter, and the short phrases such a speaker throws in are too short for the voice alone to tell.
/// Only what is both much quieter and unlike the voice is muted, and only once an island of the same recording
/// surely is the user's. The voice alone never mutes: a rule that did (a cosine of 0.25 or less at any level) took
/// out a speaker as loud as the user in the evaluation, and would take out the user on a day their voice does not
/// match the profile - a cold, another microphone - which no check after it can tell from somebody else.
/// </summary>
public static class VoiceDetector
{
    /// <summary>The level the others are compared with: the median of the islands that surely are the user's; null without one.</summary>
    public static double? Reference(IEnumerable<VoiceIsland> islands, VoiceDetectorSettings settings)
    {
        var levels = islands.Where(i => i.Score >= settings.Sure && i.Seconds >= 1.5).Select(i => i.LevelDb).Order().ToList();
        if (levels.Count == 0) return null;
        return levels.Count % 2 == 1 ? levels[levels.Count / 2] : (levels[levels.Count / 2 - 1] + levels[levels.Count / 2]) / 2;
    }

    public static VoiceVerdict Decide(VoiceIsland island, double? reference, VoiceDetectorSettings settings)
    {
        // Too short to compare: it stays whatever its level. The last syllable of a sentence is often a separate, much
        // quieter island, and muting those lost the user's own "了" and "到".
        if (reference is not { } level || island.Score is not { } score || island.LevelDb - level > settings.QuietDb)
            return VoiceVerdict.Keep;
        return score <= (island.Seconds < 1.5 ? settings.UnlikeShort : settings.Unlike) ? VoiceVerdict.Mute : VoiceVerdict.Keep;
    }

    /// <summary>
    /// The samples of [start, end) to mute, or null when there are none: a muted island mutes its whole pause, up to
    /// the guard from the speech that stays on either side, because the detector hears only the loudest part of a
    /// faint voice while the recognizer writes down all of it.
    /// </summary>
    public static bool[]? Plan(IReadOnlyList<VoiceIsland> islands, long start, long end, VoiceDetectorSettings settings)
    {
        int guard = (int)(settings.GuardSeconds * SegmentBuffer.SampleRate);
        bool[]? plan = null;
        var ordered = islands.OrderBy(i => i.Start).ToList();
        for (int index = 0; index < ordered.Count; index++)
        {
            var island = ordered[index];
            if (island.Verdict != VoiceVerdict.Mute) continue;
            var before = ordered.Take(index).LastOrDefault(i => i.Verdict != VoiceVerdict.Mute);
            var after = ordered.Skip(index + 1).FirstOrDefault(i => i.Verdict != VoiceVerdict.Mute);
            long from = Math.Max(start, before is null ? 0 : Math.Min(island.Start, before.End + guard));
            long to = Math.Min(end, after is null ? long.MaxValue : Math.Max(island.End, after.Start - guard));
            if (to <= from) continue;
            plan ??= new bool[end - start];
            plan.AsSpan((int)(from - start), (int)(to - from)).Fill(true);
        }
        return plan;
    }
}
