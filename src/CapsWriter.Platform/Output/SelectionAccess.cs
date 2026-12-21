using System.Diagnostics;
using CapsWriter.Core.Llm;
using CapsWriter.Platform.Input;

namespace CapsWriter.Platform.Output;

public enum SelectionStatus
{
    None,
    Selected,
    Unavailable,
}

public readonly record struct SelectionTarget(nint Window, nint Control = 0);

/// <summary>The selection snapshot of a local recording, including whether it could be read.</summary>
public sealed record SelectedText
{
    public string Text { get; init; } = "";
    public bool IsUnavailable { get; init; }
    public bool PreserveClipboard { get; init; }
    public SelectionStatus Status => IsUnavailable ? SelectionStatus.Unavailable : Text.Length > 0 ? SelectionStatus.Selected : SelectionStatus.None;
    public nint Control { get; init; }
    public string ElementId { get; init; } = "";
    /// <summary>The foreground window it was read in.</summary>
    public nint Window { get; init; }
    /// <summary>Executable name of that window's program.</summary>
    public string App { get; init; } = "";
    /// <summary>Pasting over it replaces it: it was copied from a place that takes text (not a terminal or read-only content).</summary>
    public bool Replaceable { get; init; }
    /// <summary>Why nothing was read or why it cannot be replaced (log and indicator).</summary>
    public string Note { get; init; } = "";
    /// <summary>Where the recording was started: program, window title and what the focus looked like.</summary>
    public DictationScene Scene { get; init; } = DictationScene.None;

    public static SelectedText None(string note, nint window = 0, string app = "") => new() { Note = note, Window = window, App = app };
    public static SelectedText Unknown(string note, nint window = 0, string app = "", bool preserveClipboard = false) =>
        new() { IsUnavailable = true, Note = note, Window = window, App = app, PreserveClipboard = preserveClipboard };
}

public enum ReplaceOutcome
{
    Replaced,
    /// <summary>A terminal or read-only content: the result can only be copied.</summary>
    NotEditable,
    /// <summary>Another window has the focus now.</summary>
    WindowChanged,
    /// <summary>The same text is no longer selected (the user clicked elsewhere), so pasting would not replace it.</summary>
    SelectionChanged,
    ClipboardChanged,
}

/// <summary>The parts of the desktop that reading and replacing the selection use (a fake app in tests).</summary>
public interface ISelectionDesktop
{
    nint ForegroundWindow();
    string ForegroundApp();
    string WindowTitle() => "";
    SelectionTarget Target() => new(ForegroundWindow());
    /// <summary>The focused control, always asking UI Automation, with the selection it reports.</summary>
    FocusResult Inspect();
    void SendCopy();
    void SendCopy(bool alternative) => SendCopy();
    void SendPaste();
    void SendPaste(bool alternative) => SendPaste();
}

/// <summary>The real desktop: SendInput, UI Automation, the foreground window.</summary>
public sealed class Desktop : ISelectionDesktop
{
    public static Desktop Instance { get; } = new();

    public nint ForegroundWindow() => Native.GetForegroundWindow();
    public string ForegroundApp() => global::CapsWriter.Platform.Output.ForegroundApp.ProcessName();
    public string WindowTitle() => global::CapsWriter.Platform.Output.ForegroundApp.WindowTitle();
    public SelectionTarget Target()
    {
        var window = ForegroundWindow();
        uint thread = Native.GetWindowThreadProcessId(window, out _);
        var info = new Native.GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.GUITHREADINFO>() };
        return new(window, thread != 0 && Native.GetGUIThreadInfo(thread, ref info) ? info.hwndFocus : 0);
    }
    public FocusResult Inspect() => FocusProbe.Inspect();
    public void SendCopy() => InputSender.Copy();
    public void SendCopy(bool alternative)
    {
        if (alternative) InputSender.CopyAlternative();
        else InputSender.Copy();
    }
    public void SendPaste() => InputSender.PasteReleased();
    public void SendPaste(bool alternative)
    {
        if (alternative) InputSender.PasteAlternative();
        else InputSender.PasteReleased();
    }
}

