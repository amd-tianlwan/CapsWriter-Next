using CapsWriter.Core.Config;

namespace CapsWriter.Core.Input;

public enum KeyAction
{
    Down,
    Up,
}

/// <summary>What the hotkey logic asks the app to do. Called from the input hook, so implementations must not block.</summary>
public interface IHotkeyActions
{
    void Launch(int rule);
    void Finish(int rule);
    void Cancel(int rule);
    /// <summary>A suppressed key was only tapped: send it again so it keeps its normal function.</summary>
    void Reemit(int rule);
    /// <summary>A lock key that was not suppressed toggled its state while held: press it again.</summary>
    void RestoreToggleKey(int rule);
}

public sealed record HotkeyRule(KeyChord Chord, HotkeyMode Mode, bool Suppress, HotkeyAction Action = HotkeyAction.Dictate);

/// <summary>
/// Hold-to-talk and press-to-toggle.
/// <para>Hold: recording starts on key down; a release before the threshold cancels it (re-sending the key when
/// suppressed), a later release finishes it.</para>
/// <para>Toggle: a press starts, the next press finishes as soon as the key goes down, however long it is held. A
/// suppressed key does nothing else, so every press counts. A key that is not suppressed keeps its normal use (Alt+Tab,
/// a held Shift), so for it only quick taps count, as in the old app: a longer first press cancels the start and a longer
/// second press is ignored. A finish within the threshold of the start is a cancel (nothing was said), and presses
/// right after a finish are ignored, so a double tap does not start a new recording.</para>
/// <para>Toggle bindings for the same action share a recording: any of them can finish it.</para>
/// <para>A key down for a key that is still down, long after its last event, means its release never arrived (an
/// elevated window or the lock screen had the focus): it is handled as that release followed by a new press.</para>
/// <para>Rules may share a key with different modifiers: a press of the
/// key goes to the rule that is recording with it, whatever the modifiers, and the double-tap guard covers them all.</para>
/// </summary>
public sealed class HotkeyStateMachine
{
    /// <summary>Toggle presses this soon after a finish are taken as part of the same (double) tap.</summary>
    public const double RestartGuardSeconds = 0.4;

    /// <summary>A held key repeats far more often than this, so a key down after a longer silence is a new press.</summary>
    public const double MissedReleaseSeconds = 1.5;

    private sealed class State(HotkeyRule rule)
    {
        public HotkeyRule Rule { get; } = rule;
        public bool Recording;
        public double Start;
        public bool Down;
        public double LastDown;
        public double LastFinish = double.NegativeInfinity;
        public bool PassThrough;
        /// <summary>The current press does nothing (it came right after a finish).</summary>
        public bool Ignored;
        public State? StopTarget;
        public int StopRecordingId;
        public int RecordingId;
        public bool Decided = true;
        public int PressId;
    }

    public const int ExternalRule = -1;

    private readonly Func<double> _now;
    private readonly Action<TimeSpan, Action> _schedule;
    private readonly IHotkeyActions _actions;
    private readonly Lock _gate = new();
    private List<State> _states = [];
    private bool _externalRecording;
    private double _threshold = 0.3;
    private int _generation;
    private int _recordingId;

    /// <param name="now">Monotonic clock in seconds.</param>
    /// <param name="schedule">Runs an action after a delay (on any thread).</param>
    public HotkeyStateMachine(Func<double> now, Action<TimeSpan, Action> schedule, IHotkeyActions actions)
    {
        _now = now;
        _schedule = schedule;
        _actions = actions;
    }

    /// <summary>What each press did, for the log (called on the hook thread, must not block).</summary>
    public Action<string>? Log { get; set; }

    public IReadOnlyList<HotkeyRule> Rules
    {
        get
        {
            lock (_gate)
                return _states.Select(s => s.Rule).ToList();
        }
    }

    public bool IsRecording
    {
        get
        {
            lock (_gate)
                return _externalRecording || _states.Any(s => s.Recording);
        }
    }

