/// <summary>
/// Real screen-capture adapter: Windows.Graphics.Capture (WinRT) → D3D11 texture →
/// CPU staging readback → BGRA32 buffer → downscale ≤1920 → JPEG q75.
/// </summary>
/// <remarks>
/// Projections: the inbox Microsoft.Windows.SDK.NET / WinRT.Runtime projections that ship
/// with the net10.0-windows10.0.19041.0 TFM (no CsWinRT NuGet needed). The D3D11 COM
/// interop uses Vortice.Direct3D11 — hand-rolling ID3D11DeviceContext's ~90-slot vtable
/// is error-prone; a maintained SharpGen interop package is the minimal safe dependency.
/// </remarks>
namespace CloudJump.Capture;

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Threading.Tasks;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D11;
using Vortice.DXGI;
using WinRT;

public sealed class GraphicsCaptureFrameSource : IFrameSource, IAsyncDisposable
{
    /// <summary>
    /// Maximum frames buffered while a (slow or stalled) consumer drains.
    /// Bounded with DropOldest — "newest wins": when the buffer is full the OLDEST
    /// queued frame is dropped so the freshest screen state is retained. Screen
    /// content is a live feed; stale frames are less useful than current ones, and
    /// this policy guarantees the producer's TryWrite never blocks and memory stays
    /// bounded even if the reader stalls (P1-3 fix: was an unbounded channel).
    /// </summary>
    public const int MaxQueuedFrames = 4;

    private readonly Channel<FrameData> _channel = Channel.CreateBounded<FrameData>(
        new BoundedChannelOptions(MaxQueuedFrames)
        {
            FullMode = BoundedChannelFullMode.DropOldest, // newest wins; producer never blocks
            SingleReader = false,
            SingleWriter = true
        });
    private readonly IntPtr _hmonitor;
    private readonly int _maxWidth;
    private readonly ICapturePolicy? _policy;
    private readonly Func<CaptureSourceContext>? _sourceIdentityProvider;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11Texture2D? _staging;
    // Cached dimensions/format of the current _staging texture; the staging texture
    // is RECREATED (old one disposed) when an incoming frame's description differs —
    // e.g. after a monitor DPI/resolution change (P1-3 fix: was created once, then
    // CopyResource hit a size mismatch).
    private uint _stagingWidth;
    private uint _stagingHeight;
    private Vortice.DXGI.Format _stagingFormat;
    private Direct3D11CaptureFramePool? _framePool;
    // Size the frame pool was last created/recreated with; compared against each
    // incoming frame's ContentSize to detect a resolution/DPI change.
    private Windows.Graphics.SizeInt32 _framePoolSize;
    private GraphicsCaptureSession? _session;
    private GraphicsCaptureItem? _item;
    private long _sequence;
    private bool _completed;
    // WinRT wrapper around the D3D11 device, retained so the frame pool can be
    // Recreate()d when the captured content size changes (DPI/resolution change).
    private IDirect3DDevice? _direct3DDevice;
    // JPEG encoder lookup is a fixed system enumeration — cache it once instead of
    // enumerating every system codec on every frame (P2-5R fix: was per-frame).
    private static readonly Lazy<ImageCodecInfo?> _jpegCodec = new(FindJpegCodec);
    private readonly object _lock = new();

