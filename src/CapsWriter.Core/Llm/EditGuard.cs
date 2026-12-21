using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

public enum EditVerdict
{
    Ok,
    /// <summary>Not the JSON object asked for.</summary>
    Unreadable,
    /// <summary>No replacements and no text.</summary>
    Empty,
    /// <summary>A replacement's find is not in the selection.</summary>
    FindMissing,
    /// <summary>The text opens with a remark about itself.</summary>
    MetaText,
    /// <summary>Asked for a translation, the text is not in that language.</summary>
    NotTranslated,
    /// <summary>Not asked for a translation, the text is in another language.</summary>
    Translated,
    /// <summary>Much of the content is gone though nothing asked to shorten it.</summary>
    TooShort,
    /// <summary>Much longer though nothing asked to expand it (explained, answered).</summary>
    TooLong,
    /// <summary>Numbers of the selection are missing from a translation or polish.</summary>
    NumbersLost,
    /// <summary>Answered an instruction that asks for a change.</summary>
    AnsweredInstead,
    /// <summary>The result is the selection itself.</summary>
    Unchanged,
}

/// <summary>
/// What an instruction asks for, read from its words (only to check the result; the model decides what to do).
/// <see cref="Partial"/>: it is about a part of the selection ("把第一句翻译成英文"), so the rest keeps its language.
/// </summary>
public sealed partial record EditIntent(bool Translate, InputLanguage? Target, bool Shorten, bool Expand, bool Question, bool Command, bool Partial = false)
{
    [GeneratedRegex(@"第[一二三四五六七八九十两\d]+[句段条行个点项]|最后[一两\d]?[句段条行个点项]|前[一二三两\d][句段条行个点项]|括号里|引号里|注释|标题|开头|结尾|其中|里面的英文|里面的中文|first sentence|last sentence|the title|comments?\b", RegexOptions.IgnoreCase)]
    private static partial Regex PartWords();

    [GeneratedRegex(@"翻译|翻成|译成|译为|翻为|translat", RegexOptions.IgnoreCase)]
    private static partial Regex TranslateWords();

    [GeneratedRegex(@"(?:[改换写变转翻译]成|[译翻]为|用|into|to|in)\s*(英文|英语|中文|汉语|简体中文|english|chinese)|(英文|中文)版", RegexOptions.IgnoreCase)]
    private static partial Regex TargetLanguage();

    [GeneratedRegex(@"精简|缩短|简短|简洁|压缩|概括|总结|摘要|删|去掉|去除|只保留|简化|短一点|少一点|一句话|summar|shorten|condense|shorter|concise|trim|remove|delete|drop|cut", RegexOptions.IgnoreCase)]
    private static partial Regex ShortenWords();

    /// <summary>"人名换成英文的拼音写法" puts names in Latin letters; without a word for translating it is no translation.</summary>
    [GeneratedRegex(@"拼音|人名|名字|姓名|英文名|中文名|\bnames?\b", RegexOptions.IgnoreCase)]
    private static partial Regex NameWords();

    [GeneratedRegex(@"扩写|展开|详细|丰富|补充|加上|加一|添加|增加|写长|多写|expand|elaborate|longer|\badd\b|more detail", RegexOptions.IgnoreCase)]
    private static partial Regex ExpandWords();

    // "只告诉我…，别修改原文" contains a command word, but an answer satisfies the request.
    [GeneratedRegex(@"^\s*(?:请|麻烦你?)?\s*(?:只|仅)(?:需要?|要)?(?:告诉我|回答)|什么|吗|？|\?|为什么|为啥|怎么|如何|是否|有没有|对不对|是不是|啥|哪|多少|解释|\bexplain|\bwhat\b|\bwhy\b|\bhow\b|\bmeaning", RegexOptions.IgnoreCase)]
    private static partial Regex QuestionWords();

    [GeneratedRegex(@"改|换|替换|译|翻|润色|精简|改写|重写|删|去掉|加|调整|修正|纠正|写成|变成|转成|整理|优化|缩短|扩写|拼音|rewrite|polish|\bfix|replace|change|make|shorten|translat|correct|remove|delete|\badd\b", RegexOptions.IgnoreCase)]
    private static partial Regex CommandWords();

    [GeneratedRegex(@"(?:不要|不需要|无需|别|不必)\s*(?:再|自动)?(?:翻译|翻成|译成)(?:为|成)?(?:英文|英语|中文|汉语)?|(?:do not|don't|never)\s+translate(?:\s+(?:this|it|to|into|in|english|chinese))*", RegexOptions.IgnoreCase)]
    private static partial Regex NegatedTranslation();

