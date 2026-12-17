namespace CloudJump.Brain;

/// <summary>
/// Exception thrown when a provider is unreachable (network failure, timeout, DNS failure, etc.).
/// </summary>
public class ProviderUnreachableException : Exception
{
    /// <summary>The provider URL that was attempted.</summary>
    public string ProviderUrl { get; }

    /// <summary>Creates a new ProviderUnreachableException.</summary>
    /// <param name="providerUrl">The provider URL that was attempted.</param>
    /// <param name="message">The exception message (keys already scrubbed).</param>
    /// <param name="inner">The inner exception, if any.</param>
    public ProviderUnreachableException(string providerUrl, string message, Exception? inner = null)
        : base(message, inner)
    {
        ProviderUrl = providerUrl ?? throw new ArgumentNullException(nameof(providerUrl));
    }
}

/// <summary>
/// Exception thrown when the provider returns a bad response (4xx/5xx status code).
/// </summary>
public class ProviderBadResponseException : Exception
{
    /// <summary>The HTTP status code returned.</summary>
    public System.Net.HttpStatusCode StatusCode { get; }

    /// <summary>The provider URL that was called.</summary>
    public string ProviderUrl { get; }

    /// <summary>Creates a new ProviderBadResponseException.</summary>
    /// <param name="statusCode">The HTTP status code.</param>
    /// <param name="providerUrl">The provider URL that was called.</param>
    /// <param name="message">The exception message (keys already scrubbed).</param>
    public ProviderBadResponseException(System.Net.HttpStatusCode statusCode, string providerUrl, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ProviderUrl = providerUrl ?? throw new ArgumentNullException(nameof(providerUrl));
    }

    /// <summary>Creates a ProviderBadResponseException from an error body.</summary>
    /// <param name="statusCode">The HTTP status code.</param>
    /// <param name="providerUrl">The provider URL that was called.</param>
    /// <param name="errorBody">The error body from the response.</param>
    /// <returns>A new ProviderBadResponseException with the scrubbed error body.</returns>
    public static ProviderBadResponseException Create(System.Net.HttpStatusCode statusCode, string providerUrl, string? errorBody)
    {
        var scrubbedBody = SecretScrubbber.Scrub(errorBody ?? "");
        var message = scrubbedBody.Length > 0
            ? $"Provider returned {(int)statusCode} status: {scrubbedBody}"
            : $"Provider returned {(int)statusCode} status.";
        return new ProviderBadResponseException(statusCode, providerUrl, message);
    }
}

/// <summary>
/// Exception thrown when the requested model is not available on the provider.
/// </summary>
public class ModelNotAvailableException : Exception
{
    /// <summary>The model name that is not available.</summary>
    public string ModelName { get; }

    /// <summary>The provider URL.</summary>
    public string ProviderUrl { get; }

    /// <summary>Creates a new ModelNotAvailableException.</summary>
    /// <param name="modelName">The model name that is not available.</param>
    /// <param name="providerUrl">The provider URL.</param>
    /// <param name="message">The exception message.</param>
    public ModelNotAvailableException(string modelName, string providerUrl, string message)
        : base(message)
    {
        ModelName = modelName ?? throw new ArgumentNullException(nameof(modelName));
        ProviderUrl = providerUrl ?? throw new ArgumentNullException(nameof(providerUrl));
    }
}