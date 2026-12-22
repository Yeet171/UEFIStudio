// ImageSwapForm.cs — "Images…" dialog for the HII editor (ROM-opened blobs only).
//
// Lists every embedded image the scanner finds in the pristine decoded blob
// (ImageSwap.Scan: FFS-wrapped image sections, ASUS packed-store records, and
// ASUS loose-item container items), previews the selected slot, and lets the
// user load their own image
// for it. Apply runs the pinned-length surgery (ImageSwap.Swap: pad smaller
// images with COM/bfP0 entropy tuning to hit the factory stream length EXACTLY,
// quality-sweep larger JPEGs) on a background thread and registers a
// RomWriter.BlobPatch in the shared list, which HiiEditorForm.SaveRom hands to
// RomWriter.Rebuild. Patch offsets stay in original-blob coordinates; Rebuild
// translates them through any acted splice deltas.
using System.Drawing;
using System.IO;

namespace BiosEditor;

sealed class ImageSwapForm : Form
{
    readonly string _srcDesc;
    readonly Action _saveRom;                          // host SaveRom() (picks up the hub's merged patch list)
    readonly List<ImageSwap.Slot> _slots;
    Control? _embedHost;                               // set by CustomizeForm.EmbedIn -> Close() closes the hub

    // The hub (or anyone) listens for patch-set changes and re-merges; this form
    // no longer writes the shared list directly.
    public event Action? PatchesChanged;
    public event Action<int>? SlotPicked;              // slot the user selected (hub syncs the Colors tab)

    public List<RomWriter.BlobPatch> SnapshotPatches() =>
        _routed.Values.Where(r => r.IsPatch && r.Slot.OwnSec < 0).Select(r => r.Patch!).OrderBy(p => p.Off).ToList();

    // ROM-wide mode: patch-model swaps of slots owned by ANOTHER section (OwnSec >= 0).
    // Their Offs are coordinates of that section's decoded blob - the hub groups them
    // per section and replays them onto the pristine blob captured at scan time.
    public Dictionary<int, List<RomWriter.BlobPatch>> SnapshotSectionPatches()
    {
        var d = new Dictionary<int, List<RomWriter.BlobPatch>>();
        foreach (var r in _routed.Values)
            if (r.IsPatch && r.Slot.OwnSec >= 0)
            {
                if (!d.TryGetValue(r.Slot.OwnSec, out var l)) d[r.Slot.OwnSec] = l = new List<RomWriter.BlobPatch>();
                l.Add(r.Patch!);
            }
        return d;
    }

    // Gigabyte raw/freeform swaps route to SPLICES (whole-region replacement), and
    // logo-type targets to content-replacement work - neither is a BlobPatch. The hub
    // collects these and hands them to HiiEditorForm.SaveRom, which merges them with the
    // browser splices and runs the content-replacement Rebuilds after the main one.
    public List<SpliceEvent> SnapshotSplices() =>
        _routed.Values.Where(r => r.IsSplice && r.Slot.OwnSec < 0).Select(r => r.Splice!).OrderBy(e => e.Off).ToList();

    public Dictionary<int, (byte[] Orig, byte[] New)> SnapshotLogoWork()
    {
        // Keyed by SECTION OFFSET, not slot Idx: SaveRom's logo loop runs
        // Rebuild(rep.Rom, logoSec, New, 0, ...) and needs the section's ROM offset.
        // IsTargetContent slots carry BlobOff == their section's offset (TryTargetSlot),
        // and ROM-wide slots carry OwnSec == the same value.
        var d = new Dictionary<int, (byte[] Orig, byte[] New)>();
        foreach (var kv in _routed)
            if (kv.Value.IsLogo && kv.Value.Logo.HasValue)
            {
                var sl = kv.Value.Slot;
                d[sl.OwnSec >= 0 ? sl.OwnSec : sl.BlobOff] = kv.Value.Logo.Value;
            }
        return d;
    }

    public ImageSwap.Slot? CurrentSlot => SelSlot();

    // Per-slot swap state
    sealed class Cand
    {
        public byte[] Data = Array.Empty<byte>();
        public string Path = "";
        public Image? Img;
    }
    readonly Dictionary<int, Cand> _cands = new();

