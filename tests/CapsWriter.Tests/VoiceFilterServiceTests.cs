using CapsWriter.Asr;
using CapsWriter.Asr.Voice;
using CapsWriter.Core.Config;
using CapsWriter.Platform.Audio;

namespace CapsWriter.Tests;

public sealed class VoiceFilterServiceTests : IDisposable
{
    private const int Rate = SegmentBuffer.SampleRate;
    private readonly string _home = Path.Combine(Path.GetTempPath(), "cw-voice-" + Guid.NewGuid().ToString("N"));
    private string Model => Path.Combine(_home, "models", "voice.onnx");
    private string Profile => Path.Combine(_home, "voice", "profile.json");

    public VoiceFilterServiceTests() => Directory.CreateDirectory(_home);
    public void Dispose() => Directory.Delete(_home, true);

    private VoiceFilterService Service(bool model = true)
    {
        if (model)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Model)!);
            File.WriteAllText(Model, "stands for the model file");
        }
        return new VoiceFilterService(Model, Profile, _home, () => new VoiceFilterTests.PitchEmbedder());
    }

    /// <summary>A saved dictation of the given day and time: 16 kHz mono PCM, as the decoder reads any recording.</summary>
    private void SaveRecording(string stamp, params (double Seconds, char Kind)[] parts)
    {
        var audio = VoiceFilterTests.Recording(parts);
        var folder = Path.Combine(_home, stamp[..4], stamp[4..6], "assets");
        Directory.CreateDirectory(folder);
        using var stream = File.Create(Path.Combine(folder, $"({stamp})说了什么.wav"));
        using var writer = new BinaryWriter(stream);
        int data = audio.Length * 2;
        writer.Write("RIFF"u8); writer.Write(36 + data); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(Rate); writer.Write(Rate * 2);
        writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(data);
        foreach (float sample in audio)
            writer.Write((short)Math.Round(sample * 32767));
    }

    [Fact]
    public async Task WithoutTheModelNothingIsFiltered()
    {
        using var service = Service(model: false);
        await service.Start();
        Assert.Equal(VoiceFilterState.NoModel, service.Status.State);
        Assert.Null(service.Create());
    }

    [Fact]
    public async Task TheVoiceIsLearnedFromTheSavedDictationsAndKept()
    {
        // Ten dictations of three sentences each; in two of them a colleague speaks as well.
        for (int i = 0; i < 10; i++)
        {
            SaveRecording($"20261126-10{i:00}00", (4, 'u'), (0.6, '-'), i < 2 ? (3.0, 'O') : (3.0, 'u'), (0.6, '-'), (4, 'u'), (0.5, '-'));
        }
        using (var service = Service())
        {
            var states = new List<VoiceFilterState>();
            service.Changed += () => states.Add(service.Status.State);
            await service.Start();
            Assert.Equal([VoiceFilterState.Learning, VoiceFilterState.Ready], states);
            var profile = service.Status.Profile!;
            Assert.Equal(10, profile.Recordings);
            Assert.Equal(28, profile.Islands);
            Assert.Equal(2, profile.LeftOut);
            // The colleague's stretches did not shift the average.
            Assert.InRange(SpeakerEmbedder.Cosine(profile.Vector, [1, 0]), 0.999, 1.001);
            Assert.NotNull(service.Create());
        }

        // The next start reads the saved profile instead of learning again.
        using var again = Service();
        var later = new List<VoiceFilterState>();
        again.Changed += () => later.Add(again.Status.State);
        await again.Start();
        Assert.Equal([VoiceFilterState.Ready], later);
        Assert.Equal(28, again.Status.Profile!.Islands);
    }

    [Fact]
    public async Task TooLittleSpeechGivesNoProfileUntilTheUserRecordsOne()
    {
        SaveRecording("20261126-100000", (4, 'u'), (0.6, '-'), (4, 'u'), (0.5, '-'));
        using var service = Service();
        await service.Start();
        Assert.Equal(VoiceFilterState.TooLittle, service.Status.State);
        Assert.Null(service.Create());
        Assert.False(File.Exists(Profile));

        // Too short a recording changes nothing; half a minute of sentences is a profile.
        Assert.False(service.Enroll(VoiceFilterTests.Recording((3, 'u'), (0.5, '-'))));
        Assert.Equal(VoiceFilterState.TooLittle, service.Status.State);
        Assert.True(service.Enroll(VoiceFilterTests.Recording((4, 'u'), (0.6, '-'), (4, 'u'), (0.6, '-'), (4, 'u'), (0.6, '-'), (4, 'u'), (0.5, '-'))));
        Assert.Equal(VoiceFilterState.Ready, service.Status.State);
        Assert.Equal("enrolled", service.Status.Profile!.Source);
        Assert.NotNull(service.Create());
        Assert.Equal("enrolled", VoiceProfile.Load(Profile)!.Source);
    }

    [Fact]
    public async Task TheSwitchIsReadForEveryRecording()
    {
        for (int i = 0; i < 10; i++)
            SaveRecording($"20261126-10{i:00}00", (4, 'u'), (0.6, '-'), (4, 'u'), (0.6, '-'), (4, 'u'), (0.5, '-'));
        bool on = true;
        using var service = Service();
        service.Enabled = () => on;
        await service.Start();
        Assert.NotNull(service.Create());
        on = false;
        Assert.Null(service.Create());
    }

    [Fact]
    public async Task RelearningWithTooLittleSpeechKeepsTheProfile()
    {
        using var service = Service();
        await service.Start();
        Assert.True(service.Enroll(VoiceFilterTests.Recording((4, 'u'), (0.6, '-'), (4, 'u'), (0.6, '-'), (4, 'u'), (0.6, '-'), (4, 'u'), (0.5, '-'))));
        await service.LearnAsync();
        Assert.Equal(VoiceFilterState.Ready, service.Status.State);
        Assert.Equal("enrolled", service.Status.Profile!.Source);
        Assert.NotEqual("", service.Status.Detail);
    }

    [Fact]
    public void RecordingsAreReadNewestFirstFromTheMonthFoldersOnly()
    {
        SaveRecording("20261031-235900", (1, 'u'));
        SaveRecording("20261126-100000", (1, 'u'));
        SaveRecording("20261102-080000", (1, 'u'));
        Directory.CreateDirectory(Path.Combine(_home, "history", "11", "assets"));
        File.WriteAllText(Path.Combine(_home, "history", "11", "assets", "(20261127-000000)不是录音.wav"), "");
        File.WriteAllText(Path.Combine(_home, "2026", "11", "assets", "(20261127-000000)日记.md"), "");
        Assert.Equal(["(20261126-100000)说了什么.wav", "(20261102-080000)说了什么.wav", "(20261031-235900)说了什么.wav"],
            VoiceFilterService.RecentRecordings(_home).Select(Path.GetFileName));
    }

    [Fact]
    public void AProfileOfAnotherModelOrABrokenFileIsNotUsed()
    {
        var profile = new VoiceProfile { Created = DateTimeOffset.Now, Islands = 30, Seconds = 90, Recordings = 10, Vector = [0.6f, 0.8f] };
        profile.Save(Profile);
        var loaded = VoiceProfile.Load(Profile)!;
        Assert.Equal([0.6f, 0.8f], loaded.Vector);
        Assert.Equal(30, loaded.Islands);

        (profile with { Model = "another-model.onnx" }).Save(Profile);
        Assert.Null(VoiceProfile.Load(Profile));
        File.WriteAllText(Profile, "{ not json");
        Assert.Null(VoiceProfile.Load(Profile));
        Assert.Null(VoiceProfile.Load(Path.Combine(_home, "missing.json")));
    }

    [Fact]
    public void TheSettingIsOnInANewFileAndTheSwitchChangesOnlyItself()
    {
        var config = new AppConfig();
        Assert.True(config.Recognition.FilterOtherVoices);
        config.Recognition.Language = "zh";
        SettingsEdits.SetVoiceFilter(config.Recognition, false);
        Assert.False(config.Recognition.FilterOtherVoices);
        Assert.Equal("zh", config.Recognition.Language);
        // Files are never filtered, whatever the switch says.
        using var service = Service(model: false);
        Assert.Null(AsrOptionsFactory.From(config, isFile: true, service).VoiceFilter);
        Assert.NotNull(AsrOptionsFactory.From(config, isFile: false, service).VoiceFilter);
        Assert.Null(AsrOptionsFactory.From(config, isFile: false).VoiceFilter);
    }
}
