using CapsWriter.Core.Config;

namespace CapsWriter.Platform.Practice;

/// <summary>Tracks practice recording requests; toggle inputs share a recording, while holds finish on their own release.</summary>
public sealed class PracticeHotkeyState
{
    public enum Source { Keyboard, Mouse }
    public enum Transition { None, Start, Finish }

    private readonly HashSet<Source> _held = [];
    private Source? _owner;
    private HotkeyMode _mode;
    public int Request { get; private set; }

    public Transition Press(Source source, HotkeyMode mode)
    {
        if (!_held.Add(source)) return Transition.None;
        if (_owner is not null)
        {
            if (_mode != HotkeyMode.Toggle || mode != HotkeyMode.Toggle) return Transition.None;
            End();
            return Transition.Finish;
        }
        _owner = source;
        _mode = mode;
        Request++;
        return Transition.Start;
    }

    public Transition Release(Source source)
    {
        if (!_held.Remove(source) || _owner != source || _mode != HotkeyMode.Hold)
            return Transition.None;
        End();
        return Transition.Finish;
    }

    public bool IsCurrent(int request) => _owner is not null && Request == request;

    public void Complete(int request)
    {
        if (IsCurrent(request)) End();
    }

    public void End()
    {
        _owner = null;
        Request++;
    }

    public void Reset()
    {
        End();
        _held.Clear();
    }
}
