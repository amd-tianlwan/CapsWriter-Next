using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;

namespace CapsWriter.App.Settings;

/// <summary>
/// Shared service credentials and separate polishing and learning models, used by settings and the setup wizard.
/// </summary>
public partial class ServicePanel : UserControl
{
    private bool _loading;
    private CodexModel[] _models = [];
    private CancellationTokenSource? _operation;
    private bool Direct => ModeBox.SelectedIndex == 1;

    /// <summary>Something the user typed or picked; the owner saves it.</summary>
    public event Action? Changed;

    /// <summary>Runs the test request (the app's shared client).</summary>
    public LlmRunner Runner { get; set; } = new(new ChatClient());

    public ServicePanel()
    {
        InitializeComponent();
        ProviderBox.ItemsSource = LlmProviders.All;
        Unloaded += (_, _) => _operation?.Cancel();
    }

    /// <summary>Whether this is the first row of its card.</summary>
    public bool FirstRow
    {
        get => ModeRow.IsFirst;
        set => ModeRow.IsFirst = value;
    }

    public void Load(LlmSettings llm)
    {
        _loading = true;
        ModeBox.SelectedIndex = llm.UseCodex ? 1 : 0;
        AutoSwitch.IsChecked = llm.Codex.AutoUpgrade;
        SetOptions(llm.Codex);
        ShowMode();
        ProviderBox.SelectedItem = LlmProviders.Get(llm.Provider);
        UrlBox.Text = llm.BaseUrl;
        ModelBox.Text = llm.Model;
        LearnModelBox.Text = llm.LearnModel;
        KeyBox.Password = llm.ApiKey;
        bool isDefault = IsDefaultService(llm.Provider, llm.BaseUrl);
        OthersToggle.IsChecked = !isDefault;
        ShowOthers(!isDefault);
        UpdateKeyTitle();
        _loading = false;
    }

    private static bool IsDefaultService(string provider, string url)
    {
        var preset = LlmProviders.Get("deepseek");
        return provider == preset.Id && url.TrimEnd('/') == preset.BaseUrl;
    }

    public void Save(LlmSettings llm)
    {
        var preset = ProviderBox.SelectedItem as LlmProvider ?? LlmProviders.Get("custom");
        llm.UseCodex = Direct;
        llm.Codex = Choice();
        llm.Provider = preset.Id;
        llm.BaseUrl = UrlBox.Text.Trim();
        llm.ApiKey = KeyBox.Password.Trim();
        llm.Model = ModelBox.Text.Trim();
        llm.LearnModel = LearnModelBox.Text.Trim();
    }

    public bool HasKey => Direct || KeyBox.Password.Trim().Length > 0 || ProviderBox.SelectedItem is LlmProvider { NeedsKey: false };

    private CodexSettings Choice() => new(CodexModelBox.SelectedItem as string ?? new CodexSettings().Model,
        (EffortBox.SelectedItem as string)?.ToLowerInvariant() ?? new CodexSettings().Effort, AutoSwitch.IsChecked == true);

    private void ShowMode()
    {
        _operation?.Cancel();
        TestResult.Visibility = Visibility.Collapsed;
        CodexPanel.Visibility = Direct ? Visibility.Visible : Visibility.Collapsed;
        LocalPanel.Visibility = Direct ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetOptions(CodexSettings choice)
    {
        CodexModelBox.ItemsSource = _models.Select(m => m.Id).Append(choice.Model).Distinct().ToArray();
        CodexModelBox.SelectedItem = choice.Model;
        SetEfforts(choice, keepCurrent: true);
    }

    private void SetEfforts(CodexSettings choice, bool keepCurrent)
    {
        var model = _models.FirstOrDefault(m => m.Id == choice.Model);
        var options = model?.Efforts ?? [choice.Effort];
        if (keepCurrent && !options.Contains(choice.Effort)) options = [choice.Effort, .. options];
        string Label(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        EffortBox.ItemsSource = options.Select(Label).ToArray();
        EffortBox.SelectedItem = Label(options.Contains(choice.Effort) ? choice.Effort : options[0]);
    }

    private async void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ShowMode();
        Raise();
        if (Direct) await RefreshModelsAsync();
    }

    private async void OnOpenCatalog(object? sender, EventArgs e)
    {
        if (Direct && _models.Length == 0 && _operation == null) await RefreshModelsAsync();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshModelsAsync();

    private async Task RefreshModelsAsync()
    {
        _operation?.Cancel();
        using var operation = _operation = new CancellationTokenSource();
        ShowResult("正在读取本机 Codex 账号可用的音频模型…", null);
        try
        {
            var catalog = await Runner.Client.Codex.ListAsync(operation.Token);
            if (operation.IsCancellationRequested || !Direct) return;
            _models = catalog.Where(m => m.Available).ToArray();
            var current = Choice();
            _loading = true;
            try { SetOptions(current); }
            finally { _loading = false; }
            var next = CodexModel.Resolve(current, catalog);
            ShowResult(next != current ? $"下次请求将按官方推荐升级为 {next.Model}" :
                $"可用音频模型 {_models.Length} 个，当前已选择 {current.Model}。", true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!operation.IsCancellationRequested) ShowResult(ex.Message, false); }
        finally { if (_operation == operation) _operation = null; }
    }

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CodexModelBox.SelectedItem == null) return;
        _loading = true;
        try
        {
            SetEfforts(Choice(), keepCurrent: false);
            AutoSwitch.IsChecked = false;
        }
        finally { _loading = false; }
        OnFieldCommitted(sender, e);
    }

