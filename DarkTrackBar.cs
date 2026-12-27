// Dark-painted TrackBar. Works around three WinForms/comctl32 problems:
//   1. WM_HSCROLL carries the thumb position in lParam, so it is never reflected and OnValueChanged
//   never fires. We own the mouse and set Value ourselves.
//   2. The persistent back buffer keeps old thumbs on partial repaints, so invalidate fully on every
//   move.
//   3. The native thumb rect does not match the painted one; UserMouse makes the painted geometry the
//   hit geometry.
// TBM: 0x400 GETPOS, 0x405 SETPOS, 0x406 SETRANGE (lParam = MAKELPARAM(min, max)).
namespace BiosEditor;

internal sealed class DarkTrackBar : TrackBar
{
    private const int Pad = 10;        // groove inset — shared by paint AND hit-test
    private bool _dragging;

    public DarkTrackBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.UserMouse, true);
        BackColor = Ui.Panel;
        Height = 30;
        TickStyle = TickStyle.None;
        AutoSize = false;
    }

    // Re-fire events after any message that moved the native position (keyboard, external TBM_*).
    // Double fires are harmless.
    protected override void WndProc(ref Message m)
    {
        // TBM_GETPOS is what the Value getter sends, so reading Value here would recurse forever.
        if (m.Msg == 0x400)
        {
            base.WndProc(ref m);
            return;
        }

        int before = Value;
        base.WndProc(ref m);
        int after = Value;
        if (after != before)
        {
            Invalidate();   // full repaint: old thumb pixels cannot survive (ghost fix)
            OnScroll(EventArgs.Empty);
            OnValueChanged(EventArgs.Empty);
        }
    }

    // Painted-geometry hit test: x -> value, same mapping OnPaint draws with.
    private int ValueFromX(int x)
    {
        int x0 = Pad, x1 = Width - Pad;
        if (x1 <= x0) return Value;
        float frac = Math.Clamp((x - x0) / (float)(x1 - x0), 0f, 1f);
        return Minimum + (int)Math.Round(frac * (Maximum - Minimum));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            _dragging = true;             // WinForms sets capture for us on mouse-down
            Value = ValueFromX(e.X);      // click-to-jump, then drag continues below
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        // Use _dragging, not e.Button: e.Button reflects the physical button and is None for
        // synthesized moves.
        if (_dragging)
            Value = ValueFromX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
            _dragging = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Ui.Panel);
        int cy = Height / 2;
        int x0 = Pad, x1 = Width - Pad;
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