using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CapsWriter.Core.Config;
using CapsWriter.Core.Logging;

namespace CapsWriter.Core.Memory;

/// <param name="Scene">The <see cref="Llm.SceneKind"/> the dictation was tidied up for; <paramref name="Title"/>: its window title.</param>
public sealed record HistoryItem(string Time, string Asr, string Output, string? Raw, string? App, bool Polished = true, string? Source = null,
    long RecordingId = 0, string? SessionId = null, EditCorrection? Correction = null, string? Scene = null, string? Title = null, string? Surface = null,
    string? ChatKey = null);

/// <summary>Bounded JSONL history; only the current machine's shard is compacted, other shards are read-only.</summary>
public sealed partial class DictationHistory
{
    private static readonly Lock Gate = new();
    private static readonly UTF8Encoding Utf8 = new(false);
    private const int MaximumLineBytes = RetentionPolicy.MaximumHistoryLineBytes;
    private readonly TimeProvider _time;
    private RetentionSettings _retention;
    private DateTime _maintainedDate;
    private int _knownCount = -1;
    private long _knownBytes = -1;
    private long _retentionRevision;
    public string Device => Path.GetFileNameWithoutExtension(FilePath)["history-".Length..];
    public string Directory { get; }
    public string FilePath { get; }
    public Action<string>? Log { get; set; }
    internal Action<string, string> ReplaceFile { get; set; } = (temporary, target) =>
    {
        if (File.Exists(target)) File.Replace(temporary, target, null);
        else File.Move(temporary, target);
    };

    [GeneratedRegex(@"[^\w.-]+")]
    private static partial Regex Unsafe();

    public DictationHistory(string directory, string? machineName = null, RetentionSettings? retention = null, TimeProvider? time = null)
    {
        Directory = directory;
        var name = machineName ?? Environment.GetEnvironmentVariable("COMPUTERNAME") ?? Environment.MachineName;
        FilePath = Path.Combine(directory, $"history-{Unsafe().Replace(string.IsNullOrEmpty(name) ? "unknown" : name, "_")}.jsonl");
        _retention = retention?.Clone() ?? new();
        Validate(_retention);
        _time = time ?? TimeProvider.System;
    }

    private static void Validate(RetentionSettings settings)
    {
        if (settings.HistoryDays < 1 || settings.HistoryMaxItems < 1 || settings.HistoryMaxBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(settings));
    }

    public void ApplyRetention(RetentionSettings settings)
    {
        var copy = settings.Clone();
        Validate(copy);
        long revision = Interlocked.Increment(ref _retentionRevision);
        lock (Gate)
        {
            if (revision != Volatile.Read(ref _retentionRevision)) return;
            Volatile.Write(ref _retention, copy);
            _knownCount = -1;
            MaintainCore();
        }
    }

    public Task<bool> ScheduleRetention(RetentionSettings settings)
    {
        var copy = settings.Clone();
        Validate(copy);
        long revision = Interlocked.Increment(ref _retentionRevision);
        return Task.Run(() =>
        {
            lock (Gate)
            {
                if (revision != Volatile.Read(ref _retentionRevision)) return false;
                Volatile.Write(ref _retention, copy);
                _knownCount = -1;
                return MaintainCore();
            }
        });
    }

    public void Record(string asr, string output, string raw = "", string app = "", bool polished = true, string source = "", long recordingId = 0,
        EditCorrection? correction = null, string scene = "", string title = "", string surface = "", string? chatKey = null)
    {
        try { RecordCore(asr, output, raw, app, polished, source, recordingId, correction, scene, title, surface, Llm.ChatIdentity.StoredKey(chatKey)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Log?.Invoke($"History save failed; dictation output is unaffected: {ex.GetType().Name}"); }
    }

    private void RecordCore(string asr, string output, string raw, string app, bool polished, string source, long recordingId, EditCorrection? correction,
        string scene, string title, string surface, string? chatKey)
    {
        if (string.IsNullOrEmpty(asr) || string.IsNullOrEmpty(output)) return;
        if ((long)asr.Length + output.Length + raw.Length + app.Length + source.Length + scene.Length + title.Length + surface.Length > MaximumLineBytes)
        {
            Log?.Invoke("History entry omitted: source text exceeds the per-entry limit");
            return;
        }
        var sb = new StringBuilder("{");
        Field(sb, "t", _time.GetLocalNow().ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), first: true);
        Field(sb, "asr", asr);
        Field(sb, "out", output);
        if (raw.Length > 0 && raw != asr) Field(sb, "raw", raw);
        if (app.Length > 0) Field(sb, "app", app);
        if (scene.Length > 0) Field(sb, "scene", scene);
        if (surface.Length > 0) Field(sb, "surface", surface);
        if (chatKey != null) Field(sb, "chat_key", chatKey);
        if (title.Length > 0) Field(sb, "title", title);
        if (source.Length > 0) Field(sb, "src", source);
        if (correction is { Valid: true } && source.Length > 0 && !polished)
            sb.Append(", \"correction\": ").Append(JsonSerializer.Serialize(correction));
        if (recordingId > 0)
        {
            sb.Append(", \"id\": ").Append(recordingId.ToString(CultureInfo.InvariantCulture));
            Field(sb, "session", FileLog.SessionId);
        }
        if (!polished) sb.Append(", \"p\": false");
        sb.Append('}');
        string line = sb.ToString();
        int bytes = Utf8.GetByteCount(line) + 1;
        lock (Gate)
        {
            if (!RetentionPolicy.HistoryEntryFits(bytes, _retention.HistoryMaxBytes))
            {
                Log?.Invoke($"History entry omitted: {bytes} bytes exceeds its retention limit");
                return;
            }
            System.IO.Directory.CreateDirectory(Directory);
            long size = File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0;
            if (_knownCount < 0 || _maintainedDate != _time.GetLocalNow().Date || size != _knownBytes)
                if (!MaintainCore()) return;
            size = File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0;
            bool separator = false;
            if (size > 0)
            {
                using var tail = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                tail.Seek(-1, SeekOrigin.End);
                separator = tail.ReadByte() != '\n';
            }
            if (RetentionPolicy.MustCompactHistory(size, _knownCount, bytes + (separator ? 1 : 0), _retention.HistoryMaxBytes, _retention.HistoryMaxItems))
            {
                MaintainCore(line);
                return;
            }
            File.AppendAllText(FilePath, (separator ? "\n" : "") + line + "\n", Utf8);
            _knownCount++;
            _knownBytes = size + bytes + (separator ? 1 : 0);
        }
    }

