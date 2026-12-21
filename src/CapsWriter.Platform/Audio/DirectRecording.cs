using System.Diagnostics;
using System.Text.Json;
using CapsWriter.Asr;
using CapsWriter.Asr.Voice;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Audio;

/// <summary>Freezes the resolved model after the first segment of a recording or file.</summary>
internal sealed class CodexAudioTask(ICodexClient client, CodexSettings settings, ICodexSession? session = null) : IDisposable
{
    public CodexSettings Settings { get; private set; } = session?.Settings ?? settings;
    public ICodexSession? Session => session;
    public string? ProposedEdit { get; private set; }
    public void Dispose() => session?.Dispose();

    internal static bool IsSilent(float[] audio) =>
        audio.Length < TranscriptAssembler.MinSegmentSamples || SpeechActivity.Energy(audio) <= -74;

    internal static string EditSuffix(bool overlap) =>
        "\n录音仅为指令的最后一段。raw 只写本段原话，edit 必须依据前文和本段合成的完整指令，服从最后的改口。"
        + (overlap ? "开头可能和前文末尾重叠，重复部分只理解一次。" : "");

    public async Task<SpeechText> HearAsync(float[] audio, SpeechMode mode, string[] terms,
        SceneKind scene, string context, CancellationToken ct, string prefix = "", bool overlap = false,
        CodexRequest? edit = null)
    {
        ct.ThrowIfCancellationRequested();
        bool silent = IsSilent(audio);
        if (silent && (mode != SpeechMode.Polish || prefix.Length == 0)) return new("", "");
        var request = CodexSpeech.Build(silent ? null : CodexSpeech.Wav(audio), mode, terms, scene, context,
            prefix: prefix, overlap: overlap);
        if (edit != null)
            request = edit with
            {
                Instructions = edit.Instructions + (prefix.Length > 0 ? EditSuffix(overlap) : ""),
                Audio = request.Audio, Text = edit.Text + "\n" + request.Text
            };
        ct.ThrowIfCancellationRequested();
        var answer = session == null
            ? await client.AskAsync(Settings, request, ct).ConfigureAwait(false)
            : await session.AskAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (answer.Effort != Settings.Effort || !Settings.AutoUpgrade && answer.Model != Settings.Model)
            throw new InvalidDataException("Codex 返回的模型或档位与本次任务不一致");
        Settings = new(answer.Model, answer.Effort, false);
        var text = CodexSpeech.Parse(answer.Text, mode, prefix.Length > 0);
        if (edit != null && text.Raw.Length > 0)
        {
            using var doc = JsonDocument.Parse(answer.Text);
            ProposedEdit = doc.RootElement.TryGetProperty("edit", out var proposal) && proposal.ValueKind == JsonValueKind.Object
                ? proposal.GetRawText() : "";
        }
        if (silent && text.Raw.Length > 0) throw new InvalidDataException("无音频时返回了额外的逐字稿");
        return text;
    }
}

internal sealed record DirectProfile(bool Warmup, SegmentationProfile? Cuts, SegmentationProfile? EditCuts = null)
{
    public const int EditSegmentSeconds = 10;
    public bool Prime { get; init; }
    public bool Reconnect { get; init; }
    public bool CombineEdit { get; init; }
    public int CandidatePauseMs { get; init; }
    public bool RaceFinal { get; init; }
    public static readonly DirectProfile Baseline = Streaming(16, 28) with
    {
        EditCuts = Streaming(EditSegmentSeconds, 28).Cuts, Prime = true, Reconnect = true, CombineEdit = true
    };
    public static readonly DirectProfile Default = Baseline with { CandidatePauseMs = 80, RaceFinal = true };

    public static DirectProfile Streaming(double minSeconds, double maxSeconds, double pauseSeconds = 0.5) =>
        new(true, new SegmentationProfile
        {
            MinSegmentSeconds = minSeconds, MaxSegmentSeconds = maxSeconds, PauseSeconds = pauseSeconds,
            OverlapSeconds = 2, JoinAtPauses = PauseJoin.Keep, PreviousTextAsContext = true
        });
}

