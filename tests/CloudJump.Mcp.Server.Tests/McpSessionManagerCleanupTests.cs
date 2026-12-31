using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Mcp.Session;
using CloudJump.Safety;
using Xunit;

namespace CloudJump.Mcp.Server.Tests;

/// <summary>
/// CR-V2 F6: McpSessionManager.CleanupCompletedSessions was previously never called,
/// so the tracking dictionary grew unboundedly in long-lived host processes. Cleanup is
/// now wired into StartSession — the next task.start sweeps sessions that reached a
/// terminal state, so a just-finished session's result stays pollable via task.status
/// until then (cleanup-on-completion would delete results before clients read them).
/// </summary>
public class McpSessionManagerCleanupTests
{
    private static McpSessionManager CreateSessionManager()
    {
        return new McpSessionManager(
            new SafetyConfig(),
            new FakeProvider(),
            PlannerConfig.CreateFake(),
            elementProvider: null,
            frameProvider: null,
            instantMatcher: null,
            adapter: null,
            rawInputMonitor: null);
    }

    private static async Task<SessionState?> WaitForTerminalStateAsync(
        McpSessionManager manager, string sessionId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var dto = manager.GetStatus(sessionId);
            if (dto is { State: SessionState.Stopped or SessionState.Completed or SessionState.Failed })
            {
                return dto.State;
            }
            await Task.Delay(25);
        }
        return null;
    }

    [Fact]
    public async Task StartSession_AutoSweepsCompletedSessions_AndKeepsActiveOnes()
    {
        using var manager = CreateSessionManager();

        // Session A: start, stop, wait for the terminal state.
        var handleA = manager.StartSession("task A", SessionMode.DryRun);
        Assert.NotNull(manager.GetStatus(handleA.SessionId)); // tracked while active

        manager.StopSession(handleA.SessionId);
        var stateA = await WaitForTerminalStateAsync(manager, handleA.SessionId, TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Stopped, stateA);

        // Session B: starting a new session sweeps A automatically (F6 wiring).
        var handleB = manager.StartSession("task B", SessionMode.DryRun);

        Assert.Null(manager.GetStatus(handleA.SessionId));    // swept — no longer tracked
        Assert.NotNull(manager.GetStatus(handleB.SessionId)); // active session kept

        // And an explicit CleanupCompletedSessions call reclaims B once it finishes.
        manager.StopSession(handleB.SessionId);
        var stateB = await WaitForTerminalStateAsync(manager, handleB.SessionId, TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Stopped, stateB);

        manager.CleanupCompletedSessions();
        Assert.Null(manager.GetStatus(handleB.SessionId));
    }

    [Fact]
    public void CleanupCompletedSessions_KeepsRunningSessions()
    {
        using var manager = CreateSessionManager();

        var handle = manager.StartSession("long task", SessionMode.DryRun);
        manager.CleanupCompletedSessions(); // no terminal sessions yet

        Assert.NotNull(manager.GetStatus(handle.SessionId)); // active session survives the sweep
    }
}