    /// <summary>WinRT activation interop for creating a capture item from an HMONITOR.</summary>
    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr hmon, ref Guid iid);
    }

    /// <summary>COM access to the D3D11 texture behind a WinRT IDirect3DSurface.</summary>
    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] ref Guid iid);
    }

    // IID_IGraphicsCaptureItem
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    // IID_ID3D11Texture2D
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    /// <summary>
    /// Creates a frame source with a capture exclusion policy.
    /// If <paramref name="sourceIdentityProvider"/> is supplied, it is consulted per frame
    /// BEFORE any readback/downscale/JPEG encode: refused frames are dropped and never
    /// encoded or emitted (DESIGN.md §6.1 / §9 enforcement point). The provider's
    /// identity is always attached to the emitted frame (attribution does not depend on
    /// policy configuration); without a provider the frame carries a Desktop-kind source.
    /// </summary>
    public GraphicsCaptureFrameSource(
        IntPtr hmonitor,
        int maxWidth = 1920,
        ICapturePolicy? policy = null,
        Func<CaptureSourceContext>? sourceIdentityProvider = null)
    {
        if (hmonitor == IntPtr.Zero)
        {
            throw new ArgumentException("Monitor handle must not be zero.", nameof(hmonitor));
        }

        _hmonitor = hmonitor;
        _maxWidth = maxWidth;
        _policy = policy;
        _sourceIdentityProvider = sourceIdentityProvider;
    }

    /// <summary>Starts the capture session. Throws on headless/unsupported sessions.</summary>
    public void Start()
    {
        if (!GraphicsCaptureSession.IsSupported())
        {
            throw new PlatformNotSupportedException(
                "Windows.Graphics.Capture is not supported on this session (headless or older OS).");
        }

        Vortice.Direct3D11.D3D11.D3D11CreateDevice(
            null,
            Vortice.Direct3D.DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[]
            {
                Vortice.Direct3D.FeatureLevel.Level_11_1,
                Vortice.Direct3D.FeatureLevel.Level_11_0,
                Vortice.Direct3D.FeatureLevel.Level_10_1,
                Vortice.Direct3D.FeatureLevel.Level_10_0
            },
            out _device!,
            out _context!).CheckError();

        // Wrap the D3D11 device as a WinRT IDirect3DDevice.
        using var dxgiDevice = _device!.QueryInterface<IDXGIDevice>();
        var hr2 = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectable);
        Marshal.ThrowExceptionForHR(hr2);
        IDirect3DDevice direct3DDevice;
        try
        {
            direct3DDevice = MarshalInspectable<object>.FromAbi(inspectable) is IDirect3DDevice d
                ? d
                : throw new InvalidOperationException("Failed to wrap D3D11 device as IDirect3DDevice.");
        }
        finally
        {
            Marshal.Release(inspectable);
        }

        // GraphicsCaptureItem for the monitor via IGraphicsCaptureItemInterop.
        var factory = WinRT.ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();
        var iid = IID_IGraphicsCaptureItem;
        var itemPtr = interop.CreateForMonitor(_hmonitor, ref iid);
        try
        {
            _item = GraphicsCaptureItem.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }

        _direct3DDevice = direct3DDevice;
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            direct3DDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            _item.Size);
        _framePool.FrameArrived += OnFrameArrived;
        _framePoolSize = _item.Size;
        _session = _framePool.CreateCaptureSession(_item);
        _session.StartCapture();
    }

    /// <inheritdoc />
    public IAsyncEnumerable<FrameData> GetFramesAsync() => _channel.Reader.ReadAllAsync();

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null)
            {
                return;
            }

            // Source identity: from the provider when one is supplied, otherwise a
            // Desktop-kind default (monitor capture has no per-window identity yet).
            // Attribution is attached to the emitted frame independent of policy config.
            var source = _sourceIdentityProvider != null
                ? _sourceIdentityProvider()
                : new CaptureSourceContext
                {
                    Kind = CaptureSourceKind.Desktop,
                    ProcessName = string.Empty,
                    WindowTitle = string.Empty,
                    WindowHandle = 0
                };

            // Enforcement point: consult the policy BEFORE readback/downscale/encode.
            if (!CapturePolicyGate.ShouldEmit(_policy, source))
            {
                return; // refused — drop before encode, never emitted
            }

            var frameData = ProcessFrame(frame, source);
            if (frameData != null && !_completed)
            {
                _channel.Writer.TryWrite(frameData);
            }
        }
        catch (Exception)
        {
            // Frame-processing failure (e.g. device lost) — skip this frame.
        }
    }

    private FrameData? ProcessFrame(Direct3D11CaptureFrame frame, CaptureSourceContext source)
    {
        // Retrieve the underlying D3D11 texture from the WinRT surface.
        // FIX P2-1 (CR-V2): the access RCW obtained via GetObjectForIUnknown is now
        // released per frame (FinalReleaseComObject in the finally below) — the original
        // leak was the unreleased RCW, not the acquisition path itself.
        var surfaceAbi = MarshalInterface<IDirect3DSurface>.FromManaged(frame.Surface);
        try
        {
            // WinRT capture surfaces do not QI directly to ID3D11Texture2D — the
            // documented path is IDirect3DDxgiInterfaceAccess.GetInterface. (Restored
            // after CR-V2 review: direct QI yields no frames on real capture surfaces.)
            var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(surfaceAbi);
            try
            {
                var iidTex = IID_ID3D11Texture2D;
                var texPtr = access.GetInterface(ref iidTex);
                using var tex = new ID3D11Texture2D(texPtr);

                var desc = tex.Description;
                int width = (int)desc.Width;
                int height = (int)desc.Height;

                lock (_lock)
                {
                    // Ensure a matching CPU-readable staging texture. Recreate it when the
                    // incoming frame's dimensions/format differ from the cached staging
                    // description (monitor DPI / resolution change), disposing the old one.
                    if (_staging == null
                        || _stagingWidth != desc.Width
                        || _stagingHeight != desc.Height
                        || _stagingFormat != desc.Format)
                    {
                        _staging?.Dispose();
                        _staging = _device!.CreateTexture2D(new Texture2DDescription
                        {
                            Width = desc.Width,
                            Height = desc.Height,
                            MipLevels = 1,
                            ArraySize = 1,
                            Format = desc.Format,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging,
                            BindFlags = BindFlags.None,
                            CPUAccessFlags = CpuAccessFlags.Read,
                            MiscFlags = ResourceOptionFlags.None
                        });
                        _stagingWidth = desc.Width;
                        _stagingHeight = desc.Height;
                        _stagingFormat = desc.Format;
                    }

                    // Keep the frame pool's buffer size in sync with the captured
                    // content size (monitor DPI/resolution change). Without Recreate
                    // the pool keeps delivering frames at the stale initial size
                    // (P2-5R fix: the pool was created once in Start()). Same _lock
                    // discipline as the staging recreate; Recreate() keeps the
                    // existing session and FrameArrived subscription intact. Skipped
                    // after completion so a late frame never touches a disposed pool.
                    var contentSize = frame.ContentSize;
                    if (_framePool != null && !_completed
                        && (_framePoolSize.Width != contentSize.Width
                            || _framePoolSize.Height != contentSize.Height))
                    {
                        _framePool.Recreate(
                            _direct3DDevice!,
                            DirectXPixelFormat.B8G8R8A8UIntNormalized,
                            2,
                            contentSize);
                        _framePoolSize = contentSize;
                    }

                    _context!.CopyResource(_staging!, tex);

                    var mapped = _context!.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    var pixels = new byte[width * height * 4];
                    try
                    {
                        int srcRowPitch = (int)mapped.RowPitch;
                        unsafe
                        {
                            byte* src = (byte*)mapped.DataPointer;
                            fixed (byte* dst = pixels)
                            {
                                for (int y = 0; y < height; y++)
                                {
                                    Buffer.MemoryCopy(src + (long)y * srcRowPitch, dst + (long)y * width * 4, width * 4, width * 4);
                                }
                            }
                        }
                    }
                    finally
                    {
                        _context.Unmap(_staging!, 0);
                    }

                    return BuildFrameData(pixels, width, height, source);
                }
            }
            finally
            {
                // FIX P2-1 (CR-V2): release the per-frame access RCW — GetObjectForIUnknown
                // creates a new one each frame and nothing else released it.
                Marshal.FinalReleaseComObject(access);
            }
        }
        finally
        {
            Marshal.Release(surfaceAbi);
        }
    }

    private FrameData BuildFrameData(byte[] pixels, int width, int height, CaptureSourceContext source)
    {
        // Downscale to ≤1920 wide, preserving aspect ratio.
        var (downW, downH) = CaptureService.DownscaleDimensions(width, height, _maxWidth);
        byte[] downPixels = pixels;
        byte[] jpeg;

        if (downW != width || downH != height)
        {
            unsafe
            {
                fixed (byte* p = pixels)
                {
                    using var bmp = new Bitmap(width, height, width * 4, PixelFormat.Format32bppArgb, (IntPtr)p);
                    using var downBmp = new Bitmap(downW, downH, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(downBmp))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(bmp, 0, 0, downW, downH);
                    }

                    jpeg = EncodeJpeg(downBmp);

                    var rect = new Rectangle(0, 0, downW, downH);
                    var bmpData = downBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        downPixels = new byte[Math.Abs(bmpData.Stride) * downH];
                        Marshal.Copy(bmpData.Scan0, downPixels, 0, downPixels.Length);
                    }
                    finally
                    {
                        downBmp.UnlockBits(bmpData);
                    }
                }
            }
        }
        else
        {
            unsafe
            {
                fixed (byte* p = pixels)
                {
                    using var bmp = new Bitmap(width, height, width * 4, PixelFormat.Format32bppArgb, (IntPtr)p);
                    jpeg = EncodeJpeg(bmp);
                }
            }
        }

        var metadata = MonitorMetadata.ForMonitor(_hmonitor, downW, downH);
        return new FrameData
        {
            Pixels = downPixels,
            JpegBytes = jpeg,
            Metadata = metadata,
            Timestamp = DateTime.UtcNow,
            Width = downW,
            Height = downH,
            Sequence = (ulong)Interlocked.Increment(ref _sequence) - 1,
            Source = source
        };
    }

    /// <summary>
    /// Locates the system JPEG encoder once (the enumeration is a fixed system
    /// listing; re-running it per frame was pure overhead — P2-5R fix). Null when
    /// no JPEG codec is installed; EncodeJpeg falls back to ImageFormat.Jpeg then.
    /// </summary>
    private static ImageCodecInfo? FindJpegCodec()
    {
        var encoders = ImageCodecInfo.GetImageEncoders();
        return Array.Find(encoders, e => e.MimeType == "image/jpeg");
    }

    private static byte[] EncodeJpeg(Bitmap bmp)
    {
        var jpegCodec = _jpegCodec.Value;
        using var ms = new MemoryStream();
        if (jpegCodec != null)
        {
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, 75L);
            bmp.Save(ms, jpegCodec, encParams);
        }
        else
        {
            bmp.Save(ms, ImageFormat.Jpeg);
        }

        return ms.ToArray();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        if (_framePool != null)
        {
            _framePool.FrameArrived -= OnFrameArrived;
        }

        _session?.Dispose();
        _framePool?.Dispose();
        _framePool = null;
        _item = null;
        _direct3DDevice = null;
        lock (_lock)
        {
            _staging?.Dispose();
            _staging = null;
        }

        _context?.Dispose();
        _device?.Dispose();
        _channel.Writer.TryComplete();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
}