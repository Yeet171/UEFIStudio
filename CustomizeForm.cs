// CustomizeForm.cs — the "BIOS Customization" hub (Ctrl+I from the HII editor).
//
// A dedicated section for ROM-wide cosmetic/text mods, with one tab per module:
//   Images  — swap your own picture into any embedded image slot (ImageSwapForm)
//   Recolor — HSV shift of a single image (ColorRecolorPanel)
// (The Colors theme-remap and Fonts placeholder tabs were dropped 12-20 at user
// request; ThemeColorPanel.cs stays on disk for a possible comeback.)
// The hub scans the decoded section ONCE (ImageSwap.Scan), shares the slot list
// with every module, and merges each module's queued RomWriter.BlobPatches into
// the shared list the editor hands to RomWriter.Rebuild on ROM save. Slot
// selection syncs Images -> Recolor.
//
// Layout (12-20 rework): Images / Recolor are flat top-row tabs (accent
// underline marks the active one) — no nav column, no header, no description
// text; the module host fills the window below and each module carries its own
// bottom action bar, Save ROM…/Close included.
using System.Drawing;

namespace BiosEditor;

sealed class CustomizeForm : Form
{
    readonly List<RomWriter.BlobPatch> _patches;   // shared with the editor (Rebuild input)
    // Gigabyte raw/freeform image swaps route to SPLICES, logo-type targets to content
    // replacement - collected here, merged, and shared with the editor (SaveRom input).
    readonly List<SpliceEvent> _imgSplices = new();
    readonly Dictionary<int, (byte[] Orig, byte[] New)> _imgLogoWork = new();
    // ROM-wide mode (the target section had 0 image slots - 970EX/XAPEX/E7A70/Z97Ex4
    // class, images live in standalone wrapper sections): pristine decoded-blob clones
    // of the slot-ful sections + the per-section content-work channel (section -> replay
    // base + its patch-model regions, deduped per section because two sections number
    // their blobs from 0 and can share an Off). SaveRom rebuilds each touched section
    // from its pristine blob; gallery swaps commit into the shared decoded blob in
    // place, so the pristine base is what keeps Clear safe.
    readonly Dictionary<int, byte[]> _secOrig = new();
    bool _romWide;
    readonly Dictionary<int, (byte[] Orig, List<RomWriter.BlobPatch> Patches)> _imgSecWork = new();
    // Editor's save-time splice/logo/sec-work fields - the hub refreshes these on
    // ResyncImageSplices so SaveRom reads fresh state without a second snapshot pass.
    List<SpliceEvent>? _editorSplices;
    Dictionary<int, (byte[] Orig, byte[] New)>? _editorLogoWork;
    Dictionary<int, (byte[] Orig, List<RomWriter.BlobPatch> Patches)>? _editorSecWork;
    readonly List<ImageSwap.Slot> _slots;
    readonly Action _saveRom;

    readonly Panel _host = new();
    ImageSwapForm? _images;
    ColorRecolorPanel? _recolor;

    readonly Button _bImg = new(), _bRec = new();
    readonly Panel _ulImg = new(), _ulRec = new();   // active-tab accent underline
    readonly string _baseTitle;
    int _module = -1;

    public CustomizeForm(byte[] blob, string srcDesc, List<RomWriter.BlobPatch> patches, Action saveRom,
        byte[]? rom = null, int targetSecOff = -1)
    {
        _patches = patches; _saveRom = saveRom;
        _baseTitle = $"BIOS customization — {srcDesc}";
        Text = _baseTitle;
        ClientSize = new Size(1380, 840);
        MinimumSize = new Size(1080, 680);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        Ui.DarkForm(this);

        UseWaitCursor = true;
        try
        {
            _slots = ImageSwap.Scan(blob);
            // ROM-wide fallback: the target section (the HII-rich Setup blob) holds NO
            // image slots - on 970EX-class boards the images live in standalone wrapper
            // sections the single-blob scan never sees. Inventory the whole ROM with the
            // same grammar walk as the --imglist standing pass; every slot carries OwnSec
            // and its swap routes as per-section content work.
            if (_slots.Count == 0 && rom != null && targetSecOff >= 0)
            {
                _slots = ScanRomWide(rom, targetSecOff);
                _romWide = _slots.Count > 0;
            }
        }
        finally { UseWaitCursor = false; }

        BuildUi();
        ShowModule(0);
    }

