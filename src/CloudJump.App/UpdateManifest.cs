using System;
using System.Text.Json.Serialization;

namespace CloudJump.App;

/// <summary>
/// Represents the update manifest JSON structure.
/// Manifest format: {"version":"1.0.0","url":"https://...","sha256":"...","minVersion":"0.1.0","notes":"..."}
/// </summary>
public sealed record UpdateManifest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("minVersion")] string MinVersion,
    [property: JsonPropertyName("notes")] string? Notes
);