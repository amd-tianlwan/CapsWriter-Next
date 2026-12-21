using System.Diagnostics;
using System.Windows.Automation;
using CapsWriter.Core.Config;

namespace CapsWriter.UiTests;

/// <summary>
/// Every switch, list and button of the settings window, checked against config.json; settings the window no longer
/// shows must stay exactly as they were.
/// </summary>
public sealed class SettingsWindowTests
{
    [Fact]
    public void CapsuleLayoutsRemainFixedAcrossScalesAndContrastingBackgrounds()
    {
        var home = SettingsApp.NewHome();
        try
        {
            var folder = Path.Combine(home, "capsules");
            var start = new ProcessStartInfo(SettingsApp.ExePath, $"--capsule-check \"{folder}\"") { UseShellExecute = false };
            start.Environment["CAPSWRITER_HOME"] = home;
            using var process = Process.Start(start)!;
            Assert.True(process.WaitForExit(60_000), "the capsule layout check did not finish");
            var error = Path.Combine(folder, "capsule-error.txt");
            Assert.False(File.Exists(error), File.Exists(error) ? File.ReadAllText(error) : "");
            var report = File.ReadAllLines(Path.Combine(folder, "capsule-layout.txt"));
            foreach (string theme in new[] { "Light", "Dark" })
            foreach (string scale in new[] { "1", "1.25", "1.5", "2" })
            foreach (string position in new[] { "False", "True" })
                Assert.Contains(report, line => line.StartsWith($"{theme}; scale={scale}; bottom={position}; fixed-layout=True;"));
            foreach (string name in new[] { "Light-1.25-bottom-Done-black", "Dark-2-top-Copied-white", "Light-1-top-Recording-pattern" })
                Assert.True(new FileInfo(Path.Combine(folder, name + ".png")).Length > 1000);
        }
        finally { Directory.Delete(home, true); }
    }

    /// <summary>The parts of the settings no page edits.</summary>
    private static void HiddenSettingsUnchanged(AppConfig before, AppConfig after)
    {
        Assert.Equal(SettingsApp.Json(before.Hotwords), SettingsApp.Json(after.Hotwords));
        Assert.Equal(SettingsApp.Json(before.Output), SettingsApp.Json(after.Output));
        Assert.Equal(SettingsApp.Json(before.Advanced), SettingsApp.Json(after.Advanced));
        Assert.Equal(SettingsApp.Json(before.FileTranscription), SettingsApp.Json(after.FileTranscription));
        Assert.Equal(SettingsApp.Json(before.Retention), SettingsApp.Json(after.Retention));
        Assert.Equal(
            (before.Recognition.Language, before.Recognition.Context, before.Recognition.ConvertNumbers, before.Recognition.ContextMinSeconds, before.Recognition.ModelDirectory),
            (after.Recognition.Language, after.Recognition.Context, after.Recognition.ConvertNumbers, after.Recognition.ContextMinSeconds, after.Recognition.ModelDirectory));
        Assert.Equal(
            (before.Llm.Provider, before.Llm.BaseUrl, before.Llm.Model, before.Llm.LearnModel, before.Llm.MinChars, before.Llm.FirstTokenSeconds, before.Llm.HistoryPreload),
            (after.Llm.Provider, after.Llm.BaseUrl, after.Llm.Model, after.Llm.LearnModel, after.Llm.MinChars, after.Llm.FirstTokenSeconds, after.Llm.HistoryPreload));
        Assert.Equal((before.Hotkeys.ThresholdSeconds, before.Hotkeys.StopKey), (after.Hotkeys.ThresholdSeconds, after.Hotkeys.StopKey));
        Assert.Equal((before.General.TraditionalConvert, before.General.AudioNameLength), (after.General.TraditionalConvert, after.General.AudioNameLength));
    }

