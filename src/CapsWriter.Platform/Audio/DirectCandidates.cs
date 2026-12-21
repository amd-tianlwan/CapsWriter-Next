using System.Diagnostics;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Audio;

// Cuts for final drafts are independent of the committed prefix. A pause is only
// permission to try a request; its tail must still pass the sample-level check.
internal sealed class CandidatePause(int delayMs)
{
    private readonly SpeechActivity _activity = new(levelShare: 0);
    private int _speechFrames;
    private long _lastSpeech, _attempted;
    private double _quietDb = -75;
    private int _quietFrames;

    public void Append(ReadOnlySpan<float> samples) => _activity.Append(samples, Observe);

    private void Observe(double db, bool speech)
    {
        if (speech || db > -56)
        {
            _speechFrames++;
            _lastSpeech = _activity.Frames;
            _quietFrames = 0;
        }
        else
        {
            _quietDb = _quietFrames == 0 ? db : Math.Min(_quietDb, db);
            _quietFrames++;
        }
    }

    public long LastSound => _lastSpeech * SpeechActivity.FrameSamples;
    public bool Ready(bool releasing, bool needPause) => _speechFrames >= 8 && _lastSpeech > _attempted &&
        (releasing ? !needPause || _quietFrames > 0 : _quietFrames * 20 >= delayMs) &&
        (_attempted == 0 || _lastSpeech - _attempted >= 15);

    public double Mark()
    {
        _attempted = _lastSpeech;
        return _quietFrames == 0 || _quietDb <= -75 ? -90 : Math.Clamp(_quietDb + 6, -74, -55);
    }

    public static bool QuietTail(ReadOnlySpan<float> tail, double threshold)
    {
        // A very short negation or a partial frame at key-up is significant.
        // SpeechActivity floors its reading at -75 dB. A digital pause (or an
        // unconfirmed end at key-up) requires silence down to one PCM step.
        if (threshold < -75)
        {
            foreach (var sample in tail)
                if (!(Math.Abs(sample) < 1f / 32768)) return false;
            return true;
        }
        for (int offset = 0; offset < tail.Length; offset += 80)
        {
            var frame = tail.Slice(offset, Math.Min(80, tail.Length - offset));
            if (!(SpeechActivity.Energy(frame) <= threshold)) return false;
        }
        return true;
    }
}

public sealed partial class DirectRecording
{
    private sealed class Candidate(AudioSegment part, string prefix, DirectContext context, double threshold,
        Task<CodexAudioTask> connection, CancellationTokenSource stop)
    {
        public readonly AudioSegment Part = part;
        public readonly string Prefix = prefix;
        public readonly DirectContext Context = context;
        public readonly double QuietDb = threshold;
        public readonly Task<CodexAudioTask> Connection = connection;
        public readonly CancellationTokenSource Stop = stop;
        public Task<SpeechText> Reply = null!;
        public long Submitted;
    }

    private readonly CandidatePause? _pause;
    private readonly bool _raceFinal;
    private readonly Func<AppConfig, SelectedText?, DirectContext?>? _candidateContext;
    private Candidate? _candidate;
    private Task<CodexAudioTask>? _spare;
    internal bool Fast => _pause != null;
    internal Task? PendingCandidate => _candidate?.Reply;

    // Never lend the only ready connection to speculation. A changed tail
    // must not wait for either the discarded turn or another process launch.
    private void WarmSpare()
    {
        if (_spare != null || _candidate != null || _failed || _stop.IsCancellationRequested) return;
        var settings = _prepared is { IsCompletedSuccessfully: true } ready ? ready.Result.Settings : _config!.Llm.Codex;
        var token = _stop.Token;
        var instructions = PrimeInstructions(_prefix.Length > 0, false);
        _spare = Task.Run(() => PrepareAsync(settings, _prime, token, instructions), token);
    }

