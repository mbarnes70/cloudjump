namespace CloudJump.Core.Settings;

/// <summary>Valid session modes.</summary>
public enum SessionMode
{
    /// <summary>Plans and renders the companion; posts no input. Safe default.</summary>
    DryRun,
    /// <summary>Acts inside the target app via accessibility APIs; pointer never moves.</summary>
    Background,
    /// <summary>Real mouse/keyboard input injection.</summary>
    Drive,
    /// <summary>Explains and points; never acts.</summary>
    Guide
}

/// <summary>
/// Mode settings. Default is dry-run (safety: never act by default).
/// </summary>
public sealed class ModeSettings
{
    /// <summary>Default session mode.</summary>
    public SessionMode DefaultMode { get; set; } = SessionMode.DryRun;

    public ModeSettings Clone() => new()
    {
        DefaultMode = DefaultMode,
    };
}
