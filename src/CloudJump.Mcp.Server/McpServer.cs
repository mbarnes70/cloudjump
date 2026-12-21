using System.Text.Json;
using CloudJump.Mcp;

namespace CloudJump.Mcp.Server;

/// <summary>
/// MCP stdio server host: reads line-delimited JSON-RPC 2.0 messages from a
/// text reader, dispatches them, and writes line-delimited JSON-RPC responses
/// to a text writer. One message per line is the stdio transport convention.
///
/// P5-2 documented choices:
/// - Transport is abstracted behind TextReader/TextWriter so the FULL loop can
///   be driven in-process by tests (piped streams, no process spawning). The
///   stdio wiring (Console.In/Out/Err) lives in Program.cs.
/// - The writer stream carries ONLY protocol messages. All diagnostics go to
///   stderr.
/// - Pre-initialize policy: REJECT. After construction and before a successful
///   'initialize', every request except 'initialize' itself is answered with
///   an InvalidRequest error. ('ping' is rejected pre-init too, by design.)
/// - A throwing tool does not kill the server: per MCP convention, tool-level
///   failures surface as a tools/call RESULT with isError=true. Unknown tool
///   names are the same (result with isError=true), not protocol errors.
/// - Unknown method carrying a request id -> MethodNotFound error. An unknown
///   method WITHOUT an id is not a valid notification -> no response (JSON-RPC
///   2.0 forbids responses to notifications); the server keeps running.
/// - stdin EOF and cancellation both end the loop cleanly (no exception).
/// </summary>
public sealed class McpServer
{
    private readonly McpToolRegistry _registry;
    private readonly string _serverVersion;
    private bool _initialized;

