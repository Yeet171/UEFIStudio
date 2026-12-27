using System.Buffers.Binary;
// "Recolor" module of the BIOS Customization hub: HSV shift of one image slot, re-encoded in the slot's
// format and queued through the hub's ImageQueue.
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BiosEditor;

sealed class ColorRecolorPanel : UserControl
{
    readonly List<ImageSwap.Slot> _slots;
    readonly ImageQueue _queue;                        // shared with the Images tab

    // The picture the sliders work on: the slot's current image, or the one its queued recolor
    // started from.
    sealed class Src
    {
        public ImageSwap.Slot Slot = null!;
        public byte[] Data = Array.Empty<byte>();
        public Bitmap? Shown;                          // on screen, UI thread only
        public Bitmap? Bmp;                            // read by the background work, under lock
    }
    Src? _src;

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
    int _dirtyGen;                        // slider-drag debounce
    int _pvGen;                           // stale async-preview discard counter
    System.Windows.Forms.Timer? _pvTimer;

    public ColorRecolorPanel(List<ImageSwap.Slot> slots, ImageQueue queue, Action saveRom, Action closeHub)
    {
        _slots = slots;
        _queue = queue;
        _saveRom = saveRom;
        _closeHub = closeHub;
        Dock = DockStyle.Fill;
        BackColor = Ui.Panel;
        BuildUi();
        ImageQueue.FillGrid(_grid, _slots, withStream: false);
        _hdr.Status = $"{slots.Count:N0} image slot(s)";
        SetStatus("Pick a slot, move the sliders for a live preview, then Apply Recolor — the ROM write happens on Save (Ctrl+R in the editor).");
        if (_grid.Rows.Count > 0) { _grid.ClearSelection(); _grid.Rows[0].Selected = true; }
        _queue.SlotChanged += SlotChanged;
        _queue.Changed += QueueChanged;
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

        // ---- action bar (added before the StatusStrip so the strip keeps the bottom edge) ----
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
        _status.TextAlign = ContentAlignment.MiddleLeft;   // a long line loses its end, not both ends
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
            Text = "— kind / size / offset",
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
        _grid.SelectionChanged += (_, _) => ShowSlot();

        // Right: previews (stretch) + sliders — actions live in the bottom bar
        var tlp = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 7,
            BackColor = Ui.Panel,
            Padding = new Padding(10, 8, 10, 8),
        };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));   // ORIGINAL header
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // original preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));   // original info
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));   // RECOLORED header
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // recolored preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));   // recolored info
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 138f));  // sliders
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

        // Sliders (row 6): hue / saturation / brightness + gray protection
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
        tlp.Controls.Add(sliders, 0, 6);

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

    void ApplyFilter() => ImageQueue.Filter(_grid, _filter.Text);

    ImageSwap.Slot? SelSlot()
    {
        if (_grid.SelectedRows.Count > 0 && _grid.SelectedRows[0].Visible)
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
                    // The setter throws while the grid is on a never-shown tab; ShowModule() runs
                    // SlotTo again once it is visible.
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
        if (_src != null && ReferenceEquals(_src.Slot, s)) return _src;
        DropSrc();
        _src = new Src { Slot = s };
        try
        {
            _src.Data = _queue.For(s) is { Recolor: true, Base: { } start } ? start : s.ImageBytes();
            using var ms = new MemoryStream(_src.Data);
            using var tmp = new Bitmap(ms);
            var bmp = Recolor(tmp, 0, 0, 0, false);     // exact copy: drawing would round see-through pixels
            _src.Shown = new Bitmap(bmp);
            _src.Bmp = bmp;
        }
        catch { /* not decodable: Bmp stays null */ }
        return _src;
    }

    void DropSrc()
    {
        if (_src == null) return;
        _pvOrig.Image = null;
        _src.Shown?.Dispose();      // Bmp may still be in use by a background preview
        _src = null;
    }

    void SlotChanged(ImageSwap.Slot s)
    {
        if (_src != null && ReferenceEquals(_src.Slot, s)) DropSrc();
    }

    void QueueChanged()
    {
        if (IsDisposed) return;
        _queue.RefreshStatus(_grid);
        SetBusy(_queue.Busy);
        if (_queue.Busy) return;
        if (_src is { Bmp: null }) DropSrc();   // may have been read in the middle of a swap
        if (_src == null) ShowSlot();
    }

    void ShowSlot()
    {
        var s = SelSlot();
        if (s == null)
        {
            _pvGen++;
            _pvOrig.Image = _pvNew.Image = null;
            _infoOrig.Text = _infoNew.Text = "";
            return;
        }
        _pvGen++;                               // a preview of the previous slot is stale now
        _infoOrig.Text = ImageQueue.Describe(s);

        var src = GetSrc(s);
        _pvOrig.Image = src.Shown;
        if (src.Bmp == null)
        {
            _pvNew.Image = null;
            _infoNew.Text = "this slot's image cannot be decoded, so it cannot be recolored";
            _infoNew.ForeColor = Ui.Dim;
            return;
        }
        MarkDirty();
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
        var data = src.Data;
        int gen = ++_pvGen;
        _infoNew.ForeColor = Ui.Dim;
        try
        {
            var (outBmp, txt) = await Task.Run(() =>
            {
                Bitmap b;
                lock (srcBmp) b = Recolor(srcBmp, hue, sat, val, prot);
                bool moved = hue != 0 || sat != 0 || val != 0, same;
                lock (srcBmp) same = SamePixels(srcBmp, b);
                if (same) return (Bmp: b, Txt: moved && prot ? "no change: only grays, which are protected" : "no change");
                var (enc, note) = RecolorPalette(data, hue, sat, val, prot) is { } pal ? (pal, "") : EncodeFor(s, b);
                var kind = ImageSwap.DetectKind(enc, 0);
                return (Bmp: b, Txt: note.Length > 0 ? $"{kind} {enc.Length:N0} B | {note}"
                    : $"{kind} {enc.Length:N0} B | {ImageQueue.Plan(s, kind, enc.Length)}");
            });
            if (gen != _pvGen || IsDisposed) { outBmp.Dispose(); return; }
            var old = _pvNew.Image;
            _pvNew.Image = outBmp;
            old?.Dispose();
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

    // The recolored picture in the slot's own format where that fits. A PNG with transparency that is
    // still too big gets its colors rounded, since JPEG would turn the transparent parts black; JPEG
    // is the last resort. Note tells the user about any such loss.
    static (byte[] Data, string Note) EncodeFor(ImageSwap.Slot s, Bitmap bmp)
    {
        byte[]? own = s.Kind switch
        {
            ImageSwap.ImgKind.Png or ImageSwap.ImgKind.Dib => EncodePng(bmp),
            ImageSwap.ImgKind.Bmp => ImageSwap.EncodeBmp(bmp, s.BmpBits),
            _ => null,
        };
        string lost = "";
        if (s.Kind == ImageSwap.ImgKind.Png && own!.Length > s.Budget)
        {
            byte[] tight = EncodePngTight(bmp, 8, out bool alpha);
            if (tight.Length < own.Length) own = tight;
            if (own.Length > s.Budget && alpha && !ImageSwap.ConvertsToSlotFormat(s, ImageSwap.ImgKind.Jpeg))
            {
                for (int bits = 7; bits >= 4; bits--)
                {
                    byte[] less = EncodePngTight(bmp, bits, out _);
                    if (less.Length <= s.Budget) return (less, $"colors rounded to {bits} bits to fit");
                }
                lost = "no PNG fits: becomes a JPEG, transparent parts turn black";
            }
        }
        bool keep = own != null && (own.Length <= s.Budget || s.Kind == ImageSwap.ImgKind.Dib
            || ImageSwap.ConvertsToSlotFormat(s, ImageSwap.ImgKind.Jpeg));
        return keep ? (own!, "") : (EncodeJpeg(bmp, 92), lost);
    }

    // ================= HSV math =================

    static int ShiftColor(int p, float hs, float ss, float vs, bool protectGrays)
    {
        RgbToHsv((p >>> 16) & 0xFF, (p >>> 8) & 0xFF, p & 0xFF, out float hh, out float sat, out float val);
        if (protectGrays && sat < 0.30f) return p;   // grays stay untouched
        hh = (hh + hs % 1f + 1f) % 1f;
        sat = Clamp01(sat + ss);
        val = Clamp01(val + vs);
        HsvToRgb(hh, sat, val, out int r2, out int g2, out int b2);
        return (p & unchecked((int)0xFF000000)) | (r2 << 16) | (g2 << 8) | b2;
    }

    // A palette image (BMP up to 8 bpp, indexed PNG) is recolored in its color table alone: format
    // and size stay exactly as they were. Null when the image has no palette.
    internal static byte[]? RecolorPalette(byte[] img, int hueShift, int satShift, int valShift, bool protectGrays)
    {
        float hs = hueShift / 360f, ss = satShift / 100f, vs = valShift / 100f;
        var kind = ImageSwap.DetectKind(img, 0);
        if (kind == ImageSwap.ImgKind.Bmp && img.Length > 54)
        {
            int bits = BitConverter.ToUInt16(img, 28);
            long at = 14L + BitConverter.ToUInt32(img, 14), pixels = BitConverter.ToUInt32(img, 10);
            if (bits is not (1 or 4 or 8) || at < 54 || pixels > img.Length) return null;
            uint used = BitConverter.ToUInt32(img, 46);
            long n = used is 0 or > 256 ? 1L << bits : used;
            n = Math.Min(n, (pixels - at) / 4);
            if (n <= 0) return null;
            var res = (byte[])img.Clone();
            for (int o = (int)at; n > 0; n--, o += 4)
            {
                int c = ShiftColor(res[o + 2] << 16 | res[o + 1] << 8 | res[o], hs, ss, vs, protectGrays);
                (res[o + 2], res[o + 1], res[o]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c);
            }
            return res;
        }
        if (kind == ImageSwap.ImgKind.Png && img.Length > 33 && img[25] == 3)
        {
            for (long o = 8; o + 12 <= img.Length;)
            {
                long len = BinaryPrimitives.ReadUInt32BigEndian(img.AsSpan((int)o));
                if (o + 12 + len > img.Length) return null;
                if (img.AsSpan((int)o + 4, 4).SequenceEqual("PLTE"u8))
                {
                    var res = (byte[])img.Clone();
                    int d = (int)o + 8;
                    for (int i = d; i + 3 <= d + len; i += 3)
                    {
                        int c = ShiftColor(res[i] << 16 | res[i + 1] << 8 | res[i + 2], hs, ss, vs, protectGrays);
                        (res[i], res[i + 1], res[i + 2]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c);
                    }
                    BinaryPrimitives.WriteUInt32BigEndian(res.AsSpan(d + (int)len), Crc32(res.AsSpan((int)o + 4, (int)len + 4)));
                    return res;
                }
                o += 12 + len;
            }
        }
        return null;
    }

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
            for (int i = 0; i < px.Length; i++) px[i] = ShiftColor(px[i], hs, ss, vs, protectGrays);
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

    // GDI+ compresses PNG poorly: try every filter and the per-row choice at the highest level, keep
    // the smallest. Fully transparent pixels lose their unseen color; below 8 bits colors are rounded.
    internal static byte[] EncodePngTight(Bitmap bmp, int bits, out bool alpha)
    {
        int w = bmp.Width, h = bmp.Height;
        int[] px = ReadArgb(bmp, w, h, new Rectangle(0, 0, w, h));
        alpha = px.Any(p => (p >>> 24) != 255);
        int bpp = alpha ? 4 : 3, stride = w * bpp;
        var tone = new byte[256];
        int max = (1 << bits) - 1;
        for (int i = 0; i < 256; i++) tone[i] = (byte)(((i * max + 127) / 255 * 255 + max / 2) / max);
        var raw = new byte[stride * h];
        for (int i = 0, o = 0; i < px.Length; i++, o += bpp)
        {
            int p = px[i] >>> 24 == 0 ? 0 : px[i];
            (raw[o], raw[o + 1], raw[o + 2]) = (tone[(p >> 16) & 0xFF], tone[(p >> 8) & 0xFF], tone[p & 0xFF]);
            if (alpha) raw[o + 3] = (byte)(p >>> 24);
        }
        var tries = new byte[6][];      // none, left, up, average, Paeth, best filter of each row
        for (int f = 0; f < 6; f++) tries[f] = new byte[(stride + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * (stride + 1), pick = 0;
            long least = long.MaxValue;
            for (int f = 0; f < 5; f++)
            {
                var buf = tries[f];
                long sum = 0;
                buf[row] = (byte)f;
                for (int x = 0; x < stride; x++)
                {
                    int at = y * stride + x;
                    int l = x >= bpp ? raw[at - bpp] : 0, u = y > 0 ? raw[at - stride] : 0;
                    int c = x >= bpp && y > 0 ? raw[at - stride - bpp] : 0;
                    int guess = f switch { 0 => 0, 1 => l, 2 => u, 3 => (l + u) / 2, _ => Paeth(l, u, c) };
                    byte d = (byte)(raw[at] - guess);
                    buf[row + 1 + x] = d;
                    sum += Math.Min(d, 256 - d);
                }
                if (sum < least) (least, pick) = (sum, f);
            }
            Array.Copy(tries[pick], row, tries[5], row, stride + 1);
        }
        var packed = new byte[6][];
        System.Threading.Tasks.Parallel.For(0, 6, f =>
        {
            using var z = new MemoryStream();
            using (var c = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.SmallestSize, true)) c.Write(tries[f]);
            packed[f] = z.ToArray();
        });
        byte[] best = packed.MinBy(z => z.Length)!;
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8;
        ihdr[9] = (byte)(bpp == 4 ? 6 : 2);
        Chunk("IHDR"u8, ihdr);
        Chunk("IDAT"u8, best);
        Chunk("IEND"u8, []);
        return ms.ToArray();

        void Chunk(ReadOnlySpan<byte> type, byte[] body)
        {
            var c = new byte[body.Length + 12];
            BinaryPrimitives.WriteInt32BigEndian(c, body.Length);
            type.CopyTo(c.AsSpan(4));
            body.CopyTo(c, 8);
            BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(body.Length + 8), Crc32(c.AsSpan(4, body.Length + 4)));
            ms.Write(c);
        }
    }

    static int Paeth(int l, int u, int c)
    {
        int p = l + u - c, a = Math.Abs(p - l), b = Math.Abs(p - u), d = Math.Abs(p - c);
        return a <= b && a <= d ? l : b <= d ? u : c;
    }

    static uint Crc32(ReadOnlySpan<byte> d)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in d)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }

    static bool SamePixels(Bitmap a, Bitmap b)
    {
        var rect = new Rectangle(0, 0, a.Width, a.Height);
        return ReadArgb(a, a.Width, a.Height, rect).AsSpan().SequenceEqual(ReadArgb(b, a.Width, a.Height, rect));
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
        if (_queue.Busy) return;
        int hue = _tHue.Value, sat = _tSat.Value, val = _tVal.Value;
        bool prot = _chkGray.Checked;
        if (hue == 0 && sat == 0 && val == 0)
        {
            SetStatus("all sliders are zero — move one, or this recolor would be a no-op");
            return;
        }
        string desc = $"H{FmtSigned(hue)}° S{FmtSigned(sat)} V{FmtSigned(val)}{(prot ? ", gray-prot" : "")}";
        try
        {
            var srcBmp = src.Bmp;
            bool same = await Task.Run(() =>
            {
                lock (srcBmp) { using var b = Recolor(srcBmp, hue, sat, val, prot); return SamePixels(srcBmp, b); }
            });
            if (same)
            {
                SetStatus($"slot {s.Idx}: nothing would change{(prot ? "; its colors are grays, which are protected" : "")}");
                return;
            }
            if (IsDisposed || _queue.Busy) return;
            SetStatus($"slot {s.Idx}: recoloring {s.Width}x{s.Height}…");
            string note = "";
            var so = await _queue.ApplyAsync(s, () =>
            {
                byte[]? own = RecolorPalette(src.Data, hue, sat, val, prot);
                if (own != null) return own;
                Bitmap b;
                lock (srcBmp) b = Recolor(srcBmp, hue, sat, val, prot);
                using (b) (own, note) = EncodeFor(s, b);
                return own;
            }, true, $"recolored ({desc})", src.Data, msg => SetStatus($"slot {s.Idx}: {msg}"));
            SetStatus($"slot {s.Idx}: {desc}{(note.Length > 0 ? $" ({note})" : "")} — {so.Note} | {so.Encodes} encode(s) | queued — save the ROM (Ctrl+R) to write it");
        }
        catch (Exception ex) { SetStatus($"slot {s.Idx}: recolor FAILED — {ex.Message}"); }
    }

    async void ClearRecolor()
    {
        var s = SelSlot();
        if (s == null || _queue.Busy) return;
        if (_queue.For(s) is not { Recolor: true }) { SetStatus($"slot {s.Idx}: no recolor is queued there"); return; }
        try
        {
            await _queue.ClearAsync(s);
            SetStatus($"slot {s.Idx}: original image restored ({_queue.Count} edit(s) still queued)");
        }
        catch (Exception ex) { SetStatus($"slot {s.Idx}: clear FAILED — {ex.Message}"); }
    }

    void SetBusy(bool b)
    {
        _grid.Enabled = _filter.Enabled = !b;   // the swap rewrites data that selecting a row reads
        _bSave.Enabled = _bClose.Enabled = !b;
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