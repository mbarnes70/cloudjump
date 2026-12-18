using CloudJump.Brain;
using Xunit;

namespace CloudJump.Brain.Tests;

public sealed class FakeProviderTests
{
    [Fact]
    public void Constructor_CreatesEmptyProvider()
    {
        var provider = new FakeProvider();

        Assert.Equal(0, provider.PendingResponses);
        Assert.Equal(0, provider.RecordedRequestsCount);
    }

    [Fact]
    public void PushResponse_IncrementsPendingResponses()
    {
        var provider = new FakeProvider();
        var response = new FakeProviderResponse("Hello", null, "stop", new Usage(10, 20));

        provider.PushResponse(response);

        Assert.Equal(1, provider.PendingResponses);
    }

    [Fact]
    public async Task CompleteAsync_PopsResponseFromQueue_ReturnsIt()
    {
        var provider = new FakeProvider();
        var scripted = new FakeProviderResponse("Scripted response", null, "stop", new Usage(5, 15));
        provider.PushResponse(scripted);

        var req = new PlannerRequest(
            messages: [ChatMessage.User("Test")],
            model: "fake-model");

        var result = await provider.CompleteAsync(req, CancellationToken.None);

        Assert.Equal("Scripted response", result.Content);
        Assert.Equal(0, provider.PendingResponses);
        Assert.Equal(1, provider.RecordedRequestsCount);
    }

    [Fact]
    public async Task CompleteAsync_WhenQueueEmpty_ReturnsDefaultResponse()
    {
        var provider = new FakeProvider();

        var req = new PlannerRequest(
            messages: [ChatMessage.User("Test")],
            model: "fake-model");

        var result = await provider.CompleteAsync(req, CancellationToken.None);

        Assert.Equal("This is a default response from the fake provider.", result.Content);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal(1, provider.RecordedRequestsCount);
    }

    [Fact]
    public async Task CompleteAsync_RecordsReceivedRequest()
    {
        var provider = new FakeProvider();
        var req = new PlannerRequest(
            messages: [ChatMessage.User("User message"), ChatMessage.Assistant("Assistant reply")],
            model: "test-model",
            temperature: 0.5);

        await provider.CompleteAsync(req, CancellationToken.None);

        var recorded = provider.GetRecordedRequests();
        Assert.Single(recorded);
        Assert.Equal("Assistant reply", recorded[0].Message);
        Assert.Equal("test-model", recorded[0].Model);
        Assert.Equal(0.5, recorded[0].Temperature);
    }

    [Fact]
    public async Task CompleteAsync_MultipleCalls_RecordsAllRequests()
    {
        var provider = new FakeProvider();
        provider.PushResponse(new FakeProviderResponse("R1", null, "stop", new Usage(0, 0)));
        provider.PushResponse(new FakeProviderResponse("R2", null, "stop", new Usage(0, 0)));

        await provider.CompleteAsync(new PlannerRequest([ChatMessage.User("Q1")], "m1"), CancellationToken.None);
        await provider.CompleteAsync(new PlannerRequest([ChatMessage.User("Q2")], "m1"), CancellationToken.None);

        var recorded = provider.GetRecordedRequests();
        Assert.Equal(2, recorded.Count);
        Assert.Equal("Q1", recorded[0].Message);
        Assert.Equal("Q2", recorded[1].Message);
    }

    [Fact]
    public async Task CompleteAsync_ReturnsToolCallsFromScriptedResponse()
    {
        var provider = new FakeProvider();
        var toolCall = new ToolCall("call-123", "get_weather", "{\"location\":\"Tokyo\"}");
        var scripted = new FakeProviderResponse("Here is the weather", [toolCall], "tool_calls", new Usage(10, 5));
        provider.PushResponse(scripted);

        var req = new PlannerRequest([ChatMessage.User("Weather?")], "m1");
        var result = await provider.CompleteAsync(req, CancellationToken.None);

        Assert.Single(result.ToolCalls!);
        Assert.Equal("call-123", result.ToolCalls![0].Id);
        Assert.Equal("get_weather", result.ToolCalls![0].Name);
        Assert.Equal("{\"location\":\"Tokyo\"}", result.ToolCalls![0].JsonArguments);
    }

    [Fact]
    public async Task CompleteAsync_ReturnsUsageFromScriptedResponse()
    {
        var provider = new FakeProvider();
        var scripted = new FakeProviderResponse("Content", null, "stop", new Usage(42, 58));
        provider.PushResponse(scripted);

        var req = new PlannerRequest([ChatMessage.User("Test")], "m1");
        var result = await provider.CompleteAsync(req, CancellationToken.None);

        Assert.Equal(42, result.Usage.PromptTokens);
        Assert.Equal(58, result.Usage.CompletionTokens);
    }

    [Fact]
    public async Task ClearRecordedRequests_RemovesHistory()
    {
        var provider = new FakeProvider();
        provider.PushResponse(new FakeProviderResponse("R", null, "stop", new Usage(0, 0)));

        await provider.CompleteAsync(new PlannerRequest([ChatMessage.User("Q")], "m"), CancellationToken.None);
        Assert.Equal(1, provider.RecordedRequestsCount);

        provider.ClearRecordedRequests();
        Assert.Equal(0, provider.RecordedRequestsCount);
    }

    [Fact]
    public async Task ProbeAsync_ReturnsLimitedCapabilities()
    {
        var provider = new FakeProvider();

        var caps = await provider.ProbeAsync(CancellationToken.None);

        Assert.False(caps.SupportsTools);
        Assert.False(caps.SupportsVision);
        Assert.Null(caps.ContextWindow);
    }
}
