namespace CloudJump.Core.Tests;

/// <summary>
/// Creates a throwaway temp directory for a test and removes it on disposal.
/// Tests must never touch the real %APPDATA% / %LOCALAPPDATA%.
/// </summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; }

    private TempDir(string path)
    {
        Path = path;
    }

    public static TempDir Create()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cloudjump-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return new TempDir(dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }
}