    public static EditIntent Of(string instruction)
    {
        var languageRequest = NegatedTranslation().Replace(instruction, "");
        var target = TargetLanguage().Match(languageRequest) is { Success: true } m
            ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToLowerInvariant() switch
            {
                "英文" or "英语" or "english" => InputLanguage.English,
                _ => (InputLanguage?)InputLanguage.Chinese,
            }
            : null;
        bool translate = TranslateWords().IsMatch(languageRequest) || (target is not null && !NameWords().IsMatch(instruction));
        return new EditIntent(translate, target, ShortenWords().IsMatch(instruction), ExpandWords().IsMatch(instruction),
            QuestionWords().IsMatch(instruction), CommandWords().IsMatch(instruction), PartWords().IsMatch(instruction));
    }

    /// <summary>The whole result must be in the target language: a translation of all of the selection.</summary>
    public bool TranslatesAll => Translate && !Partial;

    /// <summary>The language a translation must be in: as said, or else Chinese becomes English and anything else Chinese.</summary>
    public InputLanguage TargetFor(string selection) =>
        Target ?? (EditGuard.InLanguage(selection, InputLanguage.Chinese) ? InputLanguage.English : InputLanguage.Chinese);
}

/// <summary>A reply after it was applied to the selection and checked.</summary>
public sealed record EditCheck(EditVerdict Verdict, EditReply Reply, string Text, IReadOnlyList<AppliedEdit> Applied, IReadOnlyList<string> Missing, string Detail = "");

