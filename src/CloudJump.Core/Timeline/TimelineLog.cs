using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudJump.Core.Timeline;

/// <summary>
/// JSONL reader/writer for timeline records. Tolerant on read: unknown fields ignored,
/// missing clocks = null, malformed lines skipped + counted. Never throws on read errors.
/// </summary>
public static class TimelineLog
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _appendLocks = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Reads all records from a JSONL file. Returns empty list if file doesn't exist.
    /// Malformed lines are skipped; <paramref name="skippedCount"/> is set to the count skipped.
    /// </summary>
    public static IReadOnlyList<TimelineRecord> ReadAll(string path, out int skippedCount)
    {
        var records = new List<TimelineRecord>();
        skippedCount = 0;

        if (!File.Exists(path))
            return records;

        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var record = TryParseLine(line);
            if (record is not null)
                records.Add(record);
            else
                skippedCount++;
        }

        return records;
    }

    /// <summary>
    /// Appends a record to the JSONL file. Creates the file and parent directories if needed.
    /// </summary>
    public static async Task AppendAsync(string path, TimelineRecord record, CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // Serialize appends per path: concurrent writes to the same file would race
        // (IOException under parallel appends).
        var gate = _appendLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var json = JsonSerializer.Serialize(record, JsonOptions);
            await File.AppendAllTextAsync(path, json + "\n", Encoding.UTF8, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Tries to parse a JSONL line into a TimelineRecord. Returns null on any parse error.
    /// </summary>
    private static TimelineRecord? TryParseLine(string line)
    {
        try
        {
            var record = JsonSerializer.Deserialize<TimelineRecord>(line, JsonOptions);
            return record;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}