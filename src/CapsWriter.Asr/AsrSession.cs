using System.Diagnostics;
using CapsWriter.Asr.Decoder;
using CapsWriter.Asr.Voice;

namespace CapsWriter.Asr;

/// <summary>
/// One recording: its segments are recognized in order on the worker while the recording continues, and the text is
/// assembled and formatted once the last one is done.
/// </summary>
public sealed class AsrSession
{
    private const double Rate = SegmentBuffer.SampleRate;

    /// <summary>The open segment recognized in a pause; it stands for the final segment if only silence follows.</summary>
    private sealed class PauseResult(AudioSegment audio)
    {
        public AudioSegment Audio { get; } = audio;
        public SegmentResult? Result { get; set; }
    }

    private readonly AsrWorker _worker;
    private readonly AsrSessionOptions _options;
    private readonly SegmentationProfile _profile;
    private readonly ISegmenter _segmenter;
    private volatile IVoiceFilter? _filter;
    private readonly TranscriptAssembler _assembler = new();
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource<AsrSessionResult> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _failure;
    private PauseResult? _pauseResult;
    private int _segments;
    private int _queued;
    private int _pending;
    private long _pendingSamples;
    private bool _finishing, _recognizingPause, _hearing;

    public event Action<string>? Progress;

    internal AsrSession(AsrWorker worker, AsrSessionOptions options)
    {
        _worker = worker;
        _options = options;
        _profile = options.Segmentation ?? SegmentationProfile.Fixed(options.SegmentSeconds, options.OverlapSeconds);
        _segmenter = _profile.Create();
        // Only dictation is filtered: a file is somebody else's voice more often than not.
        try
        {
            _filter = options.IsFile ? null : options.VoiceFilter?.Invoke();
        }
        catch (Exception ex)
        {
            worker.Log?.Invoke($"Voice filter could not be created, recognizing the recording as it is: {ex.Message}");
        }
    }

    /// <summary>
    /// The filter hears the recording before it is cut. A filter that fails here is dropped for the rest of the
    /// recording, which then goes to the recognizer as it is: the audio must reach the segmenter whatever happens.
    /// </summary>
    private void FeedFilter(ReadOnlySpan<float> samples)
    {
        if (_filter is not { } filter) return;
        try
        {
            filter.Append(samples);
        }
        catch (Exception ex)
        {
            _filter = null;
            _worker.Log?.Invoke($"Voice filter failed, recognizing the recording as it is: {ex.Message}");
        }
    }

    /// <summary>
    /// The segment as the filter leaves it. A filter that fails must not cost the dictation: the segment is then
    /// recognized as it was recorded.
    /// </summary>
    private FilteredAudio Filtered(AudioSegment segment)
    {
        if (_filter is not { } filter) return FilteredAudio.AsRecorded(segment.Samples);
        try
        {
            return filter.Apply(segment);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _worker.Log?.Invoke($"Voice filter failed, recognizing the segment as recorded: {ex.Message}");
            return FilteredAudio.AsRecorded(segment.Samples);
        }
    }

    /// <summary>
    /// The text of a segment. Without other voices in it this is one recognition of the audio as recorded, the same
    /// as without a filter; with them, the steps of <see cref="VoiceCheck"/>. Only the recognition of the recording
    /// itself may fail the dictation: when a check fails, its result stands.
    /// </summary>
    private SegmentResult Recognize(AudioSegment segment, string context, out string note)
    {
        int calls = 0;
        long checking = 0;
        SegmentResult Decode(float[] samples, bool isSegment)
        {
            bool first = calls++ == 0;
            long started = Stopwatch.GetTimestamp();
            try
            {
                return _worker.RequireEngine().DecodeSegment(samples, isSegment ? context : "", _options.Language, _cancel.Token);
            }
            catch (Exception ex) when (!first && ex is not OperationCanceledException)
            {
                _worker.Log?.Invoke($"Checking the other voices failed, keeping the result of the recording as it is: {ex.Message}");
                return new SegmentResult { Decode = new DecodeResult { Failed = true } };
            }
            finally
            {
                if (!first) checking += Stopwatch.GetTimestamp() - started;
            }
        }

        var result = VoiceCheck.Recognize(Filtered(segment), segment.Samples, Decode, r => r.Decode.Failed || r.Decode.Aborted ? null : r.Text,
            new SegmentResult(), out var outcome);
        note = outcome switch
        {
            VoiceCheck.Outcome.Voiceless => ", only other voices, not recognized",
            VoiceCheck.Outcome.NotInResult => ", other voices not in the result",
            VoiceCheck.Outcome.Kept => ", other voices kept (muting did not take their words out)",
            VoiceCheck.Outcome.Muted => ", other voices muted",
            _ => "",
        } + (calls > 1 ? $", checked in {Stopwatch.GetElapsedTime(0, checking).TotalSeconds:F2}s" : "");
        return result;
    }

