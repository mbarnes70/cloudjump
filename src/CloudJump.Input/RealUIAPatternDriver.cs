using System.Collections.Concurrent;
using System.Drawing;
using System.Reflection;
using CloudJump.Uia;
using Interop.UIAutomationClient;

namespace CloudJump.Input;

/// <summary>
/// Real UIA pattern driver. Reaches the typed COM element
/// (Interop.UIAutomationClient) through the Uia adapter's element wrapper.
///
/// Two seams, both deliberate:
///   1. Element shape: the adapter's wrapper exposes the native COM element
///      as a PUBLIC 'NativeElement' property; the legacy shape carried it in a
///      private '_element' field on the NativeHandle. FieldHandleField
///      resolves both reflectively so CloudJump.Input keeps no compile-time
///      dependency on the adapter's private types.
///   2. COM calls: the RCW's runtime type is System.__ComObject (only
///      IDynamicInterfaceCastable is visible to reflection) and UIA COM has
///      no IDispatch, so 'dynamic' late-binding CANNOT bind any member — the
///      typed calls therefore live in CloudJump.Uia's UiaNativeBridge (which
///      owns the interop reference) and this driver delegates to it.
///
/// UIA pattern property IDs (UIAutomationClient.h):
///   Invoke = 10000, Value = 10002, ExpandCollapse = 10005,
///   SelectionItem = 10010, Toggle = 10015. SetFocus is a direct element method.
///   Scroll = 10004.
/// </summary>
public sealed class RealUIAPatternDriver : IUIAPatternDriver
{
    /// <summary>CJ-P3-11: ConcurrentDictionary — static caches are shared
    /// across concurrent MCP sessions and must be safe to read/write in
    /// parallel.</summary>
    private static readonly ConcurrentDictionary<PatternKind, int> PatternIds =
        new(new Dictionary<PatternKind, int>
        {
            [PatternKind.Invoke] = InvokePattern,
            [PatternKind.Value] = ValuePattern,
            [PatternKind.ExpandCollapse] = ExpandCollapsePattern,
            [PatternKind.SelectionItem] = SelectionItemPattern,
            [PatternKind.Toggle] = TogglePattern,
            [PatternKind.Scroll] = ScrollPattern,
        });

    // UIA pattern property IDs (must match the public UIA_*PatternId constants).
    private const int InvokePattern = 10000;
    private const int ValuePattern = 10002;
    private const int ExpandCollapsePattern = 10005;
    private const int SelectionItemPattern = 10010;
    private const int TogglePattern = 10015;
    private const int ScrollPattern = 10004;

