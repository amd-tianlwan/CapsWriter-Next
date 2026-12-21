namespace CapsWriter.Platform.Practice;

public sealed record PracticeSnapshot(string Text, int SelectionStart, int SelectionLength, long Version)
{
    public string SelectedText => Text.Substring(SelectionStart, SelectionLength);
}

/// <summary>A practice-only document; no clipboard or desktop input is involved.</summary>
public sealed class PracticeDocument
{
    private readonly Lock _gate = new();
    private PracticeSnapshot _snapshot = new("", 0, 0, 0);

    public event Action? Changed;
    public PracticeSnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    public string Text => Snapshot.Text;
    public int SelectionStart => Snapshot.SelectionStart;
    public int SelectionLength => Snapshot.SelectionLength;

    public void SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            if (_snapshot.Text == text) return;
            _snapshot = new(text, Math.Min(_snapshot.SelectionStart, text.Length), 0, _snapshot.Version + 1);
        }
        Changed?.Invoke();
    }

    public void Select(int start, int length) => SetSelection(start, length);

    public void SetSelection(int start, int length)
    {
        lock (_gate)
        {
            if (start < 0 || length < 0 || start > _snapshot.Text.Length - length)
                throw new ArgumentOutOfRangeException(nameof(start));
            if (_snapshot.SelectionStart == start && _snapshot.SelectionLength == length) return;
            _snapshot = _snapshot with { SelectionStart = start, SelectionLength = length, Version = _snapshot.Version + 1 };
        }
        Changed?.Invoke();
    }

    internal bool TryReplace(PracticeSnapshot expected, string text, out PracticeSnapshot current)
    {
        lock (_gate)
        {
            if (_snapshot != expected)
            {
                current = _snapshot;
                return false;
            }
            var result = expected.Text.Remove(expected.SelectionStart, expected.SelectionLength).Insert(expected.SelectionStart, text);
            current = _snapshot = new(result, expected.SelectionStart + text.Length, 0, expected.Version + 1);
        }
        Changed?.Invoke();
        return true;
    }
}
