using System.Text.Json;
using System.Text.Json.Nodes;
using CloudJump.Protocol;
using Xunit;

namespace CloudJump.Protocol.Tests;

public class RoundTripTests
{
    private static readonly JsonSerializerOptions Options = MessageSerializer.GetSerializerOptions();
    
    private static long NowTs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    
    private static JsonNode CreateObject(params (string, JsonNode?)[] properties)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in properties)
        {
            if (value != null)
                obj[key] = value;
        }
        return obj;
    }
    
    [Fact]
    public void SessionHello_RoundTrip()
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
        var result = MessageSerializer.Deserialize<SessionHelloPayload>(json);
        
        Assert.Equal("session.hello", result.Type);
        Assert.Equal("msg-1", result.Id);
        Assert.Equal("sess-1", result.Session);
        Assert.Equal(payload.Version, result.Data.Version);
        Assert.Equal(payload.Capabilities, result.Data.Capabilities);
        Assert.Equal(payload.Mode, result.Data.Mode);
        Assert.Equal(payload.Client, result.Data.Client);
        Assert.Equal(payload.ClientVersion, result.Data.ClientVersion);
    }
    
    [Fact]
    public void SessionCapabilities_RoundTrip()
    {
        var payload = new SessionHelloPayload
        {
            Version = "1.0",
            Capabilities = ClientCapabilities.CapturePrivate | ClientCapabilities.Draw | ClientCapabilities.VoicePtt,
            Mode = ProtocolMode.Background,
            Client = "CloudJump.Test",
            ClientVersion = "0.1.0"
        };
        
        var envelope = MessageSerializer.Create("session.capabilities", "msg-2", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<SessionHelloPayload>(json);
        
        Assert.Equal("session.capabilities", result.Type);
        Assert.Equal(payload.Capabilities, result.Data.Capabilities);
        Assert.Equal(ProtocolMode.Background, result.Data.Mode);
    }
    
    [Fact]
    public void FramePush_RoundTrip()
    {
        var payload = new FramePushPayload
        {
            Seq = 42,
            Ts = NowTs(),
            Width = 1920,
            Height = 1080,
            Format = "jpeg",
            Data = "base64data...",
            Keyframe = true
        };
        
        var envelope = MessageSerializer.Create("frame.push", "msg-3", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<FramePushPayload>(json);
        
        Assert.Equal("frame.push", result.Type);
        Assert.Equal(payload.Seq, result.Data.Seq);
        Assert.Equal(payload.Width, result.Data.Width);
        Assert.Equal(payload.Height, result.Data.Height);
        Assert.Equal(payload.Format, result.Data.Format);
        Assert.Equal(payload.Data, result.Data.Data);
        Assert.True(result.Data.Keyframe);
    }
    
    [Fact]
    public void AudioPush_RoundTrip()
    {
        var payload = new AudioPushPayload
        {
            Seq = 100,
            Ts = NowTs(),
            SampleRate = 16000,
            Channels = 1,
            Format = "pcm16",
            Data = "base64audio...",
            DurationMs = 100
        };
        
        var envelope = MessageSerializer.Create("audio.push", "msg-4", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<AudioPushPayload>(json);
        
        Assert.Equal("audio.push", result.Type);
        Assert.Equal(payload.Seq, result.Data.Seq);
        Assert.Equal(payload.SampleRate, result.Data.SampleRate);
        Assert.Equal(payload.Channels, result.Data.Channels);
        Assert.Equal(payload.Format, result.Data.Format);
        Assert.Equal(payload.DurationMs, result.Data.DurationMs);
    }
    
    [Fact]
    public void TaskStart_RoundTrip()
    {
        var payload = new TaskStartPayload
        {
            TaskId = "task-123",
            Description = "Open Notepad and type hello",
            TargetApp = "notepad.exe",
            Mode = ProtocolMode.Drive
        };
        
        var envelope = MessageSerializer.Create("task.start", "msg-5", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<TaskStartPayload>(json);
        
        Assert.Equal("task.start", result.Type);
        Assert.Equal(payload.TaskId, result.Data.TaskId);
        Assert.Equal(payload.Description, result.Data.Description);
        Assert.Equal(payload.TargetApp, result.Data.TargetApp);
        Assert.Equal(ProtocolMode.Drive, result.Data.Mode);
    }
    
    [Fact]
    public void TaskStatus_RoundTrip()
    {
        var payload = new TaskStatusPayload
        {
            TaskId = "task-123",
            Status = "running",
            Detail = "Typing in Notepad",
            Progress = 0.5
        };
        
        var envelope = MessageSerializer.Create("task.status", "msg-6", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<TaskStatusPayload>(json);
        
        Assert.Equal("task.status", result.Type);
        Assert.Equal(payload.TaskId, result.Data.TaskId);
        Assert.Equal(payload.Status, result.Data.Status);
        Assert.Equal(payload.Detail, result.Data.Detail);
        Assert.Equal(payload.Progress, result.Data.Progress);
    }
    
    [Fact]
    public void TaskDone_RoundTrip()
    {
        var payload = new TaskDonePayload
        {
            TaskId = "task-123",
            Result = "Task completed successfully",
            Success = true,
            Error = null
        };
        
        var envelope = MessageSerializer.Create("task.done", "msg-7", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<TaskDonePayload>(json);
        
        Assert.Equal("task.done", result.Type);
        Assert.Equal(payload.TaskId, result.Data.TaskId);
        Assert.Equal(payload.Result, result.Data.Result);
        Assert.True(result.Data.Success);
        Assert.Null(result.Data.Error);
    }
    
    [Fact]
    public void TaskDone_WithError_RoundTrip()
    {
        var payload = new TaskDonePayload
        {
            TaskId = "task-123",
            Result = "Task failed",
            Success = false,
            Error = "Element not found"
        };
        
        var envelope = MessageSerializer.Create("task.done", "msg-8", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<TaskDonePayload>(json);
        
        Assert.False(result.Data.Success);
        Assert.Equal("Element not found", result.Data.Error);
    }
    
    [Fact]
    public void PlanLine_RoundTrip()
    {
        var payload = new PlanLinePayload
        {
            TaskId = "task-123",
            Line = 1,
            Text = "Click the Start button",
            ElementRef = "#42"
        };
        
        var envelope = MessageSerializer.Create("plan.line", "msg-9", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<PlanLinePayload>(json);
        
        Assert.Equal("plan.line", result.Type);
        Assert.Equal(payload.Line, result.Data.Line);
        Assert.Equal(payload.Text, result.Data.Text);
        Assert.Equal(payload.ElementRef, result.Data.ElementRef);
    }
    
    [Fact]
    public void ToolCall_RoundTrip()
    {
        var args = new JsonObject
        {
            ["element"] = "#42",
            ["button"] = "left"
        };
        
        var payload = new ToolCallPayload
        {
            TaskId = "task-123",
            CallId = "call-1",
            Tool = "click",
            Arguments = args
        };
        
        var envelope = MessageSerializer.Create("tool.call", "msg-10", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<ToolCallPayload>(json);
        
        Assert.Equal("tool.call", result.Type);
        Assert.Equal(payload.CallId, result.Data.CallId);
        Assert.Equal(payload.Tool, result.Data.Tool);
        Assert.Equal(payload.Arguments["element"]?.GetValue<string>(), result.Data.Arguments["element"]?.GetValue<string>());
    }
    
    [Fact]
    public void ActRequest_RoundTrip()
    {
        var parameters = new JsonObject
        {
            ["x"] = 100,
            ["y"] = 200
        };
        
        var payload = new ActRequestPayload
        {
            TaskId = "task-123",
            ActionId = "action-1",
            Action = "click",
            Parameters = parameters,
            ElementRef = "#42"
        };
        
        var envelope = MessageSerializer.Create("act.request", "msg-11", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<ActRequestPayload>(json);
        
        Assert.Equal("act.request", result.Type);
        Assert.Equal(payload.ActionId, result.Data.ActionId);
        Assert.Equal(payload.Action, result.Data.Action);
        Assert.Equal(payload.ElementRef, result.Data.ElementRef);
    }
    
    [Fact]
    public void ActResult_RoundTrip()
    {
        var resultData = new JsonObject
        {
            ["clicked"] = true
        };
        
        var payload = new ActResultPayload
        {
            TaskId = "task-123",
            ActionId = "action-1",
            Success = true,
            Result = resultData,
            Error = null,
            DurationMs = 150
        };
        
        var envelope = MessageSerializer.Create("act.result", "msg-12", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<ActResultPayload>(json);
        
        Assert.Equal("act.result", result.Type);
        Assert.True(result.Data.Success);
        Assert.Equal(150L, result.Data.DurationMs);
    }
    
    [Fact]
    public void ConfirmRequest_RoundTrip()
    {
        var context = new JsonObject
        {
            ["email"] = "test@example.com"
        };
        
        var payload = new ConfirmRequestPayload
        {
            TaskId = "task-123",
            ConfirmId = "confirm-1",
            Kind = "send",
            Prompt = "Send email to test@example.com?",
            TimeoutMs = 30000,
            Context = context
        };
        
        var envelope = MessageSerializer.Create("confirm.request", "msg-13", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<ConfirmRequestPayload>(json);
        
        Assert.Equal("confirm.request", result.Type);
        Assert.Equal(payload.Kind, result.Data.Kind);
        Assert.Equal(payload.Prompt, result.Data.Prompt);
        Assert.Equal(payload.TimeoutMs, result.Data.TimeoutMs);
    }
    
    [Fact]
    public void ConfirmResponse_RoundTrip()
    {
        var payload = new ConfirmResponsePayload
        {
            TaskId = "task-123",
            ConfirmId = "confirm-1",
            Response = "allow"
        };
        
        var envelope = MessageSerializer.Create("confirm.response", "msg-14", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<ConfirmResponsePayload>(json);
        
        Assert.Equal("confirm.response", result.Type);
        Assert.Equal("allow", result.Data.Response);
    }
    
    [Fact]
    public void DecideRequest_RoundTrip()
    {
        var context = new JsonObject
        {
            ["transcript"] = "hello world"
        };
        
        var payload = new DecideRequestPayload
        {
            TaskId = "task-123",
            DecideId = "decide-1",
            Question = "speech-for-me",
            Context = context,
            TimeoutMs = 5000
        };
        
        var envelope = MessageSerializer.Create("decide.request", "msg-15", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<DecideRequestPayload>(json);
        
        Assert.Equal("decide.request", result.Type);
        Assert.Equal("speech-for-me", result.Data.Question);
        Assert.Equal(5000, result.Data.TimeoutMs);
    }
    
    [Fact]
    public void DecideResponse_RoundTrip()
    {
        var payload = new DecideResponsePayload
        {
            TaskId = "task-123",
            DecideId = "decide-1",
            Answer = "yes",
            Confidence = 0.95,
            Reasoning = "Clear user intent"
        };
        
        var envelope = MessageSerializer.Create("decide.response", "msg-16", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<DecideResponsePayload>(json);
        
        Assert.Equal("decide.response", result.Type);
        Assert.Equal("yes", result.Data.Answer);
        Assert.Equal(0.95, result.Data.Confidence);
        Assert.Equal("Clear user intent", result.Data.Reasoning);
    }
    
    [Fact]
    public void ModeSet_RoundTrip()
    {
        var payload = new ModeSetPayload
        {
            TaskId = "task-123",
            Mode = ProtocolMode.Guide,
            Reason = "User requested guide mode"
        };
        
        var envelope = MessageSerializer.Create("mode.set", "msg-17", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<ModeSetPayload>(json);
        
        Assert.Equal("mode.set", result.Type);
        Assert.Equal(ProtocolMode.Guide, result.Data.Mode);
        Assert.Equal("User requested guide mode", result.Data.Reason);
    }
    
    [Fact]
    public void ModeSet_SessionWide_RoundTrip()
    {
        var payload = new ModeSetPayload
        {
            TaskId = null,
            Mode = ProtocolMode.DryRun,
            Reason = "Session reset"
        };
        
        var envelope = MessageSerializer.Create("mode.set", "msg-18", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<ModeSetPayload>(json);
        
        Assert.Null(result.Data.TaskId);
        Assert.Equal(ProtocolMode.DryRun, result.Data.Mode);
    }
    
    [Fact]
    public void Stop_RoundTrip()
    {
        var payload = new StopPayload
        {
            TaskId = "task-123",
            Reason = "User cancelled",
            Emergency = false
        };
        
        var envelope = MessageSerializer.Create("stop", "msg-19", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<StopPayload>(json);
        
        Assert.Equal("stop", result.Type);
        Assert.Equal("User cancelled", result.Data.Reason);
        Assert.False(result.Data.Emergency);
    }
    
    [Fact]
    public void Stop_Emergency_RoundTrip()
    {
        var payload = new StopPayload
        {
            TaskId = null,
            Reason = "Esc×2 pressed",
            Emergency = true
        };
        
        var envelope = MessageSerializer.Create("stop", "msg-20", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<StopPayload>(json);
        
        Assert.True(result.Data.Emergency);
        Assert.Null(result.Data.TaskId);
    }
    
    [Fact]
    public void Error_RoundTrip()
    {
        var details = new JsonObject
        {
            ["element"] = "#42"
        };
        
        var payload = new ErrorPayload
        {
            TaskId = "task-123",
            Code = "ELEMENT_NOT_FOUND",
            Message = "Could not find element #42",
            Details = details,
            Recoverable = true
        };
        
        var envelope = MessageSerializer.Create("error", "msg-21", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<ErrorPayload>(json);
        
        Assert.Equal("error", result.Type);
        Assert.Equal("ELEMENT_NOT_FOUND", result.Data.Code);
        Assert.True(result.Data.Recoverable);
    }
    
    [Fact]
    public void TelemetryTick_RoundTrip()
    {
        var metrics = new JsonObject
        {
            ["tokens"] = 150
        };
        
        var payload = new TelemetryTickPayload
        {
            TaskId = "task-123",
            Phase = "inference",
            DurationMs = 2200,
            Metrics = metrics
        };
        
        var envelope = MessageSerializer.Create("telemetry.tick", "msg-22", "sess-1", NowTs(), payload);
        var json = MessageSerializer.Serialize(envelope);
        var result = MessageSerializer.Deserialize<TelemetryTickPayload>(json);
        
        Assert.Equal("telemetry.tick", result.Type);
        Assert.Equal("inference", result.Data.Phase);
        Assert.Equal(2200L, result.Data.DurationMs);
    }
}
