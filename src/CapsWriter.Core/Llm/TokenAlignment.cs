using System.Text;
using CapsWriter.Core.Text;

namespace CapsWriter.Core.Llm;

/// <summary>
/// The parts of a polished text that differ from the dictation, compared token by token (CJK characters, Latin words
/// and numbers; punctuation and spaces do not count), so a check can see what took the place of the words that went away.
/// </summary>
public static class TokenAlignment
{
    public enum TokenKind
    {
        Cjk,
        Latin,
        Number,
    }

    /// <summary>One token; Latin words are lower-cased.</summary>
    public readonly record struct Token(TokenKind Kind, string Text);

    /// <summary>A changed span: the dictation's tokens that are gone and the output's tokens in their place.</summary>
    public sealed record Change(IReadOnlyList<Token> Removed, IReadOnlyList<Token> Added);

    public static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var word = new StringBuilder();
        var wordKind = TokenKind.Latin;
        void Flush()
        {
            if (word.Length > 0)
                tokens.Add(new Token(wordKind, word.ToString()));
            word.Clear();
        }
        foreach (var rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            if (LanguageProfile.IsCjk(cp))
            {
                Flush();
                tokens.Add(new Token(TokenKind.Cjk, rune.ToString()));
                continue;
            }
            var kind = cp is >= 'a' and <= 'z' or >= 'A' and <= 'Z' ? TokenKind.Latin
                : cp is >= '0' and <= '9' ? TokenKind.Number
                : (TokenKind?)null;
            if (kind is not { } k)
            {
                Flush();
                continue;
            }
            if (k != wordKind)
                Flush();
            wordKind = k;
            word.Append(char.ToLowerInvariant((char)cp));
        }
        Flush();
        return tokens;
    }

    /// <summary>
    /// The changed spans in order. Spans separated by at most <paramref name="bridge"/> unchanged tokens are one change:
    /// a translated clause can share a character such as 的 with the dictation, or keep a term in its middle.
    /// </summary>
    public static List<Change> Changes(string input, string output, int bridge = 2)
    {
        var a = Tokenize(input);
        var b = Tokenize(output);
        var ids = new Dictionary<Token, int>();
        int[] Ids(List<Token> tokens) => tokens.Select(t => ids.TryGetValue(t, out var id) ? id : ids[t] = ids.Count).ToArray();
        var opcodes = new SequenceMatcher(Ids(a), Ids(b), autoJunk: false).GetOpcodes();

        var changes = new List<Change>();
        List<Token>? removed = null, added = null;
        int gap = int.MaxValue;
        foreach (var op in opcodes)
        {
            if (op.Tag == OpTag.Equal)
            {
                gap = op.I2 - op.I1;
                continue;
            }
            if (removed is null || gap > bridge)
            {
                if (removed is not null)
                    changes.Add(new Change(removed, added!));
                removed = [];
                added = [];
            }
            removed.AddRange(a.GetRange(op.I1, op.I2 - op.I1));
            added!.AddRange(b.GetRange(op.J1, op.J2 - op.J1));
        }
        if (removed is not null)
            changes.Add(new Change(removed, added!));
        return changes;
    }
}
