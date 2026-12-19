namespace CloudJump.Core.Timeline;

/// <summary>
/// Human clock-delta formatting for the task-panel timeline.
/// </summary>
public static class ClockFormat
{
    /// <summary>Placeholder for a missing/null clock.</summary>
    public const string Missing = "—";

    /// <summary>
    /// Formats a millisecond delta as "12ms", "1.2s", "2m05s"; null → "—".
    /// </summary>
    public static string Ms(long? ms)
    {
        if (ms is null)
            return Missing;

        long value = ms.Value;
        if (value < 0)
            value = 0;

        if (value < 1_000)
            return $"{value}ms";

        if (value < 60_000)
        {
            double seconds = value / 1_000.0;
            return seconds >= 10
                ? $"{Math.Round(seconds)}s"
                : $"{seconds:0.#}s";
        }

        long totalSeconds = value / 1_000;
        long minutes = totalSeconds / 60;
        long secondsPart = totalSeconds % 60;
        return $"{minutes}m{secondsPart:D2}s";
    }
}
