using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Mem;

/// <summary>
/// Second-cursor overlay: click-through and hidden by default
/// (fadhel's choice, 24 Dec 2026). Pen clicks and semantic UI
/// actions show only an expanding ripple at the click point, then
/// it hides again; the arrow/glow appears only after an explicit
/// /cursor/show. It never moves his real mouse.
/// Visible only while a control session is active; the bridge hides
/// it the moment the session stops, locks, or expires.
///
/// Rendering uses UpdateLayeredWindow with a premultiplied ARGB
/// bitmap (per-pixel alpha). The 4.0.12 TransparencyKey approach
/// showed a solid magenta square on fadhel's PC: alpha-blended
/// glow/ripple pixels are not the exact key color, and manually
/// adding WS_EX_LAYERED bypasses WinForms' color-key setup.
/// </summary>
internal sealed class CursorOverlay : Form
{
    // Geometry lives in CursorGeometry (CoreLogic) so tests can
    // prove the glow/ripple alpha reaches 0 before every edge.
    private const int BaseSize = CursorGeometry.BaseSize;
    private const int TipInset = CursorGeometry.TipInset;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private Point _tip;                   // current tip, physical px
    private Point _from;
    private Point _to;
    private DateTime _moveStart;
    private bool _moving;
    private DateTime? _rippleStart;
    private bool _shownOnce;
    private bool _arrowVisible; // explicit /cursor/show only
    // 4.0.24: reused render targets. The animation ticks every
    // 16 ms; allocating a Bitmap + row buffer per frame (and
    // rendering twice per tick via PlaceAt + Tick) was pure churn.
    private Bitmap? _bitmap;
    private byte[]? _rowBuffer;

