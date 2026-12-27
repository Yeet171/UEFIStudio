// UEFI Studio dark theme: neutral graphite surfaces with two semantic accents, Accent (cyan:
// selection, primary actions, "read") and Accent2 (amber: unsaved edits, "write").
// TreeView geometry (.NET 10 default painter): a level-L node has Bounds.X == (L+1)*Indent, text at
// Bounds.X+2, expand glyph at Bounds.X-14 (10px zone). The owner-draw handler reproduces it, minus the
// connector lines.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BiosEditor;

static class Ui
{
    // ---- palette: achromatic black/graphite ----
    public static readonly Color Bg       = Color.FromArgb(10, 10, 12);    // window background — near black
    public static readonly Color Bar      = Color.FromArgb(17, 17, 20);    // toolbar/strip background
    public static readonly Color Panel    = Color.FromArgb(19, 19, 22);    // tree/grid background
    public static readonly Color PanelAlt = Color.FromArgb(23, 23, 27);    // alternating grid rows (subtle zebra)
    public static readonly Color Input    = Color.FromArgb(13, 13, 15);    // text boxes / raw pane
    public static readonly Color Border   = Color.FromArgb(45, 45, 52);    // control borders / input frames
    public static readonly Color Hair     = Color.FromArgb(34, 34, 39);    // grid lines / hairline separators
    public static readonly Color Text     = Color.FromArgb(243, 243, 245); // primary text
    public static readonly Color TextHi   = Color.FromArgb(255, 255, 255); // selected text
    public static readonly Color Muted    = Color.FromArgb(166, 166, 174); // secondary text
    public static readonly Color Dim      = Color.FromArgb(110, 110, 118); // hints / option rows
    public static readonly Color Sel      = Color.FromArgb(40, 40, 47);    // selection band (neutral gray)
    public static readonly Color SelHot   = Color.FromArgb(50, 50, 58);    // pressed selection
    public static readonly Color HoverBg  = Color.FromArgb(26, 26, 30);    // tree row hover (unselected)
    public static readonly Color Accent   = Color.FromArgb(79, 195, 247);  // cyan — selection / primary / read
    public static readonly Color Accent2  = Color.FromArgb(255, 183, 77);  // amber — unsaved edits / write
    public static readonly Color AccentHot  = Color.FromArgb(125, 209, 250); // primary button hover
    public static readonly Color AccentDown = Color.FromArgb(56, 167, 214); // primary button pressed
    public static readonly Color OnAccent = Color.FromArgb(6, 12, 18);     // text on a solid-accent button
    public static readonly Color BtnFace  = Color.FromArgb(31, 31, 36);    // dialog button face
    public static readonly Color BtnHot   = Color.FromArgb(41, 41, 47);    // button hover
    public static readonly Color MenuBg   = Color.FromArgb(26, 26, 31);    // dropdown menu background (lifted off black)

    // ---- tree/node semantic colors (light-on-dark variants of the old WinForms colors) ----
    public static readonly Color NodeGreen = Color.FromArgb(126, 211, 145);
    public static readonly Color NodeBlue  = Color.FromArgb(127, 178, 255);
    public static readonly Color NodeCyan  = Color.FromArgb(86, 200, 224);
    public static readonly Color NodeGray  = Color.FromArgb(154, 163, 184);
    public static readonly Color NodeBrown = Color.FromArgb(224, 168, 112);
    public static readonly Color NodeRed   = Color.FromArgb(255, 138, 128);
    public static readonly Color NodeText  = Color.FromArgb(214, 218, 228);
    public static readonly Color NodeWarn  = Color.FromArgb(230, 190, 110);

    // ---- fonts: Segoe UI Variable when present (Win11), classic fallbacks otherwise ----
    static bool HasFam(string n)
    {
        foreach (var f in FontFamily.Families) if (f.Name == n) return true;
        return false;
    }
    static readonly bool _varText = HasFam("Segoe UI Variable Text");
    static readonly bool _cascadia = HasFam("Cascadia Code");
    public static readonly Font UIFont   = new(_varText ? "Segoe UI Variable Text" : "Segoe UI", 9.75F);
    public static readonly Font GridFont = new(_varText ? "Segoe UI Variable Text" : "Segoe UI", 9.75F);
    public static readonly Font NameFont = _varText ? new("Segoe UI Variable Text", 9.75F, FontStyle.Bold)
                                                    : new("Segoe UI Semibold", 9.75F);
    public static readonly Font HdrFont  = _varText ? new("Segoe UI Variable Text", 9F, FontStyle.Bold)
                                                    : new("Segoe UI Semibold", 9F);
    public static readonly Font MonoFont = _cascadia ? new("Cascadia Code", 9.75F) : new("Consolas", 9.5F);

