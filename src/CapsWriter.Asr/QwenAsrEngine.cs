using System.Diagnostics;
using CapsWriter.Asr.Decoder;
using CapsWriter.Asr.Encoder;

namespace CapsWriter.Asr;

public sealed record QwenAsrOptions
{
    public required string ModelDirectory { get; init; }
    public string FrontendFile { get; init; } = QwenAsrModel.FrontendFile;
    public string BackendFile { get; init; } = QwenAsrModel.BackendFile;
    public string DecoderFile { get; init; } = QwenAsrModel.DecoderFile;
    public bool UseDirectML { get; init; } = true;
    public bool UseGpuDecoder { get; init; } = true;
    public bool AllowCpuFallback { get; init; } = true;
    public int ContextSize { get; init; } = 2048;
    public float MaxSegmentSeconds { get; init; } = 80f;
    public int DmlPadSeconds { get; init; } = 30;
}

/// <summary>The three files of Qwen3-ASR-1.7B as published for CapsWriter-Offline.</summary>
public static class QwenAsrModel
{
    public const string Name = "Qwen3-ASR-1.7B";
    public const string FrontendFile = "qwen3_asr_encoder_frontend.onnx";
    public const string BackendFile = "qwen3_asr_encoder_backend.onnx";
    public const string DecoderFile = "qwen3_asr_llm.gguf";
    public const string InstallationMarkerFileName = ".capswriter-model-installing";

    public static readonly IReadOnlyList<string> Files = [FrontendFile, BackendFile, DecoderFile];

    public static bool HasIncompleteInstallation(string directory)
        => File.Exists(Path.Combine(directory, InstallationMarkerFileName));

    public static bool IsReady(string directory) => MissingFiles(directory).Count == 0;

    public static IReadOnlyList<string> MissingFiles(string directory)
        => HasIncompleteInstallation(directory) ? Files.ToList()
        : Files.Where(f => !File.Exists(Path.Combine(directory, f)) || new FileInfo(Path.Combine(directory, f)).Length == 0).ToList();
}

public sealed class SegmentResult
{
    public string Text { get; init; } = "";
    public double AudioSeconds { get; init; }
    public double EncodeSeconds { get; init; }
    public DecodeResult Decode { get; init; } = new();
}

/// <summary>Encoder + decoder. Not thread-safe: run every call on one worker thread.</summary>
public sealed class QwenAsrEngine : IAsrEngine
{
    public const int SampleRate = 16000;

    private readonly QwenAsrOptions _options;
    private readonly Action<string>? _log;

    public AsrEngineInfo Info => new(Encoder.UsesDirectML, Decoder.UsesGpu, Decoder.UsesGpu || Encoder.UsesDirectML ? "GPU" : "CPU");

    public QwenAudioEncoder Encoder { get; }
    public QwenDecoder Decoder { get; }

    private QwenAsrEngine(QwenAsrOptions options, QwenAudioEncoder encoder, QwenDecoder decoder, Action<string>? log)
    {
        _options = options;
        _log = log;
        Encoder = encoder;
        Decoder = decoder;
    }

    public static QwenAsrEngine Load(QwenAsrOptions options, Action<string>? log = null)
    {
        var dir = options.ModelDirectory;
        var encoder = new QwenAudioEncoder(Path.Combine(dir, options.FrontendFile), Path.Combine(dir, options.BackendFile),
            options.UseDirectML, options.DmlPadSeconds, log, options.AllowCpuFallback);
        QwenDecoder decoder;
        try
        {
            decoder = new QwenDecoder(Path.Combine(dir, options.DecoderFile), options.UseGpuDecoder, options.ContextSize, 4096, log, options.AllowCpuFallback);
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
        var engine = new QwenAsrEngine(options, encoder, decoder, log);
        // The first decode compiles the GPU pipelines (several seconds); do it now instead of on the first sentence.
        try { engine.Warmup(); return engine; }
        catch { engine.Dispose(); throw; }
    }

    public DateTime LastUsedUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>Runs a tiny decode on silence to wake the GPU and compile pipelines.</summary>
    public void Warmup()
    {
        DecodeSegment(new float[SampleRate], context: "", language: "auto");
    }

    /// <summary>
    /// Recognizes one segment exactly like the old server's decode_stream: truncate to 80 s, encode,
    /// greedy decode with retries. <paramref name="language"/> is a unified code ("auto", "chinese", ...).
    /// </summary>
    public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
    {
        int max = (int)(_options.MaxSegmentSeconds * SampleRate);
        if (audio.Length > max) throw new ArgumentOutOfRangeException(nameof(audio), "Audio must be segmented before recognition.");
        cancel.ThrowIfCancellationRequested();
        foreach (float sample in audio)
            if (!float.IsFinite(sample)) throw new ArgumentException("Audio contains a non-finite sample.", nameof(audio));

        var sw = Stopwatch.StartNew();
        var embd = Encoder.Encode(audio, out int frames);
        double encode = sw.Elapsed.TotalSeconds;

        var prompt = Decoder.BuildPrompt(embd, frames, "", context, AsrLanguages.ToQwen(language), out int total);
        _log?.Invoke($"ASR segment: samples={audio.Length}, audioFrames={frames}, promptTokens={total}, context={Decoder.ContextSize}, batch={Decoder.BatchSize}, backend={Info.Backend}, encode={encode:F3}s");
        var result = Decoder.SafeDecode(prompt, total, rollback: 5, isLastChunk: true, temperature: 0f, cancel);
        if (result.Failed) throw new AsrInferenceException($"语音解码失败（代码 {result.NativeCode}）");
        if (result.Aborted) throw new AsrInputException("识别出现重复内容，请重新录音");
        cancel.ThrowIfCancellationRequested();
        LastUsedUtc = DateTime.UtcNow;
        return new SegmentResult
        {
            Text = result.Text,
            AudioSeconds = audio.Length / (double)SampleRate,
            EncodeSeconds = encode,
            Decode = result,
        };
    }

    public void Dispose()
    {
        Decoder.Dispose();
        Encoder.Dispose();
    }
}
