/// <summary>
/// Test-only time provider that allows manual control of the current time.
/// </summary>
namespace CloudJump.Capture.Tests;

using CloudJump.Capture;

public sealed class FakeTimeProvider : ITimeProvider
{
    private DateTime _currentTime;

    public FakeTimeProvider(DateTime? startTime = null)
    {
        _currentTime = startTime ?? DateTime.UtcNow;
    }

    public DateTime UtcNow => _currentTime;

    /// <summary>Advances the fake time by the specified amount.</summary>
    public void Advance(TimeSpan delta) => _currentTime = _currentTime.Add(delta);

    /// <summary>Sets the fake time to a specific value.</summary>
    public void SetTime(DateTime time) => _currentTime = time;
}