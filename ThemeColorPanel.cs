// ThemeColorPanel.cs — "Colors" module of the BIOS Customization hub.
//
// Theme-color remap: scans EVERY image slot once and builds the inventory of
// colors the UI actually paints with (quantized RGB buckets, merged when their
// average colors are close). This ROM has NO global palette — the setup UI is
// image/sprite-driven, so the inventory IS the palette: highlight bars, menu
// row backgrounds, accent icons, banners. Pick one (e.g. the ASRock blue
// #04ACFC highlight family) and remap it to a new color across every slot
// that uses it.
//
// Mapping is HSV-delta based: pixels within `tol` RGB distance of the source
// color get the source->target hue rotation plus saturation/value deltas, so
// shading and antialiasing survive the remap. Re-encode + pinned-length
// surgery is the same proven path as swaps (ImageSwap.Swap); each patched
// slot becomes a RomWriter.BlobPatch merged into the hub's shared list.
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BiosEditor;

sealed class ThemeColorPanel : UserControl
{
    readonly List<ImageSwap.Slot> _slots;
    readonly Dictionary<int, RomWriter.BlobPatch> _patches = new();   // keyed by slot Idx

    public event Action? PatchesChanged;
    // Target-section patches only: off-target (ROM-wide mode) patches carry blob
    // offsets that live in the OWNING section's own blob, so they must not mix
    // into the flat target coordinate channel — SnapshotSectionPatches groups
    // those by owner section instead.
    public List<RomWriter.BlobPatch> SnapshotPatches() =>
        _patches.Where(kv => _slots[kv.Key].OwnSec < 0)
                .Select(kv => kv.Value).OrderBy(p => p.Off).ToList();

    /// Off-target patches keyed by owner-section offset (ROM-wide mode).
    public Dictionary<int, List<RomWriter.BlobPatch>> SnapshotSectionPatches()
    {
        var d = new Dictionary<int, List<RomWriter.BlobPatch>>();
        foreach (var kv in _patches)
        {
            int own = _slots[kv.Key].OwnSec;
            if (own < 0) continue;
            if (!d.TryGetValue(own, out var list)) d[own] = list = new List<RomWriter.BlobPatch>();
            list.Add(kv.Value);
        }
        foreach (var list in d.Values) list.Sort((a, b) => a.Off.CompareTo(b.Off));
        return d;
    }

    // ================= inventory =================

    sealed class Group
    {
        public long Total;
        public long R, G, B;                       // weighted sums (for the average)
        public readonly Dictionary<int, long> PerSlot = new();
        public Color Rep => Color.FromArgb(
            Clamp255((int)(R / Math.Max(1, Total))),
            Clamp255((int)(G / Math.Max(1, Total))),
            Clamp255((int)(B / Math.Max(1, Total))));
        public string Hex => $"#{Rep.R:X2}{Rep.G:X2}{Rep.B:X2}";
        public int SlotCount => PerSlot.Count;
        static int Clamp255(int v) => v < 0 ? 0 : (v > 255 ? 255 : v);
    }

    sealed class ScanRes
    {
        public readonly long[] Totals = new long[4096];
        public readonly long[] SR = new long[4096], SG = new long[4096], SB = new long[4096];
        public int[][] PerSlot = Array.Empty<int[]>();   // [slotIndex][bucket]
        public int Decoded, Failed;
    }

    readonly List<Group> _groups = new();
    bool _scanStarted, _scanDone;

    // ================= UI =================

    readonly Ui.PaneHeader _hdr = new();
    readonly ToolStripStatusLabel _status = new();
    readonly DataGridView _grid = new();
    readonly TextBox _filter = new();
    readonly PictureBox _pvOrig = new(), _pvNew = new();
    readonly Label _infoOrig = new(), _infoNew = new();
    readonly DarkTrackBar _tTol = new();
    readonly Label _lTol = new();
    readonly CheckBox _chkGray = new();
    readonly TextBox _txtHex = new();
    readonly Panel _swDst = new();
    readonly Button _bPick = new(), _bApply = new(), _bClear = new();
    bool _busy;
    bool _setHex;                                  // guard: programmatic hex text set
    Color? _dstColor;
    Group? _selGroup;
    int _pvGen;
    System.Windows.Forms.Timer? _pvTimer;
    Bitmap? _pvCache;                             // decoded preview-slot bitmap (one at a time)
    int _pvCacheSlot = -1;

