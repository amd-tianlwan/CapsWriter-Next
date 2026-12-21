using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

/// <summary>Only clear cases count as "no text field"; anything uncertain is typed as before.</summary>
public sealed class FocusProbeTests
{
    private static FocusKind Kind(string window = "Chrome_WidgetWin_1", bool caret = false, bool menu = false, string? control = null,
        bool? readOnly = null, string? problem = null) =>
        FocusProbe.Classify(new FocusFacts
        {
            WindowClass = window,
            HasCaret = caret,
            InMenu = menu,
            ControlType = control,
            ReadOnly = readOnly,
            UiaProblem = problem,
        }).Kind;

    [Theory]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS")]
    [InlineData("ConsoleWindowClass")]
    [InlineData("mintty")]
    public void TerminalsTakeText(string window) => Assert.Equal(FocusKind.TextField, Kind(window, control: "Pane"));

    [Fact]
    public void TheDesktopAndTaskbarDoNot()
    {
        Assert.Equal(FocusKind.NoTextField, Kind("Progman", control: "ListItem"));
        Assert.Equal(FocusKind.NoTextField, Kind("WorkerW"));
        Assert.Equal(FocusKind.NoTextField, Kind("Shell_TrayWnd", control: "Button"));
        Assert.Equal(FocusKind.NoTextField, Kind("Shell_SecondaryTrayWnd"));
    }

    [Fact]
    public void ACaretMeansText()
    {
        // Renaming a file on the desktop: the foreground window is still the desktop.
        Assert.Equal(FocusKind.TextField, Kind("Progman", caret: true));
        Assert.Equal(FocusKind.TextField, Kind("Notepad", caret: true, control: "Document"));
    }

    [Fact]
    public void OpenMenusDoNotTakeText() => Assert.Equal(FocusKind.NoTextField, Kind("#32768", menu: true));

    [Fact]
    public void EditableControlsTakeText()
    {
        Assert.Equal(FocusKind.TextField, Kind(control: "Edit", readOnly: false));
        Assert.Equal(FocusKind.TextField, Kind(control: "Edit"));
        Assert.Equal(FocusKind.TextField, Kind(control: "Document", readOnly: false));
        Assert.Equal(FocusKind.TextField, Kind(control: "ComboBox", readOnly: false));
    }

    [Fact]
    public void ReadOnlyContentListsButtonsAndMenusDoNot()
    {
        Assert.Equal(FocusKind.NoTextField, Kind(control: "Edit", readOnly: true));
        Assert.Equal(FocusKind.NoTextField, Kind(control: "Document", readOnly: true));
        Assert.Equal(FocusKind.Unknown, Kind(control: "ComboBox"));
        foreach (var control in new[] { "Button", "ListItem", "TreeItem", "List", "Tree", "MenuItem", "TabItem", "Hyperlink", "DataItem", "CheckBox" })
            Assert.Equal(FocusKind.NoTextField, Kind("CabinetWClass", control: control));
    }

    [Fact]
    public void CustomControlsAndFailuresAreUnclear()
    {
        Assert.Equal(FocusKind.Unknown, Kind(control: "Pane"));
        Assert.Equal(FocusKind.Unknown, Kind(control: "Custom"));
        Assert.Equal(FocusKind.Unknown, Kind(control: "Group"));
        Assert.Equal(FocusKind.Unknown, Kind(control: "Window"));
        Assert.Equal(FocusKind.Unknown, Kind(control: "Document"));
        Assert.Equal(FocusKind.Unknown, Kind(problem: "查询超时"));
        Assert.Equal(FocusKind.Unknown, Kind(window: ""));
    }

    [Fact]
    public void TheResultExplainsItself()
    {
        var result = FocusProbe.Classify(new FocusFacts { WindowClass = "CabinetWClass", ControlType = "ListItem", ElementClass = "UIItem" });
        Assert.Equal("NoTextField（ListItem）, window=CabinetWClass, uia=ListItem class=UIItem", result.ToString());
    }

}
