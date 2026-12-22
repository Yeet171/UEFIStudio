// ColorRecolorPanel.cs — "Recolor" module of the BIOS Customization hub.
// (The "Colors" module proper is ThemeColorPanel — whole-theme color remap;
// this panel is the per-image HSV shift tool.)
//
// HSV recolor of any image slot: decode the slot's pristine image, shift
// H/S/V (optional gray protection), re-encode, then hand the bytes to the SAME
// pinned-length surgery as image swaps (ImageSwap.Swap: pad smaller / quality-
// sweep larger to the exact factory stream length). Nothing moves in the ROM
// image; the result is registered as a RomWriter.BlobPatch like swaps are.
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BiosEditor;

sealed class ColorRecolorPanel : UserControl
{
    readonly List<ImageSwap.Slot> _slots;
    readonly Dictionary<int, RomWriter.BlobPatch> _recolors = new();

    public event Action? PatchesChanged;
    // Target-section recolors only — off-target (ROM-wide mode) patches carry
    // blob offsets in the OWNING section's own blob; SnapshotSectionPatches
    // groups those by owner section instead.
    public List<RomWriter.BlobPatch> SnapshotPatches() =>
        _recolors.Where(kv => _slots[kv.Key].OwnSec < 0)
                 .Select(kv => kv.Value).OrderBy(p => p.Off).ToList();

    /// Off-target recolors keyed by owner-section offset (ROM-wide mode).
    public Dictionary<int, List<RomWriter.BlobPatch>> SnapshotSectionPatches()
    {
        var d = new Dictionary<int, List<RomWriter.BlobPatch>>();
        foreach (var kv in _recolors)
        {
            int own = _slots[kv.Key].OwnSec;
            if (own < 0) continue;
            if (!d.TryGetValue(own, out var list)) d[own] = list = new List<RomWriter.BlobPatch>();
            list.Add(kv.Value);
        }
        foreach (var list in d.Values) list.Sort((a, b) => a.Off.CompareTo(b.Off));
        return d;
    }

    // Per-slot decode cache (source bitmap for the sliders)
    sealed class Src
    {
        public Bitmap? Bmp;
        public ImageSwap.Slot Slot = null!;
    }
    readonly Dictionary<int, Src> _srcs = new();

    // UI
    readonly Ui.PaneHeader _hdr = new();
    readonly DataGridView _grid = new();
    readonly TextBox _filter = new();
    readonly PictureBox _pvOrig = new(), _pvNew = new();
    readonly Label _infoOrig = new(), _infoNew = new();
    readonly ToolStripStatusLabel _status = new();
    readonly DarkTrackBar _tHue = new(), _tSat = new(), _tVal = new();
    readonly Label _lHue = new(), _lSat = new(), _lVal = new();
    readonly CheckBox _chkGray = new();
    readonly Button _bApply = new(), _bReset = new(), _bClear = new();
    readonly Button _bSave = new(), _bClose = new();
    readonly Action _saveRom;
    readonly Action _closeHub;
    bool _busy;
    int _dirtyGen;                        // slider-drag debounce
    int _pvGen;                           // stale async-preview discard counter
    System.Windows.Forms.Timer? _pvTimer;

    public ColorRecolorPanel(List<ImageSwap.Slot> slots, Action saveRom, Action closeHub)
    {
        _slots = slots;
        _saveRom = saveRom;
        _closeHub = closeHub;
        Dock = DockStyle.Fill;
        BackColor = Ui.Panel;
        BuildUi();
        FillGrid();
        _hdr.Status = $"{slots.Count:N0} image slot(s)";
        SetStatus("Pick a slot, move the sliders for a live preview, then Apply Recolor — the ROM write happens on Save (Ctrl+R in the editor).");
        if (_grid.Rows.Count > 0) { _grid.ClearSelection(); _grid.Rows[0].Selected = true; }
    }

    // ================= UI =================

