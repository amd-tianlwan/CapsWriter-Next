namespace CapsWriter.Asr;

/// <summary>
/// Speech or pause for every 20 ms frame of 16 kHz audio: the frame energy against a noise floor that follows the
/// room, dropping quickly to quiet frames and rising slowly through speech.
/// </summary>
public sealed class SpeechActivity
{
    public const int FrameSamples = SegmentBuffer.SampleRate / 50;
    public const double FrameSeconds = FrameSamples / (double)SegmentBuffer.SampleRate;

    // Digital silence would pull the floor so low that ordinary microphone noise counted as speech.
    private const double QuietestDb = -75;
    private const double MinMarginDb = 6;

    /// <summary>How far the threshold rises from the floor towards the level of the speech so far, for cutting in pauses.</summary>
    public const double DefaultLevelShare = 0.3;

    private readonly double _levelShare;
    private readonly float[] _frame = new float[FrameSamples];
    private int _filled;
    private double _floor = double.NaN, _level;

    /// <summary>
    /// <paramref name="levelShare"/> 0 keeps every sound a few dB over the floor: a second speaker further from the
    /// microphone is below the default threshold, and the recognizer still writes down what they say.
    /// </summary>
    public SpeechActivity(double levelShare = DefaultLevelShare) => _levelShare = levelShare;

    /// <summary>Frames completed so far.</summary>
    public long Frames { get; private set; }

    /// <summary>Appends audio and reports every completed frame with its energy in dB and whether it is speech.</summary>
    public void Append(ReadOnlySpan<float> samples, Action<double, bool> frame)
    {
        while (!samples.IsEmpty)
        {
            int take = Math.Min(FrameSamples - _filled, samples.Length);
            samples[..take].CopyTo(_frame.AsSpan(_filled));
            _filled += take;
            samples = samples[take..];
            if (_filled < FrameSamples)
                break;
            _filled = 0;
            double db = Energy(_frame);
            bool speech = Classify(db);
            Frames++;
            frame(db, speech);
        }
    }

    public static double Energy(ReadOnlySpan<float> frame)
    {
        double sum = 0;
        foreach (float v in frame)
            sum += v * (double)v;
        return Math.Max(QuietestDb, 10 * Math.Log10(sum / Math.Max(1, frame.Length) + 1e-12));
    }

    private bool Classify(double db)
    {
        if (double.IsNaN(_floor))
        {
            _floor = db;
            _level = db + 20;
        }
        _floor += (db < _floor ? 0.25 : 0.002) * (db - _floor);
        _level += (db > _level ? 0.25 : 0.002) * (db - _level);
        return db > _floor + Math.Max(MinMarginDb, _levelShare * (_level - _floor));
    }

    /// <summary>The speech flag of every whole frame of a clip.</summary>
    public static bool[] Analyze(ReadOnlySpan<float> audio)
    {
        var activity = new SpeechActivity();
        var speech = new List<bool>(audio.Length / FrameSamples + 1);
        activity.Append(audio, (_, isSpeech) => speech.Add(isSpeech));
        return [.. speech];
    }
}
