using CloudJump.Core.Timeline;
using Xunit;

namespace CloudJump.Core.Tests;

public class TimelineViewModelTests
{
    [Fact]
    public void ClockFormat_Ms_FormatsMilliseconds()
    {
        Assert.Equal("0ms", ClockFormat.Ms(0));
        Assert.Equal("12ms", ClockFormat.Ms(12));
        Assert.Equal("999ms", ClockFormat.Ms(999));
    }

    [Fact]
    public void ClockFormat_Ms_FormatsSeconds()
    {
        Assert.Equal("1.2s", ClockFormat.Ms(1200));
        Assert.Equal("500ms", ClockFormat.Ms(500));
        Assert.Equal("59s", ClockFormat.Ms(59_400)); // >=10s rounds to whole seconds
        Assert.Equal("60s", ClockFormat.Ms(59_900)); // rounds up before the minute boundary
        Assert.Equal("10s", ClockFormat.Ms(10_000));
    }

    [Fact]
    public void ClockFormat_Ms_FormatsMinutes()
    {
        Assert.Equal("2m05s", ClockFormat.Ms(125_000));
        Assert.Equal("1m00s", ClockFormat.Ms(60_000));
        Assert.Equal("61m00s", ClockFormat.Ms(3_660_000));
    }

    [Fact]
    public void ClockFormat_Ms_NullIsEmDash_AndNegativeClamped()
    {
        Assert.Equal("—", ClockFormat.Ms(null));
        Assert.Equal("0ms", ClockFormat.Ms(-5));
    }

    [Fact]
    public void ClockFormat_Ms_LargeValueDoesNotOverflow()
    {
        long huge = long.MaxValue;
        string formatted = ClockFormat.Ms(huge); // must not throw/overflow
        int m = formatted.IndexOf('m');
        long minutes = long.Parse(formatted[..m]);
        long secondsPart = long.Parse(formatted[(m + 1)..^1]);
        long totalSeconds = huge / 1_000;
        Assert.Equal(totalSeconds / 60, minutes);
        Assert.Equal(totalSeconds % 60, secondsPart);
    }

    private static TimelineRecord Rec(int step, long? obs = null, long? transport = null,
        long? inference = null, long? dispatch = null, long? app = null, long? feedback = null,
        StepStatus status = StepStatus.Completed, string? note = null) => new()
    {
        StepIndex = step,
        ObservationMs = obs,
        TransportMs = transport,
        InferenceMs = inference,
        DispatchMs = dispatch,
        AppResponseMs = app,
        FeedbackMs = feedback,
        Status = status,
        Note = note,
    };

    [Fact]
    public void FromRecord_ProjectsAllSixClocks()
    {
        var entry = TimelineEntryViewModel.From(Rec(1, 100, 50, 1200, 1000, 500, 125_000, note: "step"));

        Assert.Equal(1, entry.StepIndex);
        Assert.Equal(StepStatus.Completed, entry.Status);
        Assert.Equal("step", entry.Note);
        Assert.Equal("100ms", entry.Observation);
        Assert.Equal("50ms", entry.Transport);
        Assert.Equal("1.2s", entry.Inference);
        Assert.Equal("1s", entry.Dispatch);
        Assert.Equal("500ms", entry.AppResponse);
        Assert.Equal("2m05s", entry.Feedback);
        Assert.Equal(125_000, entry.BottleneckMs);
        Assert.Equal("2m05s", entry.Bottleneck);
    }

    [Fact]
    public void FromRecord_AllNullClocks_MissingEmDashAndBottleneckNa()
    {
        var entry = TimelineEntryViewModel.From(Rec(2, status: StepStatus.InProgress));

        Assert.Equal("—", entry.Observation);
        Assert.Equal("—", entry.Transport);
        Assert.Equal("—", entry.Inference);
        Assert.Equal("—", entry.Dispatch);
        Assert.Equal("—", entry.AppResponse);
        Assert.Equal("—", entry.Feedback);
        Assert.Null(entry.BottleneckMs);
        Assert.Equal("n/a", entry.Bottleneck);
    }

    [Fact]
    public void FromRecord_PartiallyNullBottleneckIsLargestPresent()
    {
        var entry = TimelineEntryViewModel.From(Rec(3, transport: 40, inference: 2500));

        Assert.Equal("—", entry.Observation);
        Assert.Equal("40ms", entry.Transport);
        Assert.Equal("2.5s", entry.Inference);
        Assert.Equal(2_500, entry.BottleneckMs);
        Assert.Equal("2.5s", entry.Bottleneck);
    }

    [Fact]
    public void FromRecords_SortsByStepIndex()
    {
        var vm = TimelineViewModel.FromRecords([Rec(3, 30), null, Rec(1, 10), Rec(2, 20)]);

        Assert.Equal([1, 2, 3], vm.Entries.Select(e => e.StepIndex).ToArray());
        Assert.Equal("10ms", vm.Entries[0].Observation);
    }

    [Fact]
    public void FromRecords_NullOrEmptyYieldsEmpty()
    {
        Assert.Empty(TimelineViewModel.FromRecords(null).Entries);
        Assert.Empty(TimelineViewModel.FromRecords([]).Entries);
        Assert.Empty(TimelineViewModel.Empty.Entries);
    }

