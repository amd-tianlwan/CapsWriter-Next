using System.Text;
using System.Text.Json;
using CapsWriter.Core.Config;
using CapsWriter.Platform.Audio;

namespace CapsWriter.Tests;

public sealed class FileTranscriptionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cw-transcript-" + Guid.NewGuid().ToString("N"));

    public FileTranscriptionTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    [InlineData(8)] [InlineData(9)] [InlineData(10)] [InlineData(11)]
    [InlineData(12)] [InlineData(13)] [InlineData(14)] [InlineData(15)]
    public void EveryOutputCombinationWritesOnlyTheRequestedSiblings(int mask)
    {
        var media = Path.Combine(_directory, "interview.wav");
        File.WriteAllText(media, "original media sentinel");
        var settings = new FileTranscriptionSettings
        {
            SaveTxt = (mask & 1) != 0, SaveSrt = (mask & 2) != 0,
            SaveJson = (mask & 4) != 0, SaveMerge = (mask & 8) != 0,
        };
        var outputs = FileTranscriber.Save(media, "你好。", ["你", "好", "。"], [0, 1, 2], settings);
        var expected = new List<string>();
        if (settings.SaveTxt) expected.Add(Path.ChangeExtension(media, ".txt"));
        if (settings.SaveSrt) expected.Add(Path.ChangeExtension(media, ".srt"));
        if (settings.SaveJson) expected.Add(Path.ChangeExtension(media, ".json"));
        if (settings.SaveMerge) expected.Add(Path.ChangeExtension(media, ".merge.txt"));
        Assert.Equal(expected.Order(), outputs.Order());
        Assert.All(outputs, output => Assert.True(File.Exists(output)));
        Assert.Equal("original media sentinel", File.ReadAllText(media));
        Assert.All(outputs, output => Assert.False(File.ReadAllBytes(output).AsSpan().StartsWith(Encoding.UTF8.Preamble)));
    }

    [Fact]
    public void EmptyRecognitionWritesEmptyTextAndTimestampsButNoSubtitle()
    {
        var media = Path.Combine(_directory, "silence.wav");
        var outputs = FileTranscriber.Save(media, "", [], [], new FileTranscriptionSettings());
        Assert.Equal(2, outputs.Count);
        Assert.Equal("", File.ReadAllText(Path.ChangeExtension(media, ".txt")));
        Assert.False(File.Exists(Path.ChangeExtension(media, ".srt")));
        using var json = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(media, ".json")));
        Assert.Empty(json.RootElement.GetProperty("tokens").EnumerateArray());
        Assert.Empty(json.RootElement.GetProperty("timestamps").EnumerateArray());
    }

    [Fact]
    public void EditedTextRegeneratesSubtitlesWithoutChangingSourceOrTimestamps()
    {
        var media = Path.Combine(_directory, "meeting.mp4");
        FileTranscriber.Save(media, "你好。", ["你", "好", "。"], [0, 1, 2], new FileTranscriptionSettings());
        var timestamps = File.ReadAllBytes(Path.ChangeExtension(media, ".json"));
        File.WriteAllText(Path.ChangeExtension(media, ".txt"), "你好。\r\n", new UTF8Encoding(false));
        var output = FileTranscriber.RegenerateSrt(media);
        Assert.EndsWith(".srt", output);
        Assert.Contains("你好\r\n", File.ReadAllText(output));
        Assert.Equal(timestamps, File.ReadAllBytes(Path.ChangeExtension(media, ".json")));
        Assert.Equal("你好。\r\n", File.ReadAllText(Path.ChangeExtension(media, ".txt")));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void RegenerationReportsWhichCompanionFileIsMissing(bool textExists)
    {
        var media = Path.Combine(_directory, "missing.wav");
        var present = Path.ChangeExtension(media, textExists ? ".txt" : ".json");
        File.WriteAllText(present, "{}");
        var exception = Assert.Throws<FileNotFoundException>(() => FileTranscriber.RegenerateSrt(media));
        Assert.Equal(Path.ChangeExtension(media, textExists ? ".json" : ".txt"), exception.FileName);
        Assert.Equal("{}", File.ReadAllText(present));
    }

    [Fact]
    public void InvalidTimestampJsonDoesNotOverwriteAnExistingSubtitle()
    {
        var media = Path.Combine(_directory, "bad.wav");
        File.WriteAllText(Path.ChangeExtension(media, ".txt"), "正文");
        File.WriteAllText(Path.ChangeExtension(media, ".json"), "not json");
        File.WriteAllText(Path.ChangeExtension(media, ".srt"), "existing subtitle");
        Assert.ThrowsAny<JsonException>(() => FileTranscriber.RegenerateSrt(media));
        Assert.Equal("existing subtitle", File.ReadAllText(Path.ChangeExtension(media, ".srt")));
    }
}