    /// <summary>
    /// While the worker is idle, lets it listen to a stretch the filter would mute, so that the check of the segment
    /// has it ready: after the release only what sounded last is left to listen to.
    /// </summary>
    private void HearSuspect()
    {
        if (_filter is not { } filter || _hearing || _recognizingPause || _pending > 0) return;
        VoiceSuspect? suspect;
        try
        {
            suspect = filter.NextSuspect();
        }
        catch (Exception)
        {
            // The segment's own check listens to it then.
            return;
        }
        if (suspect is null) return;
        _hearing = true;
        _worker.Post(() =>
        {
            try
            {
                if (_failure is not null || _cancel.IsCancellationRequested || suspect.Heard is not null) return;
                var result = _worker.RequireEngine().DecodeSegment(suspect.Clip, "", _options.Language, _cancel.Token);
                if (!result.Decode.Failed && !result.Decode.Aborted)
                    suspect.Heard = result.Text;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _worker.Log?.Invoke($"Listening to another voice ahead of the release failed: {ex.Message}");
            }
            finally
            {
                lock (_gate) _hearing = false;
            }
        }, _options.IsFile, _ => { lock (_gate) _hearing = false; });
    }

    public double Seconds { get { lock (_gate) return _segmenter.TotalSamples / Rate; } }

    /// <summary>The context of a segment that follows <paramref name="previous"/>: the hint, then the end of the text so far.</summary>
    public static string ContextAfter(string context, string previous)
    {
        const int Tail = 100;
        var tail = previous.Length <= Tail ? previous : previous[^Tail..];
        return tail.Length == 0 ? context : context.Length == 0 ? tail : context + "\n" + tail;
    }

