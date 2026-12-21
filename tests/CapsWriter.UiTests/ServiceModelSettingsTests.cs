using System.Windows.Automation;
using CapsWriter.Core.Llm;

namespace CapsWriter.UiTests;

public sealed class ServiceModelSettingsTests
{
    private static string Text(SettingsApp app, string name) =>
        ((ValuePattern)app.Find(name, ControlType.Edit).GetCurrentPattern(ValuePattern.Pattern)).Current.Value;

    [Fact]
    public void BothModelsAreVisibleAndSaveWithoutChangingTheSharedService()
    {
        using var app = new SettingsApp();
        app.Tab("语音输入");
        var before = app.Config.Llm;
        Assert.Equal(before.Model, Text(app, "润色模型"));
        Assert.Equal(before.LearnModel, Text(app, "学习模型"));
        app.SetText("润色模型", "polish-choice");
        app.Saved(c => c.Llm.Model == "polish-choice", "润色模型");
        app.SetText("学习模型", "learning-choice");
        app.Saved(c => c.Llm.LearnModel == "learning-choice", "学习模型");
        app.SetText("学习模型", "");
        app.Saved(c => c.Llm.LearnModel == "", "学习模型跟随润色");
        app.Toggle("启用 AI 润色");
        app.Saved(c => c.Llm.Enabled != before.Enabled, "润色开关");
        app.Tab("词典");
        app.Tab("语音输入");
        Assert.Equal("polish-choice", Text(app, "润色模型"));
        Assert.Equal("", Text(app, "学习模型"));
        var after = app.Config.Llm;
        Assert.Equal((before.Provider, before.BaseUrl, before.ApiKey), (after.Provider, after.BaseUrl, after.ApiKey));
        Assert.Empty(app.Close());
    }

    [Fact]
    public void SelectingAProviderResetsBothModelsAndModelEditsKeepServiceDetailsCollapsed()
    {
        using var app = new SettingsApp();
        app.Tab("语音输入");
        if (!app.IsOn("使用其他服务")) app.Toggle("使用其他服务");
        app.Choose("服务商", "OpenAI");
        var openai = LlmProviders.Get("openai");
        app.Saved(c => c.Llm.Provider == "openai" && c.Llm.Model == openai.DefaultModel && c.Llm.LearnModel == openai.LearnModel,
            "OpenAI 的润色与学习模型");
        app.Choose("服务商", "自定义（兼容 OpenAI 接口）");
        app.Saved(c => c.Llm.Provider == "custom" && c.Llm.Model == "" && c.Llm.LearnModel == "", "无预设的模型留空");
        app.Choose("服务商", "DeepSeek");
        app.Saved(c => c.Llm.Provider == "deepseek", "DeepSeek 服务");
        app.Toggle("使用其他服务");
        app.Tab("词典");
        app.Tab("语音输入");
        Assert.False(app.IsOn("使用其他服务"));
        app.SetText("润色模型", "custom-deepseek-model");
        app.Saved(c => c.Llm.Model == "custom-deepseek-model", "自定义润色模型");
        app.Tab("词典");
        app.Tab("语音输入");
        Assert.False(app.IsOn("使用其他服务"));
        Assert.Equal("custom-deepseek-model", Text(app, "润色模型"));
        Assert.Empty(app.Close());
    }
}
