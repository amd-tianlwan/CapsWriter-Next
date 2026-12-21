using System.Text.Json;
using CapsWriter.Core.Config;
using CapsWriter.Core.Text.Hotwords;

namespace CapsWriter.Core.Text;

public sealed record ProcessedDictation(
    string Text,
    IReadOnlyList<HotwordMatch> Replaced,
    IReadOnlyList<HotwordMatch> Similar);

/// <summary>
/// Post-processing of recognized text, in the old client's order. Correctors are rebuilt when the hotword settings
/// change and swapped in atomically, so edits in the settings window apply to the next result.
/// </summary>
public sealed class TextProcessor
{
    private sealed record Correctors(string Key, PhonemeCorrector Hotwords, RuleCorrector Rules);

    private static readonly Correctors Empty = new("", new PhonemeCorrector([]), new RuleCorrector([]));

    private volatile Correctors _current = Empty;
    private readonly Lock _buildGate = new();

    public int HotwordCount => _current.Hotwords.Count;
    public int RuleCount => _current.Rules.Count;

    /// <summary>Rebuilds the correctors if the hotword entries, thresholds or rules differ from the current ones.</summary>
    public void Update(HotwordSettings settings)
    {
        var key = JsonSerializer.Serialize(new { settings.Threshold, settings.SimilarThreshold, settings.Entries, settings.Rules });
        lock (_buildGate)
        {
            if (_current.Key == key)
                return;
            var hotwords = new PhonemeCorrector(PhonemeCorrector.FromEntries(settings.Entries), settings.Threshold, settings.SimilarThreshold);
            var rules = new RuleCorrector(settings.Rules);
            _current = new Correctors(key, hotwords, rules);
        }
    }

    /// <summary>A finished dictation: traditional conversion, hotwords, trailing punctuation, regex rules.</summary>
    public ProcessedDictation ProcessDictation(string text, AppConfig config, string? foregroundApp)
    {
        var c = _current;
        if (config.General.TraditionalConvert)
            text = Zhconv.Convert(text, config.General.TraditionalLocale);

        var correction = c.Hotwords.Correct(text, 10);
        if (config.Hotwords.Enabled)
            text = correction.Text;

        text = StripTrailing(text, config.Output, foregroundApp);

        if (config.Hotwords.RulesEnabled)
            text = c.Rules.Substitute(text);

        return new ProcessedDictation(text, config.Hotwords.Enabled ? correction.Matches : [], correction.Similars);
    }

    /// <summary>Removes the final punctuation of short results; always in the configured apps.</summary>
    public static string StripTrailing(string text, OutputSettings output, string? foregroundApp)
    {
        bool force = foregroundApp is { Length: > 0 }
            && output.TrashPuncApps.Any(a => string.Equals(a, foregroundApp, StringComparison.OrdinalIgnoreCase));
        return TrailingPunctuation.Strip(text, output.TrashPunc, output.TrashPuncThreshold, force);
    }

    /// <summary>A transcribed file: hotwords and regex rules only (no punctuation stripping or conversion).</summary>
    public (string Text, IReadOnlyList<HotwordMatch> Replaced) ProcessTranscript(string text, AppConfig config)
    {
        var c = _current;
        var corrected = text;
        IReadOnlyList<HotwordMatch> replaced = [];
        if (config.Hotwords.Enabled)
        {
            var correction = c.Hotwords.Correct(text, 10);
            corrected = correction.Text;
            replaced = correction.Matches;
        }
        if (config.Hotwords.RulesEnabled)
            corrected = c.Rules.Substitute(corrected);
        return (corrected, replaced);
    }

    /// <summary>For the settings window's try-it box: the hotword and rule results for a sample sentence.</summary>
    public (CorrectionResult Hotwords, string AfterRules) Try(string text)
    {
        var c = _current;
        var correction = c.Hotwords.Correct(text, 10);
        return (correction, c.Rules.Substitute(correction.Text));
    }
}
