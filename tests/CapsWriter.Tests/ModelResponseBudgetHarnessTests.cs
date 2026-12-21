using System.Net;
using System.Text;
using CapsWriter.Core.Llm;

namespace CapsWriter.Tests;

public class ModelResponseBudgetHarnessTests
{
    private static ChatRequest Request(int limit = 1024) => new()
    { BaseUrl = "https://example.invalid", Model = "fake", Messages = [new("user", "test")], ResponseByteLimit = limit };

    private sealed class UnknownLengthContent(Stream input) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => input.CopyToAsync(stream);
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(input);
        protected override void Dispose(bool disposing) { if (disposing) input.Dispose(); base.Dispose(disposing); }
    }
    private static HttpResponseMessage Chunked(string text, bool lie = false)
    {
        var content = new UnknownLengthContent(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        if (lie) content.Headers.ContentLength = 1;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteRejectsActualChunkedBytesEvenWhenTheHeaderLies(bool lie)
    {
        using var client = new ChatClient(new FakeServer(_ => Chunked(new string('x', 4096), lie)));
        var error = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Request()));
        Assert.Equal(LlmErrorKind.InvalidResponse, error.Kind);
    }

    [Fact]
    public async Task ZeroLimitStillUsesTheGlobalTwoMiBCap()
    {
        using var client = new ChatClient(new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(new string('x', ChatClient.DefaultResponseByteLimit + 1)) }));
        var error = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Request(0)));
        Assert.Equal(LlmErrorKind.InvalidResponse, error.Kind);
    }

    [Theory]
    [InlineData("data: ")]
    [InlineData(": keep-alive ")]
    public async Task HugeSingleSseLineIsStoppedBeforeItCanBeParsedOrOutput(string prefix)
    {
        using var client = new ChatClient(new FakeServer(_ => Chunked(prefix + new string('x', 4096))));
        var pieces = new List<string>();
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var piece in client.StreamAsync(Request())) pieces.Add(piece);
        });
        Assert.Equal(LlmErrorKind.InvalidResponse, error.Kind);
        Assert.Empty(pieces);
    }

    [Fact]
    public async Task CumulativeSseCommentsAlsoConsumeTheResponseBudget()
    {
        using var client = new ChatClient(new FakeServer(_ => Chunked(string.Concat(Enumerable.Repeat(": keepalive\n", 200)))));
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        { await foreach (var _ in client.StreamAsync(Request())) { } });
        Assert.Equal(LlmErrorKind.InvalidResponse, error.Kind);
    }

    [Fact]
    public async Task NormalCompletionAndStreamingRemainEquivalent()
    {
        using var complete = new ChatClient(new FakeServer(_ => GlossaryLearningHarnessTests.Completion("正常文本")));
        Assert.Equal("正常文本", await complete.CompleteAsync(Request()));
        using var streaming = new ChatClient(new FakeServer(_ => FakeServer.Sse("正", "常文本")));
        var result = new StringBuilder();
        await foreach (var piece in streaming.StreamAsync(Request())) result.Append(piece);
        Assert.Equal("正常文本", result.ToString());
    }

    [Fact]
    public async Task CancelledStreamingReadStillCancelsPromptly()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        using var client = new ChatClient(new FakeServer(_ => FakeServer.Sse("unused")) { Delay = TimeSpan.FromSeconds(10) });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        { await foreach (var _ in client.StreamAsync(Request(), stop.Token)) { } });
    }

    private sealed class PausingStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            // Deliberately ignore the token: the bounded adapter still must observe the caller's cancellation.
            return new ValueTask<int>(_pending.Task);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CancellationDuringAnActualResponseReadIsNotConvertedToAServiceFailure(bool streaming, bool errorResponse)
    {
        using var stop = new CancellationTokenSource();
        var input = new PausingStream();
        using var client = new ChatClient(new FakeServer(_ => new HttpResponseMessage(errorResponse ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
        { Content = new UnknownLengthContent(input) }));
        async Task Read()
        {
            if (streaming) { await foreach (var _ in client.StreamAsync(Request(), stop.Token)) { } }
            else await client.CompleteAsync(Request(), stop.Token);
        }
        var pending = Read();
        await input.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private static HttpResponseMessage Encoded(string json, Encoding encoding, string? charset = null, bool bom = false)
    {
        var bytes = (bom ? encoding.GetPreamble() : []).Concat(encoding.GetBytes(json)).ToArray();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = charset };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public async Task BoundedCompletionKeepsUtf8BomCompatibility()
    {
        const string json = "{\"choices\":[{\"message\":{\"content\":\"正常文本\"}}]}";
        using var client = new ChatClient(new FakeServer(_ => Encoded(json, new UTF8Encoding(true), bom: true)));
        Assert.Equal("正常文本", await client.CompleteAsync(Request()));
    }

    [Fact]
    public async Task BoundedModelListKeepsUtf8BomCompatibility()
    {
        using var client = new ChatClient(new FakeServer(_ => Encoded("{\"data\":[{\"id\":\"test-model\"}]}", new UTF8Encoding(true), bom: true)));
        Assert.Equal(["test-model"], await client.ListModelsAsync("https://example.invalid", "fake", false));
    }

    [Theory]
    [InlineData("iso-8859-1")]
    [InlineData("utf-16")]
    public async Task BoundedCompletionHonorsTheDeclaredNonUtf8Charset(string charset)
    {
        const string json = "{\"choices\":[{\"message\":{\"content\":\"café\"}}]}";
        using var client = new ChatClient(new FakeServer(_ => Encoded(json, Encoding.GetEncoding(charset), charset)));
        Assert.Equal("café", await client.CompleteAsync(Request()));
    }

    [Fact]
    public async Task StructuredErrorMessagesAreShortEvenWhenTheyFitTheBodyBudget()
    {
        using var client = new ChatClient(new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        { Content = new StringContent("{\"error\":{\"message\":\"" + new string('x', 5000) + "\"}}") }));
        var error = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Request(10000)));
        Assert.Equal(LlmErrorKind.Server, error.Kind);
        Assert.True(error.Message.Length < 400);
    }

    [Fact]
    public async Task ErrorBodiesCannotBypassTheBudget()
    {
        var response = Chunked(new string('x', 100000));
        response.StatusCode = HttpStatusCode.InternalServerError;
        using var client = new ChatClient(new FakeServer(_ => response));
        var error = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Request()));
        Assert.Equal(LlmErrorKind.Server, error.Kind);
        Assert.True(error.Message.Length < 1000);
    }
}