    [Fact]
    public void VoicePageChangesOnlyWhatItShows()
    {
        using var app = new SettingsApp();
        var before = app.Config;
        app.Tab("语音输入");

        Assert.Equal("单击开始，再单击结束", app.Selected("说话方式"));
        app.Choose("说话方式", "按住说话");
        var saved = app.Saved(c => SettingsEdits.PrimaryBinding(c.Hotkeys)!.Mode == HotkeyMode.Hold, "说话方式 = 按住说话");
        Assert.Equal(("alt_gr", true), (saved.Hotkeys.Bindings[0].Key, saved.Hotkeys.Bindings[0].Suppress));
        Assert.Equal(HotkeyMode.Hold, saved.Hotkeys.Bindings.Single(b => b.Key == "x2").Mode);
        Assert.DoesNotContain(saved.Hotkeys.Bindings, b => b.Action == HotkeyAction.Edit);
        Assert.True(app.IsOn("鼠标侧键也能语音输入"));
        Assert.Equal("按住说话", app.Selected("鼠标侧键说话方式"));
        app.Choose("鼠标侧键说话方式", "单击开始，再单击结束");
        saved = app.Saved(c => SettingsEdits.MouseBinding(c.Hotkeys)!.Mode == HotkeyMode.Toggle, "鼠标侧键单击切换");
        Assert.Equal(HotkeyMode.Hold, SettingsEdits.PrimaryBinding(saved.Hotkeys)!.Mode);
        app.Toggle("鼠标侧键也能语音输入");
        saved = app.Saved(c => !SettingsEdits.MouseButtonOn(c.Hotkeys), "鼠标侧键关闭");
        Assert.Equal(2, saved.Hotkeys.Bindings.Count);
        Assert.False(app.Find("鼠标侧键说话方式", ControlType.ComboBox).Current.IsEnabled);
        Assert.Equal("单击开始，再单击结束", app.Selected("鼠标侧键说话方式"));
        app.Toggle("鼠标侧键也能语音输入");
        saved = app.Saved(c => SettingsEdits.MouseButtonOn(c.Hotkeys), "鼠标侧键打开");
        Assert.True(app.Find("鼠标侧键说话方式", ControlType.ComboBox).Current.IsEnabled);
        Assert.Equal(HotkeyMode.Toggle, SettingsEdits.MouseBinding(saved.Hotkeys)!.Mode);
        Assert.False(app.Exists("更换修改快捷键", ControlType.Button));
        Assert.False(app.Exists("用语音修改选中的文字", ControlType.CheckBox));

        app.Choose("指示框位置", "屏幕上方");
        app.Saved(c => c.General.IndicatorPosition == IndicatorPosition.TopCenter, "指示框在屏幕上方");

        app.Toggle("启用 AI 润色");
        app.Saved(c => !c.Llm.Enabled, "AI 润色关闭");
        Assert.NotNull(app.Find("API key", ControlType.Edit));
        app.Toggle("启用 AI 润色");
        app.Saved(c => c.Llm.Enabled, "AI 润色打开");

        Assert.StartsWith("跟随系统默认", app.Selected("麦克风"));
        HiddenSettingsUnchanged(before, app.Config);
        app.Toggle("鼠标侧键也能语音输入");
        app.Saved(c => !SettingsEdits.MouseButtonOn(c.Hotkeys), "关闭侧键后重启设置窗口");
        Assert.Empty(app.Close());
        using var reopened = new SettingsApp(app.Home);
        Assert.False(reopened.IsOn("鼠标侧键也能语音输入"));
        Assert.False(reopened.Find("鼠标侧键说话方式", ControlType.ComboBox).Current.IsEnabled);
        Assert.Equal("单击开始，再单击结束", reopened.Selected("鼠标侧键说话方式"));
        reopened.Toggle("鼠标侧键也能语音输入");
        reopened.Saved(c => SettingsEdits.MouseButtonOn(c.Hotkeys), "重启后重新启用侧键");
        Assert.Equal("单击开始，再单击结束", reopened.Selected("鼠标侧键说话方式"));
        Assert.Equal("按住说话", reopened.Selected("说话方式"));
        Assert.Empty(reopened.Close());
    }