/// <summary>The recorder owns the prefix until it hands this recording to the pipeline.
/// Background requests never publish results, including when cancellation loses the race.</summary>
public sealed partial class DirectRecording(AsrWorker worker, AsrSessionOptions options) : IDisposable
{
    private const int MaxBatch = 68 * SegmentBuffer.SampleRate;
    private readonly DirectVoiceFilter _voice = new(worker, options);
    private ISegmenter _buffer = new SegmentBuffer();
    private SegmentationProfile? _editCuts;
    private readonly List<AudioSegment> _segments = [];
    private readonly ICodexClient? _client;
    private readonly AppConfig? _config;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _superseded = new();
    private readonly Lock _gate = new();
    private readonly Task<SelectedText>? _selection;
    private readonly bool _prime, _reconnect;
    private bool _sending;
    private readonly CancellationToken _lifetime;
    private readonly SemaphoreSlim _filterGate = new(1, 1);
    private Task<CodexAudioTask>? _prepared;
    private Task<SpeechText>? _preview;
    private int _pendingEnd, _completed;
    private string _prefix = "";
    private string[]? _terms;
    private bool _failed, _finishing;
    private bool _disposed;

    internal DirectRecording(AsrWorker worker, AsrSessionOptions options, ICodexClient client, AppConfig config,
        DirectProfile profile, Task<SelectedText>? selection = null,
        Func<AppConfig, SelectedText?, DirectContext?>? candidateContext = null) : this(worker, options)
    {
        if (!profile.Warmup) return;
        _client = client;
        _config = config;
        _selection = selection;
        if (profile.CandidatePauseMs > 0 && profile.Cuts != null && candidateContext != null)
        {
            _candidateContext = candidateContext;
            _pause = new CandidatePause(profile.CandidatePauseMs);
            _raceFinal = profile.RaceFinal;
        }
        _prime = profile.Prime;
        _reconnect = profile.Reconnect;
        CombineEdit = profile.CombineEdit;
        _lifetime = config.Llm.ServiceLifetime;
        if (profile.Cuts != null) _buffer = new PauseSegmenter(profile.Cuts);
        _editCuts = profile.EditCuts;
    }

    internal CodexSettings? Resolved { get; private set; }
    internal ICodexSession? EditSession { get; private set; }
    internal bool CombineEdit { get; }
    internal CodexRequest? EditTemplate { get; set; }
    internal string? ProposedEdit { get; private set; }
    internal Task? PendingPreview => _preview;
    internal Task? Preparation => _spare == null ? _prepared : Task.WhenAll(_prepared!, _spare);
    internal void Finish()
    {
        if (Fast && _buffer is PauseSegmenter pauses) ConsiderCandidate(pauses, releasing: true);
        _finishing = true;
        lock (_gate)
            if (!_sending && _preview is { IsCompleted: false }) _superseded.Cancel();
    }

