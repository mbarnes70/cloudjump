using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace CloudJump.Uia;

/// <summary>
/// Public API for read-only UIA tree export.
/// This class is PURELY READ-ONLY — it only reads the UIA tree, never injects input.
/// </summary>
public static class UiaExporter
{
    /// <summary>
    /// CJ-P3-10: ONE lazily-created adapter instance is reused across export calls
    /// instead of constructing a fresh CUIAutomation COM object per call.
    ///
    /// Thread-safety note: CUIAutomation is an in-proc COM object documented as usable
    /// from multiple threads; <see cref="RealUIAutomationAdapter"/> keeps no mutable
    /// state (all fields are readonly, per-call state lives in <see cref="UiaTreeExporter"/>),
    /// so concurrent export calls share the instance safely. The custom <see cref="ResettableLazy{T}"/>
    /// guarantees a single instance under races and exposes a test-only Reset.
    ///
    /// Dispose policy: the adapter does not implement IDisposable (the COM RCW is
    /// process-lifetime), so the shared instance is intentionally never disposed per-export.
    ///
    /// Test seam: internal replaceable factory so tests can count construction
    /// without touching real UIA COM.
    /// </summary>
    internal static Func<IUIAutomationAdapter> AdapterFactory { get; set; } =
        () => new RealUIAutomationAdapter();

    private static readonly ResettableLazy<IUIAutomationAdapter> SharedAdapter =
        new(() => AdapterFactory());

    internal static IUIAutomationAdapter GetSharedAdapter() => SharedAdapter.Value;

    /// <summary>Test-only: discard the shared instance and re-create it with the
    /// current <see cref="AdapterFactory"/> on next use. Never called by production code.</summary>
    internal static void ResetSharedAdapterForTests() => SharedAdapter.Reset();

    /// <summary>Minimal thread-safe lazy with an explicit Reset for tests.</summary>
    private sealed class ResettableLazy<T> where T : class
    {
        private readonly Func<T> _factory;
        private T? _value;
        private bool _initialized;

        public ResettableLazy(Func<T> factory) => _factory = factory;

        public T Value
        {
            get
            {
                if (_initialized) return _value!;
                lock (this)
                {
                    if (!_initialized)
                    {
                        _value = _factory();
                        _initialized = true;
                    }
                    return _value!;
                }
            }
        }

        public bool IsValueCreated => _initialized;

        public void Reset()
        {
            lock (this)
            {
                _value = null;
                _initialized = false;
            }
        }
    }

    /// <summary>
    /// Exports the control-view subtree starting from the foreground window.
    /// This is a convenience method for walking the tree from the active window.
    /// </summary>
    /// <param name="options">Optional walk configuration.</param>
    /// <returns>Export result with formatted text.</returns>
    public static UiaExportResult ExportForegroundWindow(UiaTreeWalkOptions? options = null)
    {
        var optionsOrDefault = options ?? new UiaTreeWalkOptions();
        var adapter = GetSharedAdapter(); // CJ-P3-10: shared instance, not per-call

        // Get foreground window handle
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return new UiaExportResult
            {
                ExportText = "UIA Tree Export: 0 elements\nNo active window found",
                TotalNodes = 0,
                WasTruncated = false
            };
        }

        var root = adapter.GetRootElement(hwnd);
        if (root == null)
        {
            return new UiaExportResult
            {
                ExportText = "UIA Tree Export: 0 elements\nCould not get root element",
                TotalNodes = 0,
                WasTruncated = false
            };
        }

        var exporter = new UiaTreeExporter(adapter);
        return exporter.Export(root, optionsOrDefault);
    }

    /// <summary>
    /// Exports the control-view subtree from a given window handle.
    /// </summary>
    /// <param name="windowHandle">The window handle to start from.</param>
    /// <param name="options">Optional walk configuration.</param>
    /// <returns>Export result with formatted text.</returns>
    public static UiaExportResult ExportFromWindow(IntPtr windowHandle, UiaTreeWalkOptions? options = null)
    {
        var optionsOrDefault = options ?? new UiaTreeWalkOptions();
        var adapter = GetSharedAdapter(); // CJ-P3-10: shared instance, not per-call

        var root = adapter.GetRootElement(windowHandle);
        if (root == null)
        {
            return new UiaExportResult
            {
                ExportText = "UIA Tree Export: 0 elements\nCould not get root element",
                TotalNodes = 0,
                WasTruncated = false
            };
        }

        var exporter = new UiaTreeExporter(adapter);
        return exporter.Export(root, optionsOrDefault);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}