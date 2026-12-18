using System.Diagnostics;
using System.Net;
using System.Text;
using CloudJump.Brain;
using CloudJump.Brain.Decider;
using CloudJump.Brain.Planner;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// Chain + model-backed decider tests. Test doubles follow the
/// FakeProviderTests pattern: a planner client that always fails, one that
/// is slow (hop-timeout degradation), and FakeProvider with scripted JSON.
/// </summary>
public sealed class DeciderChainTests
{
    private static PlannerResponse RiskyJsonResponse() =>
        new("""{"type":"is_risky","is_risky":true,"confidence":0.9,"reason":"irreversible"}""", null, "stop", new Usage(1, 1));

    private static PlannerResponse StepDoneJsonResponse() =>
        new("""{"type":"step_done","is_done":true,"confidence":0.7,"reason":"marker found"}""", null, "stop", new Usage(1, 1));

    private static PlannerResponse PlanStaleJsonResponse() =>
        new("""{"type":"plan_stale","is_stale":false,"confidence":0.6}""", null, "stop", new Usage(1, 1));

    private static DeciderConfig FakeConfig() => new() { Provider = "fake:test-model" };

    private static PlannerConfig FakePlannerConfig() => PlannerConfig.CreateFake("test-model");

    [Fact]
    public async Task AllModelsDown_HeuristicStillAnswersRisky()
    {
        // Hard requirement (DESIGN §9): the safety gate must work when every
        // model is down.
        var chain = new DeciderChain(
            new LocalModelDecider(new FailingPlannerClient(), FakeConfig()),
            new PlannerStructuredDecider(new FailingPlannerClient(), FakePlannerConfig()),
            new HeuristicDecider());

        var answer = await chain.AskAsync(new RiskyQuestion("Delete the temp files", null));

        var risky = Assert.IsType<RiskyAnswer>(answer);
        Assert.True(risky.IsRisky);
        Assert.Equal("heuristic", answer.AnsweredBy);
    }

    [Fact]
    public async Task AllModelsDown_HeuristicStillAnswersSpeechForMe()
    {
        var chain = new DeciderChain(
            new LocalModelDecider(new FailingPlannerClient(), FakeConfig()),
            new PlannerStructuredDecider(new FailingPlannerClient(), FakePlannerConfig()),
            new HeuristicDecider());

        var answer = await chain.AskAsync(new SpeechForMeQuestion("cloud jump, open the browser", "cloud jump", false));

        var speech = Assert.IsType<SpeechForMeAnswer>(answer);
        Assert.True(speech.IsForMe);
        Assert.Equal("heuristic", answer.AnsweredBy);
    }

    [Fact]
    public async Task RiskyFloor_MergedEvenWhenModelSaysSafe()
    {
        // A decider may only ADD caution: when the model says "safe" but the
        // heuristic floor flags risky keywords, the merged answer is risky.
        var fake = new FakeProvider();
        fake.PushResponse(new FakeProviderResponse(
            """{"type":"is_risky","is_risky":false,"confidence":0.9}""", null, "stop", new Usage(1, 1)));
        var chain = new DeciderChain(
            new LocalModelDecider(fake, FakeConfig()),
            planner: null,
            new HeuristicDecider());

        var answer = await chain.AskAsync(new RiskyQuestion("Delete the old logs", null));

        var risky = Assert.IsType<RiskyAnswer>(answer);
        Assert.True(risky.IsRisky);
        Assert.Contains("local-model", risky.AnsweredBy);
        Assert.Contains("heuristic", risky.AnsweredBy);
    }

    [Fact]
    public async Task HealthyLocalModel_Wins_AndPlannerNeverCalled()
    {
        var localFake = new FakeProvider();
        localFake.PushResponse(new FakeProviderResponse(
            """{"type":"step_done","is_done":true,"confidence":0.8}""", null, "stop", new Usage(1, 1)));
        var plannerFake = new FakeProvider();
        var chain = new DeciderChain(
            new LocalModelDecider(localFake, FakeConfig()),
            new PlannerStructuredDecider(plannerFake, FakePlannerConfig()),
            new HeuristicDecider());

        var answer = await chain.AskAsync(new StepDoneQuestion("Click submit", "Dialog closed"));

        var step = Assert.IsType<StepDoneAnswer>(answer);
        Assert.True(step.IsDone);
        Assert.Equal("local-model", answer.AnsweredBy);
        Assert.Empty(plannerFake.GetRecordedRequests());
    }

    [Fact]
    public async Task LocalModelDown_PlannerAnswers()
    {
        var plannerFake = new FakeProvider();
        plannerFake.PushResponse(new FakeProviderResponse(
            """{"type":"plan_stale","is_stale":false,"confidence":0.6}""", null, "stop", new Usage(1, 1)));
        var chain = new DeciderChain(
            new LocalModelDecider(new FailingPlannerClient(), FakeConfig()),
            new PlannerStructuredDecider(plannerFake, FakePlannerConfig()),
            new HeuristicDecider());

        var answer = await chain.AskAsync(new PlanStaleQuestion("plan: 5 steps", 10, null));

        Assert.Equal("planner-structured", answer.AnsweredBy);
    }

