namespace CapsWriter.Asr;

/// <summary>
/// The full stop that ends the text before a pause cut. The model ends every segment as if the speaker had finished,
/// so where the cut fell inside a sentence that stop would split it.
/// </summary>
public enum PauseJoin
{
    Keep,
    /// <summary>A comma: the cut becomes a clause boundary.</summary>
    Comma,
    /// <summary>Nothing: the two texts run on, and polishing places the punctuation.</summary>
    Drop,
}

/// <summary>
/// How a recording is cut for recognition. The dictation values live in code, not in config.json, so the speech
/// evaluation (tests/CapsWriter.AsrEval) measures what the app runs.
/// </summary>
public sealed record SegmentationProfile
{
    /// <summary>Cut in pauses while recording; otherwise in fixed windows (<see cref="SegmentBuffer"/>).</summary>
    public bool AtPauses { get; init; } = true;

    /// <summary>A pause cuts only once the open segment is this long; shorter recordings are recognized in one pass.</summary>
    public double MinSegmentSeconds { get; init; } = 10;

    /// <summary>Without a pause the segment is cut here, where the last seconds are quietest, with an overlap.</summary>
    public double MaxSegmentSeconds { get; init; } = 28;

    /// <summary>The shortest silence that counts as a pause.</summary>
    public double PauseSeconds { get; init; } = 0.5;

    /// <summary>Audio repeated before a cut at the length limit, so the two texts can be merged.</summary>
    public double OverlapSeconds { get; init; } = 2;

    /// <summary>What becomes of the full stop before a pause cut.</summary>
    public PauseJoin JoinAtPauses { get; init; } = PauseJoin.Comma;

    /// <summary>The previous segment's text goes into the recognition context of the next one.</summary>
    public bool PreviousTextAsContext { get; init; }

    /// <summary>
    /// The open segment is recognized in each pause while the recognizer is idle; if nothing but silence follows
    /// before the key is released, that result is the final segment.
    /// </summary>
    public bool RecognizeAtPauses { get; init; }

    /// <summary>The silence after which the open segment is recognized in a pause; 0 uses <see cref="PauseSeconds"/>.</summary>
    public double RecognizeAfterSeconds { get; init; }

    public int FixedSegmentSeconds { get; init; } = 60;
    public int FixedOverlapSeconds { get; init; } = 4;

    /// <summary>The old server's windows: 64 s segments with a 60 s stride once 68 s are buffered.</summary>
    public static SegmentationProfile Fixed(int segmentSeconds = 60, int overlapSeconds = 4) =>
        new() { AtPauses = false, FixedSegmentSeconds = segmentSeconds, FixedOverlapSeconds = overlapSeconds };

    /// <summary>Dictation: the values chosen by the speech evaluation.</summary>
    public static readonly SegmentationProfile Dictation = new();

    public ISegmenter Create() => AtPauses ? new PauseSegmenter(this) : new SegmentBuffer(FixedSegmentSeconds, FixedOverlapSeconds);

    public override string ToString() => AtPauses
        ? $"pauses(min {MinSegmentSeconds:0.#}s, pause {PauseSeconds:0.##}s, max {MaxSegmentSeconds:0.#}s, overlap {OverlapSeconds:0.#}s" +
          (JoinAtPauses == PauseJoin.Keep ? "" : $", {JoinAtPauses.ToString().ToLowerInvariant()} at cuts") +
          (PreviousTextAsContext ? ", previous text" : "") +
          (RecognizeAtPauses ? $", recognize after {(RecognizeAfterSeconds > 0 ? RecognizeAfterSeconds : PauseSeconds):0.##}s of pause" : "") + ")"
        : $"fixed({FixedSegmentSeconds}s, overlap {FixedOverlapSeconds}s)";
}
