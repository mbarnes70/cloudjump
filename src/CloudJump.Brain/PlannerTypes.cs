namespace CloudJump.Brain;

/// <summary>
/// The role of a message in the conversation.
/// </summary>
public enum MessageRole
{
    /// <summary>System message - sets the context.</summary>
    System = 0,

    /// <summary>User message - the user's input.</summary>
    User = 1,

    /// <summary>Assistant message - the model's response.</summary>
    Assistant = 2,

    /// <summary>Tool message - a tool's response.</summary>
    Tool = 3
}

/// <summary>
/// A chat message in the conversation.
/// </summary>
public class ChatMessage
{
    /// <summary>The role of the message sender.</summary>
    public MessageRole Role { get; }

    /// <summary>The text content of the message.</summary>
    public string Content { get; }

    /// <summary>
    /// Optional base64 data-URI image for vision-enabled providers.
    /// Format: "data:image/png;base64,&lt;base64&gt;" or null for text-only.
    /// </summary>
    public string? ImageDataUri { get; }

    /// <summary>
    /// CJ-P0-2: tool calls requested by the model on an ASSISTANT message (OpenAI
    /// tool protocol). Sent on the wire as message.tool_calls; null otherwise.
    /// </summary>
    public IReadOnlyList<ToolCall>? ToolCalls { get; }

    /// <summary>
    /// CJ-P0-2: the tool_call_id a TOOL result message answers (OpenAI tool
    /// protocol). Sent on the wire as message.tool_call_id; null otherwise.
    /// </summary>
    public string? ToolCallId { get; }

    /// <summary>Creates a new ChatMessage.</summary>
    /// <param name="role">The role of the message sender.</param>
    /// <param name="content">The text content.</param>
    /// <param name="imageDataUri">Optional base64 data-URI image.</param>
    /// <param name="toolCalls">Tool calls carried by an assistant message.</param>
    /// <param name="toolCallId">Tool-call id answered by a tool result message.</param>
    public ChatMessage(MessageRole role, string content, string? imageDataUri = null,
        IReadOnlyList<ToolCall>? toolCalls = null, string? toolCallId = null)
    {
        Role = role;
        Content = content ?? throw new ArgumentNullException(nameof(content));
        ImageDataUri = imageDataUri;
        ToolCalls = toolCalls;
        ToolCallId = toolCallId;
    }

    /// <summary>Creates a system message.</summary>
    public static ChatMessage System(string content) => new(MessageRole.System, content);

    /// <summary>Creates a user message.</summary>
    public static ChatMessage User(string content, string? imageDataUri = null) => new(MessageRole.User, content, imageDataUri);

    /// <summary>Creates an assistant message.</summary>
    public static ChatMessage Assistant(string content) => new(MessageRole.Assistant, content);

    /// <summary>Creates a tool message.</summary>
    public static ChatMessage Tool(string content) => new(MessageRole.Tool, content);

    /// <summary>
    /// CJ-P0-2: creates an assistant message that carries the model's tool calls
    /// (role=assistant + tool_calls on the wire). Content may be empty — real
    /// servers return an empty content with tool calls.
    /// </summary>
    public static ChatMessage AssistantWithToolCalls(string? content, IReadOnlyList<ToolCall> toolCalls)
        => new(MessageRole.Assistant, content ?? string.Empty, toolCalls: toolCalls);

    /// <summary>
    /// CJ-P0-2: creates a tool result message answering a specific tool call
    /// (role=tool + tool_call_id on the wire).
    /// </summary>
    public static ChatMessage ToolResult(string toolCallId, string content)
        => new(MessageRole.Tool, content, toolCallId: toolCallId);
}

/// <summary>
/// Token usage statistics.
/// </summary>
public class Usage
{
    /// <summary>Number of tokens used for the prompt.</summary>
    public int PromptTokens { get; }

    /// <summary>Number of tokens used for the completion.</summary>
    public int CompletionTokens { get; }

    /// <summary>Creates a new Usage.</summary>
    /// <param name="promptTokens">Number of tokens used for the prompt.</param>
    /// <param name="completionTokens">Number of tokens used for the completion.</param>
    public Usage(int promptTokens, int completionTokens)
    {
        PromptTokens = promptTokens;
        CompletionTokens = completionTokens;
    }
}

/// <summary>
/// A tool definition that can be passed to the model.
/// </summary>
public class ToolDefinition
{
    /// <summary>The name of the tool.</summary>
    public string Name { get; }

    /// <summary>The JSON schema describing the tool's parameters.</summary>
    public string JsonSchema { get; }

