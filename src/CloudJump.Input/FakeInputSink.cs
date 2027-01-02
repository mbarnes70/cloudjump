namespace CloudJump.Input;

/// <summary>
/// In-memory sink for headless tests — records every Win32 call instead of
/// making it. Mirrors CloudJump.Uia's FakeUIAutomationAdapter: the service is
/// tested against this, so no CI box needs a real desktop session.
/// </summary>
public sealed class FakeInputSink : IInputSink
{
    /// <summary>One recorded SendInputs call: the records plus the tag that must be on every record.</summary>
    public sealed record SendInputsCall(IReadOnlyList<SyntheticInputRecord> Records, uint DExtraInfo)
    {
        public int TotalRecords => Records.Count;

        /// <summary>True when this call carried no records (nothing was tagged).</summary>
        public bool WasEmpty => Records.Count == 0;
    }

    /// <summary>One recorded coordinate SendInputs call: the records plus the tag.</summary>
    public sealed record CoordinateSendInputsCall(IReadOnlyList<CoordinateInputRecord> Records, uint DExtraInfo)
    {
        public int TotalRecords => Records.Count;

        /// <summary>True when this call carried no records.</summary>
        public bool WasEmpty => Records.Count == 0;
    }

    public List<SendInputsCall> SendInputsCalls { get; } = new();
    public List<CoordinateSendInputsCall> CoordinateSendInputsCalls { get; } = new();
    public List<(IntPtr Hwnd, uint Vk, bool KeyUp)> PostedKeys { get; } = new();

    /// <summary>CJ-P2-3: every WM_CHAR code unit posted (text typing path).</summary>
    public List<(IntPtr Hwnd, ushort CodeUnit)> PostedChars { get; } = new();

    /// <summary>Every record ever sent (flattened), for tag assertions.</summary>
    public IReadOnlyList<SyntheticInputRecord> AllSentRecords =>
        SendInputsCalls.SelectMany(c => c.Records).ToList();

    /// <summary>Every coordinate record ever sent (flattened), for tag assertions.</summary>
    public IReadOnlyList<CoordinateInputRecord> AllSentCoordinateRecords =>
        CoordinateSendInputsCalls.SelectMany(c => c.Records).ToList();

    // ===== Test knobs =====

    public bool ModifiersDown { get; set; }
    public bool ElevatedWindow { get; set; }
    public bool OwnershipVerified { get; set; } = true;
    public bool PostSucceeds { get; set; } = true;
    public bool SendInputSucceeds { get; set; } = true;
    public uint LastSentDExtraInfo { get; private set; }

    /// <summary>Chars that ScanKey should report as un-mappable (0xFFFF).</summary>
    public HashSet<char> Unmappable { get; } = new();

    /// <summary>Optional mapping override; defaults to a simple (vk, false) table.</summary>
    public Dictionary<char, KeyScanResult> ScanOverrides { get; } = new();

    // ===== IInputSink implementation =====

    public SendInputsResult SendInputs(IReadOnlyList<SyntheticInputRecord> records, uint dwExtraInfo)
    {
        LastSentDExtraInfo = dwExtraInfo;
        SendInputsCalls.Add(new SendInputsCall(records.ToList(), dwExtraInfo));
        return SendInputSucceeds
            ? new SendInputsResult(records.Count, records.Count)
            : SendInputsResult.Truncated(records.Count);
    }

    public SendInputsResult SendInputs(IReadOnlyList<CoordinateInputRecord> records, uint dwExtraInfo)
    {
        LastSentDExtraInfo = dwExtraInfo;
        CoordinateSendInputsCalls.Add(new CoordinateSendInputsCall(records.ToList(), dwExtraInfo));
        return SendInputSucceeds
            ? new SendInputsResult(records.Count, records.Count)
            : SendInputsResult.Truncated(records.Count);
    }

    public bool AreGuardedModifiersDown() => ModifiersDown;

    public KeyScanResult ScanKey(char c)
    {
        if (Unmappable.Contains(c))
            return KeyScanResult.Failure;
        if (ScanOverrides.TryGetValue(c, out var r))
            return r;
        // Deterministic default: printable char c → vk = (ushort)c, no shift.
        return new KeyScanResult((ushort)c);
    }

    public KeyScanResult ScanKeyForTarget(char c, IntPtr targetWindow)
    {
        ScanKeyForTargetCalls.Add((c, targetWindow));
        return ScanKey(c);
    }

    /// <summary>CJ-P3-9: records ScanKeyForTarget calls for assertions.</summary>
    public List<(char Ch, IntPtr TargetWindow)> ScanKeyForTargetCalls { get; } = new();

    public bool VerifyWindowOwnership(IntPtr targetWindow, int x, int y) => OwnershipVerified;

    public bool IsElevatedWindow(IntPtr hwnd) => ElevatedWindow;

    public bool PostKeyToWindow(IntPtr hwnd, uint vk, bool keyUp)
    {
        if (!PostSucceeds)
            return false;
        PostedKeys.Add((hwnd, vk, keyUp));
        return true;
    }

    public bool PostCharToWindow(IntPtr hwnd, ushort codeUnit)
    {
        if (!PostSucceeds)
            return false;
        PostedChars.Add((hwnd, codeUnit));
        return true;
    }

    public bool PostKeyPair(IntPtr hwnd, uint vk)
    {
        bool down = PostKeyToWindow(hwnd, vk, keyUp: false);
        bool up = PostKeyToWindow(hwnd, vk, keyUp: true);
        return down && up;
    }

    public List<(IntPtr Hwnd, int X, int Y, MouseButton Button)> PostedMouseClicks { get; } = new();

    /// <summary>Every mouse-button down/up posted to a window (post, not click).</summary>
    public List<(IntPtr Hwnd, int X, int Y, MouseButton Button, bool IsDown)> PostedMouse { get; } = new();

    public IntPtr ForegroundWindow { get; set; } = new IntPtr(0x42);

    public bool PostMouseClick(IntPtr hwnd, int x, int y, MouseButton button)
    {
        if (!PostSucceeds)
            return false;
        PostedMouseClicks.Add((hwnd, x, y, button));
        return true;
    }

    public bool PostMouseToWindow(IntPtr hwnd, int x, int y, MouseButton button, bool isDown)
    {
        if (!PostSucceeds)
            return false;
        PostedMouse.Add((hwnd, x, y, button, isDown));
        return true;
    }

    /// <summary>Every screen-point click posted via the CJ-P1-7 child-window path.</summary>
    public List<(IntPtr TargetWindow, int ScreenX, int ScreenY, MouseButton Button)> PostedScreenClicks { get; } = new();

    public bool PostMouseClickAtScreenPoint(IntPtr targetWindow, int screenX, int screenY, MouseButton button)
    {
        if (!PostSucceeds)
            return false;
        PostedScreenClicks.Add((targetWindow, screenX, screenY, button));
        return true;
    }

    public IntPtr GetForegroundWindow() => ForegroundWindow;
}
