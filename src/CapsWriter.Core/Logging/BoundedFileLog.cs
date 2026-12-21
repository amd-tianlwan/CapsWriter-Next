using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CapsWriter.Core.Config;

namespace CapsWriter.Core.Logging;

/// <summary>A bounded producer queue and byte-based rolling files, isolated to one machine's filename.</summary>
public sealed partial class BoundedFileLog : IDisposable
{
    private sealed record Work(string? Line, TaskCompletionSource? Flushed = null);
    private readonly BlockingCollection<Work> _queue;
    private readonly Thread _writer;
    private readonly TimeProvider _time;
    private RetentionSettings _settings;
    private int _disposed, _failures;
    private long _dropped;
    private DateTime _lastPruned;
    private int _pruneVersion, _lastPrunedVersion = -1;
    public string FilePath { get; }
    public int Failures => Volatile.Read(ref _failures);
    public int QueueCapacity { get; }
    internal Action? BeforeWrite { get; set; }
    internal Action<string, string> ReplaceFile { get; set; } = (temporary, target) => File.Replace(temporary, target, null);

    [GeneratedRegex(@"(?i)\b(api[-_ ]?key|authorization|access_token|password|secret)\s*[:=]\s*(?:Bearer\s+)?[^\s,;\\]+")]
    private static partial Regex Secrets();

    public BoundedFileLog(string filePath, RetentionSettings? settings = null, TimeProvider? time = null)
    {
        FilePath = filePath;
        _settings = settings?.Clone() ?? new();
        Validate(_settings);
        _time = time ?? TimeProvider.System;
        QueueCapacity = _settings.LogQueueEntries;
        _queue = new(QueueCapacity);
        _writer = new Thread(Write) { IsBackground = true, Name = "log-writer", Priority = ThreadPriority.BelowNormal };
        _writer.Start();
    }

    public void Configure(RetentionSettings settings)
    {
        var copy = settings.Clone();
        Validate(copy);
        Volatile.Write(ref _settings, copy);
        Interlocked.Increment(ref _pruneVersion);
    }

    private static void Validate(RetentionSettings settings)
    {
        if (settings.LogMaxBytes < 96 || settings.LogFileCount < 1 || settings.LogDays < 1 || settings.LogEntryMaxBytes < 96 || settings.LogQueueEntries < 1)
            throw new ArgumentOutOfRangeException(nameof(settings));
    }

