namespace CapsWriter.Asr;

/// <summary>Why a segment ends where it does.</summary>
public enum SegmentCut
{
    /// <summary>In a pause of the speech; the next segment starts right after it.</summary>
    Pause,
    /// <summary>At the length limit; the next segment repeats the overlap before the cut.</summary>
    Limit,
    /// <summary>The rest of the recording when it finished.</summary>
    Final,
}

/// <summary>Audio cut from one recording; <paramref name="Start"/> counts samples since the recording began.</summary>
public sealed record AudioSegment(float[] Samples, long Start, SegmentCut Cut)
{
    /// <summary>The previous segment also holds the start of this one, so their texts are merged rather than joined.</summary>
    public bool OverlapsPrevious { get; init; }

    /// <summary>How much of the recording had arrived when the segment was cut, in samples.</summary>
    public long ReadyAt { get; init; }

    /// <summary>No frame of the segment sounded like speech.</summary>
    public bool Silent { get; init; }

    public long End => Start + Samples.Length;

    public double Seconds => Samples.Length / (double)SegmentBuffer.SampleRate;
}

/// <summary>Cuts the audio of one recording into recognition segments while it arrives.</summary>
public interface ISegmenter
{
    long TotalSamples { get; }

    /// <summary>Appends audio and returns the segments that became complete (usually none).</summary>
    List<AudioSegment> Append(ReadOnlySpan<float> samples);

    /// <summary>Returns the remaining audio as the final segment.</summary>
    AudioSegment TakeFinal();
}
