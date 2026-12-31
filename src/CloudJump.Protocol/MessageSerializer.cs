using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudJump.Protocol;

/// <summary>
/// JSON converter for ProtocolMode enum to serialize as kebab-case strings.
/// </summary>
public sealed class ProtocolModeJsonConverter : JsonConverter<ProtocolMode>
{
    private static readonly Dictionary<ProtocolMode, string> ToStringMap = new()
    {
        { ProtocolMode.DryRun, "dry-run" },
        { ProtocolMode.Background, "background" },
        { ProtocolMode.Drive, "drive" },
        { ProtocolMode.Guide, "guide" }
    };
    
    private static readonly Dictionary<string, ProtocolMode> FromStringMap = 
        ToStringMap.ToDictionary(kvp => kvp.Value, kvp => kvp.Key);
    
    public override ProtocolMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        if (value != null && FromStringMap.TryGetValue(value, out var mode))
            return mode;
        throw new JsonException($"Invalid ProtocolMode value: {value}");
    }
    
    public override void Write(Utf8JsonWriter writer, ProtocolMode value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(ToStringMap[value]);
    }
}

/// <summary>
/// JSON converter for ClientCapabilities flags enum to serialize as array of strings.
/// </summary>
public sealed class ClientCapabilitiesJsonConverter : JsonConverter<ClientCapabilities>
{
    private static readonly Dictionary<ClientCapabilities, string> ToStringMap = new()
    {
        { ClientCapabilities.CaptureFull, "capture.full" },
        { ClientCapabilities.CapturePrivate, "capture.private" },
        { ClientCapabilities.Uia, "uia" },
        { ClientCapabilities.Draw, "draw" },
        { ClientCapabilities.VoicePtt, "voice.ptt" }
    };
    
    private static readonly Dictionary<string, ClientCapabilities> FromStringMap = 
        ToStringMap.ToDictionary(kvp => kvp.Value, kvp => kvp.Key);
    
    public override ClientCapabilities Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            ClientCapabilities result = ClientCapabilities.None;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                    break;
                var value = reader.GetString();
                if (value != null && FromStringMap.TryGetValue(value, out var cap))
                    result |= cap;
                else if (value != null)
                    throw new JsonException($"Unknown capability: {value}");
            }
            return result;
        }
        throw new JsonException("Expected array for ClientCapabilities");
    }
    
    public override void Write(Utf8JsonWriter writer, ClientCapabilities value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var kvp in ToStringMap)
        {
            if (value.HasFlag(kvp.Key))
                writer.WriteStringValue(kvp.Value);
        }
        writer.WriteEndArray();
    }
}

/// <summary>
/// JSON converter for FrameKind enum.
/// </summary>
public sealed class FrameKindJsonConverter : JsonConverter<FrameKind>
{
    public override FrameKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        return value switch
        {
            "video" => FrameKind.Video,
            "audio" => FrameKind.Audio,
            _ => throw new JsonException($"Invalid FrameKind value: {value}")
        };
    }
    
    public override void Write(Utf8JsonWriter writer, FrameKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value == FrameKind.Video ? "video" : "audio");
    }
}

/// <summary>
/// Central serializer for protocol messages with strict validation.
/// </summary>
public static class MessageSerializer
{
    private static readonly JsonSerializerOptions Options = CreateOptions();
    
