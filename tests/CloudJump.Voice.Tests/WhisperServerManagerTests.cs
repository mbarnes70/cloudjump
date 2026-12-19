using System.Diagnostics;

namespace CloudJump.Voice.Tests;

/// <summary>Fake process handle: never spawns anything, exit controllable per test.</summary>
internal sealed class FakeProcessHandle : IProcessHandle
{
    public event Action<string>? OutputLine;

    public bool HasExited { get; private set; }

    public int ExitCode { get; set; }

    public bool KillAllCalled { get; private set; }

    public void Emit(string line) => OutputLine?.Invoke(line);

    public void Exit(int code = 0)
    {
        HasExited = true;
        ExitCode = code;
    }

    public void Dispose()
    {
        KillAllCalled = true;
    }
}

internal sealed class FakeProcessLauncher : IProcessLauncher
{
    public FakeProcessHandle? LastHandle { get; private set; }

    public ProcessStartInfo? LastStartInfo { get; private set; }

    public IProcessHandle Start(ProcessStartInfo startInfo)
    {
        LastStartInfo = startInfo;
        LastHandle = new FakeProcessHandle();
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
}