/// <summary>
/// Reads the selection of the foreground window for an edit instruction and later puts the result in its place. The
/// selection is copied (Ctrl+C) and the clipboard put back; a terminal is never sent keys (Ctrl+C there stops the
/// running program), only what UI Automation reports is read. An editor that copies the whole line when nothing is
/// selected (VS Code, Cursor, Visual Studio) counts as no selection. The result is pasted only while the same window
/// still has the same text selected, checked by copying again; otherwise it is left for the caller to copy.
/// </summary>
public sealed class SelectionAccess(IClipboardAccess clipboard, ISelectionDesktop desktop)
{
    public static readonly TimeSpan CopyTimeout = TimeSpan.FromMilliseconds(600);
    /// <summary>
    /// Some apps put one copy on the clipboard in several writes (Teams: nine); the clipboard is read once its sequence
    /// number has not moved for this long, so the later writes are not taken for someone else's copy.
    /// </summary>
    public static readonly TimeSpan ClipboardSettleTime = TimeSpan.FromMilliseconds(50);
    /// <summary>
    /// Right after a window becomes active, Chromium (Codex, Cursor, Teams, Chrome) can report its root pane as the
    /// focus for some tens of milliseconds before the editor; the read waits this long for the editor.
    /// </summary>
    public static readonly TimeSpan FocusSettleTime = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(15);
    private static readonly TimeSpan FocusPoll = TimeSpan.FromMilliseconds(40);

    public Action<string>? Log { get; set; }

    public Task<SelectedText> ReadAsync() => ReadAsync(desktop.Target());

    /// <summary>The selection, with the scene of the recording from what the inspection saw.</summary>
    public async Task<SelectedText> ReadAsync(SelectionTarget target)
    {
        var app = desktop.ForegroundApp();
        var title = desktop.WindowTitle();
        FocusFacts? seen = null;
        var selection = await ReadCoreAsync(target, app, facts => seen = facts).ConfigureAwait(false);
        return selection with { Scene = SceneProbe.Of(app, title, seen) };
    }

    private async Task<SelectedText> ReadCoreAsync(SelectionTarget target, string app, Action<FocusFacts> saw)
    {
        SelectedText Unknown(string note) => SelectedText.Unknown(note, target.Window, app);
        SelectedText ClipboardChanged() => SelectedText.Unknown("剪贴板内容变了", target.Window, app, preserveClipboard: true);
        if (!SameTarget(target))
            return Unknown("窗口或输入位置变了");
        var focus = desktop.Inspect();
        Log?.Invoke($"Selection: {app}: {focus}");
        if (!SameTarget(target))
            return Unknown("窗口或输入位置变了");
        focus = await SettleFocusAsync(target, focus).ConfigureAwait(false);
        if (!SameTarget(target))
            return Unknown("窗口或输入位置变了");
        var facts = focus.Facts;
        saw(facts);
        if (facts.TargetChanged || facts.OwnershipUncertain)
            return Unknown(facts.OwnershipUncertain ? "无法确认输入位置" : "窗口或输入位置变了");
        bool terminal = FocusProbe.IsTerminalApp(app) || FocusProbe.IsTerminal(facts);
        if (facts.UiaProblem is not null && (terminal || FocusProbe.HasTerminalPanel(app)))
            return Unknown(terminal ? "终端里无法判断选区" : "无法判断有没有选中文字");
        if (facts.SelectedText == "" && facts.SelectionReliable)
            return SelectedText.None("", target.Window, app);
        if (terminal)
            return facts.SelectedText is { Length: > 0 } seen
                ? Make(seen, false, "终端") : Unknown("终端里读不到选区");
        if (focus.Kind == FocusKind.NoTextField && facts.ControlType is not ("Document" or "Edit" or "Text"))
            return SelectedText.None("", target.Window, app);
        if ((focus.Kind == FocusKind.NoTextField || facts.ReadOnly == true) && facts.SelectedText is { Length: > 0 } readOnly)
            return Make(readOnly, false, "只读内容");

        uint beforeSnapshot = clipboard.SequenceNumber;
        var snapshot = await clipboard.SnapshotAsync().ConfigureAwait(false);
        if (clipboard.SequenceNumber != beforeSnapshot)
            return ClipboardChanged();
        var copied = await CopyAsync(target, facts.ElementId, snapshot, beforeSnapshot).ConfigureAwait(false);
        if (copied is null && clipboard.SequenceNumber != beforeSnapshot)
            return ClipboardChanged();
        if (copied is null)
            return facts.SelectedText is { Length: > 0 } reported && SameTarget(target)
                ? Make(reported, focus.Kind == FocusKind.TextField && facts.ReadOnly != true,
                    "选区已读取，输出前将重新核对") : Unknown("无法读取选区");
        await RestoreQuietlyAsync(snapshot, copied.Value.Sequence).ConfigureAwait(false);
        if (!SameTarget(target))
            return Unknown("窗口或输入位置变了");
        if (copied.Value.Text.WholeLine)
            return SelectedText.None("", target.Window, app);
        bool editable = focus.Kind == FocusKind.TextField && facts.ReadOnly != true;
        var note = editable ? "" : focus.Kind == FocusKind.NoTextField ? "只读内容" : "无法确认可编辑，只能放到剪贴板";
        return Make(copied.Value.Text.Text, editable, note);

        SelectedText Make(string text, bool replaceable, string note) => new()
        {
            Text = text, Window = target.Window, Control = target.Control, App = app,
            ElementId = facts.ElementId, Replaceable = replaceable && text.Length > 0, Note = note,
        };
    }

