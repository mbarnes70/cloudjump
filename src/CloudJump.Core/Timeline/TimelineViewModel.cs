namespace CloudJump.Core.Timeline;

/// <summary>
/// View-model for the task-panel timeline: projects timeline records into
/// display entries, sorted by step index. Pure logic; the App layer binds to
/// <see cref="Entries"/> later.
/// </summary>
public sealed class TimelineViewModel
{
    /// <summary>Display entries in ascending step order. Empty when nothing was loaded.</summary>
    public IReadOnlyList<TimelineEntryViewModel> Entries { get; }

    /// <summary>Malformed lines skipped during the last file load, if any.</summary>
    public int SkippedCount { get; }

    private TimelineViewModel(IReadOnlyList<TimelineEntryViewModel> entries, int skippedCount)
    {
        Entries = entries;
        SkippedCount = skippedCount;
    }

    public static TimelineViewModel Empty { get; } = new([], 0);

    /// <summary>
    /// Projects records into display entries, sorted by <see cref="TimelineRecord.StepIndex"/>
    /// (tolerates out-of-order input). Null records are ignored.
    /// </summary>
    public static TimelineViewModel FromRecords(IEnumerable<TimelineRecord?>? records)
    {
        if (records is null)
            return Empty;

        var entries = records
            .Where(r => r is not null)
            .Select(r => TimelineEntryViewModel.From(r!))
            .OrderBy(e => e.StepIndex)
            .ToList();

        return new TimelineViewModel(entries, 0);
    }

    /// <summary>
    /// Loads a timeline JSONL file. A missing or unreadable file yields an empty
    /// view-model; malformed lines are skipped and counted in <see cref="SkippedCount"/>.
    /// </summary>
    public static TimelineViewModel FromFile(string path)
    {
        int skipped;
        IReadOnlyList<TimelineRecord> records;
        try
        {
            records = TimelineLog.ReadAll(path, out skipped);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Empty;
        }

        return new TimelineViewModel(
            FromRecords(records).Entries,
            skipped);
    }
}
