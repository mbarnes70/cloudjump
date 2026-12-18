using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CloudJump.Brain.Planner;

public sealed class ReplayLogWriter : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter() } };
    private bool _disposed;

    public ReplayLogWriter(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        _writer = new StreamWriter(filePath, append: true, Encoding.UTF8);
    }

    public async Task WriteAsync(ReplayEvent evt, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ReplayLogWriter));
        ct.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(evt, _jsonOptions);
        await _writer.WriteLineAsync(json);
        await _writer.FlushAsync(ct);
    }

    public void Dispose() { if (!_disposed) { _writer.Dispose(); _disposed = true; } }
}

public sealed class ReplayReader
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { Converters = { new JsonStringEnumConverter() }, PropertyNameCaseInsensitive = true };

    public static async Task<IReadOnlyList<ReplayEvent>> ReadAllAsync(string filePath, CancellationToken ct = default)
    {
        var events = new List<ReplayEvent>();
        if (!File.Exists(filePath)) return events;
        await using var stream = File.OpenRead(filePath);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var evt = DeserializeEvent(line);
            if (evt != null) events.Add(evt);
        }
        return events;
    }

    private static ReplayEvent? DeserializeEvent(string line)
    {
        // Parse the "type" discriminator and deserialize to the correct event type
        using var doc = JsonDocument.Parse(line);
        if (!doc.RootElement.TryGetProperty("type", out var typeProp))
            return null;

        var type = typeProp.GetString();
        if (type == null) return null;

        return type switch
        {
            "session_start" => JsonSerializer.Deserialize<SessionStartEvent>(line, _jsonOptions),
            "session_end" => JsonSerializer.Deserialize<SessionEndEvent>(line, _jsonOptions),
            "turn_request" => JsonSerializer.Deserialize<TurnRequestEvent>(line, _jsonOptions),
            "tool_call" => JsonSerializer.Deserialize<ToolCallEvent>(line, _jsonOptions),
            "dry_run_action" => JsonSerializer.Deserialize<DryRunActionEvent>(line, _jsonOptions),
            "done" => JsonSerializer.Deserialize<DoneEvent>(line, _jsonOptions),
            "telemetry_tick" => JsonSerializer.Deserialize<TelemetryTickEvent>(line, _jsonOptions),
            _ => null
        };
    }

    public static async Task<IReadOnlyList<T>> ReadAllAsync<T>(string filePath, CancellationToken ct = default) where T : ReplayEvent
    {
        var all = await ReadAllAsync(filePath, ct); return all.OfType<T>().ToList();
    }
}