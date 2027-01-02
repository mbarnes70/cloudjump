using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.App;
using CloudJump.App.Confirmations;
using CloudJump.Safety;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.App.Tests;

/// <summary>
/// CJ-CR-6: app glue fixes — presenter Dispose/unsubscribe, VM thread-safety
/// flags, RealElementProvider caching + exception logging path.
/// </summary>
public class ConfirmationPillAndElementProviderTests
{
    private static (ConfirmationGate Gate, ConfirmationPillPresenter Presenter, ObservableCollection<ConfirmationPillViewModel> Pills, List<string> Log)
        CreatePresenter(SafetyConfig? config = null)
    {
        config ??= new SafetyConfig { CountdownAutoProceeds = true };
        var gate = new ConfirmationGate(config);
        var pills = new ObservableCollection<ConfirmationPillViewModel>();
        var log = new List<string>();
        var presenter = new ConfirmationPillPresenter(gate, pills, config, a => a(), log.Add);
        return (gate, presenter, pills, log);
    }

    private static ConfirmationRequest Request(string id = "c1", int countdownMs = 60_000) =>
        new(id, RiskCategory.Send, "test prompt", countdownMs);

    // ===== F1: presenter implements IDisposable and unsubscribes =====

    [Fact]
    public void Presenter_Dispose_UnsubscribesFromGate_NoNewPillsAfterDispose()
    {
        var (gate, presenter, pills, _) = CreatePresenter();

        presenter.Dispose();

        // After Dispose the gate no longer reaches the presenter.
        _ = gate.RequestAsync(Request("after-dispose"));
        Assert.Empty(pills);
    }

    [Fact]
    public void Presenter_Dispose_StopsAndDetachesPendingPills()
    {
        var (gate, presenter, pills, _) = CreatePresenter();
        _ = gate.RequestAsync(Request("pending-1"));
        Assert.Single(pills);
        var vm = pills[0];

        presenter.Dispose();

        // Pill was stopped during teardown; further Stop calls are no-ops
        // and the resolved pill is detached from the presenter.
        vm.Stop();
        Assert.Single(pills); // Dispose does not clear the caller's collection
    }

    [Fact]
    public void Presenter_Dispose_DetachedGate_NoMutationOnResolve()
    {
        var (gate, presenter, pills, _) = CreatePresenter();
        _ = gate.RequestAsync(Request("pd"));
        Assert.Single(pills);
        var vm = pills[0];

        presenter.Dispose();
        // Resolve now fires Resolved; the detached presenter must not remove pills.
        Assert.True(gate.Resolve("pd", ConfirmationOutcome.Denied));
        Assert.Single(pills);
        GC.KeepAlive(vm);
    }

    [Fact]
    public void Presenter_Resolved_RemovesPillWithoutLeakingExpiredHandler()
    {
        var (gate, presenter, pills, _) = CreatePresenter();
        _ = gate.RequestAsync(Request("c-resolve"));
        var vm = pills.Single();

        // Drive the gate's Resolved through a real Resolve.
        gate.Resolve("c-resolve", ConfirmationOutcome.Denied);

        Assert.Empty(pills);
        presenter.Dispose();
    }

    [Fact]
    public void Presenter_Dispose_IsIdempotent()
    {
        var (_, presenter, _, _) = CreatePresenter();
        presenter.Dispose();
        presenter.Dispose(); // must not throw
    }

    // ===== F2: VM thread-safety flags =====

    [Fact]
    public void ViewModel_Stop_FromManyThreads_TimerDisposedOnce_NoThrow()
    {
        var vm = new ConfirmationPillViewModel(Request(countdownMs: 120_000), autoProceeds: true, resolve: (_, _) => { });

        Parallel.For(0, 32, _ => vm.Stop());

        vm.Dispose(); // idempotent stop again
    }

