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
    /// <summary>
    /// Maximum frames buffered while no (or a slow) consumer is draining.
    /// The channel is bounded with DropOldest so an abandoned or stalled
    /// consumer can never grow memory without limit (P0 memory fix: an
    /// unbounded channel + always-on loop with no consumer reached ~8 GB).
    /// </summary>
    public const int MaxQueuedFrames = 4;

    // CJ-P1-8: capture is restartable. Each Start() begins a fresh RUN with its
    // own bounded channel and its own linked CancellationTokenSource; Stop()
    // cancels the current run and completes ONLY that run's channel, so
    // consumers of the stopped run finish cleanly and a later Start() observes
    // a fresh channel. There is no one-way "stopped" latch anymore: a failed or
    // stopped session can always be restarted without recreating the service.
    private readonly object _gate = new();
    private Channel<FrameData> _frameChannel; // current run's channel (swapped per Start)
    private readonly CancellationTokenSource _disposeCts;
    private CancellationTokenSource? _runCts; // current run's linked CTS (guarded by _gate)
    private bool _running; // guarded by _gate
    private readonly ICapturePolicy? _policy;
    private bool _disposed; // guarded by _gate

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

    /// <summary>
    /// Creates a CaptureService for the primary monitor. Capture is ON-DEMAND
    /// (DESIGN.md §6): the capture loop does NOT start here — call
    /// <see cref="Start"/> when frames are actually needed. Constructing a
    /// CaptureService alone captures nothing and buffers nothing.
    /// </summary>
    public CaptureService()
        : this(policy: null)
    {
    }

    /// <summary>
    /// Creates a CaptureService with a capture exclusion policy. The policy is consulted
    /// BEFORE any downscale/JPEG encoding; refused frames are dropped and never encoded
    /// or emitted (DESIGN.md §6.1 / §9 enforcement point). Capture starts only via
    /// <see cref="Start"/>; the frame backlog is bounded (<see cref="MaxQueuedFrames"/>,
    /// DropOldest) so undrained frames cannot grow memory without limit.
    /// </summary>
    public CaptureService(ICapturePolicy? policy)
    {
        _policy = policy;
        _disposeCts = new CancellationTokenSource();
        _frameChannel = NewFrameChannel();
        // P0 memory fix: previously the ctor fire-and-forget started a continuous
        // ~10 fps capture loop writing into an UNBOUNDED channel. Nothing consumed
        // the frames, so they accumulated (~8 GB observed). Capture is now on-demand.
    }

    /// <summary>
    /// Creates a fresh bounded frame channel for one capture run (CJ-P1-8: every
    /// Start() gets its own channel so a restart never inherits a completed one).
    /// </summary>
    private static Channel<FrameData> NewFrameChannel() =>
        Channel.CreateBounded<FrameData>(new BoundedChannelOptions(MaxQueuedFrames)
        {
            FullMode = BoundedChannelFullMode.DropOldest // a stalled consumer drops the oldest frame, never blocks the loop
        });

    /// <summary>
    /// Starts the capture loop (idempotent while already running). CJ-P1-8:
    /// restartable — after a <see cref="Stop"/> this begins a fresh run (new
    /// channel + new run CTS); a failed or stopped session is never latched dead.
    /// Throws <see cref="ObjectDisposedException"/> after Dispose.
    /// </summary>
    public void Start()
    {
        Channel<FrameData> channel;
        CancellationTokenSource runCts;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running)
            {
                return; // already running
            }

            channel = NewFrameChannel();
            _frameChannel = channel;
            runCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _runCts = runCts;
            _running = true;
        }
        _ = Task.Run(() => CaptureLoopAsync(channel, runCts));
    }

    /// <summary>
    /// Stops the capture loop (idempotent). Cancels the current run; its loop
    /// completes ONLY that run's channel, so consumers observing
    /// <see cref="GetFramesAsync"/> for the stopped run finish cleanly.
    /// CJ-P1-8: capture can be started again afterwards (restartable).
    /// </summary>
    public void Stop()
    {
        CancellationTokenSource? runCts;
        lock (_gate)
        {
            if (!_running)
            {
                return; // never started / already stopped
            }
            _running = false;
            runCts = _runCts;
            _runCts = null;
        }
        TryCancel(runCts);
    }

    /// <summary>
    /// CJ-P1-9 guard: cancel a CTS without racing its disposal. A run CTS may
    /// already have been disposed by its own loop's exit path; cancelling a
    /// disposed CTS would throw ObjectDisposedException, which here means the
    /// cancellation already happened.
    /// </summary>
    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed — cancellation was already effected.
        }
    }

    /// <summary>Frames currently buffered (diagnostics; bounded by <see cref="MaxQueuedFrames"/>).</summary>
    public int QueuedFrameCount => _frameChannel.Reader.Count;

    /// <summary>
    /// Captures frames via GDI+ (primary monitor). Writes FrameData to the run's
    /// channel; on exit (cancel or dispose) completes ONLY that channel and
    /// disposes the run CTS it owns, so Stop→Start cycles never leak or cross-cancel.
    /// </summary>
    private async Task CaptureLoopAsync(Channel<FrameData> channel, CancellationTokenSource runCts)
    {
        try
        {
            while (!runCts.IsCancellationRequested)
            {
                try
                {
                    var frame = await CaptureFrameAsync(runCts.Token);
                    if (frame != null)
                    {
                        await channel.Writer.WriteAsync(frame, runCts.Token);
                    }
                    await Task.Delay(100, runCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    // Capture error (e.g., headless session) — skip and continue
                }
            }
        }
        finally
        {
            // Complete THIS run's channel only (a restarted run uses a fresh one).
            channel.Writer.TryComplete();
            // The loop owns this run CTS: dispose it here so rapid Start/Stop
            // cycles cannot leak linked CTS registrations. Stop()/Dispose() only
            // ever Cancel() it (guarded via TryCancel), so there is no double dispose.
            runCts.Dispose();
        }
    }

    /// <summary>
    /// Captures a single frame using GDI+ (primary monitor via CopyFromScreen).
    /// Returns BGRA32-downsampled FrameData with JPEG bytes, or null on failure.
    /// </summary>
    private Task<FrameData?> CaptureFrameAsync(CancellationToken ct)
    {
        try
        {
            // Virtual screen may not start at the origin (negative coords or a
            // secondary monitor left/above the primary), so the copy SOURCE origin
            // must be VirtualScreen.Left/Top, not a hardcoded (0,0) (P1-2 fix).
            var virtualScreen = SystemInformation.VirtualScreen;
            int screenW = virtualScreen.Width;
            int screenH = virtualScreen.Height;
            if (screenW <= 0 || screenH <= 0)
            {
                return Task.FromResult<FrameData?>(null);
            }

            using var bmp = new Bitmap(screenW, screenH);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(virtualScreen.Left, virtualScreen.Top, 0, 0, bmp.Size);

            // CJ-P1-8 / review CJ-P3-4: previously this block LockBits-copied the
            // FULL-resolution screen into a second byte[] (~100 MB LOH per frame at
            // 4K) that was never read — pixels come from the downscaled bitmap below.
            // Removed; the copy was pure waste.

            // Source identity: full-screen GDI capture is a whole-desktop frame.
            // CJ-P2-9: Kind=Desktop with empty ProcessName is HONEST here — a
            // whole-desktop frame genuinely has no single-process identity, so
            // frame-level policy refusal (HardRefusals / exclude list) can never
            // fire for it. Per-process enforcement therefore happens below: the
            // rects of top-level windows the policy would refuse are MASKED to
            // black before encoding (RefusedWindowMasker), so refused content
            // (terminals, VS Code, user-excluded apps) never reaches the encoder.
            // Private-mode per-window attribution remains the Phase-4 compositing
            // seam (see IPrivateModeCompositor).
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

            // CJ-P2-9: mask refused top-level windows' rects to opaque black
            // BEFORE JPEG encode / pixel extraction, so excluded processes
            // (terminals, VS Code, user exclude list) can never appear in an
            // emitted whole-desktop frame. Best-effort + bounded.
            RefusedWindowMasker.MaskRefusedWindows(
                downscaledBmp,
                _policy,
                virtualScreen.Left,
                virtualScreen.Top,
                (float)downW / screenW,
                (float)downH / screenH);

            var jpegBytes = JpegEncodeBitmap(downscaledBmp);
            var downscaledPixels = ExtractBgraPixels(downscaledBmp, downW, downH);

            // DPI scale factor (1.0 for virtual screen coords; per-monitor DPI in Phase 2)
            // Bounds must be the full virtual screen (not downscaled) for correct
            // screen-coordinate mapping in PrivateModeCompositor (sx = frame.Width / bounds.Width).
            var metadata = new FrameMetadata(1.0f, new Rect(virtualScreen.Left, virtualScreen.Top, virtualScreen.Width, virtualScreen.Height));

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

    /// <summary>
    /// Captures a single frame on demand, OUTSIDE any capture run (CJ-P1-8:
    /// "capture on demand per planner turn" — no Start()/Stop() session needed).
    /// The capture exclusion policy is applied; a refused or failed capture
    /// returns null. Never throws for capture failures (headless/RDP => null).
    /// </summary>
    public Task<FrameData?> CaptureOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return CaptureFrameAsync(cancellationToken);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<FrameData> GetFramesAsync()
    {
        // Snapshot the CURRENT run's channel: enumerating a stopped run completes
        // when that run's loop finishes; after a restart, call GetFramesAsync()
        // again to observe the fresh run (CJ-P1-8).
        // Channel.Reader.ReadAllAsync() returns IAsyncEnumerable<T> in .NET 6+
        return _frameChannel.Reader.ReadAllAsync();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // CJ-P1-9: atomic dispose — the plain `if (_disposed) return` check used to
        // race two concurrent Dispose calls into a double _disposeCts.Cancel()/
        // Dispose() (ObjectDisposedException). All transitions are under _gate now.
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            // Cancel (never dispose) the run CTS: the running loop owns it and
            // disposes it in its finally; disposing here would race that.
            TryCancel(_runCts);
            _runCts = null;
            TryCancel(_disposeCts);
            _frameChannel.Writer.TryComplete();
            _disposeCts.Dispose();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}