    [Fact]
    public void ChatContactsShowWhatWasJudgedAndTheUsersChoiceWinsUntilTakenBack()
    {
        const string liu = "Lin, Ji (Demo-Team)";
        using var app = new SettingsApp();
        var before = app.Config;
        app.Tab("语音输入");

        // Latest chat first: judged from its messages, a group by its name, a chat with too few messages.
        app.Find("称呼“吉哥” · 自动判断：经常向对方汇报进展，并请对方决定机器和排期（看了 6 条消息）", ControlType.Text);
        app.Find("按名字看是群聊", ControlType.Text);
        app.Find("消息还少（1 条），先按同事", ControlType.Text);
        Assert.False(app.Exists("聊天对象", ControlType.ComboBox));

        app.Click("修改 " + liu);
        Assert.Equal("领导", app.Selected("关系"));
        app.Choose("关系", "同事");
        app.SetText("平时的称呼", "老林");
        app.Click("保存");
        var saved = app.Saved(c => c.Chat.Contacts.Count == 1, "聊天对象改成了同事");
        Assert.Equal((liu, ChatRelation.Colleague, "老林"), (saved.Chat.Contacts[0].Chat, saved.Chat.Contacts[0].Relation, saved.Chat.Contacts[0].Address));
        // What was judged stays underneath.
        Assert.Equal(SettingsApp.Json(before.Chat.Learned), SettingsApp.Json(saved.Chat.Learned));
        app.Find("称呼“老林” · 你改过", ControlType.Text);

        app.Click("修改 " + liu);
        Assert.Equal("同事", app.Selected("关系"));
        app.Click("恢复自动判断");
        saved = app.Saved(c => c.Chat.Contacts.Count == 0, "恢复自动判断");
        Assert.Equal(SettingsApp.Json(before.Chat.Learned), SettingsApp.Json(saved.Chat.Learned));
        app.Find("称呼“吉哥” · 自动判断：经常向对方汇报进展，并请对方决定机器和排期（看了 6 条消息）", ControlType.Text);

        // Without a key nothing is sent, and the page says why.
        app.Click("重新判断聊天对象");
        app.Find("判断聊天对象要用 AI 润色的服务，请先在上面填写 API key", ControlType.Text);
        HiddenSettingsUnchanged(before, app.Config);
        Assert.Empty(app.Close());
    }

    [Fact]
    public void DisabledMouseModeSurvivesClosingAndReopeningSettings()
    {
        using var app = new SettingsApp();
        app.Choose("鼠标侧键说话方式", "单击开始，再单击结束");
        app.Saved(c => SettingsEdits.MouseBinding(c.Hotkeys)!.Mode == HotkeyMode.Toggle, "侧键切换模式");
        app.Toggle("鼠标侧键也能语音输入");
        app.Saved(c => !SettingsEdits.MouseButtonOn(c.Hotkeys), "关闭侧键");
        Assert.Empty(app.Close());
        using var reopened = new SettingsApp(app.Home);
        Assert.Equal("单击开始，再单击结束", reopened.Selected("鼠标侧键说话方式"));
        Assert.False(reopened.Find("鼠标侧键说话方式", ControlType.ComboBox).Current.IsEnabled);
        Assert.Empty(reopened.Close());
    }

    [Fact]
    public void MicrophoneTestStopsWhenLeavingTheVoicePage()
    {
        using var app = new SettingsApp();
        string before = SettingsApp.Json(app.Config);
        app.Tab("语音输入");
        app.Click("测试");
        Assert.False(app.Find("停止", ControlType.Button).Current.IsOffscreen);
        Assert.True(app.Exists("麦克风音量", ControlType.ProgressBar));
        app.Tab("词典");
        app.Tab("语音输入");
        Assert.False(app.Find("测试", ControlType.Button).Current.IsOffscreen);
        Assert.False(app.Exists("停止", ControlType.Button));
        Assert.False(app.Exists("麦克风音量", ControlType.ProgressBar));
        Assert.Equal(before, SettingsApp.Json(app.Config));
        Assert.Empty(app.Close());
    }

    [Fact]
    public void VoiceScratchKeepsTextAcrossTabsAndClearsWithoutSavingSettings()
    {
        using var app = new SettingsApp();
        string before = SettingsApp.Json(app.Config);
        const string scratchName = "语音输入试写框";
        const string sample = "这是临时试写内容，切换页面后仍应保留。";
        app.Tab("语音输入");
        Assert.True(app.Exists(scratchName, ControlType.Edit));
        app.SetText(scratchName, sample);
        app.Tab("词典");
        app.Tab("语音输入");
        var scratch = app.Find(scratchName, ControlType.Edit);
        Assert.False(scratch.Current.IsOffscreen);
        var value = (ValuePattern)scratch.GetCurrentPattern(ValuePattern.Pattern);
        Assert.Equal(sample, value.Current.Value);
        app.Click("清空试写");
        SettingsApp.WaitFor(() => value.Current.Value.Length == 0 ? scratch : null, "the scratch text to clear");
        Assert.Empty(app.Close());
        Assert.Equal(before, SettingsApp.Json(app.Config));
    }

