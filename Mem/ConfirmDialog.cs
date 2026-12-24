using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Mem;

/// <summary>
/// Dark Fluent permission dialog (design chosen by the owner from mockups):
/// shield icon beside a clear heading, the exact request in a rounded code
/// box, an auto-deny countdown with progress bar, and two large equal
/// buttons fully inside the window — Deny (red, left) and Allow (green,
/// right). Deny is the default for Enter/Escape and at countdown zero;
/// Enter never approves.
/// </summary>
internal sealed class ConfirmDialog : Form
{
    private static Color Bg => Theme.DialogBg;
    private static Color CardBg => Theme.CardBg;
    private static Color CardBorder => Theme.CardBorder;
    private static Color TextMain => Theme.TextMain;
    private static Color TextDim => Theme.HighContrast
        ? Theme.TextMain : Color.FromArgb(210, 210, 210);

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly Label _countdown = new();
    private readonly CountdownBar _bar = new();
    private readonly List<Font> _fonts = new();
    private readonly DateTime _deadline;
    private readonly double _totalSeconds;
    private bool _decided;

    public bool Allowed { get; private set; }

    private Font F(string family, float size, FontStyle style = FontStyle.Regular)
    {
        var f = new Font(family, size, style);
        _fonts.Add(f);
        return f;
    }

    public ConfirmDialog(string title, string message, string detail, int timeoutSeconds,
        double interfaceFontSize = 10.0, int queuePosition = 1,
        Action? onStopControl = null)
    {
        title = DialogText.Escape(title);
        message = DialogText.Escape(message);
        detail = DialogText.Escape(detail);
        float scale = (float)(Math.Clamp(interfaceFontSize, 8.5, 14.0) / 10.0);
        double sizeScale = Math.Min(scale, 1.25);
        Text = $"Mem — {title}";
        BackColor = Bg;
        ForeColor = TextMain;
        Font = F("Segoe UI", 10f * scale);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        // ClientSize (not outer Size) so the usable area is exact at any
        // DPI. Proportions follow the chosen mockup (~1.32:1 content).
        ClientSize = new Size((int)(660 * sizeScale), (int)(500 * sizeScale));
        MinimumSize = new Size((int)(540 * sizeScale), (int)(440 * sizeScale));
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = true;
        Icon = IconFactory.CreateIcon(Theme.DotYellow);
        _totalSeconds = Math.Max(1, timeoutSeconds);
        _deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);

