using System.Text.Json.Nodes;

namespace CapsWriter.Tests;

public sealed partial class DictationPipelineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PolishingAndEditingUseTheCurrentPolishingModelAndSharedService(bool editing)
    {
        var urls = new List<string>();
        var keys = new List<string?>();
        var server = new FakeServer(request =>
        {
            urls.Add(request.RequestUri!.AbsoluteUri);
            keys.Add(request.Headers.Authorization?.Parameter);
            return FakeServer.Sse(editing ? FixVlm : "Can you send me the slides?");
        });
        using var pipeline = Create(server, c =>
        {
            c.Llm.Provider = "custom";
            c.Llm.BaseUrl = "https://models.example.invalid/v1";
            c.Llm.ApiKey = "shared-test-key";
            c.Llm.Model = "polish-first";
            c.Llm.LearnModel = "learn-first";
        });

        async Task Process() => await pipeline.ProcessAsync(editing
            ? Instruction("把 VLM 改成 vLLM", Selected("用 VLM 跑一下"))
            : Recognized("can you send me the slides"));

        await Process();
        _store.Update(c => c.Llm.LearnModel = "learn-next");
        await Process();
        _store.Update(c => c.Llm.Model = "polish-next");
        await Process();

        Assert.Equal(["polish-first", "polish-first", "polish-next"], server.Bodies
            .Select(body => JsonNode.Parse(body)!["model"]!.GetValue<string>()));
        Assert.All(urls, url => Assert.Equal("https://models.example.invalid/v1/chat/completions", url));
        Assert.All(keys, key => Assert.Equal("shared-test-key", key));
        Assert.Equal(3, _output.Events.Count);
        Assert.All(_output.Events, value => Assert.Equal(editing
            ? "replace:用 vLLM 跑一下" : "paste:Can you send me the slides?", value));
    }
}
