/// <summary>
/// App-internal frame provider that wraps an IFrameSource and provides frames
/// as base64-encoded strings for the PlannerSession. Handles private-mode
/// enforcement by wrapping with PrivateModeFrameSource when enabled.
/// </summary>
namespace CloudJump.App;

using System;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Brain.Planner;
using CloudJump.Capture;

public sealed class AppFrameProvider : IFrameProvider, IDisposable
{
    private readonly IFrameSource _source;
    private readonly CaptureService? _captureService;
    private readonly PrivateModeFrameSource? _privateModeWrapper;
    private readonly CancellationTokenSource _cts = new();
    private Task? _consumerTask;
    private readonly object _lock = new();
    private FrameData? _latestFrame;
    private FrameData? _cachedFrame;
    private string? _cachedFrameB64;
    private bool _disposed;

    /// <summary>
    /// Creates a frame provider that pulls frames from a CaptureService.
    /// When privateModeEnabled is true, wraps the source with PrivateModeFrameSource.
    /// </summary>
    /// <param name="captureService">The capture service providing frames.</param>
    /// <param name="privateModeEnabled">Whether to enable private-mode masking.</param>
    /// <param name="rectProvider">Optional rect provider for private-mode masking.</param>
    public AppFrameProvider(
        CaptureService captureService,
        bool privateModeEnabled = false,
        Func<CaptureSourceContext?, IReadOnlyList<Rect>?>? rectProvider = null)
    {
        _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        
        IFrameSource source = captureService;
        
        // Wrap with PrivateModeFrameSource if enabled
        if (privateModeEnabled)
        {
            _privateModeWrapper = new PrivateModeFrameSource(source, rectProvider);
            _privateModeWrapper.PrivateModeEnabled = true;
            source = _privateModeWrapper;
        }
        
        _source = source;
        
        // Start the capture service and frame consumer
        _captureService.Start();
        StartFrameConsumer();
    }

    /// <summary>
    /// Creates a frame provider from an IFrameSource directly (for testing).
    /// </summary>
    internal AppFrameProvider(
        IFrameSource source,
        bool privateModeEnabled = false,
        Func<CaptureSourceContext?, IReadOnlyList<Rect>?>? rectProvider = null)
    {
        _captureService = null;
        
        if (privateModeEnabled)
        {
            _privateModeWrapper = new PrivateModeFrameSource(source, rectProvider);
            _privateModeWrapper.PrivateModeEnabled = true;
            source = _privateModeWrapper;
        }
        
        _source = source;
        
        StartFrameConsumer();
    }

    /// <summary>
    /// Starts consuming frames from the source in the background.
    /// </summary>
    private void StartFrameConsumer()
    {
        var ctToken = _cts.Token;
        _consumerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in _source.GetFramesAsync().WithCancellation(ctToken))
                {
                    if (ctToken.IsCancellationRequested) break;
                    
                    lock (_lock)
                    {
                        _latestFrame = frame;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal cancellation
            }
            catch (ObjectDisposedException)
            {
                // CTS was disposed; expected during Dispose
            }
        });
    }

    /// <inheritdoc />
    public Task<string?> GetLatestFrameAsync(CancellationToken ct)
    {
        if (_disposed) return Task.FromResult<string?>(null);
        
        FrameData? frame;
        string? cached;
        lock (_lock)
        {
            frame = _latestFrame;
            // CJ-PARITY-2: reuse the cached base64 string while the latest frame
            // reference is unchanged; it is only re-encoded when a new frame arrives.
            cached = ReferenceEquals(frame, _cachedFrame) ? _cachedFrameB64 : null;
        }
        
        if (frame == null || frame.JpegBytes.Length == 0)
            return Task.FromResult<string?>(null);
        
        if (cached != null)
            return Task.FromResult<string?>(cached);
        
        var b64 = Convert.ToBase64String(frame.JpegBytes);
        lock (_lock)
        {
            // Only store the cache if the frame we encoded is still the latest,
            // so a frame arriving mid-encode cannot poison the cache.
            if (ReferenceEquals(_latestFrame, frame))
            {
                _cachedFrame = frame;
                _cachedFrameB64 = b64;
            }
        }
        return Task.FromResult<string?>(b64);
    }

    /// <inheritdoc />
    public Task<CloudJump.Brain.Planner.FrameMetadata?> GetFrameMetadataAsync(CancellationToken ct)
    {
        if (_disposed) return Task.FromResult<CloudJump.Brain.Planner.FrameMetadata?>(null);
        
        FrameData? frame;
        lock (_lock)
        {
            frame = _latestFrame;
        }
        
        if (frame == null)
            return Task.FromResult<CloudJump.Brain.Planner.FrameMetadata?>(null);
        
        var captureMeta = frame.Metadata;
        return Task.FromResult<CloudJump.Brain.Planner.FrameMetadata?>(new CloudJump.Brain.Planner.FrameMetadata
        {
            Width = frame.Width,
            Height = frame.Height,
            TimestampMs = ((DateTimeOffset)frame.Timestamp).ToUnixTimeMilliseconds(),
            ScaleFactor = (double)captureMeta.ScaleFactor
        });
    }

    /// <summary>
    /// Stops the frame consumer and releases resources. Must be called when the session ends.
    /// The borrowed CaptureService is NOT stopped or disposed — it is owned by SafetyComposition
    /// and reused across runs.
    /// </summary>
    /// <remarks>
    /// CJ-P3-7: Dispose is synchronous and CHEAP — it never blocks the caller
    /// (frequently the UI thread) for the up-to-1-second Wait the previous
    /// implementation used. It cancels the consumer, does a best-effort
    /// bounded wait of at most 50 ms that never throws, and attaches an
    /// observing continuation so a faulted consumer task is never left
    /// unobserved. The CTS is disposed by that continuation once the consumer
    /// has actually drained, avoiding ObjectDisposedException from a late
    /// token registration.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed via a prior path; nothing left to do.
            return;
        }

        var consumer = _consumerTask;
        if (consumer is null)
        {
            _cts.Dispose();
            return;
        }

        // CJ-P3-7: best-effort bounded wait (<= 50 ms), never throws. The
        // consumer loop usually exits promptly on cancellation; if it is slow
        // (e.g. blocked in a channel read), we do NOT stall the caller.
        try
        {
            consumer.Wait(50);
        }
        catch (AggregateException)
        {
            // Expected: the task may have thrown OperationCanceledException or ObjectDisposedException
        }
        catch (ObjectDisposedException)
        {
            // Task already finalized/cleared — nothing to observe.
        }

        // Observe any exception the task throws now or later (prevents an
        // unobserved faulted task), then dispose the CTS once the consumer
        // has fully drained.
        consumer.ContinueWith(
            t =>
            {
                _ = t.Exception; // observe
                try { _cts.Dispose(); } catch { /* best effort */ }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // NOTE: We do NOT call _captureService.Stop() or _captureService.Dispose().
        // The CaptureService is owned by SafetyComposition and shared across runs.
        // Stopping it would prevent restart (InvalidOperationException on subsequent Start()).
        // Disposing it would cause ObjectDisposedException on subsequent runs.
        // The capture loop runs continuously after first Start(); the bounded channel
        // drops frames when no consumer is attached (MaxQueuedFrames=4, DropOldest).
    }
}