    [Fact]
    public async Task HopTimeout_DegradesToNextHopQuickly()
    {
        // Local hop is slow; the chain's per-hop timeout must cut it off and
        // fall through instead of waiting for the full response.
        var plannerFake = new FakeProvider();
        plannerFake.PushResponse(new FakeProviderResponse(
            """{"type":"step_done","is_done":true,"confidence":0.7}""", null, "stop", new Usage(1, 1)));
        var chain = new DeciderChain(
            new LocalModelDecider(new SlowPlannerClient(delayMs: 10_000), FakeConfig()),
            new PlannerStructuredDecider(plannerFake, FakePlannerConfig()),
            new HeuristicDecider(),
            hopTimeoutMilliseconds: 50);

        var sw = Stopwatch.StartNew();
        var answer = await chain.AskAsync(new StepDoneQuestion("Click submit", "Dialog closed"));
        sw.Stop();

        Assert.Equal("planner-structured", answer.AnsweredBy);
        Assert.True(sw.ElapsedMilliseconds < 5_000, $"chain waited {sw.ElapsedMilliseconds}ms for the slow hop");
    }

    [Fact]
    public async Task BothHopsTimeout_HeuristicAnswers()
    {
        var chain = new DeciderChain(
            new LocalModelDecider(new SlowPlannerClient(delayMs: 10_000), FakeConfig()),
            new PlannerStructuredDecider(new SlowPlannerClient(delayMs: 10_000), FakePlannerConfig()),
            new HeuristicDecider(),
            hopTimeoutMilliseconds: 50);

        var answer = await chain.AskAsync(new PlanStaleQuestion("plan: 5 steps", 400, null));

        var stale = Assert.IsType<PlanStaleAnswer>(answer);
        Assert.True(stale.IsStale);
        Assert.Equal("heuristic", answer.AnsweredBy);
    }

    [Fact]
    public async Task OuterCancellation_Propagates()
    {
        var chain = new DeciderChain(
            new LocalModelDecider(new FailingPlannerClient(), FakeConfig()),
            new PlannerStructuredDecider(new FailingPlannerClient(), FakePlannerConfig()),
            new HeuristicDecider());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => chain.AskAsync(new RiskyQuestion("Delete the temp files", null), cts.Token));
    }

    [Fact]
    public async Task MalformedModelJson_DegradesToHeuristic()
    {
        var fake = new FakeProvider();
        fake.PushResponse(new FakeProviderResponse("not json at all", null, "stop", new Usage(1, 1)));
        var chain = new DeciderChain(new LocalModelDecider(fake, FakeConfig()), planner: null, new HeuristicDecider());

        var answer = await chain.AskAsync(new RiskyQuestion("Open notepad", null));

        var risky = Assert.IsType<RiskyAnswer>(answer);
        Assert.False(risky.IsRisky);
        Assert.Equal("heuristic", answer.AnsweredBy);
    }

    [Fact]
    public async Task TypeMismatchedModelJson_DegradesToHeuristic()
    {
        // Model answered the wrong bounded question — a protocol violation.
        var fake = new FakeProvider();
        fake.PushResponse(new FakeProviderResponse(
            """{"type":"step_done","is_done":true,"confidence":0.7}""", null, "stop", new Usage(1, 1)));
        var chain = new DeciderChain(new LocalModelDecider(fake, FakeConfig()), planner: null, new HeuristicDecider());

        var answer = await chain.AskAsync(new RiskyQuestion("Open notepad", null));

        Assert.Equal("heuristic", answer.AnsweredBy);
    }
}

public sealed class ModelDeciderTests
{
    private static DeciderConfig FakeConfig() => new() { Provider = "fake:test-model" };

    private static PlannerConfig FakePlannerConfig() => PlannerConfig.CreateFake("test-model");

    [Fact]
    public async Task LocalModelDecider_ParsesScriptedAnswer()
    {
        var fake = new FakeProvider();
        fake.PushResponse(new FakeProviderResponse(
            """{"type":"is_risky","is_risky":true,"confidence":0.9,"reason":"irreversible"}""", null, "stop", new Usage(1, 1)));
        var decider = new LocalModelDecider(fake, FakeConfig());

        var answer = await decider.AskAsync(new RiskyQuestion("Delete the temp files", null));

        var risky = Assert.IsType<RiskyAnswer>(answer);
        Assert.True(risky.IsRisky);
        Assert.Equal("local-model", answer.AnsweredBy);
        Assert.Equal("irreversible", answer.Reason);
    }

    [Fact]
    public async Task LocalModelDecider_MalformedJson_ThrowsJsonException()
    {
        var fake = new FakeProvider();
        fake.PushResponse(new FakeProviderResponse("not json", null, "stop", new Usage(1, 1)));
        var decider = new LocalModelDecider(fake, FakeConfig());

        var ex = await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(
            () => decider.AskAsync(new RiskyQuestion("Delete", null)));
        Assert.IsAssignableFrom<System.Text.Json.JsonException>(ex);
    }

