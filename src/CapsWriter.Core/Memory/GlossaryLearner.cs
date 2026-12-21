using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;

namespace CapsWriter.Core.Memory;

/// <summary>
/// Daily glossary learning (old GlossaryLearner): sends new dictation history and the current glossary to the
/// model, which returns new terms and misrecognitions as JSON; they are merged into the learned glossary.
/// </summary>
public sealed partial class GlossaryLearner : IDisposable
{
    public const int MinNewItems = 20;
    public const int MaxItems = 400;
    public const int MaxChars = 40000;
    public const int MaxEntries = GlossaryBudgetPolicy.ChangesPerRun;
    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

    public static readonly string SystemPrompt = $$"""
        你在帮用户维护语音输入法的个人术语表。
        他用中英混杂的语音输入，语音识别经常把他的工作术语、项目名和人名识别错。
        你会看到现有术语表，以及他最近的听写记录，每行格式是"原始识别 => 整理结果"。

        请找出术语表里还没有的识别错误：原始识别里的错误写法，以及它对应的正确写法（项目、框架、模型、工具、服务器、同事名字、团队名等专有名词和术语）。

        要求：
        - 每条都必须带上误识别写法；误识别必须是原始识别里真实出现过的写法。只是识别对了的新词不要输出。
        - 误识别必须是语音识别听错的写法：同音字、近音词，或者把英文听成了读音相近的中文和字母。整理结果里换了一种说法（例如把"小批量"写成"小 batch"），或者凭上下文猜出来的词（原始识别里的"GFM"被整理成了别的术语），都不是识别错误，不要收录。
        - 误识别写法如果本身就是一个正常的中文词，不要收录，免得以后把用户正常说的这个词改掉。
        - 术语表里已经出现过的写法（不管是正确写法，还是某个词条的误识别）一律不要再输出。
        - 已在术语表里的词，只有发现了术语表里没有的新误识别写法时才输出，term 用术语表里的正确写法。
        - 说话人当场改口（例如"V4 Flash，呃 V4.1 Flash"）不是识别错误；另一个真实存在的名称（例如 DeepSeek V4 Flash 和 DeepSeek V4.1 Flash 是两个模型）也不是识别错误。
        - 普通词汇、一次性的数字和版本号、句子片段都不要收录；拿不准的不要收录。
        - 最多输出 {{MaxEntries * 2}} 条；没有值得收录的就输出空列表。

        只输出 JSON，格式如下：
        {"entries": [{"term": "正确写法", "aliases": ["误识别1", "误识别2"], "note": "一句话说明", "asr": true}]}
        asr 表示是否值得加入语音识别提示，只有经常出现的专有名词才填 true。
        """;

    [GeneratedRegex(@"[\s\-_./]+")]
    private static partial Regex NormChars();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private readonly ConfigStore _config;
    private readonly DictationHistory _history;
    private readonly ChatClient _client;
    private readonly string _stateFile;
    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _failureGate = new();
    private static readonly object LearningFailureKey = new();
    private LearningFailureInfo? _lastAutomaticFailure;
    private Task? _loop;

    internal sealed record LearningRunResult(List<string> Changed, string Message, bool UsedFallback = false);
    private sealed record LearningFailureInfo(LlmSettings Settings, string Message);
    private sealed record LearningModelResult(List<JsonObject> Entries, string Model, string PreferredModel, string FallbackReason)
    {
        public bool UsedFallback => FallbackReason.Length > 0;
        public string Description => UsedFallback
            ? $"学习模型 {PreferredModel} 调用失败（{FallbackReason}），已回退到 {Model}"
            : $"学习模型：{Model}";
    }

    /// <summary>Raised when a background run changed the glossary or used a fallback model.</summary>
    public event Action<string>? Learned;
    public Action<string>? Log { get; set; }

    public GlossaryLearner(ConfigStore config, DictationHistory history, ChatClient client)
    {
        _config = config;
        _history = history;
        _client = client;
        _stateFile = Path.Combine(history.Directory, "learn_state.json");
    }

