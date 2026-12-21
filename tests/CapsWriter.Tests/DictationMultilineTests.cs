using CapsWriter.Core.Config;
using CapsWriter.Platform.Dictation;

namespace CapsWriter.Tests;

public sealed partial class DictationPipelineTests
{
    [Theory]
    [InlineData(LlmOutputMode.WhenComplete, "\n")]
    [InlineData(LlmOutputMode.WhenComplete, "\r\n")]
    [InlineData(LlmOutputMode.Streaming, "\n")]
    [InlineData(LlmOutputMode.Streaming, "\r\n")]
    public async Task CodexReceivesAllParagraphsInOnePaste(LlmOutputMode mode, string newline)
    {
        string input = $"今天要做三件事：{newline}{newline}1. 写周报{newline}2. 开组会{newline}3. 用 VLM 测，先别合并";
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("""{"edits":[{"find":"VLM","replace":"vLLM"}]}""")), c => c.Llm.OutputMode = mode, app: "Codex.exe");

        await pipeline.ProcessAsync(Recognized(input));

        string expected = input.Replace("VLM", "vLLM");
        Assert.Equal([$"paste:{expected}"], _output.Events);
        Assert.Equal(expected, pipeline.LastOutput);
        Assert.Equal(expected, Assert.Single(History).Output);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
        Assert.False(_updates[^1].Copied);
    }

    [Fact]
    public async Task AStreamingRetryDeliversEveryParagraphWhenNothingWasStreamed()
    {
        const string polished = "今天要做三件事：\n1. 写周报\n2. 开组会\n3. 回邮件";
        var server = new FakeServer(
            _ => FakeServer.Sse("Today we need to write the report, attend the group meeting and reply to emails."),
            _ => FakeServer.Sse(polished));
        var pipeline = Create(server, StreamTyped);

        await pipeline.ProcessAsync(Recognized("今天呢要做三件事先写周报然后开组会最后回一下邮件"));

        Assert.Equal(2, server.Calls);
        Assert.Equal([$"paste:{polished}"], _output.Events);
        Assert.True(Assert.Single(History).Polished);
        Assert.Equal("重试后通过检查", _updates[^1].Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexPastesSingleLineResultsWithOrWithoutPolishing(bool polish)
    {
        const string text = "明天下午三点开会";
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("""{"edits":[]}""")), c => c.Llm.Enabled = polish, app: "Codex.exe");

        await pipeline.ProcessAsync(Recognized(text));

        Assert.Equal([$"paste:{text}"], _output.Events);
    }
}
