using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Uia;

namespace CloudJump.Input;

/// <summary>
/// Executes input actions in two modes:
/// <para><b>Background</b> — UIA patterns first (Invoke/Toggle/Select/ExpandCollapse/
/// Value.SetValue/SetFocus/Scroll); raw posts to the target's OWN window as fallback.
/// The pointer NEVER moves.</para>
/// <para><b>Drive</b> (explicit opt-in) — tagged SendInput records (dwExtraInfo on
/// every record), per-character typing at a fixed pace, modifier guard before
/// the first record.</para>
/// Every action passes through the client-side <see cref="IActionGate"/> first;
/// a veto means the screen is not touched at all.</summary>
public sealed class InputService
{
    /// <summary>Tag stamped on every record we inject in drive mode ("CJ" + version).</summary>
    public const uint DefaultTag = 0x434A_0002;

    /// <summary>Maximum characters per type action.</summary>
    public const int TypeCharLimit = 1000;

    /// <summary>Pace between characters while typing (burst typing corrupts text on Win11).</summary>
    public const int DefaultCharPaceMs = 15;

    private const uint VK_SHIFT = 0x10;
    private const uint VK_CONTROL = 0x11;
    private const uint VK_MENU = 0x12; // Alt
    private const uint VK_LWIN = 0x5B;
    private const uint VK_SPACE = 0x20;
    private const uint VK_UP = 0x26;
    private const uint VK_DOWN = 0x28;

    private readonly IUIAPatternDriver _driver;
    private readonly IInputSink _sink;
    private readonly IActionGate _gate;
    private readonly uint _tag;
    private readonly int _charPaceMs;
    private readonly Func<int, Task> _pacer;
    private bool _coordinateInputEnabled;

    public InputLedger Ledger { get; }

    /// <summary>
    /// Gets or sets whether coordinate-based input (scroll/drag via SendInput) is enabled.
    /// Default false — kill-switch for the coordinate input path.
    /// </summary>
    public bool CoordinateInputEnabled
    {
        get => _coordinateInputEnabled;
        set => _coordinateInputEnabled = value;
    }

