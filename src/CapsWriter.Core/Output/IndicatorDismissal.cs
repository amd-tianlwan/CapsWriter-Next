namespace CapsWriter.Core.Output;

public enum IndicatorDismissalPhase { None, Waiting, Fading, Hide }

public readonly record struct IndicatorDismissalStep(IndicatorDismissalPhase Phase, TimeSpan Remaining);

/// <summary>A result owns one fixed deadline; interactions and delayed timer ticks cannot extend it.</summary>
public sealed class IndicatorDismissal
{
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(3);
    private TimeSpan? _deadline;
    private long _generation;

    public void Begin(TimeSpan now, long generation)
    {
        _deadline = now + Duration;
        _generation = generation;
    }

    public IndicatorDismissalStep Check(TimeSpan now, long generation, int fadeMilliseconds)
    {
        if (_deadline is not { } deadline || generation != _generation)
            return new(IndicatorDismissalPhase.None, TimeSpan.Zero);
        var remaining = deadline - now;
        if (remaining <= TimeSpan.Zero)
            return new(IndicatorDismissalPhase.Hide, TimeSpan.Zero);
        var fade = TimeSpan.FromMilliseconds(Math.Max(0, fadeMilliseconds));
        return remaining > fade
            ? new(IndicatorDismissalPhase.Waiting, remaining - fade)
            : new(IndicatorDismissalPhase.Fading, remaining);
    }

    public void Cancel() => _deadline = null;
}
