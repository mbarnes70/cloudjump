using System.Diagnostics;

namespace CloudJump.Voice.Tests;

/// <summary>Fake process handle: never spawns anything, exit controllable per test.</summary>
internal sealed class FakeProcessHandle : IProcessHandle
{
    public event Action<string>? OutputLine;

    /// <summary>CJ-P2-13R: raised via <see cref="RaiseExited"/> to simulate the runtime exit notification.</summary>
    public event Action? Exited;

    public bool HasExited { get; private set; }

    public int ExitCode { get; set; }

    /// <summary>OS pid the fake claims; used to verify <see cref="WhisperServerManager.DetachedServerPid"/>.</summary>
    public int ProcessId { get; set; } = 4242;

    public bool KillAllCalled { get; private set; }

    public void Emit(string line) => OutputLine?.Invoke(line);

    public void Exit(int code = 0)
    {
        HasExited = true;
        ExitCode = code;
    }

    /// <summary>
    /// Simulates the production <see cref="Process"/> exit notification: the
    /// process is gone and the runtime raises <see cref="Exited"/>. Kept
    /// separate from <see cref="Exit"/> so existing tests that only flip
    /// <see cref="HasExited"/> keep their exact pre-CJ-P2-13R behaviour (no
    /// crash event until output arrives).
    /// </summary>
    public void RaiseExited() => Exited?.Invoke();

    public void Dispose()
    {
        KillAllCalled = true;
    }
}

internal sealed class FakeProcessLauncher : IProcessLauncher
{
    private readonly bool _startsExited;

    public FakeProcessLauncher(bool startsExited = false)
    {
        _startsExited = startsExited;
    }

    public FakeProcessHandle? LastHandle { get; private set; }

    public ProcessStartInfo? LastStartInfo { get; private set; }

    /// <summary>Number of times <see cref="Start"/> has been called (a failed start must not stop the launcher being called again).</summary>
    public int StartCount { get; private set; }

    public IProcessHandle Start(ProcessStartInfo startInfo)
    {
        LastStartInfo = startInfo;
        LastHandle = new FakeProcessHandle();
        if (_startsExited)
        {
            LastHandle.Exit(0); // simulate the duplicate dying on "port in use"
        }

        StartCount++;
        return LastHandle;
    }
}

public class WhisperServerManagerTests
{
    private static VoiceConfig Config(Uri baseAddress) => new()
    {
        ServerExecutablePath = @"C:\tools\whisper-server.exe",
        ServerArguments = "-m model.bin",
        Port = baseAddress.Port,
    };

    [Fact]
    public async Task Start_HealthBecomesReady_ReturnsTrue()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var launcher = new FakeProcessLauncher();
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(
            Config(server.BaseAddress), launcher, client, pollIntervalMs: 20);

