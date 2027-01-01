using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace CloudJump.Uia;

/// <summary>
/// Real UIA COM adapter — wraps UIAutomationClient COM for .NET 10 on Windows.
///
/// Uses the <c>Interop.UIAutomationClient</c> NuGet package (typed COM interop),
/// which bakes in the correct CUIAutomation CLSID. The earlier approach —
/// <c>Type.GetTypeFromCLSID</c> with a hand-written GUID plus <c>dynamic</c>
/// late-binding — failed at runtime with REGDB_E_CLASSNOTREG because the GUID was
/// not a registered CLSID, and several late-bound member names did not exist.
///
/// The public <see cref="IUIAutomationAdapter"/> surface is unchanged. COM
/// construction failure degrades gracefully (methods return null/empty) rather
/// than throwing, so the type initializer can never poison the app domain.
/// </summary>
internal sealed class RealUIAutomationAdapter : IUIAutomationAdapter
{
    // UIA pattern IDs (UIAutomationClient.h / UIA_PatternIds).
    private const int InvokePatternId = 10000;
    private const int ExpandCollapsePatternId = 10005;
    private const int TogglePatternId = 10015;
    private const int ValuePatternId = 10002;
    private const int SelectionItemPatternId = 10010;

    // Upper bound on nodes visited when re-resolving an element by runtime ID
    // (UIA has no direct element-from-runtime-ID lookup, so we walk the tree).
    private const int MaxRuntimeIdWalkNodes = 20000;

    // UIA property IDs (UIAutomationClient.h / UIA_PropertyIds).
    private const int RuntimeIdPropertyId = 30003;

    // UIA tree scopes (UIAutomationClient.h / TreeScope enum).
    private const int TreeScopeChildren = 2;
    private const int TreeScopeSubtree = 7;

    /// <summary>Hwnd runtime-ID marker (elements backed by an HWND use
    /// [42, hwnd] or [42, hwnd, 4, childId]).</summary>
    private const int RuntimeIdHwndMarker = 42;

    // Control type name mapping (UIA_ControlTypeIds, UIAutomationClient.h).
    // The Phase-4 VM drive caught a shifted/truncated table here: 50007+ were
    // mislabelled and 50030 (Document) / 50033 (Pane) were missing entirely,
    // so exports said "Control50030" and no typeable target could be found.
    private static readonly Dictionary<int, string> ControlTypeNames = new()
    {
        { 50000, "Button" }, { 50001, "Calendar" }, { 50002, "CheckBox" }, { 50003, "ComboBox" },
        { 50004, "Edit" }, { 50005, "Hyperlink" }, { 50006, "Image" }, { 50007, "ListItem" },
        { 50008, "List" }, { 50009, "Menu" }, { 50010, "MenuBar" }, { 50011, "MenuItem" },
        { 50012, "ProgressBar" }, { 50013, "RadioButton" }, { 50014, "ScrollBar" }, { 50015, "Slider" },
        { 50016, "Spinner" }, { 50017, "StatusBar" }, { 50018, "Tab" }, { 50019, "TabItem" },
        { 50020, "Text" }, { 50021, "ToolBar" }, { 50022, "ToolTip" }, { 50023, "Tree" },
        { 50024, "TreeItem" }, { 50025, "Custom" }, { 50026, "Group" }, { 50027, "Thumb" },
        { 50028, "DataGrid" }, { 50029, "DataItem" }, { 50030, "Document" }, { 50031, "SplitButton" },
        { 50032, "Window" }, { 50033, "Pane" }, { 50034, "Header" }, { 50035, "HeaderItem" },
        { 50036, "Table" }, { 50037, "TitleBar" }, { 50038, "Separator" }, { 50039, "SemanticZoom" },
        { 50040, "AppBar" }
    };

    private readonly IUIAutomation? _automation;

