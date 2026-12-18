/// <summary>
/// A single frame of captured pixel data, accompanied by metadata and a timestamp.
/// </summary>
namespace CloudJump.Capture;

public sealed class FrameData
{
    /// <summary>Raw BGRA pixel data (downscaled dimensions) for change-gating.</summary>
    public byte[] Pixels { get; init; } = Array.Empty<byte>();

    /// <summary>JPEG-encoded frame data (q75, downscaled to ≤1920 wide).</summary>
    public byte[] JpegBytes { get; init; } = Array.Empty<byte>();

    /// <summary>Per-monitor DPI/metadata (scale factor + bounds).</summary>
    public FrameMetadata Metadata { get; init; } = new FrameMetadata(1.0f, new Rect(0, 0, 0, 0));

    /// <summary>
    /// What this frame was captured from (process/window identity), so the capture
    /// policy can decide before encode/emit. Null on legacy frames produced before
    /// source attribution existed; new producers always set it.
    /// </summary>
    public CaptureSourceContext? Source { get; init; }

    /// <summary>Timestamp when this frame was captured.</summary>
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;

    /// <summary>Monotonic per-source sequence number (0 for the first frame).</summary>
    public ulong Sequence { get; init; }

    /// <summary>Width of the pixel data in pixels.</summary>
    public int Width { get; init; }

    /// <summary>Height of the pixel data in pixels.</summary>
    public int Height { get; init; }
}

/// <summary>
/// Async stream of frame data for the capture pipeline.
/// Implementations: real Graphics.Capture adapter, or FakeFrameSource for tests.
/// </summary>
public interface IFrameSource
{
    /// <summary>Asynchronously enumerates frames from the capture source.</summary>
    /// <returns>An async stream of FrameData.</returns>
    IAsyncEnumerable<FrameData> GetFramesAsync();
}