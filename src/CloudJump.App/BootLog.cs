using System.IO;
using System.Text;

namespace CloudJump.App;

/// <summary>
/// Minimal file logger for boot diagnostics (Phase 0). Writes to %LOCALAPPDATA%\CloudJump\boot.log
/// </summary>
internal static class BootLog
{
    private static readonly object _lock = new();
    private static readonly string _path = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CloudJump", "boot.log");

    public static void Info(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            lock (_lock)
            {
                File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // diagnostics must never crash the app
        }
    }
}