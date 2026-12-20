using System.Text.Json;
using CloudJump.Brain;

namespace CloudJump.App;

/// <summary>
/// Dev hook for the fake provider (documented in the P1-5 report):
/// environment variable <c>CJ_DEV_FAKE_SCRIPT</c> points at a JSON file holding
/// the scripted <see cref="FakeProvider"/> responses for a session.
///
/// File format — a JSON array; each element becomes one FakeProviderResponse:
/// <code>
/// [
///   {
///     "content": "I will click element #0.",
///     "tool_calls": [ { "id": "c1", "name": "click", "arguments": { "element": "#0" } } ],
///     "finish_reason": "tool_calls"
///   },
///   {
///     "content": "Task completed",
///     "tool_calls": [ { "id": "c2", "name": "done",
///                        "arguments": { "summary": "Clicked and typed", "success": true } } ],
///     "finish_reason": "stop"
///   }
/// ]
/// </code>
/// <c>content</c> and <c>tool_calls</c> are optional; <c>arguments</c> may be a
/// JSON object or a pre-serialized JSON string. Anything missing falls back to
/// the FakeProvider's built-in default response.
/// </summary>
internal static class FakeScriptLoader
{
    /// <summary>
    /// Reads the script file named by the <c>CJ_DEV_FAKE_SCRIPT</c> environment
    /// variable and returns the scripted responses. Returns <c>null</c> when the
    /// variable is not set. On read/parse failure returns an empty list and the
    /// caller logs a warning — the FakeProvider then answers with its default.
    /// </summary>
    /// <param name="envVarName">Optional override for the environment variable name.</param>
    /// <param name="onWarning">Optional warning handler for logging.</param>
    /// <returns>
    /// A list of <see cref=\"FakeProviderResponse\"/> objects when the env var is set
    /// and the file is valid; <c>null</c> if the variable is not set; an empty list
    /// on parse errors.
    /// </returns>
    public static List<FakeProviderResponse>? LoadFromEnv(string? envVarName = null, Action<string>? onWarning = null)
    {
        const string EnvVar = "CJ_DEV_FAKE_SCRIPT";
        string? path = Environment.GetEnvironmentVariable(envVarName ?? EnvVar);
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                onWarning?.Invoke($"CJ_DEV_FAKE_SCRIPT file {path} is not a JSON array; using fake defaults.");
                return [];
            }

            var responses = new List<FakeProviderResponse>();
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                var content = entry.TryGetProperty("content", out var c) ? c.ToString() : "";
                var finishReason = entry.TryGetProperty("finish_reason", out var fr) ? fr.ToString() : "stop";

                var toolCallList = new List<ToolCall>();
                if (entry.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in tc.EnumerateArray())
                    {
                        var id = call.TryGetProperty("id", out var idv) ? idv.ToString() : $"call_{toolCallList.Count + 1}";
                        var name = call.TryGetProperty("name", out var nv) ? nv.ToString() : "";
                        string argsJson;
                        if (call.TryGetProperty("arguments", out var av) && av.ValueKind == JsonValueKind.String)
                        {
                            // Pre-serialized JSON string — use as-is.
                            argsJson = av.ToString();
                        }
                        else if (call.TryGetProperty("arguments", out var ao))
                        {
                            argsJson = ao.GetRawText();
                        }
                        else
                        {
                            argsJson = "{}";
                        }
                        toolCallList.Add(new ToolCall(id, name, argsJson));
                    }
                }

                IReadOnlyList<ToolCall>? toolCalls = toolCallList.Count > 0 ? toolCallList : null;
                responses.Add(new FakeProviderResponse(content, toolCalls, finishReason, new Usage(0, 0)));
            }
            return responses;
        }
        catch (Exception ex)
        {
            onWarning?.Invoke($"CJ_DEV_FAKE_SCRIPT could not be read ({path}): {ex.Message}; using fake defaults.");
            return [];
        }
    }

    /// <summary>
    /// Returns a built-in demo script for a "Open Notepad and type Hello" task.
    /// Used on first-run when no environment variable script is configured.
    /// This ensures the sample dry-run completes successfully on a fresh VM.
    /// </summary>
    /// <returns>A three-step script that opens Notepad, types "Hello", and marks done.</returns>
    public static List<FakeProviderResponse> BuiltInDemoScript() => new()
    {
        // Step 1: open Notepad by app name (the "open" tool's single "target" arg)
        new FakeProviderResponse(
            content: "I'll open Notepad for you.",
            toolCalls: new List<ToolCall>
            {
                new ToolCall("s1", "open",
                    "{\"target\": \"notepad\"}")
            },
            finishReason: "tool_calls",
            usage: new Usage(0, 0)),

        // Step 2: type "Hello" in the active Notepad window
        new FakeProviderResponse(
            content: "Now typing Hello in the text field.",
            toolCalls: new List<ToolCall>
            {
                new ToolCall("s2", "type",
                    "{\"element\": \"#0\", \"text\": \"Hello\"}")
            },
            finishReason: "tool_calls",
            usage: new Usage(0, 0)),

        // Step 3: mark the task done with success
        new FakeProviderResponse(
            content: "Task completed successfully.",
            toolCalls: new List<ToolCall>
            {
                new ToolCall("s3", "done",
                    "{\"summary\": \"Opened Notepad and typed Hello\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(0, 0))
    };
}