using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CapsWriter.App.Services;
using CapsWriter.App.Tray;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Core.Logging;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Files;
using CapsWriter.Platform.Input;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace CapsWriter.App.Wizard;

/// <summary>First-run setup: speech model, microphone, hotkey, AI polishing, autostart.</summary>
public partial class WizardWindow : FluentWindow
{
    private sealed class NoTrigger : IDictationTrigger
    {
        public void Begin(CapsWriter.Platform.Dictation.EditRequest? edit = null) { }
        public void Finish() { }
        public void Cancel() { }
    }

    private sealed record DeviceItem(string? Name, string Label)
    {
        public override string ToString() => Label;
    }

    public sealed record SummaryLine(string Key, string Value);

    private readonly AppConfig _config;
    private readonly HotkeyService? _hotkeys;
    private readonly bool _ownHotkeys, _preview;
    private readonly AppHost? _host;
    private readonly bool _practiceOnly;
    private readonly IDisposable? _suspension;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _hostQuiet;
    private readonly MicCapture _mic = new();
    private readonly List<UIElement> _steps;
    private readonly string[] _titles = ["语音模型", "麦克风", "语音输入快捷键", "AI 服务", "体验语音输入", "体验命令模式", "完成"];
    internal int StepCount => _steps.Count;
    private int _step;
    private string _hotkey = "alt_gr";
    private bool _copying, _capturing, _confirmedNoKey;
    private DateTime _lastLevel;
    private bool _micStarted;
    private IDisposable? _micLease;
    private bool _allowClose, _closing, _formLoaded;
    internal bool ServiceEdited { get; private set; }

    /// <summary>The settings chosen in the wizard (valid after it closes with DialogResult = true).</summary>
    public AppConfig Result => _config;

    /// <param name="preview">Only for screenshots: no keyboard hook and no microphone.</param>
    internal WizardWindow(AppConfig current, HotkeyService? hotkeys, bool preview = false, AppHost? host = null, bool practiceOnly = false)
    {
        InitializeComponent();
        _config = ConfigStore.Clone(current);
        _preview = preview;
        _host = host;
        _practiceOnly = practiceOnly;
        _suspension = hotkeys?.Suspend();
        _hostQuiet = QuietHostAsync();
        _ownHotkeys = hotkeys is null && !preview;
        _hotkeys = hotkeys ?? (preview ? null : new HotkeyService(new NoTrigger()) { Log = FileLog.Info });
        if (_ownHotkeys)
            _hotkeys!.Apply(new HotkeySettings { Bindings = [] });
        _steps = [ModelStep, MicStep, HotkeyStep, LlmStep, DictationStep, CommandStep, DoneStep];

        var primary = SettingsEdits.PrimaryBinding(_config.Hotkeys);
        if (primary is not null)
            _hotkey = primary.Key;
        ModeBox.SelectedIndex = primary?.Mode == HotkeyMode.Toggle ? 1 : 0;
        MouseSwitch.IsChecked = SettingsEdits.MouseButtonOn(_config.Hotkeys) || _config.Hotkeys.Bindings.Count == 0;
        MouseModeBox.SelectedIndex = SettingsEdits.MouseBinding(_config.Hotkeys)?.Mode == HotkeyMode.Toggle ? 1 : 0;
        LlmSwitch.IsChecked = _config.Llm.Enabled || !_config.SetupCompleted;
        WizardService.Load(_config.Llm);
        WizardService.Changed += () => ServiceEdited = true;
        AutostartSwitch.IsChecked = _config.General.AutoStart;
        ShowHotkey();
        RefreshModel();
        LoadDevices();
        _mic.Block += OnMicBlock;
        ThemeService.Attach(this);
        PreviewKeyDown += OnPracticeKeyDown;
        PreviewKeyUp += OnPracticeKeyUp;
        PreviewMouseDown += OnPracticeMouseDown;
        PreviewMouseUp += OnPracticeMouseUp;
        Deactivated += (_, _) =>
        {
            CancelPracticeInput();
            StopMicTest();
        };
        Closing += OnClosing;
        Loaded += async (_, _) =>
        {
            if (!_preview)
                await PrepareInitialModelAsync();
        };
        Closed += (_, _) =>
        {
            _mic.Block -= OnMicBlock;
            StopMicTest();
            _mic.Dispose();
            _hotkeys?.CancelCapture();
            if (_ownHotkeys)
                _hotkeys?.Dispose();
            _suspension?.Dispose();
            WizardService.Runner.Client.Dispose();
            _modelStop?.Dispose();
            _practiceStop?.Dispose();
            _lifetime.Dispose();
        };
        ShowStep(practiceOnly ? 4 : 0);
        _formLoaded = true;
    }

