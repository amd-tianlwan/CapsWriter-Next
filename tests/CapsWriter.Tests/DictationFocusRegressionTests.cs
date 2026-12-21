using CapsWriter.Core.Config;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed partial class DictationPipelineTests
{
    /// <param name="userCopies">The user copies something right after the result was put on the clipboard.</param>
    private sealed class RacingClipboard(Action afterWrite, bool userCopies = true) : IClipboardAccess
    {
        public string Text { get; private set; } = "original clipboard";
        public uint SequenceNumber { get; private set; } = 1;
        public Task<object?> SnapshotAsync() => Task.FromResult<object?>(Text);
        public Task RestoreAsync(object? saved) => SetTextAsync((string)saved!);
        public Task SetTextAsync(string text)
        {
            Text = text;
            SequenceNumber++;
            return Task.CompletedTask;
        }
        public Task<uint> SetTextTrackedAsync(string text)
        {
            Text = text;
            uint owned = ++SequenceNumber;
            afterWrite();
            if (userCopies)
            {
                Text = "user's new copy";
                SequenceNumber++;
            }
            return Task.FromResult(owned);
        }
        public Task<CopiedText> ReadCopiedAsync() => Task.FromResult(new CopiedText(Text, false));
    }

    [Fact]
    public async Task ATransientNegativeFocusIsRetriedAndDoesNotUnnecessarilyCopy()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")));
        int calls = 0;
        pipeline.ProbeFocus = () => new(++calls == 1 ? FocusKind.NoTextField : FocusKind.TextField, "测试", new FocusFacts());
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        Assert.Equal(["paste:明天下午三点开会"], _output.Events);
        Assert.False(_updates[^1].Copied);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FocusIsSampledWhenTheFinishedPolishCanActuallyBeDelivered()
    {
        int calls = 0;
        var server = new FakeServer(_ =>
        {
            Assert.Equal(0, calls);
            return FakeServer.Sse("明天下午三点开会。");
        });
        var pipeline = Create(server);
        pipeline.ProbeFocus = () => { calls++; return new(FocusKind.TextField, "文本框", new FocusFacts()); };
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        Assert.Equal(["paste:明天下午三点开会"], _output.Events);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("different-editor")]
    [InlineData("")]
    public async Task AFocusChangeDuringStreamingStopsTypingAndCopiesTheCompleteResult(string nextId)
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("Can you send me ", "the slides from ", "yesterday's meeting?")), StreamTyped);
        string id = "original-editor";
        pipeline.ProbeFocus = () => new(id.Length > 0 ? FocusKind.TextField : FocusKind.Unknown, "文本框",
            new FocusFacts { ElementId = id, UiaProblem = id.Length > 0 ? null : "查询超时" });
        _output.AfterType = () => id = nextId;
        await pipeline.ProcessAsync(Recognized("can you send me the slides from yesterday's meeting"));
        Assert.Single(_output.Events, e => e.StartsWith("type:"));
        Assert.Equal("copy:Can you send me the slides from yesterday's meeting?", _output.Events[^1]);
        Assert.True(_updates[^1].Copied);
        Assert.Equal("输入位置变了", _updates[^1].Detail);
        Assert.Equal("Can you send me the slides from yesterday's meeting?", pipeline.LastOutput);
    }

    [Fact]
    public async Task AFocusChangeBetweenTheStreamedFirstLineAndPastedLinesCopiesTheWholeResult()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("今天要做三件事：\n1. 写周报\n2. 开组会\n3. 回邮件")), StreamTyped);
        string id = "original-editor";
        pipeline.ProbeFocus = () => new(FocusKind.TextField, "文本框", new FocusFacts { ElementId = id });
        _output.AfterType = () => id = "different-editor";
        await pipeline.ProcessAsync(Recognized("今天呢要做三件事先写周报然后开组会最后回一下邮件"));
        Assert.Equal("type:今天要做三件事：", _output.Events[0]);
        Assert.DoesNotContain(_output.Events, e => e.StartsWith("paste:"));
        Assert.Equal("copy:今天要做三件事：\n1. 写周报\n2. 开组会\n3. 回邮件", _output.Events[^1]);
        Assert.True(_updates[^1].Copied);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
    }

    [Fact]
    public async Task AClipboardRaceKeepsTheResultAccessibleWithoutOverwritingTheUsersNewCopy()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("今天要做三件事：\n1. 写周报\n2. 开组会\n3. 回邮件")), StreamTyped);
        pipeline.ProbeFocus = Focus(FocusKind.TextField);
        _output.RejectPaste = true;
        await pipeline.ProcessAsync(Recognized("今天呢要做三件事先写周报然后开组会最后回一下邮件"));
        Assert.Equal(["type:今天要做三件事："], _output.Events);
        Assert.False(_updates[^1].Copied);
        Assert.Contains("复制按钮", _updates[^1].Detail);
        Assert.Equal("今天要做三件事：\n1. 写周报\n2. 开组会\n3. 回邮件", pipeline.LastOutput);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClipboardRaceWithOrWithoutAFocusChangeNeverTriggersAFinalCopyOverTheUsersCopy(bool changeFocus)
    {
        string elementId = "editor-A";
        var clipboard = new RacingClipboard(() => { if (changeFocus) elementId = "editor-B"; });
        int pasted = 0;
        var output = new TextOutput(clipboard, () => pasted++, _ => Task.CompletedTask,
            _ => throw new Exception("must not type"), () => throw new Exception("must not enter"));
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")), textOutput: output);
        pipeline.ProbeFocus = () => new(FocusKind.TextField, "文本框", new FocusFacts { ElementId = elementId });
        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));
        Assert.Equal(0, pasted);
        Assert.Equal("user's new copy", clipboard.Text);
        Assert.False(_updates[^1].Copied);
        Assert.Contains("复制按钮", _updates[^1].Detail);
        Assert.Equal("明天下午三点开会", pipeline.LastOutput);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AFocusQueryThatTimesOutInTheMiddleOfThePasteDoesNotTurnTheResultIntoACopy(int unansweredQuery)
    {
        // 1.7.0 in Cursor: the query after the result was on the clipboard timed out, the paste was withdrawn as
        // "输入位置变了" and the user had to paste the copied result by hand.
        var clipboard = new RacingClipboard(() => { }, userCopies: false);
        var pasted = new List<string>();
        var output = new TextOutput(clipboard, () => pasted.Add(clipboard.Text), _ => Task.CompletedTask,
            _ => throw new Exception("must not type"), () => throw new Exception("must not enter"));
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("明天下午三点开会。")), textOutput: output);
        int queries = 0;
        pipeline.ProbeFocus = () => ++queries == unansweredQuery
            ? new(FocusKind.Unknown, "查询超时", new FocusFacts { UiaProblem = "查询超时" })
            : new(FocusKind.TextField, "文本框", new FocusFacts { ElementId = "editor-A" });

        await pipeline.ProcessAsync(Recognized("明天下午三点开个会"));

        Assert.Equal(["明天下午三点开会"], pasted);
        Assert.Equal(3, queries);
        Assert.Equal("original clipboard", clipboard.Text);
        Assert.False(_updates[^1].Copied);
        Assert.NotEqual("输入位置变了", _updates[^1].Detail);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
    }

    [Theory]
    [InlineData(FocusKind.TextField, "paste:你好，这是一个测试", "")]
    [InlineData(FocusKind.NoTextField, "paste:你好，这是一个测试", DictationPipeline.UnconfirmedNoteClipboardKept)]
    public async Task ASelectionReadThatSawAUserCopyIsDictatedWithoutLeavingTheResultOverIt(FocusKind kind, string delivery, string detail)
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse("你好，这是一个测试。")));
        pipeline.ProbeFocus = Focus(kind);
        var selection = SelectedText.Unknown("剪贴板内容变了", preserveClipboard: true);
        await pipeline.ProcessAsync(Instruction("你好这是一个测试", selection));
        Assert.Equal([delivery], _output.Events);
        Assert.Equal("你好，这是一个测试", pipeline.LastOutput);
        Assert.False(_updates[^1].Copied);
        Assert.Equal(detail, _updates[^1].Detail);
    }

    [Fact]
    public async Task AnEditThatLostClipboardOwnershipDoesNotCopyTheEditOverTheUsersCopy()
    {
        var pipeline = Create(new FakeServer(_ => FakeServer.Sse(FixVlm)));
        _output.Replace = ReplaceOutcome.ClipboardChanged;
        await pipeline.ProcessAsync(Instruction("把 VLM 改成 vLLM。", Selected("用 VLM 跑一下")));
        Assert.Empty(_output.Events);
        Assert.Equal("用 vLLM 跑一下", pipeline.LastOutput);
        Assert.False(_updates[^1].Copied);
        Assert.Contains("复制按钮", _updates[^1].Detail);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
    }
}