/// <summary>
/// Checks an edit reply against the selection and the instruction: replacements must be found, a translation must be in
/// the asked language, a polish must keep the language, the content and the numbers, nothing may be answered instead
/// of changed. A rejected reply is retried once with a note on what was wrong.
/// </summary>
public static partial class EditGuard
{
    [GeneratedRegex(@"^\s*\d+[.、)）]\s*", RegexOptions.Multiline)]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"\d+(?:\.\d+)*")]
    private static partial Regex Number();

    /// <summary>Selections with fewer content units than this are too short for the content check.</summary>
    public const int MinUnitsForContentCheck = 20;

    public static EditCheck Check(string selection, EditIntent intent, EditReply reply)
    {
        EditCheck Result(EditVerdict verdict, string text = "", IReadOnlyList<AppliedEdit>? applied = null, IReadOnlyList<string>? missing = null, string detail = "")
            => new(verdict, reply, text, applied ?? [], missing ?? [], detail);

        switch (reply.Mode)
        {
            case EditMode.Unreadable:
                return Result(EditVerdict.Unreadable);

            case EditMode.Answer:
            {
                var answer = EditReply.Clean("", reply.Text);
                if (answer.Length == 0)
                    return Result(EditVerdict.Empty);
                return Result(intent.Command && !intent.Question ? EditVerdict.AnsweredInstead : EditVerdict.Ok, answer);
            }

            case EditMode.Keep:
            {
                // Nothing to change is a fine reply, except to a translation the selection is not already in.
                var reason = EditReply.Clean("", reply.Text);
                return Result(intent.TranslatesAll && !InLanguage(selection, intent.TargetFor(selection)) ? EditVerdict.NotTranslated : EditVerdict.Ok, reason);
            }

            case EditMode.Replace:
            {
                var edits = reply.Edits.Where(e => e.Find.Length > 0 && e.Find != e.Replace).ToList();
                if (edits.Count == 0)
                    return Result(reply.Edits.Count == 0 ? EditVerdict.Empty : EditVerdict.Unchanged, selection);
                var applied = TextEdits.Apply(selection, edits);
                var text = TextEdits.Renumber(selection, applied.Text);
                if (applied.Missing.Count > 0)
                    return Result(EditVerdict.FindMissing, text, applied.Applied, applied.Missing, string.Join("、", applied.Missing.Select(m => $"“{m}”")));
                if (text == selection)
                    return Result(EditVerdict.Unchanged, text, applied.Applied);
                // A whole translation done as replacements must still leave nothing in the old language.
                if (intent.TranslatesAll && !InLanguage(text, intent.TargetFor(selection)))
                    return Result(EditVerdict.NotTranslated, text, applied.Applied);
                return Result(EditVerdict.Ok, text, applied.Applied);
            }

            default:
            {
                var text = EditReply.Clean(selection, reply.Text);
                if (text.Length == 0)
                    return Result(EditVerdict.Empty);
                return Result(CheckRewrite(selection, intent, text, out var detail), text, detail: detail);
            }
        }
    }

    private static EditVerdict CheckRewrite(string selection, EditIntent intent, string text, out string detail)
    {
        detail = "";
        if (EditReply.IsMeta(selection, text))
            return EditVerdict.MetaText;
        if (text.Contains("```") && !selection.Contains("```"))
            return EditVerdict.TooLong;
        if (intent.Translate)
        {
            if (intent.TranslatesAll && !InLanguage(text, intent.TargetFor(selection)))
                return EditVerdict.NotTranslated;
        }
        else if (text != selection && PolishGuard.Check(selection, text) is GuardVerdict.TranslatedToChinese or GuardVerdict.TranslatedToEnglish)
        {
            return EditVerdict.Translated;
        }
        if (text == selection)
            return EditVerdict.Unchanged;

        int before = PolishGuard.ContentUnits(selection), after = PolishGuard.ContentUnits(text);

        if (!intent.Shorten && !intent.Partial && before >= MinUnitsForContentCheck && after < before * 0.5)
            return EditVerdict.TooShort;
        if (!intent.Expand && after > before * 3 + 30)
            return EditVerdict.TooLong;
        if (!intent.Shorten)
        {
            var lost = Numbers(selection).Except(Numbers(text)).ToList();
            if (lost.Count > 0)
            {
                detail = string.Join("、", lost);
                return EditVerdict.NumbersLost;
            }
        }
        return EditVerdict.Ok;
    }

    private static HashSet<string> Numbers(string text) =>
        Number().Matches(ListMarker().Replace(text, "")).Select(m => m.Value).ToHashSet();

    /// <summary>Mostly in the language: English with at most a few Chinese characters left (names, quotes), or Chinese.</summary>
    public static bool InLanguage(string text, InputLanguage language)
    {
        var p = LanguageProfile.Of(text);
        return language == InputLanguage.English
            ? p.CjkChars <= Math.Max(2, p.Length / 50)
            : p.CjkChars > 0 && p.CjkChars * 2 >= p.LatinWords;
    }

    /// <summary>For the indicator and the log.</summary>
    public static string Describe(EditVerdict verdict, string detail = "") => verdict switch
    {
        EditVerdict.Unreadable => "AI 返回的格式不对",
        EditVerdict.Empty => "AI 没有给出修改结果",
        EditVerdict.FindMissing => $"要改的地方在选中的文字里找不到：{detail}",
        EditVerdict.MetaText => "结果带了说明或客套话",
        EditVerdict.NotTranslated => "没有翻译成要求的语言",
        EditVerdict.Translated => "没要求翻译，结果却换了语言",
        EditVerdict.TooShort => "结果比原文少了很多内容",
        EditVerdict.TooLong => "结果比原文长了很多，像是加了解释",
        EditVerdict.NumbersLost => $"结果里少了原文的数字：{detail}",
        EditVerdict.AnsweredInstead => "要求修改，却只给了回答",
        EditVerdict.Unchanged => "没有需要修改的地方",
        _ => "",
    };

    /// <summary>What the retry asks for, depending on what was wrong.</summary>
    public static string RetryNote(EditVerdict verdict, EditIntent intent, string selection, string detail = "") => verdict switch
    {
        EditVerdict.Unreadable => "只输出一个 json 对象，包含 task、mode，以及 edits 或 text",
        EditVerdict.Empty => "请按指令给出 edits，或者修改后的完整 text",
        EditVerdict.FindMissing => $"这些 find 在选中的文字里找不到：{detail}。find 必须从选中的文字里一字不差地复制",
        EditVerdict.MetaText => "text 里只放修改后的文字本身，不要加说明或客套话",
        EditVerdict.NotTranslated => $"指令要求翻译，text 必须全部是{(intent.TargetFor(selection) == InputLanguage.English ? "英文" : "中文")}",
        EditVerdict.Translated => "指令没有要求翻译，保持原文的语言，中英混说保持混说",
        EditVerdict.TooShort => "保留原文的全部信息，不要概括，也不要删掉指令没要求删的内容",
        EditVerdict.TooLong => "只按指令修改选中的文字，不要加解释、代码块或原文没有的内容",
        EditVerdict.NumbersLost => $"原文里的数字 {detail} 在结果里没有了，数字要原样保留",
        EditVerdict.AnsweredInstead => "这条指令是要修改选中的文字，请用 replace 或 rewrite 给出修改结果；如果选中的文字里确实没有要改的内容，用 keep 说明原因",
        EditVerdict.Unchanged => "结果和选中的文字完全一样，请按指令修改；确实不需要修改时，用 keep 说明原因",
        _ => "",
    };

    /// <summary>A last attempt with this verdict is not used: it would put a wrong text in place of the user's.</summary>
    public static bool IsFailure(EditVerdict verdict, int applied) => verdict switch
    {
        EditVerdict.Unreadable or EditVerdict.Empty or EditVerdict.MetaText or EditVerdict.NotTranslated or EditVerdict.Translated => true,
        EditVerdict.FindMissing => applied == 0,
        _ => false,
    };
}
