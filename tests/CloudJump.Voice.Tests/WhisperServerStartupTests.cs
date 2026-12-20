using System.Diagnostics;
using System.Text;
using CloudJump.Brain.Decider;
using CloudJump.Voice;
using Xunit;

namespace CloudJump.Voice.Tests;

/// <summary>
/// P2-38: voice server start glue. Proves (1) BuildServerArguments composes
/// -m/--host/--port/--inference-path; (2) server starts before transcribe;
/// (3) startup failure surfaces promptly, never a hang. Fakes only.</summary>
public class WhisperServerStartupTests
{
    private const string TestModel = @"C:\models\ggml-small.bin";
    private static readonly byte[] FakeWav = "fake-wav"u8.ToArray();

    [Fact]
    public void BuildServerArguments_IsLongFormModelHostPortInferencePath()
        => Assert.Equal(
            $"-m \"{TestModel}\" --host 127.0.0.1 --port 8178 --inference-path /v1/audio/transcriptions",
            WhisperServerManager.BuildServerArguments(TestModel, 8178));

    [Fact]
    public void BuildServerArguments_DefaultInferencePath_IsTheSharedWhisperEndpoint()
    {
        Assert.Equal("/v1/audio/transcriptions", WhisperEndpoints.Transcriptions);
        Assert.EndsWith($"--inference-path {WhisperEndpoints.Transcriptions}",
            WhisperServerManager.BuildServerArguments("model.bin", 1234));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildServerArguments_EmptyModelPath_Throws(string modelPath)
        => Assert.Throws<ArgumentException>(() => WhisperServerManager.BuildServerArguments(modelPath, 8178));

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public void BuildServerArguments_InvalidPort_Throws(int port)
        => Assert.Throws<ArgumentOutOfRangeException>(() => WhisperServerManager.BuildServerArguments("model.bin", port));

    private static FakeHttpServer StartRoutingServer(string transcriptText) => new((ctx, ct) =>
    {
        switch (ctx.Request.Url!.AbsolutePath)
        {
            case "/health":
                return FakeHttpServer.ServeBytesAsync(ctx, "ok"u8.ToArray(), ct);
            case WhisperEndpoints.Transcriptions:
                return FakeHttpServer.ServeBytesAsync(
                    ctx, Encoding.UTF8.GetBytes($"{{\"text\":\"{transcriptText}\"}}"), ct);
            default:
                ctx.Response.StatusCode = 404; ctx.Response.Close();
                return Task.CompletedTask;
        }
    });

    private static VoiceConfig CreateConfig(Uri serverBase) => new()
    {
        ServerExecutablePath = @"C:\tools\whisper-server.exe",
        ServerArguments = WhisperServerManager.BuildServerArguments(TestModel, serverBase.Port),
        Port = serverBase.Port
    };

    [Fact]
    public async Task Transcribe_WithoutExplicitStart_StartsServerFirst_ThenPosts()
    {
        using var server = StartRoutingServer("open the calculator");
        var launcher = new FakeProcessLauncher();
        var config = CreateConfig(server.BaseAddress);
        using var managerClient = LoopbackHttpClientFactory.Create(server.BaseAddress);
        using var sttClient = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(config, launcher, managerClient, pollIntervalMs: 20);
        await using var stt = new WhisperSttClient(manager, sttClient, TestModel);
        var result = await stt.TranscribeAsync(FakeWav, new SttOptions(), CancellationToken.None);
        Assert.Equal("open the calculator", result.Text);
        Assert.True(manager.IsReady);
        Assert.NotNull(launcher.LastStartInfo);
        Assert.Equal(config.ServerArguments, launcher.LastStartInfo.Arguments);
        Assert.Equal(@"C:\tools\whisper-server.exe", launcher.LastStartInfo.FileName);
    }

    [Fact]
    public async Task Transcribe_WhenServerAlreadyReady_StartsNothingMore()
    {
        using var server = StartRoutingServer("hello");
        var launcher = new FakeProcessLauncher();
        var config = CreateConfig(server.BaseAddress);
        using var managerClient = LoopbackHttpClientFactory.Create(server.BaseAddress);
        using var sttClient = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(config, launcher, managerClient, pollIntervalMs: 20);
        await using var stt = new WhisperSttClient(manager, sttClient, TestModel);
        Assert.True(await manager.StartAsync());
        var firstStart = launcher.LastStartInfo;
        Assert.Equal("hello", (await stt.TranscribeAsync(FakeWav, new SttOptions(), CancellationToken.None)).Text);
        Assert.Same(firstStart, launcher.LastStartInfo);
    }

    [Fact]
    public async Task PttRelease_StartsServerBeforeTranscribe_ReachesTranscript()
    {
        using var server = StartRoutingServer("open the calculator");
        var launcher = new FakeProcessLauncher();
        var config = CreateConfig(server.BaseAddress) with { WakeWord = "" };
        using var managerClient = LoopbackHttpClientFactory.Create(server.BaseAddress);
        using var sttClient = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var manager = new WhisperServerManager(config, launcher, managerClient, pollIntervalMs: 20);
        await using var stt = new WhisperSttClient(manager, sttClient, TestModel);
        var mic = new FakeMicCapture(new[] { new ReadOnlyMemory<byte>(FakeWav) });
        using var ptt = new PushToTalkController();
        using var session = new VoiceSession(mic, stt, new FakeYesDecider(), ptt, config);
        string? transcript = null;
        session.TranscriptReady += t => transcript = t;
        session.TranscriptDiscarded += r => { };
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, true, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, true, Environment.TickCount64));
        mic.SimulateCapture();
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, false, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, false, Environment.TickCount64));
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (transcript is null && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal("open the calculator", transcript);
        Assert.True(manager.IsReady);
    }

    [Fact]
    public async Task Transcribe_StartupFails_ThrowsPromptly_NotHang()
    {
        int deadPort = FakeHttpServer.GetFreePort();
        var config = new VoiceConfig
        {
            ServerExecutablePath = @"C:\tools\whisper-server.exe",
            ServerArguments = WhisperServerManager.BuildServerArguments(TestModel, deadPort),
            Port = deadPort,
            StartupTimeoutSeconds = 1
        };
        using var managerClient = LoopbackHttpClientFactory.Create(config.BaseUrl);
        using var sttClient = LoopbackHttpClientFactory.Create(config.BaseUrl);
        await using var manager = new WhisperServerManager(config, new FakeProcessLauncher(), managerClient, pollIntervalMs: 20);
        await using var stt = new WhisperSttClient(manager, sttClient, TestModel);
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => stt.TranscribeAsync(FakeWav, new SttOptions(), CancellationToken.None));
        sw.Stop();
        Assert.Contains("did not become ready", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"hung {sw.Elapsed}");
        Assert.False(manager.IsReady);
    }

    private sealed class FakeYesDecider : IDecider
    {
        public string Name => "fake-decider";
        public Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default) =>
            Task.FromResult(new SpeechForMeAnswer { Type = "speech_for_me", IsForMe = true, Confidence = 1.0, Reason = "fake-yes" } as DeciderAnswer);
    }
}