    public void Append(ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            if (_finishing) throw new InvalidOperationException("The recognition session is already finishing.");
            if (_cancel.IsCancellationRequested) return;
            FeedFilter(samples);
            foreach (var segment in _segmenter.Append(samples))
                Enqueue(segment, _options.Context, reuse: null);
            if (_profile.RecognizeAtPauses && _segmenter is PauseSegmenter pauses)
                RecognizeAtPause(pauses);
            HearSuspect();
        }
    }

    private void Fail(Exception exception)
    {
        Interlocked.CompareExchange(ref _failure, exception, null);
        if (exception is OperationCanceledException) _finished.TrySetCanceled();
        else _finished.TrySetException(exception);
    }

    private string ContextFor(string context) => _profile.PreviousTextAsContext ? ContextAfter(context, _assembler.Text) : context;

    private void Enqueue(AudioSegment segment, string context, PauseResult? reuse)
    {
        if (segment.Samples.Length < TranscriptAssembler.MinSegmentSamples) return;
        int index = ++_queued;
        _pending++;
        _pendingSamples += segment.Samples.Length;
        long queuedAt = Stopwatch.GetTimestamp();
        _worker.Post(() =>
        {
            try
            {
                if (_failure is not null) return;
                _cancel.Token.ThrowIfCancellationRequested();
                double waited = Stopwatch.GetElapsedTime(queuedAt).TotalSeconds;
                SegmentResult result;
                if (reuse?.Result is { } recognized)
                {
                    result = recognized;
                    _worker.Log?.Invoke($"ASR segment {index}: {segment.Start / Rate:F1}-{segment.End / Rate:F1}s ({segment.Cut}), " +
                        $"recognized in the pause at {reuse.Audio.End / Rate:F1}s");
                }
                else
                {
                    result = Recognize(segment, ContextFor(context), out string note);
                    if (result.Decode.Failed || result.Decode.Aborted)
                        throw new AsrInferenceException("语音解码失败，请重试");
                    _cancel.Token.ThrowIfCancellationRequested();
                    _worker.SetRecovery(null);
                    _worker.Log?.Invoke(Describe(index, segment, waited, result) + note);
                }
                _assembler.Add(result.Text, segment.OverlapsPrevious, _profile.JoinAtPauses);
                _segments++;
                Progress?.Invoke(_assembler.Text);
            }
            finally
            {
                lock (_gate)
                {
                    _pending--;
                    _pendingSamples -= segment.Samples.Length;
                }
            }
        }, _options.IsFile, Fail);
    }

    /// <summary>While the worker is idle, recognizes the open segment up to the latest pause.</summary>
    private void RecognizeAtPause(PauseSegmenter pauses)
    {
        long point = pauses.PausePoint;
        if (_recognizingPause || _pending > 0 || point <= (_pauseResult?.Audio.End ?? 0)
            || pauses.Open(point) is not { } open || open.Samples.Length < TranscriptAssembler.MinSegmentSamples)
            return;
        var attempt = _pauseResult = new PauseResult(open);
        _recognizingPause = true;
        string context = open.End / Rate < _options.ContextMinSeconds ? "" : _options.Context;
        _worker.Post(() =>
        {
            try
            {
                if (_failure is not null || _cancel.IsCancellationRequested) return;
                var result = Recognize(open, ContextFor(context), out _);
                if (!result.Decode.Failed && !result.Decode.Aborted)
                    attempt.Result = result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The final segment is then recognized after the release, like without this shortcut.
                _worker.Log?.Invoke($"Recognition in a pause failed: {ex.Message}");
            }
            finally
            {
                lock (_gate) _recognizingPause = false;
            }
        }, _options.IsFile, _ => { lock (_gate) _recognizingPause = false; });
    }

    private static string Describe(int index, AudioSegment segment, double waited, SegmentResult result)
    {
        var decode = result.Decode;
        return $"ASR segment {index}: {segment.Start / Rate:F1}-{segment.End / Rate:F1}s ({segment.Cut}), waited {waited:F2}s, " +
               $"encode {result.EncodeSeconds:F2}s, prefill {decode.PrefillSeconds:F2}s/{decode.PrefillTokens} tokens, " +
               $"generate {decode.GenerateSeconds:F2}s/{decode.GeneratedTokens} tokens";
    }

    public void Cancel()
    {
        _cancel.Cancel();
        _finished.TrySetCanceled();
    }

    public Task<AsrSessionResult> FinishAsync()
    {
        lock (_gate)
        {
            if (_finishing) return _finished.Task;
            _finishing = true;
            var seconds = Seconds;
            long lastSpeech = (_segmenter as PauseSegmenter)?.LastSpeechEnd ?? long.MaxValue;
            var final = _segmenter.TakeFinal();
            var finishedAt = Stopwatch.GetTimestamp();
            // A silent tail after a pause cut has nothing to recognize; a recording that is silent throughout still is.
            bool skip = final.Silent && _queued > 0;
            var reuse = _pauseResult is { } attempt && attempt.Audio.Start == final.Start && lastSpeech <= attempt.Audio.End ? attempt : null;
            if (!_options.IsFile)
                _worker.Log?.Invoke($"ASR release: audio {seconds:F1}s, backlog {_pending} segment(s) / {_pendingSamples / Rate:F1}s, " +
                    $"final {final.Seconds:F1}s" + (skip ? " (silence, skipped)" : reuse is not null ? $" (recognized in the pause at {reuse.Audio.End / Rate:F1}s)" : ""));
            if (!skip)
                Enqueue(final, seconds < _options.ContextMinSeconds ? "" : _options.Context, reuse);
            _worker.Post(() =>
            {
                if (_failure is not null || _cancel.IsCancellationRequested) return;
                if (_filter is { } filter)
                    _worker.Log?.Invoke($"Voice filter: {filter.Describe()}");
                var text = _assembler.Format(_options.ConvertNumbers, _options.AdjustSpacing, _worker.Log);
                _finished.TrySetResult(new AsrSessionResult
                {
                    Text = text, RawText = _assembler.Text, AudioSeconds = seconds,
                    LatencySeconds = Stopwatch.GetElapsedTime(finishedAt).TotalSeconds, Segments = _segments,
                });
            }, _options.IsFile, Fail);
            return _finished.Task;
        }
    }
}
