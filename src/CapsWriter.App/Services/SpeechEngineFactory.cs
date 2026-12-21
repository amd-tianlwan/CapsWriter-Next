using System;
using System.IO;
using System.Threading;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Logging;

namespace CapsWriter.App.Services;

/// <summary>Shares the isolated speech process and recovery policy between setup and the running app.</summary>
internal static class SpeechEngineFactory
{
    internal static IAsrEngine Load(AppConfig config, string nativeDirectory, CancellationToken cancellation,
        Action<string?> recovery)
    {
        string directory = AppPaths.ModelDir(config);
        var missing = QwenAsrModel.MissingFiles(directory);
        if (missing.Count > 0)
            throw new FileNotFoundException("语音模型文件缺失：" + string.Join("、", missing));
        return new AsrProcessEngine(new QwenAsrOptions
        {
            ModelDirectory = directory,
            UseDirectML = config.Recognition.UseDirectML,
            UseGpuDecoder = config.Recognition.UseGpuDecoder,
        }, (options, timeout, stop) => new AsrChildTransport(Environment.ProcessPath!, nativeDirectory,
            options, timeout, LogLine, cancellation: stop), FileLog.Warn, recovery,
            startupCancellation: cancellation);
    }

    private static void LogLine(string line)
    {
        string text = line.Replace("[asr child] ", "", StringComparison.Ordinal);
        if (text.StartsWith("[ERROR] ", StringComparison.Ordinal)) FileLog.Error(text[8..]);
        else if (text.StartsWith("[WARN] ", StringComparison.Ordinal)) FileLog.Warn(text[7..]);
        else FileLog.Info(text.StartsWith("[INFO] ", StringComparison.Ordinal) ? text[7..] : text);
    }
}
