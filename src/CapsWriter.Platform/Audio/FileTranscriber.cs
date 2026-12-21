using System.Diagnostics;
using System.Text;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Text;
using CapsWriter.Core.Output;
using CapsWriter.Core.Text.Hotwords;

namespace CapsWriter.Platform.Audio;

public sealed record TranscriptionResult(string MediaPath, string Text, double AudioSeconds, double ElapsedSeconds,
    IReadOnlyList<string> OutputFiles, IReadOnlyList<HotwordMatch> Replaced);

/// <summary>
/// Transcribes audio and video files to subtitles (old file transcription): recognition in 60 s segments, hotwords
/// and rules, one timestamp per character spread over the duration, then .txt / .srt / .json / .merge.txt next to
/// the file.
/// </summary>
public sealed class FileTranscriber(AsrWorker asr, TextProcessor processor, ConfigStore config)
{
    private static readonly UTF8Encoding Utf8 = new(false);

    internal Func<string, double> ReadDuration { get; init; } = AudioDecoder.Duration;
    internal Func<string, CancellationToken, IAsyncEnumerable<float[]>> DecodeAudio { get; init; } = AudioDecoder.DecodeAsync;

    /// <summary>(file, seconds decoded so far, total seconds or 0).</summary>
    public event Action<string, double, double>? Progress;

    public Action<string>? Log { get; set; }
    public ICodexClient Codex { get; init; } = new CodexClient();
    public Func<bool>? DictationBusy { get; init; }

    private async Task<AsrSessionResult> TranscribeCodexAsync(string path, AppConfig cfg, double total, CancellationToken ct)
    {
        var file = cfg.FileTranscription;
        var buffer = new SegmentBuffer(file.SegmentSeconds, file.OverlapSeconds);
        var task = new CodexAudioTask(Codex, cfg.Llm.Codex);
        var terms = CodexSpeech.Spellings(cfg, null, []);
        var transcript = new TranscriptAssembler();
        async Task Append(AudioSegment part)
        {
            while (DictationBusy?.Invoke() == true) await Task.Delay(150, ct).ConfigureAwait(false);
            var result = await task.HearAsync(part.Samples, SpeechMode.File, terms, SceneKind.Unknown, "", ct).ConfigureAwait(false);
            transcript.Add(result.Raw, part.OverlapsPrevious && file.OverlapSeconds > 0);
            Progress?.Invoke(path, part.End / (double)AudioDecoder.SampleRate, total);
        }
        await foreach (var chunk in DecodeAudio(path, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var part in buffer.Append(chunk)) await Append(part).ConfigureAwait(false);
        }
        await Append(buffer.TakeFinal()).ConfigureAwait(false);
        return new AsrSessionResult
        {
            Text = transcript.Text, RawText = transcript.Text, AudioSeconds = buffer.TotalSamples / (double)AudioDecoder.SampleRate
        };
    }

    private async Task<AsrSessionResult> TranscribeLocalAsync(string path, AppConfig cfg, double total, CancellationToken ct)
    {
        var session = asr.StartSession(AsrOptionsFactory.From(cfg, isFile: true));
        using var cancel = ct.Register(session.Cancel);
        double decoded = 0;
        await foreach (var chunk in DecodeAudio(path, ct).ConfigureAwait(false))
        {
            session.Append(chunk);
            decoded += chunk.Length / (double)AudioDecoder.SampleRate;
            Progress?.Invoke(path, decoded, total);
        }
        return await session.FinishAsync().ConfigureAwait(false);
    }

    public async Task<TranscriptionResult> TranscribeAsync(string path, CancellationToken ct = default)
    {
        var cfg = config.Current;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, cfg.Llm.ServiceLifetime);
        ct = stop.Token;
        ct.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        var total = ReadDuration(path);
        var result = cfg.Llm.UseCodex
            ? await TranscribeCodexAsync(path, cfg, total, ct).ConfigureAwait(false)
            : await TranscribeLocalAsync(path, cfg, total, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var text = result.Text;
        var tokens = CodePoints.From(text.Replace(" ", "")).Select(char.ConvertFromUtf32).ToList();
        var timestamps = new List<double>(tokens.Count);
        if (tokens.Count > 0 && result.AudioSeconds > 0)
        {
            double perChar = result.AudioSeconds / tokens.Count;
            for (int i = 0; i < tokens.Count; i++)
                timestamps.Add(i * perChar);
        }
        else
        {
            tokens.Clear();
        }

        var (corrected, replaced) = processor.ProcessTranscript(text, cfg);
        foreach (var m in replaced)
            Log?.Invoke($"Hotword in {Path.GetFileName(path)}: {m.Original} -> {m.Hotword} ({m.Score:F2})");
        if (corrected != text && tokens.Count > 0)
            (tokens, timestamps) = TokenSync.Sync(tokens, timestamps, corrected);
        text = corrected;

        ct.ThrowIfCancellationRequested();
        var outputs = Save(path, text, tokens, timestamps, cfg.FileTranscription, ct, cfg.Llm.UseCodex ? result.AudioSeconds : null);
        Log?.Invoke($"Transcribed {path}: {result.AudioSeconds:F1}s audio in {clock.Elapsed.TotalSeconds:F1}s");
        return new TranscriptionResult(path, text, result.AudioSeconds, clock.Elapsed.TotalSeconds, outputs, replaced);
    }

