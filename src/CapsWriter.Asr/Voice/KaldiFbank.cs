namespace CapsWriter.Asr.Voice;

/// <summary>
/// Kaldi log mel filterbank features as the speaker model was trained on and as Sherpa ONNX feeds it: 16 kHz, 25 ms
/// frames every 10 ms centred on the hop (snip_edges off, reflected at the ends), DC removed, pre-emphasis 0.97,
/// Povey window, 512-point power spectrum, 80 triangular filters from 20 Hz to 7600 Hz on Kaldi's mel scale.
/// </summary>
public sealed class KaldiFbank
{
    public const int Bins = 80;
    private const int FrameLength = 400, FrameShift = 160, Fft = 512, Half = Fft / 2;
    private const double Preemphasis = 0.97, LowHz = 20, HighHz = 7600;
    // Kaldi floors the filter energies at the float epsilon before the logarithm.
    private const double EnergyFloor = 1.1920929e-7;

    private readonly double[] _window = new double[FrameLength];
    private readonly (int First, double[] Weights)[] _filters = new (int, double[])[Bins];
    private readonly double[] _cos = new double[Half], _sin = new double[Half];
    private readonly int[] _reversed = new int[Fft];

    public KaldiFbank()
    {
        for (int i = 0; i < FrameLength; i++)
            _window[i] = Math.Pow(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FrameLength - 1)), 0.85);

        static double Mel(double hz) => 1127.0 * Math.Log(1.0 + hz / 700.0);
        double low = Mel(LowHz), delta = (Mel(HighHz) - low) / (Bins + 1);
        double binWidth = SegmentBuffer.SampleRate / (double)Fft;
        for (int bin = 0; bin < Bins; bin++)
        {
            double left = low + bin * delta, center = left + delta, right = center + delta;
            int first = -1, last = -1;
            var weights = new double[Half];
            for (int i = 0; i < Half; i++)
            {
                double mel = Mel(binWidth * i);
                if (mel <= left || mel >= right) continue;
                weights[i] = mel <= center ? (mel - left) / (center - left) : (right - mel) / (right - center);
                if (first < 0) first = i;
                last = i;
            }
            _filters[bin] = first < 0 ? (0, []) : (first, weights[first..(last + 1)]);
        }

        for (int k = 0; k < Half; k++)
        {
            _cos[k] = Math.Cos(2 * Math.PI * k / Fft);
            _sin[k] = Math.Sin(2 * Math.PI * k / Fft);
        }
        int bits = int.Log2(Fft);
        for (int i = 0; i < Fft; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
                r |= ((i >> b) & 1) << (bits - 1 - b);
            _reversed[i] = r;
        }
    }

    public static int FrameCount(int samples) => (samples + FrameShift / 2) / FrameShift;

    /// <summary>The features of a clip, row-major [frame][bin].</summary>
    public float[] Compute(ReadOnlySpan<float> audio, out int frames)
    {
        frames = FrameCount(audio.Length);
        var features = new float[frames * Bins];
        if (audio.IsEmpty) return features;
        var re = new double[Fft];
        var im = new double[Fft];
        var frame = new double[FrameLength];
        var power = new double[Half];
        for (int f = 0; f < frames; f++)
        {
            int start = f * FrameShift + FrameShift / 2 - FrameLength / 2;
            double mean = 0;
            for (int s = 0; s < FrameLength; s++)
            {
                int at = start + s;
                while (at < 0 || at >= audio.Length)
                    at = at < 0 ? -at - 1 : 2 * audio.Length - 1 - at;
                frame[s] = audio[at];
                mean += frame[s];
            }
            mean /= FrameLength;
            for (int s = 0; s < FrameLength; s++)
                frame[s] -= mean;
            for (int s = FrameLength - 1; s > 0; s--)
                frame[s] -= Preemphasis * frame[s - 1];
            frame[0] -= Preemphasis * frame[0];

            Array.Clear(re);
            Array.Clear(im);
            for (int s = 0; s < FrameLength; s++)
                re[_reversed[s]] = frame[s] * _window[s];
            Transform(re, im);
            for (int k = 0; k < Half; k++)
                power[k] = re[k] * re[k] + im[k] * im[k];

            for (int bin = 0; bin < Bins; bin++)
            {
                var (first, weights) = _filters[bin];
                double energy = 0;
                for (int i = 0; i < weights.Length; i++)
                    energy += weights[i] * power[first + i];
                features[f * Bins + bin] = (float)Math.Log(Math.Max(energy, EnergyFloor));
            }
        }
        return features;
    }

    /// <summary>In-place radix-2 FFT of bit-reversed input.</summary>
    private void Transform(double[] re, double[] im)
    {
        for (int size = 2; size <= Fft; size <<= 1)
        {
            int half = size >> 1, step = Fft / size;
            for (int block = 0; block < Fft; block += size)
            {
                for (int k = 0; k < half; k++)
                {
                    double wr = _cos[k * step], wi = -_sin[k * step];
                    int a = block + k, b = a + half;
                    double tr = re[b] * wr - im[b] * wi, ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}
