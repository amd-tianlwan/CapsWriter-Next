namespace CapsWriter.Core.Output;

/// <summary>Keeps indicator updates associated with the recording the user most recently started.</summary>
public sealed class RecordingDisplayState
{
    private long? _latestRecording;
    private readonly HashSet<long> _pending = [];
    private readonly HashSet<long> _awaitingFinish = [];
    private readonly HashSet<long> _completedBeforeFinish = [];

    public bool IsRecording { get; private set; }
    public int Pending => _pending.Count;

    public void Begin(long recordingId)
    {
        _latestRecording = recordingId;
        _awaitingFinish.Add(recordingId);
        IsRecording = true;
    }

    public bool Finish(long recordingId)
    {
        if (!_awaitingFinish.Remove(recordingId))
            return false;
        if (!_completedBeforeFinish.Remove(recordingId))
            _pending.Add(recordingId);
        if (_latestRecording != recordingId)
            return false;
        IsRecording = false;
        return true;
    }

    public void Cancel()
    {
        IsRecording = false;
        if (_latestRecording is { } recordingId)
        {
            _awaitingFinish.Remove(recordingId);
            _completedBeforeFinish.Remove(recordingId);
        }
    }

    public void Complete(long recordingId)
    {
        // A synchronous pipeline result can reach the dispatcher before the recorder's Finished notification.
        if (!_pending.Remove(recordingId) && _awaitingFinish.Contains(recordingId))
            _completedBeforeFinish.Add(recordingId);
    }

    public bool IsCurrent(long recordingId) => _latestRecording == recordingId;

    public bool CanDisplay(long recordingId) => !IsRecording && (_latestRecording is null || IsCurrent(recordingId));
}
