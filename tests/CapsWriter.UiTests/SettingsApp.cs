using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using CapsWriter.Core.Config;

namespace CapsWriter.UiTests;

/// <summary>
/// The app started with --settings-only in a scratch data folder (a copy of the user's config without the API key),
/// driven through UI Automation. The real instance and its data are never touched.
/// </summary>
internal sealed class SettingsApp : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private readonly Process _process;
    private bool _closed;

    public string Home { get; }
    public AutomationElement Window { get; }
    public string ConfigPath => Path.Combine(Home, "config.json");

    public static string RepoRoot
    {
        get
        {
            if (Environment.GetEnvironmentVariable("CAPSWRITER_REPO_ROOT") is { Length: > 0 } root)
                return root;
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "CapsWriterNext.slnx")))
                    return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }
    }

    public static string ExePath
    {
        get
        {
            if (Environment.GetEnvironmentVariable("CAPSWRITER_TEST_EXE") is { Length: > 0 } exe)
                return exe;
            var configuration = AppContext.BaseDirectory.Contains(@"\Release\", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
            return Path.Combine(RepoRoot, "src", "CapsWriter.App", "bin", configuration, "net10.0-windows10.0.19041.0", "win-x64", "CapsWriter-Next.exe");
        }
    }

    public static string NewHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "cw-ui-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path.Combine(home, "history"));
        // One chat already judged from its messages, as the app stores it; the test config has no chat section of its own.
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "config.json")),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
        config["chat"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"contacts": [], "learned": [{"chat": "Lin, Ji (Demo-Team)", "relation": "Manager", "address": "吉哥",
              "reason": "经常向对方汇报进展，并请对方决定机器和排期", "messages": 6, "until": "2026-10-29T10:06:00"}]}
            """);
        File.WriteAllText(Path.Combine(home, "config.json"), config.ToJsonString(ConfigStore.JsonOptions), new UTF8Encoding(false));
        static string Chat(string time, string chat, string text) =>
            $$"""{"t": "2026-10-29T{{time}}", "asr": "{{text}}", "out": "{{text}}", "app": "ms-teams.exe", "scene": "Chat", "title": "聊天 | {{chat}}"}""";
        File.WriteAllText(Path.Combine(home, "history", "history-TEST.jsonl"), string.Join("\n",
            """{"t": "2026-10-29T09:15:07", "asr": "你的意思是演示文件没有更新", "out": "你的意思是演示文件没有更新，是吗？", "app": "Cursor.exe"}""",
            """{"t": "2026-10-29T09:22:59", "asr": "计划当前如何进展？", "out": "计划当前进展如何？", "app": "Teams.exe"}""",
            """{"t": "2026-10-29T09:30:00", "asr": "好的", "out": "好的", "app": "Cursor.exe", "p": false}""",
            Chat("10:00:00", "Wu, Zhe", "数据我对过了，没问题。"),
            Chat("10:00:30", "性能组", "大家好，同步一下今天的结果。"),
            Chat("10:01:00", "Lin, Ji (Demo-Team)", "吉哥，同步一下进展：batch 32 那条线跑完了。"),
            Chat("10:02:00", "Lin, Ji (Demo-Team)", "周报我晚上发你。"),
            Chat("10:03:00", "Lin, Ji (Demo-Team)", "吉哥，机器的预约我想再续一周，你看行不行？"),
            Chat("10:04:00", "Lin, Ji (Demo-Team)", "对比实验做完了，结论在报告第二页。"),
            Chat("10:05:00", "Lin, Ji (Demo-Team)", "先做 TP4 还是 TP8，需要你定一下。"),
            Chat("10:06:00", "Lin, Ji (Demo-Team)", "材料我改了一版。")) + "\n", new UTF8Encoding(false));
        return home;
    }

    public SettingsApp(string? home = null)
    {
        Home = home ?? NewHome();
        var start = new ProcessStartInfo(ExePath, "--settings-only") { UseShellExecute = false };
        start.Environment["CAPSWRITER_HOME"] = Home;
        _process = Process.Start(start)!;
        Window = WaitFor(() =>
        {
            if (_process.HasExited)
                throw new InvalidOperationException($"Settings process exited before its navigation was ready: {_process.ExitCode}");
            // A native window may be exposed before WPF attaches its first automation fragment.
            // Reacquire the window on every poll instead of retaining that incomplete provider.
            var window = AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id),
                new PropertyCondition(AutomationElement.NameProperty, "CapsWriter-Next 设置")));
            return window?.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.NameProperty, "语音输入"),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem))) is not null ? window : null;
        }, "the settings window and its navigation", TimeSpan.FromSeconds(30));
    }

    public static T WaitFor<T>(Func<T?> find, string what, TimeSpan? timeout = null) where T : class
    {
        var until = DateTime.UtcNow + (timeout ?? Timeout);
        while (true)
        {
            try
            {
                if (find() is { } found)
                    return found;
            }
            catch (ElementNotAvailableException)
            {
            }
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"{what} did not appear");
            Thread.Sleep(100);
        }
    }

    // ---- reading config.json (written by the app; retried while it is being replaced)

    public AppConfig Config
    {
        get
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), ConfigStore.JsonOptions)!;
                }
                catch (Exception ex) when (attempt < 20 && ex is IOException or JsonException)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }

    /// <summary>Waits until the saved settings satisfy <paramref name="condition"/> (changes are saved after a short pause).</summary>
    public AppConfig Saved(Func<AppConfig, bool> condition, string what)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(6);
        while (true)
        {
            var config = Config;
            if (condition(config))
                return config;
            if (DateTime.UtcNow > until)
                throw new Xunit.Sdk.XunitException($"config.json never showed: {what}");
            Thread.Sleep(100);
        }
    }

    // ---- controls

    public AutomationElement Find(string name, ControlType? type = null, Condition? extra = null)
    {
        Condition condition = new PropertyCondition(AutomationElement.NameProperty, name);
        if (type is not null)
            condition = new AndCondition(condition, new PropertyCondition(AutomationElement.ControlTypeProperty, type));
        if (extra is not null)
            condition = new AndCondition(condition, extra);
        return WaitFor(() => Window.FindFirst(TreeScope.Descendants, condition), $"\"{name}\"");
    }

    public bool Exists(string name, ControlType? type = null)
    {
        Condition condition = new PropertyCondition(AutomationElement.NameProperty, name);
        if (type is not null)
            condition = new AndCondition(condition, new PropertyCondition(AutomationElement.ControlTypeProperty, type));
        return Window.FindFirst(TreeScope.Descendants, condition) is { Current.IsOffscreen: false };
    }

    public void Tab(string name) => ((SelectionItemPattern)Find(name, ControlType.TabItem).GetCurrentPattern(SelectionItemPattern.Pattern)).Select();

    private AutomationElement Switch(string name) =>
        Find(name, extra: new PropertyCondition(AutomationElement.IsTogglePatternAvailableProperty, true));

    public void Toggle(string name) => ((TogglePattern)Switch(name).GetCurrentPattern(TogglePattern.Pattern)).Toggle();

    public bool IsOn(string name) => ((TogglePattern)Switch(name).GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On;

    public void Choose(string comboName, string item)
    {
        var combo = Find(comboName, ControlType.ComboBox);
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        var option = WaitFor(() => combo.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, item)), $"option \"{item}\"");
        ((SelectionItemPattern)option.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
    }

    public string Selected(string comboName)
    {
        var combo = Find(comboName, ControlType.ComboBox);
        var selection = ((SelectionPattern)combo.GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection();
        return selection.Length > 0 ? selection[0].Current.Name : "";
    }

    public void SetText(string name, string text)
    {
        var field = Find(name, ControlType.Edit);
        var value = (ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern);
        value.SetValue(text);
        WaitFor(() => value.Current.Value == text ? field : null, $"\"{name}\" to contain the entered text");
    }

    public void Click(string name) =>
        ((InvokePattern)Find(name, ControlType.Button).GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    // ---- closing

    /// <summary>Closes the window, waits for the exit, and returns the WPF binding errors the app recorded.</summary>
    public List<string> Close()
    {
        _closed = true;
        try
        {
            var close = Find("", ControlType.Button, new PropertyCondition(AutomationElement.AutomationIdProperty, "TitleBarCloseButton"));
            ((InvokePattern)close.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        catch (ElementNotAvailableException)
        {
        }
        if (!_process.WaitForExit(15000))
        {
            _process.Kill();
            throw new Xunit.Sdk.XunitException("the app did not exit after its settings window closed");
        }
        var errors = Path.Combine(Home, "logs", "binding-errors.txt");
        return File.Exists(errors) ? File.ReadAllLines(errors).Where(l => l.Trim().Length > 0).ToList() : ["binding-errors.txt was not written"];
    }

    public void Dispose()
    {
        if (!_closed && !_process.HasExited)
        {
            try
            {
                _process.Kill();
            }
            catch (InvalidOperationException)
            {
            }
        }
        _process.Dispose();
        try
        {
            Directory.Delete(Home, true);
        }
        catch (IOException)
        {
        }
    }

    public static string Json(object? value) => JsonSerializer.Serialize(value, ConfigStore.JsonOptions);
}
