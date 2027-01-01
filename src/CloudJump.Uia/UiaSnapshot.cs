using System;
using System.Collections.Generic;
using System.Drawing;

namespace CloudJump.Uia;

/// <summary>
/// FIX CJ-P1-5: a unified element snapshot — the single <see cref="UiaNode"/>
/// list the model SAW, captured once per action-batch. Actions resolve "#N"
/// against this cached snapshot instead of re-exporting the (possibly changed)
/// tree at execution time, so the acted-on element is the element that was
/// presented to the model.
/// </summary>
public sealed class UiaSnapshot
{
    private readonly IUIAutomationAdapter _adapter;

    /// <summary>The window handle the snapshot was captured from.</summary>
    public IntPtr WindowHandle { get; }

    /// <summary>When the snapshot was captured.</summary>
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>The exported nodes (1-based <see cref="UiaNode.Index"/>).</summary>
    public IReadOnlyList<UiaNode> Nodes { get; }

    public UiaSnapshot(IUIAutomationAdapter adapter, IntPtr windowHandle, IReadOnlyList<UiaNode> nodes)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        WindowHandle = windowHandle;
        Nodes = nodes ?? throw new ArgumentNullException(nameof(nodes));
    }

    /// <summary>1-based node lookup matching the "#N" references the model sees.</summary>
    public UiaNode? GetNode(int index)
    {
        if (index < 1 || index > Nodes.Count) return null;
        return Nodes[index - 1];
    }

    /// <summary>
    /// Resolves the live element for "#N" from this snapshot:
    /// re-finds it by its FULL runtime ID under the snapshot's window
    /// (CJ-P0-4), then re-verifies the identity before returning. Returns null
    /// (never a wrong element) if the reference is stale, the element vanished,
    /// or it became a password element (fail closed).
    /// </summary>
    public IUIElement? ResolveElement(int index)
    {
        var node = GetNode(index);
        if (node is null) return null;

        // Prefer the full runtime ID (CJ-P0-4); fall back to the 2-int decoding
        // of the legacy long only for nodes created before the fix.
        int[] runtimeId = node.RuntimeIdFull is { Length: > 0 } full
            ? full
            : RuntimeIdFromLong(node.RuntimeId);

        IUIElement? element;
        try { element = _adapter.GetElementByRuntimeId(runtimeId); }
        catch { return null; }
        if (element is null) return null;

        // Identity re-check: the live element must still carry the same
        // full runtime ID, otherwise the ref is stale.
        try
        {
            int[] currentRuntimeId = _adapter.GetFullRuntimeId(element);
            if (!RuntimeIdsEqual(currentRuntimeId, runtimeId))
                return null;
        }
        catch
        {
            return null;
        }

        // Password exclusion holds at action time too (defense in depth).
        try
        {
            if (_adapter.IsPasswordElement(element))
                return null;
        }
        catch
        {
            return null; // fail closed on unknown (P2-4 semantics)
        }

        return element;
    }

    internal static int[] RuntimeIdFromLong(long runtimeId) => new[]
    {
        (int)(runtimeId >> 32),
        unchecked((int)(runtimeId & 0xFFFFFFFF))
    };

    private static bool RuntimeIdsEqual(int[] a, int[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}

/// <summary>
/// FIX CJ-P1-5 / CJ-P1-12: cache of <see cref="UiaSnapshot"/>s per target
/// window. One snapshot is captured per action-batch and reused for every
/// action in the batch (same list the model rendered from), so element
/// references stay valid within a run and the tree is not re-walked on every
/// action. Snapshots expire after <see cref="_timeToLive"/> or an explicit
/// <see cref="Invalidate"/>/<see cref="BeginBatch"/>.
/// </summary>
public sealed class UiaSnapshotCache
{
    /// <summary>Default freshness window for a cached snapshot.</summary>
    public static readonly TimeSpan DefaultTimeToLive = TimeSpan.FromSeconds(2);

    private readonly IUIAutomationAdapter _adapter;
    private readonly TimeSpan _timeToLive;
    private readonly object _gate = new();
    private readonly Dictionary<IntPtr, UiaSnapshot> _cache = new();

    /// <summary>Test/diagnostics hook: how many real exports were performed.</summary>
    public int ExportCount { get; private set; }

    /// <summary>Test/diagnostics hook: how many requests were served from cache.</summary>
    public int CacheHits { get; private set; }

    public UiaSnapshotCache(IUIAutomationAdapter adapter, TimeSpan? timeToLive = null)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _timeToLive = timeToLive ?? DefaultTimeToLive;
    }

    /// <summary>
    /// Marks the start of a new action-batch: all cached snapshots are
    /// dropped, so the next <see cref="GetSnapshot"/> captures a fresh one and
    /// every action in the batch resolves against that single snapshot.
    /// </summary>
    public void BeginBatch()
    {
        lock (_gate) _cache.Clear();
    }

    /// <summary>Invalidates the cached snapshot for one window (or all).</summary>
    public void Invalidate(IntPtr? windowHandle = null)
    {
        lock (_gate)
        {
            if (windowHandle is IntPtr hwnd) _cache.Remove(hwnd);
            else _cache.Clear();
        }
    }

    /// <summary>
    /// Returns the cached snapshot for the window if it is fresh; otherwise
    /// exports once via <see cref="UiaTreeExporter.ExportNodes"/> (the unified
    /// path, CJ-P1-5) and caches it. Returns null when no window root exists.
    /// </summary>
    public UiaSnapshot? GetSnapshot(IntPtr windowHandle, UiaTreeWalkOptions? options = null)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(windowHandle, out var cached) &&
                DateTimeOffset.UtcNow - cached.CreatedAt < _timeToLive)
            {
                CacheHits++;
                return cached;
            }
        }

        var root = _adapter.GetRootElement(windowHandle);
        if (root is null) return null;

        var nodes = new UiaTreeExporter(_adapter).ExportNodes(root, options);
        var snapshot = new UiaSnapshot(_adapter, windowHandle, nodes);

        lock (_gate)
        {
            ExportCount++;
            _cache[windowHandle] = snapshot;
        }
        return snapshot;
    }
}
