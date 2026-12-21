using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CapsWriter.Asr;
using CapsWriter.Asr.Audio;
using CapsWriter.Asr.Native;
using CapsWriter.Platform.Audio;

namespace CapsWriter.Cli;

/// <summary>
/// Developer tool for the speech-recognition core.
///   transcribe &lt;audio&gt; [--cpu]          recognize a file
///   codex-audio &lt;wav&gt; --send-audio [--clean]   send one file through the signed-in Codex account
///   golden-asr [--all] [--cpu]            compare transcripts with tests/.../Golden/asr.json
///   golden-features                       compare mel features and CPU encoder output with the golden bins
///   mic-idle                              verify startup and idle refresh never create a capture session (no recording)
///   focus-probe [seconds]                 print once a second whether the focus takes typed text
///   focus-probe [seconds] --selection     also report selection reliability and length (never its text)
///   focus-topology [seconds]              read only window ownership and UIA ancestor metadata; never text
///   selection-check <test-app> [text]     safely copy-read a foreground scratch selection; never paste
///   selection-replace-check <app> <old> <new>  replace only an exact matching scratch selection
///   uia-scan &lt;process&gt; [max]             how the focus probe would judge each text-like control of a program
///   clipboard-formats                     what is on the clipboard, and whether it is a line an editor copied without a selection
///   edit-smoke                            real Ctrl+C, UI Automation and Ctrl+V against a text box of this tool (takes the focus ~3 s)
///   paste-smoke                           real Ctrl+V of a long line and a multi-line result into a text box of this tool; clipboard put back
/// Environment: CAPSWRITER_MODEL_DIR, CAPSWRITER_GOLDEN_AUDIO.
/// </summary>
internal static class Program
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string GoldenDir = Path.Combine(RepoRoot, "tests", "CapsWriter.Tests", "Golden");

    private static string ModelDir => Environment.GetEnvironmentVariable("CAPSWRITER_MODEL_DIR")
        ?? Path.Combine(RepoRoot, "models", "Qwen3-ASR", "Qwen3-ASR-1.7B");

    private static string AudioDir => Environment.GetEnvironmentVariable("CAPSWRITER_GOLDEN_AUDIO")
        ?? Path.Combine(RepoRoot, "tools", "golden", ".env", "audio");

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0)
        {
            Console.WriteLine("usage: transcribe <audio> [--cpu] | golden-asr [--all] [--cpu] | golden-features");
            return 2;
        }

        if (args[0] == "codex-audio")
        {
            if (args is not (["codex-audio", _, "--send-audio"] or ["codex-audio", _, "--send-audio", "--clean"]))
            {
                Console.Error.WriteLine("此命令会把录音发送到已登录的 ChatGPT 账号。用法 codex-audio <wav> --send-audio [--clean]");
                return 2;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try
            {
                Console.WriteLine(CodexAudio.Run(args[1], args.Length == 4, timeout.Token).GetAwaiter().GetResult());
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        if (args[0] == "asr-child-owner")
        {
            using var child = new AsrChildTransport(args[1], args[2], new QwenAsrOptions { ModelDirectory = "unused" },
                TimeSpan.FromSeconds(20), diagnostic: "echo");
            File.WriteAllText(args[3], child.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Environment.Exit(0);
        }
        if (args[0] == "asr-child-check") return ChildCheck(args[1], args[2]);
        if (args[0] == "isolated-transcribe") return IsolatedTranscribe(args[1], args[2], args[3], args.Contains("--cpu"));
        NativeRuntime.Initialize(AppContext.BaseDirectory);
        bool cpu = args.Contains("--cpu");
        return args[0] switch
        {
            "transcribe" => Transcribe(args[1], cpu),
            "golden-asr" => GoldenAsr(args.Contains("--all"), cpu),
            "golden-features" => GoldenFeatures(),
            "mic-test" => MicTest(args.Length > 1 && double.TryParse(args[1], out var s) ? s : 4, cpu,
                args.Skip(2).FirstOrDefault(a => !a.StartsWith("--")) ?? ""),
            "mic-latency" => MicLatency(),
            "mic-idle" => MicIdle(),
            "mic-state" => MicState(),
            "mic-list" => MicList(),
            "mic-sessions" => MicSessions(uint.Parse(args[1])),
            "recorder-file" => RecorderFile(args[1], cpu),
            "pipeline-file" => PipelineFile(args[1], args.Skip(2).Where(a => !a.StartsWith("--")).ToList(), cpu),
            "focus-probe" => FocusProbeLoop(args.Length > 1 && double.TryParse(args[1], out var f) ? f : 60, args.Contains("--selection")),
            "focus-topology" => FocusTopology(args.Length > 1 && double.TryParse(args[1], out var topologySeconds) ? topologySeconds : 1),
            "selection-check" => SelectionCheck(args[1], args.Length > 2 ? args[2] : ""),
            "selection-replace-check" => SelectionCheck(args[1], args[2], args[3]),
            "uia-scan" => UiaScan(args[1], args.Length > 2 && int.TryParse(args[2], out var n) ? n : 4000),
            "clipboard-formats" => ClipboardFormats(),
            "edit-smoke" => EditSmoke(),
            "paste-smoke" => PasteSmoke(),
            _ => 2,
        };
    }

    /// <summary>
    /// How dictation results go in, with real input: a text box of this tool gets each result as one paste. A long
    /// single line and a multi-line result must arrive character for character, the clipboard (text, then an image)
    /// must be what it was before each paste, and what was staged and restored must be marked to stay out of the
    /// clipboard history. No key is sent unless the test window has the focus. The user's clipboard is saved first and
    /// put back at the end.
    /// </summary>
    private static int PasteSmoke()
    {
        const string marker = "(clipboard during the paste smoke test)";
        const string exclude = "ExcludeClipboardContentFromMonitorProcessing";
        string line = string.Concat(Enumerable.Range(1, 30).Select(i => $"第 {i} 句讲 all gather 和 reduce scatter 的通信量，")) + "到这里结束。";
        const string lines = "先说背景：8 个 token，4 张卡。\n1. all gather\n2. reduce scatter\n\n最后一段 the end";
        using var clipboard = new CapsWriter.Platform.Output.ClipboardService();
        var saved = clipboard.SnapshotAsync().Result;

        System.Windows.Forms.Form form = null!;
        System.Windows.Forms.TextBox box = null!;
        var shown = new ManualResetEventSlim();
        var ui = new Thread(() =>
        {
            form = new System.Windows.Forms.Form { Text = "CapsWriter paste smoke test", Width = 760, Height = 320, TopMost = true, StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen };
            box = new System.Windows.Forms.TextBox { Multiline = true, Dock = System.Windows.Forms.DockStyle.Fill, ScrollBars = System.Windows.Forms.ScrollBars.Vertical, Font = new System.Drawing.Font("Microsoft YaHei UI", 11) };
            form.Controls.Add(box);
            form.Shown += (_, _) =>
            {
                form.Activate();
                box.Focus();
                shown.Set();
            };
            System.Windows.Forms.Application.Run(form);
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        var checks = new List<(string Name, bool Ok, string Detail)>();
        try
        {
            if (!shown.Wait(10000))
                throw new TimeoutException("the test window did not appear");
            // Windows only lets the foreground program give the focus away: wait for a click, and send no key before it.
            var desktop = CapsWriter.Platform.Output.Desktop.Instance;
            var handle = (nint)form.Invoke(() => form.Handle);
            Console.WriteLine("Click into the text box of the \"CapsWriter paste smoke test\" window to start (30 s).");
            var waited = Stopwatch.StartNew();
            while (desktop.ForegroundWindow() != handle && waited.Elapsed < TimeSpan.FromSeconds(30))
                Thread.Sleep(100);
            if (desktop.ForegroundWindow() != handle)
            {
                Console.WriteLine("FAIL the test window never got the focus; no keys were sent");
                return 1;
            }
            Thread.Sleep(300);
            var output = new CapsWriter.Platform.Output.TextOutput(clipboard);
            // Checked again inside the output queue right before the keys go out: a click elsewhere cancels the paste.
            Task<bool> Focused() => Task.FromResult(desktop.ForegroundWindow() == handle);
            string Box() => (string)form.Invoke(() => box.Text);
            string[] Formats() => (string[])form.Invoke(() => System.Windows.Forms.Clipboard.GetDataObject()?.GetFormats(false) ?? []);
            static string Compare(string got, string want)
            {
                if (got == want) return $"{got.Length} chars, identical";
                int at = 0;
                while (at < got.Length && at < want.Length && got[at] == want[at]) at++;
                return $"{got.Length}/{want.Length} chars, first difference at {at}";
            }
            void Paste(string name, string text)
            {
                form.Invoke(() => { box.Clear(); box.Focus(); });
                var outcome = output.PasteIfAsync(Focused, text, restoreClipboard: true).Result;
                Thread.Sleep(300);
                string want = text.Replace("\n", "\r\n");
                checks.Add((name, outcome == CapsWriter.Platform.Output.OutputDeliveryOutcome.Delivered && Box() == want, $"{outcome}: {Compare(Box(), want)}"));
            }

            clipboard.SetTextAsync(marker).Wait();
            Paste("a long single line arrives in one paste, in order", line);
            checks.Add(("clipboard text put back after the paste", clipboard.GetTextAsync().Result == marker, clipboard.GetTextAsync().Result));
            checks.Add(("the restored clipboard is marked to stay out of the history", Formats().Contains(exclude), string.Join(", ", Formats())));

            Paste("a multi-line result arrives with every line", lines);
            checks.Add(("clipboard text put back after the multi-line paste", clipboard.GetTextAsync().Result == marker, clipboard.GetTextAsync().Result));

            form.Invoke(() => { using var image = new System.Drawing.Bitmap(16, 16); System.Windows.Forms.Clipboard.SetImage(image); });
            Paste("a result arrives while an image is on the clipboard", "图片之后的结果");
            bool hasImage = (bool)form.Invoke(() => System.Windows.Forms.Clipboard.ContainsImage());
            checks.Add(("the image is put back after the paste", hasImage, string.Join(", ", Formats())));

            clipboard.SetTextTrackedAsync("staged").Wait();
            checks.Add(("staged paste text is marked to stay out of the history", Formats().Contains(exclude) && clipboard.GetTextAsync().Result == "staged", string.Join(", ", Formats())));
        }
        finally
        {
            form?.Invoke(() => form.Close());
            ui.Join(5000);
            clipboard.RestoreAsync(saved).Wait();
        }
        foreach (var (name, ok, detail) in checks)
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {detail}");
        return checks.All(c => c.Ok) ? 0 : 1;
    }

    /// <summary>
    /// The edit path with real input: a text box of this tool gets the focus with its text selected; the selection is
    /// read (Ctrl+C, clipboard put back), the result pasted over it, then nothing selected and a changed selection are
    /// checked. The user's clipboard is saved first and put back at the end.
    /// </summary>
    private static int EditSmoke()
    {
        const string text = "用 VLM 跑一下 benchmark，VLM 很快。";
        const string marker = "(clipboard during the smoke test)";
        using var clipboard = new CapsWriter.Platform.Output.ClipboardService();
        var saved = clipboard.SnapshotAsync().Result;
        clipboard.SetTextAsync(marker).Wait();

        System.Windows.Forms.Form form = null!;
        System.Windows.Forms.TextBox box = null!;
        var shown = new ManualResetEventSlim();
        var ui = new Thread(() =>
        {
            form = new System.Windows.Forms.Form { Text = "CapsWriter edit smoke test", Width = 640, Height = 180, TopMost = true, StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen };
            box = new System.Windows.Forms.TextBox { Multiline = true, Dock = System.Windows.Forms.DockStyle.Fill, Text = text, Font = new System.Drawing.Font("Microsoft YaHei UI", 14) };
            form.Controls.Add(box);
            form.Shown += (_, _) =>
            {
                form.Activate();
                box.Focus();
                box.SelectAll();
                shown.Set();
            };
            System.Windows.Forms.Application.Run(form);
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        var checks = new List<(string Name, bool Ok, string Detail)>();
        try
        {
            if (!shown.Wait(10000))
                throw new TimeoutException("the test window did not appear");
            // Windows only lets the foreground program give the focus away: wait for a click, and send no key before it.
            var desktop = CapsWriter.Platform.Output.Desktop.Instance;
            var handle = (nint)form.Invoke(() => form.Handle);
            Console.WriteLine("Click into the text box of the \"CapsWriter edit smoke test\" window to start (30 s).");
            var waited = Stopwatch.StartNew();
            while (desktop.ForegroundWindow() != handle && waited.Elapsed < TimeSpan.FromSeconds(30))
                Thread.Sleep(100);
            if (desktop.ForegroundWindow() != handle)
            {
                Console.WriteLine("FAIL the test window never got the focus; no keys were sent");
                return 1;
            }
            form.Invoke(() => box.SelectAll());
            Thread.Sleep(300);
            var access = new CapsWriter.Platform.Output.SelectionAccess(clipboard, desktop) { Log = m => Console.WriteLine("  " + m) };

            var selection = access.ReadAsync().Result;
            checks.Add(("selection read by Ctrl+C", selection.Text == text && selection.Replaceable, $"\"{selection.Text}\" replaceable={selection.Replaceable}"));
            checks.Add(("clipboard put back after reading", clipboard.GetTextAsync().Result == marker, clipboard.GetTextAsync().Result));

            var edited = CapsWriter.Core.Llm.TextEdits.Apply(selection.Text, [new CapsWriter.Core.Llm.TextEdit("VLM", "vLLM")]).Text;
            var outcome = access.ReplaceAsync(selection, edited, restoreClipboard: true).Result;
            Thread.Sleep(500);
            var after = (string)form.Invoke(() => box.Text);
            checks.Add(("result pasted over the selection", outcome == CapsWriter.Platform.Output.ReplaceOutcome.Replaced && after == edited, $"{outcome}: \"{after}\""));
            checks.Add(("clipboard put back after pasting", clipboard.GetTextAsync().Result == marker, clipboard.GetTextAsync().Result));

            form.Invoke(() => box.Select(box.TextLength, 0));
            var none = access.ReadAsync().Result;
            checks.Add(("nothing selected reads nothing", none.Text.Length == 0, $"\"{none.Text}\""));

            form.Invoke(() => box.SelectAll());
            var again = access.ReadAsync().Result;
            form.Invoke(() => box.Select(0, 2));
            var changed = access.ReplaceAsync(again, "不该出现", restoreClipboard: true).Result;
            var untouched = (string)form.Invoke(() => box.Text);
            checks.Add(("a changed selection is not pasted over", changed == CapsWriter.Platform.Output.ReplaceOutcome.SelectionChanged && untouched == edited, $"{changed}: \"{untouched}\""));
        }
        finally
        {
            form?.Invoke(() => form.Close());
            ui.Join(5000);
            clipboard.RestoreAsync(saved).Wait();
        }
        foreach (var (name, ok, detail) in checks)
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {detail}");
        return checks.All(c => c.Ok) ? 0 : 1;
    }

    /// <summary>
    /// For checking how an editor copies: press Ctrl+C in it (with and without a selection), then run this. Prints the
    /// clipboard formats and what reading the selection for an edit instruction would make of it.
    /// </summary>
    private static int ClipboardFormats()
    {
        using var clipboard = new CapsWriter.Platform.Output.ClipboardService();
        var copied = clipboard.ReadCopiedAsync().Result;
        var thread = new Thread(() =>
        {
            var data = System.Windows.Forms.Clipboard.GetDataObject();
            foreach (var format in data?.GetFormats(false) ?? [])
                Console.WriteLine($"  {format}");
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Console.WriteLine($"text ({copied.Text.Length} chars): {(copied.Text.Length > 80 ? copied.Text[..80] + "…" : copied.Text)}");
        Console.WriteLine(copied.WholeLine ? "a whole line copied without a selection: an edit would see no selection" : "a selection: an edit would use this text");
        return 0;
    }

    private sealed class ConsoleOutput : CapsWriter.Platform.Output.ITextOutput
    {
        public readonly List<string> Lines = [];
        public Task OutputAsync(string text, CapsWriter.Core.Config.OutputSettings output, string app, bool? paste = null, CancellationToken ct = default) { Lines.Add(text); return Task.CompletedTask; }
        public Task TypeAsync(string text, CancellationToken ct = default) { Lines.Add(text); return Task.CompletedTask; }
        public Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default) { Lines.Add(text); return Task.CompletedTask; }
        public Task CopyAsync(string text, CancellationToken ct = default) { Lines.Add("[copied] " + text); return Task.CompletedTask; }
        public Task<CapsWriter.Platform.Output.ReplaceOutcome> ReplaceSelectionAsync(CapsWriter.Platform.Output.SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default)
        {
            Lines.Add("[replaced] " + text);
            return Task.FromResult(CapsWriter.Platform.Output.ReplaceOutcome.Replaced);
        }
    }

    /// <summary>
    /// Without moving the focus: walks the UI Automation tree of a running program and prints how the focus probe
    /// would judge each place that might take text (edits, documents, combo boxes) if it had the focus, plus a count
    /// of the controls judged as not taking text.
    /// </summary>
    private static int UiaScan(string process, int limit)
    {
        var name = Path.GetFileNameWithoutExtension(process);
        var pids = Process.GetProcessesByName(name).Select(p => p.Id).ToHashSet();
        if (pids.Count == 0)
        {
            Console.WriteLine($"{process} is not running");
            return 1;
        }
        var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
        var root = System.Windows.Automation.AutomationElement.RootElement;
        var counts = new Dictionary<string, int>();
        int visited = 0;
        for (var window = walker.GetFirstChild(root); window is not null; window = walker.GetNextSibling(window))
        {
            if (!pids.Contains(window.Current.ProcessId))
                continue;
            Console.WriteLine($"window \"{window.Current.Name}\" class={window.Current.ClassName}");
            var stack = new Stack<(System.Windows.Automation.AutomationElement, int)>();
            stack.Push((window, 0));
            while (stack.Count > 0 && visited < limit)
            {
                var (element, depth) = stack.Pop();
                visited++;
                try
                {
                    var current = element.Current;
                    var control = current.ControlType?.ProgrammaticName.Replace("ControlType.", "") ?? "?";
                    bool? readOnly = element.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out var pattern)
                        ? ((System.Windows.Automation.ValuePattern)pattern).Current.IsReadOnly
                        : null;
                    var verdict = CapsWriter.Platform.Output.FocusProbe.Classify(new CapsWriter.Platform.Output.FocusFacts
                    {
                        WindowClass = window.Current.ClassName,
                        ControlType = control,
                        ReadOnly = readOnly,
                        ElementClass = current.ClassName,
                        Framework = current.FrameworkId,
                    });
                    if (current.IsKeyboardFocusable)
                    {
                        var key = $"{verdict.Kind} {control}";
                        counts[key] = counts.GetValueOrDefault(key) + 1;
                    }
                    if (control is "Edit" or "Document" or "ComboBox")
                    {
                        var label = current.Name ?? "";
                        if (label.Length > 30)
                            label = label[..30] + "…";
                        Console.WriteLine($"  {verdict.Kind,-11} {control,-8} {(readOnly is null ? "-" : readOnly.Value ? "readonly" : "editable"),-8} " +
                                          $"focusable={current.IsKeyboardFocusable,-5} class={current.ClassName} name=\"{label}\"");
                    }
                    if (depth < 60)
                    {
                        for (var child = walker.GetFirstChild(element); child is not null; child = walker.GetNextSibling(child))
                            stack.Push((child, depth + 1));
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  (skipped an element: {ex.GetType().Name})");
                }
            }
        }
        Console.WriteLine($"visited {visited} elements; focusable controls by verdict:");
        foreach (var (key, count) in counts.OrderBy(k => k.Key))
            Console.WriteLine($"  {key}: {count}");
        return 0;
    }

    /// <summary>
    /// Prints, once a second, whether a dictation result would be typed where the focus is (and why), for checking
    /// the focus probe in real programs: click into an app and watch the line change.
    /// </summary>
    private static int FocusProbeLoop(double seconds, bool selection = false)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            var watch = Stopwatch.StartNew();
            var result = selection ? CapsWriter.Platform.Output.FocusProbe.Inspect() : CapsWriter.Platform.Output.FocusProbe.Probe();
            var app = CapsWriter.Platform.Output.ForegroundApp.ProcessName();
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} {watch.ElapsedMilliseconds,4} ms  {app,-28} {result}");
            if (selection)
                Console.WriteLine($"selection reliable={result.Facts.SelectionReliable}, characters={result.Facts.SelectedText?.Length.ToString() ?? "unknown"}, terminal={CapsWriter.Platform.Output.FocusProbe.IsTerminal(result.Facts)}");
            Thread.Sleep(1000);
        }
        return 0;
    }

    private static int FocusTopology(double seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        do
        {
            Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}");
            foreach (var row in CapsWriter.Platform.Output.FocusProbe.Topology())
                Console.WriteLine(row);
            if (DateTime.UtcNow < until) Thread.Sleep(1000);
        } while (DateTime.UtcNow < until);
        return 0;
    }

    /// <summary>Checks a caller-selected scratch target; replacement requires an exact match and prints no text.</summary>
    private static int SelectionCheck(string expectedApp, string expectedText, string? replacement = null)
    {
        var desktop = CapsWriter.Platform.Output.Desktop.Instance;
        if (!string.Equals(desktop.ForegroundApp(), expectedApp, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("The expected test application is not in the foreground; no keys were sent.");
            return 2;
        }
        var target = desktop.Target();
        using var clipboard = new CapsWriter.Platform.Output.ClipboardService();
        var access = new CapsWriter.Platform.Output.SelectionAccess(clipboard, desktop);
        var result = access.ReadAsync(target).GetAwaiter().GetResult();
        bool matched = expectedText.Length == 0
            ? result.Status == CapsWriter.Platform.Output.SelectionStatus.None
            : result.Status == CapsWriter.Platform.Output.SelectionStatus.Selected && result.Text == expectedText && result.Replaceable;
        Console.WriteLine(JsonSerializer.Serialize(new { ok = matched, status = result.Status.ToString(), characters = result.Text.Length,
            result.Replaceable, result.Note, result.PreserveClipboard }));
        if (matched && replacement is not null)
        {
            var outcome = access.ReplaceAsync(result, replacement, restoreClipboard: true).GetAwaiter().GetResult();
            matched = outcome == CapsWriter.Platform.Output.ReplaceOutcome.Replaced;
            Console.WriteLine(JsonSerializer.Serialize(new { ok = matched, replacement = outcome.ToString() }));
        }
        return matched ? 0 : 1;
    }

    /// <summary>
    /// End-to-end dictation with real speech: each file is played into the recorder at real-time speed (48 kHz stereo,
    /// as from the microphone), then recognized, corrected and polished by the configured LLM; prints the latency of
    /// every stage after the simulated key release. The API key comes from CAPSWRITER_LLM_KEY and is kept in memory.
    /// </summary>
    private static int PipelineFile(string configPath, List<string> files, bool cpu)
    {
        var loaded = CapsWriter.Core.Config.ConfigStore.Load(configPath).Current;
        var store = CapsWriter.Core.Config.ConfigStore.Transient(loaded);
        store.Update(c =>
        {
            c.Llm.ApiKey = Environment.GetEnvironmentVariable("CAPSWRITER_LLM_KEY") ?? "";
            c.Llm.Enabled = c.Llm.ApiKey.Length > 0;
            c.Llm.HistoryPreload = 0;
            c.General.SaveAudio = false;
        });
        var cfg = store.Current;
        using var worker = new AsrWorker(() => LoadEngine(cpu)) { Log = Console.Error.WriteLine };
        worker.Ready.Wait();
        var processor = new CapsWriter.Core.Text.TextProcessor();
        processor.Update(cfg.Hotwords);
        var output = new ConsoleOutput();
        var historyDir = Path.Combine(Path.GetTempPath(), "capswriter-pipeline-test");
        using var pipeline = new CapsWriter.Platform.Dictation.DictationPipeline(store, processor, output,
            new CapsWriter.Core.Llm.LlmRunner(new CapsWriter.Core.Llm.ChatClient()), new CapsWriter.Core.Memory.DictationHistory(historyDir, "TEST"),
            historyDir) { ForegroundAppName = () => "Code.exe", ForegroundTitle = () => "" };
        pipeline.PrimeCache();
        Thread.Sleep(1500);
        // CAPSWRITER_VOICE_MODEL (the voice model file) and CAPSWRITER_VOICE_PROFILE (a profile.json) switch the filter
        // of other voices on, as the app has it; without them the recordings are recognized as they are.
        using var voice = Environment.GetEnvironmentVariable("CAPSWRITER_VOICE_MODEL") is { Length: > 0 } voiceModel
            && Environment.GetEnvironmentVariable("CAPSWRITER_VOICE_PROFILE") is { Length: > 0 } voiceProfile
            ? new VoiceFilterService(voiceModel, voiceProfile, historyDir) { Log = Console.Error.WriteLine } : null;
        voice?.Start().Wait();
        if (voice is not null) Console.Error.WriteLine($"voice filter: {voice.Status.State}");

        foreach (var file in files)
        {
            var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-v", "error", "-nostdin", "-i", file, "-f", "f32le", "-ac", "2", "-ar", "48000", "-" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            using var ms = new MemoryStream();
            p.StandardOutput.BaseStream.CopyTo(ms);
            p.WaitForExit();
            var stereo = new float[ms.Length / 4];
            Buffer.BlockCopy(ms.ToArray(), 0, stereo, 0, stereo.Length * 4);

            var source = new FileSource();
            using var recorder = new DictationRecorder(source, worker, () => new RecorderSettings
            {
                BaseDir = historyDir,
                TempDir = Path.Combine(historyDir, "tmp"),
                SaveAudio = false,
                Asr = AsrOptionsFactory.From(store.Current, isFile: false, voice),
            });
            var stages = new List<(string Stage, double At)>();
            var clock = Stopwatch.StartNew();
            double release = 0;
            void OnUpdate(CapsWriter.Platform.Dictation.DictationUpdate u) { lock (stages) stages.Add((u.Stage.ToString(), clock.Elapsed.TotalSeconds - release)); }
            pipeline.Updated += OnUpdate;
            var done = new TaskCompletionSource<RecordingInfo>();
            recorder.Finished += info => done.TrySetResult(info);
            output.Lines.Clear();
            pipeline.Warmup();
            recorder.Begin();
            const int block = 480 * 2;
            var pace = Stopwatch.StartNew();
            for (int i = 0; i < stereo.Length; i += block)
            {
                source.Push(stereo.AsSpan(i, Math.Min(block, stereo.Length - i)).ToArray(), 2);
                double due = (i / 2.0 + 480) / 48000.0;
                var wait = due - pace.Elapsed.TotalSeconds;
                if (wait > 0.002)
                    Thread.Sleep(TimeSpan.FromSeconds(wait));
            }
            release = clock.Elapsed.TotalSeconds;
            recorder.Finish();
            var info = done.Task.Result;
            pipeline.ProcessAsync(info).Wait();
            pipeline.Updated -= OnUpdate;
            var recognized = info.Recognition.Result;
            double Stage(string s) => stages.Where(x => x.Stage == s).Select(x => x.At).DefaultIfEmpty(double.NaN).First();
            var polishStart = Stage("Polishing");
            var end = Stage("Done");
            Console.WriteLine($"== {Path.GetFileName(file)}  ({stereo.Length / 2 / 48000.0:F1}s)");
            Console.WriteLine($"   recognized after release {recognized.LatencySeconds:F2}s; polish {(double.IsNaN(polishStart) ? "skipped" : $"{end - polishStart:F2}s")}; output after release {end:F2}s");
            Console.WriteLine($"   asr: {recognized.Text}");
            Console.WriteLine($"   out: {string.Concat(output.Lines)}");
        }
        return 0;
    }

    /// <summary>
    /// How long each microphone takes from "start" to the first audio packet: a fresh WASAPI capture each time,
    /// and a reused one restarted after stopping; also whether Windows still counts the session as active after stop.
    /// </summary>
    private static int MicLatency()
    {
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
        {
            Console.WriteLine($"== {device.FriendlyName}");
            for (int i = 0; i < 3; i++)
            {
                var sw = Stopwatch.StartNew();
                using var capture = new NAudio.CoreAudioApi.WasapiCapture(device, true, 50);
                var first = new TaskCompletionSource<double>();
                capture.DataAvailable += (_, e) => { if (e.BytesRecorded > 0) first.TrySetResult(sw.Elapsed.TotalMilliseconds); };
                capture.StartRecording();
                double started = sw.Elapsed.TotalMilliseconds;
                var ms = first.Task.Wait(3000) ? first.Task.Result : double.NaN;
                Console.WriteLine($"   fresh #{i + 1}: StartRecording returned after {started:F0} ms, first audio after {ms:F0} ms");
                capture.StopRecording();
                Thread.Sleep(400);
            }

            using var reused = new NAudio.CoreAudioApi.WasapiCapture(device, true, 50);
            var stopped = new ManualResetEventSlim();
            reused.RecordingStopped += (_, _) => stopped.Set();
            for (int i = 0; i < 3; i++)
            {
                var sw = Stopwatch.StartNew();
                var first = new TaskCompletionSource<double>();
                void OnData(object? s, NAudio.Wave.WaveInEventArgs e) { if (e.BytesRecorded > 0) first.TrySetResult(sw.Elapsed.TotalMilliseconds); }
                reused.DataAvailable += OnData;
                stopped.Reset();
                reused.StartRecording();
                var ms = first.Task.Wait(3000) ? first.Task.Result : double.NaN;
                reused.DataAvailable -= OnData;
                Console.WriteLine($"   reused #{i + 1}: first audio after {ms:F0} ms");
                reused.StopRecording();
                stopped.Wait(2000);
                Thread.Sleep(300);
                var states = device.AudioSessionManager.Sessions;
                var mine = Enumerable.Range(0, states.Count).Select(k => states[k])
                    .Where(s => s.GetProcessID == (uint)Environment.ProcessId).Select(s => s.State.ToString()).ToList();
                Console.WriteLine($"      after stop, this process's sessions: {string.Join(", ", mine)}");
            }
        }
        return 0;
    }

    private sealed class FileSource : IAudioSource
    {
        public event Action<float[], int>? Block;
        public int Leases;
        public void Push(float[] samples, int channels) => Block?.Invoke(samples, channels);

        public IDisposable Acquire()
        {
            Interlocked.Increment(ref Leases);
            return new Release(this);
        }

        private sealed class Release(FileSource owner) : IDisposable
        {
            public void Dispose() => Interlocked.Decrement(ref owner.Leases);
        }
    }

    private static RecorderSettings TestSettings(string baseDir) => new()
    {
        BaseDir = baseDir,
        TempDir = Path.Combine(baseDir, "tmp"),
        Asr = new AsrSessionOptions(),
    };

    /// <summary>Records from the real microphone through the app's recorder, then recognizes and saves the MP3.</summary>
    private static int MicTest(double seconds, bool cpu, string device = "")
    {
        foreach (var d in MicCapture.ListDevices())
            Console.WriteLine($"{(d.IsDefault ? "*" : " ")} {d.Name}");
        using var worker = new AsrWorker(() => LoadEngine(cpu)) { Log = Console.Error.WriteLine };
        using var mic = new MicCapture { Log = Console.Error.WriteLine };
        var prepared = new ManualResetEventSlim();
        mic.DeviceOpened += _ => prepared.Set();
        mic.Start(device.Length > 0 ? [device] : []);
        prepared.Wait(5000);
        var baseDir = Path.Combine(Path.GetTempPath(), "capswriter-mic-test");
        using var recorder = new DictationRecorder(mic, worker, () => TestSettings(baseDir)) { Log = Console.Error.WriteLine };
        var finished = new TaskCompletionSource<RecordingInfo>();
        int levels = 0;
        float peak = 0;
        var clock = new Stopwatch();
        double firstBlock = double.NaN;
        mic.Block += (_, _) => { if (double.IsNaN(firstBlock)) firstBlock = clock.Elapsed.TotalMilliseconds; };
        recorder.Finished += info => finished.TrySetResult(info);
        recorder.Level += l => { levels++; peak = Math.Max(peak, l); };
        worker.Ready.Wait();

        Console.WriteLine($"before recording: capturing={mic.IsCapturing}, session={SessionState(mic.DeviceName)}");
        Console.Error.WriteLine($"recording {seconds}s from \"{mic.DeviceName}\"...");
        clock.Start();
        recorder.Begin();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        Console.WriteLine($"while recording: capturing={mic.IsCapturing}, session={SessionState(mic.DeviceName)}, first audio {firstBlock:F0} ms after the key press");
        recorder.Finish();
        var info = finished.Task.Result;
        var result = info.Recognition.Result;
        Thread.Sleep(300);
        Console.WriteLine($"after recording: capturing={mic.IsCapturing}, session={SessionState(mic.DeviceName)}");
        var saved = info.Audio?.SaveAsync(result.Text, 20).Result;
        Console.WriteLine($"audio {info.Seconds:F2}s, level updates {levels}, peak RMS {peak:F4}, latency {result.LatencySeconds:F2}s");
        Console.WriteLine($"text: {result.Text}");
        Console.WriteLine($"saved: {saved} ({(saved is null ? 0 : new FileInfo(saved).Length)} bytes)");
        return 0;
    }

    /// <summary>Mute state and volume of each microphone, plus the level of 1.5 s captured with NAudio's own WasapiCapture.</summary>
    /// <summary>Every capture endpoint with its state, and the defaults, without opening any of them.</summary>
    private static int MicList()
    {
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        foreach (var role in new[] { NAudio.CoreAudioApi.Role.Console, NAudio.CoreAudioApi.Role.Communications })
        {
            try
            {
                Console.WriteLine($"default ({role}): {enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Capture, role).FriendlyName}");
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                Console.WriteLine($"default ({role}): none (0x{ex.HResult:X8})");
            }
        }
        foreach (var d in enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.All))
        {
            string name;
            try
            {
                name = d.FriendlyName;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                name = "(no name)";
            }
            Console.WriteLine($"{d.State,-10} {name}");
        }
        return 0;
    }

    private static int MicIdle()
    {
        using var mic = new MicCapture { Log = Console.Error.WriteLine };
        using var selected = new AutoResetEvent(false);
        mic.DeviceOpened += _ => selected.Set();
        mic.Start([]);
        foreach (string phase in new[] { "startup", "idle refresh" })
        {
            if (!selected.WaitOne(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Microphone device discovery did not finish.");
            int endpoints = 0, ownSessions = 0;
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture,
                         NAudio.CoreAudioApi.DeviceState.Active))
            {
                using (device)
                {
                    endpoints++;
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        if (sessions[i].GetProcessID == (uint)Environment.ProcessId)
                            ownSessions++;
                    }
                }
            }
            Console.WriteLine($"{phase}: devices={endpoints}, selected={mic.DeviceName}, capturing={mic.IsCapturing}, capture sessions={ownSessions}");
            if (mic.IsCapturing || ownSessions != 0)
                return 1;
            if (phase == "startup")
                mic.Reopen();
        }
        return 0;
    }

    private static int MicState()
    {
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        foreach (var d in enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
        {
            var v = d.AudioEndpointVolume;
            double sum = 0, peak = 0;
            long n = 0;
            using (var capture = new NAudio.CoreAudioApi.WasapiCapture(d, true, 50))
            {
                capture.DataAvailable += (_, e) =>
                {
                    for (int i = 0; i + 4 <= e.BytesRecorded; i += 4)
                    {
                        double s = BitConverter.ToSingle(e.Buffer, i);
                        sum += s * s;
                        peak = Math.Max(peak, Math.Abs(s));
                        n++;
                    }
                };
                capture.StartRecording();
                Thread.Sleep(1500);
                capture.StopRecording();
                Thread.Sleep(200);
            }
            Console.WriteLine($"{d.FriendlyName}: muted={v.Mute}, volume={v.MasterVolumeLevelScalar * 100:F0}%, " +
                              $"1.5 s via WasapiCapture: RMS {Math.Sqrt(sum / Math.Max(1, n)):F6}, peak {peak:F6}");
        }
        return 0;
    }

    /// <summary>Capture sessions another process has open, with their state (Active = the microphone is in use).</summary>
    private static int MicSessions(uint pid)
    {
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        int found = 0;
        foreach (var d in enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
        {
            var sessions = d.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                if (sessions[i].GetProcessID != pid)
                    continue;
                found++;
                Console.WriteLine($"{d.FriendlyName}: {sessions[i].State.ToString().Replace("AudioSessionState", "")}");
            }
        }
        if (found == 0)
            Console.WriteLine($"process {pid} has no capture sessions");
        return 0;
    }

    /// <summary>State of this process's audio sessions on the named capture device, as Windows reports it.</summary>
    private static string SessionState(string deviceName)
    {
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var device = enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active)
            .FirstOrDefault(d => d.FriendlyName == deviceName);
        if (device is null)
            return "no device";
        var sessions = device.AudioSessionManager.Sessions;
        var mine = Enumerable.Range(0, sessions.Count).Select(i => sessions[i])
            .Where(s => s.GetProcessID == (uint)Environment.ProcessId).Select(s => s.State.ToString().Replace("AudioSessionState", "")).ToList();
        return mine.Count == 0 ? "none" : string.Join(",", mine);
    }

    /// <summary>Feeds a file as 48 kHz stereo blocks through the recorder (decimator path) and compares with the 16 kHz path.</summary>
    private static int RecorderFile(string path, bool cpu)
    {
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-nostdin", "-i", path, "-f", "f32le", "-ac", "2", "-ar", "48000", "-" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var ms = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        var bytes = ms.ToArray();
        var stereo = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, stereo, 0, stereo.Length * 4);

        using var worker = new AsrWorker(() => LoadEngine(cpu)) { Log = Console.Error.WriteLine };
        worker.Ready.Wait();
        var source = new FileSource();
        var baseDir = Path.Combine(Path.GetTempPath(), "capswriter-recorder-test");
        using var recorder = new DictationRecorder(source, worker, () => TestSettings(baseDir));
        var finished = new TaskCompletionSource<RecordingInfo>();
        recorder.Finished += info => finished.TrySetResult(info);
        recorder.Begin();
        const int block = 480 * 2;
        for (int i = 0; i < stereo.Length; i += block)
            source.Push(stereo.AsSpan(i, Math.Min(block, stereo.Length - i)).ToArray(), 2);
        recorder.Finish();
        var info = finished.Task.Result;
        var viaRecorder = info.Recognition.Result.Text;
        var saved = info.Audio?.SaveAsync(viaRecorder, 20).Result;

        worker.Dispose();
        using var directEngine = LoadEngine(cpu);
        var direct = Recognize(directEngine, Decode(path, out _)).Formatted;
        Console.WriteLine($"recorder ({info.Seconds:F2}s): {viaRecorder}");
        Console.WriteLine($"direct:            {direct}");
        Console.WriteLine($"same text: {viaRecorder == direct}; saved {saved}");
        return 0;
    }

    private static int ChildCheck(string executable, string nativeDirectory)
    {
        var cases = new[] { "echo", "crash", "hang", "crash-start", "hang-start" };
        foreach (var mode in cases)
        {
            var watch = Stopwatch.StartNew();
            bool ok = false;
            string detail;
            try
            {
                using var child = new AsrChildTransport(executable, nativeDirectory,
                    new QwenAsrOptions { ModelDirectory = "unused" }, TimeSpan.FromSeconds(mode == "hang-start" ? 2 : 20),
                    Console.Error.WriteLine, mode);
                var result = child.Decode(new float[1600], "", "auto", TimeSpan.FromSeconds(2), CancellationToken.None);
                ok = mode == "echo" && result.Text == "诊断成功";
                if (mode == "echo")
                {
                    bool rejected = false;
                    try { child.Decode([float.NaN], "", "auto", TimeSpan.FromSeconds(2), CancellationToken.None); }
                    catch (ArgumentException) { rejected = true; }
                    ok &= rejected && child.Decode(new float[1600], "", "auto", TimeSpan.FromSeconds(2), CancellationToken.None).Text == "诊断成功";
                }
                detail = result.Text;
            }
            catch (Exception ex)
            {
                ok = mode != "echo";
                detail = ex.GetType().Name;
            }
            Console.WriteLine(JsonSerializer.Serialize(new { mode, ok, elapsed = watch.Elapsed.TotalSeconds, detail }));
            if (!ok) return 1;
        }
        using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            bool cancelled = false;
            try
            {
                using var child = new AsrChildTransport(executable, nativeDirectory,
                    new QwenAsrOptions { ModelDirectory = "unused" }, TimeSpan.FromSeconds(120),
                    diagnostic: "hang-start", cancellation: cancel.Token);
            }
            catch (OperationCanceledException) { cancelled = true; }
            Console.WriteLine(JsonSerializer.Serialize(new { mode = "cancel-startup", ok = cancelled }));
            if (!cancelled) return 1;
        }
        var modes = new List<bool>();
        using (var supervisor = new AsrProcessEngine(new QwenAsrOptions { ModelDirectory = "unused" }, (options, timeout) =>
        {
            modes.Add(options.UseDirectML || options.UseGpuDecoder);
            return new AsrChildTransport(executable, nativeDirectory, options, timeout, diagnostic: modes.Count <= 2 ? "crash" : "echo");
        }))
        {
            bool recovered = supervisor.DecodeSegment(new float[1600], "", "auto").Text == "诊断成功" && modes.SequenceEqual(new[] { true, true, false });
            Console.WriteLine(JsonSerializer.Serialize(new { mode = "supervisor-recovery", ok = recovered, modes }));
            if (!recovered) return 1;
        }
        var pidFile = Path.Combine(Path.GetTempPath(), "cw-child-owner-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            foreach (string argument in new[] { "asr-child-owner", executable, nativeDirectory, pidFile }) start.ArgumentList.Add(argument);
            using var owner = Process.Start(start)!;
            if (!owner.WaitForExit(30000) || owner.ExitCode != 0 || !File.Exists(pidFile)) return 1;
            int pid = int.Parse(File.ReadAllText(pidFile), System.Globalization.CultureInfo.InvariantCulture);
            bool gone;
            try { using var orphan = Process.GetProcessById(pid); gone = orphan.WaitForExit(5000); }
            catch (ArgumentException) { gone = true; }
            Console.WriteLine(JsonSerializer.Serialize(new { mode = "parent-exit-reclaims-child", ok = gone, pid }));
            if (!gone) return 1;
        }
        finally { if (File.Exists(pidFile)) File.Delete(pidFile); }
        return 0;
    }

    private static int IsolatedTranscribe(string executable, string nativeDirectory, string audioPath, bool cpu)
    {
        using var engine = new AsrProcessEngine(new QwenAsrOptions
        {
            ModelDirectory = ModelDir, UseDirectML = !cpu, UseGpuDecoder = !cpu,
        }, (options, timeout) => new AsrChildTransport(executable, nativeDirectory, options, timeout, Console.Error.WriteLine),
            Console.Error.WriteLine, detail => { if (detail is not null) Console.Error.WriteLine(detail); });
        var audio = Decode(audioPath, out _);
        var watch = Stopwatch.StartNew();
        var result = Recognize(engine, audio);
        Console.WriteLine(result.Formatted);
        Console.Error.WriteLine(JsonSerializer.Serialize(new { backend = engine.Info, seconds = audio.Length / 16000.0, elapsed = watch.Elapsed.TotalSeconds }));
        return 0;
    }

    private static QwenAsrEngine LoadEngine(bool cpu)
    {
        LlamaBackend.Log = (level, text) => { if (level >= 4) Console.Error.WriteLine($"[llama] {text}"); };
        var sw = Stopwatch.StartNew();
        var engine = QwenAsrEngine.Load(new QwenAsrOptions { ModelDirectory = ModelDir, UseDirectML = !cpu, UseGpuDecoder = !cpu },
            msg => Console.Error.WriteLine(msg));
        Console.Error.WriteLine($"engine loaded in {sw.Elapsed.TotalSeconds:F2}s (DirectML={engine.Encoder.UsesDirectML}, GPU decoder={engine.Decoder.UsesGpu}); " +
                                string.Join(", ", LlamaBackend.Devices().Select(d => $"{d.Name}: {d.Description}")));
        return engine;
    }

    private static float[] Decode(string path, out string sha256)
    {
        var psi = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "-v", "error", "-nostdin", "-i", path, "-f", "f32le", "-ac", "1", "-ar", "16000", "-" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var ms = new MemoryStream();
        var stderr = p.StandardError.ReadToEndAsync();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg failed: {stderr.Result}");
        var bytes = ms.ToArray();
        sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var samples = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 4);
        return samples;
    }

    private static (string Merged, string Formatted, List<string> Raw) Recognize(IAsrEngine engine, float[] audio)
    {
        var assembler = new TranscriptAssembler();
        var raws = new List<string>();
        foreach (var (start, end) in SegmentBuffer.Plan(audio.Length))
        {
            if (end - start < TranscriptAssembler.MinSegmentSamples)
                continue;
            var r = engine.DecodeSegment(audio.AsSpan(start, end - start), context: "", language: "auto");
            raws.Add(r.Text);
            assembler.Add(r.Text);
        }
        return (assembler.Text, assembler.Format(), raws);
    }

    private static int Transcribe(string path, bool cpu)
    {
        using var engine = LoadEngine(cpu);
        var audio = Decode(path, out _);
        var sw = Stopwatch.StartNew();
        var (_, formatted, _) = Recognize(engine, audio);
        Console.WriteLine(formatted);
        Console.Error.WriteLine($"{audio.Length / 16000.0:F1}s audio in {sw.Elapsed.TotalSeconds:F2}s");
        return 0;
    }

    private static int GoldenAsr(bool all, bool cpu)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(GoldenDir, "asr.json")));
        using var engine = LoadEngine(cpu);
        int total = 0, rawMismatch = 0, formattedMismatch = 0;
        double audioSeconds = 0, elapsed = 0;
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            if (!all && !c.GetProperty("quick").GetBoolean())
                continue;
            var file = c.GetProperty("file").GetString()!;
            var audio = Decode(Path.Combine(AudioDir, file), out var sha);
            if (sha != c.GetProperty("sha256").GetString())
            {
                Console.WriteLine($"SKIP {file}: decoded audio differs from the golden run");
                continue;
            }

            var sw = Stopwatch.StartNew();
            var (merged, formatted, raws) = Recognize(engine, audio);
            elapsed += sw.Elapsed.TotalSeconds;
            audioSeconds += audio.Length / 16000.0;
            total++;

            var expectedRaw = c.GetProperty("segments").EnumerateArray().Select(s => s.GetProperty("raw").GetString()!).ToList();
            bool rawOk = expectedRaw.SequenceEqual(raws);
            bool fmtOk = formatted == c.GetProperty("formatted").GetString();
            if (!rawOk) rawMismatch++;
            if (!fmtOk) formattedMismatch++;
            Console.WriteLine($"{(rawOk && fmtOk ? "OK  " : "DIFF")} {audio.Length / 16000.0,6:F1}s {sw.Elapsed.TotalSeconds,5:F2}s {file}");
            if (!rawOk)
            {
                for (int i = 0; i < Math.Max(expectedRaw.Count, raws.Count); i++)
                {
                    Console.WriteLine($"   expected[{i}]: {(i < expectedRaw.Count ? expectedRaw[i] : "<none>")}");
                    Console.WriteLine($"   actual[{i}]:   {(i < raws.Count ? raws[i] : "<none>")}");
                }
            }
            else if (!fmtOk)
            {
                Console.WriteLine($"   expected: {c.GetProperty("formatted").GetString()}");
                Console.WriteLine($"   actual:   {formatted}");
            }
        }
        Console.WriteLine($"{total} files, raw mismatches {rawMismatch}, formatted mismatches {formattedMismatch}, " +
                          $"{audioSeconds:F0}s audio in {elapsed:F1}s (RTF {elapsed / Math.Max(audioSeconds, 1e-9):F3})");
        return rawMismatch + formattedMismatch == 0 ? 0 : 1;
    }

    private static int GoldenFeatures()
    {
        var mel = new MelExtractor();
        using var melDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(GoldenDir, "mel.json")));
        foreach (var c in melDoc.RootElement.EnumerateArray())
        {
            var audio = Decode(Path.Combine(AudioDir, c.GetProperty("file").GetString()!), out _);
            var expected = ReadFloats(Path.Combine(GoldenDir, c.GetProperty("bin").GetString()!));
            var actual = mel.Compute(audio, out int frames);
            double maxDiff = 0;
            for (int i = 0; i < expected.Length; i++)
                maxDiff = Math.Max(maxDiff, Math.Abs(expected[i] - (float)actual[i]));
            Console.WriteLine($"mel {c.GetProperty("file").GetString()}: frames={frames} values={actual.Length}/{expected.Length} max|diff|={maxDiff:E2}");
        }

        using var encoder = new CapsWriter.Asr.Encoder.QwenAudioEncoder(
            Path.Combine(ModelDir, QwenAsrModel.FrontendFile), Path.Combine(ModelDir, QwenAsrModel.BackendFile), useDirectML: false);
        using var encDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(GoldenDir, "encoder.json")));
        foreach (var c in encDoc.RootElement.EnumerateArray())
        {
            var audio = Decode(Path.Combine(AudioDir, c.GetProperty("file").GetString()!), out _);
            var expected = ReadFloats(Path.Combine(GoldenDir, c.GetProperty("bin").GetString()!));
            var actual = encoder.Encode(audio, out int frames);
            double maxDiff = 0, maxAbs = 0;
            for (int i = 0; i < Math.Min(expected.Length, actual.Length); i++)
            {
                maxDiff = Math.Max(maxDiff, Math.Abs(expected[i] - actual[i]));
                maxAbs = Math.Max(maxAbs, Math.Abs(expected[i]));
            }
            Console.WriteLine($"encoder {c.GetProperty("file").GetString()}: frames={frames} values={actual.Length}/{expected.Length} max|diff|={maxDiff:E2} max|x|={maxAbs:F2}");
        }
        return 0;
    }

    private static float[] ReadFloats(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var f = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, f, 0, bytes.Length);
        return f;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "CapsWriterNext.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }
}
