using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CapsWriter.Core.Llm;

public sealed record ChatMessage(string Role, string Content);

public sealed record ChatRequest
{
    public LlmService? Service { get; init; }
    public required string BaseUrl { get; init; }
    public string ApiKey { get; init; } = "";
    public required string Model { get; init; }
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public double? Temperature { get; init; }
    public double? TopP { get; init; }
    public int MaxTokens { get; init; }
    public bool RequireCompleteStream { get; init; }
    public IReadOnlyList<string> Stop { get; init; } = [];
    public bool EnableThinking { get; init; }
    public ThinkingSwitch Thinking { get; init; }
    public bool OllamaNative { get; init; }
    /// <summary>Extra top-level request fields (role "额外请求参数"); they override the fields above.</summary>
    public JsonObject? Extra { get; init; }
    public bool JsonMode { get; init; }
    /// <summary>Called for every streamed chunk without answer text (the reasoning of a thinking model).</summary>
    public Action? OnActivity { get; init; }
    /// <summary>Response-body limit for all transports; zero uses the global cap.</summary>
    public int ResponseByteLimit { get; init; } = ChatClient.DefaultResponseByteLimit;
}

public enum LlmErrorKind
{
    Authentication,
    NotFound,
    RateLimit,
    BadRequest,
    Server,
    Network,
    Timeout,
    Cancelled,
    InvalidResponse,
}

public sealed class LlmException(LlmErrorKind kind, string message, int? status = null, Exception? inner = null)
    : Exception(message, inner)
{
    public LlmErrorKind Kind { get; } = kind;
    public int? Status { get; } = status;

    /// <summary>Short explanation for the indicator and the settings "测试" button.</summary>
    public string UserMessage => Kind switch
    {
        LlmErrorKind.Authentication => "API key 不对或没有权限",
        LlmErrorKind.NotFound => "API URL 或模型名不对",
        LlmErrorKind.RateLimit => "请求太频繁或额度不足",
        LlmErrorKind.BadRequest => $"请求参数有误：{Message}",
        LlmErrorKind.Server => "服务端出错，请稍后再试",
        LlmErrorKind.Network => "连不上服务，请检查网络、代理和 API URL",
        LlmErrorKind.Timeout => "服务响应超时",
        LlmErrorKind.Cancelled => "已取消",
        _ => $"服务返回了无法识别的内容：{Message}",
    };
}

/// <summary>Minimal chat client for OpenAI-compatible APIs (SSE streaming) and Ollama's native API.</summary>
public sealed class ChatClient : IDisposable
{
    public const int DefaultResponseByteLimit = 2 * 1024 * 1024;
    private static int ResponseLimit(int requested) => requested > 0 ? Math.Min(requested, DefaultResponseByteLimit) : DefaultResponseByteLimit;
    private readonly HttpClient _http;
    public ICodexClient Codex { get; init; } = new CodexClient();

    private async Task<string> CompleteCodexAsync(ChatRequest request, CancellationToken ct)
    {
        var system = string.Join("\n", request.Messages.Where(m => m.Role == "system").Select(m => m.Content));
        if (request.JsonMode) system += "\n严格只输出要求的 JSON，不加代码围栏和说明。";
        var text = string.Join("\n", request.Messages.Where(m => m.Role != "system").Select(m => m.Content));
        try
        {
            var service = request.Service!;
            var answer = service.CodexSession is { } session && session.Settings == service.Codex
                ? await session.AskAsync(new(system, text), ct).ConfigureAwait(false)
                : await Codex.AskAsync(service.Codex!, new(system, text), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (Encoding.UTF8.GetByteCount(answer.Text) > ResponseLimit(request.ResponseByteLimit))
                throw new LlmException(LlmErrorKind.InvalidResponse, "Codex 响应超过大小限制");
            ModelReported?.Invoke(answer.Model);
            return answer.Text;
        }
        catch (TimeoutException ex) { throw new LlmException(LlmErrorKind.Timeout, ex.Message, inner: ex); }
        catch (Exception ex) when (ex is not (LlmException or OperationCanceledException))
        {
            throw new LlmException(LlmErrorKind.InvalidResponse, ex.Message, inner: ex);
        }
    }

    /// <summary>The model id the service says answered (once per response; e.g. the version behind an alias).</summary>
    public event Action<string>? ModelReported;

    public ChatClient()
        : this(new SocketsHttpHandler
        {
            // Dictation pauses are usually longer than the 5 s default, which would cost a TLS handshake per sentence.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.All,
        })
    {
    }

    public ChatClient(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("CapsWriter-Next/1.0");
    }

    public static string ChatUrl(string baseUrl, bool ollama)
        => baseUrl.TrimEnd('/') + (ollama ? "/api/chat" : "/chat/completions");

    private static string ModelsUrl(string baseUrl, bool ollama)
        => baseUrl.TrimEnd('/') + (ollama ? "/api/tags" : "/models");

    internal static JsonObject BuildBody(ChatRequest r, bool stream)
    {
        var messages = new JsonArray();
        foreach (var m in r.Messages)
            messages.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });

        var body = new JsonObject { ["model"] = r.Model, ["messages"] = messages, ["stream"] = stream };
        if (r.OllamaNative)
        {
            var options = new JsonObject();
            if (r.Temperature is { } t) options["temperature"] = t;
            if (r.TopP is { } p) options["top_p"] = p;
            if (r.MaxTokens > 0) options["num_predict"] = r.MaxTokens;
            if (r.Stop.Count > 0) options["stop"] = new JsonArray(r.Stop.Select(s => (JsonNode)s).ToArray());
            body["options"] = options;
            body["think"] = r.EnableThinking;
            if (r.JsonMode) body["format"] = "json";
        }
        else
        {
            if (r.Temperature is { } t) body["temperature"] = t;
            if (r.TopP is { } p) body["top_p"] = p;
            if (r.MaxTokens > 0) body["max_tokens"] = r.MaxTokens;
            if (r.Stop.Count > 0) body["stop"] = new JsonArray(r.Stop.Select(s => (JsonNode)s).ToArray());
            if (r.JsonMode) body["response_format"] = new JsonObject { ["type"] = "json_object" };
            if (!r.EnableThinking)
            {
                switch (r.Thinking)
                {
                    case ThinkingSwitch.ThinkingType:
                        body["thinking"] = new JsonObject { ["type"] = "disabled" };
                        break;
                    case ThinkingSwitch.EnableThinking:
                        body["enable_thinking"] = false;
                        break;
                }
            }
        }

