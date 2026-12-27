// The Customize window's content: lists the image slots and edits the selected one through the shared
// ImageQueue. The user loads a replacement, moves the recolor sliders, or both; NEW IMAGE shows the
// result and Apply queues it.
using System.Drawing;
using System.IO;

namespace BiosEditor;

sealed class ImageSwapForm : Form
{
    readonly string _srcDesc;
    readonly Action _saveRom;                          // the editor's SaveRom()
    readonly List<ImageSwap.Slot> _slots;
    Control? _embedHost;                               // set by CustomizeForm.EmbedIn -> Close() closes the hub

    readonly ImageQueue _queue;

    // The image the user loaded for a slot
    sealed class Cand
    {
        public byte[] Data = Array.Empty<byte>();
        public string Path = "";
        public Image? Img;
        public bool Queued;                            // the queue has taken it over
    }
    readonly Dictionary<int, Cand> _cands = new();

    // The picture the sliders work on
    sealed class Src
    {
        public ImageSwap.Slot Slot = null!;
        public byte[] Data = Array.Empty<byte>();
        public Bitmap? Bmp;                            // read by the background work, under lock
    }
    Src? _src;
    readonly Dictionary<ImageSwap.Slot, ColorRecolorPanel.Shift> _shifts = new();   // sliders of queued recolors
    ImageSwap.Slot? _shown;                            // slot the sliders were last set for
    Image? _made;                                      // preview made here, as opposed to a Cand's picture
    int _pvGen;                                        // a preview with an older number is stale
    readonly System.Windows.Forms.Timer _pvTimer = new() { Interval = 90 };   // waits for a slider to rest

    // UI
    readonly Ui.PaneHeader _hdr = new();
    readonly DataGridView _grid = new();
    readonly TextBox _filter = new();
    readonly Ui.PreviewBox _pvOrig = new(), _pvNew = new();
    readonly Label _infoOrig = new(), _infoNew = new();
    readonly ColorRecolorPanel _sliders = new();
    readonly ImageThumbs _thumbs;
    readonly ToolStripStatusLabel _status = new();
    readonly Button _bLoad = new(), _bApply = new(), _bClear = new(), _bSave = new(), _bClose = new();