    public void Start()
    {
        _correctionLoop ??= Task.Run(CorrectionLoopAsync);
        NotifyCorrection();
        _loop ??= Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StartDelay, _stop.Token).ConfigureAwait(false);
                while (!_stop.IsCancellationRequested)
                {
                    try
                    {
                        var cfg = _config.Current;
                        if (cfg.Llm.LearnDaily && LlmService.From(cfg.Llm).HasKey && IsDue())
                        {
                            await LearnAutomaticallyAsync(_stop.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
                    {
                        // Switching services cancels the current batch, not the daily scheduler.
                        continue;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log?.Invoke($"词库学习失败（{LearningFailureReason(ex)}），待处理记录已保留");
                    }
                    await Task.Delay(CheckInterval, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private Dictionary<string, string> LoadState()
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_stateFile)) ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    private void SaveState(Dictionary<string, string> state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
        File.WriteAllText(_stateFile, JsonSerializer.Serialize(state, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
    }

    public bool IsDue()
    {
        var state = LoadState();
        if (state.GetValueOrDefault("last_run") == DateTime.Today.ToString("yyyy-MM-dd"))
            return false;
        return _history.Load(state.GetValueOrDefault("last_ts", ""), polishedOnly: true).Count >= MinNewItems;
    }

    /// <summary>Learns once (also from the tray menu); returns the added or extended terms and a message for the user.</summary>
    public async Task<(List<string> Changed, string Message)> LearnAsync(CancellationToken ct = default)
    {
        var result = await LearnAllAsync(automatic: false, ct).ConfigureAwait(false);
        return (result.Changed, result.Message);
    }

    internal Task<LearningRunResult> LearnAutomaticallyAsync(CancellationToken ct = default)
        => ObserveAutomaticAsync(LearnAllAsync(automatic: true, ct));

    private async Task<LearningRunResult> ObserveAutomaticAsync(Task<LearningRunResult> learning)
    {
        try
        {
            var result = await learning.ConfigureAwait(false);
            if (result.Changed.Count > 0 || result.UsedFallback) Learned?.Invoke(result.Message);
            return result;
        }
        catch (Exception ex)
        {
            if (ex.Data[LearningFailureKey] is LearningFailureInfo failure)
            {
                bool notify;
                lock (_failureGate)
                {
                    var previous = _lastAutomaticFailure;
                    notify = previous is null || previous.Message != failure.Message ||
                        previous.Settings.Provider != failure.Settings.Provider || previous.Settings.BaseUrl != failure.Settings.BaseUrl ||
                        previous.Settings.ApiKey != failure.Settings.ApiKey || previous.Settings.Model != failure.Settings.Model ||
                        previous.Settings.LearnModel != failure.Settings.LearnModel;
                    _lastAutomaticFailure = failure;
                }
                if (notify) Learned?.Invoke(failure.Message);
            }
            throw;
        }
    }

    private async Task<LearningRunResult> LearnAllAsync(bool automatic, CancellationToken ct)
    {
        using var job = CancellationTokenSource.CreateLinkedTokenSource(ct, _config.Current.Llm.ServiceLifetime);
        ct = job.Token;
        await _running.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (automatic && !AutomaticLearningEnabled) return new([], "");
            var corrections = await LearnCorrectionsCoreAsync(automatic, ct).ConfigureAwait(false);
            if (automatic && !AutomaticLearningEnabled) return corrections;
            LearningRunResult dictations;
            try { dictations = await LearnDictationsCoreAsync(ct, automatic).ConfigureAwait(false); }
            catch (LlmException ex) when (corrections.Message.Length > 0 && ex.Kind != LlmErrorKind.Cancelled)
            {
                var failure = new LlmException(ex.Kind, corrections.Message + "；" + ex.Message, ex.Status);
                if (corrections.Changed.Count > 0 || corrections.UsedFallback || ex.Data[LearningFailureKey] is LearningFailureInfo)
                    failure.Data[LearningFailureKey] = new LearningFailureInfo(
                        (ex.Data[LearningFailureKey] as LearningFailureInfo)?.Settings ?? _config.Current.Llm, failure.Message);
                throw failure;
            }
            if (corrections.Message.Length == 0) return dictations;
            return new(corrections.Changed.Concat(dictations.Changed).Distinct().ToList(),
                dictations.Message == "没有新的听写历史可供学习" ? corrections.Message : corrections.Message + "；" + dictations.Message,
                corrections.UsedFallback || dictations.UsedFallback);
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task<LearningRunResult> LearnDictationsCoreAsync(CancellationToken ct, bool automatic)
    {
        var state = LoadState();
        var items = _history.Load(state.GetValueOrDefault("last_ts", ""), polishedOnly: true);
        if (items.Count > MaxItems)
            items = items.Skip(items.Count - MaxItems).ToList();
        if (items.Count == 0)
            return new([], "没有新的听写历史可供学习");

        var lines = new List<string>();
        int total = 0;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var line = $"{items[i].Raw ?? items[i].Asr} => {items[i].Output}";
            total += line.Length;
            if (total > MaxChars)
                break;
            lines.Add(line);
        }
        lines.Reverse();

        var modelResult = await AskModelAsync(lines, ct).ConfigureAwait(false);
        var entries = Filter(modelResult.Entries);
        ct.ThrowIfCancellationRequested();
        if (automatic && !AutomaticLearningEnabled) return new([], "");
        List<string> changed = [];
        if (entries.Count > 0)
            _config.Update(c => changed = Merge(c.Glossary, entries, DateTime.Today));

        state["last_ts"] = items[^1].Time;
        state["last_run"] = DateTime.Today.ToString("yyyy-MM-dd");
        SaveState(state);

        string message = changed.Count > 0
            ? $"词库自动学习：新增或补充 {changed.Count} 条（{string.Join("、", changed.Take(8))}{(changed.Count > 8 ? "等" : "")}）"
            : $"词库自动学习：看了 {lines.Count} 句听写，没有发现新词";
        if (_config.Current.Glossary.Learned.Count >= GlossaryBudgetPolicy.LearnedEntries)
            message += "；自动词库已达上限，仅继续补充已有词条的别名，手动词条不受影响";
        message += "；" + modelResult.Description;
        Log?.Invoke(message);
        return new(changed, message, modelResult.UsedFallback);
    }

    private async Task<LearningModelResult> AskModelAsync(List<string> lines, CancellationToken ct, bool corrections = false)
    {
        var cfg = _config.Current;
        var service = LlmService.From(cfg.Llm);
        var preset = service.Preset;
        var messages = new List<ChatMessage>
        {
            new("system", corrections ? CorrectionPrompt : SystemPrompt),
            new("user", $"现有术语表：\n\n{GlossaryBudgetPolicy.RequestPrompt(cfg.Glossary, string.Join("\n", lines))}\n\n" +
                (corrections ? "最近的语音纠错：\n" : "最近的听写记录：\n") + string.Join("\n", lines)),
        };
        var models = service.LearningModels(cfg.Llm.LearnModel);
        string fallbackReason = "";

        for (int i = 0; i < models.Count; i++)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(180));
                var text = await _client.CompleteAsync(new ChatRequest
                {
                    Service = service,
                    BaseUrl = service.BaseUrl,
                    ApiKey = service.ApiKey,
                    Model = models[i],
                    Messages = messages,
                    Temperature = 0.2,
                    MaxTokens = 3000,
                    ResponseByteLimit = GlossaryBudgetPolicy.ModelResponseBytes,
                    EnableThinking = false,
                    Thinking = preset.Thinking,
                    OllamaNative = preset.OllamaNative,
                    JsonMode = true,
                }, timeout.Token).ConfigureAwait(false);
                if (!GlossaryBudgetPolicy.FitsModelJson(text))
                    throw new LlmException(LlmErrorKind.InvalidResponse, "词库学习返回内容超过大小限制");
                if (!HasEntriesArray(text))
                    throw new LlmException(LlmErrorKind.InvalidResponse, "词库学习返回了无效的 JSON");
                ct.ThrowIfCancellationRequested();
                lock (_failureGate) _lastAutomaticFailure = null;
                return new(ParseEntries(text), models[i], models[0], fallbackReason);
            }
            catch (Exception ex) when (ex is LlmException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                string reason = LearningFailureReason(ex);
                if (ex is LlmException { Kind: LlmErrorKind.Cancelled })
                    throw new LlmException(LlmErrorKind.Cancelled, "学习已取消，待处理记录已保留");
                if (i < models.Count - 1)
                {
                    fallbackReason = reason;
                    Log?.Invoke($"学习模型 {models[i]} 调用失败（{reason}），正在回退到 {models[i + 1]}");
                    continue;
                }
                string message = fallbackReason.Length > 0
                    ? $"学习模型 {models[0]} 调用失败（{fallbackReason}）；回退模型 {models[i]} 也失败（{reason}），待处理记录已保留"
                    : $"学习模型 {models[i]} 调用失败（{reason}），待处理记录已保留";
                var error = new LlmException(ex is LlmException failure ? failure.Kind : LlmErrorKind.Timeout, message,
                    ex is LlmException response ? response.Status : null);
                if (fallbackReason.Length > 0) error.Data[LearningFailureKey] = new LearningFailureInfo(cfg.Llm, message);
                throw error;
            }
        }
        throw new InvalidOperationException("没有可用的学习模型");
    }

    private static string LearningFailureReason(Exception exception) => exception switch
    {
        LlmException { Kind: LlmErrorKind.Authentication } => "认证失败或没有权限",
        LlmException { Kind: LlmErrorKind.NotFound } => "接口或模型不可用",
        LlmException { Kind: LlmErrorKind.RateLimit } => "请求受限或额度不足",
        LlmException { Kind: LlmErrorKind.BadRequest } => "请求参数不受支持",
        LlmException { Kind: LlmErrorKind.Server } => "服务端出错",
        LlmException { Kind: LlmErrorKind.Network } => "网络连接失败",
        LlmException { Kind: LlmErrorKind.Cancelled } => "已取消",
        LlmException { Kind: LlmErrorKind.InvalidResponse } => "返回内容无效",
        LlmException { Kind: LlmErrorKind.Timeout } or OperationCanceledException => "服务响应超时",
        _ => "处理失败",
    };

    internal static List<JsonObject> ParseEntries(string json)
    {
        if (!GlossaryBudgetPolicy.FitsModelJson(json)) return [];
        try
        {
            if (JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) is JsonObject root && root["entries"] is JsonArray array)
                return array.OfType<JsonObject>().Take(GlossaryBudgetPolicy.CandidateEntries).ToList();
        }
        catch (JsonException)
        {
        }
        return [];
    }

    private static string Norm(string text) => NormChars().Replace(text.ToLowerInvariant(), "");

    /// <summary>
    /// Keeps only what is safe to apply to future dictation: entries without a misrecognition are dropped, and so are
    /// Chinese wordings of a mixed term ("小批量" for "小 batch"): they are ordinary words the user really says, so
    /// learning them would make polishing replace them.
    /// </summary>
    public static List<JsonObject> Filter(IEnumerable<JsonObject> entries)
    {
        var kept = new List<JsonObject>();
        foreach (var entry in entries.Take(GlossaryBudgetPolicy.CandidateEntries))
        {
            var term = entry["term"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts.Trim() : "";
            if (term.Length == 0 || Text.CodePoints.Length(term) > GlossaryBudgetPolicy.TermChars || entry["aliases"] is not JsonArray aliasArray)
                continue;
            var aliases = aliasArray.Take(GlossaryBudgetPolicy.LearnedAliases * 4)
                .Where(a => a is JsonValue v && v.TryGetValue<string>(out _))
                .Select(a => Clean(a, GlossaryBudgetPolicy.AliasChars + 1))
                .Where(a => a.Length > 0 && Text.CodePoints.Length(a) <= GlossaryBudgetPolicy.AliasChars && !IsChineseWording(term, a))
                .DistinctBy(Norm).Take(GlossaryBudgetPolicy.LearnedAliases).ToList();
            if (aliases.Count == 0)
                continue;
            var copy = new JsonObject
            {
                ["term"] = term,
                ["aliases"] = new JsonArray(aliases.Select(a => (JsonNode)JsonValue.Create(a)).ToArray()),
                ["note"] = Clean(entry["note"], GlossaryBudgetPolicy.NoteChars, separators: false),
                ["asr"] = IsTruthy(entry["asr"]),
            };
            kept.Add(copy);
        }
        return kept;
    }

    /// <summary>Usual Chinese words for the English words in the user's mixed terms ("小 batch" is "小批量").</summary>
    private static readonly Dictionary<string, string[]> Translations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["batch"] = ["批量", "批次", "批处理", "批"],
        ["kernel"] = ["内核", "核函数", "算子"],
        ["token"] = ["词元", "令牌"],
        ["cache"] = ["缓存"],
        ["latency"] = ["延迟", "时延"],
        ["bound"] = ["受限", "瓶颈"],
        ["memory"] = ["内存", "显存", "访存"],
        ["model"] = ["模型"],
        ["prompt"] = ["提示词", "提示"],
        ["benchmark"] = ["基准测试", "基准"],
        ["baseline"] = ["基线"],
        ["throughput"] = ["吞吐量", "吞吐"],
        ["patch"] = ["补丁"],
        ["branch"] = ["分支"],
        ["test"] = ["测试"],
        ["case"] = ["用例", "场景"],
        ["agent"] = ["智能体", "代理"],
        ["server"] = ["服务器"],
        ["context"] = ["上下文"],
        ["attention"] = ["注意力"],
        ["decode"] = ["解码"],
        ["prefill"] = ["预填充"],
        ["tensor"] = ["张量"],
        ["parallel"] = ["并行"],
        ["pipeline"] = ["流水线"],
        ["thread"] = ["线程"],
        ["block"] = ["块", "线程块"],
        ["tile"] = ["分块"],
        ["graph"] = ["图"],
        ["stream"] = ["流"],
        ["fusion"] = ["融合"],
        ["operator"] = ["算子"],
    };

    /// <summary>
    /// A pure-Chinese alias that is the mixed term with its English word translated ("小批量" for "小 batch"): an
    /// ordinary wording, not a misrecognition. Sound-alike aliases such as "单脉时" for "单 batch" are kept.
    /// </summary>
    internal static bool IsChineseWording(string term, string alias)
    {
        if (!term.EnumerateRunes().Any(r => LanguageProfile.IsCjk(r.Value)) || !term.Any(char.IsAsciiLetter))
            return false;
        var compactAlias = string.Concat(alias.Where(c => !char.IsWhiteSpace(c)));
        if (compactAlias.Length < 2 || !compactAlias.EnumerateRunes().All(r => LanguageProfile.IsCjk(r.Value)))
            return false;
        var compactTerm = string.Concat(term.Where(c => !char.IsWhiteSpace(c)));
        foreach (Match word in Regex.Matches(compactTerm, "[A-Za-z]+"))
        {
            if (!Translations.TryGetValue(word.Value, out var chinese))
                continue;
            foreach (var t in chinese)
            {
                if (compactTerm.Replace(word.Value, t, StringComparison.OrdinalIgnoreCase) == compactAlias)
                    return true;
            }
        }
        return false;
    }

    /// <summary>Python truthiness of a JSON value (the model sometimes answers "true" as a string).</summary>
    private static bool IsTruthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0,
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0,
        JsonArray a => a.Count > 0,
        JsonObject o => o.Count > 0,
        _ => false,
    };

