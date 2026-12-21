using System.Runtime.CompilerServices;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;

namespace CapsWriter.Tests;

public sealed class CodexFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("capswriter-file-test-").FullName;
    private readonly ConfigStore _store = ConfigStore.Transient(new AppConfig
    {
        Llm = new() { UseCodex = true },
        FileTranscription = new() { SaveMerge = true, SegmentSeconds = 2, OverlapSeconds = 1 }
    });
    private readonly LocalRecovery _local = new("unexpected");
    private string Source => Path.Combine(_dir, "recording.mp4");

    private static async IAsyncEnumerable<float[]> Frames([EnumeratorCancellation] CancellationToken ct)
    {
        for (int i = 0; i < 5; i++)
        {
            ct.ThrowIfCancellationRequested();
            yield return Enumerable.Repeat(.02f, 16000).ToArray();
            await Task.Yield();
        }
    }

    private FileTranscriber Transcriber(AsrWorker worker, FakeCodex codex) => new(worker, new TextProcessor(), _store)
    {
        Codex = codex, ReadDuration = _ => 5, DecodeAudio = (_, ct) => Frames(ct)
    };

    [Fact]
    public async Task RespectsGlobalChoiceAndSegmentOverlapAndKeepsAllSpeakers()
    {
        using var worker = new AsrWorker(() => _local);
        int index = 0;
        var fake = new FakeCodex(_ => ++index == 1 ? """{"raw":"甲说今天先测试"}""" : """{"raw":"今天先测试乙说明天再讨论"}""");
        var transcriber = Transcriber(worker, fake);
        var result = await transcriber.TranscribeAsync(Source);
        Assert.Equal(2, fake.Calls.Count);
        Assert.All(fake.Calls, c =>
        {
            Assert.Contains("所有说话者", c.Instructions);
            Assert.Null(c.Reference);
            Assert.Equal(3 * 32000 + 44, c.Audio!.Length);
            Assert.DoesNotContain(Source, c.Text);
        });
        Assert.False(fake.Settings[1].AutoUpgrade);
        Assert.Equal("甲说今天先测试乙说明天再讨论", result.Text);
        Assert.Equal(4, result.OutputFiles.Count);
        Assert.Equal(5, result.AudioSeconds);
        Assert.True(File.Exists(FileTranscriber.RegenerateSrt(Source)));
        Assert.Equal(0, _local.Calls);
        _store.Update(c => c.Llm.UseCodex = false);
        await transcriber.TranscribeAsync(Source);
        Assert.True(_local.Calls > 0);
        Assert.Equal(2, fake.Calls.Count);
    }

    [Fact]
    public async Task CancelOrChangeModeDoesNotSendRemainingSegmentsOrOverwriteOutputs()
    {
        using var worker = new AsrWorker(() => _local);
        string output = Path.ChangeExtension(Source, ".txt");
        File.WriteAllText(output, "old");
        var fake = new FakeCodex(_ =>
        {
            _store.Update(c => c.Llm.UseCodex = false);
            return """{"raw":"partial"}""";
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transcriber(worker, fake).TranscribeAsync(Source));
        Assert.Single(fake.Calls);
        Assert.Equal("old", File.ReadAllText(output));
        Assert.Equal(0, _local.Calls);
    }

    [Fact]
    public async Task FailedFileRestartsAtBeginning()
    {
        using var worker = new AsrWorker(() => _local);
        int calls = 0;
        var fake = new FakeCodex(_ => ++calls == 2 ? "broken" : """{"raw":"今天见"}""");
        var transcriber = Transcriber(worker, fake);
        await Assert.ThrowsAsync<InvalidDataException>(() => transcriber.TranscribeAsync(Source));
        Assert.Empty(Directory.GetFiles(_dir));
        await transcriber.TranscribeAsync(Source);
        Assert.Equal(4, fake.Calls.Count);
        Assert.Equal(0, _local.Calls);
    }

    [Fact]
    public void SubtitleEndsAtMediaBoundaryIncludingAfterEditing()
    {
        string[] chars = ["你", "好", "吗"];
        FileTranscriber.Save(Source, "你好吗", chars, [0, .3, .6], _store.Current.FileTranscription, durationSeconds: .9);
        Assert.Contains("--> 00:00:00,900", File.ReadAllText(Path.ChangeExtension(Source, ".srt")));
        File.WriteAllText(Path.ChangeExtension(Source, ".txt"), "你们好吗？");
        Assert.Contains("--> 00:00:00,900", File.ReadAllText(FileTranscriber.RegenerateSrt(Source)));
    }

    [Fact]
    public async Task WriteFailureRestoresEarlierFilesAndLeavesNoIntermediateOutput()
    {
        using var worker = new AsrWorker(() => _local);
        var previous = Path.ChangeExtension(Source, ".merge.txt");
        File.WriteAllText(previous, "previous transcription");
        Directory.CreateDirectory(Path.ChangeExtension(Source, ".txt"));
        var error = await Record.ExceptionAsync(() => Transcriber(worker, new FakeCodex(_ => """{"raw":"新的结果"}""")).TranscribeAsync(Source));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal("previous transcription", File.ReadAllText(previous));
        Assert.Equal([previous], Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task LiveDictationTakesPriorityBetweenSegments()
    {
        using var worker = new AsrWorker(() => _local);
        int checks = 0;
        var fake = new FakeCodex(_ => """{"raw":"今天见"}""");
        var transcriber = new FileTranscriber(worker, new TextProcessor(), _store)
        {
            Codex = fake, ReadDuration = _ => 5, DecodeAudio = (_, ct) => Frames(ct),
            DictationBusy = () => ++checks == 2
        };
        await transcriber.TranscribeAsync(Source);
        Assert.Equal(3, checks);
        Assert.Equal(2, fake.Calls.Count);
    }

    [Fact]
    public async Task ManualLearningCanReadExistingHistoryWithCodexWithoutAKey()
    {
        var history = new DictationHistory(_dir, "test");
        history.Record("部署 VLM", "部署 vLLM");
        var fake = new FakeCodex(_ => """{"entries":[]}""");
        var http = new FakeServer(_ => throw new Exception("Unexpected HTTP"));
        using var client = new ChatClient(http) { Codex = fake };
        using var learner = new GlossaryLearner(_store, history, client);
        await learner.LearnAsync();
        Assert.Contains("部署 vLLM", Assert.Single(fake.Calls).Text);
        Assert.Equal(0, http.Calls);
    }

    public void Dispose() => Directory.Delete(_dir, true);
}