    private void OnEffortChanged(object sender, SelectionChangedEventArgs e) => OnFieldCommitted(sender, e);

    private void UpdateKeyTitle()
    {
        var preset = ProviderBox.SelectedItem as LlmProvider;
        LocalOption.Content = preset?.Id == "deepseek" ? "本机千问 + DeepSeek Flash" : $"本机千问 + {preset?.Display}";
        KeyRow.Title = preset?.Id == "deepseek" ? "DeepSeek API key" : "API key";
        KeyRow.Description = preset?.Id == "deepseek" ? "密钥保存在本机。DeepSeek 官方接口统一使用 deepseek-flash。"
            : preset is { NeedsKey: false } ? "本机服务不需要 API key" : "只保存在这台电脑的 config.json 里";
    }

    private void Raise()
    {
        if (!_loading)
            Changed?.Invoke();
    }

    private void OnKeyChanged(object sender, RoutedEventArgs e)
    {
        if (TestResult.Visibility == Visibility.Visible && !_loading)
            TestResult.Visibility = Visibility.Collapsed;
        Raise();
    }

    private void OnFieldCommitted(object sender, RoutedEventArgs e)
    {
        if (!_loading) TestResult.Visibility = Visibility.Collapsed;
        Raise();
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateKeyTitle();
        if (_loading || ProviderBox.SelectedItem is not LlmProvider preset)
            return;
        var service = new LlmSettings { BaseUrl = UrlBox.Text };
        SettingsEdits.SetServiceProvider(service, preset);
        _loading = true;
        try
        {
            UrlBox.Text = service.BaseUrl;
            ModelBox.Text = service.Model;
            LearnModelBox.Text = service.LearnModel;
        }
        finally { _loading = false; }
        TestResult.Visibility = Visibility.Collapsed;
        Raise();
    }

    private void OnOthersToggled(object sender, RoutedEventArgs e) => ShowOthers(OthersToggle.IsChecked == true);

    private void ShowOthers(bool show)
    {
        Others.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ((RotateTransform)Chevron.RenderTransform).Angle = show ? 180 : 0;
    }

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        var settings = new LlmSettings();
        Save(settings);
        _operation?.Cancel();
        using var operation = _operation = new CancellationTokenSource();
        TestButton.IsEnabled = CodexTest.IsEnabled = false;
        ShowResult("正在发送一句测试…", null);
        try
        {
            var result = await ServiceTest.RunAsync(Runner, LlmService.From(settings), operation.Token);
            if (!operation.IsCancellationRequested) ShowResult(result.Message, result.Ok);
        }
        catch (Exception ex)
        {
            if (!operation.IsCancellationRequested) ShowResult(ex.Message, false);
        }
        finally
        {
            if (_operation == operation) _operation = null;
            TestButton.IsEnabled = CodexTest.IsEnabled = true;
        }
    }

    private void ShowResult(string text, bool? ok)
    {
        TestResult.Text = text;
        TestResult.SetResourceReference(TextBlock.ForegroundProperty, ok switch
        {
            true => "SystemFillColorSuccessBrush",
            false => "SystemFillColorCriticalBrush",
            null => "TextFillColorSecondaryBrush",
        });
        TestResult.Visibility = Visibility.Visible;
    }
}
