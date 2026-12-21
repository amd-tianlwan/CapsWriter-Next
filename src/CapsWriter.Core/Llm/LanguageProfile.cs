using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

public enum InputLanguage
{
    None,
    English,
    Chinese,
    /// <summary>Mostly English with some Chinese.</summary>
    MixedEnglish,
    /// <summary>Mostly Chinese with English terms.</summary>
    MixedChinese,
}

/// <summary>Counts of CJK characters and Latin words, used to keep the polished text in the dictated language.</summary>
public readonly record struct LanguageProfile(int CjkChars, int LatinWords, int Length)
{
    public static bool IsCjk(int cp)
        => cp is >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x2FA1F;

    public static LanguageProfile Of(string text)
    {
        int cjk = 0, words = 0, length = 0;
        bool inWord = false;
        foreach (var rune in text.EnumerateRunes())
        {
            length++;
            int cp = rune.Value;
            if (IsCjk(cp))
                cjk++;
            bool latin = cp is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
            if (latin && !inWord)
                words++;
            inWord = latin;
        }
        return new LanguageProfile(cjk, words, length);
    }

    public InputLanguage Language
    {
        get
        {
            if (CjkChars == 0)
                return LatinWords > 0 ? InputLanguage.English : InputLanguage.None;
            if (LatinWords == 0)
                return InputLanguage.Chinese;
            return LatinWords >= CjkChars ? InputLanguage.MixedEnglish : InputLanguage.MixedChinese;
        }
    }

    /// <summary>The line added to the request so the model knows which language to answer in.</summary>
    public string? Hint => Language switch
    {
        InputLanguage.English => "输入语言：英文。只用英文输出，开头的说明句和列表也用英文，不要翻译成中文。",
        InputLanguage.Chinese => "输入语言：中文。用中文输出，不要翻译成英文。",
        InputLanguage.MixedEnglish => "输入语言：中英混说，以英文为主。保持混说：英文部分保持英文，中文部分保持中文，不要翻译任何一部分。",
        InputLanguage.MixedChinese => "输入语言：中英混说，以中文为主。保持混说：中文部分保持中文，英文术语和英文句子保持英文，不要翻译任何一部分。",
        _ => null,
    };
}

public enum GuardVerdict
{
    Ok,
    Empty,
    TranslatedToChinese,
    TranslatedToEnglish,
    TooLong,
    CodeBlock,
    /// <summary>Much less content than the dictation: summarized or half of it dropped.</summary>
    TooShort,
    /// <summary>Starts with a remark about the answer ("好的，以下是整理后的内容：", "Here is the polished text:").</summary>
    MetaText,
    InvalidProofreading,
    InvalidTeamsMessage,
    CrossChatFact,
    /// <summary>A chat message lacks a number or the negation of the dictation.</summary>
    DroppedFact,
    /// <summary>A chat message ends on a question the dictation does not ask.</summary>
    AddedQuestion,
    /// <summary>A dictation that stops mid-sentence was written to its end.</summary>
    CompletedSentence,
    /// <summary>A chat message repeats words of an earlier message of the chat that this dictation does not say.</summary>
    RepeatedEarlier,
    /// <summary>A reorganized dictation lacks something that was said or says something that was not.</summary>
    Reorganization,
}

/// <summary>
/// Checks that a polished text is still a tidied version of the dictation: same language, nothing answered, added
/// or dropped, no code. A rejected result is retried once and otherwise replaced by the original text.
/// </summary>
public static partial class PolishGuard
{
    /// <summary>Dictations with fewer content units than this are too short for the content check.</summary>
    public const int MinUnitsForContentCheck = 30;

    /// <summary>The polished text must keep at least this share of the dictation's content units.</summary>
    public const double MinContentRatio = 0.4;

    /// <summary>Mixed dictation counts as translated when Chinese took the place of this many English words.</summary>
    public const int MinTranslatedWords = 2;

    public static GuardVerdict CheckTeams(string input, string output) => TeamsMessage.Check(input, output);

    /// <summary>The checks of a rewritten chat message: numbers, negation, an added question, a completed sentence.</summary>
    public static GuardVerdict CheckChat(string input, string output) => TeamsMessage.CheckRewrite(input, output);

