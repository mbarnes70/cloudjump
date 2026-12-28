/// <summary>
/// CJ-PARITY-2: Tests that AppFrameProvider caches the base64-encoded frame
/// string and only re-encodes when a new frame arrives.
/// </summary>
namespace CloudJump.App.Tests;

using System.Threading.Channels;
using CloudJump.App;
using CloudJump.Capture;
using Xunit;

public class AppFrameProviderBase64CacheTests
{
    /// <summary>
    /// A frame source the test drives manually, so frame arrival can be timed
    /// deterministically (unlike TestFrameSource, which pumps eagerly).
    /// </summary>
    private sealed class ManualFrameSource : IFrameSource
    {
        private readonly Channel<FrameData> _channel = Channel.CreateUnbounded<FrameData>();

        public void Write(FrameData frame) => _channel.Writer.TryWrite(frame);

        public IAsyncEnumerable<FrameData> GetFramesAsync() => _channel.Reader.ReadAllAsync();
    }

    private static async Task<string?> WaitForFrameAsync(AppFrameProvider provider, Func<string?, bool> condition)
    {
        // Poll until the condition holds (frames are delivered on a background task).
        for (var i = 0; i < 100; i++)
        {
            var result = await provider.GetLatestFrameAsync(CancellationToken.None);
            if (condition(result)) return result;
            await Task.Delay(20);
        }
        return await provider.GetLatestFrameAsync(CancellationToken.None);
    }

    /// <summary>
    /// Test: Repeated GetLatestFrameAsync calls for the same frame return the
    /// identical cached string (no re-encoding).
    /// </summary>
    [Fact]
    public async Task RepeatedCalls_SameFrame_ReturnCachedStringWithoutReEncoding()
    {
        var source = new ManualFrameSource();
        var jpeg = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        var frame = TestFrameSource.CreateFrame(jpegData: jpeg);

        using var provider = new AppFrameProvider(source, privateModeEnabled: false);
        source.Write(frame);

        var first = await WaitForFrameAsync(provider, r => r != null);
        Assert.NotNull(first);
        Assert.Equal(Convert.ToBase64String(jpeg), first);

        // The cache returns the very same string instance — proof no re-encode happened.
        var second = await provider.GetLatestFrameAsync(CancellationToken.None);
        var third = await provider.GetLatestFrameAsync(CancellationToken.None);
        Assert.Same(first, second);
        Assert.Same(first, third);
    }

    /// <summary>
    /// Test: A new frame invalidates the cache; the next call re-encodes and
    /// the new string is then cached for subsequent calls.
    /// </summary>
    [Fact]
    public async Task NewFrame_InvalidatesCache_AndReEncodes()
    {
        var source = new ManualFrameSource();
        var jpegA = new byte[] { 0xAA, 0xBB };
        var jpegB = new byte[] { 0xCC, 0xDD, 0xEE };
        var frameA = TestFrameSource.CreateFrame(jpegData: jpegA);
        var frameB = TestFrameSource.CreateFrame(jpegData: jpegB);

        using var provider = new AppFrameProvider(source, privateModeEnabled: false);
        source.Write(frameA);

        var b64A = await WaitForFrameAsync(provider, r => r != null);
        Assert.Equal(Convert.ToBase64String(jpegA), b64A);

        // Warm the cache so the stale entry exists before frame B arrives.
        Assert.Same(b64A, await provider.GetLatestFrameAsync(CancellationToken.None));

        source.Write(frameB);

        var b64B = await WaitForFrameAsync(provider, r => r != null && r != b64A);
        Assert.Equal(Convert.ToBase64String(jpegB), b64B);

        // The new string is now cached: further calls return the same instance.
        Assert.Same(b64B, await provider.GetLatestFrameAsync(CancellationToken.None));
        Assert.Same(b64B, await provider.GetLatestFrameAsync(CancellationToken.None));
    }
}