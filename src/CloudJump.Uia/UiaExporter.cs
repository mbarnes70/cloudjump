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
    /// Exports the control-view subtree starting from the foreground window.
    /// This is a convenience method for walking the tree from the active window.
    /// </summary>
    /// <param name="options">Optional walk configuration.</param>
    /// <returns>Export result with formatted text.</returns>
    public static UiaExportResult ExportForegroundWindow(UiaTreeWalkOptions? options = null)
    {
        var optionsOrDefault = options ?? new UiaTreeWalkOptions();
        var adapter = new RealUIAutomationAdapter();
        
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
        var adapter = new RealUIAutomationAdapter();
        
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