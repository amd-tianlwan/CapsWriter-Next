using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace CapsWriter.Tests;

/// <summary>An OpenAI-compatible endpoint that answers with canned replies, in order (the last one repeats).</summary>
internal sealed class FakeServer(params Func<HttpRequestMessage, HttpResponseMessage>[] replies) : HttpMessageHandler
{
    public int Calls;
    public List<string> Bodies { get; } = new();
    public TimeSpan Delay { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
        var reply = replies[Math.Min(Calls, replies.Length - 1)];
        Calls++;
        if (Delay > TimeSpan.Zero)
            await Task.Delay(Delay, ct);
        return reply(request);
    }

    public static HttpResponseMessage Sse(params string[] pieces)
    {
        var sb = new StringBuilder(": keep-alive\n\n");
        foreach (var p in pieces)
            sb.Append("data: ").Append(new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = p } }) }.ToJsonString()).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream") };
    }
}
