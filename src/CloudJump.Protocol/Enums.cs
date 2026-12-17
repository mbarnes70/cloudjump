namespace CloudJump.Protocol;

/// <summary>
/// Wire protocol modes as defined in DESIGN.md §7.
/// </summary>
public enum ProtocolMode
{
    /// <summary>Default mode: plans and renders, posts nothing.</summary>
    DryRun,
    
    /// <summary>Acts inside target app via accessibility APIs; pointer never moves.</summary>
    Background,
    
    /// <summary>Real mouse/keyboard input via SendInput.</summary>
    Drive,
    
    /// <summary>Explains and points, never acts.</summary>
    Guide
}

/// <summary>
/// Client capabilities as defined in DESIGN.md §7.
/// </summary>
[Flags]
public enum ClientCapabilities
{
    None = 0,
    
    /// <summary>Full screen capture capability.</summary>
    CaptureFull = 1 << 0,
    
    /// <summary>Private capture (single app) capability.</summary>
    CapturePrivate = 1 << 1,
    
    /// <summary>UI Automation tree access capability.</summary>
    Uia = 1 << 2,
    
    /// <summary>Overlay drawing capability.</summary>
    Draw = 1 << 3,
    
    /// <summary>Push-to-talk voice capability.</summary>
    VoicePtt = 1 << 4
}

/// <summary>
/// Media frame kinds for binary frames.
/// </summary>
public enum FrameKind : byte
{
    /// <summary>Video frame (screen capture).</summary>
    Video = 0x01,
    
    /// <summary>Audio frame (microphone capture).</summary>
    Audio = 0x02
}
