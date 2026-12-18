using System;
using Xunit;
using CloudJump.Safety;

namespace CloudJump.Safety.Tests;

public class EgressGuardTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8096/v1", true)]
    [InlineData("http://localhost:8096/", true)]
    [InlineData("http://[::1]:9000/", true)]
    [InlineData("ws://127.0.0.1:8767/session", true)]
    [InlineData("http://192.168.5.70:8096/v1", false)]
    [InlineData("http://example.com:80/", false)]
    [InlineData("http://10.0.0.5:8080/", false)]
    public void IsLoopback_Detects(string url, bool expected)
    {
        Assert.Equal(expected, EgressGuard.IsLoopback(new Uri(url)));
    }

    [Fact]
    public void IsLoopback_NonHttpScheme_IsFalse()
    {
        Assert.False(EgressGuard.IsLoopback(new Uri("ftp://127.0.0.1/")));
    }

    [Fact]
    public void AddAllowedProvider_MatchesBySchemeHostPort()
    {
        var g = new EgressGuard();
        g.AddAllowedProvider(new Uri("http://192.168.5.70:8096/v1"));
        Assert.True(g.IsAllowedProvider(new Uri("http://192.168.5.70:8096/v1")));
        Assert.True(g.IsAllowedProvider(new Uri("http://192.168.5.70:8096/other")));  // path irrelevant
        Assert.False(g.IsAllowedProvider(new Uri("http://192.168.5.70:9096/v1")));     // different port
        Assert.False(g.IsAllowedProvider(new Uri("http://192.168.5.71:8096/v1")));     // different host
    }

    [Fact]
    public void EnsureAllowedProvider_Allowed_DoesNotThrow()
    {
        var g = new EgressGuard(new[] { new Uri("http://192.168.5.70:8096") });
        g.EnsureAllowedProvider(new Uri("http://192.168.5.70:8096/v1"));
    }

    [Fact]
    public void EnsureAllowedProvider_NotAllowed_Throws()
    {
        var g = new EgressGuard(new[] { new Uri("http://192.168.5.70:8096") });
        Assert.Throws<InvalidOperationException>(() => g.EnsureAllowedProvider(new Uri("http://evil.example:80/")));
    }

    [Fact]
    public void EnsureSttLoopback_Loopback_DoesNotThrow()
    {
        var g = new EgressGuard(sttEndpoint: new Uri("http://127.0.0.1:9000/"));
        g.EnsureSttLoopback();
    }

    [Fact]
    public void EnsureSttLoopback_NonLoopback_Throws()
    {
        var g = new EgressGuard();
        Assert.Throws<InvalidOperationException>(() => g.EnsureSttLoopback(new Uri("http://10.0.0.5:9000/")));
    }

    [Fact]
    public void EnsureSttLoopback_NoConfig_Throws()
    {
        var g = new EgressGuard();
        Assert.Throws<InvalidOperationException>(() => g.EnsureSttLoopback());
    }

    [Fact]
    public void IsAllowedProvider_NullEndpoint_Throws()
    {
        var g = new EgressGuard();
        Assert.Throws<ArgumentNullException>(() => g.IsAllowedProvider(null!));
    }

    [Fact]
    public void SttEndpoint_IsExposed()
    {
        var stt = new Uri("http://127.0.0.1:9000/");
        var g = new EgressGuard(sttEndpoint: stt);
        Assert.Equal(stt, g.SttEndpoint);
    }
}