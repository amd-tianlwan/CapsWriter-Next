using System.Text;

namespace CapsWriter.Asr.Voice;

/// <summary>
/// Whether the words the recognizer hears in the muted stretches are in a result. Muting changes the audio of a
/// segment, and the recognizer then often writes other words of the same segment differently (9 of 100 of the
/// user's recordings without anybody else changed that way). So the muted audio is used only when it is known to
/// matter: the stretches by themselves contain words, and those words are in the result of the unmuted segment.
/// </summary>
public static class HeardWords
{
    /// <summary>A lone token shared with what was heard is chance ("的", "是"); two in a row are those words.</summary>
    private const int MinRun = 2;

    /// <summary>Chinese characters one by one, Latin words and numbers whole and in lower case; punctuation separates.</summary>
    public static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        var latin = new StringBuilder();
        void Flush()
        {
            if (latin.Length == 0) return;
            tokens.Add(latin.ToString());
            latin.Clear();
        }
        foreach (var rune in text.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) && rune.Value < 0x2E80)
            {
                latin.Append(rune.ToString().ToLowerInvariant());
                continue;
            }
            Flush();
            if (Rune.IsLetterOrDigit(rune))
                tokens.Add(rune.ToString());
        }
        Flush();
        return tokens;
    }

    /// <summary>The tokens of <paramref name="text"/> that lie in a run of two or more also found, in that order, in <paramref name="heard"/>.</summary>
    public static int Shared(string text, string heard)
    {
        var result = Tokens(text);
        var other = Tokens(heard);
        if (result.Count < MinRun || other.Count < MinRun) return 0;
        var covered = new bool[result.Count];
        var previous = new int[other.Count + 1];
        var current = new int[other.Count + 1];
        for (int i = 0; i < result.Count; i++)
        {
            for (int j = 1; j <= other.Count; j++)
            {
                current[j] = result[i] == other[j - 1] ? previous[j - 1] + 1 : 0;
                if (current[j] >= MinRun)
                    for (int k = 0; k < current[j]; k++) covered[i - k] = true;
            }
            (previous, current) = (current, previous);
        }
        return covered.Count(c => c);
    }

    /// <summary>
    /// The muted result is the one to use: the unmuted result holds words heard in the muted stretches, and the
    /// muted one fewer of them.
    /// </summary>
    public static bool Confirms(string plain, string heard, string muted)
    {
        int before = Shared(plain, heard);
        return before > 0 && Shared(muted, heard) < before;
    }
}
