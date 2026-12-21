using System.Windows.Automation;
using CapsWriter.Core.Llm;

namespace CapsWriter.UiTests;

public sealed class WizardWindowTests
{
    private static AutomationElement Find(AutomationElement window, string name, ControlType? type = null)
    {
        Condition condition = new PropertyCondition(AutomationElement.NameProperty, name);
        if (type is not null)
            condition = new AndCondition(condition, new PropertyCondition(AutomationElement.ControlTypeProperty, type));
        return SettingsApp.WaitFor(() => window.FindFirst(TreeScope.Descendants, condition), name);
    }

    private static void Click(AutomationElement window, string name) =>
        ((InvokePattern)Find(window, name, ControlType.Button).GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    private static void Choose(AutomationElement window, string name, string value)
    {
        var combo = Find(window, name, ControlType.ComboBox);
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        var option = SettingsApp.WaitFor(() => combo.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, value)), value);
        ((SelectionItemPattern)option.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
    }

    private static AutomationElement? FindDialog(SettingsApp app)
    {
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, app.Window.Current.ProcessId),
            new PropertyCondition(AutomationElement.NameProperty, "欢迎使用 CapsWriter-Next"));
        // WPF exposes owned windows below their owner; an unowned first-run wizard is a desktop child.
        return app.Window.FindFirst(TreeScope.Descendants, condition)
            ?? AutomationElement.RootElement.FindFirst(TreeScope.Children, condition);
    }

    private static AutomationElement Dialog(SettingsApp app) =>
        SettingsApp.WaitFor(() => FindDialog(app), "the isolated practice window");

    private static void WaitForDialogToClose(SettingsApp app) =>
        SettingsApp.WaitFor(() => FindDialog(app) is null ? app.Window : null, "the practice window to close");

    [Fact]
    public void ExistingUsersCanExploreAndSkipBothPracticesWithoutChangingSettings()
    {
        using var app = new SettingsApp();
        string before = SettingsApp.Json(app.Config);
        app.Click("体验功能");
        var dialog = Dialog(app);
        Find(dialog, "体验语音输入", ControlType.Text);
        var dictation = Find(dialog, "听写练习文本", ControlType.Edit);
        ((ValuePattern)dictation.GetCurrentPattern(ValuePattern.Pattern)).SetValue("这是隔离的练习内容");
        Assert.False(Find(dialog, "开始说话", ControlType.Button).Current.IsEnabled);
        Click(dialog, "跳过练习");
        Find(dialog, "体验命令模式", ControlType.Text);
        var command = Find(dialog, "命令练习文本", ControlType.Edit);
        Assert.Contains("模型推理优化", ((ValuePattern)command.GetCurrentPattern(ValuePattern.Pattern)).Current.Value);

        Click(dialog, "配置 AI 服务");
        Find(dialog, "体验准备 · AI 服务", ControlType.Text);
        Find(dialog, "API key", ControlType.Edit);
        Find(dialog, "润色模型", ControlType.Edit);
        Find(dialog, "学习模型", ControlType.Edit);
        Click(dialog, "下一步");
        var next = SettingsApp.WaitFor(() => dialog.FindFirst(TreeScope.Descendants, new OrCondition(
            new PropertyCondition(AutomationElement.NameProperty, "继续"),
            new PropertyCondition(AutomationElement.NameProperty, "功能体验 1 / 2"))), "the service confirmation or first practice step");
        if (next.Current.Name == "继续")
            ((InvokePattern)next.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        Find(dialog, "功能体验 1 / 2", ControlType.Text);
        Find(dialog, "体验语音输入", ControlType.Text);
        dictation = Find(dialog, "听写练习文本", ControlType.Edit);
        Assert.Equal("这是隔离的练习内容", ((ValuePattern)dictation.GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
        Click(dialog, "跳过练习");
        Find(dialog, "功能体验 2 / 2", ControlType.Text);
        Find(dialog, "体验命令模式", ControlType.Text);
        Click(dialog, "完成体验");
        WaitForDialogToClose(app);
        Assert.Equal(before, SettingsApp.Json(app.Config));
        Assert.Empty(app.Close());
    }

    [Fact]
    public void FullWizardIncludesSevenStepsAndKeepsServiceAccessibleWithoutPolishing()
    {
        using var app = new SettingsApp();
        string before = SettingsApp.Json(app.Config);
        app.Tab("通用");
        app.Click("重新运行");
        var dialog = Dialog(app);
        Find(dialog, "第 1 步，共 7 步", ControlType.Text);
        for (int step = 2; step <= 4; step++)
        {
            Click(dialog, "下一步");
            Find(dialog, $"第 {step} 步，共 7 步", ControlType.Text);
            if (step == 2)
            {
                Assert.True(Find(dialog, "测试麦克风", ControlType.Button).Current.IsEnabled);
                Assert.False(Find(dialog, "麦克风尚未启用", ControlType.Text).Current.IsOffscreen);
            }
            if (step == 3)
            {
                Choose(dialog, "说话方式", "按住说话");
                Choose(dialog, "鼠标侧键说话方式", "单击开始，再单击结束");
                var mouseSwitch = (TogglePattern)Find(dialog, "鼠标侧键也能语音输入").GetCurrentPattern(TogglePattern.Pattern);
                mouseSwitch.Toggle();
                Assert.False(Find(dialog, "鼠标侧键说话方式", ControlType.ComboBox).Current.IsEnabled);
                mouseSwitch.Toggle();
                Assert.True(Find(dialog, "鼠标侧键说话方式", ControlType.ComboBox).Current.IsEnabled);
                var selection = (SelectionPattern)Find(dialog, "鼠标侧键说话方式", ControlType.ComboBox).GetCurrentPattern(SelectionPattern.Pattern);
                Assert.Equal("单击开始，再单击结束", Assert.Single(selection.Current.GetSelection()).Current.Name);
            }
        }
        var polish = Find(dialog, "启用 AI 润色");
        var toggle = (TogglePattern)polish.GetCurrentPattern(TogglePattern.Pattern);
        if (toggle.Current.ToggleState == ToggleState.On) toggle.Toggle();
        Assert.NotNull(Find(dialog, "API key", ControlType.Edit));
        ((ValuePattern)Find(dialog, "润色模型", ControlType.Edit).GetCurrentPattern(ValuePattern.Pattern)).SetValue("wizard-polish-choice");
        ((ValuePattern)Find(dialog, "学习模型", ControlType.Edit).GetCurrentPattern(ValuePattern.Pattern)).SetValue("wizard-learning-choice");
        Click(dialog, "下一步");
        var next = SettingsApp.WaitFor(() => dialog.FindFirst(TreeScope.Descendants, new OrCondition(
            new PropertyCondition(AutomationElement.NameProperty, "继续"),
            new PropertyCondition(AutomationElement.NameProperty, "第 5 步，共 7 步"))), "the service confirmation or practice step");
        var prompt = next.Current.Name == "继续" ? next : null;
        if (prompt is not null && prompt.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) ((InvokePattern)invoke).Invoke();
        Find(dialog, "第 5 步，共 7 步", ControlType.Text);
        Find(dialog, "按住 右 Alt 说话，松开结束；也可以点击“开始说话”。 鼠标前进侧键：按一下开始，再按一下结束。", ControlType.Text);
        Click(dialog, "跳过练习");
        Find(dialog, "第 6 步，共 7 步", ControlType.Text);
        Click(dialog, "跳过练习");
        Find(dialog, "第 7 步，共 7 步", ControlType.Text);
        Find(dialog, "右 Alt（按住说话），鼠标侧键（单击开始，再单击结束）", ControlType.Text);
        Find(dialog, $"{LlmProviders.Get(app.Config.Llm.Provider).Display}，wizard-polish-choice（未启用润色）", ControlType.Text);
        Find(dialog, "wizard-learning-choice", ControlType.Text);
        Assert.False(Find(dialog, "开始使用", ControlType.Button).Current.IsEnabled);
        Click(dialog, "取消");
        WaitForDialogToClose(app);
        Assert.Equal(before, SettingsApp.Json(app.Config));
        Assert.Empty(app.Close());
    }
}
