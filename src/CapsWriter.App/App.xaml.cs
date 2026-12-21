using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CapsWriter.App.Indicator;
using CapsWriter.App.Services;
using CapsWriter.App.Settings;
using CapsWriter.App.Toast;
using CapsWriter.App.Tray;
using CapsWriter.App.Wizard;
using CapsWriter.Core.Config;
using CapsWriter.Core.Logging;
using CapsWriter.Platform.Files;
using Microsoft.Win32;

namespace CapsWriter.App;

public partial class App : Application
{
    private SingleInstance? _instance;
    private AppHost? _host;
    private TrayIcon? _tray;
    private IndicatorController? _indicator;
    private ToastPresenter? _toasts;
    private SettingsWindow? _settings;
    private readonly System.Threading.SemaphoreSlim _transcribing = new(1, 1);

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 2 && e.Args[0] == "--asr-worker" && int.TryParse(e.Args[1], out int parentId))
        {
            Shutdown(CapsWriter.Asr.AsrChildHost.Run(parentId));
            return;
        }
        base.OnStartup(e);
        // WPF-UI gives Application.MainWindow the Mica backdrop whenever it applies the theme (also when a settings
        // window starts following the Windows theme), and WPF makes the first window created the main window. On
        // the see-through indicator or a notification card that backdrop shows as a solid light box, so the main
        // window is a placeholder that is never shown.
        MainWindow = new Window { Title = "CapsWriter-Next", ShowInTaskbar = false };
        if (DiagnosticMode(e.Args))
            return;
        _instance = SingleInstance.TryStart(e.Args);
        // --quit asks the running copy to exit (it got the arguments); with none running there is nothing to do.
        if (_instance is null || e.Args.Contains("--quit"))
        {
            _instance?.Dispose();
            Shutdown();
            return;
        }

        var startupWarnings = new System.Collections.Generic.List<string>();
        var store = ConfigStore.Load(AppPaths.ConfigFile, startupWarnings.Add);
        FileLog.Start(AppPaths.LogDir, store.Current.Retention);
        foreach (var warning in startupWarnings) FileLog.Warn(warning);
        store.Log = FileLog.Warn;
        string version = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        FileLog.Info($"CapsWriter-Next starting from {AppPaths.BaseDir} (version={version}, {Environment.OSVersion}, {Environment.ProcessorCount} CPUs)");
        DispatcherUnhandledException += (_, args) =>
        {
            FileLog.Error($"Unhandled UI exception: {args.Exception}");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => FileLog.Error($"Unhandled exception: {args.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            FileLog.Warn($"Unobserved task exception: {args.Exception.GetBaseException().Message}");
            args.SetObserved();
        };

        FileLog.Level = FileLog.Parse(store.Current.Advanced.LogLevel);
        ThemeService.Apply(store.Current.General.Theme);
        store.Changed += c =>
        {
            if (c.General.Theme != ThemeService.Setting)
                Dispatcher.BeginInvoke(() => ThemeService.Apply(c.General.Theme));
        };

        if (!store.Current.SetupCompleted || !ModelPresent(store.Current))
        {
            var wizard = new WizardWindow(store.Current, hotkeys: null);
            if (wizard.ShowDialog() != true)
            {
                FileLog.Info("Setup cancelled");
                Shutdown();
                return;
            }
            store.Replace(wizard.Result);
        }

        try
        {
            StartHost(store);
        }
        catch (Exception ex)
        {
            FileLog.Error($"Startup failed: {ex}");
            MessageBox.Show($"CapsWriter-Next 启动失败：{ex.Message}\n\n详细信息在日志里：{FileLog.FilePath}", "CapsWriter-Next",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        _instance.Activated += args => Dispatcher.BeginInvoke(() => OnActivated(args));
        var files = Files(e.Args);
        if (files.Length > 0)
            _ = TranscribeAsync(files);
    }

    /// <summary>UI diagnostics (see <see cref="UiRenderer"/> and <see cref="GlassDiagnostics"/>); they never start the host.</summary>
    private bool DiagnosticMode(string[] args)
    {
        int render = Array.IndexOf(args, "--render-ui");
        int stress = Array.IndexOf(args, "--ui-stress");
        int overlays = Array.IndexOf(args, "--overlay-check");
        int sample = Array.IndexOf(args, "--indicator-sample");
        int glass = Array.IndexOf(args, "--glass-sample");
        int capsule = Array.IndexOf(args, "--capsule-check");
        int interaction = Array.IndexOf(args, "--interaction-check");
        int underlay = Array.IndexOf(args, "--interaction-underlay");
        int trayCheck = Array.IndexOf(args, "--tray-menu-check");
        bool settingsOnly = args.Contains("--settings-only");
        if (render < 0 && stress < 0 && overlays < 0 && sample < 0 && glass < 0 && capsule < 0
            && interaction < 0 && underlay < 0 && trayCheck < 0 && !settingsOnly)
            return false;
        if (underlay >= 0)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CAPSWRITER_HOME")))
                throw new InvalidOperationException("Interaction diagnostics require an isolated CAPSWRITER_HOME.");
            IndicatorInteractionDiagnostics.StartUnderlay(args, underlay);
            return true;
        }
        if (interaction >= 0 || trayCheck >= 0)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CAPSWRITER_HOME")))
                throw new InvalidOperationException("UI diagnostics require an isolated CAPSWRITER_HOME.");
            int index = interaction >= 0 ? interaction : trayCheck;
            if (index + 1 >= args.Length) throw new ArgumentException("A diagnostics output directory is required.");
            string diagnosticFolder = args[index + 1];
            string error = Path.Combine(diagnosticFolder, interaction >= 0 ? "interaction-error.txt" : "tray-menu-error.txt");
            Directory.CreateDirectory(diagnosticFolder);
            File.Delete(error);
            Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    if (interaction >= 0) await IndicatorInteractionDiagnostics.RunAsync(diagnosticFolder);
                    else await UiRenderer.TrayMenuCheckAsync(diagnosticFolder);
                }
                catch (Exception ex) { File.WriteAllText(error, ex.ToString()); }
                Shutdown();
            });
            return true;
        }
        if (capsule >= 0)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CAPSWRITER_HOME")))
                throw new InvalidOperationException("Capsule diagnostics require an isolated CAPSWRITER_HOME.");
            string capsuleFolder = capsule + 1 < args.Length ? args[capsule + 1] : Path.Combine(AppPaths.BaseDir, "capsule-check");
            Directory.CreateDirectory(capsuleFolder);
            File.Delete(Path.Combine(capsuleFolder, "capsule-error.txt"));
            Dispatcher.BeginInvoke(() =>
            {
                try { CapsuleDiagnostics.Render(capsuleFolder); }
                catch (Exception ex) { File.WriteAllText(Path.Combine(capsuleFolder, "capsule-error.txt"), ex.ToString()); }
                Shutdown();
            });
            return true;
        }
        if (glass >= 0)
        {
            var glassFolder = glass + 1 < args.Length ? args[glass + 1] : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CapsWriter-Next", "diagnostics", "glass-sample");
            Directory.CreateDirectory(glassFolder);
            File.Delete(Path.Combine(glassFolder, "glass-error.txt"));
            Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await GlassDiagnostics.RenderAsync(glassFolder, args.Contains("--indicators-only"), args.Contains("--all-monitors"), args.Contains("--preview-only"));
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(glassFolder, "glass-error.txt"), ex.ToString());
                }
                Shutdown();
            });
            return true;
        }
        FileLog.Start(AppPaths.LogDir);
        ThemeService.Apply(ConfigStore.Load(AppPaths.ConfigFile, FileLog.Warn).Current.General.Theme);
        if (settingsOnly)
        {
            UiRenderer.SettingsOnly(this);
            return true;
        }
        if (sample >= 0)
        {
            var image = sample + 1 < args.Length ? args[sample + 1] : Path.Combine(AppPaths.BaseDir, "indicator.png");
            Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await UiRenderer.IndicatorSampleAsync(image);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(image + ".error.txt", ex.ToString());
                }
                Shutdown();
            });
            return true;
        }
        if (overlays >= 0)
        {
            var report = overlays + 1 < args.Length ? args[overlays + 1] : Path.Combine(AppPaths.BaseDir, "overlays.txt");
            Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await UiRenderer.OverlayCheckAsync(report);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(report + ".error.txt", ex.ToString());
                }
                Shutdown();
            });
            return true;
        }
        if (stress >= 0)
        {
            var file = stress + 1 < args.Length ? args[stress + 1] : Path.Combine(AppPaths.BaseDir, "ui-stress.csv");
            int rounds = stress + 2 < args.Length && int.TryParse(args[stress + 2], out var n) ? n : 20;
            Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await UiRenderer.StressAsync(file, rounds);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(file + ".error.txt", ex.ToString());
                }
                Shutdown();
            });
            return true;
        }
        var folder = render + 1 < args.Length ? args[render + 1] : Path.Combine(AppPaths.BaseDir, "render");
        Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                int scaleAt = Array.IndexOf(args, "--render-scale");
                double scale = scaleAt >= 0 && scaleAt + 1 < args.Length
                    && double.TryParse(args[scaleAt + 1], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                    && parsed >= 1 && parsed <= 3 ? parsed : 1.5;
                await UiRenderer.RenderAsync(folder, scale);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(folder, "render-error.txt"), ex.ToString());
            }
            FileLog.Info("Render: shutting down");
            FileLog.Flush();
            Shutdown();
        });
        return true;
    }

    private static bool ModelPresent(AppConfig config) =>
        CapsWriter.Asr.QwenAsrModel.MissingFiles(AppPaths.ModelDir(config)).Count == 0;

    private void StartHost(ConfigStore store)
    {
        _host = new AppHost(store);
        _host.Start();
        Autostart.Apply(store.Current.General.AutoStart);
        _ = Task.Run(() =>
        {
            OneDriveFiles.Pin(AppPaths.ModelDir(store.Current));
            OneDriveFiles.PinFile(Environment.ProcessPath ?? "");
            OneDriveFiles.PinFile(AppPaths.ConfigFile);
        });

        _toasts = new ToastPresenter(Dispatcher);
        _indicator = new IndicatorController(_host, Dispatcher);
        _host.Notice += message => _toasts.Notify(message);
        _host.Pipeline.RecoveryNotice += message => _toasts.Notify(message, error: true, durationMs: 8000);
        _host.Learner.Learned += message => _toasts.Notify(message);
        // An answer about the selected text is longer than the capsule shows.
        _host.Pipeline.Updated += u =>
        {
            if (u is { Stage: CapsWriter.Platform.Dictation.DictationStage.Done, Answer: true })
                _toasts.Notify(u.Text, durationMs: Math.Clamp(6000 + u.Text.Length * 60, 8000, 30000));
        };
        // Told once when the microphone goes away and once when one is back (the device is prepared again on every
        // dictation while there is none, and the indicator says so each time).
        bool micMissing = false;
        _host.Mic.DeviceOpened += name =>
        {
            if (name.Length == 0 && !micMissing)
                _toasts.Notify("Windows 现在没有可用的麦克风（没接上、被关闭，或电脑合盖后内置麦克风停用了）。接上或打开麦克风后会自动恢复。",
                    error: true, durationMs: 10000);
            else if (name.Length > 0 && micMissing)
                _toasts.Notify("已找到麦克风：" + name);
            micMissing = name.Length == 0;
        };
        _host.AsrStateChanged += state =>
        {
            if (state == CapsWriter.Asr.AsrState.Failed)
                _toasts.Notify($"语音识别引擎不可用：{_host.Asr?.Error}\n请查看错误提示或日志，重试仍失败时可重启软件。", error: true, durationMs: 10000);
        };
        // On a new computer the model first comes down from OneDrive; the download may have started before this.
        var download = new object();
        bool downloading = false;
        void OnDownload()
        {
            lock (download)
            {
                if (_host.ModelDownload is { } d && !downloading)
                {
                    downloading = true;
                    _toasts.Notify($"语音模型（{d.Total / 1073741824.0:F1} GB）还没下载到这台电脑，正在通过 OneDrive 下载。\n下载完成前说的话会排队，完成后再识别；排队太久的结果会放到剪贴板，不会直接输入。",
                        durationMs: 15000);
                }
                else if (_host.ModelDownload is null && downloading)
                {
                    downloading = false;
                    _toasts.Notify("语音模型下载完成，加载好就能识别了");
                }
            }
        }
        _host.ModelDownloadChanged += OnDownload;
        OnDownload();

        _tray = new TrayIcon(_host)
        {
            OpenSettings = OpenSettings,
            TranscribeFiles = PickAndTranscribe,
            Exit = ExitApp,
            Notify = (text, error) => _indicator.Show(text, error),
        };
        FileLog.Info("Ready");
    }

    private static string[] Files(string[] args) =>
        args.Where(a => !a.StartsWith("--", StringComparison.Ordinal) && File.Exists(a)).ToArray();

    private void OnActivated(string[] args)
    {
        if (args.Contains("--quit"))
        {
            ExitApp();
            return;
        }
        var files = Files(args);
        if (files.Length > 0)
            _ = TranscribeAsync(files);
        else if (!args.Contains("--autostart"))
            OpenSettings(null);
    }

    private void OpenSettings(string? tab)
    {
        if (_host is null)
            return;
        if (_settings is { IsLoaded: true })
        {
            _settings.SelectPage(tab);
            if (_settings.WindowState == WindowState.Minimized)
                _settings.WindowState = WindowState.Normal;
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(_host, tab)
        {
            RunWizard = RunWizardAgain,
            RunPractice = RunPractice,
            TranscribeFiles = files =>
            {
                if (files.Length == 0)
                    PickAndTranscribe();
                else
                    _ = TranscribeAsync(files);
            },
        };
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    private void RunWizardAgain()
    {
        if (_host is null)
            return;
        var wizard = new WizardWindow(_host.Config.Current, _host.Hotkeys, host: _host) { Owner = _settings };
        if (wizard.ShowDialog() == true)
        {
            _host.Config.Replace(wizard.Result);
            Autostart.Apply(wizard.Result.General.AutoStart);
            _settings?.Close();
            _indicator?.Show("设置已更新");
        }
    }

    private void RunPractice()
    {
        if (_host is null) return;
        var wizard = new WizardWindow(_host.Config.Current, _host.Hotkeys, host: _host, practiceOnly: true) { Owner = _settings };
        if (wizard.ShowDialog() == true && wizard.ServiceEdited)
            _host.Config.Update(c => c.Llm = ConfigStore.Clone(wizard.Result).Llm);
    }

    private void PickAndTranscribe()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要转录的音视频文件",
            Multiselect = true,
            Filter = "音视频文件|*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.opus;*.wma;*.mp4;*.mkv;*.mov;*.avi;*.webm|所有文件|*.*",
        };
        if (dialog.ShowDialog() == true)
            _ = TranscribeAsync(dialog.FileNames);
    }

    private async Task TranscribeAsync(string[] files)
    {
        if (_host?.Files is not { } transcriber || _toasts is null)
            return;
        var lifetime = _host.Config.Current.Llm.ServiceLifetime;
        await _transcribing.WaitAsync();
        try
        {
            foreach (var file in files)
            {
                if (lifetime.IsCancellationRequested)
                {
                    _toasts.Notify("已切换 AI 服务，停止本批文件转录。", error: true);
                    break;
                }
                _toasts.Notify($"正在转录：{Path.GetFileName(file)}", durationMs: 4000);
                try
                {
                    var result = await Task.Run(() => transcriber.TranscribeAsync(file, lifetime));
                    var outputs = string.Join("、", result.OutputFiles.Select(Path.GetFileName));
                    _toasts.Notify($"转录完成：{Path.GetFileName(file)}\n{result.AudioSeconds:F0} 秒音频，用时 {result.ElapsedSeconds:F0} 秒\n已保存 {outputs}", durationMs: 8000);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    _toasts.Notify("已切换 AI 服务，文件转录已中止。重新转录时将从头开始。", error: true);
                    break;
                }
                catch (Exception ex)
                {
                    FileLog.Error($"Transcribing {file} failed: {ex}");
                    _toasts.Notify($"转录失败：{Path.GetFileName(file)}\n{ex.Message}", error: true, durationMs: 8000);
                }
            }
        }
        finally
        {
            _transcribing.Release();
        }
    }

    private void ExitApp()
    {
        FileLog.Info("Exiting");
        _tray?.Dispose();
        _tray = null;
        try
        {
            _host?.Dispose();
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Shutdown: {ex.Message}");
        }
        _host = null;
        FileLog.Flush();
        _instance?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _host?.Dispose();
        FileLog.Info("Exited");
        FileLog.Flush();
        base.OnExit(e);
    }
}
