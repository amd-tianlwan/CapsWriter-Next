using System.Text.Json;
using System.Text.RegularExpressions;
using CapsWriter.Core.Config;

namespace CapsWriter.Core.Llm;

internal static partial class TeamsMessage
{
    [GeneratedRegex(@"^(?<name>[\u3400-\u9fff·]{1,4}(?<title>哥|姐|工|总|老师|经理|师兄|师姐))[，,、：:！!]\s*")]
    private static partial Regex OpeningAddress();

    // An ASCII period is a candidate only between sentences, never inside a path, version or decimal.
    [GeneratedRegex(@"(?<=[。！？!?])\s*|(?<=\.)[ \t]+(?=[A-Z])")]
    private static partial Regex SentenceEnds();

    [GeneratedRegex(@"^(?:麻烦|方便|能不能|请|你先|我们现在|我这边|目前|原因|背景|Could you\b|Please\b|For context\b|At the moment\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NewTopic();

    internal const string StructureInstruction = """
        此次是较长的聊天消息。请先想清各项事实属于哪个请求或结论，用完整 JSON 返回三个字段，由程序排版：
        {"lead":"收件人最先应看到的正文","items":[],"background":"仍有用的补充正文"}
        lead 开门见山。听到称呼或接话时保留；有问句就直接问，保留问号。只有一件事时，把请求、截止时间、例外条件一起放在 lead。
        只有两项以上独立事项需要分别回应，才在 items 里每项写一条，带上相应负责人和期限。两个人接力完成同一请求或前后两步共用一个回复时，items 留空，在正文中保留顺序和分工。
        background 保留其余独有细节、体谅或异议。同一信息在三个字段中只说一次。省掉“我想问一下”“所以想问问你”等重复铺垫。技术性陈述用收件人读得懂的完整句。
        用最少的句子传达全部独有信息。lead 要让对方第一眼就知道在说什么、希望怎么回应。把原因压成自然的短句，按本次说话的关系保留体谅、亲疏和称呼。别机械照抄“实际上”“我下去深入了一下”“没什么实质性的感受”等说话习惯。
        例如口述“昨天看的是那份英文的流程，今天早上也翻了一遍，还是那份英文流程，没提谁来验收。我其实就是，你方便在明天评审前确认一下验收人吗？如果暂时没定你就告诉我，我自己联系发布组去确认。”
        返回 {"lead":"方便在明天评审前确认一下验收人吗？如果还没定，告诉我一声，我来联系发布组。","items":[],"background":"我昨天和今天早上都查过英文流程，里面没写验收人。"}
        没有补充就填空字符串。字段里的中文或英文就是最终可发送的自然聊天正文，不加标题、项目编号或解释。
        """;

    [GeneratedRegex(@"^\s*(?:\d{1,2}[.、)]\s+|[-*•]\s+)")]
    private static partial Regex ItemPrefix();

    internal const string ReviewInstruction = """
        现在以收件人的角度审读刚写的草稿。对方只看到这条消息。第一句能否看出具体对象、最想请对方做什么，或你要表达的结论？需要时把一句关键背景压进开头。逐项确认列表里的事是否独立且需要分别回应。多人协作同一件事或同一件事有多个步骤时，合并为自然短段，保留分工。家人和朋友之间应保留原话的亲近程度。
        对照最初的口述逐项核对：改口的最终数字、否定、谁做什么、截止时间、立场、尚未确认的情况和体谅。原话交代了检查或沟通过程时，简短保留谁和谁查了什么；不确定或不同意就明确说出。相似技术术语依原话读音与个人词表核对，别在复核时换成另一个概念。历史中的其他项目不能带进来。
        再读一遍：同义反复只留一句（例如“有无差异都说”和“一样也说”可合为一句），删掉绕圈的过渡，使用适合当前收件人的短句。保持问句、称呼和必要的礼貌。内容和行文已经合适就返回 {"keep":true}；否则按之前的 lead、items、background 三个字段提交定稿。只输出 JSON。
        """;

    internal const string LedgerInstruction = """
        此次是较长的聊天消息，分两步写，用一个 JSON 返回：
        {"kind":"回复、提问、请求、同步、说明、异议之一","reply":"","points":[],"unfinished":"","message":""}
        第一步先记账。
        reply：口述一开头如果在答复对方（“可以，没问题”“好的”“收到”），把这句答复照原意记在这里；没有就填空字符串。
        points：口述里每一条事实、数据、请求、问题、打算、顾虑和拿不准的地方各记一条，用最终说法（改口取后一个），带上是谁、什么时候、多少。重复说的只记一次，口头语不记。
        unfinished：口述最后如果是没说完的半句，把这半句原话记在这里；话说完了就填空字符串。
        第二步对着账写 message，它就是最终发出去的消息正文，顺序和分段按系统规则安排。reply 不为空时先答复，再说别的。points 里每一条都要写到；账上没有的事实、问题、建议和承诺不能出现。unfinished 不为空时，消息最后停在这半句上，用“……”结尾，不替用户把话说完，也不另加问句。
        只输出这个 JSON。
        """;

    internal const string LedgerReviewInstruction = """
        现在换成收件人来读 message，对方只看得到这条消息：十秒内能不能知道在说哪件事、要自己做什么或回什么？能更好读就改：结论或请求提前，并列的数据一行一条，一句话太长就拆开。
        再对着最初的口述核对：每个数字、否定、谁做什么、时间、拿不准的语气都对；没有口述里没说过的问题、建议、承诺和事实；一开头的答复还在最前面；没说完的半句停在“……”。同一个意思说了两遍的只留一遍。
        已经合适就返回 {"keep":true}；否则返回 {"message":"改好的完整消息"}。只输出 JSON。
        """;

    /// <summary>What the model wrote down before the message: the reply the dictation opens with, its points, and a half sentence it ends on.</summary>
    internal sealed record Ledger(string Reply, IReadOnlyList<string> Points, string Unfinished, string Message);

    public static Ledger? ReadLedger(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object ||
                !obj.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(message.GetString()) ||
                !obj.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array || points.GetArrayLength() == 0 ||
                points.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String)) return null;
            static string Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            return new Ledger(Text(obj, "reply"), points.EnumerateArray().Select(p => p.GetString()!.Trim()).Where(p => p.Length > 0).ToArray(),
                Text(obj, "unfinished"), message.GetString()!.Trim());
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The review's answer: null keeps the draft (also when the answer is unreadable).</summary>
    public static string? ReadRevision(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object || obj.TryGetProperty("keep", out var keep) && keep.ValueKind == JsonValueKind.True) return null;
            return obj.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(message.GetString()) ? message.GetString()!.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9]*(?:[-.+#][A-Za-z0-9]+)*")]
    private static partial Regex LatinTerm();

    // A number the speaker took back: "不是 lab20-05，是 lab20-06", "先用 32，不对，改 64".
    [GeneratedRegex(@"^[^。！？!?\n]{0,10}(?:不对|不是|说错|错了|改成|应该是|更正)")]
    private static partial Regex TakenBackAfter();

    [GeneratedRegex(@"(?:不是|别用|不用)[^，,。！？!?\n]{0,8}$")]
    private static partial Regex TakenBackBefore();

    /// <summary>
    /// Numbers of the dictation that the message must still have: two digits or more, or with a decimal point or a
    /// colon. Single digits are left out ("2个" becomes "两个"), and so are numbers the speaker took back.
    /// </summary>
    internal static IReadOnlyList<string> RequiredNumbers(string input)
    {
        var required = new List<string>();
        foreach (Match m in Numbers().Matches(input))
        {
            if (m.Value.Length < 2) continue;
            if (TakenBackAfter().IsMatch(input.AsSpan(m.Index + m.Length)) || TakenBackBefore().IsMatch(input.AsSpan(0, m.Index))) continue;
            if (!required.Contains(m.Value)) required.Add(m.Value);
        }
        return required;
    }

    [GeneratedRegex(@"(?<=\d)[,，](?=\d{3}(?!\d))")]
    private static partial Regex ThousandsSeparator();

    /// <summary>The first required number of <paramref name="source"/> that <paramref name="message"/> lacks.</summary>
    internal static string? MissingNumber(string source, string message)
    {
        var written = Numbers().Matches(ThousandsSeparator().Replace(message, "")).Select(m => m.Value).ToHashSet();
        foreach (var number in RequiredNumbers(ThousandsSeparator().Replace(source, "")))
        {
            if (written.Contains(number)) continue;
            // A time may come back in words ("16:00" as "下午 4 点" is not checked, "11:30" as "11 点半" keeps its hour).
            if (number.Contains(':') && written.Contains(number[..number.IndexOf(':')])) continue;
            return number;
        }
        return null;
    }

    private static readonly char[] Negations = ['不', '没', '别', '勿', '未', '无'];

    // Set phrases with a negating character that deny nothing.
    [GeneratedRegex("没问题|不好意思|不过|没关系|没事|不错|不用谢|不客气|对不对|是不是|能不能|可不可以|要不要|行不行|好不好|会不会|有没有|差不多|了不起|不得不|不仅|不但|不光|不管|不论|无论|无所谓|未来|别的|特别|区别|分别|级别|类别|个别|识别")]
    private static partial Regex NotNegation();

    /// <summary>The dictation denies something and the message denies nothing.</summary>
    internal static bool DropsNegation(string input, string message) =>
        NotNegation().Replace(input, "").IndexOfAny(Negations) >= 0 && message.IndexOfAny(Negations) < 0;

    [GeneratedRegex(@"[？?]|[吗呢么]|是不是|能不能|可不可以|有没有|要不要|对不对|行不行|好不好|会不会|什么|怎么|怎样|为什么|为啥|哪|谁|多少|几|如何|是否|还是说|啥|what|how|why|when|where|who|which|could you|can you|do you|is it|are you", RegexOptions.IgnoreCase)]
    private static partial Regex AsksSomething();

    [GeneratedRegex(@"[？?][”’""」』）)]*\s*$")]
    private static partial Regex EndsWithQuestion();

    /// <summary>The message ends on a question although nothing in the dictation asks one.</summary>
    internal static bool AddsQuestion(string input, string message) => EndsWithQuestion().IsMatch(message) && !AsksSomething().IsMatch(input);

    [GeneratedRegex(@"(?:[，,。.！!？?、；;…\s]|呃|嗯|啊|额|哦|那个|这个|就是说|就是)+$")]
    private static partial Regex TrailingNoise();

    // Words a sentence cannot stop on. "的", "了" and "是" end too many complete sentences to count, and the single
    // characters are left alone where they end a word ("对齐一把", "暖和", "参与", "补给").
    [GeneratedRegex(@"(?:针对于?|关于|对于|然后|但是|不过|因为|所以|以及|或者|还是|(?<![暖温缓总平随饱附柔祥中调求讲议共])和|(?<![脚鞋后])跟|(?<![参赠授])与|(?<![一两几\d火个])把|(?<![棉盖])被|(?<![供补自配])给|比如说?|例如|如果|是否|(?<=[都还就也才])需要|主要是|而且|并且|另外|在于|是因为|也就是说?)$")]
    private static partial Regex DanglingWord();

    private static string? DanglingEnd(string input)
    {
        var spoken = TrailingNoise().Replace(input.TrimEnd(), "");
        return spoken.Length >= 8 && DanglingWord().Match(spoken) is { Success: true } m ? m.Value : null;
    }

    /// <summary>The dictation stops in the middle of a sentence ("…每次好像换的时候都需要。", "…看一下这个是否，嗯。").</summary>
    internal static bool EndsUnfinished(string input) => DanglingEnd(input) is not null;

    [GeneratedRegex(@"(?:……|…|\.\.\.)[”’""」』）)]*\s*$")]
    private static partial Regex EndsOpen();

    internal static bool LeavesOpen(string message) => EndsOpen().IsMatch(message);

    /// <summary>
    /// A dictation that stops mid-sentence still does in the message: it ends on "……", or on the very word the
    /// dictation stopped on (nothing was put after it, so a sentence that only looked unfinished is not forced open).
    /// </summary>
    internal static bool KeepsOpenEnd(string input, string message) =>
        DanglingEnd(input) is not { } word || LeavesOpen(message) || TrailingNoise().Replace(message.TrimEnd(), "").EndsWith(word, StringComparison.Ordinal);

    /// <summary>
    /// A rewritten chat message is still what was said: the language and remark checks of every polish, then coverage
    /// instead of length (a rambling dictation shrinks a lot when rewritten): the numbers, the negation and most of the
    /// English terms are still there, no question was added, and a dictation that stops mid-sentence still does.
    /// </summary>
    public static GuardVerdict CheckRewrite(string input, string text)
    {
        var verdict = Check(input, text);
        if (verdict == GuardVerdict.TooShort && Covers(input, text))
            verdict = GuardVerdict.Ok;
        if (verdict != GuardVerdict.Ok) return verdict;
        if (MissingNumber(input, text) is not null) return GuardVerdict.DroppedFact;
        if (DropsNegation(input, text)) return GuardVerdict.DroppedFact;
        if (!KeepsOpenEnd(input, text)) return GuardVerdict.CompletedSentence;
        if (AddsQuestion(input, text)) return GuardVerdict.AddedQuestion;
        return GuardVerdict.Ok;
    }

    private static bool Covers(string input, string text)
    {
        if (PolishGuard.ContentUnits(text) < PolishGuard.ContentUnits(input) * 0.2) return false;
        var terms = LatinTerm().Matches(input).Select(m => m.Value).Where(t => t.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // Misrecognized terms come back corrected, so only most of them must survive as said.
        return terms.Count == 0 || terms.Count(t => text.Contains(t, StringComparison.OrdinalIgnoreCase)) * 2 >= terms.Count;
    }

    /// <summary>What the message lacks of its own ledger: a number of a point, or the open end of an unfinished sentence.</summary>
    internal static GuardVerdict CheckLedger(Ledger ledger, string text)
    {
        if (ledger.Unfinished.Length > 0 && !LeavesOpen(text)) return GuardVerdict.CompletedSentence;
        return ledger.Points.Any(p => MissingNumber(p, text) is not null) ? GuardVerdict.DroppedFact : GuardVerdict.Ok;
    }

    /// <summary>The address a message opens with ("吉哥" of "吉哥，那台机器…"); null without one.</summary>
    internal static string? AddressOf(string text) => OpeningAddress().Match(text.TrimStart()) is { Success: true } m ? m.Groups["name"].Value : null;

    /// <summary>
    /// How the user's messages to one chat address the other side ("吉哥"): the opening that at least two of them
    /// share and most of those with an address use, so one misheard address does not stick.
    /// </summary>
    internal static string? UsualAddress(IEnumerable<string> messages)
    {
        var counts = new Dictionary<string, int>();
        foreach (var message in messages)
            if (AddressOf(message) is { } address)
                counts[address] = counts.GetValueOrDefault(address) + 1;
        if (counts.Count == 0) return null;
        var best = counts.MaxBy(c => c.Value);
        return best.Value >= 2 && best.Value * 2 > counts.Values.Sum() ? best.Key : null;
    }

    [GeneratedRegex(@"^(?<call>[\u3400-\u9fff]{2,4})[，,。.、：:！!]")]
    private static partial Regex ShortOpening();

    // Openings that polishing drops although nobody was called.
    [GeneratedRegex("^(?:然后|那个|这个|就是|其实|另外|还有|所以|但是|不过|现在|目前|当前|今天|明天|昨天|刚才|好的|收到|可以|明白|了解|谢谢|是的|对的|你好|哈喽|不是|没有|那么|这样|首先|其次|最后|总之|反正|对了|嗯嗯|好吧|行吧)$")]
    private static partial Regex NotACall();

    internal static bool KeepsNumbers(string input, string draft, string revision)
    {
        var numbers = Numbers().Matches(draft).Select(m => m.Value).ToHashSet();
        numbers.IntersectWith(Numbers().Matches(input).Select(m => m.Value));
        return numbers.IsSubsetOf(Numbers().Matches(revision).Select(m => m.Value));
    }

    public static string? ReadStructure(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().Count() != 3 ||
                !obj.TryGetProperty("lead", out var lead) || lead.ValueKind != JsonValueKind.String ||
                !obj.TryGetProperty("background", out var background) || background.ValueKind != JsonValueKind.String ||
                !obj.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() == 1 || items.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(i.GetString()))) return null;
            var body = new List<string>();
            if (!string.IsNullOrWhiteSpace(lead.GetString())) body.Add(lead.GetString()!.Trim());
            int n = 0;
            foreach (var item in items.EnumerateArray())
            {
                string line = ItemPrefix().Replace(item.GetString()!.Trim(), "", count: 1);
                if (line.Length == 0) return null;
                body.Add($"{++n}. {line}");
            }
            if (!string.IsNullOrWhiteSpace(background.GetString())) body.Add(background.GetString()!.Trim());
            return body.Count == 0 ? null : string.Join("\n", body);
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"^(?:收到|明白了?|好的?|了解|没问题|谢谢)[！!。.]?$")]
    private static partial Regex Acknowledgement();

