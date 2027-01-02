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
        // 1-3: single small increment, 4-6: single large increment, 7+:
        // DECOMPOSED into repeated relative Scroll() calls (CJ-P2-2R). The old
        // path fell through to the percent fallback for 7+, which is an
        // ABSOLUTE jump (amount*5 percent) and reset the other axis to 0 —
        // both regressions the review flagged. Relative decomposition keeps
        // the semantics of the 1-6 path: never absolute, other axis untouched.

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
                case ScrollDirection.Down:
                case ScrollDirection.Left:
                case ScrollDirection.Right:
                    break;
                default:
                    return PatternResult.Failure($"Scroll failed: unknown direction {direction}");
            }

            bool verticalAxis = direction is ScrollDirection.Up or ScrollDirection.Down;
            bool decrement = direction is ScrollDirection.Up or ScrollDirection.Left;

            // CJ-P2-2R approach 1 (preferred, Input-only): for amounts > 6,
            // decompose into repeated RELATIVE Scroll() calls using the same
            // increment enums as the 1-6 path — bulk Large steps plus a Small
            // remainder (Large ~= 3 Small). Why not the percent fallback: it
            // is an ABSOLUTE jump (amount*5 percent) and resets the axis NOT
            // being scrolled to 0. Why not approach 2 (read current percent +
            // SetScrollPercent with -1 sentinel): it needs a new bridge read
            // seam in CloudJump.Uia and is still absolute-positioned under
            // concurrent scrolling, while repeated relative calls compose with
            // whatever the app does between steps. No bridge change needed.
            ScrollAmount baseIncrement = decrement
                ? ScrollAmount.ScrollAmount_LargeDecrement
                : ScrollAmount.ScrollAmount_LargeIncrement;

            if (amount <= 6)
            {
                ScrollAmount single = amount <= 3
                    ? (decrement ? ScrollAmount.ScrollAmount_SmallDecrement
                                 : ScrollAmount.ScrollAmount_SmallIncrement)
                    : baseIncrement;
                if (verticalAxis) vert = single; else horiz = single;

                // COM IScrollPattern.Scroll takes (horizontal, vertical) — see UIAutomationClient.h
                return UiaNativeBridge.ScrollPattern(native, horiz, vert)
                    ? PatternResult.Success()
                    // Scroll() not available: KEEP the legacy percent fallback
                    // for the single-call path (amounts 1-6, unchanged behavior).
                    : PercentFallback(native, direction, amount);
            }

            // Amounts 7-20: N/3 Large steps + N%3 Small steps (max 7 calls).
            (int largeCount, int smallCount) = DecomposeScrollSteps(amount);
            ScrollAmount largeStep = baseIncrement;
            ScrollAmount smallStep = decrement
                ? ScrollAmount.ScrollAmount_SmallDecrement
                : ScrollAmount.ScrollAmount_SmallIncrement;

            for (int i = 0; i < largeCount + smallCount; i++)
            {
                ScrollAmount step = i < largeCount ? largeStep : smallStep;
                ScrollAmount stepHoriz = verticalAxis ? ScrollAmount.ScrollAmount_NoAmount : step;
                ScrollAmount stepVert = verticalAxis ? step : ScrollAmount.ScrollAmount_NoAmount;

                // The axis NOT being scrolled always passes NoAmount so it is
                // never reset. No percent fallback here: a failed relative
                // call must surface as failure, never degrade to an absolute
                // jump (the CJ-P2-2 bug).
                if (!UiaNativeBridge.ScrollPattern(native, stepHoriz, stepVert))
                    return PatternResult.Failure("Scroll failed: ScrollPattern not available");
            }

            return PatternResult.Success();
        }
        catch (Exception ex)
        {
            return PatternResult.Failure($"Scroll failed: {ex.Message}");
        }
    }

    /// <summary>CJ-P2-2R: decomposes a scroll amount &gt; 6 into (Large, Small)
    /// relative step counts. Large is treated as ~3 Small units, matching the
    /// 1-6 mapping (4-6 = one Large); amount 7-20 yields at most 6 Large + 2
    /// Small = 8 calls.</summary>
    public static (int LargeCount, int SmallCount) DecomposeScrollSteps(int amount)
    {
        if (amount < 7 || amount > 20)
            throw new ArgumentOutOfRangeException(nameof(amount),
                "decomposition applies to the pinned scroll domain 7-20 (instant commands pin 1-20)");
        return (amount / 3, amount % 3);
    }

    /// <summary>Legacy percent fallback for single-call amounts 1-6 when the
    /// relative Scroll() call fails (unchanged pre-CJ-P2-2R behavior for that
    /// path). The untouched axis keeps the UIA no-change sentinel (-1) so it
    /// is never reset.</summary>
    private static PatternResult PercentFallback(object native, ScrollDirection direction, int amount)
    {
        double percent = Math.Min(amount * 5.0, 100.0);

        // For decrement directions, subtract from 100 (scroll down means increase percent visibility).
        if (direction == ScrollDirection.Up || direction == ScrollDirection.Left)
            percent = 100.0 - percent;

        bool verticalAxis = direction is ScrollDirection.Up or ScrollDirection.Down;
        // UIA_ScrollPatternNoScroll (-1, UIAutomationClient.h): leave that axis alone.
        const double NoChange = -1;

        // COM IScrollPattern.SetScrollPercent takes (horizontal, vertical) — see UIAutomationClient.h
        return UiaNativeBridge.SetScrollPercent(native,
            verticalAxis ? NoChange : percent,
            verticalAxis ? percent : NoChange)
            ? PatternResult.Success()
            : PatternResult.Failure("Scroll failed: ScrollPattern not available");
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