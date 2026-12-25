using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using CloudJump.Uia;
using Interop.UIAutomationClient;
using Xunit.Sdk;

namespace CloudJump.Brain.Tests.CoordinateInputE2E;

/// <summary>
/// Out-of-process fixture launcher + UIA helpers for the coordinate-input E2E
/// tests. Launches src/CloudJump.FixtureApp (committed since P2-18) as a real
/// WPF process, brings its window to the foreground — InputService's
/// drive-mode ownership check requires the foreground window to own the
/// target coordinates — and locates controls by AutomationId through the
/// typed UIAutomationClient interop that flows transitively from the
/// CloudJump.Uia project reference.
/// </summary>
internal static class FixtureAppHelper
{
    // AutomationIds — the fixture's XAML is the source of truth (MainWindow.xaml).
    public const string IdInput = "FixtureInput";
    public const string IdSubmit = "FixtureSubmit";
    public const string IdOutput = "FixtureOutput";
    public const string IdScrollArea = "FixtureScrollArea";
    public const string IdScrollPosition = "FixtureScrollPosition";
    public const string IdDragTarget = "FixtureDragTarget";
    public const string IdDropZone = "FixtureDropZone";
    public const string IdDragStatus = "FixtureDragStatus";

    private static bool _dpiSet;

    /// <summary>
    /// Locates and launches the fixture app. Throws SkipException (xunit
    /// self-skip) when the exe is missing or the process/window never comes
    /// up — the E2E tier degrades to skipped instead of failing the suite.
    /// </summary>
    public static Process LaunchFixture()
    {
        EnsureDpiAwareness();

        string? exe = LocateExe();
        if (exe is null)
            throw SkipException.ForSkip(
                "CloudJump.FixtureApp.exe was not found next to the test assembly " +
                "(missing ProjectReference to src/CloudJump.FixtureApp?) — coordinate-input E2E skipped.");

        ProcessStartInfo psi = new()
        {
            FileName = exe,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };

        Process process;
        try
        {
            process = Process.Start(psi)
                ?? throw SkipException.ForSkip("Process.Start returned null for the fixture app.");
        }
        catch (SkipException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw SkipException.ForSkip($"Could not launch the fixture app: {ex.Message}");
        }

        try
        {
            // Wait up to ~10 s for a real window handle (WPF cold start).
            for (int i = 0; i < 100 && process.MainWindowHandle == IntPtr.Zero; i++)
            {
                Thread.Sleep(100);
                process.Refresh();
            }

            if (process.HasExited || process.MainWindowHandle == IntPtr.Zero)
                throw SkipException.ForSkip(
                    "Fixture app launched but never produced a main window — coordinate-input E2E skipped.");
        }
        catch (SkipException)
        {
            TryKill(process);
            throw;
        }
        catch (Exception ex)
        {
            TryKill(process);
            throw SkipException.ForSkip($"Fixture launch failed: {ex.Message}");
        }

        return process;
    }

    /// <summary>Brings the fixture window to the foreground so InputService's
    /// ownership check (foreground window must own the target point) passes.
    /// Uses AttachThreadInput to defeat the foreground-lock. Returns false if
    /// the fixture never became foreground.</summary>
    public static bool BringToFront(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        // Maximize (not just restore): the fixture window is 420x380 while its
        // content stacks to ~700px, so the drag canvas sits below the window's
        // bottom edge unless maximized — its coordinates would then fail
        // InputService's ownership check (ForegroundMismatch).
        ShowWindow(hwnd, SW_MAXIMIZE);
        SetForegroundWindow(hwnd); // first attempt, plain

        for (int attempt = 0; attempt < 25; attempt++)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd)
                return true;

            uint fgThread = GetWindowThreadProcessId(fg, out _);
            uint targetThread = GetWindowThreadProcessId(hwnd, out _);
            bool attached = false;
            if (fgThread != 0 && targetThread != 0 && fgThread != targetThread)
                attached = AttachThreadInput(fgThread, targetThread, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                    AttachThreadInput(fgThread, targetThread, false);
            }

