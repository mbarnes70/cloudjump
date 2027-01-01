using System.Threading.Channels;

namespace CloudJump.Safety;

/// <summary>
/// CJ-P1-1: decouples raw-input producers (low-level hook callbacks, which must
/// return within <c>LowLevelHooksTimeout</c> ≈ 1 s or Windows silently removes
/// the hook) from consumers (kill switch, takeover detection, subscriber code
/// that may be slow or blocking). Producers call <see cref="Post"/>, which is
/// guaranteed non-blocking (bounded channel, drops under backpressure); a
/// dedicated worker thread drains the queue and invokes the subscribers.
/// </summary>
/// <remarks>
/// <para>
/// Backpressure policy: the channel is bounded (4 096 events) with drop-oldest
/// semantics — a burst of input never blocks the hook thread, and the most
/// recent observations (which the kill switch and takeover detectors need) are
/// retained. Every dropped event increments <see cref="DroppedCount"/> so the
/// health of the pipeline stays observable.
/// </para>
/// <para>
/// Subscriber exceptions are contained here as well: a throwing handler can
/// kill the worker, which would silently drop every later event, so the loop
/// wraps each dispatch. A subscriber that merely <i>blocks</i> delays delivery
/// but can no longer unhook the emergency brake.
/// </para>
/// </remarks>
public sealed class InputEventPump : IDisposable
{
    private readonly Channel<RawInputEvent> _channel = Channel.CreateBounded<RawInputEvent>(
        new BoundedChannelOptions(4096)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    private readonly Thread _worker;
    private readonly CancellationTokenSource _cts = new();
    private long _dropped;

    /// <summary>Raised on the pump worker thread for every queued observation.</summary>
    public event Action<RawInputEvent>? Observed;

    /// <summary>Number of events dropped because the channel was full.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public InputEventPump()
    {
        _worker = new Thread(PumpLoop)
        {
            IsBackground = true,
            Name = "CloudJump.Safety.InputPump",
        };
        _worker.Start();
    }

    /// <summary>
    /// Enqueue an observation. Never blocks and never throws: if the bounded
    /// channel is full the oldest queued event is dropped to make room.
    /// Safe to call from the hook callback.
    /// </summary>
    public void Post(RawInputEvent e)
    {
        try
        {
            if (_channel.Writer.TryWrite(e)) return;
            // Full: shed the oldest queued event and retry once.
            if (_channel.Reader.TryRead(out _))
                Interlocked.Increment(ref _dropped);
            _channel.Writer.TryWrite(e);
        }
        catch
        {
            // Posting must never break the hook pipeline.
        }
    }

    private void PumpLoop()
    {
        try
        {
            foreach (RawInputEvent e in _channel.Reader.ReadAllAsync(_cts.Token).ToBlockingEnumerable())
            {
                try { Observed?.Invoke(e); }
                catch { /* a broken subscriber must not kill the pump */ }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch
        {
            // The pump dying is preferable to crashing the process; the
            // watchdog layer on the monitor handles hook liveness.
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _worker.Join(TimeSpan.FromSeconds(2)); }
        catch { /* ignore */ }
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }
}
