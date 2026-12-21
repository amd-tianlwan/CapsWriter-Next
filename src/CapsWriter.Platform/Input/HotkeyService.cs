using System.Diagnostics;
using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Input;

/// <summary>What starts and stops a dictation; implementations must not block (called from the input hook).</summary>
public interface IDictationTrigger
{
    /// <param name="edit">A local recording carries its deferred selection lookup; remote dictation leaves this null.</param>
    void Begin(EditRequest? edit = null);
    void Finish();
    void Cancel();
}

/// <summary>
/// Global voice hotkeys: the input hooks feed <see cref="HotkeyStateMachine"/>, which drives the dictation. Also
/// reports the stop key (Esc) and records a new hotkey for the settings window. Local bindings carry an <see cref="EditRequest"/> that chooses editing or dictation from the selection.
/// </summary>
public sealed class HotkeyService : IHotkeyActions, IDisposable
{
    private readonly IDictationTrigger _trigger;
    private readonly HotkeyStateMachine _machine;
    private readonly Lock _gate = new();
    private readonly Lock _captureGate = new();
    private readonly Lock _suspendGate = new();
    private int _suspensions;
    private int _suspendGeneration;
    private volatile bool _disposed;
    private readonly Dictionary<string, double> _capturedKeys = [];
    private InputHook? _hook;
    private HotkeyRule[] _rules = [];
    private double _threshold = 0.3;
    private EditRequest? _edit;
    private string _stopKey = "esc";
    private Action<KeyChord?>? _capture;
    private string? _captureModifier;

    /// <summary>Raised (on the thread pool) when the stop key goes down; the key itself is not blocked.</summary>
    public event Action? StopKeyPressed;

    public Action<string>? Log { get; set; }

    /// <summary>Reads the selection for a local voice recording.</summary>
    public Func<SelectionTarget, Task<SelectedText>>? ReadSelection { get; set; }

    public Func<SelectionTarget> CaptureTarget { get; set; } = Desktop.Instance.Target;

    internal Func<ModifierKeys> ReadModifiers { get; set; } = InputSender.CurrentModifiers;

    internal Action<KeyChord> ReplayChord { get; set; } = InputSender.ReemitChord;
    internal Func<double> ReadSeconds { get; set; }

    public HotkeyService(IDictationTrigger trigger)
    {
        _trigger = trigger;
        var clock = Stopwatch.StartNew();
        ReadSeconds = () => clock.Elapsed.TotalSeconds;
        _machine = new HotkeyStateMachine(
            () => ReadSeconds(),
            (delay, action) => _ = Task.Delay(delay).ContinueWith(_ => action(), TaskScheduler.Default),
            this)
        {
            Log = message => Log?.Invoke(message),
        };
    }

    public bool IsRecording => _machine.IsRecording;

    /// <summary>Applies the hotkey settings; reinstalls the hooks when a mouse button is added or removed.</summary>
    public void Apply(HotkeySettings settings)
    {
        Configure(settings);
        bool needMouse = _rules.Any(r => r.Chord.IsMouse);
        lock (_gate)
        {
            if (_hook is null || _hook.MouseHooked != needMouse)
            {
                _hook?.Dispose();
                _hook = new InputHook(needMouse) { KeyHandler = OnKey, MouseHandler = OnMouse, Log = Log };
                _hook.Start();
            }
        }
    }

    internal void Configure(HotkeySettings settings)
    {
        var rules = new List<HotkeyRule>();
        foreach (var b in settings.Bindings.Where(b => b.Enabled))
        {
            if (KeyChord.TryParse(b.Key, out var chord))
                rules.Add(new HotkeyRule(chord!, b.Mode, b.Suppress, b.Action));
            else
                Log?.Invoke($"Ignoring unknown hotkey \"{b.Key}\"");
        }
        _rules = rules.ToArray();
        _threshold = settings.ThresholdSeconds;
        lock (_suspendGate)
            _machine.SetRules(_suspensions == 0 ? rules : [], settings.ThresholdSeconds);
        _stopKey = KeyChord.TryParse(settings.StopKey, out var stop) ? stop!.Key : "esc";

    }

    internal bool OnKey(int vk, bool down)
    {
        var name = KeyNames.FromVk(vk);
        lock (_captureGate)
        {
            if (_capture is not null)
                return Capture(vk, name, down);
            if (DrainCapturedKey(name, down))
                return true;
        }

        if (Volatile.Read(ref _suspensions) > 0)
            return false;
        if (down && name == _stopKey)
            ThreadPool.QueueUserWorkItem(_ => StopKeyPressed?.Invoke());
        if (!_machine.Watches(name))
            return false;
        var mods = ReadModifiers() & ~KeyNames.ModifierOf(vk);
        return _machine.OnKey(name, down ? KeyAction.Down : KeyAction.Up, mods);
    }

    internal bool OnMouse(int button, bool down)
    {
        var name = button == 1 ? "x1" : "x2";
        lock (_captureGate)
        {
            if (_capture is not null)
            {
                TrackCapturedKey(name, down);
                if (down)
                    EndCapture(new KeyChord(CapturedModifiers(), name));
                return true;
            }
            if (DrainCapturedKey(name, down))
                return true;
        }
        if (Volatile.Read(ref _suspensions) > 0)
            return false;
        if (!_machine.Watches(name))
            return false;
        return _machine.OnKey(name, down ? KeyAction.Down : KeyAction.Up, ReadModifiers());
    }

