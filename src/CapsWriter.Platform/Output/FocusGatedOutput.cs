using CapsWriter.Core.Config;

namespace CapsWriter.Platform.Output;

/// <summary>
/// Checks inside the output queue, then keeps all streamed pieces in that destination. A focus that is not shown to
/// take text (a button, a list, read-only content, a focus UI Automation cannot place) still gets the result, but
/// only as one paste of the whole text, never followed by Enter: typed letters could act as shortcuts there. The
/// result stays on the clipboard after that paste unless the previous content is to be put back. Nothing goes out
/// once another application has the focus or the destination moved after output began.
/// </summary>
public sealed class FocusGatedOutput : ITextOutput
{
    /// <summary>
    /// How long one delivery may rely on the element it identified when a later query of the same delivery gets no
    /// answer. A paste asks three times within a few hundred milliseconds, and the query right after the result was
    /// put on the clipboard is the slowest (about 120 ms in Chromium windows, against 20 ms before): with the 250 ms
    /// limit it sometimes times out, more often while the app is busy. Short enough that an automatic Enter half a
    /// second after the paste still needs an answer.
    /// </summary>
    public static readonly TimeSpan IdentityGrace = TimeSpan.FromMilliseconds(750);

    /// <summary>What the checks of one delivery (a paste with its clipboard steps) share.</summary>
    private sealed class Delivery
    {
        /// <summary>When UI Automation last showed the destination's element still focused.</summary>
        public TimeSpan? Identified;
    }

    private readonly ITextOutput _inner;
    private readonly Func<Task<FocusResult>> _probe;
    private readonly Func<SelectionTarget> _target;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly Func<TimeSpan> _clock;
    private readonly string _expectedApp;
    private readonly bool _copyOnly;
    private readonly bool _restoreUnconfirmed;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private FocusResult? _last;
    private SelectionTarget? _destination;
    private string _elementId = "";
    private bool _blocked;
    private bool _unconfirmed;
    private bool _delivered;

    public FocusGatedOutput(ITextOutput inner, Task<FocusResult> focus)
        : this(inner, () => focus) { }

    /// <param name="copyOnly">Nothing is delivered whatever the focus says (a result long after its recording).</param>
    /// <param name="keepClipboard">
    /// A copy the user made while speaking stays on the clipboard: an unconfirmed paste puts it back, and a result that
    /// cannot go out is not copied over it.
    /// </param>
    /// <param name="restoreClipboard">An unconfirmed paste puts the previous clipboard content back, like any other paste.</param>
    /// <param name="clock">A monotonic time for <see cref="IdentityGrace"/> (tests).</param>
    public FocusGatedOutput(ITextOutput inner, Func<Task<FocusResult>> probe,
        Func<SelectionTarget>? target = null, Func<TimeSpan, Task>? delay = null, string expectedApp = "",
        bool copyOnly = false, bool keepClipboard = false, bool restoreClipboard = false, Func<TimeSpan>? clock = null)
    {
        _inner = inner;
        _probe = probe;
        _target = target ?? Desktop.Instance.Target;
        _delay = delay ?? (duration => Task.Delay(duration));
        _clock = clock ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
        _expectedApp = expectedApp;
        _copyOnly = copyOnly;
        _restoreUnconfirmed = keepClipboard || restoreClipboard;
        PreserveClipboard = keepClipboard;
    }

    /// <summary>One line per delivery (how it went in, its size, the outcome), for telling output problems apart.</summary>
    public Action<string>? Log { get; init; }

    private void LogDelivery(string how, string app, string text, OutputDeliveryOutcome outcome)
    {
        if (Log is null || text.Length == 0)
            return;
        int lines = 1 + text.Replace("\r\n", "\n").Count(c => c is '\n' or '\r');
        Log($"Output: {how}, app={app}, chars={text.Length}, lines={lines}, outcome={outcome}");
    }

    public Task<FocusResult> Focus => ResultAsync();

