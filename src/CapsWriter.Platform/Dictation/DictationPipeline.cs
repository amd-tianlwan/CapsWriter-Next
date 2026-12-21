using System.Diagnostics;
using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Logging;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Output;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Llm;
using CapsWriter.Platform.Net;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Dictation;

public enum DictationStage
{
    Recording,
    Recognizing,
    Polishing,
    /// <summary>An edit instruction is being carried out on the selected text.</summary>
    Editing,
    Done,
    Cancelled,
    Failed,
}

/// <summary>Progress of one dictation, for the indicator; <paramref name="Copied"/>: the result went to the clipboard instead.</summary>
public sealed record DictationUpdate(DictationStage Stage, string Text = "", string Detail = "", bool Copied = false)
{
    /// <summary>The recording this update belongs to; older results must not replace a newer recording's indicator.</summary>
    public long RecordingId { get; init; }

    /// <summary>
    /// Set for an edit of the selected text: what the indicator shows (the replacements "VLM → vLLM", the rewritten text,
    /// the answer, or why nothing changed); <see cref="Text"/> is then what the copy button copies.
    /// </summary>
    public string? Display { get; init; }

    /// <summary>The text answers a question about the selected text (shown in full in a notification).</summary>
    public bool Answer { get; init; }

    /// <summary>
    /// The result was pasted where the focus is although nothing showed that it takes text; <see cref="Detail"/> says
    /// how to get it if it did not arrive.
    /// </summary>
    public bool Unconfirmed { get; init; }
}

/// <summary>
/// Everything after a recording ends, one dictation at a time (results always come out in order): recognition,
/// hotwords and rules, polishing, output into the focused window, then the recording, diary, LLM log and dictation
/// history (old ResultProcessor + LLMHandler). A local recording with selected text is an instruction; without a selection, or when the selection cannot be read, it dictates.
/// </summary>
public sealed partial class DictationPipeline : IDisposable
{
    private readonly ConfigStore _config;
    private readonly TextProcessor _processor;
    private readonly ITextOutput _output;
    private readonly LlmRunner _llm;
    private readonly EditRunner _editor;
    private readonly DictationHistory _history;
    private readonly DiaryWriter _diary;
    private readonly string _baseDir;
    private readonly SemaphoreSlim _sequential = new(1, 1);
    private readonly RecentResults _recent;
    private readonly TeamsHistory _chatHistory = new();
    private readonly Lock _gate = new();
    private CancellationTokenSource? _currentStop;
    private long _currentRecordingId;
    private long? _directReleasedAt;
    private string _lastOutput = "";
    private string? _primedKey;
    private CancellationToken _processingCancellation;
    private CancellationTokenSource _pendingCancellation = new();

    /// <summary>Executable name of the window that receives the output.</summary>
    public Func<string> ForegroundAppName { get; set; } = ForegroundApp.ProcessName;

    /// <summary>Title of that window, for the scene of recordings that did not capture one when they started.</summary>
    public Func<string> ForegroundTitle { get; set; } = ForegroundApp.WindowTitle;

    /// <summary>Whether the focus takes text (<see cref="FocusProbe.Probe"/> in the app); without it, results are typed.</summary>
    public Func<FocusResult>? ProbeFocus { get; set; }

    /// <summary>A result recognized this long after its recording ended is copied instead of typed.</summary>
    public const double LateSeconds = 30;

    private static readonly FocusResult LateFocus = new(FocusKind.NoTextField, "识别完成时已经过了很久", new FocusFacts());

    /// <summary>What the indicator says after pasting where nothing showed a text field.</summary>
    public const string UnconfirmedNote = "没确认到输入框；没进去就按 Ctrl+V 或点复制";
    public const string UnconfirmedNoteClipboardKept = "没确认到输入框；没进去就点复制";

    /// <summary>Stage changes for the indicator (raised on worker threads).</summary>
    public event Action<DictationUpdate>? Updated;

    /// <summary>Errors worth showing to the user (bad API key, unreachable service...).</summary>
    public event Action<string>? Notify;

    /// <summary>A successfully applied correction is ready for background vocabulary learning.</summary>
    public event Action? CorrectionRecorded;

    /// <summary>A polished chat message went out: the relation of its chat may be due for another look.</summary>
    public event Action? ChatMessageSent;

    public Action<string>? Log { get; set; }

    /// <summary>The most recent nonempty result, available for copying again from the tray.</summary>
    public string LastOutput => _lastOutput;
    public bool Processing => _sequential.CurrentCount == 0;

    public PolishProfile Profile { get; }
    public DictationSamples Samples { get; }
    private static long _syntheticId;
    private static readonly string BehaviorVersion = typeof(PolishProfile).Assembly.GetName().Version!.ToString(3);

    public DictationPipeline(ConfigStore config, TextProcessor processor, ITextOutput output, LlmRunner llm,
        DictationHistory history, string baseDir, PolishProfile? profile = null)
    {
        _config = config;
        _processor = processor;
        _output = output;
        _llm = llm;
        _editor = new EditRunner(llm.Client);
        _history = history;
        _baseDir = baseDir;
        Samples = new(baseDir);
        _diary = new DiaryWriter(baseDir);
        Profile = profile ?? PolishProfile.Default;
        _recent = new RecentResults(Profile);
        PreloadHistory();
    }