    internal static string KeepAcknowledgement(string input, string text) => Acknowledgement().IsMatch(input) ? input : text;

    [GeneratedRegex(@"(?:周|星期|礼拜)[一二三四五六日天]|(?<![\d:])(?:[01]?\d|2[0-3]):[0-5]\d(?![\d:])")]
    private static partial Regex CalendarFact();

    /// <summary>
    /// A weekday or clock time of the message that the dictation does not say and an earlier message has: of another
    /// chat, or with <paramref name="anyChat"/> of the same chat too.
    /// </summary>
    internal static bool BorrowsDate(string input, string output, IReadOnlyList<TeamsReference>? history, bool anyChat = false)
    {
        if (history == null) return false;
        static string Normalize(string s) => s.Replace("礼拜", "周").Replace("星期", "周").Replace("周天", "周日").Replace('：', ':');
        var spoken = Normalize(input);
        foreach (Match m in CalendarFact().Matches(Normalize(output)))
        {
            if (spoken.Contains(m.Value, StringComparison.Ordinal) || m.Value.Contains(':') &&
                (spoken.Contains('点') || spoken.Contains('时'))) continue;
            if (history.Any(h => (anyChat || !h.SameChat) && Normalize(h.Text).Contains(m.Value, StringComparison.Ordinal))) return true;
        }
        return false;
    }

