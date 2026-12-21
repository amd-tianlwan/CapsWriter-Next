using System.Text.RegularExpressions;
using CapsWriter.Core.Text;

namespace CapsWriter.Asr;

/// <summary>
/// Buffers the 16 kHz audio of one recording and cuts it like the old server's AudioCache:
/// whenever 68 s are buffered, a 64 s segment is emitted and the buffer advances by 60 s.
/// The rest becomes the final segment, so recordings up to 68 s are recognized in one pass.
/// </summary>
public sealed class SegmentBuffer : ISegmenter
{
    public const int SampleRate = 16000;

    private readonly int _threshold;
    private readonly int _segment;
    private readonly int _stride;
    private float[] _buffer = new float[SampleRate * 8];
    private int _length;
    private bool _emitted;

    /// <summary>Start of the buffer, in samples since the recording began.</summary>
    public long Offset { get; private set; }

    public long TotalSamples => Offset + _length;

    public SegmentBuffer(int segmentSeconds = 60, int overlapSeconds = 4)
    {
        Validate(segmentSeconds, overlapSeconds);
        _threshold = (segmentSeconds + 2 * overlapSeconds) * SampleRate;
        _segment = (segmentSeconds + overlapSeconds) * SampleRate;
        _stride = segmentSeconds * SampleRate;
    }

    private static void Validate(int segmentSeconds, int overlapSeconds)
    {
        if (segmentSeconds <= 0 || overlapSeconds < 0 || (long)segmentSeconds + 2L * overlapSeconds > 80)
            throw new ArgumentOutOfRangeException(nameof(segmentSeconds), "Recognition segments must fit within 80 seconds.");
    }

    /// <summary>Appends audio and returns the segments that became complete (usually none).</summary>
    public List<AudioSegment> Append(ReadOnlySpan<float> samples)
    {
        if (_length + samples.Length > _buffer.Length)
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + samples.Length));
        samples.CopyTo(_buffer.AsSpan(_length));
        _length += samples.Length;

        var ready = new List<AudioSegment>();
        while (_length >= _threshold)
        {
            ready.Add(new AudioSegment(_buffer.AsSpan(0, _segment).ToArray(), Offset, SegmentCut.Limit)
                { OverlapsPrevious = _emitted, ReadyAt = Offset + _threshold });
            _emitted = true;
            _buffer.AsSpan(_stride, _length - _stride).CopyTo(_buffer);
            _length -= _stride;
            Offset += _stride;
        }
        return ready;
    }

    /// <summary>Returns the remaining audio as the final segment and resets the buffer.</summary>
    public AudioSegment TakeFinal()
    {
        var final = new AudioSegment(_buffer.AsSpan(0, _length).ToArray(), Offset, SegmentCut.Final)
            { OverlapsPrevious = _emitted, ReadyAt = Offset + _length };
        Offset += _length;
        _length = 0;
        return final;
    }

    /// <summary>Segment boundaries for a whole clip of <paramref name="samples"/> samples.</summary>
    public static List<(int Start, int End)> Plan(int samples, int segmentSeconds = 60, int overlapSeconds = 4)
    {
        Validate(segmentSeconds, overlapSeconds);
        if (samples < 0) throw new ArgumentOutOfRangeException(nameof(samples));
        int threshold = (segmentSeconds + 2 * overlapSeconds) * SampleRate;
        int segment = (segmentSeconds + overlapSeconds) * SampleRate;
        int stride = segmentSeconds * SampleRate;
        var list = new List<(int, int)>();
        int start = 0;
        while (samples - start >= threshold)
        {
            list.Add((start, start + segment));
            start += stride;
        }
        list.Add((start, samples));
        return list;
    }
}

/// <summary>Joins segment texts like the old pipeline (simple text merge) and formats the final result.</summary>
public sealed partial class TranscriptAssembler
{
    /// <summary>Segments shorter than 0.1 s are skipped, as the old server did.</summary>
    public const int MinSegmentSamples = 1600;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public string Text { get; private set; } = "";

    /// <summary>
    /// Adds the next segment's text. Overlapping segments are merged on their common words; a segment cut in a pause
    /// is joined, because the merge would also drop words the speaker really repeated across the cut, and the full
    /// stop before the cut becomes what <paramref name="join"/> says.
    /// </summary>
    public void Add(string rawSegmentText, bool overlapsPrevious = true, PauseJoin join = PauseJoin.Keep)
    {
        var segment = Whitespace().Replace(PyText.Strip(rawSegmentText.Replace("@@", "")), " ");
        Text = overlapsPrevious ? TextMerger.Merge(Text, segment) : Join(Text, segment, join);
    }

    public static string Join(string previous, string next, PauseJoin join)
    {
        if (previous.Length == 0) return next;
        if (next.Length == 0) return previous;
        // Questions, exclamations and trailing dots say something about the sentence; only a plain full stop is the cut's doing.
        bool stop = previous[^1] == '。' || previous[^1] == '.' && previous.Length > 1 && char.IsLetterOrDigit(previous[^2]);
        if (stop && join != PauseJoin.Keep)
            previous = previous[..^1] + (join == PauseJoin.Comma ? (previous[^1] == '。' ? "，" : ",") : "");
        if (previous.Length == 0) return next;
        char last = previous[^1], first = next[0];
        bool latinWords = (char.IsAsciiLetterOrDigit(last) || last is '.' or ',' or '!' or '?' or ';' or ':') && char.IsAsciiLetterOrDigit(first);
        return latinWords ? previous + " " + next : previous + next;
    }

    public string Format(bool convertNumbers = true, bool adjustSpacing = true, Action<string>? warn = null)
        => TextFormatter.Format(Text, convertNumbers, adjustSpacing, warn);
}