    /// <summary>Nothing more may go out: the caller copies the result instead.</summary>
    public bool KnownBlocked => _blocked;

    /// <summary>The result was pasted where the focus is without proof that it takes text.</summary>
    public bool Unconfirmed => _unconfirmed && _delivered && !_blocked;

    /// <summary>Unconfirmed focus and nothing pasted yet (streamed pieces were held back): <see cref="PasteUnconfirmedAsync"/> delivers.</summary>
    public bool AwaitingUnconfirmedPaste => _unconfirmed && !_delivered && !_blocked;

    /// <summary>The unconfirmed paste put the result on the clipboard and left it there.</summary>
    public bool ResultOnClipboard => Unconfirmed && !_restoreUnconfirmed;

    public bool PreserveClipboard { get; private set; }
    public async Task<bool> BlockedAsync() => !await AllowedAsync(wholeUnconfirmedPaste: false).ConfigureAwait(false);

    private bool SameDestination() => _destination is not { Window: not 0 } destination ||
        SelectionAccess.SameTarget(destination, _target());

    private FocusResult Block(string reason) =>
        new(FocusKind.NoTextField, reason, _last?.Facts ?? new FocusFacts());

    /// <summary>The checks of one delivery: they share what the first of them found out about the destination.</summary>
    private Func<Task<bool>> Checks(bool wholeUnconfirmedPaste = false)
    {
        var delivery = new Delivery();
        return () => AllowedAsync(wholeUnconfirmedPaste, delivery);
    }

    /// <summary>
    /// UI Automation gave no answer, and this delivery saw the destination's element focused a moment ago. The caller
    /// has already checked what still can be: the same application, foreground window and focused native control.
    /// Separate deliveries (streamed pieces, a later Enter) get no such allowance: seconds may lie between them, and
    /// the focus can move to another editor of the same window in that time.
    /// </summary>
    private bool StillIdentified(FocusResult focus, Delivery? delivery) =>
        focus.Facts.Unanswered && _last is not null && delivery?.Identified is { } identified &&
        _clock() - identified <= IdentityGrace;

