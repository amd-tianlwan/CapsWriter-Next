using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;

namespace CapsWriter.Tests;

public sealed class ServiceModelSettingsTests
{
    [Fact]
    public void SavingBothModelsPreservesTheOtherLearningAndPolishingSettings()
    {
        var settings = new LlmSettings { Enabled = false, LearnDaily = false, MinChars = 31,
            FirstTokenSeconds = 17, HistoryPreload = 23 };
        var typed = new LlmSettings { Provider = "custom", BaseUrl = "https://example.invalid/v1",
            ApiKey = "fake-test-key", Model = "polish-choice", LearnModel = "learning-choice" };

        SettingsEdits.SetService(settings, typed);

        Assert.Equal((typed.Provider, typed.BaseUrl, typed.ApiKey, typed.Model, typed.LearnModel),
            (settings.Provider, settings.BaseUrl, settings.ApiKey, settings.Model, settings.LearnModel));
        Assert.Equal((false, false, 31, 17d, 23),
            (settings.Enabled, settings.LearnDaily, settings.MinChars, settings.FirstTokenSeconds, settings.HistoryPreload));
    }

    [Theory]
    [InlineData("")]
    [InlineData("specific-learning-model")]
    public void ModelChoicesSurviveSavingReloadingAndAnUnrelatedEdit(string learning)
    {
        string home = Path.Combine(Path.GetTempPath(), "cw-service-models-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(home, "config.json");
            var store = ConfigStore.Load(path);
            store.Update(c => SettingsEdits.SetService(c.Llm, new LlmSettings
            {
                Model = "specific-polish-model", LearnModel = learning,
            }));
            store = ConfigStore.Load(path);
            store.Update(c => c.General.AutoStart = !c.General.AutoStart);
            var reloaded = ConfigStore.Load(path).Current.Llm;
            Assert.Equal(("specific-polish-model", learning), (reloaded.Model, reloaded.LearnModel));
        }
        finally { if (Directory.Exists(home)) Directory.Delete(home, true); }
    }

    [Theory]
    [InlineData("deepseek")]
    [InlineData("openai")]
    [InlineData("custom")]
    [InlineData("lmstudio")]
    public void ADeliberateProviderChangeReplacesBothModelsAndKeepsTheSharedKey(string providerId)
    {
        var settings = new LlmSettings { Provider = "deepseek", BaseUrl = "https://old.invalid/v1",
            ApiKey = "fake-test-key", Model = "old-polish", LearnModel = "old-learning", LearnDaily = false };
        var provider = LlmProviders.Get(providerId);

        SettingsEdits.SetServiceProvider(settings, provider);

        Assert.Equal((provider.Id, provider.DefaultModel, provider.LearnModel),
            (settings.Provider, settings.Model, settings.LearnModel));
        Assert.Equal(provider.BaseUrl.Length > 0 ? provider.BaseUrl : "https://old.invalid/v1", settings.BaseUrl);
        Assert.Equal("fake-test-key", settings.ApiKey);
        Assert.False(settings.LearnDaily);
    }
}
