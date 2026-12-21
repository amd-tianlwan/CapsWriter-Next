using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

/// <summary>Reading and replacing the selection against a fake app: keys sent, clipboard put back, terminals left alone.</summary>
public sealed class SelectionAccessTests
{
    private const string Original = "原来的剪贴板";

    private sealed class FakeClipboard : IClipboardAccess
    {
        public string Text = Original;
        public bool WholeLine;
        public Action? AfterSnapshot, AfterRead, AfterSet;
        public bool ReadFails;
        public readonly List<string> Writes = [];
        /// <summary>Writes of the last copy still to come; each look at the sequence number sees one more (Teams writes nine).</summary>
        public int PendingWrites;
        private uint _sequence = 1;

        public uint SequenceNumber
        {
            get
            {
                if (PendingWrites > 0)
                {
                    PendingWrites--;
                    _sequence++;
                }
                return _sequence;
            }
        }

        public Task<object?> SnapshotAsync()
        {
            object snapshot = Text;
            AfterSnapshot?.Invoke();
            return Task.FromResult<object?>(snapshot);
        }

        public Task RestoreAsync(object? snapshot)
        {
            Set((string)snapshot!, "restore");
            return Task.CompletedTask;
        }

        public Task SetTextAsync(string text)
        {
            Set(text, "set:" + text);
            AfterSet?.Invoke();
            return Task.CompletedTask;
        }

        public Task<uint> SetTextTrackedAsync(string text)
        {
            Set(text, "set:" + text);
            uint sequence = SequenceNumber;
            AfterSet?.Invoke();
            return Task.FromResult(sequence);
        }

        public Task<CopiedText> ReadCopiedAsync()
        {
            if (ReadFails) throw new System.Runtime.InteropServices.ExternalException("busy");
            var result = new CopiedText(Text, WholeLine);
            AfterRead?.Invoke();
            return Task.FromResult(result);
        }

        /// <summary>The app copied something.</summary>
        public void Copied(string text, bool wholeLine)
        {
            Text = text;
            WholeLine = wholeLine;
            _sequence++;
        }

        private void Set(string text, string what)
        {
            Text = text;
            WholeLine = false;
            _sequence++;
            Writes.Add(what);
        }
    }

    /// <summary>An app with a text field: Ctrl+C copies the selection (or, like VS Code, the line), Ctrl+V replaces it.</summary>
    private sealed class FakeDesktop(FakeClipboard clipboard) : ISelectionDesktop
    {
        public nint Window = 100;
        public nint Control = 101;
        public Action? OnInspect, OnPaste;
        public string App = "Code.exe";
        public string Selected = "";
        public bool CopiesLineWithoutSelection;
        /// <summary>How many clipboard writes one copy takes.</summary>
        public int CopyWrites = 1;
        public string? Pasted;
        public FocusResult Focus = new(FocusKind.TextField, "文本框", new FocusFacts { ControlType = "Edit", ElementClass = "test-editor" });
        public readonly List<string> Keys = [];
        public int Inspections;

        public string Title = "";

        public nint ForegroundWindow() => Window;
        public string ForegroundApp() => App;
        public string WindowTitle() => Title;
        public SelectionTarget Target() => new(Window, Control);
        public FocusResult Inspect() { Inspections++; OnInspect?.Invoke(); return Focus; }

        public void SendCopy()
            => SendCopy(false);

        public void SendCopy(bool alternative)
        {
            Keys.Add(alternative ? "ctrl+insert" : "ctrl+c");
            if (Selected.Length > 0)
            {
                clipboard.Copied(Selected, false);
                clipboard.PendingWrites = CopyWrites - 1;
            }
            else if (CopiesLineWithoutSelection)
                clipboard.Copied("当前这一行\n", true);
        }

        public void SendPaste()
            => SendPaste(false);

        public void SendPaste(bool alternative)
        {
            Keys.Add(alternative ? "shift+insert" : "ctrl+v");
            Pasted = clipboard.Text;
            Selected = "";
            OnPaste?.Invoke();
        }
    }

    private readonly FakeClipboard _clipboard = new();
    private readonly FakeDesktop _app;
    private readonly SelectionAccess _access;

    public SelectionAccessTests()
    {
        _app = new FakeDesktop(_clipboard);
        _access = new SelectionAccess(_clipboard, _app);
    }

