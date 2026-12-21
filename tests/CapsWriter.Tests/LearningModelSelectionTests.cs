using System.Net;
using System.Text.Json.Nodes;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Core.Memory;

namespace CapsWriter.Tests;

public sealed class LearningModelSelectionTests : IDisposable
{
    private const string LearnedReply = "{\"entries\":[{\"term\":\"vLLM\",\"aliases\":[\"VLM\"]}]}";
    private const string EmptyReply = "{\"entries\":[]}";
    private const string SensitiveError = "do-not-leak-error-response";
    private readonly string _home = Path.Combine(Path.GetTempPath(), "cw-learning-model-" + Guid.NewGuid().ToString("N"));

    private static ConfigStore Store(string learningModel = "learn-choice")
    {
        var config = new AppConfig();
        config.Llm.Provider = "qwen";
        config.Llm.BaseUrl = "https://example.invalid/compatible/v1";
        config.Llm.ApiKey = "fake-learning-key";
        config.Llm.Model = "polish-choice";
        config.Llm.LearnModel = learningModel;
        config.Llm.LearnDaily = true;
        return ConfigStore.Transient(config);
    }

    private DictationHistory Record(bool correction, long recordingId = 0)
    {
        var history = new DictationHistory(_home, "TEST");
        if (correction)
        {
            const string instruction = "把识别错的 VLM 改成 vLLM";
            history.Record(instruction, "用 vLLM 跑一下", polished: false, source: "用 VLM 跑一下", recordingId: recordingId,
                correction: EditCorrection.From(instruction, CorrectionLearningTests.Replacement()));
        }
        else history.Record("用 VLM 跑一下", "用 vLLM 跑一下");
        return history;
    }

    private static HttpResponseMessage Error(HttpStatusCode status = HttpStatusCode.NotFound)
        => new(status) { Content = new StringContent(SensitiveError) };

    private static string[] RequestedModels(FakeServer server) => server.Bodies.Select(body =>
        JsonNode.Parse(body)!["model"]!.GetValue<string>()).ToArray();

