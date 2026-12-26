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
    public void Resolve_BlankConfigured_BundledPath_IsThirdFallback_WhenPresent()
    {
        using var root = TempDir.Create();
        var bundled = Path.Combine(root.Path, "bundled", "whisper", ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
        File.WriteAllText(bundled, "");

        // Blank configured + canonical missing + bundled present:
        // the bundled (MSI-shipped) copy is returned.
        Assert.Equal(
            bundled,
            WhisperServerPathResolver.Resolve("", root.Path, bundledPath: bundled));
        Assert.Equal(
            bundled,
            WhisperServerPathResolver.Resolve(null, root.Path, bundledPath: bundled));
    }

    [Fact]
    public void Resolve_BlankConfigured_BundledPathMissing_ReturnsEmpty()
    {
        using var root = TempDir.Create();
        var bundled = Path.Combine(root.Path, "no-such-dir", "whisper-server.exe");

        // Nothing exists anywhere (canonical missing, bundled missing):
        // stays empty — P2-40 contract intact, no fabricated path.
        Assert.Equal(
            string.Empty,
            WhisperServerPathResolver.Resolve("", root.Path, bundledPath: bundled));
        Assert.Equal(
            string.Empty,
            WhisperServerPathResolver.Resolve(null, root.Path, bundledPath: null));
    }

    [Fact]
    public void Resolve_ConfiguredPath_WinsOverCanonicalAndBundled()
    {
        using var root = TempDir.Create();
        var canonical = Path.Combine(root.Path, "CloudJump", "whisper", ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(canonical)!);
        File.WriteAllText(canonical, "");
        var bundled = Path.Combine(root.Path, "bundled", "whisper", ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
        File.WriteAllText(bundled, "");
        var configured = Path.Combine(root.Path, "elsewhere", "my-whisper.exe");

        // All three candidates exist — the configured path still wins.
        Assert.Equal(
            configured,
            WhisperServerPathResolver.Resolve(configured, root.Path, bundledPath: bundled));
    }

    [Fact]
    public void Resolve_BlankConfigured_Canonical_WinsOverBundled()
    {
        using var root = TempDir.Create();
        var canonical = Path.Combine(root.Path, "CloudJump", "whisper", ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(canonical)!);
        File.WriteAllText(canonical, "");
        var bundled = Path.Combine(root.Path, "bundled", "whisper", ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
        File.WriteAllText(bundled, "");

        // A user-updated download in the canonical dir beats the shipped
        // copy (check order: configured -> canonical -> bundled).
        Assert.Equal(
            canonical,
            WhisperServerPathResolver.Resolve("", root.Path, bundledPath: bundled));
    }

    [Fact]
    public void Resolve_BlankBundledPath_BehavesLikeOmitted()
    {
        using var root = TempDir.Create();

        // A null/blank bundledPath is ignored, so the legacy two-argument
        // behavior is byte-for-byte unchanged for pre-FB-16b call sites.
        Assert.Equal(
            string.Empty,
            WhisperServerPathResolver.Resolve("", root.Path, bundledPath: null));
        Assert.Equal(
            string.Empty,
            WhisperServerPathResolver.Resolve("", root.Path, bundledPath: "   "));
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

    [Fact]
    public void ResolveDownloadDirectory_FreshInstallEmptyConfigured_ReturnsCanonicalDir()
    {
        using var root = TempDir.Create();
        var canonicalDir = Path.Combine(root.Path, "CloudJump", "whisper");

        // FB-16a: the fresh-install case — empty box, canonical exe missing.
        // The download must land in the canonical dir, never null/empty.
        Assert.Equal(
            canonicalDir,
            WhisperServerPathResolver.ResolveDownloadDirectory("", root.Path));
        Assert.Equal(
            canonicalDir,
            WhisperServerPathResolver.ResolveDownloadDirectory(null, root.Path));
        Assert.Equal(
            canonicalDir,
            WhisperServerPathResolver.ResolveDownloadDirectory("   ", root.Path));
    }

    [Fact]
    public void ResolveDownloadDirectory_InstalledEmptyConfigured_ReturnsCanonicalDir()
    {
        using var root = TempDir.Create();
        var canonical = Path.Combine(root.Path, "CloudJump", "whisper", ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(canonical)!);
        File.WriteAllText(canonical, "");

        // Blank configured + canonical present: Resolve returns the canonical
        // file, so its directory is the canonical dir (same answer as the
        // fresh case — deterministic either way).
        Assert.Equal(
            Path.GetDirectoryName(canonical),
            WhisperServerPathResolver.ResolveDownloadDirectory("", root.Path));
    }

    [Fact]
    public void ResolveDownloadDirectory_ConfiguredExePath_ReturnsItsDirectory()
    {
        using var root = TempDir.Create();
        var configured = Path.Combine(root.Path, "elsewhere", "my-whisper.exe");

        // A non-blank configured path still wins (same rule as Resolve):
        // the download lands next to the configured location.
        Assert.Equal(
            Path.GetDirectoryName(configured),
            WhisperServerPathResolver.ResolveDownloadDirectory(configured, root.Path));
    }

    [Fact]
    public void ResolveDownloadDirectory_BareFileName_FallsBackToCanonicalDir()
    {
        using var root = TempDir.Create();
        var canonicalDir = Path.Combine(root.Path, "CloudJump", "whisper");

        // A bare filename has no directory component — GetDirectoryName
        // returns "" — so it falls back to the canonical dir, never "".
        Assert.Equal(
            canonicalDir,
            WhisperServerPathResolver.ResolveDownloadDirectory("some-whisper.exe", root.Path));
        Assert.False(string.IsNullOrEmpty(canonicalDir));
    }

    [Fact]
    public void ResolveDownloadDirectory_NoRoot_ReturnsCanonicalShape()
    {
        // No-injection overload hits the real %LOCALAPPDATA% layout —
        // assert shape only, and the never-empty contract.
        var dir = WhisperServerPathResolver.ResolveDownloadDirectory("");
        Assert.False(string.IsNullOrEmpty(dir));
        Assert.EndsWith(Path.Combine("CloudJump", "whisper"), dir);
    }
}
