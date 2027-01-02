/// <summary>
/// Change-gating logic for the capture pipeline.
/// Emits a frame only if:
///   1. The average-hash of the downscaled frame differs beyond the threshold from the last emitted frame, OR
///   2. More than 2 seconds have since the last emit while a session is active.
/// </summary>
namespace CloudJump.Capture;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

/// <summary>
/// Time provider abstraction for testable time-dependent logic.
/// </summary>
public interface ITimeProvider
{
    /// <summary>Gets the current UTC time.</summary>
    DateTime UtcNow { get; }
}

/// <summary>
/// Default time provider using system clock.
/// </summary>
public sealed class SystemTimeProvider : ITimeProvider
{
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>
/// Change-gating wrapper that filters frames based on content change and time thresholds.
/// </summary>
public sealed class ChangeGating : IFrameSource
{
    /// <summary>
    /// Default Hamming-distance threshold on the 64-bit average hash (CJ-P2-6).
    /// The old default of 32 was so high that almost no real change (a dialog
    /// opening, text appearing) passed the gate, degrading it to "one frame
    /// every 2 s". 6 lets modest real-world changes through while still
    /// suppressing sub-pixel noise / anti-aliasing jitter. Still configurable
    /// per instance via the constructor.
    /// </summary>
    public const double DefaultChangeThreshold = 6.0;

    private readonly IFrameSource _source;
    private readonly double _changeThreshold; // Hamming distance threshold
    private readonly ITimeProvider _timeProvider;
    private ulong _lastHash;
    private DateTime _lastEmitTime;
    private readonly object _lock = new();

    /// <summary>
    /// Constructs change-gating with the <see cref="DefaultChangeThreshold"/>
    /// (6) Hamming-distance default — low enough that real UI changes pass.
    /// </summary>
    /// <param name="source">The upstream frame source.</param>
    /// <param name="changeThreshold">Hamming distance threshold (0-64). Default <see cref="DefaultChangeThreshold"/>.</param>
    /// <param name="timeProvider">Time provider for testable time (default: system clock).</param>
    public ChangeGating(IFrameSource source, double changeThreshold = DefaultChangeThreshold, ITimeProvider? timeProvider = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _changeThreshold = changeThreshold;
        _timeProvider = timeProvider ?? new SystemTimeProvider();
        _lastHash = 0;
        _lastEmitTime = DateTime.MinValue;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<FrameData> GetFramesAsync()
    {
        await foreach (var frame in _source.GetFramesAsync())
        {
            bool shouldEmit;
            ulong currentHash;
            DateTime now;

            lock (_lock)
            {
                // Compute hash of the current frame
                currentHash = AverageHash.Compute(frame.Pixels, frame.Width, frame.Height);

                // Gate on the frame's own capture timestamp when present (deterministic and
                // replay-safe); fall back to the injected clock for sources without timestamps.
                now = frame.Timestamp != default ? frame.Timestamp : _timeProvider.UtcNow;

                if (_lastEmitTime == DateTime.MinValue)
                {
                    // First frame always emits (flag is by last-emit time, not by hash==0,
                    // so a uniformly black frame that hashes to 0 cannot re-emit forever).
                    shouldEmit = true;
                }
                else
                {
                    int distance = AverageHash.HammingDistance(_lastHash, currentHash);

                    // Emit if changed beyond threshold OR >2 s since last emit
                    if (distance >= _changeThreshold)
                    {
                        shouldEmit = true; // changed beyond threshold
                    }
                    else if ((now - _lastEmitTime).TotalSeconds >= 2.0)
                    {
                        shouldEmit = true; // force-emit after 2 s
                    }
                    else
                    {
                        shouldEmit = false;
                    }
                }

                if (shouldEmit)
                {
                    _lastHash = currentHash;
                    _lastEmitTime = now;
                }
            }

            if (shouldEmit)
            {
                yield return frame;
            }
            // else: suppress unchanged frame
        }
    }

    /// <summary>Resets the gate state (useful for test/restart scenarios).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _lastHash = 0;
            _lastEmitTime = DateTime.MinValue;
        }
    }
}