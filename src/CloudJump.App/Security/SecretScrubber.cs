namespace CloudJump.App.Security;

/// <summary>
/// Application-layer secret scrubber that extends the Brain's SecretScrubbber
/// to also cover API keys stored via DpapiKeyStore.
/// </summary>
public static class SecretScrubber
{
    /// <summary>
    /// Scrubs secrets from text, including API keys.
    /// </summary>
    /// <param name="input">The input text to scrub.</param>
    /// <param name="knownApiKeys">Optional collection of known API key values to scrub.</param>
    /// <returns>Scrubbed text with secrets replaced by &lt;scrubbed&gt;.</returns>
    public static string Scrub(string input, IEnumerable<string>? knownApiKeys = null)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var result = input;

        // First, use the Brain's scrubber for standard patterns (Bearer, sk-*, query params)
        result = CloudJump.Brain.SecretScrubbber.Scrub(result);

        // Then scrub any known API key values that might appear in logs
        if (knownApiKeys != null)
        {
            foreach (var key in knownApiKeys)
            {
                if (string.IsNullOrWhiteSpace(key))
                    continue;

                // Escape regex special characters in the key
                var escapedKey = System.Text.RegularExpressions.Regex.Escape(key);
                result = System.Text.RegularExpressions.Regex.Replace(
                    result,
                    escapedKey,
                    "<scrubbed>",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
        }

        return result;
    }

    /// <summary>
    /// Scrubs secrets from text using the Brain's scrubber only.
    /// </summary>
    public static string Scrub(string input)
    {
        return CloudJump.Brain.SecretScrubbber.Scrub(input);
    }
}
