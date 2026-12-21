using CapsWriter.Asr;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Text;
using CapsWriter.Platform.Audio;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class LastOutputTests : IDisposable
{
    private sealed class RecordingOutput : ITextOutput
    {
        public List<string> Written { get; } = [];
        public List<string> Copied { get; } = [];
        public bool ClipboardBusy { get; set; }

        public Task OutputAsync(string text, OutputSettings output, string app, bool? paste = null, CancellationToken ct = default)
        {
            if (text.Length > 0)
                Written.Add(text);
            return Task.CompletedTask;
        }

        public Task TypeAsync(string text, CancellationToken ct = default) => throw new InvalidOperationException("Unexpected streaming output");
        public Task PasteAsync(string text, bool restoreClipboard, CancellationToken ct = default) => throw new InvalidOperationException("Unexpected paste");

        public Task CopyAsync(string text, CancellationToken ct = default)
        {
            if (ClipboardBusy)
                throw new System.Runtime.InteropServices.ExternalException("Clipboard is busy");
            Copied.Add(text);
            return Task.CompletedTask;
        }

        public Task<ReplaceOutcome> ReplaceSelectionAsync(SelectedText selection, string text, bool restoreClipboard, CancellationToken ct = default)
            => throw new InvalidOperationException("The selection must stay unchanged");
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cw-last-output-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingOutput _output = new();
    private readonly List<DictationUpdate> _updates = [];
    private static readonly DateTime Start = new(2026, 10, 30, 10, 0, 0);
    private const string Previous = "这是第一次听写的结果";

    private DictationPipeline Create(string reply)
    {
        var config = ConfigStore.Load(Path.Combine(_dir, "config.json"));
        config.Update(c =>
        {
            c.Llm.Enabled = false;
            c.Llm.ApiKey = "test-key";
            c.Llm.BaseUrl = "https://example.invalid";
            c.Llm.FirstTokenSeconds = 10;
            c.Llm.HistoryPreload = 0;
            c.General.SaveAudio = false;
        });
        var processor = new TextProcessor();
        processor.Update(config.Current.Hotwords);
        var server = new FakeServer(_ => FakeServer.Sse(reply));
        var pipeline = new DictationPipeline(config, processor, _output, new LlmRunner(new ChatClient(server)),
            new DictationHistory(Path.Combine(_dir, "history"), "TEST"), _dir)
        {
            ForegroundAppName = () => "Code.exe",
            ForegroundTitle = () => "",
        };
        pipeline.Updated += _updates.Add;
        return pipeline;
    }

    private static RecordingInfo Recognized(string text, SelectedText? selection = null) =>
        new(Start, 3, Task.FromResult(new AsrSessionResult { Text = text, RawText = text }), null,
            selection is null ? null : new EditRequest(selection));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAnswerBecomesTheLatestCopyableResultAfterAnEarlierDictation(bool clipboardBusy)
    {
        const string answer = "意思是瓶颈变成了显存带宽。";
        using var pipeline = Create("""{"mode":"answer","text":"意思是瓶颈变成了显存带宽。"}""");
        await pipeline.ProcessAsync(Recognized(Previous));
        Assert.Equal(Previous, pipeline.LastOutput);
        _output.ClipboardBusy = clipboardBusy;

        await pipeline.ProcessAsync(Recognized("这句话是什么意思", new SelectedText
        {
            Text = "长上下文下会变成 memory bound。", Window = 7, App = "Code.exe", Replaceable = true,
        }));

        Assert.Equal(answer, pipeline.LastOutput);
        Assert.Equal(answer, _updates[^1].Text);
        Assert.True(_updates[^1].Answer);
        Assert.Equal(!clipboardBusy, _updates[^1].Copied);
        Assert.Equal([Previous], _output.Written);
        Assert.Equal(clipboardBusy ? [] : new[] { answer }, _output.Copied);
    }

    [Fact]
    public async Task AnEditThatChangesNothingPreservesThePreviousCopyableResult()
    {
        using var pipeline = Create("""{"mode":"keep","text":"选中的文字里没有 SGLang。"}""");
        await pipeline.ProcessAsync(Recognized(Previous));
        await pipeline.ProcessAsync(Recognized("把 SGLang 改成 vLLM", new SelectedText
        {
            Text = "明天开会", Window = 7, App = "Code.exe", Replaceable = true,
        }));

        Assert.Equal(Previous, pipeline.LastOutput);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
        Assert.Empty(_updates[^1].Text);
        Assert.Equal([Previous], _output.Written);
        Assert.Empty(_output.Copied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptyRecognitionPreservesThePreviousCopyableResultWithoutOutputtingIt(bool unavailableSelection)
    {
        using var pipeline = Create("unused");
        await pipeline.ProcessAsync(Recognized(Previous));
        await pipeline.ProcessAsync(Recognized("", unavailableSelection ? SelectedText.Unknown("无法判断选区") : null));

        Assert.Equal(Previous, pipeline.LastOutput);
        Assert.Equal(DictationStage.Done, _updates[^1].Stage);
        Assert.Empty(_updates[^1].Text);
        Assert.Equal([Previous], _output.Written);
        Assert.Empty(_output.Copied);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
