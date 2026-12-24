using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Mem;

/// <summary>
/// Item 27 — cached GDI objects for owner-drawn surfaces. Painting used
/// to allocate brushes/pens/fonts/formats on every frame (the cursor
/// overlay alone repaints at ~60 Hz while moving). Cached objects are
/// shared and must never be disposed by callers. UI thread only: every
/// owner-drawn control paints there, so no locking is needed; do not
/// call from background threads.
/// </summary>
internal static class PaintCache
{
    private static readonly Dictionary<Color, SolidBrush> Brushes = new();
    private static readonly Dictionary<(Color, float), Pen> Pens = new();
    private static readonly Dictionary<(string, float, FontStyle), Font> Fonts = new();

    public static SolidBrush Brush(Color color)
    {
        if (!Brushes.TryGetValue(color, out var brush))
            Brushes[color] = brush = new SolidBrush(color);
        return brush;
    }

    public static Pen Pen(Color color, float width = 1f)
    {
        var key = (color, width);
        if (!Pens.TryGetValue(key, out var pen))
            Pens[key] = pen = new Pen(color, width);
        return pen;
    }

    public static Font Font(string family, float size,
        FontStyle style = FontStyle.Regular)
    {
        var key = (family, size, style);
        if (!Fonts.TryGetValue(key, out var font))
            Fonts[key] = font = new Font(family, size, style);
        return font;
    }

    /// <summary>Shared centered format; callers must not mutate it.</summary>
    public static readonly StringFormat Centered = new()
    {
        Alignment = StringAlignment.Center,
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap,
        Trimming = StringTrimming.EllipsisCharacter
    };

    public static readonly StringFormat LeftCenter = new()
    {
        Alignment = StringAlignment.Near,
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap
    };

    public static readonly StringFormat CenteredTop = new()
    {
        Alignment = StringAlignment.Center,
        LineAlignment = StringAlignment.Near,
        FormatFlags = StringFormatFlags.NoWrap,
        Trimming = StringTrimming.EllipsisCharacter
    };
}

/// <summary>
/// Item 12 — live announcements for screen readers. A visually hidden
/// label whose accessibility object is a polite live region; changing
/// its text raises the UIA live-region event without moving focus.
/// Announcements are deduplicated and never carry secrets or typed
/// text — only Mem's own state words (control on/off, download done).
/// </summary>
internal sealed class LiveAnnouncer : Label
{
    private string _last = "";

    public LiveAnnouncer()
    {
        // Present in the accessibility tree, invisible on screen.
        Size = new Size(1, 1);
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        AccessibleName = "Mem announcements";
        // .NET 10 Label live region: polite, so announcements never
        // interrupt what the screen reader is already saying.
        LiveSetting =
            System.Windows.Forms.Automation.AutomationLiveSetting.Polite;
    }

    public void Announce(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || message == _last) return;
        _last = message;
        Text = message;
        AccessibleName = message;
        try
        {
            AccessibilityObject.RaiseLiveRegionChanged();
        }
        catch
        {
            AccessibilityNotifyClients(AccessibleEvents.NameChange, -1);
        }
    }
}

/// <summary>
/// Item 17 — snapshot of the Windows accessibility settings Mem must
/// respect, plus the two it actively honours (reduced motion and focus
/// border width). Read-only: Mem never changes the user's settings.
/// The snapshot lands in the diagnostics bundle so a report from the
/// owner's PC shows the exact matrix in force. Full visual proof of
/// every combination needs real Windows; this is the code half.
/// </summary>
internal static class WindowsAccessibility
{
    private const uint SpiGetClientAreaAnimation = 0x1042;
    private const uint SpiGetMenuUnderlines = 0x100A;
    private const uint SpiGetFocusBorderWidth = 0x200E;
    private const uint SpiGetFocusBorderHeight = 0x2010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action,
        uint param, ref int value, uint winIni);

    private static int? Spi(uint action)
    {
        int value = 0;
        try
        {
            return SystemParametersInfo(action, 0, ref value, 0)
                ? value : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when Windows animation effects are off: cursor
    /// travel becomes an instant jump and the ripple shows near-final.</summary>
    public static bool ReducedMotion =>
        Spi(SpiGetClientAreaAnimation) == 0;

    /// <summary>Focus frame thickness the user chose in Windows
    /// (1–5 px), so Mem's focus ring matches the system one.</summary>
    public static float FocusBorderWidth =>
        Math.Clamp(Spi(SpiGetFocusBorderWidth) ?? 1, 1, 5);

    private static string RegistryFlags(string subKey)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Control Panel\Accessibility\" + subKey);
            return key?.GetValue("Flags")?.ToString() ?? "not set";
        }
        catch
        {
            return "unreadable";
        }
    }

    public static List<string> Snapshot() => new()
    {
        $"HighContrast: {SystemInformation.HighContrast}",
        $"ReducedMotion (client-area animation off): {ReducedMotion}",
        $"MenuAccessKeysUnderlined: {Spi(SpiGetMenuUnderlines)}",
        $"FocusBorderWidth: {Spi(SpiGetFocusBorderWidth)}",
        $"FocusBorderHeight: {Spi(SpiGetFocusBorderHeight)}",
        $"StickyKeys flags: {RegistryFlags("StickyKeys")}",
        $"ToggleKeys flags: {RegistryFlags("ToggleKeys")}",
        $"FilterKeys flags: {RegistryFlags("Keyboard Response")}",
        $"MouseKeys flags: {RegistryFlags("MouseKeys")}",
        $"ShowSounds flags: {RegistryFlags("ShowSounds")}",
        $"MouseButtonsSwapped: {SystemInformation.MouseButtonsSwapped}",
        $"MenuFont: {SystemInformation.MenuFont?.Name} " +
            $"{SystemInformation.MenuFont?.SizeInPoints}pt",
    };
}

/// <summary>
/// Item 13 — WCAG 2.2 target-size audit (2.5.8: at least 24×24 CSS px,
/// spacing exception aside). Walks the visible interactive controls of
/// a form at runtime and reports any target below 24 device px at the
/// current DPI; results go to the diagnostics bundle. Static layout
/// values were also checked by hand: sidebar actions are ≥48 design px
/// tall, dialog buttons 52, bar buttons 36 — all above the floor even
/// before DPI scaling. Checkboxes/radios rely on their full row height.
/// </summary>
internal static class TargetSizeAudit
{
    public static List<string> Audit(Control root)
    {
        var findings = new List<string>();
        double scale = root.DeviceDpi / 96.0;
        int floor = (int)Math.Ceiling(24 * scale);
        void Walk(Control parent)
        {
            foreach (Control control in parent.Controls)
            {
                bool interactive = control is ButtonBase or CheckBox
                    or DarkRadioButton or TextBoxBase or ComboBox;
                if (interactive && control.Visible &&
                    (control.Width < floor || control.Height < floor))
                {
                    findings.Add(
                        $"{control.GetType().Name} '{control.Text}' " +
                        $"{control.Width}x{control.Height}px " +
                        $"(floor {floor}px at {root.DeviceDpi} DPI)");
                }
                Walk(control);
            }
        }
        Walk(root);
        if (findings.Count == 0)
            findings.Add($"All visible interactive targets >= {floor}px " +
                         $"at {root.DeviceDpi} DPI.");
        return findings;
    }
}