    public bool Add(LogLevel level, string message)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        var line = Format(level, message);
        try
        {
            if (_queue.TryAdd(new(line))) return true;
        }
        catch (InvalidOperationException) { return false; }
        Interlocked.Increment(ref _dropped);
        return false;
    }

    private string Format(LogLevel level, string message)
    {
        var settings = Volatile.Read(ref _settings);
        int max = (int)Math.Min(settings.LogMaxBytes, settings.LogEntryMaxBytes);
        string tag = level switch { LogLevel.Debug => "DEBUG", LogLevel.Info => "INFO ", LogLevel.Warning => "WARN ", _ => "ERROR" };
        string prefix = $"{_time.GetLocalNow():yyyy-MM-dd HH:mm:ss.fff} {tag} ";
        const string truncated = " [truncated]";
        int budget = Math.Max(0, max - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(truncated) - 1);
        var body = new StringBuilder(Math.Min(message.Length, budget));
        int bytes = 0;
        bool clipped = false;
        foreach (var rune in message.EnumerateRunes())
        {
            string piece = rune.Value switch { '\r' => "\\r", '\n' => "\\n", _ => rune.ToString() };
            int size = Encoding.UTF8.GetByteCount(piece);
            if (bytes + size > budget) { clipped = true; break; }
            body.Append(piece);
            bytes += size;
        }
        string safe = Secrets().Replace(body.ToString(), "$1=[redacted]");
        if (Encoding.UTF8.GetByteCount(safe) > budget)
        {
            var shortened = new StringBuilder();
            int used = 0;
            foreach (var rune in safe.EnumerateRunes())
            {
                if (used + rune.Utf8SequenceLength > budget) break;
                shortened.Append(rune.ToString());
                used += rune.Utf8SequenceLength;
            }
            safe = shortened.ToString();
            clipped = true;
        }
        return prefix + safe + (clipped ? truncated : "") + "\n";
    }

    private void Write()
    {
        try
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                if (work.Flushed is { } flushed) { flushed.TrySetResult(); continue; }
                try
                {
                    BeforeWrite?.Invoke();
                    long dropped = Interlocked.Exchange(ref _dropped, 0);
                    if (dropped > 0) Append(Format(LogLevel.Warning, $"Log queue full; dropped {dropped} entries"));
                    Append(work.Line!);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Interlocked.Increment(ref _failures); }
            }
        }
        finally { _queue.Dispose(); }
    }

    private void Append(string line)
    {
        var settings = Volatile.Read(ref _settings);
        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var now = _time.GetUtcNow().UtcDateTime;
        int version = Volatile.Read(ref _pruneVersion);
        if (_lastPruned.Date != now.Date || _lastPrunedVersion != version)
        {
            Prune(settings, now);
            _lastPruned = now;
            _lastPrunedVersion = version;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        // Settings may shrink while older, larger entries are already queued.
        if (bytes.Length > settings.LogMaxBytes)
            bytes = Encoding.UTF8.GetBytes(Format(LogLevel.Warning, "Queued log entry exceeded the new file-size limit"));
        long length = File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0;
        if (RetentionPolicy.MustRotateLog(length, bytes.Length, settings.LogMaxBytes))
        {
            for (int i = settings.LogFileCount - 1; i >= 1; i--)
            {
                var source = FilePath + "." + i.ToString(CultureInfo.InvariantCulture);
                if (!File.Exists(source)) continue;
                if (i == settings.LogFileCount - 1) File.Delete(source);
                else File.Move(source, FilePath + "." + (i + 1).ToString(CultureInfo.InvariantCulture), true);
            }
            if (settings.LogFileCount == 1) File.Delete(FilePath);
            else File.Move(FilePath, FilePath + ".1", true);
        }
        using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes);
    }

    private void Prune(RetentionSettings settings, DateTime now)
    {
        foreach (var path in Directory.GetFiles(Path.GetDirectoryName(FilePath)!, Path.GetFileName(FilePath) + "*"))
        {
            bool active = string.Equals(path, FilePath, StringComparison.OrdinalIgnoreCase);
            string suffix = path.Length > FilePath.Length ? path[FilePath.Length..] : "";
            bool archive = suffix.StartsWith('.') && int.TryParse(suffix.AsSpan(1), out int number) && number > 0;
            if (!active && !archive) continue;
            if (RetentionPolicy.IsExpired(File.GetLastWriteTimeUtc(path), now, settings.LogDays) ||
                archive && int.Parse(suffix.AsSpan(1), CultureInfo.InvariantCulture) >= settings.LogFileCount)
                File.Delete(path);
            else if (new FileInfo(path).Length > settings.LogMaxBytes)
            {
                if (active) TrimActiveTail(settings.LogMaxBytes);
                else File.Delete(path);
            }
        }
    }

    private void TrimActiveTail(long maxBytes)
    {
        byte[] tail;
        using (var input = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            int length = (int)Math.Min(input.Length, maxBytes);
            tail = new byte[length];
            input.Seek(-length, SeekOrigin.End);
            input.ReadExactly(tail);
        }
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var utf8 = new UTF8Encoding(false, true);
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // The first fragment may start inside a UTF-8 character or a line; only complete lines survive.
                int start = Array.IndexOf(tail, (byte)'\n') + 1;
                if (start > 0)
                    for (int i = start; i < tail.Length; i++)
                    {
                        if (tail[i] != '\n') continue;
                        try { utf8.GetCharCount(tail.AsSpan(start, i - start + 1)); output.Write(tail.AsSpan(start, i - start + 1)); }
                        catch (DecoderFallbackException) { }
                        start = i + 1;
                    }
                output.Flush(flushToDisk: true);
            }
            ReplaceFile(temporary, FilePath);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public bool Flush(TimeSpan? timeout = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return true;
        var wait = timeout ?? TimeSpan.FromSeconds(2);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try { return _queue.TryAdd(new(null, finished), wait) && finished.Task.Wait(wait); }
        catch (InvalidOperationException) { return false; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.CompleteAdding();
        if (Thread.CurrentThread != _writer) _writer.Join(TimeSpan.FromSeconds(3));
    }
}
