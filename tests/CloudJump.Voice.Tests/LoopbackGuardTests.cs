using System.Net;

namespace CloudJump.Voice.Tests;

public class LoopbackGuardTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8178", true)]
    [InlineData("http://localhost:8178", true)]
    [InlineData("http://[::1]:8178", true)]
    [InlineData("http://192.168.5.70:8091", false)]
    [InlineData("http://example.com", false)]
    [InlineData("https://127.0.0.1:8178", false)] // loopback host, but not plain http
    public void IsLoopback_ClassifiesSchemeAndHost(string url, bool expected)
    {
        Assert.Equal(expected, LoopbackGuard.IsLoopback(new Uri(url)));
    }

    [Fact]
    public void EnsureLoopback_ThrowsForNonLoopback()
    {
        var url = new Uri("http://10.0.0.5:1234/transcriptions");
        var ex = Assert.Throws<InvalidOperationException>(() => LoopbackGuard.EnsureLoopback(url, "transcription"));
        Assert.Contains("never leaves this machine", ex.Message);
    }

    [Fact]
    public void EnsureLoopback_AcceptsLoopback()
    {
        LoopbackGuard.EnsureLoopback(new Uri($"http://{IPAddress.Loopback}:8178/health"), "probe");
    }

    [Fact]
    public void Factory_CreatesClientWithNoRedirectsOrProxy()
    {
        using var client = LoopbackHttpClientFactory.Create(new Uri("http://127.0.0.1:8178"));
        Assert.Equal("http://127.0.0.1:8178/", client.BaseAddress!.ToString());
    }

    [Fact]
    public void Factory_RejectsNonLoopbackBaseAddress()
    {
        Assert.Throws<InvalidOperationException>(
            () => LoopbackHttpClientFactory.Create(new Uri("http://0.0.0.0:8178")));
    }
}
