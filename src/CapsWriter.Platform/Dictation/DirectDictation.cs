using System.Diagnostics;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Dictation;

internal sealed record DirectContext(string App, SelectionTarget Target, DictationScene Scene, SpeechMode Mode,
    string[] Terms, string Reference, CodexRequest? Edit, string WindowTitle)
{
    public bool Matches(DirectContext other) => App == other.App && Target == other.Target && Scene == other.Scene &&
        WindowTitle == other.WindowTitle && Mode == other.Mode && Reference == other.Reference &&
        Edit == other.Edit && Terms.SequenceEqual(other.Terms);
}

public sealed partial class DictationPipeline
{
    public event Action<string>? RecoveryNotice;
    public Func<SelectionTarget>? CaptureTarget { get; set; }

    private sealed record DirectResult(AsrSessionResult Recognition, string Final, string App, DictationScene Scene,
        SelectionTarget Target, uint? ClipboardSequence, CodexSettings Settings, string? Recovery = null);

    private async Task<SelectedText> ReadSelectionAsync(EditRequest edit)
    {
        try { return await edit.Selection.WaitAsync(_processingCancellation).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"Selection lookup failed: {ex.GetType().Name}");
            return SelectedText.Unknown("无法读取选区");
        }
    }

    internal DirectContext? CandidateContext(AppConfig cfg, SelectedText? selection)
    {
        if (cfg.Llm.ServiceLifetime.IsCancellationRequested) return null;
        // In a terminal the protected lookup often cannot read a selection.
        // The normal path is plain dictation, with no copy or edit request.
        if (selection?.Status == SelectionStatus.Unavailable && selection is not
            { Window: not 0, Scene.Kind: SceneKind.Terminal, Text.Length: 0, PreserveClipboard: false }) return null;
        var context = BuildDirectContext(cfg, selection, true, true);
        if (selection is { Window: not 0 } && !SelectionAccess.SameTarget(new(selection.Window, selection.Control), context.Target))
            return null;
        if (selection?.Scene.App is { Length: > 0 } app && !app.Equals(context.App, StringComparison.OrdinalIgnoreCase))
            return null;
        return selection?.Status == SelectionStatus.Selected && context.Edit == null ? null : context;
    }

    private DirectContext BuildDirectContext(AppConfig cfg, SelectedText? selection, bool combine, bool fast)
    {
        var app = ForegroundAppName();
        var scene = SceneFor(selection?.Scene, app);
        var target = CaptureTarget?.Invoke() ?? default;
        bool edit = selection?.Status == SelectionStatus.Selected;
        bool polish = cfg.Llm.Enabled && !edit;
        var now = DateTimeOffset.Now;
        var recent = RecentFor(scene);
        var chats = Profile.WritesChat(scene) ? _chatHistory.For(scene, now, cfg.Retention.HistoryDays, Profile.RecentTokens, Profile) : null;
        var recipient = ChatContacts.Resolve(cfg.Chat, scene, _chatHistory.UsualAddress(scene, now, cfg.Retention.HistoryDays));
        var terms = CodexSpeech.Spellings(cfg, recipient, chats?.Where(r => r.SameChat).Select(r => r.Text).ToArray() ?? recent);
        string context = polish ? MessageBuilder.ReferenceContext(Profile, recent, scene, chats, recipient) : "";
        CodexRequest? template = null;
        if (combine &&
            selection is { Status: SelectionStatus.Selected, Replaceable: true } &&
            !string.IsNullOrWhiteSpace(selection.Text) && selection.Text.Length <= EditProfile.Default.MaxSelectionChars)
            template = SpokenEditRequest(cfg, selection, fast);
        return new(app, target, scene, polish ? SpeechMode.Polish : SpeechMode.Verbatim, terms, context, template,
            fast ? ForegroundTitle() : "");
    }

    private async Task<DirectResult> HearDirectAsync(RecordingInfo info, AppConfig cfg, SelectedText? selection)
    {
        var audio = info.Direct ?? throw new InvalidOperationException("本次没有可供 Codex 转录的录音");
        uint? sequence = _output.ClipboardSequence;
        bool edit = selection?.Status == SelectionStatus.Selected;
        var input = BuildDirectContext(cfg, selection, audio.CombineEdit &&
            (audio.Fast || info.Seconds < DirectProfile.EditSegmentSeconds), audio.Fast);
        var (app, target, scene, mode, terms, context, template, _) = input;
        audio.EditTemplate = template;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_processingCancellation);
        lock (_gate) _currentStop = stop;
        try
        {
            SpeechText transcript;
            try
            {
                transcript = await audio.RecognizeAsync(_llm.Client.Codex, cfg.Llm.Codex, mode,
                    terms, scene.Kind, context, stop.Token, input).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !edit)
            {
                stop.Token.ThrowIfCancellationRequested();
                Log?.Invoke($"Codex transcription failed ({ex.GetType().Name}), recovering with local ASR.");
                AsrSessionResult restored;
                try
                {
                    restored = await audio.RecoverAsync(stop.Token).ConfigureAwait(false);
                    stop.Token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(restored.Text)) throw new InvalidDataException("没有识别到语音");
                }
                catch (Exception local) when (local is not OperationCanceledException)
                {
                    RecoveryNotice?.Invoke($"{ex.Message}。本机千问也未能恢复原文，{local.Message}");
                    throw;
                }
                return new(restored, restored.Text, app, scene, target, sequence, cfg.Llm.Codex, ex.Message);
            }
            stop.Token.ThrowIfCancellationRequested();
            var result = new AsrSessionResult
            {
                RawText = transcript.Raw, Text = transcript.Raw, AudioSeconds = info.Seconds,
                LatencySeconds = Stopwatch.GetElapsedTime(info.ReleasedAt).TotalSeconds
            };
            var resolved = audio.Resolved ?? cfg.Llm.Codex;
            Log?.Invoke($"Codex {resolved.Model} ({resolved.Effort}), audio={info.Seconds:F2}s, afterRelease={result.LatencySeconds:F2}s");
            return new(result, transcript.Final, app, scene, target, sequence, resolved);
        }
        finally
        {
            lock (_gate) if (_currentStop == stop) _currentStop = null;
        }
    }

    private CodexRequest SpokenEditRequest(AppConfig cfg, SelectedText selection, bool fast)
    {
        string glossary = Glossary.PolishPrompt(cfg.Glossary, "", selection.Text);
        var messages = EditMessages.Build(EditProfile.Default, EditSource.Of(selection.Text).Core, "",
            fast ? "" : glossary, context: ContextForEdit(selection));
        return new(EditInstructions(messages[0].Content),
            fast && glossary.Length > 0 ? messages[1].Content + "\n" + glossary : messages[1].Content);
    }

    internal static string EditInstructions(string system) => system + """

            # 语音指令
            这次 instruction 由录音给出。先逐字听写到 raw，保留原语言、术语、数字、否定、改口和限制，不照抄选区。
            再按 raw 对 selection 做上述文字编辑。只返回一个 JSON 对象，格式为 {"raw":"指令原话","edit":上述完整编辑对象}。
            未听清或没有指令时只返回 {"raw":"","edit":null}。
            """;

    private async Task<LlmOutcome?> DeliverDirectAsync(DirectResult result, FocusGatedOutput output, AppConfig cfg)
    {
        string raw = result.Recognition.Text;
        if (result.Recovery != null)
        {
            _lastOutput = raw;
            return new(raw, raw, false, false, result.Recovery, SampleStatus.ServiceFailed);
        }
        bool polish = cfg.Llm.Enabled;
        var check = !polish ? GuardVerdict.Ok : Profile.WritesChat(result.Scene)
            ? PolishGuard.CheckChat(raw, result.Final) : Reorganizing.Check(raw, result.Final);
        string final = check == GuardVerdict.Ok ? result.Final : raw;
        Log?.Invoke($"Codex dictation checked: scene={result.Scene.Kind}, verdict={check}");
        await output.OutputAsync(final, cfg.Output, result.App, ct: _processingCancellation).ConfigureAwait(false);
        Delivered(final, cfg);
        if (!polish) return null;
        if (check != GuardVerdict.Ok)
            return new(raw, raw, true, false, "成稿未通过核对，已保留逐字稿", SampleStatus.FellBack);
        if (result.Scene.Kind == SceneKind.Chat)
        {
            _chatHistory.Add(final, result.Scene, DateTimeOffset.Now);
            ChatMessageSent?.Invoke();
        }
        else _recent.Add(final, result.Scene.ContextKey);
        return new(raw, final, true, true, null, raw == final ? SampleStatus.Unchanged : SampleStatus.Changed);
    }
}