    /// <param name="pacer">Awaited between paced waits; tests inject a no-op. Receives the requested ms.</param>
    public InputService(IUIAPatternDriver driver, IInputSink sink, IActionGate gate,
        int? charPaceMs = null, uint? tag = null, Func<int, Task>? pacer = null)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _charPaceMs = charPaceMs ?? DefaultCharPaceMs;
        _tag = tag ?? DefaultTag;
        _pacer = pacer ?? DefaultPacerAsync;
        Ledger = new InputLedger();
        _coordinateInputEnabled = false; // Default false per kill-switch requirement
    }

    private static async Task DefaultPacerAsync(int milliseconds) =>
        await Task.Delay(milliseconds).ConfigureAwait(false);

    /// <summary>
    /// Execute one input request. Order of checks: shape → gate veto →
    /// mode-specific pre-checks (modifier guard, elevation, foreground) → dispatch.
    /// </summary>
    public async Task<InputResult> ExecuteAsync(InputRequest request, CancellationToken cancellationToken = default)
    {
        InputResult? bad = Validate(request);
        if (bad is not null)
            return bad;

        GateDecision decision = _gate.Decide(request);
        if (!decision.Allowed)
            return InputResult.Fail(InputFailReason.Vetoed,
                decision.Reason ?? "safety gate vetoed the action");

        if (request.Mode == InputMode.Drive)
        {
            InputResult? blocked = DrivePrechecks(request);
            if (blocked is not null)
                return blocked;
        }
        else if (request.TargetWindow != IntPtr.Zero
                 && _sink.IsElevatedWindow(request.TargetWindow))
        {
            return InputResult.Fail(InputFailReason.ElevatedTarget,
                "target window is elevated (UIPI blocks cross-integrity posts and hooks)");
        }

        cancellationToken.ThrowIfCancellationRequested();

        return request.Mode switch
        {
            InputMode.Drive => await ExecuteDriveAsync(request, cancellationToken).ConfigureAwait(false),
            _ => await ExecuteBackgroundAsync(request, cancellationToken).ConfigureAwait(false),
        };
    }

    private static InputResult? Validate(InputRequest? request)
    {
        if (request is null)
            return InputResult.Fail(InputFailReason.InvalidArgument, "request is null");
        return request.Kind switch
        {
            InputActionKind.TypeText => string.IsNullOrEmpty(request.Text)
                ? InputResult.Fail(InputFailReason.InvalidArgument, "TypeText requires Text")
                : null,
            InputActionKind.SetValue => string.IsNullOrEmpty(request.Text)
                ? InputResult.Fail(InputFailReason.InvalidArgument, "SetValue requires Text")
                : request.Element is null
                    ? InputResult.Fail(InputFailReason.InvalidArgument, "SetValue requires an Element")
                    : null,
            InputActionKind.PressKey => request.VirtualKey is null or 0
                ? InputResult.Fail(InputFailReason.InvalidArgument, "PressKey requires a non-zero VirtualKey")
                : null,
            InputActionKind.Focus => request.Element is null
                ? InputResult.Fail(InputFailReason.InvalidArgument, "Focus requires an Element")
                : null,
            InputActionKind.Scroll => request.Element is null
                ? InputResult.Fail(InputFailReason.InvalidArgument, "Scroll requires an Element")
                : request.ScrollDirection is null
                    ? InputResult.Fail(InputFailReason.InvalidArgument, "Scroll requires ScrollDirection")
                    : request.ScrollAmount is null or < 1 or > 20
                        ? InputResult.Fail(InputFailReason.InvalidArgument, "Scroll requires ScrollAmount between 1 and 20")
                        : null,
            _ => request.Element is null
                ? InputResult.Fail(InputFailReason.InvalidArgument,
                    $"{request.Kind} requires an Element")
                : null,
        };
    }

    /// <summary>Drive-mode gates, evaluated BEFORE the first record is sent.</summary>
    private InputResult? DrivePrechecks(InputRequest request)
    {
        if (_sink.AreGuardedModifiersDown())
            return InputResult.Fail(InputFailReason.ModifierGuard,
                "user is holding Shift/Ctrl/Alt/Win; refusing to start a drive action");

        if (request.TargetWindow != IntPtr.Zero)
        {
            if (_sink.IsElevatedWindow(request.TargetWindow))
                return InputResult.Fail(InputFailReason.ElevatedTarget,
                    "target window is elevated; SendInput cannot deliver over it");
            IntPtr foreground = _sink.GetForegroundWindow();
            if (foreground != request.TargetWindow)
                return InputResult.Fail(InputFailReason.ForegroundMismatch,
                    "target window is not foreground; SendInput would reach the wrong app");
        }

        return null;
    }

    // ===== Background mode =====

    private async Task<InputResult> ExecuteBackgroundAsync(InputRequest request, CancellationToken ct)
    {
        return request.Kind switch
        {
            InputActionKind.Invoke => await BackgroundInvokeAsync(request, ct).ConfigureAwait(false),
            InputActionKind.Toggle => await BackgroundPatternOrKeyAsync(request, PatternKind.Toggle, VK_SPACE, ct).ConfigureAwait(false),
            InputActionKind.Select => await BackgroundPatternOrKeyAsync(request, PatternKind.SelectionItem, VK_SPACE, ct).ConfigureAwait(false),
            InputActionKind.Expand => await BackgroundExpandCollapseAsync(request, expanded: true, ct).ConfigureAwait(false),
            InputActionKind.Collapse => await BackgroundExpandCollapseAsync(request, expanded: false, ct).ConfigureAwait(false),
            InputActionKind.SetValue => await BackgroundSetValueAsync(request, ct).ConfigureAwait(false),
            InputActionKind.Focus => BackgroundFocus(request),
            InputActionKind.TypeText => await BackgroundTypeTextAsync(request, ct).ConfigureAwait(false),
            InputActionKind.PressKey => await BackgroundRawKeyAsync(request, request.VirtualKey!.Value, ct).ConfigureAwait(false),
            InputActionKind.Scroll => await BackgroundScrollAsync(request, ct).ConfigureAwait(false),
            // CJ-P1-3 remainder: DoubleClick = two paced left clicks through the
            // existing raw-click path; RightClick = one right-button click.
            InputActionKind.DoubleClick => await BackgroundRawClickAsync(request, MouseButton.Left, clickCount: 2, ct).ConfigureAwait(false),
            InputActionKind.RightClick => await BackgroundRawClickAsync(request, MouseButton.Right, clickCount: 1, ct).ConfigureAwait(false),
            _ => InputResult.Fail(InputFailReason.Unsupported, $"background mode has no path for {request.Kind}"),
        };
    }

    private async Task<InputResult> BackgroundInvokeAsync(InputRequest request, CancellationToken ct)
    {
        var el = request.Element!;
        if (_driver.Supports(el, PatternKind.Invoke))
        {
            PatternResult r = _driver.Invoke(el);
            if (r.Ok)
                return InputResult.Ok(InputPathUsed.Pattern);
        }
        return await BackgroundRawClickAsync(request, MouseButton.Left, clickCount: 1, ct).ConfigureAwait(false);
    }

    private async Task<InputResult> BackgroundPatternOrKeyAsync(InputRequest request, PatternKind kind, uint fallbackVk, CancellationToken ct)
    {
        var el = request.Element!;
        if (_driver.Supports(el, kind))
        {
            PatternResult r = kind == PatternKind.Toggle ? _driver.Toggle(el) : _driver.SelectItem(el);
            if (r.Ok)
                return InputResult.Ok(InputPathUsed.Pattern);
        }
        return await BackgroundRawKeyAsync(request, fallbackVk, ct).ConfigureAwait(false);
    }

    private async Task<InputResult> BackgroundExpandCollapseAsync(InputRequest request, bool expanded, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var el = request.Element!;
        if (!_driver.Supports(el, PatternKind.ExpandCollapse))
            return InputResult.Fail(InputFailReason.Unsupported,
                "ExpandCollapsePattern not supported; no raw fallback exists");
        PatternResult r = _driver.SetExpandCollapse(el, expanded);
        return r.Ok
            ? InputResult.Ok(InputPathUsed.Pattern)
            : InputResult.Fail(InputFailReason.Unsupported, $"ExpandCollapse pattern failed: {r.Error ?? "unknown"}");
    }

    private InputResult BackgroundFocus(InputRequest request)
    {
        PatternResult r = _driver.SetFocus(request.Element!);
        return r.Ok
            ? InputResult.Ok(InputPathUsed.Pattern)
            : InputResult.Fail(InputFailReason.PostFailed, $"SetFocus failed: {r.Error ?? "unknown"}");
    }

    private async Task<InputResult> BackgroundSetValueAsync(InputRequest request, CancellationToken ct)
    {
        var el = request.Element!;
        if (_driver.Supports(el, PatternKind.Value))
        {
            PatternResult r = _driver.SetValue(el, request.Text!);
            if (r.Ok)
                return InputResult.Ok(InputPathUsed.Pattern);
        }
        return await BackgroundTypeTextAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<InputResult> BackgroundScrollAsync(InputRequest request, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var el = request.Element!;
        if (!_driver.Supports(el, PatternKind.Scroll))
            return InputResult.Fail(InputFailReason.Unsupported,
                "ScrollPattern not supported on the element");
        PatternResult r = _driver.Scroll(el, request.ScrollDirection!.Value, request.ScrollAmount!.Value);
        return r.Ok
            ? InputResult.Ok(InputPathUsed.Pattern)
            : InputResult.Fail(InputFailReason.Unsupported, $"Scroll pattern failed: {r.Error ?? "unknown"}");
    }

    /// <summary>Per-character raw typing: paced, capped, WM_CHAR for text
    /// characters (CJ-P2-3), ownership-verified.</summary>
    private async Task<InputResult> BackgroundTypeTextAsync(InputRequest request, CancellationToken ct)
    {
        string text = request.Text!;
        if (text.Length > TypeCharLimit)
            return InputResult.Fail(InputFailReason.OverLength,
                $"text of {text.Length} chars exceeds the {TypeCharLimit}-char cap per type action");

        var el = request.Element;
        if (request.TargetWindow == IntPtr.Zero)
            return InputResult.Fail(InputFailReason.PostFailed,
                "raw typing requires a target window");
        if (el is null)
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "no element bounds to verify ownership; refusing to post unverified input");

        Point center = _driver.GetElementCenter(el);
        if (center == Point.Empty)
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "element has no bounds; cannot verify window ownership");
        if (!_sink.VerifyWindowOwnership(request.TargetWindow, center.X, center.Y))
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "WindowFromPoint does not resolve to the target window; raw post refused");

        // CJ-P2-3: PostMessage cannot change the target thread's keyboard
        // state, so synthesizing VK_SHIFT around a VK never produced 'A',
        // '!', '@'. Text characters are therefore posted as WM_CHAR with the
        // UTF-16 code unit (surrogate pairs as two messages); only non-text
        // control characters still go through the WM_KEYDOWN/UP path, which
        // now carries a proper scan-code lParam.
        int skipped = 0;
        int pacedMs = 0;
        for (int i = 0; i < text.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            char c = text[i];
            bool ok;
            bool isTextChar = !char.IsControl(c) || c is '\r' or '\n' or '\t';
            if (isTextChar)
            {
                ok = _sink.PostCharToWindow(request.TargetWindow, c);
            }
            else
            {
                KeyScanResult scan = _sink.ScanKeyForTarget(c, request.TargetWindow);
                if (!scan.Success || scan.NeedsCtrlAlt)
                {
                    skipped++;
                    continue;
                }
                ok = _sink.PostKeyToWindow(request.TargetWindow, scan.VirtualKey, keyUp: false)
                     && _sink.PostKeyToWindow(request.TargetWindow, scan.VirtualKey, keyUp: true);
            }
            if (!ok)
                return InputResult.Fail(InputFailReason.PostFailed,
                    $"post failed at character {i} ('{c}')");

            if (i < text.Length - 1)
                pacedMs += await PaceAsync(ct).ConfigureAwait(false);
        }
        return new InputResult
        {
            Succeeded = true,
            Path = InputPathUsed.RawPost,
            SkippedCharacters = skipped,
            ElapsedPacingMs = pacedMs,
        };
    }

    /// <summary>Raw key post with the mandatory window-ownership check.</summary>
    private async Task<InputResult> BackgroundRawKeyAsync(InputRequest request, uint vk, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (request.TargetWindow == IntPtr.Zero)
            return InputResult.Fail(InputFailReason.PostFailed,
                "raw key post requires a target window");
        var el = request.Element;
        if (el is null)
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "no element bounds to verify ownership; refusing to post unverified input");

        Point center = _driver.GetElementCenter(el);
        if (center == Point.Empty)
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "element has no bounds; cannot verify window ownership");
        if (!_sink.VerifyWindowOwnership(request.TargetWindow, center.X, center.Y))
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "WindowFromPoint does not resolve to the target window; raw post refused");

        // CJ-P1-3 remainder: chord support. Modifiers go key-down BEFORE the
        // key and key-up AFTER it, in reverse order, so the target sees
        // ctrl-down, alt-down, key, alt-up, ctrl-up. A failed post is
        // reported honestly (the modifier may still be "held" as far as the
        // target thread's key state is concerned).
        List<uint> modifierVks = ModifierVirtualKeys(request.Modifiers);
        foreach (uint modVk in modifierVks)
        {
            if (!_sink.PostKeyToWindow(request.TargetWindow, modVk, keyUp: false))
                return InputResult.Fail(InputFailReason.PostFailed,
                    $"PostMessage modifier key-down for 0x{modVk:X04} failed");
        }

        if (!_sink.PostKeyPair(request.TargetWindow, vk))
            return InputResult.Fail(InputFailReason.PostFailed, $"PostMessage key pair for 0x{vk:X04} failed");

        for (int i = modifierVks.Count - 1; i >= 0; i--)
        {
            if (!_sink.PostKeyToWindow(request.TargetWindow, modifierVks[i], keyUp: true))
                return InputResult.Fail(InputFailReason.PostFailed,
                    $"PostMessage modifier key-up for 0x{modifierVks[i]:X04} failed");
        }
        return InputResult.Ok(InputPathUsed.RawPost);
    }

    /// <summary>Raw click post at the element's center — the pointer NEVER moves.</summary>
    /// <param name="clickCount">
    /// CJ-P1-3 remainder: 2 for DoubleClick (two clicks paced within the
    /// double-click threshold), 1 otherwise.
    /// </param>
    private async Task<InputResult> BackgroundRawClickAsync(InputRequest request, MouseButton button,
        int clickCount, CancellationToken ct)
    {
        if (request.TargetWindow == IntPtr.Zero)
            return InputResult.Fail(InputFailReason.PostFailed,
                "raw click fallback requires a target window");

        Point center = _driver.GetElementCenter(request.Element!);
        if (center == Point.Empty)
            return InputResult.Fail(InputFailReason.Unsupported,
                "element has no bounds; cannot post a raw click without moving the pointer");
        if (!_sink.VerifyWindowOwnership(request.TargetWindow, center.X, center.Y))
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "WindowFromPoint does not resolve to the target window; raw post refused");

        // CJ-P1-7: WM_LBUTTONDOWN needs CLIENT coordinates of the window that
        // receives it. Let the sink resolve the child window under the screen
        // point, verify it belongs to the target root, convert to client
        // coordinates and post there — posting screen coords to the top-level
        // window landed offset by the window position.
        for (int click = 0; click < clickCount; click++)
        {
            ct.ThrowIfCancellationRequested();
            if (!_sink.PostMouseClickAtScreenPoint(request.TargetWindow, center.X, center.Y, button))
                return InputResult.Fail(InputFailReason.PostFailed, "PostMessage click failed");
            if (click < clickCount - 1)
                await PaceAsync(ct).ConfigureAwait(false); // two clicks within the double-click threshold
        }
        return InputResult.Ok(InputPathUsed.RawPost);
    }

    // ===== Drive mode =====

    private async Task<InputResult> ExecuteDriveAsync(InputRequest request, CancellationToken ct)
    {
        return request.Kind switch
        {
            InputActionKind.TypeText => await DriveTypeTextAsync(request, ct).ConfigureAwait(false),
            InputActionKind.SetValue => await DriveTypeTextAsync(request, ct).ConfigureAwait(false),
            InputActionKind.PressKey => await DrivePressKeyAsync(request, ct).ConfigureAwait(false),
            InputActionKind.Invoke => await DriveMouseButtonAsync(request, MouseButton.Left, ct).ConfigureAwait(false),
            // CJ-P1-3 remainder: DoubleClick = two full paced click batches;
            // RightClick = one right-button click batch.
            InputActionKind.DoubleClick => await DriveDoubleClickAsync(request, ct).ConfigureAwait(false),
            InputActionKind.RightClick => await DriveMouseButtonAsync(request, MouseButton.Right, ct).ConfigureAwait(false),
            InputActionKind.Toggle or InputActionKind.Select => await DriveTapKeyOnTargetAsync(request, VK_SPACE, ct).ConfigureAwait(false),
            InputActionKind.Expand => await DriveTapKeyOnTargetAsync(request, VK_DOWN, ct).ConfigureAwait(false),
            InputActionKind.Collapse => await DriveTapKeyOnTargetAsync(request, VK_UP, ct).ConfigureAwait(false),
            InputActionKind.Focus => InputResult.Fail(InputFailReason.Unsupported,
                "Focus requires the UIA SetFocus pattern; drive mode cannot focus"),
            InputActionKind.Scroll => InputResult.Fail(InputFailReason.Unsupported,
                "Scroll requires the UIA ScrollPattern; drive mode cannot scroll"),
            _ => InputResult.Fail(InputFailReason.Unsupported, $"drive mode has no path for {request.Kind}"),
        };
    }

    /// <summary>
    /// CJ-P1-3 remainder: two full click batches paced within the double-click
    /// threshold. Each batch re-runs the ownership/focus guard so a stale
    /// target between the clicks fails instead of clicking the wrong thing.
    /// </summary>
    private async Task<InputResult> DriveDoubleClickAsync(InputRequest request, CancellationToken ct)
    {
        InputResult first = await DriveMouseButtonAsync(request, MouseButton.Left, ct).ConfigureAwait(false);
        if (!first.Succeeded)
            return first;
        await PaceAsync(ct).ConfigureAwait(false);
        return await DriveMouseButtonAsync(request, MouseButton.Left, ct).ConfigureAwait(false);
    }

    private async Task<InputResult> DrivePressKeyAsync(InputRequest request, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        uint vk = request.VirtualKey!.Value;

        // CJ-P1-3 remainder: modifier chords. Key-down order Ctrl→Shift→Alt→Win
        // before the key; key-up in REVERSE order after it. The modifier guard
        // (DrivePrechecks) already refused when the USER holds a guarded
        // modifier — our own synthetic modifiers are sent after that check, so
        // they never trip the guard.
        List<uint> modifierVks = ModifierVirtualKeys(request.Modifiers);

        var batch = new List<SyntheticInputRecord>(request.Hold ? 1 + modifierVks.Count : 2 + modifierVks.Count);
        foreach (uint modVk in modifierVks)
            batch.Add(new SyntheticInputRecord { IsDown = true, IsMouse = 0, Vk = modVk });
        batch.Add(new() { IsDown = true, IsMouse = 0, Vk = vk });
        SendInputsResult sent = _sink.SendInputs(batch, _tag);
        if (!sent.AllSent)
            return InputResult.Fail(InputFailReason.SendInputTruncated,
                $"SendInput accepted {sent.Sent}/{sent.Requested} records");

        if (request.Hold)
        {
            // Ledger order is the REVERSE of the down order so ForceReleaseAll
            // releases the key first, then the modifiers (up order mirrors).
            Ledger.HoldKey(vk, isDrive: true);
            for (int i = modifierVks.Count - 1; i >= 0; i--)
                Ledger.HoldKey(modifierVks[i], isDrive: true);
            return InputResult.Ok(InputPathUsed.SendInput, "key chord held; release via ForceReleaseAll");
        }

        var upBatch = new List<SyntheticInputRecord>(1 + modifierVks.Count)
        {
            new() { IsDown = false, IsMouse = 0, Vk = vk },
        };
        for (int i = modifierVks.Count - 1; i >= 0; i--)
            upBatch.Add(new SyntheticInputRecord { IsDown = false, IsMouse = 0, Vk = modifierVks[i] });
        SendInputsResult up = _sink.SendInputs(upBatch, _tag);
        return up.AllSent
            ? InputResult.Ok(InputPathUsed.SendInput)
            : InputResult.Fail(InputFailReason.SendInputTruncated, "key up was truncated; key may still be held");
    }

    /// <summary>
    /// CJ-P1-3 remainder: chord modifier VKs in key-DOWN order
    /// (Ctrl→Shift→Alt→Win). Empty for <see cref="KeyModifiers.None"/>.
    /// </summary>
    private static List<uint> ModifierVirtualKeys(KeyModifiers modifiers)
    {
        var vks = new List<uint>(4);
        if (modifiers.HasFlag(KeyModifiers.Ctrl)) vks.Add(VK_CONTROL);
        if (modifiers.HasFlag(KeyModifiers.Shift)) vks.Add(VK_SHIFT);
        if (modifiers.HasFlag(KeyModifiers.Alt)) vks.Add(VK_MENU);
        if (modifiers.HasFlag(KeyModifiers.Win)) vks.Add(VK_LWIN);
        return vks;
    }

    /// <summary>
    /// CJ-P0-3 target guard: resolve the element's center in SCREEN pixels,
    /// verify the target window owns that point, and focus the element via
    /// UIA SetFocus — all BEFORE the first record is sent. Without this the
    /// drive click/keys would land wherever the cursor/focus happens to be
    /// (the "click #12 hits Send instead of Cancel" safety bug). Returns the
    /// failure to surface, or null when the target is confirmed and focused.
    /// </summary>
    private InputResult? DriveTargetGuard(InputRequest request)
    {
        var el = request.Element;
        if (el is null)
            return null; // no element target (e.g. raw PressKey) — nothing to confirm

        Point center = _driver.GetElementCenter(el);
        if (center == Point.Empty)
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "element has no bounds; refusing to send drive input to an unverified target");
        if (request.TargetWindow != IntPtr.Zero
            && !_sink.VerifyWindowOwnership(request.TargetWindow, center.X, center.Y))
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "WindowFromPoint does not resolve to the target window; drive input refused");

        PatternResult focus = _driver.SetFocus(el);
        return focus.Ok
            ? null
            : InputResult.Fail(InputFailReason.PostFailed,
                $"could not focus the target element before sending drive input: {focus.Error ?? "unknown"}");
    }

    /// <summary>CJ-P0-3: drive CLICK at the element center. The move and the
    /// button press travel in ONE SendInput batch so there is no window in
    /// which the pointer sits at the target while the press has not happened
    /// — and no risk of pressing wherever the cursor already was.</summary>
    private async Task<InputResult> DriveMouseButtonAsync(InputRequest request, MouseButton button, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);

        Point center = _driver.GetElementCenter(request.Element!);
        if (center == Point.Empty)
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "element has no bounds; refusing to click an unverified target");
        if (request.TargetWindow != IntPtr.Zero
            && !_sink.VerifyWindowOwnership(request.TargetWindow, center.X, center.Y))
            return InputResult.Fail(InputFailReason.OwnershipCheckFailed,
                "WindowFromPoint does not resolve to the target window; drive click refused");
        PatternResult focus = _driver.SetFocus(request.Element!);
        if (!focus.Ok)
            return InputResult.Fail(InputFailReason.PostFailed,
                $"could not focus the target element before clicking: {focus.Error ?? "unknown"}");

        // One tagged batch: Move(abs) + Down [+ Up]. Coordinate records carry
        // MOUSEEVENTF_ABSOLUTE, so the move lands before the press in-order.
        var batch = new List<CoordinateInputRecord>(request.Hold ? 2 : 3)
        {
            CoordinateInputRecord.Move(center.X, center.Y, _tag),
        };
        batch.Add((button, isDown: true) switch
        {
            (MouseButton.Left, true) => CoordinateInputRecord.LeftDown(center.X, center.Y, _tag),
            (MouseButton.Right, true) => CoordinateInputRecord.RightDown(center.X, center.Y, _tag),
            _ => CoordinateInputRecord.MiddleDown(center.X, center.Y, _tag),
        });
        if (!request.Hold)
        {
            batch.Add((button, isDown: false) switch
            {
                (MouseButton.Left, false) => CoordinateInputRecord.LeftUp(center.X, center.Y, _tag),
                (MouseButton.Right, false) => CoordinateInputRecord.RightUp(center.X, center.Y, _tag),
                _ => CoordinateInputRecord.MiddleUp(center.X, center.Y, _tag),
            });
        }

        SendInputsResult sent = _sink.SendInputs(batch, _tag);
        if (!sent.AllSent)
            return InputResult.Fail(InputFailReason.SendInputTruncated,
                $"SendInput accepted {sent.Sent}/{sent.Requested} records");

        if (request.Hold)
        {
            Ledger.HoldButton(button, isDrive: true);
            return InputResult.Ok(InputPathUsed.SendInput, "button held at the element center; release via ForceReleaseAll");
        }
        return InputResult.Ok(InputPathUsed.SendInput, $"clicked at ({center.X},{center.Y}) as one move+down+up batch");
    }

    /// <summary>CJ-P0-3: focus/ownership guard, then tap SPACE/arrow on the
    /// focused target — the key lands on the element we confirmed, not on
    /// whatever happened to hold focus.</summary>
    private async Task<InputResult> DriveTapKeyOnTargetAsync(InputRequest request, uint vk, CancellationToken ct)
    {
        InputResult? guarded = DriveTargetGuard(request);
        if (guarded is not null)
            return guarded;
        return await DriveTapKeyAsync(request, vk, ct).ConfigureAwait(false);
    }

    private async Task<InputResult> DriveTapKeyAsync(InputRequest request, uint vk, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var batch = new List<SyntheticInputRecord>
        {
            new() { IsDown = true, IsMouse = 0, Vk = vk },
            new() { IsDown = false, IsMouse = 0, Vk = vk },
        };
        SendInputsResult sent = _sink.SendInputs(batch, _tag);
        return sent.AllSent
            ? InputResult.Ok(InputPathUsed.SendInput)
            : InputResult.Fail(InputFailReason.SendInputTruncated,
                $"SendInput accepted {sent.Sent}/{sent.Requested} records");
    }

    private async Task<InputResult> DriveTypeTextAsync(InputRequest request, CancellationToken ct)
    {
        string text = request.Text!;
        if (text.Length > TypeCharLimit)
            return InputResult.Fail(InputFailReason.OverLength,
                $"text of {text.Length} chars exceeds the {TypeCharLimit}-char cap per type action");

        // CJ-P0-3: focus the target element BEFORE the first keystroke so the
        // text goes into the confirmed field, not whatever currently holds
        // focus. PressKey with no element keeps its raw behavior.
        InputResult? guarded = DriveTargetGuard(request);
        if (guarded is not null)
            return guarded;

        int skipped = 0;
        int pacedMs = 0;
        for (int i = 0; i < text.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            char c = text[i];
            KeyScanResult scan = _sink.ScanKey(c);
            // CJ-P3-9: AltGr characters (Ctrl/Alt bits set by VkKeyScanEx) are
            // not typeable by synthetic Shift-wrapping — skipping is honest.
            if (!scan.Success || scan.NeedsCtrlAlt)
            {
                skipped++;
                continue;
            }
            var batch = new List<SyntheticInputRecord>(scan.NeedsShift ? 4 : 2);
            if (scan.NeedsShift)
                batch.Add(new SyntheticInputRecord { IsDown = true, IsMouse = 0, Vk = VK_SHIFT });
            batch.Add(new SyntheticInputRecord { IsDown = true, IsMouse = 0, Vk = scan.VirtualKey });
            batch.Add(new SyntheticInputRecord { IsDown = false, IsMouse = 0, Vk = scan.VirtualKey });
            if (scan.NeedsShift)
                batch.Add(new SyntheticInputRecord { IsDown = false, IsMouse = 0, Vk = VK_SHIFT });

            SendInputsResult sent = _sink.SendInputs(batch, _tag);
            if (!sent.AllSent)
                return InputResult.Fail(InputFailReason.SendInputTruncated,
                    $"SendInput accepted {sent.Sent}/{sent.Requested} records at character {i} ('{c}')");

            if (i < text.Length - 1)
                pacedMs += await PaceAsync(ct).ConfigureAwait(false);
        }
        return new InputResult
        {
            Succeeded = true,
            Path = InputPathUsed.SendInput,
            SkippedCharacters = skipped,
            ElapsedPacingMs = pacedMs,
        };
    }

    /// <summary>Pace between characters/bursts; returns the requested ms for telemetry.</summary>
    private async Task<int> PaceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _pacer(_charPaceMs).ConfigureAwait(false);
        return _charPaceMs;
    }

    // ===== Safety-layer entry point =====

    /// <summary>
    /// Release EVERYTHING we are currently holding (keys and buttons, both
    /// transports), draining the ledger. Called by the safety layer on
    /// Esc-twice / takeover / truncation. Idempotent.
    /// </summary>
    public void ForceReleaseAll()
    {
        IReadOnlyList<HoldEntry> entries = Ledger.Drain();
        if (entries.Count == 0)
            return;

        // Drive holds release in ONE tagged batch so the up-presses stay
        // distinguishable from the user's input; background holds release via
        // posts to the owning window.
        var driveBatch = new List<SyntheticInputRecord>();
        foreach (HoldEntry e in entries)
        {
            if (e.IsDrive)
            {
                driveBatch.Add(new SyntheticInputRecord { IsDown = false, IsMouse = (byte)(e.IsMouse ? 1 : 0), Vk = e.Vk, Button = e.Button });
            }
            else if (e.IsMouse)
            {
                _sink.PostMouseToWindow(e.Hwnd, e.X, e.Y, e.Button, isDown: false);
            }
            else
            {
                _sink.PostKeyToWindow(e.Hwnd, e.Vk, keyUp: true);
            }
        }
        if (driveBatch.Count > 0)
            _sink.SendInputs(driveBatch, _tag);
    }

    // ===== Coordinate input gated entry (P1-P4, P7, P8, P10) =====

    /// <summary>
    /// Executes a batch of coordinate-based input records through the full
    /// safety gate: validate → SafetyService.Decide → elevation re-check →
    /// window ownership re-check → IsStopped veto → ledger hold/release →
    /// sink call. ForceReleaseAll is guaranteed in try/finally.
    /// </summary>
    /// <param name="records">Coordinate input records to send.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>InputResult indicating success or failure reason.</returns>
    public async Task<InputResult> ExecuteCoordinateInputAsync(
        IReadOnlyList<CoordinateInputRecord> records,
        CancellationToken ct = default,
        IUIElement? gateElement = null)
    {
        // 1. Validate records
        if (records is null || records.Count == 0)
            return InputResult.Fail(InputFailReason.InvalidArgument, "records is null or empty");

        // Validate each record has required fields
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            // CJ-CORE-6: validate against the signed 16-bit pixel space, not 0..65535:
            // monitors left of / above the primary report negative physical pixels
            // (e.g. X = -960). RealInputSink.NormalizeAbsolute subtracts
            // SM_XVIRTUALSCREEN/SM_YVIRTUALSCREEN, so negative input is valid — the
            // old gate rejected it before normalization.
            if (r.X < -32768 || r.X > 65535 || r.Y < -32768 || r.Y > 65535)
                return InputResult.Fail(InputFailReason.InvalidArgument,
                    $"record {i}: coordinates out of range -32768..65535 (X={r.X}, Y={r.Y})");
        }

        // 2. Kill-switch: CoordinateInputEnabled must be true
        if (!_coordinateInputEnabled)
            return InputResult.Fail(InputFailReason.InvalidArgument,
                "CoordinateInputEnabled is false; coordinate input is disabled");

        // 3. Safety gate: construct a pseudo-request for Decide.
        // CJ-P1-14: carry the element we are acting on (when the caller
        // resolved one) so the gate's password-field floor can actually fire
        // — the old synthetic request had Element = null, so every
        // drag/scroll target bypassed it.
        var safetyRequest = new InputRequest
        {
            Kind = InputActionKind.Invoke, // generic kind for coordinate input
            Mode = InputMode.Drive,
            TargetWindow = _sink.GetForegroundWindow(),
            Element = gateElement,
        };
        GateDecision decision = _gate.Decide(safetyRequest);
        if (!decision.Allowed)
            return InputResult.Fail(InputFailReason.Vetoed,
                decision.Reason ?? "safety gate vetoed coordinate input");

        // 4. Elevation re-check (same as DrivePrechecks)
        IntPtr fgWindow = _sink.GetForegroundWindow();
        if (fgWindow != IntPtr.Zero && _sink.IsElevatedWindow(fgWindow))
            return InputResult.Fail(InputFailReason.ElevatedTarget,
                "target window is elevated (UIPI blocks cross-integrity posts and hooks)");

        // 5. Window ownership re-check using first record's coordinates
        var firstRecord = records[0];
        if (fgWindow != IntPtr.Zero && !_sink.VerifyWindowOwnership(fgWindow, firstRecord.X, firstRecord.Y))
            return InputResult.Fail(InputFailReason.ForegroundMismatch,
                "foreground window does not own the target coordinates");

        // 6. Execute. CJ-P1-14: coordinate input creates NO ledger holds, so
        // the old `finally { ForceReleaseAll(); }` never had anything of its
        // own to clean up — it only drained holds that OTHER in-flight
        // requests legitimately owned (their keys/buttons got released under
        // them). Run the sink call directly.
        ct.ThrowIfCancellationRequested();

        SendInputsResult sent = _sink.SendInputs(records, _tag);
        if (!sent.AllSent)
            return InputResult.Fail(InputFailReason.SendInputTruncated,
                $"SendInput accepted {sent.Sent}/{sent.Requested} coordinate records");

        return InputResult.Ok(InputPathUsed.SendInput, "coordinate input executed");
    }

    /// <summary>
    /// Convenience builder for coordinate-based scroll. Constructs a wheel
    /// record at the specified screen coordinates and calls the gated entry.
    /// </summary>
    /// <param name="x">Screen X coordinate.</param>
    /// <param name="y">Screen Y coordinate.</param>
    /// <param name="delta">Wheel delta (positive = forward/away, negative = backward/toward).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>InputResult from the gated entry.</returns>
    public async Task<InputResult> ExecuteCoordinateScrollAsync(
        int x, int y, int delta,
        CancellationToken ct = default,
        IUIElement? gateElement = null)
    {
        var records = new List<CoordinateInputRecord>
        {
            CoordinateInputRecord.Move(x, y, _tag),
            CoordinateInputRecord.Wheel(x, y, delta, _tag),
        };
        return await ExecuteCoordinateInputAsync(records, ct, gateElement).ConfigureAwait(false);
    }

    /// <summary>
    /// Convenience builder for coordinate-based drag. Constructs a move,
    /// left-down, move (optional intermediate points), left-up sequence
    /// and calls the gated entry.
    /// </summary>
    /// <param name="startX">Drag start X coordinate.</param>
    /// <param name="startY">Drag start Y coordinate.</param>
    /// <param name="endX">Drag end X coordinate.</param>
    /// <param name="endY">Drag end Y coordinate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="startGateElement">Element resolved for the drag START
    /// (optional; passed to the safety gate so its element checks fire —
    /// CJ-P1-14). The sequence always sends Move(start) BEFORE LeftDown so
    /// the press lands at the start point, not at the cursor (CJ-P1-6).</param>
    /// <returns>InputResult from the gated entry.</returns>
    public async Task<InputResult> ExecuteDragAsync(
        int startX, int startY, int endX, int endY,
        CancellationToken ct = default,
        IUIElement? startGateElement = null)
    {
        // CJ-P1-6: the drag START must be preceded by its own move — the
        // button-down record below is the THIRD record, never the first.
        var records = new List<CoordinateInputRecord>
        {
            CoordinateInputRecord.Move(startX, startY, _tag),
            CoordinateInputRecord.LeftDown(startX, startY, _tag),
            CoordinateInputRecord.Move(endX, endY, _tag),
            CoordinateInputRecord.LeftUp(endX, endY, _tag),
        };
        return await ExecuteCoordinateInputAsync(records, ct, startGateElement).ConfigureAwait(false);
    }
}