    public McpServer(McpToolRegistry registry, string serverVersion)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _serverVersion = string.IsNullOrEmpty(serverVersion) ? "0.0.0" : serverVersion;
    }

    /// <summary>Server version surfaced in the initialize result.</summary>
    public string ServerVersion => _serverVersion;

    /// <summary>
    /// Runs the server loop until the input stream reaches EOF or
    /// <paramref name="shutdown"/> is cancelled. Returns normally in both cases.
    /// The output stream receives protocol messages only; diagnostics go to stderr.
    /// </summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken shutdown)
    {
        while (true)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(shutdown).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // shutdown token fired mid-read: clean exit
            }
            if (line is null)
            {
                return; // EOF: clean exit
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue; // blank lines are skipped, never answered
            }

            string? responseJson = await DispatchAsync(line, shutdown).ConfigureAwait(false);
            if (responseJson is not null)
            {
                await output.WriteLineAsync(responseJson.AsMemory(), shutdown).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Dispatches one raw line. Returns the response JSON to write, or null for
    /// messages that expect no response (valid notifications, id-less lines).
    /// </summary>
    private async Task<string?> DispatchAsync(string line, CancellationToken ct)
    {
        JsonRpcRequest request;
        try
        {
            request = JsonRpcSerializer.DeserializeRequest(line);
        }
        catch (JsonRpcException ex)
        {
            // Malformed JSON -> ParseError; malformed request object (e.g.
            // missing jsonrpc field, bad method) -> InvalidRequest. In both cases
            // the id is unknown or unusable, so per JSON-RPC 2.0 the error
            // response carries id = null.
            return ErrorJson(JsonRpcId.Null, ex.ErrorCode, ex.Message);
        }

        // Pre-initialize policy: reject everything except 'initialize'.
        if (!_initialized && request.Method != "initialize")
        {
            if (request.IsNotification)
            {
                // Id-less unknown methods are not valid notifications. JSON-RPC
                // 2.0 forbids responding to notifications, so no response is
                // written; the server keeps running (documented choice).
                return null;
            }
            return ErrorJson(request.Id, JsonRpcErrorCodes.InvalidRequest,
                "Server not initialized; send 'initialize' first");
        }

        try
        {
            return request.Method switch
            {
                "initialize" => HandleInitialize(request),
                "notifications/initialized" => null, // accepted silently
                "ping" => HandlePing(request),
                "tools/list" => HandleToolsList(request),
                "tools/call" => await HandleToolsCallAsync(request, ct),
                _ => request.IsNotification
                    ? null // unknown id-less method: no response allowed
                    : ErrorJson(request.Id, JsonRpcErrorCodes.MethodNotFound,
                        $"Method '{request.Method}' not found")
            };
        }
        catch (JsonRpcException ex)
        {
            return ErrorJson(request.Id, ex.ErrorCode, ex.Message);
        }
        catch (Exception ex)
        {
            LogDiagnostics(ex);
            return ErrorJson(request.Id, JsonRpcErrorCodes.InternalError, "Internal error: " + ex.Message);
        }
    }

    // --- method handlers ---------------------------------------------------

    private string? HandleInitialize(JsonRpcRequest request)
    {
        McpInitializeRequest payload = new();
        if (request.Params.HasValue)
        {
            if (request.Params.Value.ValueKind != JsonValueKind.Object)
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                    "initialize params must be an object");
            payload = JsonSerializer.Deserialize<McpInitializeRequest>(
                request.Params.Value.GetRawText(), JsonRpcSerializer.GetOptions())
                ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                    "Failed to parse initialize params");
        }

        _initialized = true;
        var result = new McpInitializeResult
        {
            ProtocolVersion = McpProtocolVersion.Value, // the P5-1 constant
            Capabilities = new McpServerCapabilities(), // serializes to {tools:{}}
            ServerInfo = new McpServerInfo { Name = "cloudjump", Version = _serverVersion }
        };
        return JsonRpcSerializer.SerializeResponse(new JsonRpcResponse<McpInitializeResult>
        {
            JsonRpc = "2.0",
            Id = request.Id,
            Result = result
        });
    }

    private static string? HandlePing(JsonRpcRequest request)
    {
        // MCP: ping -> empty result, which serializes as {}.
        return JsonRpcSerializer.SerializeResponse(new JsonRpcResponse<McpPingResult>
        {
            JsonRpc = "2.0",
            Id = request.Id,
            Result = new McpPingResult()
        });
    }

    private string? HandleToolsList(JsonRpcRequest request)
    {
        var list = _registry.BuildListResult();
        return JsonRpcSerializer.SerializeToolsListResponse(request.Id, list);
    }

    private async Task<string?> HandleToolsCallAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if (!request.Params.HasValue || request.Params.Value.ValueKind != JsonValueKind.Object)
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "tools/call requires a params object");

        var call = JsonSerializer.Deserialize<McpToolsCallRequest>(
            request.Params.Value.GetRawText(), JsonRpcSerializer.GetOptions())
            ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "Failed to parse tools/call params");

        if (string.IsNullOrWhiteSpace(call.Name))
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "tools/call requires 'name'");

        if (!_registry.TryGet(call.Name, out var tool))
        {
            // Per MCP convention, an unknown tool is a tool-level failure, not a
            // protocol error: respond with a result whose isError=true.
            var unknown = new McpToolsCallResult
            {
                Content = new[]
                {
                    new McpContentItem
                    {
                        Type = "text",
                        Text = $"Unknown tool '{call.Name}'"
                    }
                },
                IsError = true
            };
            return JsonRpcSerializer.SerializeToolsCallResult(request.Id, unknown);
        }

        var args = call.Arguments ?? default;
        McpToolsCallResult result;
        try
        {
            result = await tool.InvokeAsync(args, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Tool-level failure: MCP convention says tools/call reports it as a
            // result with isError=true so the server keeps serving.
            LogDiagnostics(ex);
            result = new McpToolsCallResult
            {
                Content = new[]
                {
                    new McpContentItem
                    {
                        Type = "text",
                        Text = "Tool invocation failed: " + ex.Message
                    }
                },
                IsError = true
            };
        }

        return JsonRpcSerializer.SerializeToolsCallResult(request.Id, result);
    }

    // --- helpers -----------------------------------------------------------

    private static string ErrorJson(JsonRpcId id, int code, string message)
    {
        // P5-1 exposes no SerializeErrorResponse helper, so serialize the
        // envelope directly with the shared options (id converter + camelCase).
        var response = new JsonRpcErrorResponse
        {
            JsonRpc = "2.0",
            Id = id,
            Error = new JsonRpcError { Code = code, Message = message }
        };
        return JsonSerializer.Serialize(response, JsonRpcSerializer.GetOptions());
    }

    private static void LogDiagnostics(Exception ex)
    {
        // Diagnostics go to stderr ONLY; stdout is reserved for protocol messages.
        Console.Error.WriteLine($"[cloudjump-mcp] {ex.GetType().Name}: {ex.Message}");
    }
}
