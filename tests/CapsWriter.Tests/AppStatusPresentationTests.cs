using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class AppStatusPresentationTests
{
    [Theory]
    [InlineData(SpeechPresentationState.Loading, false, "模型加载中…")]
    [InlineData(SpeechPresentationState.Ready, false, "模型就绪")]
    [InlineData(SpeechPresentationState.Ready, true, "模型就绪（CPU）")]
    [InlineData(SpeechPresentationState.Recovering, false, "正在恢复 GPU…")]
    [InlineData(SpeechPresentationState.Failed, false, "语音识别不可用")]
    public void EveryAvailabilityStateExplainsWhatTheUserCanExpect(SpeechPresentationState state, bool cpu, string expected)
        => Assert.Equal(expected, AppStatusPresentation.Describe(state, cpu));

    [Theory]
    [InlineData(-1, 0)] [InlineData(50, 50)] [InlineData(101, 100)]
    public void DownloadProgressTakesPrecedenceAndStaysInRange(int supplied, int expected)
        => Assert.Equal($"模型下载中 {expected}%…", AppStatusPresentation.Describe(SpeechPresentationState.Loading, false, supplied));

    [Theory]
    [InlineData("", "没有麦克风")]
    [InlineData("Headset", "Headset")]
    public void TooltipExplainsMicrophoneAvailability(string microphone, string expected)
        => Assert.EndsWith(expected, AppStatusPresentation.Tooltip("模型就绪", microphone));

    [Fact]
    public void LongTooltipFitsTheNotificationAreaLimitWithoutSplittingASurrogate()
    {
        const string state = "模型就绪";
        var prefix = AppStatusPresentation.Tooltip(state, "x");
        int padding = 62 - (prefix.Length - 1);
        var text = AppStatusPresentation.Tooltip(state, new string('a', padding) + "🎤" + new string('z', 20));
        Assert.Equal(62, text.Length);
        Assert.False(char.IsSurrogate(text[^1]));
        Assert.Equal(63, AppStatusPresentation.Tooltip(state, new string('a', 100)).Length);
    }
}
