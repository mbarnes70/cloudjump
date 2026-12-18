namespace CloudJump.Safety;

/// <summary>
/// Enforces the egress rules (DESIGN.md §6.4 / §9): planner/provider traffic may
/// only go to explicitly configured endpoints, and speech-to-text must stay
/// loopback-only. This is a pure policy object — the transport layer calls it
/// before opening any connection and honours the thrown exceptions by refusing
/// to connect. Nothing here performs I/O.
/// </summary>
public sealed class EgressGuard
{
    private readonly HashSet<string> _allowedProviders;
    private readonly Uri? _sttEndpoint;

    /// <param name="allowedProviders">Provider endpoints the agent may talk to.</param>
    /// <param name="sttEndpoint">The configured speech-to-text endpoint (must be loopback).</param>
    public EgressGuard(IEnumerable<Uri>? allowedProviders = null, Uri? sttEndpoint = null)
    {
        _allowedProviders = new HashSet<string>(StringComparer.Ordinal);
        if (allowedProviders is not null)
        {
            foreach (Uri p in allowedProviders) AddAllowedProvider(p);
        }
        _sttEndpoint = sttEndpoint;
    }

    /// <summary>The configured STT endpoint, if any.</summary>
    public Uri? SttEndpoint => _sttEndpoint;

    /// <summary>Allowlist one provider endpoint.</summary>
    public void AddAllowedProvider(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _allowedProviders.Add(KeyOf(endpoint));
    }

    /// <summary>True when <paramref name="endpoint"/> is an allowlisted provider.</summary>
    public bool IsAllowedProvider(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return _allowedProviders.Contains(KeyOf(endpoint));
    }

    /// <summary>
    /// True when <paramref name="endpoint"/> is loopback (127.0.0.1, ::1, or
    /// localhost). STT must never leave the machine, so anything else is refused.
    /// </summary>
    public static bool IsLoopback(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Scheme is not ("http" or "https" or "ws" or "wss"))
            return false;
        string host = endpoint.Host.Trim().ToLowerInvariant();
        return host is "127.0.0.1" or "::1" or "[::1]" or "localhost";
    }

    /// <summary>
    /// Enforce loopback-only for the STT endpoint. Throws if it is not loopback,
    /// so the caller refuses to start voice. Also enforces the constructor-configured
    /// STT endpoint when one was supplied.
    /// </summary>
    public void EnsureSttLoopback(Uri? sttEndpoint = null)
    {
        Uri target = sttEndpoint ?? _sttEndpoint
            ?? throw new InvalidOperationException("No STT endpoint configured; refusing to start voice.");
        if (!IsLoopback(target))
            throw new InvalidOperationException(
                $"STT endpoint '{target}' is not loopback-only; refusing to start voice (speech must stay on this machine).");
    }

    /// <summary>Enforce that <paramref name="endpoint"/> is an allowlisted provider.</summary>
    public void EnsureAllowedProvider(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!IsAllowedProvider(endpoint))
            throw new InvalidOperationException(
                $"Provider endpoint '{endpoint}' is not an allowed egress target; refusing to connect.");
    }

    /// <summary>Endpoint identity is scheme+host+port; path/query are irrelevant for egress policy.</summary>
    private static string KeyOf(Uri u) =>
        $"{u.Scheme.ToLowerInvariant()}://{u.Host.ToLowerInvariant()}:{u.Port}";
}