        // Header: shield left, heading + explanation right (mockup layout).
        int shieldSize = (int)(72 * scale);
        var shield = new ShieldPanel
        {
            Size = new Size(shieldSize, shieldSize),
            Margin = new Padding(0, 2, 16, 0),
            Anchor = AnchorStyles.Top | AnchorStyles.Left
        };
        int textWidth = (int)(500 * sizeScale);
        var heading = new Label
        {
            Text = title,
            Font = F("Segoe UI Semibold", 16f * scale),
            ForeColor = TextMain,
            AutoSize = true,
            MaximumSize = new Size(textWidth, 0),
            Margin = new Padding(0, 4, 0, 6)
        };
        var body = new Label
        {
            Text = message,
            Font = F("Segoe UI", 10.5f * scale),
            ForeColor = TextDim,
            AutoSize = true,
            MaximumSize = new Size(textWidth, 0),
            Margin = new Padding(0)
        };
        var headerText = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0),
            Padding = new Padding(0),
            Anchor = AnchorStyles.Top | AnchorStyles.Left
        };
        headerText.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        headerText.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        headerText.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        headerText.Controls.Add(heading, 0, 0);
        headerText.Controls.Add(body, 0, 1);

        var header = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 18),
            Padding = new Padding(0)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Controls.Add(shield, 0, 0);
        header.Controls.Add(headerText, 1, 0);

        // Rounded code box with the exact command/path; scrolls internally.
        var detailBox = new TextBox
        {
            Text = detail,
            ReadOnly = true,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            Font = F("Consolas", 10f * scale),
            BackColor = CardBg,
            ForeColor = TextMain,
            BorderStyle = BorderStyle.None,
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };
        var card = new RoundedPanel
        {
            BackColor = CardBg,
            BorderColor = CardBorder,
            Radius = 10f * scale,
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 14, 16, 14),
            Margin = new Padding(0, 0, 0, 16),
            MinimumSize = new Size(0, (int)(64 * scale))
        };
        card.Controls.Add(detailBox);

        // Countdown: label left, progress bar right (mockup layout).
        _countdown.Font = F("Segoe UI", 10f * scale);
        _countdown.ForeColor = TextDim;
        _countdown.AutoSize = true;
        _countdown.Anchor = AnchorStyles.Left;
        _countdown.Margin = new Padding(0, 0, 16, 0);
        _bar.Height = Math.Max(4, (int)(6 * scale));
        _bar.Dock = DockStyle.Fill;
        _bar.Margin = new Padding(0, (int)(7 * scale), 0, 0);
        _bar.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;

        var countdownRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 18),
            Padding = new Padding(0)
        };
        countdownRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        countdownRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        countdownRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        countdownRow.Controls.Add(_countdown, 0, 0);
        countdownRow.Controls.Add(_bar, 1, 0);

        // Two large equal buttons spanning the width: Deny left, Allow
        // right. Percent columns inside a docked table: they can never
        // be pushed outside the client area at any DPI or font size.
        var deny = new FluentButton
        {
            Text = "Deny",
            TopColor = Theme.HighContrast ? SystemColors.ButtonFace
                : Color.FromArgb(196, 43, 43),
            BottomColor = Theme.HighContrast ? SystemColors.ButtonFace
                : Color.FromArgb(154, 26, 26),
            Font = F("Segoe UI Semibold", 12.5f * scale),
            Height = (int)(52 * scale),
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 6, 0),
            TabIndex = 0
        };
        var allow = new FluentButton
        {
            Text = "Allow",
            // Darkened greens (AllowButtonColors): white text meets
            // WCAG AA >= 4.5:1 normally and on hover (+14 shift).
            TopColor = Theme.HighContrast ? SystemColors.ButtonFace
                : Color.FromArgb(AllowButtonColors.Top.R,
                    AllowButtonColors.Top.G, AllowButtonColors.Top.B),
            BottomColor = Theme.HighContrast ? SystemColors.ButtonFace
                : Color.FromArgb(AllowButtonColors.Bottom.R,
                    AllowButtonColors.Bottom.G, AllowButtonColors.Bottom.B),
            Font = F("Segoe UI Semibold", 12.5f * scale),
            Height = (int)(52 * scale),
            Dock = DockStyle.Fill,
            Margin = new Padding(6, 0, 0, 0),
            TabIndex = 1
        };
        deny.AccessibleName = "Deny";
        deny.AccessibleDescription =
            "Refuses the request. Focus starts here; Enter and Escape deny.";
        allow.AccessibleName = "Allow";
        allow.AccessibleDescription =
            "Approves exactly the request shown above.";
        deny.Click += (_, _) => Decide(false);
        allow.Click += (_, _) => Decide(true);

        var buttons = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        buttons.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        buttons.Controls.Add(deny, 0, 0);
        buttons.Controls.Add(allow, 1, 0);

        // Docked root: header/countdown/buttons size to content, the
        // detail card takes the rest and scrolls. Long text can only
        // shrink the card, never push the buttons out.
        // Utility row: copy the exact detail, queue position when
        // several requests wait, and stop control without deciding.
        var copyButton = new DarkButton
        {
            Text = "Copy detail",
            AutoSize = true,
            MinimumSize = new Size((int)(120 * scale), (int)(36 * scale)),
            Margin = new Padding(0, 0, 12, 0),
            TabIndex = 2
        };
        copyButton.Click += (_, _) =>
        {
            try { Clipboard.SetText(detail); copyButton.Text = "Copied"; }
            catch { /* clipboard busy */ }
        };
        var queueLabel = new Label
        {
            Text = queuePosition > 1
                ? $"Request {queuePosition} in queue"
                : "",
            Font = F("Segoe UI", 9.5f * scale),
            ForeColor = TextDim,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, (int)(8 * scale), 12, 0)
        };
        var stopButton = new DarkButton
        {
            Text = "Stop control",
            AutoSize = true,
            MinimumSize = new Size((int)(130 * scale), (int)(36 * scale)),
            Margin = new Padding(0),
            TabIndex = 3,
            Visible = onStopControl is not null
        };
        stopButton.Click += (_, _) =>
        {
            onStopControl?.Invoke();
            Decide(false);
        };
        var utilityRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 14),
            Padding = new Padding(0)
        };
        utilityRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        utilityRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        utilityRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        utilityRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        utilityRow.Controls.Add(copyButton, 0, 0);
        utilityRow.Controls.Add(queueLabel, 1, 0);
        utilityRow.Controls.Add(stopButton, 2, 0);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(28, 24, 28, 24),
            Margin = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(header, 0, 0);
        root.Controls.Add(card, 0, 1);
        root.Controls.Add(countdownRow, 0, 2);
        root.Controls.Add(utilityRow, 0, 3);
        root.Controls.Add(buttons, 0, 4);
        Controls.Add(root);
        CancelButton = deny;
        ActiveControl = deny;
        // No AcceptButton: Enter must never approve by accident, and
        // initial focus is Deny so Enter/Escape both refuse.

        _timer.Tick += (_, _) => UpdateCountdown();
        _timer.Start();
        UpdateCountdown();
        FormClosed += (_, _) =>
        {
            _timer.Dispose();
            foreach (var f in _fonts) f.Dispose();
            Icon?.Dispose();
        };
    }

    private void UpdateCountdown()
    {
        double remaining = (_deadline - DateTime.UtcNow).TotalSeconds;
        if (remaining <= 0)
        {
            Decide(false);
            return;
        }
        _countdown.Text = $"◷  Auto-denies in {(int)Math.Ceiling(remaining)}s";
        _bar.Fraction = Math.Clamp(remaining / _totalSeconds, 0, 1);
    }

    /// <summary>Session ended: close as denied (FIFO queue drain).</summary>
    public void CloseAsDenied() => Decide(false);

    private void Decide(bool allowed)
    {
        if (_decided) return;
        _decided = true;
        Allowed = allowed;
        _timer.Stop();
        DialogResult = allowed ? DialogResult.Yes : DialogResult.No;
        Close();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar.Apply(Handle);
        DarkTitleBar.RoundCorners(Handle);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        DarkTitleBar.Apply(Handle);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        DarkTitleBar.Apply(Handle);
    }
}