    [Fact]
    public async Task LocalModelDecider_TypeMismatch_ThrowsInvalidOperation()
    {
        var fake = new FakeProvider();
        fake.PushResponse(new FakeProviderResponse(
            """{"type":"step_done","is_done":true,"confidence":0.7}""", null, "stop", new Usage(1, 1)));
        var decider = new LocalModelDecider(fake, FakeConfig());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => decider.AskAsync(new RiskyQuestion("Delete", null)));
    }

    [Fact]
    public async Task LocalModelDecider_RequestUsesConfiguredModel()
    {
        var fake = new FakeProvider();
        fake.PushResponse(new FakeProviderResponse(
            """{"type":"is_risky","is_risky":false,"confidence":0.5}""", null, "stop", new Usage(1, 1)));
        var config = new DeciderConfig { Provider = "fake:test-model", ModelOverride = "small-model" };
        var decider = new LocalModelDecider(fake, config);

        await decider.AskAsync(new RiskyQuestion("Open notepad", null));

        var recorded = Assert.Single(fake.GetRecordedRequests());
        Assert.Equal("small-model", recorded.Model);
        Assert.Equal(0.0, recorded.Temperature, 5);
    }

    [Fact]
    public async Task PlannerStructuredDecider_ParsesScriptedAnswer()
    {
        var fake = new FakeProvider();
        fake.PushResponse(new FakeProviderResponse(
            """{"type":"step_done","is_done":true,"confidence":0.7}""", null, "stop", new Usage(1, 1)));
        var decider = new PlannerStructuredDecider(fake, FakePlannerConfig());

        var answer = await decider.AskAsync(new StepDoneQuestion("Click submit", "Dialog closed"));

        var step = Assert.IsType<StepDoneAnswer>(answer);
        Assert.True(step.IsDone);
        Assert.Equal("planner-structured", answer.AnsweredBy);
        Assert.Single(fake.GetRecordedRequests());
    }

    [Fact]
    public void LocalModelDecider_CreateFromConfig_RejectsNonOpenAiProvider()
    {
        Assert.Throws<ArgumentException>(() =>
            LocalModelDecider.CreateFromConfig(new DeciderConfig { Provider = "fake:test-model" }));
    }

    [Fact]
    public async Task WireRequest_CarriesResponseFormatJsonSchema()
    {
        // The OpenAI-compatible wire must include response_format.json_schema
        // so the local model is structurally constrained.
        string? capturedBody = null;
        var handler = new StubHttpHandler(_ =>
        {
            capturedBody = _.Body;
            return (200, """{"id":"c1","choices":[{"message":{"role":"assistant","content":"{\"type\":\"is_risky\",\"is_risky\":false,\"confidence\":0.5}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1}}""");
        });
        var client = new OpenAiCompatibleClient(
            new OpenAiCompatibleClientOptions { BaseUrl = "http://127.0.0.1:9" },
            new HttpClient(handler));
        var decider = new LocalModelDecider(
            new PlannerClientAdapter(client),
            new DeciderConfig { Provider = "openai-compatible:qwen2.5-coder-3b" });

        var answer = await decider.AskAsync(new RiskyQuestion("Open notepad", null));

        var risky = Assert.IsType<RiskyAnswer>(answer);
        Assert.False(risky.IsRisky);
        Assert.NotNull(capturedBody);
        Assert.Contains("response_format", capturedBody);
        Assert.Contains("json_schema", capturedBody);
        Assert.Contains("is_risky", capturedBody);
        Assert.Contains("qwen2.5-coder-3b", capturedBody);
    }
}

/// <summary>A planner client that always throws — simulates a dead model/endpoint.</summary>
internal sealed class FailingPlannerClient : IPlannerClient
{
    public Task<PlannerResponse> CompleteAsync(PlannerRequest request, CancellationToken ct = default) =>
        Task.FromException<PlannerResponse>(
            new ProviderUnreachableException("http://127.0.0.1:9999", "simulated: model down"));

    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct = default) =>
        Task.FromException<ProviderCapabilities>(
            new ProviderUnreachableException("http://127.0.0.1:9999", "simulated: model down"));
}

/// <summary>A planner client that stalls longer than any hop timeout.</summary>
internal sealed class SlowPlannerClient : IPlannerClient
{
    private readonly int _delayMs;

    public SlowPlannerClient(int delayMs) => _delayMs = delayMs;

    public async Task<PlannerResponse> CompleteAsync(PlannerRequest request, CancellationToken ct = default)
    {
        await Task.Delay(_delayMs, ct);
        return new PlannerResponse("{}", null, "stop", new Usage(1, 1));
    }

    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct = default) =>
        Task.FromResult(new ProviderCapabilities(false, false, null));
}

/// <summary>Captures the raw request body and returns a canned response.</summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Func<CapturedRequest, (int Status, string Body)> _responder;

    public StubHttpHandler(Func<CapturedRequest, (int Status, string Body)> responder) => _responder = responder;

    public sealed record CapturedRequest(string Body);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        var (status, responseBody) = _responder(new CapturedRequest(body));
        return new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
        };
    }
}