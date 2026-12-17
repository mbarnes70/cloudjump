namespace CloudJump.Brain;

/// <summary>
/// Represents a request received by the fake provider.
/// </summary>
public class FakeProviderRequest
{
    /// <summary>The last user message content.</summary>
    public string Message { get; }

    /// <summary>The model name requested.</summary>
    public string Model { get; }

    /// <summary>The temperature used.</summary>
    public double Temperature { get; }

    /// <summary>Creates a new FakeProviderRequest.</summary>
    public FakeProviderRequest(string message, string model, double temperature)
    {
        Message = message ?? throw new ArgumentNullException(nameof(message));
        Model = model ?? throw new ArgumentNullException(nameof(model));
        Temperature = temperature;
    }
}

/// <summary>
/// A scripted response for the fake provider.
/// </summary>
public class FakeProviderResponse
{
    /// <summary>The content text to return.</summary>
    public string Content { get; }

    /// <summary>Optional tool calls to return.</summary>
    public IReadOnlyList<ToolCall>? ToolCalls { get; }

    /// <summary>The finish reason.</summary>
    public string FinishReason { get; }

    /// <summary>Token usage for this response.</summary>
    public Usage Usage { get; }

    /// <summary>Creates a new FakeProviderResponse.</summary>
    public FakeProviderResponse(string content, IReadOnlyList<ToolCall>? toolCalls, string finishReason, Usage usage)
    {
        Content = content ?? throw new ArgumentNullException(nameof(content));
        ToolCalls = toolCalls;
        FinishReason = finishReason ?? "stop";
        Usage = usage ?? new Usage(0, 0);
    }
}

/// <summary>
/// Fake provider that uses scripted responses for testing.
/// <para>
/// Usage: Create a FakeProvider, push responses onto its queue, then call CompleteAsync.
/// Records all received requests for verification.</para>
/// </summary>
public class FakeProvider : IPlannerClient
{
    private readonly System.Collections.Generic.Queue<FakeProviderResponse> _responseQueue;
    private readonly System.Collections.Generic.List<FakeProviderRequest> _receivedRequests;
    private readonly object _lock;

    /// <summary>Creates a new fake provider.</summary>
    public FakeProvider()
    {
        _responseQueue = new System.Collections.Generic.Queue<FakeProviderResponse>();
        _receivedRequests = new System.Collections.Generic.List<FakeProviderRequest>();
        _lock = new object();
    }

    /// <summary>Pushes a response onto the queue for scripting.</summary>
    /// <param name="response">The response to push.</param>
    public void PushResponse(FakeProviderResponse response)
    {
        lock (_lock)
        {
            _responseQueue.Enqueue(response);
        }
    }

    /// <summary>Records a received request for verification.</summary>
    internal void RecordRequest(FakeProviderRequest req)
    {
        lock (_lock)
        {
            _receivedRequests.Add(req);
        }
    }

    /// <summary>Gets the number of pending responses in the queue.</summary>
    public int PendingResponses
    {
        get
        {
            lock (_lock)
            {
                return _responseQueue.Count;
            }
        }
    }

    /// <summary>Gets the number of recorded requests.</summary>
    public int RecordedRequestsCount
    {
        get
        {
            lock (_lock)
            {
                return _receivedRequests.Count;
            }
        }
    }

    /// <summary>Clears all recorded requests.</summary>
    public void ClearRecordedRequests()
    {
        lock (_lock)
        {
            _receivedRequests.Clear();
        }
    }

    /// <summary>Gets a copy of all recorded requests.</summary>
    /// <returns>An immutable list of received requests.</returns>
    public System.Collections.Generic.IReadOnlyList<FakeProviderRequest> GetRecordedRequests()
    {
        lock (_lock)
        {
            return _receivedRequests.ToArray();
        }
    }

    /// <summary>
    /// Completes a planner request using scripted responses.
    /// </summary>
    public async Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        FakeProviderResponse? response;
        lock (_lock)
        {
            if (_responseQueue.Count > 0)
                response = _responseQueue.Dequeue();
            else
                response = new FakeProviderResponse(
                    "This is a default response from the fake provider.",
                    null,
                    "stop",
                    new Usage(0, 0));
        }

        // Record the request for verification
        var lastMsg = req.Messages.Count > 0 ? req.Messages[req.Messages.Count - 1].Content : "";
        lock (_lock)
        {
            _receivedRequests.Add(new FakeProviderRequest(lastMsg, req.Model, req.Temperature));
        }

        return new PlannerResponse(
            response.Content,
            response.ToolCalls,
            response.FinishReason,
            response.Usage);
    }

    /// <summary>
    /// Probes the provider for capabilities. Fake provider reports limited capabilities.
    /// </summary>
    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new ProviderCapabilities(
            supportsTools: false,
            supportsVision: false,
            contextWindow: null));
    }
}