// DarkTrackBar.cs — shared dark-painted TrackBar (extracted from ColorRecolorPanel
// so the Colors/theme module can use the same slider control).
//
// TrackBar is a native comctl32 control underneath: it paints itself light
// unless we take over painting completely (UserPaint).
//
// Three .NET 10 TrackBar bugs are worked around here:
//  1. DEAD EVENT CHAIN for user input. comctl32 sends WM_HSCROLL to the PARENT
//     with lParam = thumb POSITION, but Control.ReflectMessage only reflects
//     scroll messages when lParam is a CHILD window handle — FromHandle(
//     position-as-HWND) is null, so TrackBar's WM_REFLECT_HSCROLL handling
//     never runs. Dragging moved the native thumb (and OnPaint re-syncs from
//     it, so the thumb LOOKED like it moved) but OnValueChanged never fired:
//     value labels and the live preview stayed stale. Fix: own the mouse
//     (UserMouse) and set Value from the painted geometry; the position-diff
//     wrapper below re-fires events for anything else that moves the position
//     (keyboard via native DefWndProc, external TBM_SETPOS automation).
//  2. GHOST THUMBS. OptimizedDoubleBuffer keeps a persistent back buffer and
//     OnPaint's g.Clear only clears the CURRENT CLIP region; native partial
//     invalidations during a drag left old thumb pixels in the buffer, so two
//     thumbs were visible at once. Fix: full Invalidate() whenever the
//     position changes.
//  3. HIT GEOMETRY MISMATCH. The native control hit-tests with its own thumb
//     rect, which does not match the pill painted here, so grabs could miss.
//     With UserMouse the painted geometry IS the hit geometry (shared Pad
//     constant).
//
// TBM reference (commctrl.h, SDK 10.0.26100): WM_USER+0 = GETPOS (0x400),
// +1/+2 = GETRANGEMIN/MAX (0x401/0x402), +5 = SETPOS (0x405), +6 = SETRANGE
// (0x406, lParam = MAKELPARAM(min, max)!), +7/+8 = SETRANGEMIN/MAX. An
// earlier version of this file intercepted 0x406 believing it was SETPOS —
// that is SETRANGE, which is why the programmatic re-fire never worked (and
// why a stray 0x406 with wp=1/lp=0 zeroed a slider's whole range).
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

    // Catch-all position diff. Any message that moves the native position
    // (keyboard, external TBM_SETPOS/SETRANGE, ... ) re-fires the events the
    // broken WM_HSCROLL -> WM_REFLECT chain never delivers. The Value getter
    // re-syncs _value from native via SendMessage(TBM_GETPOS), so this is
    // cheap and catches every source. Double-fires when the Value setter
    // itself pushed the position are harmless (subscribers are idempotent).
    protected override void WndProc(ref Message m)
    {
        // TBM_GETPOS (0x400) IS the getter's own transport: same-thread
        // SendMessage re-enters this WndProc, so reading Value here would
        // recurse until the stack died (first crash of this design). It is
        // read-only - it cannot move the position - so pass it straight
        // through and the recursion bottoms out at depth 2.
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
        // Gate on _dragging, NOT e.Button: WmMouseMove builds the args from the
        // STATIC Control.MouseButtons (GetKeyState = PHYSICAL button state), so
        // synthesized WM_MOUSEMOVE without a physical press carries Button=None
        // even though wParam says MK_LBUTTON. _dragging (set on down, cleared on
        // up - both message-ID derived) is correct for real and simulated input.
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