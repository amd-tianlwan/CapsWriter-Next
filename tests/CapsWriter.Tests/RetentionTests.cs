using System.Text;
using System.Text.Json;
using CapsWriter.Core.Config;
using CapsWriter.Core.Logging;
using CapsWriter.Core.Memory;

namespace CapsWriter.Tests;

public sealed class RetentionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cw-retention-" + Guid.NewGuid().ToString("N"));
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
    private readonly Clock _clock = new();
    public RetentionTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);
    private static RetentionSettings SmallHistory(int count = 3, long bytes = 4096) => new() { HistoryMaxItems = count, HistoryMaxBytes = bytes, HistoryDays = 90 };
    private static RetentionSettings SmallLog(int files = 3) => new() { LogMaxBytes = 240, LogEntryMaxBytes = 128, LogFileCount = files, LogDays = 14, LogQueueEntries = 32 };
    private DictationHistory History(RetentionSettings? settings = null, string machine = "TEST") => new(_directory, machine, settings ?? SmallHistory(), _clock);
    private static string Line(string time, string input, string output = "result") => JsonSerializer.Serialize(new { t = time, asr = input, @out = output });

    [Fact]
    public void HistoryRetainsTheNewestItemsAndPreservesAllExistingFields()
    {
        var history = History();
        for (int i = 0; i < 5; i++)
        {
            history.Record("输入" + i, "输出" + i, raw: "原始" + i, app: "Code.exe", polished: false, source: "选区" + i);
            _clock.Now = _clock.Now.AddSeconds(1);
        }
        var items = history.Load();
        Assert.Equal(["输入2", "输入3", "输入4"], items.Select(item => item.Asr));
        Assert.All(items, item => { Assert.False(item.Polished); Assert.Equal("Code.exe", item.App); Assert.NotNull(item.Raw); Assert.NotNull(item.Source); });
        Assert.Equal(3, File.ReadAllLines(history.FilePath).Length);
    }

    [Fact]
    public void HistoryByteBudgetCountsUtf8ChineseAndNeverCutsAJsonEntry()
    {
        var history = History(SmallHistory(100, 250));
        for (int i = 0; i < 8; i++) history.Record("中文输入" + i, "中文输出" + i);
        Assert.InRange(new FileInfo(history.FilePath).Length, 1, 250);
        var items = history.Load();
        Assert.NotEmpty(items);
        Assert.Equal("中文输入7", items[^1].Asr);
        foreach (var line in File.ReadAllLines(history.FilePath)) using (JsonDocument.Parse(line)) { }
    }

    [Fact]
    public void AnOversizeHistoryEntryIsExplicitlyOmittedWithoutChangingOlderData()
    {
        var history = History(SmallHistory(100, 200));
        history.Record("old", "old output");
        var original = File.ReadAllBytes(history.FilePath);
        var logs = new List<string>();
        history.Log = logs.Add;
        history.Record(new string('中', 1000), "oversize");
        history.Record(new string('a', 1024 * 1024 + 1), "oversize source");
        Assert.Equal(original, File.ReadAllBytes(history.FilePath));
        Assert.Equal(2, logs.Count);
        Assert.All(logs, log => Assert.Contains("omitted", log));
    }

    [Fact]
    public void AgePruningOnlyChangesTheCurrentMachinesShard()
    {
        var history = History();
        string old = Line("2026-01-01T00:00:00", "old");
        string recent = Line("2026-10-31T00:00:00", "recent");
        File.WriteAllText(history.FilePath, old + "\n" + recent + "\n");
        string other = Path.Combine(_directory, "history-OTHER.jsonl");
        File.WriteAllText(other, old + "\n" + recent + "\n");
        var untouched = File.ReadAllBytes(other);
        Assert.True(history.Maintain());
        Assert.Single(File.ReadAllLines(history.FilePath));
        Assert.Equal(untouched, File.ReadAllBytes(other));
        Assert.Equal("recent", Assert.Single(history.Load()).Asr);
    }

    [Fact]
    public void LoadingLargeAndDamagedOtherShardsIsBoundedAndReadOnly()
    {
        var history = History(SmallHistory(2, 512));
        string other = Path.Combine(_directory, "history-OTHER.jsonl");
        using (var stream = File.CreateText(other))
        {
            stream.Write(new string('x', 2 * 1024 * 1024));
            stream.WriteLine();
            stream.WriteLine("not JSON");
            stream.WriteLine("[]");
            stream.WriteLine("{\"asr\":\"incomplete\"}");
            for (int i = 0; i < 1000; i++) stream.WriteLine(Line("2026-10-31T00:00:00", "item" + i));
        }
        long length = new FileInfo(other).Length;
        Assert.Equal(["item998", "item999"], history.Load().Select(item => item.Asr));
        Assert.Equal(length, new FileInfo(other).Length);
        Assert.False(File.Exists(history.FilePath));
    }

    [Fact]
    public void AtomicCompactionFailureKeepsThePreviousFileAndDoesNotThrowIntoDictation()
    {
        var history = History(SmallHistory(1));
        history.Record("first", "first output");
        var before = File.ReadAllBytes(history.FilePath);
        var logs = new List<string>();
        history.Log = logs.Add;
        history.ReplaceFile = (_, _) => throw new IOException("injected replace failure");
        history.Record("second", "second output");
        Assert.Equal(before, File.ReadAllBytes(history.FilePath));
        Assert.Single(logs);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void AppendIoFailureDoesNotTurnDeliveredTextIntoAProcessingFailure()
    {
        var history = History();
        history.Record("old", "old output");
        var logs = new List<string>();
        history.Log = logs.Add;
        using (new FileStream(history.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            history.Record("new", "new output");
        Assert.Contains(logs, log => log.Contains("failed"));
        Assert.Equal("old", Assert.Single(history.Load()).Asr);
    }

    [Fact]
    public void ConcurrentWritersToOneShardRespectTheSameLimits()
    {
        var a = History();
        var b = History();
        Parallel.For(0, 100, i => (i % 2 == 0 ? a : b).Record("input" + i, "output" + i));
        Assert.Equal(3, a.Load().Count);
        Assert.Equal(3, File.ReadAllLines(a.FilePath).Length);
    }

    [Fact]
    public void AppendingAfterATruncatedTailKeepsTheNewRecordReadable()
    {
        var history = History();
        File.WriteAllText(history.FilePath, "{incomplete");
        history.Record("new", "new output");
        Assert.Equal("new", Assert.Single(history.Load()).Asr);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void LogsRotateBeforeExceedingByteAndFileBudgets(int count)
    {
        var path = Path.Combine(_directory, "capswriter-TEST.log");
        using var log = new BoundedFileLog(path, SmallLog(count), _clock);
        for (int i = 0; i < 20; i++) log.Add(LogLevel.Info, "中文日志" + i);
        Assert.True(log.Flush());
        Assert.True(log.Add(LogLevel.Warning, "tail"));
        Assert.True(log.Flush());
        var files = Directory.GetFiles(_directory, "capswriter-TEST.log*");
        Assert.InRange(files.Length, 1, count);
        Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, 240));
        Assert.Contains("tail", File.ReadAllText(path));
    }

    [Fact]
    public void LogsPruneOnlyTheirOwnExpiredAndExcessArchives()
    {
        var path = Path.Combine(_directory, "capswriter-TEST.log");
        foreach (string suffix in new[] { "", ".1", ".9" })
        {
            File.WriteAllText(path + suffix, "expired");
            File.SetLastWriteTimeUtc(path + suffix, _clock.Now.AddDays(-20).UtcDateTime);
        }
        var other = Path.Combine(_directory, "capswriter-OTHER.log");
        File.WriteAllText(other, "other machine");
        File.SetLastWriteTimeUtc(other, _clock.Now.AddDays(-30).UtcDateTime);
        using var log = new BoundedFileLog(path, SmallLog(), _clock);
        log.Add(LogLevel.Info, "new");
        Assert.True(log.Flush());
        Assert.False(File.Exists(path + ".1"));
        Assert.False(File.Exists(path + ".9"));
        Assert.Equal("other machine", File.ReadAllText(other));
    }

    [Fact]
    public void ALongMultilineLogEntryIsUtf8BoundedAndSecretsAreRedacted()
    {
        var path = Path.Combine(_directory, "capswriter-TEST.log");
        using var log = new BoundedFileLog(path, SmallLog(), _clock);
        log.Add(LogLevel.Info, "api_key=secret-value\n中文🎤\r\n下一行");
        Assert.True(log.Flush());
        string first = File.ReadAllText(path);
        Assert.DoesNotContain("secret-value", first);
        Assert.Contains("[redacted]", first);
        Assert.Contains("\\n", first);
        Assert.Single(File.ReadAllLines(path));
        log.Add(LogLevel.Error, new string('中', 100000));
        Assert.True(log.Flush());
        foreach (var file in Directory.GetFiles(_directory, "capswriter-TEST.log*"))
        {
            string text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file));
            Assert.All(text.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.InRange(Encoding.UTF8.GetByteCount(line) + 1, 1, 128));
        }
        Assert.Contains("[truncated]", File.ReadAllText(path));
    }

    [Fact]
    public void LogDiskFailureAndConcurrentShutdownDoNotEscapeTheLogger()
    {
        var path = Path.Combine(_directory, "capswriter-TEST.log");
        File.WriteAllText(path, "old log\n");
        var log = new BoundedFileLog(path, SmallLog(), _clock);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            log.Add(LogLevel.Info, "blocked");
            Assert.True(log.Flush());
        }
        Assert.True(log.Failures > 0);
        Parallel.For(0, 200, i => log.Add(LogLevel.Info, "entry" + i));
        log.Dispose();
        log.Dispose();
        Assert.False(log.Add(LogLevel.Info, "after stop"));
        Assert.Equal(32, log.QueueCapacity);
        Assert.All(Directory.GetFiles(_directory, "capswriter-TEST.log*"), file => Assert.InRange(new FileInfo(file).Length, 1, 240));
    }

    [Fact]
    public void AFullLogQueueDropsWithoutBlockingAndReportsTheLoss()
    {
        var path = Path.Combine(_directory, "capswriter-TEST.log");
        var settings = SmallLog();
        settings.LogQueueEntries = 2;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int writes = 0;
        using var log = new BoundedFileLog(path, settings, _clock)
        {
            BeforeWrite = () => { if (Interlocked.Increment(ref writes) == 1) { entered.Set(); release.Wait(TimeSpan.FromSeconds(2)); } },
        };
        Assert.True(log.Add(LogLevel.Info, "first"));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        try
        {
            Assert.True(log.Add(LogLevel.Info, "second"));
            Assert.True(log.Add(LogLevel.Info, "third"));
            Assert.False(log.Add(LogLevel.Info, "dropped"));
        }
        finally { release.Set(); }
        Assert.True(log.Flush());
        Assert.Contains(Directory.GetFiles(_directory, "capswriter-TEST.log*").Select(File.ReadAllText), text => text.Contains("dropped 1 entries"));
    }

    [Fact]
    public void ShrinkingLogSettingsImmediatelyPrunesOversizedLegacyFiles()
    {
        var path = Path.Combine(_directory, "capswriter-TEST.log");
        using var log = new BoundedFileLog(path, SmallLog(), _clock);
        log.Add(LogLevel.Info, "before");
        Assert.True(log.Flush());
        File.WriteAllText(path + ".1", new string('x', 500));
        var smaller = SmallLog(1);
        smaller.LogMaxBytes = smaller.LogEntryMaxBytes = 96;
        log.Configure(smaller);
        log.Add(LogLevel.Info, "after");
        Assert.True(log.Flush());
        Assert.Single(Directory.GetFiles(_directory, "capswriter-TEST.log*"));
        Assert.InRange(new FileInfo(path).Length, 1, 96);
        Assert.Contains("after", File.ReadAllText(path));
    }

    [Fact]
    public void OldOrInvalidRetentionSettingsMigrateToConservativeDefaults()
    {
        var path = Path.Combine(_directory, "config.json");
        File.WriteAllText(path, """{"schemaVersion":4,"retention":{"historyDays":0,"historyMaxItems":-1,"historyMaxBytes":0,"logMaxBytes":-1,"logDays":0,"logFileCount":-1,"logEntryMaxBytes":0,"logQueueEntries":0}}""");
        var store = ConfigStore.Load(path);
        var settings = store.Current.Retention;
        Assert.Equal(AppConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
        Assert.Equal((90, 10000, 20L * 1024 * 1024), (settings.HistoryDays, settings.HistoryMaxItems, settings.HistoryMaxBytes));
        Assert.Equal((14, 6, 5L * 1024 * 1024, 32 * 1024, 512), (settings.LogDays, settings.LogFileCount, settings.LogMaxBytes, settings.LogEntryMaxBytes, settings.LogQueueEntries));
        store.Update(c => SettingsEdits.SetMouseButton(c.Hotkeys, false));
        Assert.Equal(JsonSerializer.Serialize(settings), JsonSerializer.Serialize(store.Current.Retention));
    }

    [Fact]
    public void MissingRetentionSectionsAndExcessiveLimitsAreNormalized()
    {
        var config = new AppConfig { Retention = null! };
        Assert.Equal(90, ConfigStore.Transient(config).Current.Retention.HistoryDays);
        var large = new RetentionSettings { HistoryDays = int.MaxValue, HistoryMaxItems = int.MaxValue, HistoryMaxBytes = long.MaxValue,
            LogMaxBytes = long.MaxValue, LogFileCount = int.MaxValue, LogDays = int.MaxValue, LogEntryMaxBytes = int.MaxValue, LogQueueEntries = int.MaxValue };
        large.Normalize();
        Assert.Equal((3650, 100000, 200L * 1024 * 1024), (large.HistoryDays, large.HistoryMaxItems, large.HistoryMaxBytes));
        Assert.Equal((365, 20, 64L * 1024 * 1024, 64 * 1024, 4096), (large.LogDays, large.LogFileCount, large.LogMaxBytes, large.LogEntryMaxBytes, large.LogQueueEntries));
    }

    [Fact]
    public void RecordingIdentityRoundTripsWithoutChangingLegacyRows()
    {
        var history = History(SmallHistory(10));
        history.Record("旧记录", "旧输出");
        history.Record("新记录", "新输出", recordingId: 42);
        var records = history.Load();
        Assert.Equal(0, records[0].RecordingId);
        Assert.Null(records[0].SessionId);
        Assert.Equal(42, records[1].RecordingId);
        Assert.Equal(FileLog.SessionId, records[1].SessionId);
        Assert.DoesNotContain("\"id\"", File.ReadAllLines(history.FilePath)[0]);
        Assert.Contains("\"id\": 42", File.ReadAllLines(history.FilePath)[1]);
    }

    [Fact]
    public void RepeatedUtterancesWithDifferentRecordingIdsAreNotDeduplicated()
    {
        var history = History(SmallHistory(10));
        history.Record("相同话语", "结果", recordingId: 1);
        history.Record("相同话语", "结果", recordingId: 2);
        Assert.Equal([1L, 2L], history.Load().Select(item => item.RecordingId));
    }

    [Fact]
    public async Task ReadersDoNotWaitForACompactionWriterAndItsOldFileRemainsValid()
    {
        var history = History(SmallHistory(1));
        history.Record("old", "old output");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        history.ReplaceFile = (temporary, target) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            File.Replace(temporary, target, null);
        };
        var writing = Task.Run(() => history.Record("new", "new output"));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        try { Assert.Equal("old", Assert.Single(await Task.Run(() => history.Load()).WaitAsync(TimeSpan.FromSeconds(1))).Asr); }
        finally { release.Set(); }
        await writing;
        Assert.Equal("new", Assert.Single(history.Load()).Asr);
    }

    [Fact]
    public void OversizedActiveLogKeepsItsNewestCompleteUtf8LinesAtomically()
    {
        var path = Path.Combine(_directory, "capswriter-TEST.log");
        File.WriteAllText(path, new string('x', 500) + "\n中文完整保留\n尾行完整保留\nunfinished", new UTF8Encoding(false));
        using var log = new BoundedFileLog(path, SmallLog(), _clock);
        log.Add(LogLevel.Info, "new line");
        Assert.True(log.Flush());
        var text = File.ReadAllText(path);
        Assert.Contains("中文完整保留\n", text);
        Assert.Contains("尾行完整保留\n", text);
        Assert.DoesNotContain("unfinished", text);
        Assert.DoesNotContain(new string('x', 50), text);
        Assert.InRange(new FileInfo(path).Length, 1, 240);
        new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
    }

    [Fact]
    public void FailedActiveLogTailCompactionPreservesTheOriginalFile()
    {
        var path = Path.Combine(_directory, "capswriter-TEST.log");
        var original = Encoding.UTF8.GetBytes(new string('x', 500) + "\n保留尾行\n");
        File.WriteAllBytes(path, original);
        using var log = new BoundedFileLog(path, SmallLog(), _clock)
        {
            ReplaceFile = (_, _) => throw new IOException("injected replace failure"),
        };
        log.Add(LogLevel.Info, "cannot write");
        Assert.True(log.Flush());
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.True(log.Failures > 0);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }
}

