namespace CapsWriter.Core.Output;

/// <summary>Only the current recording's actual result can be copied; notices have no result-text input.</summary>
public sealed class IndicatorCopyState
{
    private long _recordingId;
    public string Text { get; private set; } = "";
    public long Generation { get; private set; }

    public void BeginRecording(long recordingId)
    {
        _recordingId = recordingId;
        Clear();
    }

    public void Clear()
    {
        Text = "";
        Generation++;
    }

    public bool SetResult(long recordingId, string actualText)
    {
        if (recordingId != _recordingId) return false;
        Text = string.IsNullOrWhiteSpace(actualText) ? "" : actualText;
        Generation++;
        return true;
    }

    public bool IsCurrent(long generation) => generation == Generation;
}
