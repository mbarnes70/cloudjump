using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace CloudJump.Input;

/// <summary>
/// Real Win32 sink. ALL P/Invoke lives here — the rest of the project only
/// sees <see cref="IInputSink"/>, so headless tests run through
/// <see cref="FakeInputSink"/> with identical decision logic.
/// </summary>
public sealed class RealInputSink : IInputSink
{
    // ===== Win32 constants =====
    private const uint INPUT_KEYBOARD = 1;
    private const uint INPUT_MOUSE = 0;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_CHAR = 0x0102; // CJ-P2-3: background text typing
    private const uint MAPVK_VK_TO_VSC = 0;
    private const int KF_UP = 0x8000; // lParam key-up flag (high bit of the word)
    private const int GA_ROOT = 2;
    private const uint TOKEN_QUERY = 0x0008;
    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int TokenIntegrityLevel = 25;

    // MOUSEEVENTF_* constants for coordinate input (SendInput mouse records)
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    /// <summary>All eight modifier keys the drive-mode guard refuses on.
    /// CJ-P3-9: 0x10 is the GENERIC VK_SHIFT (either physical Shift key) and
    /// 0x11 the GENERIC VK_CONTROL — they are not left/right specific. The
    /// left/right distinctions live in 0xA0-0xA5; we guard the generic pair
    /// plus the explicit left/right Ctrl/Alt and Win keys.</summary>
    private static readonly uint[] GuardedModifiers =
    {
        0x10, // VK_SHIFT (generic — either Shift key)
        0x11, // VK_CONTROL (generic — either Ctrl key)
        0xA2, // VK_LCONTROL
        0xA3, // VK_RCONTROL
        0xA4, // VK_LMENU (left Alt)
        0xA5, // VK_RMENU (right Alt / AltGr)
        0x5B, // VK_LWIN
        0x5C, // VK_RWIN
    };