    public bool Maintain()
    {
        lock (Gate) return MaintainCore();
    }

    private bool MaintainCore(string? additional = null)
    {
        try
        {
            var window = new Window(_retention.HistoryMaxItems, _retention.HistoryMaxBytes);
            long lines = 0;
            bool expired = false;
            if (File.Exists(FilePath))
                foreach (var line in ReadLines(FilePath))
                {
                    lines++;
                    if (Parse(line) is { } item)
                    {
                        if (Recent(item.Time)) window.Add(item, line);
                        else expired = true;
                    }
                }
            if (additional is not null && Parse(additional) is { } extra) window.Add(extra, additional);
            var rows = window.Rows;
            long originalBytes = File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0;
            bool rewrite = additional is not null || lines > _retention.HistoryMaxItems || originalBytes > _retention.HistoryMaxBytes || expired;
            if (rewrite && (File.Exists(FilePath) || additional is not null))
            {
                System.IO.Directory.CreateDirectory(Directory);
                string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        foreach (var row in rows) stream.Write(Utf8.GetBytes(row.Line + "\n"));
                        stream.Flush(flushToDisk: true);
                    }
                    ReplaceFile(temporary, FilePath);
                }
                finally
                {
                    try { File.Delete(temporary); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            _knownCount = rewrite ? rows.Count : (int)Math.Min(lines, int.MaxValue);
            _knownBytes = File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0;
            _maintainedDate = _time.GetLocalNow().Date;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke($"History retention failed; previous file kept: {ex.GetType().Name}");
            _knownCount = -1;
            return false;
        }
    }

    internal static void ForgetSamples(string directory, HashSet<DictationSample> retired)
    {
        if (!System.IO.Directory.Exists(directory)) return;
        lock (Gate)
        {
            foreach (var path in System.IO.Directory.EnumerateFiles(directory, "history-*.jsonl"))
            {
                string device = Path.GetFileNameWithoutExtension(path)["history-".Length..];
                var mine = retired.Where(s => s.Device == device).ToArray();
                if (mine.Length == 0) continue;
                if (!SampleFiles.IsSafe(Path.GetDirectoryName(directory)!, path)) continue;
                var ids = mine.Where(s => s.Number > 0).Select(s => (s.Session, s.Number)).ToHashSet();
                var legacy = mine.Where(s => s.LegacyTime != null).Select(s => (s.LegacyTime, s.Input, s.Output)).ToHashSet();
                var lines = File.ReadAllLines(path);
                var keep = lines.Where(l => Parse(l) is not { Source: null } row ||
                    !(row.SessionId != null && row.RecordingId > 0 ? ids.Contains((row.SessionId, row.RecordingId)) : legacy.Contains((row.Time, row.Asr, row.Output)))).ToArray();
                if (keep.Length < lines.Length) SampleFiles.AtomicWrite(path, string.Join("\n", keep) + (keep.Length == 0 ? "" : "\n"));
            }
        }
    }

    public List<HistoryItem> Load(string since = "", int limit = 0, bool polishedOnly = false, Func<HistoryItem, bool>? filter = null)
    {
        // Atomic replacement and shared read handles allow UI readers to avoid waiting on a compaction writer.
        var settings = Volatile.Read(ref _retention);
        int count = limit > 0 ? Math.Min(limit, settings.HistoryMaxItems) : settings.HistoryMaxItems;
        var window = new Window(count, settings.HistoryMaxBytes);
        if (!System.IO.Directory.Exists(Directory)) return [];
        foreach (var path in System.IO.Directory.GetFiles(Directory, "history-*.jsonl").OrderBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                foreach (var line in ReadLines(path, settings.HistoryMaxBytes))
                {
                    if (Parse(line) is not { } item || !RetentionPolicy.KeepHistoryTime(item.Time, _time.GetLocalNow().DateTime, settings.HistoryDays) || polishedOnly && !item.Polished ||
                        since.Length > 0 && string.CompareOrdinal(item.Time, since) <= 0 || filter != null && !filter(item)) continue;
                    window.Add(item, line);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return window.Rows.Select(row => row.Item).ToList();
    }

    private bool Recent(string value) => RetentionPolicy.KeepHistoryTime(value, _time.GetLocalNow().DateTime, _retention.HistoryDays);

    private IEnumerable<string> ReadLines(string path, long? byteBudget = null)
    {
        long budget = byteBudget ?? _retention.HistoryMaxBytes;
        int limit = (int)Math.Min(MaximumLineBytes, budget);
        long scanBudget = Math.Max(MaximumLineBytes + 8192, Math.Min(512L * 1024 * 1024, budget * 2));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var line = new MemoryStream(Math.Min(4096, limit));
        var block = new byte[8192];
        bool oversized = stream.Length > scanBudget;
        if (oversized) stream.Seek(-scanBudget, SeekOrigin.End);
        int read;
        long scanned = 0;
        while (scanned < scanBudget && (read = stream.Read(block, 0, (int)Math.Min(block.Length, scanBudget - scanned))) > 0)
        {
            scanned += read;
            for (int i = 0; i < read; i++)
            {
                if (block[i] == '\n')
                {
                    if (!oversized) yield return Utf8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r').TrimStart('\uFEFF');
                    line.SetLength(0);
                    oversized = false;
                }
                else if (!oversized)
                {
                    if (line.Length >= limit) { oversized = true; line.SetLength(0); }
                    else line.WriteByte(block[i]);
                }
            }
        }
        if (!oversized && line.Length > 0) yield return Utf8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r').TrimStart('\uFEFF');
    }

    internal static HistoryItem? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string Get(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            var asr = Get("asr");
            var output = Get("out");
            if (asr.Length == 0 || output.Length == 0) return null;
            long id = root.TryGetProperty("id", out var identity) && identity.ValueKind == JsonValueKind.Number && identity.TryGetInt64(out var parsed) ? Math.Max(0, parsed) : 0;
            EditCorrection? correction = null;
            if (root.TryGetProperty("correction", out var evidence))
            {
                try { correction = evidence.Deserialize<EditCorrection>(); }
                catch (JsonException) { }
                if (correction?.Valid != true) correction = null;
            }
            return new(Get("t"), asr, output, NullIfEmpty(Get("raw")), NullIfEmpty(Get("app")),
                !(root.TryGetProperty("p", out var polished) && polished.ValueKind == JsonValueKind.False), NullIfEmpty(Get("src")), id, NullIfEmpty(Get("session")), correction,
                NullIfEmpty(Get("scene")), NullIfEmpty(Get("title")), NullIfEmpty(Get("surface")), Llm.ChatIdentity.StoredKey(Get("chat_key")));
        }
        catch (JsonException) { return null; }
    }

    private sealed record Row(HistoryItem Item, string Line, long Sequence, int Bytes);
    private sealed class Window(int maxItems, long maxBytes)
    {
        private long _sequence;
        private readonly SortedSet<Row> _rows = new(Comparer<Row>.Create((a, b) =>
        {
            int order = string.CompareOrdinal(a.Item.Time, b.Item.Time);
            return order != 0 ? order : a.Sequence.CompareTo(b.Sequence);
        }));
        private readonly HashSet<(string, string, long, string?)> _keys = [];
        public long Bytes { get; private set; }
        public List<Row> Rows => _rows.ToList();
        public void Add(HistoryItem item, string line)
        {
            int bytes = Utf8.GetByteCount(line) + 1;
            if (bytes > maxBytes || !_keys.Add((item.Time, item.Asr, item.RecordingId, item.SessionId))) return;
            _rows.Add(new(item, line, ++_sequence, bytes));
            Bytes += bytes;
            while (_rows.Count > maxItems || Bytes > maxBytes)
            {
                var first = _rows.Min!;
                _rows.Remove(first);
                _keys.Remove((first.Item.Time, first.Item.Asr, first.Item.RecordingId, first.Item.SessionId));
                Bytes -= first.Bytes;
            }
        }
    }

    private static void Field(StringBuilder sb, string name, string value, bool first = false)
    {
        if (!first) sb.Append(", ");
        Text.PyRepr.JsonString(sb, name);
        sb.Append(": ");
        Text.PyRepr.JsonString(sb, value);
    }
    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
}
