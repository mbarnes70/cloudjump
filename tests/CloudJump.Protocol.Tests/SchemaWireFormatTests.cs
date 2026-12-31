using System.Text.Json;
using CloudJump.Protocol;
using Xunit;

namespace CloudJump.Protocol.Tests;

/// <summary>
/// CR-V2 P1-1: pins the kebab-case wire format in BOTH directions — the custom
/// converters (ProtocolMode/ClientCapabilities/FrameKind) must win over the
/// generic JsonStringEnumConverter, so the JSON matches protocol.schema.json.
/// </summary>
public class SchemaWireFormatTests
{
    private static long NowTs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    
    [Fact]
    public void Serialize_SessionHello_EmitsSchemaConformingWireFormat()
    {
        var payload = new SessionHelloPayload
        {
            Version = "1.0",
            Capabilities = ClientCapabilities.CaptureFull | ClientCapabilities.Uia,
            Mode = ProtocolMode.DryRun,
            Client = "CloudJump.Test",
            ClientVersion = "0.1.0"
        };
        
        var envelope = MessageSerializer.Create("session.hello", "msg-1", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        
        // Schema $defs.ClientCapabilities: array of kebab strings, not a bare
        // camelCase string like "uia".
        Assert.Equal(JsonValueKind.Array, data.GetProperty("capabilities").ValueKind);
        var caps = data.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()).ToHashSet();
        Assert.Equal(2, caps.Count);
        Assert.Contains("capture.full", caps);
        Assert.Contains("uia", caps);
        
        // Schema $defs.ProtocolMode: "dry-run" (kebab), not "dryRun" (camelCase).
        Assert.Equal("dry-run", data.GetProperty("mode").GetString());
    }
    
    [Fact]
    public void Deserialize_SchemaConformingSessionHello_Succeeds()
    {
        // The schema-conforming form (capabilities array + "dry-run" mode) must
        // be accepted by typed deserialization.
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
        
        var envelope = MessageSerializer.Deserialize<SessionHelloPayload>(json);
        Assert.Equal(ClientCapabilities.CaptureFull | ClientCapabilities.Uia, envelope.Data.Capabilities);
        Assert.Equal(ProtocolMode.DryRun, envelope.Data.Mode);
    }
    
    [Fact]
    public void ModeDryRun_RoundTrips()
    {
        var payload = new ModeSetPayload
        {
            TaskId = "task-123",
            Mode = ProtocolMode.DryRun,
            Reason = "kebab-case round trip"
        };
        
        var envelope = MessageSerializer.Create("mode.set", "msg-2", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        
        // Wire form is the schema's kebab-case value, not camelCase.
        Assert.Contains("\"dry-run\"", json);
        Assert.DoesNotContain("\"dryRun\"", json);
        
        var result = MessageSerializer.Deserialize<ModeSetPayload>(json);
        Assert.Equal(ProtocolMode.DryRun, result.Data.Mode);
    }
}