    public async Task<ReplaceOutcome> ReplaceAsync(SelectedText selection, string text, bool restoreClipboard)
    {
        if (!selection.Replaceable)
            return ReplaceOutcome.NotEditable;
        var target = new SelectionTarget(selection.Window, selection.Control);
        if (!SameTarget(target))
            return ReplaceOutcome.WindowChanged;
        if (!SafeFocus(target, selection.ElementId, replacing: true))
            return ReplaceOutcome.NotEditable;
        uint beforeSnapshot = clipboard.SequenceNumber;
        var snapshot = await clipboard.SnapshotAsync().ConfigureAwait(false);
        if (clipboard.SequenceNumber != beforeSnapshot)
            return ReplaceOutcome.ClipboardChanged;
        var current = await CopyAsync(target, selection.ElementId, snapshot, beforeSnapshot).ConfigureAwait(false);
        if (current is null)
            return clipboard.SequenceNumber != beforeSnapshot ? ReplaceOutcome.ClipboardChanged : ReplaceOutcome.SelectionChanged;
        uint owned = current.Value.Sequence;
        bool pasted = false;
        try
        {
            bool valid = !current.Value.Text.WholeLine && Normalize(current.Value.Text.Text) == Normalize(selection.Text)
                && SameTarget(target) && SafeFocus(target, selection.ElementId, replacing: true);
            if (clipboard.SequenceNumber != owned)
                return ReplaceOutcome.ClipboardChanged;
            if (!valid)
                return ReplaceOutcome.SelectionChanged;
            owned = await clipboard.SetTextTrackedAsync(text).ConfigureAwait(false);
            var pasteFacts = new FocusFacts();
            valid = SameTarget(target) && SafeFocus(target, selection.ElementId, out pasteFacts, replacing: true);
            if (clipboard.SequenceNumber != owned)
                return ReplaceOutcome.ClipboardChanged;
            if (!valid)
                return ReplaceOutcome.SelectionChanged;
            desktop.SendPaste(FocusEvidence.UseAlternativeClipboardShortcut(pasteFacts));
            pasted = true;
            Log?.Invoke("Selection paste sent");
            if (restoreClipboard)
                await Task.Delay(RestoreDelay).ConfigureAwait(false);
            return ReplaceOutcome.Replaced;
        }
        finally
        {
            // A newer user copy owns the clipboard; do not put the old snapshot over it.
            if (restoreClipboard || !pasted)
                await RestoreQuietlyAsync(snapshot, owned).ConfigureAwait(false);
        }
    }

    private async Task<FocusResult> SettleFocusAsync(SelectionTarget target, FocusResult focus)
    {
        var waited = Stopwatch.StartNew();
        bool moved = false;
        while (FocusEvidence.IsUnresolvedChromiumContainer(focus.Facts) && waited.Elapsed < FocusSettleTime && SameTarget(target))
        {
            await Task.Delay(FocusPoll).ConfigureAwait(false);
            var next = desktop.Inspect();
            moved |= next.Facts.ElementId != focus.Facts.ElementId;
            focus = next;
        }
        if (moved)
            Log?.Invoke($"Selection: focus settled after {waited.ElapsedMilliseconds} ms: {focus}");
        return focus;
    }

    private bool SameTarget(SelectionTarget target) => SameTarget(target, desktop.Target());

    public static bool SameTarget(SelectionTarget expected, SelectionTarget current) =>
        current.Window == expected.Window && (expected.Control == 0 || current.Control == expected.Control);

    private bool SafeFocus(SelectionTarget target, string elementId, bool replacing = false)
        => SafeFocus(target, elementId, out _, replacing);

    private bool SafeFocus(SelectionTarget target, string elementId, out FocusFacts facts, bool replacing = false)
        => SafeFocus(target, elementId, out facts, out _, out _, replacing);

