using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Memory;

namespace CapsWriter.Platform.Audio;

public static class AsrOptionsFactory
{
    /// <summary>
    /// Recognition options for a dictation (cut in its pauses) or a file (fixed windows), from the current settings.
    /// <paramref name="voice"/> filters other people's speech out of dictations; files are never filtered.
    /// </summary>
    public static AsrSessionOptions From(AppConfig cfg, bool isFile, VoiceFilterService? voice = null) => new()
    {
        VoiceFilter = isFile || voice is null ? null : voice.Create,
        Context = Glossary.AsrContext(cfg),
        Language = cfg.Recognition.Language,
        ContextMinSeconds = isFile ? 0 : cfg.Recognition.ContextMinSeconds,
        ConvertNumbers = cfg.Recognition.ConvertNumbers,
        AdjustSpacing = cfg.Recognition.AdjustSpacing,
        SegmentSeconds = cfg.FileTranscription.SegmentSeconds,
        OverlapSeconds = cfg.FileTranscription.OverlapSeconds,
        Segmentation = isFile ? null : SegmentationProfile.Dictation,
        IsFile = isFile,
    };
}
