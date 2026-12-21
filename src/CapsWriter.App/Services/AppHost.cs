using System;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using CapsWriter.Asr;
using CapsWriter.Asr.Native;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Logging;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Files;
using CapsWriter.Platform.Input;
using CapsWriter.Platform.Llm;
using CapsWriter.Platform.Net;
using CapsWriter.Platform.Output;

namespace CapsWriter.App.Services;

/// <summary>Creates the services, wires them together and applies setting changes to them.</summary>
internal sealed class AppHost : IDisposable
{
    public ConfigStore Config { get; }
    public TextProcessor TextProcessor { get; } = new();
    public ClipboardService Clipboard { get; } = new();
    public TextOutput Output { get; }
    public ChatClient Chat { get; } = new();
    public LlmRunner Llm { get; }
    public DictationHistory History { get; }
    public MicCapture Mic { get; } = new();
    public AsrWorker? Asr { get; private set; }
    public DictationRecorder? Recorder { get; private set; }
    public HotkeyService? Hotkeys { get; private set; }
    public DictationPipeline Pipeline { get; }
    public GlossaryLearner Learner { get; }
    public ChatContactLearner Contacts { get; }
    public FileTranscriber? Files { get; private set; }
    public VoiceFilterService Voice { get; }

    private UdpController? _udp;
    private string _udpKey = "";

    public event Action<AsrState>? AsrStateChanged;
    public event Action<string>? Notice;

    /// <summary>Model files OneDrive has not brought to this computer yet, being downloaded: bytes so far and total; null otherwise.</summary>
    public (long Done, long Total)? ModelDownload { get; private set; }

    /// <summary>The download started, moved on by a percent, or ended (raised on the speech worker thread).</summary>
    public event Action? ModelDownloadChanged;

    public int? ModelDownloadPercent => ModelDownload is { } d ? (d.Total > 0 ? (int)(d.Done * 100 / d.Total) : 0) : null;