    // Lazy-tree glyph hook: the app sets this so not-yet-populated expandable nodes
    // (lazy BeforeExpand tags) still show an expander before their children exist.
    public static Func<TreeNode, bool>? LazyGlyph;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Dark mode: Program.Main must call ApplicationConfiguration.Initialize() BEFORE
    // Application.SetColorMode(Dark); the reverse order crashes every headless mode. The uxtheme
    // ordinal recipe (#135/#133/#104) has no effect here on Win11, don't re-add it.

    static Icon? _appIcon;
    static bool _appIconTried;
    // App icon for every window, from the embedded app.ico (LogicalName pinned in the csproj).
    public static Icon? AppIcon
    {
        get
        {
            if (!_appIconTried)
            {
                _appIconTried = true;
                try
                {
                    var s = typeof(Ui).Assembly.GetManifestResourceStream("app.ico");
                    if (s != null) _appIcon = new Icon(s);
                }
                catch { _appIcon = null; }
            }
            return _appIcon;
        }
    }

    public static void DarkForm(Form f)
    {
        f.BackColor = Bg;
        f.ForeColor = Text;
        f.Font = UIFont;
        if (AppIcon != null) f.Icon = AppIcon;
        // Dark title bar: without this the caption strip stays Windows-light (white)
        // on an otherwise fully dark app — the loudest visual mismatch in the window.
        void Apply()
        {
            int on = 1;
            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 on Win10 20H1+/Win11; 19 on early builds.
            if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0)
                DwmSetWindowAttribute(f.Handle, 19, ref on, 4);
        }
        if (f.IsHandleCreated) Apply();
        else f.HandleCreated += (_, _) => Apply();
    }

    // ---- toolstrips (toolbar / menu / status / context) ----

    public static T DarkBar<T>(T ts) where T : ToolStrip
    {
        ts.Renderer = new DarkRenderer();
        ts.BackColor = Bar;
        ts.ForeColor = Text;
        ts.Font = UIFont;
        if (ts is StatusStrip ss) ss.SizingGrip = false; // modern strips have no resize grip
        foreach (ToolStripItem it in ts.Items) DarkItem(it);
        return ts;
    }

    static readonly object PrimaryTag = new();

    /// <summary>Mark the one toolbar button that is the main action: solid accent, dark text and icon.</summary>
    public static ToolStripButton PrimaryItem(ToolStripButton b)
    {
        b.Tag = PrimaryTag;
        b.ForeColor = OnAccent;
        if (b.Image is Bitmap icon) b.Image = UiIcons.Tint(icon, OnAccent);
        b.Margin = new Padding(4, 1, 4, 2);
        return b;
    }

    public static void DarkItem(ToolStripItem it)
    {
        it.ForeColor = ReferenceEquals(it.Tag, PrimaryTag) ? OnAccent : Text;
        if (it is ToolStripDropDownItem { HasDropDownItems: true } m)
        {
            if (it is not ToolStripMenuItem)
            {
                m.DropDown.Renderer = new DarkRenderer();
                m.DropDown.BackColor = MenuBg;
                m.DropDown.Font = UIFont;
            }
            foreach (ToolStripItem sub in m.DropDownItems) DarkItem(sub);
        }
        if (it is ToolStripControlHost h && h.Control is TextBox tb) DarkText(tb);
    }

    public static ToolStripLabel DarkLabel(ToolStripLabel l)
    {
        l.ForeColor = Muted;
        l.Font = UIFont;
        return l;
    }

    sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripGradientBegin => Bar;
        public override Color ToolStripGradientMiddle => Bar;
        public override Color ToolStripGradientEnd => Bar;
        public override Color ToolStripBorder => Hair;
        public override Color ToolStripContentPanelGradientBegin => Bar;
        public override Color ToolStripContentPanelGradientEnd => Bar;
        public override Color ToolStripDropDownBackground => MenuBg;
        public override Color ImageMarginGradientBegin => MenuBg;
        public override Color ImageMarginGradientMiddle => MenuBg;
        public override Color ImageMarginGradientEnd => MenuBg;
        public override Color MenuBorder => Hair;
        public override Color MenuItemBorder => Hair;
        public override Color MenuItemSelected => Sel;
        public override Color MenuItemSelectedGradientBegin => Sel;
        public override Color MenuItemSelectedGradientEnd => Sel;
        public override Color MenuItemPressedGradientBegin => SelHot;
        public override Color MenuItemPressedGradientMiddle => SelHot;
        public override Color MenuItemPressedGradientEnd => SelHot;
        public override Color ButtonPressedGradientBegin => Sel;
        public override Color ButtonPressedGradientMiddle => Sel;
        public override Color ButtonPressedGradientEnd => Sel;
        public override Color ButtonSelectedGradientBegin => BtnHot;
        public override Color ButtonSelectedGradientMiddle => BtnHot;
        public override Color ButtonSelectedGradientEnd => BtnHot;
        // Separators would otherwise paint with the light-mode silver/white pair.
        public override Color SeparatorDark => Hair;
        public override Color SeparatorLight => Hair;
    }

    sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        {
            if (!ReferenceEquals(e.Item.Tag, PrimaryTag)) { base.OnRenderButtonBackground(e); return; }
            using var b = new SolidBrush(e.Item.Selected && !e.Item.Pressed ? AccentHot : Accent);
            e.Graphics.FillRectangle(b, new Rectangle(Point.Empty, e.Item.Size));
        }

        // The stock arrow is black, which disappears on the dark bar.
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Text;
            base.OnRenderArrow(e);
        }
    }

    // ---- owner-drawn dark TreeView ----

    public static T DarkTree<T>(T tv) where T : TreeView
    {
        tv.BackColor = Panel;
        tv.ForeColor = NodeText;
        tv.BorderStyle = BorderStyle.None;
        tv.HideSelection = false;
        // .NET 10: TreeViewDrawMode = { Normal, OwnerDrawText, OwnerDrawAll }; MeasureItem is gone —
        // item height is uniform via the ItemHeight property.
        tv.DrawMode = TreeViewDrawMode.OwnerDrawAll;
        tv.ItemHeight = 24;
        tv.DrawNode += TreeDrawNode;
        // Subtle row hover (editor-style): track the node under the mouse and repaint
        // only the old/new rows. State lives in a weak table so no per-tree field is needed.
        tv.MouseMove += TreeHoverMove;
        tv.MouseLeave += (_, _) => TreeHoverSet(tv, null);
        return tv;
    }

    sealed class TreeHover { public TreeNode? Node; }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TreeView, TreeHover> _hovers = new();

    static void TreeHoverSet(TreeView tv, TreeNode? n)
    {
        var st = _hovers.GetOrAdd(tv, _ => new TreeHover());
        if (ReferenceEquals(st.Node, n)) return;
        var old = st.Node;
        st.Node = n;
        if (old != null) tv.Invalidate(old.Bounds);
        if (n != null) tv.Invalidate(n.Bounds);
    }

    static void TreeHoverMove(object? s, MouseEventArgs e)
    {
        var tv = (TreeView)s!;
        TreeHoverSet(tv, tv.GetNodeAt(e.Location));
    }

    static void TreeDrawNode(object? s, DrawTreeNodeEventArgs e)
    {
        var tv = (TreeView)s!;
        var g = e.Graphics;
        bool sel = (e.State & TreeNodeStates.Selected) != 0;
        bool hov = !sel && _hovers.TryGetValue(tv, out var hs) && ReferenceEquals(hs.Node, e.Node);
        int rowY = e.Bounds.Y, rowH = e.Bounds.Height;

        // full-row background (selection tint spans the whole pane width)
        using (var b = new SolidBrush(sel ? Sel : hov ? HoverBg : tv.BackColor))
            g.FillRectangle(b, 0, rowY, tv.ClientSize.Width, rowH);
        if (sel)
            using (var ab = new SolidBrush(Accent))
                g.FillRectangle(ab, 0, rowY, 3, rowH);

        // In OwnerDrawAll mode e.Bounds is the FULL row (X=0, W=pane width) — anchor text/glyphs
        // to the node's indent-based Bounds.X ((level+1)*Indent) instead.
        int nodeX = e.Node.Bounds.X;
        Color fg = sel ? TextHi : (e.Node.ForeColor.IsEmpty ? tv.ForeColor : e.Node.ForeColor);
        var tr = new Rectangle(nodeX + 2, rowY, Math.Max(8, tv.ClientSize.Width - nodeX - 4), rowH);
        TextRenderer.DrawText(g, e.Node.Text, tv.Font, tr, fg,
            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // Chevron expander (also lazy nodes via the hook): right when collapsed, down when expanded,
        // in the default painter's 10px zone.
        bool hasKids = e.Node.Nodes.Count > 0 || (LazyGlyph?.Invoke(e.Node) ?? false);
        if (hasKids)
        {
            int cx = Math.Max(9, nodeX - 10);
            int cy = rowY + rowH / 2;
            var oldSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(fg, 1.5F);
            Point[] pts = e.Node.IsExpanded
                ? [new Point(cx - 4, cy - 2), new Point(cx, cy + 2), new Point(cx + 4, cy - 2)]
                : [new Point(cx - 2, cy - 4), new Point(cx + 2, cy), new Point(cx - 2, cy + 4)];
            g.DrawLines(pen, pts);
            g.SmoothingMode = oldSmooth;
        }
    }

    // ---- DataGridView ----

    public static T DarkGrid<T>(T g) where T : DataGridView
    {
        g.EnableHeadersVisualStyles = false;
        g.BackgroundColor = Panel;
        g.GridColor = Hair;
        g.BorderStyle = BorderStyle.None;
        g.Font = GridFont;
        g.RowHeadersVisible = false;
        g.AllowUserToAddRows = false;
        g.AllowUserToDeleteRows = false;
        g.AllowUserToResizeRows = false;
        g.RowTemplate.Height = 26;
        // Modern grid: horizontal rules only (vertical lines read as spreadsheet
        // noise at 500+ row densities).
        g.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        g.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Bar,
            ForeColor = Muted,
            Font = HdrFont,
            Alignment = DataGridViewContentAlignment.MiddleLeft,
            SelectionBackColor = Bar,
            SelectionForeColor = Muted,
        };
        g.ColumnHeadersHeight = 32;
        g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        // DGV paints its own 2px raised edge along the top of the header row and no property
        // suppresses it: paint over it.
        g.Paint += (_, pe) =>
        {
            if (!g.ColumnHeadersVisible || g.ColumnHeadersHeight <= 0) return;
            using var b = new SolidBrush(g.ColumnHeadersDefaultCellStyle.BackColor);
            pe.Graphics.FillRectangle(b, 0, 0, g.Width, 2);
            // The DGV draws the header's bottom row in system ControlDark regardless of GridColor:
            // repaint it as a Hair rule.
            using var h = new SolidBrush(Hair);
            pe.Graphics.FillRectangle(h, 0, g.ColumnHeadersHeight - 1, g.Width, 1);
        };
        g.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Panel,
            ForeColor = Text,
            SelectionBackColor = Sel,
            SelectionForeColor = TextHi,
            Font = GridFont,
            Alignment = DataGridViewContentAlignment.MiddleLeft,
            Padding = new Padding(2, 0, 2, 0),
        };
        g.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = PanelAlt };
        return g;
    }

    public static DataGridViewTextBoxColumn GridCol(string header, int width) => new()
    {
        HeaderText = header,
        Width = width,
        SortMode = DataGridViewColumnSortMode.NotSortable,
        AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
    };

    // ---- text boxes / numeric inputs / buttons ----

    public static T DarkText<T>(T tb) where T : TextBox
    {
        tb.BackColor = Input;
        tb.ForeColor = Text;
        tb.BorderStyle = BorderStyle.FixedSingle;
        // The OS draws the FixedSingle border light gray even in dark mode, and a Paint overlay is a
        // NO-OP. For palette framing use BorderStyle.None inside a WrapFrame panel.
        return tb;
    }

    public static void DarkNum(NumericUpDown n)
    {
        n.BackColor = Input;
        n.ForeColor = Text;
        n.Font = UIFont;
        // Verified on .NET 10: NumericUpDown accepts BorderStyle.None (the spin
        // buttons still paint); pair with WrapFrame for a palette-colored edge.
        n.BorderStyle = BorderStyle.None;
    }

    /// <summary>1px palette-colored frame around a borderless input. Position/size the returned panel;
    /// the child docks to fill.</summary>
    public static Panel WrapFrame(Control c)
    {
        var p = new Panel { BackColor = Border, Padding = new Padding(1) };
        p.Margin = c.Margin;
        c.Margin = Padding.Empty;
        p.Controls.Add(c);
        c.Dock = DockStyle.Fill;
        return p;
    }

    public const int BtnRadius = 6;

    public static GraphicsPath RoundedPath(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = radius * 2;
        if (d <= 0 || r.Width < d || r.Height < d) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // Rounded flat button; the primary variant is solid accent with dark text. The Region is
    // recomputed on resize so AutoSize buttons stay safe.
    public static Button DarkButton(this Button b, bool primary = false)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = primary ? AccentHot : BtnHot;
        b.FlatAppearance.MouseDownBackColor = primary ? AccentDown : Sel;
        b.BackColor = primary ? Accent : BtnFace;
        b.ForeColor = primary ? OnAccent : Text;
        b.Font = UIFont;
        b.Cursor = Cursors.Hand;
        void Shape()
        {
            if (b.Width < 4 || b.Height < 4) return;
            using var p = RoundedPath(new Rectangle(0, 0, b.Width, b.Height), BtnRadius);
            b.Region = new Region(p);
        }
        b.SizeChanged += (_, _) => Shape();
        Shape();
        return b;
    }

    // ---- transparency checkerboard ----

    /// <summary>Two mid grays, so that black and white artwork both stay visible on it.</summary>
    public static void Checkerboard(Graphics g, Rectangle r, int cell)
    {
        using var a = new SolidBrush(Color.FromArgb(88, 92, 100));
        using var b = new SolidBrush(Color.FromArgb(120, 125, 134));
        g.FillRectangle(a, r);
        for (int y = 0; y * cell < r.Height; y++)
            for (int x = y & 1; x * cell < r.Width; x += 2)
                g.FillRectangle(b, Rectangle.Intersect(r, new Rectangle(r.X + x * cell, r.Y + y * cell, cell, cell)));
    }

    /// <summary>Picture preview (zoomed to fit) with a checkerboard behind the image.</summary>
    public sealed class PreviewBox : PictureBox
    {
        public PreviewBox()
        {
            SizeMode = PictureBoxSizeMode.Zoom;
            BackColor = Input;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            if (Image is not { } img) return;
            double k = Math.Min((double)ClientSize.Width / img.Width, (double)ClientSize.Height / img.Height);
            int w = (int)(img.Width * k), h = (int)(img.Height * k);    // same rounding as Zoom
            Checkerboard(e.Graphics, new Rectangle((ClientSize.Width - w) / 2, (ClientSize.Height - h) / 2, w, h), 8);
        }
    }

    // ---- flat panel headers (pane titles) ----
    // Hand-painted strip with an accent dot, a left title and an optional right status (Label can't do
    // two alignments).

    public sealed class PaneHeader : Control
    {
        string _title = "", _status = "";
        [System.ComponentModel.Description("Header text shown on the left.")]
        public string Title { get => _title; set { _title = value ?? ""; Invalidate(); } }
        [System.ComponentModel.Description("Context string shown on the right.")]
        public string Status { get => _status; set { _status = value ?? ""; Invalidate(); } }
        [System.ComponentModel.Description("Color of the identity dot painted before the title.")]
        public Color Accent { get; set; } = Ui.Accent;

        // WFO1000 wants designer-serializable properties; these are set in code only.
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public new string Text { get => base.Text; set => base.Text = value; }

        public PaneHeader()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            BackColor = Bar;
            Height = 26;
            Font = HdrFont;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Bar);
            // identity dot on the left gives each pane a distinct accent
            const int d = 7;
            var oldSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Accent))
                g.FillEllipse(b, 12, (Height - d) / 2f, d, d);
            g.SmoothingMode = oldSmooth;
            TextRenderer.DrawText(g, _title, Font, new Rectangle(27, 0, Width - 37, Height), Ui.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            // the status gets what the title leaves over; a longer one ends in "…"
            int left = 27 + TextRenderer.MeasureText(g, _title, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width + 12;
            if (!string.IsNullOrEmpty(_status) && Width - 8 > left)
                TextRenderer.DrawText(g, _status, Font, new Rectangle(left, 0, Width - 8 - left, Height), Ui.Dim,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine
                    | TextFormatFlags.EndEllipsis);
            // hairline under the header to separate it from the pane content
            using var pen = new Pen(Hair);
            g.DrawLine(pen, 0, Height - 1, Width - 1, Height - 1);
        }
    }
}