    /// <param name="wholeUnconfirmedPaste">
    /// This delivery is the single paste of the whole result an unconfirmed focus may get; typing, streamed pieces and
    /// Enter are held back there.
    /// </param>
    private async Task<bool> AllowedAsync(bool wholeUnconfirmedPaste, Delivery? delivery = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_blocked)
                return false;
            if (!SameDestination())
                return Stop(Block("输入位置变了"));
            var focus = await _probe().ConfigureAwait(false);
            if (_copyOnly)
                return Stop(focus);
            if (_destination is null && focus.Kind == FocusKind.NoTextField)
            {
                // Menus and Chromium accessibility nodes can briefly report their previous state.
                var original = focus.Facts.Target;
                await _delay(TimeSpan.FromMilliseconds(80)).ConfigureAwait(false);
                focus = await _probe().ConfigureAwait(false);
                if (original.Window != 0 && !SelectionAccess.SameTarget(original, focus.Facts.Target))
                    return Stop(Block("输入位置变了"));
            }
            if (_expectedApp.Length > 0 && focus.Facts.App.Length > 0 &&
                !string.Equals(_expectedApp, focus.Facts.App, StringComparison.OrdinalIgnoreCase))
                return Stop(Block("输入的应用变了"));
            if (_destination is null)
            {
                _destination = focus.Facts.Target;
                _elementId = focus.Facts.ElementId;
            }
            if (!SameDestination() || focus.Facts.TargetChanged)
                return Stop(Block("输入位置变了"));
            if (_elementId.Length > 0)
            {
                if (_elementId == focus.Facts.ElementId)
                {
                    if (delivery is not null)
                        delivery.Identified = _clock();
                }
                else if (StillIdentified(focus, delivery))
                {
                    Log?.Invoke($"Focus query unanswered ({focus.Facts.UiaProblem}); the destination was identified " +
                        $"{(_clock() - delivery!.Identified!.Value).TotalMilliseconds:F0} ms ago and its window is unchanged, continuing");
                    focus = _last!;
                }
                else
                    return Stop(Block("输入位置变了"));
            }
            if (focus.Facts.OwnershipUncertain)
                focus = Block("无法确认输入位置");
            _last = focus;
            if (focus.Kind != FocusKind.NoTextField && !_unconfirmed)
                return true;
            // Once something went out, the destination is fixed: a later negative means the focus moved.
            if (_delivered && !_unconfirmed)
                return Stop(focus);
            _unconfirmed = true;
            return wholeUnconfirmedPaste && !_delivered;
        }
        finally { _gate.Release(); }
    }

    private bool Stop(FocusResult focus)
    {
        _last = focus.Kind == FocusKind.NoTextField ? focus : Block(focus.Reason);
        _blocked = true;
        return false;
    }

    private async Task<FocusResult> ResultAsync()
    {
        if (_last is null)
            await AllowedAsync(wholeUnconfirmedPaste: false).ConfigureAwait(false);
        return _last!;
    }

    private async Task<OutputDeliveryOutcome> DeliverAsync(Task<OutputDeliveryOutcome> delivery)
    {
        OutputDeliveryOutcome outcome;
        try
        {
            outcome = await delivery.ConfigureAwait(false);
        }
        catch (System.Runtime.InteropServices.ExternalException) when (_unconfirmed && !_delivered)
        {
            // The unconfirmed paste could not get the clipboard; the result stays available through the copy button.
            _last = Block("剪贴板被占用");
            _blocked = true;
            return OutputDeliveryOutcome.ClipboardChanged;
        }
        if (outcome == OutputDeliveryOutcome.Delivered)
            _delivered = true;
        else if (outcome == OutputDeliveryOutcome.ClipboardChanged)
        {
            _last = Block("剪贴板内容变了，请用复制按钮取回结果");
            _blocked = true;
            PreserveClipboard = true;
        }
        return outcome;
    }

    /// <summary>The whole result in one paste for an unconfirmed focus; false when it may not go out.</summary>
    public async Task<bool> PasteUnconfirmedAsync(string text, CancellationToken ct = default)
    {
        if (text.Length == 0 || !AwaitingUnconfirmedPaste)
            return false;
        var outcome = await DeliverAsync(_inner.PasteIfAsync(Checks(wholeUnconfirmedPaste: true), text, restoreClipboard: _restoreUnconfirmed, ct))
            .ConfigureAwait(false);
        LogDelivery("unconfirmed paste", _expectedApp, text, outcome);
        return outcome == OutputDeliveryOutcome.Delivered;
    }

    public async Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default)
    {
        var outcome = await DeliverAsync(_inner.OutputIfAsync(Checks(), text, output, app, paste, ct))
            .ConfigureAwait(false);
        LogDelivery((paste ?? TextOutput.ShouldPaste(output, app)) ? "paste" : "typed", app, text, outcome);
        if (outcome == OutputDeliveryOutcome.FocusChanged)
            await PasteUnconfirmedAsync(text, ct).ConfigureAwait(false);
    }

    public Task TypeAsync(string text, CancellationToken ct = default) =>
        DeliverAsync(_inner.TypeIfAsync(() => AllowedAsync(wholeUnconfirmedPaste: false), text, ct));

    public async Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default)
    {
        var outcome = await DeliverAsync(_inner.PasteIfAsync(Checks(), text, restoreClipboard, ct))
            .ConfigureAwait(false);
        LogDelivery("paste", _expectedApp, text, outcome);
    }

    public Task EnterAsync(TimeSpan delay, CancellationToken ct = default) =>
        _inner.EnterIfAsync(() => AllowedAsync(wholeUnconfirmedPaste: false), delay, ct);

    public Task CopyAsync(string text, CancellationToken ct = default) => _inner.CopyAsync(text, ct);

    public Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default) =>
        _inner.ReplaceSelectionAsync(selection, text, restoreClipboard, ct);
}
