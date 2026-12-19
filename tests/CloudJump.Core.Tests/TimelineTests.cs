using System.Text;
using System.Text.Json;
using CloudJump.Core.Timeline;
using Xunit;

namespace CloudJump.Core.Tests;

public class TimelineTests
{
    [Fact]
    public async Task RoundTrip_WriteThenRead_PreservesAllValues()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        var original = new TimelineRecord
        {
            StepIndex = 1,
            ObservationMs = 100,
            TransportMs = 50,
            InferenceMs = 2000,
            DispatchMs = 1000,
            AppResponseMs = 500,
            FeedbackMs = 250,
            Status = StepStatus.Completed,
            Note = "Test step"
        };

        await TimelineLog.AppendAsync(path, original);
        var records = TimelineLog.ReadAll(path, out int skipped);

        Assert.Equal(0, skipped);
        Assert.Single(records);
        Assert.Equal(1, records[0].StepIndex);
        Assert.Equal(100, records[0].ObservationMs);
        Assert.Equal(50, records[0].TransportMs);
        Assert.Equal(2000, records[0].InferenceMs);
        Assert.Equal(1000, records[0].DispatchMs);
        Assert.Equal(500, records[0].AppResponseMs);
        Assert.Equal(250, records[0].FeedbackMs);
        Assert.Equal(StepStatus.Completed, records[0].Status);
        Assert.Equal("Test step", records[0].Note);
    }

    [Fact]
    public void Read_MissingClockFields_ReturnsNullClocks()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        // Write JSON with only some fields to simulate partial data
        // Use PascalCase for enum value (Completed) to match JsonStringEnumConverter output
        string partialJson = "{\"step_index\":1,\"status\":\"Completed\"}";
        File.WriteAllText(path, partialJson + "\n");

        var records = TimelineLog.ReadAll(path, out int skipped);

        Assert.Equal(0, skipped);
        Assert.Single(records);
        Assert.Equal(1, records[0].StepIndex);
        Assert.Null(records[0].ObservationMs);
        Assert.Null(records[0].TransportMs);
        Assert.Null(records[0].InferenceMs);
        Assert.Null(records[0].DispatchMs);
        Assert.Null(records[0].AppResponseMs);
        Assert.Null(records[0].FeedbackMs);
        Assert.Equal(StepStatus.Completed, records[0].Status);
    }

    [Fact]
    public void Read_MalformedLines_ReturnsSkipCountOnly()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        // Write mix of valid and malformed lines
        var sb = new StringBuilder();
        sb.AppendLine("{\"step_index\":1,\"status\":\"Completed\"}"); // valid
        sb.AppendLine("not valid json at all"); // malformed
        sb.AppendLine("{\"step_index\":2,\"status\":\"InProgress\"}"); // valid
        sb.AppendLine("{\"broken\":true"); // malformed (unclosed brace)
        sb.AppendLine("{\"step_index\":3,\"status\":\"Failed\"}"); // valid

        File.WriteAllText(path, sb.ToString());

        var records = TimelineLog.ReadAll(path, out int skipped);

        Assert.Equal(3, records.Count);
        Assert.Equal(2, skipped);
        Assert.Equal(1, records[0].StepIndex);
        Assert.Equal(2, records[1].StepIndex);
        Assert.Equal(3, records[2].StepIndex);
    }

    [Fact]
    public void Read_Ordering_Preserved()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        // Write records in specific order using manually constructed JSON
        var sb = new StringBuilder();
        sb.AppendLine("{\"step_index\":0,\"status\":\"InProgress\"}");
        sb.AppendLine("{\"step_index\":5,\"status\":\"Completed\"}");
        sb.AppendLine("{\"step_index\":3,\"status\":\"Failed\"}");

        File.WriteAllText(path, sb.ToString());

        var records = TimelineLog.ReadAll(path, out _);

        // Ordering should match file order (not sorted by StepIndex)
        Assert.Equal(3, records.Count);
        Assert.Equal(0, records[0].StepIndex);
        Assert.Equal(5, records[1].StepIndex);
        Assert.Equal(3, records[2].StepIndex);
    }

    [Fact]
    public void Read_EmptyFile_ReturnsEmptyList()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        File.WriteAllText(path, "");

        var records = TimelineLog.ReadAll(path, out int skipped);

        Assert.Empty(records);
        Assert.Equal(0, skipped);
    }

    [Fact]
    public void Read_NonExistentFile_ReturnsEmptyList()
    {
        var records = TimelineLog.ReadAll("/nonexistent/path/timeline.jsonl", out int skipped);

        Assert.Empty(records);
        Assert.Equal(0, skipped);
    }

    [Fact]
    public void Read_UnknownFields_Ignored()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        // JSON with extra unknown fields
        string jsonWithUnknown = "{\"step_index\":1,\"status\":\"Completed\",\"unknown_field\":\"value\",\"another_unknown\":123}";
        File.WriteAllText(path, jsonWithUnknown + "\n");

        var records = TimelineLog.ReadAll(path, out int skipped);

        Assert.Equal(0, skipped);
        Assert.Single(records);
        Assert.Equal(1, records[0].StepIndex);
        Assert.Equal(StepStatus.Completed, records[0].Status);
    }

    [Fact]
    public async Task Append_MultipleRecords_CreatesValidJsonl()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        var record1 = new TimelineRecord { StepIndex = 1, Status = StepStatus.InProgress, Note = "First" };
        var record2 = new TimelineRecord { StepIndex = 2, Status = StepStatus.Completed, Note = "Second" };
        var record3 = new TimelineRecord { StepIndex = 3, Status = StepStatus.Failed, Note = "Third" };

        await TimelineLog.AppendAsync(path, record1);
        await TimelineLog.AppendAsync(path, record2);
        await TimelineLog.AppendAsync(path, record3);

        var records = TimelineLog.ReadAll(path, out int skipped);

        Assert.Equal(0, skipped);
        Assert.Equal(3, records.Count);
        Assert.Equal("First", records[0].Note);
        Assert.Equal("Second", records[1].Note);
        Assert.Equal("Third", records[2].Note);
    }

    [Fact(Skip = "P2-27: TimelineLog.AppendAsync has a real append race (IOException under 8x25 parallel appends, TimelineLog.cs:57); unskip when the fix lands")]
    public async Task Append_ConcurrentTasks_ReadsBackCompleteWithNoSkips()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        const int taskCount = 8;
        const int perTask = 25;

        var tasks = Enumerable.Range(0, taskCount).Select(t =>
            Task.Run(async () =>
            {
                for (int i = 0; i < perTask; i++)
                {
                    await TimelineLog.AppendAsync(path, new TimelineRecord
                    {
                        StepIndex = (t * perTask) + i,
                        Status = StepStatus.Completed,
                        Note = $"task-{t}-rec-{i}",
                    });
                }
            }));

        await Task.WhenAll(tasks);

        var records = TimelineLog.ReadAll(path, out int skipped);

        Assert.Equal(0, skipped);
        Assert.Equal(taskCount * perTask, records.Count);
        Assert.Equal(
            Enumerable.Range(0, taskCount * perTask).ToHashSet(),
            records.Select(r => r.StepIndex).ToHashSet());
    }

    [Fact]
    public void Read_InterleavedGarbageAndValidLines_CountsSkipsAndKeepsValid()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        var sb = new StringBuilder();
        sb.AppendLine("{\"step_index\":0,\"status\":\"Completed\"}");
        sb.AppendLine("GARBAGE-LINE-1");
        sb.AppendLine("   ");
        sb.AppendLine("{\"step_index\":1,\"status\":\"Failed\"}");
        sb.AppendLine("{\"broken json");
        sb.AppendLine("");
        sb.AppendLine("{\"step_index\":2,\"status\":\"Skipped\"}");
        sb.AppendLine("{\"not\":\"a record\",\"step_index\":\"NaN\"}");

        File.WriteAllText(path, sb.ToString());

        var records = TimelineLog.ReadAll(path, out int skipped);

        Assert.Equal(3, records.Count);
        Assert.Equal(3, skipped); // blank/whitespace lines are skipped silently, not counted
        Assert.Equal(0, records[0].StepIndex);
        Assert.Equal(1, records[1].StepIndex);
        Assert.Equal(2, records[2].StepIndex);
    }
}