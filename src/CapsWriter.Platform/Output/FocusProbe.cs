using System.Runtime.InteropServices;
using System.Windows.Automation;
using CapsWriter.Core.Llm;
using static CapsWriter.Platform.Native;

namespace CapsWriter.Platform.Output;

/// <summary>Whether the focused place takes typed text.</summary>
public enum FocusKind
{
    /// <summary>A text box, an editor or a terminal: type as usual.</summary>
    TextField,

    /// <summary>The desktop, the taskbar, a file list, a button or menu, read-only web content: copy instead.</summary>
    NoTextField,

    /// <summary>Custom controls, programs without UI Automation, or the query took too long: type as usual.</summary>
    Unknown,
}

/// <summary>What was found out about the focus; any of it may be missing.</summary>
public sealed record FocusFacts
{
    public SelectionTarget Target { get; init; }
    public string App { get; init; } = "";
    public bool TargetChanged { get; init; }
    public bool OwnershipUncertain { get; init; }
    public bool SelectionReliable { get; init; } = true;
    public string WindowClass { get; init; } = "";
    public bool HasCaret { get; init; }
    public bool InMenu { get; init; }

    /// <summary>UI Automation control type of the focused element without the "ControlType." prefix, e.g. "Edit".</summary>
    public string? ControlType { get; init; }

    /// <summary>ValuePattern.IsReadOnly of the focused element; null when it has no value pattern.</summary>
    public bool? ReadOnly { get; init; }

    public string? ElementClass { get; init; }
    public string? Framework { get; init; }

    /// <summary>Why UI Automation gave nothing (timeout, error); null when it answered.</summary>
    public string? UiaProblem { get; init; }

    /// <summary>
    /// UI Automation was asked and did not answer in time, or could not be asked because earlier queries are still
    /// pending. That says nothing about the focused element, neither that it is the same nor that it changed.
    /// </summary>
    public bool Unanswered => UiaProblem is BoundedFocusQuery.TimedOut or BoundedFocusQuery.Busy;

    /// <summary>The selection UI Automation reports (<see cref="FocusProbe.Inspect"/> only); null when it has none to offer.</summary>
    public string? SelectedText { get; init; }
    public string ElementId { get; init; } = "";
    public ChatIdentity? ChatIdentity { get; init; }
}

public sealed record FocusResult(FocusKind Kind, string Reason, FocusFacts Facts)
{
    public override string ToString()
    {
        var f = Facts;
        var parts = new List<string> { $"{Kind}（{Reason}）", $"window={f.WindowClass}" };
        if (f.HasCaret)
            parts.Add("caret");
        if (f.InMenu)
            parts.Add("menu");
        if (f.ControlType is not null)
            parts.Add($"uia={f.ControlType}" + (f.ReadOnly is { } ro ? (ro ? " readonly" : " editable") : "") +
                      (string.IsNullOrEmpty(f.ElementClass) ? "" : $" class={f.ElementClass}") +
                      (string.IsNullOrEmpty(f.Framework) ? "" : $" framework={f.Framework}"));
        if (f.UiaProblem is not null)
            parts.Add("uia: " + f.UiaProblem);
        return string.Join(", ", parts);
    }
}

/// <summary>
/// Decides whether a dictation result can be typed where the focus is: the foreground window's class, the system
/// caret, and the focused UI Automation element. Only clear cases count as "no text field"; anything uncertain is
/// typed as before.
/// </summary>
public static class FocusProbe
{
    private static readonly BoundedFocusQuery Queries = new();
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> DesktopClasses = new(StringComparer.Ordinal) { "Progman", "WorkerW" };

    private static readonly HashSet<string> TaskbarClasses = new(StringComparer.Ordinal) { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    private static readonly HashSet<string> TerminalClasses = new(StringComparer.Ordinal)
    {
        "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "mintty", "PuTTY", "VirtualConsoleClass", "org.wezfurlong.wezterm", "Alacritty",
    };

    /// <summary>Longest selection read through UI Automation (terminals only; elsewhere the selection is copied).</summary>
    public const int MaxSelectionChars = 20000;

    /// <summary>
    /// A terminal, where Ctrl+C would stop the running program: a console window, or the xterm.js input of an Electron
    /// terminal (Wave, the terminal panel of VS Code and Cursor), which UI Automation names "xterm-helper-textarea".
    /// </summary>
    public static bool IsTerminal(FocusFacts facts) =>
        TerminalClasses.Contains(facts.WindowClass) || facts.ElementClass?.Contains("xterm", StringComparison.OrdinalIgnoreCase) == true;

    private static readonly HashSet<string> TerminalApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal.exe", "OpenConsole.exe", "conhost.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "Wave.exe", "wezterm-gui.exe",
        "Tabby.exe", "Hyper.exe", "alacritty.exe", "mintty.exe", "putty.exe", "kitty.exe", "ConEmu.exe", "ConEmu64.exe", "MobaXterm.exe",
        "Termius.exe", "SecureCRT.exe", "Xshell.exe", "WindTerm.exe",
    };

