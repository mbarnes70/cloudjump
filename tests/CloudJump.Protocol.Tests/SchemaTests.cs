using System.Text.Json;
using Xunit;

namespace CloudJump.Protocol.Tests;

public class SchemaTests
{
    private readonly string _schemaPath;
    
    public SchemaTests()
    {
        // The schema file is copied to output directory
        _schemaPath = Path.Combine(AppContext.BaseDirectory, "schema", "protocol.schema.json");
    }
    
    [Fact]
    public void SchemaFile_Exists()
    {
        Assert.True(File.Exists(_schemaPath), $"Schema file not found at {_schemaPath}");
    }
    
    [Fact]
    public void SchemaFile_ValidJson()
    {
        var json = File.ReadAllText(_schemaPath);
        
        // Should not throw
        var doc = JsonDocument.Parse(json);
    }
    
    [Fact]
    public void SchemaFile_ValidDraft202012()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        // Check $schema declaration
        Assert.True(doc.RootElement.TryGetProperty("$schema", out var schemaProp));
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schemaProp.GetString());
    }
    
    [Fact]
    public void SchemaFile_HasRequiredTopLevelProperties()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        
        Assert.True(root.TryGetProperty("title", out _));
        Assert.True(root.TryGetProperty("type", out _));
        Assert.True(root.TryGetProperty("required", out _));
        Assert.True(root.TryGetProperty("properties", out _));
        Assert.True(root.TryGetProperty("$defs", out _));
    }
    
    [Fact]
    public void SchemaFile_EnvelopeHasRequiredFields()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        
        var required = root.GetProperty("required");
        var requiredArray = required.EnumerateArray().Select(x => x.GetString()).ToHashSet();
        
        Assert.Contains("type", requiredArray);
        Assert.Contains("id", requiredArray);
        Assert.Contains("session", requiredArray);
        Assert.Contains("ts", requiredArray);
        Assert.Contains("data", requiredArray);
    }
    
    [Fact]
    public void SchemaFile_EnvelopeTypeIsObject()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        // The "type" property in JSON Schema is a string describing the JSON type
        Assert.Equal(JsonValueKind.String, doc.RootElement.GetProperty("type").ValueKind);
        Assert.Equal("object", doc.RootElement.GetProperty("type").GetString());
    }
    
    [Fact]
    public void SchemaFile_EnvelopeAdditionalPropertiesFalse()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        Assert.False(doc.RootElement.GetProperty("additionalProperties").GetBoolean());
    }
    
    [Fact]
    public void SchemaFile_AllEventTypesDefined()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        var typeEnum = doc.RootElement.GetProperty("properties").GetProperty("type").GetProperty("enum");
        var eventTypes = typeEnum.EnumerateArray().Select(x => x.GetString()).ToHashSet();
        
        var expectedTypes = new[]
        {
            "session.hello", "session.capabilities", "frame.push", "audio.push",
            "task.start", "task.status", "task.done",
            "plan.line", "tool.call",
            "act.request", "act.result",
            "confirm.request", "confirm.response",
            "decide.request", "decide.response",
            "mode.set", "stop", "error", "telemetry.tick"
        };
        
        foreach (var expected in expectedTypes)
        {
            Assert.Contains(expected, eventTypes);
        }
    }
    
    [Fact]
    public void SchemaFile_AllPayloadDefinitionsExist()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        var defs = doc.RootElement.GetProperty("$defs");
        
        var expectedDefs = new[]
        {
            "SessionHelloPayload", "FramePushPayload", "AudioPushPayload",
            "TaskStartPayload", "TaskStatusPayload", "TaskDonePayload",
            "PlanLinePayload", "ToolCallPayload", "ActRequestPayload",
            "ActResultPayload", "ConfirmRequestPayload", "ConfirmResponsePayload",
            "DecideRequestPayload", "DecideResponsePayload",
            "ModeSetPayload", "StopPayload", "ErrorPayload", "TelemetryTickPayload",
            "ProtocolMode", "ClientCapabilities", "FrameKind"
        };
        
        foreach (var expected in expectedDefs)
        {
            Assert.True(defs.TryGetProperty(expected, out _), $"Missing definition: {expected}");
        }
    }
    
    [Fact]
    public void SchemaFile_ProtocolModeEnumCorrect()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        var modeEnum = doc.RootElement.GetProperty("$defs").GetProperty("ProtocolMode").GetProperty("enum");
        var modes = modeEnum.EnumerateArray().Select(x => x.GetString()).ToHashSet();
        
        Assert.Contains("dry-run", modes);
        Assert.Contains("background", modes);
        Assert.Contains("drive", modes);
        Assert.Contains("guide", modes);
        Assert.Equal(4, modes.Count);
    }
    
    [Fact]
    public void SchemaFile_CapabilitiesEnumCorrect()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        var capsEnum = doc.RootElement.GetProperty("$defs").GetProperty("ClientCapabilities").GetProperty("items").GetProperty("enum");
        var caps = capsEnum.EnumerateArray().Select(x => x.GetString()).ToHashSet();
        
        Assert.Contains("capture.full", caps);
        Assert.Contains("capture.private", caps);
        Assert.Contains("uia", caps);
        Assert.Contains("draw", caps);
        Assert.Contains("voice.ptt", caps);
        Assert.Equal(5, caps.Count);
    }
    
    [Fact]
    public void SchemaFile_FrameKindEnumCorrect()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        var kindEnum = doc.RootElement.GetProperty("$defs").GetProperty("FrameKind").GetProperty("enum");
        var kinds = kindEnum.EnumerateArray().Select(x => x.GetString()).ToHashSet();
        
        Assert.Contains("video", kinds);
        Assert.Contains("audio", kinds);
        Assert.Equal(2, kinds.Count);
    }
    
    [Fact]
    public void SchemaFile_DataPropertyHasOneOf()
    {
        var json = File.ReadAllText(_schemaPath);
        var doc = JsonDocument.Parse(json);
        
        var dataProp = doc.RootElement.GetProperty("properties").GetProperty("data");
        
        Assert.True(dataProp.TryGetProperty("oneOf", out var oneOf));
        Assert.Equal(JsonValueKind.Array, oneOf.ValueKind);
        
        // Should have 18 payload definitions (session.hello and session.capabilities share SessionHelloPayload)
        Assert.Equal(18, oneOf.GetArrayLength());
    }
}