    private bool SafeFocus(SelectionTarget target, string elementId, out FocusFacts facts, out string reason,
        out SelectionTarget current, bool replacing = false)
    {
        facts = new FocusFacts();
        current = desktop.Target();
        reason = !SameTarget(target, current) ? "target-changed"
            : FocusProbe.IsTerminalApp(desktop.ForegroundApp()) ? "terminal-app" : "";
        if (reason.Length > 0)
            return false;
        var focus = desktop.Inspect();
        facts = focus.Facts;
        current = desktop.Target();
        reason = !SameTarget(target, current) ? "target-changed"
            : FocusProbe.IsTerminal(facts) ? "terminal-control"
            : facts.TargetChanged ? "uia-target-changed"
            : facts.OwnershipUncertain ? "ownership-uncertain"
            : replacing && (focus.Kind != FocusKind.TextField || facts.ReadOnly == true) ? "not-editable"
            : facts.UiaProblem is not null && (replacing || FocusProbe.HasTerminalPanel(desktop.ForegroundApp())) ? "uia-error"
            : elementId.Length > 0 && facts.ElementId != elementId ? "element-changed" : "";
        return reason.Length == 0;
    }

    private async Task<(CopiedText Text, uint Sequence)?> CopyAsync(SelectionTarget target, string elementId, object? snapshot, uint expectedSequence)
    {
        if (!SafeFocus(target, elementId, out var facts, out string reason, out var current))
        {
            Log?.Invoke($"Clipboard source=selection-probe phase=rejected category=unsafe-focus reason={reason} " +
                $"window=0x{target.Window:X} control=0x{target.Control:X} currentWindow=0x{current.Window:X} currentControl=0x{current.Control:X} " +
                $"type={facts.ControlType ?? "unknown"} class={facts.ElementClass ?? "unknown"} framework={facts.Framework ?? "unknown"} " +
                $"elementMatch={elementId.Length == 0 || facts.ElementId == elementId} uia={facts.UiaProblem ?? "none"}");
            return null;
        }
        if (clipboard.SequenceNumber != expectedSequence)
        {
            Log?.Invoke($"Clipboard source=selection-probe phase=rejected category=ownership-lost expected={expectedSequence} current={clipboard.SequenceNumber}");
            return null;
        }
        uint before = clipboard.SequenceNumber;
        bool alternative = FocusEvidence.UseAlternativeClipboardShortcut(facts);
        Log?.Invoke($"Clipboard source=selection-probe phase=send shortcut={(alternative ? "Ctrl+Insert" : "Ctrl+C")} window=0x{target.Window:X} control=0x{target.Control:X} sequence={before}");
        desktop.SendCopy(alternative);
        var waited = Stopwatch.StartNew();
        while (clipboard.SequenceNumber == before)
        {
            bool changed = !SameTarget(target);
            if (changed || waited.Elapsed > CopyTimeout)
            {
                Log?.Invoke($"Clipboard source=selection-probe phase=failed category={(changed ? "target-changed" : "copy-timeout")} sequence={clipboard.SequenceNumber}");
                return null;
            }
            await Task.Delay(Poll).ConfigureAwait(false);
        }
        uint sequence = clipboard.SequenceNumber;
        var quiet = Stopwatch.StartNew();
        for (var settling = Stopwatch.StartNew(); quiet.Elapsed < ClipboardSettleTime && settling.Elapsed < CopyTimeout;)
        {
            await Task.Delay(Poll).ConfigureAwait(false);
            if (clipboard.SequenceNumber == sequence)
                continue;
            sequence = clipboard.SequenceNumber;
            quiet.Restart();
        }
        try
        {
            var copied = await clipboard.ReadCopiedAsync().ConfigureAwait(false);
            Log?.Invoke($"Clipboard source=selection-probe phase=read chars={copied.Text.Length} wholeLine={copied.WholeLine} sequence={sequence} current={clipboard.SequenceNumber}");
            return clipboard.SequenceNumber == sequence ? (copied, sequence) : null;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Clipboard source=selection-probe phase=failed category=read-error type={ex.GetType().Name} sequence={sequence}");
            await RestoreQuietlyAsync(snapshot, sequence).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RestoreQuietlyAsync(object? snapshot, uint expectedSequence)
    {
        try
        {
            await clipboard.RestoreIfUnchangedAsync(snapshot, expectedSequence).ConfigureAwait(false);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Log?.Invoke($"Selection: putting the clipboard back failed: {ex.Message}");
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");
}
