// CloudJump.App - RealElementProvider.cs
// Phase 2: Real UI Automation element provider using the gated adapter.
//
// This implementation provides the IElementProvider interface for the planner
// by using the RealUIAutomationAdapter to walk the UI tree of target windows.
// It is only instantiated when SessionMode is Background or Drive (with opt-in).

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

                var hwnd = _hwndProvider();
                if (hwnd == IntPtr.Zero)
                {
                    return string.Empty;
                }

                try
                {
                    var root = _adapter.GetRootElement(hwnd);
                    if (root == null)
                    {
                        return string.Empty;
                    }

                    var result = _exporter.Export(root);
                    return result.ExportText;
                }
                catch (Exception ex)
                {
                    // Return empty list on error; the executor will handle action failures.
                    _ = ex; // silence unused variable warning (treated as error)
                    return string.Empty;
                }
            }, ct);
        }

        public Task<int> GetElementCountAsync(CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();

                var hwnd = _hwndProvider();
                if (hwnd == IntPtr.Zero)
                {
                    return 0;
                }

                try
                {
                    var root = _adapter.GetRootElement(hwnd);
                    if (root == null)
                    {
                        return 0;
                    }

                    var result = _exporter.Export(root);
                    return result.TotalNodes;
                }
                catch
                {
                    return 0;
                }
            }, ct);
        }
    }
}