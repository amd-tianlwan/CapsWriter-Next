using CapsWriter.Core.Output;
using CapsWriter.Platform.Dictation;

namespace CapsWriter.Tests;

public sealed class IndicatorCopyStateTests
{
    private const string Notice = "窗口或输入位置变了，请重新开始";

    [Fact]
    public void ANewRecordingCannotCopyThePreviousResultOrAcceptItsLateUpdate()
    {
        var state = new IndicatorCopyState();
        state.BeginRecording(1);
        Assert.True(state.SetResult(1, "上一次真实识别结果"));
        long oldGeneration = state.Generation;
        state.BeginRecording(2);
        Assert.Equal("", state.Text);
        Assert.False(state.IsCurrent(oldGeneration));
        Assert.False(state.SetResult(1, "迟到的旧结果"));
        Assert.Equal("", state.Text);
        Assert.True(state.SetResult(2, "当前结果"));
        Assert.False(state.SetResult(1, "重复到达的旧结果"));
        Assert.Equal("当前结果", state.Text);
    }

    [Fact]
    public void ClearingForANonResultStateInvalidatesThePendingCopyConfirmation()
    {
        var state = new IndicatorCopyState();
        state.BeginRecording(1);
        state.SetResult(1, "真实识别结果");
        long generation = state.Generation;
        state.Clear();
        Assert.Equal("", state.Text);
        Assert.False(state.IsCurrent(generation));
        Assert.True(state.IsCurrent(state.Generation));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    public void EmptyOrWhitespaceResultsCannotLeaveTheOldResultCopyable(string empty)
    {
        var state = new IndicatorCopyState();
        state.BeginRecording(1);
        state.SetResult(1, "旧结果");
        Assert.True(state.SetResult(1, empty));
        Assert.Equal("", state.Text);
    }

    [Fact]
    public void AResultDetailNeverBecomesTheCopyPayload()
    {
        var state = new IndicatorCopyState();
        state.BeginRecording(7);
        var update = new DictationUpdate(DictationStage.Done, "这是实际识别内容", Notice)
        {
            RecordingId = 7,
            Display = "其他显示说明",
        };
        Assert.True(state.SetResult(update.RecordingId, update.Text));
        Assert.Equal("这是实际识别内容", state.Text);
        Assert.NotEqual(update.Detail, state.Text);
        Assert.NotEqual(update.Display, state.Text);
    }

    [Fact]
    public void EmptyDoneWithARedNoticeLeavesNothingToCopy()
    {
        var state = new IndicatorCopyState();
        state.BeginRecording(1);
        state.SetResult(1, "旧结果");
        var empty = new DictationUpdate(DictationStage.Done, Detail: Notice) { RecordingId = 1, Display = Notice };
        state.SetResult(empty.RecordingId, empty.Text);
        Assert.Equal("", state.Text);
    }
}
