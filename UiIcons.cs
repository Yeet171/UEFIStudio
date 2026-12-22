// UiIcons.cs — 16×16 line-icon set for the toolbars (modern flat style).
//
// Every icon is drawn with GDI+ on a 32×32 canvas (2× supersample, 1.3px-equivalent
// strokes in 16-space) and downsampled with HighQualityBicubic — that is what keeps
// hand-drawn vector icons crisp instead of jaggy at toolbar size. One consistent
// ink color + stroke width across the set; geometry stays simple/gauged so the
// glyphs read at 16px (folder, download, chip, sliders, undo, scan, doc, panel).
// Bitmaps are cached statics (app-lifetime, no per-button copies needed).
using System.Drawing;
using System.Drawing.Drawing2D;

namespace BiosEditor;

static class UiIcons
{
    const int SS = 2;                 // supersample factor (draw 32, ship 16)
    static readonly Color Ink = Color.FromArgb(203, 207, 217); // light-neutral stroke
    const float SW = 1.3F;            // stroke width in 16-space

    static Bitmap Draw(Action<Graphics, Pen> body)
    {
        using var big = new Bitmap(16 * SS, 16 * SS);
        using (var g = Graphics.FromImage(big))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(SS, SS);
            using var p = new Pen(Ink, SW) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            body(g, p);
        }
        var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(big, 0, 0, 16, 16);
        }
        return bmp;
    }

    static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        p.AddArc(x, y, r * 2, r * 2, 180, 90);
        p.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        p.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        p.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }

    // Open ROM — folder with tab
    public static readonly Bitmap OpenRom = Draw((g, p) =>
    {
        g.DrawPolygon(p, [new Pointd(3, 12.6), new Pointd(3, 4.9), new Pointd(6.3, 4.9), new Pointd(7.7, 6.5), new Pointd(13, 6.5), new Pointd(13, 12.6)]);
        g.DrawLine(p, 3, 12.6F, 13, 12.6F);
    });

    // Save edited blob — arrow into tray (export/write)
    public static readonly Bitmap SaveBlob = Draw((g, p) =>
    {
        g.DrawLine(p, 8, 3F, 8, 9.4F);
        g.DrawLines(p, [new Pointd(5.3, 7), new Pointd(8, 9.7F), new Pointd(10.7, 7)]);
        g.DrawLines(p, [new Pointd(3.2, 10.6F), new Pointd(3.2, 13F), new Pointd(12.8, 13F), new Pointd(12.8, 10.6F)]);
    });

    // Save ROM — firmware chip
    public static readonly Bitmap SaveRom = Draw((g, p) =>
    {
        using var outer = RoundRect(4.4F, 4.4F, 7.2F, 7.2F, 1.4F);
        g.DrawPath(p, outer);
        g.DrawRectangle(p, 6.9F, 6.9F, 2.2F, 2.2F);
        foreach (float t in new[] { 6.6F, 9.4F })
        {
            g.DrawLine(p, t, 2.7F, t, 4.4F);   // top pins
            g.DrawLine(p, t, 11.6F, t, 13.3F); // bottom pins
            g.DrawLine(p, 2.7F, t, 4.4F, t);   // left pins
            g.DrawLine(p, 11.6F, t, 13.3F, t); // right pins
        }
    });

    // Customize — adjustment sliders
    public static readonly Bitmap Customize = Draw((g, p) =>
    {
        float[] ys = { 4.4F, 8F, 11.6F };
        float[] knob = { 6.2F, 10.2F, 5.4F };
        for (int i = 0; i < 3; i++) g.DrawLine(p, 3F, ys[i], 13F, ys[i]);
        using var kb = new SolidBrush(Color.FromArgb(17, 17, 20)); // Bar-colored knob fill = punched look
        for (int i = 0; i < 3; i++)
        {
            g.FillEllipse(kb, knob[i] - 1.9F, ys[i] - 1.9F, 3.8F, 3.8F);
            g.DrawEllipse(p, knob[i] - 1.9F, ys[i] - 1.9F, 3.8F, 3.8F);
        }
    });

    // Microcode swap — chip with exchange arrows (in from another ROM)
    public static readonly Bitmap Microcode = Draw((g, p) =>
    {
        using var chip = RoundRect(2.4F, 4.4F, 5.8F, 7.2F, 1.3F);
        g.DrawPath(p, chip);
        g.DrawRectangle(p, 4.3F, 7F, 2F, 2F); // die mark
        foreach (float t in new[] { 6.4F, 9.6F })
        {
            g.DrawLine(p, 1F, t, 2.4F, t);   // left pins
            g.DrawLine(p, 8.2F, t, 9.6F, t); // right pins
        }
        g.DrawLine(p, 10.4F, 5.6F, 14.4F, 5.6F);   // swap: right on top
        g.DrawLines(p, [new Pointd(12.9F, 4.1F), new Pointd(14.4F, 5.6F), new Pointd(12.9F, 7.1F)]);
        g.DrawLine(p, 13.9F, 10.4F, 9.9F, 10.4F);  // swap: left on bottom
        g.DrawLines(p, [new Pointd(11.4F, 8.9F), new Pointd(9.9F, 10.4F), new Pointd(11.4F, 11.9F)]);
    });

    // Undo — curved back-arrow
    public static readonly Bitmap Undo = Draw((g, p) =>
    {
        g.DrawBezier(p, 12F, 10.8F, 12.6F, 5.6F, 8.4F, 3.4F, 5.2F, 5.4F);
        g.DrawLines(p, [new Pointd(3.4F, 3.2F), new Pointd(5.2F, 5.4F), new Pointd(7.6F, 4.9F)]);
    });

    // Re-scan — magnifier
    public static readonly Bitmap Scan = Draw((g, p) =>
    {
        g.DrawEllipse(p, 3.4F, 3.4F, 6.8F, 6.8F);
        g.DrawLine(p, 9.4F, 9.4F, 12.9F, 12.9F);
    });

    // Save changelog — document with text lines
    public static readonly Bitmap Doc = Draw((g, p) =>
    {
        g.DrawPolygon(p, [new Pointd(4.6F, 2.9F), new Pointd(9.8F, 2.9F), new Pointd(11.7F, 4.9F), new Pointd(11.7F, 13.1F), new Pointd(4.6F, 13.1F)]);
        g.DrawLines(p, [new Pointd(9.8F, 2.9F), new Pointd(9.8F, 4.9F), new Pointd(11.7F, 4.9F)]);
        g.DrawLine(p, 6.5F, 7.2F, 9.9F, 7.2F);
        g.DrawLine(p, 6.5F, 9.1F, 9.9F, 9.1F);
        g.DrawLine(p, 6.5F, 11F, 8.5F, 11F);
    });

    // Form Browser — panel with sidebar + list lines
    public static readonly Bitmap Panel = Draw((g, p) =>
    {
        using var outer = RoundRect(2.9F, 3.9F, 10.2F, 8.4F, 1.3F);
        g.DrawPath(p, outer);
        g.DrawLine(p, 6.4F, 3.9F, 6.4F, 12.3F);
        g.DrawLine(p, 8F, 6.6F, 11.4F, 6.6F);
        g.DrawLine(p, 8F, 8.6F, 11.4F, 8.6F);
        g.DrawLine(p, 8F, 10.6F, 10.2F, 10.6F);
    });

    // Browser navigation — back arrow (previous form/menu view)
    public static readonly Bitmap Back = Draw((g, p) =>
    {
        g.DrawLine(p, 13F, 8F, 3.4F, 8F);
        g.DrawLines(p, [new Pointd(7F, 4.4F), new Pointd(3.4F, 8F), new Pointd(7F, 11.6F)]);
    });

    // Browser navigation — forward arrow (next form/menu view)
    public static readonly Bitmap Forward = Draw((g, p) =>
    {
        g.DrawLine(p, 3F, 8F, 12.6F, 8F);
        g.DrawLines(p, [new Pointd(9F, 4.4F), new Pointd(12.6F, 8F), new Pointd(9F, 11.6F)]);
    });

    // Reload model — circular refresh arrows
    public static readonly Bitmap Reload = Draw((g, p) =>
    {
        g.DrawArc(p, 3.6F, 3.6F, 8.8F, 8.8F, 40F, 280F);
        g.DrawLines(p, [new Pointd(10.4F, 2.6F), new Pointd(12.6F, 5.6F), new Pointd(9F, 6.6F)]);
    });

    // Unsuppress all — eye (visibility on)
    public static readonly Bitmap Eye = Draw((g, p) =>
    {
        g.DrawBezier(p, 2.6F, 8F, 6F, 3.6F, 10F, 3.6F, 13.4F, 8F);
        g.DrawBezier(p, 2.6F, 8F, 6F, 12.4F, 10F, 12.4F, 13.4F, 8F);
        g.DrawEllipse(p, 6.4F, 6.4F, 3.2F, 3.2F);
    });

    // Clear toggles — eraser-ish "x" in rounded square
    public static readonly Bitmap Clear = Draw((g, p) =>
    {
        using var outer = RoundRect(3F, 3F, 10F, 10F, 2F);
        g.DrawPath(p, outer);
        g.DrawLine(p, 6.4F, 6.4F, 9.6F, 9.6F);
        g.DrawLine(p, 9.6F, 6.4F, 6.4F, 9.6F);
    });

    // Save document (setupdata / AMITSE) — disk with label
    public static readonly Bitmap SaveDoc = Draw((g, p) =>
    {
        g.DrawPolygon(p, [new Pointd(3.4F, 3.4F), new Pointd(10.6F, 3.4F), new Pointd(12.6F, 5.4F), new Pointd(12.6F, 12.6F), new Pointd(3.4F, 12.6F)]);
        g.DrawRectangle(p, 5.6F, 8.4F, 4.8F, 4.2F);
        g.DrawRectangle(p, 8.6F, 4.6F, 1.6F, 2.4F);
    });

    // Pointd helper: GDI+ DrawPolygon/DrawLines want PointF or Point; keep code terse.
    readonly struct Pointd
    {
        public readonly float X, Y;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public Pointd(double x, double y) { X = (float)x; Y = (float)y; }
        public static implicit operator PointF(Pointd d) => new(d.X, d.Y);
        public static implicit operator Point(Pointd d) => new((int)d.X, (int)d.Y);
    }
}