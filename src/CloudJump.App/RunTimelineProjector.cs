using System.Text.Json;
using System.Text.Json.Serialization;
using CloudJump.Brain.Planner;
using CloudJump.Core.Timeline;

namespace CloudJump.App;

/// <summary>
/// P2-34 projection seam (DESIGN.md §4.2 item 4, §6.4): converts a replay
/// session log — %LOCALAPPDATA%\CloudJump\replay\session_&lt;ts&gt;.jsonl, written
/// by PlannerSession via ReplayLogWriter — into six-clock TimelineRecords in
/// %LOCALAPPDATA%\CloudJump\runs\run_&lt;ts&gt;.jsonl, which RunTimelineStore /
/// TimelineViewModel.FromFile read back for the UI. App-internal: Core and
/// Brain are consumed read-only through their public readers/writers.
///
/// Mapping (epoch ms on the replay wire -&gt; per-step clock deltas):
///   step_index     = TelemetryTickEvent.TurnNumber
///   observation_ms = StartMs - EnqueueMs
///   transport_ms   = FirstTokenMs - StartMs
///   inference_ms   = LastTokenMs - FirstTokenMs
///   dispatch_ms    = DispatchMs - LastTokenMs
///   app_response_ms / feedback_ms = null (no source yet; UI renders "—")
/// A delta is emitted only when both endpoints are positive AND the delta is
/// strictly positive: a 0 endpoint is Brain's N/A sentinel (e.g.
/// FirstTokenMs=0 for non-streaming calls), delta 0 means sentinel equality
/// (StartMs==EnqueueMs), and negative is clock skew — all project to null
/// ("—").
/// Status comes from the session end, not per tick:
///   SessionEndEvent: Completed-&gt;Completed, Failed/MaxTurnsExceeded-&gt;Failed,
///   Cancelled-&gt;Skipped; without session_end, DoneEvent.Success decides
///   (true-&gt;Completed, false-&gt;Failed); with neither (process killed
///   mid-session) records stay InProgress.
///
/// Never throws: a missing/unreadable replay file, malformed lines, and
/// write failures all degrade to an empty <see cref="ProjectResult"/>.
/// Malformed/partial replay lines are skipped and counted in
/// <see cref="ProjectResult.SkippedReplayLines"/> — one bad line never
/// sinks the rest of the session (ReplayReader throws on malformed JSON,
/// so a lenient line-by-line fallback re-parses the file).
/// </summary>
internal static class RunTimelineProjector
{
    private static readonly JsonSerializerOptions FallbackOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Outcome of one projection: records written, replay lines that failed
    /// to parse (skipped, not fatal), and the run file created
    /// (null = nothing written).
    /// </summary>
    public sealed record ProjectResult(int RecordsWritten, int SkippedReplayLines, string? RunFile);

    /// <summary>
    /// Projects every telemetry tick in <paramref name="replayPath"/> into a
    /// new run file under <paramref name="runsDirectory"/> via
    /// <see cref="TimelineLog.AppendAsync"/>. Never throws.
    /// </summary>
    public static async Task<ProjectResult> ProjectAsync(string replayPath, string runsDirectory, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(replayPath) || !File.Exists(replayPath))
                return new ProjectResult(0, 0, null);

            var (events, skipped) = await ReadEventsAsync(replayPath, ct);
            var ticks = events.OfType<TelemetryTickEvent>().ToList();
            if (ticks.Count == 0)
                return new ProjectResult(0, skipped, null);

            var status = MapStatus(
                events.OfType<SessionEndEvent>().LastOrDefault(),
                events.OfType<DoneEvent>().LastOrDefault());

            var runFile = Path.Combine(runsDirectory, $"run_{DateTime.UtcNow:yyyyMMdd_HHmmss}.jsonl");

            int written = 0;
            foreach (var tick in ticks)
            {
                var record = new TimelineRecord
                {
                    StepIndex = tick.TurnNumber,
                    ObservationMs = Delta(tick.EnqueueMs, tick.StartMs),
                    TransportMs = Delta(tick.StartMs, tick.FirstTokenMs),
                    InferenceMs = Delta(tick.FirstTokenMs, tick.LastTokenMs),
                    DispatchMs = Delta(tick.LastTokenMs, tick.DispatchMs),
                    AppResponseMs = null, // no source yet — UI renders "—"
                    FeedbackMs = null,    // no source yet — UI renders "—"
                    Status = status,
                    Note = tick.CallId,
                };
                await TimelineLog.AppendAsync(runFile, record, ct);
                written++;
            }

            return new ProjectResult(written, skipped, runFile);
        }
        catch
        {
            return new ProjectResult(0, 0, null); // never throw into the UI path
        }
    }

    /// <summary>
    /// to - from, or null when either endpoint is 0 (Brain's N/A sentinel —
    /// e.g. FirstTokenMs=0 for non-streaming calls, which would otherwise
    /// inflate inference_ms to the full epoch) or the delta is not strictly
    /// positive (0 = sentinel equality, negative = clock skew); both render
    /// as "—" in the UI.
    /// </summary>
    internal static long? Delta(long from, long to) =>
        from <= 0 || to <= 0 ? null : to > from ? to - from : null;

    private static StepStatus MapStatus(SessionEndEvent? end, DoneEvent? done)
    {
        if (end is not null)
        {
            return end.Status switch
            {
                SessionStatus.Completed => StepStatus.Completed,
                SessionStatus.Failed => StepStatus.Failed,
                SessionStatus.MaxTurnsExceeded => StepStatus.Failed,
                SessionStatus.Cancelled => StepStatus.Skipped,
                _ => StepStatus.InProgress,
            };
        }
        if (done is not null)
            return done.Success ? StepStatus.Completed : StepStatus.Failed;
        return StepStatus.InProgress; // session_end never observed (killed mid-session)
    }

    /// <summary>
    /// Parses a replay file: ReplayReader first (the shared tolerant path);
    /// if it throws on a malformed/partial line, falls back to lenient
    /// line-by-line deserialization of the same Brain event types so the
    /// good ticks still project. Skipped lines are counted, never thrown.
    /// </summary>
    private static async Task<(IReadOnlyList<ReplayEvent> Events, int Skipped)> ReadEventsAsync(string path, CancellationToken ct)
    {
        try
        {
            var events = await ReplayReader.ReadAllAsync(path, ct);
            // ReplayReader succeeded: any non-blank line it did not return was
            // an unknown event type (returned null, silently dropped).
            int nonBlank = File.ReadLines(path).Count(l => !string.IsNullOrWhiteSpace(l));
            return (events, Math.Max(0, nonBlank - events.Count));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            var events = new List<ReplayEvent>();
            int skipped = 0;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.TrimStart('\uFEFF'); // leading BOM on the first line
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var evt = JsonSerializer.Deserialize<ReplayEvent>(line, FallbackOptions);
                    if (evt is not null) events.Add(evt);
                    else skipped++;
                }
                catch (Exception ex2) when (ex2 is JsonException or NotSupportedException or InvalidOperationException or FormatException)
                {
                    skipped++;
                }
            }
            return (events, skipped);
        }
    }
}