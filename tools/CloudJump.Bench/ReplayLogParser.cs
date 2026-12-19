using System.Text.Json;

namespace CloudJump.Bench;

/// <summary>
/// One parsed <c>telemetry_tick</c> record from a Brain replay JSONL file.
/// All fields are absolute epoch-ms timestamps, mirroring
/// CloudJump.Brain.Planner.TelemetryTickEvent (PascalCase on the wire).
/// </summary>
public sealed record TickSample(
    string CallId, string? Path, long EnqueueMs, long StartMs, long FirstTokenMs,
    long LastTokenMs, long DispatchMs, long CompleteMs);

/// <summary>
/// Lenient JSONL reader for replay logs. Reuses the same tolerant parsing idea
/// as CloudJump.App's ReplayTailReader: lines are matched by their "type"
/// discriminator and missing clock fields degrade to 0 instead of failing the
/// whole run. Accepts both PascalCase (what ReplayLogWriter emits) and
/// snake_case property names.
/// </summary>
public static class ReplayLogParser
{
    public static (IReadOnlyList<TickSample> Ticks, int SkippedLines) ParseFile(string path)
    {
        var ticks = new List<TickSample>();
        int skipped = 0;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (Type(root) != "telemetry_tick") continue;
                ticks.Add(new TickSample(
                    Str(root, "CallId", "call_id") ?? "",
                    Str(root, "Path", "path"),
                    Long(root, "EnqueueMs", "enqueue_ms"),
                    Long(root, "StartMs", "start_ms"),
                    Long(root, "FirstTokenMs", "first_token_ms"),
                    Long(root, "LastTokenMs", "last_token_ms"),
                    Long(root, "DispatchMs", "dispatch_ms"),
                    Long(root, "CompleteMs", "complete_ms")));
            }
            catch (JsonException)
            {
                skipped++;
            }
        }
        return (ticks, skipped);
    }

    private static string? Type(JsonElement e) => Str(e, "type");

    private static string? Str(JsonElement e, params string[] names)
    {
        foreach (var n in names)
            if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        return null;
    }

    private static long Long(JsonElement e, params string[] names)
    {
        foreach (var n in names)
            if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var i))
                return i;
        return 0;
    }
}
