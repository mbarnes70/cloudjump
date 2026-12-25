using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Input;
using Interop.UIAutomationClient;
using Xunit.Sdk;

namespace CloudJump.Brain.Tests.CoordinateInputE2E;

/// <summary>
/// Per-test context: one fixture process + one InputService wired against the
/// real Win32 sink (RealInputSink) and a permissive gate, with the coordinate
/// kill-switch enabled for the duration of the test. The fixture is killed on
/// dispose so tests stay independent and the desktop is left clean.
/// </summary>
internal sealed class E2ETestContext : IDisposable
{
    public required Process Fixture { get; init; }
    public required InputService Input { get; init; }

    /// <summary>Launches the fixture, brings it to the foreground, and builds
    /// the InputService. Throws SkipException (xunit self-skip) when the
    /// fixture cannot be launched or foregrounded on this machine.</summary>
    public static E2ETestContext Start()
    {
        Process process = FixtureAppHelper.LaunchFixture();

        try
        {
            if (!FixtureAppHelper.BringToFront(process.MainWindowHandle))
                throw SkipException.ForSkip(
                    "Fixture window could not be brought to the foreground; InputService's " +
                    "drive-mode ownership check would reject every coordinate batch — skipped.");

            var input = new InputService(
                new RealUIAPatternDriver(),
                new RealInputSink(),
                new PermissiveGate());
            EnsureDriveMode(input);
            return new E2ETestContext { Fixture = process, Input = input };
        }
        catch (SkipException)
        {
            KillFixture(process);
            throw;
        }
    }

    /// <summary>Per-test helper mirroring the task's EnsureDriveMode: the
    /// coordinate kill-switch is ON so ExecuteCoordinate*Async passes its gate.</summary>
    public static void EnsureDriveMode(InputService input) => input.CoordinateInputEnabled = true;

    /// <summary>Per-test helper mirroring the task's DisableCoordinate: the
    /// coordinate kill-switch is OFF (used by the negative-path test).</summary>
    public static void DisableCoordinate(InputService input) => input.CoordinateInputEnabled = false;

    /// <summary>Resolves a fixture element by AutomationId, with an optional
    /// UIA-Name fallback for fixture elements that expose no automation peer
    /// (WPF Border/Canvas) so only their child text is addressable. null →
    /// fail with a clear message rather than a NullReferenceException.</summary>
    public IUIAutomationElement Find(string automationId, string? fallbackName = null)
    {
        IUIAutomationElement? element = FixtureAppHelper.FindByAutomationId(Fixture.MainWindowHandle, automationId)
            ?? (fallbackName is null
                ? null
                : FixtureAppHelper.FindByAutomationName(Fixture.MainWindowHandle, fallbackName));
        if (element is null)
        {
            string suffix = fallbackName is null ? "" : $" (or by Name '{fallbackName}')";
            throw new XunitException($"Fixture element '{automationId}'{suffix} not found in the live fixture window.");
        }
        return element;
    }

    /// <summary>Polls a fixture element's text content until the predicate holds or
    /// the deadline elapses; returns the last observed text content.</summary>
    public string WaitForText(string automationId, Func<string, bool> predicate, int timeoutMs)
    {
        string? last = null;
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            last = FixtureAppHelper.GetText(Find(automationId));
            if (predicate(last))
                return last;
            Thread.Sleep(100);
        }
        return last ?? string.Empty;
    }

    public void Dispose()
    {
        KillFixture(Fixture);
    }

    private static void KillFixture(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort; the desktop must not be left with a zombie fixture.
        }
        finally
        {
            process.Dispose();
        }
    }
}
