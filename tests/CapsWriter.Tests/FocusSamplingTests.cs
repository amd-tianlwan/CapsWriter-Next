using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class FocusSamplingTests
{
    private sealed class Node(string control, Node? parent = null, bool belongs = true,
        bool? readOnly = null, string? elementClass = null, FocusWindowMembership? membership = null,
        string? framework = null, string? selected = "selected") : FocusProbe.IFocusNode
    {
        public bool BelongsTo(SelectionTarget target) => belongs;
        public FocusWindowMembership Membership(SelectionTarget target) => membership ??
            (belongs ? FocusWindowMembership.Related : FocusWindowMembership.Unrelated);
        public FocusProbe.IFocusNode? Parent => parent;
        public FocusFacts Read(FocusFacts basis, bool readSelection)
        {
            var answer = basis with
            {
                ControlType = control, ReadOnly = readOnly, ElementClass = elementClass, Framework = framework,
                SelectedText = readSelection ? selected : null, SelectionReliable = false,
            };
            return answer with { SelectionReliable = readSelection && FocusEvidence.SelectionIsReliable(answer) };
        }
    }

    [Theory]
    [InlineData("Edit", null, true)]
    [InlineData("Document", true, true)]
    [InlineData("ComboBox", false, true)]
    [InlineData("ComboBox", true, false)]
    [InlineData("ComboBox", null, false)]
    [InlineData("Text", null, false)]
    public void EditorEvidenceIsExplicit(string control, bool? readOnly, bool expected) =>
        Assert.Equal(expected, FocusEvidence.IsEditor(new FocusFacts { ControlType = control, ReadOnly = readOnly }));

    [Theory]
    [InlineData("Text", null, null, true)]
    [InlineData("Pane", null, null, true)]
    [InlineData("Custom", null, null, true)]
    [InlineData("Group", null, null, true)]
    [InlineData("Button", null, null, false)]
    [InlineData("Text", true, null, false)]
    [InlineData("Pane", null, "xterm-helper-textarea", false)]
    public void OnlyNonInteractiveEditorChildrenUseAncestors(string control, bool? readOnly, string? elementClass, bool expected) =>
        Assert.Equal(expected, FocusEvidence.CanUseEditorAncestor(new FocusFacts
        { ControlType = control, ReadOnly = readOnly, ElementClass = elementClass }));

    [Theory]
    [InlineData("Edit", "native-edit-context", "", false)]
    [InlineData("Edit", "NATIVE-EDIT-CONTEXT", "", false)]
    [InlineData("Edit", "native-edit-context", "selected", true)]
    [InlineData("Edit", "native-edit-context", null, false)]
    [InlineData("Edit", null, "", true)]
    [InlineData("Edit", "normal-editor", "", true)]
    [InlineData("Document", "normal-editor", "selected", true)]
    [InlineData("Pane", "custom-control", "", false)]
    [InlineData("Edit", "xterm-helper-textarea", "", true)]
    [InlineData("Edit", "xterm-helper-textarea", "selected", true)]
    [InlineData("Edit", "xterm-helper-textarea", null, false)]
    public void EmptyEditContextRangesCannotProveThereIsNoSelection(string control, string? elementClass, string? selected, bool expected) =>
        Assert.Equal(expected, FocusEvidence.SelectionIsReliable(new FocusFacts
        { ControlType = control, ElementClass = elementClass, SelectedText = selected }));

    [Theory]
    [InlineData("Edit", false, null, false, "native-edit-context", true)]
    [InlineData("Edit", false, null, false, "NATIVE-EDIT-CONTEXT", true)]
    [InlineData("Pane", false, null, false, "native-edit-context", false)]
    [InlineData("Edit", true, null, false, "native-edit-context", false)]
    [InlineData("Edit", null, null, false, "native-edit-context", false)]
    [InlineData("Edit", false, "查询超时", false, "native-edit-context", false)]
    [InlineData("Edit", false, null, true, "native-edit-context", false)]
    [InlineData("Edit", false, null, false, "xterm-helper-textarea native-edit-context", false)]
    [InlineData("Edit", false, null, false, "regular-editor", false)]
    [InlineData("Edit", false, null, false, null, false)]
    public void AlternativeCopyRequiresACurrentVerifiedNonTerminalEditContext(string control, bool? readOnly, string? problem,
        bool changed, string? elementClass, bool expected) => Assert.Equal(expected, FocusEvidence.UseAlternativeClipboardShortcut(new FocusFacts
        { ControlType = control, ReadOnly = readOnly, UiaProblem = problem, TargetChanged = changed, ElementClass = elementClass }));

    [Fact]
    public void ALeafInsideAnEditorUsesItsNearestEditorInsteadOfAnOuterReadOnlyDocument()
    {
        var outer = new Node("Document", readOnly: true);
        var editor = new Node("Edit", outer, readOnly: false);
        var leaf = new Node("Text", new Node("Pane", editor));
        var result = FocusProbe.ReadAutomation(new FocusFacts(), leaf, readSelection: true);
        Assert.Equal("Edit", result.ControlType);
        Assert.False(result.ReadOnly);
        Assert.Equal("selected", result.SelectedText);
    }

    [Fact]
    public void AButtonInsideAnEditorDoesNotBecomeAnInputField() =>
        Assert.Equal("Button", FocusProbe.ReadAutomation(new FocusFacts(), new Node("Button", new Node("Edit")), false).ControlType);

    [Fact]
    public void ATerminalAncestorRemainsATerminalEvenWhenItsFocusedChildIsText()
    {
        var terminal = new Node("Pane", new Node("Edit"), elementClass: "xterm-helper-textarea");
        var result = FocusProbe.ReadAutomation(new FocusFacts(), new Node("Text", terminal), true);
        Assert.True(FocusProbe.IsTerminal(result));
        Assert.Equal("Pane", result.ControlType);
    }

    [Fact]
    public void MissingAndMismatchedAutomationNeverCreatesAnEditableAnswer()
    {
        Assert.NotNull(FocusProbe.ReadAutomation(new FocusFacts(), null, false).UiaProblem);
        var mismatched = FocusProbe.ReadAutomation(new FocusFacts(), new Node("Edit", belongs: false), true);
        Assert.True(mismatched.TargetChanged);
        Assert.Equal(FocusKind.NoTextField, FocusProbe.Classify(mismatched).Kind);
        var uncertain = FocusProbe.ReadAutomation(new FocusFacts(), new Node("Edit", membership: FocusWindowMembership.Unknown), true);
        Assert.True(uncertain.OwnershipUncertain);
        Assert.False(uncertain.TargetChanged);
        Assert.Null(uncertain.ControlType);
    }

    [Theory]
    [InlineData(0, 100, 100, true, 0)]
    [InlineData(100, 0, 100, true, 0)]
    [InlineData(100, 100, 0, false, 1)]
    [InlineData(100, 101, 100, false, 1)]
    [InlineData(100, 101, 0, true, 1)]
    [InlineData(100, 200, 200, false, 2)]
    public void NativeChildrenBelongButUnrelatedOrUnprovenWindowsDoNot(int foreground, int window, int root,
        bool nativeChild, int expected) =>
        Assert.Equal((FocusWindowMembership)expected, FocusWindowOwnership.Classify(foreground, window, root, nativeChild));

    [Fact]
    public void ADeepRequestCardReachesItsNativeHostBeyondTheOld32NodeLimit()
    {
        var path = Enumerable.Repeat(new FocusNativeWindow(), 48)
            .Append(new FocusNativeWindow(101, 100, true));
        Assert.Equal(FocusWindowMembership.Related, FocusWindowOwnership.Resolve(100, path));
    }

    [Fact]
    public void UnrelatedNativeHostsAreNotAcceptedByWalkingUpToAnotherWindow()
    {
        var path = new[] { new FocusNativeWindow(), new FocusNativeWindow(200, 200, false), new FocusNativeWindow(100, 100, false) };
        Assert.Equal(FocusWindowMembership.Unrelated, FocusWindowOwnership.Resolve(100, path));
    }

    [Fact]
    public void MissingNativeHostsStayUnknownAndTraversalRemainsBounded()
    {
        Assert.Equal(FocusWindowMembership.Unknown, FocusWindowOwnership.Resolve(0, [new FocusNativeWindow(100, 100, true)]));
        Assert.Equal(FocusWindowMembership.Unknown, FocusWindowOwnership.Resolve(100, []));
        Assert.Equal(FocusWindowMembership.Unknown, FocusWindowOwnership.Resolve(100, [new FocusNativeWindow()]));
        var beyondLimit = Enumerable.Repeat(new FocusNativeWindow(), FocusWindowOwnership.MaxAncestorDepth)
            .Append(new FocusNativeWindow(100, 100, true));
        Assert.Equal(FocusWindowMembership.Unknown, FocusWindowOwnership.Resolve(100, beyondLimit));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void ATransientUiaFragmentMismatchIsResampledWhileTheNativeTargetIsStable(int initial)
    {
        var target = new SelectionTarget(100, 101);
        var facts = new FocusFacts { Target = target };
        int samples = 0, pauses = 0;
        FocusProbe.IFocusNode Sample() => ++samples == 1
            ? new Node("Edit", membership: (FocusWindowMembership)initial) : new Node("Edit", readOnly: false);
        var result = FocusProbe.ReadStableAutomation(facts, Sample, () => target, true, () => pauses++);
        Assert.Equal(2, samples);
        Assert.Equal(1, pauses);
        Assert.False(result.TargetChanged);
        Assert.False(result.OwnershipUncertain);
        Assert.Equal(FocusKind.TextField, FocusProbe.Classify(result).Kind);
    }

    [Fact]
    public void OnlyUnresolvedNonTerminalChromiumContainersAreEligibleForResampling()
    {
        var facts = new FocusFacts
        {
            App = "Cursor.exe", ControlType = "Pane", ElementClass = "View", Framework = "Chrome",
            SelectionReliable = false,
        };
        foreach (string control in new[] { "Text", "Pane", "Custom", "Group" })
            Assert.True(FocusEvidence.IsUnresolvedChromiumContainer(facts with { ControlType = control }));
        Assert.True(FocusEvidence.IsUnresolvedChromiumContainer(facts with { Framework = "chrome", SelectedText = "" }));
        foreach (var excluded in new[]
        {
            facts with { Framework = "Win32" }, facts with { UiaProblem = "查询超时" },
            facts with { TargetChanged = true }, facts with { OwnershipUncertain = true },
            facts with { App = "Wave.exe" }, facts with { ElementClass = "xterm-helper-textarea" },
            facts with { WindowClass = "ConsoleWindowClass" }, facts with { ReadOnly = true },
            facts with { ControlType = "Edit" }, facts with { ControlType = "Document" },
            facts with { ControlType = "ComboBox", ReadOnly = false }, facts with { ControlType = "Button" },
            facts with { SelectionReliable = true }, facts with { SelectedText = "selected" },
        })
            Assert.False(FocusEvidence.IsUnresolvedChromiumContainer(excluded));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "selected")]
    public void ATransientChromiumContainerIsResampledToTheRealEditor(string? initialSelection, string editorSelection)
    {
        var target = new SelectionTarget(100, 101);
        int samples = 0, pauses = 0;
        FocusProbe.IFocusNode Sample() => ++samples == 1
            ? new Node("Pane", elementClass: "View", framework: "Chrome", selected: initialSelection)
            : new Node("Edit", readOnly: false, elementClass: "tiptap ProseMirror", framework: "Chrome", selected: editorSelection);
        var result = FocusProbe.ReadStableAutomation(new FocusFacts { Target = target, App = "Cursor.exe" },
            Sample, () => target, true, () => pauses++);
        Assert.Equal(2, samples);
        Assert.Equal(1, pauses);
        Assert.Equal("tiptap ProseMirror", result.ElementClass);
        Assert.Equal(editorSelection, result.SelectedText);
        Assert.True(result.SelectionReliable);
        Assert.Equal(FocusKind.TextField, FocusProbe.Classify(result).Kind);
    }

    [Fact]
    public void APersistentChromiumContainerIsRetriedOnlyOnceAndRemainsUncertain()
    {
        var target = new SelectionTarget(100, 101);
        int samples = 0, pauses = 0;
        var result = FocusProbe.ReadStableAutomation(new FocusFacts { Target = target, App = "Cursor.exe" },
            () => { samples++; return new Node("Pane", framework: "Chrome", selected: ""); },
            () => target, true, () => pauses++);
        Assert.Equal(2, samples);
        Assert.Equal(1, pauses);
        Assert.False(result.SelectionReliable);
        Assert.Equal(FocusKind.Unknown, FocusProbe.Classify(result).Kind);
    }

    [Fact]
    public void AChromiumContainerCanResampleToATerminalWithoutLosingTerminalEvidence()
    {
        var target = new SelectionTarget(100, 101);
        int samples = 0;
        var result = FocusProbe.ReadStableAutomation(new FocusFacts { Target = target, App = "Cursor.exe" },
            () => ++samples == 1 ? new Node("Pane", framework: "Chrome", selected: null)
                : new Node("Edit", elementClass: "xterm-helper-textarea", framework: "Chrome", selected: null),
            () => target, true, () => { });
        Assert.Equal(2, samples);
        Assert.True(FocusProbe.IsTerminal(result));
        Assert.False(result.SelectionReliable);
    }

    [Fact]
    public void OrdinaryFocusProbesAndRealEditorsDoNotRetryForAnEmptySelection()
    {
        var target = new SelectionTarget(100, 101);
        foreach (var (control, readSelection) in new[] { ("Pane", false), ("Edit", true) })
        {
            int samples = 0;
            var result = FocusProbe.ReadStableAutomation(new FocusFacts { Target = target, App = "Cursor.exe" },
                () => { samples++; return new Node(control, framework: "Chrome", selected: ""); },
                () => target, readSelection, () => throw new Exception("must not retry"));
            Assert.Equal(1, samples);
            Assert.Equal(control, result.ControlType);
        }
    }

    [Theory]
    [InlineData(200, 201)]
    [InlineData(100, 102)]
    public void ATargetChangeWhileWaitingForAChromiumEditorPreventsResampling(int window, int control)
    {
        var original = new SelectionTarget(100, 101);
        var current = original;
        int samples = 0;
        var result = FocusProbe.ReadStableAutomation(new FocusFacts { Target = original, App = "Cursor.exe" },
            () => { samples++; return new Node("Pane", framework: "Chrome", selected: null); },
            () => current, true, () => current = new SelectionTarget(window, control));
        Assert.Equal(1, samples);
        Assert.True(result.TargetChanged);
    }

    [Fact]
    public void RealNativeTargetChangesAreNeverResampledOrAccepted()
    {
        var original = new SelectionTarget(100, 101);
        int samples = 0;
        var result = FocusProbe.ReadStableAutomation(new FocusFacts { Target = original },
            () => { samples++; return new Node("Edit"); }, () => new SelectionTarget(200, 201), false,
            () => throw new Exception("must not retry a changed destination"));
        Assert.True(result.TargetChanged);
        Assert.Equal(1, samples);
    }

    [Fact]
    public void ATargetChangeDuringResamplingAndAPersistentMismatchRemainBlocked()
    {
        var original = new SelectionTarget(100, 101);
        var current = original;
        var changed = FocusProbe.ReadStableAutomation(new FocusFacts { Target = original }, () => new Node("Edit", belongs: false),
            () => current, false, () => current = new SelectionTarget(200));
        Assert.True(changed.TargetChanged);
        var persistent = FocusProbe.ReadStableAutomation(new FocusFacts { Target = original }, () => new Node("Edit", belongs: false),
            () => original, false, () => { });
        Assert.True(persistent.TargetChanged);
        var valid = FocusProbe.ReadStableAutomation(new FocusFacts { Target = original }, () => new Node("Edit"),
            () => original, false, () => throw new Exception("valid snapshots need no retry"));
        Assert.Equal("Edit", valid.ControlType);
    }

    [Fact]
    public void AncestorWalkingStopsAtAnotherWindowAButtonOrItsDepthLimit()
    {
        foreach (var boundary in new[] { new Node("Edit", belongs: false), new Node("Button", new Node("Edit")) })
            Assert.Equal("Text", FocusProbe.ReadAutomation(new FocusFacts(), new Node("Text", boundary), false).ControlType);
        var chain = new Node("Edit");
        for (int i = 0; i < 9; i++) chain = new Node("Pane", chain);
        Assert.Equal("Text", FocusProbe.ReadAutomation(new FocusFacts(), new Node("Text", chain), false).ControlType);
        Assert.Equal("Pane", FocusProbe.ReadAutomation(new FocusFacts(), new Node("Pane"), false).ControlType);
    }

    [Fact]
    public void ReadOnlyEvidenceWinsOverAVisibleCaret()
    {
        var result = FocusProbe.Classify(new FocusFacts { HasCaret = true, ControlType = "Document", ReadOnly = true });
        Assert.Equal(FocusKind.NoTextField, result.Kind);
    }

    [Fact]
    public void ATimeoutDoesNotLeakUnboundedThreadsAndLateAnswersCannotEscape()
    {
        var queries = new BoundedFocusQuery(1);
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var timeout = queries.Run(new FocusFacts(), TimeSpan.FromMilliseconds(30), () =>
        {
            started.Set(); release.Wait(); return new FocusFacts { ControlType = "Edit" };
        });
        Assert.True(started.IsSet);
        Assert.Equal("查询超时", timeout.UiaProblem);
        var busy = queries.Run(new FocusFacts(), TimeSpan.FromMilliseconds(30), () => throw new Exception("must not run"));
        Assert.Equal("焦点查询繁忙", busy.UiaProblem);
        release.Set();
    }

    [Fact]
    public void AChromiumContainerRetrySharesTheOriginalQueryTimeoutAndSlot()
    {
        var queries = new BoundedFocusQuery(1);
        var target = new SelectionTarget(100, 101);
        var facts = new FocusFacts { Target = target, App = "Cursor.exe" };
        using var release = new ManualResetEventSlim();
        using var retryStarted = new ManualResetEventSlim();
        int samples = 0;
        FocusProbe.IFocusNode Sample()
        {
            if (++samples == 1) return new Node("Pane", framework: "Chrome", selected: null);
            retryStarted.Set();
            release.Wait();
            return new Node("Edit", readOnly: false, framework: "Chrome");
        }
        try
        {
            var result = queries.Run(facts, TimeSpan.FromMilliseconds(50), () =>
                FocusProbe.ReadStableAutomation(facts, Sample, () => target, true, () => { }));
            Assert.True(retryStarted.IsSet);
            Assert.Equal("查询超时", result.UiaProblem);
            Assert.Null(result.ControlType);
            var busy = queries.Run(facts, TimeSpan.FromMilliseconds(50), () => throw new Exception("must not start another query"));
            Assert.Equal("焦点查询繁忙", busy.UiaProblem);
        }
        finally { release.Set(); }
    }

    [Fact]
    public void QueryAnswersAndExceptionsAreBoundedAndExplicit()
    {
        var query = new BoundedFocusQuery();
        Assert.Equal("Edit", query.Run(new FocusFacts(), TimeSpan.FromSeconds(2), () => new FocusFacts { ControlType = "Edit" }).ControlType);
        Assert.Equal(nameof(InvalidOperationException), query.Run(new FocusFacts(), TimeSpan.FromSeconds(2),
            () => throw new InvalidOperationException()).UiaProblem);
    }
}
