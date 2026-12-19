using System.Net;

namespace CloudJump.Voice;

/// <summary>
/// Enforces the egress rule for STT (DESIGN.md §6.4/§6.5): whisper.cpp is
/// reached on 127.0.0.1/localhost/[::1] over plain HTTP, with no redirects and
/// no proxy. Every request path through this library asserts the target URL
/// before the socket is opened.
/// </summary>
public static class LoopbackGuard
{
    private static readonly HashSet<string> LoopbackHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "127.0.0.1",
        "localhost",
        "[::1]",
        "::1",
    };

    /// <summary>True when <paramref name="url"/> points at loopback over HTTP.</summary>
    public static bool IsLoopback(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(url.Host);
    }

    /// <summary>True when the host name is a loopback name (no scheme check).</summary>
    public static bool IsLoopbackHost(string host)
    {
        return LoopbackHosts.Contains(host);
    }

    /// <summary>Throws when <paramref name="url"/> is not loopback HTTP.</summary>
    public static void EnsureLoopback(Uri url, string operation)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!IsLoopback(url))
        {
            throw new InvalidOperationException(
                $"Voice operation '{operation}' refused: '{url}' is not loopback HTTP. " +
                "STT traffic never leaves this machine (DESIGN.md §6.4 egress rule).");
        }
    }
}

/// <summary>
/// The only <see cref="HttpClient"/> factory allowed for talking to the local
/// whisper.cpp server. Configured fail-closed: redirects off, proxy off — so a
    /// compromised server cannot bounce a request off-machine.
/// </summary>
public static class LoopbackHttpClientFactory
{
    /// <summary>Creates a client pinned to <paramref name="baseAddress"/> (must be loopback).</summary>
    public static HttpClient Create(Uri baseAddress)
    {
        LoopbackGuard.EnsureLoopback(baseAddress, "client creation");

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            Proxy = null,
            ConnectTimeout = TimeSpan.FromSeconds(2),
        };

        var client = new HttpClient(handler) { BaseAddress = baseAddress };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CloudJump.Voice/0.1");
        return client;
    }
}
