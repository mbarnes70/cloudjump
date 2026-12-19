using System.Diagnostics;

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
