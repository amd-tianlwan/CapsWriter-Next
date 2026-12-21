namespace CapsWriter.Asr.Voice;

/// <summary>Use the local recognizer only when a suspected bystander needs checking.</summary>
public sealed class DirectVoiceFilter(AsrWorker worker, AsrSessionOptions options)
{
    private IVoiceFilter? _filter;
    private bool _started;

    public bool CanSendOriginal(AudioSegment segment) =>
        _filter == null || _filter is VoiceFilter filter && filter.CanSendOriginal(segment.Start, segment.End);

    public void Append(ReadOnlySpan<float> samples)
    {
        try
        {
            if (!_started)
            {
                _started = true;
                _filter = options.VoiceFilter?.Invoke();
            }
            _filter?.Append(samples);
        }
        catch (Exception ex) { Disable(ex); }
    }

    public async Task<float[]> SelectAsync(AudioSegment segment, CancellationToken ct, CancellationToken superseded = default)
    {
        ct.ThrowIfCancellationRequested();
        superseded.ThrowIfCancellationRequested();
        if (_filter == null) return segment.Samples;
        try
        {
            var filtered = _filter.Apply(segment);
            if (filtered.Voiceless) return [];
            if (filtered.Suspects.Count == 0) return segment.Samples;
            var done = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            worker.Post(() =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    superseded.ThrowIfCancellationRequested();
                    var engine = worker.RequireEngine();
                    VoiceCheck.Recognize(filtered, segment.Samples,
                        (audio, _) =>
                        {
                            // Interrupting an in-flight decode kills the ASR process. Only a hard stop does that.
                            superseded.ThrowIfCancellationRequested();
                            return engine.DecodeSegment(audio, "", options.Language, ct);
                        },
                        r => r.Decode.Failed || r.Decode.Aborted ? null : r.Text,
                        new SegmentResult(), out var outcome);
                    done.TrySetResult(outcome == VoiceCheck.Outcome.Muted ? filtered.Samples : segment.Samples);
                }
                catch (Exception ex) { done.TrySetException(ex); }
            }, false, ex => done.TrySetException(ex));
            return await done.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !superseded.IsCancellationRequested)
        {
            Disable(ex);
            return segment.Samples;
        }
    }

    private void Disable(Exception ex)
    {
        _filter = null;
        worker.Log?.Invoke($"Voice check unavailable, using original audio: {ex.GetType().Name}");
    }
}
