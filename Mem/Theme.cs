namespace Mem;

/// <summary>
/// Central colour palette. Normally Mem's dark theme; when Windows
/// High Contrast is on, every owner-drawn surface switches to the
/// system colours the user chose there instead of fixed dark values.
/// Semantic status colours (control dot, Stop) stay distinct in the
/// dark theme and are always paired with a word/countdown; in High
/// Contrast they defer to system text/highlight colours.
/// </summary>
internal static class Theme
{
    public static bool HighContrast => SystemInformation.HighContrast;

    public static Color Bg => HighContrast
        ? SystemColors.Window : Color.FromArgb(32, 32, 32);
    public static Color BarBg => HighContrast
        ? SystemColors.Window : Color.FromArgb(24, 24, 24);
    public static Color Hover => HighContrast
        ? SystemColors.Highlight : Color.FromArgb(48, 48, 48);
    public static Color ActiveBg => HighContrast
        ? SystemColors.Highlight : Color.FromArgb(52, 52, 52);
    public static Color Accent => HighContrast
        ? SystemColors.Highlight : Color.FromArgb(96, 205, 255);
    public static Color TextMain => HighContrast
        ? SystemColors.WindowText : Color.FromArgb(250, 250, 250);
    public static Color TextOnHover => HighContrast
        ? SystemColors.HighlightText : Color.FromArgb(250, 250, 250);
    public static Color TextDim => HighContrast
        ? SystemColors.WindowText : Color.FromArgb(192, 192, 192);
    public static Color TextDisabled => HighContrast
        ? SystemColors.GrayText : Color.FromArgb(175, 175, 175);
    public static Color Ring => HighContrast
        ? SystemColors.WindowText : Color.FromArgb(190, 190, 190);
    public static Color Border => HighContrast
        ? SystemColors.WindowText : Color.FromArgb(64, 64, 64);
    public static Color DialogBg => HighContrast
        ? SystemColors.Window : Color.FromArgb(43, 43, 43);
    public static Color CardBg => HighContrast
        ? SystemColors.Window : Color.FromArgb(51, 51, 51);
    public static Color CardBorder => HighContrast
        ? SystemColors.WindowText : Color.FromArgb(74, 74, 74);
    public static Color DotGray => HighContrast
        ? SystemColors.GrayText : Color.FromArgb(140, 140, 140);
    public static Color DotYellow => HighContrast
        ? SystemColors.WindowText : Color.FromArgb(240, 200, 60);
    public static Color DotGreen => HighContrast
        ? SystemColors.WindowText : Color.FromArgb(80, 200, 100);
    public static Color Danger => HighContrast
        ? SystemColors.WindowText : Color.FromArgb(232, 64, 64);
    public static Color Focus => HighContrast
        ? SystemColors.Highlight : Color.FromArgb(96, 205, 255);

    /// <summary>Thick, unmissable keyboard focus frame.</summary>
    public static void DrawFocus(Graphics g, Rectangle rect)
    {
        // Cached pen (item 27); thickness honours the Windows focus
        // border setting (item 17), never thinner than the old 2.5px.
        float width = Math.Max(2.5f, WindowsAccessibility.FocusBorderWidth);
        g.DrawRectangle(PaintCache.Pen(Focus, width),
            Rectangle.Inflate(rect, -2, -2));
    }
}