    /// <summary>
    /// Replaces the rules; a recording in progress is finished. The same rules again (any other setting was saved)
    /// change nothing, so a dictation in progress and a held key are not disturbed.
    /// </summary>
    public void SetRules(IEnumerable<HotkeyRule> rules, double thresholdSeconds)
    {
        var list = rules.ToList();
        lock (_gate)
        {
            if (thresholdSeconds == _threshold && list.SequenceEqual(_states.Select(s => s.Rule)))
                return;
            for (int i = 0; i < _states.Count; i++)
            {
                if (_states[i].Recording)
                    _actions.Finish(i);
            }
            _states = list.Select(r => new State(r)).ToList();
            _threshold = thresholdSeconds;
            _generation++;
        }
    }

    /// <summary>Whether any rule uses this key (so the hook knows which events to look at).</summary>
    public bool Watches(string key)
    {
        lock (_gate)
            return _states.Any(s => s.Rule.Chord.Key == key);
    }

    /// <summary>Handles a key or side-button event. Returns true when the event must be blocked.</summary>
    public bool OnKey(string key, KeyAction action, ModifierKeys modifiers)
    {
        lock (_gate)
        {
            int idx = _states.FindIndex(s => s.Down && s.Rule.Chord.Key == key);
            if (idx >= 0 && action == KeyAction.Down && _now() - _states[idx].LastDown > MissedReleaseSeconds)
            {
                Log?.Invoke($"Hotkey {key}: the last release was missed; this is a new press");
                OnUp(idx);
                idx = -1;
            }
            if (idx < 0)
            {
                idx = Match(key, modifiers);
                if (idx < 0)
                    return false;
                if (!_states[idx].Recording && _states.FindIndex(s => s.Recording && s.Rule.Chord.Key == key) is var recording and >= 0)
                    idx = recording;
                if (action == KeyAction.Up)
                    return _states[idx].Rule.Suppress;
            }
            return action == KeyAction.Down ? OnDown(idx) : OnUp(idx);
        }
    }

    private int Match(string key, ModifierKeys modifiers)
    {
        int exact = _states.FindIndex(s => s.Rule.Chord.Key == key && s.Rule.Chord.Modifiers == modifiers && modifiers != ModifierKeys.None);
        if (exact >= 0)
            return exact;
        return _states.FindIndex(s => s.Rule.Chord.Key == key && s.Rule.Chord.Modifiers == ModifierKeys.None);
    }

    private bool OnDown(int idx)
    {
        var s = _states[idx];
        double now = _now();
        if (s.Down)
        {
            s.LastDown = now;
            return !s.PassThrough && s.Rule.Suppress;
        }
        s.Down = true;
        s.LastDown = now;
        s.Ignored = false;

        int recording = _states.FindIndex(o => o.Recording);
        bool sharedToggle = recording >= 0 && s.Rule.Mode == HotkeyMode.Toggle
            && _states[recording].Rule.Mode == HotkeyMode.Toggle && _states[recording].Rule.Action == s.Rule.Action;
        if (_externalRecording || (recording >= 0 && recording != idx && !sharedToggle))
        {
            s.PassThrough = true;
            return false;
        }
        s.PassThrough = false;

        if (s.Rule.Mode == HotkeyMode.Hold)
        {
            if (!s.Recording)
                Launch(idx, now);
            return s.Rule.Suppress;
        }

        double lastFinish = _states.Where(o => o.Rule.Chord.Key == s.Rule.Chord.Key
            || (o.Rule.Mode == HotkeyMode.Toggle && o.Rule.Action == s.Rule.Action)).Max(o => o.LastFinish);
        if (recording < 0 && now - lastFinish < RestartGuardSeconds)
        {
            s.Ignored = true;
            Log?.Invoke($"Hotkey {Name(s)}: pressed {now - lastFinish:F2} s after finishing, ignored (double tap)");
            return s.Rule.Suppress;
        }

        if (s.Rule.Suppress)
        {
            if (recording >= 0)
                Stop(recording, now);
            else
                Launch(idx, now);
            return true;
        }

        s.StopTarget = recording >= 0 ? _states[recording] : null;
        s.StopRecordingId = s.StopTarget?.RecordingId ?? 0;
        s.Decided = false;
        int press = ++s.PressId, generation = _generation;
        if (s.StopTarget is null)
            Launch(idx, now);
        _schedule(TimeSpan.FromSeconds(_threshold * 0.8), () => Deadline(idx, press, generation));
        return false;
    }