public sealed class RetentionPolicyTests
{
    [Theory]
    [InlineData(0, 100, false)] [InlineData(100, 100, true)] [InlineData(101, 100, false)]
    [InlineData(1048576, 2097152, true)] [InlineData(1048577, 2097152, false)]
    public void EntryBudgetHonorsByteAndPerLineLimits(int bytes, long max, bool expected)
        => Assert.Equal(expected, RetentionPolicy.HistoryEntryFits(bytes, max));

    [Theory]
    [InlineData(50, 2, 50, 100, 3, false)]
    [InlineData(50, 3, 1, 100, 3, true)]
    [InlineData(50, 2, 51, 100, 3, true)]
    public void HistoryCompactionUsesEitherCountOrByteOverflow(long bytes, int count, int added, long maxBytes, int maxItems, bool expected)
        => Assert.Equal(expected, RetentionPolicy.MustCompactHistory(bytes, count, added, maxBytes, maxItems));

    [Theory]
    [InlineData(0, 100, 100, false)] [InlineData(50, 50, 100, false)] [InlineData(50, 51, 100, true)]
    public void LogsRotateBeforeTheNextEntryWouldExceedTheBudget(long bytes, int added, long maxBytes, bool expected)
        => Assert.Equal(expected, RetentionPolicy.MustRotateLog(bytes, added, maxBytes));

    [Theory]
    [InlineData("bad date", false)] [InlineData("2026-08-02T12:00:00", true)]
    [InlineData("2026-08-02T11:59:59", false)] [InlineData("2026-11-02T00:00:00", true)]
    public void AgeBoundaryIsInclusiveAndMalformedDatesAreRejected(string stamp, bool expected)
        => Assert.Equal(expected, RetentionPolicy.KeepHistoryTime(stamp, new DateTime(2026, 11, 1, 12, 0, 0), 91));
}
