// DarkTrackBar.cs — shared dark-painted TrackBar (extracted from ColorRecolorPanel
// so the Colors/theme module can use the same slider control).
//
// TrackBar is a native comctl32 control underneath: it paints itself light
// unless we take over painting completely (UserPaint). Its TBM message numbers
// are NOT the classic ones (verified by scan on .NET 10): get-position 0x400,
// get-min 0x401, get-max 0x402, SETPOS 0x406 (not 0x405!). Programmatic
// SETPOS fires no WM_HSCROLL notification, so WndProc below re-fires
// OnValueChanged/OnScroll when the position actually changed (labels/previews
// stay in sync; the Value getter re-syncs from native regardless).
namespace BiosEditor;

internal sealed class DarkTrackBar : TrackBar
{
    public DarkTrackBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Ui.Panel;
        Height = 30;
        TickStyle = TickStyle.None;
        AutoSize = false;
    }

    // TBM_SETPOS (0x406 - NOTE: not the classic 0x405) fires no WM_HSCROLL
    // notification, so programmatic position changes (TBM_SETPOS from outside,
    // e.g. automation) never reached OnValueChanged and the value labels went
    // stale while the thumb painted at the new spot. Re-fire manually.
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x406)
        {
            int old = Value;              // sync managed _value from native (pre-set position)
            base.WndProc(ref m);          // native sets the position
            int now = Value;              // re-sync
            if (now != old)
            {
                OnScroll(EventArgs.Empty);
                OnValueChanged(EventArgs.Empty);
            }
            return;
        }
        base.WndProc(ref m);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Ui.Panel);
        int cy = Height / 2;
        int x0 = 10, x1 = Width - 10;
        // Modern slider: thin rounded groove, accent fill clipped to it, pill thumb.
        using var groove = Ui.RoundedPath(new Rectangle(x0, cy - 2, x1 - x0, 4), 2);
        using (var ch = new SolidBrush(Ui.Hair))
            g.FillPath(ch, groove);
        float frac = Maximum > Minimum ? (Value - Minimum) / (float)(Maximum - Minimum) : 0f;
        int fw = (int)((x1 - x0) * frac);
        if (fw > 0)
        {
            g.SetClip(groove);
            using (var fb = new SolidBrush(Ui.Accent))
                g.FillRectangle(fb, x0, cy - 2, fw, 4);
            g.ResetClip();
        }
        int tx = Math.Max(x0, Math.Min(x0 + fw, x1));
        var r = new Rectangle(Math.Max(x0 - 6, Math.Min(tx - 6, x1 - 6)), cy - 9, 12, 18);
        using var thumb = Ui.RoundedPath(r, 6); // pill
        var oldSmooth = g.SmoothingMode;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var tb = new SolidBrush(Color.FromArgb(222, 222, 228)))
            g.FillPath(tb, thumb);
        g.SmoothingMode = oldSmooth;
    }
}