    private async Task<CodexAudioTask> PrepareAsync(CodexSettings settings, bool prime, CancellationToken token, string? instructions = null)
    {
        using var warmup = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime);
        var session = await _client!.PrepareAsync(settings, warmup.Token).ConfigureAwait(false);
        try
        {
            if (prime && session != null)
            {
                // Only static instructions. No audio, selection, terms or chat context until a real turn.
                instructions ??= PrimeInstructions(false, false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(warmup.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                try { await session.PrimeAsync(instructions, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!warmup.IsCancellationRequested)
                {
                    throw new TimeoutException("Codex 会话预热超时");
                }
            }
            return new CodexAudioTask(_client, settings, session);
        }
        catch
        {
            session?.Dispose();
            throw;
        }
    }

    // Selection lookup runs concurrently with recording. Re-plan only uncut samples, never a sent prefix.
    internal void ConfirmEdit()
    {
        if (_editCuts is not { } cuts) return;
        _editCuts = null;
        if (_segments.Count != 0 || _buffer is not PauseSegmenter original) return;
        _buffer = new PauseSegmenter(cuts);
        if (original.Open(original.TotalSamples) is { } buffered)
            _segments.AddRange(_buffer.Append(buffered.Samples));
    }

    internal void Warm()
    {
        if (_prepared != null || _client == null || _stop.IsCancellationRequested || _lifetime.IsCancellationRequested) return;
        var settings = _config!.Llm.Codex;
        var ct = _stop.Token;
        _prepared = Task.Run(() => PrepareAsync(settings, _prime, ct), ct);
    }

    public void Append(ReadOnlySpan<float> samples)
    {
        if (_lifetime.IsCancellationRequested)
        {
            CloseSession();
            return;
        }
        Warm();
        _voice.Append(samples);
        _segments.AddRange(_buffer.Append(samples));
        _pause?.Append(samples);
        if (_buffer is not PauseSegmenter pauses || _finishing || _failed) return;
        AcceptPreview();
        if (Fast) ConsiderCandidate(pauses);
        if (_candidate != null || _preview != null || _failed || _completed == _segments.Count) return;

        // A pause followed by release should still cost just one request.
        int available = _segments.Count;
        var last = _segments[^1];
        if (last.Cut == SegmentCut.Pause && pauses.LastSpeechEnd <= last.ReadyAt + SegmentBuffer.SampleRate / 10)
            available--;
        if (available <= _completed) return;
        _pendingEnd = BatchEnd(available);
        var part = Combine(_pendingEnd);
        string prefix = _prefix;
        var token = _stop.Token;
        var soft = _superseded.Token;
        var prepared = _prepared!;
        _preview = Task.Run(async () =>
        {
            using var hard = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(hard.Token, soft);
            var task = await prepared.WaitAsync(linked.Token).ConfigureAwait(false);
            var audio = await SelectAsync(part, hard.Token, soft).ConfigureAwait(false);
            lock (_gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                _sending = true;
            }
            _terms ??= CodexSpeech.Spellings(_config!, null, []);
            return await task.HearAsync(audio, SpeechMode.Verbatim, _terms, SceneKind.Unknown, "", linked.Token,
                prefix, part.OverlapsPrevious).ConfigureAwait(false);
        }, token);
    }

    private void AcceptPreview()
    {
        if (_preview is not { IsCompleted: true } done) return;
        _preview = null;
        _sending = false;
        if (done.IsCompletedSuccessfully)
        {
            Commit(_pendingEnd, done.Result.Raw);
            if (Fast && !_finishing && _prime && _prefix.Length > 0 &&
                _prepared is { IsCompletedSuccessfully: true } ready && ready.Result.Session != null)
            {
                var current = ready.Result;
                bool overlap = _segments[_completed - 1].Cut == SegmentCut.Limit;
                string instructions = PrimeInstructions(true, overlap);
                var token = _stop.Token;
                _prepared = Task.Run(() => PrimeTailAsync(current, instructions, token));
            }
        }
        else if (!_superseded.IsCancellationRequested)
        {
            _failed = true;
            worker.Log?.Invoke($"Codex preview discarded: {done.Exception?.GetBaseException().GetType().Name ?? "cancelled"}");
        }
    }

    private void Commit(int end, string raw)
    {
        _prefix = _segments[_completed].OverlapsPrevious
            ? JoinOverlap(_prefix, raw)
            : TranscriptAssembler.Join(_prefix, raw, PauseJoin.Keep);
        _completed = end;
    }

    // Match only the boundary. A matching technical term elsewhere in either clause is not a cut.
    internal static string JoinOverlap(string previous, string next)
    {
        var tail = previous.AsSpan().TrimEnd("。！？；，,.!?; ");
        for (int size = Math.Min(100, Math.Min(tail.Length, next.Length)); size >= 2; size--)
        {
            if (!tail[^size..].Equals(next.AsSpan(0, size), StringComparison.OrdinalIgnoreCase)) continue;
            if (tail.Length > size && char.IsAsciiLetterOrDigit(tail[^(size + 1)]) && char.IsAsciiLetterOrDigit(next[0])) continue;
            if (next.Length > size && char.IsAsciiLetterOrDigit(next[size - 1]) && char.IsAsciiLetterOrDigit(next[size])) continue;
            return string.Concat(tail, next.AsSpan(size));
        }
        return TranscriptAssembler.Join(previous, next, PauseJoin.Keep);
    }

    private int BatchEnd(int available)
    {
        int end = _completed + 1;
        while (end < available && _segments[end].End - _segments[_completed].Start <= MaxBatch) end++;
        return end;
    }

    private AudioSegment Combine(int end)
    {
        var first = _segments[_completed];
        if (end == _completed + 1) return first;
        var last = _segments[end - 1];
        var audio = new float[last.End - first.Start];
        for (int i = _completed; i < end; i++)
            _segments[i].Samples.CopyTo(audio, _segments[i].Start - first.Start);
        return first with { Samples = audio, Cut = last.Cut, ReadyAt = last.ReadyAt };
    }

    private async Task<float[]> SelectAsync(AudioSegment part, CancellationToken ct, CancellationToken superseded = default)
    {
        var start = Stopwatch.GetTimestamp();
        await _filterGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await _voice.SelectAsync(part, ct, superseded).ConfigureAwait(false); }
        finally
        {
            _filterGate.Release();
            worker.Log?.Invoke($"Codex voice check: preview={superseded.CanBeCanceled}, superseded={superseded.IsCancellationRequested}, ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0}");
        }
    }

    internal async Task<SpeechText> RecognizeAsync(ICodexClient client, CodexSettings settings, SpeechMode mode, string[] terms,
        SceneKind scene, string context, CancellationToken ct, DirectContext? input = null)
    {
        ct.ThrowIfCancellationRequested();
        _lifetime.ThrowIfCancellationRequested();
        _segments.Add(_buffer.TakeFinal());
        AcceptPreview();
        if (_prefix.Length == 0 && _segments.Count == 1 && CodexAudioTask.IsSilent(_segments[0].Samples))
            return new("", "");
        var connection = ResolveSessionAsync(client, settings, ct);
        if (_buffer is SegmentBuffer)
        {
            var single = await connection.ConfigureAwait(false);
            string raw = "", final = "";
            foreach (var part in _segments)
            {
                var audio = await SelectAsync(part, ct).ConfigureAwait(false);
                var text = await single.HearAsync(audio, mode, terms, scene, context, ct).ConfigureAwait(false);
                raw = TextMerger.Merge(raw, text.Raw);
                final = TextMerger.Merge(final, text.Final);
            }
            Resolved = single.Settings;
            return new(raw, final);
        }

        // A replacement process can start while the merged range is checked on the local worker.
        while (true)
        {
            int end = BatchEnd(_segments.Count);
            var part = Combine(end);
            var samples = await SelectAsync(part, ct).ConfigureAwait(false);
            bool last = end == _segments.Count;
            var task = await connection.ConfigureAwait(false);
            SpeechText result;
            if (last && Fast && input != null)
                (task, result) = await FinishDraftAsync(task, part, samples, input, ct).ConfigureAwait(false);
            else
                result = await task.HearAsync(samples, last ? mode : SpeechMode.Verbatim, terms, scene,
                    last ? context : "", ct, _prefix, part.OverlapsPrevious,
                    last && (Fast || _completed == 0 && _segments.Count == 1) ? EditTemplate : null).ConfigureAwait(false);
            EditSession = task.Session;
            ProposedEdit = task.ProposedEdit;
            Commit(end, result.Raw);
            Resolved = task.Settings;
            if (last)
                return new(_prefix, mode == SpeechMode.Polish ? result.Final : _prefix);
        }
    }

    private async Task<CodexAudioTask> ResolveSessionAsync(ICodexClient client, CodexSettings settings, CancellationToken ct)
    {
        bool interrupted;
        lock (_gate)
        {
            interrupted = _sending || _failed;
            if (_preview != null) _superseded.Cancel();
        }
        if (interrupted && _prepared is { IsCompletedSuccessfully: true })
            settings = _prepared.Result.Settings;
        if (interrupted && _spare is { IsCompletedSuccessfully: true } spare &&
            spare.Result.Session != null && spare.Result.Settings == settings)
        {
            CleanUp(_prepared, _preview);
            _preview = null;
            _prepared = spare;
            _spare = null;
            return spare.Result;
        }
        if (interrupted || _prepared is not { } ready)
            return await ReconnectAsync(client, settings, ct).ConfigureAwait(false);
        try { return await ready.WaitAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            worker.Log?.Invoke($"Codex warmup failed: {ex.GetType().Name}");
            return await ReconnectAsync(client, settings, ct).ConfigureAwait(false);
        }
    }

    public void Dispose() => CloseSession();

    private async Task<CodexAudioTask> ReconnectAsync(ICodexClient client, CodexSettings settings, CancellationToken ct)
    {
        // Never reuse a stream interrupted mid-turn. Keep the replacement for the edit step too.
        if (!_reconnect)
        {
            CloseSession();
            return new CodexAudioTask(client, settings);
        }
        Task<CodexAudioTask> next;
        lock (_gate)
        {
            if (_disposed) throw new OperationCanceledException();
            CleanUp(_prepared, _preview);
            _preview = null;
            var token = _stop.Token;
            _prepared = next = Task.Run(() => PrepareAsync(settings, false, token), token);
        }
        return await next.WaitAsync(ct).ConfigureAwait(false);
    }

    private void CloseSession()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            CleanUp(_prepared, _preview);
            CleanUp(_spare, null);
            DropCandidate();
        }
    }

    private void CleanUp(Task<CodexAudioTask>? ready, Task<SpeechText>? pending)
    {
        if (ready != null)
            _ = Task.Run(async () =>
            {
                try { (await ready.ConfigureAwait(false)).Dispose(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { worker.Log?.Invoke($"Codex cleanup: {ex.GetType().Name}"); }
                if (pending != null)
                    try { await pending.ConfigureAwait(false); } catch (Exception) { }
            });
    }

    internal async Task<AsrSessionResult> RecoverAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var session = worker.StartSession(options);
        using var stop = ct.Register(session.Cancel);
        long end = 0;
        foreach (var segment in _segments)
        {
            ct.ThrowIfCancellationRequested();
            session.Append(segment.Samples.AsSpan((int)(end - segment.Start)));
            end = segment.End;
        }
        return await session.FinishAsync().WaitAsync(ct).ConfigureAwait(false);
    }
}
