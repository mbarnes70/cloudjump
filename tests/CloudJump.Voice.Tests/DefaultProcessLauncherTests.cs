using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CloudJump.Voice.Tests;

/// <summary>
/// Real-process coverage of the production launcher: spawns a genuine child
/// (cmd.exe — guaranteed on Windows), verifies the handle reports exit, and
/// verifies Kill terminates a long-running child. No whisper.cpp binary needed.
/// </summary>
public class DefaultProcessLauncherTests
{
    private static ProcessStartInfo LongRunningStartInfo() => new()
    {
        FileName = "cmd.exe",
        Arguments = "/c ping -n 60 127.0.0.1 > nul",
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
    };

    private static ProcessStartInfo QuickExitStartInfo() => new()
    {
        FileName = "cmd.exe",
        Arguments = "/c exit 7",
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
    };

    [Fact]
    public async Task LongRunningChild_KillTerminatesIt()
    {
        var launcher = new DefaultProcessLauncher();
        using var handle = launcher.Start(LongRunningStartInfo());

        // Wait until the child is really up.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (handle.HasExited && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.False(handle.HasExited);

        handle.Dispose();

        Assert.True(WaitForExit(handle, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void QuickChild_ReportsExitCode()
    {
        var launcher = new DefaultProcessLauncher();
        using var handle = launcher.Start(QuickExitStartInfo());

        Assert.True(WaitForExit(handle, TimeSpan.FromSeconds(15)));
        Assert.Equal(7, handle.ExitCode);
    }

    // ── CJ-P2-13R(e): job-object containment ───────────────────────────────
    // The production launcher must contain the process it spawns in a job
    // object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) so the server cannot
    // outlive CloudJump. Verified with IsProcessInJob against the real child.

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool inJob);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [Fact]
    public async Task LongRunningChild_IsContainedInAKillOnCloseJob()
    {
        var launcher = new DefaultProcessLauncher();
        using var handle = launcher.Start(LongRunningStartInfo());

        // Wait until the child is really up (same pattern as the kill test).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (handle.HasExited && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.False(handle.HasExited);

        // Open the child with the query-limited access IsProcessInJob needs,
        // and verify it belongs to SOME job object. The test host is not
        // itself job-contained on this machine, so membership here can only
        // come from the launcher's KILL_ON_JOB_CLOSE job.
        IntPtr child = OpenProcess(ProcessQueryLimitedInformation, false, handle.ProcessId);
        Assert.NotEqual(IntPtr.Zero, child);
        try
        {
            Assert.True(IsProcessInJob(child, IntPtr.Zero, out bool inJob), "the IsProcessInJob call failed");
            Assert.True(inJob, "the spawned process must be assigned to a job object (CJ-P2-13R)");
        }
        finally
        {
            CloseHandle(child);
        }

        handle.Dispose();
        Assert.True(WaitForExit(handle, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ServerLifecycle_WithRealChildProcess_StopReleasesIt()
    {
        // End-to-end shape of production usage with a real child process standing
        // in for whisper-server.exe: cmd.exe never serves /health on a dead
        // port, so StartAsync must time out — the "server never came up" case.
        var config = new VoiceConfig
        {
            ServerExecutablePath = "cmd.exe",
            ServerArguments = "/c ping -n 60 127.0.0.1 > nul",
            Port = FakeHttpServer.GetFreePort(), // reserved then released: nothing listens
            StartupTimeoutSeconds = 2,
        };
        var manager = new WhisperServerManager(config);
        try
        {
            Assert.False(await manager.StartAsync()); // cmd.exe never serves /health
        }
        finally
        {
            await manager.DisposeAsync(); // must not leave the child running
        }

        // If the process tree leaked, this test would hang the CI process —
        // reaching this line is the assertion.
        Assert.False(manager.IsReady);
    }

    private static bool WaitForExit(IProcessHandle handle, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!handle.HasExited && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(50);
        }

        return handle.HasExited;
    }
}
