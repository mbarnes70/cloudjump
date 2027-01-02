using System.Net;
using System.Text;
using CloudJump.Core.Settings;

namespace CloudJump.Voice.Tests;

/// <summary>
/// Tests for the shared STT health check (t_3aa15ceb): /health + transcription
/// probe factored out so both the Test button and "Enable Voice" run the same
/// logic. Also covers the CJ-P2-13 stale-IsReady fix (dead server flips the
/// status) and the TTS "not configured" settings defaults.
/// </summary>
public class SttHealthCheckTests
{
    private static HttpListenerContext ReplyJson(HttpListenerContext ctx, int status, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes);
        ctx.Response.Close();
        return ctx;
    }

    // ---- Fix 1: shared health check ------------------------------------

    [Fact]
    public async Task CheckAsync_HealthyEndpointWithTranscription_ReturnsIsHealthy()
    {
        using var server = new FakeHttpServer((ctx, _) =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/health")
            {
                ReplyJson(ctx, 200, "{\"status\":\"ok\"}");
                return Task.CompletedTask;
            }
            ReplyJson(ctx, 200, "{\"text\":\"\"}");
            return Task.CompletedTask;
        });

        var result = await SttHealthCheck.CheckAsync(server.BaseAddress, "ggml-small.bin");

        Assert.True(result.Health);
        Assert.True(result.TranscriptionOk);
        Assert.True(result.IsHealthy);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task CheckAsync_EndpointDown_ReportsUnhealthyWithoutTranscription()
    {
        // Nothing listening on this port.
        var port = FakeHttpServer.GetFreePort();
        var target = new Uri($"http://127.0.0.1:{port}/");

        var result = await SttHealthCheck.CheckAsync(target, "ggml-small.bin");

        Assert.False(result.Health);
        Assert.Null(result.TranscriptionOk); // skipped, health failed
        Assert.False(result.IsHealthy);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public async Task CheckAsync_HealthOkButTranscriptionFails_ReturnsUnhealthyWithError()
    {
        using var server = new FakeHttpServer((ctx, _) =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/health")
            {
                ReplyJson(ctx, 200, "{\"status\":\"ok\"}");
                return Task.CompletedTask;
            }
            ReplyJson(ctx, 404, "not found");
            return Task.CompletedTask;
        });

        var result = await SttHealthCheck.CheckAsync(server.BaseAddress, "ggml-small.bin");

        Assert.True(result.Health);
        Assert.False(result.TranscriptionOk);
        Assert.False(result.IsHealthy);
        Assert.Contains("404", result.Error);
    }

    [Fact]
    public async Task CheckAsync_NonLoopbackTarget_FailsClosedWithGuardError()
    {
        var result = await SttHealthCheck.CheckAsync(new Uri("http://10.1.2.3:8080/"), "ggml-small.bin");

        Assert.False(result.Health);
        Assert.False(result.IsHealthy);
    }

    [Fact]
    public void SilenceWav_HasValidRiffHeaderAndDataSize()
    {
        var wav = SttHealthCheck.BuildSilenceWav16kHz16bitMono(1);

        Assert.Equal(44 + 16000 * 2, wav.Length); // header + 1s of 16-bit mono samples
        Assert.Equal("RIFF"u8.ToArray(), wav[0..4]);
        Assert.Equal("WAVE"u8.ToArray(), wav[8..12]);
        Assert.Equal("data"u8.ToArray(), wav[36..40]);
        Assert.All(wav[44..], b => Assert.Equal(0, b)); // silence
    }

    // ---- Fix 2: TTS endpoint defaults + neutral status ------------------

    [Fact]
    public void TtsEndpoint_DefaultIsEmpty_NotTheSttServer()
    {
        var settings = new ConnectionSettings();

        // The old default pointed at the whisper STT server and made every
        // Test show a false red. Unset = "not configured" now.
        Assert.Equal(string.Empty, settings.TtsEndpoint);
    }

    [Fact]
    public void ConnectionStatus_NotConfigured_IsDistinctNeutralStateFromFailed()
    {
        Assert.NotEqual(ConnectionStatus.Failed, ConnectionStatus.NotConfigured);
        Assert.NotEqual(ConnectionStatus.Unknown, ConnectionStatus.NotConfigured);
        Assert.NotEqual(ConnectionStatus.Connected, ConnectionStatus.NotConfigured);
    }

    // ---- Fix 3: stale IsReady (CJ-P2-13) --------------------------------

    [Fact]
    public async Task IsReady_FlipsToFalse_WhenServerProcessExits()
    {
        using var server = new FakeHttpServer((ctx, _) =>
        {
            ReplyJson(ctx, 200, "{\"status\":\"ok\"}");
            return Task.CompletedTask;
        });
        var launcher = new FakeProcessLauncher(startsExited: false);
        var manager = CreateStartedManager(server.BaseAddress, launcher);

        Assert.True(manager.IsReady);

        // CJ-P2-13: the process crashes AFTER a successful start. The old
        // one-shot IsReady stayed true forever; the computed property must
        // re-check the live handle and flip to false.
        launcher.LastHandle!.Exit(1);

        Assert.False(manager.IsReady);
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task IsReady_FalseAfterStop_EvenWithoutHealthProbe()
    {
        using var server = new FakeHttpServer((ctx, _) =>
        {
            ReplyJson(ctx, 200, "{\"status\":\"ok\"}");
            return Task.CompletedTask;
        });
        var launcher = new FakeProcessLauncher();
        var manager = CreateStartedManager(server.BaseAddress, launcher);
        Assert.True(manager.IsReady);

        manager.Stop(); // process tree killed

        Assert.False(manager.IsReady);
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task IsReady_TrueAfterDetach_ThenFalseWhenDetachedProcessIsKilled()
    {
        using var server = new FakeHttpServer((ctx, _) =>
        {
            ReplyJson(ctx, 200, "{\"status\":\"ok\"}");
            return Task.CompletedTask;
        });
        var launcher = new FakeProcessLauncher();
        var manager = CreateStartedManager(server.BaseAddress, launcher);

        // The Test-button flow: detach (leave the server running, unowned).
        manager.Detach();
        Assert.True(manager.IsReady); // detached manager keeps its health result

        manager.Stop(); // Stop() still resets readiness, detached or not
        Assert.False(manager.IsReady);
        await manager.DisposeAsync();
    }

    private static WhisperServerManager CreateStartedManager(Uri baseUrl, IProcessLauncher launcher)
    {
        var config = new VoiceConfig
        {
            ServerExecutablePath = "C:\\fake\\whisper-server.exe",
            ServerArguments = "-m fake.bin --host 127.0.0.1",
            Port = baseUrl.Port,
            ModelPath = "C:\\fake\\ggml-small.bin",
            StartupTimeoutSeconds = 10,
        };
        using var client = new HttpClient { BaseAddress = baseUrl };
        var manager = new WhisperServerManager(config, launcher, client);
        var started = manager.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(started, "fake server should adopt the health probe");
        return manager;
    }
}
