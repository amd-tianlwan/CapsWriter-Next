using System.Numerics;

namespace CapsWriter.Asr.Audio;

/// <summary>
/// Whisper-style log-mel features as computed by the old engine's FastWhisperMel (numpy, float64):
/// 128 Slaney mels, n_fft 400, hop 160, periodic Hann window, reflect padding, log10 with a dynamic floor.
/// </summary>
public sealed class MelExtractor
{
    public const int SampleRate = 16000;
    public const int NFft = 400;
    public const int HopLength = 160;
    public const int NMels = 128;
    private const int NFreqs = NFft / 2 + 1;

    private readonly double[] _window = new double[NFft];
    // Filters are rounded to float32 like the original (fb.astype(np.float32)), stored as [mel][freq].
    private readonly double[] _filters = new double[NMels * NFreqs];
    // Real DFT basis, [freq][n], so each bin is two dot products over the windowed frame.
    private readonly double[] _cos = new double[NFreqs * NFft];
    private readonly double[] _sin = new double[NFreqs * NFft];

    public MelExtractor()
    {
        for (int n = 0; n < NFft; n++)
            _window[n] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * n / NFft);

        for (int k = 0; k < NFreqs; k++)
        {
            for (int n = 0; n < NFft; n++)
            {
                // Reduce k*n modulo N first so the angle stays small and accurate.
                double angle = 2 * Math.PI * ((long)k * n % NFft) / NFft;
                _cos[k * NFft + n] = Math.Cos(angle);
                _sin[k * NFft + n] = Math.Sin(angle);
            }
        }

        var fb = SlaneyFilters();
        for (int m = 0; m < NMels; m++)
            for (int f = 0; f < NFreqs; f++)
                _filters[m * NFreqs + f] = fb[f, m];
    }

    /// <summary>Number of output frames for a clip of <paramref name="samples"/> samples.</summary>
    public static int FrameCount(int samples) => samples / HopLength;

    /// <summary>Returns the normalized log-mel matrix, row-major [mel][frame], in float64.</summary>
    public double[] Compute(ReadOnlySpan<float> audio, out int frames)
    {
        int n = audio.Length;
        const int pad = NFft / 2;
        if (n <= pad)
            throw new ArgumentException($"Audio is too short for mel features ({n} samples).", nameof(audio));

        // numpy 'reflect' padding: the edge sample is not repeated.
        var y = new float[n + 2 * pad];
        for (int i = 0; i < pad; i++)
        {
            y[i] = audio[pad - i];
            y[pad + n + i] = audio[n - 2 - i];
        }
        audio.CopyTo(y.AsSpan(pad));

        int allFrames = 1 + (y.Length - NFft) / HopLength;
        frames = FrameCount(n);
        var mel = new double[NMels * allFrames];
        var windowed = new double[NFft];
        var power = new double[NFreqs];

        for (int t = 0; t < allFrames; t++)
        {
            int offset = t * HopLength;
            for (int i = 0; i < NFft; i++)
                windowed[i] = y[offset + i] * _window[i];

            for (int k = 0; k < NFreqs; k++)
            {
                double re = Dot(windowed, _cos.AsSpan(k * NFft, NFft));
                double im = Dot(windowed, _sin.AsSpan(k * NFft, NFft));
                double magnitude = Hypot(re, im);
                power[k] = magnitude * magnitude;
            }

            for (int m = 0; m < NMels; m++)
                mel[m * allFrames + t] = Dot(_filters.AsSpan(m * NFreqs, NFreqs), power);
        }

        double max = double.NegativeInfinity;
        for (int i = 0; i < mel.Length; i++)
        {
            mel[i] = Math.Log10(Math.Max(mel[i], 1e-10));
            if (mel[i] > max)
                max = mel[i];
        }

        // The floor uses the maximum over all frames, including the last one that is dropped below.
        double floor = max - 8.0;
        var result = new double[NMels * frames];
        for (int m = 0; m < NMels; m++)
        {
            for (int t = 0; t < frames; t++)
            {
                double v = Math.Max(mel[m * allFrames + t], floor);
                result[m * frames + t] = (v + 4.0) / 4.0;
            }
        }
        return result;
    }

    private static double Hypot(double x, double y)
    {
        x = Math.Abs(x);
        y = Math.Abs(y);
        if (x < y)
            (x, y) = (y, x);
        if (x == 0)
            return 0;
        double r = y / x;
        return x * Math.Sqrt(1 + r * r);
    }

    private static double Dot(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        int i = 0;
        double sum = 0;
        if (Vector.IsHardwareAccelerated && a.Length >= Vector<double>.Count)
        {
            var acc = Vector<double>.Zero;
            int last = a.Length - Vector<double>.Count;
            for (; i <= last; i += Vector<double>.Count)
                acc += new Vector<double>(a.Slice(i)) * new Vector<double>(b.Slice(i));
            sum = Vector.Sum(acc);
        }
        for (; i < a.Length; i++)
            sum += a[i] * b[i];
        return sum;
    }

    // librosa/torchaudio Slaney mel filterbank, as generated by FastWhisperMel._generate_filters.
    private static double[,] SlaneyFilters()
    {
        const double fMin = 0, fMax = SampleRate / 2;
        var allFreqs = Linspace(0, SampleRate / 2, NFreqs);
        var mPts = Linspace(HzToMel(fMin), HzToMel(fMax), NMels + 2);
        var fPts = new double[mPts.Length];
        for (int i = 0; i < mPts.Length; i++)
            fPts[i] = MelToHz(mPts[i]);

        var fDiff = new double[fPts.Length - 1];
        for (int i = 0; i < fDiff.Length; i++)
            fDiff[i] = fPts[i + 1] - fPts[i];

        var fb = new double[NFreqs, NMels];
        for (int f = 0; f < NFreqs; f++)
        {
            for (int m = 0; m < NMels; m++)
            {
                double down = -1.0 * (fPts[m] - allFreqs[f]) / fDiff[m];
                double up = (fPts[m + 2] - allFreqs[f]) / fDiff[m + 1];
                double v = Math.Max(0, Math.Min(down, up));
                double enorm = 2.0 / (fPts[m + 2] - fPts[m]);
                fb[f, m] = (float)(v * enorm);
            }
        }
        return fb;
    }

    private static double[] Linspace(double start, double stop, int num)
    {
        var y = new double[num];
        double step = (stop - start) / (num - 1);
        for (int i = 0; i < num; i++)
            y[i] = i * step + start;
        y[num - 1] = stop;
        return y;
    }

    private const double FSp = 200.0 / 3;
    private const double MinLogHz = 1000.0;
    private static readonly double LogStep = Math.Log(6.4) / 27.0;
    private const double MinLogMel = MinLogHz / FSp;

    private static double HzToMel(double freq)
        => freq >= MinLogHz ? MinLogMel + Math.Log(freq / MinLogHz) / LogStep : freq / FSp;

    private static double MelToHz(double mel)
        => mel >= MinLogMel ? MinLogHz * Math.Exp(LogStep * (mel - MinLogMel)) : FSp * mel;
}
