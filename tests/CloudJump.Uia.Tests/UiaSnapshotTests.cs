using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Uia.Tests;

/// <summary>
/// CJ-P0-4 + CJ-P1-5 + CJ-P1-12: full runtime-ID identity, unified snapshot
/// and per-action-batch snapshot cache.
/// </summary>
public sealed class UiaSnapshotTests
{
    private static FakeUIAutomationAdapter BuildTree(
        out FakeUIAutomationAdapter adapter, out FakeElement button)
    {
        adapter = new FakeUIAutomationAdapter();
        var root = adapter.GetOrCreateRoot();
        button = adapter.CreateElement("OK", "Button", "btnOk",
            new Rectangle(10, 20, 30, 40), isInteractive: true);
        root.SetChildren(button);
        return adapter;
    }

    // ===== CJ-P0-4: full runtime ID stored in nodes =====

    [Fact]
    public void Export_StoresFullRuntimeIdArrayOnEveryNode()
    {
        BuildTree(out var adapter, out var button);
        var exporter = new UiaTreeExporter(adapter);
        var root = adapter.GetOrCreateRoot();

        var nodes = exporter.ExportNodes(root);

        Assert.Equal(2, nodes.Count);
        var expected = new[]
        {
            (int)(button.RuntimeIdAsLong >> 32),
            unchecked((int)(button.RuntimeIdAsLong & 0xFFFFFFFF))
        };
        Assert.Equal(expected, nodes[1].RuntimeIdFull);
        // Long form is kept for wire compatibility and must round-trip.
        Assert.Equal(button.RuntimeIdAsLong, nodes[1].RuntimeId);
    }

    [Fact]
    public void ExportNodes_MatchesExportFormat()
    {
        BuildTree(out var adapter, out _);
        var exporter = new UiaTreeExporter(adapter);
        var root = adapter.GetOrCreateRoot();

        var nodes = exporter.ExportNodes(root);
        var export = exporter.Export(root);

        Assert.Equal(export.TotalNodes, nodes.Count);
    }

    // ===== CJ-P0-4: Validate compares FULL runtime IDs =====

    [Fact]
    public void Validate_FullRuntimeIdChangedWithSameLong_IsRefused()
    {
        // The legacy truncation bug: two different elements could share the
        // same 2-int-truncated long. Changing ONLY the full array must be caught.
        BuildTree(out var adapter, out var button);
        var exporter = new UiaTreeExporter(adapter);
        var root = adapter.GetOrCreateRoot();

        var nodes = exporter.ExportNodes(root);

        var tampered = nodes.Select(n => n.Index == 2
            ? new UiaNode
            {
                Index = n.Index, Role = n.Role, Name = n.Name,
                AutomationId = n.AutomationId,
                RuntimeIdFull = new[] { n.RuntimeIdFull[0], n.RuntimeIdFull[1] + 1000 },
                RuntimeId = n.RuntimeId, // same long — old code would accept
                Bounds = n.Bounds, IsInteractive = n.IsInteractive
            }
            : n).ToList();

        var result = new UiaTreeExporter(adapter).Validate(tampered, 2, root);
        Assert.False(result.IsValid);
        // The unchanged (truncated) long alone must NOT count as a match.
        Assert.NotNull(result.Reason);
    }

    // ===== CJ-P1-5: snapshot resolves the element the model saw =====

    [Fact]
    public void Snapshot_ResolveElement_ReturnsLiveElementForValidIndex()
    {
        BuildTree(out var adapter, out var okButton);
        var root = adapter.GetOrCreateRoot();
        var exporter = new UiaTreeExporter(adapter);

        var nodes = exporter.ExportNodes(root);
        var snapshot = new UiaSnapshot(adapter, new IntPtr(1234), nodes);

        var resolved = snapshot.ResolveElement(2); // "#2" = OK button
        Assert.NotNull(resolved);
        Assert.Same(okButton, resolved);
    }

