namespace CloudJump.Bench;

/// <summary>Small pure helpers for percentile math over clock samples (ms).</summary>
public static class Percentiles
{
    /// <summary>
    /// Nearest-rank percentile of the given samples. Linear interpolation between
    /// closest ranks, matching common p50/p95 reporting conventions. An empty
    /// sequence yields 0.
    /// </summary>
    public static double Percentile(IReadOnlyList<double> sortedSamples, double p)
    {
        if (sortedSamples.Count == 0) return 0;
        if (sortedSamples.Count == 1) return sortedSamples[0];
        var rank = p / 100.0 * (sortedSamples.Count - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        if (hi == lo) return sortedSamples[lo];
        return sortedSamples[lo] + (sortedSamples[hi] - sortedSamples[lo]) * (rank - lo);
    }

    public static (double P50, double P95, double Max) Summarize(IEnumerable<double> samples)
    {
        var sorted = samples.OrderBy(s => s).ToList();
        return (Percentile(sorted, 50), Percentile(sorted, 95), sorted.Count > 0 ? sorted[^1] : 0);
    }
}