    public CursorOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = false;
        AutoScaleMode = AutoScaleMode.None;
        Size = new Size(BaseSize, BaseSize);
        _timer.Tick += (_, _) => Tick();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // Click-through, layered (per-pixel alpha via
            // UpdateLayeredWindow), never activates, no Alt-Tab entry.
            cp.ExStyle |= 0x00000020   // WS_EX_TRANSPARENT
                        | 0x00080000   // WS_EX_LAYERED
                        | 0x08000000   // WS_EX_NOACTIVATE
                        | 0x00000080;  // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(
        IntPtr hWnd, uint dwAffinity);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Keep the overlay out of screenshots/recordings where the OS
        // supports it (Win10 2004+); fall back silently otherwise.
        try { SetWindowDisplayAffinity(Handle, 0x00000011); } // WDA_EXCLUDEFROMCAPTURE
        catch { }
    }

    // Painting is done off-screen into an ARGB bitmap; suppress the
    // default background/paint so no opaque square can ever show.
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    private int Scale(int logical) =>
        Math.Max(1, (int)Math.Round(logical * DeviceDpi / 96.0));

    private void PlaceAt(Point tip, bool render = true)
    {
        _tip = tip;
        int size = Scale(BaseSize);
        if (Size.Width != size) Size = new Size(size, size);
        Location = new Point(tip.X - Scale(TipInset),
                             tip.Y - Scale(TipInset));
        if (render) Render();
    }

    public void ShowAt(Point? tip)
    {
        _arrowVisible = true;
        if (tip is { } p && !_shownOnce) PlaceAt(p, render: false);
        else if (tip is { } q) MoveTo(q);
        if (!Visible) { CreateControl(); Show(); }
        _shownOnce = true;
        Render(); // once, after the window exists and is placed
    }

    public void MoveTo(Point tip)
    {
        // Hidden by default: moving only records the point; the
        // arrow appears solely after an explicit ShowAt.
        if (!_arrowVisible) { PlaceAt(tip); _shownOnce = true; return; }
        if (!Visible)
        {
            PlaceAt(tip, render: false);
            CreateControl(); Show(); Render();
            _shownOnce = true; return;
        }
        _from = _tip;
        _to = tip;
        _moveStart = DateTime.UtcNow;
        _moving = true;
        _timer.Start();
    }

    public void Ripple(Point? tip)
    {
        // Ripple-only by default: place at the point, show just the
        // expanding ring, and Tick hides the window when it ends
        // (unless the arrow was explicitly shown).
        if (tip is { } p) PlaceAt(p, render: false);
        _shownOnce = true;
        if (!Visible) { CreateControl(); Show(); }
        // Reduced motion: start near the final ring so the signal is
        // a brief static mark, not an expanding animation.
        _rippleStart = WindowsAccessibility.ReducedMotion
            ? DateTime.UtcNow.AddMilliseconds(-420)
            : DateTime.UtcNow;
        _timer.Start();
        Render();
    }

    public void HideCursor()
    {
        _timer.Stop();
        _arrowVisible = false;
        _moving = false;
        _rippleStart = null;
        if (Visible) Hide();
    }

    private void Tick()
    {
        bool busy = false;
        if (_moving)
        {
            double t = (DateTime.UtcNow - _moveStart).TotalMilliseconds / 280.0;
            if (t >= 1) { PlaceAt(_to, render: false); _moving = false; }
            else
            {
                double e = 1 - Math.Pow(1 - t, 3); // ease-out cubic
                PlaceAt(new Point(
                    (int)(_from.X + (_to.X - _from.X) * e),
                    (int)(_from.Y + (_to.Y - _from.Y) * e)),
                    render: false);
                busy = true;
            }
        }
        if (_rippleStart is { } start)
        {
            if ((DateTime.UtcNow - start).TotalMilliseconds > 550)
                _rippleStart = null;
            else busy = true;
        }
        if (!busy && !_moving && _rippleStart is null)
        {
            _timer.Stop();
            // Hiding this tick: a final render would never be seen.
            if (!_arrowVisible && Visible) { Hide(); return; }
        }
        Render(); // exactly once per tick (4.0.24)
    }

    private void Draw(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = DeviceDpi / 96f;
        float tip = TipInset * s;

        if (!_arrowVisible)
        {
            DrawRipple(g, s, tip);
            return;
        }

        // Presence glow: blue-to-violet radial halo behind the arrow.
        using (var glowPath = new GraphicsPath())
        {
            float r = CursorGeometry.GlowRadius * s;
            glowPath.AddEllipse(tip - r, tip - r, r * 2, r * 2);
            using var glow = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(120, 124, 92, 255),
                SurroundColors = new[] { Color.FromArgb(0, 64, 140, 255) }
            };
            g.FillPath(glow, glowPath);
        }

        DrawRipple(g, s, tip);

        // Arrow: white body, blue-to-violet gradient outline, dark
        // under-stroke so it holds contrast on light and dark content.
        var arrow = new[]
        {
            new PointF(tip, tip),
            new PointF(tip, tip + 30 * s),
            new PointF(tip + 8.5f * s, tip + 23 * s),
            new PointF(tip + 13.5f * s, tip + 34 * s),
            new PointF(tip + 18.5f * s, tip + 31.5f * s),
            new PointF(tip + 13.5f * s, tip + 21 * s),
            new PointF(tip + 22 * s, tip + 21 * s),
        };
        using (var under = new Pen(Color.FromArgb(220, 20, 16, 40), 4.5f * s)
               { LineJoin = LineJoin.Round })
            g.DrawPolygon(under, arrow);
        using (var fill = new LinearGradientBrush(
                   new PointF(tip, tip),
                   new PointF(tip + 22 * s, tip + 34 * s),
                   Color.White, Color.FromArgb(225, 215, 255)))
            g.FillPolygon(fill, arrow);
        using (var edge = new Pen(Color.FromArgb(255, 110, 90, 255), 1.8f * s)
               { LineJoin = LineJoin.Round })
            g.DrawPolygon(edge, arrow);

        // Presence dot at the tail.
        float d = 7 * s;
        using var dot = new SolidBrush(Color.FromArgb(255, 90, 160, 255));
        g.FillEllipse(dot, tip + 20 * s, tip + 27 * s, d, d);
    }

    private void DrawRipple(Graphics g, float s, float tip)
    {
        if (_rippleStart is not { } start) return;
        double t = Math.Min(1,
            (DateTime.UtcNow - start).TotalMilliseconds / 550.0);
        float r = (float)(6 + 30 * t) * s;
        int alpha = (int)(200 * (1 - t));
        using var pen = new Pen(
            Color.FromArgb(alpha, 150, 120, 255), 2.5f * s);
        g.DrawEllipse(pen, tip - r, tip - r, r * 2, r * 2);
    }

    // ---- UpdateLayeredWindow per-pixel alpha rendering ----

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Cx, Cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter,
                   ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hDc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDc, IntPtr hObject);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hDc, ref BitmapInfoHeader bmi, uint usage,
        out IntPtr bits, IntPtr section, uint offset);
    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(
        IntPtr hWnd, IntPtr hdcDst, ref NativePoint pptDst,
        ref NativeSize psize, IntPtr hdcSrc, ref NativePoint pptSrc,
        int crKey, ref BlendFunction pblend, int dwFlags);

    private void Render()
    {
        if (!IsHandleCreated) return;
        int size = Scale(BaseSize);
        if (_bitmap is null || _bitmap.Width != size)
        {
            _bitmap?.Dispose();
            _bitmap = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        }
        var bmp = _bitmap;
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            Draw(g);
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr dib = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            var header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = size,
                Height = -size, // top-down
                Planes = 1,
                BitCount = 32,
                Compression = 0, // BI_RGB
            };
            dib = CreateDIBSection(screenDc, ref header, 0,
                                   out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return;

            // Copy premultiplied BGRA rows into the DIB.
            var data = bmp.LockBits(
                new Rectangle(0, 0, size, size),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = size * 4;
                if (data.Stride == rowBytes)
                {
                    // Contiguous (the normal case): one copy of the
                    // whole frame instead of size row copies.
                    if (_rowBuffer is null || _rowBuffer.Length != rowBytes * size)
                        _rowBuffer = new byte[rowBytes * size];
                    Marshal.Copy(data.Scan0, _rowBuffer, 0, _rowBuffer.Length);
                    Marshal.Copy(_rowBuffer, 0, bits, _rowBuffer.Length);
                }
                else
                {
                    if (_rowBuffer is null || _rowBuffer.Length != rowBytes)
                        _rowBuffer = new byte[rowBytes];
                    for (int y = 0; y < size; y++)
                    {
                        Marshal.Copy(data.Scan0 + y * data.Stride,
                            _rowBuffer, 0, rowBytes);
                        Marshal.Copy(_rowBuffer, 0, bits + y * rowBytes, rowBytes);
                    }
                }
            }
            finally { bmp.UnlockBits(data); }

            old = SelectObject(memDc, dib);
            var dst = new NativePoint { X = Location.X, Y = Location.Y };
            var sz = new NativeSize { Cx = size, Cy = size };
            var src = new NativePoint { X = 0, Y = 0 };
            var blend = new BlendFunction
            {
                BlendOp = 0,            // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = 1,        // AC_SRC_ALPHA
            };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz,
                                memDc, ref src, 0, ref blend,
                                2);     // ULW_ALPHA
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(memDc, old);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(memDc);
            _ = ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _bitmap?.Dispose(); }
        base.Dispose(disposing);
    }
}
