using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Mem;

/// <summary>
/// Slim icon-rail navigation button: a clean hand-drawn icon with a small
/// caption under it, an active highlight (background + accent bar), and —
/// for the Control entry — a status dot and a session countdown under the
/// icon. Drawing our own icons keeps the rail identical on every Windows
/// build instead of depending on an icon font being present.
/// </summary>
internal sealed class NavButton : Button
{
    private static Color RailBg => Theme.BarBg;
    private static Color HoverBg => Theme.Hover;
    private static Color ActiveBg => Theme.ActiveBg;
    private static Color Accent => Theme.Accent;
    private static Color TextMain => Theme.TextMain;
    private static Color TextDim => Theme.TextDim;

    public string Section { get; }
    private bool _isActive;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }
    }

    /// <summary>Status dot color (Control entry); null hides the dot.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? StatusDot { get; set; }

    /// <summary>Countdown text shown under the caption while a session runs.</summary>
    private string? _countdown;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? Countdown
    {
        get => _countdown;
        set
        {
            if (_countdown == value) return;
            _countdown = value;
            AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
        }
    }

    /// <summary>Optional icon/caption color (e.g. red Stop, green Extend)
    /// for the action entries that live in the sidebar with the nav.</summary>
    /// <summary>False = pure icon with the name only in the tooltip
    /// (the former top-bar actions); the session countdown under the
    /// Control icon is state, not a caption, and always shows.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowCaption { get; set; } = true;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? IconColorOverride { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? CaptionColorOverride { get; set; }

    public NavButton(string section)
    {
        Section = section;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = RailBg;
        ForeColor = TextMain;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleName = section;
        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint, true);
    }

    // Item 11 — the active bar, status dot and countdown are painted
    // state; expose them as Selected/Value so they are not colour-only
    // for assistive tech either.
    protected override AccessibleObject CreateAccessibilityInstance() =>
        new NavAccessibleObject(this);

    private sealed class NavAccessibleObject(NavButton owner)
        : ControlAccessibleObject(owner)
    {
        public override AccessibleRole Role => AccessibleRole.PushButton;
        public override string? Name =>
            string.IsNullOrEmpty(owner.AccessibleName)
                ? owner.Section : owner.AccessibleName;
        public override string? Value => owner.Countdown is { } left
            ? $"{owner.Section}, {left} remaining"
            : owner.IsActive ? $"{owner.Section}, current section"
            : owner.Section;
        public override AccessibleStates State =>
            base.State |
            (owner.IsActive ? AccessibleStates.Selected : AccessibleStates.None) |
            (owner.Enabled ? AccessibleStates.None : AccessibleStates.Unavailable);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        float dpi = DeviceDpi / 96f;
        bool hover = ClientRectangle.Contains(PointToClient(Cursor.Position));
        g.FillRectangle(PaintCache.Brush(
            IsActive ? ActiveBg : hover ? HoverBg : RailBg), ClientRectangle);

        if (IsActive)
        {
            g.FillRectangle(PaintCache.Brush(Accent),
                0, 8 * dpi, 3 * dpi, Height - 16 * dpi);
        }

        Color iconColor = !Enabled ? TextDim : IconColorOverride ??
            (Theme.HighContrast && (IsActive || hover)
                ? Theme.TextOnHover
                : IsActive ? Accent : TextMain);
        float scale = Math.Clamp(Font.Size / 10f, 0.85f, 1.4f);
        float iconSize = (ShowCaption ? 22f : 26f) * scale * dpi;
        float iconTop = ShowCaption
            ? 8f * dpi
            : Math.Max(2f * dpi, (Height - iconSize) / 2f);
        var iconRect = new RectangleF(
            (Width - iconSize) / 2f, iconTop, iconSize, iconSize);
        DrawIcon(g, iconRect, iconColor);

        if (StatusDot is { } dot)
        {
            float d = 9f * dpi;
            var dotRect = new RectangleF(
                iconRect.Right - d / 2f, iconRect.Top - 2f * dpi, d, d);
            g.FillEllipse(PaintCache.Brush(dot), dotRect);
            g.DrawEllipse(PaintCache.Pen(RailBg, 1.5f * dpi), dotRect);
        }

        // Captions stay small and single-line so "Settings" fits its
        // button at every interface font size; the countdown gets its
        // own row below the caption instead of overlapping it.
        float captionSize = Math.Clamp(Font.Size - 2f, 7.5f, 9.5f);
        var captionFont = PaintCache.Font("Segoe UI Semibold", captionSize);
        var captionBrush = PaintCache.Brush(
            CaptionColorOverride ??
            (Theme.HighContrast && (IsActive || hover)
                ? Theme.TextOnHover
                : IsActive ? TextMain : TextDim));
        float captionHeight = captionSize * 1.9f * dpi;
        var captionRect = new RectangleF(
            1f, iconRect.Bottom + 2f * dpi, Width - 2f, captionHeight);
        var centered = PaintCache.CenteredTop;
        if (ShowCaption)
            g.DrawString(Section, captionFont, captionBrush, captionRect, centered);

        if (!string.IsNullOrEmpty(Countdown))
        {
            var countFont = PaintCache.Font("Segoe UI Semibold", captionSize);
            var countBrush = PaintCache.Brush(Theme.DotGreen);
            var countRect = new RectangleF(
                1f, captionRect.Bottom + 1f * dpi, Width - 2f, captionHeight);
            g.DrawString(Countdown, countFont, countBrush, countRect, centered);
        }

        if (Focused && ShowFocusCues)
            Theme.DrawFocus(g, ClientRectangle);
    }

    private void DrawIcon(Graphics g, RectangleF r, Color color)
    {
        using var pen = new Pen(color, 1.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var brush = new SolidBrush(color);
        float x = r.X, y = r.Y, w = r.Width, h = r.Height;

        switch (Section)
        {
            case "Chat":
            {
                // Speech bubble with a small tail and two text lines.
                var bubble = new RectangleF(x + 1, y + 1, w - 2, h - 6);
                using var path = RoundedRect(bubble, 5f);
                g.DrawPath(pen, path);
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.32f, bubble.Bottom - 0.5f),
                    new PointF(x + w * 0.32f, y + h - 1.5f),
                    new PointF(x + w * 0.58f, bubble.Bottom - 0.5f)
                });
                g.DrawLine(pen, x + w * 0.28f, y + h * 0.34f,
                    x + w * 0.72f, y + h * 0.34f);
                g.DrawLine(pen, x + w * 0.28f, y + h * 0.54f,
                    x + w * 0.58f, y + h * 0.54f);
                break;
            }
            case "Control":
            {
                // Two sliders with knobs.
                float[] rows = { 0.30f, 0.70f };
                float[] knobs = { 0.66f, 0.36f };
                for (int i = 0; i < rows.Length; i++)
                {
                    float ry = y + h * rows[i];
                    g.DrawLine(pen, x + 2, ry, x + w - 2, ry);
                    float kx = x + w * knobs[i];
                    float d = w * 0.30f;
                    var knob = new RectangleF(kx - d / 2, ry - d / 2, d, d);
                    using var fill = new SolidBrush(RailBg);
                    g.FillEllipse(fill, knob);
                    g.DrawEllipse(pen, knob);
                }
                break;
            }
            case "Log":
            {
                // List: dots + lines.
                float[] rows = { 0.24f, 0.50f, 0.76f };
                foreach (float row in rows)
                {
                    float ry = y + h * row;
                    g.FillEllipse(brush, x + 1.5f, ry - 2f, 4f, 4f);
                    g.DrawLine(pen, x + w * 0.34f, ry, x + w - 2, ry);
                }
                break;
            }
            case "Extend":
            {
                // Clock with hands and a small plus (extend +15 minutes).
                var circle = new RectangleF(x + 1, y + 3, w - 7, h - 7);
                g.DrawEllipse(pen, circle);
                float ccx = circle.X + circle.Width / 2f;
                float ccy = circle.Y + circle.Height / 2f;
                g.DrawLines(pen, new[]
                {
                    new PointF(ccx, ccy - circle.Height * 0.28f),
                    new PointF(ccx, ccy),
                    new PointF(ccx + circle.Width * 0.24f, ccy)
                });
                float px = x + w - 4f, py = y + 4f, pr = w * 0.16f;
                g.DrawLine(pen, px - pr, py, px + pr, py);
                g.DrawLine(pen, px, py - pr, px, py + pr);
                break;
            }
            case "Stop":
            {
                // Filled octagon with a white square: stop now.
                float cx = x + w / 2f, cy = y + h / 2f, radius = w * 0.46f;
                var pts = new PointF[8];
                for (int i = 0; i < 8; i++)
                {
                    double a = Math.PI / 8 + i * Math.PI / 4;
                    pts[i] = new PointF(cx + (float)(Math.Cos(a) * radius),
                                        cy + (float)(Math.Sin(a) * radius));
                }
                g.FillPolygon(brush, pts);
                float sq = w * 0.30f;
                using var white = new SolidBrush(Theme.HighContrast ? RailBg : Color.White);
                g.FillRectangle(white, cx - sq / 2, cy - sq / 2, sq, sq);
                break;
            }
            case "Back":
            {
                float cy = y + h / 2f;
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.72f, y + h * 0.18f),
                    new PointF(x + w * 0.28f, cy),
                    new PointF(x + w * 0.72f, y + h * 0.82f)
                });
                break;
            }
            case "Forward":
            {
                float cy = y + h / 2f;
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.28f, y + h * 0.18f),
                    new PointF(x + w * 0.72f, cy),
                    new PointF(x + w * 0.28f, y + h * 0.82f)
                });
                break;
            }
            case "Reload":
            {
                // Circular arrow.
                var arc = new RectangleF(x + 2, y + 2, w - 4, h - 4);
                g.DrawArc(pen, arc, -60, 300);
                float ax = x + w * 0.82f, ay = y + h * 0.16f;
                g.DrawLines(pen, new[]
                {
                    new PointF(ax - w * 0.26f, ay),
                    new PointF(ax, ay),
                    new PointF(ax, ay + h * 0.26f)
                });
                break;
            }
            case "Hide":
            {
                // Eye with a slash: hide the sidebar (F11).
                float cy = y + h / 2f;
                using var eye = new GraphicsPath();
                eye.AddBezier(x + 1, cy, x + w * 0.30f, y + h * 0.12f,
                    x + w * 0.70f, y + h * 0.12f, x + w - 1, cy);
                eye.AddBezier(x + w - 1, cy, x + w * 0.70f, y + h * 0.88f,
                    x + w * 0.30f, y + h * 0.88f, x + 1, cy);
                eye.CloseFigure();
                g.DrawPath(pen, eye);
                float d = w * 0.30f;
                g.DrawEllipse(pen, x + w / 2f - d / 2, cy - d / 2, d, d);
                g.DrawLine(pen, x + 2, y + h - 2, x + w - 2, y + 2);
                break;
            }
            case "Home":
            {
                // House: roof + walls + door (back to muse.ai home).
                g.DrawLines(pen, new[]
                {
                    new PointF(x + 2, y + h * 0.48f),
                    new PointF(x + w / 2f, y + 2),
                    new PointF(x + w - 2, y + h * 0.48f)
                });
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.22f, y + h * 0.40f),
                    new PointF(x + w * 0.22f, y + h - 2),
                    new PointF(x + w * 0.78f, y + h - 2),
                    new PointF(x + w * 0.78f, y + h * 0.40f)
                });
                g.DrawRectangle(pen, x + w * 0.42f, y + h * 0.62f,
                    w * 0.16f, h * 0.36f - 2);
                break;
            }
            default: // Admin: shield outline with a check.
            {
                float cx = x + w / 2f;
                using var shield = new GraphicsPath();
                shield.AddLine(cx - w * 0.34f, y + h * 0.16f, cx, y + 1);
                shield.AddLine(cx, y + 1, cx + w * 0.34f, y + h * 0.16f);
                shield.AddBezier(cx + w * 0.34f, y + h * 0.16f,
                    cx + w * 0.34f, y + h * 0.58f,
                    cx + w * 0.20f, y + h * 0.82f, cx, y + h - 1);
                shield.AddBezier(cx, y + h - 1,
                    cx - w * 0.20f, y + h * 0.82f,
                    cx - w * 0.34f, y + h * 0.58f,
                    cx - w * 0.34f, y + h * 0.16f);
                shield.CloseFigure();
                g.DrawPath(pen, shield);
                g.DrawLines(pen, new[]
                {
                    new PointF(cx - w * 0.15f, y + h * 0.50f),
                    new PointF(cx - w * 0.04f, y + h * 0.62f),
                    new PointF(cx + w * 0.17f, y + h * 0.34f)
                });
                break;
            }
            case "Settings": // a real gear — eight trapezoidal teeth
            {          // around a disc with a punched-out centre hole.
                float cx = x + w / 2f, cy = y + h / 2f;
                float tipR = w * 0.48f;   // tooth tips
                float rootR = w * 0.35f;  // disc / tooth roots
                float holeR = w * 0.16f;  // centre hole
                using var gear = new GraphicsPath(FillMode.Alternate);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    double tipHalf = 0.16;   // half tooth width at tip (rad)
                    double rootHalf = 0.24;  // half tooth width at root
                    PointF Pt(double angle, float radius) => new(
                        cx + (float)(Math.Cos(angle) * radius),
                        cy + (float)(Math.Sin(angle) * radius));
                    gear.AddPolygon(new[]
                    {
                        Pt(a - rootHalf, rootR), Pt(a - tipHalf, tipR),
                        Pt(a + tipHalf, tipR), Pt(a + rootHalf, rootR)
                    });
                }
                gear.AddEllipse(cx - rootR, cy - rootR, rootR * 2, rootR * 2);
                gear.AddEllipse(cx - holeR, cy - holeR, holeR * 2, holeR * 2);
                g.FillPath(brush, gear);
                break;
            }
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
