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

    public GeneralSettings Clone() => new()
    {
        StartWithWindows = StartWithWindows,
        LogLevel = LogLevel,
    };
}