    [Fact]
    public void DictionaryAddsDeletesAndUndoes()
    {
        using var app = new SettingsApp();
        var before = app.Config;
        app.Tab("词典");

        app.SetText("新词条", "测试词条 UI");
        app.Click("添加");
        var saved = app.Saved(c => c.Glossary.Entries.Count == before.Glossary.Entries.Count + 1, "添加了一条");
        Assert.Equal("测试词条 UI", saved.Glossary.Entries[0].Names[0]);

        // The same term again is refused.
        app.SetText("新词条", "测试词条 ui");
        app.Click("添加");
        Thread.Sleep(900);
        Assert.Equal(before.Glossary.Entries.Count + 1, app.Config.Glossary.Entries.Count);

        app.Click("删除 测试词条 UI");
        app.Saved(c => c.Glossary.Entries.Count == before.Glossary.Entries.Count, "删除了");
        app.Click("撤销");
        saved = app.Saved(c => c.Glossary.Entries.Count == before.Glossary.Entries.Count + 1, "撤销删除");
        Assert.Equal("测试词条 UI", saved.Glossary.Entries[0].Names[0]);

        // Deleting a learned term leaves the dictionary alone.
        var learned = before.Glossary.Learned[0].Names[0];
        app.Click("删除 " + string.Join(" / ", before.Glossary.Learned[0].Names));
        saved = app.Saved(c => c.Glossary.Learned.Count == before.Glossary.Learned.Count - 1, "删除自动学习的词");
        Assert.DoesNotContain(saved.Glossary.Learned, e => e.Names[0] == learned);
        Assert.Equal(before.Glossary.Entries.Count + 1, saved.Glossary.Entries.Count);

        Assert.Equal(SettingsApp.Json(before.Glossary.Entries), SettingsApp.Json(saved.Glossary.Entries.Skip(1).ToList()));
        HiddenSettingsUnchanged(before, saved);
        Assert.Empty(app.Close());
    }

    [Fact]
    public void GeneralAndHistoryPages()
    {
        using var app = new SettingsApp();
        var before = app.Config;

        app.Tab("通用");
        app.Choose("外观", "深色");
        app.Saved(c => c.General.Theme == AppTheme.Dark, "外观 = 深色");
        app.Toggle("显卡加速");
        app.Saved(c => !c.Recognition.UseDirectML && !c.Recognition.UseGpuDecoder, "显卡加速关闭");
        app.Toggle("开机自动启动");
        app.Saved(c => !c.General.AutoStart, "开机自动启动关闭");

        app.Tab("语音记录");
        Assert.True(app.Exists("复制 09:22 的结果", ControlType.Button));
        app.Toggle("保存录音和日记");
        app.Saved(c => !c.General.SaveAudio, "不保存录音");

        app.Tab("文件转录");
        Assert.True(app.Exists("选择文件", ControlType.Button));

        HiddenSettingsUnchanged(before, app.Config);
        Assert.Empty(app.Close());
    }