    [GeneratedRegex(@"[\u3400-\u9fff]{8,}")]
    private static partial Regex ChineseRun();

    /// <summary>
    /// The message carries eight characters in a row of an earlier message of the same chat, and the dictation has
    /// fewer than half of them: a sentence that was already sent ("目前实验的结论是") was written again. A phrase the
    /// user says again, even heard a little differently, shares most of its characters with the dictation and passes.
    /// </summary>
    internal static bool RepeatsEarlier(string input, string output, IReadOnlyList<TeamsReference>? history)
    {
        if (history == null) return false;
        const int length = 8;
        foreach (var earlier in history.Where(h => h.SameChat))
        foreach (Match run in ChineseRun().Matches(earlier.Text))
        for (int i = 0; i + length <= run.Length; i++)
        {
            var piece = run.ValueSpan.Slice(i, length);
            if (!output.AsSpan().Contains(piece, StringComparison.Ordinal)) continue;
            int said = 0;
            foreach (char c in piece)
                if (input.Contains(c)) said++;
            if (said * 2 < length) return true;
        }
        return false;
    }

    [GeneratedRegex(@"[，,。！？!?；;\r\n]+|(?<=\.)\s+(?=[A-Z])")]
    private static partial Regex ClauseBreak();

    [GeneratedRegex(@"^(?:(?:呃+|嗯+|那个|就是说|就是|怎么说呢|um|uh|you know)[ \t]*)+$", RegexOptions.IgnoreCase)]
    private static partial Regex FillerClause();

