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

    /// <summary>
    /// Verify CJ-CORE-5 fix: RealSessionFactory.CreateExecutor wires inputService and snapshotProvider.
    /// Without this wiring, drag would always throw "InputService not configured" in the real app.
    /// Uses reflection to access the internal _inputService and _snapshotProvider fields of ActionDispatchExecutor.
    /// </summary>
    [Fact]
    public void CreateExecutor_wiresInputServiceAndSnapshotProvider()
    {
        using var composition = SafetyComposition.Create(
            AppSettings.CreateDefault()!, new SafetyConfig(), SessionMode.Drive);
        var factory = new RealSessionFactory(composition.Input, composition.Safety);

        var executor = factory.CreateExecutor(IntPtr.Zero);

        // Use reflection to verify internal wiring
        var executorType = executor.GetType();
        var inputServiceField = executorType.GetField("_inputService",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var snapshotProviderField = executorType.GetField("_snapshotProvider",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        Assert.NotNull(inputServiceField);
        Assert.NotNull(snapshotProviderField);

        var inputService = inputServiceField.GetValue(executor);
        var snapshotProvider = snapshotProviderField.GetValue(executor);

        Assert.NotNull(inputService); // enables drag + coordinate scroll
        Assert.NotNull(snapshotProvider); // enables element resolution for drag
    }
}