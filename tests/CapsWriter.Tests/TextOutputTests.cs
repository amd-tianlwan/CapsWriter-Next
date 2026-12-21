using CapsWriter.Core.Config;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class TextOutputTests
{
    private const string Original = "原来的剪贴板";

    [Theory]
    [InlineData("Cursor.exe")]
    [InlineData("Code.exe")]
    [InlineData("ms-teams.exe")]
    [InlineData("Wave.exe")]
    [InlineData("WAVE.EXE")]
    [InlineData("WindowsTerminal.exe")]
    [InlineData("Codex.exe")]
    [InlineData("Notepad.exe")]
    [InlineData("WeiXin.exe")]
    [InlineData("unknown.exe")]
    [InlineData("")]
    public void EveryProgramGetsOnePasteByDefault(string app) =>
        Assert.True(TextOutput.ShouldPaste(new OutputSettings(), app));

    [Theory]
    [InlineData("mintty.exe")]
    [InlineData("PUTTY.EXE")]
    [InlineData("wezterm-gui.exe")]
    [InlineData("alacritty.exe")]
    [InlineData("kitty.exe")]
    public void TerminalsWhoseCtrlVIsNotPasteAreStillTypedUnlessTheListSaysOtherwise(string app)
    {
        Assert.False(TextOutput.ShouldPaste(new OutputSettings(), app));
        Assert.True(TextOutput.ShouldPaste(new OutputSettings { TypeApps = [] }, app));
        Assert.False(TextOutput.ShouldPaste(new OutputSettings { TypeApps = ["Cursor.exe"] }, "cursor.exe"));
    }

    [Theory]
    [InlineData("没有换行", "没有换行")]
    [InlineData("第一段\n第二段", "第一段\r\n第二段")]
    [InlineData("第一段\r\n\r\n第二段\n第三段", "第一段\r\n\r\n第二段\r\n第三段")]
    [InlineData("一行\r另一行\n", "一行\r\n另一行\r\n")]
    public async Task PastedLineBreaksAreTheOnesTheClipboardUses(string text, string expected)
    {
        var clipboard = new FakeClipboard();
        var pasted = new List<string>();
        var output = new TextOutput(clipboard, () => pasted.Add(clipboard.Text), _ => Task.CompletedTask,
            _ => throw new Exception("must not type"));

        await output.OutputAsync(text, new OutputSettings(), "Cursor.exe");
        await output.PasteAsync(text, true);

        Assert.Equal([expected, expected], pasted);
        Assert.Equal(Original, clipboard.Text);
    }

    [Theory]
    [InlineData("Wave.exe", "ctrl+shift+v")]
    [InlineData("WAVE.EXE", "ctrl+shift+v")]
    [InlineData("Cursor.exe", "ctrl+v")]
    [InlineData("WindowsTerminal.exe", "ctrl+v")]
    [InlineData("", "ctrl+v")]
    public async Task WaveGetsCtrlShiftVForEveryKindOfPaste(string foreground, string keys)
    {
        var clipboard = new FakeClipboard();
        var events = new List<string>();
        var output = new TextOutput(clipboard, () => events.Add("ctrl+v:" + clipboard.Text), _ => Task.CompletedTask,
            _ => throw new Exception("must not type"), shiftPaste: () => events.Add("ctrl+shift+v:" + clipboard.Text),
            foregroundApp: () => foreground);

        await output.OutputAsync("单行结果", new OutputSettings(), foreground);
        await output.PasteAsync("第一行\n第二行", true);

        Assert.Equal([$"{keys}:单行结果", $"{keys}:第一行\r\n第二行"], events);
        Assert.Equal(Original, clipboard.Text);
        Assert.Equal(2, clipboard.Restores);
    }

    [Fact]
    public void PastedTextAndTheRestoredClipboardStayOutOfTheClipboardHistory()
    {
        var staged = ClipboardService.StagedText("这次的识别结果");
        Assert.Equal("这次的识别结果", staged.GetData(System.Windows.Forms.DataFormats.UnicodeText, false));

        var restored = ClipboardService.Transient(new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.UnicodeText, Original));
        Assert.Equal(Original, restored.GetData(System.Windows.Forms.DataFormats.UnicodeText, false));

        Assert.Equal(["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"],
            ClipboardService.TransientFormats);
        foreach (var data in new[] { staged, restored })
        {
            foreach (var format in ClipboardService.TransientFormats)
                Assert.Equal(new byte[4], Assert.IsType<MemoryStream>(data.GetData(format, false)).ToArray());
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task CodexPastesEveryParagraphBeforeRestoringTheClipboardAndAutomaticEnter(string newline)
    {
        var clipboard = new FakeClipboard();
        var events = new List<string>();
        var output = new TextOutput(clipboard, () => events.Add("paste:" + clipboard.Text), _ => Task.CompletedTask,
            _ => throw new Exception("must not type paragraphs"), () => events.Add("enter"));
        var settings = new OutputSettings
        {
            RestoreClipboard = true,
            EnterApps = [new() { App = "Codex.exe", DelaySeconds = 0 }],
        };
        string text = $"第一段{newline}{newline}第二段{newline}第三段";

        await output.OutputAsync(text, settings, "Codex.exe");

        Assert.Equal(["paste:第一段\r\n\r\n第二段\r\n第三段", "enter"], events);
        Assert.Equal(Original, clipboard.Text);
        Assert.Equal(1, clipboard.Restores);
    }

    private sealed class FakeClipboard : IClipboardAccess
    {
        public string Text { get; private set; } = Original;
        public uint SequenceNumber { get; private set; } = 1;
        public int Restores { get; private set; }
        public Action? AfterSnapshot, AfterSet;

        public Task<object?> SnapshotAsync()
        {
            object saved = Text;
            AfterSnapshot?.Invoke();
            return Task.FromResult<object?>(saved);
        }

        public Task RestoreAsync(object? snapshot)
        {
            Restores++;
            UserCopy((string)snapshot!);
            return Task.CompletedTask;
        }

        public Task SetTextAsync(string text)
        {
            UserCopy(text);
            return Task.CompletedTask;
        }

        public Task<uint> SetTextTrackedAsync(string text)
        {
            UserCopy(text);
            var owned = SequenceNumber;
            AfterSet?.Invoke();
            return Task.FromResult(owned);
        }

        public Task<CopiedText> ReadCopiedAsync() => Task.FromResult(new CopiedText(Text, false));

        public void UserCopy(string text)
        {
            Text = text;
            SequenceNumber++;
        }
    }

    private static Task PasteAsync(TextOutput output, string text, bool restore, bool configuredOutput) =>
        configuredOutput
            ? output.OutputAsync(text, new OutputSettings { RestoreClipboard = restore, EnterApps = [] }, "Code.exe")
            : output.PasteAsync(text, restore);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PastingRestoresThePreviousClipboardAfterSendingTheCurrentText(bool configuredOutput)
    {
        var clipboard = new FakeClipboard();
        var pasted = new List<string>();
        var output = new TextOutput(clipboard, () => pasted.Add(clipboard.Text), _ => Task.CompletedTask);

        await PasteAsync(output, "这次的识别结果", restore: true, configuredOutput);

        Assert.Equal(["这次的识别结果"], pasted);
        Assert.Equal(Original, clipboard.Text);
        Assert.Equal(1, clipboard.Restores);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUserCopyWhileThePasteIsFinishingIsNeverOverwrittenByTheOldClipboard(bool configuredOutput)
    {
        var clipboard = new FakeClipboard();
        var pasted = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new TextOutput(clipboard, () => pasted.Add(clipboard.Text), _ =>
        {
            waiting.SetResult();
            return finish.Task;
        });

        var paste = PasteAsync(output, "这次的识别结果", restore: true, configuredOutput);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clipboard.UserCopy("用户刚复制的新内容");
        finish.SetResult();
        await paste.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["这次的识别结果"], pasted);
        Assert.Equal("用户刚复制的新内容", clipboard.Text);
        Assert.Equal(0, clipboard.Restores);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisablingRestoreLeavesTheCurrentResultOnTheClipboard(bool configuredOutput)
    {
        var clipboard = new FakeClipboard();
        var pasted = new List<string>();
        var output = new TextOutput(clipboard, () => pasted.Add(clipboard.Text), _ =>
            throw new InvalidOperationException("A paste without restoration must not wait to restore"));

        await PasteAsync(output, "这次的识别结果", restore: false, configuredOutput);

        Assert.Equal(["这次的识别结果"], pasted);
        Assert.Equal("这次的识别结果", clipboard.Text);
        Assert.Equal(0, clipboard.Restores);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsecutivePastesWaitForThePreviousClipboardRestoration(bool configuredOutput)
    {
        var clipboard = new FakeClipboard();
        var pasted = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new TextOutput(clipboard, () => pasted.Add(clipboard.Text), _ =>
        {
            waiting.SetResult();
            return finish.Task;
        });

        var first = PasteAsync(output, "第一次结果", restore: true, configuredOutput);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = PasteAsync(output, "第二次结果", restore: false, !configuredOutput);
        Assert.False(second.IsCompleted);
        Assert.Equal(["第一次结果"], pasted);
        Assert.Equal("第一次结果", clipboard.Text);

        finish.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["第一次结果", "第二次结果"], pasted);
        Assert.Equal("第二次结果", clipboard.Text);
        Assert.Equal(1, clipboard.Restores);
    }

    [Fact]
    public async Task TheFocusGuardRunsAfterWaitingForTheOutputQueue()
    {
        var clipboard = new FakeClipboard();
        var events = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new TextOutput(clipboard, () => events.Add("paste"), _ =>
        { waiting.TrySetResult(); return release.Task; }, text => events.Add(text));
        var first = output.PasteAsync("first", true);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int checks = 0;
        var second = output.TypeIfAsync(() => { checks++; return Task.FromResult(false); }, "second");
        Assert.Equal(0, checks);
        release.SetResult();
        await first;
        Assert.Equal(OutputDeliveryOutcome.FocusChanged, await second);
        Assert.Equal(1, checks);
        Assert.Equal(["paste"], events);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task LosingFocusAtEveryPasteBoundaryNeverSendsPaste(int rejectAt)
    {
        var clipboard = new FakeClipboard();
        int pasted = 0, checks = 0;
        var output = new TextOutput(clipboard, () => pasted++, _ => Task.CompletedTask);
        Assert.NotEqual(OutputDeliveryOutcome.Delivered, await output.PasteIfAsync(() => Task.FromResult(++checks != rejectAt), "result", true));
        Assert.Equal(0, pasted);
        Assert.Equal(Original, clipboard.Text);
    }

    [Fact]
    public async Task ANewUserCopyBeforePasteIsNeitherPastedNorRestoredOver()
    {
        var clipboard = new FakeClipboard();
        int pasted = 0;
        clipboard.AfterSet = () => clipboard.UserCopy("user copy");
        var output = new TextOutput(clipboard, () => pasted++, _ => Task.CompletedTask);
        Assert.NotEqual(OutputDeliveryOutcome.Delivered, await output.PasteIfAsync(() => Task.FromResult(true), "result", true));
        Assert.Equal(0, pasted);
        Assert.Equal("user copy", clipboard.Text);
        Assert.Equal(0, clipboard.Restores);
    }

    [Fact]
    public async Task LosingFocusWhileSnapshottingTheClipboardDoesNotOverwriteIt()
    {
        var clipboard = new FakeClipboard();
        bool focused = true;
        int pasted = 0;
        clipboard.AfterSnapshot = () => focused = false;
        var output = new TextOutput(clipboard, () => pasted++);
        Assert.NotEqual(OutputDeliveryOutcome.Delivered, await output.PasteIfAsync(() => Task.FromResult(focused), "result", false));
        Assert.Equal(0, pasted);
        Assert.Equal(Original, clipboard.Text);
    }

    [Fact]
    public async Task AUserCopyDuringSnapshotIsNotOverwrittenByThePendingPaste()
    {
        var clipboard = new FakeClipboard();
        clipboard.AfterSnapshot = () => clipboard.UserCopy("new user copy");
        int pasted = 0;
        var output = new TextOutput(clipboard, () => pasted++);
        Assert.NotEqual(OutputDeliveryOutcome.Delivered, await output.PasteIfAsync(() => Task.FromResult(true), "result", true));
        Assert.Equal("new user copy", clipboard.Text);
        Assert.Equal(0, pasted);
    }

    [Fact]
    public async Task AUserCopyDuringTheFinalFocusCheckIsNotOverwritten()
    {
        var clipboard = new FakeClipboard();
        int checks = 0, pasted = 0;
        Task<bool> Check()
        {
            if (++checks == 2) clipboard.UserCopy("new user copy");
            return Task.FromResult(true);
        }
        var output = new TextOutput(clipboard, () => pasted++);
        Assert.NotEqual(OutputDeliveryOutcome.Delivered, await output.PasteIfAsync(Check, "result", true));
        Assert.Equal("new user copy", clipboard.Text);
        Assert.Equal(0, pasted);
    }

    [Fact]
    public async Task TypingAndAutomaticEnterBothCheckTheDestinationInsideTheQueue()
    {
        var events = new List<string>();
        bool allowed = true;
        var output = new TextOutput(new FakeClipboard(), () => throw new Exception("must not paste"),
            _ => { allowed = false; return Task.CompletedTask; }, events.Add, () => events.Add("enter"));
        var config = new OutputSettings { TypeApps = ["Code.exe"], EnterApps = [new() { App = "Code.exe", DelaySeconds = 0 }] };
        await output.OutputIfAsync(() => Task.FromResult(allowed), "result", config, "Code.exe");
        Assert.Equal(["result"], events);
        await output.EnterIfAsync(() => Task.FromResult(false), TimeSpan.Zero);
        Assert.Equal(["result"], events);
        await output.EnterIfAsync(() => Task.FromResult(true), TimeSpan.Zero);
        Assert.Equal(["result", "enter"], events);
        Assert.NotEqual(OutputDeliveryOutcome.Delivered, await output.OutputIfAsync(() => Task.FromResult(false), "blocked", config, "Code.exe"));
        Assert.NotEqual(OutputDeliveryOutcome.Delivered, await output.TypeIfAsync(() => Task.FromResult(false), "blocked"));
    }

    [Fact]
    public async Task GuardedTypingAndConfiguredAutomaticEnterDeliverWhenTheTargetIsStillValid()
    {
        var events = new List<string>();
        var output = new TextOutput(new FakeClipboard(), () => events.Add("paste"), _ => Task.CompletedTask,
            events.Add, () => events.Add("enter"));
        Assert.Equal(OutputDeliveryOutcome.Delivered, await output.TypeIfAsync(() => Task.FromResult(true), "typed"));
        Assert.Equal(OutputDeliveryOutcome.Delivered, await output.OutputIfAsync(() => Task.FromResult(true), "pasted",
            new OutputSettings { EnterApps = [new() { App = "Code.exe", DelaySeconds = 0 }] }, "Code.exe"));
        Assert.Equal(["typed", "paste", "enter"], events);
        Assert.NotEqual(OutputDeliveryOutcome.Delivered, await output.OutputIfAsync(() => Task.FromResult(false), "blocked",
            new OutputSettings(), "Code.exe"));
    }

    [Fact]
    public async Task EmptyDeliveryDoesNotInspectOrSendAnything()
    {
        var output = new TextOutput(new FakeClipboard(), () => throw new Exception("paste"),
            type: _ => throw new Exception("type"));
        Task<bool> Fail() => throw new Exception("guard");
        Assert.Equal(OutputDeliveryOutcome.Delivered, await output.TypeIfAsync(Fail, ""));
        Assert.Equal(OutputDeliveryOutcome.Delivered, await output.PasteIfAsync(Fail, "", true));
        Assert.Equal(OutputDeliveryOutcome.Delivered, await output.OutputIfAsync(Fail, "", new OutputSettings(), "Code.exe"));
    }
}