    /// <summary>
    /// Opening the settings window re-applies the theme; the indicator once got a native backdrop from that, which shows
    /// as a solid light box around the capsule.
    /// </summary>
    [Fact]
    public void OverlaysStaySeeThroughWhenTheThemeIsApplied()
    {
        var home = SettingsApp.NewHome();
        try
        {
            var report = Path.Combine(home, "overlays.txt");
            var start = new ProcessStartInfo(SettingsApp.ExePath, $"--overlay-check \"{report}\"") { UseShellExecute = false };
            start.Environment["CAPSWRITER_HOME"] = home;
            using var process = Process.Start(start)!;
            Assert.True(process.WaitForExit(60_000), "the overlay check did not finish");
            Assert.False(File.Exists(report + ".error.txt"), File.Exists(report + ".error.txt") ? File.ReadAllText(report + ".error.txt") : "");
            var lines = File.ReadAllLines(report);
            Assert.StartsWith("IndicatorWindow: transparent", lines[0]);
            Assert.StartsWith("ToastWindow: transparent", lines[1]);
            const string nativePrefix = "SettingsWindow: system backdrop ";
            const string expectedPrefix = "expected backdrop: ";
            Assert.StartsWith(nativePrefix, lines[2]);
            Assert.StartsWith(expectedPrefix, lines[4]);
            int nativeBackdrop = int.Parse(lines[2][nativePrefix.Length..]);
            int expectedBackdrop = int.Parse(lines[4][expectedPrefix.Length..]);
            var settingsMaterial = Assert.Single(lines, line => line.StartsWith("SettingsWindow: material "))["SettingsWindow: material ".Length..];
            Assert.Contains(settingsMaterial, new[] { "compat-light-blur", "system-acrylic", "opaque" });
            Assert.Equal(settingsMaterial == "system-acrylic" ? 3 : 1, expectedBackdrop);
            if (expectedBackdrop == 3)
            {
                Assert.Equal(3, nativeBackdrop);
            }
            else
            {
                Assert.Equal(1, expectedBackdrop);
                Assert.InRange(nativeBackdrop, -1, 1);
            }
            Assert.Contains("layered=True", lines[1]);
            Assert.Contains("noactivate=True", lines[1]);
            var indicatorBacking = Assert.Single(lines, line => line.StartsWith("IndicatorBacking:"));
            Assert.Contains("valid=True", indicatorBacking);
            if (indicatorBacking.Contains("material=composition-host-backdrop"))
            {
                Assert.Contains("visible=True", indicatorBacking);
                Assert.Contains("aligned=True", indicatorBacking);
                Assert.Contains("noactivate=True", indicatorBacking);
                Assert.Contains("click-through=True", indicatorBacking);
                Assert.Contains("behind-foreground=True", indicatorBacking);
                Assert.Contains("rounded=True", indicatorBacking);
                Assert.Contains("clip=composition-rounded-geometry", indicatorBacking);
                Assert.Contains("alpha=255", indicatorBacking);
                Assert.Contains("visual-opacity=1", indicatorBacking);
                Assert.Contains("expected-visual-opacity=1", indicatorBacking);
            }
            foreach (var appearance in new[] { "opaque", "unsupported", "high-contrast" })
            {
                var material = Assert.Single(lines, line => line.StartsWith($"appearance {appearance}:"));
                Assert.Contains("backdrop=None", material);
                Assert.Contains("reduced=True", material);
                Assert.Contains("canvas-alpha=255", material);
                Assert.Contains("surface-alpha=255", material);
                Assert.Contains("capsule-alpha=255", material);
                Assert.Contains("menu-alpha=255", material);
                Assert.Contains("decorations=0", material);
                var overlays = Assert.Single(lines, line => line.StartsWith($"appearance {appearance} overlays:"));
                Assert.Contains("IndicatorWindow: transparent", overlays);
                Assert.Contains("ToastWindow: transparent", overlays);
                var fallbackBacking = Assert.Single(lines, line => line.StartsWith($"appearance {appearance} backing:"));
                Assert.Contains("material=tinted-fallback", fallbackBacking);
                Assert.Contains("visible=False", fallbackBacking);
                Assert.Contains("valid=True", fallbackBacking);
                Assert.True(new FileInfo(Path.Combine(home, $"appearance-{appearance}.png")).Length > 1000);
                if (appearance == "high-contrast")
                {
                    var fields = material[(material.IndexOf(':') + 1)..].Split(';').Select(part => part.Trim().Split('=', 2))
                        .ToDictionary(pair => pair[0], pair => pair[1]);
                    Assert.Equal(fields["system-text"], fields["text"]);
                    Assert.Equal(fields["system-text"], fields["overlay-text"]);
                    Assert.Equal(fields["system-selected-text"], fields["selected-text"]);
                    Assert.Equal(fields["system-window"], fields["menu"]);
                }
            }
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public void OpeningAndClosingManyTimesDoesNotLeak()
    {
        var home = SettingsApp.NewHome();
        try
        {
            var csv = Path.Combine(home, "stress.csv");
            var start = new ProcessStartInfo(SettingsApp.ExePath, $"--ui-stress \"{csv}\" 20") { UseShellExecute = false };
            start.Environment["CAPSWRITER_HOME"] = home;
            using var process = Process.Start(start)!;
            Assert.True(process.WaitForExit(240_000), "the stress run did not finish");
            Assert.False(File.Exists(csv + ".error.txt"), File.Exists(csv + ".error.txt") ? File.ReadAllText(csv + ".error.txt") : "");

            var lines = File.ReadAllLines(csv);
            Assert.Equal("# binding errors: 0", lines[^1]);
            var rounds = lines.Skip(1).Where(l => !l.StartsWith('#')).Select(l => l.Split(',').Select(long.Parse).ToArray()).ToList();
            Assert.Equal(20, rounds.Count);
            long[] early = rounds[4], late = rounds[^1];
            Assert.True(late[1] <= early[1] + 40, $"handles {early[1]} -> {late[1]}");
            Assert.True(late[2] <= early[2] + 10 && late[3] <= early[3] + 10, $"GDI {early[2]} -> {late[2]}, USER {early[3]} -> {late[3]}");
            Assert.True(late[4] <= early[4] + 8 * 1024, $"managed heap {early[4]} KB -> {late[4]} KB");
            Assert.All(rounds, r => Assert.Equal(0, r[6]));
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public void FractionalDpiRenderingKeepsWindowsMenusAndBindingsConsistent()
    {
        var home = SettingsApp.NewHome();
        try
        {
            var folder = Environment.GetEnvironmentVariable("CAPSWRITER_UI_RENDER_DIR") ?? Path.Combine(home, "render");
            var start = new ProcessStartInfo(SettingsApp.ExePath, $"--render-ui \"{folder}\" --render-scale 1.25")
                { UseShellExecute = false };
            start.Environment["CAPSWRITER_HOME"] = home;
            using var process = Process.Start(start)!;
            Assert.True(process.WaitForExit(90_000), "the render did not finish");
            var error = Path.Combine(folder, "render-error.txt");
            Assert.False(File.Exists(error), File.Exists(error) ? File.ReadAllText(error) : "");
            Assert.Empty(File.ReadAllLines(Path.Combine(folder, "binding-errors.txt")));
            var layouts = File.ReadAllLines(Path.Combine(folder, "layout-checks.txt"));
            foreach (string theme in new[] { "light", "dark" })
            {
                foreach (string page in new[] { "voice", "dictionary", "history", "files", "general" })
                foreach (string size in new[] { "default", "minimum" })
                    Assert.Contains(layouts, line => line.StartsWith($"settings-{page}-{theme}-{size}: Passed;")
                        && line.EndsWith("selected-markers=1"));
                foreach (int step in Enumerable.Range(1, 7))
                    Assert.Contains(layouts, line => line.StartsWith($"wizard-{step}-{theme}-default: Passed;"));
                foreach (int step in new[] { 4, 5, 6 })
                    Assert.Contains(layouts, line => line.StartsWith($"wizard-{step}-{theme}-minimum: Passed;"));
                foreach (int step in new[] { 5, 6 })
                foreach (string size in new[] { "default", "minimum" })
                    Assert.Contains(layouts, line => line.StartsWith($"wizard-{step}-{theme}-{size}: Passed;")
                        && line.EndsWith("practice-inputs=1"));
                foreach (string size in new[] { "default", "minimum" })
                    Assert.Contains(layouts, line => line.StartsWith($"settings-voice-{theme}-{size}: Passed;") && line.Contains("; hints=1;"));
                Assert.Contains(layouts, line => line.StartsWith($"wizard-5-{theme}-default: Passed;") && line.Contains("; hints=1;"));
                foreach (string screenshot in new[]
                {
                    $"settings-voice-minimum-{theme}.png", $"settings-dictionary-minimum-{theme}.png",
                    $"settings-history-minimum-{theme}.png", $"settings-files-minimum-{theme}.png", $"settings-general-minimum-{theme}.png",
                    $"wizard-4-minimum-{theme}.png", $"wizard-5-minimum-{theme}.png", $"wizard-6-minimum-{theme}.png",
                })
                    Assert.True(new FileInfo(Path.Combine(folder, screenshot)).Length > 1000, screenshot);
            }
            var dpi = File.ReadAllLines(Path.Combine(folder, "dpi.txt"));
            Assert.Contains(dpi, line => line.StartsWith("tray-light:"));
            Assert.Contains(dpi, line => line.StartsWith("monitor-menu-"));
            Assert.All(dpi, line => Assert.Contains("Matches=True", line));
            Assert.Contains("1.25", File.ReadAllText(Path.Combine(folder, "render-scale.txt")));
            Assert.True(new FileInfo(Path.Combine(folder, "tray-menu-light.png")).Length > 1000);
            Assert.True(new FileInfo(Path.Combine(folder, "tray-menu-dark.png")).Length > 1000);
            foreach (string theme in new[] { "light", "dark" })
            foreach (int scale in new[] { 125, 200 })
                Assert.True(new FileInfo(Path.Combine(folder, $"tray-pattern-{theme}-{scale}.png")).Length > 1000);
            foreach (var firstFrame in new[]
            {
                "settings-voice-light.png", "settings-voice-dark.png", "message-undo-light.png", "message-undo-dark.png",
                "wizard-1-light.png", "wizard-1-dark.png",
            })
            {
                using var stream = File.OpenRead(Path.Combine(folder, firstFrame));
                var frame = System.Windows.Media.Imaging.BitmapFrame.Create(stream,
                    System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                Assert.True(frame.PixelWidth >= 1000 && frame.PixelHeight >= 800,
                    $"{firstFrame} was rendered without its window layout: {frame.PixelWidth} x {frame.PixelHeight}");
            }
        }
        finally { Directory.Delete(home, true); }
    }
}