    public RealUIAutomationAdapter()
    {
        try
        {
            _automation = new CUIAutomationClass();
        }
        catch
        {
            // COM unavailable (e.g. non-Windows or missing UIAutomationCore).
            // Degrade gracefully instead of throwing from the constructor.
            _automation = null;
        }
    }

    /// <summary>Get the root element for a window handle.</summary>
    public IUIElement? GetRootElement(IntPtr windowHandle)
    {
        if (_automation is null) return null;
        try
        {
            var element = _automation.ElementFromHandle(windowHandle);
            return element is null ? null : new UIElementWrapper(element);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// FIX CJ-P0-4: Get an element by its FULL runtime ID (variable length).
    ///
    /// Resolution strategy (fast path first, per the CJ-P1-12 review guidance):
    /// 1. Property-condition lookup: <c>CreatePropertyCondition(RuntimeIdPropertyId, int[])</c>
    ///    + <c>FindFirst(TreeScope_Subtree)</c> under the owning window root.
    ///    The window root is derived from the runtime ID itself ([42, hwnd, ...]
    ///    carries the HWND in <c>id[1]</c>), so we never walk desktop-wide.
    /// 2. Fallback: bounded control-view walk from the desktop root comparing
    ///    the FULL array (never a truncation) for non-HWND-backed elements
    ///    (XAML/WPF/MSAA children).
    /// </summary>
    public IUIElement? GetElementByRuntimeId(int[] runtimeId)
    {
        if (_automation is null || runtimeId is null || runtimeId.Length == 0) return null;
        try
        {
            // Fast path: property condition under the owning window root.
            var condition = _automation.CreatePropertyCondition(RuntimeIdPropertyId, runtimeId);
            if (condition is not null)
            {
                var root = GetWindowRootForRuntimeId(runtimeId);
                if (root is not null)
                {
                    var found = root.FindFirst((TreeScope)TreeScopeSubtree, condition);
                    if (found is not null)
                        return new UIElementWrapper(found);
                }
            }

            // Fallback: bounded walk from the desktop root, full-array compare.
            var desktopRoot = _automation.GetRootElement();
            if (desktopRoot is null) return null;

            var walker = _automation.ControlViewWalker;
            var stack = new Stack<IUIAutomationElement>();
            stack.Push(desktopRoot);
            int visited = 0;

            while (stack.Count > 0 && visited < MaxRuntimeIdWalkNodes)
            {
                var element = stack.Pop();
                visited++;

                if (RuntimeIdMatches(element.GetRuntimeId(), runtimeId))
                    return new UIElementWrapper(element);

                var child = walker.GetFirstChildElement(element);
                while (child is not null)
                {
                    stack.Push(child);
                    child = walker.GetNextSiblingElement(child);
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// FIX CJ-P0-4: the window root that owns an element with the given runtime
    /// ID. For HWND-backed elements ([42, hwnd, ...]) this is the window itself,
    /// so subtree lookups stay local. Unknown markers resolve to the desktop
    /// root as a last resort.
    /// </summary>
    private IUIAutomationElement? GetWindowRootForRuntimeId(int[] runtimeId)
    {
        try
        {
            if (runtimeId.Length >= 2 && runtimeId[0] == RuntimeIdHwndMarker)
            {
                var hwnd = new IntPtr(unchecked((long)(uint)runtimeId[1]));
                if (hwnd != IntPtr.Zero)
                {
                    var windowRoot = _automation!.ElementFromHandle(hwnd);
                    if (windowRoot is not null)
                        return windowRoot;
                }
            }
        }
        catch
        {
            // Window may be gone — fall through to the desktop root.
        }
        try
        {
            return _automation!.GetRootElement();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// FIX CJ-P0-4: the FULL runtime ID array for an element — the authoritative
    /// identity used for de-duplication, snapshots and re-validation.
    /// </summary>
    public int[] GetFullRuntimeId(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            int[] id = wrapper.RuntimeIdArray;
            return (int[])id.Clone();
        }
        catch
        {
            return Array.Empty<int>();
        }
    }

    /// <summary>Check if an element is a password element.</summary>
    /// <remarks>
    /// FIX P2-4: FAILS CLOSED on COM faults. If CurrentIsPassword throws
    /// (stale handle, transient COM fault), treat the element as a password
    /// field and exclude it. This is safer than fail-open which could
    /// expose a password field as a normal editable element.
    /// </remarks>
    public bool IsPasswordElement(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.IsPassword; // CJ-P1-12: cached-first
        }
        catch
        {
            // FIX P2-4: fail closed — treat unknown as password/unknown → deny
            return true;
        }
    }

    /// <summary>Get the bounding rectangle of an element.</summary>
    public Rectangle GetBoundingRectangle(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            var rect = wrapper.BoundingRectangle; // CJ-P1-12: cached-first
            // tagRECT { left, top, right, bottom } — convert to width/height.
            int width = rect.right - rect.left;
            int height = rect.bottom - rect.top;
            return new Rectangle(rect.left, rect.top, width, height);
        }
        catch
        {
            return Rectangle.Empty;
        }
    }

    /// <summary>Get the control type name of an element.</summary>
    public string GetControlTypeName(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            int controlType = wrapper.ControlType; // CJ-P1-12: cached-first
            return ControlTypeNames.TryGetValue(controlType, out var name)
                ? name
                : $"Control{controlType}";
        }
        catch
        {
            return "Unknown";
        }
    }

    /// <summary>Get the name of an element.</summary>
    public string GetName(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.Name; // CJ-P1-12: cached-first
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>Get the automation ID of an element.</summary>
    public string GetAutomationId(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.AutomationId; // CJ-P1-12: cached-first
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>Get the runtime ID of an element as a long.</summary>
    public long GetRuntimeIdAsLong(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.RuntimeIdAsLong;
        }
        catch
        {
            // FIX P2-2: Return a unique sentinel (per-wrapper unique value) so
            // failed lookups don't collapse to handle 0 and get silently de-duped.
            // Use a hash of the wrapper's identity to ensure uniqueness.
            return wrapper.GetHashCode();
        }
    }

    /// <summary>Check if an element is offscreen.</summary>
    public bool IsOffscreen(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.IsOffscreen; // CJ-P1-12: cached-first
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Check if an element supports any interactive pattern
    /// (Invoke, ExpandCollapse, Toggle, Value, SelectionItem).
    /// </summary>
    public bool HasInteractivePatterns(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            int[] patternIds = { InvokePatternId, ExpandCollapsePatternId, TogglePatternId, ValuePatternId, SelectionItemPatternId };
            foreach (int patternId in patternIds)
            {
                if (SupportsPattern(wrapper.NativeElement, patternId))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Get the control-view children of an element.</summary>
    public IReadOnlyList<IUIElement> GetChildren(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        if (_automation is null) return Array.Empty<IUIElement>();
        try
        {
            // FIX CJ-P1-12: fetch children in ONE cross-process call with a
            // cache request (all node properties pre-fetched), instead of
            // individual walker calls + ~12 property calls per node later.
            var cacheRequest = GetOrCreateCacheRequest();
            if (cacheRequest is not null)
            {
                var trueCondition = _automation.CreateTrueCondition();
                var cached = wrapper.NativeElement.FindAllBuildCache(
                    (TreeScope)TreeScopeChildren, trueCondition, cacheRequest);
                if (cached is not null)
                {
                    var cachedChildren = new List<IUIElement>(cached.Length);
                    for (int i = 0; i < cached.Length; i++)
                        cachedChildren.Add(new UIElementWrapper(cached.GetElement(i)));
                    return cachedChildren;
                }
            }

            // Fallback: walker path (e.g. cache request unsupported).
            var children = new List<IUIElement>();
            var walker = _automation.ControlViewWalker;
            var child = walker.GetFirstChildElement(wrapper.NativeElement);
            int guard = 0;
            while (child is not null && guard < MaxRuntimeIdWalkNodes)
            {
                children.Add(new UIElementWrapper(child));
                child = walker.GetNextSiblingElement(child);
                guard++;
            }
            return children;
        }
        catch
        {
            return Array.Empty<IUIElement>();
        }
    }

    /// <summary>Try to get the value of an element (via the Value pattern). 
    /// FIX P2-7: Releases the pattern RCW after use.</summary>
    public string? TryGetValue(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        if (IsPasswordElement(element))
            throw new InvalidOperationException("Cannot read value from password element");
        try
        {
            // FIX P2-7: Release the pattern RCW after use
            var pattern = wrapper.NativeElement.GetCurrentPattern(ValuePatternId) as IUIAutomationValuePattern;
            try
            {
                return pattern?.CurrentValue;
            }
            finally
            {
                if (pattern is not null)
                    Marshal.ReleaseComObject(pattern);
            }
        }
        catch
        {
            return null;
        }
    }

    // ===== helpers =====

    /// <summary>
    /// Check if an element supports a given pattern.
    /// FIX P2-7: Releases the pattern RCW after use.
    /// </summary>
    private static bool SupportsPattern(IUIAutomationElement element, int patternId)
    {
        var pattern = element.GetCurrentPattern(patternId);
        try
        {
            return pattern is not null;
        }
        finally
        {
            // FIX P2-7: Release the pattern RCW
            if (pattern is not null)
                Marshal.ReleaseComObject(pattern);
        }
    }

    // ===== FIX CJ-P1-12: shared cache request =====

    /// <summary>
    /// Properties pre-fetched with every cached child batch so each exported
    /// node costs one bulk call instead of ~7 individual cross-process reads.
    /// (UIA_PropertyIds from UIAutomationClient.h.)
    /// </summary>
    private static readonly int[] CachedPropertyIds =
    {
        30001, // BoundingRectangle
        30003, // RuntimeId
        30004, // ControlType
        30005, // Name
        30011, // AutomationId
        30019, // IsPassword
        30022, // IsOffscreen
        // Pattern-availability properties (Is*PatternAvailable). Added one at a
        // time so an unsupported property never invalidates the whole request.
        30028, // IsExpandCollapsePatternAvailable
        30031, // IsInvokePatternAvailable
        30039, // IsSelectionItemPatternAvailable
        30047, // IsTogglePatternAvailable
        30049, // IsValuePatternAvailable
    };

    private IUIAutomationCacheRequest? _cacheRequest;

    private IUIAutomationCacheRequest? GetOrCreateCacheRequest()
    {
        if (_cacheRequest is not null) return _cacheRequest;
        try
        {
            var request = _automation!.CreateCacheRequest();
            foreach (int propertyId in CachedPropertyIds)
            {
                try { request.AddProperty(propertyId); }
                catch { /* unsupported property — skip it */ }
            }
            _cacheRequest = request;
            return request;
        }
        catch
        {
            return null;
        }
    }

    private static bool RuntimeIdMatches(int[]? actual, int[] expected)
    {
        if (actual is null || actual.Length != expected.Length) return false;
        for (int i = 0; i < expected.Length; i++)
            if (actual[i] != expected[i]) return false;
        return true;
    }

    #region Nested types

    /// <summary>
    /// FIX CJ-P0-4: value-equality key over the FULL runtime ID, so the
    /// exporter's cycle-detection set never collapses two distinct elements
    /// that merely share their first two runtime-ID ints (same HWND).
    /// </summary>
    private sealed class RuntimeIdKey : IEquatable<RuntimeIdKey>
    {
        private readonly int[] _id;
        private readonly int _hash;

        public RuntimeIdKey(int[] id)
        {
            _id = id;
            _hash = ComputeHash(id);
        }

        public bool Equals(RuntimeIdKey? other) =>
            other is not null && RuntimeIdMatches(_id, other._id);

        public override bool Equals(object? obj) => obj is RuntimeIdKey other && Equals(other);

        public override int GetHashCode() => _hash;

        internal static int ComputeHash(int[] id)
        {
            // FNV-1a over the full array — stable composite key for the element.
            unchecked
            {
                ulong hash = 14695981039346656037UL;
                foreach (int value in id)
                {
                    hash ^= (uint)value;
                    hash *= 1099511628211UL;
                }
                return (int)hash;
            }
        }
    }

    /// <summary>
    /// Wraps a native UIA element as an <see cref="IUIElement"/>.
    /// FIX CJ-P0-4: keeps the FULL int[] runtime ID (not a 2-int truncation).
    /// FIX CJ-P1-12: reads Cached* properties first (elements fetched via the
    /// shared cache request already carry every exported property), falling
    /// back to Current* for elements built without the cache request.
    /// </summary>
    private sealed class UIElementWrapper : IUIElement
    {
        private static int _nextFailedRuntimeId = int.MinValue / 2;

        private int[]? _runtimeIdCache;
        private object? _handleKeyCache;

        public IUIAutomationElement NativeElement { get; }

        public UIElementWrapper(IUIAutomationElement element)
        {
            NativeElement = element;
        }

        /// <summary>Stable identity for this element: a value-equality key over
        /// the FULL runtime ID, used for de-duplication during tree walks.</summary>
        public object NativeHandle => _handleKeyCache ??= new RuntimeIdKey(RuntimeIdArray);

        /// <summary>FIX CJ-P0-4: the full runtime ID. On failure a unique
        /// negative sentinel is assigned so the element can never be
        /// de-duplicated away (P2-2) — and no COM pointer is obtained, which
        /// also removes the old RCW/COM leak from the failure path.</summary>
        public int[] RuntimeIdArray
        {
            get
            {
                if (_runtimeIdCache is not null) return _runtimeIdCache;
                int[] id;
                try
                {
                    id = NativeElement.GetRuntimeId();
                    if (id is null || id.Length == 0)
                        throw new InvalidOperationException("Empty runtime ID");
                }
                catch
                {
                    // Unique per-wrapper sentinel (negative space the runtime ID
                    // never uses). No COM call ⇒ no leaked IUnknown.
                    id = new[] { Interlocked.Decrement(ref _nextFailedRuntimeId) };
                }
                _runtimeIdCache = id;
                return id;
            }
        }

        /// <summary>Stable composite key derived from the FULL runtime ID
        /// (kept for the existing long-based API/wire format).</summary>
        public long RuntimeIdAsLong
        {
            get
            {
                // FNV-1a over the full array, folded into 63 bits (positive long).
                unchecked
                {
                    ulong hash = 14695981039346656037UL;
                    foreach (int value in RuntimeIdArray)
                    {
                        hash ^= (uint)value;
                        hash *= 1099511628211UL;
                    }
                    return (long)(hash & 0x7FFFFFFFFFFFFFFFUL);
                }
            }
        }

        public int ControlType => ReadCached(e => e.CachedControlType, e => e.CurrentControlType);

        public string Name =>
            ReadCached(e => e.CachedName, e => e.CurrentName) ?? string.Empty;

        public string AutomationId =>
            ReadCached(e => e.CachedAutomationId, e => e.CurrentAutomationId) ?? string.Empty;

        public tagRECT BoundingRectangle =>
            ReadCached(e => e.CachedBoundingRectangle, e => e.CurrentBoundingRectangle);

        public bool IsPassword => ReadCached(e => e.CachedIsPassword, e => e.CurrentIsPassword) != 0;

        public bool IsOffscreen => ReadCached(e => e.CachedIsOffscreen, e => e.CurrentIsOffscreen) != 0;

        private T ReadCached<T>(Func<IUIAutomationElement, T> cached, Func<IUIAutomationElement, T> current)
        {
            try { return cached(NativeElement); }
            catch { return current(NativeElement); }
        }
    }

    #endregion
}