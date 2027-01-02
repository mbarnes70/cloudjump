using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Uia.Tests;

/// <summary>
/// CJ-P3-10: UiaExporter must reuse ONE adapter (one CUIAutomation COM object)
/// across export calls instead of constructing a fresh adapter per call.
/// Uses the internal AdapterFactory counting seam — no real UIA COM required.
/// </summary>
public sealed class UiaExporterSharedAdapterTests
{
    private sealed class CountingAdapter : IUIAutomationAdapter
    {
        public int GetRootElementCalls;
        public IUIElement? GetRootElement(IntPtr windowHandle) { GetRootElementCalls++; return null; }
        public IUIElement? GetElementByRuntimeId(int[] runtimeId) => null;
        public bool IsPasswordElement(IUIElement element) => false;
        public Rectangle GetBoundingRectangle(IUIElement element) => Rectangle.Empty;
        public string GetControlTypeName(IUIElement element) => "Unknown";
        public string GetName(IUIElement element) => string.Empty;
        public string GetAutomationId(IUIElement element) => string.Empty;
        public long GetRuntimeIdAsLong(IUIElement element) => 0;
        public int[] GetFullRuntimeId(IUIElement element) => Array.Empty<int>();
        public bool IsOffscreen(IUIElement element) => false;
        public bool HasInteractivePatterns(IUIElement element) => false;
        public IReadOnlyList<IUIElement> GetChildren(IUIElement element) => Array.Empty<IUIElement>();
        public string? TryGetValue(IUIElement element) => null;
    }

    public UiaExporterSharedAdapterTests()
    {
        // Each test installs its own counting factory over a pristine shared instance.
        UiaExporter.ResetSharedAdapterForTests();
    }

    [Fact]
    public void ExportFromWindow_ReusesOneAdapterAcrossCalls()
    {
        var constructed = 0;
        CountingAdapter? adapter = null;
        UiaExporter.AdapterFactory = () =>
        {
            Interlocked.Increment(ref constructed);
            adapter = new CountingAdapter();
            return adapter;
        };

        try
        {
            // Two export calls must construct exactly ONE adapter.
            var r1 = UiaExporter.ExportFromWindow(IntPtr.Zero);
            var r2 = UiaExporter.ExportFromWindow(IntPtr.Zero);

            Assert.Equal(1, constructed);
            Assert.NotNull(adapter);
            Assert.Equal(2, adapter!.GetRootElementCalls); // same instance served both calls

            // Behavior unchanged: null handle → same graceful fallback output.
            Assert.Equal("UIA Tree Export: 0 elements\nCould not get root element", r1.ExportText);
            Assert.Equal(r1.ExportText, r2.ExportText);
            Assert.Equal(0, r1.TotalNodes);
            Assert.False(r1.WasTruncated);
        }
        finally
        {
            UiaExporter.ResetSharedAdapterForTests();
        }
    }

    [Fact]
    public void ExportForegroundWindow_SharesAdapterWithExportFromWindow()
    {
        var constructed = 0;
        UiaExporter.AdapterFactory = () =>
        {
            Interlocked.Increment(ref constructed);
            return new CountingAdapter();
        };

        try
        {
            _ = UiaExporter.ExportFromWindow(IntPtr.Zero);
            _ = UiaExporter.ExportForegroundWindow(); // no foreground window in test host → early return

            // Both entry points share the same lazily-created instance.
            Assert.Equal(1, constructed);
        }
        finally
        {
            UiaExporter.ResetSharedAdapterForTests();
        }
    }

    [Fact]
    public void SharedAdapter_ConcurrentCalls_ConstructExactlyOne()
    {
        var constructed = 0;
        UiaExporter.AdapterFactory = () =>
        {
            Interlocked.Increment(ref constructed);
            Thread.Sleep(20); // widen the race window
            return new CountingAdapter();
        };

        try
        {
            const int threads = 8;
            using var barrier = new Barrier(threads);
            var results = new IUIAutomationAdapter?[threads];
            var ts = new Thread[threads];
            for (int i = 0; i < threads; i++)
            {
                var idx = i;
                ts[i] = new Thread(() =>
                {
                    results[idx] = UiaExporter.GetSharedAdapter();
                    barrier.SignalAndWait();
                });
                ts[i].Start();
            }
            foreach (var t in ts) t.Join();

            Assert.Equal(1, constructed);
            Assert.All(results, r => Assert.Same(results[0], r));
        }
        finally
        {
            UiaExporter.ResetSharedAdapterForTests();
        }
    }
}
