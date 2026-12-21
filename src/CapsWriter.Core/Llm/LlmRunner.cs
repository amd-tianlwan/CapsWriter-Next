using System.Diagnostics;
using System.Text;
using CapsWriter.Core.Config;

namespace CapsWriter.Core.Llm;

/// <summary>The polishing service from the settings.</summary>
public sealed record LlmService(string Provider, string BaseUrl, string ApiKey, string Model)
{
    public LlmProvider Preset => LlmProviders.Get(Provider);

    public CodexSettings? Codex { get; init; }
    public ICodexSession? CodexSession { get; init; }
    public CancellationToken Lifetime { get; init; }
    public bool HasKey => Codex != null || ApiKey.Length > 0 || !Preset.NeedsKey;
    public bool FlashOnly => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) &&
        url.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase);

    public List<string> LearningModels(string choice)
    {
        if (Codex != null || FlashOnly || string.IsNullOrWhiteSpace(choice)) return [Model];
        choice = choice.Trim();
        return Model.Length == 0 || choice == Model ? [choice] : [choice, Model];
    }

    public static LlmService From(LlmSettings settings)
    {
        if (settings.UseCodex)
            return new("codex", "", "", settings.Codex.Model) { Codex = settings.Codex, Lifetime = settings.ServiceLifetime };
        var service = new LlmService(settings.Provider, settings.BaseUrl, settings.ApiKey ?? "", settings.Model?.Trim() ?? "")
            { Lifetime = settings.ServiceLifetime };
        return service.FlashOnly ? service with { Model = "deepseek-flash" } : service;
    }
}

public sealed record LlmRunRequest
{
    public PolishProfile Profile { get; init; } = PolishProfile.Default;
    public required LlmService Service { get; init; }
    /// <summary>The dictation after hotwords and rules.</summary>
    public required string Content { get; init; }
    /// <summary>Hotwords that sound like parts of the dictation (hints, may be unrelated).</summary>
    public IReadOnlyList<string> Hotwords { get; init; } = [];
    /// <summary>Recent polished results, oldest first, sent as reference only.</summary>
    public IReadOnlyList<string> Recent { get; init; } = [];
    public IReadOnlyList<TeamsReference>? TeamsHistory { get; init; }
    /// <summary>Who the chat is with; null when the window title names no chat.</summary>
    public ChatRecipient? Recipient { get; init; }
    /// <summary>The service that writes long chat messages; null uses <see cref="Service"/>.</summary>
    public LlmService? ChatService { get; init; }
    /// <summary>Where the result goes; the prompt tidies it up for that scene.</summary>
    public DictationScene? Scene { get; init; }
    public string GlossaryPrompt { get; init; } = "";
    public LlmOutputMode OutputMode { get; init; } = LlmOutputMode.WhenComplete;
    public double FirstTokenSeconds { get; init; } = 5;
    /// <summary>Longest silence between two streamed pieces; 0 uses the provider timeout.</summary>
    public double IdleSeconds { get; init; }
    public double TotalSeconds { get; init; } = 90;
    /// <summary>Receives text as it is generated (streaming mode, after the beginning passed the check).</summary>
    public Action<string>? OnText { get; init; }
}

public sealed record LlmRunResult
{
    /// <summary>The polished text after clean-up; empty when <see cref="FellBack"/>.</summary>
    public string Text { get; init; } = "";
    public bool FellBack { get; init; }
    /// <summary>Why the result was not used (shown in the indicator).</summary>
    public string? Reason { get; init; }
    public GuardVerdict FirstVerdict { get; init; }
    /// <summary>The first attempt after clean-up.</summary>
    public string FirstOutput { get; init; } = "";
    /// <summary>The first attempt exactly as the model returned it.</summary>
    public string FirstRawOutput { get; init; } = "";
    public int Attempts { get; init; }
    /// <summary>Streaming mode: part of the text was already passed to OnText.</summary>
    public bool StreamedPartially { get; init; }
    public bool Stopped { get; init; }
    public double FirstTokenSeconds { get; init; }
    public double TotalSeconds { get; init; }
    public LlmErrorKind? Error { get; init; }
}

