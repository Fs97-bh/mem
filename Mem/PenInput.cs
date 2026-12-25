using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Point = System.Drawing.Point;

namespace Mem;

/// <summary>
/// Stage-2 synthetic pen: a PT_PEN synthetic pointer device
/// (InjectSyntheticPointerInput) taps at coordinates without ever
/// moving the owner's mouse, plus injected keyboard input
/// (SendInput, Unicode) for type/key into the foreground window.
/// Pen input is Z-order routed: it lands on the topmost window at
/// the point, which is why the bridge checks occlusion first and
/// refuses rather than tapping an occluder. Honest limits: some
/// apps ignore pen taps or treat them differently from mouse
/// clicks (games, some Electron/canvas surfaces, elevated windows
/// under UIPI); a failed injection is reported, never retried
/// blindly, and the semantic stage-1 path stays preferred.
/// </summary>
internal static class PenInput
{
    internal sealed record ForegroundInfo(
        IntPtr Handle, IntPtr Root, string Title,
        string ProcessName, bool IsOwnProcess);

    // ---- window inspection (occlusion / identity) ----

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(
        IntPtr hwnd, out uint processId);

    // CA1838: StringBuilder marshalling is the documented GetWindowText
    // pattern and this runs once per foreground check, not in a hot
    // loop; a char buffer would add unsafe code for no measured gain.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance",
        "CA1838:Avoid StringBuilder parameters for P/Invokes",
        Justification = "Documented GetWindowText pattern; not hot.")]
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(
        IntPtr hwnd, StringBuilder text, int maxCount);

    private const uint GaRoot = 2;

    public static ForegroundInfo? Foreground()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        return Describe(hwnd);
    }

    /// <summary>Root window actually at the point, for the
    /// occlusion check. Zero when nothing is there.</summary>
    public static IntPtr RootAtPoint(int x, int y)
    {
        IntPtr hwnd = WindowFromPoint(new Point(x, y));
        return hwnd == IntPtr.Zero
            ? IntPtr.Zero : GetAncestor(hwnd, GaRoot);
    }

    private static ForegroundInfo Describe(IntPtr hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        string processName = "";
        try
        {
            using var process = Process.GetProcessById((int)pid);
            processName = process.ProcessName;
        }
        catch { /* name is a block signal only */ }
        var title = new StringBuilder(512);
        _ = GetWindowText(hwnd, title, title.Capacity);
        return new ForegroundInfo(
            hwnd, GetAncestor(hwnd, GaRoot),
            title.ToString(), processName,
            pid == (uint)Environment.ProcessId);
    }

    // ---- last-input (yield to the owner) ----

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    /// <summary>Millisecond tick of the last system input (any
    /// device, including injected), or 0 when unavailable.</summary>
    public static long LastInputTick()
    {
        var info = new LastInputInfo
        { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Time : 0;
    }

    public static long NowTick() => Environment.TickCount64 & 0xFFFFFFFFL;

    // ---- synthetic pen tap ----

    private const uint PtPen = 3;
    private const uint PointerFeedbackDefault = 1;
    private const uint PointerFlagNew = 0x00000001;
    private const uint PointerFlagInRange = 0x00000002;
    private const uint PointerFlagInContact = 0x00000004;
    private const uint PointerFlagFirstButton = 0x00000010;
    private const uint PointerFlagPrimary = 0x00002000;
    private const uint PointerFlagDown = 0x00010000;
    private const uint PointerFlagUpdate = 0x00020000;
    private const uint PointerFlagUp = 0x00040000;
    private const uint PenMaskPressure = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        public uint PointerType;
        public uint PointerId;
        public uint FrameId;
        public uint PointerFlags;
        public IntPtr SourceDevice;
        public IntPtr HwndTarget;
        public Point PixelLocation;
        public Point HimetricLocation;
        public Point PixelLocationRaw;
        public Point HimetricLocationRaw;
        public uint Time;
        public uint HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerPenInfo
    {
        public PointerInfo PointerInfo;
        public uint PenFlags;
        public uint PenMask;
        public uint Pressure;
        public uint Rotation;
        public int TiltX;
        public int TiltY;
    }

    // POINTER_TYPE_INFO is a union; its size is the largest member
    // (POINTER_TOUCH_INFO, 144 bytes on x64) after the type field.
    [StructLayout(LayoutKind.Explicit, Size = 152)]
    private struct PointerTypeInfo
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public PointerPenInfo PenInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateSyntheticPointerDevice(
        uint pointerType, uint maxCount, uint mode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectSyntheticPointerInput(
        IntPtr device, PointerTypeInfo[] info, uint count);

    [DllImport("user32.dll")]
    private static extern void DestroySyntheticPointerDevice(
        IntPtr device);

    /// <summary>One pen tap: hover, down, up, leave range. The
    /// owner's mouse cursor is not moved by pen injection.</summary>
    public static bool Tap(int x, int y, out string error)
    {
        error = "";
        IntPtr device = CreateSyntheticPointerDevice(
            PtPen, 1, PointerFeedbackDefault);
        if (device == IntPtr.Zero)
        {
            error = "Synthetic pen device could not be created " +
                    $"(Win32 {Marshal.GetLastWin32Error()}).";
            return false;
        }
        try
        {
            PointerTypeInfo Frame(uint flags, uint pressure) => new()
            {
                Type = PtPen,
                PenInfo = new PointerPenInfo
                {
                    PointerInfo = new PointerInfo
                    {
                        PointerType = PtPen,
                        PointerId = 0,
                        PointerFlags = flags,
                        PixelLocation = new Point(x, y),
                        PixelLocationRaw = new Point(x, y)
                    },
                    PenMask = PenMaskPressure,
                    Pressure = pressure
                }
            };
            var frames = new[]
            {
                Frame(PointerFlagNew | PointerFlagInRange |
                      PointerFlagPrimary | PointerFlagUpdate, 0),
                Frame(PointerFlagInRange | PointerFlagInContact |
                      PointerFlagFirstButton | PointerFlagPrimary |
                      PointerFlagDown, 512),
                Frame(PointerFlagInRange | PointerFlagPrimary |
                      PointerFlagUp, 0),
                Frame(PointerFlagPrimary | PointerFlagUpdate, 0)
            };
            foreach (var frame in frames)
            {
                if (!InjectSyntheticPointerInput(
                        device, new[] { frame }, 1))
                {
                    error = "Pen injection failed " +
                            $"(Win32 {Marshal.GetLastWin32Error()}). " +
                            "The target may ignore pen input or be " +
                            "elevated.";
                    return false;
                }
                Thread.Sleep(30);
            }
            return true;
        }
        finally
        {
            DestroySyntheticPointerDevice(device);
        }
    }

    // ---- injected keyboard (type / key) ----

    private const uint InputKeyboard = 1;
    private const uint KeyEventExtended = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const ushort VkReturn = 0x0D;
    private const ushort VkTab = 0x09;
    private const ushort VkControl = 0x11;
    private const ushort VkShift = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeybdInput Keyboard;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(
        uint count, Input[] inputs, int size);

    private static bool Send(params Input[] inputs) =>
        SendInput((uint)inputs.Length, inputs,
            Marshal.SizeOf<Input>()) == (uint)inputs.Length;

    private static Input KeyEvent(ushort vk, bool up) => new()
    {
        Type = InputKeyboard,
        Keyboard = new KeybdInput
        {
            VirtualKey = vk,
            Flags = up ? KeyEventKeyUp : 0
        }
    };

    /// <summary>Type text as Unicode key events (layout-proof for
    /// Arabic/English mixing); newline/tab become Enter/Tab.
    /// Events are batched (128 chars per SendInput call, 4.0.22)
    /// instead of two syscalls per character — same event stream,
    /// far fewer calls on long text.</summary>
    public static bool TypeText(string text, out string error)
    {
        error = "";
        var events = new List<Input>(256);
        bool Flush()
        {
            if (events.Count == 0) return true;
            bool ok = Send(events.ToArray());
            events.Clear();
            return ok;
        }
        foreach (char c in text)
        {
            if (c == '\n')
            {
                events.Add(KeyEvent(VkReturn, false));
                events.Add(KeyEvent(VkReturn, true));
            }
            else if (c == '\t')
            {
                events.Add(KeyEvent(VkTab, false));
                events.Add(KeyEvent(VkTab, true));
            }
            else
            {
                events.Add(new Input
                {
                    Type = InputKeyboard,
                    Keyboard = new KeybdInput
                    {
                        ScanCode = c,
                        Flags = KeyEventUnicode
                    }
                });
                events.Add(new Input
                {
                    Type = InputKeyboard,
                    Keyboard = new KeybdInput
                    {
                        ScanCode = c,
                        Flags = KeyEventUnicode | KeyEventKeyUp
                    }
                });
            }
            if (events.Count >= 256 && !Flush())
            {
                error = "Keyboard injection failed " +
                        $"(Win32 {Marshal.GetLastWin32Error()}).";
                return false;
            }
        }
        if (!Flush())
        {
            error = "Keyboard injection failed " +
                    $"(Win32 {Marshal.GetLastWin32Error()}).";
            return false;
        }
        return true;
    }

    /// <summary>One allowlisted key (optionally with Ctrl held).</summary>
    public static bool PressKey(
        ushort virtualKey, bool needsCtrl, out string error) =>
        PressKey(virtualKey, needsCtrl, false, out error);

    public static bool PressKey(
        ushort virtualKey, bool needsCtrl, bool needsShift,
        out string error)
    {
        error = "";
        var events = new List<Input>();
        if (needsCtrl) events.Add(KeyEvent(VkControl, false));
        if (needsShift) events.Add(KeyEvent(VkShift, false));
        events.Add(KeyEvent(virtualKey, false));
        events.Add(KeyEvent(virtualKey, true));
        if (needsShift) events.Add(KeyEvent(VkShift, true));
        if (needsCtrl) events.Add(KeyEvent(VkControl, true));
        if (!Send(events.ToArray()))
        {
            error = "Keyboard injection failed " +
                    $"(Win32 {Marshal.GetLastWin32Error()}).";
            return false;
        }
        return true;
    }
}
