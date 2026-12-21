using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CapsWriter.Core.Output;

namespace CapsWriter.Core.Memory;

[JsonConverter(typeof(JsonStringEnumConverter<SampleStatus>))]
public enum SampleStatus { Disabled, Skipped, Changed, Unchanged, ServiceFailed, FellBack, Stopped, RecognitionFailed, NoSpeech, DeliveryFailed, LegacyUnknown }

public sealed record SentenceCorrection(string Heard, string Expected);

public sealed record DictationSample(DateTimeOffset Time, string Device, string Session, long Number,
    string App, string? Version, string? Raw, string Input, string Output, SampleStatus Status)
{
    [JsonIgnore]
    public string Id => $"{Device}/{Session}/{Number}";
    public string? Scene { get; init; }
    public string? Detail { get; init; }
    public string? DecoderText { get; init; }
    public string? AudioName { get; init; }
    public long? AudioBytes { get; init; }
    public long? AudioWriteTicks { get; init; }
    public bool AudioExpired { get; init; }
    public bool Diary { get; init; }
    public string? LogScene { get; init; }
    public string? LegacyTime { get; init; }
    public SentenceCorrection[]? Corrections { get; init; }
    [JsonIgnore]
    public string StatusText => Status switch
    {
        SampleStatus.Disabled => "未开启润色", SampleStatus.Skipped => "短句跳过润色",
        SampleStatus.Changed => "已润色", SampleStatus.Unchanged => "校对通过，无改字",
        SampleStatus.ServiceFailed => "润色服务失败", SampleStatus.FellBack => "校验未通过，退回原稿",
        SampleStatus.Stopped => "润色中断", SampleStatus.RecognitionFailed => "识别失败",
        SampleStatus.NoSpeech => "未识别到语音", SampleStatus.DeliveryFailed => "输出失败",
        _ => "旧版未记录处理原因"
    };
}

/// <summary>Ordinary microphone dictations across applications and devices. A day is the unit of atomic replacement.
/// The incoming row is durable before retention touches the associated files, so interruption can be retried.</summary>
public sealed class DictationSamples
{
    public const int AudioLimit = 1000, TextLimit = 10000;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly string _root, _directory, _mutexName;
    private readonly int _audioLimit, _textLimit;
    private readonly Dictionary<string, (long Size, DateTime Modified, List<DictationSample> Rows)> _cache = [];
    private bool _ready;
    public DictationSamples(string root) : this(root, AudioLimit, TextLimit) { }
    internal DictationSamples(string root, int audioLimit, int textLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(audioLimit);
        if (textLimit < audioLimit || textLimit < 1) throw new ArgumentOutOfRangeException(nameof(textLimit));
        _root = Path.GetFullPath(root);
        _directory = Path.Combine(_root, "samples");
        _mutexName = "CapsWriter-Samples-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_root.ToUpperInvariant())))[..24];
        _audioLimit = audioLimit;
        _textLimit = textLimit;
    }

    private T Locked<T>(Func<T> work)
    {
        using var mutex = new Mutex(false, _mutexName);
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try { return work(); }
        finally { mutex.ReleaseMutex(); }
    }

    private string Day(DictationSample s) => Path.Combine(_directory, s.Time.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".jsonl");
    private List<DictationSample> Rows()
    {
        if (!Directory.Exists(_directory)) return [];
        SampleFiles.CheckPath(_root, _directory);
        return Directory.EnumerateFiles(_directory, "????????.jsonl").SelectMany(ReadDay).ToList();
    }

