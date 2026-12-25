using System.Runtime.InteropServices;
using Point = System.Drawing.Point;

namespace Mem;

/// <summary>
/// Stage-3 explicit foreground input: real mouse movement, clicks,
/// drags and wheel via SendInput (absolute coordinates over the
/// virtual desktop). This DOES move the owner's cursor, which is
/// why the bridge only reaches here after a separate explicit local
/// enable for the current session, with the stage-2 window blocks,
/// occlusion and yield checks, ripple-only intent, audit-before-
/// action, and cursor-position restore for click/drag/scroll.
/// Honest limits: elevated windows refuse injected input (UIPI);
/// a failed or partial injection is reported, never retried
/// blindly. Keyboard type/key reuse PenInput (same allowlist).
/// </summary>
internal static class ForegroundInput
{
    private const uint InputMouse = 0;
    private const uint MouseMove = 0x0001;
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint RightDown = 0x0008;
    private const uint RightUp = 0x0010;
    private const uint MouseWheel = 0x0800;
    private const uint MouseHWheel = 0x1000;
    private const uint Absolute = 0x8000;
    private const uint VirtualDesk = 0x4000;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    // INPUT union: type + padding, then the largest member
    // (MOUSEINPUT, 32 bytes on x64) — same layout as PenInput.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mouse;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(
        uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    public static bool TryGetCursor(out int x, out int y)
    {
        bool ok = GetCursorPos(out Point point);
        x = point.X;
        y = point.Y;
        return ok;
    }

    private static bool Send(params Input[] inputs) =>
        SendInput((uint)inputs.Length, inputs,
            Marshal.SizeOf<Input>()) == (uint)inputs.Length;

    private static Input MouseEvent(
        uint flags, int x = 0, int y = 0, int data = 0) => new()
    {
        Type = InputMouse,
        Mouse = new MouseInput
        {
            Dx = x,
            Dy = y,
            MouseData = unchecked((uint)data),
            Flags = flags
        }
    };

    private static Input AbsoluteMove(int x, int y) => MouseEvent(
        MouseMove | Absolute | VirtualDesk,
        ForegroundPolicy.NormalizeAbsolute(x,
            GetSystemMetrics(SmXVirtualScreen),
            GetSystemMetrics(SmCxVirtualScreen)),
        ForegroundPolicy.NormalizeAbsolute(y,
            GetSystemMetrics(SmYVirtualScreen),
            GetSystemMetrics(SmCyVirtualScreen)));

    private static string Fail(string what) =>
        $"{what} injection failed " +
        $"(Win32 {Marshal.GetLastWin32Error()}). " +
        "The target may be elevated.";

    public static bool MoveTo(int x, int y, out string error)
    {
        error = "";
        if (Send(AbsoluteMove(x, y))) return true;
        error = Fail("Mouse move");
        return false;
    }

    public static bool Click(
        int x, int y, bool rightButton, bool doubleClick,
        out string error) =>
        Click(x, y, rightButton, doubleClick ? 2 : 1, out error);

    public static bool Click(
        int x, int y, bool rightButton, int count,
        out string error)
    {
        error = "";
        uint down = rightButton ? RightDown : LeftDown;
        uint up = rightButton ? RightUp : LeftUp;
        if (!Send(AbsoluteMove(x, y)))
        {
            error = Fail("Mouse move");
            return false;
        }
        Thread.Sleep(40);
        int clicks = Math.Clamp(count, 1, 3);
        for (int i = 0; i < clicks; i++)
        {
            if (!Send(MouseEvent(down)))
            {
                error = Fail("Mouse button down");
                // Never leave a button logically held.
                _ = Send(MouseEvent(up));
                return false;
            }
            Thread.Sleep(50);
            if (!Send(MouseEvent(up)))
            {
                error = Fail("Mouse button up");
                return false;
            }
            if (i + 1 < clicks) Thread.Sleep(80);
        }
        return true;
    }

