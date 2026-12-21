namespace CapsWriter.Core.Output;

/// <summary>Time-based envelopes keep microphone updates smooth at different display refresh rates.</summary>
public sealed class IndicatorWaveform
{
    private readonly double[] _targets;
    private readonly double[] _values;

    public IndicatorWaveform(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        _targets = new double[count];
        _values = new double[count];
    }

    public int Count => _values.Length;
    public double this[int index] => _values[index];

    public void Push(double level)
    {
        Array.Copy(_targets, 1, _targets, 0, _targets.Length - 1);
        _targets[^1] = double.IsFinite(level) ? Math.Clamp(level, 0, 1) : 0;
    }

    public void Advance(TimeSpan elapsed)
    {
        double seconds = Math.Max(0, elapsed.TotalSeconds);
        for (int i = 0; i < _values.Length; i++)
        {
            double timeConstant = _targets[i] > _values[i] ? 0.045 : 0.10;
            _values[i] += (_targets[i] - _values[i]) * (1 - Math.Exp(-seconds / timeConstant));
        }
    }

    public void Snap() => Array.Copy(_targets, _values, _values.Length);

    public void Reset()
    {
        Array.Clear(_targets);
        Array.Clear(_values);
    }
}
