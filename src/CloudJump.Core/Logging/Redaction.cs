using System.Text.RegularExpressions;

namespace CloudJump.Core.Logging;

/// <summary>
/// Sanitizes log text so that the values of secret-looking keys are never
/// written in the clear. A "secret-looking" name is any identifier that contains
/// one of the markers (key, token, secret, password, credential) as a
/// case-insensitive substring.
///
/// Recognized value shapes (the value is replaced with <see cref="Mask"/>):
///  - query strings / "name=value" lines:   api_key=***&amp;token=***&amp;x=1
///  - "name : value" / "name=&gt; value":    authorization: Bearer ***
///  - JSON-style quoted values:             {"api_key": "***", "name": "kept"}
///  - bare dictionaries are handled via <see cref="MaskDictionary"/>.
///
/// Values that do not follow a secret-looking name are left untouched.
/// </summary>
public static partial class Redaction
{
    /// <summary>Placeholder used for any redacted value.</summary>
    public const string Mask = "***";

    /// <summary>Names that, as a substring, mark a field as secret.</summary>
    public static readonly string[] SecretMarkers =
        [ "key", "token", "secret", "password", "credential" ];

    // A secret-looking name: identifier-ish characters (letters, digits, _ . -)
    // that contain at least one marker.
    [GeneratedRegex(@"[A-Za-z0-9_.\-]*(?:key|token|secret|password|credential)[A-Za-z0-9_.\-]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SecretName();

    // name = value  /  name: value  /  name => value  (unquoted value)
    //  group "name"  group "sep"  group "value"
    private static readonly Regex AssignmentRegex = new(
        @"(?<name>[A-Za-z0-9_.\-]+)\s*(?<sep>:=|=>|=|:)(?<value>[^""'\\\s,;&]+)",
        RegexOptions.Compiled);

    // Authorization: Bearer <token>  (case-insensitive)
    private static readonly Regex BearerTokenRegex = new(
        @"(?<name>Authorization)\s*:\s*(?<prefix>Bearer)\s+(?<value>\S+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // JSON-style: "key": "value"  /  'key': 'value'
    //  group "qname"  group "sep"  group "quote"  group "value"
    private static readonly Regex JsonQuotedRegex = new(
        @"(?<qname>""[A-Za-z0-9_.\-]+""|'[^'\\]+')\s*(?<sep>:=|=>|=|:)\s*(?<quote>[""'])(?<value>.*?)(?<q2>[""'])",
        RegexOptions.Compiled | RegexOptions.Singleline);

    // name = "value"  /  name: 'value'  (quoted value, unquoted key name)
    private static readonly Regex QuotedValueRegex = new(
        @"(?<name>[A-Za-z0-9_.\-]+)\s*(?<sep>:=|=>|=|:)\s*(?<quote>[""'])(?<value>.*?)(?<q2>[""'])",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// Replaces the value of every secret-looking name in <paramref name="text"/>
    /// with <see cref="Mask"/>. Input is returned unchanged when no
    /// secret-looking assignment is present.
    /// </summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string result = text;

        // 0. Mask Bearer tokens in Authorization header.
        result = BearerTokenRegex.Replace(result, m =>
        {
            string name = m.Groups["name"].Value;
            string prefix = m.Groups["prefix"].Value;
            return name + ": " + prefix + " " + Mask;
        });

        // 1. Mask JSON-style quoted key/value pairs with a secret-looking key.
        result = JsonQuotedRegex.Replace(result, m =>
        {
            string qname = m.Groups["qname"].Value; // e.g. "api_key"
            // Strip the surrounding quotes to check the inner name.
            string inner = qname.Trim('"', '\'');
            if (IsSecretName(inner))
            {
                string sep = m.Groups["sep"].Value;
                string quote = m.Groups["quote"].Value;
                return qname + sep + " " + quote + Mask + quote;
            }
            return m.Value;
        });

        // 2. Mask quoted values assigned to a secret-looking name.
        result = QuotedValueRegex.Replace(result, m =>
        {
            if (IsSecretName(m.Groups["name"].Value))
            {
                string name = m.Groups["name"].Value;
                string sep = m.Groups["sep"].Value;
                string quote = m.Groups["quote"].Value;
                return name + sep + " " + quote + Mask + quote;
            }
            return m.Value;
        });

        // 2. Mask bare (unquoted) values assigned to a secret-looking name.
        result = AssignmentRegex.Replace(result, m =>
        {
            if (IsSecretName(m.Groups["name"].Value))
            {
                string name = m.Groups["name"].Value;
                string sep = m.Groups["sep"].Value;
                return name + sep + Mask;
            }
            return m.Value;
        });

        return result;
    }

    /// <summary>
    /// Masks secret-looking entries in a dictionary, returning a new dictionary
    /// where each masked value is <see cref="Mask"/> and other entries are
    /// passed through unchanged.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> MaskDictionary(
        IReadOnlyDictionary<string, string?> values)
    {
        var result = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);
        foreach ((string key, string? value) in values)
        {
            result[key] = IsSecretName(key) ? Mask : value;
        }
        return result;
    }

    /// <summary>
    /// True when the name contains a secret marker (case-insensitive substring).
    /// </summary>
    public static bool IsSecretName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        string lowered = name.ToLowerInvariant();
        return SecretMarkers.Any(marker => lowered.Contains(marker));
    }
}