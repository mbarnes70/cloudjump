using System;
using System.Drawing;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace CloudJump.Uia;

/// <summary>
/// Typed-COM seam for pattern operations on the real adapter's native elements.
///
/// CloudJump.Input resolves a native COM element reflectively (its
/// FieldHandleField seam) but must not reference Interop.UIAutomationClient,
/// and 'dynamic' late-binding cannot work here: the RCW's runtime type is
/// System.__ComObject exposing only IDynamicInterfaceCastable, and UIA COM
/// offers no IDispatch — the DLR binder finds no members, so every dynamic
/// call failed at runtime (the Phase-2 live drive caught it: Supports()
/// false for every element, "element has no bounds"). This bridge lives in
/// CloudJump.Uia, which already owns the interop reference, so the cast and
/// the typed COM calls compile cleanly.
/// </summary>
public static class UiaNativeBridge
{
    // UIA pattern IDs (public Win32 constants, UIAutomationClient.h) —
    // mirror the adapter's constants; SupportsPattern takes the id from the
    // caller (the driver maps its PatternKind enum to these).
    private const int InvokePatternId = 10000;
    private const int ValuePatternId = 10002;
    private const int ExpandCollapsePatternId = 10005;
    private const int SelectionItemPatternId = 10010;
    private const int TogglePatternId = 10015;
    private const int ScrollPatternId = 10004;

    private static IUIAutomationElement Native(object nativeElement) => (IUIAutomationElement)nativeElement;

    /// <summary>True when the element supports the given UIA pattern. Releases the pattern RCW.</summary>
    public static bool SupportsPattern(object nativeElement, int patternId)
    {
        // FIX P2-7: GetCurrentPattern returns an RCW that must be released.
        // Previously the RCW escaped and was never released, causing per-frame leaks.
        var pattern = Native(nativeElement).GetCurrentPattern(patternId);
        try
        {
            return pattern is not null;
        }
        finally
        {
            if (pattern is not null)
                Marshal.ReleaseComObject(pattern);
        }
    }

    public static bool InvokePattern(object nativeElement)
    {
        // FIX P2-7: Release the pattern RCW after use.
        var pattern = Native(nativeElement).GetCurrentPattern(InvokePatternId);
        if (pattern is not IUIAutomationInvokePattern p)
            return false;
        try
        {
            p.Invoke();
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(p);
        }
    }

    public static bool TogglePattern(object nativeElement)
    {
        // FIX P2-7: Release the pattern RCW after use.
        var pattern = Native(nativeElement).GetCurrentPattern(TogglePatternId);
        if (pattern is not IUIAutomationTogglePattern p)
            return false;
        try
        {
            p.Toggle();
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(p);
        }
    }

    public static bool SelectItemPattern(object nativeElement)
    {
        // FIX P2-7: Release the pattern RCW after use.
        var pattern = Native(nativeElement).GetCurrentPattern(SelectionItemPatternId);
        if (pattern is not IUIAutomationSelectionItemPattern p)
            return false;
        try
        {
            p.Select();
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(p);
        }
    }

    public static bool SetExpandCollapsePattern(object nativeElement, bool expanded)
    {
        // FIX P2-7: Release the pattern RCW after use.
        var pattern = Native(nativeElement).GetCurrentPattern(ExpandCollapsePatternId);
        if (pattern is not IUIAutomationExpandCollapsePattern p)
            return false;
        try
        {
            // Expand()/Collapse() are parameterless in the typed interop.
            if (expanded) p.Expand();
            else p.Collapse();
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(p);
        }
    }

    public static bool SetPatternValue(object nativeElement, string value)
    {
        // FIX P2-7: Release the pattern RCW after use.
        var pattern = Native(nativeElement).GetCurrentPattern(ValuePatternId);
        if (pattern is not IUIAutomationValuePattern p)
            return false;
        try
        {
            p.SetValue(value);
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(p);
        }
    }

    public static bool SetFocusElement(object nativeElement)
    {
        Native(nativeElement).SetFocus();
        return true;
    }

    /// <summary>Screen center of the element's bounding rectangle; false when
    /// the bounds are degenerate/absent (no usable ownership-check point).</summary>
    public static bool TryGetCenter(object nativeElement, out Point center)
    {
        var rect = Native(nativeElement).CurrentBoundingRectangle; // tagRECT { left, top, right, bottom }
        if (rect.right <= rect.left || rect.bottom <= rect.top)
        {
            center = Point.Empty;
            return false;
        }
        center = new Point((rect.left + rect.right) / 2, (rect.top + rect.bottom) / 2);
        return true;
    }

    /// <summary>
    /// ScrollPattern support: scrolls the element by amount.
    /// Uses Scroll() with Large/Small increments; falls back to SetScrollPercent()
    /// when Scroll() is unavailable (e.g., custom controls).
    /// </summary>
    /// <param name="nativeElement">The native UIA element.</param>
    /// <param name="horizontalAmount">ScrollAmount enum value for horizontal scroll (0=NoAmount, 1=Small, 2=Large).</param>
    /// <param name="verticalAmount">ScrollAmount enum value for vertical scroll (0=NoAmount, 1=Small, 2=Large).</param>
    /// <returns>true if scroll succeeded, false otherwise.</returns>
    /// <remarks>UIA COM's IScrollPattern.Scroll takes (horizontal, vertical) — see UIAutomationClient.h.</remarks>
    public static bool ScrollPattern(object nativeElement, ScrollAmount horizontalAmount, ScrollAmount verticalAmount)
    {
        // FIX P2-7: Release the pattern RCW after use.
        var pattern = Native(nativeElement).GetCurrentPattern(ScrollPatternId);
        if (pattern is not IUIAutomationScrollPattern p)
            return false;
        try
        {
            p.Scroll(horizontalAmount, verticalAmount);
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(p);
        }
    }

    /// <summary>
    /// SetScrollPercent fallback: sets scroll percentage directly.
    /// Used when Scroll() is not supported. Percent is 0-100.
    /// </summary>
    /// <param name="nativeElement">The native UIA element.</param>
    /// <param name="horizontalPercent">Horizontal scroll percent (0-100).</param>
    /// <param name="verticalPercent">Vertical scroll percent (0-100).</param>
    /// <returns>true if SetScrollPercent succeeded, false otherwise.</returns>
    /// <remarks>UIA COM's IScrollPattern.SetScrollPercent takes (horizontal, vertical) — see UIAutomationClient.h.</remarks>
    public static bool SetScrollPercent(object nativeElement, double horizontalPercent, double verticalPercent)
    {
        // FIX P2-7: Release the pattern RCW after use.
        var pattern = Native(nativeElement).GetCurrentPattern(ScrollPatternId);
        if (pattern is not IUIAutomationScrollPattern p)
            return false;
        try
        {
            p.SetScrollPercent(horizontalPercent, verticalPercent);
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(p);
        }
    }
}