    /// <summary>Creates a new ToolDefinition.</summary>
    /// <param name="name">The name of the tool.</param>
    /// <param name="jsonSchema">The JSON schema describing the tool's parameters.</param>
    public ToolDefinition(string name, string jsonSchema)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        JsonSchema = jsonSchema ?? throw new ArgumentNullException(nameof(jsonSchema));
    }
}

/// <summary>
/// A tool call requested by the model.
/// </summary>
public class ToolCall
{
    /// <summary>The unique identifier for this tool call.</summary>
    public string Id { get; }

    /// <summary>The name of the tool to call.</summary>
    public string Name { get; }

    /// <summary>The JSON arguments string for the tool call.</summary>
    public string JsonArguments { get; }

    /// <summary>Creates a new ToolCall.</summary>
    /// <param name="id">The unique identifier for this tool call.</param>
    /// <param name="name">The name of the tool to call.</param>
    /// <param name="jsonArguments">The JSON arguments string for the tool call.</param>
    public ToolCall(string id, string name, string jsonArguments)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? throw new ArgumentNullException(nameof(name));
        JsonArguments = jsonArguments ?? throw new ArgumentNullException(nameof(jsonArguments));
    }
}

/// <summary>
/// A request to the planner model.
/// </summary>
public class PlannerRequest
{
    /// <summary>The conversation messages.</summary>
    public IReadOnlyList<ChatMessage> Messages { get; }

    /// <summary>The model name to use.</summary>
    public string Model { get; }

    /// <summary>Optional tool definitions available to the model.</summary>
    public IReadOnlyList<ToolDefinition>? ToolDefinitions { get; }

    /// <summary>
    /// Optional JSON schema that the model's response content must conform to
    /// (sent as OpenAI-style <c>response_format: {"type":"json_schema","json_schema":...}</c>).
    /// Used by the decider layer for bounded structured answers; null for free-form planning.
    /// </summary>
    public string? JsonSchema { get; }

    /// <summary>
    /// The desired reasoning effort level.
    /// "none" (default), "low", "medium", or "high".
    /// </summary>
    public string ReasoningEffort { get; }

    /// <summary>The temperature for sampling.</summary>
    public double Temperature { get; }

    /// <summary>The maximum number of tokens to generate.</summary>
    public int MaxTokens { get; }

    /// <summary>Creates a PlannerRequest.</summary>
    /// <param name="messages">The conversation messages.</param>
    /// <param name="model">The model name.</param>
    /// <param name="reasoningEffort">Reasoning effort level ("none" default).</param>
    /// <param name="temperature">Sampling temperature.</param>
    /// <param name="maxTokens">Maximum tokens to generate.</param>
    /// <param name="toolDefinitions">Optional tool definitions.</param>
    /// <param name="jsonSchema">Optional JSON schema constraining the response content (decider layer).</param>
    public PlannerRequest(
        IReadOnlyList<ChatMessage> messages,
        string model,
        string reasoningEffort = "none",
        double temperature = 0.7,
        int maxTokens = 4096,
        IReadOnlyList<ToolDefinition>? toolDefinitions = null,
        string? jsonSchema = null)
    {
        // Defensive copy: the caller's list (usually the session's live _messages)
        // will be mutated after the request is sent (assistant + tool messages added).
        // We must snapshot it here so recorded requests in tests reflect what was
        // actually sent, not what the session later becomes.
        Messages = (messages ?? throw new ArgumentNullException(nameof(messages))).ToList();
        Model = model ?? throw new ArgumentNullException(nameof(model));
        ReasoningEffort = reasoningEffort ?? "none";
        Temperature = temperature;
        MaxTokens = maxTokens;
        ToolDefinitions = toolDefinitions;
        JsonSchema = jsonSchema;
    }
}

/// <summary>
/// A response from the planner model.
/// </summary>
public class PlannerResponse
{
    /// <summary>The text content of the response.</summary>
    public string Content { get; }

    /// <summary>Optional tool calls requested by the model.</summary>
    public IReadOnlyList<ToolCall>? ToolCalls { get; }

    /// <summary>The reason the model stopped generating tokens.</summary>
    public string FinishReason { get; }

    /// <summary>Token usage statistics.</summary>
    public Usage Usage { get; }

    /// <summary>Creates a PlannerResponse.</summary>
    /// <param name="content">The text content.</param>
    /// <param name="toolCalls">Optional tool calls.</param>
    /// <param name="finishReason">The finish reason.</param>
    /// <param name="usage">Token usage.</param>
    public PlannerResponse(string content, IReadOnlyList<ToolCall>? toolCalls, string finishReason, Usage usage)
    {
        Content = content ?? throw new ArgumentNullException(nameof(content));
        ToolCalls = toolCalls;
        FinishReason = finishReason ?? "stop";
        Usage = usage ?? new Usage(0, 0);
    }
}