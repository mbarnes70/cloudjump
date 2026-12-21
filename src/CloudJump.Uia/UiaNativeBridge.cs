using System.Drawing;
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

    private static IUIAutomationElement Native(object nativeElement) => (IUIAutomationElement)nativeElement;

    /// <summary>True when the element supports the given UIA pattern.</summary>
    public static bool SupportsPattern(object nativeElement, int patternId) =>
        Native(nativeElement).GetCurrentPattern(patternId) is not null;

    public static bool InvokePattern(object nativeElement)
    {
        if (Native(nativeElement).GetCurrentPattern(InvokePatternId) is not IUIAutomationInvokePattern p)
            return false;
        p.Invoke();
        return true;
    }

    public static bool TogglePattern(object nativeElement)
    {
        if (Native(nativeElement).GetCurrentPattern(TogglePatternId) is not IUIAutomationTogglePattern p)
            return false;
        p.Toggle();
        return true;
    }

    public static bool SelectItemPattern(object nativeElement)
    {
        if (Native(nativeElement).GetCurrentPattern(SelectionItemPatternId) is not IUIAutomationSelectionItemPattern p)
            return false;
        p.Select();
        return true;
    }

    public static bool SetExpandCollapsePattern(object nativeElement, bool expanded)
    {
        if (Native(nativeElement).GetCurrentPattern(ExpandCollapsePatternId) is not IUIAutomationExpandCollapsePattern p)
            return false;
        // Expand()/Collapse() are parameterless in the typed interop.
        if (expanded) p.Expand();
        else p.Collapse();
        return true;
    }

    public static bool SetPatternValue(object nativeElement, string value)
    {
        if (Native(nativeElement).GetCurrentPattern(ValuePatternId) is not IUIAutomationValuePattern p)
            return false;
        p.SetValue(value);
        return true;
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
}