    [Fact]
    public void FromFile_MissingFileYieldsEmpty()
    {
        string path = Path.Combine(Path.GetTempPath(), "cloudjump-tvmt-" + Guid.NewGuid().ToString("N"), "timeline.jsonl");
        try
        {
            var vm = TimelineViewModel.FromFile(path);
            Assert.Empty(vm.Entries);
            Assert.Equal(0, vm.SkippedCount);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path)!))
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public async Task FromFile_ReadsWrittenRecords_AndCountsSkipped()
    {
        using TempDir dir = TempDir.Create();
        string path = Path.Combine(dir.Path, "timeline.jsonl");

        await TimelineLog.AppendAsync(path, Rec(2, 200));
        await TimelineLog.AppendAsync(path, Rec(1, 100));
        await File.AppendAllTextAsync(path, "{not json}\n");

        var vm = TimelineViewModel.FromFile(path);

        Assert.Equal(2, vm.Entries.Count);
        Assert.Equal([1, 2], vm.Entries.Select(e => e.StepIndex).ToArray());
        Assert.Equal(1, vm.SkippedCount);
    }

    // --- P2-31: edge-shape regression tests ---

    [Theory]
    [InlineData(StepStatus.InProgress)]
    [InlineData(StepStatus.Completed)]
    [InlineData(StepStatus.Failed)]
    [InlineData(StepStatus.Skipped)]
    public void FromRecord_EveryStepStatus_Renders(StepStatus status)
    {
        var entry = TimelineEntryViewModel.From(Rec(1, 10, status: status));

        Assert.Equal(status, entry.Status);
        Assert.Equal("10ms", entry.Observation);
    }

    [Fact]
    public void FromRecord_OutOfRangeStatus_PassesThroughWithoutThrowing()
    {
        Assert.Equal((StepStatus)99, TimelineEntryViewModel.From(Rec(1, 5, status: (StepStatus)99)).Status);
        Assert.Equal((StepStatus)(-1), TimelineEntryViewModel.From(Rec(2, 5, status: (StepStatus)(-1))).Status);
    }

    [Fact]
    public void ClockFormat_Ms_ExactUnitBoundaries()
    {
        Assert.Equal("999ms", ClockFormat.Ms(999));
        Assert.Equal("1s", ClockFormat.Ms(1_000));
        Assert.Equal("60s", ClockFormat.Ms(59_999)); // rounds up just below the minute boundary
        Assert.Equal("1m00s", ClockFormat.Ms(60_000));
    }

    [Fact]
    public void ClockFormat_Ms_LongMinNegative_ClampsToZero()
    {
        Assert.Equal("0ms", ClockFormat.Ms(long.MinValue));
    }

    [Fact]
    public void FromRecord_Note_NullEmptyWhitespaceOrHuge_PassesThroughVerbatim()
    {
        string huge = new string('x', 50_000);
        foreach (string? note in new string?[] { null, "", "   ", "\t\n", huge })
        {
            var entry = TimelineEntryViewModel.From(Rec(1, 5, note: note));
            Assert.True(string.Equals(note, entry.Note, StringComparison.Ordinal),
                $"Note not passed through verbatim (len {(note?.Length.ToString() ?? "null")}).");
        }
    }

    [Fact]
    public void FromRecords_DuplicateStepIndex_StableInputOrder_AndDeterministic()
    {
        List<TimelineRecord?> input =
        [
            Rec(2, 20, note: "b"),
            Rec(1, 10, note: "a"),
            Rec(2, 30, note: "c"),
            Rec(1, 40, note: "d"),
        ];

        var first = TimelineViewModel.FromRecords(input);
        var second = TimelineViewModel.FromRecords(input);

        // Stable sort: duplicate indices keep their input relative order.
        Assert.Equal([1, 1, 2, 2], first.Entries.Select(e => e.StepIndex).ToArray());
        Assert.Equal(["a", "d", "b", "c"], first.Entries.Select(e => e.Note!).ToArray());
        // Same input -> same output, twice (record value equality covers all fields).
        Assert.Equal(first.Entries, second.Entries);
    }

    [Fact]
    public void FromRecords_MinimalRecord_OnlyStepIndexAndStatus_RendersDefaults()
    {
        var vm = TimelineViewModel.FromRecords([new TimelineRecord { StepIndex = 7, Status = StepStatus.Failed }]);

        var entry = Assert.Single(vm.Entries);
        Assert.Equal(7, entry.StepIndex);
        Assert.Equal(StepStatus.Failed, entry.Status);
        Assert.Null(entry.Note);
        Assert.Equal("—", entry.Observation);
        Assert.Equal("—", entry.Transport);
        Assert.Equal("—", entry.Inference);
        Assert.Equal("—", entry.Dispatch);
        Assert.Equal("—", entry.AppResponse);
        Assert.Equal("—", entry.Feedback);
        Assert.Null(entry.BottleneckMs);
        Assert.Equal("n/a", entry.Bottleneck);
    }
}