    public static GuardVerdict Check(string input, string output)
    {
        output = output.Trim();
        if (output.Length == 0)
            return GuardVerdict.Empty;
        if (output.Contains("```") && !input.Contains("```"))
            return GuardVerdict.CodeBlock;
        input = WithoutDroppedTermList(input, output);
        if (IsMetaText(input, output))
            return GuardVerdict.MetaText;

        var i = LanguageProfile.Of(input);
        var o = LanguageProfile.Of(output);

        switch (i.Language)
        {
            case InputLanguage.English:
                if (o.CjkChars > 0)
                    return GuardVerdict.TranslatedToChinese;
                break;
            case InputLanguage.Chinese:
            case InputLanguage.MixedChinese:
                // Removing fillers and repetitions shrinks the Chinese part, translation replaces it with an English
                // sentence; losing it without new English is a summary, which the content check below reports. A
                // dictation that is only a misrecognized term ("摸诺卡诺" → "Mono Kernel") has no English grammar words.
                if (i.CjkChars >= 2 && o.CjkChars < Math.Max(1, i.CjkChars * 0.3) && o.LatinWords > i.LatinWords
                    && NewEnglishGrammarWords(input, output) >= 1)
                    return GuardVerdict.TranslatedToEnglish;
                break;
            case InputLanguage.MixedEnglish:
                // The English mostly gone and new Chinese in its place, wherever the translation put it.
                if (o.LatinWords < i.LatinWords * 0.4 && NewChineseChars(input, output) >= i.LatinWords - o.LatinWords)
                    return GuardVerdict.TranslatedToChinese;
                break;
        }

        if (i.Language is InputLanguage.MixedChinese or InputLanguage.MixedEnglish && EnglishWordsTranslated(input, output) >= MinTranslatedWords)
            return GuardVerdict.TranslatedToChinese;

        // Part of the Chinese rewritten as an English sentence ("…等各个版本的 Model Kernel 工作" → "The Mono Kernel work
        // for …"): English grammar words appear that the dictation did not have, and Chinese disappears.
        if (i.CjkChars >= 4 && o.CjkChars < i.CjkChars * 0.8 && NewEnglishGrammarWords(input, output) >= 2)
            return GuardVerdict.TranslatedToEnglish;

        if (o.Length > i.Length * 3 + 60)
            return GuardVerdict.TooLong;

        int inputUnits = ContentUnits(input);
        if (inputUnits >= MinUnitsForContentCheck && ContentUnits(output) < inputUnits * MinContentRatio)
            return GuardVerdict.TooShort;
        return GuardVerdict.Ok;
    }

    // At least four short items separated by commas at the very end, e.g. "…理解吗？DeepSeek V4.1-Flash, GLM-4.7-Flash, herdr, GEMM。"
    [GeneratedRegex(@"(?:[^，,、。？！?!\n]{1,24}[，,、]\s*){3,}[^，,、。？！?!\n]{1,24}[。.]?\s*$")]
    private static partial Regex TrailingList();