/// <summary>Blue shield with a white check and a soft glow, drawn to match
/// the chosen Fluent mockup. Scales with its bounds at any DPI.</summary>
internal sealed class ShieldPanel : Panel
{
    public ShieldPanel()
    {
        BackColor = Color.Transparent;
        DoubleBuffered = true;
        // Decorative: the heading carries the meaning (item 11).
        AccessibleRole = AccessibleRole.None;
        TabStop = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = Width, h = Height;
        // Soft blue glow behind the shield.
        for (int i = 4; i >= 1; i--)
        {
            float inset = i * w * 0.045f;
            using var glow = new SolidBrush(Theme.HighContrast
                ? Color.Transparent : Color.FromArgb(14, 40, 130, 240));
            g.FillEllipse(glow, inset, inset, w - inset * 2, h - inset * 2);
        }
        // Shield outline: flat top, curved sides to a bottom point.
        float cx = w / 2f;
        float top = h * 0.10f, bottom = h * 0.92f;
        float half = w * 0.31f;
        using var path = new GraphicsPath();
        path.AddLine(cx - half, top + h * 0.06f, cx, top);
        path.AddLine(cx, top, cx + half, top + h * 0.06f);
        path.AddBezier(cx + half, top + h * 0.06f, cx + half, h * 0.55f,
            cx + half * 0.55f, h * 0.78f, cx, bottom);
        path.AddBezier(cx, bottom, cx - half * 0.55f, h * 0.78f,
            cx - half, h * 0.55f, cx - half, top + h * 0.06f);
        path.CloseFigure();
        using (var fill = new LinearGradientBrush(
            new RectangleF(0, top, w, bottom - top),
            Theme.HighContrast ? SystemColors.ButtonFace : Color.FromArgb(64, 156, 255),
            Theme.HighContrast ? SystemColors.ButtonFace : Color.FromArgb(18, 92, 214),
            LinearGradientMode.Vertical))
            g.FillPath(fill, path);
        using (var edge = new Pen(Theme.HighContrast
                ? SystemColors.WindowText : Color.FromArgb(120, 200, 255),
            Math.Max(1.5f, w * 0.03f)))
            g.DrawPath(edge, path);
        // White check.
        using var check = new Pen(Theme.HighContrast
                ? SystemColors.ControlText : Color.White, Math.Max(2.5f, w * 0.075f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        g.DrawLines(check, new[]
        {
            new PointF(cx - w * 0.15f, h * 0.50f),
            new PointF(cx - w * 0.04f, h * 0.62f),
            new PointF(cx + w * 0.17f, h * 0.36f)
        });
    }
}

/// <summary>Rounded card surface for the detail box.</summary>
internal sealed class RoundedPanel : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Color.FromArgb(74, 74, 74);
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float Radius { get; set; } = 10f;

    public RoundedPanel()
    {
        DoubleBuffered = true;
    }

    internal static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        using var path = RoundedRect(rect, Radius);
        g.FillPath(PaintCache.Brush(BackColor), path);
        g.DrawPath(PaintCache.Pen(BorderColor), path);
    }
}

