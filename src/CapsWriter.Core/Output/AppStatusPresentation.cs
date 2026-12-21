namespace CapsWriter.Core.Output;

public enum SpeechPresentationState { Loading, Ready, Recovering, Failed }

/// <summary>Shared status text, independent of windows, native engines and notification-area handles.</summary>
public static class AppStatusPresentation
{
    public static string Describe(SpeechPresentationState state, bool cpu, int? downloadPercent = null) =>
        downloadPercent is { } percent ? $"模型下载中 {Math.Clamp(percent, 0, 100)}%…" : state switch
        {
            SpeechPresentationState.Ready => cpu ? "模型就绪（CPU）" : "模型就绪",
            SpeechPresentationState.Recovering => "正在恢复 GPU…",
            SpeechPresentationState.Failed => "语音识别不可用",
            _ => "模型加载中…",
        };

    public static string Tooltip(string status, string microphone)
    {
        var text = $"CapsWriter-Next：{status}\n{(microphone.Length == 0 ? "没有麦克风" : microphone)}";
        if (text.Length <= 63)
            return text;
        int count = char.IsHighSurrogate(text[62]) ? 62 : 63;
        return text[..count];
    }
}
