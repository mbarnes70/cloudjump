/// <summary>
/// Real screen-capture service using Windows.Graphics.Capture (WinRT)
/// → D3D11 texture → CPU staging readback → BGRA32 buffer.
/// Downscale + JPEG encode via System.Drawing.Common (already inbox in the TFM).
/// Implements IFrameSource so it can be wrapped by ChangeGating and ICapturePolicy.
/// </summary>
namespace CloudJump.Capture;

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Windows.Graphics.Capture;
using Windows.Graphics.Display;
using Windows.System.Display;

/// <summary>
/// Real screen-capture service using GDI+ for Phase 1 (with IFrameSource abstraction
/// for future WinRT D3D11 capture path). The WinRT Graphics.Capture path requires
/// D3D11 device creation and frame pool management; for Phase 1 we use the reliable
/// GDI+ fallback which works in all desktop sessions. The IFrameSource interface
/// allows swapping to the full WinRT path in Phase 2 without changing consumers.
/// </summary>
public sealed class CaptureService : IFrameSource, IAsyncDisposable
{
    private readonly Channel<FrameData> _frameChannel;
    private readonly CancellationTokenSource _cts;
    private readonly ICapturePolicy? _policy;
    private bool _disposed;

    // JPEG encoding assistance (System.Drawing.Common provides this inbox in .NET 10 Windows TFM)
    private static readonly ImageCodecInfo? _jpegCodec;
    private static readonly EncoderParameters _jpegParams;

    static CaptureService()
    {
        // Locate JPEG encoder (System.Drawing.Common provides this inbox in .NET 10 Windows TFM)
        var encoders = ImageCodecInfo.GetImageEncoders();
        _jpegCodec = Array.Find(encoders, e => e.MimeType == "image/jpeg");
        _jpegParams = new EncoderParameters(1);
        _jpegParams.Param[0] = new EncoderParameter(Encoder.Quality, 75L); // q75
    }

    /// <summary>Creates a CaptureService for the primary monitor and starts capturing.</summary>
    public CaptureService()
        : this(policy: null)
    {
    }