    [Fact]
    public void Snapshot_ResolveElement_OutOfRange_ReturnsNull()
    {
        BuildTree(out var adapter, out _);
        var nodes = new UiaTreeExporter(adapter).ExportNodes(adapter.GetOrCreateRoot());
        var snapshot = new UiaSnapshot(adapter, new IntPtr(1), nodes);

        Assert.Null(snapshot.ResolveElement(0));
        Assert.Null(snapshot.ResolveElement(3));
        Assert.Null(snapshot.ResolveElement(-1));
    }

    [Fact]
    public void Snapshot_ResolveElement_PasswordElement_FailsClosed()
    {
        BuildTree(out var adapter, out var button);
        adapter.AddPasswordElement(button);
        var nodes = new UiaTreeExporter(adapter).ExportNodes(adapter.GetOrCreateRoot());
        var snapshot = new UiaSnapshot(adapter, new IntPtr(1), nodes);

        // Element exists in the snapshot but became a password field:
        // resolve must refuse rather than return it (defense in depth).
        Assert.Null(snapshot.ResolveElement(2));
    }

    [Fact]
    public void Snapshot_ResolveElement_StaleFullRuntimeId_ReturnsNull()
    {
        // Element removed and a DIFFERENT element now occupies the ref:
        // identity re-check must refuse to return the wrong control.
        BuildTree(out var adapter, out var button);
        var nodes = new UiaTreeExporter(adapter).ExportNodes(adapter.GetOrCreateRoot());

        adapter.RemoveElement(button);

        var snapshot = new UiaSnapshot(adapter, new IntPtr(1), nodes);
        Assert.Null(snapshot.ResolveElement(2));
    }

    // ===== CJ-P1-12: snapshot cache — one export per action-batch =====

    [Fact]
    public void SnapshotCache_SecondGetIsServedFromCache()
    {
        BuildTree(out var adapter, out _);
        var cache = new UiaSnapshotCache(adapter, TimeSpan.FromSeconds(60));
        var hwnd = new IntPtr(777);

        var first = cache.GetSnapshot(hwnd);
        var second = cache.GetSnapshot(hwnd);

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Equal(1, cache.ExportCount);
        Assert.Equal(1, cache.CacheHits);
        Assert.Same(first!.Nodes, second!.Nodes);
    }

    [Fact]
    public void SnapshotCache_Expiry_ReExports()
    {
        BuildTree(out var adapter, out _);
        var cache = new UiaSnapshotCache(adapter, TimeSpan.Zero); // always expired
        var hwnd = new IntPtr(888);

        var first = cache.GetSnapshot(hwnd);
        var second = cache.GetSnapshot(hwnd);

        Assert.NotSame(first, second);
        Assert.Equal(2, cache.ExportCount);
        Assert.Equal(0, cache.CacheHits);
    }

    [Fact]
    public void SnapshotCache_BeginBatch_ForcesFreshSnapshot()
    {
        BuildTree(out var adapter, out _);
        var cache = new UiaSnapshotCache(adapter, TimeSpan.FromSeconds(60));
        var hwnd = new IntPtr(999);

        var before = cache.GetSnapshot(hwnd);
        cache.BeginBatch(); // new action-batch
        var after = cache.GetSnapshot(hwnd);

        Assert.NotSame(before, after);
        Assert.Equal(2, cache.ExportCount);
    }

    [Fact]
    public void SnapshotCache_InvalidateWindow_OnlyAffectsThatWindow()
    {
        BuildTree(out var adapter, out _);
        var cache = new UiaSnapshotCache(adapter, TimeSpan.FromSeconds(60));

        var a = cache.GetSnapshot(new IntPtr(1));
        var b = cache.GetSnapshot(new IntPtr(2));

        cache.Invalidate(new IntPtr(1));

        var a2 = cache.GetSnapshot(new IntPtr(1));
        var b2 = cache.GetSnapshot(new IntPtr(2));

        Assert.NotSame(a, a2);
        Assert.Same(b, b2);
        Assert.Equal(3, cache.ExportCount);
        Assert.Equal(1, cache.CacheHits);
    }
}
