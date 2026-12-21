using CapsWriter.Core.Config;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Practice;

/// <summary>All output, including copy fallbacks, remains inside the practice session.</summary>
public sealed class PracticeTextOutput(PracticeDocument document) : ITextOutput
{
    private readonly Lock _gate = new();
    private PracticeSnapshot? _expected;
    private bool _active;
    public string ResultText { get { lock (_gate) return _result; } }
    private string _result = "";

    internal SelectedText Begin()
    {
        lock (_gate)
        {
            _expected = document.Snapshot;
            _active = true;
            _result = "";
            return new SelectedText
            {
                Text = _expected.SelectedText,
                App = "CapsWriter-Practice",
                Replaceable = true,
                ElementId = _expected.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
        }
    }

    internal void Cancel() { lock (_gate) _active = false; }

    private Task InsertAsync(string text, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_active || _expected is null) return Task.CompletedTask;
            _result += text;
            if (document.TryReplace(_expected, text, out var current))
                _expected = current;
            else
                _active = false;
        }
        return Task.CompletedTask;
    }

    public Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default) => InsertAsync(text, ct);
    public Task TypeAsync(string text, CancellationToken ct = default) => InsertAsync(text, ct);
    public Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default) => InsertAsync(text, ct);

    public Task CopyAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            if (_active) _result = text;
        return Task.CompletedTask;
    }

    public Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_active || _expected is null)
                return Task.FromResult(ReplaceOutcome.SelectionChanged);
            _result = text;
            if (selection.Text != _expected.SelectedText || selection.ElementId != _expected.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)
                || !document.TryReplace(_expected, text, out var current))
                return Task.FromResult(ReplaceOutcome.SelectionChanged);
            _expected = current;
            return Task.FromResult(ReplaceOutcome.Replaced);
        }
    }
}
