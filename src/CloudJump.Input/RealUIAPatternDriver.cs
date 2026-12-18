using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using CloudJump.Uia;

namespace CloudJump.Input;

/// <summary>
/// Real UIA pattern driver. Mirrors CloudJump.Uia's late-bound COM strategy
/// (UIAutomationClient loaded via reflection) so the library has no
/// compile-time Windows UIA reference and stays testable headless.
///
/// UIA pattern property IDs (UIA_*PatternId):
///   Invoke = 10000, Value = 10002, ExpandCollapse = 10006,
///   SelectionItem = 10011, Toggle = 10015. SetFocus is a direct element method.
/// </summary>
public sealed class RealUIAPatternDriver : IUIAPatternDriver
{
    // UIA pattern IDs (public Win32 constants).
    private const int InvokePattern = 10000;
    private const int ValuePattern = 10002;
    private const int ExpandCollapsePattern = 10006;
    private const int SelectionItemPattern = 10011;
    private const int TogglePattern = 10015;

    // The native COM element is stashed inside the Uia adapter's ElementHandle
    // as a private 'dynamic' field. We resolve it reflectively so this driver
    // has no hard dependency on the adapter's private types.
    private static readonly FieldHandleField HandleField = new();

    private static readonly Dictionary<PatternKind, int> PatternIds = new()
    {
        [PatternKind.Invoke] = InvokePattern,
        [PatternKind.Value] = ValuePattern,
        [PatternKind.ExpandCollapse] = ExpandCollapsePattern,
        [PatternKind.SelectionItem] = SelectionItemPattern,
        [PatternKind.Toggle] = TogglePattern,
    };

    public bool Supports(IUIElement element, PatternKind kind)
    {
        if (!PatternIds.TryGetValue(kind, out int id))
            return false;
        try
        {
            dynamic com = HandleField.GetNativeElement(element);
            object? pattern = com.GetCurrentPattern(id);
            return pattern is not null;
        }
        catch
        {
            return false;
        }
    }

    public PatternResult Invoke(IUIElement element)
    {
        try
        {
            dynamic com = HandleField.GetNativeElement(element);
            dynamic p = com.GetCurrentPattern(InvokePattern) ?? throw new InvalidOperationException("InvokePattern not available");
            p.Invoke();
            return PatternResult.Success();
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"Invoke failed: {ex.Message}");
        }
    }

    public PatternResult Toggle(IUIElement element)
    {
        try
        {
            dynamic com = HandleField.GetNativeElement(element);
            dynamic p = com.GetCurrentPattern(TogglePattern) ?? throw new InvalidOperationException("TogglePattern not available");
            p.Toggle();
            return PatternResult.Success();
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"Toggle failed: {ex.Message}");
        }
    }

    public PatternResult SelectItem(IUIElement element)
    {
        try
        {
            dynamic com = HandleField.GetNativeElement(element);
            dynamic p = com.GetCurrentPattern(SelectionItemPattern) ?? throw new InvalidOperationException("SelectionItemPattern not available");
            p.Select();
            return PatternResult.Success();
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"SelectionItem.Select failed: {ex.Message}");
        }
    }

    public PatternResult SetExpandCollapse(IUIElement element, bool expanded)
    {
        try
        {
            dynamic com = HandleField.GetNativeElement(element);
            dynamic p = com.GetCurrentPattern(ExpandCollapsePattern) ?? throw new InvalidOperationException("ExpandCollapsePattern not available");
            // ExpandCollapseState: Collapsed=0, Expanded=1
            p.Expand(expanded ? 1 : 0);
            return PatternResult.Success();
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"ExpandCollapse failed: {ex.Message}");
        }
    }

    public PatternResult SetValue(IUIElement element, string value)
    {
        try
        {
            dynamic com = HandleField.GetNativeElement(element);
            dynamic p = com.GetCurrentPattern(ValuePattern) ?? throw new InvalidOperationException("ValuePattern not available");
            p.SetValue(value);
            return PatternResult.Success();
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"Value.SetValue failed: {ex.Message}");
        }
    }

    public PatternResult SetFocus(IUIElement element)
    {
        try
        {
            dynamic com = HandleField.GetNativeElement(element);
            com.SetFocus();
            return PatternResult.Success();
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"SetFocus failed: {ex.Message}");
        }
    }

    public Point GetElementCenter(IUIElement element)
    {
        // The Uia adapter exposes the bounding rect; we only need the center
        // for fallback clicks, which background mode never performs. Return
        // a zero point and let the service treat "no pattern + no center" as
        // an unsupported raw fallback.
        _ = element;
        return Point.Empty;
    }

    /// <summary>
    /// Reflectively pulls the native COM element out of the Uia adapter's
    /// ElementHandle (its private 'dynamic' field). Cached field lookup.
    /// </summary>
    private sealed class FieldHandleField
    {
        private FieldInfo? _field;

        public dynamic GetNativeElement(IUIElement element)
        {
            object handle = element.NativeHandle
                ?? throw new InvalidOperationException("IUIElement has no native handle");

            if (_field is null)
            {
                _field = handle.GetType()
                    .GetField("_element", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException(
                        "Could not locate the native UIA element inside the adapter handle. " +
                        "The Uia adapter's ElementHandle shape changed.");
            }

            return _field.GetValue(handle) ?? throw new InvalidOperationException("Native UIA element field returned null");
        }
    }
}
