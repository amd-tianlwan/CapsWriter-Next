namespace CapsWriter.Core.Output;

/// <summary>A bounded Hermite transition retains its velocity when another state changes the target.</summary>
public sealed class IndicatorMotion(double initial)
{
    private static readonly double Duration = IndicatorPresentation.WidthMilliseconds / 1000d;
    private double _from = initial, _initialVelocity, _elapsed = Duration;
    public double Value { get; private set; } = initial;
    public double Target { get; private set; } = initial;
    public double Velocity { get; private set; }
    public bool IsSettled => _elapsed >= Duration;

    public void MoveTo(double target)
    {
        if (Math.Abs(Target - target) < 0.001) return;
        _from = Value;
        _initialVelocity = Velocity;
        Target = target;
        _elapsed = 0;
    }

    public void Snap(double value)
    {
        Value = Target = value;
        Velocity = 0;
        _from = value;
        _initialVelocity = 0;
        _elapsed = Duration;
    }

    public double Advance(TimeSpan elapsed)
    {
        _elapsed = Math.Min(Duration, _elapsed + Math.Max(0, elapsed.TotalSeconds));
        double t = _elapsed / Duration, t2 = t * t, t3 = t2 * t;
        Value = (2 * t3 - 3 * t2 + 1) * _from + (t3 - 2 * t2 + t) * Duration * _initialVelocity
            + (-2 * t3 + 3 * t2) * Target;
        Velocity = ((6 * t2 - 6 * t) * _from + (3 * t2 - 4 * t + 1) * Duration * _initialVelocity
            + (-6 * t2 + 6 * t) * Target) / Duration;
        if (IsSettled) Snap(Target);
        return Value;
    }
}
