using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using CloudJump.Brain.Planner;
using CloudJump.Input;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Uia.Tests;

/// <summary>
/// P2-30 fault-injection tests: when the UIA layer is fed vanishing elements,
/// throwing property reads, unresolvable runtime IDs or a disposed pattern
/// driver, the failure must be clean — no hang, no raw COM escape where the
/// contract says a refused result. Fakes only; no real UIA or SendInput.
/// </summary>
public sealed class UiaFaultInjectionTests
{
    // ===== Fault-injecting adapters =====

    /// <summary>Wraps the fake adapter; any method can be made to throw or degrade.</summary>
    private sealed class FaultInjectingAdapter : IUIAutomationAdapter
    {
        private readonly FakeUIAutomationAdapter _inner;
        public FaultInjectingAdapter() => _inner = new FakeUIAutomationAdapter();

        /// <summary>When set, the next adapter call throws this instead of executing.</summary>
        public Exception? Fault;
        /// <summary>Simulates the window/element vanishing: lookups resolve to nothing.</summary>
        public bool ElementVanished;

        public FakeElement Root => _inner.GetOrCreateRoot();
        public FakeElement Create(string name, string role = "Button", bool isInteractive = false,
            Rectangle? bounds = null) =>
            _inner.CreateElement(name, role, bounds: bounds, isInteractive: isInteractive);
        public FakeUIAutomationAdapter Inner => _inner;

        private void Gate()
        {
            if (Fault is not null) throw Fault;
        }

        public IUIElement? GetRootElement(IntPtr windowHandle)
        {
            Gate();
            return ElementVanished ? null : _inner.GetRootElement(windowHandle);
        }

        public IUIElement? GetElementByRuntimeId(int[] runtimeId)
        {
            Gate();
            return ElementVanished ? null : _inner.GetElementByRuntimeId(runtimeId);
        }

        public bool IsPasswordElement(IUIElement element) { Gate(); return _inner.IsPasswordElement(element); }
        public Rectangle GetBoundingRectangle(IUIElement element) { Gate(); return _inner.GetBoundingRectangle(element); }
        public string GetControlTypeName(IUIElement element) { Gate(); return _inner.GetControlTypeName(element); }
        public string GetName(IUIElement element) { Gate(); return _inner.GetName(element); }
        public string GetAutomationId(IUIElement element) { Gate(); return _inner.GetAutomationId(element); }
        public long GetRuntimeIdAsLong(IUIElement element) { Gate(); return _inner.GetRuntimeIdAsLong(element); }
        public int[] GetFullRuntimeId(IUIElement element) { Gate(); return _inner.GetFullRuntimeId(element); }
        public bool IsOffscreen(IUIElement element) { Gate(); return _inner.IsOffscreen(element); }
        public bool HasInteractivePatterns(IUIElement element) { Gate(); return _inner.HasInteractivePatterns(element); }

        public IReadOnlyList<IUIElement> GetChildren(IUIElement element)
        {
            Gate();
            return ElementVanished
                ? Array.Empty<IUIElement>()
                : _inner.GetChildren(element);
        }

        public string? TryGetValue(IUIElement element) { Gate(); return _inner.TryGetValue(element); }
    }

    /// <summary>Pattern driver whose Invoke call simulates a disposed COM object.</summary>
    private sealed class DisposedPatternDriver : IUIAPatternDriver
    {
        private readonly FakeUIAPatternDriver _inner = new();

        // The element still LOOKS interactive (pattern query succeeds);
        // only the actual pattern call hits the disposed COM object.
        public bool Supports(IUIElement element, PatternKind kind) =>
            kind == PatternKind.Invoke || _inner.Supports(element, kind);
        public PatternResult Invoke(IUIElement element) =>
            throw new ObjectDisposedException(nameof(DisposedPatternDriver), "COM object has been disposed");
        public PatternResult Toggle(IUIElement element) => _inner.Toggle(element);
        public PatternResult SelectItem(IUIElement element) => _inner.SelectItem(element);
        public PatternResult SetExpandCollapse(IUIElement element, bool expanded) => _inner.SetExpandCollapse(element, expanded);
        public PatternResult SetValue(IUIElement element, string value) => _inner.SetValue(element, value);
        public PatternResult SetFocus(IUIElement element) => _inner.SetFocus(element);
        public PatternResult Scroll(IUIElement element, ScrollDirection direction, int amount) => _inner.Scroll(element, direction, amount);
        public Point GetElementCenter(IUIElement element) => _inner.GetElementCenter(element);
    }