    void BuildUi()
    {
        _hdr.Accent = Ui.NodeWarn;
        _hdr.Title = "RECOLOR — HSV shift of a single image";
        var hdrWrap = new Panel { Height = 26, Dock = DockStyle.Top, BackColor = Ui.Bar };
        _hdr.Dock = DockStyle.Fill;
        hdrWrap.Controls.Add(_hdr);
        Controls.Add(hdrWrap);

        // ---- module action bar (matches the Images module: full-width strip
        // under both panes, recolor actions grouped left, Save ROM…/Close
        // pinned right — they used to live in the hub's nav column, which the
        // 12-20 rework removed). Added BEFORE the StatusStrip so the strip
        // keeps the outermost bottom edge (same-edge docks lay out in reverse
        // add order).
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 52, BackColor = Ui.Bar };
        var barLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Ui.Hair };
        bar.Controls.Add(barLine);
        Mk("Apply Recolor", _bApply, () => ApplyRecolor(), true, 118);
        Mk("Reset Sliders", _bReset, () => ResetSliders(), false, 112);
        Mk("Clear Recolor", _bClear, () => ClearRecolor(), false, 112);
        Mk("Save ROM…", _bSave, () => _saveRom(), false, 106);
        Mk("Close", _bClose, () => _closeHub(), false, 88);
        _bApply.SetBounds(12, 9, 118, 34);
        _bReset.SetBounds(138, 9, 112, 34);
        _bClear.SetBounds(258, 9, 112, 34);
        bar.Controls.AddRange(new Control[] { _bApply, _bReset, _bClear, _bSave, _bClose });
        void LayoutBar()
        {
            int w = bar.ClientSize.Width;
            _bClose.SetBounds(w - 12 - 88, 9, 88, 34);
            _bSave.SetBounds(w - 12 - 88 - 8 - 106, 9, 106, 34);
        }
        bar.SizeChanged += (_, _) => LayoutBar();
        bar.HandleCreated += (_, _) => LayoutBar();
        Controls.Add(bar);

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

        // Left: filter + slot grid (same interaction model as the Images tab)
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
            Text = "— kind / size / blob offset",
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
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.Columns.Add(Ui.GridCol("#", 56));
        _grid.Columns.Add(Ui.GridCol("blob off", 104));
        _grid.Columns.Add(Ui.GridCol("kind", 64));
        _grid.Columns.Add(Ui.GridCol("dims", 100));
        _grid.Columns.Add(Ui.GridCol("budget", 92));
        _grid.Columns.Add(Ui.GridCol("model", 84));
        var cStatus = Ui.GridCol("status", 180);
        cStatus.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        cStatus.FillWeight = 100;
        _grid.Columns.Add(cStatus);
        _grid.SelectionChanged += (_, _) => ShowSlot();

        // Right: previews (stretch) + sliders — actions live in the bottom bar
        var tlp = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            BackColor = Ui.Panel,
            Padding = new Padding(10, 8, 10, 8),
        };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));   // ORIGINAL header
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // original preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));   // original info
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));   // RECOLORED header
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // recolored preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 150f));  // sliders
        split.Panel2.Controls.Add(tlp);

        var hdrO = new Ui.PaneHeader { Title = "ORIGINAL", Accent = Ui.NodeBlue, Dock = DockStyle.Fill };
        var hdrN = new Ui.PaneHeader { Title = "RECOLORED (live preview)", Accent = Ui.Accent2, Dock = DockStyle.Fill };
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

        // Sliders (row 5): hue / saturation / brightness + gray protection
        var sliders = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 4,
            BackColor = Ui.Panel,
            Padding = new Padding(0, 2, 0, 0),
        };
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64f));
        for (int r = 0; r < 4; r++) sliders.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
        AddSliderRow(sliders, 0, "hue", _tHue, _lHue, -180, 180);
        AddSliderRow(sliders, 1, "satur.", _tSat, _lSat, -100, 100);
        AddSliderRow(sliders, 2, "bright", _tVal, _lVal, -100, 100);
        _chkGray.AutoSize = true;
        _chkGray.Checked = true;
        _chkGray.Text = "protect grays (low-saturation pixels stay untouched)";
        _chkGray.ForeColor = Ui.Muted;
        _chkGray.Font = Ui.UIFont;
        _chkGray.Margin = new Padding(3, 6, 0, 0);
        _chkGray.CheckedChanged += (_, _) => MarkDirty();
        sliders.Controls.Add(_chkGray, 1, 3);
        sliders.SetColumnSpan(_chkGray, 2);
        tlp.Controls.Add(sliders, 0, 5);

        void Mk(string text, Button b, Action a, bool primary, int w)
        {
            b.Text = text;
            b.AutoSize = false;
            b.Size = new Size(w, 34);
            b.DarkButton(primary);
            b.Click += (_, _) => a();
        }

        Load += (_, _) =>
        {
            split.SplitterDistance = Math.Max(380, (int)(split.Width * 0.52));
            _pvTimer = new System.Windows.Forms.Timer { Interval = 90 };
            _pvTimer.Tick += (_, _) =>
            {
                _pvTimer!.Stop();
                if (_dirtyGen > 0) { _dirtyGen = 0; RecomputePreviewAsync(); }
            };
        };

        foreach (var t in new[] { _tHue, _tSat, _tVal })
            t.ValueChanged += (_, _) => MarkDirty();
    }

    void AddSliderRow(TableLayoutPanel tlp, int row, string name, DarkTrackBar tb, Label valLbl, int min, int max)
    {
        var l = new Label
        {
            Text = name,
            AutoSize = true,
            ForeColor = Ui.Muted,
            Font = Ui.UIFont,
            Margin = new Padding(3, 8, 0, 0),
        };
        tb.Minimum = min; tb.Maximum = max; tb.Value = 0;
        tb.TickStyle = TickStyle.None;
        tb.Dock = DockStyle.Fill;
        valLbl.AutoSize = false;
        valLbl.Size = new Size(58, 22);
        valLbl.TextAlign = ContentAlignment.MiddleLeft;
        valLbl.ForeColor = Ui.Text;
        valLbl.Font = Ui.MonoFont;
        valLbl.Margin = new Padding(3, 4, 0, 0);
        tlp.Controls.Add(l, 0, row);
        tlp.Controls.Add(tb, 1, row);
        tlp.Controls.Add(valLbl, 2, row);
    }

    // ================= grid =================

    void FillGrid()
    {
        _grid.Rows.Clear();
        foreach (var s in _slots)
        {
            int r = _grid.Rows.Add(
                s.Idx.ToString(),
                $"0x{s.BlobOff:X8}",
                s.KindName,
                $"{s.Width}x{s.Height}",
                s.Budget.ToString("N0"),
                s.ModelName,
                "");
            _grid.Rows[r].Tag = s;
            _grid.Rows[r].Cells[6].Style.ForeColor = Ui.Dim;
        }
    }

    void ApplyFilter()
    {
        string f = _filter.Text.Trim();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (f.Length == 0) { row.Visible = true; continue; }
            var s = (ImageSwap.Slot)row.Tag!;
            bool hit = row.Cells[2].Value?.ToString()!.Contains(f, StringComparison.OrdinalIgnoreCase) == true
                || row.Cells[3].Value?.ToString()!.Contains(f, StringComparison.OrdinalIgnoreCase) == true
                || row.Cells[1].Value?.ToString()!.Contains(f, StringComparison.OrdinalIgnoreCase) == true
                || s.Desc.Contains(f, StringComparison.OrdinalIgnoreCase);
            row.Visible = hit;
        }
    }

    ImageSwap.Slot? SelSlot()
    {
        if (_grid.SelectedRows.Count > 0)
            return _grid.SelectedRows[0].Tag as ImageSwap.Slot;
        if (_grid.Rows.Count > 0)
        {
            foreach (DataGridViewRow r in _grid.Rows)
                if (r.Visible) { _grid.ClearSelection(); r.Selected = true; return r.Tag as ImageSwap.Slot; }
        }
        return null;
    }

    // Hub convenience: jump to the slot the user selected on the Images tab.
    public void SlotTo(int idx)
    {
        foreach (DataGridViewRow r in _grid.Rows)
        {
            if ((r.Tag as ImageSwap.Slot)?.Idx == idx)
            {
                if (!r.Visible) _filter.Text = "";   // TextChanged -> ApplyFilter unhides all
                _grid.ClearSelection();
                r.Selected = true;
                if (r.Index >= 0)
                {
                    // SlotPicked fires from the Images tab while this panel can be on a
                    // hidden tab - a never-shown grid has no display area and the setter
                    // throws InvalidOperationException("No room is available to display
                    // rows"). ShowModule() re-runs SlotTo once the tab is visible.
                    try { _grid.FirstDisplayedScrollingRowIndex = r.Index; }
                    catch (InvalidOperationException) { }
                }
                return;
            }
        }
    }

    // ================= previews / sliders =================

    Src GetSrc(ImageSwap.Slot s)
    {
        if (_srcs.TryGetValue(s.Idx, out var c) && ReferenceEquals(c.Slot, s)) return c;
        c?.Bmp?.Dispose();
        Bitmap? bmp = null;
        try
        {
            byte[] img = s.ImageBytes();
            using var ms = new MemoryStream(img);
            using var tmp = Image.FromStream(ms);
            bmp = new Bitmap(tmp.Width, tmp.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) g.DrawImage(tmp, new Rectangle(0, 0, tmp.Width, tmp.Height));
        }
        catch { bmp?.Dispose(); bmp = null; }
        var nsrc = new Src { Bmp = bmp, Slot = s };
        _srcs[s.Idx] = nsrc;
        return nsrc;
    }

    void ShowSlot()
    {
        var s = SelSlot();
        if (s == null) return;
        _infoOrig.Text = s.Model switch
        {
            ImageSwap.SlotModel.StoreRecord =>
                $"{s.KindName} {s.Width}x{s.Height} — packed-store record id {s.ImgId} @0x{s.RecOff:X}: image {s.PngSize:N0} B pinned, stream {s.StreamLen:N0} B (recolor re-encodes the whole store)",
            ImageSwap.SlotModel.ContainerItem =>
                $"{s.KindName} {s.Width}x{s.Height} — container item @0x{s.ItemOff:X}: data {s.ImgLen:N0} B pinned (item header verbatim)",
            ImageSwap.SlotModel.GalleryRec =>
                $"{s.KindName} {s.Width}x{s.Height} — gallery record @0x{s.BlobOff:X8}: image {s.ImgLen:N0} B pinned (hdr {s.HdrSize} B verbatim)",
            _ =>
                $"{s.KindName} {s.Width}x{s.Height} — content {s.ContentLen:N0} B, stream {s.StreamLen:N0} B, budget {s.Budget:N0} B",
        };

        var src = GetSrc(s);
        _pvOrig.Image = src.Bmp; // shared; disposed only when this slot is re-decoded
        if (src.Bmp == null)
        {
            _pvNew.Image = null;
            _infoNew.Text = "this slot's image cannot be decoded (GDI+) — recolor needs a JPEG/PNG slot";
            _infoNew.ForeColor = Ui.Dim;
            return;
        }
        if (_recolors.TryGetValue(s.Idx, out _))
            SetStatus($"slot {s.Idx} already has a queued recolor — Apply replaces it, Clear removes it");
        MarkDirty();
        RefreshStatusColumn();
    }

    static string FmtSigned(int v) => (v >= 0 ? "+" : "") + v;

    void UpdateSliderLabels()
    {
        _lHue.Text = FmtSigned(_tHue.Value) + "°";
        _lSat.Text = FmtSigned(_tSat.Value);
        _lVal.Text = FmtSigned(_tVal.Value);
    }

    void MarkDirty()
    {
        _dirtyGen++;
        UpdateSliderLabels();
        try { _pvTimer?.Stop(); _pvTimer?.Start(); } catch { /* pre-Load */ }
    }

    void ResetSliders()
    {
        _tHue.Value = 0; _tSat.Value = 0; _tVal.Value = 0;
        MarkDirty();
    }

    // Full recompute (pixel shift + encode + plan text) OFF the UI thread; a
    // generation counter discards results superseded by newer slider moves.
    async void RecomputePreviewAsync()
    {
        var s = SelSlot();
        if (s == null) return;
        var src = GetSrc(s);
        if (src.Bmp == null) return;
        int hue = _tHue.Value, sat = _tSat.Value, val = _tVal.Value;
        bool prot = _chkGray.Checked;
        var srcBmp = src.Bmp;
        int gen = ++_pvGen;
        _infoNew.ForeColor = Ui.Dim;
        try
        {
            var (outBmp, txt) = await Task.Run(() =>
            {
                var b = Recolor(srcBmp, hue, sat, val, prot);
                return (Bmp: b, Txt: DescribePlan(s, b));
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
                _infoNew.Text = "recolor failed: " + ex.Message;
                _infoNew.ForeColor = Ui.NodeRed;
            }
        }
    }

    string DescribePlan(ImageSwap.Slot s, Bitmap outBmp)
    {
        int budget = s.Budget;
        string enc;
        byte[] bytes;
        if (s.Kind == ImageSwap.ImgKind.Png)
        {
            bytes = EncodePng(outBmp);
            if (bytes.Length <= budget) enc = $"PNG {bytes.Length:N0} B";
            else { bytes = EncodeJpeg(outBmp, 92); enc = $"PNG over budget -> JPEG q92 {bytes.Length:N0} B"; }
        }
        else
        {
            bytes = EncodeJpeg(outBmp, 92);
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
            : $"OVERSIZE by {bytes.Length - budget:N0} B — JPEG quality sweep (lossy) to shrink into the budget";
        return $"{enc} | {fit}";
    }

    // ================= HSV math =================

    internal static Bitmap Recolor(Bitmap src, int hueShift, int satShift, int valShift, bool protectGrays)
    {
        int w = src.Width, h = src.Height;
        var rect = new Rectangle(0, 0, w, h);
        // Source is normalized to tightly-strided 32bpp ARGB by GetSrc; read it
        // defensively anyway (stride handling for anything else).
        int[] px = ReadArgb(src, w, h, rect);

        if (hueShift != 0 || satShift != 0 || valShift != 0)
        {
            float hs = hueShift / 360f;
            float ss = satShift / 100f;
            float vs = valShift / 100f;
            for (int i = 0; i < px.Length; i++)
            {
                int p = px[i];
                int a = (p >>> 24) & 0xFF;
                int r = (p >>> 16) & 0xFF;
                int g = (p >>> 8) & 0xFF;
                int b = p & 0xFF;
                RgbToHsv(r, g, b, out float hh, out float sat, out float val);
                if (protectGrays && sat < 0.30f) continue;   // grays stay untouched
                hh = (hh + hs % 1f + 1f) % 1f;
                sat = Clamp01(sat + ss);
                val = Clamp01(val + vs);
                HsvToRgb(hh, sat, val, out int r2, out int g2, out int b2);
                px[i] = (a << 24) | (r2 << 16) | (g2 << 8) | b2;
            }
        }

        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(px, 0, data.Scan0, px.Length); }
        finally { dst.UnlockBits(data); }
        return dst;
    }

    internal static int[] ReadArgb(Bitmap src, int w, int h, Rectangle rect)
    {
        var px = new int[w * h];
        if (src.PixelFormat == PixelFormat.Format32bppArgb || src.PixelFormat == PixelFormat.Format32bppPArgb)
        {
            var sd = src.LockBits(rect, ImageLockMode.ReadOnly, src.PixelFormat);
            try
            {
                int stride = Math.Abs(sd.Stride);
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
            }
            finally { src.UnlockBits(sd); }
            return px;
        }
        // Any other pixel format: normalize through GDI+ first.
        using var tmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(tmp)) g.DrawImage(src, new Rectangle(0, 0, w, h));
        var td = tmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(td.Scan0, px, 0, px.Length); }
        finally { tmp.UnlockBits(td); }
        return px;
    }

    static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    internal static void RgbToHsv(int r8, int g8, int b8, out float h, out float s, out float v)
    {
        float r = r8 / 255f, g = g8 / 255f, b = b8 / 255f;
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        v = max;
        float d = max - min;
        s = max <= 0f ? 0f : d / max;
        if (d <= 0f) { h = 0f; return; }
        if (max == r) h = (g - b) / d % 6f;
        else if (max == g) h = (b - r) / d + 2f;
        else h = (r - g) / d + 4f;
        h /= 6f;
        if (h < 0f) h += 1f;
    }

    internal static void HsvToRgb(float h, float s, float v, out int r8, out int g8, out int b8)
    {
        if (s <= 0f)
        {
            r8 = g8 = b8 = (int)Math.Round(v * 255f);
            return;
        }
        float hh = h * 6f;
        int i = (int)Math.Floor(hh);
        float f = hh - i;
        float p = v * (1 - s);
        float q = v * (1 - s * f);
        float t = v * (1 - s * (1 - f));
        float r, g, b;
        switch (((i % 6) + 6) % 6)
        {
            case 0: r = v; g = t; b = p; break;
            case 1: r = q; g = v; b = p; break;
            case 2: r = p; g = v; b = t; break;
            case 3: r = p; g = q; b = v; break;
            case 4: r = t; g = p; b = v; break;
            default: r = v; g = p; b = q; break;
        }
        r8 = (int)Math.Round(r * 255f);
        g8 = (int)Math.Round(g * 255f);
        b8 = (int)Math.Round(b * 255f);
    }

    internal static byte[] EncodePng(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    internal static byte[] EncodeJpeg(Bitmap bmp, long q)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var ms = new MemoryStream();
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, q);
        bmp.Save(ms, codec, ep);
        return ms.ToArray();
    }

    // ================= actions =================

    async void ApplyRecolor()
    {
        var s = SelSlot();
        if (s == null) return;
        var src = GetSrc(s);
        if (src.Bmp == null) { SetStatus($"slot {s.Idx}: not a decodable image — nothing to recolor"); return; }
        if (_busy) return;
        int hue = _tHue.Value, sat = _tSat.Value, val = _tVal.Value;
        bool prot = _chkGray.Checked;
        if (hue == 0 && sat == 0 && val == 0)
        {
            SetStatus("all sliders are zero — move one, or this recolor would be a no-op");
            return;
        }
        SetBusy(true);
        int rowIdx = s.Idx; // rows were added in Idx order; verified defensively below
        if (rowIdx < _grid.Rows.Count && (_grid.Rows[rowIdx].Tag as ImageSwap.Slot)?.Idx == s.Idx)
        {
            _grid.Rows[rowIdx].Cells[6].Value = "working…";
            _grid.Rows[rowIdx].Cells[6].Style.ForeColor = Ui.Accent2;
        }
        SetStatus($"slot {s.Idx}: recoloring {s.Width}x{s.Height}…");
        try
        {
            var srcBmp = src.Bmp;
            var result = await Task.Run(() =>
            {
                var b = Recolor(srcBmp, hue, sat, val, prot);
                int budget = s.Budget;
                byte[] bytes;
                if (s.Kind == ImageSwap.ImgKind.Png)
                {
                    bytes = EncodePng(b);
                    if (bytes.Length > budget) bytes = EncodeJpeg(b, 92);
                }
                else bytes = EncodeJpeg(b, 92);
                var so = ImageSwap.Swap(s, bytes, msg => SetStatus($"slot {s.Idx}: {msg}"));
                return (So: so, Bmp: b);
            });
            string desc = $"H{FmtSigned(hue)}° S{FmtSigned(sat)} V{FmtSigned(val)}{(prot ? ", gray-prot" : "")}";
            var patch = new RomWriter.BlobPatch
            {
                Off = result.So.Off,
                Data = result.So.Data,
                Seq = result.So.Seq,
                What = $"slot {s.Idx} recolored ({desc}) <- {result.So.Note}"
            };
            _recolors[s.Idx] = patch;
            PatchesChanged?.Invoke();
            if (rowIdx < _grid.Rows.Count)
            {
                _grid.Rows[rowIdx].Cells[6].Value = result.So.GapFallback ? "recolor (stream short — gap)" : "recolor — pending ROM save";
                _grid.Rows[rowIdx].Cells[6].Style.ForeColor = result.So.GapFallback ? Ui.NodeWarn : Ui.NodeGreen;
            }
            SetStatus($"slot {s.Idx}: {desc} — {result.So.Note} | {result.So.Encodes} encode(s) | patch queued @0x{result.So.Off:X8} — save the ROM (Ctrl+R) to write it");
        }
        catch (Exception ex)
        {
            if (rowIdx < _grid.Rows.Count)
            {
                _grid.Rows[rowIdx].Cells[6].Value = "FAILED";
                _grid.Rows[rowIdx].Cells[6].Style.ForeColor = Ui.NodeRed;
            }
            SetStatus($"slot {s.Idx}: recolor FAILED — {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    void ClearRecolor()
    {
        var s = SelSlot();
        if (s == null) return;
        if (_recolors.Remove(s.Idx))
        {
            PatchesChanged?.Invoke();
            RefreshStatusColumn();
            SetStatus($"slot {s.Idx}: recolor cleared ({_recolors.Count} recolor(s) still queued)");
        }
        else SetStatus($"slot {s.Idx}: no recolor is queued there");
    }

    void RefreshStatusColumn()
    {
        foreach (DataGridViewRow row in _grid.Rows)
        {
            var s = row.Tag as ImageSwap.Slot;
            if (s == null) continue;
            var cell = row.Cells[6];
            if (_recolors.ContainsKey(s.Idx))
            {
                cell.Value = "recolor — pending ROM save";
                cell.Style.ForeColor = Ui.NodeGreen;
            }
            else if (Convert.ToString(cell.Value) == "working…" || Convert.ToString(cell.Value) == "FAILED"
                || Convert.ToString(cell.Value)?.StartsWith("recolor (stream short") == true)
            {
                // keep transient statuses written by ApplyRecolor
            }
            else
            {
                cell.Value = "";
                cell.Style.ForeColor = Ui.Dim;
            }
        }
    }

    void SetBusy(bool b)
    {
        _busy = b;
        _bApply.Enabled = !b;
        _bReset.Enabled = !b;
        _bClear.Enabled = !b;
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