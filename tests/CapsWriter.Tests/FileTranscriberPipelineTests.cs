using System.Runtime.CompilerServices;
using System.Text.Json;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;

namespace CapsWriter.Tests;

public sealed class FileTranscriberPipelineTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cw-file-pipeline-" + Guid.NewGuid().ToString("N"));
    private readonly string _media;

    public FileTranscriberPipelineTests()
    {
        Directory.CreateDirectory(_directory);
        _media = Path.Combine(_directory, "clip.wav");
        File.WriteAllText(_media, "source fixture; decoding is injected");
    }

    public void Dispose() => Directory.Delete(_directory, true);

    private sealed class Engine(Func<CancellationToken, SegmentResult> recognize) : IAsrEngine
    {
        public int Calls;
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "unit test");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
        { Calls++; return recognize(cancel); }
        public void Warmup() { }
        public void Dispose() { }
    }

    private static async IAsyncEnumerable<float[]> Blocks(int[] lengths, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (int length in lengths)
        {
            ct.ThrowIfCancellationRequested();
            yield return new float[length];
            await Task.Yield();
        }
    }

    private FileTranscriber Create(AsrWorker worker, AppConfig? config = null, double total = 2,
        Func<string, CancellationToken, IAsyncEnumerable<float[]>>? decode = null)
    {
        config ??= new AppConfig();
        config.FileTranscription.SaveMerge = true;
        var processor = new TextProcessor();
        processor.Update(config.Hotwords);
        return new FileTranscriber(worker, processor, ConfigStore.Transient(config))
        {
            ReadDuration = path => { Assert.Equal(_media, path); return total; },
            DecodeAudio = decode ?? ((path, ct) => { Assert.Equal(_media, path); return Blocks([8000, 16000], ct); }),
        };
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(0.0)]
    public async Task SuccessfulFileProducesAllOutputsAndReportsDecodedProgress(double total)
    {
        var engine = new Engine(_ => new SegmentResult { Text = "文件转录完成。" });
        using var worker = new AsrWorker(() => engine);
        var transcriber = Create(worker, total: total);
        var progress = new List<(string Path, double Done, double Total)>();
        transcriber.Progress += (path, done, all) => progress.Add((path, done, all));

        var result = await transcriber.TranscribeAsync(_media).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(_media, result.MediaPath);
        Assert.Equal("文件转录完成。", result.Text);
        Assert.Equal(1.5, result.AudioSeconds);
        Assert.True(result.ElapsedSeconds >= 0);
        Assert.Equal(1, engine.Calls);
        Assert.Equal(new[] { (_media, 0.5, total), (_media, 1.5, total) }, progress);
        Assert.Equal(4, result.OutputFiles.Count);
        Assert.All(result.OutputFiles, path => Assert.True(File.Exists(path)));
        Assert.Equal(result.Text, File.ReadAllText(Path.ChangeExtension(_media, ".merge.txt")));
        Assert.Contains("文件转录完成。", File.ReadAllText(Path.ChangeExtension(_media, ".txt")));
        Assert.Contains("-->", File.ReadAllText(Path.ChangeExtension(_media, ".srt")));
        AssertTimelineMatches(result.Text, result.AudioSeconds);
    }

    [Fact]
    public async Task HotwordCorrectionIsSavedAndSubtitleTokensStayAligned()
    {
        var cfg = new AppConfig();
        cfg.Hotwords.Entries = [new HotwordEntry { Word = "vLLM", Aliases = ["VLM"] }];
        cfg.Hotwords.RulesEnabled = false;
        using var worker = new AsrWorker(() => new Engine(_ => new SegmentResult { Text = "用 VLM 测试。" }));
        var transcriber = Create(worker, cfg);
        var logs = new List<string>();
        transcriber.Log = logs.Add;
        var result = await transcriber.TranscribeAsync(_media).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("vLLM", result.Text);
        Assert.Contains(logs, message => message.Contains("VLM -> vLLM", StringComparison.Ordinal));
        Assert.Contains(logs, message => message.StartsWith("Transcribed ", StringComparison.Ordinal));
        Assert.DoesNotContain("VLM", result.Text);
        Assert.Contains(result.Replaced, match => match.Original == "VLM" && match.Hotword == "vLLM");
        Assert.Contains("vLLM", File.ReadAllText(Path.ChangeExtension(_media, ".txt")));
        AssertTimelineMatches(result.Text, result.AudioSeconds);
    }

    private void AssertTimelineMatches(string text, double seconds)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(_media, ".json")));
        var tokens = doc.RootElement.GetProperty("tokens").EnumerateArray().Select(t => t.GetString()!).ToArray();
        var times = doc.RootElement.GetProperty("timestamps").EnumerateArray().Select(t => t.GetDouble()).ToArray();
        Assert.Equal(text.Replace(" ", ""), string.Concat(tokens).Replace(" ", ""));
        Assert.Equal(tokens.Length, times.Length);
        Assert.All(times, time => Assert.InRange(time, 0, seconds));
        Assert.True(times.Zip(times.Skip(1)).All(pair => pair.First <= pair.Second));
    }

    [Fact]
    public async Task EmptyRecognitionWritesEmptyTextAndJsonWithoutInventingSubtitles()
    {
        using var worker = new AsrWorker(() => new Engine(_ => new SegmentResult()));
        var result = await Create(worker).TranscribeAsync(_media).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("", result.Text);
        Assert.Equal(3, result.OutputFiles.Count);
        Assert.False(File.Exists(Path.ChangeExtension(_media, ".srt")));
        Assert.Equal("", File.ReadAllText(Path.ChangeExtension(_media, ".txt")));
        AssertTimelineMatches("", result.AudioSeconds);
    }

    [Fact]
    public async Task RecognitionFailureDoesNotOverwriteAnEarlierTranscript()
    {
        var existing = Path.ChangeExtension(_media, ".txt");
        File.WriteAllText(existing, "previous transcript");
        using var worker = new AsrWorker(() => new Engine(_ => throw new AsrInferenceException("model failed")));
        await Assert.ThrowsAsync<AsrInferenceException>(() => Create(worker).TranscribeAsync(_media).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("previous transcript", File.ReadAllText(existing));
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
    }

    [Fact]
    public async Task CancellingDuringDecodeDisposesTheSourceAndWritesNoOutputs()
    {
        using var stop = new CancellationTokenSource();
        bool disposed = false;
        async IAsyncEnumerable<float[]> Decode(string _, [EnumeratorCancellation] CancellationToken cancellation)
        {
            try
            {
                yield return new float[1600];
                await Task.Delay(Timeout.Infinite, cancellation);
            }
            finally { disposed = true; }
        }
        using var worker = new AsrWorker(() => new Engine(_ => new SegmentResult { Text = "should not be saved" }));
        var transcriber = Create(worker, decode: Decode);
        transcriber.Progress += (_, _, _) => stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transcriber.TranscribeAsync(_media, stop.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(disposed);
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task CancellingPendingRecognitionWritesNoOutputs()
    {
        using var stop = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var worker = new AsrWorker(() => new Engine(cancellation =>
        {
            entered.Set();
            cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            cancellation.ThrowIfCancellationRequested();
            return new SegmentResult { Text = "should not be saved" };
        }));
        var pending = Create(worker).TranscribeAsync(_media, stop.Token);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(Directory.GetFiles(_directory));
    }
}
