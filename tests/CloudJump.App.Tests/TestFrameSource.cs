/// <summary>
/// A fake IFrameSource for testing AppFrameProvider without real screen capture.
/// </summary>
namespace CloudJump.App.Tests;

using System.Threading.Channels;
using CloudJump.Capture;
using System.Threading;
using System.Threading.Tasks;

public sealed class TestFrameSource : IFrameSource
{
    private readonly Channel<FrameData> _channel = Channel.CreateUnbounded<FrameData>();
    private readonly Task _pumpTask;

    /// <summary>
    /// Creates a test frame source that pumps frames from the provided sequence.
    /// </summary>
    public TestFrameSource(params FrameData[] frames)
    {
        _pumpTask = Task.Run(() =>
        {
            foreach (var frame in frames)
            {
                _channel.Writer.TryWrite(frame);
            }
            _channel.Writer.Complete();
        });
    }

    public IAsyncEnumerable<FrameData> GetFramesAsync()
    {
        return ReadFramesAsync();
    }

    private async IAsyncEnumerable<FrameData> ReadFramesAsync()
    {
        await foreach (var frame in _channel.Reader.ReadAllAsync())
        {
            yield return frame;
        }
    }

    /// <summary>
    /// Creates a FrameData with test data.
    /// </summary>
    public static FrameData CreateFrame(int width = 1920, int height = 1080, byte[]? jpegData = null, float scaleFactor = 1.0f)
    {
        var jpeg = jpegData ?? new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }; // minimal JPEG header
        return new FrameData
        {
            JpegBytes = jpeg,
            Pixels = Array.Empty<byte>(),
            Metadata = new FrameMetadata(scaleFactor, new Rect(0, 0, width, height)),
            Timestamp = DateTime.UtcNow,
            Width = width,
            Height = height
        };
    }
}