    /// <summary>Programs that are terminals as a whole, whatever UI Automation says.</summary>
    public static bool IsTerminalApp(string app) => TerminalApps.Contains(app);

    private static readonly HashSet<string> TerminalPanelApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Code.exe", "Code - Insiders.exe", "Cursor.exe", "Windsurf.exe", "VSCodium.exe", "Trae.exe",
    };

    /// <summary>Editors with a terminal panel: only UI Automation tells whether the focus is in it.</summary>
    public static bool HasTerminalPanel(string app) => TerminalPanelApps.Contains(app);

    /// <summary>Focused controls that never take text: typed letters would act as shortcuts or select items.</summary>
    private static readonly HashSet<string> NonTextControls = new(StringComparer.Ordinal)
    {
        "Button", "SplitButton", "CheckBox", "RadioButton", "Hyperlink", "Menu", "MenuBar", "MenuItem",
        "List", "ListItem", "Tree", "TreeItem", "DataGrid", "DataItem", "Table", "Header", "HeaderItem",
        "Tab", "TabItem", "ToolBar", "TitleBar", "ScrollBar", "Slider", "Thumb", "StatusBar", "ProgressBar",
        "Image", "Text", "Calendar", "Separator",
    };

    /// <summary>The decision, from what was found (pure; unit tested).</summary>
    public static FocusResult Classify(FocusFacts facts)
    {
        FocusResult Result(FocusKind kind, string reason) => new(kind, reason, facts);

        if (facts.TargetChanged)
            return Result(FocusKind.NoTextField, "输入位置变了");
        if (facts.OwnershipUncertain)
            return Result(FocusKind.Unknown, "无法确认输入位置");
        if (TerminalClasses.Contains(facts.WindowClass))
            return Result(FocusKind.TextField, "终端");
        if (facts.ReadOnly == true)
            return Result(FocusKind.NoTextField, "只读内容");
        if (facts.HasCaret)
            return Result(FocusKind.TextField, "有光标");
        if (DesktopClasses.Contains(facts.WindowClass))
            return Result(FocusKind.NoTextField, "桌面");
        if (TaskbarClasses.Contains(facts.WindowClass))
            return Result(FocusKind.NoTextField, "任务栏");
        if (facts.InMenu)
            return Result(FocusKind.NoTextField, "菜单");

        switch (facts.ControlType)
        {
            case null:
                return Result(FocusKind.Unknown, facts.UiaProblem ?? "取不到焦点控件");
            case "Edit":
                return facts.ReadOnly == true ? Result(FocusKind.NoTextField, "只读文本框") : Result(FocusKind.TextField, "文本框");
            case "Document":
                return facts.ReadOnly switch
                {
                    false => Result(FocusKind.TextField, "可编辑文档"),
                    true => Result(FocusKind.NoTextField, "只读内容"),
                    null => Result(FocusKind.Unknown, "文档"),
                };
            case "ComboBox":
                return facts.ReadOnly == false ? Result(FocusKind.TextField, "可输入的下拉框") : Result(FocusKind.Unknown, "未确认下拉框是否可输入");
            default:
                return NonTextControls.Contains(facts.ControlType)
                    ? Result(FocusKind.NoTextField, facts.ControlType)
                    : Result(FocusKind.Unknown, facts.ControlType);
        }
    }

    /// <summary>Looks at the current focus; never takes much longer than <paramref name="timeout"/>.</summary>
    public static FocusResult Probe(TimeSpan? timeout = null)
    {
        var facts = WindowFacts();
        var quick = Classify(facts);
        // A caret alone cannot identify a DOM editor or prove a document writable.
        return TerminalClasses.Contains(facts.WindowClass) || quick.Kind == FocusKind.NoTextField && !facts.HasCaret
            ? quick : Classify(QueryAutomation(facts, timeout ?? DefaultTimeout, readSelection: false));
    }

    /// <summary>
    /// For an edit instruction: always asks UI Automation, so a terminal is recognized even where the window class does
    /// not tell (Electron terminals have a caret), and reads the selection it reports.
    /// </summary>
    public static FocusResult Inspect(TimeSpan? timeout = null) =>
        Classify(QueryAutomation(WindowFacts(), timeout ?? TimeSpan.FromMilliseconds(800), readSelection: true));

    /// <summary>Window relationships only: never reads accessible names, values, selections or document text.</summary>
    public static IReadOnlyList<string> Topology()
    {
        var facts = WindowFacts();
        string[]? answer = null;
        var sampled = Queries.Run(facts, TimeSpan.FromSeconds(2), () =>
        {
            GetWindowThreadProcessId(facts.Target.Window, out var foregroundProcess);
            var rows = new List<string>
            {
                $"foreground=0x{facts.Target.Window:X} control=0x{facts.Target.Control:X} root=0x{GetAncestor(facts.Target.Window, 2):X} " +
                $"rootOwner=0x{GetAncestor(facts.Target.Window, 3):X} process={foregroundProcess}",
            };
            var element = AutomationElement.FocusedElement;
            for (int depth = 0; element is not null && depth < FocusWindowOwnership.MaxAncestorDepth; depth++, element = TreeWalker.RawViewWalker.GetParent(element))
            {
                var current = element.Current;
                var window = (nint)current.NativeWindowHandle;
                GetWindowThreadProcessId(window, out var nativeProcess);
                rows.Add($"{depth}: type={current.ControlType.ProgrammaticName} class={current.ClassName} framework={current.FrameworkId} " +
                    $"window=0x{window:X} root=0x{GetAncestor(window, 2):X} rootOwner=0x{GetAncestor(window, 3):X} " +
                    $"providerProcess={current.ProcessId} nativeProcess={nativeProcess} child={IsChild(facts.Target.Window, window)}");
            }
            rows.Add($"targetStable={SelectionAccess.SameTarget(facts.Target, Desktop.Instance.Target())}");
            answer = rows.ToArray();
            return facts;
        });
        return sampled.UiaProblem is null ? answer ?? [] : ["topology: " + sampled.UiaProblem];
    }

    private static FocusFacts WindowFacts()
    {
        var window = GetForegroundWindow();
        var facts = new FocusFacts { WindowClass = ClassName(window), Target = new SelectionTarget(window), App = ForegroundApp.ProcessName() };
        uint thread = window == 0 ? 0 : GetWindowThreadProcessId(window, out _);
        if (thread != 0)
        {
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (GetGUIThreadInfo(thread, ref info))
                facts = facts with { Target = new SelectionTarget(window, info.hwndFocus), HasCaret = info.hwndCaret != 0, InMenu = (info.flags & (GUI_INMENUMODE | GUI_POPUPMENUMODE)) != 0 };
        }
        return facts;
    }

    private static string? Selection(AutomationElement element)
    {
        if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern))
            return null;
        var textPattern = (TextPattern)pattern;
        if (textPattern.SupportedTextSelection == SupportedTextSelection.None)
            return null;
        var text = string.Concat(textPattern.GetSelection().Select(r => r.GetText(MaxSelectionChars)));
        return text.Length > MaxSelectionChars ? text[..MaxSelectionChars] : text;
    }

    /// <summary>Asks UI Automation on its own thread: a hung program must not hold up the dictation.</summary>
    private static FocusFacts QueryAutomation(FocusFacts facts, TimeSpan timeout, bool readSelection) =>
        Queries.Run(facts, timeout, () => ReadStableAutomation(facts, () =>
        {
            var element = AutomationElement.FocusedElement;
            return element is null ? null : new AutomationFocusNode(element);
        }, Desktop.Instance.Target, readSelection));

    internal static FocusFacts ReadStableAutomation(FocusFacts facts, Func<IFocusNode?> focused,
        Func<SelectionTarget> target, bool readSelection, Action? pause = null)
    {
        var answer = ReadAutomation(facts, focused(), readSelection);
        if (!SelectionAccess.SameTarget(facts.Target, target()))
            return facts with { TargetChanged = true, UiaProblem = "查询期间输入位置变了" };
        if (answer.TargetChanged || answer.OwnershipUncertain ||
            readSelection && FocusEvidence.IsUnresolvedChromiumContainer(answer))
        {
            // Chromium may briefly expose its host container or an old fragment before the focused editor.
            (pause ?? (() => Thread.Sleep(25)))();
            if (!SelectionAccess.SameTarget(facts.Target, target()))
                return facts with { TargetChanged = true, UiaProblem = "查询期间输入位置变了" };
            answer = ReadAutomation(facts, focused(), readSelection);
        }
        return SelectionAccess.SameTarget(facts.Target, target()) ? answer :
            facts with { TargetChanged = true, UiaProblem = "查询期间输入位置变了" };
    }

    internal static FocusFacts ReadAutomation(FocusFacts facts, IFocusNode? node, bool readSelection)
    {
        if (node is null)
            return facts with { UiaProblem = "没有焦点控件" };
        var membership = node.Membership(facts.Target);
        if (membership != FocusWindowMembership.Related)
            return membership == FocusWindowMembership.Unrelated
                ? facts with { TargetChanged = true, UiaProblem = "焦点控件与前台窗口不一致" }
                : facts with { OwnershipUncertain = true, UiaProblem = "无法确认焦点控件归属" };
        var leaf = node.Read(facts, readSelection);
        if (!FocusEvidence.CanUseEditorAncestor(leaf))
            return leaf;
        for (int depth = 0; depth < 8; depth++)
        {
            node = node.Parent;
            if (node is null || node.Membership(facts.Target) != FocusWindowMembership.Related)
                break;
            var parent = node.Read(facts, readSelection);
            if (IsTerminal(parent))
                return parent;
            if (FocusEvidence.IsEditor(parent))
                return parent;
            if (!FocusEvidence.CanUseEditorAncestor(parent))
                break;
        }
        return leaf;
    }

    internal interface IFocusNode
    {
        bool BelongsTo(SelectionTarget target);
        FocusWindowMembership Membership(SelectionTarget target) => BelongsTo(target)
            ? FocusWindowMembership.Related : FocusWindowMembership.Unrelated;
        FocusFacts Read(FocusFacts basis, bool readSelection);
        IFocusNode? Parent { get; }
    }

    private sealed class AutomationFocusNode(AutomationElement element) : IFocusNode
    {
        public IFocusNode? Parent
        {
            get
            {
                try { return TreeWalker.RawViewWalker.GetParent(element) is { } parent ? new AutomationFocusNode(parent) : null; }
                catch (Exception) { return null; }
            }
        }

        public bool BelongsTo(SelectionTarget target) => Membership(target) == FocusWindowMembership.Related;

        public FocusWindowMembership Membership(SelectionTarget target) => FocusWindowOwnership.Resolve(target.Window, NativeAncestors(target.Window));

        private IEnumerable<FocusNativeWindow> NativeAncestors(nint foreground)
        {
            AutomationElement? current = element;
            while (current is not null)
            {
                var window = (nint)current.Current.NativeWindowHandle;
                yield return new FocusNativeWindow(window, GetAncestor(window, 2),
                    window != 0 && IsChild(foreground, window));
                current = TreeWalker.RawViewWalker.GetParent(current);
            }
        }

        public FocusFacts Read(FocusFacts basis, bool readSelection)
        {
            var answer = basis;
            try
            {
                var current = element.Current;
                if (SceneClassifier.MayExposeChatIdentity(basis.App))
                {
                    // AutomationId is control metadata. Do not read the editor's value or the user's message.
                    try { answer = answer with { ChatIdentity = ChatIdentity.FromEvidence(current.AutomationId) }; }
                    catch (Exception) { }
                }
                answer = answer with
                {
                    ControlType = current.ControlType?.ProgrammaticName.Replace("ControlType.", ""),
                    ElementClass = current.ClassName,
                    Framework = current.FrameworkId,
                    SelectionReliable = false,
                };
                bool? readOnly = null;
                try
                {
                    if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
                        readOnly = ((ValuePattern)pattern).Current.IsReadOnly;
                }
                catch (Exception) { }
                if (readOnly is null && element.TryGetCurrentPattern(TextPattern.Pattern, out var textPattern))
                {
                    try
                    {
                        if (((TextPattern)textPattern).DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is bool value)
                            readOnly = value;
                    }
                    catch (Exception) { }
                }
                answer = answer with { ReadOnly = readOnly };
                try { answer = answer with { ElementId = string.Join(".", element.GetRuntimeId()) }; }
                catch (Exception) { }
                if (readSelection)
                {
                    try
                    {
                        answer = answer with { SelectedText = Selection(element) };
                        answer = answer with { SelectionReliable = FocusEvidence.SelectionIsReliable(answer) };
                    }
                    catch (Exception)
                    {
                        // The control went away or refuses the text pattern; what was learned about it still counts.
                    }
                }
            }
            catch (Exception ex)
            {
                answer = answer with { UiaProblem = ex.GetType().Name };
            }
            return answer;
        }
    }
}

