using System;

namespace CloudJump.Brain.Transport;

/// <summary>
/// Minimal auth seam for the WebSocket transport.
/// Phase 1: null = no auth (loopback only). Future: implement JWT, token, mTLS, etc.
/// </summary>
public interface ITransportAuth
{
    /// <summary>
    /// Called when a new WebSocket connection attempt arrives on the server.
    /// Return true to allow, false to reject with 403 / 1008.
    /// </summary>
    /// <param name="remoteIp">Remote IP address (e.g., "127.0.0.1").</param>
    /// <param name="path">Request path (e.g., "/v1/session").</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if authorized.</returns>
    Task<bool> AuthorizeAsync(string remoteIp, string path, CancellationToken ct = default);
}

/// <summary>
/// Null auth — allows everything. Used when no auth is configured.
/// </summary>
public sealed class NullTransportAuth : ITransportAuth
{
    public static readonly NullTransportAuth Instance = new();

    private NullTransportAuth() { }

    public Task<bool> AuthorizeAsync(string remoteIp, string path, CancellationToken ct = default)
        => Task.FromResult(true);
}