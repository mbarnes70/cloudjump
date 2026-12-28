using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;

namespace CloudJump.App.Overlay;

/// <summary>
/// High-level overlay state (DESIGN.md §6.10 "companion overlay"):
/// Hidden → Thinking (planning turn) → Acting (executing tool call) → back, plus
/// Error / Done for end-of-turn flashes.
/// </summary>
public enum OverlayAgentState
{
    Hidden,
    Thinking,
    Acting,
    Error,
    Done,
}

/// <summary>
/// CJ-PARITY-1: Session state snapshot for overlay annotation (Skydive parity).
/// Shows detailed session info on screen: turn number, mode, and phase.
/// </summary>
public sealed class OverlaySessionState
{
    public int TurnNumber { get; init; }
    public string Mode { get; init; } = "";
    public string Phase { get; init; } = "";
    
    /// <summary>Formats the session state as a compact display string.</summary>
    public string ToDisplayString()
    {
        var parts = new List<string>(3);
        if (TurnNumber > 0) parts.Add($"turn {TurnNumber}");
        if (!string.IsNullOrEmpty(Mode)) parts.Add(Mode);
        if (!string.IsNullOrEmpty(Phase)) parts.Add(Phase);
        return parts.Count == 0 ? "" : string.Join(" · ", parts);
    }
}

/// <summary>
/// CJ-PARITY-1: Risk pill data for overlay display (Skydive parity).
/// Shows active confirmation requests directly on the overlay screen.
/// </summary>
public sealed class OverlayRiskPill
{
    public string Title { get; init; } = "";
    public string? Reason { get; init; }
    public string ActionLabel { get; init; } = "Run";
    public int? SecondsRemaining { get; init; }
    public bool IsConfirmable { get; init; }
}

/// <summary>
/// Frameless, always-on-top, fully click-through screen overlay (DESIGN.md §6.10).
///
/// Implementation notes — why a native layered window and not a XAML Window:
///  - <c>WS_EX_TRANSPARENT | WS_EX_LAYERED</c> on a popup HWND gives true per-pixel
///    transparency AND guarantees the window never receives input and never takes
///    focus. A WinUI 3 <c>Window</c> cannot be made per-pixel transparent, and its
///    XAML island takes focus on click even with WS_EX_TRANSPARENT. We pair
///    <c>WS_EX_NOACTIVATE</c> with <c>SW_SHOWNOACTIVATE</c> / <c>SWP_NOACTIVATE</c>
///    so the overlay can never steal focus from the app the agent is driving.
///  - Everything is drawn in PHYSICAL screen pixels (the process is per-monitor
///    DPI aware v2 via app.manifest, and CloudJump.Uia reports element bounding
///    rectangles in physical pixels — UiaTypes.cs). Nothing here converts through
///    DIPs, so highlight placement is exact at 100 % / 150 % / 200 % scaling and
///    on multi-monitor mixed-DPI desktops. Only the *drawn* label text size is
///    scaled (by the DPI of the monitor the element is on) so it stays readable.
///  - The window lives on its own dedicated thread with a classic message pump;
///    public methods marshal onto it via a posted WM_INVOKE, so callers may be on
///    the WinUI UI thread or a background session thread.
///  - Confirmation prompts: <see cref="ShowNotice"/> exists only as a fallback
///    surface per §6.10. The ConfirmationPillPresenter (P2-6) remains the
///    authoritative confirmation UI; MainWindow deliberately does NOT route
///    confirmation requests here, so the two surfaces can never duplicate.
/// </summary>
public sealed class ScreenOverlayWindow : IDisposable
{
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsPopup = unchecked((int)0x80000000);
    private const int SwShowNoActivate = 8;
    private const int SwpNoActivate = 0x0010;
    private const int SwpNoSize = 0x0001;
    private const int SwpNoMove = 0x0002;
    private const int WmInvoke = 0x8000 /* WM_APP */ + 1;
    private const int WmRepaintTick = 0x8000 + 2;
    private const int WmTimer = 0x0113; // CJ-CR-2: SetTimerW posts WM_TIMER, not a custom tick
    private const int WmDisplayChange = 0x007E;
    private const int RepaintTimerId = 1;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private readonly Thread _thread;
    private readonly ConcurrentQueue<Action> _invokeQueue = new();
    private readonly ManualResetEventSlim _ready = new(false);