/// <summary>Thin rounded countdown progress bar (blue fill on dark track).</summary>
internal sealed class CountdownBar : Panel
{
    private double _fraction = 1;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]

    public double Fraction
    {
        get => _fraction;
        set
        {
            double v = Math.Clamp(value, 0, 1);
            if (Math.Abs(v - _fraction) < 0.001) return;
            _fraction = v;
            Invalidate();
            AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
        }
    }

    public CountdownBar()
    {
        BackColor = Color.Transparent;
        DoubleBuffered = true;
        // Item 11: painted progress exposed as a progress bar whose
        // value is the fraction of time left before auto-deny.
        AccessibleRole = AccessibleRole.ProgressBar;
        AccessibleName = "Time left before this request is denied";
    }

    protected override AccessibleObject CreateAccessibilityInstance() =>
        new CountdownAccessibleObject(this);

    private sealed class CountdownAccessibleObject(CountdownBar owner)
        : ControlAccessibleObject(owner)
    {
        public override AccessibleRole Role => AccessibleRole.ProgressBar;
        public override string? Value =>
            $"{Math.Round(owner.Fraction * 100)}%";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float r = Height / 2f;
        using (var track = RoundedPanel.RoundedRect(
            new RectangleF(0, 0, Width, Height), r))
        g.FillPath(PaintCache.Brush(Color.FromArgb(64, 64, 64)), track);
        float fillWidth = (float)(Width * _fraction);
        if (fillWidth < Height) return;
        using var fillPath = RoundedPanel.RoundedRect(
            new RectangleF(0, 0, fillWidth, Height), r);
        using var fill = new LinearGradientBrush(
            new RectangleF(0, 0, Math.Max(1, fillWidth), Height),
            Theme.HighContrast ? Theme.Accent : Color.FromArgb(96, 180, 255),
            Theme.HighContrast ? Theme.Accent : Color.FromArgb(43, 124, 233),
            LinearGradientMode.Horizontal);
        g.FillPath(fill, fillPath);
    }
}

/// <summary>Large rounded gradient button matching the mockup's
/// Deny/Allow pair, with hover/pressed/focus states.</summary>
internal sealed class FluentButton : Button
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color TopColor { get; set; } = Color.Gray;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BottomColor { get; set; } = Color.DarkGray;
    private bool _hover;
    private bool _pressed;

    public FluentButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        ForeColor = Theme.HighContrast ? SystemColors.ControlText : Color.White;
        Cursor = Cursors.Hand;
        UseVisualStyleBackColor = false;
        BackColor = Color.Transparent;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    private static Color Shift(Color c, int delta) => Color.FromArgb(
        Math.Clamp(c.R + delta, 0, 255),
        Math.Clamp(c.G + delta, 0, 255),
        Math.Clamp(c.B + delta, 0, 255));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // Paint the parent background first so rounded corners blend in.
        g.FillRectangle(PaintCache.Brush(
            Parent?.BackColor ?? Color.FromArgb(43, 43, 43)), ClientRectangle);
        int delta = _pressed ? -18 : _hover ? 14 : 0;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        using var path = RoundedPanel.RoundedRect(rect, Height * 0.20f);
        using (var fill = new LinearGradientBrush(rect,
            Shift(TopColor, delta), Shift(BottomColor, delta),
            LinearGradientMode.Vertical))
            g.FillPath(fill, path);
        g.DrawPath(PaintCache.Pen(Color.FromArgb(70, 255, 255, 255)), path);
        if (Focused)
        {
            var focusRect = Rectangle.Inflate(ClientRectangle, -4, -4);
            g.DrawRectangle(PaintCache.Pen(Theme.Focus, 2.5f), focusRect);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine);
    }
}