internal static class FocusEvidence
{
    public static bool IsEditor(FocusFacts facts) => facts.ControlType is "Edit" or "Document" ||
        facts.ControlType == "ComboBox" && facts.ReadOnly == false;

    public static bool CanUseEditorAncestor(FocusFacts facts) => !FocusProbe.IsTerminal(facts) &&
        facts.ReadOnly != true && facts.ControlType is "Text" or "Pane" or "Custom" or "Group";

    public static bool IsUnresolvedChromiumContainer(FocusFacts facts) =>
        string.Equals(facts.Framework, "Chrome", StringComparison.OrdinalIgnoreCase) && facts.UiaProblem is null &&
        !facts.TargetChanged && !facts.OwnershipUncertain && !FocusProbe.IsTerminalApp(facts.App) &&
        CanUseEditorAncestor(facts) && !facts.SelectionReliable && string.IsNullOrEmpty(facts.SelectedText);

    public static bool SelectionIsReliable(FocusFacts facts)
    {
        if (facts.SelectedText is null)
            return false;
        if (FocusProbe.IsTerminal(facts))
            return true;
        if (!IsEditor(facts))
            return false;
        // Chromium EditContext exposes an empty UIA range even while its editor has selected text.
        return facts.SelectedText.Length > 0 ||
            facts.ElementClass?.Contains("native-edit-context", StringComparison.OrdinalIgnoreCase) != true;
    }