    private List<DictationSample> ReadDay(string path)
    {
        SampleFiles.CheckPath(_root, path);
        var info = new FileInfo(path);
        if (!info.Exists) return [];
        if (_cache.TryGetValue(path, out var entry) && entry.Size == info.Length && entry.Modified == info.LastWriteTimeUtc)
            return entry.Rows;
        // A corrupt shard must never be silently rewritten without its unreadable rows.
        var rows = File.ReadLines(path).Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonSerializer.Deserialize<DictationSample>(l, Json) ?? throw new InvalidDataException("样本为空")).ToList();
        if (rows.Any(s => Day(s) != path || string.IsNullOrEmpty(s.Session) || s.Input == null || s.Output == null))
            throw new InvalidDataException("样本日期或字段无效：" + info.Name);
        _cache[path] = (info.Length, info.LastWriteTimeUtc, rows);
        return rows;
    }

    private void WriteDay(string path, IEnumerable<DictationSample> rows)
    {
        SampleFiles.CheckPath(_root, path);
        Directory.CreateDirectory(_directory);
        var text = string.Concat(rows.Select(s => JsonSerializer.Serialize(s, Json) + "\n"));
        if (text.Length > 0) SampleFiles.AtomicWrite(path, text);
        else File.Delete(path);
        _cache.Remove(path);
    }

    public void Initialize() => Locked(() => { Prepare(); return true; });

    private void Prepare()
    {
        if (_ready) return;
        SampleFiles.CheckPath(_root, _directory);
        Directory.CreateDirectory(_directory);
        var marker = Path.Combine(_directory, ".imported-v1");
        SampleFiles.CheckPath(_root, marker);
        if (!File.Exists(marker))
        {
            var current = Rows();
            var ids = current.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            var recorded = current.Where(s => s.Version != null).Select(s => (s.Time, s.Input, s.Output)).ToHashSet();
            var legacy = LegacySamples.Read(_root).Where(s => ids.Add(s.Id) && !recorded.Contains((s.Time, s.Input, s.Output)))
                .Select(IdentifyAudio).ToList();
            foreach (var group in legacy.GroupBy(Day))
                WriteDay(group.Key, current.Where(s => Day(s) == group.Key).Concat(group));
            SampleFiles.AtomicWrite(marker, "1\n");
        }
        Trim(Rows());
        _ready = true;
    }

    internal DictationSample IdentifyAudio(DictationSample sample)
    {
        if (AudioPath(sample) is not { } path || !File.Exists(path)) return sample;
        var file = new FileInfo(path);
        return sample with { AudioBytes = file.Length, AudioWriteTicks = file.LastWriteTimeUtc.Ticks };
    }

    public void Record(DictationSample sample) => Locked(() =>
    {
        // Save even if a different day's migration or retention is temporarily blocked.
        string day = Day(sample);
        var rows = ReadDay(day);
        if (!rows.Any(s => s.Id == sample.Id))
            WriteDay(day, rows.Append(IdentifyAudio(sample)));
        if (_ready) Trim(Rows());
        else Prepare();
        return true;
    });

    private static IOrderedEnumerable<DictationSample> Newest(IEnumerable<DictationSample> rows) =>
        rows.OrderByDescending(s => s.Time).ThenByDescending(s => s.Device, StringComparer.Ordinal)
            .ThenByDescending(s => s.Session, StringComparer.Ordinal).ThenByDescending(s => s.Number);

    private void Trim(List<DictationSample> all)
    {
        if (all.Count <= _audioLimit) return;
        var ordered = Newest(all).ToList();
        var expired = ordered.Skip(_textLimit).ToHashSet();
        var older = ordered.Skip(_audioLimit).Where(s => s.AudioName != null || expired.Contains(s)).ToArray();
        if (older.Length == 0) return;
        var retainedPaths = ordered.Take(_audioLimit).Where(s => s.AudioName != null).Select(AudioPath).Where(p => p != null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        SampleFiles.Retire(_root, older, expired, retainedPaths);
        if (expired.Count != 0) DictationHistory.ForgetSamples(Path.Combine(_root, "history"), expired);
        foreach (var day in older.GroupBy(Day))
        {
            var expiredAudio = day.ToHashSet();
            WriteDay(day.Key, all.Where(s => Day(s) == day.Key && !expired.Contains(s))
                .Select(s => expiredAudio.Contains(s) ? s with { AudioName = null, AudioBytes = null, AudioWriteTicks = null, AudioExpired = true } : s));
        }
    }

    public string? AudioPath(DictationSample s) => SampleFiles.AudioPath(_root, s.Time.DateTime, s.AudioName);
    public string? PlayableAudio(DictationSample s) => AudioPath(s) is { } path && File.Exists(path) ? path : null;

    public List<DictationSample> Search(string app = "", string keyword = "", string time = "") => Locked(() =>
        Newest(Rows().Where(s => (s.App.Contains(app, StringComparison.OrdinalIgnoreCase) ||
            s.App.Length == 0 && s.Scene?.Contains(app, StringComparison.OrdinalIgnoreCase) == true) &&
            s.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture).Contains(time.Replace('T', ' '), StringComparison.Ordinal) &&
            (keyword.Length == 0 || new[] { s.Raw, s.Input, s.Output, s.Id }.Any(t => t?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true) ||
             s.Corrections?.Any(c => c.Expected.Contains(keyword, StringComparison.OrdinalIgnoreCase)) == true)))
        .ToList());

    public void Annotate(string id, string heard, string expected) => Locked(() =>
    {
        var rows = Rows();
        var s = rows.SingleOrDefault(s => s.Id == id) ?? throw new InvalidOperationException("这条样本已经过期");
        if (string.IsNullOrWhiteSpace(heard) || string.IsNullOrWhiteSpace(expected) ||
            !new[] { s.Raw, s.Input, s.Output }.Any(t => t?.Contains(heard, StringComparison.Ordinal) == true))
            throw new ArgumentException("请从样本中复制出错片段，并填写这段的正确写法。");
        var notes = (s.Corrections ?? []).Where(n => n.Heard != heard).Append(new(heard, expected)).ToArray();
        var path = Day(s);
        WriteDay(path, rows.Where(i => Day(i) == path).Select(i => i.Id == id ? s with { Corrections = notes } : i));
        return true;
    });

    public void Export(string path, IEnumerable<DictationSample> selection, bool overwrite = false)
    {
        path = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(_root, path);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            SampleFiles.CheckPath(_root, path);
            if (File.Exists(path) && !Path.GetExtension(path).Equals(".jsonl", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("samples" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("history" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择数据文件夹以外的新清单位置。");
        }
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new StreamWriter(new FileStream(temporary, FileMode.CreateNew), new UTF8Encoding(false)))
                foreach (var s in selection)
                    writer.WriteLine(JsonSerializer.Serialize(new { s.Id, s.Time, s.Device, s.Session, s.Number, s.Version, s.App, s.Scene,
                        s.Status, s.Detail, s.AudioExpired, s.DecoderText, s.Raw, s.Input, s.Output, audio = PlayableAudio(s), s.Corrections, legacy = s.LegacyTime != null }, Json));
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