    [GeneratedRegex(@"\d+(?:[.:]\d+)*")]
    private static partial Regex Numbers();

    public static GuardVerdict Check(string input, string text)
    {
        var verdict = PolishGuard.Check(input, text);
        if (verdict != GuardVerdict.TooShort) return verdict;
        var clauses = ClauseBreak().Split(input).Select(c => c.Trim()).Where(c => c.Length != 0).ToArray();
        var unique = clauses.Where(c => !FillerClause().IsMatch(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (unique.Length == 0 || unique.Length == clauses.Length) return verdict;
        // Only discount demonstrable repetition. The same ratio and language checks still apply to every unique clause.
        if (Numbers().Matches(input).Select(m => m.Value).Except(Numbers().Matches(text).Select(m => m.Value)).Any() ||
            input.IndexOfAny(['不', '没', '别', '勿', '未']) >= 0 && text.IndexOfAny(['不', '没', '别', '勿', '未']) < 0)
            return verdict;
        return PolishGuard.Check(string.Join("，", unique), text);
    }

    /// <summary>
    /// Takes back an opening address the dictation did not say. The recipient's usual address stays when the dictation
    /// opens with a short call that was heard wrong ("及格。" for "吉哥").
    /// </summary>
    internal static string WithoutBorrowedAddress(string input, string text, IReadOnlyList<TeamsReference>? history, ChatRecipient? recipient)
    {
        // The recipient's name of the request, put in front as an address ("吴哲，同步一下数据").
        if (recipient is { Relation: not ChatRelation.Group })
        {
            var parts = recipient.Name.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var names = parts.Length == 2 ? [recipient.Name, parts[1], parts[0], $"{parts[1]} {parts[0]}", $"{parts[0]} {parts[1]}"] : new[] { recipient.Name };
            var said = ShortOpening().Match(input.TrimStart());
            string spoken = said.Success && !NotACall().IsMatch(said.Groups["call"].Value) ? said.Groups["call"].Value : "";
            foreach (var called in names.Where(n => n.Length >= 2).OrderByDescending(n => n.Length))
            {
                if (!text.StartsWith(called, StringComparison.OrdinalIgnoreCase) || input.Contains(called, StringComparison.OrdinalIgnoreCase)) continue;
                if (spoken.Length == called.Length && !text.AsSpan(called.Length).Contains(spoken, StringComparison.Ordinal))
                {
                    // The name heard wrong keeps a character in its place ("静林" for 晓云) and the correction stays;
                    // another way to call the person ("月姐" for 陈悦) is put back.
                    bool misheard = false;
                    for (int i = 0; i < spoken.Length; i++) misheard |= spoken[i] == called[i];
                    return misheard ? text : string.Concat(spoken, text.AsSpan(called.Length));
                }
                var rest = text.AsSpan(called.Length);
                int skip = 0;
                while (skip < rest.Length && "，,、：:！! ".Contains(rest[skip])) skip++;
                if (skip > 0 && skip < rest.Length) return rest[skip..].ToString();
            }
        }
        var address = OpeningAddress().Match(text);
        if (!address.Success || input.Contains(address.Groups["title"].Value, StringComparison.Ordinal)) return text;
        string name = address.Groups["name"].Value;
        if (recipient is { Address.Length: > 0 } && name == recipient.Address)
        {
            // Heard wrong, the call is a word of the same length that the message no longer has; "好的，" would still be there.
            var call = ShortOpening().Match(input.TrimStart());
            bool misheard = call.Success && call.Groups["call"].Length == name.Length &&
                            !text.AsSpan(address.Length).Contains(call.Groups["call"].Value, StringComparison.Ordinal) &&
                            !NotACall().IsMatch(call.Groups["call"].Value);
            return misheard ? text : text[address.Length..];
        }
        // A name in the history is not evidence that this message addresses the same person.
        return history?.Any(h => h.Text.Contains(name, StringComparison.Ordinal)) == true ? text[address.Length..] : text;
    }

    /// <summary>The layout of a rewritten message is the model's; only a borrowed address is taken back.</summary>
    public static string FormatRewrite(string input, string text, IReadOnlyList<TeamsReference>? history, ChatRecipient? recipient) =>
        KeepAcknowledgement(input, WithoutBorrowedAddress(input, text, history, recipient));

    public static string Format(string input, string text, IReadOnlyList<TeamsReference>? history)
    {
        text = WithoutBorrowedAddress(input, text, history, null);
        if (text.Contains('\n')) return text;
        var language = LanguageProfile.Of(text);
        if (language.CjkChars < 70 && language.LatinWords < 45) return text;
        // A quote may span several sentences. Leave its layout to the model.
        if (text.IndexOfAny(['“', '「', '『', '"', '`']) >= 0) return text;
        var ends = SentenceEnds().Matches(text)
            .Where(m => m.Index > text.Length / 5 && m.Index + m.Length < text.Length * 4 / 5).ToArray();
        if (ends.Length == 0) return text;
        var split = ends.OrderByDescending(m => NewTopic().IsMatch(text.AsSpan(m.Index + m.Length)))
            .ThenBy(m => Math.Abs(text.Length / 2 - m.Index)).First();
        return text[..split.Index] + "\n" + text[(split.Index + split.Length)..];
    }
}
