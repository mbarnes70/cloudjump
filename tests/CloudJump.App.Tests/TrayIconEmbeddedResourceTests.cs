using System.Runtime.InteropServices;
using CloudJump.App.Tray;
using Xunit;

namespace CloudJump.App.Tests;

/// <summary>
/// FB-13: proves the tray icon path finds a real embedded icon resource.
///
/// What this tests:
///  * the .ico asset exists, is a valid ICO file, and carries multiple sizes;
///  * the csproj declares &lt;ApplicationIcon&gt; pointing at that file;
///  * ExtractIconEx() against the .ico file returns &gt; 0 icons and a
///    non-zero handle (the same call the tray path makes);
///  * ExtractIconEx() against the BUILT CloudJump.App.exe (produced by the
///    test build's project reference) returns &gt; 0 icons and a non-zero
///    handle - i.e. the tray will paint a real icon, not a blank slot.
/// </summary>
public class TrayIconEmbeddedResourceTests
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconEx(string szFileName, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>Walks up from the test assembly location to the repo root.</summary>
    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "src", "CloudJump.App", "CloudJump.App.csproj")))
            {
                return dir;
            }

            var parent = Directory.GetParent(dir);
            if (parent is null) break;
            dir = parent.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate the repo root (src/CloudJump.App/CloudJump.App.csproj) above " + AppContext.BaseDirectory);
    }

    private static string FindBuiltAppExe()
    {
        // ProjectReference builds CloudJump.App; the exe lands in the test
        // output (or a sibling RID folder). Search the test bin tree.
        string start = FindRepoRoot();
        string testProjDir = Path.Combine(start, "tests", "CloudJump.App.Tests");
        var candidates = new List<string>();
        if (Directory.Exists(testProjDir))
        {
            var searchDir = new DirectoryInfo(testProjDir);
            foreach (FileInfo f in searchDir.GetFiles("CloudJump.App.exe", SearchOption.AllDirectories))
            {
                candidates.Add(f.FullName);
            }
        }

        // Newest wins (a stale Release+Debug pair both matching is fine).
        return candidates
            .OrderByDescending(p => new FileInfo(p).LastWriteTimeUtc)
            .FirstOrDefault()
            ?? throw new FileNotFoundException("Built CloudJump.App.exe not found under tests/CloudJump.App.Tests");
    }

    [Fact]
    public void IcoAsset_Exists_IsValidAndHasMultipleSizes()
    {
        string repo = FindRepoRoot();
        string ico = Path.Combine(repo, "src", "CloudJump.App", "Assets", "CloudJump.ico");
        Assert.True(File.Exists(ico), "FB-13: Assets/CloudJump.ico was not found at " + ico);

        byte[] bytes = File.ReadAllBytes(ico);
        // ICONDIR header: reserved(2)=0, type(2)=1, count(2)=N
        Assert.Equal(0, bytes[0]);
        Assert.Equal(0, bytes[1]);
        Assert.Equal(1, bytes[2]);
        Assert.Equal(0, bytes[3]);
        int count = bytes[4] | (bytes[5] << 8);
        Assert.True(count >= 3, $"FB-13: expected at least 3 sizes, found {count}");

        // Every image section must fit in the file. ICO directory entries
        // are 16 bytes each: w(1) h(1) colors(1) reserved(1) planes(2)
        // bits(2) bytesInRes(4) imageOffset(4).
        int offset = 6 + count * 16;
        int prev = offset;
        for (int i = 0; i < count; i++)
        {
            int e = 6 + i * 16;
            int imgSize = unchecked(bytes[e + 8] | bytes[e + 9] << 8 | bytes[e + 10] << 16 | bytes[e + 11] << 24);
            int imgOff = unchecked(bytes[e + 12] | bytes[e + 13] << 8 | bytes[e + 14] << 16 | bytes[e + 15] << 24);
            Assert.True(imgSize > 0 && imgOff + imgSize <= bytes.Length,
                $"FB-13: image {i} ({imgSize} bytes at offset {imgOff}) exceeds file length {bytes.Length}");
            Assert.True(imgOff >= prev, $"FB-13: image {i} at offset {imgOff} overlaps previous section");
            prev = imgOff + imgSize;
        }
    }

    [Fact]
    public void Csproj_Declares_ApplicationIcon_PointingAtIco()
    {
        string repo = FindRepoRoot();
        string csproj = Path.Combine(repo, "src", "CloudJump.App", "CloudJump.App.csproj");
        string text = File.ReadAllText(csproj);
        const string expected = "<ApplicationIcon>Assets\\CloudJump.ico</ApplicationIcon>";
        Assert.Contains(expected, text);
    }

    [Fact]
    public void ExtractIconEx_OnIcoFile_ReturnsIconHandle()
    {
        string repo = FindRepoRoot();
        string ico = Path.Combine(repo, "src", "CloudJump.App", "Assets", "CloudJump.ico");

        var large = new IntPtr[1];
        uint extracted = ExtractIconEx(ico, 0, large, null, 1);
        Assert.True(extracted > 0, $"FB-13: ExtractIconEx on the .ico file returned 0 icons (error {Marshal.GetLastWin32Error()})");
        Assert.True(large[0] != IntPtr.Zero, "FB-13: ExtractIconEx returned a zero icon handle from the .ico file");
        DestroyIcon(large[0]);
    }

    [Fact]
    public void ExtractIconEx_OnBuiltExe_ReturnsEmbeddedIcon()
    {
        string exe = FindBuiltAppExe();

        var large = new IntPtr[1];
        uint extracted = ExtractIconEx(exe, 0, large, null, 1);
        Assert.True(extracted > 0,
            $"FB-13: ExtractIconEx on the built exe returned 0 icons -> the tray would paint a blank slot. exe={exe} error={Marshal.GetLastWin32Error()}");
        Assert.True(large[0] != IntPtr.Zero, "FB-13: ExtractIconEx returned a zero handle from the built exe");
        DestroyIcon(large[0]);
    }

    [Fact]
    public void LoadTrayIcon_NeverReturnsZero_OnWindows()
    {
        // Runs in the test host process: ExtractIconEx on testhost.exe
        // yields nothing, so this exercises the fallback chain
        // (module LoadImage -> SystemIcons.Application). The contract:
        // a usable icon exists on Windows, so the handle must be non-zero
        // and must NOT be owned (caller must not DestroyIcon a shared handle).
        IntPtr handle = TrayIcon.LoadTrayIcon(out bool ownsIcon);
        Assert.True(handle != IntPtr.Zero, "FB-13: LoadTrayIcon returned Zero - tray would be blank");
        Assert.False(ownsIcon, "FB-13: fallback handle must be shared (LR_SHARED / SystemIcons) and never destroyed by the caller");
    }
}
