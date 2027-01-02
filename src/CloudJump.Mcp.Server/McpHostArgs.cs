// CJ-P1-13: CLI parsing + planner-config seam for the MCP host.
//
// Previously Program.cs always built PlannerConfig.CreateFake() — even when
// --endpoint was passed — so the fake provider/model name was sent to a real
// endpoint, and there was no way to set the model, the API-key env var or the
// HTTP timeout. This file extracts a small internal seam (Parse + BuildPlanner)
// so the CJ-P1-13 regression tests can drive it without spawning a process.

using System;
using System.Diagnostics.CodeAnalysis;
using CloudJump.Brain;
using CloudJump.Brain.Decider;
using CloudJump.Brain.Planner;

// CJ-P1-13 regression tests live in CloudJump.Mcp.Server.Tests and drive this
// internal seam directly.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CloudJump.Mcp.Server.Tests")]

namespace CloudJump.Mcp.Server;

/// <summary>Parsed MCP host command line.</summary>
internal sealed record McpHostArgs
{
    /// <summary>Real planner endpoint (OpenAI-compatible base URL), or null for the dry-run/fake path.</summary>
    public string? Endpoint { get; init; }

    /// <summary>Real model name. Required together with --endpoint.</summary>
    public string? Model { get; init; }

    /// <summary>Name of the environment variable holding the API key, or null (LAN servers). Never its value.</summary>
    public string? ApiKeyEnvVar { get; init; }

    /// <summary>HTTP timeout in seconds for planner requests.</summary>
    public int TimeoutSeconds { get; init; } = 120;

    /// <summary>True when a real planner endpoint was requested.</summary>
    [MemberNotNullWhen(true, nameof(Endpoint))]
    public bool IsReal => Endpoint is not null;
}

/// <summary>
/// Parses MCP host CLI args and builds the planner composition from them.
/// All diagnostics and errors mention the env-var NAME only — never its value.
/// </summary>
internal static class McpHostArgsParser
{
    /// <summary>
    /// Parses the host CLI args. Throws <see cref="ArgumentException"/> with a
    /// human-readable (key-free) message on malformed input.
    /// Supported: --endpoint|--base-url &lt;url&gt;, --model &lt;name&gt;,
    /// --api-key-env &lt;VARNAME&gt;, --timeout &lt;seconds&gt;.
    /// </summary>
    public static McpHostArgs Parse(string[] args)
    {
        string? endpoint = null;
        string? model = null;
        string? apiKeyEnvVar = null;
        int timeoutSeconds = 120;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--endpoint":
                case "--base-url":
                    endpoint = ExpectValue(args, ref i, arg);
                    break;
                case "--model":
                    model = ExpectValue(args, ref i, arg);
                    break;
                case "--api-key-env":
                    apiKeyEnvVar = ExpectValue(args, ref i, arg);
                    break;
                case "--timeout":
                    string rawTimeout = ExpectValue(args, ref i, arg);
                    if (!int.TryParse(rawTimeout, out int parsed) || parsed <= 0)
                    {
                        throw new ArgumentException($"--timeout must be a positive integer (seconds); got '{rawTimeout}'.");
                    }
                    timeoutSeconds = parsed;
                    break;
                default:
                    // Unknown args are tolerated for forward compatibility (e.g. the
                    // host may forward flags this version does not know yet).
                    break;
            }
        }

        if (endpoint is null && model is not null)
        {
            throw new ArgumentException("--model requires --endpoint; without an endpoint the host uses the fake dry-run planner.");
        }

        return new McpHostArgs
        {
            Endpoint = string.IsNullOrWhiteSpace(endpoint) ? null : endpoint,
            Model = string.IsNullOrWhiteSpace(model) ? null : model,
            ApiKeyEnvVar = string.IsNullOrWhiteSpace(apiKeyEnvVar) ? null : apiKeyEnvVar,
            TimeoutSeconds = timeoutSeconds
        };
    }

    private static string ExpectValue(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length)
        {
            throw new ArgumentException($"Missing value for {flag}.");
        }
        return args[++i];
    }

    /// <summary>
    /// Builds the (planner client, planner config) pair. A real OpenAI-compatible
    /// client + real PlannerConfig when --endpoint is given (model and API-key env
    /// var honored, key resolved from the named env var at config time); the fake
    /// dry-run pair ONLY when no endpoint was passed.
    /// </summary>
    /// <param name="args">Parsed host args.</param>
    /// <param name="getEnv">Env lookup seam (tests pass a fake; production passes Environment.GetEnvironmentVariable).</param>
    public static (IPlannerClient Client, PlannerConfig Config) BuildPlanner(
        McpHostArgs args,
        Func<string, string?> getEnv)
    {
        if (!args.IsReal)
        {
            return (new FakeProvider(), PlannerConfig.CreateFake());
        }

        if (string.IsNullOrWhiteSpace(args.Model))
        {
            throw new ArgumentException($"--endpoint '{args.Endpoint}' requires --model <name>: a real model must be selected explicitly (CJ-P1-13).");
        }

        if (args.ApiKeyEnvVar is not null)
        {
            // Presence check at config time: fail fast here rather than sending a
            // blank key to a real endpoint later. Only the NAME is ever mentioned.
            if (string.IsNullOrEmpty(getEnv(args.ApiKeyEnvVar)))
            {
                throw new ArgumentException(
                    $"--api-key-env names environment variable '{args.ApiKeyEnvVar}' but it is not set (or empty). Set it before starting the host.");
            }
        }

        var options = new OpenAiCompatibleClientOptions
        {
            BaseUrl = args.Endpoint,
            ApiKeyEnvironmentVariable = args.ApiKeyEnvVar,
            DefaultTimeoutSeconds = args.TimeoutSeconds
        };

        var config = new PlannerConfig
        {
            Provider = $"openai-compatible:{args.Endpoint}",
            ModelOverride = args.Model,
            ReasoningEffort = "none",
            MaxTurns = 25,
            Temperature = 0.1f,
            MaxTokens = 2048
        };

        return (new PlannerClientAdapter(new OpenAiCompatibleClient(options)), config);
    }
}
