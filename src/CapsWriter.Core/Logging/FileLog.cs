using System.Text.RegularExpressions;
using CapsWriter.Core.Config;

namespace CapsWriter.Core.Logging;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

/// <summary>
/// Application log in logs/capswriter-&lt;COMPUTERNAME&gt;.log (one file per machine, since the folder syncs through
/// OneDrive). A bounded background sink applies the configured byte/count/age limits.
/// </summary>
public static partial class FileLog
{
    private static readonly Lock Gate = new();
    private static BoundedFileLog? _sink;

    public static string? FilePath { get; private set; }
    public static string SessionId { get; } = Guid.NewGuid().ToString("N");
    public static LogLevel Level { get; set; } = LogLevel.Info;

    [GeneratedRegex(@"[^\w.-]+")]
    private static partial Regex Unsafe();

    public static void Start(string directory, RetentionSettings? settings = null)
    {
        lock (Gate)
        {
            if (_sink is not null) return;
            var machine = Unsafe().Replace(Environment.GetEnvironmentVariable("COMPUTERNAME") ?? Environment.MachineName, "_");
            FilePath = Path.Combine(directory, $"capswriter-{machine}.log");
            _sink = new BoundedFileLog(FilePath, settings);
            _sink.Add(LogLevel.Info, $"Diagnostic session started id={SessionId}");
        }
    }

    public static void Configure(RetentionSettings settings) => _sink?.Configure(settings);

    public static LogLevel Parse(string? level) => level?.ToLowerInvariant() switch
    {
        "debug" => LogLevel.Debug,
        "warning" or "warn" => LogLevel.Warning,
        "error" => LogLevel.Error,
        _ => LogLevel.Info,
    };

    public static void Debug(string message) => Add(LogLevel.Debug, message);
    public static void Info(string message) => Add(LogLevel.Info, message);
    public static void Warn(string message) => Add(LogLevel.Warning, message);
    public static void Error(string message) => Add(LogLevel.Error, message);

    private static void Add(LogLevel level, string message)
    {
        if (level < Level)
            return;
        _sink?.Add(level, message);
    }

    /// <summary>Writes out what is queued (on exit).</summary>
    public static void Flush()
    {
        _sink?.Flush();
    }
}
