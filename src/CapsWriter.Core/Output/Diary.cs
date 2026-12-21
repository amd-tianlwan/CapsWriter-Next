using System.Text;
using System.Text.RegularExpressions;
using CapsWriter.Core.Text;

namespace CapsWriter.Core.Output;

/// <summary>Daily Markdown diary of dictations with links to the recordings (old core/client/diary).</summary>
public sealed class DiaryWriter
{
    /// <summary>Written at the top of each new day file, as the old app did.</summary>
    public const string Header =
        "```txt\n" +
        "正则表达式 Tip\n" +
        "\n" +
        "匹配到音频文件链接：\\[(.+)\\]\\((.{10,})\\)[\\s]*\n" +
        "替换为 HTML 控件：<audio controls><source src=\"$2\" type=\"audio/mpeg\">$1</audio>\\n\\n\n" +
        "\n" +
        "匹配 HTML 控件：<audio controls><source src=\"(.+)\" type=\"audio/mpeg\">(.+)</audio>\\n\\n\n" +
        "替换为文件链接：[$2]($1) \n" +
        "```\n" +
        "\n" +
        "\n";

    private static readonly UTF8Encoding Utf8 = new(false);
    internal static readonly Lock MarkdownGate = new();
    private readonly string _baseDir;

    public DiaryWriter(string baseDir) => _baseDir = baseDir;

    public static string DayFolder(string baseDir, DateTime time) =>
        Path.Combine(baseDir, time.ToString("yyyy"), time.ToString("MM"));

    /// <summary>Appends "[HH:MM:SS](assets/...) text" (or "HH:MM:SS text" without audio) to YYYY/MM/DD.md.</summary>
    public string Write(string text, DateTime start, string? audioFile)
    {
        var folder = DayFolder(_baseDir, start);
        var file = Path.Combine(folder, start.ToString("dd") + ".md");
        var entry = Entry(folder, text, start, audioFile);
        lock (MarkdownGate)
        {
            Directory.CreateDirectory(folder);
            if (!File.Exists(file))
                File.WriteAllText(file, Crlf(Header), Utf8);
            File.AppendAllText(file, Crlf(entry), Utf8);
        }
        return file;
    }

    internal static string Entry(string folder, string text, DateTime start, string? audioFile)
    {
        var hms = start.ToString("HH:mm:ss");
        var link = audioFile is null ? "" : MarkdownLink(folder, audioFile);
        return link.Length > 0 ? $"[{hms}]({link}) {text}\n\n" : $"{hms} {text}\n\n";
    }

    /// <summary>Path of <paramref name="target"/> relative to <paramref name="folder"/>, '/' separated, spaces as %20.</summary>
    public static string MarkdownLink(string folder, string target) =>
        Path.GetRelativePath(folder, target).Replace('\\', '/').Replace(" ", "%20");

    /// <summary>The old app wrote through Python text mode on Windows, so every line ends with CRLF.</summary>
    public static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");
}

/// <summary>Where recordings go and what they are called (old AudioFileManager).</summary>
public static partial class RecordingNames
{
    [GeneratedRegex("[\\\\/:\"*?<>|\\x00-\\x1F]")]
    private static partial Regex Illegal();

    public static string Folder(string baseDir, DateTime start) =>
        Path.Combine(DiaryWriter.DayFolder(baseDir, start), "assets");

    /// <summary>"(YYYYMMDD-HHMMSS)" followed by the first <paramref name="length"/> characters of the text.</summary>
    public static string Stem(DateTime start, string text, int length)
    {
        var cps = CodePoints.From(text);
        var head = CodePoints.ToString(cps.AsSpan(0, Math.Min(Math.Max(0, length), cps.Length)));
        return $"({start:yyyyMMdd-HHmmss}){Illegal().Replace(head, " ")}";
    }

    /// <summary>A path in <paramref name="folder"/> that does not exist yet, adding " (2)", " (3)"... when needed.</summary>
    public static string Unique(string folder, string stem, string extension)
    {
        var path = Path.Combine(folder, stem + extension);
        for (int i = 2; File.Exists(path); i++)
            path = Path.Combine(folder, $"{stem} ({i}){extension}");
        return path;
    }
}