    public static bool UseAlternativeClipboardShortcut(FocusFacts facts) =>
        facts.ControlType == "Edit" && facts.ReadOnly == false && facts.UiaProblem is null && !facts.TargetChanged &&
        !FocusProbe.IsTerminal(facts) && facts.ElementClass?.Contains("native-edit-context", StringComparison.OrdinalIgnoreCase) == true;
}

internal enum FocusWindowMembership
{
    Unknown,
    Related,
    Unrelated,
}

internal static class FocusWindowOwnership
{
    public const int MaxAncestorDepth = 256;

    public static FocusWindowMembership Resolve(nint foreground, IEnumerable<FocusNativeWindow> ancestors)
    {
        if (foreground == 0)
            return FocusWindowMembership.Unknown;
        using var iterator = ancestors.GetEnumerator();
        for (int depth = 0; depth < MaxAncestorDepth && iterator.MoveNext(); depth++)
        {
            var window = iterator.Current;
            if (window.Window != 0)
                return Classify(foreground, window.Window, window.Root, window.NativeChild);
        }
        return FocusWindowMembership.Unknown;
    }

    public static FocusWindowMembership Classify(nint foreground, nint window, nint root, bool nativeChild)
    {
        if (foreground == 0 || window == 0)
            return FocusWindowMembership.Unknown;
        return window == foreground || root == foreground || nativeChild
            ? FocusWindowMembership.Related : FocusWindowMembership.Unrelated;
    }
}

internal readonly record struct FocusNativeWindow(nint Window, nint Root, bool NativeChild);

/// <summary>Timed-out COM calls may never return; never grow an unbounded collection of abandoned threads.</summary>
internal sealed class BoundedFocusQuery(int concurrency = 2)
{
    public const string TimedOut = "查询超时";
    public const string Busy = "焦点查询繁忙";

    private readonly SemaphoreSlim _slots = new(concurrency, concurrency);

    public FocusFacts Run(FocusFacts facts, TimeSpan timeout, Func<FocusFacts> query)
    {
        if (!_slots.Wait(0))
            return facts with { UiaProblem = Busy };
        FocusFacts? answer = null;
        var thread = new Thread(() =>
        {
            try { answer = query(); }
            catch (Exception ex) { answer = facts with { UiaProblem = ex.GetType().Name }; }
            finally { _slots.Release(); }
        }) { IsBackground = true, Name = "FocusProbe" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return thread.Join(timeout) ? answer! : facts with { UiaProblem = TimedOut };
    }
}
