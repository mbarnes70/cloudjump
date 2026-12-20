using Xunit;
using CloudJump.Core.Settings;

namespace CloudJump.Core.Tests;

/// <summary>
/// Resolver rules (P2-40): a configured path wins; a blank value falls back
/// to the canonical %LOCALAPPDATA%\CloudJump\whisper\whisper-server.exe when
/// it exists, otherwise it stays empty so voice reports "unavailable" cleanly.
/// All cases run against a temp local-app-data root — never the real one.
/// </summary>
public class WhisperServerPathResolverTests
{
    private const string ExeName = "whisper-server.exe";

    [Fact]
    public void Resolve_BlankConfigured_ReturnsCanonicalPathWhenFileExists()
    {
        using var root = TempDir.Create();
        var canonical = Path.Combine(root.Path, "CloudJump", "whisper", ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(canonical)!);
        File.WriteAllText(canonical, "");

        Assert.Equal(canonical, WhisperServerPathResolver.Resolve("", root.Path));
        Assert.Equal(canonical, WhisperServerPathResolver.Resolve(null, root.Path));
        Assert.Equal(canonical, WhisperServerPathResolver.Resolve("   ", root.Path));
    }

    [Fact]
    public void Resolve_BlankConfigured_ReturnsEmptyWhenFileMissing()
    {
        using var root = TempDir.Create();

        // Fresh machine without whisper: stays empty, no fabricated path.
        Assert.Equal(string.Empty, WhisperServerPathResolver.Resolve("", root.Path));
        Assert.Equal(string.Empty, WhisperServerPathResolver.Resolve(null, root.Path));
    }

    [Fact]
    public void Resolve_ConfiguredPath_AlwinsTrimmedEvenWhenMissing()
    {
        using var root = TempDir.Create();
        var configured = Path.Combine(root.Path, "elsewhere", "my-whisper.exe");

        // Non-blank input always wins, trimmed — even if the file does not
        // exist (VoiceComposition's File.Exists check owns the error there).
        Assert.Equal(configured, WhisperServerPathResolver.Resolve($" {configured} ", root.Path));
    }

    [Fact]
    public void CanonicalServerPath_UsesInjectedRoot_NotRealLocalAppData()
    {
        using var root = TempDir.Create();

        Assert.Equal(
            Path.Combine(root.Path, "CloudJump", "whisper", ExeName),
            WhisperServerPathResolver.CanonicalServerPath(root.Path));
    }

    [Fact]
    public void CanonicalServerPath_NoRoot_UsesMachineLocalAppData()
    {
        // No-injection overload must hit the real %LOCALAPPDATA% layout —
        // assert shape only (never the resolved value's existence).
        var p = WhisperServerPathResolver.CanonicalServerPath();
        Assert.EndsWith(Path.Combine("CloudJump", "whisper", ExeName), p);
        Assert.StartsWith(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            p);
    }
}
