using System;
using System.IO;
using System.Linq;
using System.Reflection;
using CapsWriter.Core.Logging;

namespace CapsWriter.App.Services;

/// <summary>Where the app keeps its files.</summary>
internal static class AppPaths
{
    /// <summary>The folder of the exe: config.json, diaries, recordings, history and models live here (synced by OneDrive).</summary>
    public static string BaseDir { get; } =
        Environment.GetEnvironmentVariable("CAPSWRITER_HOME") is { Length: > 0 } home
            ? home
            : Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    /// <summary>Machine-local files that must not sync: extracted native libraries and temporary audio.</summary>
    public static string LocalDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CapsWriter-Next");

    public static string ConfigFile => Path.Combine(BaseDir, "config.json");
    public static string HistoryDir => Path.Combine(BaseDir, "history");
    public static string LogDir => Path.Combine(BaseDir, "logs");
    public static string TempDir => Path.Combine(LocalDir, "temp");

    public const string ModelRelativeDir = @"models\Qwen3-ASR\Qwen3-ASR-1.7B";

    public static string DefaultModelDir => Path.Combine(BaseDir, ModelRelativeDir);

    /// <summary>The speech model folder: CAPSWRITER_MODEL_DIR, then the configured folder, then the default.</summary>
    public static string ModelDir(Core.Config.AppConfig config) =>
        Environment.GetEnvironmentVariable("CAPSWRITER_MODEL_DIR") is { Length: > 0 } env ? env
        : config.Recognition.ModelDirectory is { Length: > 0 } configured ? configured
        : DefaultModelDir;

    /// <summary>
    /// The voice model of the filter of other voices (tools\fetch-voice-model.ps1): CAPSWRITER_VOICE_MODEL, then the
    /// 3D-Speaker folder next to the speech model's family folder (models\3D-Speaker beside models\Qwen3-ASR).
    /// </summary>
    public static string VoiceModelFile(Core.Config.AppConfig config)
    {
        if (Environment.GetEnvironmentVariable("CAPSWRITER_VOICE_MODEL") is { Length: > 0 } env) return env;
        string speech = Path.TrimEndingDirectorySeparator(ModelDir(config));
        string family = Path.GetDirectoryName(speech) ?? speech;
        return Path.Combine(Path.GetDirectoryName(family) ?? family, VoiceModelFolder, CapsWriter.Asr.Voice.SpeakerEmbedder.ModelFile);
    }

    public const string VoiceModelFolder = "3D-Speaker";

    /// <summary>The user's voice, learned from their dictations; in the data folder, so it follows them to another computer.</summary>
    public static string VoiceProfileFile => Path.Combine(BaseDir, "voice", "profile.json");

    /// <summary>Where the old CapsWriter-Offline keeps the same model, if it is installed next to this app.</summary>
    public static string? OldModelDir()
    {
        var candidates = new[]
        {
            Path.Combine(Path.GetDirectoryName(BaseDir) ?? BaseDir, "CapsWriter-Offline", ModelRelativeDir),
            Path.Combine(Environment.GetEnvironmentVariable("OneDriveCommercial") ?? "", "Apps", "CapsWriter-Offline", ModelRelativeDir),
            Path.Combine(Environment.GetEnvironmentVariable("OneDrive") ?? "", "Apps", "CapsWriter-Offline", ModelRelativeDir),
        };
        return candidates.FirstOrDefault(d => d.Length > 0 && CapsWriter.Asr.QwenAsrModel.MissingFiles(d).Count == 0);
    }

    /// <summary>
    /// The directory with llama.cpp, ONNX Runtime and DirectML. Development builds have them next to the exe; the
    /// single-file exe carries them in CapsWriter.NativeAssets and extracts them once per version.
    /// </summary>
    public static string PrepareNativeLibraries()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "llama.dll")))
            return AppContext.BaseDirectory;

        var assembly = Assembly.Load("CapsWriter.NativeAssets");
        var resources = assembly.GetManifestResourceNames().Where(n => n.StartsWith("native/", StringComparison.Ordinal)).ToList();
        var version = assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];
        var root = Path.Combine(LocalDir, "runtime");
        var dir = Path.Combine(root, version);
        var marker = Path.Combine(dir, ".complete");
        if (File.Exists(marker))
            return dir;

        Directory.CreateDirectory(dir);
        foreach (var name in resources)
        {
            var target = Path.Combine(dir, name["native/".Length..]);
            var temp = target + ".part";
            using (var input = assembly.GetManifestResourceStream(name)!)
            using (var output = File.Create(temp))
                input.CopyTo(output);
            File.Move(temp, target, overwrite: true);
        }
        File.WriteAllText(marker, DateTime.Now.ToString("O"));
        FileLog.Info($"Extracted {resources.Count} native libraries to {dir}");

        foreach (var old in Directory.GetDirectories(root).Where(d => !string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                Directory.Delete(old, true);
            }
            catch (Exception)
            {
                // Still loaded by a running older instance; removed next time.
            }
        }
        return dir;
    }
}
