using System.Net;

namespace CloudJump.Voice.Tests;

public class VoiceConfigTests
{
    private static VoiceConfig ValidConfig(int port = 8178) => new()
    {
        ServerExecutablePath = @"C:\tools\whisper-server.exe",
        ServerArguments = "-m model.bin --host 127.0.0.1",
        Port = port,
        ModelPath = @"C:\models\ggml-small.bin",
    };

    [Fact]
    public void ValidConfig_PassesValidation()
    {
        Assert.Equal(VoiceConfigError.None, ValidConfig().Validate());
    }

    [Fact]
    public void BaseUrl_IsAlwaysLoopback()
    {
        var url = ValidConfig(port: 9123).BaseUrl;
        Assert.Equal(new Uri($"http://{IPAddress.Loopback}:9123"), url);
        Assert.True(LoopbackGuard.IsLoopback(url));
    }

    [Theory]
    [InlineData(0, VoiceConfigError.InvalidPort)]
    [InlineData(-1, VoiceConfigError.InvalidPort)]
    [InlineData(70000, VoiceConfigError.InvalidPort)]
    public void BadPort_IsRejected(int port, VoiceConfigError expected)
    {
        Assert.Equal(expected, ValidConfig(port).Validate());
    }

    [Fact]
    public void MissingExecutablePath_IsRejected()
    {
        Assert.Equal(
            VoiceConfigError.MissingExecutablePath,
            (ValidConfig() with { ServerExecutablePath = "" }).Validate());
    }

    [Fact]
    public void NoHardCodedPort_AssertedByConstruction()
    {
        // The port is a config property, not a constant baked into a URL string.
        var a = ValidConfig(port: 1111).BaseUrl;
        var b = ValidConfig(port: 2222).BaseUrl;
        Assert.NotEqual(a, b);
        Assert.Contains(":1111", a.ToString());
        Assert.Contains(":2222", b.ToString());
    }
}