    public ThemeColorPanel(List<ImageSwap.Slot> slots)
    {
        _slots = slots;
        Dock = DockStyle.Fill;
        BackColor = Ui.Panel;
        BuildUi();
    }

    // Kick the (slow) inventory scan the first time the module is shown.
    public void StartScanIfNeeded()
    {
        if (_scanStarted) return;
        _scanStarted = true;
        _hdr.Status = "scanning…";
        SetStatus("Scanning all image slots for theme colors — this takes a few seconds…");
        var slots = _slots;
        Task.Run(() =>
        {
            var res = ScanSlots(slots, msg => SetStatus(msg));
            _scan = res;
            lock (this)
            {
                _scanDone = true;
                Monitor.PulseAll(this);
            }
            if (IsHandleCreated && !IsDisposed)
            {
                try { BeginInvoke(PopulateFromScan); } catch { /* closing */ }
            }
        });
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        lock (this)
        {
            if (_scanDone) PopulateFromScan();
        }
    }

    void PopulateFromScan()
    {
        if (_groups.Count > 0 || IsDisposed) return;
        BuildGroups(_scan);
        FillGrid();
        _hdr.Status = $"{_groups.Count:N0} theme color(s), {_slots.Count:N0} slot(s)";
        SetStatus($"Inventory ready: {_groups.Count:N0} theme colors across {_slots.Count:N0} slots — pick one, set a target color, Apply. Nothing is written until you save the ROM.");
        if (_grid.Rows.Count > 0) { _grid.ClearSelection(); _grid.Rows[0].Selected = true; }
    }

    ScanRes _scan = new();

    // ---- the scan itself (background thread) ----
    const int MinBucketTotal = 120;               // px; below this = noise, not a theme color
    const int MergeDist = 26;                     // avg-color distance that merges buckets

