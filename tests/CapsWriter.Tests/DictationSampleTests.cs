using System.Text.Json;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public sealed class DictationSampleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cw-samples-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Start = new(2026, 1, 10, 9, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 1, 10)));

    public DictationSampleTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private static DictationSample Row(int n) => new(Start.AddSeconds(n), n % 2 == 0 ? "A" : "B", "session", n,
        n % 2 == 0 ? "Wave.exe" : "Teams.exe", "1.5.6", $"原始{n}。", $"输入 {n}", $"输出 {n}", SampleStatus.Changed);

    private DictationSample Materialize(DictationSample s)
    {
        var start = s.Time.DateTime;
        var folder = RecordingNames.Folder(_root, start);
        Directory.CreateDirectory(folder);
        string name = RecordingNames.Stem(start, s.Input, 12) + ".mp3";
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        new DiaryWriter(_root).Write(s.Input, start, path);
        LlmLog.Write(_root, s.Input, s.Output, "默认", start, path, s.App);
        return s with { AudioName = name, Diary = true, LogScene = s.App };
    }

    [Fact]
    public void ExactQuotaBoundariesApplyAcrossApplicationsDevicesAndRestarts()
    {
        var archive = new DictationSamples(_root);
        archive.Initialize();
        var rows = Enumerable.Range(1, 10000).Select(Row).ToArray();
        var saved = new Dictionary<int, string>();
        foreach (int n in new[] { 1, 2, 9001, 9002, 10000 })
        {
            rows[n - 1] = archive.IdentifyAudio(Materialize(rows[n - 1]));
            saved[n] = archive.AudioPath(rows[n - 1])!;
        }
        var shard = Path.Combine(_root, "samples", "20260110.jsonl");
        File.WriteAllLines(shard, rows.Select(r => JsonSerializer.Serialize(r, DictationSamples.Json)));
        var folder = DiaryWriter.DayFolder(_root, Start.DateTime);
        var diary = Path.Combine(folder, "10.md");
        File.AppendAllText(diary, "这是我自己写的日记。\r\n");
        var unknown = Path.Combine(folder, "assets", "未关联.mp3");
        File.WriteAllText(unknown, "manual");
        archive.Record(Row(10001));
        archive = new DictationSamples(_root);
        archive.Initialize();
        var found = archive.Search();
        Assert.Equal(10000, found.Count);
        Assert.Equal(10001, found[0].Number);
        Assert.Equal(9002, found[999].Number);
        Assert.NotNull(archive.PlayableAudio(found[999]));
        Assert.Equal(9001, found[1000].Number);
        Assert.True(found[1000].AudioExpired);
        Assert.Null(found[1000].AudioName);
        Assert.Equal("原始9001。", found[1000].Raw);
        Assert.Equal(2, found[^1].Number);
        Assert.DoesNotContain(found, r => r.Number == 1);
        Assert.All(new[] { 1, 2, 9001 }, n => Assert.False(File.Exists(saved[n])));
        Assert.True(File.Exists(saved[10000]));
        Assert.True(File.Exists(unknown));
        string md = File.ReadAllText(diary);
        Assert.Contains("这是我自己写的日记。", md);
        Assert.Contains("09:00:02 输入 2", md);
        Assert.DoesNotContain("09:00:01", md);
        var log = File.ReadAllText(Path.Combine(folder, "10-默认.md"));
        Assert.Contains("#### [09:00:02]", log);
        Assert.DoesNotContain("09:00:01", log);
        Assert.DoesNotContain(Path.GetFileName(saved[9001]).Replace(" ", "%20"), md + log);
    }

    private void AddOldHistory(DictationSample s, string? source = null, DateTimeOffset? delivery = null)
    {
        var folder = Path.Combine(_root, "history");
        Directory.CreateDirectory(folder);
        File.AppendAllText(Path.Combine(folder, $"history-{s.Device}.jsonl"), JsonSerializer.Serialize(new
        {
            t = (delivery ?? s.Time.AddSeconds(3)).ToString("yyyy-MM-ddTHH:mm:ss"), raw = s.Raw, asr = s.Input,
            @out = s.Output, app = s.App, id = s.Number, session = s.Session, src = source
        }) + "\n");
    }

    [Fact]
    public void BackfillUsesLinkedTextAcrossMidnightAndNeverOwnsAnAmbiguousFile()
    {
        var a = Materialize(Row(2) with { Time = Start.Date.AddDays(1).AddSeconds(-30) });
        AddOldHistory(a, delivery: a.Time.AddSeconds(60));
        var ambiguous = Materialize(Row(4));
        AddOldHistory(ambiguous);
        AddOldHistory(ambiguous with { Number = 6 });
        var edit = Materialize(Row(7));
        AddOldHistory(edit, "选中的原文");
        var folder = DiaryWriter.DayFolder(_root, edit.Time.DateTime);
        // Edit records use a separate Markdown file.
        var oldLog = Path.Combine(folder, "10-默认.md");
        var entry = LlmLog.Entry(folder, edit.Time.DateTime, edit.Input, edit.Output,
            Path.Combine(folder, "assets", edit.AudioName!), edit.App);
        File.WriteAllText(oldLog, File.ReadAllText(oldLog).Replace(DiaryWriter.Crlf(entry), ""));
        LlmLog.Write(_root, edit.Input, edit.Output, "修改", edit.Time.DateTime, Path.Combine(folder, "assets", edit.AudioName!));
        var archive = new DictationSamples(_root, 10, 20);
        archive.Initialize();
        var results = archive.Search();
        Assert.Equal(3, results.Count);
        var first = Assert.Single(results, s => s.Id == a.Id);
        Assert.Equal(a.Time, first.Time);
        Assert.Equal(a.Raw, first.Raw);
        Assert.Equal(a.AudioName, first.AudioName);
        Assert.Null(first.Version);
        Assert.All(results.Where(s => s.Id != a.Id), s => Assert.Null(s.AudioName));
        archive = new DictationSamples(_root, 0, 1);
        archive.Initialize();
        Assert.False(File.Exists(Path.Combine(folder, "assets", a.AudioName!)));
        Assert.True(File.Exists(Path.Combine(folder, "assets", ambiguous.AudioName!)));
        Assert.True(File.Exists(Path.Combine(folder, "assets", edit.AudioName!)));
        Assert.Single(new DictationSamples(_root).Search());
        using var kept = JsonDocument.Parse(File.ReadAllLines(Path.Combine(_root, "history", "history-B.jsonl")).Single());
        Assert.Equal("选中的原文", kept.RootElement.GetProperty("src").GetString());
    }

    [Fact]
    public void SearchAnnotationMissingAudioAndManifestAreLocalAndRestartable()
    {
        var archive = new DictationSamples(_root, 5, 10);
        archive.Initialize();
        var wave = Materialize(Row(2));
        archive.Record(wave);
        archive.Record(Row(3));
        archive.Record(wave);
        Assert.Equal(wave.Id, Assert.Single(archive.Search("wave", "原始", "09:00:02")).Id);
        File.Delete(archive.AudioPath(wave)!);
        Assert.Null(archive.PlayableAudio(wave));
        archive.Annotate(wave.Id, "原始2", "正确2");
        Assert.Throws<ArgumentException>(() => archive.Annotate(wave.Id, "不存在", "正确"));
        archive = new DictationSamples(_root);
        var match = Assert.Single(archive.Search("Wave", "正确2"));
        Assert.Equal(new SentenceCorrection("原始2", "正确2"), Assert.Single(match.Corrections!));
        var target = Path.Combine(_root, "评测.jsonl");
        archive.Export(target, [match]);
        using var doc = JsonDocument.Parse(File.ReadAllText(target));
        Assert.False(doc.RootElement.TryGetProperty("audio", out _));
        Assert.Equal("正确2", doc.RootElement.GetProperty("corrections")[0].GetProperty("expected").GetString());
        Assert.Equal("输出 2", doc.RootElement.GetProperty("output").GetString());
    }

    [Fact]
    public async Task ConcurrentWritesAndAMigrationRetryPreserveNewSamples()
    {
        var folder = DiaryWriter.DayFolder(_root, Start.DateTime);
        Directory.CreateDirectory(folder);
        var a = new DictationSamples(_root);
        using (File.Open(Path.Combine(folder, "10-默认.md"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => a.Record(Row(1)));
            Assert.Equal(Row(1).Id, Assert.Single(a.Search()).Id);
        }
        a.Initialize();
        await Task.WhenAll(Enumerable.Range(1, 24).Select(n => Task.Run(() => new DictationSamples(_root).Record(Row(n)))));
        Assert.Equal(24, a.Search().Select(s => s.Id).Distinct().Count());
    }

    [Fact]
    public void RestartFinishesInterruptedCleanupAfterTextWasAlreadyUnlinked()
    {
        var archive = new DictationSamples(_root, 5, 5);
        archive.Initialize();
        var first = Materialize(Row(1));
        archive.Record(first);
        archive.Record(Row(2));
        var day = DiaryWriter.DayFolder(_root, first.Time.DateTime);
        var diary = Path.Combine(day, "10.md");
        var path = archive.AudioPath(first)!;
        string linked = DiaryWriter.Crlf(DiaryWriter.Entry(day, first.Input, first.Time.DateTime, path));
        string plain = DiaryWriter.Crlf(DiaryWriter.Entry(day, first.Input, first.Time.DateTime, null));
        File.WriteAllText(diary, File.ReadAllText(diary).Replace(linked, plain) + "手写附注");
        archive = new DictationSamples(_root, 1, 1);
        archive.Initialize();
        Assert.Equal(Row(2).Id, Assert.Single(archive.Search()).Id);
        Assert.DoesNotContain(first.Input, File.ReadAllText(diary));
        Assert.Contains("手写附注", File.ReadAllText(diary));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReplacedOrPreviouslyMissingRecordingIsPreserved()
    {
        var a = new DictationSamples(_root, 1, 2);
        a.Initialize();
        var first = Materialize(Row(1));
        a.Record(first);
        File.WriteAllText(a.AudioPath(first)!, "replacement audio");
        a.Record(Row(2));
        a.Record(Row(3));
        Assert.Equal("replacement audio", File.ReadAllText(a.AudioPath(first)!));
        var future = Row(4) with { AudioName = RecordingNames.Stem(Row(4).Time.DateTime, "", 0) + ".mp3" };
        a.Record(future);
        File.WriteAllText(a.AudioPath(future)!, "unowned file");
        a.Record(Row(5));
        Assert.True(File.Exists(a.AudioPath(future)));
    }

    [Fact]
    public void UnreadableHandwrittenMarkdownIsNeverReencodedOrUnlinked()
    {
        var archive = new DictationSamples(_root, 1, 1);
        archive.Initialize();
        var s = Materialize(Row(1));
        archive.Record(s);
        var diary = Path.Combine(DiaryWriter.DayFolder(_root, s.Time.DateTime), "10.md");
        byte[] bytes = [0xff, 0xfe, 0x2d, 0x4e];
        File.WriteAllBytes(diary, bytes);
        archive.Record(Row(2));
        Assert.Equal(bytes, File.ReadAllBytes(diary));
        Assert.True(File.Exists(archive.AudioPath(s)));
    }

    [Fact]
    public void UserEditedDiaryAndItsRecordingSurviveExpiry()
    {
        var archive = new DictationSamples(_root, 1, 2);
        archive.Initialize();
        var row = Materialize(Row(1));
        archive.Record(row);
        var diary = Path.Combine(DiaryWriter.DayFolder(_root, row.Time.DateTime), "10.md");
        string changed = File.ReadAllText(diary).Replace(") 输入 1", ") 我补写的文字");
        File.WriteAllText(diary, changed);
        archive.Record(Row(2));
        archive.Record(Row(3));
        Assert.Equal(changed, File.ReadAllText(diary));
        Assert.True(File.Exists(archive.AudioPath(row)));
        Assert.Null(archive.AudioPath(row with { AudioName = "../untouched.mp3" }));
    }
}
