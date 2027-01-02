using System.Text.Json.Nodes;
using CloudJump.Input;
using CloudJump.Uia;

namespace CloudJump.Brain.Planner;

/// <summary>
/// Thrown when a planner tool-call cannot be executed through the gated input
/// pipeline. Propagates out of <see cref="PlannerSession.RunAsync"/>, which
/// ends the session as Failed with the reason — fail-closed: a failed step
/// is never silently retried and never falls back to raw coordinates.
/// </summary>
public sealed class PlanExecutionException : Exception
{
    /// <summary>Machine-readable failure reason (also the exception message).</summary>
    public string Reason { get; }

    public PlanExecutionException(string reason) : base(reason) => Reason = reason;

    /// <summary>Wraps a low-level failure (e.g. a disposed input driver) preserving it as the cause.</summary>
    public PlanExecutionException(string reason, Exception innerException)
        : base(reason, innerException) => Reason = reason;
}

/// <summary>
/// The REAL action executor: turns planner tool-calls into InputRequests and
/// dispatches them through <see cref="InputService.ExecuteAsync"/>, which owns
/// the safety gate, mode rules, takeover and kill-switch behavior.
/// <para>
/// Element refs ("#N") from the planner's element-list snapshot are resolved
/// through <see cref="IUIAutomationAdapter.GetElementByRuntimeId"/> using the
/// RuntimeId recorded in the snapshot's <see cref="UiaNode"/>. A ref that is
/// malformed, out of range, or whose RuntimeId no longer resolves (stale tree)
/// fails the step with a clear reason. Every request is dispatched in the
/// executor's configured <see cref="Mode"/> (default
/// <see cref="InputMode.Background"/>, where the pointer never moves) and goes
/// through the InputService constructed with
/// <see cref="InputService.DefaultTag"/>, so takeover detection can ignore our
/// synthetic input. No tag override, no direct sink/driver access:
/// InputService is the only dispatch path.
/// </para>
/// </summary>
public sealed class InputPlanExecutor : IDryRunExecutor
{
    /// <summary>Upper bound for the 'wait' tool (ms); longer waits must be composed by the planner.</summary>
    public const int MaxWaitMs = 5000;

    private readonly IUIAutomationAdapter _adapter;
    private readonly InputService _input;
    private readonly Func<IntPtr>? _rootWindowProvider;
    private readonly Func<IReadOnlyList<UiaNode>?>? _snapshotProvider;

    private readonly List<DryRunAction> _actions = [];

    /// <summary>
    /// The InputService this executor dispatches through (exposed for tests
    /// and for the safety layer's ForceReleaseAll wiring).
    /// </summary>
    public InputService Input => _input;

    /// <summary>
    /// The input mode every request this executor dispatches carries
    /// (CJ-CORE-6: previously hardcoded to <see cref="InputMode.Background"/>).
    /// Defaults to Background — planner sessions never move the pointer.
    /// Set to <see cref="InputMode.Drive"/> only when the session has
    /// explicitly opted into drive mode; scroll then fails closed at the
    /// service level ("drive mode cannot scroll").
    /// </summary>
    public InputMode Mode { get; set; } = InputMode.Background;

