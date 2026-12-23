using System.Drawing.Drawing2D;

using System.Runtime.InteropServices;

namespace Mem;

/// <summary>Draws the Mem icon at runtime: white bold M on a dark rounded
/// square with a small red dot. No third-party artwork.</summary>
internal static class IconFactory
{
    public static Icon CreateIcon(int size = 64) =>
        CreateIcon(Color.FromArgb(232, 64, 64), size);

    /// <summary>Icon with a status dot: gray = control off, yellow = waiting
    /// for pairing, green = control on.</summary>
    public static Icon CreateIcon(Color dotColor, int size = 64)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            var rect = new RectangleF(1, 1, size - 2, size - 2);
            using var path = RoundedRect(rect, size * 0.22f);
            using var bg = new SolidBrush(Color.FromArgb(32, 32, 36));
            g.FillPath(bg, path);
            using var border = new Pen(Color.FromArgb(90, 90, 100), Math.Max(1f, size / 32f));
            g.DrawPath(border, path);

            using var font = new Font("Segoe UI", size * 0.52f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var white = new SolidBrush(Color.White);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            g.DrawString("M", font, white, rect, format);

            float dot = size * 0.20f;
            using var red = new SolidBrush(dotColor);
            g.FillEllipse(red, size - dot - size * 0.08f, size - dot - size * 0.08f, dot, dot);
        }
        IntPtr handle = bmp.GetHicon();
        try
        {
            // Clone so the returned icon owns its handle; the raw HICON
            // from GetHicon must be destroyed or it leaks per call.
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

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