    // ROM-wide image inventory: walk every FV, decode every section, Scan each one
    // (wrapper-probing the sections Scan leaves empty - the --imglist standing-pass
    // grammar). Slots carry OwnSec = their section's ROM offset; Idx is renumbered
    // across the combined list (grid rows are added in Idx order). The pristine
    // clones back the per-section content-work channel.
    List<ImageSwap.Slot> ScanRomWide(byte[] rom, int targetSecOff)
    {
        var slots = new List<ImageSwap.Slot>();
        var w = new FfWalker(rom);
        w.ScanImage(Array.Empty<int>());
        var seen = new HashSet<int>();
        foreach (var v in w.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                {
                    if (s.Decoded == null || !seen.Add(s.Off) || s.Off == targetSecOff) continue;
                    List<ImageSwap.Slot> secSlots;
                    try { secSlots = ImageSwap.Scan(s.Decoded); }
                    catch { continue; }
                    if (secSlots.Count == 0)
                    {
                        try { var wrap = ImageSwap.TryTargetSlot(rom, s, s.Decoded); if (wrap != null) secSlots.Add(wrap); }
                        catch { /* not a wrapper record */ }
                    }
                    if (secSlots.Count == 0) continue;
                    _secOrig[s.Off] = (byte[])s.Decoded.Clone();
                    foreach (var sl in secSlots) { sl.OwnSec = s.Off; slots.Add(sl); }
                }
        for (int i = 0; i < slots.Count; i++) slots[i].Idx = i;
        return slots;
    }

    const int TabH = 40, TabW = 112;

    void BuildUi()
    {
        // ---- top tab strip (12-20 user feedback: drop the CUSTOMIZE header,
        // the nav column and the description text — the modules are
        // self-explanatory). Images / Recolor are flat top-row tabs with an
        // accent underline on the active one; the module host fills the whole
        // window below. Save ROM…/Close live in each module's bottom bar.
        // Dock order: the strip is added BEFORE the host, and the host is
        // BringToFront'd — WinForms lays same-edge docks out in reverse add
        // order, so the Top strip claims the top edge and Fill gets the rest.
        var tabs = new Panel { Dock = DockStyle.Top, Height = TabH, BackColor = Ui.Bar };
        var tabsLine = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Ui.Hair };
        tabs.Controls.Add(tabsLine);
        MkTab(_bImg, "Images", 0);
        MkTab(_bRec, "Recolor", 1);
        _bImg.SetBounds(14, 4, TabW, TabH - 8);
        _bRec.SetBounds(14 + TabW + 6, 4, TabW, TabH - 8);
        _ulImg.BackColor = _ulRec.BackColor = Ui.Accent;
        _ulImg.SetBounds(14, TabH - 3, TabW, 2);
        _ulRec.SetBounds(14 + TabW + 6, TabH - 3, TabW, 2);
        tabs.Controls.AddRange(new Control[] { _bImg, _bRec, _ulImg, _ulRec });
        Controls.Add(tabs);

        // ---- module host ----
        _host.Dock = DockStyle.Fill;
        _host.BackColor = Ui.Panel;
        Controls.Add(_host);
        _host.BringToFront();

        _images = new ImageSwapForm(_slots, Text, _saveRom);
        _images.EmbedIn(_host);
        _images.PatchesChanged += ResyncPatches;
        _images.SlotPicked += idx => _recolor?.SlotTo(idx);

        _recolor = new ColorRecolorPanel(_slots, _saveRom, Close);
        _recolor.Visible = false;
        _recolor.PatchesChanged += ResyncPatches;
        _host.Controls.Add(_recolor);

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { e.Handled = true; Close(); }
        };
    }

    void MkTab(Button b, string title, int module)
    {
        b.Text = title;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Ui.HoverBg;
        b.BackColor = Ui.Bar;
        b.ForeColor = Ui.Muted;
        b.Font = Ui.UIFont;
        b.TextAlign = ContentAlignment.MiddleCenter;
        b.Cursor = Cursors.Hand;
        b.Click += (_, _) => ShowModule(module);
    }

    void ShowModule(int i)
    {
        if (_module == i) return;
        _module = i;
        if (_images != null) _images.Visible = i == 0;
        if (_recolor != null) _recolor.Visible = i == 1;
        _bImg.ForeColor = i == 0 ? Ui.Accent : Ui.Muted;
        _bRec.ForeColor = i == 1 ? Ui.Accent : Ui.Muted;
        _ulImg.Visible = i == 0;
        _ulRec.Visible = i == 1;
        if (i == 1 && _images?.CurrentSlot is { } s) _recolor?.SlotTo(s.Idx);
        UpdateCount();
    }

    void UpdateCount()
    {
        int n = _patches.Count;
        foreach (var kv in _imgSecWork) n += kv.Value.Patches.Count; // ROM-wide per-section edits
        Text = n > 0 ? $"{_baseTitle} — {n} edit(s) queued (save the ROM to write them)" : _baseTitle;
    }

    // Splices/logo work from the Images module (Gigabyte raw/freeform + logo-type targets).
    // Recolor only ever produces BlobPatches, so no merge conflict here - last-wins
    // per Off mirrors RouteSwapOut's dictionary semantics.
    public List<SpliceEvent> SnapshotImageSplices() => _imgSplices;
    public Dictionary<int, (byte[] Orig, byte[] New)> SnapshotImageLogoWork() => _imgLogoWork;
    // ROM-wide mode: per-section content work (pristine base + patch-model regions).
    public Dictionary<int, (byte[] Orig, List<RomWriter.BlobPatch> Patches)> SnapshotImageSecWork() => _imgSecWork;
    public bool RomWide => _romWide;

    // The editor hands its save-time splice/logo/sec-work lists to the hub so
    // ResyncImageSplices can refresh them in place (SaveRom reads them directly).
    public void SetEditorSpliceTarget(List<SpliceEvent> splices, Dictionary<int, (byte[] Orig, byte[] New)> logoWork,
        Dictionary<int, (byte[] Orig, List<RomWriter.BlobPatch> Patches)>? secWork = null)
    {
        _editorSplices = splices; _editorLogoWork = logoWork; _editorSecWork = secWork;
    }

    // Pull the current image-splice/logo/sec-work snapshots into the editor's save-time
    // fields. The editor calls this at ROM-save time so it reads fresh state even if the
    // hub has not re-synced since the last apply.
    public void ResyncImageSplices()
    {
        ResyncPatches(); // fresh module merge (patches + splices + logo + sec work)
        if (_editorSplices != null)
        {
            _editorSplices.Clear();
            _editorSplices.AddRange(_imgSplices);
        }
        if (_editorLogoWork != null)
        {
            _editorLogoWork.Clear();
            foreach (var kv in _imgLogoWork) _editorLogoWork[kv.Key] = kv.Value;
        }
        if (_editorSecWork != null)
        {
            _editorSecWork.Clear();
            foreach (var kv in _imgSecWork) _editorSecWork[kv.Key] = kv.Value;
        }
    }

    void ResyncPatches()
    {
        // merge module patches into the editor's shared list; if two modules
        // touched the SAME slot the later module wins — one patch per payload
        // offset keeps Rebuild's application order unambiguous. Order:
        // Images < Recolor (most explicit single-image edit).
        // ROM-wide mode splits the stream: patch Offs of slots with OwnSec >= 0 belong
        // to THAT section's decoded blob, not the target's - they merge per section
        // (two sections can share an Off) and never enter the flat byOff dedup.
        var all = new List<RomWriter.BlobPatch>();
        var secAll = new Dictionary<int, List<RomWriter.BlobPatch>>();
        void MergeSec(Dictionary<int, List<RomWriter.BlobPatch>> d)
        {
            foreach (var kv in d)
            {
                if (!secAll.TryGetValue(kv.Key, out var l)) secAll[kv.Key] = l = new List<RomWriter.BlobPatch>();
                l.AddRange(kv.Value);
            }
        }
        if (_images != null) { all.AddRange(_images.SnapshotPatches()); MergeSec(_images.SnapshotSectionPatches()); }
        if (_recolor != null) { all.AddRange(_recolor.SnapshotPatches()); MergeSec(_recolor.SnapshotSectionPatches()); }
        var byOff = new Dictionary<int, RomWriter.BlobPatch>();
        foreach (var p in all)
        {
            // Same Off (e.g. two store-record swaps share their parent section's PayOff):
            // highest Seq wins - its re-encoded stream carries every accumulated change.
            // Enumeration-order last-wins is NOT safe: replacing a dictionary value keeps
            // the FIRST-inserted position, so a re-merged older patch could win.
            if (!byOff.TryGetValue(p.Off, out var cur) || p.Seq >= cur.Seq) byOff[p.Off] = p;
        }
        _patches.Clear();
        foreach (var p in byOff.Values.OrderBy(p => p.Off)) _patches.Add(p);
        // Per-section content work: same Seq rule within each section, bound to the
        // pristine decoded blob captured at ROM-wide scan time.
        _imgSecWork.Clear();
        foreach (var kv in secAll)
        {
            if (!_secOrig.TryGetValue(kv.Key, out var orig)) continue; // no slots scanned there - nothing to bind
            var bySec = new Dictionary<int, RomWriter.BlobPatch>();
            foreach (var p in kv.Value)
                if (!bySec.TryGetValue(p.Off, out var cur) || p.Seq >= cur.Seq) bySec[p.Off] = p;
            _imgSecWork[kv.Key] = (orig, bySec.Values.OrderBy(p => p.Off).ToList());
        }
        // Image splices + logo work (Gigabyte raw/freeform swaps are NOT patches).
        _imgSplices.Clear();
        _imgLogoWork.Clear();
        if (_images != null)
        {
            _imgSplices.AddRange(_images.SnapshotSplices());
            foreach (var kv in _images.SnapshotLogoWork()) _imgLogoWork[kv.Key] = kv.Value;
        }
        UpdateCount();
    }
}