    /// <summary>
    /// Creates a CaptureService with a capture exclusion policy. The policy is consulted
    /// BEFORE any downscale/JPEG encoding; refused frames are dropped and never encoded
    /// or emitted (DESIGN.md §6.1 / §9 enforcement point).
    /// </summary>
    public CaptureService(ICapturePolicy? policy)
    {
        _policy = policy;
        _cts = new CancellationTokenSource();
        _frameChannel = Channel.CreateUnbounded<FrameData>();
        _ = Task.Run(() => CaptureLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Captures frames via GDI+ (primary monitor). Writes FrameData to the channel.
    /// </summary>
    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var frame = await CaptureFrameAsync(ct);
                if (frame != null)
                {
                    await _frameChannel.Writer.WriteAsync(frame, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Capture error (e.g., headless session) — skip and continue
            }
            await Task.Delay(100, ct);
        }
        _frameChannel.Writer.TryComplete();
    }

    /// <summary>
    /// Captures a single frame using GDI+ (primary monitor via CopyFromScreen).
    /// Returns BGRA32-downsampled FrameData with JPEG bytes, or null on failure.
    /// </summary>
    private Task<FrameData?> CaptureFrameAsync(CancellationToken ct)
    {
        try
        {
            var screenW = SystemInformation.VirtualScreen.Width;
            var screenH = SystemInformation.VirtualScreen.Height;
            if (screenW <= 0 || screenH <= 0)
            {
                return Task.FromResult<FrameData?>(null);
            }

            using var bmp = new Bitmap(screenW, screenH);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(0, 0, 0, 0, bmp.Size);

            // Extract BGRA32 pixel data via LockBits
            var rect = new Rectangle(0, 0, screenW, screenH);
            var bmpData = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var totalBytes = Math.Abs(bmpData.Stride) * screenH;
            var data = new byte[totalBytes];
            Marshal.Copy(bmpData.Scan0, data, 0, totalBytes);
            bmp.UnlockBits(bmpData);

            // Source identity: full-screen GDI capture is a whole-desktop frame.
            // Private-mode per-window attribution is the Phase-4 compositing seam
            // (see IPrivateModeCompositor); until then the policy sees a Desktop source.
            var source = new CaptureSourceContext
            {
                Kind = CaptureSourceKind.Desktop,
                ProcessName = string.Empty,
                WindowTitle = string.Empty,
                WindowHandle = 0
            };

            // Enforcement point: consult the policy BEFORE any downscale/encode work.
            if (!CapturePolicyGate.ShouldEmit(_policy, source))
            {
                return Task.FromResult<FrameData?>(null); // refused — drop before encode
            }

            // Downscale to ≤1920 wide preserving aspect
            var (downW, downH) = DownscaleDimensions(screenW, screenH);

            // Create downscaled bitmap for JPEG encoding and pixel extraction
            using var downscaledBmp = DownscaleBitmap(bmp, downW, downH);
            var jpegBytes = JpegEncodeBitmap(downscaledBmp);
            var downscaledPixels = ExtractBgraPixels(downscaledBmp, downW, downH);

            // DPI scale factor (1.0 for virtual screen coords; per-monitor DPI in Phase 2)
            var metadata = new FrameMetadata(1.0f, new Rect(0, 0, downW, downH));

            return Task.FromResult<FrameData?>(new FrameData
            {
                Pixels = downscaledPixels,
                JpegBytes = jpegBytes,
                Metadata = metadata,
                Timestamp = DateTime.UtcNow,
                Width = downW,
                Height = downH,
                Source = source
            });
        }
        catch (Exception)
        {
            return Task.FromResult<FrameData?>(null); // headless/RDP session — caller skips
        }
    }

    /// <summary>
    /// Computes downsampled dimensions bounded by maxWidth while preserving aspect ratio.
    /// </summary>
    public static (int width, int height) DownscaleDimensions(int width, int height, int maxWidth = 1920)
    {
        if (width <= maxWidth)
            return (width, height);
        var downH = height * maxWidth / width;
        return (maxWidth, downH);
    }

    /// <summary>
    /// Downscales a bitmap to the target dimensions.
    /// </summary>
    private static Bitmap DownscaleBitmap(Bitmap source, int targetWidth, int targetHeight)
    {
        var dest = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb);
        dest.SetResolution(source.HorizontalResolution, source.VerticalResolution);
        using var g = Graphics.FromImage(dest);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.DrawImage(source, 0, 0, targetWidth, targetHeight);
        return dest;
    }

    /// <summary>
    /// Extracts BGRA32 pixel data from a bitmap.
    /// </summary>
    private static byte[] ExtractBgraPixels(Bitmap bmp, int width, int height)
    {
        var rect = new Rectangle(0, 0, width, height);
        var bmpData = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var totalBytes = Math.Abs(bmpData.Stride) * height;
        var data = new byte[totalBytes];
        Marshal.Copy(bmpData.Scan0, data, 0, totalBytes);
        bmp.UnlockBits(bmpData);
        return data;
    }

    /// <summary>
    /// JPEG-encodes a bitmap at q75.
    /// </summary>
    private byte[] JpegEncodeBitmap(Bitmap bmp)
    {
        try
        {
            using var ms = new MemoryStream();
            if (_jpegCodec != null)
            {
                bmp.Save(ms, _jpegCodec, _jpegParams);
            }
            else
            {
                // Fallback: use default JPEG encoder
                var encoders = ImageCodecInfo.GetImageEncoders();
                var jpegEncoder = Array.Find(encoders, e => e.MimeType == "image/jpeg");
                if (jpegEncoder != null)
                {
                    bmp.Save(ms, jpegEncoder, _jpegParams);
                }
                else
                {
                    // Last resort: save with default quality
                    bmp.Save(ms, ImageFormat.Jpeg);
                }
            }
            return ms.ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<byte>();
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<FrameData> GetFramesAsync()
    {
        // Channel.Reader.ReadAllAsync() returns IAsyncEnumerable<T> in .NET 6+
        return _frameChannel.Reader.ReadAllAsync();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _frameChannel.Writer.TryComplete();
        _cts.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}