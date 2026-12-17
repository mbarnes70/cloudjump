using System.Text.Json.Serialization;

namespace CloudJump.Protocol;

/// <summary>
/// Base message envelope per DESIGN.md §7: {type, id, session, ts, data}.
/// All fields are required. Unknown fields are rejected during deserialization.
/// </summary>
public sealed class MessageEnvelope
{
    /// <summary>Event type string (e.g., "session.hello", "frame.push").</summary>
    [JsonPropertyName("type")]
    public required string Type { get; init; }
    
    /// <summary>Unique message ID (UUID v4 recommended).</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }
    
    /// <summary>Session ID this message belongs to.</summary>
    [JsonPropertyName("session")]
    public required string Session { get; init; }
    
    /// <summary>Unix timestamp in milliseconds (UTC).</summary>
    [JsonPropertyName("ts")]
    public required long Ts { get; init; }
    
    /// <summary>Event-specific payload.</summary>
    [JsonPropertyName("data")]
    public required object? Data { get; init; }
    
    /// <summary>
    /// Validates the envelope has sane values.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Type))
            throw new ProtocolException("Message type is required");
        
        if (string.IsNullOrWhiteSpace(Id))
            throw new ProtocolException("Message id is required");
        
        if (string.IsNullOrWhiteSpace(Session))
            throw new ProtocolException("Message session is required");
        
        if (Ts <= 0 || Ts > DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds())
            throw new ProtocolException("Message timestamp is invalid or in the future");
    }
}

/// <summary>
/// Exception thrown for protocol validation errors.
/// </summary>
public sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }
    public ProtocolException(string message, Exception inner) : base(message, inner) { }
}
