namespace CloudJump.Core.Timeline;

/// <summary>
/// Display shape of one timeline step for the task-panel timeline UI.
/// Pure projection of a <see cref="TimelineRecord"/>; clocks are pre-formatted
/// human strings ("1.2s", "—" for missing) ready for data binding.
/// </summary>
public sealed record TimelineEntryViewModel
{
    public required int StepIndex { get; init; }
    public required StepStatus Status { get; init; }
    public string? Note { get; init; }

    public required string Observation { get; init; }
    public required string Transport { get; init; }
    public required string Inference { get; init; }
    public required string Dispatch { get; init; }
    public required string AppResponse { get; init; }
    public required string Feedback { get; init; }

    /// <summary>Largest present clock delta, in ms; null when every clock is absent.</summary>
    public long? BottleneckMs { get; init; }

    /// <summary>Bottleneck as a human string; "n/a" when no clocks are present.</summary>
    public required string Bottleneck { get; init; }

    private const string NotApplicable = "n/a";

    /// <summary>
    /// Projects a record into display shape. Records with all-null clocks get
    /// "—" clocks and "n/a" bottleneck.
    /// </summary>
    public static TimelineEntryViewModel From(TimelineRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        long?[] clocks =
        [
            record.ObservationMs,
            record.TransportMs,
            record.InferenceMs,
            record.DispatchMs,
            record.AppResponseMs,
            record.FeedbackMs,
        ];

        long? bottleneck = null;
        foreach (long? clock in clocks)
        {
            if (clock is not null && (bottleneck is null || clock > bottleneck))
                bottleneck = clock;
        }

        return new TimelineEntryViewModel
        {
            StepIndex = record.StepIndex,
            Status = record.Status,
            Note = record.Note,
            Observation = ClockFormat.Ms(record.ObservationMs),
            Transport = ClockFormat.Ms(record.TransportMs),
            Inference = ClockFormat.Ms(record.InferenceMs),
            Dispatch = ClockFormat.Ms(record.DispatchMs),
            AppResponse = ClockFormat.Ms(record.AppResponseMs),
            Feedback = ClockFormat.Ms(record.FeedbackMs),
            BottleneckMs = bottleneck,
            Bottleneck = bottleneck is null ? NotApplicable : ClockFormat.Ms(bottleneck),
        };
    }
}
