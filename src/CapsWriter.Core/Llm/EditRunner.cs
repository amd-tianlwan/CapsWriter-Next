using System.Diagnostics;
using System.Text;

namespace CapsWriter.Core.Llm;

public sealed record EditRunRequest
{
    public EditProfile Profile { get; init; } = EditProfile.Default;
    public required LlmService Service { get; init; }
    /// <summary>The selected text exactly as copied (line endings and surrounding whitespace are kept in the result).</summary>
    public required string Selection { get; init; }
    /// <summary>What was said, after hotwords and rules.</summary>
    public required string Instruction { get; init; }
    /// <summary>An edit proposal received alongside the spoken instruction. It consumes the first attempt.</summary>
    public string? InitialReply { get; init; }
    public string GlossaryPrompt { get; init; } = "";
    public EditContext Context { get; init; } = EditContext.None;
    public double FirstTokenSeconds { get; init; } = 10;
    /// <summary>Longest silence between two streamed pieces; 0 uses the provider timeout.</summary>
    public double IdleSeconds { get; init; }
    public double TotalSeconds { get; init; } = 120;
}

public sealed record EditRunResult
{
    public EditMode Mode { get; init; }
    /// <summary>How the model read the instruction ("把识别错的 VLM 改成 vLLM").</summary>
    public string Task { get; init; } = "";
    /// <summary>What replaces the selection (replace and rewrite), with its surrounding whitespace and line endings.</summary>
    public string Text { get; init; } = "";
    /// <summary>The answer, when the instruction asked a question; for <see cref="EditMode.Keep"/>, why nothing changes.</summary>
    public string Answer { get; init; } = "";
    public IReadOnlyList<AppliedEdit> Applied { get; init; } = [];
    /// <summary>The text differs from the selection.</summary>
    public bool Changed { get; init; }
    /// <summary>Nothing usable came back; the selection must stay as it is.</summary>
    public bool Failed { get; init; }
    public bool Stopped { get; init; }
    /// <summary>Why it failed (shown in the indicator).</summary>
    public string? Reason { get; init; }
    /// <summary>A doubt about a result that is still used ("结果里少了原文的数字：3").</summary>
    public string? Note { get; init; }
    public LlmErrorKind? Error { get; init; }
    public EditVerdict FirstVerdict { get; init; }
    public EditVerdict FinalVerdict { get; init; }
    public string FirstRawOutput { get; init; } = "";
    public string RawOutput { get; init; } = "";
    public int Attempts { get; init; }
    public double FirstTokenSeconds { get; init; }
    public double TotalSeconds { get; init; }
}

/// <summary>The selection with its line endings made "\n" and its surrounding whitespace set aside, which the result gets back.</summary>
public sealed record EditSource(string Core, string Leading, string Trailing, bool Crlf)
{
    public static EditSource Of(string selection)
    {
        var text = selection.Replace("\r\n", "\n");
        int start = 0, end = text.Length;
        while (start < end && char.IsWhiteSpace(text[start]))
            start++;
        while (end > start && char.IsWhiteSpace(text[end - 1]))
            end--;
        return new EditSource(text[start..end], text[..start], text[end..], selection.Contains("\r\n"));
    }

    public string Wrap(string core)
    {
        var text = Leading + core.Replace("\r\n", "\n") + Trailing;
        return Crlf ? text.Replace("\n", "\r\n") : text;
    }
}

/// <summary>
/// Runs one edit instruction: the selection and the instruction go to the model, which answers with replacements, a
/// rewritten text or an answer (JSON); replacements are applied here, so nothing else in the selection changes. The
/// reply is checked (<see cref="EditGuard"/>) and retried once with a note on what was wrong; a reply that is still
/// wrong leaves the selection alone.
/// </summary>
public sealed class EditRunner(ChatClient client)
{
    public ChatClient Client { get; } = client;

    public async Task<EditRunResult> RunAsync(EditRunRequest r, CancellationToken stop = default)
    {
        var total = Stopwatch.StartNew();
        var source = EditSource.Of(r.Selection);
        var intent = EditIntent.Of(r.Instruction);
        EditCheck? first = null;
        string firstRaw = "";
        double firstToken = 0;

        for (int attempt = 1; ; attempt++)
        {
            (string Text, double FirstToken, bool Stopped) reply;
            try
            {
                reply = attempt == 1 && r.InitialReply is { } proposal
                    ? (proposal, 0, stop.IsCancellationRequested)
                    : await AttemptAsync(r, source, intent, first, stop).ConfigureAwait(false);
            }
            catch (LlmException ex)
            {
                return new EditRunResult
                {
                    Failed = true, Reason = ex.UserMessage, Error = ex.Kind, Attempts = attempt,
                    FirstVerdict = first?.Verdict ?? EditVerdict.Ok, FirstRawOutput = firstRaw, TotalSeconds = total.Elapsed.TotalSeconds,
                };
            }
            if (attempt == 1)
                firstToken = reply.FirstToken;
            if (reply.Stopped)
                return new EditRunResult { Stopped = true, Attempts = attempt, RawOutput = reply.Text, TotalSeconds = total.Elapsed.TotalSeconds };

            var check = EditGuard.Check(source.Core, intent, EditReply.Parse(reply.Text));
            if (first is null)
            {
                first = check;
                firstRaw = reply.Text;
            }
            bool canRetry = attempt == 1 && check.Verdict != EditVerdict.Ok && total.Elapsed.TotalSeconds < r.TotalSeconds / 2;
            if (canRetry)
                continue;

            return Assemble(source, check, reply.Text) with
            {
                Attempts = attempt,
                FirstVerdict = first.Verdict,
                FirstRawOutput = firstRaw,
                FirstTokenSeconds = firstToken,
                TotalSeconds = total.Elapsed.TotalSeconds,
            };
        }
    }

