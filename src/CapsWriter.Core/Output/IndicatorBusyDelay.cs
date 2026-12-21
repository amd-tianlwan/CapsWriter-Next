namespace CapsWriter.Core.Output;

/// <summary>Very short processing stages are coalesced without delaying the result itself.</summary>
public sealed class IndicatorBusyDelay
{
    public static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(90);
    private string? _text;
    private TimeSpan _due;

    public bool IsPending => _text is not null;

    public void Queue(string text, TimeSpan now)
    {
        if (!IsPending) _due = now + Delay;
        _text = text;
    }

    public TimeSpan Remaining(TimeSpan now) => IsPending && _due > now ? _due - now : TimeSpan.Zero;

    public bool TryTake(TimeSpan now, out string text)
    {
        text = "";
        if (!IsPending || now < _due) return false;
        text = _text!;
        Cancel();
        return true;
    }

    public void Cancel() => _text = null;
}