    private string PrimeInstructions(bool prefix, bool overlap)
    {
        var selected = _selection is { IsCompletedSuccessfully: true } ? _selection.Result : null;
        if (Fast && selected is { Status: SelectionStatus.Selected, Replaceable: true })
            return DictationPipeline.EditInstructions(EditProfile.Default.SystemPrompt)
                + (prefix ? CodexAudioTask.EditSuffix(overlap) : "");
        var mode = _config!.Llm.Enabled && selected?.Status != SelectionStatus.Selected
            ? SpeechMode.Polish : SpeechMode.Verbatim;
        // Non-null audio selects the audio-tail instructions. This dummy request never leaves the process.
        return CodexSpeech.Build(prefix ? [] : null, mode, [], selected?.Scene.Kind ?? SceneKind.Unknown,
            prefix: prefix ? "x" : "", overlap: overlap).Instructions;
    }

    private async Task<CodexAudioTask> PrimeTailAsync(CodexAudioTask current, string instructions, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await current.Session!.PrimeAsync(instructions, deadline.Token).ConfigureAwait(false);
            return current;
        }
        catch (Exception ex)
        {
            current.Dispose();
            ct.ThrowIfCancellationRequested();
            _lifetime.ThrowIfCancellationRequested();
            throw new IOException("尾段会话预热失败", ex);
        }
    }

    private void ConsiderCandidate(PauseSegmenter buffer, bool releasing = false)
    {
        if (_candidate is { } previous &&
            (previous.Part.End < _pause!.LastSound || previous.Prefix != _prefix))
            DropCandidate();

        if (!releasing && buffer.TotalSamples >= SegmentBuffer.SampleRate / 2 && _pause!.LastSound > 0)
            WarmSpare();
        if (_candidate != null || _preview != null || _failed || _selection is { IsCompletedSuccessfully: false } ||
            _prepared is not { IsCompletedSuccessfully: true } ready || ready.Result.Session == null ||
            _spare is not { IsCompletedSuccessfully: true } spare || spare.Result.Session == null ||
            spare.Result.Settings != ready.Result.Settings ||
            buffer.TotalSamples < SegmentBuffer.SampleRate / 2 || _stop.IsCancellationRequested)
            return;

        var selection = _selection?.Result;
        if (selection is { Status: SelectionStatus.Selected, Replaceable: false }) return;
        if (!_pause!.Ready(releasing, _raceFinal) || _pause.LastSound <= (_completed == 0 ? 0 : _segments[_completed - 1].End)) return;
        var threshold = _pause.Mark();
        try
        {
            var part = buffer.Open(buffer.TotalSamples);
            if (part == null) return;
            if (_completed < _segments.Count)
            {
                if (part.End - _segments[_completed].Start > MaxBatch) return;
                _segments.Add(part);
                try { part = Combine(_segments.Count); }
                finally { _segments.RemoveAt(_segments.Count - 1); }
            }
            if (CodexAudioTask.IsSilent(part.Samples) || !_voice.CanSendOriginal(part)) return;
            var context = _candidateContext!(_config!, selection);
            if (context == null) return;

            lock (_gate)
            {
                if (_disposed || _finishing || _lifetime.IsCancellationRequested) return;
                var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, _stop.Token);
                var candidate = new Candidate(part, _prefix, context, threshold, ready, stop);
                var settings = ready.Result.Settings;
                _prepared = spare;
                _spare = null;
                _candidate = candidate;
                var ct = stop.Token;
                candidate.Reply = Task.Run(async () =>
                {
                    var session = await candidate.Connection.WaitAsync(ct).ConfigureAwait(false);
                    if (session.Settings != settings || session.Session == null)
                        throw new InvalidOperationException("提前推理的模型与本次录音不一致");
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Exchange(ref candidate.Submitted, Stopwatch.GetTimestamp());
                    return await session.HearAsync(part.Samples, context.Mode, context.Terms, context.Scene.Kind,
                        context.Reference, ct, candidate.Prefix, part.OverlapsPrevious, context.Edit).ConfigureAwait(false);
                }, ct);
                worker.Log?.Invoke($"Codex candidate started: end={part.End}, edit={context.Edit != null}");
            }
        }
        catch (Exception e)
        {
            worker.Log?.Invoke($"Codex candidate skipped: {e.GetType().Name}");
        }
    }

    private void DropCandidate()
    {
        if (Interlocked.Exchange(ref _candidate, null) is not { } old) return;
        old.Stop.Cancel();
        old.Stop.Dispose();
        CleanUp(old.Connection, old.Reply);
    }

    private bool Matches(Candidate candidate, AudioSegment part, float[] samples, DirectContext input)
    {
        var sent = Interlocked.Read(ref candidate.Submitted);
        var prior = candidate.Part;
        if (sent == 0 || !candidate.Context.Matches(input) || candidate.Prefix != _prefix ||
            prior.Start != part.Start || prior.OverlapsPrevious != part.OverlapsPrevious ||
            _pause!.LastSound > prior.End || !samples.AsSpan().StartsWith(prior.Samples) ||
            !CandidatePause.QuietTail(samples.AsSpan(prior.Samples.Length), candidate.QuietDb))
        {
            DropCandidate();
            worker.Log?.Invoke("Codex candidate discarded: input changed or not ready");
            return false;
        }
        return true;
    }

    private async Task<(CodexAudioTask Session, SpeechText Text)> FinishDraftAsync(
        CodexAudioTask primary, AudioSegment part, float[] samples, DirectContext input, CancellationToken ct)
    {
        Task<SpeechText> Hear(CodexAudioTask session, CancellationToken stop) =>
            session.HearAsync(samples, input.Mode, input.Terms, input.Scene.Kind, input.Reference,
                stop, _prefix, part.OverlapsPrevious, input.Edit);
        var draft = _candidate;
        if (draft != null && !Matches(draft, part, samples, input)) draft = null;
        var alternate = draft?.Connection.Result;
        var pending = draft?.Reply;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token, _lifetime);
        if (_raceFinal && draft == null && _spare is { IsCompletedSuccessfully: true } spare &&
            spare.Result.Settings == primary.Settings && spare.Result.Session != null && !CodexAudioTask.IsSilent(samples) &&
            _selection is not { IsCompletedSuccessfully: false } &&
            _selection?.Result.Status != SelectionStatus.Unavailable &&
            (_selection?.Result.Status != SelectionStatus.Selected || input.Edit != null))
        {
            alternate = spare.Result;
            pending = Hear(alternate, stop.Token);
        }
        if (alternate == null || pending == null)
            return (primary, await Hear(primary, ct).ConfigureAwait(false));

        Task<SpeechText>? full = null;
        try
        {
            bool done = pending.IsCompletedSuccessfully;
            // A draft with a substantial head start usually wins. Use both warm
            // connections on immediate release, or if the draft is already slow.
            var lead = draft == null ? 0 : Stopwatch.GetElapsedTime(draft.Submitted).TotalMilliseconds;
            if (_raceFinal && !pending.IsCompleted && (lead < 250 || lead > 1500))
            {
                worker.Log?.Invoke("Codex parallel final started");
                full = Hear(primary, stop.Token);
                var first = await Task.WhenAny(full, pending).WaitAsync(stop.Token).ConfigureAwait(false);
                if (first == full && full.IsCompletedSuccessfully && full.Result.Raw.Length > 0)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    DropCandidate();
                    return (primary, full.Result);
                }
            }
            try
            {
                var text = await pending.WaitAsync(stop.Token).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (text.Raw.Length > 0 && alternate.Settings == alternate.Session!.Settings)
                {
                    if (draft != null) worker.Log?.Invoke($"Codex candidate used: ready={done}, leadMs={lead:F0}");
                    else worker.Log?.Invoke("Codex parallel final used");
                    return (alternate, text);
                }
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                worker.Log?.Invoke($"Codex candidate failed: {e.GetType().Name}");
            }
            stop.Token.ThrowIfCancellationRequested();
            return (primary, await (full ?? Hear(primary, stop.Token)).WaitAsync(stop.Token).ConfigureAwait(false));
        }
        finally
        {
            stop.Cancel();
            if (full != null) _ = ObserveAsync(full);
            if (draft == null) _ = ObserveAsync(pending);
        }

        static async Task ObserveAsync(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception) { }
        }
    }
}