    public AppHost(ConfigStore config)
    {
        Config = config;
        Clipboard.Log = FileLog.Info;
        Output = new TextOutput(Clipboard) { Log = FileLog.Info };
        Llm = new LlmRunner(Chat);
        if (Chat.Codex is CodexClient codex)
        {
            codex.Log = FileLog.Info;
            codex.Upgraded += (old, next) =>
            {
                if (!Config.Current.Llm.UseCodex || Config.Current.Llm.Codex != old) return;
                try
                {
                    Config.Update(c =>
                    {
                        if (c.Llm.UseCodex && c.Llm.Codex == old) c.Llm.Codex = next;
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    FileLog.Warn($"Failed to save Codex upgrade: {ex.GetType().Name}");
                    Notice?.Invoke($"本次使用 {next.Model}，未能保存升级设置。");
                    return;
                }
                if (Config.Current.Llm.UseCodex && Config.Current.Llm.Codex == next)
                    Notice?.Invoke($"Codex 已按官方推荐从 {old.Model} 升级至 {next.Model}。");
            };
        }
        History = new DictationHistory(AppPaths.HistoryDir, retention: config.Current.Retention) { Log = FileLog.Warn };
        FileLog.Configure(config.Current.Retention);
        TextProcessor.Update(config.Current.Hotwords);
        // CAPSWRITER_DRY_RUN=1 (end-to-end tests): results go to the log instead of the focused window.
        ITextOutput output = Environment.GetEnvironmentVariable("CAPSWRITER_DRY_RUN") == "1" ? new LogOnlyOutput() : Output;
        Pipeline = new DictationPipeline(config, TextProcessor, output, Llm, History, AppPaths.BaseDir)
        {
            Log = FileLog.Info,
            ProbeFocus = () => FocusProbe.Probe(),
            CaptureTarget = Desktop.Instance.Target,
        };
        _ = Task.Run(() =>
        {
            if (Pipeline.PrepareSamples()) History.Maintain();
        });
        Learner = new GlossaryLearner(config, History, Chat) { Log = FileLog.Info };
        Pipeline.CorrectionRecorded += Learner.NotifyCorrection;
        Contacts = new ChatContactLearner(config, History, Chat) { Log = FileLog.Info };
        Pipeline.ChatMessageSent += Contacts.Notify;
        Mic.Log = FileLog.Info;
        Voice = new VoiceFilterService(AppPaths.VoiceModelFile(config.Current), AppPaths.VoiceProfileFile, AppPaths.BaseDir, LoadVoiceModel)
        {
            Enabled = () => Config.Current.Recognition.FilterOtherVoices,
            Log = FileLog.Info,
        };
        Config.Changed += Apply;
    }

    /// <summary>
    /// The speech model runs in its own process; this one loads ONNX Runtime only for the small voice model, on the
    /// CPU, because the filter works on the audio as it arrives here.
    /// </summary>
    private CapsWriter.Asr.Voice.ISpeakerEmbedder LoadVoiceModel()
    {
        NativeRuntime.Initialize(_nativeDirectory);
        return new CapsWriter.Asr.Voice.SpeakerEmbedder(AppPaths.VoiceModelFile(Config.Current));
    }

    public bool ModelPresent => QwenAsrModel.MissingFiles(AppPaths.ModelDir(Config.Current)).Count == 0;

    /// <summary>Starts recording, recognition and hotkeys. The speech model loads in the background.</summary>
    public void Start()
    {
        var cfg = Config.Current;
        _nativeDirectory = AppPaths.PrepareNativeLibraries();
        Asr = new AsrWorker(LoadEngine) { Log = FileLog.Info };
        Asr.StateChanged += s => AsrStateChanged?.Invoke(s);
        Mic.Start(cfg.Microphone.DevicePriority);
        Recorder = new DictationRecorder(Mic, Asr, RecorderSettings) { Log = FileLog.Info };
        Recorder.Started += (_, _, _) =>
        {
            if (Config.Current.Llm.UseCodex) return;
            Pipeline.Warmup();
            var idle = Config.Current.Recognition.WarmupIdleMinutes;
            if (idle > 0)
                Asr?.WarmupIfIdle(TimeSpan.FromMinutes(idle));
        };
        Recorder.Finished += Pipeline.Enqueue;
        Pipeline.Updated += update =>
        {
            if (update.Stage == DictationStage.Done && Config.Current.Llm is { UseCodex: true } llm &&
                Chat.Codex is CodexClient client)
                _ = Task.Run(() => client.WarmStandbyAsync(llm.ServiceLifetime));
        };
        Hotkeys = new HotkeyService(Recorder) { Log = FileLog.Info, ReadSelection = Output.ReadSelectionAsync };
        Hotkeys.StopKeyPressed += Pipeline.Stop;
        Hotkeys.Apply(cfg.Hotkeys);
        Files = new FileTranscriber(Asr, TextProcessor, Config)
        {
            Log = FileLog.Info, Codex = Chat.Codex,
            DictationBusy = () => Recorder.IsRecording || Pipeline.Processing,
        };
        _ = Voice.Start();

        ApplyUdp(cfg);
        Pipeline.PrimeCache();
        Learner.Start();
        Contacts.Start();
    }

    private string _nativeDirectory = "";

    private IAsrEngine LoadEngine(CancellationToken cancellation)
    {
        var directory = AppPaths.ModelDir(Config.Current);
        DownloadModel(directory);
        return SpeechEngineFactory.Load(Config.Current, _nativeDirectory, cancellation, detail => Asr?.SetRecovery(detail));
    }

    /// <summary>On a new computer the 2 GB model is still in the cloud: get it before loading, and say so.</summary>
    private void DownloadModel(string dir)
    {
        var cloud = QwenAsrModel.Files.Select(f => Path.Combine(dir, f)).Where(OneDriveFiles.IsCloudOnly).ToList();
        if (cloud.Count == 0)
            return;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long size = cloud.Sum(f => new FileInfo(f).Length);
        FileLog.Info($"Speech model files are not on this computer yet, downloading {size / (1 << 20)} MB through OneDrive: {string.Join(", ", cloud.Select(Path.GetFileName))}");
        // OneDrive may hand over a file only once all of it arrived, so the start is announced before the first byte.
        ModelDownload = (0, size);
        ModelDownloadChanged?.Invoke();
        int percent = 0;
        try
        {
            OneDriveFiles.Download(cloud, (done, total) =>
            {
                ModelDownload = (done, total);
                int now = total > 0 ? (int)(done * 100 / total) : 100;
                if (now == percent)
                    return;
                percent = now;
                ModelDownloadChanged?.Invoke();
            });
            FileLog.Info($"Speech model downloaded in {watch.Elapsed.TotalSeconds:F0}s");
        }
        finally
        {
            ModelDownload = null;
            ModelDownloadChanged?.Invoke();
        }
    }

    private RecorderSettings RecorderSettings()
    {
        var cfg = Config.Current;
        return new RecorderSettings
        {
            Snapshot = cfg,
            Codex = Chat.Codex,
            CandidateContext = Pipeline.CandidateContext,
            ThresholdSeconds = cfg.Hotkeys.ThresholdSeconds,
            SaveAudio = cfg.General.SaveAudio,
            BaseDir = AppPaths.BaseDir,
            TempDir = AppPaths.TempDir,
            Asr = AsrOptionsFactory.From(cfg, isFile: false, Voice),
        };
    }

    private void Apply(AppConfig cfg)
    {
        FileLog.Configure(cfg.Retention);
        _ = History.ScheduleRetention(cfg.Retention);
        FileLog.Level = FileLog.Parse(cfg.Advanced.LogLevel);
        TextProcessor.Update(cfg.Hotwords);
        Hotkeys?.Apply(cfg.Hotkeys);
        Mic.SetPriority(cfg.Microphone.DevicePriority);
        ApplyUdp(cfg);
        Pipeline.PrimeCache();
        Learner.NotifyCorrection();
    }

    private void ApplyUdp(AppConfig cfg)
    {
        var key = cfg.Advanced.UdpControl ? $"{cfg.Advanced.UdpControlAddress}:{cfg.Advanced.UdpControlPort}" : "";
        if (key == _udpKey)
            return;
        _udp?.Dispose();
        _udp = null;
        _udpKey = key;
        if (key.Length == 0 || Hotkeys is null)
            return;
        try
        {
            var endpoint = new IPEndPoint(IPAddress.Parse(cfg.Advanced.UdpControlAddress), cfg.Advanced.UdpControlPort);
            _udp = new UdpController(endpoint, Hotkeys.ExternalStart, Hotkeys.ExternalStop, FileLog.Info);
        }
        catch (Exception ex)
        {
            FileLog.Warn($"UDP control could not start on {key}: {ex.Message}");
        }
    }

    private sealed class LogOnlyOutput : ITextOutput
    {
        public System.Threading.Tasks.Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, System.Threading.CancellationToken ct = default)
        {
            FileLog.Info($"[dry run] output to {app}: {text}");
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public System.Threading.Tasks.Task TypeAsync(string text, System.Threading.CancellationToken ct = default)
        {
            FileLog.Info($"[dry run] type: {text}");
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public System.Threading.Tasks.Task PasteAsync(string text, bool restoreClipboard, System.Threading.CancellationToken ct = default)
        {
            FileLog.Info($"[dry run] paste: {text}");
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public System.Threading.Tasks.Task CopyAsync(string text, System.Threading.CancellationToken ct = default)
        {
            FileLog.Info($"[dry run] copy: {text}");
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public System.Threading.Tasks.Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard,
            System.Threading.CancellationToken ct = default)
        {
            FileLog.Info($"[dry run] replace {selection.Text.Length} chars in {selection.App}: {text}");
            return System.Threading.Tasks.Task.FromResult(ReplaceOutcome.Replaced);
        }
    }

    public void Dispose()
    {
        Config.Changed -= Apply;
        _udp?.Dispose();
        Hotkeys?.Dispose();
        Recorder?.Dispose();
        Mic.Dispose();
        Learner.Dispose();
        Contacts.Dispose();
        Pipeline.Dispose();
        (Chat.Codex as CodexClient)?.Dispose();
        Asr?.Dispose();
        Voice.Dispose();
        Clipboard.Dispose();
    }
}
