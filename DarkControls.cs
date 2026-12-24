using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Mem;

/// <summary>
/// Owner-drawn radio button for the dark UI, built on plain
/// <see cref="Control"/> rather than the stock RadioButton: the stock
/// control ignores ForeColor while disabled and renders its caption in
/// the system disabled colour, near-black on our dark background, so
/// the session-length options became unreadable the moment a control
/// session started and they were disabled. Painting everything
/// ourselves (no native button window at all) guarantees the caption
/// stays readable enabled, disabled, and checked. Group exclusivity
/// is wired by the owner via <see cref="CheckedChanged"/>.
/// </summary>
internal sealed class DarkRadioButton : Control
{
    private static Color Bg => Theme.Bg;
    private static Color TextMain => Theme.TextMain;
    private static Color TextDisabled => Theme.TextDisabled;
    private static Color Accent => Theme.Accent;
    private static Color Ring => Theme.Ring;

    /// <summary>Raised on arrow keys so the owner can move within the
    /// group (standard radio-group keyboard behaviour).</summary>
    public event EventHandler<int>? ArrowKeyPressed;

    private bool _checked;

    public event EventHandler? CheckedChanged;

    public DarkRadioButton()
    {
        BackColor = Bg;
        ForeColor = TextMain;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.RadioButton;
        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint |
                 ControlStyles.Selectable, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [AllowNull]
    public override string Text
    {
        get => base.Text;
        set
        {
            base.Text = value;
            AccessibleName = value;
            Invalidate();
            PerformLayout();
        }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        float dpi = DeviceDpi / 96f;
        var text = TextRenderer.MeasureText(Text, Font);
        int width = (int)Math.Ceiling(14f * dpi + 6f * dpi) + text.Width + 4;
        int height = Math.Max(text.Height + 6, (int)Math.Ceiling(22f * dpi));
        return new Size(width, height);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Invalidate();
        PerformLayout();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnClick(EventArgs e)
    {
        if (Enabled)
        {
            Focus();
            Checked = true;
        }
        base.OnClick(e);
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Space or Keys.Left or Keys.Right or Keys.Up
            or Keys.Down || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Enabled && e.KeyCode == Keys.Space)
        {
            Checked = true;
            e.Handled = true;
        }
        else if (Enabled && e.KeyCode is Keys.Right or Keys.Down)
        {
            ArrowKeyPressed?.Invoke(this, 1);
            e.Handled = true;
        }
        else if (Enabled && e.KeyCode is Keys.Left or Keys.Up)
        {
            ArrowKeyPressed?.Invoke(this, -1);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using (var bg = new SolidBrush(BackColor))
            g.FillRectangle(bg, ClientRectangle);

        float dpi = DeviceDpi / 96f;
        float d = 14f * dpi;
        float cy = Height / 2f;
        var circle = new RectangleF(1f, cy - d / 2f, d, d);
        using (var ring = new Pen(Enabled ? Ring : TextDisabled, 1.6f * dpi))
            g.DrawEllipse(ring, circle);
        if (Checked)
        {
            float inner = d * 0.52f;
            using var dot = new SolidBrush(Enabled ? Accent : TextDisabled);
            g.FillEllipse(dot, circle.X + (d - inner) / 2f,
                circle.Y + (d - inner) / 2f, inner, inner);
        }

        var textRect = new RectangleF(d + 6f * dpi, 0,
            Width - d - 6f * dpi, Height);
        using var brush = new SolidBrush(Enabled ? TextMain : TextDisabled);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        g.DrawString(Text, Font, brush, textRect, format);

        if (Focused && ShowFocusCues)
            Theme.DrawFocus(g, ClientRectangle);
    }
}

/// <summary>
/// Owner-drawn flat button for the dark UI, for the same reason as
/// <see cref="DarkRadioButton"/>: a disabled stock button renders its
/// caption in the system disabled colour (near-black on dark), e.g.
/// the Tailscale toggle while it works. Here the caption stays
/// readable in both states.
/// </summary>
internal sealed class DarkButton : Button
{
    private static Color TextMain => Theme.TextMain;
    private static Color TextDisabled => Theme.TextDisabled;

    public DarkButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        ForeColor = TextMain;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint, true);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font);
        float dpi = DeviceDpi / 96f;
        // The preferred size must never be smaller than MinimumSize:
        // FlowLayoutPanel reserves a slot from the preferred size, but
        // AutoSize then grows the button to MinimumSize, so a smaller
        // preferred size made wide buttons overlap their neighbour.
        // Uniform height for every button, never derived from the
        // caption's own text height: buttons sharing a row must sit
        // level with identical heights. 36 design px still fits the
        // tallest caption (Enable control, 11 pt bold scaled by the
        // 14 pt interface-font maximum = 15.4 pt, ~28 px line height
        // at 96 DPI, scaling linearly with DPI like the height).
        return new Size(
            Math.Max(text.Width + (int)Math.Ceiling(32f * dpi),
                MinimumSize.Width),
            Math.Max((int)Math.Ceiling(36f * dpi), MinimumSize.Height));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        bool hover = Enabled &&
            ClientRectangle.Contains(PointToClient(Cursor.Position));
        var back = hover
            ? (Theme.HighContrast ? Theme.Hover
               : ControlPaint.Light(BackColor, 0.25f))
            : BackColor;
        using (var bg = new SolidBrush(back))
            g.FillRectangle(bg, ClientRectangle);

        using var brush = new SolidBrush(!Enabled ? TextDisabled
            : hover && Theme.HighContrast ? Theme.TextOnHover : ForeColor);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter
        };
        g.DrawString(Text, Font, brush, ClientRectangle, format);

        if (Focused && ShowFocusCues)
            Theme.DrawFocus(g, ClientRectangle);
    }
}