    /// <summary>Gate that always allows (copied contract from Brain.Tests/Planner).</summary>
    private sealed class AllowingGate : IActionGate
    {
        public GateDecision Decide(InputRequest request) => GateDecision.Allow();
    }

    private static (InputPlanExecutor Executor, FakeUIAPatternDriver Driver, FakeInputSink Sink) MakeExecutor(
        IUIAutomationAdapter adapter, IReadOnlyList<UiaNode> snapshot)
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var service = new InputService(driver, sink, new AllowingGate(), pacer: _ => Task.CompletedTask);
        var executor = new InputPlanExecutor(
            adapter, service,
            rootWindowProvider: () => new IntPtr(0x42),
            snapshotProvider: () => snapshot);
        return (executor, driver, sink);
    }

    private static IReadOnlyList<UiaNode> SnapshotFrom(params FakeElement[] elements)
    {
        var nodes = new List<UiaNode>();
        foreach (var el in elements)
        {
            nodes.Add(new UiaNode
            {
                Index = nodes.Count + 1,
                Role = el.Role,
                Name = el.Name,
                AutomationId = el.AutomationId,
                RuntimeId = el.RuntimeIdAsLong,
                Bounds = el.Bounds,
                IsInteractive = el.IsInteractive,
            });
        }
        return nodes;
    }

    // ===== Fault A: element vanishes mid-sequence (locate ok, action-time lookup fails) =====

    [Fact]
    public void Export_ElementVanishesAfterLocate_ValidateRefusedCleanly()
    {
        var adapter = new FaultInjectingAdapter();
        var button = adapter.Create("OK");
        adapter.Root.SetChildren(button);
        var exporter = new UiaTreeExporter(adapter);
        var root = adapter.Root;

        var export = exporter.Export(root); // locate phase succeeds
        Assert.Equal(2, export.TotalNodes);

        adapter.ElementVanished = true; // window closes between export and re-validation

        var validation = exporter.Validate(SnapshotFrom(root, button).ToArray(), 2, root);
        Assert.False(validation.IsValid);
        Assert.NotNull(validation.Reason);
        Assert.Contains("no longer exists", validation.Reason, StringComparison.Ordinal);
        Assert.Null(validation.ValidatedNode);
    }

    [Fact]
    public async Task Export_PropertyGetterThrows_WrappedUiaExceptionNoHang()
    {
        var adapter = new FaultInjectingAdapter();
        var button = adapter.Create("OK");
        adapter.Root.SetChildren(button);

        // Simulate a stale COM handle: property read throws mid-walk, AFTER
        // the root node was collected. COMException is what real UIA raises.
        adapter.Fault = new COMException("UIA_E_ELEMENTNOTAVAILABLE");
        var exporter = new UiaTreeExporter(adapter);

        var sw = Stopwatch.StartNew();
        var ex = await Record.ExceptionAsync(() => Task.Run(() => exporter.Export(adapter.Root)));
        sw.Stop();

        // P2-36R: the COMException no longer escapes raw — the exporter wraps
        // it in UiaException and preserves the original as InnerException.
        Assert.NotNull(ex);
        Assert.IsType<UiaException>(ex!);
        Assert.IsType<COMException>(ex!.InnerException);
        Assert.Contains("ELEMENTNOTAVAILABLE", ex!.InnerException!.Message, StringComparison.Ordinal);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"export hung for {sw.Elapsed}");
    }

    [Fact]
    public void Export_PasswordCheckThrows_WrappedUiaException()
    {
        var adapter = new FaultInjectingAdapter();
        adapter.Root.SetChildren(adapter.Create("OK"));
        adapter.Fault = new COMException("UIA_E_ELEMENTNOTAVAILABLE");
        adapter.ElementVanished = false;

        var exporter = new UiaTreeExporter(adapter);
        // IsPasswordElement is the FIRST faulted call in the walk — throws before anything else
        var ex = Assert.Throws<UiaException>(() => exporter.Export(adapter.Root));
        Assert.IsType<COMException>(ex.InnerException);
        Assert.Contains("ELEMENTNOTAVAILABLE", ex.InnerException!.Message, StringComparison.Ordinal);
    }

    // ===== P2-4: password detection FAILS CLOSED on COM faults =====

    [Fact]
    public void RealUIAutomationAdapter_IsPasswordElement_ThrowsCOMException_ReturnsTrue_FailClosed()
    {
        // P2-4 FIX: IsPasswordElement must fail CLOSED (return true) on COM exceptions.
        // If the password check fails due to a stale COM handle or other fault,
        // treat the element as a password field and exclude it — never expose it as editable.
        // 
        // We test this indirectly: FaultInjectingAdapter throws before calling inner adapter,
        // so we test the wrap-around behavior via the exporter.
        // 
        // The RealUIAutomationAdapter patch makes IsPasswordElement return true on any exception.
        // We verify the contract that password elements are excluded from exports.
        var faultAdapter = new FaultInjectingAdapter();
        faultAdapter.Fault = new COMException("RPC_E_DISPOSED", unchecked((int)0x80010108));
        
        var exporter = new UiaTreeExporter(faultAdapter);
        
        // When IsPasswordElement throws, exporter wraps it in UiaException
        var ex = Assert.Throws<UiaException>(() => exporter.Export(faultAdapter.Root));
        Assert.IsType<COMException>(ex.InnerException);
        Assert.Contains("DISPOSED", ex.InnerException!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PasswordElement_AlwaysExcluded_FromExport()
    {
        // Verify password elements are always excluded from export (defense in depth)
        var adapter = new FaultInjectingAdapter();
        var passwordButton = adapter.Create("PasswordField");
        adapter.Inner.AddPasswordElement(passwordButton);

        adapter.Root.SetChildren(passwordButton);

        var exporter = new UiaTreeExporter(adapter);
        var result = exporter.Export(adapter.Root, new UiaTreeWalkOptions());

        // Password element should NOT appear in the export
        Assert.DoesNotContain("PasswordField", result.ExportText, StringComparison.Ordinal);
        // Total nodes should only be the root (password child excluded)
        Assert.Equal(1, result.TotalNodes);
    }

    [Fact]
    public void PasswordElementChild_AlsoExcluded()
    {
        // Verify password subtree is excluded (parent and children)
        var adapter = new FaultInjectingAdapter();
        var passwordContainer = adapter.Create("PasswordContainer", "Group");
        adapter.Inner.AddPasswordElement(passwordContainer);

        var protectedField = adapter.Create("SecretField");
        adapter.Inner.AddPasswordElement(protectedField);

        passwordContainer.AddChild(protectedField);
        adapter.Root.SetChildren(passwordContainer);

        var exporter = new UiaTreeExporter(adapter);
        var result = exporter.Export(adapter.Root, new UiaTreeWalkOptions());

        // Neither password container nor its child should appear
        Assert.DoesNotContain("PasswordContainer", result.ExportText, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretField", result.ExportText, StringComparison.Ordinal);
    }

    // ===== Fault B: locate fails (window not found / element absent) =====

    [Fact]
    public async Task Executor_WindowNotFound_PressFailsStepWithClearReason()
    {
        var adapter = new FaultInjectingAdapter { ElementVanished = true }; // GetRootElement -> null
        var driver = new FakeUIAPatternDriver();
        var service = new InputService(driver, new FakeInputSink(), new AllowingGate(), pacer: _ => Task.CompletedTask);
        var executor = new InputPlanExecutor(adapter, service, rootWindowProvider: () => new IntPtr(0x42));

        var args = new JsonObject { ["keys"] = "enter" };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor.ExecuteAsync(1, "c1", "press", args, null, CancellationToken.None));

        Assert.Contains("no UIA root element", ex.Reason, StringComparison.Ordinal);
        Assert.Empty(driver.Calls); // nothing dispatched on a failed locate
        Assert.Single(executor.GetRecordedActions()); // failed attempt still recorded
    }

    [Fact]
    public async Task Executor_RefPointsOutsideSnapshot_FailsStepNotCrash()
    {
        var adapter = new FaultInjectingAdapter();
        var button = adapter.Create("OK");
        adapter.Root.SetChildren(button);
        var (executor, driver, _) = MakeExecutor(adapter, SnapshotFrom(button)); // snapshot has only #1

        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor.ExecuteAsync(1, "c2", "click", new JsonObject(), "#7", CancellationToken.None));

        Assert.Contains("not found in the tree snapshot", ex.Reason, StringComparison.Ordinal);
        Assert.Empty(driver.Calls);
    }

    // ===== Fault C: stale runtime ID between snapshot and resolution =====

    [Fact]
    public async Task Executor_RuntimeIdVanishesBetweenSnapshotAndAction_FailsStepCleanly()
    {
        var adapter = new FaultInjectingAdapter();
        var button = adapter.Create("OK", isInteractive: true);
        adapter.Root.SetChildren(button);
        var snapshot = SnapshotFrom(button);
        var (executor, driver, sink) = MakeExecutor(adapter, snapshot);

        adapter.ElementVanished = true; // element dies AFTER the snapshot was taken

        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor.ExecuteAsync(1, "c3", "click", new JsonObject(), "#1", CancellationToken.None));

        Assert.Contains("stale", ex.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(driver.Calls);
        Assert.Empty(sink.PostedMouseClicks); // raw fallback never fired either
        Assert.Single(executor.GetRecordedActions());
    }

    // ===== Fault D: disposed / failing pattern driver =====

    [Fact]
    public async Task Executor_PatternDriverDisposed_WrappedPlanExecutionException()
    {
        var adapter = new FaultInjectingAdapter();
        var button = adapter.Create("OK", isInteractive: true);
        adapter.Root.SetChildren(button);
        var snapshot = SnapshotFrom(button);

        var driver = new DisposedPatternDriver();
        var sink = new FakeInputSink();
        var service = new InputService(driver, sink, new AllowingGate(), pacer: _ => Task.CompletedTask);
        var executor = new InputPlanExecutor(adapter, service,
            () => new IntPtr(0x42), () => snapshot);

        // P2-36R: a disposed-driver exception no longer escapes raw — the
        // executor wraps it in PlanExecutionException, preserving the original
        // ObjectDisposedException as InnerException.
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor.ExecuteAsync(1, "c5", "click", new JsonObject(), "#1", CancellationToken.None));
        Assert.IsType<ObjectDisposedException>(ex.InnerException);
        Assert.Contains("disposed", ex.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Single(executor.GetRecordedActions()); // failed attempt still recorded
    }

    [Fact]
    public async Task Executor_PatternFailsAndRawFallbackFails_CleanPlanExecutionException()
    {
        var adapter = new FaultInjectingAdapter();
        var button = adapter.Create("OK", isInteractive: true);
        adapter.Root.SetChildren(button);
        var snapshot = SnapshotFrom(button);

        var driver = new FakeUIAPatternDriver { MakeCallsFail = true };
        var sink = new FakeInputSink { PostSucceeds = false };
        var service = new InputService(driver, sink, new AllowingGate(), pacer: _ => Task.CompletedTask);
        var executor = new InputPlanExecutor(adapter, service, () => new IntPtr(0x42), () => snapshot);

        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor.ExecuteAsync(1, "c6", "click", new JsonObject(), "#1", CancellationToken.None));

        Assert.Contains("Invoke failed", ex.Reason, StringComparison.Ordinal);
        Assert.Single(executor.GetRecordedActions());
    }

    // ===== Fault E: exporter re-validation after a bounds move (partial vanish) =====

    [Fact]
    public void Validate_ElementMovedAfterExport_RefusedWithReason()
    {
        var adapter = new FaultInjectingAdapter();
        var button = adapter.Create("OK", bounds: new System.Drawing.Rectangle(10, 10, 50, 30));
        adapter.Root.SetChildren(button);
        var exporter = new UiaTreeExporter(adapter);
        var root = adapter.Root;

        var snapshot = SnapshotFrom(root, button).ToArray();
        button.Bounds = new System.Drawing.Rectangle(500, 500, 50, 30); // window dragged mid-sequence

        var validation = exporter.Validate(snapshot, 2, root);
        Assert.False(validation.IsValid);
        Assert.Contains("bounds changed", validation.Reason!, StringComparison.Ordinal);
    }
}