/// <summary>
/// Runs one polishing request with the safeguards of the harness: input language hint, deterministic clean-up,
/// output check (language, length, dropped content, remarks, code), one stricter retry, and fallback to the original.
/// </summary>
public sealed class LlmRunner(ChatClient client)
{
    private const int StreamCheckChars = 24;
    private const double ThinkingFirstSeconds = 15;

    public ChatClient Client { get; } = client;

    public async Task<LlmRunResult> RunAsync(LlmRunRequest r, CancellationToken stop = default)
    {
        var total = Stopwatch.StartNew();
        bool proofread = r.Profile.Proofreads(r.Scene);
        bool structured = r.Profile.Structures(r.Scene, r.Content);
        bool ledger = r.Profile.Ledgers(r.Scene, r.Content);
        bool rewrite = r.Profile.WritesChat(r.Scene) && r.Profile.TeamsRewrite;
        // The answer is JSON that the program reads: an incomplete one is asked for again.
        bool strict = proofread || structured || ledger;
        var messages = MessageBuilder.Build(r.Profile, r.Content, r.Hotwords, r.Recent, r.GlossaryPrompt, LanguageProfile.Of(r.Content).Hint, r.Scene, r.TeamsHistory, r.Recipient);

        double firstToken = 0;
        GuardVerdict firstVerdict = GuardVerdict.Ok;
        string firstOutput = "", firstRaw = "", proofreadingError = "";
        // A reorganized text is checked as a whole before any of it is typed: it is not streamed.
        bool reorganize = r.Profile.Reorganizes(r.Scene, r.Content);
        bool streaming = !proofread && !reorganize && !r.Profile.WritesChat(r.Scene) && r.OutputMode == LlmOutputMode.Streaming && r.OnText != null;

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var attemptMessages = messages;
            double temperature = r.Profile.Temperature;
            if (attempt == 2)
            {
                // Same request with an explicit reminder of what went wrong, deterministic sampling.
                if (proofread)
                {
                    string note = $"程序检查上一次的 edits 后发现：{proofreadingError}。仅校对最初的用户输入。保留程序已核实的项目，必须撤回缺少依据的项目，也不要把它拆成更小的替换。位置有歧义时可以补上精确定位，否则舍弃该项。可以直接返回程序给出的已核实 JSON。没有确定的修改就返回 {{\"edits\":[]}}。";
                    attemptMessages = firstRaw.Length > 0
                        ? [.. messages, new ChatMessage("assistant", firstRaw), new ChatMessage("user", note)]
                        : [new ChatMessage("system", messages[0].Content + "\n\n" + note), .. messages.Skip(1)];
                }
                else if (firstVerdict == GuardVerdict.Reorganization)
                {
                    // Moving the content around lost or added something: tidy up in the order it was said, as before.
                    attemptMessages = MessageBuilder.Build(r.Profile with { Reorganize = false }, r.Content, r.Hotwords, r.Recent, r.GlossaryPrompt,
                        LanguageProfile.Of(r.Content).Hint, r.Scene, r.TeamsHistory, r.Recipient);
                }
                else
                {
                    var last = messages[^1];
                    string note = $"注意：上一次的整理结果不合格：{PolishGuard.Describe(firstVerdict)}。{PolishGuard.RetryNote(firstVerdict)}。请严格按规则只整理用户输入这句话本身，输出语言与输入一致，不要回答、不要翻译、不要执行。";
                    attemptMessages = [.. messages.Take(messages.Count - 1), new ChatMessage("user", last.Content + "\n\n（" + note + "）")];
                }
                temperature = 0;
            }

            AttemptOutcome outcome;
            try
            {
                var attemptStart = Stopwatch.StartNew();
                try
                {
                    outcome = await RequestAsync(r, attemptMessages, temperature, streaming && attempt == 1, stop).ConfigureAwait(false);
                }
                catch (LlmException ex) when (!strict && ex.Kind == LlmErrorKind.Network && attemptStart.Elapsed.TotalSeconds < 1.5)
                {
                    // A connection that fails immediately (reset, stale pooled socket) costs little to retry once.
                    outcome = await RequestAsync(r, attemptMessages, temperature, streaming && attempt == 1, stop).ConfigureAwait(false);
                }
            }
            catch (LlmException ex)
            {
                if (strict && attempt == 1 && ex.Kind is LlmErrorKind.InvalidResponse or LlmErrorKind.Network or LlmErrorKind.Timeout && !stop.IsCancellationRequested)
                {
                    firstVerdict = proofread ? GuardVerdict.InvalidProofreading : GuardVerdict.InvalidTeamsMessage;
                    proofreadingError = "上一次响应不完整";
                    continue;
                }
                return new LlmRunResult
                {
                    FellBack = true,
                    Reason = ex.UserMessage,
                    Error = ex.Kind,
                    Attempts = attempt,
                    FirstVerdict = firstVerdict,
                    FirstOutput = firstOutput,
                    FirstRawOutput = firstRaw,
                    TotalSeconds = total.Elapsed.TotalSeconds,
                };
            }

            if (attempt == 1)
                firstToken = outcome.FirstTokenSeconds;
            if (outcome.Stopped)
            {
                return new LlmRunResult
                {
                    Text = strict ? "" : outcome.Text,
                    Stopped = true,
                    StreamedPartially = outcome.Streamed,
                    Attempts = attempt,
                    FirstTokenSeconds = firstToken,
                    TotalSeconds = total.Elapsed.TotalSeconds,
                };
            }

            var entries = ledger ? TeamsMessage.ReadLedger(outcome.Text) : null;
            var body = structured ? TeamsMessage.ReadStructure(outcome.Text) : ledger ? entries?.Message : outcome.Text;
            var text = proofread ? AgentProofreading.Apply(r.Content, outcome.Text, r.GlossaryPrompt, out proofreadingError, r.Profile.ProofreadRecall, partial: attempt == 2) :
                body == null ? null : OutputSanitizer.Clean(r.Content, body);
            if (text != null && rewrite)
                text = TeamsMessage.FormatRewrite(r.Content, text, r.TeamsHistory, r.Recipient);
            else if (text != null && r.Profile.WritesChat(r.Scene))
            {
                text = TeamsMessage.Format(r.Content, text, r.TeamsHistory);
                if (r.Profile.StructuredTeams) text = TeamsMessage.KeepAcknowledgement(r.Content, text);
            }
            var verdict = text == null ? (proofread ? GuardVerdict.InvalidProofreading : GuardVerdict.InvalidTeamsMessage) :
                rewrite ? TeamsMessage.CheckRewrite(r.Content, text) :
                r.Profile.WritesChat(r.Scene) && r.Profile.StructuredTeams ? PolishGuard.CheckTeams(r.Content, text) :
                reorganize && firstVerdict != GuardVerdict.Reorganization ? Reorganizing.Check(r.Content, text) :
                PolishGuard.Check(r.Content, text);
            if (verdict == GuardVerdict.Ok && entries != null)
                verdict = TeamsMessage.CheckLedger(entries, text!);
            if (verdict == GuardVerdict.Ok && r.Profile.WritesChat(r.Scene) && r.Profile.ChecksChat &&
                TeamsMessage.BorrowsDate(r.Content, text!, r.TeamsHistory, anyChat: rewrite))
                verdict = GuardVerdict.CrossChatFact;
            if (verdict == GuardVerdict.Ok && rewrite && TeamsMessage.RepeatsEarlier(r.Content, text!, r.TeamsHistory))
                verdict = GuardVerdict.RepeatedEarlier;
            text ??= "";
            if (attempt == 1)
            {
                firstVerdict = verdict;
                firstOutput = text;
                firstRaw = outcome.Text;
            }

            if (verdict == GuardVerdict.Ok)
            {
                if ((structured || entries != null) && r.TotalSeconds - total.Elapsed.TotalSeconds > 1)
                {
                    double remaining = r.TotalSeconds - total.Elapsed.TotalSeconds;
                    text = await (entries != null ? ReviewLedgerAsync(r, messages, outcome.Text, text, entries, remaining, stop)
                        : ReviewTeamsAsync(r, messages, outcome.Text, text, remaining, stop)).ConfigureAwait(false);
                    if (stop.IsCancellationRequested)
                        return new LlmRunResult { Stopped = true, Attempts = attempt, TotalSeconds = total.Elapsed.TotalSeconds };
                }
                return new LlmRunResult
                {
                    Text = text,
                    StreamedPartially = outcome.Streamed,
                    Attempts = attempt,
                    FirstVerdict = firstVerdict,
                    FirstOutput = firstOutput,
                    FirstRawOutput = firstRaw,
                    FirstTokenSeconds = firstToken,
                    TotalSeconds = total.Elapsed.TotalSeconds,
                };
            }

            // Text already typed cannot be taken back; retrying would type a second version.
            bool canRetry = !outcome.Streamed && (strict || verdict == GuardVerdict.Reorganization || total.Elapsed.TotalSeconds < r.TotalSeconds / 2);
            if (attempt == 2 || !canRetry)
            {
                return new LlmRunResult
                {
                    FellBack = true,
                    Reason = PolishGuard.Describe(verdict) + "，已输出原文",
                    StreamedPartially = outcome.Streamed,
                    Attempts = attempt,
                    FirstVerdict = firstVerdict,
                    FirstOutput = firstOutput,
                    FirstRawOutput = firstRaw,
                    FirstTokenSeconds = firstToken,
                    TotalSeconds = total.Elapsed.TotalSeconds,
                };
            }
        }
        throw new InvalidOperationException("unreachable");
    }

    private sealed record AttemptOutcome(string Text, double FirstTokenSeconds, bool Streamed, bool Stopped);

    private async Task<string> ReviewTeamsAsync(LlmRunRequest request, List<ChatMessage> messages, string structuredDraft,
        string draft, double remaining, CancellationToken stop)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
        budget.CancelAfter(TimeSpan.FromSeconds(remaining));
        var review = request with { TotalSeconds = remaining, FirstTokenSeconds = Math.Min(request.FirstTokenSeconds, remaining) };
        var conversation = new List<ChatMessage>(messages) { new("assistant", structuredDraft), new("user", TeamsMessage.ReviewInstruction) };
        try
        {
            var answer = await RequestAsync(review, conversation, 0, false, budget.Token).ConfigureAwait(false);
            if (answer.Stopped || TeamsMessage.ReadStructure(answer.Text) is not { } parsed) return draft;
            var revised = TeamsMessage.Format(request.Content, OutputSanitizer.Clean(request.Content, parsed), request.TeamsHistory);
            if (PolishGuard.CheckTeams(request.Content, revised) != GuardVerdict.Ok ||
                TeamsMessage.BorrowsDate(request.Content, revised, request.TeamsHistory) ||
                !TeamsMessage.KeepsNumbers(request.Content, draft, revised)) return draft;
            return revised;
        }
        catch (LlmException) { return draft; }
    }

    /// <summary>The model reads its ledger draft as the recipient; a revision counts only when it passes every check the draft passed.</summary>
    private async Task<string> ReviewLedgerAsync(LlmRunRequest request, List<ChatMessage> messages, string rawDraft, string draft,
        TeamsMessage.Ledger ledger, double remaining, CancellationToken stop)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
        budget.CancelAfter(TimeSpan.FromSeconds(remaining));
        var review = request with { TotalSeconds = remaining, FirstTokenSeconds = Math.Min(request.FirstTokenSeconds, remaining) };
        var conversation = new List<ChatMessage>(messages) { new("assistant", rawDraft), new("user", TeamsMessage.LedgerReviewInstruction) };
        try
        {
            var answer = await RequestAsync(review, conversation, 0, false, budget.Token, review: true).ConfigureAwait(false);
            if (answer.Stopped || TeamsMessage.ReadRevision(answer.Text) is not { } parsed) return draft;
            var revised = TeamsMessage.FormatRewrite(request.Content, OutputSanitizer.Clean(request.Content, parsed), request.TeamsHistory, request.Recipient);
            if (TeamsMessage.CheckRewrite(request.Content, revised) != GuardVerdict.Ok || TeamsMessage.CheckLedger(ledger, revised) != GuardVerdict.Ok ||
                TeamsMessage.BorrowsDate(request.Content, revised, request.TeamsHistory, anyChat: true) ||
                TeamsMessage.RepeatsEarlier(request.Content, revised, request.TeamsHistory) ||
                !TeamsMessage.KeepsNumbers(request.Content, draft, revised)) return draft;
            return revised;
        }
        catch (LlmException) { return draft; }
    }

    /// <summary>The long chat messages of a request go to the service chosen for them.</summary>
    private static LlmService ServiceOf(LlmRunRequest r) =>
        r.ChatService is { } chat && r.Profile.LongChat(r.Scene, r.Content) ? chat : r.Service;

    private async Task<AttemptOutcome> RequestAsync(LlmRunRequest r, List<ChatMessage> messages, double temperature, bool streaming, CancellationToken stop,
        bool review = false)
    {
        var service = ServiceOf(r);
        var preset = service.Preset;
        bool json = r.Profile.Proofreads(r.Scene) || r.Profile.Structures(r.Scene, r.Content) || r.Profile.Ledgers(r.Scene, r.Content);
        // The review reads a finished draft; thinking a second time would double the wait.
        bool thinking = !review && r.Profile.Thinks(r.Scene, r.Content);
        double idle = r.IdleSeconds > 0 ? r.IdleSeconds : Math.Max(preset.TimeoutSeconds, 5);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var sw = Stopwatch.StartNew();
        void Rearm() => watchdog.CancelAfter(TimeSpan.FromSeconds(Math.Min(idle, Math.Max(1, r.TotalSeconds - sw.Elapsed.TotalSeconds))));
        var request = new ChatRequest
        {
            Service = service,
            BaseUrl = service.BaseUrl,
            ApiKey = service.ApiKey,
            Model = service.Model,
            Messages = messages,
            Temperature = temperature,
            TopP = r.Profile.TopP,
            MaxTokens = thinking ? Math.Max(r.Profile.MaxTokens, r.Profile.ThinkingMaxTokens) : r.Profile.MaxTokens,
            JsonMode = json,
            RequireCompleteStream = json,
            ResponseByteLimit = json ? Memory.GlossaryBudgetPolicy.ModelResponseBytes : ChatClient.DefaultResponseByteLimit,
            EnableThinking = thinking,
            Thinking = preset.Thinking,
            OllamaNative = preset.OllamaNative,
            // No answer text arrives while the model thinks; its reasoning shows that the stream is alive.
            OnActivity = thinking ? Rearm : null,
        };

        // A thinking model may take a moment before its reasoning starts.
        watchdog.CancelAfter(TimeSpan.FromSeconds(service.Codex != null ? r.TotalSeconds :
            thinking ? Math.Max(r.FirstTokenSeconds, ThinkingFirstSeconds) : r.FirstTokenSeconds));

        var text = new StringBuilder();
        var pending = new StringBuilder();
        bool gotFirst = false, streamed = false, checkedStart = false;
        double firstToken = 0;
        var inputLanguage = LanguageProfile.Of(r.Content).Language;

        try
        {
            await foreach (var piece in Client.StreamAsync(request, watchdog.Token).ConfigureAwait(false))
            {
                if (!gotFirst)
                {
                    gotFirst = true;
                    firstToken = sw.Elapsed.TotalSeconds;
                }
                // Each piece re-arms the timer; a stalled stream is treated as a timeout.
                Rearm();
                text.Append(piece);

                if (!streaming)
                    continue;

                if (!checkedStart)
                {
                    pending.Append(piece);
                    var soFar = pending.ToString().TrimStart();
                    if (soFar.Length < StreamCheckChars && !soFar.Contains('\n'))
                        continue;
                    checkedStart = true;
                    // Nothing has been typed yet: hand the beginning to the output check, which rejects it and retries.
                    if (BadStart(r.Content, inputLanguage, soFar))
                        return new AttemptOutcome(text.ToString(), firstToken, Streamed: false, Stopped: false);
                    r.OnText!(OutputSanitizer.StripLabel(r.Content, soFar));
                    streamed = true;
                }
                else
                {
                    if (inputLanguage == InputLanguage.English && LanguageProfile.Of(piece).CjkChars > 0)
                        break; // stop typing as soon as Chinese shows up in an English dictation
                    r.OnText!(piece);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return new AttemptOutcome(text.ToString(), firstToken, streamed, Stopped: true);
        }
        catch (OperationCanceledException ex)
        {
            if (text.Length == 0)
                throw new LlmException(LlmErrorKind.Timeout, gotFirst ? "stream stalled" : $"no first token within {r.FirstTokenSeconds} s", inner: ex);
            // A partial answer that stalled is not trustworthy as a polished text.
            throw new LlmException(LlmErrorKind.Timeout, "stream stalled", inner: ex);
        }

        if (streaming && !checkedStart && pending.Length > 0)
        {
            var soFar = pending.ToString().TrimStart();
            if (!BadStart(r.Content, inputLanguage, soFar))
            {
                r.OnText!(OutputSanitizer.StripLabel(r.Content, soFar));
                streamed = true;
            }
        }
        return new AttemptOutcome(text.ToString(), firstToken, streamed, Stopped: false);
    }

    private static bool BadStart(string input, InputLanguage language, string start)
    {
        if (PolishGuard.IsMetaText(input, start))
            return true;
        var p = LanguageProfile.Of(start);
        return language switch
        {
            InputLanguage.English => p.CjkChars > 0,
            InputLanguage.Chinese => p.CjkChars == 0 && p.LatinWords >= 3,
            _ => false,
        };
    }
}

public sealed record ServiceTestResult(bool Ok, string Message);

/// <summary>The "测试" button of the settings and the setup wizard: one real dictation through the polishing harness.</summary>
public static class ServiceTest
{
    public const string Sample = "嗯那个我们明天下午三点开个会吧";

    public static async Task<ServiceTestResult> RunAsync(LlmRunner runner, LlmService service, CancellationToken ct = default)
    {
        if (!service.HasKey)
            return new ServiceTestResult(false, "请先填写 API key。");
        var sw = Stopwatch.StartNew();
        var result = await runner.RunAsync(new LlmRunRequest
        {
            Service = service,
            Content = Sample,
            FirstTokenSeconds = 15,
            IdleSeconds = 15,
            TotalSeconds = 30,
        }, ct).ConfigureAwait(false);
        if (result.Error is not null)
            return new ServiceTestResult(false, result.Reason ?? "请求失败");
        if (result.FellBack)
            return new ServiceTestResult(false, $"连上了，但{result.Reason}");
        return new ServiceTestResult(true, $"用时 {sw.Elapsed.TotalSeconds:F1} 秒：“{Sample}” → “{result.Text}”");
    }
}