    // Per-slot routed swap-out: a BlobPatch (section/store/container), a splice event
    // (Gigabyte raw/freeform), or content-replacement work (logo-type target). Exactly
    // one of Patch/Splice/Logo is set per slot.
    sealed class Routed
    {
        public RomWriter.BlobPatch? Patch;
        public SpliceEvent? Splice;
        public (byte[] Orig, byte[] New)? Logo;
        public ImageSwap.Slot Slot = null!;   // owning slot (snapshot channels split by Slot.OwnSec)
        public bool IsPatch => Patch != null;
        public bool IsSplice => Splice != null;
        public bool IsLogo => Logo != null;
    }
    readonly Dictionary<int, Routed> _routed = new();

    // UI
    readonly Ui.PaneHeader _hdr = new();
    readonly DataGridView _grid = new();
    readonly TextBox _filter = new();
    readonly PictureBox _pvOrig = new(), _pvNew = new();
    readonly Label _infoOrig = new(), _infoNew = new();
    readonly ToolStripStatusLabel _status = new();
    readonly Button _bLoad = new(), _bApply = new(), _bClear = new(), _bSave = new(), _bClose = new();
    bool _busy;

    public ImageSwapForm(List<ImageSwap.Slot> slots, string srcDesc, Action saveRom)
    {
        _slots = slots; _srcDesc = srcDesc; _saveRom = saveRom;
        Text = $"Image swap — {srcDesc}";
        ClientSize = new Size(1280, 800);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        Ui.DarkForm(this);
        MinimumSize = new Size(980, 620);

        BuildUi();
        FillGrid(_slots);
        if (_slots.Any(s => s.OwnSec >= 0))
        {
            int nsec = _slots.Select(s => s.OwnSec).Distinct().Count();
            _hdr.Status = $"{_slots.Count:N0} image slot(s) ROM-wide, {nsec} section(s) — offsets are SECTION offsets";
            SetStatus($"The target section holds no images — a ROM-wide scan found {_slots.Count:N0} slot(s) in {nsec} other section(s). Select a slot, load your image, then Apply — saves are written on ROM save.");
        }
        else
        {
            _hdr.Status = $"{_slots.Count:N0} image slot(s)";
            // The one explanatory note that survived the 12-20 hub rework (user:
            // "keep that it compresses images properly so they fit").
            SetStatus($"{_slots.Count:N0} image slots. Select a slot, load your image, then Apply — smaller pictures are padded and larger ones re-compressed to fit the slot's size budget; saves are written on ROM save.");
        }
        SelectFirstRow();
    }