    private bool OnUp(int idx)
    {
        var s = _states[idx];
        s.Down = false;
        if (s.PassThrough)
        {
            s.PassThrough = false;
            return false;
        }
        if (s.Ignored)
        {
            s.Ignored = false;
            return s.Rule.Suppress;
        }

        double now = _now();
        if (s.Rule.Mode == HotkeyMode.Hold)
        {
            if (!s.Recording)
                return s.Rule.Suppress;
            double duration = now - s.Start;
            s.Recording = false;
            if (duration < _threshold)
            {
                Log?.Invoke($"Hotkey {Name(s)}: released after {duration:F2} s, cancelled (a tap)");
                _actions.Cancel(idx);
                if (s.Rule.Suppress)
                    _actions.Reemit(idx);
            }
            else
            {
                Log?.Invoke($"Hotkey {Name(s)}: released after {duration:F2} s, finished");
                _actions.Finish(idx);
                if (s.Rule.Chord.IsToggleKey && !s.Rule.Suppress)
                    _actions.RestoreToggleKey(idx);
            }
        }
        else if (!s.Rule.Suppress && !s.Decided)
        {
            s.Decided = true;
            if (s.StopTarget is { Recording: true } target && target.RecordingId == s.StopRecordingId)
                Stop(_states.IndexOf(target), now);
        }
        return s.Rule.Suppress;
    }

    private void Deadline(int idx, int press, int generation)
    {
        lock (_gate)
        {
            if (generation != _generation || idx >= _states.Count)
                return;
            var s = _states[idx];
            if (s.PressId != press || s.Decided)
                return;
            s.Decided = true;
            if (s.StopTarget is null && s.Recording)
            {
                s.Recording = false;
                Log?.Invoke($"Hotkey {Name(s)}: held past {_threshold * 0.8:F2} s, so it is normal use of the key; recording cancelled");
                _actions.Cancel(idx);
            }
            else if (s.StopTarget is { Recording: true } target && target.RecordingId == s.StopRecordingId)
            {
                Log?.Invoke($"Hotkey {Name(s)}: held past {_threshold * 0.8:F2} s, so it is normal use of the key; still recording");
            }
        }
    }

    private void Launch(int idx, double now)
    {
        var s = _states[idx];
        s.Recording = true;
        s.RecordingId = ++_recordingId;
        s.Start = now;
        Log?.Invoke($"Hotkey {Name(s)}: recording");
        _actions.Launch(idx);
    }

    /// <summary>Ends a toggle recording: finished, or cancelled when it is too short to hold anything said.</summary>
    private void Stop(int idx, double now)
    {
        var s = _states[idx];
        double duration = now - s.Start;
        s.Recording = false;
        s.LastFinish = now;
        if (duration < _threshold)
        {
            Log?.Invoke($"Hotkey {Name(s)}: pressed again after {duration:F2} s, cancelled");
            _actions.Cancel(idx);
        }
        else
        {
            Log?.Invoke($"Hotkey {Name(s)}: pressed again after {duration:F2} s, finished");
            _actions.Finish(idx);
        }
    }

    private static string Name(State s) => s.Rule.Chord.ToString();

    /// <summary>UDP "START": records as if the first dictation hotkey were held.</summary>
    public bool IsExternalLaunch { get; private set; }

    public void ExternalStart()
    {
        lock (_gate)
        {
            if (_externalRecording || _states.Any(s => s.Recording))
                return;
            int first = _states.FindIndex(s => s.Rule.Action == HotkeyAction.Dictate);
            if (first >= 0)
            {
                IsExternalLaunch = true;
                try { Launch(first, _now()); }
                finally { IsExternalLaunch = false; }
                return;
            }
            _externalRecording = true;
            _actions.Launch(ExternalRule);
        }
    }

    /// <summary>UDP "STOP": finishes whatever is recording.</summary>
    public void ExternalStop()
    {
        lock (_gate)
        {
            for (int i = 0; i < _states.Count; i++)
            {
                if (_states[i].Recording)
                {
                    _states[i].Recording = false;
                    _actions.Finish(i);
                }
            }
            if (_externalRecording)
            {
                _externalRecording = false;
                _actions.Finish(ExternalRule);
            }
        }
    }
}