    /// <summary>
    /// Loads recent dictations as polishing context so it keeps the topic after a restart. Results in a different
    /// language than what was said (translated by an older version) are skipped: they would teach the model to translate.
    /// </summary>
    private void PreloadHistory()
    {
        var cfg = _config.Current;
        if (cfg.Llm.HistoryPreload <= 0)
            return;
        try
        {
            static DictationScene SceneOf(HistoryItem i) => DictationScene.FromRecord(i.Scene, i.App, i.Title, i.Surface, i.ChatKey);
            var items = _history.Load(limit: cfg.Llm.HistoryPreload, polishedOnly: true, filter: i => SceneOf(i).Kind != SceneKind.Chat);
            int skipped = 0;
            foreach (var item in items)
            {
                if (PolishGuard.Check(item.Asr, item.Output) == GuardVerdict.Ok)
                    _recent.Add(item.Output, SceneOf(item).ContextKey, RecordedTime(item.Time));
                else
                    skipped++;
            }
            if (items.Count > 0)
                Log?.Invoke($"Loaded {items.Count - skipped} recent dictations as polishing context" + (skipped > 0 ? $" (skipped {skipped} that failed the output check)" : ""));
            // The messages of one chat are found among those of the whole service, so a rewrite profile loads all it keeps.
            int perPlatform = Profile.TeamsRewrite ? TeamsHistory.Stored : Math.Min(cfg.Llm.HistoryPreload, PolishProfile.TeamsHistoryItems);
            var chats = _history.Load(polishedOnly: true, filter: i => i.Source is null && SceneOf(i).ChatPlatform != null &&
                PolishGuard.CheckTeams(i.Asr, i.Output) == GuardVerdict.Ok);
            foreach (var platform in chats.Select(i => (Row: i, Scene: SceneOf(i))).GroupBy(i => i.Scene.ChatPlatform))
                foreach (var item in platform.TakeLast(perPlatform))
                    _chatHistory.Add(item.Row.Output, item.Scene, RecordedTime(item.Row.Time));
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Loading dictation history failed: {ex.Message}");
        }
    }

    /// <summary>When a history entry was said; an unreadable time counts as long ago, so it never serves as context.</summary>
    private static DateTimeOffset RecordedTime(string time) =>
        DateTime.TryParseExact(time, "yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeLocal, out var local) ? new DateTimeOffset(local) : DateTimeOffset.MinValue;

    /// <summary>The latest polished results of any window (tests and diagnostics).</summary>
    public IReadOnlyList<string> RecentResults => _recent.Snapshot();

    /// <summary>What a polishing request in this scene gets as "最近的输入".</summary>
    public IReadOnlyList<string> RecentFor(DictationScene scene) =>
        Profile.RecentFromSameWindow ? _recent.For(scene, DateTimeOffset.Now) : _recent.Snapshot();

    public void ClearHistory()
    {
        _recent.Clear();
        _chatHistory.Clear();
    }

    /// <summary>The stop key: interrupts the LLM request in progress.</summary>
    public void Stop()
    {
        lock (_gate)
            _currentStop?.Cancel();
    }

    /// <summary>Called when a recording ends; processing runs in the background, in recording order.</summary>
    public void Enqueue(RecordingInfo info) => _ = ProcessAsync(info);

    /// <summary>Processes one recording; completes when its output, recording and logs are written.</summary>
    public async Task ProcessAsync(RecordingInfo info, CancellationToken cancellation = default)
    {
        using var direct = info.Direct;
        var snapshot = info.Snapshot ?? _config.Current;
        info = info with { Snapshot = snapshot };
        CancellationTokenSource pending;
        lock (_gate)
            pending = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _pendingCancellation.Token, snapshot.Llm.ServiceLifetime);
        using var pendingLease = pending;
        cancellation = pending.Token;
        using var recordingCancellation = info.CancelRecognition is not null || info.Edit is not null
            ? cancellation.Register(() =>
            {
                info.Edit?.Abandon();
                info.CancelRecognition?.Invoke();
            }) : default;
        try { await _sequential.WaitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            info.Audio?.Discard();
            if (snapshot.Llm.ServiceLifetime.IsCancellationRequested)
            {
                Updated?.Invoke(new DictationUpdate(DictationStage.Cancelled) { RecordingId = info.RecordingId });
                return;
            }
            throw;
        }
        _currentRecordingId = info.RecordingId;
        _directReleasedAt = info.Direct == null ? null : info.ReleasedAt;
        _processingCancellation = cancellation;
        try
        {
            await ProcessCoreAsync(info).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Publish(new DictationUpdate(DictationStage.Cancelled));
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Dictation failed: recording={_currentRecordingId}; {ex}");
            Publish(new DictationUpdate(DictationStage.Failed, Detail: ex.Message));
        }
        finally
        {
            if (cancellation.IsCancellationRequested) info.Audio?.Discard();
            _processingCancellation = default;
            _directReleasedAt = null;
            _sequential.Release();
            if (direct != null)
                Log?.Invoke($"Codex pipeline finished: recording={info.RecordingId}, releaseMs={Stopwatch.GetElapsedTime(info.ReleasedAt).TotalMilliseconds:F0}");
        }
    }

    /// <summary>Waits until all recordings already submitted have finished processing.</summary>
    public async Task WaitForIdleAsync(CancellationToken cancellation = default)
    {
        await _sequential.WaitAsync(cancellation).ConfigureAwait(false);
        _sequential.Release();
    }

    /// <summary>Revokes recordings already submitted, then waits for their output and log work to stop.</summary>
    public async Task CancelPendingAsync(CancellationToken cancellation = default)
    {
        CancellationTokenSource pending;
        lock (_gate)
        {
            pending = _pendingCancellation;
            _pendingCancellation = new();
        }
        pending.Cancel();
        try { await WaitForIdleAsync(cancellation).ConfigureAwait(false); }
        finally { pending.Dispose(); }
    }

