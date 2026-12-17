namespace CloudJump.Brain;

/// <summary>
/// Parses and represents a vendor:model provider string.
/// v1 supports: openai-compatible:<url-or-alias>, fake:
/// </summary>
public class ProviderString
{
    /// <summary>The vendor identifier (e.g. "openai-compatible", "fake").</summary>
    public string Vendor { get; }

    /// <summary>The model or alias identifier.</summary>
    public string Model { get; }

    /// <summary>Whether this is the openai-compatible vendor.</summary>
    public bool IsOpenAICompatible => Vendor.Equals("openai-compatible", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether this is the fake vendor.</summary>
    public bool IsFake => Vendor.Equals("fake", StringComparison.OrdinalIgnoreCase);

    /// <summary>Creates a ProviderString from a "vendor:model" string.</summary>
    /// <exception cref="FormatException">Thrown when the string is not in vendor:model format.</exception>
    public static ProviderString Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new FormatException("Provider string cannot be null or whitespace.");

        var colonIdx = input.IndexOf(':');
        if (colonIdx < 0)
            throw new FormatException(
                $"Invalid provider string format '{input}'. Expected 'vendor:model' format.");

        var vendor = input.Substring(0, colonIdx);
        var model = input.Substring(colonIdx + 1);

        if (string.IsNullOrEmpty(vendor))
            throw new FormatException($"Vendor cannot be empty in provider string '{input}'.");

        if (string.IsNullOrEmpty(model))
            throw new FormatException($"Model cannot be empty in provider string '{input}'.");

        return new ProviderString(vendor, model);
    }

    private ProviderString(string vendor, string model)
    {
        Vendor = vendor;
        Model = model;
    }
}