    /// <summary>Writes the outputs like the old ResultHandler.save_results (CRLF line ends, as Python text mode wrote them).</summary>
    public static List<string> Save(string mediaPath, string text, IReadOnlyList<string> tokens, IReadOnlyList<double> timestamps, FileTranscriptionSettings settings,
        CancellationToken ct = default, double? durationSeconds = null)
    {
        var outputs = new List<(string Path, string Text)>();
        var split = SmartSplit.Split(text);
        string Sibling(string extension) => Path.ChangeExtension(mediaPath, extension);

        if (settings.SaveMerge)
            outputs.Add((Sibling(".merge.txt"), DiaryWriter.Crlf(text)));
        if (settings.SaveTxt)
            outputs.Add((Sibling(".txt"), DiaryWriter.Crlf(split)));
        if (settings.SaveJson)
            outputs.Add((Sibling(".json"), TranscriptJson.Serialize(timestamps, tokens, durationSeconds)));
        if (settings.SaveSrt && tokens.Count > 0)
        {
            var words = tokens.Zip(timestamps, (t, s) => (t.Replace("@", ""), s)).ToList();
            outputs.Add((Sibling(".srt"), DiaryWriter.Crlf(SrtWriter.Generate(words, PyText.SplitLines(split), durationSeconds))));
        }
        CommitOutputs(outputs, ct);
        return outputs.Select(o => o.Path).ToList();
    }

    // Stage the entire set in the destination directory. Keep previous files until all replacements succeed.
    private static void CommitOutputs(List<(string Path, string Text)> outputs, CancellationToken ct)
    {
        var suffix = "." + Guid.NewGuid().ToString("N");
        var staged = outputs.Select(o => (o.Path, o.Text, Temp: o.Path + suffix + ".tmp", Backup: o.Path + suffix + ".bak")).ToArray();
        int committed = 0;
        try
        {
            foreach (var output in staged)
            {
                ct.ThrowIfCancellationRequested();
                Write(output.Temp, output.Text);
            }
            foreach (var output in staged)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(output.Path)) File.Replace(output.Temp, output.Path, output.Backup);
                else File.Move(output.Temp, output.Path);
                committed++;
            }
        }
        catch
        {
            for (int i = committed - 1; i >= 0; i--)
            {
                var output = staged[i];
                try
                {
                    if (File.Exists(output.Backup)) File.Move(output.Backup, output.Path, overwrite: true);
                    else File.Delete(output.Path);
                }
                // Leave a recoverable backup if a writer locked the output during rollback.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        finally
        {
            foreach (var output in staged)
            {
                try
                {
                    File.Delete(output.Temp);
                    if (committed == staged.Length) File.Delete(output.Backup);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Regenerates the .srt from an edited .txt and the .json timestamps (the old srt_from_txt tool).</summary>
    public static string RegenerateSrt(string mediaOrTxtPath)
    {
        var txt = Path.ChangeExtension(mediaOrTxtPath, ".txt");
        var json = Path.ChangeExtension(mediaOrTxtPath, ".json");
        if (!File.Exists(txt) || !File.Exists(json))
            throw new FileNotFoundException("需要同名的 .txt 和 .json 文件", File.Exists(txt) ? json : txt);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(json));
        double? duration = doc.RootElement.TryGetProperty("durationSeconds", out var length) ? length.GetDouble() : null;
        var timestamps = doc.RootElement.GetProperty("timestamps").EnumerateArray().Select(e => e.GetDouble()).ToList();
        var tokens = doc.RootElement.GetProperty("tokens").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
        var words = tokens.Zip(timestamps, (t, s) => (t.Replace("@", ""), s)).ToList();
        var lines = File.ReadAllText(txt).Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        return Write(Path.ChangeExtension(mediaOrTxtPath, ".srt"), DiaryWriter.Crlf(SrtWriter.Generate(words, lines, duration)));
    }

    private static string Write(string path, string content)
    {
        File.WriteAllText(path, content, Utf8);
        return path;
    }
}
