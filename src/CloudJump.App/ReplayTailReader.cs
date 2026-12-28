using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudJump.Brain.Planner;

namespace CloudJump.App;

/// <summary>
/// Incrementally reads new lines from a Brain <see cref="ReplayLogWriter"/> file
/// so the console can show plan steps as they arrive. The writer flushes after
/// every event, so new lines appear while the session is in flight.
///
/// Parsing is lenient: lines that fail to deserialize (e.g. a required field
/// like <c>SessionEndEvent.Error</c> missing from the wire) are still
/// recognized by their <c>type</c> discriminator, so the phase indicator never
/// gets stuck on a malformed line.
/// </summary>
internal sealed class ReplayTailReader : IDisposable
{
    private static readonly JsonSerializerOptions ParseOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private readonly char[] _charBuffer = new char[16 * 1024];
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _lineBuffer = new();
    private long _processedBytes;

    public ReplayTailReader(string path, long startOffset = 0)
    {
        _path = path;
        _stream = File.OpenRead(path);
        _processedBytes = startOffset;
        if (startOffset > 0)
            _stream.Seek(startOffset, SeekOrigin.Begin);
    }

    /// <summary>Reads all currently-available new complete lines (nulls are skipped).</summary>
    public async Task<List<ReplayEvent>?> ReadNewLinesAsync(CancellationToken token)
    {
        var events = new List<ReplayEvent>();
        while (!token.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await _stream.ReadAsync(_buffer.AsMemory(), token);
            }
            catch (IOException)
            {
                return null; // writer side gone (shouldn't happen; the session owns the file)
            }

            if (read == 0)
            {
                break; // end of file so far; keep tailing on the next call
            }

            _processedBytes += read;
            int charCount = _decoder.GetChars(_buffer, 0, read, _charBuffer, 0, flush: false);
            var chunk = new string(_charBuffer, 0, charCount);
            foreach (var c in chunk)
            {
                if (c == '\n')
                {
                    var line = _lineBuffer.ToString().Trim('\r');
                    _lineBuffer.Clear();
                    if (line.Length > 0)
                        events.Add(ParseLine(line));
                }
                else
                {
                    _lineBuffer.Append(c);
                }
            }
        }

        // A partial trailing line stays buffered until the next read completes it.
        if (events.Count > 0 || !string.IsNullOrEmpty(_lineBuffer.ToString()))
            return events.Count > 0 ? events : null;
        return null;
    }

    /// <summary>Replays everything already written (used to restore the timeline after a session ended).</summary>
    public static List<ReplayEvent> ReadAll(string path)
    {
        var result = new List<ReplayEvent>();
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length > 0)
                result.Add(ParseLine(line));
        }
        return result;
    }

    public long ProcessedBytes => _processedBytes;

    public void Dispose() => _stream.Dispose();

    private static ReplayEvent ParseLine(string json)
    {
        try
        {
            var ev = JsonSerializer.Deserialize<ReplayEvent>(json, ParseOptions);
            if (ev != null)
                return ev;
        }
        catch (JsonException)
        {
            // Fall through to the discriminator-only path below.
        }

        // Fallback: recognize the event by its "type" discriminator so the phase
        // machine keeps moving even if a derived record fails strict validation.
        try
        {
            using var doc = JsonDocument.Parse(json);
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.ToString() : "";
            var ts = doc.RootElement.TryGetProperty("timestamp_ms", out var tsEl) ? tsEl.GetInt64() : 0;
            var turn = doc.RootElement.TryGetProperty("turn_number", out var turnEl) ? turnEl.GetInt32() : 0;
            return type switch
            {
                "session_start" => new SessionStartEvent
                {
                    TaskText = "", Mode = "", Provider = "", Model = "", MaxTurns = 0,
                    TimestampMs = ts, TurnNumber = turn
                },
                "session_end" => new SessionEndEvent
                {
                    Status = SessionStatus.Completed, Error = null, TotalTurns = 0,
                    TimestampMs = ts, TurnNumber = turn
                },
                _ => new UnknownEvent(type) { TimestampMs = ts, TurnNumber = turn }
            };
        }
        catch
        {
            return new UnknownEvent("unparseable") { TimestampMs = 0, TurnNumber = 0 };
        }
    }

    /// <summary>Placeholder for replay lines that could not be deserialized into a typed event.</summary>
    private sealed record UnknownEvent(string TypeName) : ReplayEvent;
}