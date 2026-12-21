using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CapsWriter.Core.Config;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text.Hotwords;

namespace CapsWriter.Core.Llm;

internal static partial class AgentProofreading
{
    internal enum EditProblem { None, Format, Whole, NotFound, Ambiguous, Unverified, Protected }

    /// <summary>What the check says about one edit of a reply, for the evaluation's count of what gets refused and why.</summary>
    internal sealed record EditReview(string Find, string Replace, EditProblem Problem, string Message);

    private sealed record Patch(int Start, int Length, string Replacement, int? Edit);
    private sealed record Rejection(EditProblem Problem, string Message);
    private sealed record Request(string Input, List<GlossaryEntry> Terms, List<AgentTermCorrections.Correction> Suggested,
        List<AgentTermCorrections.Correction> SpeechEdits, Capture[] Literals, bool Recall);

    private const string Punctuation = "，。！？、：；,.?!:;";
    private const string Separators = "，,、 \t";

    [GeneratedRegex(@"`[^`\r\n]+`|(?:[A-Za-z]:[\\/]|https?://|(?:\.{0,2}/|--?)[A-Za-z0-9_.])[A-Za-z0-9_.:/\\=+%-]*|[A-Za-z0-9]+(?:[./_\\-][A-Za-z0-9_-]+)+|\d+(?:[.,:/-]\d+)*", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Literals();

    [GeneratedRegex("""(?:命令是\s*|执行命令\s*|^\$\s+)(?<command>[A-Za-z][\w.-]*(?:[ \t]+[A-Za-z0-9_./\\:@=+%~-]+)*)|(?:^|[^A-Za-z0-9_])(?<command>(?:git|make|cmake|ninja|ctest|dotnet|cargo|npm|pnpm|pip|python3?|pytest|docker|kubectl|bash|pwsh)(?:[ \t]+[A-Za-z0-9_./\\:@=+%~-]+)+)""", RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.NonBacktracking)]
    private static partial Regex Commands();

    [GeneratedRegex(@"([\u3400-\u9fff])\1+")]
    private static partial Regex RepeatedCharacters();

    [GeneratedRegex(@"[不没别未勿莫呃嗯零〇一二三四五六七八九十百千万亿两]|\b(?:no|not|never|without|uh|um|erm|[a-z]+n['’]t|zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|\w+teen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|hundred|thousand|million|billion)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProtectedWords();

    [GeneratedRegex(@"(?<=(?:^|[，,。！？；：\n]))[ \t]*(?:呃+|嗯+|额)[，,、][ \t]*(?=[^，,。！？；：\s])")]
    private static partial Regex Hesitations();

    [GeneratedRegex(@"(?<word>[我你他这那把想])\k<word>{2,}[，,、]?[ \t]*")]
    private static partial Regex Stutters();

    [GeneratedRegex(@"(?<=[\u3400-\u9fff])呃+(?=[\u3400-\u9fff])")]
    private static partial Regex EmbeddedHesitation();

    [GeneratedRegex(@"(?<=这个|那个)[。][ \t]*(?=分支|文件|函数|工具|程序|命令|参数)|(?<=先把|再把)[。][ \t]*(?=这个|那个|这些|那些)")]
    private static partial Regex BrokenPhrase();

    [GeneratedRegex(@"[“「『][^”」』\r\n]*[”」』]|""[^""\r\n]*""")]
    private static partial Regex Quotations();

    // "一个一个", "两两" and "3 3" count things; said twice they are not a slip.
    [GeneratedRegex(@"\d|^[零〇一二三四五六七八九十百千万亿两几每半]|\b(?:zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|\w+teen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|hundred|thousand|million|billion)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Counts();

    // Characters people double on purpose: the usual verbs ("看看"), adverbs and adjectives ("刚刚", "慢慢"), each and
    // every ("天天", "个个"), family names, interjections, "C 加加". A doubled character from this list is never taken
    // for a stutter; in the user's dictations most other doubled characters are one ("改改进", "跑跑到尾").
    private const string NaturalDoubles =
        "看试想说听问等聊查找走坐谈玩讲搜瞧歇逛转尝猜算比读学练谢求加某蒸" +
        "刚稍常渐慢好偏仅往明白默悄轻重深大小多少早远高快满微略缓频屡纷统通处时天年月日人个件条层步种样次回家户事句字滴星宝妈爸哥姐弟妹爷奶叔婆公姑舅伯娃乖棒乐" +
        "哈呵嘿嘻哦噢啊呀哎唉嗨喂拜对是行恰隐淡";

    // After a doubled verb: "跑跑看", "改改吧", "讲讲一下".
    private const string AfterDoubledVerb = "看吧呗嘛呢啊呀哦";

    // Words whose last character often starts the next word: "性能能不能", "时间间隔", "这个个人" are not stutters.
    private static readonly HashSet<string> WordsBeforeTheSameCharacter =
    [
        "然后", "最后", "之后", "以后", "现在", "正在", "但是", "就是", "还是", "或是", "可是", "不是", "都是", "也是", "而是", "已经", "曾经", "可以", "所以",
        "性能", "功能", "可能", "才能", "只能", "不能", "智能", "时间", "中间", "期间", "空间", "之间", "这个", "那个", "每个", "一个", "哪个", "两个", "几个",
        "中等", "主要", "需要", "重要", "只要", "还要", "返回", "示例", "比例", "用例", "实例", "开发", "触发", "分发", "部分", "区分", "这里", "那里", "哪里",
        "一下", "以下", "如下", "一点", "重点", "特点", "节点", "一起", "发起", "拉起", "一定", "确定", "决定", "设定", "固定", "稳定", "所有", "没有", "只有",
        "还有", "具有", "现有", "已有", "不会", "机会", "开会", "一样", "这样", "那样", "怎样", "同样", "模型", "类型", "大型", "小型", "当前", "之前", "以前",
        "目前", "提前", "上面", "下面", "里面", "前面", "后面", "方面", "页面", "界面", "结果", "如果", "效果", "问题", "标题", "运行", "执行", "进行", "并行",
        "测试", "调试", "尝试", "分支", "支持", "数据", "根据", "证据", "输出", "提出", "给出", "导出", "输入", "进入", "加入", "合入", "写入", "代码", "编码",
        "文件", "条件", "组件", "邮件", "工作", "操作", "合作", "协作", "当作", "版本", "脚本", "基本", "成本", "内容", "兼容", "任务", "服务", "业务", "配置",
        "设置", "位置", "处理", "整理", "管理", "清理", "原理", "更新", "重新", "最新", "状态", "动态", "静态", "生成", "完成", "变成", "做成", "改成", "集成",
        "报告", "通知", "检查", "审查", "排查", "修改", "更改", "机器", "容器", "优化", "量化", "变化", "环境", "时候", "实验", "经验", "体验", "流程", "进程",
        "工程", "过程", "线程", "日志", "参数", "函数", "次数", "分数", "人数", "记录", "目录", "登录", "附录", "信息", "消息", "方法", "办法", "语法", "算法",
        "想法", "看法", "方式", "格式", "模式", "正式", "公式", "形式", "方案", "答案", "档案", "项目", "题目", "节目", "数目", "平台", "后台", "前台", "系统",
        "传统", "统计", "设计", "估计", "预计", "累计", "合计",
    ];

    // Whole words said twice for emphasis or as an answer.
    private static readonly HashSet<string> NaturalRepeats = new(StringComparer.OrdinalIgnoreCase)
    {
        "好的", "可以", "对的", "是的", "谢谢", "没事", "不是", "不行", "不要", "不用", "不会", "没有", "加油", "辛苦", "拜拜", "哈哈", "嗯嗯", "好好",
        "非常", "特别", "真的", "很多", "好多", "超级", "一直", "十分", "相当", "绝对", "千万", "赶紧", "马上", "慢慢", "快点", "等等", "试试", "看看",
        "很长", "很久", "很大", "很小", "很快", "很慢", "很好", "太好", "稍等", "收到", "明白", "知道", "没错", "当然", "确实", "随便", "抱歉", "再见",
        "ok", "okay", "yes", "no", "very", "really", "so", "thanks", "sorry", "bye", "ha", "please",
    };

    // Two characters said twice without a pause are usually a verb doubled on purpose ("研究研究"); only words that
    // start a clause over count as a restart.
    private static readonly HashSet<string> RestartWords =
    [
        "我们", "你们", "他们", "她们", "它们", "咱们", "大家", "自己", "这个", "那个", "这些", "那些", "这样", "那样", "这里", "那里", "这边", "那边",
        "这种", "那种", "这么", "那么", "就是", "然后", "但是", "因为", "所以", "如果", "现在", "还有", "比如", "或者", "而且", "不过", "其实", "应该",
        "可能", "需要", "什么", "怎么", "为啥", "虽然", "即使", "只要", "只有", "除了", "关于", "对于", "通过", "根据", "按照", "目前", "之前", "之后",
        "刚才", "今天", "明天", "昨天", "已经", "还是", "或是", "以及", "并且", "否则", "另外", "首先", "其次", "最后", "同时", "当时", "当前", "我的",
        "你的", "他的", "它的", "我先", "你先", "我想", "我要", "我在", "你把", "你给", "你帮", "帮我", "给我", "让它", "让他", "把它", "把这", "在这",
    ];

    private static List<AgentTermCorrections.Correction> SpeechCorrections(string input)
    {
        if (input.Trim().Length < 5) return [];
        var quotes = Quotations().Matches(input);
        var corrections = new List<AgentTermCorrections.Correction>();
        void Add(Match m, string value)
        {
            if (!quotes.Any(q => m.Index < q.Index + q.Length && m.Index + m.Length > q.Index))
                corrections.Add(new(m.Index, m.Value, value));
        }
        foreach (Match m in Hesitations().Matches(input)) Add(m, "");
        foreach (Match m in Stutters().Matches(input)) Add(m, m.Groups["word"].Value);
        foreach (Match m in EmbeddedHesitation().Matches(input)) Add(m, "");
        foreach (Match m in BrokenPhrase().Matches(input)) Add(m, "");
        return corrections;
    }

    private static bool SpeechEdit(string input, int at, string find, string replace)
    {
        if (input.Length <= find.Length || replace.Length >= find.Length) return false;
        var local = input.Substring(at, find.Length);
        var hesitation = Hesitations().Match(input, at);
        if (hesitation.Success && hesitation.Index == at && replace == "" &&
            hesitation.Value.StartsWith(local, StringComparison.Ordinal)) return true;
        var stutter = Stutters().Match(input, at);
        return stutter.Success && stutter.Index == at && stutter.Value.StartsWith(local, StringComparison.Ordinal) &&
            replace == stutter.Groups["word"].Value && local.Count(c => c == replace[0]) >= 3;
    }

    private static Request Prepare(string input, string glossary, bool recall)
    {
        var terms = Glossary.ParseMarkdown(glossary);
        return new(input, terms, AgentTermCorrections.Find(input, terms), SpeechCorrections(input),
            Literals().Matches(input).Cast<Capture>().Concat(Commands().Matches(input).Select(m => m.Groups["command"])).ToArray(), recall);
    }

    /// <summary>
    /// Each edit of a reply as the check sees it on its own. <paramref name="recall"/> off is the check of 1.5.7,
    /// kept for the evaluation's comparison.
    /// </summary>
    public static List<EditReview> Review(string input, string raw, string glossary, bool recall = true)
    {
        var reviews = new List<EditReview>();
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("edits", out var edits) ||
                edits.ValueKind != JsonValueKind.Array) return reviews;
            var request = Prepare(input, glossary, recall);
            var replies = edits.EnumerateArray().ToList();
            var perPlace = ListedPerPlace(request, replies);
            for (int i = 0; i < replies.Count; i++)
            {
                static string Text(JsonElement e, string name) =>
                    e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                var edit = replies[i];
                var problem = ValidateEdit(request, edit, 0, [], perPlace.ContainsKey(i));
                if (Text(edit, "find") != Text(edit, "replace"))
                    reviews.Add(new(Text(edit, "find"), Text(edit, "replace"), problem?.Problem ?? EditProblem.None, problem?.Message ?? ""));
            }
        }
        catch (JsonException) { }
        return reviews;
    }

    /// <param name="partial">The reply is the last one: edits that fail are left out instead of refusing the batch.</param>
    public static string? Apply(string input, string raw, string glossary, out string error, bool recall = true, bool partial = false)
    {
        error = "回复需要是完整的 JSON 对象，只含 edits 数组";
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("edits", out var edits) || edits.ValueKind != JsonValueKind.Array) return null;
            var request = Prepare(input, glossary, recall);
            var (suggested, speechEdits, literals) = (request.Suggested, request.SpeechEdits, request.Literals);
            var replies = edits.EnumerateArray().ToList();
            var perPlace = ListedPerPlace(request, replies);
            var patches = new List<Patch>();
            var problems = new List<string>();
            for (int i = 0; i < replies.Count; i++)
            {
                // The first of the same edits stands for all of them.
                if (perPlace.TryGetValue(i, out int first) && first != i) continue;
                if (ValidateEdit(request, replies[i], i, patches, first == i && perPlace.ContainsKey(i)) is { } problem)
                    problems.Add(problem.Message);
            }
            // Both terms in a grounded relation survive a valid no-op reply as well. Never repair an invalid batch.
            foreach (var suggestion in suggested.Concat(speechEdits))
            {
                int start = suggestion.Start, end = start + suggestion.Heard.Length;
                bool speech = speechEdits.Contains(suggestion);
                if (speech)
                    patches.RemoveAll(p => p.Start >= start && p.Start + p.Length <= end && p.Replacement == suggestion.Spelling);
                if (literals.Any(m => start < m.Index + m.Length && end > m.Index) ||
                    patches.Any(p => start < p.Start + p.Length && end > p.Start)) continue;
                patches.Add(new(start, suggestion.Heard.Length, speech ? suggestion.Spelling : Spaced(input, start, suggestion.Heard, suggestion.Spelling),
                    null));
            }
            var result = new StringBuilder(input.Length);
            var verified = new SortedSet<int>();
            int cursor = 0;
            foreach (var patch in patches.OrderBy(p => p.Start))
            {
                if (patch.Start < cursor)
                {
                    problems.Add("有重叠的替换，同一位置只提交一次");
                    continue;
                }
                if (patch.Edit is { } modelEdit) verified.Add(modelEdit);
                result.Append(input, cursor, patch.Start - cursor).Append(patch.Replacement);
                cursor = patch.Start + patch.Length;
            }
            if (problems.Count > 0 && !(partial && recall && verified.Count > 0))
            {
                // The first batch is rejected atomically. Only a new, independently valid reply can be applied; of the
                // last reply the edits that pass are kept, each of them checked on its own, instead of losing them all.
                // A reply with nothing that passes still falls back to the input.
                error = string.Join("；", problems.Distinct().Take(12)) + "。上一批里已核实的项目组成了可直接返回的 JSON：" +
                    """{"edits":[""" + string.Join(",", verified.Select(i => perPlace.ContainsKey(i)
                        ? JsonSerializer.Serialize(new { find = replies[i].GetProperty("find").GetString(), replace = replies[i].GetProperty("replace").GetString(), all = true }, Unescaped)
                        : replies[i].GetRawText())) + "]}";
                return null;
            }
            error = "";
            return result.Append(input, cursor, input.Length - cursor).ToString();
        }
        catch (JsonException) { return null; }
    }

    private static readonly JsonSerializerOptions Unescaped = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The same edit without a place, listed once for each place the word stands at ("用力"→"用例" four times for
    /// four places), means every place. Each such edit, with the first of its group.
    /// </summary>
    private static Dictionary<int, int> ListedPerPlace(Request request, List<JsonElement> edits)
    {
        var groups = new Dictionary<int, int>();
        if (!request.Recall) return groups;
        static string? Key(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.EnumerateObject().Count() == 2 &&
            e.TryGetProperty("find", out var find) && find.ValueKind == JsonValueKind.String &&
            e.TryGetProperty("replace", out var replace) && replace.ValueKind == JsonValueKind.String ? find.GetString() + "\0" + replace.GetString() : null;
        foreach (var same in Enumerable.Range(0, edits.Count).GroupBy(i => Key(edits[i])).Where(g => g.Key != null && g.Count() > 1))
        {
            string find = same.Key!.Split('\0')[0];
            int places = 0;
            for (int at = find.Length < 2 ? -1 : request.Input.IndexOf(find, StringComparison.Ordinal); at >= 0;
                 at = request.Input.IndexOf(find, at + find.Length, StringComparison.Ordinal)) places++;
            if (places != same.Count()) continue;
            foreach (int i in same) groups[i] = same.First();
        }
        return groups;
    }

    private static Rejection? ValidateEdit(Request request, JsonElement edit, int index, List<Patch> patches, bool everywhere = false)
    {
        string input = request.Input;
        static bool Known(JsonProperty p, bool recall) => p.Name is "find" or "replace" or "before" or "after" ? p.Value.ValueKind == JsonValueKind.String :
            recall && p.Name == "all" && p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False;
        if (edit.ValueKind != JsonValueKind.Object ||
            edit.EnumerateObject().Any(p => !Known(p, request.Recall)) ||
            edit.EnumerateObject().Select(p => p.Name).Distinct().Count() != edit.EnumerateObject().Count() ||
            !edit.TryGetProperty("find", out var old) || !edit.TryGetProperty("replace", out var changed))
            return new(EditProblem.Format, request.Recall ? "每项需要唯一的 find、replace 和可选的 before、after、all" : "每项需要唯一的 find、replace 和可选的 before、after");
        string find = old.GetString()!, replace = changed.GetString()!;
        if (find.Length is 0 or > 80 || replace.Length > 80 || find.Any(char.IsControl) || replace.Any(char.IsControl))
            return new(EditProblem.Whole, "只允许局部字词，不得提交整段原文");
        string before = edit.TryGetProperty("before", out var left) ? left.GetString()! : "";
        string after = edit.TryGetProperty("after", out var right) ? right.GetString()! : "";
        // A hesitation goes wherever it stands: "呃，" without a place means every "呃，".
        bool filler = request.Recall && before.Length == 0 && after.Length == 0 && find.AsSpan().ContainsAny("呃嗯额") &&
            find.AsSpan().IndexOfAnyExcept("呃嗯额，,、 \t") < 0 && replace.All(Separators.Contains);
        bool all = everywhere || filler || edit.TryGetProperty("all", out var every) && every.ValueKind == JsonValueKind.True;
        string needle = before + find + after;
        int at = input.IndexOf(needle, StringComparison.Ordinal);
        if (at < 0) return new(EditProblem.NotFound, $"“{find}”连同定位文字与原文不匹配");
        int next = input.IndexOf(needle, at + 1, StringComparison.Ordinal);
        if (next >= 0 && !all)
        {
            string Context(int pos) => input[Math.Max(0, pos - 6)..Math.Min(input.Length, pos + needle.Length + 5)];
            return new(EditProblem.Ambiguous, $"“{find}”位置不唯一（如“{Context(at)}”“{Context(next)}”），请用相邻的 before 或 after 逐处确认" +
                (request.Recall && find.Length >= 2 ? "；各处都是同一个错词时改为加 \"all\": true" : ""));
        }
        if (find == replace) return null;
        // One character is too little to tell the same mistake from another word ("在" is not "再" everywhere).
        if (all && !filler && find.Length < 2) return new(EditProblem.Ambiguous, $"“{find}”只有一个字，不能用 all，请用 before 或 after 逐处确认");
        var mine = new List<Patch>();
        Rejection? skipped = null;
        for (int place = at; place >= 0; place = all ? input.IndexOf(needle, place + needle.Length, StringComparison.Ordinal) : -1)
        {
            var problem = ValidateAt(request, place + before.Length, find, replace, out var written);
            if (problem == null) mine.Add(new(place + before.Length, find.Length, written, index));
            // Every place gets the same correction, except those inside a command, a path or a number.
            else if (all && (filler || problem.Problem == EditProblem.Protected)) skipped ??= problem;
            else return problem;
        }
        if (mine.Count == 0) return skipped;
        patches.AddRange(mine);
        return null;
    }

    private static Rejection? ValidateAt(Request request, int start, string find, string replace, out string written)
    {
        string input = request.Input;
        written = replace;
        bool speech = request.SpeechEdits.Any(e => start >= e.Start && start + find.Length <= e.Start + e.Heard.Length &&
            e.Spelling == replace && (find == e.Heard || SpeechEdit(input, start, find, replace)));
        var grounded = request.Suggested.FirstOrDefault(c => c.Start == start && c.Heard == find);
        var (prefix, suffix) = SharedEnds(find, replace);
        int changeStart = start + prefix, changeEnd = start + find.Length - suffix;
        // Said twice by mistake: the words taken out stand right next to the same words. Or nothing but a hesitation.
        bool repeated = request.Recall && !speech && grounded == null && prefix + suffix == replace.Length &&
            (SaidTwice(input, changeStart, changeEnd) || OnlyHesitation(input, changeStart, changeEnd));
        if (!speech && !repeated && (grounded != null ? replace.Trim() != grounded.Spelling : !IsCorrection(find, replace, request.Terms, request.Recall)))
            return new(EditProblem.Unverified, $"撤回“{find}”到“{replace}”，它不是可核实的局部校对");
        if (grounded != null)
        {
            written = Spaced(input, start, find, grounded.Spelling);
            (prefix, suffix) = SharedEnds(find, written);
            (changeStart, changeEnd) = (start + prefix, start + find.Length - suffix);
        }
        if (request.Literals.Any(m => changeStart < m.Index + m.Length && changeEnd > m.Index) ||
            !speech && !repeated && RepeatedCharacters().Matches(input).Any(m => changeStart < m.Index + m.Length && changeEnd > m.Index) ||
            char.IsAsciiLetterOrDigit(find[0]) && start > 0 && char.IsAsciiLetterOrDigit(input[start - 1]) ||
            char.IsAsciiLetterOrDigit(find[^1]) && start + find.Length < input.Length && char.IsAsciiLetterOrDigit(input[start + find.Length]))
            return new(EditProblem.Protected, $"“{find}”涉及原有数字、命令、重复字或不完整的单词，必须保留");
        return null;
    }

    /// <summary>
    /// Whether the text from <paramref name="from"/> to <paramref name="to"/> is a slip of the tongue that can go: a
    /// character stuttered ("跨跨卡") or the start of a clause said again ("从头跑到从头跑到尾"). What is doubled on
    /// purpose stays: "看看", "干干净净", "一个一个", "好的好的", "研究研究".
    /// </summary>
    private static bool SaidTwice(string input, int from, int to)
    {
        static bool Word(char c) => char.IsAsciiLetterOrDigit(c);
        bool Split(int at) => at > 0 && at < input.Length && Word(input[at - 1]) && Word(input[at]);
        if (to <= from || Split(from) || Split(to)) return false;
        var removed = input.AsSpan(from, to - from);
        if (removed.ContainsAny("\r\n")) return false;
        string core = string.Concat(removed.ToString().Where(c => !Separators.Contains(c)));
        if (core.Length == 0) return false;
        // "我我我" loses two of three: what was said again is the shortest piece that repeats.
        int period = 1;
        while (period < core.Length && (core.Length % period != 0 || !core.AsSpan(period).SequenceEqual(core.AsSpan(0, core.Length - period)))) period++;
        var unit = core.AsSpan(0, period);
        var left = input.AsSpan(0, from).TrimEnd(Separators);
        var right = input.AsSpan(to).TrimStart(Separators);
        bool follows = right.StartsWith(unit, StringComparison.OrdinalIgnoreCase) &&
            !(Word(unit[^1]) && right.Length > unit.Length && Word(right[unit.Length]));
        bool precedes = left.EndsWith(unit, StringComparison.OrdinalIgnoreCase) &&
            !(Word(unit[0]) && left.Length > unit.Length && Word(left[^(unit.Length + 1)]));
        if (!follows && !precedes) return false;
        char first = unit[0];
        if (unit.Length == 1)
        {
            if (!LanguageProfile.IsCjk(first) || NaturalDoubles.Contains(first) || ProtectedWords().IsMatch(first.ToString())) return false;
            bool Same(char c) => c == first || Separators.Contains(c);
            int start = from, end = to;
            while (start > 0 && Same(input[start - 1])) start--;
            while (start < from && input[start] != first) start++;
            while (end < input.Length && Same(input[end])) end++;
            while (end > to && input[end - 1] != first) end--;
            if (start > 0 && WordsBeforeTheSameCharacter.Contains(string.Concat(input.AsSpan(start - 1, 1), unit))) return false;
            // A doubled verb ends its clause or takes "看" or "一下"; a stutter goes on with the rest of its word.
            if (end == input.Length || char.IsPunctuation(input[end]) || char.IsControl(input[end]) || AfterDoubledVerb.Contains(input[end]) ||
                input.AsSpan(end).StartsWith("一下", StringComparison.Ordinal)) return false;
            // "能能不能" is "…能" and "能不能"; "干干净净" and "断断续续" are words.
            if (start >= 2 && input[start - 1] == input[start - 2] && LanguageProfile.IsCjk(input[start - 1])) return false;
            return end + 1 >= input.Length || input[end + 1] != (input[end] is '不' or '没' ? first : input[end]);
        }
        string said = unit.ToString();
        if (Counts().IsMatch(said) || NaturalRepeats.Contains(said)) return false;
        // A pause between the two copies: "研究研究，" has none, "我们，我们" has one.
        bool paused = removed.TrimStart(Separators).TrimEnd(Separators).Length != core.Length ||
            (follows && (Separators.Contains(removed[^1]) || right.Length != input.Length - to)) ||
            (precedes && (Separators.Contains(removed[0]) || left.Length != from));
        return unit.Length > 2 || paused || !LanguageProfile.IsCjk(first) || RestartWords.Contains(said);
    }

    /// <summary>Only "呃", "嗯" and the commas around them, inside a sentence that goes on.</summary>
    private static bool OnlyHesitation(string input, int from, int to)
    {
        if (to <= from || to - from == input.Trim().Length) return false;
        var removed = input.AsSpan(from, to - from);
        var before = input.AsSpan(0, from).TrimEnd(" \t");
        var after = input.AsSpan(to).TrimStart(" \t");
        bool opens = before.Length == 0 || Punctuation.Contains(before[^1]) || before[^1] == '\n';
        // A sentence of its own ("……吗？嗯。") goes with its full stop.
        if (removed[^1] == '。')
        {
            if (before.Length == 0 || !"。？！?!".Contains(before[^1])) return false;
            removed = removed[..^1];
        }
        // What is left does not start a clause with a punctuation mark: of "，呃，" one comma stays, not two.
        if (opens && after.Length > 0 && Punctuation.Contains(after[0])) return false;
        return removed.ContainsAny("呃嗯额") && removed.IndexOfAnyExcept("呃嗯额，,、 \t") < 0 &&
            !Quotations().Matches(input).Any(q => from < q.Index + q.Length && to > q.Index);
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"(?<core>[\u3400-\u9fff]{1,12}?)(?<gap>[，,、 ]?)\k<core>")]
    private static partial Regex Doubled();

    /// <summary>What still stands twice in a text although the check would let it go; the evaluation counts what proofreading left.</summary>
    public static List<string> Slips(string text)
    {
        var literals = Literals().Matches(text);
        var slips = new List<string>();
        foreach (Match m in Doubled().Matches(text))
        {
            int end = m.Index + m.Groups["core"].Length + m.Groups["gap"].Length;
            if (!literals.Any(l => m.Index < l.Index + l.Length && m.Index + m.Length > l.Index) && SaidTwice(text, m.Index, end))
                slips.Add(text[m.Index..Math.Min(text.Length, m.Index + m.Length + 2)]);
        }
        return slips;
    }

    private static string Spaced(string input, int start, string heard, string spelling)
    {
        int end = start + heard.Length;
        return (start > 0 && LanguageProfile.IsCjk(input[start - 1]) && char.IsAsciiLetter(spelling[0]) ? " " : "") +
            spelling + (end < input.Length && LanguageProfile.IsCjk(input[end]) && char.IsAsciiLetter(spelling[^1]) ? " " : "");
    }

    private static (int Prefix, int Suffix) SharedEnds(string a, string b)
    {
        int common = Math.Min(a.Length, b.Length), left = 0, right = 0;
        while (left < common && a[left] == b[left]) left++;
        while (right < common - left && a[^(right + 1)] == b[^(right + 1)]) right++;
        return (left, right);
    }

    /// <summary>Sounds people and the recognizer mix up: zh/z, ch/c, sh/s, n/l and -n/-ng.</summary>
    private static string Loose(string sound) => sound switch
    {
        "zh" => "z",
        "ch" => "c",
        "sh" => "s",
        "l" => "n",
        _ => sound.Length > 2 && sound.EndsWith("ng", StringComparison.Ordinal) ? sound[..^1] : sound,
    };

    private static bool IsCorrection(string find, string replace, List<GlossaryEntry> terms, bool recall)
    {
        var (left, right) = SharedEnds(find, replace);
        string oldPart = find[left..(find.Length - right)], newPart = replace[left..(replace.Length - right)];
        if (oldPart.Length <= 3 && newPart.Length <= 3 && oldPart.All(Punctuation.Contains) && newPart.All(Punctuation.Contains)) return true;
        if (!find.Where(char.IsDigit).SequenceEqual(replace.Where(char.IsDigit)) ||
            !ProtectedWords().Matches(find).Select(m => m.Value)
                .SequenceEqual(ProtectedWords().Matches(replace).Select(m => m.Value), StringComparer.OrdinalIgnoreCase)) return false;
        if (IsSameWord(find, replace, terms, recall)) return true;
        if (!recall) return false;
        // Nothing but punctuation and spaces differs ("Deep Seek", "index .html", a comma too many in three places).
        // Numbers stay the numbers they were: "1, 2" is not "12".
        static string Bare(string s) => string.Concat(s.Where(c => !Punctuation.Contains(c) && c is not (' ' or '\t')));
        if (Bare(find) == Bare(replace) &&
            Numbers().Matches(find).Select(m => m.Value).SequenceEqual(Numbers().Matches(replace).Select(m => m.Value))) return true;
        // The model often quotes the words around the one it corrects ("Cloud 模型", "绘画。"): check what differs,
        // whole words of it.
        int from = left, to = find.Length - right, toNew = replace.Length - right;
        while (from > 0 && char.IsAsciiLetterOrDigit(find[from - 1])) from--;
        while (to < find.Length && char.IsAsciiLetterOrDigit(find[to])) (to, toNew) = (to + 1, toNew + 1);
        return (from > 0 || to < find.Length) && to > from && toNew > from && IsSameWord(find[from..to], replace[from..toNew], terms, recall);
    }

    private static bool IsSameWord(string find, string replace, List<GlossaryEntry> terms, bool recall)
    {
        // Capitals alone change only to a spelling the glossary has: "MiMo" is not "MIMO", "TEST19" not "test19".
        if (string.Equals(find, replace, StringComparison.OrdinalIgnoreCase))
            return !recall || find == replace || terms.Any(t => t.Names.Contains(replace, StringComparer.Ordinal));
        // "GLM 5.2" and "Mega Kernel" are the glossary's "GLM-5.2" and "Megakernel".
        static string Joined(string s, bool recall) => recall ? s.Replace(" ", "").Replace("-", "") : s.Replace(" ", "");
        if (terms.Any(t => t.Names.Contains(replace, StringComparer.Ordinal) &&
            (t.Aliases.Concat(t.Names).Contains(find, StringComparer.OrdinalIgnoreCase) ||
             string.Equals(Joined(find, recall), Joined(replace, recall), StringComparison.OrdinalIgnoreCase)))) return true;
        if (find.All(char.IsAsciiLetter) && replace.All(char.IsAsciiLetter))
        {
            if (Math.Min(find.Length, replace.Length) < 3) return false;
            var a = find.ToLowerInvariant();
            var b = replace.ToLowerInvariant();
            var (left, right) = SharedEnds(a, b);
            var removed = a.AsSpan(left, a.Length - left - right);
            var added = b.AsSpan(left, b.Length - left - right);
            return removed.Length <= 1 && added.Length <= 1 ||
                removed.Length == 2 && added.Length == 2 && removed[0] == added[1] && removed[1] == added[0];
        }
        if (find.Length != replace.Length || find.Length > (recall ? 24 : 8) || !find.All(c => LanguageProfile.IsCjk(c)) ||
            !replace.All(c => LanguageProfile.IsCjk(c))) return false;
        var heard = Phonemes.Of(find);
        var spelled = Phonemes.Of(replace);
        var sounds = heard.Where(p => !p.IsTone).Select(p => p.Value).ToArray();
        var written = spelled.Where(p => !p.IsTone).Select(p => p.Value).ToArray();
        if (sounds.Length == 0 || !(sounds.SequenceEqual(written) || recall && sounds.Select(Loose).SequenceEqual(written.Select(Loose)))) return false;
        // One syllable is little to go by: a single character changes only for one of the same tone as well. In the
        // user's dictations "取来"→"去来", "命分支"→"明分支" and "T3 期"→"T3 起" were guesses; "用力"→"用例" was not.
        return !recall || find.Zip(replace).Count(p => p.First != p.Second) != 1 ||
            heard.Where(p => p.IsTone).Select(p => p.Value).SequenceEqual(spelled.Where(p => p.IsTone).Select(p => p.Value));
    }
}