    [Fact]
    public async Task ViewModel_Expiry_RaisedExactlyOnce()
    {
        var fired = new List<ConfirmationPillViewModel>();
        using var firedLock = new SemaphoreSlim(1, 1);
        var vm = new ConfirmationPillViewModel(
            Request(countdownMs: 120),
            autoProceeds: true,
            resolve: (_, _) => { });
        vm.CountdownExpired += v =>
        {
            firedLock.Wait();
            try { fired.Add(v); }
            finally { firedLock.Release(); }
        };

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (fired.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Single(fired);
        vm.Dispose();
    }

    // ===== F3: RealElementProvider caching + logging path =====

    private sealed class CountingAdapter : IUIAutomationAdapter
    {
        private readonly FakeUIAutomationAdapter _inner = new();
        public int GetRootElementCalls;

        public IUIElement? GetRootElement(IntPtr windowHandle)
        {
            Interlocked.Increment(ref GetRootElementCalls);
            return _inner.GetRootElement(windowHandle);
        }

        public IUIElement? GetElementByRuntimeId(int[] runtimeId) => _inner.GetElementByRuntimeId(runtimeId);
        public bool IsPasswordElement(IUIElement element) => _inner.IsPasswordElement(element);
        public System.Drawing.Rectangle GetBoundingRectangle(IUIElement element) => _inner.GetBoundingRectangle(element);
        public string GetControlTypeName(IUIElement element) => _inner.GetControlTypeName(element);
        public string GetName(IUIElement element) => _inner.GetName(element);
        public string GetAutomationId(IUIElement element) => _inner.GetAutomationId(element);
        public long GetRuntimeIdAsLong(IUIElement element) => _inner.GetRuntimeIdAsLong(element);
        public int[] GetFullRuntimeId(IUIElement element) => _inner.GetFullRuntimeId(element);
        public bool IsOffscreen(IUIElement element) => _inner.IsOffscreen(element);
        public bool HasInteractivePatterns(IUIElement element) => _inner.HasInteractivePatterns(element);
        public IReadOnlyList<IUIElement> GetChildren(IUIElement element) => _inner.GetChildren(element);
        public string? TryGetValue(IUIElement element) => _inner.TryGetValue(element);
    }

    private sealed class ThrowingAdapter : IUIAutomationAdapter
    {
        public IUIElement? GetRootElement(IntPtr windowHandle) => throw new InvalidOperationException("boom");
        public IUIElement? GetElementByRuntimeId(int[] runtimeId) => null;
        public bool IsPasswordElement(IUIElement element) => false;
        public System.Drawing.Rectangle GetBoundingRectangle(IUIElement element) => System.Drawing.Rectangle.Empty;
        public string GetControlTypeName(IUIElement element) => "Window";
        public string GetName(IUIElement element) => "x";
        public string GetAutomationId(IUIElement element) => "";
        public long GetRuntimeIdAsLong(IUIElement element) => 0;
        public int[] GetFullRuntimeId(IUIElement element) => Array.Empty<int>();
        public bool IsOffscreen(IUIElement element) => false;
        public bool HasInteractivePatterns(IUIElement element) => false;
        public IReadOnlyList<IUIElement> GetChildren(IUIElement element) => Array.Empty<IUIElement>();
        public string? TryGetValue(IUIElement element) => null;
    }

    [Fact]
    public async Task ElementProvider_ListThenCount_WalksTreeOnce()
    {
        var adapter = new CountingAdapter();
        var provider = new RealElementProvider(adapter, () => (IntPtr)1234);

        var list = await provider.GetElementListAsync(CancellationToken.None);
        var count = await provider.GetElementCountAsync(CancellationToken.None);

        Assert.False(string.IsNullOrEmpty(list));
        Assert.True(count > 0);
        Assert.Equal(1, adapter.GetRootElementCalls);
    }

    [Fact]
    public async Task ElementProvider_Exception_ReturnsEmptyAndDoesNotThrow()
    {
        var provider = new RealElementProvider(new ThrowingAdapter(), () => (IntPtr)1234);

        var list = await provider.GetElementListAsync(CancellationToken.None);
        var count = await provider.GetElementCountAsync(CancellationToken.None);

        Assert.Equal(string.Empty, list);
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ElementProvider_ZeroHwnd_ReturnsEmpty()
    {
        var adapter = new CountingAdapter();
        var provider = new RealElementProvider(adapter, () => IntPtr.Zero);

        Assert.Equal(string.Empty, await provider.GetElementListAsync(CancellationToken.None));
        Assert.Equal(0, await provider.GetElementCountAsync(CancellationToken.None));
        Assert.Equal(0, adapter.GetRootElementCalls);
    }

    // ===== GEM-P0-2: stale-cache invalidation (TTL + hwnd) =====

    [Fact]
    public async Task ElementProvider_ExportBeyondTtl_ReExports()
    {
        var adapter = new CountingAdapter();
        var provider = new RealElementProvider(adapter, () => (IntPtr)1234);

        _ = await provider.GetElementListAsync(CancellationToken.None);
        Assert.Equal(1, adapter.GetRootElementCalls);

        // TTL is 250 ms; wait comfortably past it before the next call.
        await Task.Delay(400);
        _ = await provider.GetElementCountAsync(CancellationToken.None);

        Assert.Equal(2, adapter.GetRootElementCalls);
    }

    [Fact]
    public async Task ElementProvider_WithinTtl_SingleExport()
    {
        var adapter = new CountingAdapter();
        var provider = new RealElementProvider(adapter, () => (IntPtr)1234);

        _ = await provider.GetElementListAsync(CancellationToken.None);
        _ = await provider.GetElementCountAsync(CancellationToken.None);
        _ = await provider.GetElementListAsync(CancellationToken.None);

        Assert.Equal(1, adapter.GetRootElementCalls);
    }

    [Fact]
    public async Task ElementProvider_ChangedTargetHwnd_ReExportsEvenWithinTtl()
    {
        var adapter = new CountingAdapter();
        var hwnd = (IntPtr)1234;
        var provider = new RealElementProvider(adapter, () => hwnd);

        _ = await provider.GetElementListAsync(CancellationToken.None);
        Assert.Equal(1, adapter.GetRootElementCalls);

        hwnd = (IntPtr)5678; // window switch, still inside the 250 ms TTL
        _ = await provider.GetElementCountAsync(CancellationToken.None);

        Assert.Equal(2, adapter.GetRootElementCalls);
    }
}
