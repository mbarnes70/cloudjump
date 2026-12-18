/// <summary>
/// Identity of what a frame was captured from, so a capture policy can decide
/// whether the frame may leave the process (DESIGN.md §6.1 / §9).
/// Frames without a Source are treated as legacy full-desktop frames.
/// </summary>
namespace CloudJump.Capture;

/// <summary>Kind of capture source a frame came from.</summary>
public enum CaptureSourceKind
{
    /// <summary>Unknown / not yet attributed. Policies should be conservative.</summary>
    Unknown = 0,

    /// <summary>Whole-desktop (monitor) capture — not attributable to one process.</summary>
    Desktop = 1,

    /// <summary>Per-window capture of a single process (private-mode follow-up).</summary>
    Window = 2
}

/// <summary>
/// Attribution of a captured frame to a source process/window. Minimal surface:
/// policies decide primarily on ProcessName.
/// </summary>
public sealed record CaptureSourceContext
{
    /// <summary>What kind of source produced the frame.</summary>
    public CaptureSourceKind Kind { get; init; } = CaptureSourceKind.Unknown;

    /// <summary>Process name (no extension), e.g. "notepad", "WindowsTerminal".</summary>
    public string ProcessName { get; init; } = string.Empty;

    /// <summary>Owning process id, when known (0 = unknown).</summary>
    public int ProcessId { get; init; }

    /// <summary>Window title, when known (empty for desktop captures).</summary>
    public string WindowTitle { get; init; } = string.Empty;

    /// <summary>Top-level window handle the frame came from (0 for desktop captures).</summary>
    public nint WindowHandle { get; init; }
}
