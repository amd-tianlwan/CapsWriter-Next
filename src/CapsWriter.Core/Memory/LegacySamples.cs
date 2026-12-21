using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CapsWriter.Core.Output;

namespace CapsWriter.Core.Memory;

internal static partial class LegacySamples
{
    private sealed record OldRow(string Device, HistoryItem Item, DateTime Time);
    private sealed record Entry(DateTime Time, string? Audio, string Input, string Output, string? Scene, bool Diary);

    [GeneratedRegex(@"^#### (?:\[\[(?<time>\d\d:\d\d:\d\d)\]\]\((?<link>[^\r\n]+)\)|\[(?<time>\d\d:\d\d:\d\d)\])\n\n(?:\*\*场景\*\*：(?<scene>[^\n]*)\n\n)?\*\*输入\*\*：(?<input>[\s\S]*?)\n\n\*\*输出\*\*：(?<output>[\s\S]*?)\n\n---(?:\n|$)")]
    private static partial Regex LogEntry();
    [GeneratedRegex(@"^\[(?<time>\d\d:\d\d:\d\d)\]\((?<link>assets/[^\r\n]+?\.(?:mp3|wav))\) ", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex DiaryLink();

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24];
    private static bool Nearby(OldRow row, Entry e) => row.Time >= e.Time && row.Time - e.Time < TimeSpan.FromHours(6);
    private static string? FileName(string root, DateTime start, string link)
    {
        if (!link.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) return null;
        var name = link[7..].Replace("%20", " ");
        return SampleFiles.AudioPath(root, start, name) != null ? name : null;
    }

    public static List<DictationSample> Read(string root)
    {
        var history = new List<OldRow>();
        string dir = Path.Combine(root, "history");
        if (SampleFiles.IsSafe(root, dir) && Directory.Exists(dir))
            foreach (var path in Directory.EnumerateFiles(dir, "history-*.jsonl"))
            {
                if (!SampleFiles.IsSafe(root, path)) continue;
                var device = Path.GetFileNameWithoutExtension(path)["history-".Length..];
                foreach (string line in File.ReadLines(path))
                    if (DictationHistory.Parse(line) is { Source: null } item &&
                        DateTime.TryParseExact(item.Time, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                        history.Add(new(device, item, time));
            }
        static string Normal(string s) => s.ReplaceLineEndings("\n");
        var byInput = history.ToLookup(r => Normal(r.Item.Asr));
        var entries = new List<Entry>();
        foreach (var year in Directory.EnumerateDirectories(root, "????").Where(p => int.TryParse(Path.GetFileName(p), out _)))
        {
            if (!SampleFiles.IsSafe(root, year)) continue;
            foreach (var month in Directory.EnumerateDirectories(year, "??").Where(p => int.TryParse(Path.GetFileName(p), out _)))
            {
                if (!SampleFiles.IsSafe(root, month)) continue;
                var days = Directory.EnumerateFiles(month, "??-默认.md").Concat(Directory.EnumerateFiles(month, "??.md"))
                    .Select(p => Path.GetFileName(p)[..2]).Distinct();
                foreach (var day in days)
                {
                    var date = $"{Path.GetFileName(year)}-{Path.GetFileName(month)}-{day} ";
                    bool Time(string hms, out DateTime time) => DateTime.TryParseExact(date + hms, "yyyy-MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
                    string ReadFile(string filename)
                    {
                        var path = Path.Combine(month, filename);
                        if (!SampleFiles.IsSafe(root, path)) return "";
                        return File.Exists(path) ? SampleFiles.ReadMarkdown(path)?.TrimStart('\uFEFF').ReplaceLineEndings("\n") ?? "" : "";
                    }
                    var diary = ReadFile(day + ".md");
                    var logs = ReadFile(day + "-默认.md");
                    var logAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var block in Regex.Split(logs, "(?m)(?=^#### )"))
                    {
                        var m = LogEntry().Match(block);
                        if (!m.Success || !Time(m.Groups["time"].Value, out var t)) continue;
                        string input = m.Groups["input"].Value, output = m.Groups["output"].Value, scene = m.Groups["scene"].Value;
                        var name = FileName(root, t, m.Groups["link"].Value);
                        if (m.Groups["link"].Success && name == null) continue;
                        bool hasDiary = diary.Contains(DiaryWriter.Entry(month, input, t, SampleFiles.AudioPath(root, t, name)), StringComparison.Ordinal);
                        entries.Add(new(t, name, input, output, scene, hasDiary));
                        if (name != null) logAudio.Add(name);
                    }
                    foreach (Match link in DiaryLink().Matches(diary))
                    {
                        if (!Time(link.Groups["time"].Value, out var t) ||
                            FileName(root, t, link.Groups["link"].Value) is not { } name || logAudio.Contains(name)) continue;
                        // Only an exact known input proves how much of a hand-editable diary was generated.
                        int end = diary.IndexOf("\n\n", link.Index + link.Length, StringComparison.Ordinal);
                        if (end < 0) continue;
                        string first = diary[(link.Index + link.Length)..end];
                        var matching = history.Where(r => r.Item.Asr.StartsWith(first, StringComparison.Ordinal) &&
                            (r.Time.Date - t.Date).TotalDays is >= 0 and <= 1 &&
                            diary.AsSpan(link.Index).StartsWith(DiaryWriter.Entry(month, r.Item.Asr, t, SampleFiles.AudioPath(root, t, name))
                                .ReplaceLineEndings("\n"), StringComparison.Ordinal)).ToArray();
                        if (matching.Length == 1)
                            entries.Add(new(t, name, matching[0].Item.Asr, matching[0].Item.Output, null, true));
                    }
                }
            }
        }

        var matches = entries.ToLookup(e => (Normal(e.Input), Normal(e.Output)));
        var result = new List<DictationSample>();
        var attached = new HashSet<Entry>();
        foreach (var row in history)
        {
            var item = row.Item;
            var options = matches[(Normal(item.Asr), Normal(item.Output))].Where(e => Nearby(row, e)).ToArray();
            Entry? e = options.Length == 1 && byInput[Normal(item.Asr)].Count(r => Normal(r.Item.Output) == Normal(item.Output) && Nearby(r, options[0])) == 1
                ? options[0] : null;
            if (e != null) attached.Add(e);
            var session = item.RecordingId > 0 && !string.IsNullOrEmpty(item.SessionId) ? item.SessionId :
                "legacy-" + Hash(row.Device + "\n" + item.Time + "\n" + item.Asr + "\n" + item.Output);
            result.Add(new(new DateTimeOffset(e?.Time ?? row.Time), row.Device, session, item.RecordingId, item.App ?? "", null,
                item.Raw, item.Asr, item.Output, item.Polished ? (item.Asr == item.Output ? SampleStatus.Unchanged : SampleStatus.Changed)
                    : SampleStatus.LegacyUnknown)
            { LegacyTime = item.Time, AudioName = e?.Audio, Diary = e?.Diary == true, LogScene = e?.Scene, Scene = item.Scene });
        }
        foreach (var e in entries.Where(e => !attached.Contains(e) && !byInput[Normal(e.Input)].Any(r => Nearby(r, e) && Normal(r.Item.Output) == Normal(e.Output))))
        {
            // The log supplies both texts. Without a corroborating diary we can display them, but cannot own the file.
            string session = "legacy-" + Hash($"{e.Time:O}\n{e.Audio}\n{e.Input}\n{e.Output}");
            result.Add(new(new DateTimeOffset(e.Time), "legacy", session, 0, "", null, null, e.Input, e.Output, SampleStatus.LegacyUnknown)
            { LegacyTime = e.Time.ToString("s"), AudioName = e.Diary ? e.Audio : null, Diary = e.Diary, LogScene = e.Diary ? e.Scene : null, Scene = e.Scene });
        }
        return result;
    }
}