    private static FocusResult Terminal(string? selected) =>
        new(FocusKind.TextField, "文本框", new FocusFacts { ControlType = "Edit", ElementClass = "xterm-helper-textarea", SelectedText = selected });

    [Fact]
    public async Task ReadsTheSelectionAndPutsTheClipboardBack()
    {
        _app.Selected = "用 VLM 跑一下";
        var selection = await _access.ReadAsync();
        Assert.Equal(("用 VLM 跑一下", true, (nint)100, "Code.exe"), (selection.Text, selection.Replaceable, selection.Window, selection.App));
        Assert.Equal(["ctrl+c"], _app.Keys);
        Assert.Equal(Original, _clipboard.Text);
    }

    [Fact]
    public async Task SelectionProbeAuditContainsMetadataAndNeverClipboardOrSelectionText()
    {
        var logs = new List<string>();
        _access.Log = logs.Add;
        _app.Selected = "private selected content";
        var selected = await _access.ReadAsync();
        Assert.Equal(_app.Selected, selected.Text);
        Assert.Contains(logs, row => row.Contains("source=selection-probe phase=send") && row.Contains("window=0x64"));
        Assert.Contains(logs, row => row.Contains("phase=read chars=24") && row.Contains("wholeLine=False"));
        Assert.DoesNotContain(logs, row => row.Contains(_app.Selected) || row.Contains(Original));
    }