    // Hosted inside the Customize hub: shed the window chrome and route Close()
    // to the hub (the form's own Close button / Escape must close the whole hub).
    public void EmbedIn(Control host)
    {
        _embedHost = host;
        TopLevel = false;
        FormBorderStyle = FormBorderStyle.None;
        // Dock=Fill is REQUIRED: a TopLevel=false form added to a host keeps its
        // ctor size (1280x800) otherwise — it overflows the host, clips its own
        // right-edge buttons at the window border, and never reflows on resize.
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

        // ---- module action bar (12-20 user feedback: the five buttons crammed
        // into the narrow preview column looked ugly/uneven) ----
        // Full-width strip under BOTH panes: image-edit actions grouped left,
        // ROM/window actions pinned right. Dock order matters: this panel is
        // added BEFORE the StatusStrip so the strip keeps the outermost bottom
        // edge (WinForms lays same-edge docks out in reverse add order).
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 52, BackColor = Ui.Bar };
        var barLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Ui.Hair };
        bar.Controls.Add(barLine);
        Mk("Load Image…", _bLoad, () => LoadImageForSel(), false, 112);
        Mk("Apply Swap", _bApply, () => ApplySwap(), true, 106);
        Mk("Clear Swap", _bClear, () => ClearSwap(), false, 106);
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
            Text = "— by kind (jpg/png), size (1920x1080) or blob offset (0x1DD9A78)",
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
        // FullRowSelect: a click anywhere on a row populates SelectedRows (the
        // default cell mode leaves it EMPTY, and SelSlot's fallback then always
        // picks the first visible row - clicking any row but the top silently
        // "selects" the top one). Same trap + fix as ThemeColorPanel/ColorRecolorPanel.
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.Dock = DockStyle.Fill;
        _grid.Columns.Add(Ui.GridCol("#", 56));
        _grid.Columns.Add(Ui.GridCol("blob off", 104));
        _grid.Columns.Add(Ui.GridCol("kind", 64));
        _grid.Columns.Add(Ui.GridCol("dims", 100));
        _grid.Columns.Add(Ui.GridCol("budget", 92));
        _grid.Columns.Add(Ui.GridCol("stream", 92));
        _grid.Columns.Add(Ui.GridCol("model", 84));
        var cStatus = Ui.GridCol("status", 200);
        cStatus.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        cStatus.FillWeight = 100;
        _grid.Columns.Add(cStatus);
        _grid.SelectionChanged += (_, _) => ShowSlot();
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) LoadImageForSel(); };

        // Right: previews — both stretch to fill the pane (Percent rows); the
        // action buttons live in the module bottom bar, not in this column.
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
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // original preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));    // original info
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));    // NEW header
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // new preview
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));    // new info
        split.Panel2.Controls.Add(tlp);

        var hdrO = new Ui.PaneHeader { Title = "ORIGINAL", Accent = Ui.NodeBlue, Dock = DockStyle.Fill };
        var hdrN = new Ui.PaneHeader { Title = "NEW IMAGE", Accent = Ui.Accent2, Dock = DockStyle.Fill };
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
            split.SplitterDistance = Math.Max(420, (int)(split.Width * 0.58));
            LayoutBar();
            if (_grid.SelectedRows.Count == 0) SelectFirstRow();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && !_busy) { e.Handled = true; CloseSelf(); }
        };
    }

    // ================= grid =================

    void FillGrid(List<ImageSwap.Slot> slots)
    {
        // ROM-wide mode: the offset column shows the OWNING SECTION (the record offset
        // inside it is secondary - it lives in the slot info / Desc, and the filter
        // matches Desc too).
        if (slots.Any(s => s.OwnSec >= 0)) _grid.Columns[1].HeaderText = "section";
        _grid.Rows.Clear();
        foreach (var s in slots)
        {
            int r = _grid.Rows.Add(
                s.Idx.ToString(),
                s.OwnSec >= 0 ? $"0x{s.OwnSec:X8}" : $"0x{s.BlobOff:X8}",
                s.KindName,
                $"{s.Width}x{s.Height}",
                s.Budget.ToString("N0"),
                s.StreamDisplay,
                s.ModelName,
                "");
            _grid.Rows[r].Tag = s;
            _grid.Rows[r].Cells[7].Style.ForeColor = Ui.Dim;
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
        if (s == null) return;
        byte[] origImg = s.ImageBytes();
        _pvOrig.Image?.Dispose();
        _pvOrig.Image = ImageFromBytes(origImg);
        _infoOrig.Text = s.Model switch
        {
            ImageSwap.SlotModel.StoreRecord =>
                $"{s.KindName} {s.Width}x{s.Height} — packed-store record id {s.ImgId} @0x{s.RecOff:X}: image {s.PngSize:N0} B pinned — the WHOLE store shares one stream (content {s.ContentLen:N0} B → stream {s.StreamLen:N0} B), so a swap re-encodes all of it",
            ImageSwap.SlotModel.ContainerItem =>
                $"{s.KindName} {s.Width}x{s.Height} — container item @0x{s.ItemOff:X}: data {s.ImgLen:N0} B pinned (item header verbatim)",
            ImageSwap.SlotModel.GalleryRec =>
                $"{s.KindName} {s.Width}x{s.Height} — gallery record @0x{s.BlobOff:X8}" +
                (s.OwnSec >= 0 ? $" in section 0x{s.OwnSec:X8}" : "") +
                $": image {s.ImgLen:N0} B pinned (hdr {s.HdrSize} B verbatim)",
            _ =>
                $"{s.KindName} {s.Width}x{s.Height} — content {s.ContentLen:N0} B, stream {s.StreamLen:N0} B, budget {s.Budget:N0} B",
        };

        if (_cands.TryGetValue(s.Idx, out var c))
        {
            _pvNew.Image?.Dispose();
            _pvNew.Image = c.Img;
            _infoNew.Text = DescribeCandidate(s, c);
        }
        else
        {
            _pvNew.Image = null;
            _infoNew.Text = "no image loaded — double-click a row (or Use Load Image…) to pick a file";
            _infoNew.ForeColor = Ui.Dim;
            return;
        }
        _infoNew.ForeColor = Ui.Muted;
        RefreshStatusColumn();
        SlotPicked?.Invoke(s.Idx);
    }

    string DescribeCandidate(ImageSwap.Slot s, Cand c)
    {
        ImageSwap.ImgKind k = ImageSwap.DetectKind(c.Data, 0);
        var (w, h) = ImageSwap.Dims(k, c.Data, 0);
        int budget = s.Budget;
        // Model-aware plan text. The Gigabyte models do NOT pad-and-tune-to-stream
        // like Section slots: RawRecord re-frames the record to 5 + data bytes (no
        // pad, no quality sweep - it grows/shrinks and the bank .rsrc re-rounds),
        // FreeformRec structurally pads smaller images to the original length
        // (delta 0) and grows as-is when bigger. The old text claimed
        // "pad N B, tuned to stream 0 exactly" / "JPEG quality sweep" for both -
        // misleading (F4b E2E, 2026-12-19).
        string plan;
        if (s.Model == ImageSwap.SlotModel.RawRecord)
        {
            int delta = c.Data.Length - budget;
            string twin = s.TwinSlots.Count > 0 ? $"; {s.TwinSlots.Count} twin instance(s) swap too" : "";
            plan = delta <= 0
                ? $"raw record: rec re-frames to {c.Data.Length + 5:N0} B (delta {delta:+0;-#;0} vs old {budget + 5:N0} B) — no pad, bank .rsrc re-rounds{twin}"
                : $"OVERSIZE by {delta:N0} B — raw record grows as-is to {c.Data.Length + 5:N0} B; no pad, no JPEG quality sweep{twin}";
        }
        else if (s.Model == ImageSwap.SlotModel.FreeformRec)
        {
            int delta = c.Data.Length - budget;
            string twin = s.TwinSlots.Count > 0 ? $"; {s.TwinSlots.Count} twin instance(s) swap too" : "";
            plan = delta <= 0
                ? $"fits — structural pad {budget - c.Data.Length:N0} B to the original image length (record length unchanged, delta 0){twin}"
                : $"OVERSIZE by {delta:N0} B — record grows as-is (no quality sweep; the enclosing FV gap absorbs growth){twin}";
        }
        else
        {
            plan = k == ImageSwap.ImgKind.Jpeg || k == ImageSwap.ImgKind.Png
                ? (c.Data.Length <= budget
                    ? s.Model switch
                    {
                        ImageSwap.SlotModel.StoreRecord => $"fits — pad {budget - c.Data.Length:N0} B, whole-store re-encode toward stream {s.StreamLen:N0} (FF-gapped if short)",
                        ImageSwap.SlotModel.ContainerItem => $"fits — pad {budget - c.Data.Length:N0} B, data pinned to {budget:N0} B (item header verbatim)",
                        ImageSwap.SlotModel.GalleryRec => $"fits — pad {budget - c.Data.Length:N0} B, image pinned to {budget:N0} B (record header verbatim)",
                        _ => $"fits — pad {budget - c.Data.Length:N0} B, tuned to stream {s.StreamLen:N0} exactly",
                    }
                    : $"OVERSIZE by {c.Data.Length - budget:N0} B — JPEG quality sweep (lossy) to shrink into the budget")
                : $"unknown format — padded as trailing bytes ({c.Data.Length:N0} B vs budget {budget:N0} B)";
        }
        string dims = (w == s.Width && h == s.Height)
            ? ""
            : $" | note: slot is {s.Width}x{s.Height}, image is {w}x{h} (firmware scales as it sees fit)";
        return $"{Path.GetFileName(c.Path)} — {c.Data.Length:N0} B, {k} {w}x{h}{dims}\n{plan}";
    }

    void RefreshStatusColumn()
    {
        foreach (DataGridViewRow row in _grid.Rows)
        {
            var s = row.Tag as ImageSwap.Slot;
            if (s == null) continue;
            var cell = row.Cells[7];
            if (_routed.ContainsKey(s.Idx))
            {
                cell.Value = "swapped — pending ROM save";
                cell.Style.ForeColor = Ui.NodeGreen;
            }
            else if (Convert.ToString(cell.Value) == "working…" || Convert.ToString(cell.Value) == "FAILED"
                || Convert.ToString(cell.Value)?.StartsWith("swapped (stream short") == true)
            {
                // keep transient/qualified statuses written by ApplySwap
            }
            else
            {
                cell.Value = "";
                cell.Style.ForeColor = Ui.Dim;
            }
        }
    }

    // ================= actions =================

    // Where the Load dialog opens: the ROM's directory (set by MainForm on load),
    // then the directory of the last image loaded here. Never left empty — the
    // shell MRU may be a *search* folder, which makes the dialog treat a typed
    // path as a search term and reject it ("The file name is not valid.", see
    // DialogDir.cs).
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
            _cands[s.Idx] = c;
            ShowSlot();
            if (_routed.ContainsKey(s.Idx))
                SetStatus($"candidate loaded for slot {s.Idx} — a swap is already applied there; Apply Swap replaces it");
        }
        catch (Exception ex)
        {
            // top stack frame too - "load failed: msg" alone hid WHERE (e.g. which
            // TrimImageAt/Array.Copy went negative) during GUI E2E driving
            var top = (ex.StackTrace ?? "").Split('\n').FirstOrDefault() ?? "";
            SetStatus("load failed: " + ex.Message + " @@ " + top.Trim());
        }
    }

    async void ApplySwap()
    {
        var s = SelSlot();
        if (s == null) return;
        if (!_cands.TryGetValue(s.Idx, out var c))
        {
            SetStatus("load an image first (double-click the row or Use Load Image…)");
            return;
        }
        if (_busy) return;
        SetBusy(true);
        int rowIdx = s.Idx; // rows were added in Idx order; verify defensively
        if (rowIdx < _grid.Rows.Count && (_grid.Rows[rowIdx].Tag as ImageSwap.Slot)?.Idx == s.Idx)
        {
            _grid.Rows[rowIdx].Cells[7].Value = "working…";
            _grid.Rows[rowIdx].Cells[7].Style.ForeColor = Ui.Accent2;
        }
        SetStatus($"slot {s.Idx}: running pinned-length surgery…");
        try
        {
            var so = await Task.Run(() => ImageSwap.Swap(s, c.Data, msg => SetStatus($"slot {s.Idx}: {msg}")));
            // Route by model - identical to the CLI orchestrator: section/store/container
            // -> BlobPatch; Gigabyte raw/freeform -> splice; logo-type target -> content
            // replacement. The hub re-merges all three channels on PatchesChanged.
            var patches = new List<RomWriter.BlobPatch>();
            var splices = new Dictionary<int, SpliceEvent>();
            var logoWork = new Dictionary<int, (byte[] Orig, byte[] New)>();
            ImageSwapMode.RouteSwapOut(so, s.Idx, patches, splices, logoWork);
            var routed = new Routed { Slot = s };
            if (patches.Count > 0) routed.Patch = patches[0];
            else if (splices.Count > 0)
            {
                if (s.OwnSec >= 0)
                    throw new InvalidOperationException(
                        $"slot {s.Idx}: {s.ModelName} slot of section 0x{s.OwnSec:X8} - splice-model swaps (raw/freeform) address the TARGET blob, " +
                        "so other sections' raw/freeform slots are deferred in ROM-wide mode (gallery/container/store/section swaps route)");
                routed.Splice = splices.OrderBy(kv => kv.Key).First().Value;
            }
            else if (logoWork.Count > 0) routed.Logo = logoWork.First().Value;
            else throw new InvalidOperationException($"slot {s.Idx}: swap-out routed to nothing");
            _routed[s.Idx] = routed;
            SyncPatches();
            if (rowIdx < _grid.Rows.Count)
            {
                _grid.Rows[rowIdx].Cells[7].Value = so.GapFallback ? "swapped (stream short — in-section gap)" : "swapped — pending ROM save";
                _grid.Rows[rowIdx].Cells[7].Style.ForeColor = so.GapFallback ? Ui.NodeWarn : Ui.NodeGreen;
            }
            string kind = routed.IsPatch
                ? (s.OwnSec >= 0 ? $"section patch — sec 0x{s.OwnSec:X8} @0x{so.Off:X8} ({so.Data.Length:N0} B region, replayed on the pristine section blob)"
                    : $"patch @0x{so.Off:X8} ({so.Data.Length:N0} B)")
                : routed.IsSplice ? $"splice @0x{so.Off:X8} ({routed.Splice!.Next.Length:N0} B)"
                : $"content-replacement ({routed.Logo!.Value.New.Length:N0} B)";
            SetStatus($"slot {s.Idx}: {so.Note} | {so.Encodes} encode(s) | {kind} queued — save the ROM (Ctrl+R) to write it");
        }
        catch (Exception ex)
        {
            if (rowIdx < _grid.Rows.Count)
            {
                _grid.Rows[rowIdx].Cells[7].Value = "FAILED";
                _grid.Rows[rowIdx].Cells[7].Style.ForeColor = Ui.NodeRed;
            }
            SetStatus($"slot {s.Idx}: swap FAILED — {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    void ClearSwap()
    {
        var s = SelSlot();
        if (s == null) return;
        if (_routed.Remove(s.Idx))
        {
            SyncPatches();
            RefreshStatusColumn();
            SetStatus($"slot {s.Idx}: swap cleared ({_routed.Count} swap(s) still queued)");
        }
        else SetStatus($"slot {s.Idx}: no swap is queued there");
    }

    void SyncPatches()
    {
        PatchesChanged?.Invoke();
    }

    void SetBusy(bool b)
    {
        _busy = b;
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