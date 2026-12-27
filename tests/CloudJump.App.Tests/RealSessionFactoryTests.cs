/// <summary>
/// Regression (v0.1.2 e2e VM run 5, 2026-12-26): RealSessionFactory.CreateExecutor
/// anchored its reflection lookup on a CloudJump.Uia type (UiaTreeExporter), but
/// InputPlanExecutor lives in CloudJump.Brain — GetType returned null and threw
/// mid-RunButton_Click, so Background/Drive-mode sessions never started (the Run
/// button stayed disabled and no [session] line reached boot.log; DryRun never
/// touched this path, which is why the harness only caught it in Scenario B).
/// Headless: compositions are constructed but StartMonitoring is never called;
/// CreateExecutor only resolves types and stores references (the snapshot closure
/// and all UIA calls are lazy), and RealUIAutomationAdapter degrades gracefully
/// when COM is unavailable.
/// </summary>
namespace CloudJump.App.Tests;

using CloudJump.App;
using CloudJump.Core.Settings;
using CloudJump.Safety;
using Xunit;

public sealed class RealSessionFactoryTests
{
    [Fact]
    public void CreateExecutor_backgroundMode_resolvesInnerExecutor()
    {
        using var composition = SafetyComposition.Create(
            AppSettings.CreateDefault()!, new SafetyConfig(), SessionMode.Background);
        // RealSessionFactory.Dispose() exists but the type does not implement
        // IDisposable; headless tests never start monitoring, so no explicit
        // teardown is needed (composition.Dispose covers the owned services).
        var factory = new RealSessionFactory(composition.Input, composition.Safety);

        var executor = factory.CreateExecutor(IntPtr.Zero);

        Assert.NotNull(executor);
    }

    [Fact]
    public void CreateElementProvider_backgroundMode_returnsProvider()
    {
        using var composition = SafetyComposition.Create(
            AppSettings.CreateDefault()!, new SafetyConfig(), SessionMode.Background);
        var factory = new RealSessionFactory(composition.Input, composition.Safety);

        var provider = factory.CreateElementProvider(IntPtr.Zero);

        Assert.NotNull(provider);
    }
}