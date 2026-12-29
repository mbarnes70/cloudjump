// CloudJump.App - RealElementProvider.cs
// Phase 2: Real UI Automation element provider using the gated adapter.
//
// This implementation provides the IElementProvider interface for the planner
// by using the RealUIAutomationAdapter to walk the UI tree of target windows.
// It is only instantiated when SessionMode is Background or Drive (with opt-in).
//
// CJ-CR-6 F3: UIA exceptions are logged to BootLog (they used to be silently
// swallowed), and the export result is cached so GetElementListAsync and
// GetElementCountAsync share one tree walk instead of each re-walking.

using System;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Brain.Planner;
using CloudJump.Uia;

namespace CloudJump.App
{
    /// <summary>
    /// Real implementation of IElementProvider that uses UI Automation
    /// to provide element lists from the target window.
    /// </summary>
    public sealed class RealElementProvider : IElementProvider
    {
        private readonly IUIAutomationAdapter _adapter;
        private readonly Func<IntPtr> _hwndProvider;
        private readonly UiaTreeExporter _exporter;
        private readonly object _cacheLock = new();
        private UiaExportResult? _cachedExport;
        private long _cachedExportTickCount;
        private IntPtr _cachedExportHwnd;

        /// <summary>
        /// GEM-P0-2: how long a cached UIA export stays valid. The provider lives
        /// for the whole session, so without expiry turns 2..N would observe turn
        /// 1's stale element tree and never see the result of their own actions.
        /// </summary>
        private static readonly long CacheTtlMilliseconds = 250;

        /// <summary>
        /// Creates a new RealElementProvider.
        /// </summary>
        /// <param name="adapter">The UI Automation adapter (created via reflection from RealUIAutomationAdapter).</param>
        /// <param name="hwndProvider">Function that returns the target window handle.</param>
        public RealElementProvider(IUIAutomationAdapter adapter, Func<IntPtr> hwndProvider)
        {
            _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
            _hwndProvider = hwndProvider ?? throw new ArgumentNullException(nameof(hwndProvider));
            _exporter = new UiaTreeExporter(adapter);
        }

        public Task<string> GetElementListAsync(CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var export = GetExportResult();
                return export?.ExportText ?? string.Empty;
            }, ct);
        }

        public Task<int> GetElementCountAsync(CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var export = GetExportResult();
                return export?.TotalNodes ?? 0;
            }, ct);
        }

        /// <summary>
        /// CJ-CR-6 F3: performs the UIA tree walk once and caches the result, so
        /// a list call followed by a count call does not walk the tree twice.
        /// GEM-P0-2: the cache is invalidated when it is older than the TTL
        /// (Environment.TickCount64) or when the resolved target hwnd differs
        /// from the hwnd the cached export was built for, so a long-lived
        /// provider still observes fresh element trees across turns and window
        /// switches. UIA exceptions are logged to BootLog instead of being
        /// swallowed, and null is returned so callers fall back to the empty
        /// behavior.
        /// </summary>
        private UiaExportResult? GetExportResult()
        {
            lock (_cacheLock)
            {
                var hwnd = _hwndProvider();
                if (hwnd == IntPtr.Zero)
                {
                    _cachedExport = null;
                    return null;
                }

                if (_cachedExport is not null
                    && hwnd == _cachedExportHwnd
                    && Environment.TickCount64 - _cachedExportTickCount < CacheTtlMilliseconds)
                {
                    return _cachedExport;
                }

                try
                {
                    var root = _adapter.GetRootElement(hwnd);
                    if (root == null)
                    {
                        return null;
                    }

                    var result = _exporter.Export(root);
                    _cachedExport = result;
                    _cachedExportTickCount = Environment.TickCount64;
                    _cachedExportHwnd = hwnd;
                    return result;
                }
                catch (Exception ex)
                {
                    // Return empty on error; the executor handles action failures.
                    // CJ-CR-6 F3: no longer silent — record it in the boot log.
                    BootLog.Info($"[element-provider] UIA tree walk failed (hwnd=0x{hwnd.ToInt64():X}): {ex.GetType().Name}: {ex.Message}");
                    return null;
                }
            }
        }
    }
}
