namespace CloudJump.App.Tests;

using System.Text;
using CloudJump.App;
using CloudJump.Brain.Planner;
using CloudJump.Core.Timeline;
using Xunit;

/// <summary>
/// P2-34: tests for the replay -&gt; runs projection seam. Fixture-based:
/// writes realistic replay .jsonl files (BOM + streaming and non-streaming
/// telemetry ticks + session end), projects them into a temp runs
/// directory, and asserts the six-clock delta math, the session-status
/// mapping, and malformed-line tolerance (skipped, never fatal).
/// </summary>
public class RunTimelineProjectorTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "cjq-p2-34", Guid.NewGuid().ToString("N"));

    // Epoch-scale values, same order of magnitude as real sessions, so a
    // missing sentinel guard would show up as an epoch-sized delta.
    private const long T0 = 1_797_580_800_000L;

    private const string SessionStart =
        """{"type":"session_start","TimestampMs":1797580800000,"TurnNumber":0,"TaskText":"open notepad","Mode":"dry-run","Provider":"fake","Model":"fake-1","MaxTurns":5}""";

    // Streaming call: every clock measured, distinct deltas.
    private const string TickStreaming =
        """{"type":"telemetry_tick","CallId":"call-stream","EnqueueMs":1797580801000,"StartMs":1797580801050,"FirstTokenMs":1797580801200,"LastTokenMs":1797580801800,"DispatchMs":1797580801850,"CompleteMs":1797580801900,"TimestampMs":1797580801900,"TurnNumber":1}""";

    // Non-streaming call (what FakeProvider produces): FirstTokenMs=0 and
    // StartMs==EnqueueMs are Brain's N/A sentinels — all four clocks must
    // project to null ("—"), NOT to epoch-sized deltas.
    private const string TickPlain =
        """{"type":"telemetry_tick","CallId":"call-plain","EnqueueMs":1797580802000,"StartMs":1797580802000,"FirstTokenMs":0,"LastTokenMs":1797580802000,"DispatchMs":1797580802050,"CompleteMs":1797580802100,"TimestampMs":1797580802100,"TurnNumber":2}""";

    private const string SessionEndCompleted =
        """{"type":"session_end","TimestampMs":1797580803000,"TurnNumber":2,"Status":"Completed","Error":null,"TotalTurns":2}""";

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    /// <summary>Writes a replay fixture with a leading BOM (as ReplayLogWriter produces).</summary>
    private string Replay(string name, params string[] lines)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, string.Join("\n", lines) + "\n", new UTF8Encoding(true));
        return path;
    }

    [Fact]
    public async Task Project_Fixture_ComputesClockDeltasAndStatus()
    {
        var replay = Replay("session_fixture.jsonl",
            SessionStart,
            TickStreaming,
            TickPlain,
            """{"type":"future_event","TimestampMs":1,"TurnNumber":0}""", // unknown type: skipped
            SessionEndCompleted);

        var result = await RunTimelineProjector.ProjectAsync(replay, Path.Combine(_root, "runs"));

        Assert.Equal(2, result.RecordsWritten);
        Assert.Equal(1, result.SkippedReplayLines); // the unknown-type line
        Assert.NotNull(result.RunFile);
        Assert.True(File.Exists(result.RunFile));

        var records = TimelineLog.ReadAll(result.RunFile!, out int skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(2, records.Count);

        var step1 = records[0];
        Assert.Equal(1, step1.StepIndex);
        Assert.Equal(50L, step1.ObservationMs);   // Start - Enqueue
        Assert.Equal(150L, step1.TransportMs);    // FirstToken - Start
        Assert.Equal(600L, step1.InferenceMs);    // LastToken - FirstToken
        Assert.Equal(50L, step1.DispatchMs);      // Dispatch - LastToken
        Assert.Null(step1.AppResponseMs);         // no source yet
        Assert.Null(step1.FeedbackMs);            // no source yet
        Assert.Equal(StepStatus.Completed, step1.Status);
        Assert.Equal("call-stream", step1.Note);

        var step2 = records[1];
        Assert.Equal(2, step2.StepIndex);
        Assert.Null(step2.ObservationMs);         // Start == Enqueue (sentinel)
        Assert.Null(step2.TransportMs);           // FirstTokenMs = 0 (sentinel)
        Assert.Null(step2.InferenceMs);           // must NOT inflate to epoch
        Assert.Equal(50L, step2.DispatchMs);      // Dispatch - LastToken
        Assert.Equal(StepStatus.Completed, step2.Status);

        // UI read-back path (acceptance): renders the rows without throwing.
        var vm = TimelineViewModel.FromFile(result.RunFile!);
        Assert.Equal(2, vm.Entries.Count);
        Assert.Equal(0, vm.SkippedCount);
    }

    [Fact]
    public async Task Project_MalformedLine_SkippedNotFatal()
    {
        // ReplayReader throws on malformed JSON; the projector must fall back
        // to lenient line-by-line parsing so the good ticks still project.
        var replay = Replay("session_corrupt.jsonl",
            SessionStart,
            TickStreaming,
            """{"type":"telemetry_tick","CallId":"trunc""",  // partial/truncated line
            TickPlain,
            SessionEndCompleted);

        var result = await RunTimelineProjector.ProjectAsync(replay, Path.Combine(_root, "runs"));

        Assert.Equal(2, result.RecordsWritten);
        Assert.Equal(1, result.SkippedReplayLines);
        Assert.NotNull(result.RunFile);

        var records = TimelineLog.ReadAll(result.RunFile!, out _);
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Equal(StepStatus.Completed, r.Status));
    }

    [Fact]
    public async Task Project_MissingOrEmptyReplay_ReturnsEmptyResult()
    {
        var missing = await RunTimelineProjector.ProjectAsync(
            Path.Combine(_root, "does-not-exist.jsonl"), Path.Combine(_root, "runs"));
        Assert.Equal(0, missing.RecordsWritten);
        Assert.Null(missing.RunFile);

        var empty = await RunTimelineProjector.ProjectAsync(string.Empty, Path.Combine(_root, "runs"));
        Assert.Equal(0, empty.RecordsWritten);
        Assert.Null(empty.RunFile);
    }

    [Fact]
    public async Task Project_StatusMapping_FromSessionEndOrDone()
    {
        var cases = new (string[] Lines, StepStatus Expected)[]
        {
            ([TickStreaming, EndWith("Cancelled")], StepStatus.Skipped),
            ([TickStreaming, EndWith("Failed")], StepStatus.Failed),
            ([TickStreaming, EndWith("MaxTurnsExceeded")], StepStatus.Failed),
            ([TickStreaming, """{"type":"done","TimestampMs":1,"TurnNumber":1,"Summary":"ok","Success":true}"""], StepStatus.Completed),
            ([TickStreaming, """{"type":"done","TimestampMs":1,"TurnNumber":1,"Summary":"bad","Success":false}"""], StepStatus.Failed),
            ([TickStreaming], StepStatus.InProgress), // session_end never observed
        };

        for (int i = 0; i < cases.Length; i++)
        {
            var replay = Replay($"session_status_{i}.jsonl", cases[i].Lines);
            var result = await RunTimelineProjector.ProjectAsync(
                replay, Path.Combine(_root, "runs", $"case{i}"));

            Assert.Equal(1, result.RecordsWritten);
            var records = TimelineLog.ReadAll(result.RunFile!, out _);
            Assert.Equal(cases[i].Expected, Assert.Single(records).Status);
        }
    }

    [Fact]
    public void Delta_GuardsSentinelEqualityAndSkew()
    {
        Assert.Equal(150L, RunTimelineProjector.Delta(100, 250));
        Assert.Null(RunTimelineProjector.Delta(250, 100)); // skew (negative)
        Assert.Null(RunTimelineProjector.Delta(100, 100)); // sentinel equality
        Assert.Null(RunTimelineProjector.Delta(0, 250));   // N/A endpoint
        Assert.Null(RunTimelineProjector.Delta(250, 0));   // N/A endpoint
    }

    private static string EndWith(string status) =>
        $$"""{"type":"session_end","TimestampMs":1797580803000,"TurnNumber":1,"Status":"{{status}}","Error":null,"TotalTurns":1}""";
}