    private static JsonSerializerOptions CreateOptions()
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            AllowTrailingCommas = false,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            // CR-V2 P2-2: reject unknown JSON fields, matching the published
            // schema's additionalProperties:false (MessageEnvelope doc: "Unknown
            // fields are rejected during deserialization").
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            PropertyNameCaseInsensitive = false
        };
        
        // CR-V2 P1-1: register the custom kebab-case converters BEFORE the
        // generic JsonStringEnumConverter. STJ picks the first converter whose
        // CanConvert matches, so if the generic enum factory is registered
        // first it shadows these and the custom converters become dead code
        // (outbound "capabilities":"uia" instead of ["uia"]; inbound rejects
        // the schema-conforming ["uia"] / "dry-run" forms).
        opts.Converters.Add(new ProtocolModeJsonConverter());
        opts.Converters.Add(new ClientCapabilitiesJsonConverter());
        opts.Converters.Add(new FrameKindJsonConverter());
        
        // Generic string-enum fallback for any other enum types.
        opts.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        
        return opts;
    }
    
    /// <summary>
    /// Serializes a message envelope to JSON.
    /// </summary>
    public static string Serialize(MessageEnvelope envelope)
    {
        envelope.Validate();
        return JsonSerializer.Serialize(envelope, Options);
    }
    
    /// <summary>
    /// Deserializes a JSON string to a message envelope with strict validation.
    /// Throws <see cref="ProtocolException"/> for any deserialization or validation errors.
    /// </summary>
    public static MessageEnvelope Deserialize(string json)
    {
        MessageEnvelope envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<MessageEnvelope>(json, Options)
                ?? throw new ProtocolException("Failed to deserialize message envelope");
        }
        catch (JsonException ex)
        {
            throw new ProtocolException($"Invalid message JSON: {ex.Message}", ex);
        }
        
        envelope.Validate();
        return envelope;
    }
    
    /// <summary>
    /// Deserializes a JSON string to a typed message envelope with payload.
    /// Throws <see cref="ProtocolException"/> for any deserialization or validation errors.
    /// </summary>
    public static MessageEnvelope<T> Deserialize<T>(string json) where T : class
    {
        MessageEnvelope<T> envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<MessageEnvelope<T>>(json, Options)
                ?? throw new ProtocolException($"Failed to deserialize message envelope with payload type {typeof(T).Name}");
        }
        catch (JsonException ex)
        {
            throw new ProtocolException($"Invalid message JSON: {ex.Message}", ex);
        }
        
        envelope.Validate();
        return envelope;
    }
    
    /// <summary>
    /// Tries to deserialize a JSON string to a message envelope.
    /// </summary>
    public static bool TryDeserialize(string json, out MessageEnvelope? envelope, out string? error)
    {
        try
        {
            envelope = Deserialize(json);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            envelope = null;
            error = ex.Message;
            return false;
        }
    }
    
    /// <summary>
    /// Creates a typed envelope with the given payload.
    /// </summary>
    public static MessageEnvelope<T> Create<T>(string type, string id, string session, long ts, T data) where T : class
    {
        return new MessageEnvelope<T>
        {
            Type = type,
            Id = id,
            Session = session,
            Ts = ts,
            Data = data
        };
    }
    
    /// <summary>
    /// Gets the JSON serializer options for external use (e.g., schema generation).
    /// </summary>
    public static JsonSerializerOptions GetSerializerOptions() => Options;
}

/// <summary>
/// Generic message envelope with typed payload.
/// </summary>
public sealed class MessageEnvelope<T> where T : class
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }
    
    [JsonPropertyName("id")]
    public required string Id { get; init; }
    
    [JsonPropertyName("session")]
    public required string Session { get; init; }
    
    [JsonPropertyName("ts")]
    public required long Ts { get; init; }
    
    [JsonPropertyName("data")]
    public required T Data { get; init; }
    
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
        
        // CR-V2 P2-1: C# `required` only enforces presence at construction;
        // an explicit JSON "data": null is assigned without error, so reject
        // it here at the protocol boundary instead of letting a null Data
        // flow downstream to an NRE in the app layer.
        if (Data is null)
            throw new ProtocolException("Message data is required");
    }
    
    public static implicit operator MessageEnvelope(MessageEnvelope<T> typed)
    {
        return new MessageEnvelope
        {
            Type = typed.Type,
            Id = typed.Id,
            Session = typed.Session,
            Ts = typed.Ts,
            Data = typed.Data
        };
    }
}