    private void AssertPending()
    {
        Assert.False(File.Exists(Path.Combine(_home, "learn_state.json")));
        Assert.False(File.Exists(Path.Combine(_home, "learn_edit_state.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothKindsOfLearningUseTheirOwnModelAndTheSharedProviderEndpointAndKey(bool correction)
    {
        var store = Store();
        var history = Record(correction);
        var server = new FakeServer(request =>
        {
            Assert.Equal("https://example.invalid/compatible/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("fake-learning-key", request.Headers.Authorization.Parameter);
            return GlossaryLearningHarnessTests.Completion(EmptyReply);
        });
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);

        var result = await learner.LearnAsync();

        Assert.Equal(["learn-choice"], RequestedModels(server));
        var body = JsonNode.Parse(Assert.Single(server.Bodies))!;
        Assert.False(body["enable_thinking"]!.GetValue<bool>());
        Assert.Equal("json_object", body["response_format"]!["type"]!.GetValue<string>());
        Assert.Contains(correction ? "最近的语音纠错：" : "最近的听写记录：", body["messages"]![1]!["content"]!.GetValue<string>());
        Assert.Contains("学习模型：learn-choice", result.Message);
        Assert.DoesNotContain("已回退", result.Message);
        Assert.Equal("polish-choice", store.Current.Llm.Model);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "polish-choice")]
    [InlineData(true, "polish-choice")]
    [InlineData(false, " polish-choice ")]
    [InlineData(true, " polish-choice ")]
    public async Task EmptyOrMatchingLearningModelNeverRetriesTheSamePolishingModel(bool correction, string learningModel)
    {
        var store = Store(learningModel);
        var history = Record(correction);
        var server = new FakeServer(_ => Error());
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);

        var failure = await Assert.ThrowsAsync<LlmException>(() => learner.LearnAsync());

        Assert.Equal(["polish-choice"], RequestedModels(server));
        Assert.DoesNotContain(SensitiveError, failure.Message);
        AssertPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FallbackNamesTheSuccessfulModelAndSafeFailureReasonEvenWithoutNewTerms(bool correction)
    {
        var store = Store();
        var history = Record(correction);
        var logs = new List<string>();
        var server = new FakeServer(_ => Error(), _ => GlossaryLearningHarnessTests.Completion(EmptyReply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client) { Log = logs.Add };

        var result = await learner.LearnAsync();

        Assert.Empty(result.Changed);
        Assert.Equal(["learn-choice", "polish-choice"], RequestedModels(server));
        Assert.Contains("学习模型 learn-choice 调用失败（接口或模型不可用），已回退到 polish-choice", result.Message);
        Assert.DoesNotContain(SensitiveError, result.Message);
        Assert.All(logs, line => Assert.DoesNotContain(SensitiveError, line));
        Assert.Equal("learn-choice", store.Current.Llm.LearnModel);
        await learner.LearnAsync();
        Assert.Equal(2, server.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothModelsFailingKeepsEvidencePendingAndTheNextAttemptStartsWithThePreferredModel(bool correction)
    {
        var store = Store();
        var history = Record(correction);
        var server = new FakeServer(_ => Error(), _ => Error(HttpStatusCode.ServiceUnavailable),
            _ => GlossaryLearningHarnessTests.Completion(LearnedReply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);

        var failure = await Assert.ThrowsAsync<LlmException>(() => learner.LearnAsync());

        Assert.Contains("待处理记录已保留", failure.Message);
        Assert.Contains("服务端出错", failure.Message);
        Assert.DoesNotContain(SensitiveError, failure.Message);
        Assert.Equal(["learn-choice", "polish-choice"], RequestedModels(server));
        Assert.Empty(store.Current.Glossary.Learned);
        AssertPending();

        Assert.Equal(["vLLM"], (await learner.LearnAsync()).Changed);
        Assert.Equal(["learn-choice", "polish-choice", "learn-choice"], RequestedModels(server));
    }

    private sealed class CancellationServer : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Block = true;
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Started.TrySetResult();
            if (Block) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return GlossaryLearningHarnessTests.Completion(LearnedReply);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationDoesNotFallbackOrConsumeEvidence(bool correction)
    {
        var store = Store();
        var history = Record(correction);
        using var server = new CancellationServer();
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        using var cancellation = new CancellationTokenSource();

        var learning = learner.LearnAsync(cancellation.Token);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learning);

        Assert.Equal(1, server.Calls);
        AssertPending();
        Assert.Empty(store.Current.Glossary.Learned);
        server.Block = false;
        Assert.Equal(["vLLM"], (await learner.LearnAsync()).Changed);
        Assert.Equal(2, server.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationReportedByTheClientDoesNotFallback(bool correction)
    {
        var store = Store();
        var history = Record(correction);
        var server = new FakeServer(_ => throw new LlmException(LlmErrorKind.Cancelled, SensitiveError));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);

        var failure = await Assert.ThrowsAsync<LlmException>(() => learner.LearnAsync());

        Assert.Equal(LlmErrorKind.Cancelled, failure.Kind);
        Assert.DoesNotContain(SensitiveError, failure.Message);
        Assert.Equal(["learn-choice"], RequestedModels(server));
        AssertPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceTimeoutFallsBackWithoutBeingMistakenForCallerCancellation(bool correction)
    {
        var store = Store();
        var history = Record(correction);
        var server = new FakeServer(_ => throw new OperationCanceledException(),
            _ => GlossaryLearningHarnessTests.Completion(EmptyReply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);

        var result = await learner.LearnAsync();

        Assert.Equal(["learn-choice", "polish-choice"], RequestedModels(server));
        Assert.Contains("服务响应超时", result.Message);
        Assert.Contains("已回退到 polish-choice", result.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundFallbackNotifiesOnceWhetherOrNotItAddsTerms(bool newTerms)
    {
        var store = Store();
        var history = Record(correction: true);
        var server = new FakeServer(_ => Error(), _ => GlossaryLearningHarnessTests.Completion(newTerms ? LearnedReply : EmptyReply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var notified = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int notifications = 0;
        learner.Learned += message => { Interlocked.Increment(ref notifications); notified.TrySetResult(message); };

        learner.Start();
        string message = await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next = await learner.LearnAutomaticCorrectionsAsync();

        Assert.Contains("已回退到 polish-choice", message);
        Assert.Empty(next.Changed);
        Assert.False(next.UsedFallback);
        Assert.Equal(1, notifications);
        Assert.Equal(2, server.Calls);
        Assert.Equal(newTerms ? 1 : 0, store.Current.Glossary.Learned.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DailyAutomaticLearningReportsFallbackEvenWithoutNewTerms(bool newTerms)
    {
        var store = Store();
        var history = Record(correction: false);
        var server = new FakeServer(_ => Error(), _ => GlossaryLearningHarnessTests.Completion(newTerms ? LearnedReply : EmptyReply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var notifications = new List<string>();
        learner.Learned += notifications.Add;

        var result = await learner.LearnAutomaticallyAsync();
        await learner.LearnAutomaticallyAsync();

        Assert.True(result.UsedFallback);
        Assert.Contains("已回退到 polish-choice", Assert.Single(notifications));
        Assert.Equal(2, server.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidJsonFallsBackAndTwoInvalidResponsesKeepEvidencePending(bool correction)
    {
        var store = Store();
        var history = Record(correction);
        var server = new FakeServer(_ => GlossaryLearningHarnessTests.Completion("invalid json"),
            _ => GlossaryLearningHarnessTests.Completion("{\"entries\":\"invalid\"}"),
            _ => GlossaryLearningHarnessTests.Completion("{\"entries\":[{\"term\":42,\"aliases\":[\"VLM\"]}]}"),
            _ => GlossaryLearningHarnessTests.Completion(LearnedReply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);

        var failure = await Assert.ThrowsAsync<LlmException>(() => learner.LearnAsync());

        Assert.Equal(LlmErrorKind.InvalidResponse, failure.Kind);
        Assert.Contains("返回内容无效", failure.Message);
        AssertPending();
        var result = await learner.LearnAsync();
        Assert.Equal(["vLLM"], result.Changed);
        Assert.Contains("已回退到 polish-choice", result.Message);
        Assert.Equal(["learn-choice", "polish-choice", "learn-choice", "polish-choice"], RequestedModels(server));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedBackgroundFallbackFailureNotifiesOnceAndAConfigurationChangeAllowsANewNotice(bool correction)
    {
        var store = Store();
        var history = Record(correction);
        var server = new FakeServer(_ => Error());
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var notifications = new List<string>();
        learner.Learned += notifications.Add;
        Task<GlossaryLearner.LearningRunResult> Run() => correction
            ? learner.LearnAutomaticCorrectionsAsync() : learner.LearnAutomaticallyAsync();

        await Assert.ThrowsAsync<LlmException>(Run);
        await Assert.ThrowsAsync<LlmException>(Run);

        Assert.Equal(4, server.Calls);
        string notice = Assert.Single(notifications);
        Assert.Contains("学习模型 learn-choice 调用失败（接口或模型不可用）", notice);
        Assert.Contains("回退模型 polish-choice 也失败（接口或模型不可用）", notice);
        Assert.DoesNotContain(SensitiveError, notice);
        AssertPending();
        store.Update(c => c.Llm.LearnModel = "another-learning-model");
        await Assert.ThrowsAsync<LlmException>(Run);
        Assert.Equal(2, notifications.Count);
        Assert.Contains("another-learning-model", notifications[1]);
    }

    [Fact]
    public async Task ASuccessfulRequestResetsBackgroundFailureNotificationDeduplication()
    {
        var store = Store();
        var history = Record(correction: true);
        var server = new FakeServer(_ => Error(), _ => Error(),
            _ => GlossaryLearningHarnessTests.Completion(EmptyReply), _ => Error());
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var notifications = new List<string>();
        learner.Learned += notifications.Add;

        await Assert.ThrowsAsync<LlmException>(() => learner.LearnAutomaticCorrectionsAsync());
        await learner.LearnAutomaticCorrectionsAsync();
        Assert.Single(notifications);
        Record(correction: true, recordingId: 1);
        await Assert.ThrowsAsync<LlmException>(() => learner.LearnAutomaticCorrectionsAsync());

        Assert.Equal(2, notifications.Count);
        Assert.Equal(notifications[0], notifications[1]);
        Assert.Equal(5, server.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterDictationFailurePreservesTheAlreadyCommittedCorrectionResultAndItsFallbackNotice(bool automatic)
    {
        var store = Store();
        var history = Record(correction: true);
        history.Record("用 VLM 跑一下", "用 vLLM 跑一下");
        var server = new FakeServer(_ => Error(), _ => GlossaryLearningHarnessTests.Completion(LearnedReply),
            _ => Error(), _ => Error(HttpStatusCode.ServiceUnavailable), _ => GlossaryLearningHarnessTests.Completion(EmptyReply));
        using var client = new ChatClient(server);
        using var learner = new GlossaryLearner(store, history, client);
        var notifications = new List<string>();
        learner.Learned += notifications.Add;

        var failure = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (automatic) await learner.LearnAutomaticallyAsync();
            else await learner.LearnAsync();
        });

        Assert.Contains("纠错学习：新增或补充 1 条", failure.Message);
        Assert.Contains("已回退到 polish-choice", failure.Message);
        Assert.Contains("回退模型 polish-choice 也失败（服务端出错）", failure.Message);
        Assert.DoesNotContain(SensitiveError, failure.Message);
        Assert.Single(store.Current.Glossary.Learned);
        Assert.True(File.Exists(Path.Combine(_home, "learn_edit_state.json")));
        Assert.False(File.Exists(Path.Combine(_home, "learn_state.json")));
        if (automatic) Assert.Equal(failure.Message, Assert.Single(notifications));
        else Assert.Empty(notifications);
        await learner.LearnAsync();
        Assert.Equal(5, server.Calls);
        Assert.True(File.Exists(Path.Combine(_home, "learn_state.json")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_home)) Directory.Delete(_home, true);
    }
}
