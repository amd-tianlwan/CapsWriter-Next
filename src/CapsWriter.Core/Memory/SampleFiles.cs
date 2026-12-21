using System.Text;
using CapsWriter.Core.Output;

namespace CapsWriter.Core.Memory;

internal static class SampleFiles
{
    private sealed class UnsafePath(string message) : IOException(message);

    internal static bool IsSafe(string root, string path)
    {
        try { CheckPath(root, path); return true; }
        catch (UnsafePath) { return false; }
    }

    public static void CheckPath(string root, string path)
    {
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new UnsafePath("路径超出了听写数据目录");
        string current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            // A OneDrive placeholder can be a reparse point without being a symbolic link or junction.
            if (new FileInfo(current).LinkTarget != null) throw new UnsafePath("听写路径指向了其他目录");
        }
    }

    public static string? AudioPath(string root, DateTime start, string? name)
    {
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Path.GetFileName(name) != name || !name.StartsWith(RecordingNames.Stem(start, "", 0), StringComparison.Ordinal) ||
            Path.GetExtension(name).ToLowerInvariant() is not (".mp3" or ".wav")) return null;
        var path = Path.Combine(RecordingNames.Folder(root, start), name);
        return IsSafe(root, path) ? path : null;
    }

    private static readonly UTF8Encoding MarkdownEncoding = new(false, true);
    internal static string? ReadMarkdown(string path)
    {
        // Preserve even the original UTF-8 BOM as a character. Never replace undecodable handwritten bytes.
        try { return MarkdownEncoding.GetString(File.ReadAllBytes(path)); }
        catch (DecoderFallbackException) { return null; }
    }

    public static void AtomicWrite(string path, string text, string? expected = null)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Encoding.UTF8.GetBytes(text));
                file.Flush(true);
            }
            if (expected != null)
            {
                // Windows will not replace a destination with an open reader. Check just before the rename,
                // after flushing the replacement, while the diary and log writers are still excluded.
                using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (ReadMarkdown(path) != expected) throw new IOException("日记正在被编辑");
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static void Retire(string root, DictationSample[] older, HashSet<DictationSample> expired, IReadOnlySet<string?> retained)
    {
        foreach (var month in older.GroupBy(s => DiaryWriter.DayFolder(root, s.Time.DateTime)))
        {
            string folder = month.Key;
            if (!IsSafe(root, folder) || !Directory.Exists(folder)) continue;
            lock (DiaryWriter.MarkdownGate)
            {
                var originals = new Dictionary<string, string>();
                var updated = new Dictionary<string, string>();
                var audioFiles = new Dictionary<string, DictationSample>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in month)
                {
                    var start = s.Time.DateTime;
                    var audio = AudioPath(root, start, s.AudioName);
                    if (s.AudioName != null && audio == null) continue;
                    if (audio != null && File.Exists(audio) && !MatchesAudio(audio, s)) continue;
                    bool remove = expired.Contains(s);
                    void Edit(string file, Func<string?, string> entry)
                    {
                        var path = Path.Combine(folder, file);
                        if (!IsSafe(root, path) || !File.Exists(path)) return;
                        if (!updated.TryGetValue(path, out var text))
                        {
                            if (ReadMarkdown(path) is not { } original) return;
                            originals[path] = text = original;
                        }
                        var plain = entry(null);
                        var changed = audio == null ? text : ReplaceExact(text, entry(audio), remove ? "" : plain);
                        if (remove && changed == text) changed = ReplaceExact(text, plain, "");
                        updated[path] = changed;
                    }
                    if (s.Diary) Edit($"{start:dd}.md", a => DiaryWriter.Entry(folder, s.Input, start, a));
                    if (s.LogScene is { } scene) Edit($"{start:dd}-默认.md", a => LlmLog.Entry(folder, start, s.Input, s.Output, a, scene));
                    if (audio != null && !retained.Contains(audio) && File.Exists(audio)) audioFiles[audio] = s;
                }
                foreach (var (path, text) in updated.Where(kv => originals[kv.Key] != kv.Value))
                {
                    AtomicWrite(path, text, originals[path]);
                }
                if (audioFiles.Count == 0) continue;
                // Only unreferenced, unchanged recordings may be removed. Read each month's notes once per batch.
                var notes = Directory.EnumerateFiles(folder, "*.md").Select(path =>
                {
                    return IsSafe(root, path) ? ReadMarkdown(path) : null;
                }).ToArray();
                foreach (var (audio, owner) in audioFiles)
                {
                    string name = Path.GetFileName(audio), encoded = name.Replace(" ", "%20");
                    if (notes.Any(md => md == null || md.Contains(encoded, StringComparison.OrdinalIgnoreCase) ||
                        md.Contains(name, StringComparison.OrdinalIgnoreCase))) continue;
                    if (MatchesAudio(audio, owner)) File.Delete(audio);
                }
            }
        }
    }

    private static bool MatchesAudio(string path, DictationSample s)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length == s.AudioBytes && file.LastWriteTimeUtc.Ticks == s.AudioWriteTicks;
    }

    private static string ReplaceExact(string text, string old, string replacement)
    {
        foreach (string newline in new[] { "\r\n", "\n" })
        {
            var needle = old.ReplaceLineEndings(newline);
            int index = text.IndexOf(needle, StringComparison.Ordinal);
            if (index < 0 || index > 0 && text[index - 1] != '\n' ||
                text.IndexOf(needle, index + 1, StringComparison.Ordinal) >= 0) continue;
            return text.Remove(index, needle.Length).Insert(index, replacement.ReplaceLineEndings(newline));
        }
        return text;
    }
}
