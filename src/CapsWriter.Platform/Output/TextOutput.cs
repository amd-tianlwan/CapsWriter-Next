using CapsWriter.Core.Config;
using CapsWriter.Platform.Input;

namespace CapsWriter.Platform.Output;

public enum OutputDeliveryOutcome
{
    Delivered,
    FocusChanged,
    ClipboardChanged,
}

/// <summary>Where dictation results go (the focused window; a recorder in tests).</summary>
public interface ITextOutput
{
    // Real output implementations run these checks after acquiring their output queue.
    async Task<OutputDeliveryOutcome> OutputIfAsync(Func<Task<bool>> allowed, string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default)
    {
        if (!await allowed().ConfigureAwait(false)) return OutputDeliveryOutcome.FocusChanged;
        await OutputAsync(text, output, app, paste, ct).ConfigureAwait(false);
        return OutputDeliveryOutcome.Delivered;
    }
    async Task<OutputDeliveryOutcome> TypeIfAsync(Func<Task<bool>> allowed, string text, CancellationToken ct = default)
    {
        if (!await allowed().ConfigureAwait(false)) return OutputDeliveryOutcome.FocusChanged;
        await TypeAsync(text, ct).ConfigureAwait(false);
        return OutputDeliveryOutcome.Delivered;
    }
    async Task<OutputDeliveryOutcome> PasteIfAsync(Func<Task<bool>> allowed, string text, bool restoreClipboard, CancellationToken ct = default)
    {
        if (!await allowed().ConfigureAwait(false)) return OutputDeliveryOutcome.FocusChanged;
        await PasteAsync(text, restoreClipboard, ct).ConfigureAwait(false);
        return OutputDeliveryOutcome.Delivered;
    }
    Task EnterIfAsync(Func<Task<bool>> allowed, TimeSpan delay, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Outputs text with the rules for the foreground app (paste apps, auto Enter).</summary>
    Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default);

    /// <summary>Types text as characters.</summary>
    Task TypeAsync(string text, CancellationToken ct = default);

    /// <summary>Pastes text through the clipboard.</summary>
    Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default);

    /// <summary>Puts text on the clipboard and leaves it there (nothing at the focus takes text).</summary>
    Task CopyAsync(string text, CancellationToken ct = default);

    uint? ClipboardSequence => null;
    async Task<bool> CopyIfUnchangedAsync(string text, uint? sequence, CancellationToken ct)
    {
        if (sequence != null && ClipboardSequence != sequence) return false;
        await CopyAsync(text, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Pastes an edit result over the selection it was made for, if that is still selected (see <see cref="SelectionAccess"/>).</summary>
    Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default);
}

/// <summary>
/// Puts text into the focused window by typing Unicode characters or by pasting through the clipboard (and putting
/// the previous clipboard content back). One output at a time, so consecutive results never interleave.
/// </summary>
public sealed class TextOutput : ITextOutput
{
    private static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(250);

    private readonly IClipboardAccess _clipboard;
    private readonly SelectionAccess _selection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Action _paste, _shiftPaste;
    private readonly Func<string> _foregroundApp;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly Action<string> _type;
    private readonly Action _enter;

    public TextOutput(ClipboardService clipboard)
        : this(clipboard, InputSender.PasteReleased, shiftPaste: InputSender.PasteShiftReleased, foregroundApp: ForegroundApp.ProcessName)
    {
    }

    /// <param name="shiftPaste">Ctrl+Shift+V; without it (tests) <paramref name="paste"/> stands in, so no real key is ever sent.</param>
    internal TextOutput(IClipboardAccess clipboard, Action paste, Func<TimeSpan, Task>? delay = null,
        Action<string>? type = null, Action? enter = null, Action? shiftPaste = null, Func<string>? foregroundApp = null)
    {
        _clipboard = clipboard;
        _selection = new SelectionAccess(clipboard, Desktop.Instance);
        _paste = paste;
        _shiftPaste = shiftPaste ?? paste;
        _foregroundApp = foregroundApp ?? (() => "");
        _delay = delay ?? (duration => Task.Delay(duration));
        _type = type ?? InputSender.TypeText;
        _enter = enter ?? InputSender.Enter;
    }

    /// <summary>
    /// Programs that paste with Ctrl+Shift+V. Wave always does; its Ctrl+V only pastes when the app:ctrlvpaste setting
    /// (or its platform default) says so, and goes to the program in the terminal otherwise.
    /// </summary>
    public static bool PastesWithShift(string app) => string.Equals(app, "Wave.exe", StringComparison.OrdinalIgnoreCase);

    public IClipboardAccess Clipboard => _clipboard;

    public Action<string>? Log
    {
        get => _selection.Log;
        set => _selection.Log = value;
    }