    private volatile IntPtr _hwnd;
    private uint _classAtom;
    private bool _visible;
    private OverlayAgentState _state = OverlayAgentState.Hidden;
    private string _highlightRef = "";
    private Rectangle _highlightBounds;      // physical screen px
    private string _notice = "";
    private OverlaySessionState _sessionState = new();
    private OverlayRiskPill? _activeRiskPill;
    private IReadOnlyList<OverlayAnnotation> _annotations = Array.Empty<OverlayAnnotation>(); // CJ-PARITY-1
    private Rectangle _virtualBounds;        // physical screen px
    private bool _disposed;

    private static ScreenOverlayWindow? _instance;
    private static readonly object InstanceLock = new();

    /// <summary>
    /// Process-wide singleton: one overlay window per process, created lazily on
    /// first use, torn down with the app.
    /// </summary>
    public static ScreenOverlayWindow GetOrCreate()
    {
        lock (InstanceLock)
        {
            if (_instance is { } existing && !existing._disposed)
                return existing;
            var overlay = new ScreenOverlayWindow();
            _instance = overlay;
            return overlay;
        }
    }

    private ScreenOverlayWindow()
    {
        _thread = new Thread(RunMessageLoop)
        {
            Name = "CloudJump.ScreenOverlay",
            IsBackground = true,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    // === Public API (any thread) ===

    /// <summary>Shows the overlay and sets the agent state indicator.</summary>
    public void SetState(OverlayAgentState state)
        => Invoke(() =>
        {
            _state = state;
            _visible = state != OverlayAgentState.Hidden;
            ApplyVisibilityAndRepaint();
        });

    /// <summary>
    /// CJ-PARITY-1: Updates the session state display on the overlay.
    /// Shows turn number, mode, and phase for Skydive parity.
    /// </summary>
    public void SetSessionState(OverlaySessionState sessionState)
        => Invoke(() =>
        {
            _sessionState = sessionState ?? new OverlaySessionState();
            ApplyVisibilityAndRepaint();
        });

    /// <summary>
    /// CJ-PARITY-1: Shows a risk confirmation pill on the overlay.
    /// Used when the agent needs user confirmation for risky actions.
    /// </summary>
    public void ShowRiskPill(OverlayRiskPill? pill)
        => Invoke(() =>
        {
            _activeRiskPill = pill;
            _visible = true;
            ApplyVisibilityAndRepaint();
        });

    /// <summary>
    /// CJ-PARITY-1: Clears the active risk pill from the overlay.
    /// </summary>
    public void ClearRiskPill()
        => Invoke(() =>
        {
            _activeRiskPill = null;
            Repaint();
        });

    /// <summary>
    /// Shows (or moves) the highlight rectangle over the #N UIA element the agent
    /// is about to act on. <paramref name="physicalBounds"/> is the element
    /// bounding rectangle from CloudJump.Uia (physical screen pixels, origin at
    /// the primary monitor's top-left — i.e. raw GetWindowRect-style coords).
    /// </summary>
    public void ShowElementHighlight(string elementRef, Rectangle physicalBounds)
        => Invoke(() =>
        {
            _highlightRef = elementRef;
            _highlightBounds = physicalBounds;
            if (_state == OverlayAgentState.Hidden) _state = OverlayAgentState.Acting;
            _visible = true;
            ApplyVisibilityAndRepaint();
        });

    /// <summary>Clears the element highlight (state indicator stays).</summary>
    public void ClearHighlight()
        => Invoke(() =>
        {
            _highlightRef = "";
            _highlightBounds = Rectangle.Empty;
            Repaint();
        });

    /// <summary>
    /// CJ-PARITY-1: Shows overlay annotations (callouts, step badges, narration bubbles).
    /// Replaces any existing annotations. Annotations are rendered anchored to their
    /// element rectangles in physical screen pixels, with text scaled by DPI.
    /// </summary>
    public void ShowAnnotations(IReadOnlyList<OverlayAnnotation> annotations)
        => Invoke(() =>
        {
            _annotations = annotations ?? Array.Empty<OverlayAnnotation>();
            _visible = _annotations.Count > 0 || _visible;
            ApplyVisibilityAndRepaint();
        });

    /// <summary>
    /// CJ-PARITY-1: Clears all overlay annotations.
    /// </summary>
    public void ClearAnnotations()
        => Invoke(() =>
        {
            _annotations = Array.Empty<OverlayAnnotation>();
            Repaint();
        });

    /// <summary>
    /// Fallback prompt surface (§6.10). The confirmation pill presenter is the
    /// primary confirmation UI — callers should use ShowNotice only when the
    /// main window cannot render (e.g. minimized to tray).
    /// </summary>
    public void ShowNotice(string text)
        => Invoke(() =>
        {
            _notice = text ?? "";
            _visible = true;
            ApplyVisibilityAndRepaint();
        });

    /// <summary>Clears the fallback notice surface.</summary>
    public void ClearNotice()
        => Invoke(() =>
        {
            _notice = "";
            Repaint();
        });

    /// <summary>Hides the overlay entirely (session stop/kill).</summary>
    public void Hide()
        => Invoke(() =>
        {
            _visible = false;
            _state = OverlayAgentState.Hidden;
            _highlightRef = "";
            _highlightBounds = Rectangle.Empty;
            _notice = "";
            _sessionState = new OverlaySessionState();
            _activeRiskPill = null;
            _annotations = Array.Empty<OverlayAnnotation>(); // CJ-PARITY-1
            ApplyVisibilityAndRepaint();
        });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Invoke(() =>
        {
            if (_hwnd != IntPtr.Zero)
                PostMessageW(_hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        });
        _thread.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
    }

    private void Invoke(Action action)
    {
        if (_disposed) return;
        var hwnd = _hwnd;
        if (hwnd == IntPtr.Zero)
        {
            // Window not created yet (constructor race): the queue is drained by
            // the message loop once the window exists, so enqueue anyway.
            _invokeQueue.Enqueue(action);
            return;
        }
        _invokeQueue.Enqueue(action);
        PostMessageW(hwnd, WmInvoke, IntPtr.Zero, IntPtr.Zero);
    }

    // === Overlay thread ===

    private void RunMessageLoop()
    {
        _virtualBounds = new Rectangle(
            GetSystemMetrics(SmXVirtualScreen),
            GetSystemMetrics(SmYVirtualScreen),
            GetSystemMetrics(SmCxVirtualScreen),
            GetSystemMetrics(SmCyVirtualScreen));

        _classAtom = RegisterWindowClass();
        // Popup, no frame, all the "never in your way" extended styles up front.
        _hwnd = CreateWindowExW(
            WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate,
            "CloudJumpScreenOverlay",
            "CloudJump Overlay",
            WsPopup,
            _virtualBounds.X, _virtualBounds.Y,
            Math.Max(1, _virtualBounds.Width), Math.Max(1, _virtualBounds.Height),
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            Diag?.Invoke($"CreateWindowExW failed err={Marshal.GetLastWin32Error()}");
            _ready.Set();
            return;
        }
        Diag?.Invoke($"hwnd created vbounds={_virtualBounds}");

        // Layered window content comes from UpdateLayeredWindow (per-pixel alpha).
        // Start transparent (empty update) so nothing shows until a state is set.
        UpdateLayeredEmpty();
        ApplyVisibilityAndRepaint();
        _ready.Set();

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WmInvoke)
            {
                while (_invokeQueue.TryDequeue(out var action))
                {
                    try { action(); }
                    catch (Exception) { /* overlay must never crash the app */ }
                }
                continue;
            }
            if (msg.message == WmRepaintTick)
            {
                KillRepaintTimer();
                if (_visible) Repaint(); // pulse frame
                continue;
            }
            if (msg.message == WmTimer)
            {
                // CJ-CR-2: the pulse timer (SetTimerW id=1, 400ms) delivers
                // WM_TIMER — previously this fell through to DefWindowProc and
                // was silently dropped, so the pulse never fired.
                HandleRepaintTimer();
                continue;
            }
            switch (msg.message)
            {
                case WmDisplayChange /* WM_DISPLAYCHANGE */:
                    HandleDisplayChange();
                    continue;
                case 0x0007 /* WM_ACTIVATE */:
                case 0x0021 /* WM_MOUSEACTIVATE */:
                    // Belt-and-braces: refuse activation even if something asks.
                    continue;
                case 0x0002 /* WM_DESTROY */:
                    PostQuitMessage(0);
                    continue;
            }
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        DisposePaintSurface(); // CJ-CR-2: free the persistent DIB/bitmap at teardown
        if (_classAtom != 0)
            UnregisterClassW(_classAtom, GetModuleHandleW(null));
        _hwnd = IntPtr.Zero;
    }

    private void ApplyVisibilityAndRepaint()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_visible)
        {
            ShowWindowW(_hwnd, SwShowNoActivate);
            Diag?.Invoke($"show: hwnd visible");
            // Re-assert topmost without activation (display changes can reset it).
            SetWindowPosW(_hwnd, HwndTopmost, 0, 0, 0, 0,
                SwpNoActivate | SwpNoSize | SwpNoMove);
            Repaint();
            StartRepaintTimer();
        }
        else
        {
            KillRepaintTimer();
            ShowWindowW(_hwnd, 0 /* SW_HIDE */);
        }
    }

    private void StartRepaintTimer()
    {
        if (_hwnd != IntPtr.Zero)
            SetTimerW(_hwnd, RepaintTimerId, 400, IntPtr.Zero); // gentle pulse, not a FPS race
    }

    private void KillRepaintTimer() => KillTimerW(_hwnd, RepaintTimerId);

    // === Drawing (overlay thread only) ===

    private void UpdateLayeredEmpty()
    {
        if (_hwnd == IntPtr.Zero) return;
        var screenDc = GetDC(IntPtr.Zero);
        var size = new SIZE { cx = _virtualBounds.Width, cy = _virtualBounds.Height };
        var pptDst = new POINT { X = _virtualBounds.X, Y = _virtualBounds.Y };
        var pt = default(POINT);
        var blend = Blend();
        var ok = UpdateLayeredWindowW(_hwnd, screenDc, ref pptDst, ref size,
            IntPtr.Zero, ref pt, 0, ref blend, UlwAlpha);
        ReleaseDcW(IntPtr.Zero, screenDc);
        if (!ok)
            Diag?.Invoke($"ULW empty failed err={Marshal.GetLastWin32Error()}");
    }

    private void Repaint()
        {
            if (_hwnd == IntPtr.Zero || _virtualBounds.Width <= 0) { Diag?.Invoke("repaint skip: no hwnd"); return; }
            if (!_visible && _notice.Length == 0 && _highlightBounds.IsEmpty) { Diag?.Invoke($"repaint skip: hidden vis={_visible} notice='{_notice}' hl={_highlightBounds}"); return; }

            int w = _virtualBounds.Width, h = _virtualBounds.Height;
            Diag?.Invoke($"repaint: vis={_visible} state={_state} hl='{_highlightRef}' {(_highlightBounds.IsEmpty?"none":_highlightBounds.ToString())} notice='{_notice}'");

            // CJ-CR-2: reuse one persistent paint surface + DIB section across
            // repaints (only reallocated on WM_DISPLAYCHANGE / size change), so
            // each frame no longer allocates and copies a fresh 32–130 MB bitmap.
            EnsurePaintSurface(w, h);
            if (_paintSurface is not { } bmp || _dibSection == IntPtr.Zero || _dibBits == IntPtr.Zero)
                return;

            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                // CJ-CR-2: the bitmap's local origin is (0,0), but every overlay
                // surface draws in PHYSICAL screen coordinates. The virtual
                // desktop's origin is negative whenever a monitor sits left of /
                // above the primary — translate so geometry lands where the user's
                // monitors actually are instead of shifted / off-bitmap.
                g.TranslateTransform(-_virtualBounds.X, -_virtualBounds.Y);
                g.Clear(Color.Transparent); // persistent surface: must reset each frame

                if (!_highlightBounds.IsEmpty && _highlightRef.Length > 0)
                    DrawHighlight(g, _highlightBounds, _highlightRef);

                if (_notice.Length > 0)
                    DrawNotice(g, _notice);

                // CJ-PARITY-1: Draw annotations (callouts, step badges, narration bubbles)
                foreach (var ann in _annotations)
                    DrawAnnotation(g, ann);

                if (_state != OverlayAgentState.Hidden)
                    DrawStateIndicator(g);
            }

            var screenDc = GetDC(IntPtr.Zero);
            var blend = Blend();
            // GDI+ Bitmap.GetHbitmap() does NOT preserve per-pixel alpha (classic
            // layered-window pitfall: the HBITMAP comes back with alpha=0 and ULW
            // renders everything fully transparent). Instead, copy the raw
            // premultiplied ARGB bytes into the persistent top-down DIB
            // section, which ULW consumes correctly with AC_SRC_ALPHA.
            var data = bmp.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = Math.Max(w * 4, Math.Abs(data.Stride));
                int srcRowBytes = Math.Abs(data.Stride);
                if (srcRowBytes == rowBytes)
                {
                    // 32bpp has no padding: one block copy instead of per-row.
                    RtlMoveMemory(_dibBits, data.Scan0, (nuint)(rowBytes * h));
                }
                else
                {
                    for (int y = 0; y < h; y++)
                        RtlMoveMemory(IntPtr.Add(_dibBits, y * rowBytes),
                            IntPtr.Add(data.Scan0, y * srcRowBytes), (nuint)rowBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            try
            {
                var size = new SIZE { cx = w, cy = h };
                var pptDst = new POINT { X = _virtualBounds.X, Y = _virtualBounds.Y };
                var ptSrc = default(POINT);
                // Failure is tolerated: the pulse timer repaints within 400 ms.
                var ok = UpdateLayeredWindowW(_hwnd, screenDc, ref pptDst, ref size,
                    _memDc, ref ptSrc, 0, ref blend, UlwAlpha);
                Diag?.Invoke($"ULW result={ok} err={Marshal.GetLastWin32Error()} w={w} h={h} dib={_dibSection}");
            }
            finally
            {
                ReleaseDcW(IntPtr.Zero, screenDc);
            }
        }

    /// <summary>
    /// CJ-CR-2: WM_TIMER (id=<see cref="RepaintTimerId"/>, 400 ms pulse) body,
    /// dispatched from the message loop. Internal + test-visible so the pulse
    /// code path is unit-testable without a live window pump.
    /// </summary>
    internal void HandleRepaintTimer()
    {
        if (_visible) Repaint(); // pulse frame
    }

    /// <summary>
    /// CJ-CR-2: WM_DISPLAYCHANGE — monitors were added/removed/resolution changed.
    /// Re-query the virtual desktop, resize the window and drop the persistent
    /// paint surface so the next repaint reallocates at the new geometry.
    /// </summary>
    private void HandleDisplayChange()
    {
        if (_hwnd == IntPtr.Zero) return;
        var old = _virtualBounds;
        _virtualBounds = new Rectangle(
            GetSystemMetrics(SmXVirtualScreen),
            GetSystemMetrics(SmYVirtualScreen),
            GetSystemMetrics(SmCxVirtualScreen),
            GetSystemMetrics(SmCyVirtualScreen));
        if (old == _virtualBounds) return;
        Diag?.Invoke($"displaychange: vbounds {old} -> {_virtualBounds}");
        SetWindowPosW(_hwnd, HwndTopmost, _virtualBounds.X, _virtualBounds.Y,
            Math.Max(1, _virtualBounds.Width), Math.Max(1, _virtualBounds.Height),
            SwpNoActivate);
        DisposePaintSurface();
        if (_visible) ApplyVisibilityAndRepaint();
        else UpdateLayeredEmpty();
    }

    // === Persistent paint surface (CJ-CR-2) ===

    private Bitmap? _paintSurface;   // persistent per-size canvas (32bppPArgb)
    private IntPtr _memDc;           // compatible DC with _dibSection selected
    private IntPtr _dibSection;      // persistent top-down DIB section HBITMAP
    private IntPtr _dibBits;         // pointer into the DIB's pixel memory
    private int _surfaceW = -1, _surfaceH = -1;

    /// <summary>Test-only seam (InternalsVisibleTo CloudJump.App.Tests).</summary>
    internal int SurfaceAllocationCountForTests => _surfaceAllocations;
    private int _surfaceAllocations;

    /// <summary>Test-only seam: the live paint canvas (null before first repaint).</summary>
    internal Bitmap? PaintSurfaceForTests => _paintSurface;

    /// <summary>Test-only seam (CJ-PARITY-1): annotations currently on the overlay.</summary>
    internal IReadOnlyList<OverlayAnnotation> AnnotationsForTests => _annotations;

    private void EnsurePaintSurface(int w, int h)
    {
        if (_paintSurface is not null && _surfaceW == w && _surfaceH == h && _dibSection != IntPtr.Zero)
            return;
        DisposePaintSurface();
        _paintSurface = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var screenDc = GetDC(IntPtr.Zero);
        try
        {
            _memDc = CreateCompatibleDCW(screenDc);
            var bmi = NewDibInfo(w, h);
            _dibSection = CreateDIBSectionW(screenDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (_dibSection == IntPtr.Zero || bits == IntPtr.Zero)
            {
                Diag?.Invoke($"CreateDIBSection failed err={Marshal.GetLastWin32Error()}");
                _dibBits = IntPtr.Zero;
            }
            else
            {
                _dibBits = bits;
                // Keep the DIB selected for the surface's lifetime; ULW reads it.
                SelectObjectW(_memDc, _dibSection);
            }
        }
        finally
        {
            ReleaseDcW(IntPtr.Zero, screenDc);
        }
        _surfaceW = w;
        _surfaceH = h;
        _surfaceAllocations++;
    }

    private static BITMAPINFO NewDibInfo(int w, int h)
    {
        var bmi = new BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = w;
        bmi.bmiHeader.biHeight = -h; // negative = top-down rows
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = 0; // BI_RGB
        return bmi;
    }

    private void DisposePaintSurface()
    {
        if (_dibSection != IntPtr.Zero) { DeleteObjectW(_dibSection); _dibSection = IntPtr.Zero; }
        _dibBits = IntPtr.Zero;
        if (_memDc != IntPtr.Zero) { DeleteDCW(_memDc); _memDc = IntPtr.Zero; }
        _paintSurface?.Dispose();
        _paintSurface = null;
        _surfaceW = -1;
        _surfaceH = -1;
    }

    private static BLENDFUNCTION Blend() => new()
    {
        BlendOp = 0 /* AC_SRC_OVER */,
        BlendFlags = 0,
        SourceConstantAlpha = 255,
        AlphaFormat = 1 /* AC_SRC_ALPHA */,
    };

    /// <summary>
    /// Draws the highlight frame + label pill. All geometry in physical pixels;
    /// text size scaled by the DPI of the monitor under the element so the label
    /// stays readable at 150 %/200 % without ever moving the rectangle.
    /// </summary>
    private void DrawHighlight(Graphics g, Rectangle r, string elementRef)
    {
        // Pulse: breathing stroke width between 3 and 6 physical px.
        double phase = (DateTime.UtcNow.Millisecond / 1000.0 + (DateTime.UtcNow.Second % 2));
        float pulse = (float)(0.5 + 0.5 * Math.Sin(phase * Math.PI));
        float stroke = 3f + 3f * pulse;

        using var pen = new Pen(Color.FromArgb(230, 0, 174, 255), stroke);
        pen.Alignment = PenAlignment.Inset;
        g.DrawRectangle(pen, r);

        // Label pill anchored to the top-left of the rect, flipping below if at
        // the top edge of the virtual screen.
        float dpi = DpiForPoint(r.Location);
        float fontSize = 13f * dpi / 96f;
        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        string label = $"{elementRef} — target";
        var textSize = g.MeasureString(label, font);
        float pad = 6f * dpi / 96f;
        var pillRect = new RectangleF(r.Left, r.Top - textSize.Height - 2 * pad,
            textSize.Width + 2 * pad, textSize.Height + pad);
        if (pillRect.Top < _virtualBounds.Top + 2)
            pillRect.Y = r.Bottom + pad;

        using (var pillBrush = new SolidBrush(Color.FromArgb(210, 16, 16, 16)))
        using (var textBrush = new SolidBrush(Color.FromArgb(255, 0, 174, 255)))
        {
            g.FillRectangle(pillBrush, pillRect);
            g.DrawRectangle(pen, Rectangle.Round(pillRect));
            g.DrawString(label, font, textBrush,
                pillRect.X + pad, pillRect.Y + pad / 2);
        }
    }

    /// <summary>Small state pill (top-center of the primary monitor).</summary>
    private void DrawStateIndicator(Graphics g)
    {
        var (text, color) = _state switch
        {
            OverlayAgentState.Thinking => ("CloudJump: thinking…", Color.FromArgb(255, 255, 193, 7)),
            OverlayAgentState.Acting => ("CloudJump: acting…", Color.FromArgb(255, 0, 174, 255)),
            OverlayAgentState.Error => ("CloudJump: error", Color.FromArgb(255, 255, 82, 82)),
            OverlayAgentState.Done => ("CloudJump: done", Color.FromArgb(255, 105, 240, 174)),
            _ => ("", Color.Gray),
        };
        if (text.Length == 0) return;

        int cx = _virtualBounds.X + _virtualBounds.Width / 2;
        var origin = new Point(cx, _virtualBounds.Y + 8);
        float dpi = DpiForPoint(origin);
        float fontSize = 13f * dpi / 96f;
        using var font = new Font("Segoe UI", fontSize, FontStyle.Regular, GraphicsUnit.Pixel);
        var textSize = g.MeasureString(text, font);

        // Breathing dot + text, top-center.
        float pad = 8f * dpi / 96f;
        var pillRect = new RectangleF(cx - (textSize.Width + 3 * pad) / 2,
            origin.Y, textSize.Width + 3 * pad, textSize.Height + pad);
        using (var pillBrush = new SolidBrush(Color.FromArgb(200, 16, 16, 16)))
        using (var textBrush = new SolidBrush(Color.White))
        {
            g.FillRectangle(pillBrush, pillRect);

            double t = DateTime.UtcNow.TimeOfDay.TotalMilliseconds / 700.0;
            float dotAlpha = (float)(160 + 90 * Math.Sin(t * Math.PI));
            using var dotBrush = new SolidBrush(Color.FromArgb((int)dotAlpha, color));
            float dotSize = 9f * dpi / 96f;
            g.FillEllipse(dotBrush, pillRect.X + pad, pillRect.Y + (pillRect.Height - dotSize) / 2, dotSize, dotSize);
            g.DrawString(text, font, textBrush, pillRect.X + 2 * pad, pillRect.Y + pad / 2);
        }
    }

    /// <summary>Fallback notice pill, bottom-center of the primary monitor.</summary>
    private void DrawNotice(Graphics g, string text)
    {
        var origin = new Point(_virtualBounds.X + _virtualBounds.Width / 2,
            _virtualBounds.Bottom - 64);
        float dpi = DpiForPoint(origin);
        float fontSize = 13f * dpi / 96f;
        using var font = new Font("Segoe UI", fontSize, FontStyle.Regular, GraphicsUnit.Pixel);
        var textSize = g.MeasureString(text, font);
        float pad = 10f * dpi / 96f;
        var pillRect = new RectangleF(origin.X - (textSize.Width + 2 * pad) / 2,
            origin.Y, textSize.Width + 2 * pad, textSize.Height + pad);
        using (var pillBrush = new SolidBrush(Color.FromArgb(220, 32, 32, 32)))
        using (var textBrush = new SolidBrush(Color.White))
        {
            g.FillRectangle(pillBrush, pillRect);
            g.DrawString(text, font, textBrush, pillRect.X + pad, pillRect.Y + pad / 2);
        }
    }

    /// <summary>
    /// CJ-PARITY-1: Draws one overlay annotation (callout, step badge, or
    /// narration bubble) anchored to its element rectangle. Geometry in physical
    /// pixels; text sized by the DPI of the monitor under the anchor.
    /// </summary>
    private void DrawAnnotation(Graphics g, OverlayAnnotation ann)
    {
        if (ann is null || string.IsNullOrEmpty(ann.Text))
            return;
        var r = ann.AnchorRect;
        if (r.IsEmpty)
            return;

        float dpi = DpiForPoint(r.Location);
        float scale = dpi / 96f;
        float pad = 6f * scale;

        if (ann.Mode == OverlayAnnotationMode.StepBadge)
        {
            // Numbered badge: circle at the anchor's top-left corner.
            float d = 22f * scale;
            float cx = r.Left - d / 2f;
            float cy = r.Top - d / 2f;
            if (cx < _virtualBounds.Left + 2) cx = r.Left + 2;
            if (cy < _virtualBounds.Top + 2) cy = r.Top + 2;

            using var fill = new SolidBrush(Color.FromArgb(235, 0, 174, 255));
            g.FillEllipse(fill, cx, cy, d, d);
            using var font = new Font("Segoe UI", 12f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            var ts = g.MeasureString(ann.Text, font);
            using var textBrush = new SolidBrush(Color.White);
            g.DrawString(ann.Text, font, textBrush,
                cx + (d - ts.Width) / 2f, cy + (d - ts.Height) / 2f);
            return;
        }

        // Callout / narration: pill bubble anchored near the rect. Narration
        // prefers the right of the anchor; callout sits above it (flipping
        // below when clipped at the top of the virtual screen).
        float fontSize = 13f * scale;
        using var annFont = new Font("Segoe UI", fontSize, FontStyle.Regular, GraphicsUnit.Pixel);
        var textSize = g.MeasureString(ann.Text, annFont);
        var pillRect = new RectangleF(
            ann.Mode == OverlayAnnotationMode.Narration
                ? r.Right + pad
                : r.Left,
            ann.Mode == OverlayAnnotationMode.Narration
                ? r.Top
                : r.Top - textSize.Height - 2 * pad,
            textSize.Width + 2 * pad,
            textSize.Height + pad);
        // Keep inside the virtual desktop: flip left/below when clipped.
        if (pillRect.Right > _virtualBounds.Right - 2)
            pillRect.X = r.Left - pillRect.Width - pad;
        if (pillRect.X < _virtualBounds.Left + 2)
            pillRect.X = _virtualBounds.Left + 2;
        if (pillRect.Top < _virtualBounds.Top + 2)
            pillRect.Y = r.Bottom + pad;

        using (var pillBrush = new SolidBrush(
                   ann.Mode == OverlayAnnotationMode.Narration
                       ? Color.FromArgb(225, 8, 48, 32)
                       : Color.FromArgb(225, 16, 16, 16)))
        using (var textBrush = new SolidBrush(
                   ann.Mode == OverlayAnnotationMode.Narration
                       ? Color.FromArgb(255, 105, 240, 174)
                       : Color.White))
        using (var borderPen = new Pen(Color.FromArgb(160, 0, 174, 255), 1.5f))
        {
            g.FillRectangle(pillBrush, pillRect);
            g.DrawRectangle(borderPen, Rectangle.Round(pillRect));
            g.DrawString(ann.Text, annFont, textBrush, pillRect.X + pad, pillRect.Y + pad / 2);
        }
    }

    /// <summary>
    /// DPI of the monitor containing <paramref name="pt"/> (physical coords).
    /// Falls back to the primary monitor DPI when MonitorFromPoint fails.
    /// </summary>
    private static float DpiForPoint(Point pt)
    {
        IntPtr monitor = MonitorFromPoint(
            new POINT { X = pt.X, Y = pt.Y }, 1 /* MONITOR_DEFAULTTOPRIMARY */);
        if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dx, out _) == 0 && dx > 0)
            return dx;
        return 96f;
    }

    // === Win32 ===

    private const int UlwAlpha = 2;

    /// <summary>
    /// Optional diagnostics sink (debug harness / dev builds): receives one line
    /// per notable overlay event (window creation, ULW failures with Win32 error).
    /// </summary>
    internal static Action<string>? Diag = null;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly WndProcDelegate s_wndProc = WndProc;

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // Everything is handled by the message loop (the pulse timer's WM_TIMER
        // now included); consume here as well so a stray posted copy can't leak
        // into DefWindowProc.
        if (msg == WmRepaintTick || msg == WmTimer)
            return IntPtr.Zero;
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private uint RegisterWindowClass()
    {
        var wc = new WNDCLASSW
        {
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
            hInstance = GetModuleHandleW(null),
            hCursor = IntPtr.Zero, // never shown: the window is click-through
            lpszClassName = "CloudJumpScreenOverlay",
        };
        _classAtom = RegisterClassW(ref wc);
        return _classAtom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint RegisterClassW(ref WNDCLASSW lpWndClass);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int width, int height,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool ShowWindowW(IntPtr hwnd, int nCmdShow);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    private static extern bool SetWindowPosW(IntPtr hwnd, IntPtr hwndAfter,
        int x, int y, int cx, int cy, uint flags);

    private static readonly IntPtr HwndTopmost = new(-1);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetTimer")]
    private static extern IntPtr SetTimerW(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);

    [DllImport("user32.dll", EntryPoint = "KillTimer")]
    private static extern bool KillTimerW(IntPtr hwnd, IntPtr id);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "ReleaseDC")]
    private static extern int ReleaseDcW(IntPtr hwnd, IntPtr hdc);

    [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow", SetLastError = true)]
    private static extern bool UpdateLayeredWindowW(IntPtr hwnd, IntPtr hdcDst,
        ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc,
        uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll")]
    private static extern bool UnregisterClassW(uint atom, IntPtr hInstance);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("gdi32.dll", EntryPoint = "CreateCompatibleDC")]
    private static extern IntPtr CreateCompatibleDCW(IntPtr hdc);

    [DllImport("gdi32.dll", EntryPoint = "SelectObject")]
    private static extern IntPtr SelectObjectW(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll", EntryPoint = "DeleteObject")]
    private static extern bool DeleteObjectW(IntPtr obj);

    [DllImport("gdi32.dll", EntryPoint = "DeleteDC")]
    private static extern bool DeleteDCW(IntPtr hdc);

    [DllImport("gdi32.dll", EntryPoint = "CreateDIBSection", SetLastError = true)]
    private static extern IntPtr CreateDIBSectionW(IntPtr hdc, ref BITMAPINFO pbmi,
        uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
    private static extern void RtlMoveMemory(IntPtr dst, IntPtr src, nuint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }
}
