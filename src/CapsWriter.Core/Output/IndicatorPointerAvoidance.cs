namespace CapsWriter.Core.Output;

/// <summary>Pointer avoidance uses the card's original physical bounds, independently of fading and dismissal.</summary>
public sealed class IndicatorPointerAvoidance
{
    public const int PollMilliseconds = 33, EnterMilliseconds = 120, ExitMilliseconds = 160, HysteresisDip = 8;

    public bool IsAvoiding { get; private set; }

    public bool Update(IndicatorVisualState state, IndicatorPoint pointer, IndicatorArea capsule,
        IndicatorArea? copyButton = null, IndicatorArea? dismissButton = null, double dpiScale = 1)
    {
        if (!double.IsFinite(dpiScale) || dpiScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(dpiScale));

        if (state is not (IndicatorVisualState.Result or IndicatorVisualState.Copied)
            || capsule.Width <= 0 || capsule.Height <= 0)
        {
            Reset();
            return false;
        }

        if (IsAvoiding)
            IsAvoiding = Contains(capsule, pointer, Math.Ceiling(HysteresisDip * dpiScale));
        else
            IsAvoiding = Contains(capsule, pointer)
                && !(copyButton is { } copy && Contains(copy, pointer))
                && !(dismissButton is { } dismiss && Contains(dismiss, pointer));

        return IsAvoiding;
    }

    public void Reset() => IsAvoiding = false;

    private static bool Contains(IndicatorArea area, IndicatorPoint point, double margin = 0) =>
        area.Width > 0 && area.Height > 0
        && point.X >= area.Left - margin && point.Y >= area.Top - margin
        && point.X < (long)area.Left + area.Width + margin && point.Y < (long)area.Top + area.Height + margin;
}
