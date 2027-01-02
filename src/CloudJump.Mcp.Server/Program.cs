using CloudJump.Brain;
using CloudJump.Brain.Decider;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Mcp;
using CloudJump.Mcp.Server;
using CloudJump.Mcp.Server.Tools;
using CloudJump.Mcp.Session;
using CloudJump.Safety;
using CloudJump.Uia;

using System.IO;

namespace CloudJump.Mcp.Server;

/// <summary>
/// stdio entry point: wires the MCP server to Console.In/Out/Err and runs the
/// loop until stdin EOF or process termination.
///
/// P6-4: Real CloudJump tools are now registered (task.start, task.status, task.stop, session.list)
/// alongside the demo tools (echo, fail).
///
/// P6-8: Background mode sessions can now execute real input actions through
/// the gated InputService path. The RealUIAutomationAdapter is created via
/// reflection (since it's internal to CloudJump.Uia).
///
/// stdout carries ONLY JSON-RPC protocol messages; all diagnostics go to
/// stderr (Console.Error is redirected to a file by the host process if it
/// wants to keep them).
/// </summary>
public static class Program
{
    // Mirrors src/CloudJump.App/CloudJump.App.csproj <Version>0.1.0</Version>
    // until a shared version source is introduced.
    private const string ServerVersion = "0.1.0";

    /// <summary>
    /// Creates a RealUIAutomationAdapter via reflection (internal class).
    /// Returns null if the adapter cannot be created (e.g., not on Windows).
    /// </summary>
    private static IUIAutomationAdapter? CreateRealUiAdapter()
    {
        try
        {
            // RealUIAutomationAdapter is internal, create via reflection
            Type? type = typeof(UiaTreeExporter).Assembly
                .GetType("CloudJump.Uia.RealUIAutomationAdapter", throwOnError: false);

            if (type == null)
                return null;

            return Activator.CreateInstance(type, nonPublic: true) as IUIAutomationAdapter
                ?? throw new InvalidOperationException("RealUIAutomationAdapter instantiation failed");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[cloudjump-mcp] warning: Could not create RealUIAutomationAdapter: {ex.Message}");
            return null;
        }
    }

    public static async Task<int> Main(string[] args)
    {
        try
        {
            // CJ-P1-13: parse the real CLI surface. --endpoint/--model/--api-key-env/
            // --timeout select a REAL planner; without --endpoint the fake dry-run
            // planner is used (explicitly logged on stderr below).
            McpHostArgs hostArgs;
            try
            {
                hostArgs = McpHostArgsParser.Parse(args);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"[cloudjump-mcp] argument error: {ex.Message}");
                return 2;
            }

            IPlannerClient plannerClient;
            PlannerConfig plannerConfig;
            try
            {
                (plannerClient, plannerConfig) =
                    McpHostArgsParser.BuildPlanner(hostArgs, Environment.GetEnvironmentVariable);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"[cloudjump-mcp] planner config error: {ex.Message}");
                return 2;
            }

            // CJ-P1-13: make the fake-vs-real planner choice explicit at startup
            // (stderr only; never print API key values).
            if (hostArgs.IsReal)
            {
                Console.Error.WriteLine(
                    $"[cloudjump-mcp] planner: REAL openai-compatible endpoint={hostArgs.Endpoint} " +
                    $"model={hostArgs.Model} api-key-env={(hostArgs.ApiKeyEnvVar ?? "(none)")} " +
                    $"timeout={hostArgs.TimeoutSeconds}s");
            }
            else
            {
                Console.Error.WriteLine(
                    "[cloudjump-mcp] planner: FAKE (dry-run/test path) — no --endpoint given. " +
                    "Pass --endpoint <url> --model <name> [--api-key-env <VAR>] [--timeout <sec>] for a real planner.");
            }

            var registry = new McpToolRegistry();
            registry.Register(new EchoTool());
            registry.Register(new FailTool());

            var safetyConfig = new SafetyConfig();

            // P6-8: Try to create the real UIA adapter for Background mode execution
            // If unavailable (e.g., not on Windows), sessions fall back to dry-run mode
            var uiAdapter = CreateRealUiAdapter();

            var sessionManager = new McpSessionManager(
                safetyConfig,
                plannerClient,
                plannerConfig,
                elementProvider: null, // Uses EmptyElementProvider for dry-run
                frameProvider: null,   // Uses EmptyFrameProvider for dry-run
                instantMatcher: null,
                adapter: uiAdapter);    // Enables real execution in Background mode

            // Register real CloudJump tools
            registry.Register(new TaskStartTool(sessionManager));
            registry.Register(new TaskStatusTool(sessionManager));
            registry.Register(new TaskStopTool(sessionManager));
            registry.Register(new SessionListTool(sessionManager));
            // ThrowingTool stays test-only: it is registered by the test
            // harness to prove host resilience, not exposed to real clients.

            var server = new McpServer(registry, ServerVersion);

            // CJ-P1-13: stdout carries ONLY JSON-RPC protocol messages. Grab the raw
            // stdout stream reference for the protocol FIRST, then redirect Console.Out
            // to stderr so ANY stray diagnostic write in this process (libraries, tool
            // code, Console.WriteLine mistakes) lands on stderr instead of corrupting
            // the JSON-RPC stream.
            TextWriter protocolStdout = Console.Out;
            Console.SetOut(Console.Error);

            await server.RunAsync(Console.In, protocolStdout, default);
            return 0;
        }
        catch (Exception ex)
        {
            // Unreachable by design (the loop swallows per-request faults), but
            // keep the last line of defense on stderr only.
            Console.Error.WriteLine($"[cloudjump-mcp] fatal: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}