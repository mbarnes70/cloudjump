namespace CloudJump.Brain.Planner;

/// <summary>
/// Provides screen frames (screenshots) for the planner when vision is needed.
/// Phase 1 ships an EMPTY implementation — capture/frame path is a later phase; this interface establishes the seam.
/// </summary>
public interface IFrameProvider
{
    Task<string?> GetLatestFrameAsync(CancellationToken ct);
    Task<FrameMetadata?> GetFrameMetadataAsync(CancellationToken ct);
}

public sealed record FrameMetadata
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long TimestampMs { get; init; }
    public required double ScaleFactor { get; init; }
}

public sealed class EmptyFrameProvider : IFrameProvider
{
    public Task<string?> GetLatestFrameAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<FrameMetadata?> GetFrameMetadataAsync(CancellationToken ct) => Task.FromResult<FrameMetadata?>(null);
}