using CapsWriter.Core.Llm;
using static CapsWriter.Platform.Native;

namespace CapsWriter.Platform.Output;

public static class ForegroundApp
{
    /// <summary>Executable name of the foreground window's process, e.g. "WeiXin.exe"; empty when unknown.</summary>
    public static string ProcessName()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0)
            return "";
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
            return "";
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == 0)
            return "";
        try
        {
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            return QueryFullProcessImageNameW(process, 0, buffer, ref size)
                ? Path.GetFileName(new string(buffer, 0, (int)size))
                : "";
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>Title of the foreground window (a chat, an email, a web page); empty when unknown.</summary>
    public static string WindowTitle()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0)
            return "";
        var buffer = new char[512];
        int length = GetWindowTextW(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : "";
    }
}

/// <summary>The scene of a dictation from the foreground program, its title and the focus UI Automation reported.</summary>
public static class SceneProbe
{
    public static DictationScene Of(string app, string title, FocusFacts? facts)
    {
        bool terminal = FocusProbe.IsTerminalApp(app) || facts is not null && FocusProbe.IsTerminal(facts);
        var identity = facts is { TargetChanged: false, OwnershipUncertain: false, UiaProblem: null } ? facts.ChatIdentity : null;
        var focus = new SceneFocus(facts?.ControlType, facts?.ElementClass, facts?.ReadOnly, terminal, identity);
        return SceneClassifier.Classify(app, title, focus);
    }
}
