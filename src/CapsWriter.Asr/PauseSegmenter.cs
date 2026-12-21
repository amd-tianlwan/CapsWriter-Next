namespace CapsWriter.Asr;

/// <summary>
/// Cuts a recording in its pauses while it arrives, so most of it is recognized before the key is released. A pause
/// cuts once the open segment has reached the minimum length; without one, the segment is cut at the length limit
/// where its last seconds are quietest, and the next segment repeats an overlap before that point. Every decision
/// falls on a 20 ms frame, so the cuts do not depend on how the audio arrives.
/// </summary>
public sealed class PauseSegmenter : ISegmenter
{
    private const int Frame = SpeechActivity.FrameSamples;
    // A pause ends only after 60 ms of speech, so a click does not end it.
    private const int SpeechFrames = 3;
    // The cut at the length limit goes to the quietest 100 ms of the last 3 s.
    private const int QuietFrames = 5, SearchFrames = 150;

    private readonly SpeechActivity _activity = new();
    private readonly long _minFrames, _maxFrames, _pauseFrames, _overlapFrames, _pointFrames;
    private readonly List<float> _energy = [];
    private float[] _buffer = new float[SegmentBuffer.SampleRate * 8];
    private int _length;
    private long _start;
    private bool _overlapsPrevious, _speech, _pauseCut;
    private int _speechRun;
    private long _pauseRun, _pauseStart;
    private List<AudioSegment> _ready = [];

    public PauseSegmenter(SegmentationProfile profile)
    {
        static long Frames(double seconds) => (long)Math.Round(seconds / SpeechActivity.FrameSeconds);
        _minFrames = Frames(profile.MinSegmentSeconds);
        _maxFrames = Frames(profile.MaxSegmentSeconds);
        _pauseFrames = Math.Max(2, Frames(profile.PauseSeconds));
        _pointFrames = profile.RecognizeAfterSeconds > 0 ? Math.Max(2, Frames(profile.RecognizeAfterSeconds)) : _pauseFrames;
        _overlapFrames = Frames(profile.OverlapSeconds);
        if (!profile.AtPauses || _minFrames < 0 || _maxFrames <= _minFrames || _overlapFrames < 0
            || _overlapFrames + SearchFrames >= _maxFrames || profile.MaxSegmentSeconds + profile.OverlapSeconds > 80)
            throw new ArgumentOutOfRangeException(nameof(profile), "Pause segments must fit within 80 seconds.");
    }

    public long TotalSamples => _start + _length;

    /// <summary>The end of the last frame that sounded like speech, in samples since the recording began.</summary>
    public long LastSpeechEnd { get; private set; }

    /// <summary>
    /// The middle of the latest pause of <see cref="SegmentationProfile.RecognizeAfterSeconds"/> in the open segment,
    /// where it can be recognized before the release even if it is too short to be cut; 0 if none.
    /// </summary>
    public long PausePoint { get; private set; }

    public List<AudioSegment> Append(ReadOnlySpan<float> samples)
    {
        if (_length + samples.Length > _buffer.Length)
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + samples.Length));
        samples.CopyTo(_buffer.AsSpan(_length));
        _length += samples.Length;
        var ready = _ready = [];
        _activity.Append(samples, OnFrame);
        return ready;
    }

    /// <summary>The open segment up to <paramref name="end"/>, as it would be recognized if the recording ended there.</summary>
    public AudioSegment? Open(long end)
    {
        if (end <= _start || end > TotalSamples)
            return null;
        return new AudioSegment(_buffer.AsSpan(0, (int)(end - _start)).ToArray(), _start, SegmentCut.Final)
            { OverlapsPrevious = _overlapsPrevious, ReadyAt = TotalSamples };
    }

    public AudioSegment TakeFinal()
    {
        var final = new AudioSegment(_buffer.AsSpan(0, _length).ToArray(), _start, SegmentCut.Final)
            { OverlapsPrevious = _overlapsPrevious, ReadyAt = TotalSamples, Silent = LastSpeechEnd <= _start };
        _start += _length;
        _length = 0;
        return final;
    }

    /// <summary>The segments of a whole clip: the same as when it arrives in any blocks.</summary>
    public static List<AudioSegment> Plan(ReadOnlySpan<float> audio, SegmentationProfile profile)
    {
        var segmenter = new PauseSegmenter(profile);
        var segments = segmenter.Append(audio);
        segments.Add(segmenter.TakeFinal());
        return segments;
    }

    private void OnFrame(double db, bool speech)
    {
        long frame = _energy.Count;
        _energy.Add((float)db);
        long end = (frame + 1) * Frame;
        if (speech)
            LastSpeechEnd = end;
        _speechRun = speech ? _speechRun + 1 : 0;
        if (_speechRun >= SpeechFrames)
        {
            _speech = true;
            _pauseRun = 0;
            _pauseCut = false;
        }
        else if (_pauseRun++ == 0)
        {
            _pauseStart = frame;
        }

        if (_speech && _pauseRun == _pointFrames && (_pauseStart + _pointFrames / 2) * Frame > _start)
            PausePoint = (_pauseStart + _pointFrames / 2) * Frame;
        if (_speech && _pauseRun == _pauseFrames)
        {
            long cut = (_pauseStart + _pauseFrames / 2) * Frame;
            if (!_pauseCut && cut - _start >= _minFrames * Frame)
            {
                _pauseCut = true;
                Cut(cut, cut, SegmentCut.Pause, end);
            }
        }
        if (end - _start >= _maxFrames * Frame)
        {
            long cut = QuietestFrame(frame) * Frame;
            Cut(cut, cut - _overlapFrames * Frame, SegmentCut.Limit, end);
        }
    }

    private long QuietestFrame(long frame)
    {
        long first = Math.Max(_start / Frame + _overlapFrames + 1, frame - SearchFrames + 1);
        long best = frame;
        double quietest = double.MaxValue;
        for (long f = first; f + QuietFrames - 1 <= frame; f++)
        {
            double sum = 0;
            for (int k = 0; k < QuietFrames; k++)
                sum += _energy[(int)(f + k)];
            if (sum < quietest)
            {
                quietest = sum;
                best = f + QuietFrames / 2;
            }
        }
        return best;
    }

    private void Cut(long cut, long nextStart, SegmentCut reason, long readyAt)
    {
        _ready.Add(new AudioSegment(_buffer.AsSpan(0, (int)(cut - _start)).ToArray(), _start, reason)
            { OverlapsPrevious = _overlapsPrevious, ReadyAt = readyAt });
        int keep = (int)(nextStart - _start);
        _buffer.AsSpan(keep, _length - keep).CopyTo(_buffer);
        _length -= keep;
        _start = nextStart;
        _overlapsPrevious = reason == SegmentCut.Limit;
        if (reason == SegmentCut.Pause)
            _speech = false;
    }
}
