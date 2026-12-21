using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Dictation;

/// <summary>
/// A local voice recording whose mode is determined by its selection. The selection it applies to is read while the user speaks, once the press has
/// lasted the tap threshold: a tap is re-sent as the key and reads nothing (no Ctrl+C, no clipboard history entry).
/// </summary>
public sealed class EditRequest
{
    private readonly CancellationTokenSource _abandon = new();

    /// <param name="read">Reads the selection; once started it runs to the end, so the clipboard is always put back.</param>
    public EditRequest(Func<Task<SelectedText>> read, TimeSpan delay)
    {
        Selection = ReadAsync(read, delay);
    }

    /// <summary>A request whose selection is already known (tests, tools).</summary>
    public EditRequest(SelectedText selection) => Selection = Task.FromResult(selection);

    /// <summary>The selection; cancelled when the recording was cancelled before it was read.</summary>
    public Task<SelectedText> Selection { get; }

    /// <summary>The recording was cancelled: a read that has not started does not happen.</summary>
    public void Abandon() => _abandon.Cancel();

    private async Task<SelectedText> ReadAsync(Func<Task<SelectedText>> read, TimeSpan delay)
    {
        await Task.Delay(delay, _abandon.Token).ConfigureAwait(false);
        // Started from the input hook, which must return at once: the read (UI Automation, the clipboard) runs on the pool.
        var result = await Task.Run(read).ConfigureAwait(false);
        _abandon.Token.ThrowIfCancellationRequested();
        return result;
    }
}