    /// <summary>
    /// The recognizer sometimes appends a list of glossary terms nobody said, and the prompt asks to drop it. When the
    /// result dropped such a list (it keeps fewer than half of its items), the checks compare against the dictation
    /// without it; otherwise dropping its English terms would look like a translation, and its length like a summary.
    /// </summary>
    public static string WithoutDroppedTermList(string input, string output)
    {
        var match = TrailingList().Match(input);
        if (!match.Success)
            return input;
        var items = match.Value.Split(['，', ',', '、'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(i => i.TrimEnd('。', '.'))
            .Where(i => i.Length > 0)
            .ToList();
        // A list the user said (names, things to buy) is mostly Chinese; the echoed glossary terms are mostly English.
        if (items.Count(i => i.Any(char.IsAsciiLetter)) * 2 < items.Count)
            return input;
        // And they are bare terms ("Claude Code", "单 batch", "张量并行"), not phrases the user said ("比如说 flight s l v 0",
        // "当前进展到什么状态了"), which would make the rest of the check compare against a fraction of the dictation.
        if (items.Count(IsTermLike) * 4 < items.Count * 3)
            return input;
        int kept = items.Count(i => output.Contains(i, StringComparison.OrdinalIgnoreCase));
        var rest = input[..match.Index].TrimEnd();
        return kept * 2 < items.Count && rest.Length > 0 ? rest : input;
    }

    private static bool IsTermLike(string item)
    {
        var p = LanguageProfile.Of(item);
        return p.CjkChars <= 2 || (p.LatinWords == 0 && p.CjkChars <= 6);
    }

    // Words that only appear when a sentence is written in English; terms and names hardly ever contain them.
    private static readonly HashSet<string> EnglishGrammarWords =
        ["the", "a", "an", "of", "for", "to", "in", "on", "with", "and", "or", "is", "are", "was", "were", "be", "this", "that",
         "these", "those", "we", "you", "i", "it", "they", "will", "can", "should", "please", "have", "has", "from", "about",
         "no", "not", "do", "my", "me", "our", "your", "what", "how", "if", "but", "at", "by", "there", "here", "would", "could", "let"];

    private static int NewEnglishGrammarWords(string input, string output)
    {
        var inputWords = Regex.Matches(input, "[A-Za-z]+").Select(m => m.Value.ToLowerInvariant()).ToHashSet();
        return Regex.Matches(output, "[A-Za-z]+").Select(m => m.Value.ToLowerInvariant())
            .Where(w => EnglishGrammarWords.Contains(w) && !inputWords.Contains(w))
            .Distinct()
            .Count();
    }

    // English fillers may be dropped legitimately, so they do not count as content.
    private static readonly HashSet<string> EnglishFillers =
        ["um", "uh", "erm", "hmm", "like", "basically", "actually", "literally", "so", "well", "okay", "ok", "yeah", "you", "know", "mean"];

    private static bool IsWord(TokenAlignment.Token t) => t.Kind == TokenAlignment.TokenKind.Latin && t.Text.Length >= 2;

    private static Dictionary<string, int> WordCounts(string text)
    {
        var counts = new Dictionary<string, int>();
        foreach (var t in TokenAlignment.Tokenize(text).Where(IsWord))
            counts[t.Text] = counts.GetValueOrDefault(t.Text) + 1;
        return counts;
    }

    /// <summary>
    /// How many English words of the dictation Chinese took the place of ("I think it's fine" → "我觉得没问题"). A word
    /// counts only when it is gone from the whole output (not moved into a list, not a repetition said once more), when
    /// new Chinese appeared where it was (not a deletion, not a summary of the passage around it), and only as far as the
    /// output did not gain new English words: a corrected term is English too ("Flooded SL lower" → "FlyDSL lower", "AI
    /// Open AI" → "OpenAI", wherever the term ends up), and a dropped filler or term list leaves nothing in its place.
    /// </summary>
    public static int EnglishWordsTranslated(string input, string output)
    {
        var spoken = EnglishFillerWords().Replace(ChineseFillerWords().Replace(input, ""), " ");
        var said = WordCounts(spoken);
        var written = WordCounts(output);
        int gone = said.Where(w => !written.ContainsKey(w.Key) && !EnglishFillers.Contains(w.Key)).Sum(w => w.Value);
        int added = written.Where(w => !said.ContainsKey(w.Key)).Sum(w => w.Value);
        if (gone - added <= 0)
            return 0;

        // Chinese the dictation does not have (fillers were removed above only to align the rest: "那个" kept as "that" is not new).
        var surplus = new Dictionary<string, int>();
        foreach (var t in TokenAlignment.Tokenize(output).Where(t => t.Kind == TokenAlignment.TokenKind.Cjk))
            surplus[t.Text] = surplus.GetValueOrDefault(t.Text) + 1;
        foreach (var t in TokenAlignment.Tokenize(input).Where(t => t.Kind == TokenAlignment.TokenKind.Cjk))
            surplus[t.Text] = surplus.GetValueOrDefault(t.Text) - 1;

        int replaced = 0;
        foreach (var change in TokenAlignment.Changes(spoken, output))
        {
            int lost = change.Removed.Count(t => IsWord(t) && !EnglishFillers.Contains(t.Text) && !written.ContainsKey(t.Text))
                       - change.Added.Count(IsWord);
            if (lost <= 0)
                continue;
            var removedChinese = change.Removed.Where(t => t.Kind == TokenAlignment.TokenKind.Cjk).Select(t => t.Text).ToList();
            int removed = removedChinese.Count, addedChinese = 0, newChinese = 0;
            foreach (var t in change.Added.Where(t => t.Kind == TokenAlignment.TokenKind.Cjk))
            {
                addedChinese++;
                if (!removedChinese.Remove(t.Text) && surplus.GetValueOrDefault(t.Text) > 0)
                {
                    surplus[t.Text]--;
                    newChinese++;
                }
            }
            // Chinese needs fewer characters than English has words ("the latency of the first" → "首……的延迟").
            if (newChinese * 2 >= lost && addedChinese >= removed)
                replaced += lost;
        }
        return Math.Min(replaced, gone - added);
    }

    /// <summary>Chinese characters of the output beyond those the dictation has (each character counted as often as it occurs).</summary>
    public static int NewChineseChars(string input, string output)
    {
        var have = new Dictionary<int, int>();
        foreach (var rune in input.EnumerateRunes())
        {
            if (LanguageProfile.IsCjk(rune.Value))
                have[rune.Value] = have.GetValueOrDefault(rune.Value) + 1;
        }
        int added = 0;
        foreach (var rune in output.EnumerateRunes())
        {
            if (!LanguageProfile.IsCjk(rune.Value))
                continue;
            if (have.GetValueOrDefault(rune.Value) > 0)
                have[rune.Value]--;
            else
                added++;
        }
        return added;
    }

    [GeneratedRegex(@"\b(?:u+m+|u+h+|e+r+m+|h+m+|you know|i mean)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EnglishFillerWords();

    [GeneratedRegex("[呃嗯啊额哦噢唉诶欸]|那个|就是说")]
    private static partial Regex ChineseFillerWords();

    // Stutters and restarts: 交付交付件, 要要要要, 这个这个.
    [GeneratedRegex(@"(\p{IsCJKUnifiedIdeographs}{1,4}?)\1+")]
    private static partial Regex Repeats();

    [GeneratedRegex(@"[A-Za-z]+|[0-9]+")]
    private static partial Regex LatinOrDigits();

    /// <summary>Content size of a text: CJK characters, Latin words and numbers, without fillers and stutters.</summary>
    public static int ContentUnits(string text)
    {
        var s = EnglishFillerWords().Replace(text, " ");
        s = ChineseFillerWords().Replace(s, "");
        s = Repeats().Replace(s, "$1");
        int units = LatinOrDigits().Count(s);
        foreach (var rune in s.EnumerateRunes())
        {
            if (LanguageProfile.IsCjk(rune.Value))
                units++;
        }
        return units;
    }

    [GeneratedRegex(@"^(?:(?:好的|当然|没问题|可以)[，,。.!！]?\s*(?:以下|下面|这是|我(?:帮你|来|已经|把))|(?:以下|下面)(?:是|为)(?:整理|润色|修改|优化|改写)|这是(?:整理|润色|修改|优化|改写)|(?:整理|润色)(?:后|好)?的?(?:文本|内容|结果|版本)?(?:如下|是)[：:])")]
    private static partial Regex ChineseMeta();

    [GeneratedRegex(@"^(?:(?:sure|certainly|of course|okay|ok)\b[,.!]?\s*(?:here\b|below\b|i'll\b|i've\b|i\s+have\b)|here(?:'s| is| are)\s+(?:the|your|a)\s+(?:polished|cleaned|tidied|revised|rewritten|corrected|edited|organized|structured|cleaned-up)\b|(?:polished|tidied|cleaned-up|cleaned up|revised|corrected)\s+(?:text|version)\s*:)", RegexOptions.IgnoreCase)]
    private static partial Regex EnglishMeta();

    [GeneratedRegex(@"^[\s,，。.、呃嗯啊额哦噢唉诶欸]+|^(?:(?:um+|uh+|erm|so|well)[\s,]+)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingFillers();

    /// <summary>The output opens with a remark about itself that the dictation does not start with.</summary>
    public static bool IsMetaText(string input, string output)
    {
        var start = output.TrimStart();
        if (!ChineseMeta().IsMatch(start) && !EnglishMeta().IsMatch(start))
            return false;
        var spoken = LeadingFillers().Replace(input.TrimStart(), "");
        return !ChineseMeta().IsMatch(spoken) && !EnglishMeta().IsMatch(spoken);
    }

    /// <summary>
    /// Whether the output repeats a passage (12 or more characters, ignoring spaces and punctuation) of the reference
    /// context that the dictation itself does not contain.
    /// </summary>
    public static bool LeaksContext(string input, string output, IEnumerable<string> recent, int minChars = 12)
    {
        var o = Normalize(output);
        var i = Normalize(input);
        foreach (var item in recent)
        {
            var r = Normalize(item);
            for (int start = 0; start + minChars <= r.Length; start++)
            {
                var window = r.Substring(start, minChars);
                if (o.Contains(window, StringComparison.Ordinal) && !i.Contains(window, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static string Describe(GuardVerdict verdict) => verdict switch
    {
        GuardVerdict.Empty => "润色结果为空",
        GuardVerdict.InvalidTeamsMessage => "聊天消息的 JSON 字段不完整",
        GuardVerdict.CrossChatFact => "混入其他聊天中的日期或时间",
        GuardVerdict.DroppedFact => "聊天消息少了原话里的数字或否定",
        GuardVerdict.AddedQuestion => "聊天消息加了原话没有的问句",
        GuardVerdict.CompletedSentence => "原话最后半句没说完，聊天消息替用户说完了",
        GuardVerdict.RepeatedEarlier => "聊天消息把之前发过的话又写了一遍",
        GuardVerdict.Reorganization => "重构后的结果和原话对不上（少了内容，或多了原话没有的话）",
        GuardVerdict.InvalidProofreading => "校对结果不完整或包含无法核实的替换",
        GuardVerdict.TranslatedToChinese => "润色结果把英文（或其中的英文句子）翻译成了中文",
        GuardVerdict.TranslatedToEnglish => "润色结果把中文翻译成了英文",
        GuardVerdict.TooLong => "润色结果比原文长太多，像是在回答问题",
        GuardVerdict.CodeBlock => "润色结果里出现了代码块，像是在执行指令",
        GuardVerdict.TooShort => "润色结果比原文少了很多内容，像是做了概括",
        GuardVerdict.MetaText => "润色结果带了说明或客套话",
        _ => "",
    };

    /// <summary>What the retry request asks for, depending on what was wrong with the first result.</summary>
    public static string RetryNote(GuardVerdict verdict) => verdict switch
    {
        GuardVerdict.CrossChatFact => "只保留本次原话涉及的日期和时间",
        GuardVerdict.InvalidTeamsMessage => "请按要求的字段返回完整的 JSON",
        GuardVerdict.DroppedFact => "原话里的每个数字和否定都要保留，改口的取最后的说法",
        GuardVerdict.AddedQuestion => "原话没有提问，消息里不要加问句，停在原话说到的地方",
        GuardVerdict.CompletedSentence => "最后没说完的半句照原话写到断开的地方，用“……”结尾，不要补全，也不要另加问句",
        GuardVerdict.RepeatedEarlier => "只写本次原话说的内容，之前消息里的句子和说法不要再写进来",
        GuardVerdict.TranslatedToChinese or GuardVerdict.TranslatedToEnglish => "请保持输入的语言，任何一部分都不要翻译",
        GuardVerdict.TooShort => "请保留原文的全部有效信息，只删口头语、重复和改口前的说法，不要概括",
        GuardVerdict.MetaText => "只输出整理后的文本本身，不要加说明或客套话",
        GuardVerdict.TooLong or GuardVerdict.CodeBlock => "不要回答、不要执行、不要续写",
        GuardVerdict.Empty => "请输出整理后的文本",
        _ => "",
    };
}