        Assert.True(await manager.StartAsync());
        Assert.True(manager.IsReady);
        Assert.Equal(@"C:\tools\whisper-server.exe", launcher.LastStartInfo!.FileName);
        Assert.Equal("-m model.bin", launcher.LastStartInfo.Arguments);
    }

    [Fact]
    public async Task Start_ServerNeverAnswers_TimesOutFalse()
    {
        // A listener that accepts the connection but never answers -> poll loop runs out.
        using var server = new FakeHttpServer((ctx, ct) => Task.Delay(Timeout.Infinite, ct));
        var launcher = new FakeProcessLauncher();
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        var config = Config(server.BaseAddress) with { StartupTimeoutSeconds = 1 };
        await using var manager = new WhisperServerManager(config, launcher, client, pollIntervalMs: 20);

        Assert.False(await manager.StartAsync());
        Assert.False(manager.IsReady);
    }

    [Fact]
    public async Task Stop_Dispose_KillsProcessTree()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var launcher = new FakeProcessLauncher();
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        var manager = new WhisperServerManager(Config(server.BaseAddress), launcher, client, pollIntervalMs: 20);

        Assert.True(await manager.StartAsync());
        await manager.DisposeAsync();

        Assert.True(launcher.LastHandle!.KillAllCalled);
        Assert.False(manager.IsReady);
    }

    [Fact]
    public async Task ProcessExitsBeforeReady_StartReturnsFalse_AndCrashEventFires()
    {
        var launcher = new FakeProcessLauncher();
        // No HTTP server at all: the port is dead, and the "process" dies immediately.
        int deadPort = FakeHttpServer.GetFreePort();
        var config = new VoiceConfig
        {
            ServerExecutablePath = @"C:\tools\whisper-server.exe",
            Port = deadPort,
            StartupTimeoutSeconds = 1,
        };

        using var client = LoopbackHttpClientFactory.Create(config.BaseUrl);
        var manager = new WhisperServerManager(config, launcher, client, pollIntervalMs: 20);

        var crashEvents = new List<WhisperServerCrashedEventArgs>();
        manager.Crashed += (_, e) => crashEvents.Add(e);

        Assert.False(await manager.StartAsync());
        launcher.LastHandle!.Exit(42);
        launcher.LastHandle.Emit("model load failed");

        Assert.Contains(crashEvents, e => e.ExitCode == 42 && e.LastOutput == "model load failed");
    }

    [Fact]
    public async Task ProcessExitsWithDllNotFound_LastStartFailureIncludesHint()
    {
        // Custom launcher that returns a handle pre-configured to exit with 0xC0000135
        const int dllNotFound = unchecked((int)0xC0000135);
        var launcher = new DllNotFoundLauncher(dllNotFound);
        int deadPort = FakeHttpServer.GetFreePort();
        var config = new VoiceConfig
        {
            ServerExecutablePath = @"C:\tools\whisper-server.exe",
            Port = deadPort,
            StartupTimeoutSeconds = 1,
        };

        using var client = LoopbackHttpClientFactory.Create(config.BaseUrl);
        await using var manager = new WhisperServerManager(config, launcher, client, pollIntervalMs: 20);

        Assert.False(await manager.StartAsync());

        // LastStartFailure should include the human-readable hint
        Assert.NotNull(manager.LastStartFailure);
        Assert.Contains("0xC0000135", manager.LastStartFailure);
        Assert.Contains("Visual C++ runtime", manager.LastStartFailure);
        Assert.Contains("VC++ 2015-2022", manager.LastStartFailure);
    }

    private sealed class DllNotFoundLauncher : IProcessLauncher
    {
        private readonly int _exitCode;
        public DllNotFoundLauncher(int exitCode) => _exitCode = exitCode;

        public IProcessHandle Start(ProcessStartInfo startInfo)
        {
            var handle = new FakeProcessHandle();
            handle.Exit(_exitCode);
            return handle;
        }
    }

    [Fact]
    public void NonLoopbackConfig_IsRejectedAtConstruction()
    {
        using var client = new HttpClient();
        var config = new VoiceConfig
        {
            ServerExecutablePath = "server.exe",
            Port = FakeHttpServer.GetFreePort(),
        };
        // Default port maps to 127.0.0.1, so force a bad URL by pointing the client
        // check at Validate: only way to get non-loopback here is a corrupt config,
        // so assert the guard at the client-factory level instead.
        Assert.Throws<InvalidOperationException>(
            () => LoopbackHttpClientFactory.Create(new Uri($"http://10.1.2.3:{config.Port}")));
    }

    // ── RM-0.2.0 D1 regression tests ───────────────────────────────────────

    /// <summary>
    /// D1: a healthy whisper server that is ALREADY bound to the port must be
    /// adopted even when the duplicate the manager spawns dies immediately
    /// ("port in use"). The old code checked IsProcessGone before probing health,
    /// so the live server was never adopted and the start timed out.
    /// </summary>
    [Fact]
    public async Task Start_HealthyServerAlreadyUp_DuplicateDies_Adopts()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var launcher = new FakeProcessLauncher(startsExited: true); // duplicate dies on port-in-use
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(Config(server.BaseAddress), launcher, client, pollIntervalMs: 20);

        Assert.True(await manager.StartAsync());
        Assert.True(manager.IsReady);
    }

    /// <summary>
    /// D1: a failed start (no server answers the port) must not poison a retry.
    /// The second <see cref="WhisperServerManager.StartAsync"/> must go back to the
    /// launcher instead of returning the stale <c>IsReady == false</c> immediately.
    /// </summary>
    [Fact]
    public async Task Start_FailedTimeout_DoesNotPoisonRetry()
    {
        int deadPort = FakeHttpServer.GetFreePort();
        var config = new VoiceConfig
        {
            ServerExecutablePath = @"C:\tools\whisper-server.exe",
            Port = deadPort,
            StartupTimeoutSeconds = 1,
        };
        var launcher = new FakeProcessLauncher();
        using var client = LoopbackHttpClientFactory.Create(config.BaseUrl);
        await using var manager = new WhisperServerManager(config, launcher, client, pollIntervalMs: 20);

        Assert.False(await manager.StartAsync());
        int afterFirst = launcher.StartCount;
        Assert.Equal(1, afterFirst);

        // The retry must re-launch (start a fresh process), not short-circuit on
        // the stale IsReady. It will time out again (still no server), but the
        // proof is that the launcher was invoked a second time.
        Assert.False(await manager.StartAsync());
        Assert.True(launcher.StartCount > afterFirst, "a failed start must not poison the retry");
    }

    // ── RM-0.2.0 D2 probe tests ─────────────────────────────────────────────

    [Fact]
    public static async Task ProbeEndpointHealth_HealthyServer_ReturnsTrue()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var (healthy, error) = await WhisperServerManager.ProbeEndpointHealthAsync(server.BaseAddress);

        Assert.True(healthy);
        Assert.Null(error);
    }

    [Fact]
    public static async Task ProbeEndpointHealth_Unreachable_ReturnsFalseWithError()
    {
        var baseUrl = new Uri($"http://127.0.0.1:{FakeHttpServer.GetFreePort()}/");
        var (healthy, error) = await WhisperServerManager.ProbeEndpointHealthAsync(baseUrl, TimeSpan.FromSeconds(2));

        Assert.False(healthy);
        Assert.False(string.IsNullOrWhiteSpace(error), "a failed probe must carry a human-readable reason");
    }

    [Fact]
    public static async Task ProbeEndpointHealth_NonLoopback_IsRefused()
    {
        var (healthy, error) = await WhisperServerManager.ProbeEndpointHealthAsync(new Uri("http://192.168.5.70:8096/"));

        Assert.False(healthy);
        Assert.Contains("loopback", error);
    }

    // ── UT-E: DecodeExitCode pure function tests ───────────────────────────

    [Fact]
    public static void DecodeExitCode_DllNotFound_ReturnsHint()
    {
        // 0xC0000135 = STATUS_DLL_NOT_FOUND = -1073741515 (signed 32-bit)
        const int dllNotFound = unchecked((int)0xC0000135);

        string? hint = WhisperServerManager.DecodeExitCode(dllNotFound);

        Assert.NotNull(hint);
        Assert.Contains("0xC0000135", hint);
        Assert.Contains("Visual C++ runtime", hint);
        Assert.Contains("VC++ 2015-2022", hint);
    }

    [Fact]
    public static void DecodeExitCode_OtherCodes_ReturnsNull()
    {
        Assert.Null(WhisperServerManager.DecodeExitCode(0));
        Assert.Null(WhisperServerManager.DecodeExitCode(1));
        Assert.Null(WhisperServerManager.DecodeExitCode(-1));
        Assert.Null(WhisperServerManager.DecodeExitCode(42));
        Assert.Null(WhisperServerManager.DecodeExitCode(-1073741514)); // adjacent code
    }

    // ── CJ-P2-13R: Detach PID record + Crashed on silent exit ─────────────

    /// <summary>
    /// CJ-P2-13R(d): Detach() must record the pid of the server it leaves
    /// running, so a later cleanup path can find the orphan — while the server
    /// itself keeps running (that behaviour is intentional).
    /// </summary>
    [Fact]
    public async Task Detach_RecordsServerPid_ForLaterOrphanCleanup()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var launcher = new FakeProcessLauncher();
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(Config(server.BaseAddress), launcher, client, pollIntervalMs: 20);

        Assert.Null(manager.DetachedServerPid); // nothing detached yet
        Assert.True(await manager.StartAsync());

        manager.Detach();

        Assert.Equal(launcher.LastHandle!.ProcessId, manager.DetachedServerPid);
        Assert.False(launcher.LastHandle.KillAllCalled, "detach must not kill the server");
        Assert.True(manager.IsReady, "the detached server keeps serving");
    }

    /// <summary>
    /// CJ-P2-13R(b): a process that exits WITHOUT emitting another output line
    /// used to go unreported (Crashed only fired from the output path). The
    /// exit notification must now raise Crashed exactly once — and late output
    /// arriving afterwards must not double-report the same crash.
    /// </summary>
    [Fact]
    public async Task SilentExitAfterReady_CrashedFiresExactlyOnce_WithoutAnyOutputLine()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var launcher = new FakeProcessLauncher();
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(Config(server.BaseAddress), launcher, client, pollIntervalMs: 20);

        Assert.True(await manager.StartAsync());

        var crashEvents = new List<WhisperServerCrashedEventArgs>();
        manager.Crashed += (_, e) => crashEvents.Add(e);

        // Silent crash: the process exits and never emits another output line.
        launcher.LastHandle!.Exit(13);
        launcher.LastHandle.RaiseExited();

        Assert.Single(crashEvents);
        Assert.Equal(13, crashEvents[0].ExitCode);

        // Output arriving after the exit must not double-report the crash.
        launcher.LastHandle.Emit("trailing line after death");
        Assert.Single(crashEvents);
    }

    /// <summary>
    /// CJ-P2-13R(b): an intentional Stop() kills the tree itself — the exit
    /// that causes, even if its notification arrives late, is not a crash.
    /// </summary>
    [Fact]
    public async Task IntentionalStop_DoesNotRaiseCrashed()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var launcher = new FakeProcessLauncher();
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(Config(server.BaseAddress), launcher, client, pollIntervalMs: 20);

        Assert.True(await manager.StartAsync());
        var crashEvents = new List<WhisperServerCrashedEventArgs>();
        manager.Crashed += (_, e) => crashEvents.Add(e);

        manager.Stop();

        // A late exit notification racing our own Kill() must not be reported.
        launcher.LastHandle!.RaiseExited();
        Assert.Empty(crashEvents);
    }

    /// <summary>
    /// CJ-P2-13R(b)+(d): after Detach() the server belongs to the session, not
    /// to us — its later death is neither our crash to report nor our kill.
    /// </summary>
    [Fact]
    public async Task DetachedServerLaterDeath_DoesNotRaiseCrashed()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var launcher = new FakeProcessLauncher();
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(Config(server.BaseAddress), launcher, client, pollIntervalMs: 20);

        Assert.True(await manager.StartAsync());
        var crashEvents = new List<WhisperServerCrashedEventArgs>();
        manager.Crashed += (_, e) => crashEvents.Add(e);

        manager.Detach();
        launcher.LastHandle!.Exit(1);
        launcher.LastHandle.RaiseExited();

        Assert.Empty(crashEvents);
    }

    /// <summary>
    /// CJ-P2-13R(b): the adopt-or-start duplicate dying silently is the
    /// EXPECTED path (port already in use) — a late exit notification for it
    /// must never be mistaken for a crash of the adopted server.
    /// </summary>
    [Fact]
    public async Task AdoptCase_DuplicateDiesSilently_NoCrashedIsRaised()
    {
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct));
        var launcher = new FakeProcessLauncher(startsExited: true); // duplicate dies on port-in-use
        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(Config(server.BaseAddress), launcher, client, pollIntervalMs: 20);

        var crashEvents = new List<WhisperServerCrashedEventArgs>();
        manager.Crashed += (_, e) => crashEvents.Add(e);

        Assert.True(await manager.StartAsync()); // adopts the healthy endpoint
        Assert.True(manager.IsReady);

        // The duplicate's exit notification arrives late — adoption is the
        // expected outcome, not a crash.
        launcher.LastHandle!.RaiseExited();

        Assert.Empty(crashEvents);
    }

    /// <summary>
    /// CJ-P2-13R(b): a process that dies BEFORE readiness is reported
    /// synchronously through StartAsync → false + LastStartFailure; Crashed is
    /// reserved for the running-server case (and the adopt duplicate must
    /// never trip it).
    /// </summary>
    [Fact]
    public async Task SilentExitBeforeReady_ReportedAsStartFailure_NotCrashed()
    {
        int deadPort = FakeHttpServer.GetFreePort();
        var config = new VoiceConfig
        {
            ServerExecutablePath = @"C:\tools\whisper-server.exe",
            Port = deadPort,
            StartupTimeoutSeconds = 1,
        };
        var launcher = new FakeProcessLauncher(startsExited: true);
        using var client = LoopbackHttpClientFactory.Create(config.BaseUrl);
        await using var manager = new WhisperServerManager(config, launcher, client, pollIntervalMs: 20);

        var crashEvents = new List<WhisperServerCrashedEventArgs>();
        manager.Crashed += (_, e) => crashEvents.Add(e);

        Assert.False(await manager.StartAsync());
        Assert.Contains("exited before it became ready", manager.LastStartFailure);
        Assert.Empty(crashEvents);
    }
}