    private static string Clean(JsonNode? value, int limit, bool separators = true)
    {
        var text = Spaces().Replace(value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToString() ?? "", " ").Trim();
        if (separators)
        {
            foreach (var sep in new[] { "|", "<-", "," })
                text = text.Replace(sep, " ");
            text = Spaces().Replace(text, " ");
        }
        text = text.Trim();
        var cps = Text.CodePoints.From(text);
        return cps.Length > limit ? Text.CodePoints.ToString(cps.AsSpan(0, limit)) : text;
    }

    /// <summary>merge_learned: adds new terms and new misrecognitions; spellings already in the glossary are never added again.</summary>
    public static List<string> Merge(GlossarySettings glossary, IEnumerable<JsonObject> entries, DateTime today)
    {
        var known = new Dictionary<string, HashSet<string>>();
        var every = new HashSet<string>();
        foreach (var e in glossary.Entries.Concat(glossary.Learned))
        {
            var aliasNorms = e.Aliases.Select(Norm).ToHashSet();
            every.UnionWith(aliasNorms);
            foreach (var name in e.Names)
            {
                var key = Norm(name);
                if (!known.TryGetValue(key, out var set))
                    known[key] = set = [];
                set.UnionWith(aliasNorms);
                every.Add(key);
            }
        }

        var index = new Dictionary<string, int>();
        for (int i = 0; i < glossary.Learned.Count; i++)
        {
            foreach (var name in glossary.Learned[i].Names)
                index[Norm(name)] = i;
        }

        var stamp = today.ToString("yyyy-MM-dd");
        var changed = new List<string>();
        foreach (var entry in entries)
        {
            if (changed.Count >= MaxEntries)
                break;
            var term = Spaces().Replace(entry["term"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts : entry["term"]?.ToString() ?? "", " ").Trim();
            if (term.Length == 0 || Text.CodePoints.Length(term) > GlossaryBudgetPolicy.TermChars || term.Contains('|') || term.Contains("<-") || term.Contains(','))
                continue;
            var key = Norm(term);
            known.TryGetValue(key, out var knownAliases);
            if (knownAliases is null && every.Contains(key))
                continue;

            var aliases = new List<string>();
            if (entry["aliases"] is JsonArray aliasArray)
            {
                int capacity = index.TryGetValue(key, out int existing)
                    ? Math.Max(0, GlossaryBudgetPolicy.LearnedAliases - glossary.Learned[existing].Aliases.Count)
                    : GlossaryBudgetPolicy.LearnedAliases;
                foreach (var a in aliasArray.Take(GlossaryBudgetPolicy.LearnedAliases * 4))
                {
                    if (aliases.Count >= capacity) break;
                    var alias = Clean(a, GlossaryBudgetPolicy.AliasChars + 1);
                    if (Text.CodePoints.Length(alias) > GlossaryBudgetPolicy.AliasChars) continue;
                    var aliasKey = Norm(alias);
                    if (aliasKey.Length > 0 && aliasKey != key && !every.Contains(aliasKey) && !aliases.Select(Norm).Contains(aliasKey))
                        aliases.Add(alias);
                }
            }
            if (aliases.Count == 0)
                continue;

            if (index.TryGetValue(key, out var at))
            {
                glossary.Learned[at].Aliases.AddRange(aliases);
            }
            else
            {
                if (glossary.Learned.Count >= GlossaryBudgetPolicy.LearnedEntries) continue;
                var note = Clean(entry["note"], GlossaryBudgetPolicy.NoteChars, separators: false);
                note = note.Length > 0 ? $"{note}（自动学习 {stamp}）" : $"自动学习 {stamp}";
                bool star = IsTruthy(entry["asr"]) && knownAliases is null;
                glossary.Learned.Add(new GlossaryEntry { Names = [term], Aliases = aliases, Note = note, AsrHint = star });
                index[key] = glossary.Learned.Count - 1;
            }
            if (!known.TryGetValue(key, out var set2))
                known[key] = set2 = [];
            set2.UnionWith(aliases.Select(Norm));
            every.Add(key);
            every.UnionWith(aliases.Select(Norm));
            if (!changed.Contains(term))
                changed.Add(term);
        }
        return changed;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _correctionSignals.Writer.TryComplete();
    }
}