        if (r.Extra != null)
        {
            foreach (var (key, value) in r.Extra)
                body[key] = value?.DeepClone();
        }
        return body;
    }

    // Chinese prompts stay readable and about a third of the size when not escaped as \uXXXX.
    private static readonly JsonSerializerOptions BodyOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static HttpRequestMessage NewRequest(HttpMethod method, string url, string apiKey, JsonObject? body)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (body != null)
            req.Content = new StringContent(body.ToJsonString(BodyOptions), Encoding.UTF8, "application/json");
        return req;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct, int responseByteLimit = 0)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new LlmException(LlmErrorKind.Timeout, "connect timeout", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.Network, ex.Message, inner: ex);
        }

        if (resp.IsSuccessStatusCode)
            return resp;

        string detail;
        try
        {
            detail = await ReadContentAsync(resp.Content, responseByteLimit, ct).ConfigureAwait(false);
            detail = ExtractErrorMessage(detail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            resp.Dispose();
            throw;
        }
        catch
        {
            detail = resp.ReasonPhrase ?? "";
        }
        int status = (int)resp.StatusCode;
        resp.Dispose();
        var kind = status switch
        {
            401 or 403 => LlmErrorKind.Authentication,
            404 => LlmErrorKind.NotFound,
            429 or 402 => LlmErrorKind.RateLimit,
            >= 500 => LlmErrorKind.Server,
            _ => LlmErrorKind.BadRequest,
        };
        throw new LlmException(kind, $"HTTP {status}: {detail}", status);
    }

    private static string ExtractErrorMessage(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            var msg = node?["error"]?["message"]?.GetValue<string>() ?? node?["error"]?.GetValue<string>() ?? node?["message"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(msg))
                return msg.Length > 300 ? msg[..300] : msg;
        }
        catch
        {
        }
        return body.Length > 300 ? body[..300] : body;
    }

    /// <summary>Streams the content pieces of a chat completion.</summary>
    public async IAsyncEnumerable<string> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Service?.Lifetime ?? default);
        ct = lifetime.Token;
        ct.ThrowIfCancellationRequested();
        if (request.Service?.Codex != null)
        {
            yield return await CompleteCodexAsync(request, ct).ConfigureAwait(false);
            yield break;
        }
        if (request.Service is { FlashOnly: true }) request = request with { Model = "deepseek-flash" };
        using var req = NewRequest(HttpMethod.Post, ChatUrl(request.BaseUrl, request.OllamaNative), request.ApiKey, BuildBody(request, stream: true));
        int limit = ResponseLimit(request.ResponseByteLimit);
        using var resp = await SendAsync(req, ct, limit).ConfigureAwait(false);
        if (resp.Content.Headers.ContentLength is { } length && length > limit)
            throw new LlmException(LlmErrorKind.InvalidResponse, "模型响应超过大小限制");
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var bounded = new BoundedResponseStream(stream, limit);
        using var reader = new StreamReader(bounded, Encoding.UTF8);
        bool modelReported = ModelReported is null;

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new LlmException(LlmErrorKind.Network, ex.Message, inner: ex);
            }
            if (line == null)
            {
                if (request.RequireCompleteStream) throw new LlmException(LlmErrorKind.InvalidResponse, "响应流提前结束");
                yield break;
            }
            if (line.Length == 0)
                continue;

            string? piece;
            bool done;
            if (request.OllamaNative)
            {
                (piece, done) = ParseOllamaLine(line, request.RequireCompleteStream);
            }
            else
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue; // SSE comments (": keep-alive") and other fields
                var data = line[5..].Trim();
                if (data == "[DONE]")
                    yield break;
                (piece, done) = ParseOpenAiChunk(data, request.RequireCompleteStream);
                if (!modelReported && ModelOf(data) is { } model)
                {
                    modelReported = true;
                    ModelReported?.Invoke(model);
                }
            }
            if (!string.IsNullOrEmpty(piece))
                yield return piece;
            else
                request.OnActivity?.Invoke();
            if (done)
                yield break;
        }
    }

    internal static (string? Piece, bool Done) ParseOpenAiChunk(string data, bool requireComplete = false)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(data);
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrorKind.InvalidResponse, data.Length > 200 ? data[..200] : data, inner: ex);
        }
        if (node?["error"] is { } error)
            throw new LlmException(LlmErrorKind.Server, error["message"]?.ToString() ?? error.ToJsonString());
        // Some compatible providers send usage-only chunks with an empty choices array.
        var choice = node?["choices"] is JsonArray { Count: > 0 } choices ? choices[0] : null;
        // reasoning_content is deliberately ignored: only the answer is output.
        var content = choice?["delta"]?["content"]?.GetValue<string>();
        if (!requireComplete) return (content, false);
        var reason = choice?["finish_reason"]?.ToString();
        if (reason is { Length: > 0 } and not "stop")
            throw new LlmException(LlmErrorKind.InvalidResponse, "校对响应未完整结束");
        return (content, reason == "stop");
    }

    internal static string? ModelOf(string json)
    {
        try
        {
            return JsonNode.Parse(json)?["model"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static (string? Piece, bool Done) ParseOllamaLine(string line, bool requireComplete = false)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line);
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrorKind.InvalidResponse, line.Length > 200 ? line[..200] : line, inner: ex);
        }
        if (node?["error"] is { } error)
            throw new LlmException(LlmErrorKind.Server, error.ToString());
        var content = node?["message"]?["content"]?.GetValue<string>();
        bool done = node?["done"]?.GetValue<bool>() ?? false;
        if (requireComplete && done && node?["done_reason"]?.ToString() is { Length: > 0 } and not "stop")
            throw new LlmException(LlmErrorKind.InvalidResponse, "校对响应未完整结束");
        return (content, done);
    }

    private static async Task<string> ReadContentAsync(HttpContent content, int limit, CancellationToken ct)
    {
        limit = ResponseLimit(limit);
        if (content.Headers.ContentLength is { } length && length > limit)
            throw new LlmException(LlmErrorKind.InvalidResponse, "模型响应超过大小限制");
        await using var input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int read = await input.ReadAsync(buffer, ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > limit) throw new LlmException(LlmErrorKind.InvalidResponse, "模型响应超过大小限制");
            output.Write(buffer, 0, read);
        }
        // Keep HttpContent's existing BOM and declared-charset decoding after bounding the raw body.
        using var buffered = new ByteArrayContent(output.GetBuffer(), 0, checked((int)output.Length));
        buffered.Headers.ContentType = content.Headers.ContentType;
        return await buffered.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Non-streaming completion (used by the vocabulary learner).</summary>
    public async Task<string> CompleteAsync(ChatRequest request, CancellationToken ct = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Service?.Lifetime ?? default);
        ct = lifetime.Token;
        ct.ThrowIfCancellationRequested();
        if (request.Service?.Codex != null)
            return await CompleteCodexAsync(request, ct).ConfigureAwait(false);
        if (request.Service is { FlashOnly: true }) request = request with { Model = "deepseek-flash" };
        using var req = NewRequest(HttpMethod.Post, ChatUrl(request.BaseUrl, request.OllamaNative), request.ApiKey, BuildBody(request, stream: false));
        using var resp = await SendAsync(req, ct, request.ResponseByteLimit).ConfigureAwait(false);
        var text = await ReadContentAsync(resp.Content, request.ResponseByteLimit, ct).ConfigureAwait(false);
        try
        {
            var node = JsonNode.Parse(text);
            if (node?["model"] is JsonValue model && model.TryGetValue<string>(out var id))
                ModelReported?.Invoke(id);
            var content = request.OllamaNative
                ? node?["message"]?["content"]?.GetValue<string>()
                : node?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            return content ?? throw new LlmException(LlmErrorKind.InvalidResponse, text.Length > 200 ? text[..200] : text);
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrorKind.InvalidResponse, text.Length > 200 ? text[..200] : text, inner: ex);
        }
    }

    /// <summary>Model ids offered by the service (GET /models, or /api/tags for Ollama).</summary>
    public async Task<List<string>> ListModelsAsync(string baseUrl, string apiKey, bool ollama, CancellationToken ct = default)
    {
        using var req = NewRequest(HttpMethod.Get, ModelsUrl(baseUrl, ollama), apiKey, null);
        using var resp = await SendAsync(req, ct).ConfigureAwait(false);
        var json = await ReadContentAsync(resp.Content, DefaultResponseByteLimit, ct).ConfigureAwait(false);
        var node = JsonNode.Parse(json);
        var list = new List<string>();
        var items = ollama ? node?["models"]?.AsArray() : node?["data"]?.AsArray();
        if (items != null)
        {
            foreach (var item in items)
            {
                var id = (ollama ? item?["name"] : item?["id"])?.GetValue<string>();
                if (!string.IsNullOrEmpty(id))
                    list.Add(id);
            }
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    private readonly Dictionary<string, DateTime> _lastWarmup = new();
    private readonly Lock _warmupGate = new();

    /// <summary>Opens the connection in the background (at most every 30 s) so the TLS handshake happens while the user speaks.</summary>
    public void Warmup(string baseUrl, string apiKey, bool ollama, CancellationToken lifetime = default)
    {
        if (string.IsNullOrEmpty(baseUrl))
            return;
        lock (_warmupGate)
        {
            if (_lastWarmup.TryGetValue(baseUrl, out var last) && DateTime.UtcNow - last < TimeSpan.FromSeconds(30))
                return;
            _lastWarmup[baseUrl] = DateTime.UtcNow;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                cts.Token.ThrowIfCancellationRequested();
                using var req = NewRequest(HttpMethod.Get, ModelsUrl(baseUrl, ollama), apiKey, null);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    public void Dispose() => _http.Dispose();
}
