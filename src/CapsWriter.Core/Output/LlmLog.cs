using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Output;

/// <summary>Per-day, per-role Markdown log of LLM inputs and results (old llm_write_md), next to the diary.</summary>
public static partial class LlmLog
{
    public const string Header = "# LLM 对话记录\n\n";

    [GeneratedRegex("[\\\\/:\"*?<>|\\x00-\\x1F]")]
    private static partial Regex Illegal();

    /// <param name="scene">Where it went ("聊天（Teams） · 窗口：…"); written before the input, which tools/eval parses.</param>
    public static string Write(string baseDir, string input, string output, string roleName, DateTime start, string? audioFile, string scene = "")
    {
        var folder = DiaryWriter.DayFolder(baseDir, start);
        var role = Illegal().Replace(string.IsNullOrWhiteSpace(roleName) ? "默认" : roleName, " ").Trim();
        var file = Path.Combine(folder, $"{start:dd}-{role}.md");
        var entry = Entry(folder, start, input, output, audioFile, scene);
        lock (DiaryWriter.MarkdownGate)
        {
            Directory.CreateDirectory(folder);
            if (!File.Exists(file))
                File.WriteAllText(file, DiaryWriter.Crlf(Header), new UTF8Encoding(false));
            File.AppendAllText(file, DiaryWriter.Crlf(entry), new UTF8Encoding(false));
        }
        return file;
    }

    internal static string Entry(string folder, DateTime start, string input, string output, string? audioFile, string scene)
    {
        var hms = start.ToString("HH:mm:ss");
        var sb = new StringBuilder();
        sb.Append(audioFile is null
            ? $"#### [{hms}]\n\n"
            : $"#### [[{hms}]]({DiaryWriter.MarkdownLink(folder, audioFile)})\n\n");
        if (scene.Length > 0)
            sb.Append($"**场景**：{scene}\n\n");
        sb.Append($"**输入**：{input}\n\n");
        sb.Append($"**输出**：{output}\n\n");
        sb.Append("---\n\n");
        return sb.ToString();
    }
}