            if (GetForegroundWindow() == hwnd)
                return true;
            Thread.Sleep(200);
        }

        return GetForegroundWindow() == hwnd;
    }

    /// <summary>Finds a descendant element by AutomationId (control-view walk,
    /// depth- and node-capped). Returns null when not found.</summary>
    public static IUIAutomationElement? FindByAutomationId(IntPtr hwnd, string automationId)
    {
        if (hwnd == IntPtr.Zero)
            return null;

        CUIAutomation automation = new();
        IUIAutomationElement root = automation.ElementFromHandle(hwnd);

        // Native FindFirst with an AutomationId property condition — a manual
        // budgeted walk exhausts its node budget inside the fixture's 20-item
        // scroll list before ever reaching elements lower in the tree.
        const int UIA_AutomationIdPropertyId = 30011;
        const TreeScope TreeScope_Descendants = (TreeScope)4;
        IUIAutomationCondition condition = automation.CreatePropertyCondition(
            UIA_AutomationIdPropertyId, automationId);
        try
        {
            IUIAutomationElement? hit = root.FindFirst(TreeScope_Descendants, condition);
            if (hit is not null)
                return hit;
        }
        catch
        {
            // Fall through to the raw-view walk.
        }

        // WPF Border elements (FixtureDragTarget/FixtureDropZone) are
        // IsControlElement=false — visible only in the raw view.
        int budget = 4000;
        return Walk(root, automation.RawViewWalker, automationId, depth: 0, ref budget);
    }

    public static string GetName(IUIAutomationElement element) =>
        element.CurrentName ?? string.Empty;

    // The fixture's drag targets are WPF Border elements, which expose NO
    // automation peer — they are absent from the UIA tree (raw view included).
    // Their centered child TextBlocks ("DRAG" / "DROP HERE") ARE exposed, and
    // stretch to fill their parent borders, so their rects stand in for the
    // borders when resolving drag coordinates.
    public const string DragTargetFallbackName = "DRAG";
    public const string DropZoneFallbackName = "DROP HERE";

    private const int UIA_NamePropertyId = 30005; // UIAutomationClient.h

    /// <summary>Finds a descendant element by UIA Name (control view).</summary>
    public static IUIAutomationElement? FindByAutomationName(IntPtr hwnd, string name)
    {
        if (hwnd == IntPtr.Zero)
            return null;

        CUIAutomation automation = new();
        IUIAutomationElement root = automation.ElementFromHandle(hwnd);
        const TreeScope TreeScope_Descendants = (TreeScope)4;
        IUIAutomationCondition condition = automation.CreatePropertyCondition(
            UIA_NamePropertyId, name);
        return root.FindFirst(TreeScope_Descendants, condition);
    }

    private const int ValuePatternId = 10002; // UIA_ValuePatternId (UIAutomationClient.h)
    private const int TextPatternId = 10015; // UIA_TextPatternId (UIAutomationClient.h)

    /// <summary>Get the visible text content of a TextBlock/TextBox via Value/TextPatterns.
    /// Tries ValuePattern first (TextBox), then TextPattern (TextBlock/TextBox).
    /// Falls back to CurrentName (AutomationProperties.Name) when neither works.</summary>
    public static string GetText(IUIAutomationElement element)
    {
        // Try ValuePattern first (for TextBox and other editable controls)
        try
        {
            object? pattern = element.GetCurrentPattern(ValuePatternId);
            if (pattern is IUIAutomationValuePattern valuePattern)
            {
                return valuePattern.CurrentValue ?? string.Empty;
            }
        }
        catch
        {
            // ValuePattern not available, try TextPattern
        }

        // Try TextPattern (for TextBlock, TextBox, RichTextBox, etc.)
        try
        {
            object? pattern = element.GetCurrentPattern(TextPatternId);
            if (pattern is not null)
            {
                // The pattern might be returned but not castable to IUIAutomationTextPattern
                // due to how Interop.UIAutomationClient generates wrappers.
                // Try to use dynamic to access DocumentRange.
                try
                {
                    var range = ((dynamic)pattern).DocumentRange;
                    if (range is not null)
                    {
                        string? text = range.GetText(-1); // -1 = all text, no ellipsis
                        if (!string.IsNullOrEmpty(text))
                            return text;
                    }
                }
                catch
                {
                    // Dynamic/TextPattern not working, fall back to Name
                }
            }
        }
        catch
        {
            // TextPattern not available, fall back to Name
        }

        return element.CurrentName ?? string.Empty;
    }

    /// <summary>Sets a Value-pattern element's text (fixture input box).</summary>
    public static bool SetValue(IUIAutomationElement element, string value) =>
        UiaNativeBridge.SetPatternValue(element, value);

    private static IUIAutomationElement? Walk(
        IUIAutomationElement element,
        IUIAutomationTreeWalker walker,
        string automationId,
        int depth,
        ref int budget)
    {
        if (depth > 14)
            return null;
        if (budget-- <= 0)
            return null;

        if (string.Equals(element.CurrentAutomationId, automationId, StringComparison.Ordinal))
            return element;

        IUIAutomationElement? child = SafeChild(() => walker.GetFirstChildElement(element));
        while (child is not null)
        {
            IUIAutomationElement? hit = Walk(child, walker, automationId, depth + 1, ref budget);
            if (hit is not null)
                return hit;
            child = SafeChild(() => walker.GetNextSiblingElement(child));
        }

        return null;
    }

    private static IUIAutomationElement? SafeChild(Func<IUIAutomationElement?> fetch)
    {
        try
        {
            return fetch();
        }
        catch
        {
            // Element vanished mid-walk (common while WPF settles) — treat as leaf.
            return null;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
        finally
        {
            process.Dispose();
        }
    }

    /// <summary>Searches for the fixture exe next to the test assembly (the
    /// ProjectReference copies it there) with a repo-relative fallback.</summary>
    private static string? LocateExe()
    {
        string baseDir = AppContext.BaseDirectory;
        string exeName = "CloudJump.FixtureApp.exe";

        string candidate = Path.Combine(baseDir, exeName);
        if (File.Exists(candidate))
            return candidate;

        // Fallback: walk upwards looking for src/CloudJump.FixtureApp/bin/**/exe.
        DirectoryInfo? dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            string srcFixtures = Path.Combine(dir.FullName, "src", "CloudJump.FixtureApp");
            if (!Directory.Exists(srcFixtures))
                continue;
            string[] bins = Directory.GetFiles(
                Path.Combine(srcFixtures, "bin"), exeName, SearchOption.AllDirectories);
            string? newest = null;
            DateTime newestTime = DateTime.MinValue;
            foreach (string bin in bins)
            {
                DateTime t = File.GetLastWriteTimeUtc(bin);
                if (t > newestTime)
                {
                    newestTime = t;
                    newest = bin;
                }
            }
            if (newest is not null)
                return newest;
        }

        return null;
    }

    /// <summary>Makes the test host per-monitor DPI aware so GetSystemMetrics,
    /// WindowFromPoint (ownership check) and SendInput's absolute normalization
    /// all operate in the same physical-pixel space as UIA bounding
    /// rectangles. Best-effort — already-set contexts simply refuse.</summary>
    private static void EnsureDpiAwareness()
    {
        if (_dpiSet)
            return;
        _dpiSet = true;
        try
        {
            SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
        }
        catch
        {
            // Entry point missing (pre-1607) or context already set — fine at 100% scale.
        }
    }

    private const int SW_MAXIMIZE = 3;

    private static readonly IntPtr DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}