/// <summary>
/// Processes that are ALWAYS refused for capture, even when not on the user's
/// exclude list (DESIGN.md §6.1 / §9). Kept as data, not scattered logic:
/// these hosts can display other programs' content (terminals run ssh/other
/// machines' output; console hosts run child processes), so their frames must
/// never be encoded or emitted. When in doubt, add to this set — over-refusal
/// is the safe direction.
/// </summary>
namespace CloudJump.Capture;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;

public static class HardRefusals
{
    /// <summary>
    /// Process names (without extension, matched case-insensitively) that can host
    /// other programs' content. WindowsTerminal is the Freefall-rule anchor
    /// (DESIGN.md §6.1); conhost/OpenConsole are the Windows console hosts;
    /// the other entries are third-party terminal emulators.
    /// </summary>
    public static readonly FrozenSet<string> ProcessNames = new[]
    {
        "WindowsTerminal",
        "OpenConsole",
        "conhost",
        "wezterm-gui",
        "alacritty",
        "mintty",
        "Hyper",
        "Code" // VS Code's integrated terminal can host other programs' output
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns true if the given process name is always refused.</summary>
    public static bool IsRefused(string? processName)
    {
        if (string.IsNullOrEmpty(processName))
        {
            return false;
        }

        return ProcessNames.Contains(processName);
    }
}