    // ---- navigation

    internal void ShowStep(int step)
    {
        if (_step != step)
            LeavePractice();
        _step = step;
        for (int i = 0; i < _steps.Count; i++)
            _steps[i].Visibility = i == step ? Visibility.Visible : Visibility.Collapsed;
        bool practicePreparation = _practiceOnly && step < 4;
        Progress.Visibility = practicePreparation ? Visibility.Collapsed : Visibility.Visible;
        Progress.Columns = _practiceOnly ? 2 : _steps.Count;
        for (int i = 0; i < Progress.Children.Count; i++)
        {
            var marker = (Border)Progress.Children[i];
            marker.Visibility = !_practiceOnly || i is 4 or 5 ? Visibility.Visible : Visibility.Collapsed;
            marker.SetResourceReference(Border.BackgroundProperty, i == step ? "SettingsNavSelectedBrush" : "GlassAccentSoftBrush");
            marker.SetResourceReference(Border.BorderBrushProperty, i == step ? "GlassAccentBrush" : "GlassHairlineBrush");
            var label = (System.Windows.Controls.TextBlock)marker.Child;
            label.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
                i == step ? "SettingsNavSelectedTextBrush" : i < step ? "GlassAccentBrush" : "GlassSecondaryTextBrush");
            label.FontWeight = i == step ? FontWeights.SemiBold : FontWeights.Normal;
            if (_practiceOnly && i is 4 or 5)
                label.Text = i == 4 ? "1 · 体验听写" : "2 · 体验修改";
        }
        StepScroll.ScrollToTop();
        StepTitle.Text = _titles[step];
        StepCounter.Text = practicePreparation ? $"体验准备 · {_titles[step]}"
            : _practiceOnly ? $"功能体验 {step - 3} / 2" : $"第 {step + 1} 步，共 {_steps.Count} 步";
        BackButton.Visibility = step > (_practiceOnly ? 4 : 0) ? Visibility.Visible : Visibility.Hidden;
        NextButton.Content = _practiceOnly && step == 5 ? "完成体验" : step == _steps.Count - 1 ? "开始使用" : "下一步";
        SkipButton.Visibility = step is 4 or 5 ? Visibility.Visible : Visibility.Collapsed;
        if (step != 1)
            StopMicTest();
        if (step == _steps.Count - 1)
            Summary.ItemsSource = BuildSummary();
        if (step is 4 or 5)
            InitializePracticePage();
        UpdateNext();
    }

    private void UpdateNext()
    {
        NextButton.IsEnabled = !_closing && (_practiceOnly || _step != _steps.Count - 1 || (ModelReady && !_preparing && !_copying && !_preparationFailed));
        if (DictationRecord is not null)
            UpdatePracticeButtons();
    }

    private void OnBack(object sender, RoutedEventArgs e) => ShowStep(Math.Max(0, _step - 1));

    private async void OnNext(object sender, RoutedEventArgs e)
    {
        if (_step == 3 && !WizardService.HasKey && !_confirmedNoKey)
        {
            var dialog = new ContentDialog
            {
                DialogHostEx = DialogHost,
                Title = "还没有填写 API key",
                Content = "可以直接使用语音输入。AI 润色和命令模式需要配置服务；之后可在“语音输入”页补充。",
                PrimaryButtonText = "继续",
                CloseButtonText = "返回填写",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
            _confirmedNoKey = true;
        }
        if (_practiceOnly && _step == 5)
        {
            _config.Llm.Enabled = LlmSwitch.IsChecked == true;
            WizardService.Save(_config.Llm);
            await FinishCloseAsync(true);
            return;
        }
        if (_step < _steps.Count - 1)
        {
            ShowStep(_step + 1);
            return;
        }
        Apply();
        await FinishCloseAsync(true);
    }

    private async void OnCancel(object sender, RoutedEventArgs e)
    {
        await FinishCloseAsync(false);
    }

    private HotkeyMode SelectedMode => ModeBox.SelectedIndex == 1 ? HotkeyMode.Toggle : HotkeyMode.Hold;
    private HotkeyMode SelectedMouseMode => MouseModeBox.SelectedIndex == 1 ? HotkeyMode.Toggle : HotkeyMode.Hold;

    private void Apply()
    {
        ReadForm(_config);
        _config.SetupCompleted = true;
    }

    private AppConfig FormSnapshot()
    {
        var snapshot = ConfigStore.Clone(_config);
        ReadForm(snapshot);
        return snapshot;
    }

    private void ReadForm(AppConfig target)
    {
        target.Microphone.DevicePriority = SelectedPriority();
        var previous = SettingsEdits.PrimaryBinding(target.Hotkeys);
        SettingsEdits.SetPrimaryKey(target.Hotkeys, previous?.Key ?? "", _hotkey, SelectedMode);
        SettingsEdits.SetPrimaryMode(target.Hotkeys, SelectedMode);
        SettingsEdits.SetMouseButton(target.Hotkeys, MouseSwitch.IsChecked == true);
        SettingsEdits.SetMouseMode(target.Hotkeys, SelectedMouseMode);
        target.Llm.Enabled = LlmSwitch.IsChecked == true;
        WizardService.Save(target.Llm);
        target.General.AutoStart = AutostartSwitch.IsChecked == true;
    }

    private List<SummaryLine> BuildSummary()
    {
        var mic = (DeviceList.SelectedItem as DeviceItem)?.Label ?? "跟随系统默认";
        var key = KeyChord.TryParse(_hotkey, out var chord) ? chord!.DisplayName : _hotkey;
        var mode = SelectedMode == HotkeyMode.Toggle ? "单击开始，再单击结束" : "按住说话";
        var mouseMode = SelectedMouseMode == HotkeyMode.Toggle ? "单击开始，再单击结束" : "按住说话";
        var service = new LlmSettings();
        WizardService.Save(service);
        string llm = service.UseCodex ? $"Codex · {service.Codex.Model} · {service.Codex.Effort}" :
            $"{CapsWriter.Core.Llm.LlmProviders.Get(service.Provider).Display}，{CapsWriter.Core.Llm.LlmService.From(service).Model}";
        if (LlmSwitch.IsChecked != true) llm += "（未启用润色）";
        else if (!CapsWriter.Core.Llm.LlmService.From(service).HasKey) llm += "（还没有填写 API key）";
        string learning = service.UseCodex ? "Codex · " + service.Codex.Model :
            CapsWriter.Core.Llm.LlmService.From(service).LearningModels(service.LearnModel)[0];
        return
        [
            new("语音模型", AppPaths.ModelDir(_config)),
            new("麦克风", mic),
            new("快捷键", $"{key}（{mode}）" + (MouseSwitch.IsChecked == true ? $"，鼠标侧键（{mouseMode}）" : "")),
            new("AI 润色", llm),
            new("词库学习", learning),
        ];
    }

    private void OnLlmToggled(object sender, RoutedEventArgs e)
    {
        if (_formLoaded) ServiceEdited = true;
    }

    // ---- model

    private bool ModelReady => _config is not null && QwenAsrModel.MissingFiles(AppPaths.ModelDir(_config)).Count == 0;

    private void RefreshModel()
    {
        var old = AppPaths.OldModelDir();
        if (ModelReady)
        {
            ModelStatus.Text = $"已找到语音模型：{AppPaths.ModelDir(_config)}";
            ModelIcon.Symbol = SymbolRegular.CheckmarkCircle20;
            ModelIcon.SetResourceReference(ForegroundProperty, "SystemFillColorSuccessBrush");
            CopyPanel.Visibility = Visibility.Collapsed;
            BrowsePanel.Visibility = _preparationFailed ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ModelStatus.Text = old is not null
                ? $"在旧版 CapsWriter-Offline 里找到了同一个模型：{old}"
                : "还没有语音模型，将自动下载 Qwen3-ASR-1.7B；也可以选择已经下载的模型文件夹。";
            ModelIcon.Symbol = SymbolRegular.Info20;
            ModelIcon.SetResourceReference(ForegroundProperty, "AccentFillColorDefaultBrush");
            CopyPanel.Visibility = old is not null ? Visibility.Visible : Visibility.Collapsed;
            BrowsePanel.Visibility = Visibility.Visible;
        }
        UpdateNext();
        RepairButton.Visibility = _practiceModelFailed ? Visibility.Visible : Visibility.Collapsed;
        DownloadButton.IsEnabled = BrowsePanel.IsEnabled = !_preparing && !_copying;
        DownloadButton.Content = _preparationFailed && ModelReady ? "重试模型准备" : "下载模型";
        CopyButton.IsEnabled = CopyOption.IsEnabled = UseOldOption.IsEnabled = !_preparing && !_copying;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CAPSWRITER_MODEL_DIR")))
        {
            UseOldOption.IsEnabled = false;
            CopyOption.Content = "复制到环境变量指定的模型目录";
        }
    }

    private void ShowModelError(string? message)
    {
        ModelError.Text = message ?? "";
        ModelError.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnUseModel(object sender, RoutedEventArgs e)
    {
        if (_preparing || _copying || _closing) return;
        var old = AppPaths.OldModelDir();
        if (old is null)
            return;
        ShowModelError(null);
        if (UseOldOption.IsChecked == true)
        {
            _config.Recognition.ModelDirectory = old;
            RefreshModel();
            await HydrateModelAsync();
            return;
        }
        _copying = true;
        CopyButton.IsEnabled = false;
        CopyProgress.Visibility = Visibility.Visible;
        RefreshModel();
        try
        {
            var target = Environment.GetEnvironmentVariable("CAPSWRITER_MODEL_DIR") is { Length: > 0 } fixedPath
                ? fixedPath : AppPaths.DefaultModelDir;
            _copyTask = CopyModelAsync(old, target, p => Dispatcher.BeginInvoke(() => CopyProgress.Value = p), _lifetime.Token);
            await _copyTask;
            _config.Recognition.ModelDirectory = "";
            OneDriveFiles.Pin(target);
            _preparationFailed = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            FileLog.Error($"Copying the model failed: {ex}");
            ShowModelError("复制失败：" + ex.Message);
        }
        finally
        {
            _copying = false;
            CopyButton.IsEnabled = true;
            CopyProgress.Visibility = Visibility.Collapsed;
            RefreshModel();
        }
    }

    private static async Task CopyModelAsync(string source, string target, Action<double> progress, CancellationToken cancellation)
    {
        Directory.CreateDirectory(target);
        long total = QwenAsrModel.Files.Sum(f => new FileInfo(Path.Combine(source, f)).Length), done = 0;
        var buffer = new byte[4 << 20];
        foreach (var file in QwenAsrModel.Files)
        {
            var from = Path.Combine(source, file);
            var to = Path.Combine(target, file);
            if (File.Exists(to) && new FileInfo(to).Length == new FileInfo(from).Length)
            {
                done += new FileInfo(from).Length;
                progress((double)done / total);
                continue;
            }
            var part = to + ".part";
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length, FileOptions.Asynchronous))
            {
                int n;
                while ((n = await input.ReadAsync(buffer, cancellation)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), cancellation);
                    done += n;
                    progress((double)done / total);
                }
            }
            File.Move(part, to, overwrite: true);
        }
    }

    private void OnBrowseModel(object sender, RoutedEventArgs e)
    {
        if (_preparing || _copying) return;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CAPSWRITER_MODEL_DIR")))
        {
            ShowModelError("模型目录由 CAPSWRITER_MODEL_DIR 环境变量固定。可以下载或复制到指定目录；选择其他目录前请调整环境变量并重启软件。");
            return;
        }
        var dialog = new OpenFolderDialog { Title = "选择包含 Qwen3-ASR-1.7B 模型文件的文件夹" };
        if (dialog.ShowDialog(this) != true)
            return;
        if (QwenAsrModel.MissingFiles(dialog.FolderName) is { Count: > 0 } missing)
        {
            ShowModelError("这个文件夹里缺少：" + string.Join("、", missing));
            return;
        }
        ShowModelError(null);
        _config.Recognition.ModelDirectory = string.Equals(Path.GetFullPath(dialog.FolderName), Path.GetFullPath(AppPaths.DefaultModelDir), StringComparison.OrdinalIgnoreCase)
            ? "" : dialog.FolderName;
        RefreshModel();
        _ = HydrateModelAsync();
    }

    private void OnOpenDownload(object sender, RoutedEventArgs e) =>
        Shell.Open("https://github.com/HaujetZhao/CapsWriter-Offline/releases/tag/models");

    // ---- microphone

    private void LoadDevices()
    {
        var devices = MicCapture.ListDevices();
        var items = new List<DeviceItem> { new(null, "跟随系统默认麦克风") };
        items.AddRange(devices.Select(d => new DeviceItem(d.Name, d.IsDefault ? $"{d.Name}（系统默认）" : d.Name)));
        DeviceList.ItemsSource = items;
        var preferred = _config.Microphone.DevicePriority
            .Select(p => items.FirstOrDefault(i => i.Name is not null && i.Name.Contains(p, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(i => i is not null);
        DeviceList.SelectedItem = preferred ?? items[0];
    }

    private List<string> SelectedPriority() =>
        DeviceList.SelectedItem is DeviceItem { Name: { } name } ? [name] : [];

    private void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_step == 1 && _micStarted)
            _mic.SetPriority(SelectedPriority());
    }

    private void OnMicTest(object sender, RoutedEventArgs e)
    {
        if (_preview || _closing || _step != 1)
            return;
        if (_micLease is not null)
        {
            StopMicTest();
            return;
        }
        if (!_micStarted)
        {
            _mic.Start(SelectedPriority());
            _micStarted = true;
        }
        _micLease = _mic.Acquire();
        WizardLevelRow.Visibility = Visibility.Visible;
        WizardMicTestButton.Content = "停止测试";
        MicTestStatus.Text = "正在测试，对着麦克风说几句";
    }

    private void StopMicTest()
    {
        _micLease?.Dispose();
        _micLease = null;
        WizardLevel.Value = 0;
        WizardLevelRow.Visibility = Visibility.Collapsed;
        WizardMicTestButton.Content = "测试麦克风";
        MicTestStatus.Text = "麦克风尚未启用";
    }

    private void OnMicBlock(float[] samples, int channels)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastLevel).TotalMilliseconds < 60 || samples.Length == 0)
            return;
        _lastLevel = now;
        double sum = 0;
        foreach (var s in samples)
            sum += s * s;
        double db = 20 * Math.Log10(Math.Max(Math.Sqrt(sum / samples.Length), 1e-6));
        Dispatcher.BeginInvoke(() =>
        {
            if (_micLease is not null && _step == 1 && !_closing)
                WizardLevel.Value = Math.Clamp((db + 60) / 50, 0, 1);
        });
    }

    // ---- hotkey

    private void ShowHotkey() => HotkeyText.Text = KeyChord.TryParse(_hotkey, out var chord) ? chord!.DisplayName : _hotkey;

    private void OnRecordHotkey(object sender, RoutedEventArgs e)
    {
        if (_hotkeys is null)
            return;
        if (_capturing)
        {
            _hotkeys.CancelCapture();
            return;
        }
        _capturing = true;
        HotkeyText.Text = "请按下新的快捷键…";
        RecordButton.Content = "取消";
        _hotkeys.BeginCapture(chord => Dispatcher.BeginInvoke(() =>
        {
            _capturing = false;
            RecordButton.Content = "修改";
            if (chord is not null && !chord.IsMouse)
                _hotkey = chord.ToString();
            ShowHotkey();
        }));
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_preview || _allowClose) return;
        e.Cancel = true;
        await FinishCloseAsync(false);
    }

    private async Task FinishCloseAsync(bool accepted)
    {
        if (_closing) return;
        _closing = true;
        StopMicTest();
        WizardMicTestButton.IsEnabled = false;
        _practiceStart.Cancel();
        _lifetime.Cancel();
        _modelStop?.Cancel();
        UpdateNext();
        CancelButton.IsEnabled = BackButton.IsEnabled = SkipButton.IsEnabled = false;
        try
        {
            await _hostQuiet;
            await _practiceCleanup;
            await DisposePracticeAsync();
            if (_modelTask is not null) await _modelTask;
            if (_copyTask is not null) await _copyTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { FileLog.Warn("Closing setup: " + ex.Message); }
        _allowClose = true;
        DialogResult = accepted;
    }

    private async Task QuietHostAsync()
    {
        if (_host is null) return;
        if (_host.Recorder is not null) await _host.Recorder.CancelAndWaitAsync();
        await _host.Pipeline.CancelPendingAsync();
    }
}