    private void Publish(DictationUpdate update)
    {
        if (_directReleasedAt is { } released)
            Log?.Invoke($"Codex stage: recording={_currentRecordingId}, stage={update.Stage}, releaseMs={Stopwatch.GetElapsedTime(released).TotalMilliseconds:F0}");
        Log?.Invoke($"Dictation state: recording={_currentRecordingId}, stage={update.Stage}, chars={update.Text.Length}, copied={update.Copied}");
        Updated?.Invoke(update with { RecordingId = _currentRecordingId });
    }

    private async Task ProcessCoreAsync(RecordingInfo info)
    {
        Publish(new DictationUpdate(DictationStage.Recognizing));
        var cfg = info.Snapshot!;
        DirectResult? direct = null;
        SelectedText? knownSelection = null;
        AsrSessionResult recognized;
        try
        {
            if (cfg.Llm.UseCodex)
            {
                if (info.Edit != null) knownSelection = await ReadSelectionAsync(info.Edit).ConfigureAwait(false);
                direct = await HearDirectAsync(info, cfg, knownSelection).ConfigureAwait(false);
                recognized = direct.Recognition;
            }
            else recognized = await info.Recognition.WaitAsync(_processingCancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            info.Audio?.Discard();
            Publish(new DictationUpdate(DictationStage.Cancelled));
            return;
        }
        catch (Exception ex)
        {
            Publish(new DictationUpdate(DictationStage.Failed, Detail: "识别失败：" + ex.Message));
            await ArchiveEmptyAsync(info, null, SampleStatus.RecognitionFailed, ex.Message).ConfigureAwait(false);
            return;
        }

        _processingCancellation.ThrowIfCancellationRequested();
        var text = recognized.Text;
        Log?.Invoke($"Recognized recording={info.RecordingId}, audio={recognized.AudioSeconds:F2}s, afterRelease={recognized.LatencySeconds:F2}s: {text}");
        if (direct == null && Glossary.IsContextEcho(text, Glossary.AsrContext(cfg)))
        {
            Log?.Invoke($"Dropped a result that only repeats the recognition hint: {text}");
            text = "";
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            // Selection notes and the previous result are never substitutes for speech.
            await ArchiveEmptyAsync(info, recognized.Text, SampleStatus.NoSpeech, null).ConfigureAwait(false);
            Log?.Invoke($"No speech content: recording={info.RecordingId}; skipping editing, output and clipboard");
            Publish(new DictationUpdate(DictationStage.Done) { Display = "没有识别到语音" });
            return;
        }
        bool keepClipboard = false;
        DictationScene? startScene = null;
        if (info.Edit is { } edit)
        {
            SelectedText selection;
            try { selection = knownSelection ?? await ReadSelectionAsync(edit).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                info.Audio?.Discard();
                Publish(new DictationUpdate(DictationStage.Cancelled));
                return;
            }
            if (selection.Status == SelectionStatus.Selected)
            {
                await EditAsync(info, text, edit, cfg, direct?.Settings).ConfigureAwait(false);
                return;
            }
            if (selection.Status == SelectionStatus.Unavailable)
            {
                // Dictated like any other recording; a copy the user made while speaking stays on the clipboard.
                Log?.Invoke($"Selection unavailable ({selection.Note}); dictating: recording={info.RecordingId}");
                keepClipboard = selection.PreserveClipboard;
            }
            startScene = selection.Scene;
        }

        var app = direct?.App ?? ForegroundAppName();
        var scene = direct?.Scene ?? SceneFor(startScene, app);
        // The model was not ready (still downloading or loading): by now the focus is wherever the user went since.
        bool late = recognized.LatencySeconds > LateSeconds;
        if (late)
            Log?.Invoke($"Recognized {recognized.LatencySeconds:F0}s after the recording ended; copying the result instead of typing it");
        bool moved = direct is { Target.Window: not 0 } && CaptureTarget != null &&
            !SelectionAccess.SameTarget(direct.Target, CaptureTarget());
        var blocked = direct?.Recovery != null ? new FocusResult(FocusKind.NoTextField, "千问已恢复原文", new FocusFacts()) :
            moved ? new FocusResult(FocusKind.NoTextField, "输入位置变了", new FocusFacts()) : late ? LateFocus : null;
        var output = new FocusGatedOutput(_output, blocked != null ? () => Task.FromResult(blocked) : CheckFocusAsync, expectedApp: app,
            copyOnly: blocked != null, keepClipboard: keepClipboard, restoreClipboard: cfg.Output.RestoreClipboard)
        {
            Log = message => Log?.Invoke($"{message}, recording={info.RecordingId}"),
        };
        var processed = direct == null ? _processor.ProcessDictation(text, cfg, app) : new ProcessedDictation(text, [], []);
        var rawStripped = direct == null ? TextProcessor.StripTrailing(recognized.Text, cfg.Output, app) : text;
        text = processed.Text;
        foreach (var m in processed.Replaced)
            Log?.Invoke($"Hotword {m.Original} -> {m.Hotword} ({m.Score:F2})");

        LlmOutcome? llm = null;
        try
        {
            if (direct != null)
                llm = await DeliverDirectAsync(direct, output, cfg).ConfigureAwait(false);
            else if (cfg.Llm.Enabled)
            {
                llm = await PolishAsync(output, text, processed.Similar.Select(s => s.Hotword).ToList(), app, scene, cfg).ConfigureAwait(false);
            }
            else
            {
                await output.OutputAsync(text, cfg.Output, app, ct: _processingCancellation).ConfigureAwait(false);
                Delivered(text, cfg);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string? path = await SaveFailedAudioAsync(info, text).ConfigureAwait(false);
            SaveSample(NewSample(info, app, recognized.Text, text, "", SampleStatus.DeliveryFailed) with
            {
                DecoderText = recognized.RawText != recognized.Text ? recognized.RawText : null,
                Scene = scene.Label, AudioName = Path.GetFileName(path), Detail = ex.Message
            });
            throw;
        }

        var final = llm?.Output ?? text;
        // Streamed pieces were held back from an unconfirmed focus; a stopped result is not pasted there.
        if (output.AwaitingUnconfirmedPaste && llm is not { Stopped: true })
            await output.PasteUnconfirmedAsync(final, _processingCancellation).ConfigureAwait(false);
        var focus = await output.Focus.ConfigureAwait(false);
        bool notDelivered = direct?.Recovery != null || output.KnownBlocked || output.AwaitingUnconfirmedPaste;
        if (output.Unconfirmed)
            Log?.Invoke($"Pasted without a confirmed text field ({focus}); result left on the clipboard: {output.ResultOnClipboard}");
        bool copied = false;
        if (notDelivered && final.Length > 0 && !output.PreserveClipboard)
        {
            try
            {
                Log?.Invoke($"Clipboard result: recording={info.RecordingId}, source=focus-fallback, chars={final.Length}");
                copied = await _output.CopyIfUnchangedAsync(final, direct?.ClipboardSequence, _processingCancellation).ConfigureAwait(false);
                Log?.Invoke($"The result cannot go to the focus ({focus}), copied={copied}");
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                // The indicator then shows the result with its copy button, so the user can copy it again.
                Log?.Invoke($"The result cannot go to the focus, and copying failed: {ex.Message}");
            }
        }
        string detail = notDelivered ? focus.Reason
            : output.Unconfirmed ? (output.ResultOnClipboard ? UnconfirmedNote : UnconfirmedNoteClipboardKept)
            : llm?.Reason ?? "";
        if (direct?.Recovery is { } reason)
        {
            detail = copied ? "已用本机千问恢复原文并复制到剪贴板" : "已用本机千问恢复原文，剪贴板已变化或被占用，请点复制";
            RecoveryNotice?.Invoke($"{reason}。{detail}。");
        }
        Publish(new DictationUpdate(DictationStage.Done, final, detail, copied) { Unconfirmed = output.Unconfirmed });

        // Finish legacy import before a compatibility history row can be mistaken for an old sample.
        PrepareSamples();
        // Every output goes into the history (the 语音记录 page); polishing context and learning use the polished ones.
        _history.Record(llm?.Input ?? text, final, rawStripped, app, polished: llm is { Polished: true }, recordingId: info.RecordingId,
            scene: SceneName(scene), title: RecordedTitle(scene), surface: scene.ChatPlatform ?? "", chatKey: scene.ChatConversation);

        string? audioPath = null, logScene = null;
        bool wroteDiary = false;
        if (cfg.General.SaveAudio)
        {
            if (info.Audio is { } audio)
                audioPath = await audio.SaveAsync(text, cfg.General.AudioNameLength).ConfigureAwait(false);
            try
            {
                _diary.Write(text, info.Start, audioPath);
                wroteDiary = true;
            }
            catch (IOException ex)
            {
                Log?.Invoke($"Writing the diary failed: {ex.Message}");
            }
        }
        else
        {
            info.Audio?.Discard();
        }

        if (llm is { Processed: true })
        {
            try
            {
                LlmLog.Write(_baseDir, llm.Input, llm.Output, "默认", info.Start, audioPath, scene.LogLine);
                logScene = scene.LogLine;
            }
            catch (IOException ex)
            {
                Log?.Invoke($"Writing the LLM log failed: {ex.Message}");
            }
        }
        var status = llm?.Status ?? (cfg.Llm.Enabled ? SampleStatus.Skipped : SampleStatus.Disabled);
        SaveSample(NewSample(info, app, recognized.Text, llm?.Input ?? text, final, status) with
        {
            DecoderText = recognized.RawText != recognized.Text ? recognized.RawText : null,
            Scene = scene.Label, Detail = llm?.Reason, AudioName = Path.GetFileName(audioPath), Diary = wroteDiary, LogScene = logScene
        });
    }

    private async Task ArchiveEmptyAsync(RecordingInfo info, string? raw, SampleStatus status, string? detail)
    {
        bool ordinary = info.Edit == null || info.Edit.Selection.IsCompletedSuccessfully && info.Edit.Selection.Result.Status != SelectionStatus.Selected;
        info.Edit?.Abandon();
        if (!ordinary)
        {
            if (status == SampleStatus.RecognitionFailed) await SaveFailedAudioAsync(info, "").ConfigureAwait(false);
            else info.Audio?.Discard();
            return;
        }
        var path = await SaveFailedAudioAsync(info, "").ConfigureAwait(false);
        SaveSample(NewSample(info, ForegroundAppName(), raw, "", "", status) with { AudioName = Path.GetFileName(path), Detail = detail });
    }

    private Task<string?> SaveFailedAudioAsync(RecordingInfo info, string text)
    {
        var settings = _config.Current.General;
        if (settings.SaveAudio && info.Audio is { } audio) return audio.SaveAsync(text, settings.AudioNameLength);
        info.Audio?.Discard();
        return Task.FromResult<string?>(null);
    }

    private DictationSample NewSample(RecordingInfo info, string app, string? raw, string input, string final, SampleStatus status) =>
        new(new DateTimeOffset(info.Start), _history.Device, FileLog.SessionId,
            info.RecordingId != 0 ? info.RecordingId : Interlocked.Decrement(ref _syntheticId),
            app, BehaviorVersion, raw, input, final, status);

    public bool PrepareSamples()
    {
        try { Samples.Initialize(); return true; }
        catch (Exception ex) { Log?.Invoke($"Preparing dictation samples failed: {ex.Message}"); return false; }
    }

    private void SaveSample(DictationSample sample)
    {
        try { Samples.Record(sample); }
        catch (Exception ex) { Log?.Invoke($"Archiving dictation sample {sample.Id} failed: {ex.Message}"); }
    }

    /// <summary>
    /// An edit instruction: what was said (after hotwords and rules) is carried out on the selection read when the
    /// recording started. A change replaces the selection where it is still selected and is copied otherwise; an answer
    /// is copied; nothing is touched when the instruction did not fit. History and the LLM log get it, the diary does not.
    /// </summary>
    private EditContext ContextForEdit(SelectedText selection) =>
        new(selection.Scene, RecentFor(selection.Scene).TakeLast(EditRecentItems).ToList(), PreviousEditsOf(selection));

    private async Task EditAsync(RecordingInfo info, string spoken, EditRequest edit, AppConfig cfg, CodexSettings? direct)
    {
        SelectedText selection;
        try
        {
            selection = await edit.Selection.WaitAsync(_processingCancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            info.Audio?.Discard();
            Publish(new DictationUpdate(DictationStage.Cancelled));
            return;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            selection = SelectedText.None("剪贴板被别的程序占用，读不到选中的文字");
            Log?.Invoke($"Reading the selection failed: {ex.Message}");
        }

        var instruction = direct != null ? spoken.Trim() : _processor.ProcessDictation(spoken, cfg, selection.App).Text.Trim();
        Log?.Invoke($"Edit instruction \"{instruction}\" for {selection.Text.Length} selected chars in {selection.App}" +
                    (selection.Note.Length > 0 ? $" ({selection.Note})" : ""));
        var service = LlmService.From(cfg.Llm);
        if (direct != null)
            service = service with { Model = direct.Model, Codex = direct, CodexSession = info.Direct?.EditSession };
        string? problem = instruction.Length == 0 ? "没有听到修改要求"
            : selection.Text.Trim().Length == 0 ? (selection.Note.Length > 0 ? selection.Note : $"没有选中文字：先选中要修改的文字，再按语音快捷键说要怎么改")
            : selection.Text.Length > EditProfile.Default.MaxSelectionChars ? $"选中的文字太长（{selection.Text.Length} 字），请分段修改"
            : !service.HasKey ? "修改选中的文字需要 AI 服务，请在设置里填写 API key"
            : null;
        if (problem is not null)
        {
            if (!service.HasKey && instruction.Length > 0)
                Notify?.Invoke("修改选中的文字需要 AI 服务：请在设置的“AI 润色”里选好服务并填写 API key。");
            info.Audio?.Discard();
            Publish(new DictationUpdate(DictationStage.Failed, instruction, problem));
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_processingCancellation);
        lock (_gate)
            _currentStop = stop;
        EditRunResult result;
        try
        {
            Publish(new DictationUpdate(DictationStage.Editing, instruction));
            var context = ContextForEdit(selection);
            if (context.Previous.Count > 0)
                Log?.Invoke($"Edit follows {context.Previous.Count} edit(s) of the same text: {string.Join("; ", context.Previous.Select(p => p.Task))}");
            var proposal = info.Direct?.ProposedEdit;
            result = await _editor.RunAsync(new EditRunRequest
            {
                Service = service,
                Selection = selection.Text,
                Instruction = instruction,
                InitialReply = proposal,
                GlossaryPrompt = Glossary.PolishPrompt(cfg.Glossary, instruction, selection.Text),
                Context = context,
                FirstTokenSeconds = Math.Max(cfg.Llm.FirstTokenSeconds * 2, 10),
                TotalSeconds = cfg.Llm.TimeoutSeconds > 0 ? Math.Max(cfg.Llm.TimeoutSeconds, 60) : 120,
            }, stop.Token).ConfigureAwait(false);
            if (direct != null)
                Log?.Invoke($"Codex edit checked: combined={proposal != null && result.Attempts == 1}, attempts={result.Attempts}, releaseMs={Stopwatch.GetElapsedTime(info.ReleasedAt).TotalMilliseconds:F0}");
        }
        finally
        {
            lock (_gate)
            {
                if (_currentStop == stop)
                    _currentStop = null;
            }
        }

        if (result.Stopped)
        {
            info.Audio?.Discard();
            Publish(new DictationUpdate(DictationStage.Cancelled));
            return;
        }
        if (result.Failed)
        {
            Log?.Invoke($"Edit failed after {result.Attempts} attempts: {result.Reason} (output: {result.RawOutput})");
            if (IsConfigurationError(result.Error))
                Notify?.Invoke($"修改：{result.Reason}");
            info.Audio?.Discard();
            Publish(new DictationUpdate(DictationStage.Failed, instruction, "没有修改：" + result.Reason));
            return;
        }
        Log?.Invoke($"Edited ({result.Mode}, {result.Task}) in {result.TotalSeconds:F2}s, attempts {result.Attempts}" +
                    (result.Note is null ? "" : $", note: {result.Note}"));

        string output;
        EditCorrection? correction = null;
        DictationUpdate update;
        if (result.Mode == EditMode.Answer)
        {
            output = result.Answer;
            _lastOutput = output;
            update = new DictationUpdate(DictationStage.Done, output, "回答", await CopyQuietlyAsync(output, "edit-answer").ConfigureAwait(false)) { Answer = true, Display = output };
        }
        else if (result.Mode == EditMode.Keep || !result.Changed)
        {
            output = "";
            update = new DictationUpdate(DictationStage.Done, Detail: "没有修改") { Display = result.Answer.Length > 0 ? result.Answer : "没有需要修改的地方" };
        }
        else
        {
            output = result.Text;
            _lastOutput = output;
            var summary = result.Mode == EditMode.Replace && result.Applied.Count > 0
                ? string.Join("，", result.Applied.Select(a => $"{a.Find} → {a.Replace}" + (a.Count > 1 ? $" ×{a.Count}" : "")))
                : output;
            var outcome = await ReplaceQuietlyAsync(selection, output, cfg).ConfigureAwait(false);
            if (outcome == ReplaceOutcome.Replaced)
            {
                correction = EditCorrection.From(instruction, result);
                update = new DictationUpdate(DictationStage.Done, output, result.Note ?? "已修改") { Display = summary };
                RememberEdit(selection, output, new PreviousEdit(instruction, result.Task,
                    result.Mode == EditMode.Replace && result.Applied.Count > 0 ? string.Join("，", result.Applied.Select(a => $"{a.Find} → {a.Replace}")) : "改写了全文"));
            }
            else
            {
                var why = outcome switch
                {
                    ReplaceOutcome.WindowChanged => "窗口切换了",
                    ReplaceOutcome.SelectionChanged => "选中的文字变了",
                    ReplaceOutcome.ClipboardChanged => "剪贴板内容变了，请用复制按钮取回结果",
                    null => "剪贴板被占用",
                    _ => selection.Note.StartsWith("终端", StringComparison.Ordinal) ? "终端里不能直接修改" : "这里不能直接修改",
                };
                Log?.Invoke($"Edit result not pasted ({outcome?.ToString() ?? "clipboard busy"}), copying it");
                update = new DictationUpdate(DictationStage.Done, output, why,
                    outcome != ReplaceOutcome.ClipboardChanged && await CopyQuietlyAsync(output, "edit-result-fallback").ConfigureAwait(false)) { Display = summary };
            }
        }
        Publish(update);

        if (output.Length > 0)
            _history.Record(instruction, output, app: selection.App, polished: false, source: selection.Text, recordingId: info.RecordingId, correction: correction,
                scene: SceneName(selection.Scene), title: RecordedTitle(selection.Scene));
        if (correction is not null) CorrectionRecorded?.Invoke();
        string? audioPath = null;
        if (cfg.General.SaveAudio && info.Audio is { } audio)
            audioPath = await audio.SaveAsync(instruction, cfg.General.AudioNameLength).ConfigureAwait(false);
        else
            info.Audio?.Discard();
        try
        {
            LlmLog.Write(_baseDir, $"{instruction}\n\n选中的文字：\n{selection.Text}", output.Length > 0 ? output : update.Display ?? "", "修改", info.Start, audioPath,
                selection.Scene.LogLine);
        }
        catch (IOException ex)
        {
            Log?.Invoke($"Writing the LLM log failed: {ex.Message}");
        }
    }

    /// <summary>Recent results of the window that an edit instruction gets to understand names and terms.</summary>
    private const int EditRecentItems = 3;

    /// <summary>An instruction this soon after an edit of the same text may be correcting it.</summary>
    private static readonly TimeSpan EditFollowUp = TimeSpan.FromMinutes(3);

    private sealed record DoneEdit(nint Window, DateTimeOffset Time, string Result, PreviousEdit Edit);

    /// <summary>Edits that replaced a selection lately; only touched by the one dictation in progress.</summary>
    private readonly List<DoneEdit> _edits = [];

    private void RememberEdit(SelectedText selection, string result, PreviousEdit edit)
    {
        var now = DateTimeOffset.Now;
        lock (_gate)
        {
            _edits.RemoveAll(e => now - e.Time > EditFollowUp);
            _edits.Add(new DoneEdit(selection.Window, now, result, edit));
            if (_edits.Count > 5)
                _edits.RemoveAt(0);
        }
    }

    /// <summary>The latest edits in this window whose result is the selected text, or part of it, or contains it; oldest first.</summary>
    private IReadOnlyList<PreviousEdit> PreviousEditsOf(SelectedText selection)
    {
        var now = DateTimeOffset.Now;
        var text = Plain(selection.Text);
        if (text.Length == 0)
            return [];
        lock (_gate)
            return _edits.Where(e => e.Window == selection.Window && now - e.Time <= EditFollowUp)
                .Where(e => Plain(e.Result) is { Length: > 0 } result && (result.Contains(text, StringComparison.Ordinal) || text.Contains(result, StringComparison.Ordinal)))
                .TakeLast(2).Select(e => e.Edit).ToList();

        static string Plain(string value) => value.Replace("\r\n", "\n").Trim();
    }

    private async Task<bool> CopyQuietlyAsync(string text, string source)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        try
        {
            Log?.Invoke($"Clipboard result: recording={_currentRecordingId}, source={source}, chars={text.Length}");
            await _output.CopyAsync(text, _processingCancellation).ConfigureAwait(false);
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Log?.Invoke($"Copying the edit result failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Null when the clipboard was busy (the result is then copied, which may still work a moment later).</summary>
    private async Task<ReplaceOutcome?> ReplaceQuietlyAsync(SelectedText selection, string text, AppConfig cfg)
    {
        try
        {
            return await _output.ReplaceSelectionAsync(selection, text, cfg.Output.RestoreClipboard, _processingCancellation).ConfigureAwait(false);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Log?.Invoke($"Replacing the selection failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>The scene captured when the recording started, unless the result now goes to another program.</summary>
    private DictationScene SceneFor(DictationScene? start, string app)
    {
        if (start is { App.Length: > 0 } captured && string.Equals(captured.App, app, StringComparison.OrdinalIgnoreCase))
            return captured;
        return SceneProbe.Of(app, ForegroundTitle(), null);
    }

    private static string SceneName(DictationScene scene) => scene.Kind == SceneKind.Unknown ? "" : scene.Kind.ToString();

    /// <summary>Chat partners, email subjects and web pages; editor and terminal titles (files, shell prompts) are left out.</summary>
    private static string RecordedTitle(DictationScene scene) =>
        scene.Kind is SceneKind.Chat or SceneKind.Email or SceneKind.Search or SceneKind.Unknown ? scene.Title : "";

    /// <summary>Checks the focus in the background while the result is polished; failures count as "unknown".</summary>
    private Task<FocusResult> CheckFocusAsync()
    {
        _processingCancellation.ThrowIfCancellationRequested();
        var probe = ProbeFocus;
        if (probe is null)
            return Task.FromResult(new FocusResult(FocusKind.Unknown, "没有检查", new FocusFacts()));
        return Task.Run(() =>
        {
            try
            {
                var result = probe();
                Log?.Invoke($"Focus: {result}");
                return result;
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Checking the focus failed: {ex.Message}");
                return new FocusResult(FocusKind.Unknown, "检查失败", new FocusFacts());
            }
        });
    }

    private void Delivered(string text, AppConfig cfg)
    {
        if (text.Length == 0)
            return;
        _lastOutput = text;
        if (cfg.Advanced.UdpBroadcast)
            UdpBroadcaster.Send(text, cfg.Advanced.UdpTargets, Log);
    }

    /// <summary>What the polishing step output; <paramref name="Polished"/> is false for the original text and fallbacks.</summary>
    private sealed record LlmOutcome(string Input, string Output, bool Processed, bool Polished, string? Reason, SampleStatus Status)
    {
        /// <summary>The stop key ended it; <see cref="Output"/> is what was typed before.</summary>
        public bool Stopped { get; init; }
    }

    private async Task<LlmOutcome?> PolishAsync(FocusGatedOutput output, string text, List<string> similar, string app, DictationScene scene, AppConfig cfg)
    {
        if (text.Length == 0 || !Profile.WritesChat(scene) && !Profile.Proofreads(scene) && ShortUtterance.IsTrivial(text, cfg.Llm.MinChars))
        {
            await output.OutputAsync(text, cfg.Output, app, ct: _processingCancellation).ConfigureAwait(false);
            Delivered(text, cfg);
            return null;
        }

        var service = LlmService.From(cfg.Llm);
        if (!service.HasKey)
        {
            Notify?.Invoke("润色没有配置 API key，已输出原文。请在设置里填写润色服务。");
            var original = Profile.Proofreads(scene) ? text : TextProcessor.StripTrailing(text, cfg.Output, app);
            await output.OutputAsync(original, cfg.Output, app, ct: _processingCancellation).ConfigureAwait(false);
            Delivered(original, cfg);
            return new LlmOutcome(text, original, Processed: false, Polished: false, "没有配置 API key", SampleStatus.ServiceFailed);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_processingCancellation);
        lock (_gate)
            _currentStop = stop;
        try
        {
            Publish(new DictationUpdate(DictationStage.Polishing, text));
            var now = DateTimeOffset.Now;
            bool chat = Profile.WritesChat(scene);
            var request = new LlmRunRequest
            {
                Profile = Profile,
                Service = service,
                ChatService = cfg.Llm.ChatModel.Length > 0 ? service with { Model = cfg.Llm.ChatModel } : null,
                Content = text,
                Hotwords = similar,
                Recent = RecentFor(scene),
                TeamsHistory = chat ? _chatHistory.For(scene, now, cfg.Retention.HistoryDays, Profile.RecentTokens, Profile) : null,
                Recipient = chat && Profile.TeamsRewrite
                    ? ChatContacts.Resolve(cfg.Chat, scene, _chatHistory.UsualAddress(scene, now, cfg.Retention.HistoryDays)) : null,
                Scene = scene,
                GlossaryPrompt = Profile.Proofreads(scene) ? Glossary.AgentPrompt(cfg.Glossary, text) : Glossary.PolishPrompt(cfg.Glossary, text),
                FirstTokenSeconds = cfg.Llm.FirstTokenSeconds,
                TotalSeconds = cfg.Llm.TimeoutSeconds > 0 ? cfg.Llm.TimeoutSeconds : 90,
            };
            return await TypeAsync(output, request, text, app, cfg, stop).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_currentStop == stop)
                    _currentStop = null;
            }
        }
    }

    private static bool IsConfigurationError(LlmErrorKind? kind) =>
        kind is LlmErrorKind.Authentication or LlmErrorKind.NotFound or LlmErrorKind.BadRequest or LlmErrorKind.Network;

    private async Task<LlmOutcome> TypeAsync(FocusGatedOutput output, LlmRunRequest request, string content, string app, AppConfig cfg,
        CancellationTokenSource stop)
    {
        bool paste = TextOutput.ShouldPaste(cfg.Output, app);
        bool proofread = Profile.Proofreads(request.Scene);
        bool streaming = cfg.Llm.OutputMode == LlmOutputMode.Streaming && !paste && !output.KnownBlocked &&
            !proofread && !Profile.WritesChat(request.Scene);
        StreamingTyper? typer = streaming ? new StreamingTyper(output, cfg.Output.TrashPunc) : null;
        var result = await _llm.RunAsync(request with
        {
            OutputMode = streaming ? LlmOutputMode.Streaming : LlmOutputMode.WhenComplete,
            OnText = typer is null ? null : typer.OnText,
        }, stop.Token).ConfigureAwait(false);

        if (result.Stopped)
        {
            string partial = "";
            if (typer is not null)
            {
                await typer.FlushAsync().ConfigureAwait(false);
                partial = TextProcessor.StripTrailing(typer.AllText.Trim(), cfg.Output, app);
                Delivered(partial, cfg);
            }
            return new LlmOutcome(content, partial, Processed: true, Polished: false, "已中断", SampleStatus.Stopped) { Stopped = true };
        }

        if (result.FellBack)
        {
            Log?.Invoke($"Polishing fell back to the original: {result.Reason} (first output: {result.FirstOutput})");
            if (IsConfigurationError(result.Error))
                Notify?.Invoke($"润色：{result.Reason}，已输出原文");
            string fallback;
            if (typer is { TypedAnything: true })
            {
                fallback = TextProcessor.StripTrailing(typer.AllText.Trim(), cfg.Output, app);
                await typer.CompleteAsync(fallback, cfg.Output.RestoreClipboard).ConfigureAwait(false);
            }
            else
            {
                fallback = proofread ? content : TextProcessor.StripTrailing(content, cfg.Output, app);
                await OutputPolishedAsync(output, fallback, paste, app, cfg).ConfigureAwait(false);
            }
            Delivered(fallback, cfg);
            return new LlmOutcome(content, fallback, Processed: true, Polished: false, result.Reason,
                result.Error == null ? SampleStatus.FellBack : SampleStatus.ServiceFailed);
        }

        var final = proofread ? result.Text : TextProcessor.StripTrailing(result.Text, cfg.Output, app);
        if (typer is not null && result.StreamedPartially)
        {
            int newline = final.IndexOfAny(['\r', '\n']);
            await typer.CompleteAsync(newline >= 0 ? final[..newline] : final, cfg.Output.RestoreClipboard).ConfigureAwait(false);
            await PressEnterAsync(output, app, cfg).ConfigureAwait(false);
        }
        else
        {
            await OutputPolishedAsync(output, final, paste, app, cfg).ConfigureAwait(false);
        }
        Delivered(final, cfg);
        if (request.Scene is { Kind: SceneKind.Chat } chat)
        {
            _chatHistory.Add(final, chat, DateTimeOffset.Now);
            ChatMessageSent?.Invoke();
        }
        else
            _recent.Add(result.Text, request.Scene?.ContextKey ?? "");
        Log?.Invoke($"Polished in {result.TotalSeconds:F2}s (first token {result.FirstTokenSeconds:F2}s, attempts {result.Attempts}): {final}");
        bool inOrder = result.FirstVerdict == GuardVerdict.Reorganization;
        if (inOrder)
            Log?.Invoke($"The reorganized text was not used ({Reorganizing.Explain(content, result.FirstOutput)}): {result.FirstOutput}");
        return new LlmOutcome(content, final, Processed: true, Polished: true, inOrder ? "重排后和原话对不上，已按原话顺序整理" : result.Attempts > 1 ? "重试后通过检查" : null,
            result.Text == content ? SampleStatus.Unchanged : SampleStatus.Changed);
    }

    /// <summary>Pastes all paragraphs together so editor updates cannot interrupt a split delivery.</summary>
    private Task OutputPolishedAsync(FocusGatedOutput output, string text, bool paste, string app, AppConfig cfg) =>
        output.OutputAsync(text, cfg.Output, app, paste || text.IndexOfAny(['\r', '\n']) >= 0, _processingCancellation);

    /// <summary>自动回车 for apps that want it, unless the result was not typed.</summary>
    private async Task PressEnterAsync(FocusGatedOutput output, string app, AppConfig cfg)
    {
        if (TextOutput.EnterDelay(cfg.Output, app) is not { } delay)
            return;
        await output.EnterAsync(TimeSpan.FromSeconds(delay), _processingCancellation).ConfigureAwait(false);
    }

    /// <summary>Opens the connection to the polishing service ahead of time (called when recording starts).</summary>
    public void Warmup()
    {
        var cfg = _config.Current;
        if (!cfg.Llm.Enabled || cfg.Llm.UseCodex)
            return;
        var service = LlmService.From(cfg.Llm);
        if (service.HasKey)
            _llm.Client.Warmup(service.BaseUrl, service.ApiKey, service.Preset.OllamaNative, service.Lifetime);
    }

    /// <summary>
    /// Sends a one-token request with the polishing prompt and glossary, so the service caches that prefix and the
    /// first real dictation does not pay for it (old prime_cache). Settings changes that leave the service and the
    /// prompt as they were do not send it again.
    /// </summary>
    public void PrimeCache()
    {
        var cfg = _config.Current;
        if (!cfg.Llm.Enabled || cfg.Llm.UseCodex)
            return;
        var service = LlmService.From(cfg.Llm);
        if (service.ApiKey.Length == 0 || !service.Preset.NeedsKey)
            return;
        var system = MessageBuilder.SystemContent(Profile, Glossary.PolishPrompt(cfg.Glossary));
        var key = string.Join("\n", service.BaseUrl, service.ApiKey, service.Model, system);
        lock (_gate)
        {
            if (key == _primedKey)
                return;
            _primedKey = key;
        }
        PrimeCount++;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await _llm.Client.CompleteAsync(new ChatRequest
                {
                    Service = service,
                    BaseUrl = service.BaseUrl,
                    ApiKey = service.ApiKey,
                    Model = service.Model,
                    Messages =
                    [
                        new ChatMessage("system", system),
                        new ChatMessage("user", PolishProfile.PrefixInput + "好的"),
                    ],
                    MaxTokens = 1,
                    EnableThinking = false,
                    Thinking = service.Preset.Thinking,
                }, timeout.Token).ConfigureAwait(false);
                Log?.Invoke("LLM prompt cache primed");
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_primedKey == key)
                        _primedKey = null;
                }
                Log?.Invoke($"Priming the LLM prompt cache failed (harmless): {ex.Message}");
            }
        });
    }

    /// <summary>How many priming requests were sent (tests).</summary>
    public int PrimeCount { get; private set; }

    public void Dispose()
    {
        Stop();
        _pendingCancellation.Cancel();
        _pendingCancellation.Dispose();
        _sequential.Dispose();
    }
}