    /// <summary>Reads the selection for an edit instruction, never in the middle of another output.</summary>
    public async Task<SelectedText> ReadSelectionAsync(SelectionTarget target)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await _selection.ReadAsync(target).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _selection.ReplaceAsync(selection, text, restoreClipboard).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A result goes in as one paste. Typed characters arrive one event each, which shows as text trickling in, and
    /// apps that forward every key separately can reorder them: Wave sends one unordered RPC per key to its backend,
    /// so a long typed result came out scrambled. Only the programs in <see cref="OutputSettings.TypeApps"/> are typed.
    /// </summary>
    public static bool ShouldPaste(OutputSettings output, string app) =>
        !output.TypeApps.Any(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase));

    /// <summary>Line breaks as the Windows clipboard carries them; controls that only know CRLF would join the lines of a bare LF.</summary>
    internal static string ClipboardLines(string text) =>
        text.IndexOfAny(['\r', '\n']) < 0 ? text : text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");

    /// <summary>Seconds to wait before pressing Enter after output in this app, or null.</summary>
    public static double? EnterDelay(OutputSettings output, string app) =>
        output.EnterApps.FirstOrDefault(e => string.Equals(e.App, app, StringComparison.OrdinalIgnoreCase))?.DelaySeconds;

    public async Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default)
        => await OutputIfAsync(() => Task.FromResult(true), text, output, app, paste, ct).ConfigureAwait(false);

    public async Task<OutputDeliveryOutcome> OutputIfAsync(Func<Task<bool>> allowed, string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text))
            return OutputDeliveryOutcome.Delivered;
        bool usePaste = paste ?? ShouldPaste(output, app);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await allowed().ConfigureAwait(false))
                return OutputDeliveryOutcome.FocusChanged;
            if (usePaste)
            {
                var delivery = await PasteCoreAsync(text, output.RestoreClipboard, allowed).ConfigureAwait(false);
                if (delivery != OutputDeliveryOutcome.Delivered)
                    return delivery;
            }
            else
                _type(text);

            if (EnterDelay(output, app) is { } delay)
            {
                await _delay(TimeSpan.FromSeconds(delay)).WaitAsync(ct).ConfigureAwait(false);
                if (await allowed().ConfigureAwait(false))
                    _enter();
            }
            return OutputDeliveryOutcome.Delivered;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task TypeAsync(string text, CancellationToken ct = default)
        => await TypeIfAsync(() => Task.FromResult(true), text, ct).ConfigureAwait(false);

    public async Task<OutputDeliveryOutcome> TypeIfAsync(Func<Task<bool>> allowed, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text))
            return OutputDeliveryOutcome.Delivered;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await allowed().ConfigureAwait(false)) return OutputDeliveryOutcome.FocusChanged;
            _type(text);
            return OutputDeliveryOutcome.Delivered;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default)
        => await PasteIfAsync(() => Task.FromResult(true), text, restoreClipboard, ct).ConfigureAwait(false);

    public async Task<OutputDeliveryOutcome> PasteIfAsync(Func<Task<bool>> allowed, string text, bool restoreClipboard, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text))
            return OutputDeliveryOutcome.Delivered;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await allowed().ConfigureAwait(false))
                return OutputDeliveryOutcome.FocusChanged;
            return await PasteCoreAsync(text, restoreClipboard, allowed).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public uint? ClipboardSequence => _clipboard.SequenceNumber;

    public async Task CopyAsync(string text, CancellationToken ct = default) =>
        _ = await CopyIfUnchangedAsync(text, null, ct).ConfigureAwait(false);

    public async Task<bool> CopyIfUnchangedAsync(string text, uint? sequence, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (sequence != null && sequence != _clipboard.SequenceNumber) return false;
            await _clipboard.SetTextAsync(text).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EnterIfAsync(Func<Task<bool>> allowed, TimeSpan delay, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _delay(delay).WaitAsync(ct).ConfigureAwait(false);
            if (await allowed().ConfigureAwait(false))
                _enter();
        }
        finally { _gate.Release(); }
    }

    private async Task<OutputDeliveryOutcome> PasteCoreAsync(string text, bool restore, Func<Task<bool>> allowed)
    {
        uint before = _clipboard.SequenceNumber;
        object? snapshot = await _clipboard.SnapshotAsync().ConfigureAwait(false);
        if (_clipboard.SequenceNumber != before)
            return OutputDeliveryOutcome.ClipboardChanged;
        bool permitted = await allowed().ConfigureAwait(false);
        if (_clipboard.SequenceNumber != before)
            return OutputDeliveryOutcome.ClipboardChanged;
        if (!permitted)
            return OutputDeliveryOutcome.FocusChanged;
        uint sequence = await _clipboard.SetTextTrackedAsync(ClipboardLines(text)).ConfigureAwait(false);
        permitted = await allowed().ConfigureAwait(false);
        bool changed = _clipboard.SequenceNumber != sequence;
        if (!permitted || changed)
        {
            await _clipboard.RestoreIfUnchangedAsync(snapshot, sequence).ConfigureAwait(false);
            return changed ? OutputDeliveryOutcome.ClipboardChanged : OutputDeliveryOutcome.FocusChanged;
        }
        // Decided by the window that gets the keys now, also for pastes that carry no app name (an unconfirmed focus).
        if (PastesWithShift(_foregroundApp()))
            _shiftPaste();
        else
            _paste();
        Log?.Invoke("Paste sent");
        if (restore)
        {
            await _delay(RestoreDelay).ConfigureAwait(false);
            try
            {
                // A newer user copy owns the clipboard; only undo our own write.
                await _clipboard.RestoreIfUnchangedAsync(snapshot, sequence).ConfigureAwait(false);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // The target app (or clipboard history) still holds the clipboard; the text is pasted, so losing the
                // earlier clipboard content is better than reporting the dictation as failed.
            }
        }
        return OutputDeliveryOutcome.Delivered;
    }
}