    public ImageSwapForm(List<ImageSwap.Slot> slots, string srcDesc, ImageQueue queue, Action saveRom)
    {
        _slots = slots; _srcDesc = srcDesc; _queue = queue; _saveRom = saveRom;
        Text = $"Images — {srcDesc}";
        ClientSize = new Size(1280, 800);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        Ui.DarkForm(this);
        MinimumSize = new Size(980, 620);

        BuildUi();
        ImageQueue.FillGrid(_grid, _slots);
        _thumbs = new ImageThumbs(_grid, queue);
        int nsec = _slots.Select(x => x.OwnSec).Distinct().Count();
        _hdr.Status = $"{_slots.Count:N0} image slot(s) in {nsec} section(s)";
        SetStatus(_slots.Count == 0 ? "No images found in this ROM."
            : $"{_slots.Count:N0} image slots. Select one, load your image or move the recolor sliders, then Apply. Save ROM writes the changes.");
        _queue.SlotChanged += s => { if (ReferenceEquals(_src?.Slot, s)) _src = null; };
        _queue.Changed += QueueChanged;
        _sliders.Changed += () => { _pvTimer.Stop(); _pvTimer.Start(); };
        _pvTimer.Tick += (_, _) => { _pvTimer.Stop(); if (!_queue.Busy) ShowNew(); };
        SelectFirstRow();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _pvTimer.Dispose(); _thumbs.Dispose(); }
        base.Dispose(disposing);
    }

    // Hosted inside the Customize hub: shed the window chrome and route Close()
    // to the hub (the form's own Close button / Escape must close the whole hub).
    public void EmbedIn(Control host)
    {
        _embedHost = host;
        TopLevel = false;
        FormBorderStyle = FormBorderStyle.None;
        // Dock=Fill is REQUIRED: a TopLevel=false form otherwise keeps its constructor size.
        Dock = DockStyle.Fill;
        host.Controls.Add(this);
        Show();
    }

    void CloseSelf()
    {
        if (_embedHost != null) _embedHost.FindForm()?.Close();
        else Close();
    }

    // ================= UI construction =================

    void BuildUi()
    {
        _hdr.Accent = Ui.NodeCyan;
        _hdr.Title = "IMAGES";
        var hdrWrap = new Panel { Height = 26, Dock = DockStyle.Top, BackColor = Ui.Bar };
        _hdr.Dock = DockStyle.Fill;
        hdrWrap.Controls.Add(_hdr);
        Controls.Add(hdrWrap);

        // ---- action bar under both panes (added before the StatusStrip so the strip keeps the bottom
        // edge) ----
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 52, BackColor = Ui.Bar };
        var barLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Ui.Hair };
        bar.Controls.Add(barLine);
        Mk("Load Image…", _bLoad, () => LoadImageForSel(), false, 112);
        Mk("Apply", _bApply, () => Apply(), true, 106);
        Mk("Undo Edit", _bClear, () => UndoEdit(), false, 106);
        Mk("Save ROM…", _bSave, () => _saveRom(), false, 106);
        Mk("Close", _bClose, () => CloseSelf(), false, 88);
        _bLoad.SetBounds(12, 9, 112, 34);
        _bApply.SetBounds(132, 9, 106, 34);
        _bClear.SetBounds(246, 9, 106, 34);
        bar.Controls.AddRange(new Control[] { _bLoad, _bApply, _bClear, _bSave, _bClose });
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

        // Left: filter bar + slot grid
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
        _filter.SetBounds(58, 6, 300, 26);
        var ff = Ui.WrapFrame(_filter);
        ff.SetBounds(57, 5, 302, 28);
        ff.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        var hint = new Label
        {
            Text = "— by kind (jpeg/png), size (1920x1080) or offset (0x1DD9A78)",
            AutoSize = true,
            ForeColor = Ui.Dim,
            Font = Ui.UIFont,
            Location = new Point(368, 10),
        };
        fbar.Controls.AddRange(new Control[] { fl, ff, hint });
        _filter.TextChanged += (_, _) => ApplyFilter();
        split.Panel1.Controls.Add(_grid);
        split.Panel1.Controls.Add(fbar);

        Ui.DarkGrid(_grid);
        // Needed so a click on any cell fills SelectedRows; otherwise SelSlot falls back to the first
        // row.
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.Dock = DockStyle.Fill;
        _grid.SelectionChanged += (_, _) => ShowSlot();
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) LoadImageForSel(); };

        // Right: previews — both stretch to fill the pane (Percent rows); the
        // action buttons live in the module bottom bar, not in this column.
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
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // original preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));    // original info
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));    // NEW header
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // new preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));    // new info
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));    // RECOLOR header
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, ColorRecolorPanel.FixedHeight));
        split.Panel2.Controls.Add(tlp);

        var hdrO = new Ui.PaneHeader { Title = "ORIGINAL", Accent = Ui.NodeBlue, Dock = DockStyle.Fill };
        var hdrN = new Ui.PaneHeader { Title = "NEW IMAGE", Accent = Ui.Accent2, Dock = DockStyle.Fill };
        tlp.Controls.Add(hdrO, 0, 0);
        tlp.Controls.Add(hdrN, 0, 3);
        tlp.Controls.Add(new Ui.PaneHeader { Title = "RECOLOR", Accent = Ui.NodeWarn, Dock = DockStyle.Fill }, 0, 6);
        _sliders.Dock = DockStyle.Fill;
        _sliders.Margin = new Padding(0);
        tlp.Controls.Add(_sliders, 0, 7);

        foreach (var pb in new[] { _pvOrig, _pvNew })
        {
            pb.Dock = DockStyle.Fill;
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
            split.SplitterDistance = Math.Max(420, (int)(split.Width * 0.62));
            LayoutBar();
            if (_grid.SelectedRows.Count == 0) SelectFirstRow();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && !_queue.Busy) { e.Handled = true; CloseSelf(); }
        };
    }

    // ================= grid =================

    void ApplyFilter() => ImageQueue.Filter(_grid, _filter.Text);

    ImageSwap.Slot? SelSlot()
    {
        if (_grid.SelectedRows.Count > 0 && _grid.SelectedRows[0].Visible)
            return _grid.SelectedRows[0].Tag as ImageSwap.Slot;
        // Selection can come up empty (set pre-handle in the ctor doesn't always stick
        // across Show): fall back to the first visible row so actions never silently no-op.
        if (_grid.Rows.Count > 0)
        {
            foreach (DataGridViewRow r in _grid.Rows)
                if (r.Visible) { _grid.ClearSelection(); r.Selected = true; return r.Tag as ImageSwap.Slot; }
        }
        return null;
    }

    void SelectFirstRow()
    {
        if (_grid.Rows.Count > 0) { _grid.ClearSelection(); _grid.Rows[0].Selected = true; }
    }

    // ================= previews / info =================

    static Image? ImageFromBytes(byte[] d)
    {
        try
        {
            using var ms = new MemoryStream(d);
            using var tmp = Image.FromStream(ms);
            return new Bitmap(tmp); // copy -> no stream lifetime issue
        }
        catch { return null; }
    }

    void ShowSlot()
    {
        var s = SelSlot();
        _pvOrig.Image?.Dispose();
        _pvOrig.Image = null;
        if (s == null)
        {
            _shown = null;
            _pvGen++;
            SetNew(null, false, "", Ui.Dim);
            _infoOrig.Text = "";
            _sliders.Active = false;
            return;
        }
        _pvOrig.Image = ImageFromBytes(s.OriginalImageBytes());
        _infoOrig.Text = ImageQueue.Describe(s);
        if (!ReferenceEquals(_shown, s)) SyncSliders(s);
        ShowNew();
    }

    // A queued recolor gets its sliders back, so that it can be adjusted; any other slot starts at zero.
    void SyncSliders(ImageSwap.Slot s)
    {
        _shown = s;
        _sliders.Value = _queue.For(s) is { Recolor: true } e && _shifts.TryGetValue(e.Slot, out var v) ? v
            : new ColorRecolorPanel.Shift(0, 0, 0, _sliders.Value.KeepGrays);
    }

    // The image loaded for this slot, unless the queue already holds it.
    Cand? Pending(ImageSwap.Slot s) =>
        _cands.TryGetValue(s.Idx, out var c) && (!c.Queued || _queue.For(s) == null) ? c : null;

    // The sliders work on the loaded image, else on the picture a queued recolor started from (so a second
    // one doesn't stack), else on the slot's current image.
    Src GetSrc(ImageSwap.Slot s)
    {
        if (_src != null && ReferenceEquals(_src.Slot, s)) return _src;
        byte[] data = Pending(s) is { } c ? c.Data
            : _queue.For(s) is { Recolor: true, Base: { } start } ? start : s.ImageBytes();
        return _src = new Src { Slot = s, Data = data, Bmp = ColorRecolorPanel.Decode(data) };
    }

    void SetNew(Image? img, bool made, string info, Color color)
    {
        _pvNew.Image = img;
        if (!ReferenceEquals(_made, img)) _made?.Dispose();     // a Cand keeps its picture: never dispose that one
        _made = made ? img : null;
        _infoNew.Text = info;
        _infoNew.ForeColor = color;
    }

    // NEW IMAGE: the recolored picture while a slider is off zero, else the loaded or queued image. The
    // recolor is encoded off the UI thread; _pvGen drops results that a newer change has replaced.
    async void ShowNew()
    {
        var s = SelSlot();
        if (s == null) return;
        int gen = ++_pvGen;
        var src = GetSrc(s);
        _sliders.Active = src.Bmp != null && !_queue.Busy;
        var v = _sliders.Value;
        if (src.Bmp == null || v.IsZero)
        {
            if (Pending(s) is { } c) SetNew(c.Img, false, DescribeCandidate(s, c), Ui.Muted);
            else if (_queue.For(s) is { } e)
            {
                byte[] now = s.ImageBytes();
                SetNew(ImageFromBytes(now), true, $"{e.Desc} — {ImageSwap.DetectKind(now, 0)} {now.Length:N0} B, queued for Save ROM", Ui.Muted);
            }
            else SetNew(null, false, src.Bmp != null ? "no change yet — double-click a row to load an image, or move a slider below"
                : "no change yet — double-click a row to load an image (this one cannot be decoded, so not recolored)", Ui.Dim);
            return;
        }
        _infoNew.ForeColor = Ui.Dim;
        try
        {
            var (pic, text) = await Task.Run(() =>
            {
                var (enc, note) = ColorRecolorPanel.Render(s, src.Data, src.Bmp, v, out var p);
                if (enc == null) return (p, NoChange(v));
                var kind = ImageSwap.DetectKind(enc, 0);
                return (p, $"recolored: {kind} {enc.Length:N0} B\n{(note.Length > 0 ? note : ImageQueue.Plan(s, kind, enc.Length))}");
            });
            if (gen != _pvGen || IsDisposed) { pic.Dispose(); return; }
            SetNew(pic, true, text, Ui.Muted);
        }
        catch (Exception ex)
        {
            if (gen == _pvGen && !IsDisposed) SetNew(null, false, "recolor failed: " + ex.Message, Ui.NodeRed);
        }
    }

    static string NoChange(ColorRecolorPanel.Shift v) =>
        "nothing would change" + (v.KeepGrays ? ": its colors are grays, which are protected" : "");

    static string DescribeCandidate(ImageSwap.Slot s, Cand c)
    {
        ImageSwap.ImgKind k = ImageSwap.DetectKind(c.Data, 0);
        var (w, h) = ImageSwap.Dims(k, c.Data, 0);
        string dims = (w == s.Width && h == s.Height)
            ? ""
            : $" | note: slot is {s.Width}x{s.Height}, image is {w}x{h} (firmware scales as it sees fit)";
        return $"{Path.GetFileName(c.Path)} — {c.Data.Length:N0} B, {k} {w}x{h}{dims}\n{ImageQueue.Plan(s, k, c.Data.Length)}";
    }

    void QueueChanged()
    {
        if (IsDisposed) return;
        _queue.RefreshStatus(_grid);
        SetBusy(_queue.Busy);
        if (_queue.Busy) return;
        if (_src is { Bmp: null }) _src = null;     // may have been read in the middle of a swap
        ShowSlot();
    }

    // ================= actions =================

    // Load dialog folder: the ROM's, then the last image's. Never empty; see DialogDir.cs.
    string _lastDir = DialogDir.Pick(DialogDir.RomDir);

    void LoadImageForSel()
    {
        var s = SelSlot();
        if (s == null) return;
        using var dlg = new OpenFileDialog
        {
            Title = $"Load image for slot {s.Idx} ({s.Width}x{s.Height} {s.KindName})",
            Filter = "Image files (*.jpg;*.jpeg;*.png;*.bmp;*.gif)|*.jpg;*.jpeg;*.png;*.bmp;*.gif|All files (*.*)|*.*",
            InitialDirectory = _lastDir,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _lastDir = Path.GetDirectoryName(dlg.FileName) ?? _lastDir;
        try
        {
            byte[] data = File.ReadAllBytes(dlg.FileName);
            var c = new Cand { Data = data, Path = dlg.FileName, Img = ImageFromBytes(data) };
            if (c.Img == null)
            {
                SetStatus($"note: '{Path.GetFileName(dlg.FileName)}' is not a decodable image (GDI+) — it will be padded as trailing bytes");
            }
            if (_cands.TryGetValue(s.Idx, out var old))
            {
                if (ReferenceEquals(_pvNew.Image, old.Img)) SetNew(null, false, "", Ui.Dim);
                old.Img?.Dispose();
            }
            _cands[s.Idx] = c;
            _src = null;
            _sliders.Value = _sliders.Value with { Hue = 0, Sat = 0, Val = 0 };
            ShowSlot();
            if (_queue.For(s) != null)
                SetStatus($"image loaded for slot {s.Idx} — an edit is already queued there; Apply replaces it");
        }
        catch (Exception ex)
        {
            // top stack frame too - "load failed: msg" alone hid WHERE (e.g. which
            // TrimImageAt/Array.Copy went negative) during GUI E2E driving
            var top = (ex.StackTrace ?? "").Split('\n').FirstOrDefault() ?? "";
            SetStatus("load failed: " + ex.Message + " @@ " + top.Trim());
        }
    }

    async void Apply()
    {
        var s = SelSlot();
        if (s == null || _queue.Busy) return;
        var v = _sliders.Value;
        var src = GetSrc(s);
        var c = Pending(s);
        bool recolor = !v.IsZero && src.Bmp != null;
        if (!recolor && c == null)
        {
            SetStatus($"slot {s.Idx}: nothing to apply — load an image or move a recolor slider first");
            return;
        }
        string what = recolor ? "recolor" : "swap";
        SetStatus($"slot {s.Idx}: working…");
        try
        {
            ImageSwap.SwapOut so;
            string note = "";
            if (recolor)
            {
                var bmp = src.Bmp!;
                var (enc, lost) = await Task.Run(() =>
                {
                    var r = ColorRecolorPanel.Render(s, src.Data, bmp, v, out var pic);
                    pic.Dispose();
                    return r;
                });
                if (IsDisposed || _queue.Busy) return;
                if (enc == null) { SetStatus($"slot {s.Idx}: {NoChange(v)}"); return; }
                if (lost.Length > 0) note = $" ({lost})";
                string desc = (c != null ? Path.GetFileName(c.Path) + ", " : "") + $"recolored ({v})";
                so = await _queue.ApplyAsync(s, () => enc, true, desc, src.Data, Progress);
                _shifts[s] = v;
            }
            else so = await _queue.ApplyAsync(s, () => c!.Data, false, Path.GetFileName(c!.Path), null, Progress);
            if (c != null) c.Queued = true;
            if (IsDisposed) return;
            _src = null;
            ShowSlot();
            SetStatus($"slot {s.Idx}{note}: {so.Note} | {so.Encodes} encode(s) | queued — save the ROM (Ctrl+R) to write it");
        }
        catch (Exception ex) { SetStatus($"slot {s.Idx}: {what} FAILED — {ex.Message}"); }

        void Progress(string msg) => SetStatus($"slot {s.Idx}: {msg}");
    }

    async void UndoEdit()
    {
        var s = SelSlot();
        if (s == null || _queue.Busy) return;
        try
        {
            if (!await _queue.ClearAsync(s)) { SetStatus($"slot {s.Idx}: no edit is queued there"); return; }
            if (IsDisposed) return;
            SyncSliders(s);
            ShowSlot();
            SetStatus($"slot {s.Idx}: original image restored ({_queue.Count} edit(s) still queued)");
        }
        catch (Exception ex) { SetStatus($"slot {s.Idx}: undo FAILED — {ex.Message}"); }
    }

    void SetBusy(bool b)
    {
        _grid.Enabled = _filter.Enabled = !b;   // the swap rewrites data that selecting a row reads
        if (b) _sliders.Active = false;        // ShowNew turns them back on
        _bLoad.Enabled = !b;
        _bApply.Enabled = !b;
        _bClear.Enabled = !b;
        _bSave.Enabled = !b;
        _bClose.Enabled = !b;
        UseWaitCursor = b;
    }

    void SetStatus(string s)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => SetStatus(s)); } catch { /* form closing */ }
            return;
        }
        _status.Text = s;
    }
}
