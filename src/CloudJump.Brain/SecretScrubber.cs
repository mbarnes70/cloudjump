using System.Text.RegularExpressions;

namespace CloudJump.Brain;

/// <summary>
/// Scrubs secret-looking patterns from exception messages and log text.
/// Removes API keys, bearer tokens, and any sk-* patterns that could leak credentials.
/// </summary>
public static class SecretScrubbber
{
    /// <summary>
    /// Scrubs secret-looking patterns from a string, replacing them with <see cref="Mask"/>.
    /// </summary>
    /// <param name="input">The input string to scrub.</param>
    /// <returns>The scrubbed string with secrets replaced.</returns>
    public static string Scrub(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return input ?? string.Empty;

        var result = input;

        // 1. Mask Bearer tokens in Authorization headers
        result = Regex.Replace(result,
            @"(?i)Authorization\s*:\s*Bearer\s+\S+",
            "Authorization: Bearer <scrubbed>");

        // 2. Mask sk-* prefixed keys (OpenAI API keys, etc.)
        // Match sk- followed by at least 20 alphanumeric characters
        result = Regex.Replace(result,
            @"\bsk-[a-zA-Z0-9]{20,}\b",
            "<scrubbed>");

        // 3. Mask query string key=value pairs where value looks like a key
        // Handles both "?key=value" and "&key=value" as well as "key=value" at start
        result = Regex.Replace(result,
            @"(?<=^|[?&])(api_key|auth|token|secret|password)\s*=\s*\S+",
            m => m.Groups[1].Value + "=<scrubbed>");

        return result;
    }

    /// <summary>Used for any masked value placeholder.</summary>
    private const string Mask = "<scrubbed>";
}