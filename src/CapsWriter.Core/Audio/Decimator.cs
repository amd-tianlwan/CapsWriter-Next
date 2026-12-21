namespace CapsWriter.Core.Audio;

/// <summary>
/// Streaming 48 kHz → 16 kHz decimator with a Kaiser-windowed FIR low-pass (old core/client/audio/decimator.py).
/// Filter state carries across blocks, so use one instance per recording.
/// </summary>
public sealed class Decimator
{
    private readonly float[] _reversed;
    private readonly int _factor;
    private float[] _history;
    private int _phase;

    public Decimator(int factor = 3, int rate = 48000, double cutoff = 7700.0, int taps = 401, double beta = 8.0)
    {
        var h = new double[taps];
        double sum = 0;
        double i0Beta = BesselI0(beta);
        for (int i = 0; i < taps; i++)
        {
            double n = i - (taps - 1) / 2.0;
            double x = 2 * cutoff / rate * n;
            double sinc = x == 0 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
            double r = 2.0 * i / (taps - 1) - 1;
            double kaiser = BesselI0(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / i0Beta;
            h[i] = sinc * kaiser;
            sum += h[i];
        }
        _reversed = new float[taps];
        for (int i = 0; i < taps; i++)
            _reversed[taps - 1 - i] = (float)(h[i] / sum);
        _factor = factor;
        _history = new float[taps - 1];
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, half = x / 2;
        for (int k = 1; k < 500; k++)
        {
            term *= half / k;
            double t2 = term * term;
            sum += t2;
            if (t2 < sum * 1e-17)
                break;
        }
        return sum;
    }

    /// <summary>Takes a 48 kHz mono block and returns the matching 16 kHz samples.</summary>
    public float[] Process(ReadOnlySpan<float> x)
    {
        if (x.Length == 0)
            return [];
        int hl = _history.Length, taps = _reversed.Length;
        var buf = new float[hl + x.Length];
        _history.CopyTo(buf, 0);
        x.CopyTo(buf.AsSpan(hl));

        int count = _phase < x.Length ? (x.Length - _phase + _factor - 1) / _factor : 0;
        var output = new float[count];
        for (int o = 0, k = _phase; o < count; o++, k += _factor)
        {
            double acc = 0;
            var window = buf.AsSpan(k, taps);
            for (int j = 0; j < taps; j++)
                acc += window[j] * _reversed[j];
            output[o] = (float)acc;
        }

        _history = buf[^hl..];
        _phase = ((_phase - x.Length) % _factor + _factor) % _factor;
        return output;
    }
}
