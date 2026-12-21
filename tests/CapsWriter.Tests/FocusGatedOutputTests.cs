using CapsWriter.Core.Config;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class FocusGatedOutputTests
{
    private sealed class Output : ITextOutput
    {
        public List<string> Events { get; } = [];
        public bool Reject;
        public bool ClipboardBusy;
        public Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default)
        { Events.Add("output:" + text); return Task.CompletedTask; }
        public Task TypeAsync(string text, CancellationToken ct = default)
        { Events.Add("type:" + text); return Task.CompletedTask; }
        public Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default)
        {
            if (ClipboardBusy) throw new System.Runtime.InteropServices.ExternalException("busy");
            Events.Add((restoreClipboard ? "paste:" : "paste+keep:") + text);
            return Task.CompletedTask;
        }
        public Task CopyAsync(string text, CancellationToken ct = default)
        { Events.Add("copy:" + text); return Task.CompletedTask; }
        public Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default)
        { Events.Add("replace:" + text); return Task.FromResult(ReplaceOutcome.Replaced); }
        public async Task<OutputDeliveryOutcome> PasteIfAsync(Func<Task<bool>> allowed, string text, bool restoreClipboard, CancellationToken ct = default)
        {
            if (!await allowed()) return OutputDeliveryOutcome.FocusChanged;
            if (Reject) return OutputDeliveryOutcome.ClipboardChanged;
            await PasteAsync(text, restoreClipboard, ct);
            return OutputDeliveryOutcome.Delivered;
        }
        public async Task EnterIfAsync(Func<Task<bool>> allowed, TimeSpan delay, CancellationToken ct = default)
        { if (await allowed()) Events.Add("enter"); }
    }

    private static FocusResult Focus(FocusKind kind = FocusKind.TextField, nint window = 0, nint control = 0,
        string id = "", bool changed = false) => new(kind, "测试", new FocusFacts
        { Target = new SelectionTarget(window, control), ElementId = id, TargetChanged = changed });

    [Fact]
    public async Task AnInitialNegativeIsRetriedBeforeBlocking()
    {
        var inner = new Output();
        int calls = 0;
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(Focus(++calls == 1 ? FocusKind.NoTextField : FocusKind.TextField)),
            delay: _ => Task.CompletedTask);
        Assert.False(gate.KnownBlocked);
        await gate.TypeAsync("正常输入");
        Assert.Equal(2, calls);
        Assert.Equal(["type:正常输入"], inner.Events);
        Assert.False(await gate.BlockedAsync());
    }

    [Fact]
    public async Task AnUnconfirmedFocusGetsTheWholeResultPastedOnceAndLeftOnTheClipboard()
    {
        var inner = new Output();
        var gate = new FocusGatedOutput(inner, Task.FromResult(Focus(FocusKind.NoTextField)));
        await gate.OutputAsync("a", new OutputSettings(), "Code.exe");
        await gate.TypeAsync("b");
        await gate.PasteAsync("c", true);
        await gate.EnterAsync(TimeSpan.Zero);
        await gate.CopyAsync("full");
        Assert.Equal(["paste+keep:a", "copy:full"], inner.Events);
        Assert.True(gate.Unconfirmed);
        Assert.True(gate.ResultOnClipboard);
        Assert.False(gate.KnownBlocked);
        Assert.True(await gate.BlockedAsync());
        Assert.Equal(FocusKind.NoTextField, (await gate.Focus).Kind);
    }

    [Fact]
    public async Task StreamedPiecesAreHeldBackFromAnUnconfirmedFocusUntilTheWholeResultIsPasted()
    {
        var inner = new Output();
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(Focus(FocusKind.NoTextField)), delay: _ => Task.CompletedTask);
        await gate.TypeAsync("Can you send me ");
        await gate.TypeAsync("the slides?");
        Assert.Empty(inner.Events);
        Assert.True(gate.AwaitingUnconfirmedPaste);
        Assert.False(await gate.PasteUnconfirmedAsync(""));
        Assert.True(await gate.PasteUnconfirmedAsync("Can you send me the slides?"));
        Assert.False(await gate.PasteUnconfirmedAsync("a second time"));
        Assert.Equal(["paste+keep:Can you send me the slides?"], inner.Events);
        Assert.False(gate.AwaitingUnconfirmedPaste);
    }

    [Fact]
    public async Task AUserCopyMadeWhileSpeakingIsPutBackAfterAnUnconfirmedPaste()
    {
        var inner = new Output();
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(Focus(FocusKind.NoTextField)), keepClipboard: true);
        await gate.OutputAsync("result", new OutputSettings(), "Code.exe");
        Assert.Equal(["paste:result"], inner.Events);
        Assert.True(gate.Unconfirmed);
        Assert.False(gate.ResultOnClipboard);
        Assert.True(gate.PreserveClipboard);
    }

    [Fact]
    public async Task AnUnconfirmedPastePutsThePreviousClipboardBackWhenPastesDo()
    {
        var inner = new Output();
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(Focus(FocusKind.NoTextField)), delay: _ => Task.CompletedTask,
            restoreClipboard: true);
        await gate.TypeAsync("streamed piece");
        await gate.OutputAsync("result", new OutputSettings(), "Code.exe");
        await gate.EnterAsync(TimeSpan.Zero);
        Assert.Equal(["paste:result"], inner.Events);
        Assert.True(gate.Unconfirmed);
        Assert.False(gate.ResultOnClipboard);
        // Unlike a copy made while speaking, nothing forbids copying a result that cannot go out at all.
        Assert.False(gate.PreserveClipboard);
    }

    [Fact]
    public async Task EachDeliveryIsLoggedWithHowItWentInItsSizeAndItsOutcome()
    {
        var logged = new List<string>();
        var field = new FocusGatedOutput(new Output(), () => Task.FromResult(Focus())) { Log = logged.Add };
        await field.OutputAsync("第一行\r\n第二行\n第三行", new OutputSettings(), "Code.exe");
        await field.OutputAsync("abc", new OutputSettings { TypeApps = ["code.exe"] }, "Code.exe");
        await field.OutputAsync("abc", new OutputSettings { TypeApps = ["code.exe"] }, "Code.exe", paste: true);
        await field.OutputAsync("", new OutputSettings(), "Code.exe");

        var unconfirmed = new FocusGatedOutput(new Output(), () => Task.FromResult(Focus(FocusKind.NoTextField)), delay: _ => Task.CompletedTask,
            expectedApp: "Wave.exe") { Log = logged.Add };
        await unconfirmed.OutputAsync("result", new OutputSettings(), "Wave.exe");

        Assert.Equal(
        [
            "Output: paste, app=Code.exe, chars=12, lines=3, outcome=Delivered",
            "Output: typed, app=Code.exe, chars=3, lines=1, outcome=Delivered",
            "Output: paste, app=Code.exe, chars=3, lines=1, outcome=Delivered",
            "Output: paste, app=Wave.exe, chars=6, lines=1, outcome=FocusChanged",
            "Output: unconfirmed paste, app=Wave.exe, chars=6, lines=1, outcome=Delivered",
        ], logged);
    }

    [Fact]
    public async Task ACopyOnlyGateNeverDeliversWhateverTheFocusSays()
    {
        var inner = new Output();
        var late = new FocusResult(FocusKind.NoTextField, "识别完成时已经过了很久", new FocusFacts());
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(late), copyOnly: true);
        await gate.OutputAsync("result", new OutputSettings(), "Code.exe");
        Assert.False(await gate.PasteUnconfirmedAsync("result"));
        Assert.Empty(inner.Events);
        Assert.True(gate.KnownBlocked);
        Assert.False(gate.ResultOnClipboard);
        Assert.Equal("识别完成时已经过了很久", (await gate.Focus).Reason);

        var field = new FocusGatedOutput(inner, () => Task.FromResult(Focus()), copyOnly: true);
        await field.TypeAsync("result");
        Assert.Empty(inner.Events);
        Assert.Equal((FocusKind.NoTextField, "测试"), ((await field.Focus).Kind, (await field.Focus).Reason));
    }

    [Fact]
    public async Task ABusyClipboardDuringTheUnconfirmedPasteBlocksWithoutFailing()
    {
        var inner = new Output { ClipboardBusy = true };
        var gate = new FocusGatedOutput(inner, Task.FromResult(Focus(FocusKind.NoTextField)));
        await gate.OutputAsync("result", new OutputSettings(), "Code.exe");
        Assert.Empty(inner.Events);
        Assert.True(gate.KnownBlocked);
        Assert.False(gate.Unconfirmed);
        Assert.Equal("剪贴板被占用", (await gate.Focus).Reason);
    }

    [Fact]
    public async Task AFocusLostAfterTypingBeganStopsInsteadOfPastingTheRest()
    {
        var inner = new Output();
        var kind = FocusKind.TextField;
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(Focus(kind)), delay: _ => Task.CompletedTask);
        await gate.TypeAsync("first");
        kind = FocusKind.NoTextField;
        await gate.TypeAsync("second");
        Assert.False(await gate.PasteUnconfirmedAsync("first second"));
        Assert.Equal(["type:first"], inner.Events);
        Assert.True(gate.KnownBlocked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewWindowOrControlStopsFurtherStreamedPieces(bool changeControl)
    {
        var inner = new Output();
        var target = new SelectionTarget(100, 101);
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(Focus(window: target.Window, control: target.Control)), () => target);
        await gate.TypeAsync("first");
        target = changeControl ? new(100, 102) : new(200, 201);
        await gate.TypeAsync("second");
        Assert.Equal(["type:first"], inner.Events);
        Assert.Equal("输入位置变了", (await gate.Focus).Reason);
    }

    [Fact]
    public async Task AChangedAutomationElementOrInconsistentSnapshotDoesNotType()
    {
        foreach (bool changed in new[] { false, true })
        {
            var inner = new Output();
            string id = "one";
            var gate = new FocusGatedOutput(inner, () => Task.FromResult(Focus(id: id, changed: changed)));
            await gate.TypeAsync("first");
            id = "two";
            await gate.TypeAsync("second");
            Assert.Equal(changed ? [] : new[] { "type:first" }, inner.Events);
            Assert.True(gate.KnownBlocked);
        }
    }

    [Theory]
    [InlineData("查询超时")]
    [InlineData("焦点查询繁忙")]
    [InlineData(null)]
    public async Task APreviouslyIdentifiedEditorMustKeepProvingItsIdentity(string? problem)
    {
        var inner = new Output();
        var target = new SelectionTarget(100, 101);
        var focus = Focus(window: target.Window, control: target.Control, id: "editor-A");
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(focus), () => target);
        await gate.TypeAsync("first");
        focus = new FocusResult(FocusKind.Unknown, problem ?? "取不到焦点控件", new FocusFacts
        {
            Target = target,
            UiaProblem = problem,
        });
        await gate.TypeAsync("must not reach editor B");
        await gate.PasteAsync("remaining lines", true);
        await gate.EnterAsync(TimeSpan.Zero);
        Assert.Equal(["type:first"], inner.Events);
        Assert.True(gate.KnownBlocked);
        Assert.False(gate.PreserveClipboard);
        Assert.Equal("输入位置变了", (await gate.Focus).Reason);
    }

    /// <summary>The clipboard of a real <see cref="TextOutput"/>, whose paste asks about the focus three times.</summary>
    private sealed class Clipboard : IClipboardAccess
    {
        public const string Original = "原来的剪贴板";
        public string Text { get; private set; } = Original;
        public uint SequenceNumber { get; private set; } = 1;
        public Action? AfterStaging;
        public Task<object?> SnapshotAsync() => Task.FromResult<object?>(Text);
        public Task RestoreAsync(object? snapshot) => SetTextAsync((string)snapshot!);
        public Task SetTextAsync(string text) { Text = text; SequenceNumber++; return Task.CompletedTask; }
        public Task<uint> SetTextTrackedAsync(string text)
        {
            Text = text;
            uint owned = ++SequenceNumber;
            AfterStaging?.Invoke();
            return Task.FromResult(owned);
        }
        public Task<CopiedText> ReadCopiedAsync() => Task.FromResult(new CopiedText(Text, false));
    }

    /// <summary>
    /// A gate over a real <see cref="TextOutput"/> on a simulated clock: waiting moves the clock, and a focus query
    /// without an answer has used up its whole time limit.
    /// </summary>
    private sealed class PasteScene
    {
        public readonly Clipboard Clipboard = new();
        public readonly List<string> Events = [];
        public readonly List<string> Logged = [];
        public SelectionTarget Target = new(100, 101);
        public string App = "Cursor.exe";
        public TimeSpan Now;
        public int Checks;
        /// <summary>What the n-th focus query says; null: the editor the delivery began in.</summary>
        public Func<int, FocusResult?> Answer = _ => null;
        public FocusGatedOutput Gate { get; }

        public PasteScene()
        {
            Task Wait(TimeSpan duration) { Now += duration; return Task.CompletedTask; }
            var output = new TextOutput(Clipboard, () => Events.Add("paste:" + Clipboard.Text), Wait,
                text => Events.Add("type:" + text), () => Events.Add("enter"));
            Gate = new FocusGatedOutput(output, () =>
            {
                var focus = Answer(++Checks) ?? Editor();
                if (focus.Facts.Unanswered)
                    Now += FocusProbe.DefaultTimeout;
                return Task.FromResult(focus);
            }, () => Target, Wait, expectedApp: App, clock: () => Now) { Log = Logged.Add };
        }

        public FocusResult Editor(string id = "editor-A") => new(FocusKind.TextField, "文本框",
            new FocusFacts { Target = Target, App = App, ElementId = id, ControlType = "Edit", ReadOnly = false });

        /// <summary>What a query that timed out returns: the window facts only.</summary>
        public FocusResult NoAnswer(string problem = "查询超时") =>
            new(FocusKind.Unknown, problem, new FocusFacts { Target = Target, App = App, UiaProblem = problem });
    }

    [Theory]
    [InlineData("查询超时", 2, 2)]
    [InlineData("查询超时", 3, 3)]
    [InlineData("查询超时", 2, 3)]
    [InlineData("焦点查询繁忙", 3, 3)]
    public async Task AQueryWithoutAnAnswerDuringAPasteReliesOnWhatThatPasteJustIdentified(string problem, int first, int last)
    {
        // Seen in Cursor: the query right after the result is put on the clipboard is the slowest of the three and
        // sometimes exceeds the time limit. That was taken for a moved focus, and the result was only copied.
        var scene = new PasteScene();
        scene.Answer = n => n >= first && n <= last ? scene.NoAnswer(problem) : null;

        await scene.Gate.OutputAsync("结果", new OutputSettings(), "Cursor.exe");

        Assert.Equal(["paste:结果"], scene.Events);
        Assert.Equal(3, scene.Checks);
        Assert.False(scene.Gate.KnownBlocked);
        Assert.False(scene.Gate.Unconfirmed);
        Assert.Equal((FocusKind.TextField, "文本框"), ((await scene.Gate.Focus).Kind, (await scene.Gate.Focus).Reason));
        Assert.Equal(Clipboard.Original, scene.Clipboard.Text);
        Assert.Equal(last - first + 1, scene.Logged.Count(l => l.StartsWith($"Focus query unanswered ({problem})")));
        Assert.Equal("Output: paste, app=Cursor.exe, chars=2, lines=1, outcome=Delivered", scene.Logged[^1]);
    }

    [Theory]
    [InlineData("another editor")]
    [InlineData("no focused element")]
    [InlineData("query failed")]
    public async Task AnAnswerThatDoesNotNameTheSameElementStillStopsThePaste(string answer)
    {
        var scene = new PasteScene();
        scene.Answer = n => n != 3 ? null : answer switch
        {
            "another editor" => scene.Editor("editor-B"),
            "no focused element" => new(FocusKind.Unknown, "没有焦点控件", new FocusFacts { Target = scene.Target, UiaProblem = "没有焦点控件" }),
            _ => new(FocusKind.Unknown, "COMException", new FocusFacts { Target = scene.Target, UiaProblem = "COMException" }),
        };

        await scene.Gate.OutputAsync("结果", new OutputSettings(), "Cursor.exe");

        Assert.Empty(scene.Events);
        Assert.True(scene.Gate.KnownBlocked);
        Assert.Equal("输入位置变了", (await scene.Gate.Focus).Reason);
        Assert.Equal(Clipboard.Original, scene.Clipboard.Text);
        Assert.DoesNotContain(scene.Logged, l => l.StartsWith("Focus query unanswered"));
    }

    [Theory]
    [InlineData(100, 102)]
    [InlineData(200, 201)]
    public async Task AQueryWithoutAnAnswerNeverHidesAnotherWindowOrControl(int window, int control)
    {
        // The focus moved while the query was pending: the answer is missing, the native focus is not.
        var scene = new PasteScene();
        scene.Answer = n =>
        {
            if (n != 3)
                return null;
            var unanswered = scene.NoAnswer();
            scene.Target = new(window, control);
            return unanswered;
        };

        await scene.Gate.OutputAsync("结果", new OutputSettings(), "Cursor.exe");

        Assert.Empty(scene.Events);
        Assert.Equal(3, scene.Checks);
        Assert.Equal("输入位置变了", (await scene.Gate.Focus).Reason);
        Assert.Equal(Clipboard.Original, scene.Clipboard.Text);
    }

    [Fact]
    public async Task AQueryWithoutAnAnswerNeverHidesAnotherApplication()
    {
        var scene = new PasteScene();
        scene.Clipboard.AfterStaging = () => scene.App = "Other.exe";
        scene.Answer = n => n == 3 ? scene.NoAnswer() : null;

        await scene.Gate.OutputAsync("结果", new OutputSettings(), "Cursor.exe");

        Assert.Empty(scene.Events);
        Assert.Equal(3, scene.Checks);
        Assert.Equal("输入的应用变了", (await scene.Gate.Focus).Reason);
        Assert.Equal(Clipboard.Original, scene.Clipboard.Text);
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public async Task TheAllowanceEndsOnceTheIdentificationIsNoLongerFresh(int stagingMilliseconds, bool pasted)
    {
        // The clipboard was held by another program for a while: with the time limit of the query itself (250 ms),
        // the element was last seen 750 or 751 ms ago.
        var scene = new PasteScene();
        scene.Clipboard.AfterStaging = () => scene.Now += TimeSpan.FromMilliseconds(stagingMilliseconds);
        scene.Answer = n => n == 3 ? scene.NoAnswer() : null;

        await scene.Gate.OutputAsync("结果", new OutputSettings(), "Cursor.exe");

        Assert.Equal(pasted ? ["paste:结果"] : [], scene.Events);
        Assert.Equal(!pasted, scene.Gate.KnownBlocked);
        Assert.Equal(Clipboard.Original, scene.Clipboard.Text);
    }

    [Fact]
    public async Task AnAutomaticEnterHalfASecondAfterThePasteStillNeedsAnAnswer()
    {
        var scene = new PasteScene();
        scene.Answer = n => n == 4 ? scene.NoAnswer() : null;
        var settings = new OutputSettings { EnterApps = [new() { App = "Cursor.exe", DelaySeconds = 0.5 }] };

        await scene.Gate.OutputAsync("结果", settings, "Cursor.exe");

        Assert.Equal(["paste:结果"], scene.Events);
        Assert.Equal(4, scene.Checks);
    }

    [Fact]
    public async Task ALaterDeliveryGetsNoAllowanceFromAnEarlierOne()
    {
        var scene = new PasteScene();
        scene.Answer = n => n == 4 ? scene.NoAnswer() : null;

        await scene.Gate.PasteAsync("第一段", true);
        await scene.Gate.PasteAsync("第二段", true);

        Assert.Equal(["paste:第一段"], scene.Events);
        Assert.True(scene.Gate.KnownBlocked);
    }

    [Fact]
    public async Task TheSinglePasteIntoAnUnconfirmedFocusAlsoReliesOnWhatItJustIdentified()
    {
        var scene = new PasteScene();
        FocusResult Button() => new(FocusKind.NoTextField, "Button",
            new FocusFacts { Target = scene.Target, ElementId = "button-1", ControlType = "Button" });
        // Queries 1 and 2 hold the ordinary paste back (a negative is asked twice); 3 to 5 belong to the single paste.
        scene.Answer = n => n == 5 ? scene.NoAnswer() : Button();

        await scene.Gate.OutputAsync("结果", new OutputSettings(), "Cursor.exe");

        Assert.Equal(["paste:结果"], scene.Events);
        Assert.Equal(5, scene.Checks);
        Assert.True(scene.Gate.Unconfirmed);
        Assert.Equal(FocusKind.NoTextField, (await scene.Gate.Focus).Kind);
    }

    [Fact]
    public async Task ATargetChangeDuringTheNegativeRetryCannotRedirectTheResult()
    {
        var inner = new Output();
        int calls = 0;
        var gate = new FocusGatedOutput(inner,
            () => Task.FromResult(++calls == 1 ? Focus(FocusKind.NoTextField, 100) : Focus(window: 200)),
            () => new SelectionTarget(200), _ => Task.CompletedTask);
        await gate.TypeAsync("not redirected");
        Assert.Empty(inner.Events);
        Assert.True(gate.KnownBlocked);
    }

    [Fact]
    public async Task UnclearFocusAndMissingAutomationIdsKeepOrdinaryDictationWorking()
    {
        var inner = new Output();
        var gate = new FocusGatedOutput(inner, Task.FromResult(Focus(FocusKind.Unknown)));
        Assert.Equal(FocusKind.Unknown, (await gate.Focus).Kind);
        await gate.OutputAsync("a", new OutputSettings(), "Code.exe");
        await gate.PasteAsync("b", true);
        await gate.EnterAsync(TimeSpan.Zero);
        await gate.ReplaceSelectionAsync(new SelectedText(), "c", false);
        Assert.Equal(["output:a", "paste:b", "enter", "replace:c"], inner.Events);
    }

    [Fact]
    public async Task AClipboardRacePreservesTheUsersNewClipboardAndExplainsTheFailure()
    {
        var inner = new Output { Reject = true };
        var gate = new FocusGatedOutput(inner, Task.FromResult(Focus()));
        await gate.PasteAsync("result", true);
        Assert.Empty(inner.Events);
        Assert.True(gate.PreserveClipboard);
        Assert.Contains("复制按钮", (await gate.Focus).Reason);
    }

    [Fact]
    public async Task ANewApplicationDoesNotReceiveAnotherApplicationsPasteOrEnterRules()
    {
        var inner = new Output();
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(new FocusResult(FocusKind.TextField, "文本框",
            new FocusFacts { App = "Other.exe" })), expectedApp: "Code.exe");
        await gate.OutputAsync("result", new OutputSettings(), "Code.exe");
        await gate.EnterAsync(TimeSpan.Zero);
        Assert.Empty(inner.Events);
        Assert.Equal("输入的应用变了", (await gate.Focus).Reason);
    }

    [Fact]
    public async Task ApplicationNamesAreComparedWithoutCaseSensitivity()
    {
        var inner = new Output();
        var gate = new FocusGatedOutput(inner, () => Task.FromResult(new FocusResult(FocusKind.TextField, "文本框",
            new FocusFacts { App = "CODE.EXE" })), expectedApp: "Code.exe");
        await gate.TypeAsync("result");
        Assert.Equal(["type:result"], inner.Events);
    }

    [Fact]
    public async Task UnprovenOwnershipIsNeverTypedOrEnteredAndOnlyGetsTheWholeResultPasted()
    {
        var inner = new Output();
        var facts = new FocusFacts { HasCaret = true, OwnershipUncertain = true };
        var gate = new FocusGatedOutput(inner, Task.FromResult(FocusProbe.Classify(facts)));
        await gate.TypeAsync("result");
        await gate.PasteAsync("result", true);
        await gate.EnterAsync(TimeSpan.Zero);
        Assert.Empty(inner.Events);
        Assert.Equal("无法确认输入位置", (await gate.Focus).Reason);
        Assert.True(await gate.PasteUnconfirmedAsync("result"));
        await gate.EnterAsync(TimeSpan.Zero);
        Assert.Equal(["paste+keep:result"], inner.Events);
    }
}