/// <summary>
/// Forces a dark caption through DWM: immersive dark mode plus explicit
/// caption, text, and border colors, so the title bar and the
/// minimize/maximize/close buttons stay dark in active and inactive
/// states and at every window size (the immersive flag alone can leave
/// a light caption on some Windows builds / focus states).
/// </summary>
internal static class DarkTitleBar
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    public static void Apply(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            int dark = Theme.HighContrast ? 0 : 1;
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (Windows 10 2004+ / 11).
            if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) != 0)
            {
                // 19 = same attribute on older Windows 10 builds.
                _ = DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
            }
            // Explicit colors (Windows 11): 35 caption, 36 caption text,
            // 34 border. Ignored harmlessly where unsupported.
            if (Theme.HighContrast) return; // system caption colours win
            int caption = ColorRef(Color.FromArgb(24, 24, 24));
            int text = ColorRef(Color.FromArgb(243, 243, 243));
            int border = ColorRef(Color.FromArgb(48, 48, 48));
            _ = DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
            _ = DwmSetWindowAttribute(handle, 36, ref text, sizeof(int));
            _ = DwmSetWindowAttribute(handle, 34, ref border, sizeof(int));
        }
        catch
        {
            // Cosmetic only; ignore on systems without DWM support.
        }
    }

    /// <summary>Windows 11 rounded window corners (DWM attribute 33,
    /// value 2 = round). Ignored harmlessly on older Windows.</summary>
    public static void RoundCorners(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            int round = 2;
            _ = DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
        }
        catch
        {
            // Cosmetic only.
        }
    }
}

/// <summary>Dark renderer for tray/context menus so they match the UI.</summary>
internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    private sealed class DarkColors : ProfessionalColorTable
    {
        private static Color Bg => Theme.Bg;
        private static Color Hover => Theme.Hover;
        private static Color Border => Theme.Border;

        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
        public override Color CheckBackground => Hover;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
    }

    public DarkMenuRenderer() : base(new DarkColors()) { }

    private static readonly Color MenuBg = Color.FromArgb(32, 32, 32);
    private static readonly Color MenuHover = Color.FromArgb(52, 52, 52);
    private static readonly Color MenuBorder = Color.FromArgb(64, 64, 64);
    private static readonly Color MenuText = Color.FromArgb(243, 243, 243);

    // Explicit painting for every part, so no light system surface can
    // show through in any state (normal, hover, pressed, checked,
    // disabled, submenu).
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(MenuBg);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(MenuBg);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(MenuBorder);
        var rect = e.AffectedBounds;
        rect.Width -= 1;
        rect.Height -= 1;
        e.Graphics.DrawRectangle(pen, rect);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var rect = new Rectangle(Point.Empty, e.Item.Size);
        using var brush = new SolidBrush(
            e.Item.Selected || e.Item.Pressed ? MenuHover : MenuBg);
        e.Graphics.FillRectangle(brush, rect);
        if (e.Item.Selected || e.Item.Pressed)
        {
            using var pen = new Pen(MenuBorder);
            rect.Width -= 1;
            rect.Height -= 1;
            e.Graphics.DrawRectangle(pen, rect);
        }
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var rect = e.ImageRectangle;
        using (var brush = new SolidBrush(MenuHover))
            e.Graphics.FillRectangle(brush, rect);
        using var pen = new Pen(MenuText, 2f);
        e.Graphics.DrawLines(pen, new[]
        {
            new Point(rect.Left + 3, rect.Top + rect.Height / 2),
            new Point(rect.Left + rect.Width / 2 - 1, rect.Bottom - 4),
            new Point(rect.Right - 3, rect.Top + 4)
        });
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using (var brush = new SolidBrush(MenuBg))
            e.Graphics.FillRectangle(brush, e.Item.ContentRectangle);
        int y = e.Item.Height / 2;
        using var pen = new Pen(MenuBorder);
        e.Graphics.DrawLine(pen, e.Item.ContentRectangle.Left + 4, y,
            e.Item.ContentRectangle.Right - 4, y);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled
            ? Color.FromArgb(243, 243, 243)
            : Color.FromArgb(130, 130, 130);
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Color.FromArgb(200, 200, 200);
        base.OnRenderArrow(e);
    }
}