    /// <summary>Left-button drag with interpolated moves. Aborts
    /// (button released) when shouldAbort says the session/enable
    /// ended, or when the cursor is far from where our last move
    /// put it — the owner grabbed the mouse, so we yield.</summary>
    public static bool Drag(
        int fromX, int fromY, int toX, int toY,
        Func<bool> shouldAbort, out string error)
    {
        error = "";
        if (!Send(AbsoluteMove(fromX, fromY)))
        {
            error = Fail("Mouse move");
            return false;
        }
        Thread.Sleep(40);
        if (!Send(MouseEvent(LeftDown)))
        {
            error = Fail("Mouse button down");
            _ = Send(MouseEvent(LeftUp));
            return false;
        }
        bool released = false;
        try
        {
            int steps = ForegroundPolicy.DragSteps(
                fromX, fromY, toX, toY);
            int expectedX = fromX, expectedY = fromY;
            for (int step = 1; step <= steps; step++)
            {
                Thread.Sleep(15);
                if (shouldAbort())
                {
                    error = "Drag aborted: foreground mode or the " +
                            "control session ended.";
                    return false;
                }
                if (TryGetCursor(out int cx, out int cy) &&
                    ForegroundPolicy.OwnerFighting(
                        cx, cy, expectedX, expectedY))
                {
                    error = "Drag aborted: owner input detected; " +
                            "yielding.";
                    return false;
                }
                var (px, py) = ForegroundPolicy.DragPointAt(
                    fromX, fromY, toX, toY, step, steps);
                if (!Send(AbsoluteMove(px, py)))
                {
                    error = Fail("Mouse move");
                    return false;
                }
                expectedX = px;
                expectedY = py;
            }
            Thread.Sleep(40);
            return true;
        }
        finally
        {
            // The button comes up on every path: success, abort,
            // owner fight, injection failure.
            released = Send(MouseEvent(LeftUp));
            if (!released && error.Length == 0)
                error = Fail("Mouse button up");
        }
    }

    /// <summary>Precise drag along expanded waypoints (4.0.23):
    /// same abort/yield/button-release guarantees as Drag.</summary>
    public static bool DragPath(
        IReadOnlyList<(int X, int Y)> points,
        Func<bool> shouldAbort, out string error)
    {
        error = "";
        if (points.Count < 2)
        {
            error = "Drag path needs at least two points.";
            return false;
        }
        if (!Send(AbsoluteMove(points[0].X, points[0].Y)))
        {
            error = Fail("Mouse move");
            return false;
        }
        Thread.Sleep(40);
        if (!Send(MouseEvent(LeftDown)))
        {
            error = Fail("Mouse button down");
            _ = Send(MouseEvent(LeftUp));
            return false;
        }
        try
        {
            int expectedX = points[0].X, expectedY = points[0].Y;
            for (int i = 1; i < points.Count; i++)
            {
                Thread.Sleep(12);
                if (shouldAbort())
                {
                    error = "Drag aborted: foreground mode or the " +
                            "control session ended.";
                    return false;
                }
                if (TryGetCursor(out int cx, out int cy) &&
                    ForegroundPolicy.OwnerFighting(
                        cx, cy, expectedX, expectedY))
                {
                    error = "Drag aborted: owner input detected; " +
                            "yielding.";
                    return false;
                }
                if (!Send(AbsoluteMove(points[i].X, points[i].Y)))
                {
                    error = Fail("Mouse move");
                    return false;
                }
                expectedX = points[i].X;
                expectedY = points[i].Y;
            }
            Thread.Sleep(40);
            return true;
        }
        finally
        {
            if (!Send(MouseEvent(LeftUp)) && error.Length == 0)
                error = Fail("Mouse button up");
        }
    }

    public static bool Scroll(
        int x, int y, int delta, out string error) =>
        Scroll(x, y, delta, 0, out error);

    /// <summary>Vertical and/or horizontal wheel (HWHEEL).</summary>
    public static bool Scroll(
        int x, int y, int delta, int deltaX, out string error)
    {
        error = "";
        if (!Send(AbsoluteMove(x, y)))
        {
            error = Fail("Mouse move");
            return false;
        }
        Thread.Sleep(40);
        if (delta != 0 &&
            !Send(MouseEvent(MouseWheel, data: delta)))
        {
            error = Fail("Mouse wheel");
            return false;
        }
        if (deltaX != 0 &&
            !Send(MouseEvent(MouseHWheel, data: deltaX)))
        {
            error = Fail("Horizontal mouse wheel");
            return false;
        }
        return true;
    }
}