    private async Task<(string Text, double FirstToken, bool Stopped)> AttemptAsync(
        EditRunRequest r, EditSource source, EditIntent intent, EditCheck? first, CancellationToken stop)
    {
        var feedback = first == null ? null :
            $"上一次的结果不合格：{EditGuard.Describe(first.Verdict, first.Detail)}。{EditGuard.RetryNote(first.Verdict, intent, source.Core, first.Detail)}";
        var messages = EditMessages.Build(r.Profile, source.Core, r.Instruction, r.GlossaryPrompt, feedback, r.Context);
        var start = Stopwatch.StartNew();
        try { return await RequestAsync(r, messages, source.Core, stop).ConfigureAwait(false); }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.Network && start.Elapsed.TotalSeconds < 1.5)
        {
            return await RequestAsync(r, messages, source.Core, stop).ConfigureAwait(false);
        }
    }

    /// <summary>What one reply would do to the selection if it were the last attempt (the evaluation reads rejected first attempts with it).</summary>
    public static EditRunResult Interpret(string selection, string instruction, string raw)
    {
        var source = EditSource.Of(selection);
        return Assemble(source, EditGuard.Check(source.Core, EditIntent.Of(instruction), EditReply.Parse(raw)), raw);
    }

    private static EditRunResult Assemble(EditSource source, EditCheck check, string raw)
    {
        var result = new EditRunResult { Task = check.Reply.Task.Trim(), FinalVerdict = check.Verdict, RawOutput = raw, Attempts = 1 };
        if (EditGuard.IsFailure(check.Verdict, check.Applied.Count))
            return result with { Failed = true, Mode = check.Reply.Mode, Reason = EditGuard.Describe(check.Verdict, check.Detail) };
        if (check.Reply.Mode is EditMode.Answer or EditMode.Keep)
            return result with { Mode = check.Reply.Mode, Answer = check.Text };
        return result with
        {
            Mode = check.Reply.Mode,
            Text = source.Wrap(check.Text),
            Applied = check.Applied,
            Changed = check.Text != source.Core,
            Note = check.Verdict is EditVerdict.Ok or EditVerdict.Unchanged ? null : EditGuard.Describe(check.Verdict, check.Detail),
        };
    }

    private async Task<(string Text, double FirstToken, bool Stopped)> RequestAsync(EditRunRequest r, List<ChatMessage> messages, string selection,
        CancellationToken stop)
    {
        var preset = r.Service.Preset;
        var request = new ChatRequest
        {
            Service = r.Service,
            BaseUrl = r.Service.BaseUrl,
            ApiKey = r.Service.ApiKey,
            Model = r.Service.Model,
            Messages = messages,
            Temperature = r.Profile.Temperature,
            MaxTokens = EditProfile.MaxTokensFor(selection),
            EnableThinking = false,
            Thinking = preset.Thinking,
            OllamaNative = preset.OllamaNative,
            JsonMode = true,
        };

        double idle = r.IdleSeconds > 0 ? r.IdleSeconds : Math.Max(preset.TimeoutSeconds, 5);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(stop);
        watchdog.CancelAfter(TimeSpan.FromSeconds(r.Service.Codex != null ? r.TotalSeconds : r.FirstTokenSeconds));
        var sw = Stopwatch.StartNew();
        var text = new StringBuilder();
        double firstToken = 0;
        try
        {
            await foreach (var piece in Client.StreamAsync(request, watchdog.Token).ConfigureAwait(false))
            {
                if (text.Length == 0)
                    firstToken = sw.Elapsed.TotalSeconds;
                watchdog.CancelAfter(TimeSpan.FromSeconds(Math.Min(idle, Math.Max(1, r.TotalSeconds - sw.Elapsed.TotalSeconds))));
                text.Append(piece);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return (text.ToString(), firstToken, true);
        }
        catch (OperationCanceledException ex)
        {
            throw new LlmException(LlmErrorKind.Timeout, text.Length == 0 ? $"no first token within {r.FirstTokenSeconds} s" : "stream stalled", inner: ex);
        }
        return (text.ToString(), firstToken, false);
    }
}
