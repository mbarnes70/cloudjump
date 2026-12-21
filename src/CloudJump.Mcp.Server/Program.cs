using CloudJump.Mcp.Server;
using CloudJump.Mcp.Server.Tools;

namespace CloudJump.Mcp.Server;

/// <summary>
/// stdio entry point: wires the MCP server to Console.In/Out/Err and runs the
/// loop until stdin EOF or process termination.
///
/// P5-2: only the fake demo tools are registered (echo, fail). The REAL
/// CloudJump tools (window list, dry-run session, ...) are a LATER task and
/// will be registered through the same <see cref="McpToolRegistry"/> seam.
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

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var registry = new McpToolRegistry();
            registry.Register(new EchoTool());
            registry.Register(new FailTool());
            // ThrowingTool stays test-only: it is registered by the test
            // harness to prove host resilience, not exposed to real clients.

            var server = new McpServer(registry, ServerVersion);
            await server.RunAsync(Console.In, Console.Out, default);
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