    /// <summary>
    /// Records the next key press for the settings window: a key with the modifiers held at the time, or a modifier
    /// pressed and released alone (e.g. right Alt). Esc cancels (null). The recorded keys are blocked.
    /// </summary>
    public void BeginCapture(Action<KeyChord?> onCaptured)
    {
        lock (_captureGate)
        {
            _captureModifier = null;
            _capture = onCaptured;
        }
    }

    public void CancelCapture()
    {
        lock (_captureGate)
            EndCapture(null);
    }

    private void TrackCapturedKey(string name, bool down)
    {
        if (down)
            _capturedKeys[name] = ReadSeconds();
        else
            _capturedKeys.Remove(name);
    }

    private bool DrainCapturedKey(string name, bool down)
    {
        if (!_capturedKeys.TryGetValue(name, out var lastDown))
            return false;
        if (down && ReadSeconds() - lastDown > HotkeyStateMachine.MissedReleaseSeconds)
        {
            _capturedKeys.Remove(name);
            return false;
        }
        if (!down)
            _capturedKeys.Remove(name);
        else
            _capturedKeys[name] = ReadSeconds();
        return true;
    }

    private ModifierKeys CapturedModifiers()
    {
        // Blocked modifier downs are absent from GetAsyncKeyState; keep their left/right events until release.
        var modifiers = ReadModifiers();
        foreach (var name in _capturedKeys.Keys)
            modifiers |= KeyNames.ModifierOf(KeyNames.ToVk(name));
        return modifiers;
    }

    private bool Capture(int vk, string name, bool down)
    {
        TrackCapturedKey(name, down);
        if (KeyNames.IsModifierVk(vk))
        {
            if (down)
                _captureModifier ??= name;
            else if (_captureModifier == name)
                EndCapture(new KeyChord(ModifierKeys.None, name));
            return true;
        }
        if (!down)
            return true;
        if (name == "esc")
        {
            EndCapture(null);
            return true;
        }
        _captureModifier = null;
        EndCapture(new KeyChord(CapturedModifiers(), name));
        return true;
    }

    private void EndCapture(KeyChord? chord)
    {
        var callback = Interlocked.Exchange(ref _capture, null);
        if (callback is not null)
            ThreadPool.QueueUserWorkItem(_ => callback(chord));
    }

    /// <summary>Temporarily disables local and remote recording while keeping shortcut capture available.</summary>
    public IDisposable Suspend()
    {
        lock (_suspendGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (++_suspensions == 1)
            {
                _suspendGeneration++;
                _machine.SetRules([], _threshold);
                _machine.ExternalStop();
                Interlocked.Exchange(ref _edit, null)?.Abandon();
            }
        }
        return new Suspension(this);
    }

    private sealed class Suspension(HotkeyService owner) : IDisposable
    {
        private HotkeyService? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Resume();
    }

    private void Resume()
    {
        lock (_suspendGate)
        {
            if (--_suspensions == 0 && !_disposed)
                _machine.SetRules(_rules, _threshold);
        }
    }

    public void ExternalStart()
    {
        lock (_suspendGate)
            if (_suspensions == 0 && !_disposed)
                _machine.ExternalStart();
    }

    public void ExternalStop() => _machine.ExternalStop();

    void IHotkeyActions.Launch(int rule)
    {
        if (Volatile.Read(ref _suspensions) > 0 || _disposed)
            return;
        var rules = _rules;
        EditRequest? edit = null;
        if (rule >= 0 && rule < rules.Length && !_machine.IsExternalLaunch && ReadSelection is { } read)
        {
            var target = CaptureTarget();
            edit = new EditRequest(() => read(target), TimeSpan.FromSeconds(_threshold));
        }
        Interlocked.Exchange(ref _edit, edit)?.Abandon();
        _trigger.Begin(edit);
    }

    void IHotkeyActions.Finish(int rule)
    {
        var edit = Interlocked.Exchange(ref _edit, null);
        if (Volatile.Read(ref _suspensions) > 0)
        {
            edit?.Abandon();
            _trigger.Cancel();
        }
        else
            _trigger.Finish();
    }

    void IHotkeyActions.Cancel(int rule)
    {
        Interlocked.Exchange(ref _edit, null)?.Abandon();
        _trigger.Cancel();
    }

    void IHotkeyActions.Reemit(int rule)
    {
        if (Volatile.Read(ref _suspensions) > 0 || _disposed)
            return;
        var chord = RuleChord(rule);
        if (chord is null)
            return;
        var replay = ReplayChord;
        int generation = Volatile.Read(ref _suspendGeneration);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (Volatile.Read(ref _suspensions) == 0 && generation == Volatile.Read(ref _suspendGeneration) && !_disposed) replay(chord);
        });
    }

    void IHotkeyActions.RestoreToggleKey(int rule)
    {
        if (Volatile.Read(ref _suspensions) > 0 || _disposed)
            return;
        var chord = RuleChord(rule);
        if (chord is null || KeyNames.ToVk(chord.Key) is not (var vk and > 0))
            return;
        int generation = Volatile.Read(ref _suspendGeneration);
        _ = Task.Delay(50).ContinueWith(_ =>
        {
            if (Volatile.Read(ref _suspensions) == 0 && generation == Volatile.Read(ref _suspendGeneration) && !_disposed) InputSender.TapKey(vk);
        }, TaskScheduler.Default);
    }

    private KeyChord? RuleChord(int rule)
    {
        var rules = _rules;
        return rule >= 0 && rule < rules.Length ? rules[rule].Chord : null;
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _edit, null)?.Abandon();
        lock (_gate)
        {
            _hook?.Dispose();
            _hook = null;
        }
    }
}
