using System.Text.Json;
using CloudJump.Protocol;
using Xunit;

namespace CloudJump.Protocol.Tests;

public class EnvelopeValidationTests
{
    private static readonly JsonSerializerOptions SerializerOptions = MessageSerializer.GetSerializerOptions();
    
    [Fact]
    public void ValidEnvelope_DeserializesSuccessfully()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {
                    "version": "1.0",
                    "capabilities": ["capture.full", "uia"],
                    "mode": "dry-run",
                    "client": "CloudJump.Test",
                    "clientVersion": "0.1.0"
                }
            }
            """;
        
        var envelope = MessageSerializer.Deserialize(json);
        
        Assert.Equal("session.hello", envelope.Type);
        Assert.Equal("msg-123", envelope.Id);
        Assert.Equal("sess-456", envelope.Session);
        Assert.Equal(1734456789000L, envelope.Ts);
        Assert.NotNull(envelope.Data);
    }
    
    [Fact]
    public void MissingType_ThrowsProtocolException()
    {
        var json = """
            {
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("type", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void MissingId_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("id", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void MissingSession_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "ts": 1734456789000,
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("session", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void MissingTs_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        // The error message contains "required properties including: 'ts'"
        Assert.Contains("ts", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void ZeroTimestamp_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 0,
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("timestamp", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void FutureTimestamp_ThrowsProtocolException()
    {
        var futureTs = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        var json = $$"""
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": {{futureTs}},
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("timestamp", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void NegativeTimestamp_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": -1,
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("timestamp", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void UnknownTypeString_DeserializesButValidationRejects()
    {
        var json = """
            {
                "type": "unknown.event.type",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {}
            }
            """;
        
        // The envelope deserializes but the type is not a known event type
        // This is valid at the envelope level - type validation happens at application level
        var envelope = MessageSerializer.Deserialize(json);
        Assert.Equal("unknown.event.type", envelope.Type);
    }
    
    [Fact]
    public void UnknownFieldInEnvelope_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {},
                "unknownField": "not allowed"
            }
            """;
        
        // CR-V2 P2-2: the schema declares additionalProperties:false and the
        // serializer now enforces it (JsonUnmappedMemberHandling.Disallow), so
        // unknown envelope fields are rejected instead of silently ignored.
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("unknownField", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void UnknownFieldInTypedPayload_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {
                    "version": "1.0",
                    "capabilities": ["capture.full"],
                    "mode": "dry-run",
                    "client": "Test",
                    "clientVersion": "1.0",
                    "unknownField": "not allowed"
                }
            }
            """;
        
        // CR-V2 P2-2: unknown fields in a typed payload are rejected — the
        // Disallow setting applies to the payload POCO as well.
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize<SessionHelloPayload>(json));
        Assert.Contains("unknownField", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void UnknownFieldInUntypedData_PreservedInJsonElement()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {
                    "version": "1.0",
                    "unknownField": "preserved"
                }
            }
            """;
        
        // Documented caveat: untyped Data deserializes to a JsonElement, which
        // accepts any JSON — fields unknown to the payload are preserved inside
        // it (envelope-level unknown fields are still rejected above).
        var envelope = MessageSerializer.Deserialize(json);
        var data = Assert.IsType<JsonElement>(envelope.Data);
        Assert.Equal("preserved", data.GetProperty("unknownField").GetString());
    }
    
    [Fact]
    public void DataNull_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": null
            }
            """;
        
        // CR-V2 P2-1: an explicit "data": null satisfies C# `required` presence
        // but must be rejected by Validate() at the protocol boundary.
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("data", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void TypedDataNull_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": null
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize<SessionHelloPayload>(json));
        Assert.Contains("data", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void InvalidModeValue_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {
                    "version": "1.0",
                    "capabilities": ["capture.full"],
                    "mode": "invalid-mode",
                    "client": "Test",
                    "clientVersion": "1.0"
                }
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize<SessionHelloPayload>(json));
        // The error message contains "Invalid message JSON" indicating a deserialization failure
        Assert.Contains("Invalid message JSON", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void InvalidCapabilityValue_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {
                    "version": "1.0",
                    "capabilities": ["capture.full", "invalid.capability"],
                    "mode": "dry-run",
                    "client": "Test",
                    "clientVersion": "1.0"
                }
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize<SessionHelloPayload>(json));
        // The error message contains "Invalid message JSON" indicating a deserialization failure
        Assert.Contains("Invalid message JSON", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void MalformedTimestamp_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "msg-123",
                "session": "sess-456",
                "ts": "not-a-number",
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
    }
    
    [Fact]
    public void EmptyId_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("id", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    
    [Fact]
    public void WhitespaceOnlyId_ThrowsProtocolException()
    {
        var json = """
            {
                "type": "session.hello",
                "id": "   ",
                "session": "sess-456",
                "ts": 1734456789000,
                "data": {}
            }
            """;
        
        var ex = Assert.Throws<ProtocolException>(() => MessageSerializer.Deserialize(json));
        Assert.Contains("id", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
