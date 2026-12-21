using CapsWriter.Core.Config;

namespace CapsWriter.Core.Output;

public readonly record struct IndicatorArea(int Left, int Top, int Width, int Height);
public readonly record struct IndicatorPoint(int X, int Y);
public sealed record IndicatorMonitor(string Name, IndicatorArea Area);

/// <summary>Focus changes do not move a recording to a different display; unplugging its display does.</summary>
public sealed class IndicatorAnchor
{
    public IndicatorMonitor? Current { get; private set; }

    public IndicatorArea Select(IndicatorMonitor preferred, IReadOnlyList<IndicatorMonitor> available, bool newRecording)
    {
        if (Current is null || newRecording)
            Current = preferred;
        foreach (var monitor in available)
        {
            if (monitor.Name != Current.Name) continue;
            Current = monitor;
            return monitor.Area;
        }
        Current = preferred;
        return preferred.Area;
    }
}

/// <summary>All coordinates are physical pixels; the selected work area stays fixed for one recording.</summary>
public static class IndicatorLayout
{
    public static IndicatorPoint Place(IndicatorArea area, int width, int height, IndicatorPosition position)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(area.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(area.Height);
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        int x = area.Left + Math.Max(0, (area.Width - width) / 2);
        int y = position == IndicatorPosition.TopCenter
            ? area.Top + area.Height / 12
            : area.Top + area.Height - height - area.Height / 14;
        return new(x, Math.Clamp(y, area.Top, area.Top + Math.Max(0, area.Height - height)));
    }
}

public enum IndicatorVisualState { Hidden, Recording, Busy, Result, Copied, Message }

public readonly record struct IndicatorTransition(long Generation, bool Appearing, bool Crossfade, bool PreserveSpinner,
    int AppearanceMilliseconds, int ContentMilliseconds, int WidthMilliseconds);

/// <summary>Generation checks make delayed layout/animation callbacks harmless after a newer update.</summary>
public sealed class IndicatorPresentation
{
    public const int FadeInMilliseconds = 220, FadeOutMilliseconds = 220, ContentMilliseconds = 220, WidthMilliseconds = 220;
    public IndicatorVisualState State { get; private set; }
    public long Generation { get; private set; }
    public bool CanFadeOut => State is IndicatorVisualState.Result or IndicatorVisualState.Copied or IndicatorVisualState.Message;

    public IndicatorTransition Change(IndicatorVisualState next, bool animations)
    {
        bool appearing = State == IndicatorVisualState.Hidden;
        bool preserveSpinner = State == IndicatorVisualState.Busy && next == IndicatorVisualState.Busy;
        bool crossfade = !appearing && next != IndicatorVisualState.Hidden;
        State = next;
        return new(++Generation, appearing, crossfade && animations, preserveSpinner,
            animations ? FadeInMilliseconds : 0, animations ? ContentMilliseconds : 0, animations ? WidthMilliseconds : 0);
    }

    public bool IsCurrent(long generation) => generation == Generation;

    public bool ApplyIfCurrent(long generation, Action apply)
    {
        if (!IsCurrent(generation)) return false;
        apply();
        return true;
    }

    public void Hide()
    {
        Generation++;
        State = IndicatorVisualState.Hidden;
    }
}
