namespace CloudJump.Core.Settings;

/// <summary>
/// General/UI settings.
/// </summary>
public sealed class GeneralSettings
{
    /// <summary>Whether CloudJump starts automatically with Windows. Default false.</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>
    /// Logging level: "Trace", "Debug", "Information", "Warning", "Error",
    /// "Critical", "None". Default "Information".
    /// </summary>
    public string LogLevel { get; set; } = "Information";

    /// <summary>
    /// Whether coordinate-based input (scroll/drag via SendInput) is enabled.
    /// Default false — kill-switch for the coordinate input path.
    /// </summary>
    public bool CoordinateInputEnabled { get; set; }

    public GeneralSettings Clone() => new()
    {
        StartWithWindows = StartWithWindows,
        LogLevel = LogLevel,
        CoordinateInputEnabled = CoordinateInputEnabled,
    };
}
