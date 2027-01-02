/// <summary>
/// CJ-P2-8: transport enforcement of the EgressGuard policy.
/// </summary>
namespace CloudJump.Brain;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Safety;

/// <summary>
/// CJ-P2-8: a <see cref="DelegatingHandler"/> that enforces the EgressGuard
/// provider allowlist on EVERY request before any socket I/O happens
/// (DESIGN.md §6.4 / §9: planner/provider traffic may only go to explicitly
/// configured endpoints). Redirects are verified too: the underlying
/// <see cref="HttpClientHandler"/> must be created with
/// <see cref="HttpClientHandler.AllowAutoRedirect"/> = false, and this handler
/// follows redirects itself — but only after re-checking each redirect target
/// against the guard; a redirect to a non-allowlisted endpoint is refused
/// (throws the guard's <see cref="InvalidOperationException"/>).
/// </summary>
public sealed class EgressGuardDelegatingHandler : DelegatingHandler
{
    private const int MaxRedirects = 5;

    private readonly EgressGuard _guard;

    /// <param name="guard">The egress policy to enforce. Required.</param>
    public EgressGuardDelegatingHandler(EgressGuard guard)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
    }

    /// <summary>
    /// Builds an <see cref="EgressGuard"/> whose allowlist is exactly the
    /// client's own configured base endpoint plus any extra configured
    /// provider endpoints. Unparseable/non-http(s) base URLs return null —
    /// the caller then sends unguarded, and the request fails at send time
    /// exactly as before (fail-open only for malformed configuration, which
    /// the guard itself cannot meaningfully police; an EMPTY allowlist stays
    /// fail-closed per EgressGuard's existing semantics).
    /// </summary>
    public static EgressGuard? TryCreateGuard(string? baseUrl, IEnumerable<string>? additionalAllowedEndpoints)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? baseUri) ||
            baseUri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var guard = new EgressGuard();
        guard.AddAllowedProvider(baseUri);
        if (additionalAllowedEndpoints is not null)
        {
            foreach (string endpoint in additionalAllowedEndpoints)
            {
                if (Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? parsed) &&
                    parsed.Scheme is "http" or "https")
                {
                    guard.AddAllowedProvider(parsed);
                }
            }
        }

        return guard;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not null)
        {
            // Throws InvalidOperationException (never connects) when the
            // target is not an allowed egress endpoint.
            _guard.EnsureAllowedProvider(request.RequestUri);
        }

        HttpResponseMessage response = await base.SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            for (int redirect = 0; redirect < MaxRedirects; redirect++)
            {
                if (!IsRedirect(response))
                {
                    return response;
                }

                Uri? location = response.Headers.Location;
                if (location is null)
                {
                    return response;
                }

                Uri next = location.IsAbsoluteUri
                    ? location
                    : new Uri(request.RequestUri!, location);

                // Redirect targets are checked against the same allowlist;
                // a non-allowed target throws and no connection is made.
                _guard.EnsureAllowedProvider(next);

                HttpRequestMessage nextRequest = CloneForRedirect(request, next, response.StatusCode);
                response.Dispose();
                request = nextRequest;
                response = await base.SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool IsRedirect(HttpResponseMessage response) =>
        response.StatusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static HttpRequestMessage CloneForRedirect(
        HttpRequestMessage original, Uri next, HttpStatusCode status)
    {
        // Mirror HttpClient's default redirect semantics: 303 always becomes
        // GET; 301/302 downgrade POST to GET; 307/308 keep the method.
        HttpMethod method = status switch
        {
            HttpStatusCode.SeeOther => HttpMethod.Get,
            HttpStatusCode.MovedPermanently when original.Method == HttpMethod.Post => HttpMethod.Get,
            HttpStatusCode.Found when original.Method == HttpMethod.Post => HttpMethod.Get,
            _ => original.Method,
        };

        var clone = new HttpRequestMessage(method, next);
        if (method == original.Method && original.Content is not null)
        {
            // The request body stream has not been read yet, so it can be sent again.
            clone.Content = original.Content;
        }

        foreach (var header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }
}