    // ===== P/Invoke =====

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput mi;
        [FieldOffset(0)] public KeyboardInput ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int x;
        public int y;
    }

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SendInput")]
    private static extern uint SendInput(uint nInputs, INPUT[] pgInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern short VkKeyScanExW(char ch, IntPtr dwhkl, uint flags);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref Point pt);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr GetForegroundWindowNative();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritLocal, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint bufferLength, out uint returnLength);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Maps (Button, IsDown) to the correct Win32 MOUSEEVENTF flag and mouseData value.
    /// </summary>
    private static (uint dwFlags, uint mouseData) GetMouseFlagsAndData(MouseButton button, bool isDown)
        => button switch
        {
            MouseButton.Left => (isDown ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP, 0u),
            MouseButton.Right => (isDown ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP, 0u),
            MouseButton.Middle => (isDown ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP, 0u),
            _ => (0u, 0u)
        };

    public SendInputsResult SendInputs(IReadOnlyList<SyntheticInputRecord> records, uint dwExtraInfo)
    {
        if (records.Count == 0)
            return new SendInputsResult(0, 0);

        // dwExtraInfo is a stable int-sized tag: every record in the batch
        // carries it so our events are distinguishable from the user's.
        IntPtr tag = new IntPtr(unchecked((int)dwExtraInfo));

        INPUT[] inputs = new INPUT[records.Count];
        for (int i = 0; i < records.Count; i++)
        {
            SyntheticInputRecord r = records[i];
            INPUT input = new INPUT();
            if (r.IsMouse == 1)
            {
                // Drive mode: real button press at the current pointer location
                // (no move — the caller positioned the pointer beforehand).
                input.type = INPUT_MOUSE;
                (uint dwFlags, uint mouseData) = GetMouseFlagsAndData(r.Button, r.IsDown);
                input.u.mi = new MouseInput
                {
                    mouseData = mouseData,
                    dwFlags = dwFlags,
                    dwExtraInfo = tag,
                };
            }
            else
            {
                input.type = INPUT_KEYBOARD;
                input.u.ki = new KeyboardInput
                {
                    wVk = (ushort)r.Vk,
                    dwFlags = r.IsDown ? 0 : KEYEVENTF_KEYUP,
                    dwExtraInfo = tag,
                };
            }
            inputs[i] = input;
        }

        int cbSize = Marshal.SizeOf<INPUT>();
        uint sent = SendInput((uint)inputs.Length, inputs, cbSize);
        return new SendInputsResult((int)sent, inputs.Length);
    }

    /// <summary>
    /// Normalizes absolute coordinates to the 0..65535 range required by
    /// SendInput with MOUSEEVENTF_ABSOLUTE. The system expects coordinates
    /// where (0,0) is top-left and (65535,65535) is bottom-right of the
    /// primary monitor (or virtual screen depending on DPI awareness).
    /// </summary>
    /// <param name="x">Screen X coordinate in pixels.</param>
    /// <param name="y">Screen Y coordinate in pixels.</param>
    /// <returns>Normalized (X, Y) tuple in 0..65535 range.</returns>
    private static (int X, int Y) NormalizeAbsolute(int x, int y)
    {
        // Get system metrics for virtual screen bounds
        int vScreenWidth = GetSystemMetrics(78); // SM_CXVIRTUALSCREEN
        int vScreenHeight = GetSystemMetrics(79); // SM_CYVIRTUALSCREEN
        int vScreenLeft = GetSystemMetrics(76);   // SM_XVIRTUALSCREEN
        int vScreenTop = GetSystemMetrics(77);    // SM_YVIRTUALSCREEN

        return (NormalizeToRange(x, vScreenLeft, vScreenWidth),
                NormalizeToRange(y, vScreenTop, vScreenHeight));
    }

    /// <summary>
    /// CJ-P3-8: maps one axis from pixel space to the 0..65535 range that
    /// MOUSEEVENTF_ABSOLUTE expects. Divides by <c>extent - 1</c>, NOT
    /// extent: pixel indices run 0..extent-1, so the right/bottom pixel must
    /// normalize to exactly 65535 (dividing by extent clipped 65535 to 65534
    /// and mis-landed clicks by up to one pixel). Degenerate extents (&lt;= 1)
    /// normalize to 0.
    /// </summary>
    /// <param name="coord">Pixel coordinate (may be negative for monitors left/above the origin).</param>
    /// <param name="origin">Screen-space origin of the range (SM_XVIRTUALSCREEN / SM_YVIRTUALSCREEN).</param>
    /// <param name="extent">Pixel extent of the range (SM_CXVIRTUALSCREEN / SM_CYVIRTUALSCREEN).</param>
    internal static int NormalizeToRange(int coord, int origin, int extent)
    {
        if (extent <= 1)
            return 0;
        int norm = (int)(((long)(coord - origin) * 65535) / (extent - 1));
        return Math.Clamp(norm, 0, 65535);
    }

    /// <summary>
    /// Sends coordinate-based input records (mouse move, button, wheel) via SendInput.
    /// Each record carries absolute screen coordinates that are normalized internally
    /// to the 0..65535 range required by MOUSEEVENTF_ABSOLUTE.
    /// </summary>
    /// <param name="records">Coordinate input records to send.</param>
    /// <param name="dwExtraInfo">Tag injected via dwExtraInfo on every record.</param>
    /// <returns>Result with sent count and total count.</returns>
    public SendInputsResult SendInputs(IReadOnlyList<CoordinateInputRecord> records, uint dwExtraInfo)
    {
        if (records.Count == 0)
            return new SendInputsResult(0, 0);

        IntPtr tag = new IntPtr(unchecked((int)dwExtraInfo));

        INPUT[] inputs = new INPUT[records.Count];
        for (int i = 0; i < records.Count; i++)
        {
            CoordinateInputRecord r = records[i];
            (int normX, int normY) = NormalizeAbsolute(r.X, r.Y);

            INPUT input = new INPUT
            {
                type = INPUT_MOUSE,
                u = new InputUnion
                {
                    mi = new MouseInput
                    {
                        dx = normX,
                        dy = normY,
                        mouseData = r.Data,
                        dwFlags = r.Flags,
                        time = r.Time,
                        dwExtraInfo = tag,
                    }
                }
            };
            inputs[i] = input;
        }

        int cbSize = Marshal.SizeOf<INPUT>();
        uint sent = SendInput((uint)inputs.Length, inputs, cbSize);
        return new SendInputsResult((int)sent, inputs.Length);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    public bool AreGuardedModifiersDown()
    {
        foreach (uint vk in GuardedModifiers)
        {
            short state = GetAsyncKeyState((int)vk);
            if ((state & unchecked((short)0x8000)) != 0)
                return true;
        }
        return false;
    }

    public KeyScanResult ScanKey(char c)
    {
        // CJ-P3-9: GetKeyboardLayout(0) returns the CALLING thread's layout —
        // it knows nothing about any "foreground window". Prefer
        // ScanKeyForTarget when the target window is known.
        return ScanKeyForTarget(c, IntPtr.Zero);
    }

    /// <summary>
    /// CJ-P3-9: maps a character using the keyboard layout of the thread that
    /// OWNS the target window (GetWindowThreadProcessId → GetKeyboardLayout),
    /// falling back to the calling thread's layout when the thread cannot be
    /// resolved. AltGr characters (Ctrl/Alt bits set by VkKeyScanExW) are
    /// surfaced via <see cref="KeyScanResult.NeedsCtrlAlt"/> so callers can
    /// skip them instead of typing the wrong glyph.
    /// </summary>
    public KeyScanResult ScanKeyForTarget(char c, IntPtr targetWindow)
    {
        IntPtr layout = IntPtr.Zero;
        if (targetWindow != IntPtr.Zero)
        {
            uint threadId = GetWindowThreadProcessId(targetWindow, out _);
            if (threadId != 0)
                layout = GetKeyboardLayout(threadId);
        }
        if (layout == IntPtr.Zero)
            layout = GetKeyboardLayout(0); // calling thread's layout (fallback)
        short raw = VkKeyScanExW(c, layout, 0);
        return new KeyScanResult((ushort)raw);
    }

    public bool VerifyWindowOwnership(IntPtr targetWindow, int x, int y)
    {
        if (targetWindow == IntPtr.Zero)
            return false;
        IntPtr atPoint = WindowFromPoint(new Point { x = x, y = y });
        if (atPoint == IntPtr.Zero)
            return false;
        // Ownership = the window under the point is the target, or a child of
        // the same top-level window (never another app's window).
        return GetAncestor(atPoint, GA_ROOT) == GetAncestor(targetWindow, GA_ROOT);
    }

    public bool IsElevatedWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        uint targetPid = 0;
        if (GetWindowThreadProcessId(hwnd, out targetPid) == 0)
            return false;
        int ownPid = (int)GetCurrentProcessId();
        long targetIntegrity = QueryIntegrityLevel((int)targetPid);
        long ownIntegrity = QueryIntegrityLevel(ownPid);
        // Our hooks cannot deliver over a window running at a higher integrity
        // level (the §6.3 elevated-window caveat). Unknown values (0) never
        // count as "higher" — we only warn on a definite elevation.
        return targetIntegrity > 0 && targetIntegrity > ownIntegrity;
    }

    /// <summary>
    /// CJ-P2-3: builds the WM_KEYDOWN/WM_KEYUP lParam: repeat count 1,
    /// scan code from MapVirtualKey (some apps reject lParam = 0 posts),
    /// KF_UP set on the key-up event.
    /// </summary>
    internal static IntPtr BuildKeyLParam(uint vk, bool keyUp)
    {
        uint scan = MapVirtualKeyW(vk, MAPVK_VK_TO_VSC);
        uint lParam = 1u | (scan << 16);
        if (keyUp)
            lParam |= (uint)KF_UP << 16; // KF_UP lives in the HIGH word → lParam bit 31
        return new IntPtr(unchecked((nint)lParam));
    }

    public bool PostKeyToWindow(IntPtr hwnd, uint vk, bool keyUp)
    {
        int msg = keyUp ? WM_KEYUP : WM_KEYDOWN;
        IntPtr wParam = new IntPtr((int)vk);
        return PostMessageW(hwnd, msg, wParam, BuildKeyLParam(vk, keyUp));
    }

    /// <summary>CJ-P2-3: one WM_CHAR with a UTF-16 code unit — text typing
    /// must carry the final character because PostMessage cannot change the
    /// target's keyboard state (VK_SHIFT posts are invisible to it).</summary>
    public bool PostCharToWindow(IntPtr hwnd, ushort codeUnit)
    {
        return PostMessageW(hwnd, WM_CHAR, new IntPtr(unchecked((int)(ushort)codeUnit)), IntPtr.Zero);
    }

    public bool PostKeyPair(IntPtr hwnd, uint vk)
    {
        bool down = PostKeyToWindow(hwnd, vk, keyUp: false);
        bool up = PostKeyToWindow(hwnd, vk, keyUp: true);
        return down && up;
    }

    public bool PostMouseClick(IntPtr hwnd, int x, int y, MouseButton button)
    {
        bool down = PostMouseToWindow(hwnd, x, y, button, isDown: true);
        bool up = PostMouseToWindow(hwnd, x, y, button, isDown: false);
        return down && up;
    }

    public bool PostMouseToWindow(IntPtr hwnd, int x, int y, MouseButton button, bool isDown)
    {
        (int downMsg, int upMsg, int mouseFlag) = button switch
        {
            MouseButton.Left => (0x0201, 0x0202, 0x0001), // WM_LBUTTON*, MK_LBUTTON
            MouseButton.Right => (0x0204, 0x0205, 0x0002), // WM_RBUTTON*, MK_RBUTTON
            MouseButton.Middle => (0x0207, 0x0208, 0x0004), // WM_MBUTTON*, MK_MBUTTON
            _ => (0, 0, 0)
        };
        int msg = isDown ? downMsg : upMsg;
        // lParam = MAKELPARAM(x, y); wParam = the button flag. CJ-P1-7: client
        // coordinates can be NEGATIVE (child windows whose origin lies to the
        // left/above of the point — e.g. scrolled content), so the low/high
        // words must keep the two's-complement bit patterns, which the old
        // (ushort)-only packing already did for x but corrupted for y via the
        // shift. Mask each coordinate to its 16 bits explicitly.
        IntPtr lParam = new IntPtr(unchecked((x & 0xFFFF) | ((y & 0xFFFF) << 16)));
        return PostMessageW(hwnd, msg, new IntPtr(mouseFlag), lParam);
    }

    /// <summary>
    /// CJ-P1-7: WM_LBUTTONDOWN lParam must be the CLIENT coordinates of the
    /// window that receives the message. The old path posted UIA SCREEN
    /// coordinates to the top-level target window, so the click landed
    /// offset by the window position (or on the wrong child). Resolve the
    /// child window under the screen point, verify it belongs to the
    /// target's root, convert with ScreenToClient and post to the child.
    /// </summary>
    public bool PostMouseClickAtScreenPoint(IntPtr targetWindow, int screenX, int screenY, MouseButton button)
    {
        if (targetWindow == IntPtr.Zero)
            return false;

        IntPtr child = WindowFromPoint(new Point { x = screenX, y = screenY });
        if (child == IntPtr.Zero)
            return false;

        // The child must live in the target's own top-level window (never
        // another app's) — same ownership rule as VerifyWindowOwnership.
        if (GetAncestor(child, GA_ROOT) != GetAncestor(targetWindow, GA_ROOT))
            return false;

        var client = new Point { x = screenX, y = screenY };
        if (!ScreenToClient(child, ref client))
            return false;

        return PostMouseClick(child, client.x, client.y, button);
    }

    public IntPtr GetForegroundWindow()
    {
        return GetForegroundWindowNative();
    }

    /// <summary>
    /// Query a process's token integrity RID (0x2000=UIAccess, 0x3000=Medium,
    /// 0x4000=High, 0x5000=System). Returns 0 when it cannot be determined.
    /// </summary>
    private static long QueryIntegrityLevel(int pid)
    {
        IntPtr proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (proc == IntPtr.Zero)
            return 0;
        try
        {
            if (!OpenProcessToken(proc, TOKEN_QUERY, out IntPtr token))
                return 0;
            try
            {
                // Two-pass GetTokenInformation: size, then read.
                if (!GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out uint needed) && needed == 0)
                    return 0;
                IntPtr buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, out _))
                        return 0;
                    // TOKEN_MANDATORY_LABEL { SID_AND_ATTRIBUTES Label } — the label
                    // SID is the first field (a pointer on the native struct).
                    IntPtr labelSid = Marshal.ReadIntPtr(buffer);
                    if (labelSid == IntPtr.Zero)
                        return 0;
                    // SID header layout: Revision (1 byte @0), SubAuthorityCount
                    // (1 byte @1), IdentifierAuthority (6 bytes @2..7); the
                    // sub-authority DWORDs start at offset 8. The RID of an
                    // integrity SID (S-1-16-<rid>) is its LAST sub-authority.
                    // (The old code read SubAuthorityCount as an Int32 at offset
                    // 4 — garbage inside IdentifierAuthority — so the loop walked
                    // far past the SID and raised AccessViolationException on
                    // every call; caught by the Phase-4 VM live drive.)
                    int subAuthorityCount = Marshal.ReadByte(labelSid, 1);
                    long rid = 0;
                    for (int i = 0; i < subAuthorityCount; i++)
                        rid = (uint)Marshal.ReadInt32(labelSid, 8 + i * 4);
                    return rid;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(proc);
        }
    }
}
