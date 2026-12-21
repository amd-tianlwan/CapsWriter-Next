using CapsWriter.Core.Config;
using CapsWriter.Platform.Output;
using CapsWriter.Platform.Practice;

namespace CapsWriter.Tests;

public sealed class PracticeDocumentTests
{
    [Fact]
    public async Task OutputAndCopyRemainInMemoryAndCancellationPreventsFurtherChanges()
    {
        var document = new PracticeDocument();
        document.SetText("前后");
        document.Select(1, 0);
        var output = new PracticeTextOutput(document);
        output.Begin();
        await output.TypeAsync("中");
        await output.PasteAsync("间", true);
        await output.OutputAsync("文", new OutputSettings(), "ignored");
        Assert.Equal("前中间文后", document.Text);
        await output.CopyAsync("保留的回答");
        Assert.Equal("保留的回答", output.ResultText);
        Assert.Equal("前中间文后", document.Text);
        output.Cancel();
        await output.TypeAsync("迟到结果");
        await output.CopyAsync("迟到回答");
        Assert.Equal("保留的回答", output.ResultText);
        Assert.Equal("前中间文后", document.Text);
    }

    [Fact]
    public async Task MovingTheSelectionAwayAndBackInvalidatesTheCapturedEdit()
    {
        var document = new PracticeDocument();
        document.SetText("before source after");
        document.Select(7, 6);
        var output = new PracticeTextOutput(document);
        var selection = output.Begin();
        document.Select(0, 0);
        document.Select(7, 6);
        Assert.Equal(ReplaceOutcome.SelectionChanged, await output.ReplaceSelectionAsync(selection, "result", true));
        Assert.Equal("before source after", document.Text);
        Assert.Equal("result", output.ResultText);
    }

    [Fact]
    public async Task AnEditOnlyReplacesTheCapturedSelection()
    {
        var document = new PracticeDocument();
        document.SetText("before source after");
        document.Select(7, 6);
        var output = new PracticeTextOutput(document);
        var selection = output.Begin();
        Assert.Equal(ReplaceOutcome.Replaced, await output.ReplaceSelectionAsync(selection, "result", false));
        Assert.Equal("before result after", document.Text);
    }

    [Fact]
    public void SelectionBoundsAreCheckedAndIdenticalUiUpdatesKeepTheDocumentVersion()
    {
        var document = new PracticeDocument();
        document.SetText("abc");
        document.Select(0, 3);
        var before = document.Snapshot;
        document.SetText("abc");
        document.Select(0, 3);
        Assert.Equal(before, document.Snapshot);
        Assert.Throws<ArgumentOutOfRangeException>(() => document.Select(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => document.Select(0, 4));
        document.SetText("x");
        Assert.Equal(0, document.SelectionLength);
    }
}