    public bool Supports(IUIElement element, PatternKind kind)
    {
        if (!PatternIds.TryGetValue(kind, out int id))
            return false;

        try
        {
            return UiaNativeBridge.SupportsPattern(HandleField.GetNativeElement(element), id);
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
            object native = HandleField.GetNativeElement(element);
            return UiaNativeBridge.InvokePattern(native)
                ? PatternResult.Success()
                : PatternResult.Failure("Invoke failed: InvokePattern not available");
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
            object native = HandleField.GetNativeElement(element);
            return UiaNativeBridge.TogglePattern(native)
                ? PatternResult.Success()
                : PatternResult.Failure("Toggle failed: TogglePattern not available");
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
            object native = HandleField.GetNativeElement(element);
            return UiaNativeBridge.SelectItemPattern(native)
                ? PatternResult.Success()
                : PatternResult.Failure("Select failed: SelectionItemPattern not available");
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"Select failed: {ex.Message}");
        }
    }

    public PatternResult SetExpandCollapse(IUIElement element, bool expanded)
    {
        try
        {
            object native = HandleField.GetNativeElement(element);
            return UiaNativeBridge.SetExpandCollapsePattern(native, expanded)
                ? PatternResult.Success()
                : PatternResult.Failure("ExpandCollapse failed: ExpandCollapsePattern not available");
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
            object native = HandleField.GetNativeElement(element);
            return UiaNativeBridge.SetPatternValue(native, value)
                ? PatternResult.Success()
                : PatternResult.Failure("SetValue failed: ValuePattern not available");
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"SetValue failed: {ex.Message}");
        }
    }

    public PatternResult SetFocus(IUIElement element)
    {
        try
        {
            object native = HandleField.GetNativeElement(element);
            UiaNativeBridge.SetFocusElement(native);
            return PatternResult.Success();
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"SetFocus failed: {ex.Message}");
        }
    }

    public Point GetElementCenter(IUIElement element)
    {
        // Real center via the typed-COM bridge (the raw-input fallback
        // verifies window ownership through WindowFromPoint(center)): the old
        // stub (always Point.Empty) made the fallback dead for every element
        // without a Value pattern — e.g. the Win11 packaged Notepad's
        // Document editor ("element has no bounds").
        try
        {
            return UiaNativeBridge.TryGetCenter(HandleField.GetNativeElement(element), out Point center)
                ? center
                : Point.Empty;
        }
        catch
        {
            return Point.Empty;
        }
    }

    public PatternResult Scroll(IUIElement element, ScrollDirection direction, int amount)
    {
        // Amount is 1-20 from the instant command. Map to scroll actions.
        // 1-3: single small increment, 4-6: single large increment, 7+: multiply for multiple steps.
        // For amounts > 6, we use the percent fallback since we can't do multiple calls.

        try
        {
            object native = HandleField.GetNativeElement(element);

            // First, try to use Scroll() with appropriate amounts.
            // Map direction to vertical/horizontal.
            ScrollAmount vert = ScrollAmount.ScrollAmount_NoAmount;
            ScrollAmount horiz = ScrollAmount.ScrollAmount_NoAmount;

            switch (direction)
            {
                case ScrollDirection.Up:
                    vert = amount <= 3 ? ScrollAmount.ScrollAmount_SmallDecrement :
                             amount <= 6 ? ScrollAmount.ScrollAmount_LargeDecrement :
                             ScrollAmount.ScrollAmount_NoAmount; // use percent fallback
                    break;
                case ScrollDirection.Down:
                    vert = amount <= 3 ? ScrollAmount.ScrollAmount_SmallIncrement :
                             amount <= 6 ? ScrollAmount.ScrollAmount_LargeIncrement :
                             ScrollAmount.ScrollAmount_NoAmount; // use percent fallback
                    break;
                case ScrollDirection.Left:
                    horiz = amount <= 3 ? ScrollAmount.ScrollAmount_SmallDecrement :
                            amount <= 6 ? ScrollAmount.ScrollAmount_LargeDecrement :
                            ScrollAmount.ScrollAmount_NoAmount; // use percent fallback
                    break;
                case ScrollDirection.Right:
                    horiz = amount <= 3 ? ScrollAmount.ScrollAmount_SmallIncrement :
                            amount <= 6 ? ScrollAmount.ScrollAmount_LargeIncrement :
                            ScrollAmount.ScrollAmount_NoAmount; // use percent fallback
                    break;
            }

            // If we have a valid scroll amount, try Scroll() first.
            if (vert != ScrollAmount.ScrollAmount_NoAmount || horiz != ScrollAmount.ScrollAmount_NoAmount)
            {
                // COM IScrollPattern.Scroll takes (horizontal, vertical) — see UIAutomationClient.h
                if (UiaNativeBridge.ScrollPattern(native, horiz, vert))
                    return PatternResult.Success();
                // Scroll() not available, continue to percent fallback
            }

            // Percent fallback: map amount 1-20 to 5-100 percent.
            double percent = Math.Min(amount * 5.0, 100.0);

            // For decrement directions, subtract from 100 (scroll down means increase percent visibility).
            if (direction == ScrollDirection.Up || direction == ScrollDirection.Left)
                percent = 100.0 - percent;

            double vertPct = direction == ScrollDirection.Up || direction == ScrollDirection.Down ? percent : 0;
            double horizPct = direction == ScrollDirection.Left || direction == ScrollDirection.Right ? percent : 0;

            // COM IScrollPattern.SetScrollPercent takes (horizontal, vertical) — see UIAutomationClient.h
            return UiaNativeBridge.SetScrollPercent(native, horizPct, vertPct)
                ? PatternResult.Success()
                : PatternResult.Failure("Scroll failed: ScrollPattern not available");
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"Scroll failed: {ex.Message}");
        }
    }

    /// <summary>Resolves the native COM element from an element wrapper via
    /// reflection, supporting both the current shape (public NativeElement
    /// property) and the legacy shape (private '_element' field on the
    /// handle). The result is an untyped object: the typed COM calls live in
    /// CloudJump.Uia's UiaNativeBridge — 'dynamic' cannot bind them (the RCW
    /// exposes no IDispatch and UIA COM offers none either). Per-type caches
    /// keep the reflective resolution off the hot path.</summary>
    private sealed class FieldHandleField
    {
        // CJ-P3-11: ConcurrentDictionary — shared across concurrent MCP sessions.
        private static readonly ConcurrentDictionary<Type, PropertyInfo?> _propCache = new();
        private static readonly ConcurrentDictionary<Type, FieldInfo?> _fieldCache = new();

        public object GetNativeElement(IUIElement element)
        {
            Type type = element.GetType();

            // Current shape: public NativeElement property (typed COM element).
            PropertyInfo? prop = _propCache.GetOrAdd(type,
                t => t.GetProperty("NativeElement", BindingFlags.Public | BindingFlags.Instance));
            if (prop is not null)
            {
                object? native = prop.GetValue(element);
                if (native is not null)
                    return native;
            }

            // Legacy shape: private '_element' field on the NativeHandle.
            object handle = element.NativeHandle;
            Type handleType = handle.GetType();
            FieldInfo? field = _fieldCache.GetOrAdd(handleType,
                t => t.GetField("_element", BindingFlags.Instance | BindingFlags.NonPublic));
            if (field is null)
                throw new InvalidOperationException(
                    $"Could not resolve a native UIA element on {type.Name} (no 'NativeElement' property, no '_element' field on {handleType.Name}).");

            return field.GetValue(handle) ?? throw new InvalidOperationException("Native element field was null.");
        }
    }

    private static readonly FieldHandleField HandleField = new();
}