    [Theory]
    [InlineData("target-changed")]
    [InlineData("terminal-app")]
    [InlineData("terminal-control")]
    [InlineData("uia-target-changed")]
    [InlineData("ownership-uncertain")]
    [InlineData("uia-error")]
    [InlineData("element-changed")]
    public async Task ARejectedCopyReportsTheExactFocusReasonWithoutSendingKeysOrLoggingText(string reason)
    {
        var logs = new List<string>();
        _access.Log = logs.Add;
        _app.App = "Cursor.exe";
        _app.Selected = "private selected content";
        _app.Focus = _app.Focus with
        {
            Facts = _app.Focus.Facts with { ElementId = "private element one", Framework = "Chrome" },
        };
        _clipboard.AfterSnapshot = () =>
        {
            switch (reason)
            {
                case "target-changed": _app.Control = 202; break;
                case "terminal-app": _app.App = "Wave.exe"; break;
                case "terminal-control": _app.Focus = Terminal(null); break;
                case "uia-target-changed":
                    _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { TargetChanged = true } }; break;
                case "ownership-uncertain":
                    _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { OwnershipUncertain = true } }; break;
                case "uia-error":
                    _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { UiaProblem = "查询超时" } }; break;
                case "element-changed":
                    _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { ElementId = "private element two" } }; break;
            }
        };
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
        Assert.Empty(_clipboard.Writes);
        string rejected = Assert.Single(logs, row => row.Contains("category=unsafe-focus"));
        Assert.Contains($"reason={reason} ", rejected);
        Assert.Contains("window=0x64 control=0x65", rejected);
        Assert.Contains("currentWindow=0x64", rejected);
        if (reason == "element-changed")
        {
            Assert.Contains("elementMatch=False", rejected);
            Assert.Contains("type=Edit class=test-editor framework=Chrome", rejected);
        }
        Assert.DoesNotContain(logs, row => row.Contains(_app.Selected) || row.Contains(Original) || row.Contains("private element"));
    }

    [Fact]
    public async Task ACopyTimeoutCannotProveThereWasNoSelection()
    {
        var selection = await _access.ReadAsync();
        Assert.Equal(("", false), (selection.Text, selection.Replaceable));
        Assert.Equal(SelectionStatus.Unavailable, selection.Status);
        Assert.Empty(_clipboard.Writes);
    }

    [Fact]
    public async Task AWholeLineCopiedWithoutASelectionIsNoSelection()
    {
        _app.CopiesLineWithoutSelection = true;
        var selection = await _access.ReadAsync();
        Assert.Equal("", selection.Text);
        Assert.Equal(Original, _clipboard.Text);
    }

    [Fact]
    public async Task TerminalsAreNeverSentKeys()
    {
        _app.Focus = Terminal("make -j8");
        _app.App = "Wave.exe";
        var wave = await _access.ReadAsync();
        Assert.Equal(("make -j8", false), (wave.Text, wave.Replaceable));

        _app.App = "WindowsTerminal.exe";
        _app.Focus = new(FocusKind.TextField, "终端", new FocusFacts { WindowClass = "CASCADIA_HOSTING_WINDOW_CLASS", UiaProblem = "查询超时" });
        var timedOut = await _access.ReadAsync();
        Assert.Equal("", timedOut.Text);
        Assert.Contains("终端", timedOut.Note);

        _app.App = "Code.exe";
        _app.Focus = Terminal(null);
        _app.Selected = "git push";
        Assert.Equal("", (await _access.ReadAsync()).Text);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task AnEditorWithATerminalPanelGetsNoKeysWhenTheFocusIsUnclear()
    {
        _app.App = "Cursor.exe";
        _app.Selected = "用 VLM 跑一下";
        _app.Focus = new(FocusKind.Unknown, "查询超时", new FocusFacts { WindowClass = "Chrome_WidgetWin_1", UiaProblem = "查询超时" });
        var selection = await _access.ReadAsync();
        Assert.Equal("", selection.Text);
        Assert.Empty(_app.Keys);

        // Anywhere else an unclear focus is copied as usual.
        _app.App = "ms-teams.exe";
        Assert.Equal("用 VLM 跑一下", (await _access.ReadAsync()).Text);
    }

    [Fact]
    public async Task ReadOnlyContentIsReadButNotReplaceable()
    {
        _app.Selected = "Mono Kernel 在长上下文下会变成 memory bound。";
        _app.Focus = new(FocusKind.NoTextField, "只读内容", new FocusFacts { ControlType = "Document", ReadOnly = true });
        var selection = await _access.ReadAsync();
        Assert.Equal((false, "只读内容"), (selection.Replaceable, selection.Note));
        Assert.Equal(ReplaceOutcome.NotEditable, await _access.ReplaceAsync(selection, "x", restoreClipboard: true));
    }

    [Fact]
    public async Task ReplacesWhileTheSameTextIsSelectedAndRestoresTheClipboard()
    {
        _app.Selected = "用 VLM 跑一下\r\n";
        var selection = await _access.ReadAsync();
        Assert.Equal(ReplaceOutcome.Replaced, await _access.ReplaceAsync(selection, "用 vLLM 跑一下\r\n", restoreClipboard: true));
        Assert.Equal("用 vLLM 跑一下\r\n", _app.Pasted);
        Assert.Equal(["ctrl+c", "ctrl+c", "ctrl+v"], _app.Keys);
        Assert.Equal(Original, _clipboard.Text);
    }

    [Fact]
    public async Task WithoutRestoringTheResultStaysOnTheClipboard()
    {
        _app.Selected = "用 VLM 跑一下";
        var selection = await _access.ReadAsync();
        await _access.ReplaceAsync(selection, "用 vLLM 跑一下", restoreClipboard: false);
        Assert.Equal("用 vLLM 跑一下", _clipboard.Text);
    }

    [Fact]
    public async Task DoesNotPasteWhenTheSelectionChanged()
    {
        _app.Selected = "用 VLM 跑一下";
        var selection = await _access.ReadAsync();
        _app.Selected = "别的文字";
        Assert.Equal(ReplaceOutcome.SelectionChanged, await _access.ReplaceAsync(selection, "用 vLLM 跑一下", restoreClipboard: true));
        Assert.Null(_app.Pasted);
        Assert.Equal(Original, _clipboard.Text);

        // Clicked somewhere: nothing selected any more, and VS Code copies the line instead.
        _app.Selected = "";
        _app.CopiesLineWithoutSelection = true;
        Assert.Equal(ReplaceOutcome.SelectionChanged, await _access.ReplaceAsync(selection, "用 vLLM 跑一下", restoreClipboard: true));
        Assert.Null(_app.Pasted);
    }

    [Fact]
    public async Task DoesNotPasteIntoAnotherWindowOrATerminalPanel()
    {
        _app.Selected = "用 VLM 跑一下";
        var selection = await _access.ReadAsync();
        _app.Window = 200;
        Assert.Equal(ReplaceOutcome.WindowChanged, await _access.ReplaceAsync(selection, "用 vLLM 跑一下", restoreClipboard: true));
        _app.Window = 100;
        _app.Focus = Terminal(null);
        Assert.Equal(ReplaceOutcome.NotEditable, await _access.ReplaceAsync(selection, "用 vLLM 跑一下", restoreClipboard: true));
        Assert.Equal(["ctrl+c"], _app.Keys);
    }

    [Fact]
    public async Task AReportedEmptySelectionDictatesWithoutSendingCopy()
    {
        _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { SelectedText = "" } };
        Assert.Equal(SelectionStatus.None, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
        Assert.Empty(_clipboard.Writes);
    }

    [Theory]
    [InlineData("Wave.exe")]
    [InlineData("WindowsTerminal.exe")]
    [InlineData("Cursor.exe")]
    [InlineData("Code.exe")]
    public async Task AnExplicitlyEmptyTerminalSelectionIsNormalDictation(string app)
    {
        _app.App = app;
        _app.Focus = Terminal("");
        Assert.Equal(SelectionStatus.None, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task ADifferentStartTargetIsNeverRead()
    {
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync(new SelectionTarget(200, 201))).Status);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task SwitchingToATerminalDuringInspectionSendsNoCopy()
    {
        _app.OnInspect = () => { _app.Focus = Terminal("x"); };
        Assert.False((await _access.ReadAsync()).Replaceable);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task SwitchingWindowsDuringInspectionSendsNoCopy()
    {
        _app.OnInspect = () => _app.Window = 200;
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task SwitchingControlsBeforeCopySendsNoCopy()
    {
        _clipboard.AfterSnapshot = () => _app.Control = 202;
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ASwitchAtEveryReplacementInspectionPreventsPaste(int at)
    {
        _app.Selected = "用 VLM 跑";
        var selection = await _access.ReadAsync();
        int calls = 0;
        _app.OnInspect = () => { if (++calls == at) _app.Window = 200; };
        Assert.NotEqual(ReplaceOutcome.Replaced, await _access.ReplaceAsync(selection, "用 vLLM 跑", true));
        Assert.Null(_app.Pasted);
    }

    [Fact]
    public async Task ADifferentAutomationElementInTheSameWindowIsNotReplaced()
    {
        _app.Selected = "VLM";
        _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { ElementId = "first" } };
        var selection = await _access.ReadAsync();
        _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { ElementId = "second" } };
        Assert.NotEqual(ReplaceOutcome.Replaced, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Null(_app.Pasted);
    }

    [Fact]
    public async Task ANewUserCopyDuringPasteIsNotOverwrittenByRestoration()
    {
        _app.Selected = "VLM";
        var selection = await _access.ReadAsync();
        _app.OnPaste = () => _clipboard.Copied("用户刚复制的内容", false);
        Assert.Equal(ReplaceOutcome.Replaced, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Equal("用户刚复制的内容", _clipboard.Text);
    }

    [Fact]
    public async Task AClipboardChangeWhileReadingIsNotUsedAsTheSelection()
    {
        _app.Selected = "VLM";
        _clipboard.AfterRead = () => _clipboard.Copied("用户刚复制的内容", false);
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync()).Status);
        Assert.Equal("用户刚复制的内容", _clipboard.Text);
    }

    [Fact]
    public async Task ACopyWrittenInSeveralStepsIsReadOnceItSettles()
    {
        _app.App = "ms-teams.exe";
        _app.Selected = "月姐，Hello，我看这个 GEAK 的 Contributor 里边。";
        _app.CopyWrites = 9;
        var selection = await _access.ReadAsync();
        Assert.Equal(SelectionStatus.Selected, selection.Status);
        Assert.Equal(_app.Selected, selection.Text);
        Assert.True(selection.Replaceable);
        Assert.False(selection.PreserveClipboard);
        Assert.Equal(Original, _clipboard.Text);

        // The check before pasting copies again and must settle the same way.
        _app.Selected = selection.Text;
        Assert.Equal(ReplaceOutcome.Replaced, await _access.ReplaceAsync(selection, "悦姐，Hello，我看这个 GEAK 的 Contributor 里边。", true));
        Assert.Equal(["ctrl+c", "ctrl+c", "ctrl+v"], _app.Keys);
    }

    [Fact]
    public async Task EveryReadCarriesTheSceneOfTheRecordingFromTheSettledFocus()
    {
        _app.App = "Cursor.exe";
        _app.Title = "DictationPipeline.cs - CapsWriter-Next - Cursor";
        _app.Focus = ChromiumRootPane();
        _app.OnInspect = () => { if (_app.Inspections == 2) _app.Focus = ChromiumEditor(""); };
        var none = await _access.ReadAsync();
        Assert.Equal(SelectionStatus.None, none.Status);
        Assert.Equal((Core.Llm.SceneKind.Ai, "DictationPipeline.cs - CapsWriter-Next"), (none.Scene.Kind, none.Scene.Title));

        _app.App = "Wave.exe";
        _app.Title = "Wave";
        _app.OnInspect = null;
        _app.Focus = Terminal(null);
        Assert.Equal(Core.Llm.SceneKind.Terminal, (await _access.ReadAsync()).Scene.Kind);

        _app.App = "ms-teams.exe";
        _app.Title = "Chat | 陈悦 | Microsoft Teams";
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync(new SelectionTarget(200, 201))).Status);
        var unread = await _access.ReadAsync(new SelectionTarget(200, 201));
        Assert.Equal((Core.Llm.SceneKind.Chat, "Chat | 陈悦"), (unread.Scene.Kind, unread.Scene.Title));
    }

    private static FocusResult ChromiumRootPane() => new(FocusKind.Unknown, "Pane", new FocusFacts
    {
        ControlType = "Pane", ElementClass = "Chrome_WidgetWin_1", Framework = "Chrome", ElementId = "root", SelectionReliable = false,
    });

    private static FocusResult ChromiumEditor(string? selected) => FocusProbe.Classify(new FocusFacts
    {
        ControlType = "Edit", ReadOnly = false, ElementClass = "ProseMirror ProseMirror-focused", Framework = "Chrome", ElementId = "editor",
        SelectedText = selected, SelectionReliable = selected is not null,
    });

    [Fact]
    public async Task TheChromiumRootPaneAtRecordingStartIsWaitedOutBeforeCopying()
    {
        _app.App = "ChatGPT.exe";
        _app.Selected = "用 VLM 跑一下";
        _app.Focus = ChromiumRootPane();
        _app.OnInspect = () => { if (_app.Inspections == 3) _app.Focus = ChromiumEditor(null); };
        var logs = new List<string>();
        _access.Log = logs.Add;
        var selection = await _access.ReadAsync();
        Assert.Equal(SelectionStatus.Selected, selection.Status);
        Assert.Equal(("用 VLM 跑一下", true, "editor"), (selection.Text, selection.Replaceable, selection.ElementId));
        Assert.Equal(["ctrl+c"], _app.Keys);
        Assert.Contains(logs, row => row.StartsWith("Selection: focus settled after", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, row => row.Contains("element-changed"));
    }

    [Fact]
    public async Task AChromiumRootPaneThatSettlesOnAnEmptyEditorIsDictationWithoutKeys()
    {
        _app.App = "ms-teams.exe";
        _app.Focus = ChromiumRootPane();
        _app.OnInspect = () => { if (_app.Inspections == 2) _app.Focus = ChromiumEditor(""); };
        Assert.Equal(SelectionStatus.None, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task AChromiumPaneThatNeverSettlesIsGivenUpOnWithinTheBudget()
    {
        _app.App = "chrome.exe";
        _app.Focus = ChromiumRootPane();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await _access.ReadAsync();
        Assert.InRange(watch.Elapsed, SelectionAccess.FocusSettleTime, SelectionAccess.FocusSettleTime + SelectionAccess.CopyTimeout + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AClipboardReadFailureRestoresTheOriginal()
    {
        _app.Selected = "VLM";
        _clipboard.ReadFails = true;
        await Assert.ThrowsAsync<System.Runtime.InteropServices.ExternalException>(() => _access.ReadAsync());
        Assert.Equal(Original, _clipboard.Text);
    }

    [Fact]
    public async Task AFocusChangeWhileSettingTheResultDoesNotPaste()
    {
        _app.Selected = "VLM";
        var selection = await _access.ReadAsync();
        _clipboard.AfterSet = () => _app.Control = 202;
        Assert.NotEqual(ReplaceOutcome.Replaced, await _access.ReplaceAsync(selection, "vLLM", false));
        Assert.Null(_app.Pasted);
        Assert.Equal(Original, _clipboard.Text);
    }

    [Fact]
    public async Task AnUncertainDocumentCanBeReadButIsNeverAutomaticallyReplaced()
    {
        _app.Selected = "VLM";
        _app.Focus = new(FocusKind.Unknown, "文档", new FocusFacts { ControlType = "Document" });
        var selection = await _access.ReadAsync();
        Assert.Equal("VLM", selection.Text);
        Assert.False(selection.Replaceable);
        Assert.Equal(ReplaceOutcome.NotEditable, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Null(_app.Pasted);
    }

    [Fact]
    public async Task AUserCopyAfterTheResultWasWrittenNeverGetsPastedOrRestoredOver()
    {
        _app.Selected = "VLM";
        var selection = await _access.ReadAsync();
        _clipboard.AfterSet = () => _clipboard.Copied("用户刚复制的内容", false);
        Assert.Equal(ReplaceOutcome.ClipboardChanged, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Null(_app.Pasted);
        Assert.Equal("用户刚复制的内容", _clipboard.Text);
    }

    [Fact]
    public async Task AReadOnlyTextRangeRemainsReadOnlyEvenIfItHasACaret()
    {
        _app.Focus = new(FocusKind.TextField, "有光标",
            new FocusFacts { HasCaret = true, ControlType = "Document", ReadOnly = true, SelectedText = "VLM" });
        var selection = await _access.ReadAsync();
        Assert.Equal(SelectionStatus.Selected, selection.Status);
        Assert.False(selection.Replaceable);
        Assert.Equal(ReplaceOutcome.NotEditable, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task ACopyFailureDoesNotPermanentlyDisableAnEditableAutomationSelection()
    {
        _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { SelectedText = "VLM" } };
        var selection = await _access.ReadAsync();
        Assert.Equal("VLM", selection.Text);
        Assert.True(selection.Replaceable);
        _app.Selected = "VLM";
        Assert.Equal(ReplaceOutcome.Replaced, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Equal("vLLM", _app.Pasted);
    }

    [Fact]
    public async Task AnAutomationSelectionStillRequiresSuccessfulRevalidationBeforeReplacement()
    {
        _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { SelectedText = "VLM" } };
        var selection = await _access.ReadAsync();
        Assert.Equal(ReplaceOutcome.SelectionChanged, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Null(_app.Pasted);
        Assert.DoesNotContain("ctrl+v", _app.Keys);
    }

    [Fact]
    public async Task AnUnreliableEmptyAutomationRangeDoesNotHideARealSelection()
    {
        _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { SelectedText = "", SelectionReliable = false } };
        _app.Selected = "VLM";
        var selection = await _access.ReadAsync();
        Assert.Equal("VLM", selection.Text);
        Assert.True(selection.Replaceable);
        Assert.Equal(["ctrl+c"], _app.Keys);
    }

    [Fact]
    public async Task AnEmptyChromiumEditContextRangeFallsBackToCopyingTheRealSelection()
    {
        var facts = new FocusFacts
        {
            ControlType = "Edit", ReadOnly = false, ElementClass = "native-edit-context",
            SelectedText = "", ElementId = "vscode-editor",
        };
        facts = facts with { SelectionReliable = FocusEvidence.SelectionIsReliable(facts) };
        _app.Focus = FocusProbe.Classify(facts);
        _app.Selected = "selected text in VS Code";
        var selection = await _access.ReadAsync();
        Assert.Equal(SelectionStatus.Selected, selection.Status);
        Assert.Equal(_app.Selected, selection.Text);
        Assert.True(selection.Replaceable);
        Assert.Equal(["ctrl+insert"], _app.Keys);
        Assert.Equal(Original, _clipboard.Text);
    }

    [Fact]
    public async Task EditContextSelectionReadAndReplacementBothUseCtrlInsert()
    {
        var facts = new FocusFacts
        {
            ControlType = "Edit", ReadOnly = false, ElementClass = "native-edit-context",
            SelectedText = "", SelectionReliable = false, ElementId = "editor-A",
        };
        _app.Focus = FocusProbe.Classify(facts);
        _app.Selected = "VLM";
        var selection = await _access.ReadAsync();
        Assert.Equal(ReplaceOutcome.Replaced, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Equal(["ctrl+insert", "ctrl+insert", "shift+insert"], _app.Keys);
        Assert.Equal("vLLM", _app.Pasted);
        Assert.Equal(Original, _clipboard.Text);
    }

    [Fact]
    public async Task AnEditContextThatBecomesATerminalAtTheLastInspectionReceivesNoCopyShortcut()
    {
        _app.Focus = FocusProbe.Classify(new FocusFacts
        {
            ControlType = "Edit", ReadOnly = false, ElementClass = "native-edit-context",
            SelectedText = "", SelectionReliable = false,
        });
        _app.Selected = "VLM";
        _clipboard.AfterSnapshot = () => _app.Focus = Terminal(null);
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task AnUncertainEditContextInAnEditorWithATerminalPanelReceivesNoCopyShortcut()
    {
        _app.Focus = FocusProbe.Classify(new FocusFacts
        {
            ControlType = "Edit", ReadOnly = false, ElementClass = "native-edit-context", UiaProblem = "查询超时",
        });
        _app.Selected = "VLM";
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task OtherEditableControlsKeepTheStandardCtrlCShortcut()
    {
        _app.App = "ms-teams.exe";
        _app.Selected = "VLM";
        Assert.Equal("VLM", (await _access.ReadAsync()).Text);
        Assert.Equal(["ctrl+c"], _app.Keys);
    }

    [Fact]
    public async Task AFocusSnapshotFromADifferentTargetNeverSendsKeys()
    {
        _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { TargetChanged = true, SelectedText = "VLM" } };
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task UnprovenWindowOwnershipNeverSendsSelectionShortcuts()
    {
        _app.App = "ChatGPT.exe";
        _app.Selected = "selected";
        _app.Focus = new FocusResult(FocusKind.Unknown, "无法确认焦点控件归属",
            new FocusFacts { OwnershipUncertain = true, UiaProblem = "无法确认焦点控件归属" });
        var selection = await _access.ReadAsync();
        Assert.Equal(SelectionStatus.Unavailable, selection.Status);
        Assert.Contains("无法确认输入位置", selection.Note);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task UnprovenOwnershipAtTheLastCopyInspectionAlsoSendsNoKeys()
    {
        _app.Selected = "selected";
        _clipboard.AfterSnapshot = () => _app.Focus = _app.Focus with
        { Facts = _app.Focus.Facts with { OwnershipUncertain = true } };
        Assert.Equal(SelectionStatus.Unavailable, (await _access.ReadAsync()).Status);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task AFocusSnapshotThatChangesDuringReplacementNeverPastes()
    {
        _app.Selected = "VLM";
        var selection = await _access.ReadAsync();
        _app.Focus = _app.Focus with { Facts = _app.Focus.Facts with { TargetChanged = true } };
        Assert.Equal(ReplaceOutcome.NotEditable, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Null(_app.Pasted);
    }

    [Fact]
    public async Task AUserCopyDuringSelectionSnapshotIsPreserved()
    {
        _app.Selected = "VLM";
        _clipboard.AfterSnapshot = () => _clipboard.Copied("user copy", false);
        var result = await _access.ReadAsync();
        Assert.Equal(SelectionStatus.Unavailable, result.Status);
        Assert.True(result.PreserveClipboard);
        Assert.Equal("user copy", _clipboard.Text);
        Assert.Empty(_app.Keys);
    }

    [Fact]
    public async Task AUserCopyDuringReplacementSnapshotIsPreserved()
    {
        _app.Selected = "VLM";
        var selection = await _access.ReadAsync();
        _clipboard.AfterSnapshot = () => _clipboard.Copied("user copy", false);
        Assert.Equal(ReplaceOutcome.ClipboardChanged, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Equal("user copy", _clipboard.Text);
        Assert.DoesNotContain("ctrl+v", _app.Keys);
    }

    [Fact]
    public async Task AUserCopyCombinedWithAFocusChangeDuringReplacementReportsLostOwnership()
    {
        _app.Selected = "VLM";
        var selection = await _access.ReadAsync();
        _clipboard.AfterSet = () =>
        {
            _app.Window = 200;
            _clipboard.Copied("user copy", false);
        };
        Assert.Equal(ReplaceOutcome.ClipboardChanged, await _access.ReplaceAsync(selection, "vLLM", true));
        Assert.Equal("user copy", _clipboard.Text);
        Assert.Null(_app.Pasted);
    }

    [Fact]
    public async Task AUserCopyWhileReadingTheSelectionAlsoRequestsClipboardPreservation()
    {
        _app.Selected = "VLM";
        _clipboard.AfterRead = () => _clipboard.Copied("user copy", false);
        var selection = await _access.ReadAsync();
        Assert.Equal(SelectionStatus.Unavailable, selection.Status);
        Assert.True(selection.PreserveClipboard);
        Assert.Equal("user copy", _clipboard.Text);
    }
}