    /// <param name="adapter">UIA adapter used to resolve #N refs to live elements.</param>
    /// <param name="input">The gated InputService (must be constructed with the default tag).</param>
    /// <param name="rootWindowProvider">Returns the target's top-level window handle for the current session; may return IntPtr.Zero.</param>
    /// <param name="snapshotProvider">
    /// Returns the element-list snapshot the planner prompt was built from
    /// (same node order as the "#N" refs). When null, the executor re-exports
    /// the current tree instead — indices then refer to that fresh export.
    /// </param>
    public InputPlanExecutor(IUIAutomationAdapter adapter, InputService input,
        Func<IntPtr>? rootWindowProvider = null, Func<IReadOnlyList<UiaNode>?>? snapshotProvider = null)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _rootWindowProvider = rootWindowProvider;
        _snapshotProvider = snapshotProvider;
    }

    public async Task<DryRunAction> ExecuteAsync(int turnNumber, string callId, string toolName,
        JsonObject arguments, string? elementRef, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(toolName);

        var action = new DryRunAction
        {
            TurnNumber = turnNumber,
            ActionType = toolName,
            Parameters = arguments,
            ElementRef = elementRef,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CallId = callId,
        };

        try
        {
            await ExecuteToolAsync(toolName, arguments, elementRef, ct).ConfigureAwait(false);
        }
        catch (PlanExecutionException)
        {
            _actions.Add(action); // record the failed attempt for the replay log, then propagate
            throw;
        }

        _actions.Add(action);
        return action;
    }

    public IReadOnlyList<DryRunAction> GetRecordedActions() => _actions.AsReadOnly();

    public void Clear() => _actions.Clear();

    // ===== Tool dispatch =====

    private async Task ExecuteToolAsync(string toolName, JsonObject args, string? elementRef, CancellationToken ct)
    {
        switch (toolName)
        {
            case "click":
            {
                // CJ-P1-3: handle click variants (double, right) from instant commands
                string clickType = args["click"]?.ToString() ?? "";
                InputActionKind clickKind = clickType switch
                {
                    "double" => InputActionKind.DoubleClick,
                    "right" => InputActionKind.RightClick,
                    _ => InputActionKind.Invoke
                };
                await DispatchAsync(BuildRequest(clickKind, RequireElement(elementRef), text: null), ct).ConfigureAwait(false);
                return;
            }

            case "type":
            {
                string text = RequireString(args, "text");
                await DispatchAsync(BuildRequest(InputActionKind.SetValue, RequireElement(elementRef), text), ct).ConfigureAwait(false);
                return;
            }

            case "press":
            {
                string keys = RequireString(args, "keys");
                (uint vk, CloudJump.Input.KeyModifiers modifiers) = ParseKeyWithModifiers(keys);
                // A raw key post must pass InputService's window-ownership
                // check, which needs element bounds — anchor on the window's
                // root element when the tool-call carries no element ref.
                IUIElement? anchor = elementRef is null ? RootElement() : RequireElement(elementRef);
                await DispatchAsync(BuildRequest(InputActionKind.PressKey, anchor, text: null, virtualKey: vk, modifiers: modifiers), ct).ConfigureAwait(false);
                return;
            }

            case "wait":
            {
                int ms = args["ms"]?.GetValue<int?>() ?? 0;
                if (ms < 0)
                    throw new PlanExecutionException($"'wait' ms must be >= 0 (got {ms})");
                if (ms > MaxWaitMs)
                    throw new PlanExecutionException($"'wait' ms {ms} exceeds the {MaxWaitMs}ms cap");
                // CJ-CORE-6: await the delay (was GetAwaiter().GetResult() — a
                // sync-over-async block that froze the calling thread).
                await Task.Delay(ms, ct).ConfigureAwait(false);
                return;
            }

            case "inspect":
            {
                // Resolve-only: validates the ref against the live tree, touches nothing.
                RequireElement(elementRef);
                return;
            }

            case "done":
                // Session control handled by PlannerSession; nothing to inject.
                return;

            case "scroll":
            {
                // Scroll parameters: direction (up/down/left/right), amount (1-20, default 3)
                string directionStr = RequireString(args, "direction");
                ScrollDirection direction = directionStr.ToLowerInvariant() switch
                {
                    "up" => ScrollDirection.Up,
                    "down" => ScrollDirection.Down,
                    "left" => ScrollDirection.Left,
                    "right" => ScrollDirection.Right,
                    _ => throw new PlanExecutionException($"scroll direction must be up/down/left/right (got '{directionStr}')")
                };
                int amount = args["amount"]?.GetValue<int?>() ?? 3;
                if (amount < 1 || amount > 20)
                    throw new PlanExecutionException($"scroll amount must be between 1 and 20 (got {amount})");

                // Drive-mode scroll fails closed at the service level
                // ("drive mode cannot scroll") — the executor just forwards Mode.
                await DispatchAsync(BuildScrollRequest(direction, amount, RequireElement(elementRef)), ct).ConfigureAwait(false);
                return;
            }

            case "drag":
            case "open":
            default:
                throw new PlanExecutionException(
                    $"tool '{toolName}' has no gated input path (no coordinate fallback exists); step failed");
        }
    }

    private async Task DispatchAsync(InputRequest request, CancellationToken ct)
    {
        InputResult result;
        try
        {
            // CJ-CORE-6: propagate the caller's cancellation token (was
            // CancellationToken.None — a cancelled token was silently ignored,
            // and the sync block risked thread-pool starvation under load).
            result = await _input.ExecuteAsync(request, ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException disposed)
        {
            // P2-36R (closes the P2-30 escape finding): the pattern driver's COM
            // object was disposed mid-dispatch; wrap it so the session fails with
            // the consistent PlanExecutionException, preserving the cause.
            throw new PlanExecutionException(
                $"{request.Kind} failed: input driver disposed mid-dispatch ({disposed.Message})", disposed);
        }

        if (result.Succeeded)
            return;

        throw result.FailReason == InputFailReason.Vetoed
            ? new PlanExecutionException($"safety gate vetoed {request.Kind}: {result.Detail ?? "no reason given"}")
            : new PlanExecutionException($"{request.Kind} failed ({result.FailReason}): {result.Detail ?? "no detail"}");
    }

    private InputRequest BuildRequest(InputActionKind kind, IUIElement? element,
        string? text, uint? virtualKey = null, CloudJump.Input.KeyModifiers modifiers = CloudJump.Input.KeyModifiers.None)
    {
        return new InputRequest
        {
            Kind = kind,
            Mode = Mode, // executor's configured mode (default Background: the pointer never moves)
            Element = element,
            Text = text,
            VirtualKey = virtualKey,
            Modifiers = modifiers,
            TargetWindow = RootWindow(),
        };
    }

    private InputRequest BuildScrollRequest(ScrollDirection direction, int amount, IUIElement element)
    {
        return new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = Mode,
            Element = element,
            TargetWindow = RootWindow(),
            ScrollDirection = direction,
            ScrollAmount = amount
        };
    }

    // ===== Element resolution (fail-closed) =====

    private IntPtr RootWindow() => _rootWindowProvider?.Invoke() ?? IntPtr.Zero;

    private IUIElement RootElement()
    {
        IntPtr window = RootWindow();
        IUIElement? root = _adapter.GetRootElement(window);
        return root ?? throw new PlanExecutionException(
            "no UIA root element for the target window; cannot anchor key input");
    }

    private IUIElement RequireElement(string? elementRef)
    {
        // CJ-P1-3: "#focus" (and legacy "#0", emitted by instant commands) has no index
        // in the element list — resolve it to the LAST element of the snapshot (closest
        // proxy for the focused/most-recent element available from this seam), or fail
        // cleanly when there is nothing to resolve.
        if (elementRef is "#focus" or "#0")
            return ResolveLastElement();

        if (string.IsNullOrEmpty(elementRef) || elementRef[0] != '#'
            || !int.TryParse(elementRef[1..], out int index) || index < 1)
            throw new PlanExecutionException(
                $"malformed element ref '{elementRef ?? "null"}' (expected \"#N\" from the element list)");

        IReadOnlyList<UiaNode> nodes = CurrentSnapshot();
        if (index > nodes.Count)
            throw new PlanExecutionException(
                $"element #{index} not found in the tree snapshot ({nodes.Count} elements); ref is stale or out of range");

        UiaNode node = nodes[index - 1];
        IUIElement? element = _adapter.GetElementByRuntimeId(RuntimeIdToArray(node.RuntimeId));
        if (element is null)
            throw new PlanExecutionException(
                $"element #{index} is stale: runtime ID {node.RuntimeId} no longer resolves in the live tree");
        if (_adapter.GetRuntimeIdAsLong(element) != node.RuntimeId)
            throw new PlanExecutionException(
                $"element #{index} changed identity after resolution (was runtime ID {node.RuntimeId})");

        return element;
    }

    /// <summary>
    /// CJ-P1-3: resolves the "#focus"/"#0" instant-command target. The IUIAutomationAdapter
    /// seam exposes no GetFocusedElement (that belongs to the Uia layer), so the last
    /// element of the current snapshot is used as the focused/last-element proxy. Fails
    /// cleanly when the snapshot is empty or the element is stale.
    /// </summary>
    private IUIElement ResolveLastElement()
    {
        IReadOnlyList<UiaNode> nodes = CurrentSnapshot();
        if (nodes.Count == 0)
            throw new PlanExecutionException(
                "element '#focus' requested but the UIA tree snapshot is empty; nothing to act on");

        UiaNode node = nodes[^1];
        IUIElement? element = _adapter.GetElementByRuntimeId(RuntimeIdToArray(node.RuntimeId));
        if (element is null)
            throw new PlanExecutionException(
                $"element '#focus' is stale: runtime ID {node.RuntimeId} no longer resolves in the live tree");

        return element;
    }

    private IReadOnlyList<UiaNode> CurrentSnapshot()
    {
        if (_snapshotProvider is not null)
        {
            IReadOnlyList<UiaNode>? snapshot = _snapshotProvider.Invoke();
            if (snapshot is not null)
                return snapshot;
            // Provider returned nothing (e.g. no snapshot yet) — fall through
            // to a fresh export so the ref is validated against the live tree.
        }

        IUIElement root = RootElement();
        var nodes = new List<UiaNode>();
        CollectNodes(root, 0, new HashSet<object>(), nodes, new UiaTreeWalkOptions());
        return nodes.Count > 0
            ? nodes
            : throw new PlanExecutionException("the live UIA tree is empty; no element can be resolved");
    }

    private void CollectNodes(IUIElement element, int depth, HashSet<object> visited,
        List<UiaNode> nodes, UiaTreeWalkOptions options)
    {
        if (!visited.Add(element.NativeHandle) || depth > options.MaxDepth || nodes.Count >= options.MaxNodes)
            return;
        if (_adapter.IsPasswordElement(element) || _adapter.IsOffscreen(element))
            return;

        nodes.Add(new UiaNode
        {
            Index = nodes.Count + 1,
            Role = _adapter.GetControlTypeName(element),
            Name = _adapter.GetName(element),
            AutomationId = _adapter.GetAutomationId(element),
            RuntimeId = _adapter.GetRuntimeIdAsLong(element),
            Bounds = _adapter.GetBoundingRectangle(element),
            IsInteractive = _adapter.HasInteractivePatterns(element),
        });

        foreach (IUIElement child in _adapter.GetChildren(element))
            CollectNodes(child, depth + 1, visited, nodes, options);
    }

    /// <summary>Same encoding as UiaTreeExporter.RuntimeIdToArray (long → int[2]).</summary>
    private static int[] RuntimeIdToArray(long runtimeId) =>
        [(int)(runtimeId >> 32), (int)(runtimeId & 0xFFFFFFFF)];

    // ===== Argument helpers =====

    private static string RequireString(JsonObject args, string name)
    {
        string? value = args[name]?.ToString();
        if (string.IsNullOrEmpty(value))
            throw new PlanExecutionException($"tool argument '{name}' is required but missing or empty");
        return value;
    }

    /// <summary>
    /// Parses a chord string like "ctrl+=", "ctrl+-", "ctrl+shift+tab" into a virtual-key code and modifiers.
    /// Supported: named keys (enter, tab, esc, space, backspace, delete, insert, home, end, pageup, pagedown, arrows),
    /// ASCII letters A-Z, digits 0-9, and common OEM symbol keys (=, -, ,, ., /).
    /// Throws <see cref="PlanExecutionException"/> on unknown modifiers or keys.
    /// </summary>
    private static (uint vk, CloudJump.Input.KeyModifiers modifiers) ParseKeyWithModifiers(string keys)
    {
        // Parse chord format: "ctrl+shift+tab", "ctrl+alt+del", "ctrl+=", "ctrl+-", etc.
        // Modifiers are prefixes separated by '+', final part is the key.
        var parts = keys.ToLowerInvariant().Split('+');
        if (parts.Length == 0)
            throw new PlanExecutionException($"empty key string");

        CloudJump.Input.KeyModifiers modifiers = CloudJump.Input.KeyModifiers.None;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            modifiers |= parts[i] switch
            {
                "ctrl" => CloudJump.Input.KeyModifiers.Ctrl,
                "shift" => CloudJump.Input.KeyModifiers.Shift,
                "alt" => CloudJump.Input.KeyModifiers.Alt,
                "win" => CloudJump.Input.KeyModifiers.Win,
                _ => throw new PlanExecutionException($"unknown modifier '{parts[i]}' in key combination '{keys}'")
            };
        }

        string key = parts[^1];
        uint vk = key switch
        {
            "enter" or "return" => 0x0D,
            "tab" => 0x09,
            "esc" or "escape" => 0x1B,
            "space" => 0x20,
            "backspace" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" => 0x21,
            "pagedown" => 0x22,
            "up" => 0x26,
            "down" => 0x28,
            "left" => 0x25,
            "right" => 0x27,
            "=" => 0xBB,     // VK_OEM_PLUS
            "-" => 0xBD,     // VK_OEM_MINUS
            "," => 0xBC,     // VK_OEM_COMMA
            "." => 0xBE,     // VK_OEM_PERIOD
            "/" => 0xBF,     // VK_OEM_2
            _ when key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]) =>
                char.ToUpperInvariant(key[0]), // 'A'-'Z' → 0x41+, '0'-'9' → 0x30+
            _ => throw new PlanExecutionException($"unknown key '{key}' in combination '{keys}' (named keys, letters, digits, and = - , . / only)")
        };
        return (vk, modifiers);
    }
}