    static ScanRes ScanSlots(List<ImageSwap.Slot> slots, Action<string> prog)
    {
        int n = slots.Count;
        var res = new ScanRes();
        res.PerSlot = new int[n][];
        for (int i = 0; i < n; i++) res.PerSlot[i] = new int[4096];
        for (int i = 0; i < n; i++)
        {
            var s = slots[i];
            prog($"scanning slot {s.Idx} ({i + 1}/{n}: {s.Width}x{s.Height} {s.KindName})…");
            Bitmap? bmp = null;
            try
            {
                byte[] img = s.ImageBytes();
                using var ms = new MemoryStream(img);
                using var tmp = Image.FromStream(ms);
                bmp = new Bitmap(tmp.Width, tmp.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp)) g.DrawImage(tmp, 0, 0, tmp.Width, tmp.Height);
                res.Decoded++;
            }
            catch { res.Failed++; bmp?.Dispose(); continue; }

            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var sd = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(sd.Stride), w = bmp.Width, h = bmp.Height;
                var px = new int[w * h];
                if (stride == w * 4) Marshal.Copy(sd.Scan0, px, 0, px.Length);
                else
                {
                    var row = new byte[w * 4];
                    for (int y = 0; y < h; y++)
                    {
                        Marshal.Copy(IntPtr.Add(sd.Scan0, y * stride), row, 0, w * 4);
                        Buffer.BlockCopy(row, 0, px, y * w * 4, w * 4);
                    }
                }
                Accumulate(px, res.Totals, res.SR, res.SG, res.SB, res.PerSlot[i]);
            }
            finally { bmp.UnlockBits(sd); }
            bmp.Dispose();
        }
        return res;
    }

    static void Accumulate(int[] px, long[] totals, long[] sr, long[] sg, long[] sb, int[] col)
    {
        for (int i = 0; i < px.Length; i++)
        {
            int p = px[i];
            if (((p >>> 24) & 0xFF) < 16) continue;    // transparent: RGB is garbage
            int r = (p >>> 16) & 0xFF, g = (p >>> 8) & 0xFF, b = p & 0xFF;
            int idx = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            totals[idx]++; sr[idx] += r; sg[idx] += g; sb[idx] += b;
            col[idx]++;
        }
    }

    // ---- bucket -> merged groups ----
    void BuildGroups(ScanRes res)
    {
        _groups.Clear();
        int n = _slots.Count;
        var candidates = new List<int>();
        for (int bi = 0; bi < 4096; bi++)
            if (res.Totals[bi] >= MinBucketTotal) candidates.Add(bi);
        candidates.Sort((a, b) => res.Totals[b].CompareTo(res.Totals[a]));

        foreach (int bi in candidates)
        {
            int br = (int)(res.SR[bi] / res.Totals[bi]);
            int bg = (int)(res.SG[bi] / res.Totals[bi]);
            int bb = (int)(res.SB[bi] / res.Totals[bi]);
            Group? hit = null; long bestD = (long)MergeDist * MergeDist;
            foreach (var gr in _groups)
            {
                var rp = gr.Rep;
                long d = (long)(rp.R - br) * (rp.R - br) + (long)(rp.G - bg) * (rp.G - bg) + (long)(rp.B - bb) * (rp.B - bb);
                if (d < bestD) { bestD = d; hit = gr; }
            }
            if (hit == null) { hit = new Group(); _groups.Add(hit); }
            hit.Total += res.Totals[bi];
            hit.R += res.SR[bi]; hit.G += res.SG[bi]; hit.B += res.SB[bi];
            var col = res.PerSlot;
            for (int si = 0; si < n && si < col.Length; si++)
            {
                int c = col[si][bi];
                if (c > 0) hit.PerSlot[si] = hit.PerSlot.TryGetValue(si, out var v) ? v + c : c;
            }
        }
        _groups.RemoveAll(g => g.Total < MinBucketTotal);
        _groups.Sort((a, b) => b.Total.CompareTo(a.Total));
        if (_groups.Count > 500) _groups.RemoveRange(500, _groups.Count - 500);
        _scan = res;
    }

    // ================= UI build =================

    void BuildUi()
    {
        _hdr.Accent = Ui.NodeBlue;
        _hdr.Title = "COLORS — theme colors of the UI";
        var hdrWrap = new Panel { Height = 26, Dock = DockStyle.Top, BackColor = Ui.Bar };
        _hdr.Dock = DockStyle.Fill;
        hdrWrap.Controls.Add(_hdr);
        Controls.Add(hdrWrap);

        var status = new StatusStrip { Dock = DockStyle.Bottom, BackColor = Ui.Bar, SizingGrip = false };
        _status.Spring = true;
        status.Items.Add(_status);
        Ui.DarkBar(status);
        Controls.Add(status);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            BackColor = Ui.Bg,
            SplitterWidth = 5,
        };
        split.Panel1.BackColor = Ui.Panel;
        split.Panel2.BackColor = Ui.Panel;
        Controls.Add(split);
        split.BringToFront();

        // Left: filter + color inventory grid
        var fbar = new Panel { Dock = DockStyle.Top, Height = 38, BackColor = Ui.Panel };
        var fl = new Label
        {
            Text = "filter:",
            AutoSize = true,
            ForeColor = Ui.Muted,
            Font = Ui.UIFont,
            Location = new Point(10, 10),
        };
        Ui.DarkText(_filter);
        _filter.BorderStyle = BorderStyle.None; // WrapFrame draws the palette-colored edge
        _filter.SetBounds(58, 6, 240, 26);
        var ff = Ui.WrapFrame(_filter);
        ff.SetBounds(57, 5, 242, 28);
        ff.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        var hint = new Label
        {
            Text = "— hex or slot #",
            AutoSize = true,
            ForeColor = Ui.Dim,
            Font = Ui.UIFont,
            Location = new Point(308, 10),
        };
        fbar.Controls.AddRange(new Control[] { fl, ff, hint });
        _filter.TextChanged += (_, _) => ApplyFilter();
        split.Panel1.Controls.Add(_grid);
        split.Panel1.Controls.Add(fbar);

        Ui.DarkGrid(_grid);
        _grid.Dock = DockStyle.Fill;
        // FullRowSelect: a click anywhere on a row populates SelectedRows (the
        // default CellSelect mode leaves SelectedRows ambiguous for drivers).
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.Columns.Add(Ui.GridCol("", 52));                 // swatch
        var cHex = Ui.GridCol("color", 96);
        _grid.Columns.Add(cHex);
        _grid.Columns.Add(Ui.GridCol("pixels", 110));
        _grid.Columns.Add(Ui.GridCol("slots", 64));
        var cTop = Ui.GridCol("top slots", 170);
        _grid.Columns.Add(cTop);
        var cStatus = Ui.GridCol("status", 170);
        cStatus.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        cStatus.FillWeight = 100;
        _grid.Columns.Add(cStatus);
        _grid.SelectionChanged += (_, _) => SelectGroup();

        // Right: previews + target controls + actions
        var tlp = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 8,
            BackColor = Ui.Panel,
            Padding = new Padding(10, 8, 10, 8),
        };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));   // ORIGINAL header
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 176f));  // original preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));   // original info
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));   // REMAPPED header
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 176f));  // remapped preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 118f));  // target controls
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));   // buttons
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // spacer
        split.Panel2.Controls.Add(tlp);

        var hdrO = new Ui.PaneHeader { Title = "ORIGINAL (top slot of this color)", Accent = Ui.NodeBlue, Dock = DockStyle.Fill };
        var hdrN = new Ui.PaneHeader { Title = "REMAP PREVIEW (live)", Accent = Ui.Accent2, Dock = DockStyle.Fill };
        tlp.Controls.Add(hdrO, 0, 0);
        tlp.Controls.Add(hdrN, 0, 3);

        foreach (var pb in new[] { _pvOrig, _pvNew })
        {
            pb.Dock = DockStyle.Fill;
            pb.SizeMode = PictureBoxSizeMode.Zoom;
            pb.BackColor = Ui.Input;
        }
        tlp.Controls.Add(_pvOrig, 0, 1);
        tlp.Controls.Add(_pvNew, 0, 4);

        foreach (var lb in new[] { _infoOrig, _infoNew })
        {
            lb.Dock = DockStyle.Fill;
            lb.ForeColor = Ui.Muted;
            lb.Font = Ui.UIFont;
            lb.TextAlign = ContentAlignment.TopLeft;
            lb.Text = "";
        }
        tlp.Controls.Add(_infoOrig, 0, 2);
        tlp.Controls.Add(_infoNew, 0, 5);

        // Target controls (row 5): hex box + pick + swatch + tolerance + gray protection
        var tgrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 3,
            BackColor = Ui.Panel,
            Padding = new Padding(0, 2, 0, 0),
        };
        tgrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
        tgrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120f));
        tgrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tgrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64f));
        for (int r = 0; r < 3; r++) tgrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));

        var lDst = new Label { Text = "new color", AutoSize = true, ForeColor = Ui.Muted, Font = Ui.UIFont, Margin = new Padding(3, 8, 0, 0) };
        Ui.DarkText(_txtHex);
        _txtHex.BorderStyle = BorderStyle.None; // WrapFrame draws the palette-colored edge
        _txtHex.Text = "#RRGGBB";
        _txtHex.Font = Ui.MonoFont;
        _txtHex.SetBounds(0, 0, 100, 26);
        _txtHex.Margin = new Padding(3, 4, 6, 0);
        _txtHex.TextChanged += (_, _) => HexTextChanged();
        var fhex = Ui.WrapFrame(_txtHex); // inherits the hex box's flow margin
        fhex.Size = new Size(102, 28);
        _swDst.BackColor = Ui.Input;
        _swDst.Size = new Size(26, 26);
        _swDst.Margin = new Padding(0, 4, 6, 0);
        var fsw = Ui.WrapFrame(_swDst); // inherits the swatch's flow margin
        fsw.Size = new Size(28, 28);
        _bPick.Text = "Pick…";
        _bPick.AutoSize = true;
        _bPick.Margin = new Padding(0, 4, 0, 0);
        _bPick.DarkButton(false);
        _bPick.Click += (_, _) => PickColor();
        var dstFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Ui.Panel, Margin = new Padding(0) };
        dstFlow.Controls.Add(fhex);
        dstFlow.Controls.Add(fsw);
        dstFlow.Controls.Add(_bPick);
        tgrid.Controls.Add(lDst, 0, 0);
        tgrid.Controls.Add(dstFlow, 1, 0);
        tgrid.SetColumnSpan(dstFlow, 3);

        var lTol = new Label { Text = "tolerance", AutoSize = true, ForeColor = Ui.Muted, Font = Ui.UIFont, Margin = new Padding(3, 8, 0, 0) };
        _tTol.Minimum = 8; _tTol.Maximum = 128; _tTol.Value = 48;
        _tTol.Dock = DockStyle.Fill;
        _lTol.AutoSize = false;
        _lTol.Size = new Size(58, 22);
        _lTol.TextAlign = ContentAlignment.MiddleLeft;
        _lTol.ForeColor = Ui.Text;
        _lTol.Font = Ui.MonoFont;
        _lTol.Margin = new Padding(3, 4, 0, 0);
        _lTol.Text = _tTol.Value.ToString();
        _tTol.ValueChanged += (_, _) => { _lTol.Text = _tTol.Value.ToString(); MarkDirty(); };
        tgrid.Controls.Add(lTol, 0, 1);
        tgrid.Controls.Add(_tTol, 1, 1);
        tgrid.SetColumnSpan(_tTol, 2);
        tgrid.Controls.Add(_lTol, 3, 1);

        _chkGray.AutoSize = true;
        _chkGray.Checked = false;
        _chkGray.Text = "protect low-saturation pixels (keeps dark backgrounds stable)";
        _chkGray.ForeColor = Ui.Muted;
        _chkGray.Font = Ui.UIFont;
        _chkGray.Margin = new Padding(3, 6, 0, 0);
        _chkGray.CheckedChanged += (_, _) => MarkDirty();
        tgrid.Controls.Add(_chkGray, 1, 2);
        tgrid.SetColumnSpan(_chkGray, 3);
        tlp.Controls.Add(tgrid, 0, 5);

        var btnFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Ui.Panel };
        _bApply.Text = "Apply Remap";
        _bApply.AutoSize = true;
        _bApply.Margin = new Padding(0, 6, 8, 0);
        _bApply.DarkButton(true);
        _bApply.Click += (_, _) => ApplyRemap();
        _bClear.Text = "Clear This Color";
        _bClear.AutoSize = true;
        _bClear.Margin = new Padding(0, 6, 8, 0);
        _bClear.DarkButton(false);
        _bClear.Click += (_, _) => ClearTheme();
        btnFlow.Controls.Add(_bApply);
        btnFlow.Controls.Add(_bClear);
        tlp.Controls.Add(btnFlow, 0, 6);

        Load += (_, _) =>
        {
            split.SplitterDistance = Math.Max(380, (int)(split.Width * 0.52));
            _pvTimer = new System.Windows.Forms.Timer { Interval = 120 };
            _pvTimer.Tick += (_, _) =>
            {
                _pvTimer!.Stop();
                RecomputePreviewAsync();
            };
        };
    }

    // ================= grid =================

    void FillGrid()
    {
        _grid.Rows.Clear();
        foreach (var g in _groups)
        {
            int r = _grid.Rows.Add("", g.Hex, $"{g.Total:N0} px", g.SlotCount.ToString(), TopSlotsText(g), "");
            var row = _grid.Rows[r];
            row.Tag = g;
            row.Cells[0].Style.BackColor = g.Rep;      // swatch
            row.Cells[1].Style.ForeColor = Ui.Text;
            row.Cells[1].Style.SelectionForeColor = Ui.TextHi;
            row.Cells[2].Style.ForeColor = Ui.Muted;
            row.Cells[3].Style.ForeColor = Ui.Muted;
            row.Cells[4].Style.ForeColor = Ui.Dim;
            row.Cells[5].Style.ForeColor = Ui.Dim;
        }
    }

    string TopSlotsText(Group g)
    {
        var top = g.PerSlot.OrderByDescending(kv => kv.Value).Take(6).Select(kv => kv.Key).ToList();
        string s = string.Join(", ", top);
        if (g.PerSlot.Count > top.Count) s += $" +{g.PerSlot.Count - top.Count}";
        return s;
    }

    void ApplyFilter()
    {
        string f = _filter.Text.Trim();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (f.Length == 0) { row.Visible = true; continue; }
            var g = (Group)row.Tag!;
            bool hit = g.Hex.Contains(f, StringComparison.OrdinalIgnoreCase)
                || row.Cells[4].Value?.ToString()!.Contains(f, StringComparison.OrdinalIgnoreCase) == true;
            row.Visible = hit;
        }
    }

    Group? SelGroup()
    {
        if (_grid.SelectedRows.Count > 0) return _grid.SelectedRows[0].Tag as Group;
        foreach (DataGridViewRow r in _grid.Rows)
            if (r.Visible) { _grid.ClearSelection(); r.Selected = true; return r.Tag as Group; }
        return null;
    }

    // ================= selection / preview =================

    void SelectGroup()
    {
        var g = SelGroup();
        if (g == null) return;
        if (ReferenceEquals(g, _selGroup) && _pvCacheSlot >= 0) { MarkDirty(); return; }
        _selGroup = g;
        _dstColor = g.Rep;
        _setHex = true; _txtHex.Text = g.Hex; _setHex = false;
        _swDst.BackColor = g.Rep;
        _bApply.Text = $"Apply to {g.SlotCount} slot(s)";
        // preview slot = the one with the most pixels of this color
        int topSlot = -1; long best = -1;
        foreach (var kv in g.PerSlot)
            if (kv.Value > best && kv.Key < _slots.Count && _slots[kv.Key].Idx == kv.Key) { best = kv.Value; topSlot = kv.Key; }
        _infoOrig.Text = topSlot >= 0
            ? $"{g.Hex} — {g.Total:N0} px across {g.SlotCount} slot(s); preview: slot {topSlot} ({best:N0} px)"
            : $"{g.Hex} — {g.Total:N0} px across {g.SlotCount} slot(s)";
        _pvCache?.Dispose(); _pvCache = null; _pvCacheSlot = -1;
        if (topSlot >= 0)
        {
            var s = _slots[topSlot];
            _pvCache = DecodeSlot(s);
            _pvCacheSlot = topSlot;
            _pvOrig.Image = _pvCache;
        }
        else _pvOrig.Image = null;
        MarkDirty();
        RefreshStatusColumn();
    }

    static Bitmap? DecodeSlot(ImageSwap.Slot s)
    {
        try
        {
            byte[] img = s.ImageBytes();
            using var ms = new MemoryStream(img);
            using var tmp = Image.FromStream(ms);
            var b = new Bitmap(tmp.Width, tmp.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(b)) g.DrawImage(tmp, 0, 0, tmp.Width, tmp.Height);
            return b;
        }
        catch { return null; }
    }

    void HexTextChanged()
    {
        if (_setHex) return;
        string t = _txtHex.Text.Trim().TrimStart('#');
        if (t.Length == 6 && uint.TryParse(t, System.Globalization.NumberStyles.HexNumber, null, out uint v))
        {
            _dstColor = Color.FromArgb((int)(v >> 16), (int)(v >> 8) & 0xFF, (int)v & 0xFF);
            _swDst.BackColor = _dstColor.Value;
        }
        MarkDirty();
    }

    void PickColor()
    {
        using var dlg = new ColorDialog
        {
            FullOpen = true,
            SolidColorOnly = true,
            Color = _dstColor ?? _selGroup?.Rep ?? Color.Black,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _dstColor = dlg.Color;
        _setHex = true; _txtHex.Text = _dstColor.Value.Hex(); _setHex = false;
        _swDst.BackColor = _dstColor.Value;
        MarkDirty();
    }

    void MarkDirty()
    {
        try { _pvTimer?.Stop(); _pvTimer?.Start(); } catch { /* pre-Load */ }
    }

    async void RecomputePreviewAsync()
    {
        var g = _selGroup;
        if (g == null || _pvCache == null || _dstColor == null) { _pvNew.Image = null; return; }
        if (_busy) return;
        int tol = _tTol.Value;
        bool prot = _chkGray.Checked;
        var src = _pvCache;
        var dst = _dstColor.Value;
        int gen = ++_pvGen;
        try
        {
            var (outBmp, txt) = await Task.Run(() =>
            {
                var b = Remap(src, g.Rep, dst, tol, prot);
                return (Bmp: b, Txt: DescribePlan(_slots[_pvCacheSlot], b, dst, tol));
            });
            if (gen != _pvGen || IsDisposed) { outBmp.Dispose(); return; }
            var old = _pvNew.Image;
            _pvNew.Image = outBmp;
            if (old != null && old != _pvOrig.Image) old.Dispose();
            _infoNew.Text = txt;
            _infoNew.ForeColor = Ui.Muted;
        }
        catch (Exception ex)
        {
            if (gen == _pvGen && !IsDisposed)
            {
                _infoNew.Text = "preview failed: " + ex.Message;
                _infoNew.ForeColor = Ui.NodeRed;
            }
        }
    }

    string DescribePlan(ImageSwap.Slot s, Bitmap outBmp, Color dst, int tol)
    {
        int budget = s.Budget;
        string enc;
        byte[] bytes;
        if (s.Kind == ImageSwap.ImgKind.Png)
        {
            bytes = ColorRecolorPanel.EncodePng(outBmp);
            if (bytes.Length <= budget) enc = $"PNG {bytes.Length:N0} B";
            else { bytes = ColorRecolorPanel.EncodeJpeg(outBmp, 92); enc = $"PNG over budget -> JPEG q92 {bytes.Length:N0} B"; }
        }
        else
        {
            bytes = ColorRecolorPanel.EncodeJpeg(outBmp, 92);
            enc = $"JPEG q92 {bytes.Length:N0} B";
        }
        string fit = bytes.Length <= budget
            ? s.Model switch
            {
                ImageSwap.SlotModel.StoreRecord => $"fits — pad {budget - bytes.Length:N0} B, whole-store re-encode toward stream {s.StreamLen:N0} (FF-gapped if short)",
                ImageSwap.SlotModel.ContainerItem => $"fits — pad {budget - bytes.Length:N0} B, data pinned to {budget:N0} B (item header verbatim)",
                ImageSwap.SlotModel.GalleryRec => $"fits — pad {budget - bytes.Length:N0} B, image pinned to {budget:N0} B (record header verbatim)",
                _ => $"fits — pad {budget - bytes.Length:N0} B, tuned to stream {s.StreamLen:N0} exactly",
            }
            : $"OVERSIZE by {bytes.Length - budget:N0} B — JPEG quality sweep to shrink into the budget";
        return $"{g_Hex(_selGroup)} -> {dst.Hex()} tol {tol} | {enc} | {fit}";
    }

    static string g_Hex(Group? g) => g?.Hex ?? "?";

    // ================= remap math =================

    internal static Bitmap Remap(Bitmap src, Color from, Color to, int tol, bool protectGrays)
    {
        int w = src.Width, h = src.Height;
        var rect = new Rectangle(0, 0, w, h);
        int[] px = ColorRecolorPanel.ReadArgb(src, w, h, rect);

        ColorRecolorPanel.RgbToHsv(from.R, from.G, from.B, out float fh, out float fs, out float fv);
        ColorRecolorPanel.RgbToHsv(to.R, to.G, to.B, out float th, out float ts, out float tv);
        float dh = th - fh, ds = ts - fs, dv = tv - fv;
        long tol2 = (long)tol * tol;

        for (int i = 0; i < px.Length; i++)
        {
            int p = px[i];
            int a = (p >>> 24) & 0xFF;
            int r = (p >>> 16) & 0xFF, g = (p >>> 8) & 0xFF, b = p & 0xFF;
            long dr = r - from.R, dg = g - from.G, db = b - from.B;
            if (dr * dr + dg * dg + db * db > tol2) continue;
            ColorRecolorPanel.RgbToHsv(r, g, b, out float ph, out float ps, out float pv);
            if (protectGrays && ps < 0.25f) continue;
            ph += dh; ph %= 1f; if (ph < 0f) ph += 1f;
            ps = Clamp01(ps + ds);
            pv = Clamp01(pv + dv);
            ColorRecolorPanel.HsvToRgb(ph, ps, pv, out int r2, out int g2, out int b2);
            px[i] = (a << 24) | (r2 << 16) | (g2 << 8) | b2;
        }

        var dstBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = dstBmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(px, 0, data.Scan0, px.Length); }
        finally { dstBmp.UnlockBits(data); }
        return dstBmp;
    }

    static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    // ================= actions =================

    async void ApplyRemap()
    {
        var g = _selGroup;
        if (g == null) { SetStatus("pick a color from the inventory first"); return; }
        if (_busy) return;
        if (_dstColor == null) { SetStatus("set a target color first (hex box or Pick…)"); return; }
        if (_dstColor.Value.ToArgb() == g.Rep.ToArgb())
        { SetStatus($"target equals the source ({g.Hex}) — pick a different color"); return; }

        int tol = _tTol.Value;
        bool prot = _chkGray.Checked;
        var slotIds = g.PerSlot.OrderByDescending(kv => kv.Value).Select(kv => kv.Key)
            .Where(i => i >= 0 && i < _slots.Count && _slots[i].Idx == i).ToList();
        if (slotIds.Count == 0) { SetStatus("this color has no decodable slots"); return; }
        if (slotIds.Count > 80)
        {
            var dr = MessageBox.Show(this,
                $"This color appears in {slotIds.Count} slots.\nEvery slot needs a full LZMA retune (a couple of seconds each; store-record slots re-encode the whole packed store).\n\nContinue?",
                "Theme remap — big scope", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (dr != DialogResult.Yes) return;
        }

        SetBusy(true);
        string dstHex = _dstColor.Value.Hex();
        int ok = 0, fail = 0;
        string firstFail = "";
        for (int i = 0; i < slotIds.Count; i++)
        {
            int idx = slotIds[i];
            var s = _slots[idx];
            SetStatus($"slot {idx}: remapping {g.Hex} -> {dstHex} tol {tol} ({i + 1}/{slotIds.Count})…");
            try
            {
                var so = await Task.Run(() =>
                {
                    var b = DecodeSlot(s);
                    if (b == null) throw new InvalidOperationException("image not decodable (GDI+)");
                    var rb = Remap(b, g.Rep, _dstColor.Value, tol, prot);
                    b.Dispose();
                    int budget = s.Budget;
                    byte[] bytes;
                    if (s.Kind == ImageSwap.ImgKind.Png)
                    {
                        bytes = ColorRecolorPanel.EncodePng(rb);
                        if (bytes.Length > budget) bytes = ColorRecolorPanel.EncodeJpeg(rb, 92);
                    }
                    else bytes = ColorRecolorPanel.EncodeJpeg(rb, 92);
                    rb.Dispose();
                    return ImageSwap.Swap(s, bytes, msg => SetStatus($"slot {idx}: {msg}"));
                });
                _patches[idx] = new RomWriter.BlobPatch
                {
                    Off = so.Off,
                    Data = so.Data,
                    Seq = so.Seq,
                    What = $"slot {idx} theme-remap {g.Hex}->{dstHex} tol{tol}{(prot ? ",gray-prot" : "")} <- {so.Note}",
                };
                ok++;
            }
            catch (Exception ex)
            {
                fail++;
                if (firstFail.Length == 0) firstFail = $"slot {idx}: {ex.Message}";
            }
            UpdateRowStatus(g);
        }
        PatchesChanged?.Invoke();
        SetBusy(false);
        SetStatus(fail == 0
            ? $"remap {g.Hex} -> {dstHex}: {ok} slot(s) patched | save the ROM (Ctrl+R) to write them"
            : $"remap {g.Hex} -> {dstHex}: {ok} patched, {fail} FAILED (first: {firstFail}) | {ok} patch(es) queued — save the ROM to write them");
    }

    void ClearTheme()
    {
        var g = _selGroup;
        if (g == null) return;
        int removed = 0;
        foreach (var idx in g.PerSlot.Keys.ToList())
            if (_patches.Remove(idx)) removed++;
        if (removed > 0)
        {
            PatchesChanged?.Invoke();
            UpdateRowStatus(g);
            SetStatus($"cleared {removed} patch(es) for {g.Hex} ({_patches.Count} queued overall)");
        }
        else SetStatus($"{g.Hex}: no patches queued");
    }

    void UpdateRowStatus(Group g)
    {
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (!ReferenceEquals(row.Tag, g)) continue;
            int n = g.PerSlot.Keys.Count(i => _patches.ContainsKey(i));
            row.Cells[5].Value = n == 0 ? "" : $"{n}/{g.SlotCount} slot(s) patched";
            row.Cells[5].Style.ForeColor = n == 0 ? Ui.Dim : Ui.NodeGreen;
            return;
        }
    }

    void RefreshStatusColumn()
    {
        foreach (DataGridViewRow row in _grid.Rows)
            if (row.Tag is Group g) UpdateRowStatus(g);
    }

    void SetBusy(bool b)
    {
        _busy = b;
        _bApply.Enabled = !b;
        _bClear.Enabled = !b;
        _bPick.Enabled = !b;
        UseWaitCursor = b;
    }

    void SetStatus(string s)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => SetStatus(s)); } catch { /* closing */ }
            return;
        }
        _status.Text = s;
    }
}

static class ColorExt
{
    public static string Hex(this Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}