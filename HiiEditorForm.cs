// HII/IFR editor window: the human-readable + editable UEFI setup view, modeled on
// boringboredom/UEFI-Editor (tree navigation, suppression/flag/value editing, change
// log + edited-file export) but driven by the byte-validated binary parser instead of
// regexing ifrextractor verbose text. Advantages over the reference tool:
//   - prompts/help/options resolved from the real HII string packages (no TXT needed),
//   - every op field visible + editable at its exact blob offset (UEFI-Editor edits
//     only suppress-if End-op moves, AMITSE form ids, and setupdata access bytes),
//   - edits tracked as a changelog and exported as a patched blob (.bin) ready for
//     UEFITool re-insertion (same workflow as UEFI-Editor's download).
// Tree is lazy-built (33 MB blobs have 100k+ ops); editing is copy-on-write over the
// original bytes with undo. LZMA sections cannot be re-compressed here (decoder only),
// so export is blob+changelog; same-size byte patches would also apply in-place to
// uncompressed ROM sections.
using System.Globalization;
using System.Text;

namespace BiosEditor;

sealed class EditSpec
{
    public int Off;
    public int Size;
    public string Field = "";
    public string Kind = "hex"; // u8/u16/u32/u64/flags/bool/strid/hex/jump/retarget
    public string Note = "";
    public ushort Arg; // jump-target form id
}

static class HexU
{
    public static string ToHex(byte[] b) => ToHex(b, 0, b.Length);
    public static string ToHex(byte[] b, int off, int len)
    {
        var sb = new StringBuilder(len * 2 + 1);
        for (int i = 0; i < len; i++) sb.Append(b[off + i].ToString("X2"));
        return sb.ToString();
    }
    public static byte[] Slice(byte[] b, int off, int len)
    {
        var r = new byte[len];
        Array.Copy(b, off, r, 0, len);
        return r;
    }
    public static ulong Read(byte[] b, int off, int size)
    {
        ulong v = 0;
        for (int i = size - 1; i >= 0; i--) v = (v << 8) | b[off + i];
        return v;
    }
    public static byte[] Write(int size, ulong v)
    {
        var r = new byte[size];
        for (int i = 0; i < size; i++) { r[i] = (byte)(v & 0xFF); v >>= 8; }
        return r;
    }
    public static bool TryParseHex(string s, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        s = s.Replace(" ", "");
        if (s.Length == 0 || (s.Length & 1) != 0) return false;
        var b = new byte[s.Length / 2];
        for (int i = 0; i < b.Length; i++)
        {
            if (!byte.TryParse(s.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b[i]))
                return false;
        }
        bytes = b;
        return true;
    }
}

sealed partial class HiiEditorForm : Form
{
    // ---- document ----
    // Mutable, NOT readonly: LoadNew swaps the whole document in place when another
    // ROM/blob is opened while this window is alive (single-window app — one editor
    // window, many documents over its lifetime).
    byte[] _orig;
    byte[] _work;
    string _srcDesc;
    List<StringPackageRec> _strPkgs;
    List<FormPackageRec> _frmPkgs;
    SuppWhyIndex? _swIdx;   // lazy suppression-condition index (SwIdx below); nulled on document swap / browser rescan
    readonly Dictionary<ushort, string> _resolver = new();
    readonly Dictionary<FormPackageRec, TreeNode> _frmPkgNodes = new();

    sealed class EditRec { public int Off; public byte[] Prev = Array.Empty<byte>(); public byte[] New = Array.Empty<byte>(); public string Desc = ""; }
    readonly List<EditRec> _edits = new();
    string _baseStatus = "";

    // Image/color edits (Customize hub, Ctrl+I): BlobPatches in ORIGINAL-blob
    // coordinates, registered by the hub (ImageSwapForm swaps + ColorRecolorPanel
    // recolors) and handed to RomWriter.Rebuild on ROM save. The hub merges both
    // modules' patches into this shared list on every apply/clear.
    readonly List<RomWriter.BlobPatch> _imgPatches = new();
    // Gigabyte raw/freeform image swaps route to SPLICES and logo-type targets to
    // content replacement - NOT BlobPatches. Pulled from the hub at save time and merged
    // with the browser splices (SaveRom).
    List<SpliceEvent> _imgSplices = new();
    Dictionary<int, (byte[] Orig, byte[] New)> _imgLogoWork = new();
    // ROM-wide mode (target section has NO image slots): off-target image work,
    // keyed by owning-section offset - the section's PRISTINE decoded blob plus
    // section-local BlobPatches. SaveRom rebuilds each entry with Rebuild(rep,
    // sec, Orig, 0, empty, Patches) alongside the logo loop.
    Dictionary<int, (byte[] Orig, List<RomWriter.BlobPatch> Patches)> _imgSecWork = new();
    CustomizeForm? _imgForm;

    // Microcode swap (Microcode… dialog, Ctrl+M): the plan's RAW ops are pre-baked into
    // _ucodeBase (offset-neutral in-place splices over the PRISTINE _rom), and the
    // compressed-section ops (_ucodeSecOps) replay at Save ROM time over the final image
    // (after the main Rebuild + off-target loops), with a delta correction for in-session
    // edits inside the bound section. Re-applying replaces the whole bucket wholesale
    // (Plan always runs vs the pristine _rom, so it is idempotent). _ucodeLines keeps the
    // plan report for the changelog (Ctrl+L).
    byte[]? _ucodeBase;
    List<UcodeSwap.SecOp> _ucodeSecOps = new();
    int _ucodeSwaps;
    string _ucodeSrcName = "";
    List<string> _ucodeLines = new();
    UcodeSwapForm? _ucodeForm;

    // ---- ROM save context: set when this blob is a slice of a decoded ROM section.
    // _work (after splices/edits) is placed at _decOff inside the decoded section, and
    // RomWriter.Rebuild writes the whole ROM back out. Null/_secOff<0 => no ROM save.
    // Mutable for the same reason as the document fields above (LoadNew re-binds).
    byte[]? _rom;
    int _secOff;
    int _decOff;
    // File name of the ROM this document was opened from (null for standalone blobs /
    // sections without a ROM) — drives the window title; see SetTitle.
    string? _romName;

    // ---- UI ----
    readonly TreeView _tree = new();
    readonly DataGridView _fields = new();
    readonly TextBox _raw = new();
    readonly StatusStrip _status = new();
    readonly ToolStripStatusLabel _statusLabel = new();
    readonly ToolStripStatusLabel _statsChip = new();
    readonly Ui.PaneHeader _treeHdr = new() { Title = "STRUCTURE" };
    readonly Ui.PaneHeader _fieldsHdr = new() { Title = "DETAILS" };
    readonly Ui.PaneHeader _rawHdr = new() { Title = "RAW BYTES" };
    ToolStripButton? _browserBtn;
    // Toolbar handles for the document-swap flow: SyncRomButtons adds/removes the
    // ROM-scoped buttons live when LoadNew re-binds to a different ROM (or to none).
    ToolStrip? _bar;
    ToolStripButton? _saveBlobBtn, _saveRomBtn, _customizeBtn, _ucodeBtn;
    TreeNode? _selNode;
    IfrOp? _curOp;

    // ---- lazy-node tags ----
    sealed class StrPkgTag { public StringPackageRec R = null!; public bool Built; }
    sealed class FrmPkgTag { public FormPackageRec R = null!; public bool Built; }
    sealed class SetupTag { public FormPackageRec R = null!; public bool Built; public readonly Dictionary<ushort, TreeNode> FormIndex = new(); }
    sealed class AllOpsTag { public FormPackageRec R = null!; public bool Built; }
    sealed class StrEntryTag { public StringPackageRec Pkg = null!; public ushort Id; public string Text = ""; }

    // ---- TEMP DIAG (setup-tree expansion mystery: pkgNode.Expand() no-ops in the app but
    // works in a bare TreeView) - file log at C:\ai\uefitool\diag\tree_diag.log.
    // REMOVE once the expansion path is proven. ----
    static readonly object _diagLock = new();
    static int _diagSeq;
    readonly int _diagInst;
    void TDi(string m) {
        try {
            lock (_diagLock)
                File.AppendAllText(@"C:\ai\uefitool\diag\tree_diag.log",
                    $"[{Environment.TickCount64}] inst{_diagInst} {m}\r\n");
        } catch { }
    }

    public HiiEditorForm(byte[] blob, string srcDesc, List<StringPackageRec> strs, List<FormPackageRec> frms,
        byte[]? setupData = null, string setupDataDesc = "", byte[]? amitse = null, string amitseDesc = "", bool startBrowser = false,
        byte[]? rom = null, int secOff = -1, int decOff = 0, string? romName = null)
    {
        _diagInst = System.Threading.Interlocked.Increment(ref _diagSeq);
        _orig = blob; _work = blob; _srcDesc = srcDesc; _strPkgs = strs; _frmPkgs = frms;
        _rom = rom; _secOff = secOff; _decOff = decOff; _romName = romName;
        if (setupData != null) _setupDoc = new BlobDoc(setupData, setupDataDesc);
        if (amitse != null) _amitseDoc = new BlobDoc(amitse, amitseDesc);
        _baseStatus = $"{strs.Count:N0} string {(strs.Count == 1 ? "pkg" : "pkgs")}, {frms.Count:N0} form {(frms.Count == 1 ? "pkg" : "pkgs")}, {blob.Length:N0} bytes";
        BuildResolver();
        BuildUi();
        BuildRoot();
        TDi($"ctor: BuildRoot done treeKids={_tree.Nodes.Count} pkgMap={_frmPkgNodes.Count} treeDisposed={_tree.IsDisposed}");
        _statusLabel.Text = _baseStatus + " — double-click a field row to edit; expand a package to browse";
        ShowPlaceholder();
        if (startBrowser) BrowserStart();
    }

    // ================= single-window document switch =================
    // Opening another ROM/blob must load INTO the live editor window (one window per
    // app, like every mainstream editor) instead of spawning a second HiiEditorForm.
    // MainForm/TryOpen route through ConfirmSwitch (pre-scan gate) + LoadNew (swap).

    /// <summary>ROM-scoped toolbar buttons exist only while this document is bound to a
    /// ROM section (SaveRom/Customize need _rom+_secOff). After LoadNew re-binds, the
    /// availability can flip either way — add or remove the buttons live. Called from
    /// BuildUi (initial) and LoadNew (swap); insertion point = right after Save-blob.</summary>
    void SyncRomButtons()
    {
        if (_bar == null || _saveBlobBtn == null) return;
        bool can = _rom != null && _secOff >= 0;
        if (can && _saveRomBtn == null)
        {
            _saveRomBtn = MkBtn("Save ROM… (Ctrl+R)", (s, e) => SaveRom(), "Rebuild the whole ROM image and save it (Ctrl+R)", UiIcons.SaveRom);
            _customizeBtn = MkBtn("Customize… (Ctrl+I)", (s, e) => OpenCustomize(), "BIOS customization: image swaps, color recolor, fonts (Ctrl+I)", UiIcons.Customize);
            _ucodeBtn = MkBtn("Microcode… (Ctrl+M)", (s, e) => OpenUcodeSwap(), "Swap CPU microcode in from another UEFI ROM (Ctrl+M)", UiIcons.Microcode);
        }
        if (_saveRomBtn == null) return;
        bool has = _bar.Items.IndexOf(_saveRomBtn) >= 0;
        if (can && !has)
        {
            int at = _bar.Items.IndexOf(_saveBlobBtn) + 1;
            _bar.Items.Insert(at, _saveRomBtn);
            _bar.Items.Insert(at + 1, _customizeBtn!);
            _bar.Items.Insert(at + 2, _ucodeBtn!);
        }
        else if (!can && has)
        {
            _bar.Items.Remove(_ucodeBtn);
            _bar.Items.Remove(_customizeBtn);
            _bar.Items.Remove(_saveRomBtn);
        }
    }

    /// <summary>In-session work LoadNew would discard: field edits, browser suppression
    /// toggles (DeriveSplices counts only toggled-OFF supps — a pristine model yields 0),
    /// companion-doc edits (setupdata/AMITSE), image patches/splices/logo+section work.
    /// Mirrors SaveLog's tally plus the Gigabyte splice/logo buckets.</summary>
    int SessionWorkCount()
    {
        int evs = _bmodel != null ? Splicer.DeriveSplices(_bmodel).Count : 0;
        int sd = _setupDoc?.Edits.Count ?? 0, am = _amitseDoc?.Edits.Count ?? 0;
        int secImg = 0; foreach (var kv in _imgSecWork) secImg += kv.Value.Patches.Count;
        return _edits.Count + evs + sd + am + _imgPatches.Count + _imgSplices.Count + _imgLogoWork.Count + secImg + _ucodeSwaps;
    }

    /// <summary>Caller gate BEFORE replacing the document (Open ROM / section / blob):
    /// confirm discarding session work, since the old document's edits have nowhere to
    /// go once the window re-binds. Returns false => caller must abort the open and keep
    /// the current document (and, for the ROM flow, the untouched tree).</summary>
    public bool ConfirmSwitch(string what)
    {
        int n = SessionWorkCount();
        if (n == 0) return true;
        var r = MessageBox.Show(this,
            $"Switch to {what}?\n\nThis window holds {n} in-session change(s) (edits, suppression toggles, image work) " +
            "that switching will discard.\nSave first (Ctrl+S blob / Ctrl+R ROM) if you need them.",
            "UEFI Studio", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        return r == DialogResult.Yes;
    }

    /// <summary>Switch-mode no-bind notice: the newly opened file could not build an HII
    /// tree (legacy-only dump, metadata-only Setup modules, …), so this window KEEPS its
    /// current document. Without a notice the unchanged pane reads as "the tree did not
    /// update" — say what failed to bind and what is still on screen. Called from
    /// AutoBind.TryOpen when a live editor is being reused (the fresh-launch path shows
    /// the FFS-tree window with the verdict instead; the browser-failure exception path
    /// has its own MessageBox and does not double-notify).</summary>
    public void NotifyNoBind(string newFileName, string reason)
    {
        string cur = _romName ?? _srcDesc;
        MessageBox.Show(this,
            $"Could not open the HII editor tree for {newFileName}:\n{reason}\n\n" +
            $"The editor is still showing {cur}. The FFS-tree window lists what was found in {newFileName}.",
            "UEFI Studio", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>Replace the document IN PLACE — same window, same position/size, same
    /// HWND. Mirrors the constructor's build sequence for a fresh window, minus UI
    /// construction. Precondition: the caller ran ConfirmSwitch (or knows there is no
    /// work to lose). startBrowser=true re-opens the Form Browser like a fresh auto-open;
    /// false keeps the user's current browser state (rebuilds it if it was open, since
    /// the model references the old blob).</summary>
    public void LoadNew(byte[] blob, string srcDesc, List<StringPackageRec> strs, List<FormPackageRec> frms,
        byte[]? setupData = null, string setupDataDesc = "", byte[]? amitse = null, string amitseDesc = "",
        bool startBrowser = false, byte[]? rom = null, int secOff = -1, int decOff = 0, string? romName = null)
    {
        // The Customize hub holds offsets/decodings into the OLD document — close it
        // before the swap (its FormClosed hook nulls _imgForm; Close is synchronous).
        // Same for the Microcode dialog (its plan references the OLD ROM bytes).
        if (_imgForm != null) { _imgForm.Close(); _imgForm = null; }
        if (_ucodeForm != null) { _ucodeForm.Close(); _ucodeForm = null; }
        _imgBlob = null;
        _ucodeBase = null; _ucodeSecOps.Clear(); _ucodeSwaps = 0; _ucodeSrcName = ""; _ucodeLines.Clear();

        _orig = blob; _work = blob; _srcDesc = srcDesc; _romName = romName;
        _strPkgs = strs; _frmPkgs = frms;
        _rom = rom; _secOff = secOff; _decOff = decOff;
        _setupDoc = setupData != null ? new BlobDoc(setupData, setupDataDesc) : null;
        _amitseDoc = amitse != null ? new BlobDoc(amitse, amitseDesc) : null;

        _resolver.Clear(); BuildResolver();
        _swIdx = null; // new form packages -> rebuild the suppression index on first use
        _edits.Clear();
        _imgPatches.Clear(); _imgSplices.Clear(); _imgLogoWork.Clear(); _imgSecWork.Clear();
        _selNode = null; _curOp = null;
        _fields.Rows.Clear(); _raw.Clear();

        bool hadBrowser = _bPanel != null;
        BrowserTeardown(); // model/UI reference the old document — always rebuild or drop

        SetTitle();
        SyncRomButtons();
        _baseStatus = $"{strs.Count:N0} string {(strs.Count == 1 ? "pkg" : "pkgs")}, {frms.Count:N0} form {(frms.Count == 1 ? "pkg" : "pkgs")}, {blob.Length:N0} bytes";
        BuildRoot();
        ShowPlaceholder();
        UpdateStatus();
        _statusLabel.Text = _baseStatus + " — double-click a field row to edit; expand a package to browse";
        if (startBrowser || hadBrowser) BrowserStart();
        BringToFront(); Activate();
    }

    // ================= string resolution =================

    void BuildResolver()
    {
        // en-* packages first, then everything else; first writer wins (TryAdd).
        foreach (var p in _strPkgs)
            if (p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                foreach (var kv in p.Map) _resolver.TryAdd(kv.Key, kv.Value);
        foreach (var p in _strPkgs)
            foreach (var kv in p.Map) _resolver.TryAdd(kv.Key, kv.Value);
    }

    string Resolve(ushort id) => id == 0 ? "" : _resolver.TryGetValue(id, out var s) ? s : $"(str 0x{id:X4})";

    // ================= suppression readability (SuppWhy) =================

    // Lazy index over the current form packages (Qid -> question records, varstore names).
    // String ids are resolved live through Resolve, so renames show up without invalidation;
    // the index itself is rebuilt on document swap and browser rescan (new FormPackageRecs).
    SuppWhyIndex SwIdx => _swIdx ??= SuppWhyIndex.Build(_frmPkgs);

    // Locate an op inside its form package (for ShowOpDetail on suppress-if ops).
    (FormPackageRec Rec, int Idx)? FindOpPkg(IfrOp op)
    {
        foreach (var rec in _frmPkgs)
        {
            if (op.Offset < rec.Offset || op.Offset >= rec.Offset + rec.Length) continue;
            int k = rec.Ops.IndexOf(op);
            return k >= 0 ? (rec, k) : null;
        }
        return null;
    }

    string SuppCondText(IfrOp op)
    {
        var loc = FindOpPkg(op);
        if (loc == null) return "(owning package not found)";
        var r = SuppWhy.Describe(_work, loc.Value.Rec.Ops, loc.Value.Idx, SwIdx, Resolve, loc.Value.Rec.Offset);
        return SuppWhy.Text(r);
    }

    // ================= UI construction =================

    // Window title: app name first — when a ROM is loaded this editor IS the window the
    // user works in (the FFS tree stays hidden), so it must carry the UEFI Studio identity.
    // "HII/IFR editor" is a stable token the diag harness (shotwin/visionq/capture) matches
    // on; the tree window carries "FFS tree" so bare "UEFI Studio" queries stay unambiguous.
    void SetTitle() => Text = _romName != null
        ? $"UEFI Studio — {_romName} — HII/IFR editor"
        : $"UEFI Studio — HII/IFR editor — {_srcDesc}";

    void BuildUi()
    {
        SetTitle();
        ClientSize = new Size(1360, 820);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        Ui.DarkForm(this);

        // Per-pane identity accents on the header ticks (cyan/amber/blue).
        _treeHdr.Accent = Ui.Accent;
        _fieldsHdr.Accent = Ui.Accent2;
        _rawHdr.Accent = Ui.NodeBlue;

        // Primary toolbar: file-level actions + the browser toggle, grouped by
        // separator. The secondary browser tools (search, suppression toggles,
        // doc saves) live inside the Form Browser panel's own bar, so this row
        // stays short and scannable.
        var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        // Owner is assigned by Show(owner) — after this constructor — so the guard
        // runs at click time. When a ROM load auto-opened this editor and hid the
        // tree window, this is the only way back to ROM loading.
        bar.Items.Add(MkBtn("Open ROM… (Ctrl+O)", (s, e) =>
        {
            if (Owner is MainForm mf) mf.OpenRomFromEditor();
            else _statusLabel.Text = "Open ROM needs the FFS-tree window";
        }, "Open a BIOS image or a standalone HII blob (Ctrl+O)", UiIcons.OpenRom));
        _saveBlobBtn = MkBtn("Save edited blob… (Ctrl+S)", (s, e) => SaveBlob(), "Write the edited blob (with all edits applied) to a .bin (Ctrl+S)", UiIcons.SaveBlob);
        bar.Items.Add(_saveBlobBtn);
        _bar = bar;
        SyncRomButtons(); // ROM-scoped buttons (Save ROM / Customize) per this document's binding
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(MkBtn("Undo", (s, e) => Undo(), "Undo the last edit (in-session history)", UiIcons.Undo));
        bar.Items.Add(MkBtn("Re-scan", (s, e) => Reload(), "Re-parse the blob and rebuild the tree; edit history is kept", UiIcons.Scan));
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(MkBtn("Save changelog… (Ctrl+L)", (s, e) => SaveLog(), "Export a human-readable log of every edit made (Ctrl+L)", UiIcons.Doc));
        bar.Items.Add(new ToolStripSeparator());
        _browserBtn = MkBtn("Form Browser (Ctrl+B)", (s, e) => ToggleBrowser(), "Toggle the human-readable form browser (Ctrl+B)", UiIcons.Panel);
        bar.Items.Add(_browserBtn);
        Ui.DarkBar(bar);

        void KeyHandler(object? s, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.O && Owner is MainForm mf) { mf.OpenRomFromEditor(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.S) { SaveBlob(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.L) { SaveLog(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.B) { ToggleBrowser(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.R && _rom != null && _secOff >= 0) { SaveRom(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.I && _rom != null && _secOff >= 0) { OpenCustomize(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.M && _rom != null && _secOff >= 0) { OpenUcodeSwap(); e.Handled = true; }
        }
        KeyDown += KeyHandler;

        // Outer layout: top toolbar, bottom status strip, center = [tree | split | detail+raw].
        var split = new SplitContainer { Dock = DockStyle.Fill, BackColor = Ui.Bg, SplitterWidth = 5 };
        // SplitContainer panels default to the light SystemColors.Control — it leaks
        // through the 1px seams between docked children as bright lines.
        split.Panel1.BackColor = Ui.Panel;
        split.Panel2.BackColor = Ui.Panel;
        // Min sizes and SplitterDistance must wait until layout has sized the
        // container: headless construction runs before any message pump, and even
        // the Panel2MinSize setter recomputes SplitterDistance against current Width.
        Load += (_, _) =>
        {
            split.Panel1MinSize = 260;
            split.Panel2MinSize = 480;
            int maxDist = split.Width - split.Panel2MinSize - split.SplitterWidth;
            if (maxDist >= split.Panel1MinSize)
                split.SplitterDistance = Math.Min(500, maxDist);
        };

        // Left pane: tree with its own header strip.
        split.Panel1.Controls.Add(_tree);
        _tree.Dock = DockStyle.Fill;
        Ui.DarkTree(_tree);
        _tree.Font = Ui.UIFont;
        Ui.LazyGlyph = n => n.Tag is StrPkgTag or FrmPkgTag or SetupTag or AllOpsTag;
        split.Panel1.Controls.Add(_treeHdr);
        _treeHdr.Dock = DockStyle.Top;

        // Right pane: details grid over a raw-bytes box, each with a header.
        split.Panel2.Controls.Add(_fields);
        _fields.Dock = DockStyle.Fill;
        Ui.DarkGrid(_fields);
        _fields.ReadOnly = true;
        _fields.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _fields.MultiSelect = false;
        _fields.Columns.Add(Ui.GridCol("Field", 190));
        _fields.Columns.Add(Ui.GridCol("Value", 210));
        _fields.Columns.Add(Ui.GridCol("Hex", 150));
        _fields.Columns.Add(Ui.GridCol("Offset", 100));
        _fields.Columns.Add(Ui.GridCol("Note", 470));
        _fields.CellDoubleClick += Fields_DoubleClick;
        split.Panel2.Controls.Add(_rawHdr);
        _rawHdr.Dock = DockStyle.Bottom;
        // The OS draws the FixedSingle TextBox border light gray (100,100,100) even
        // in dark mode — a bright seam under the RAW BYTES heading. A borderless
        // box inside a 1px-Padding panel shows the panel's BackColor as a
        // palette-colored frame instead (top edge omitted: _rawHdr's hairline is
        // the separator there).
        var _rawWrap = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 201,
            BackColor = Ui.Border,
            Padding = new Padding(1, 0, 1, 1),
        };
        split.Panel2.Controls.Add(_rawWrap);
        _raw.Dock = DockStyle.Fill;
        _rawWrap.Controls.Add(_raw);
        _raw.Multiline = true;
        _raw.ReadOnly = true;
        _raw.ScrollBars = ScrollBars.Both;
        _raw.WordWrap = false;
        Ui.DarkText(_raw);
        _raw.BorderStyle = BorderStyle.None; // after DarkText — it sets FixedSingle
        _raw.Font = Ui.MonoFont;
        split.Panel2.Controls.Add(_fieldsHdr);
        _fieldsHdr.Dock = DockStyle.Top;

        UpdateEmptyHints();

        Controls.Add(split);
        Controls.Add(bar);
        Controls.Add(_status);
        _bStat = new ToolStripStatusLabel("");
        _status.Items.Add(_statusLabel);
        _status.Items.Add(_bStat);
        _status.Items.Add(_statsChip);
        Ui.DarkBar(_status);
        _statusLabel.ForeColor = Ui.Muted;
        _bStat.ForeColor = Ui.Dim;
        _bStat.Alignment = ToolStripItemAlignment.Right;
        _statsChip.ForeColor = Ui.Dim;
        _statsChip.Alignment = ToolStripItemAlignment.Right;
        _tree.BeforeExpand += Tree_BeforeExpand;
        _tree.AfterSelect += Tree_AfterSelect;
    }

    // ---- live context shown in pane headers / status chip ----

    void UpdateEmptyHints()
    {
        _fieldsHdr.Status = _curOp != null ? $"{IfrOpcodes.Name(_curOp.Code)} @ 0x{_curOp.Offset:X8}" : (_selNode != null ? _selNode.Text : "");
        _rawHdr.Status = _curOp != null ? $"{_curOp.Length} bytes" : (_selNode != null ? "package text" : "");
        _statsChip.Text = _edits.Count > 0 ? $"{_edits.Count} unsaved edit(s)" : "";
        // amber = "unsaved writes" — matches the Accent2 write color used across the app
        _statsChip.ForeColor = _edits.Count > 0 ? Ui.Accent2 : Ui.Dim;
    }

    // ---- empty-state placeholder rows (shown when no node is selected) ----

    void ShowPlaceholder()
    {
        _fields.Rows.Clear();
        _raw.Clear();
        int r0 = _fields.Rows.Add("Nothing selected", "", "", "", "");
        _fields.Rows[r0].DefaultCellStyle.ForeColor = Ui.Dim;
        int r1 = _fields.Rows.Add("Expand a package on the left, then select an item here", "", "", "", "");
        _fields.Rows[r1].DefaultCellStyle.ForeColor = Ui.Dim;
        int r2 = _fields.Rows.Add("Double-click a value row to edit it (edits are undoable)", "", "", "", "");
        _fields.Rows[r2].DefaultCellStyle.ForeColor = Ui.Dim;
        _raw.Text = "(no raw bytes — select an item in the tree)";
    }

    static ToolStripButton MkBtn(string text, EventHandler h, string tip = "", Image? icon = null)
    {
        var b = new ToolStripButton(text) { DisplayStyle = icon == null ? ToolStripItemDisplayStyle.Text : ToolStripItemDisplayStyle.ImageAndText, ToolTipText = tip == "" ? text : tip, Image = icon, ImageScaling = ToolStripItemImageScaling.None };
        b.Click += h;
        return b;
    }

    void BuildRoot()
    {
        _frmPkgNodes.Clear();
        _tree.BeginUpdate();
        try
        {
            _tree.Nodes.Clear();
            var root = new TreeNode($"HII content — {_srcDesc}") { ForeColor = Ui.NodeGreen };
            var sNode = new TreeNode($"Strings — {_strPkgs.Count:N0} {(_strPkgs.Count == 1 ? "package" : "packages")}") { ForeColor = Ui.NodeBlue };
            foreach (var p in _strPkgs)
            {
                var n = new TreeNode($"pkg @0x{p.Offset:X8} [{p.Language}] {p.Map.Count:N0} strings") { Tag = new StrPkgTag { R = p } };
                sNode.Nodes.Add(n);
            }
            var fNode = new TreeNode($"Forms — {_frmPkgs.Count:N0} {(_frmPkgs.Count == 1 ? "package" : "packages")}") { ForeColor = Ui.NodeRed };
            foreach (var r in _frmPkgs)
            {
                var n = new TreeNode($"pkg @0x{r.Offset:X8} — {r.Ops.Count:N0} ops, {r.UsedStrings} string ids") { Tag = new FrmPkgTag { R = r } };
                fNode.Nodes.Add(n);
                _frmPkgNodes[r] = n;
            }
            root.Nodes.Add(sNode);
            root.Nodes.Add(fNode);
            _tree.Nodes.Add(root);
            root.Expand();
            TDi($"BuildRoot: root='{root.Text}' rootKids={root.Nodes.Count} treeHash={_tree.GetHashCode()}");
            foreach (var kv in _frmPkgNodes)
                TDi($"  frmPkg map: hash={kv.Value.GetHashCode()} text='{kv.Value.Text}' parent='{kv.Value.Parent?.Text}' parentHash={kv.Value.Parent?.GetHashCode().ToString() ?? "null"}");
        }
        finally { _tree.EndUpdate(); }
    }

    // ================= lazy tree =================

    void Tree_BeforeExpand(object? sender, TreeViewCancelEventArgs e)
    {
        TDi($"BeforeExpand: node='{e.Node?.Text}' tag={e.Node?.Tag?.GetType().Name ?? "null"} nodeHash={e.Node?.GetHashCode().ToString() ?? "null"}");
        switch (e.Node?.Tag)
        {
            case StrPkgTag t when !t.Built:
                t.Built = true;
                FillStrPkg(e.Node, t.R);
                break;
            case FrmPkgTag t when !t.Built:
                t.Built = true;
                FillFrmPkg(e.Node, t.R);
                break;
            case SetupTag t when !t.Built:
                t.Built = true;
                BuildSetupTree(e.Node, t.R, t.FormIndex);
                break;
            case AllOpsTag t when !t.Built:
                t.Built = true;
                FillAllOps(e.Node, t.R);
                break;
        }
    }

    void FillStrPkg(TreeNode node, StringPackageRec pkg)
    {
        node.Nodes.Clear();
        foreach (var kv in pkg.Map.OrderBy(k => k.Key))
            node.Nodes.Add(new TreeNode($"{kv.Key,4:X4}  {Trunc(kv.Value, 90)}") { Tag = new StrEntryTag { Pkg = pkg, Id = kv.Key, Text = kv.Value } });
    }

    void FillFrmPkg(TreeNode node, FormPackageRec rec)
    {
        node.Nodes.Add(new TreeNode("Setup tree (curated hierarchy)") { Tag = new SetupTag { R = rec } });
        node.Nodes.Add(new TreeNode($"All ops ({rec.Ops.Count:N0})") { Tag = new AllOpsTag { R = rec } });
    }

    void BuildSetupTree(TreeNode parent, FormPackageRec rec, Dictionary<ushort, TreeNode> formIndex)
    {
        var stack = new List<TreeNode> { parent };
        int oi = -1;
        foreach (var op in rec.Ops)
        {
            oi++;
            if (op.Code == 0x29)
            {
                if (stack.Count > 1) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            if (!IsCurated(op.Code) && !op.ScopeStart) continue;
            var node = new TreeNode(MakeLabel(op)) { Tag = op, ForeColor = OpColor(op.Code) };
            if (SuppWhy.IsSuppressIfCode(op.Code))
            {
                // hover the [SuppressIf]/[GrayOutIf]/… node to read WHAT it is suppressed by
                var rr = SuppWhy.Describe(_work, rec.Ops, oi, SwIdx, Resolve, rec.Offset);
                string tip = SuppWhy.Text(rr);
                if (tip.Length <= 240) node.ToolTipText = tip;
            }
            stack[stack.Count - 1].Nodes.Add(node);
            if (op.Code == 0x01 && op.F?.FormId is ushort fid && !formIndex.ContainsKey(fid))
                formIndex[fid] = node;
            if (op.ScopeStart) stack.Add(node);
        }
    }

    void FillAllOps(TreeNode node, FormPackageRec rec)
    {
        node.Nodes.Clear();
        foreach (var op in rec.Ops)
        {
            var n = new TreeNode($"{op.Offset:X8}  {MakeLabel(op)}");
            n.Tag = op;
            string tip = IfrOps.RawHex(op, _work);
            if (tip.Length <= 240) n.ToolTipText = tip;
            node.Nodes.Add(n);
        }
    }

    static bool IsCurated(byte code) =>
        code is 0x01 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 or 0x07 or 0x08 or 0x09 or
        0x0A or 0x0C or 0x0D or 0x0E or 0x0F or 0x10 or 0x11 or 0x19 or 0x1A or 0x1B or
        0x1C or 0x1E or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x5B or 0x5C or 0x63;

    static Color OpColor(byte code) => code switch
    {
        0x0E => Ui.NodeGreen,
        0x01 => Ui.NodeBlue,
        0x0F => Ui.NodeCyan,
        0x0A or 0x19 or 0x1E or 0x10 or 0x11 or 0x63 => Ui.NodeGray,
        0x24 or 0x26 => Ui.NodeBrown,
        _ => Ui.NodeText,
    };

    static string QfMark(byte qf)
    {
        var sb = new StringBuilder();
        if ((qf & 1) != 0) sb.Append("S");
        if ((qf & 2) != 0) sb.Append("G");
        if ((qf & 4) != 0) sb.Append("D");
        if ((qf & 8) != 0) sb.Append("H");
        return sb.ToString();
    }

    string MakeLabel(IfrOp op)
    {
        var f = op.F;
        string QfSuffix() => f?.QFlags is byte qf && qf != 0 ? $" [{QfMark(qf)}]" : "";
        switch (op.Code)
        {
            case 0x0E: return f?.FsTitle is ushort t ? $"FormSet: {Resolve(t)}" : "FormSet";
            case 0x01: return f?.TitleStringId is ushort ti
                ? $" {Resolve(ti)}" + (f.FormId is ushort fid ? $" [Form 0x{fid:X4}]" : "")
                : "(form)";
            case 0x0F: return f?.Psid is ushort ps
                ? $" {Resolve(ps)}" + (f.RefFid is ushort rf ? $" → Form 0x{rf:X4}" : "")
                : "(ref)";
            case 0x05: case 0x06: case 0x07: case 0x1A: case 0x1B: case 0x1C: case 0x23:
                return f?.Psid is ushort p2 ? $" {Resolve(p2)} ({IfrOpcodes.Name(op.Code)})" + QfSuffix() : $"({IfrOpcodes.Name(op.Code)})" + QfSuffix();
            case 0x08:
                return f?.Psid is ushort p8 ? $" {Resolve(p8)} (Password)" + QfSuffix() : "(Password)" + QfSuffix();
            case 0x09:
                return f?.OptionStringId is ushort os ? (Resolve(os) == "" ? "(option)" : $" {Resolve(os)}") + " = " + FmtTv(f.TvTag ?? (byte)0, f.TvValue) : "(option) = ?";
            case 0x5B: return "Default = " + FmtTv(f?.TvTag ?? (byte)0, f?.TvValue);
            case 0x0A: return "[SuppressIf]";
            case 0x19: return "[GrayOutIf]";
            case 0x1E: return "[DisableIf]";
            case 0x10: return "[NoSubmitIf]" + (f?.ErrorStringId is ushort e10 && e10 != 0 ? $" {Resolve(e10)}" : "");
            case 0x11: return "[InconsistentIf]" + (f?.ErrorStringId is ushort e11 && e11 != 0 ? $" {Resolve(e11)}" : "");
            case 0x63: return "[WarningIf]" + (f?.WarnStringId is ushort w && w != 0 ? $" {Resolve(w)}" : "");
            case 0x24: return "VarStore" + (f?.VsName ?? "") + $" (id {f?.VsId})";
            case 0x26: return "VarStore" + (f?.VsName ?? "") + $" (id {f?.VsId})";
            case 0x02: return f?.SubtitlePrompt is ushort sp ? $" {Resolve(sp)}" : "(subtitle)";
            case 0x03: return f?.TextPrompt is ushort tp ? $" {Resolve(tp)}" : "(text)";
            case 0x0C: return f?.Prompt is ushort ac ? $" {Resolve(ac)} [Action]" : "[Action]";
            case 0x0D: return f?.Prompt is ushort rp ? $" {Resolve(rp)} [Reset]" : "[Reset]";
            default: return $"{IfrOpcodes.Name(op.Code)} @0x{op.Offset:X8}";
        }
    }

    string FmtTv(byte tag, object? v)
    {
        switch (tag)
        {
            case 0x00: return v is byte b0 ? b0.ToString() : "?";
            case 0x01: return v is ushort u16v ? u16v.ToString() : "?";
            case 0x02: return v is uint u32v ? u32v.ToString() : "?";
            case 0x03: return v is ulong u64v ? u64v.ToString() : (v is not null ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "?" : "?");
            case 0x04: return v is bool bv ? (bv ? "true" : "false") : "?";
            case 0x05: return v is HiiFields.TimeT tt ? $"{tt.H:00}:{tt.M:00}:{tt.S:00}" : "?";
            case 0x06: return v is HiiFields.DateT dt ? $"{dt.Year:0000}-{dt.Month:00}-{dt.Day:00}" : "?";
            case 0x07: return v is ushort sid ? $"\"{Trunc(Resolve(sid), 40)}\"" : "?";
            case 0x08: return "(other)";
            case 0x09: return "(undefined)";
            case 0x0A: return v is ushort aid ? $"action {aid}" : "?";
            case 0x0B: return v is byte[] buf ? $"buffer({buf.Length})" : "?";
            case 0x0C: return "(hii-ref)";
            default: return "?";
        }
    }

    static string TvTagName(byte tag) => tag switch
    {
        0x00 => "uint8", 0x01 => "uint16", 0x02 => "uint32", 0x03 => "uint64",
        0x04 => "bool", 0x05 => "time", 0x06 => "date", 0x07 => "string-id",
        0x08 => "other", 0x09 => "undefined", 0x0A => "action-id", 0x0B => "buffer",
        0x0C => "hii-ref", _ => "unknown",
    };

    public static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n) + "…";

    // ================= detail pane =================

    // Root "HII content" node and the Strings/Forms aggregates get a package
    // summary instead of the blank grid or the plain placeholder.
    void ShowAggregate(TreeNode node)
    {
        switch (node.Text)
        {
            case var t when t.StartsWith("HII content"):
                AddInfo(_fields, "Source", _srcDesc);
                AddInfo(_fields, "String packages", _strPkgs.Count.ToString("N0"));
                AddInfo(_fields, "Form packages", _frmPkgs.Count.ToString("N0"));
                AddInfo(_fields, "Blob size", $"{_orig.Length:N0} bytes");
                AddInfo(_fields, "Next", "Expand Strings or Forms, then pick a package");
                _raw.Text = "(no raw bytes — select a package in the tree)";
                break;
            case var t when t.StartsWith("Strings"):
                AddInfo(_fields, "Type", "HII string packages (SIBT)");
                AddInfo(_fields, "Packages", _strPkgs.Count.ToString("N0"));
                AddInfo(_fields, "Next", "Expand a package to see its strings");
                _raw.Text = "(no raw bytes — select a package in the tree)";
                break;
            case var t when t.StartsWith("Forms"):
                AddInfo(_fields, "Type", "HII form packages (IFR)");
                AddInfo(_fields, "Packages", _frmPkgs.Count.ToString("N0"));
                AddInfo(_fields, "Next", "Expand a package, then pick Setup tree or All ops");
                _raw.Text = "(no raw bytes — select a package in the tree)";
                break;
            default:
                _fields.Rows.Clear();
                ShowPlaceholder();
                break;
        }
    }

    void Tree_AfterSelect(object? sender, TreeViewEventArgs e)
    {
        Console.Error.WriteLine($"DBG AfterSelect: '{e.Node?.Text}' tag={e.Node?.Tag?.GetType().Name ?? "null"}");
        _selNode = e.Node;
        _curOp = e.Node?.Tag as IfrOp;
        _fields.SuspendLayout();
        try
        {
            UpdateEmptyHints();
            _fields.Rows.Clear();
            _raw.Clear();
            if (e.Node == null) { ShowPlaceholder(); return; }
            switch (e.Node.Tag)
            {
                case IfrOp op:
                    ShowOpDetail(op);
                    break;
                case StrEntryTag se:
                    AddInfo(_fields, "StringId", $"0x{se.Id:X4} ({se.Id})");
                    AddInfo(_fields, "Text", se.Text);
                    AddInfo(_fields, "Package", $"@0x{se.Pkg.Offset:X8} [{se.Pkg.Language}]");
                    _raw.Text = se.Text;
                    break;
                case StrPkgTag sp:
                    AddInfo(_fields, "Type", "HII string package (SIBT)");
                    AddInfo(_fields, "Offset", $"0x{sp.R.Offset:X8}");
                    AddInfo(_fields, "Length", $"{sp.R.Length:N0} bytes");
                    AddInfo(_fields, "Language", sp.R.Language);
                    AddInfo(_fields, "Strings", sp.R.Map.Count.ToString("N0"));
                    var sbStr = new StringBuilder();
                    foreach (var kv in sp.R.Map.OrderBy(k => k.Key).Take(200))
                        sbStr.AppendLine($"{kv.Key,4:X4}  {kv.Value}");
                    _raw.Text = sbStr.ToString();
                    break;
                case FrmPkgTag fp:
                    AddInfo(_fields, "Type", "HII form package (IFR)");
                    AddInfo(_fields, "Offset", $"0x{fp.R.Offset:X8}");
                    AddInfo(_fields, "Length", $"{fp.R.Length:N0} bytes");
                    AddInfo(_fields, "Ops", fp.R.Ops.Count.ToString("N0"));
                    AddInfo(_fields, "String ids", fp.R.UsedStrings.ToString("N0"));
                    var sbOps = new StringBuilder();
                    foreach (var op in fp.R.Ops.Take(400))
                        sbOps.AppendLine($"{op.Offset:X8}  {MakeLabel(op)}");
                    _raw.Text = sbOps.ToString();
                    break;
                case SetupTag st:
                    AddInfo(_fields, "View", "curated setup hierarchy (forms/questions/ref/varstore)");
                    AddInfo(_fields, "Forms indexed", st.FormIndex.Count.ToString("N0"));
                    break;
                case AllOpsTag:
                    AddInfo(_fields, "View", "flat op list — select an op to see its fields");
                    break;
                default:
                    // Root "HII content" node and the Strings/Forms aggregates:
                    // summarize the packages in it instead of a bare blank grid.
                    ShowAggregate(e.Node);
                    break;
            }
        }
        finally { _fields.ResumeLayout(); }
    }

    void ShowOpDetail(IfrOp op)
    {
        AddInfo(_fields, "Opcode", $"{IfrOpcodes.Name(op.Code)} (0x{op.Code:X2})");
        AddInfo(_fields, "Blob offset", $"0x{op.Offset:X8}");
        AddInfo(_fields, "Length", op.Length.ToString() + (op.ScopeStart ? " (scope start)" : ""));
        if (op.HasData) AddInfo(_fields, "Data", $"{op.DataLen} bytes @ 0x{op.DataOff:X8}");
        AddInfo(_fields, "Parsed", op.F != null ? "yes" : "no (fields unavailable)");
        BuildFieldRows(_fields, op);
        if (SuppWhy.IsSuppressIfCode(op.Code))
        {
            var loc = FindOpPkg(op);
            if (loc != null)
            {
                var rr = SuppWhy.Describe(_work, loc.Value.Rec.Ops, loc.Value.Idx, SwIdx, Resolve, loc.Value.Rec.Offset);
                AddInfo(_fields, "Condition", SuppWhy.Text(rr));
                AddInfo(_fields, "Condition shape",
                    $"{rr.CondLen} op(s) — {(rr.ScopedHead ? "scoped" : "bare")} head {IfrOpcodes.Name(rr.HeadCode)} (0x{rr.HeadCode:X2})" +
                    (rr.Ok ? "" : $" — {rr.FailReason}"));
            }
        }
        string raw = IfrOps.RawHex(op, _work);
        _raw.Text = raw.Length > 4000 ? raw.Substring(0, 4000) + "…" : raw;
    }

    void AddInfo(DataGridView lv, string field, string value)
    {
        int ri = lv.Rows.Add(field, value, "", "", "");
        lv.Rows[ri].DefaultCellStyle.ForeColor = Ui.Muted;
    }

    void AddField(DataGridView lv, string field, int off, int size, string kind, string note)
    {
        if (off < 0 || size <= 0 || off + size > _work.Length) return;
        byte[] cur = HexU.Slice(_work, off, size);
        string hexFull = HexU.ToHex(cur);
        string hex = hexFull.Length <= 64 ? hexFull : hexFull.Substring(0, 64) + $"…(+{hexFull.Length / 2 - 32} B)";
        if (kind == "strid" && size == 2)
        {
            ushort id = (ushort)HexU.Read(cur, 0, 2);
            note += id == 0 ? "  \"\"" : $"  \"{Trunc(Resolve(id), 100)}\"";
        }
        int ri = lv.Rows.Add(field, FormatVal(kind, cur), hex, $"0x{off:X8}", note);
        lv.Rows[ri].Tag = new EditSpec { Off = off, Size = size, Field = field, Kind = kind, Note = note };
    }

    static string FormatVal(string kind, byte[] cur)
    {
        switch (kind)
        {
            case "u8": return cur[0].ToString();
            case "u16": return ((ushort)HexU.Read(cur, 0, 2)).ToString();
            case "u32": return ((uint)HexU.Read(cur, 0, 4)).ToString();
            case "u64": return HexU.Read(cur, 0, cur.Length).ToString();
            case "bool": return cur[0] != 0 ? "true" : "false";
            case "strid": return ((ushort)HexU.Read(cur, 0, 2)).ToString();
            case "flags": return $"0x{cur[0]:X2} ({cur[0]})";
            case "retarget": return cur.Length >= 2 ? $"0x{((ushort)HexU.Read(cur, 0, 2)):X4}" : HexU.ToHex(cur);
            default:
            {
                int n = Math.Min(cur.Length, 24);
                return HexU.ToHex(cur, 0, n) + (n < cur.Length ? "…" : "");
            }
        }
    }

    void AddQuestionPrefix(DataGridView lv, int d, HiiFields f)
    {
        if (f.Psid != null) AddField(lv, "PromptStringId", d, 2, "strid", "question prompt");
        if (f.Hsid != null) AddField(lv, "HelpStringId", d + 2, 2, "strid", "question help");
        if (f.Qid != null) AddField(lv, "QuestionId", d + 4, 2, "u16", "");
        if (f.Vsid != null) AddField(lv, "VarStoreId", d + 6, 2, "u16", "");
        if (f.Vsin != null) AddField(lv, "VarStoreInfo", d + 8, 2, "u16", "");
        if (f.QFlags != null) AddField(lv, "QuestionFlags", d + 10, 1, "flags", "bit0 SuppressIf · bit1 GrayOutIf · bit2 DisableIf · bit3 HelpEdits");
    }

    void AddTvRows(DataGridView lv, IfrOp op, int valOff)
    {
        int tagOff = valOff - 1;
        if (tagOff < 0 || tagOff >= _work.Length) return;
        byte tag = _work[tagOff];
        int dataEnd = op.DataOff + op.DataLen;
        switch (tag)
        {
            case 0x00: AddField(lv, "TypeValue u8", valOff, 1, "u8", ""); break;
            case 0x01: AddField(lv, "TypeValue u16", valOff, 2, "u16", ""); break;
            case 0x02: AddField(lv, "TypeValue u32", valOff, 4, "u32", ""); break;
            case 0x03: AddField(lv, "TypeValue u64", valOff, 8, "u64", ""); break;
            case 0x04: AddField(lv, "TypeValue bool", valOff, 1, "bool", ""); break;
            case 0x05: AddField(lv, "TypeValue time", valOff, 3, "hex", "hh:mm:ss"); break;
            case 0x06: AddField(lv, "TypeValue date", valOff, 4, "hex", "year u16 + month + day"); break;
            case 0x07: AddField(lv, "TypeValue str-id", valOff, 2, "strid", ""); break;
            case 0x0A: AddField(lv, "TypeValue action-id", valOff, 2, "u16", "action id"); break;
            case 0x0B:
            {
                int n = dataEnd - valOff;
                if (n > 0) AddField(lv, "TypeValue buffer", valOff, n, "hex", $"buffer ({n} bytes)");
                break;
            }
            case 0x0C:
            {
                int n = dataEnd - valOff;
                if (n > 0) AddField(lv, "TypeValue hii-ref", valOff, n, "hex", "HII reference record");
                break;
            }
            default:
                AddInfo(lv, "TypeValue", "no value bytes (tag 0x08/0x09 or empty)");
                break;
        }
    }

    void BuildFieldRows(DataGridView lv, IfrOp op)
    {
        var f = op.F;
        int d = op.DataOff;
        if (f == null)
        {
            AddInfo(lv, "Fields", "unavailable — edit the raw Data row only");
        }
        else
        {
            switch (op.Code)
            {
                case 0x01:
                    if (f.FormId != null) AddField(lv, "FormId", d, 2, "u16", "menu form id (target of Ref/AMITSE)");
                    if (f.TitleStringId != null) AddField(lv, "TitleStringId", d + 2, 2, "strid", "form title prompt");
                    break;
                case 0x02:
                    if (f.SubtitlePrompt != null) AddField(lv, "SubtitlePrompt", d, 2, "strid", "");
                    if (f.SubtitleHelp != null) AddField(lv, "SubtitleHelp", d + 2, 2, "strid", "");
                    if (f.SubtitleFlags != null) AddField(lv, "SubtitleFlags", d + 4, 1, "flags", "");
                    break;
                case 0x03:
                    if (f.TextPrompt != null) AddField(lv, "TextPrompt", d, 2, "strid", "");
                    if (f.TextHelp != null) AddField(lv, "TextHelp", d + 2, 2, "strid", "");
                    if (f.TextId != null) AddField(lv, "TextStringId", d + 4, 2, "strid", "text body");
                    break;
                case 0x04:
                    if (f.ImageId != null) AddField(lv, "ImageId", d, 2, "strid", "");
                    break;
                case 0x05: case 0x06: case 0x07: case 0x1A: case 0x1B:
                    AddQuestionPrefix(lv, d, f);
                    if (f.Flags != null) AddField(lv, "Flags", d + 11, 1, "u8", "bits0-1 select cond-group element size: 0=1B 1=2B 2=4B 3=8B");
                    if ((op.Code == 0x05 || op.Code == 0x07) && f.G0 != null && f.GrpSize > 0)
                    {
                        int gs = f.GrpSize;
                        string gk = gs == 1 ? "u8" : gs == 2 ? "u16" : gs == 4 ? "u32" : "u64";
                        // The 3-value group is the MinMaxStep triple for BOTH 0x05 and 0x07
                        // (ifrextractor Rust: MinMaxStepData8/16/32/64, rendered "Size/Min/Max/Step").
                        AddField(lv, "Min", d + 12, gs, gk, "range low (MinMaxStep[0])");
                        if (f.G1 != null) AddField(lv, "Max", d + 12 + gs, gs, gk, "range high (MinMaxStep[1])");
                        if (f.G2 != null) AddField(lv, "Step", d + 12 + 2 * gs, gs, gk, "increment (MinMaxStep[2])");
                    }
                    break;
                case 0x08:
                    AddQuestionPrefix(lv, d, f);
                    if (f.MinSize != null) AddField(lv, "MinSize", d + 11, 2, "u16", "");
                    if (f.MaxSize != null) AddField(lv, "MaxSize", d + 13, 2, "u16", "");
                    break;
                case 0x09:
                    if (f.OptionStringId != null) AddField(lv, "OptionStringId", d, 2, "strid", "choice prompt");
                    if (f.Flags != null) AddField(lv, "OptionFlags", d + 2, 1, "u8", "");
                    if (f.TvTag != null)
                    {
                        AddField(lv, "TypeValue tag", d + 3, 1, "u8", $"parsed as {TvTagName(f.TvTag.Value)}");
                        AddTvRows(lv, op, d + 4);
                    }
                    break;
                case 0x0C:
                    if (f.Prompt != null) AddField(lv, "Prompt", d, 2, "strid", "");
                    if (f.Help != null) AddField(lv, "Help", d + 2, 2, "strid", "");
                    if (f.EqQuestionId != null) AddField(lv, "EqQuestionId", d + 4, 2, "u16", "");
                    if (f.Vsid != null) AddField(lv, "VarStoreId", d + 6, 2, "u16", "");
                    if (f.Vsin != null) AddField(lv, "VarStoreInfo", d + 8, 2, "u16", "");
                    if (f.QFlags != null) AddField(lv, "QFlags", d + 10, 1, "flags", "bit0 SuppressIf · bit1 GrayOutIf · bit2 DisableIf · bit3 HelpEdits");
                    if (f.ConfigStringId != null) AddField(lv, "ConfigStringId", d + 12, 2, "strid", "");
                    break;
                case 0x0D:
                    if (f.Prompt != null) AddField(lv, "Prompt", d, 2, "strid", "");
                    if (f.Help != null) AddField(lv, "Help", d + 2, 2, "strid", "");
                    if (f.ResetDefaultId != null) AddField(lv, "ResetDefaultId", d + 4, 2, "u16", "");
                    break;
                case 0x0E:
                    if (f.FsTitle != null) AddField(lv, "FsTitle", d + 16, 2, "strid", "formset title");
                    if (f.FsHelp != null) AddField(lv, "FsHelp", d + 18, 2, "strid", "formset help");
                    if (f.FsFlags != null) AddField(lv, "FsFlags", d + 20, 1, "u8", "bits0-1 = number of class guids");
                    AddInfo(lv, "FormSetGuid", f.FormSetGuid?.ToString() ?? "?");
                    break;
                case 0x0F:
                    AddQuestionPrefix(lv, d, f);
                    if (f.RefFid is ushort fid)
                    {
                        AddField(lv, "RefFormId", d + 11, 2, "retarget", "target form — double-click to retarget (pick by id/title)");
                        int ji = lv.Rows.Add("Go to form", $"Form 0x{fid:X4}", "", "", "double-click to jump");
                        lv.Rows[ji].DefaultCellStyle.ForeColor = Ui.Accent;
                        lv.Rows[ji].Tag = new EditSpec { Off = d + 11, Size = 2, Field = "RefFormId", Kind = "jump", Arg = fid, Note = "target form" };
                    }
                    if (f.RefRQid != null) AddField(lv, "RefRQid", d + 13, 2, "u16", "");
                    if (f.RefFsg != null) AddField(lv, "RefFsg", d + 15, 16, "hex", "formset guid");
                    if (f.RefDpid != null) AddField(lv, "RefDpid", d + 31, 2, "u16", "display-relation op");
                    break;
                case 0x1C:
                    AddQuestionPrefix(lv, d, f);
                    if (f.StrMinSize != null) AddField(lv, "StrMinSize", d + 11, 1, "u8", "");
                    if (f.StrMaxSize != null) AddField(lv, "StrMaxSize", d + 12, 1, "u8", "");
                    if (f.Flags != null) AddField(lv, "Flags", d + 13, 1, "u8", "");
                    break;
                case 0x23:
                    AddQuestionPrefix(lv, d, f);
                    if (f.U8Val != null) AddField(lv, "MaxContainers", d + 11, 1, "u8", "");
                    if (f.Flags != null) AddField(lv, "Flags", d + 12, 1, "u8", "");
                    break;
                case 0x10: case 0x11:
                    if (f.ErrorStringId != null) AddField(lv, "ErrorStringId", d, 2, "strid", "");
                    break;
                case 0x5B:
                    if (f.ResetDefaultId != null) AddField(lv, "ResetDefaultId", d, 2, "u16", "");
                    if (f.TvTag != null)
                    {
                        AddField(lv, "TypeValue tag", d + 2, 1, "u8", $"parsed as {TvTagName(f.TvTag.Value)}");
                        AddTvRows(lv, op, d + 3);
                    }
                    break;
                case 0x5C:
                    if (f.U16Val != null) AddField(lv, "NameStringId", d, 2, "strid", "");
                    if (f.ResetDefaultId != null) AddField(lv, "ResetDefaultId", d + 2, 2, "u16", "");
                    break;
                case 0x24:
                    AddField(lv, "VarStoreGuid", d, 16, "hex", "");
                    if (f.VsId != null) AddField(lv, "VsId", d + 16, 2, "u16", "");
                    if (f.VsSize != null) AddField(lv, "VsSize", d + 18, 2, "u16", "");
                    AddInfo(lv, "VarStoreName", f.VsName ?? "?");
                    break;
                case 0x25:
                    if (f.VsId != null) AddField(lv, "VsId", d, 2, "u16", "");
                    AddField(lv, "VarStoreGuid", d + 2, 16, "hex", "");
                    break;
                case 0x26:
                    if (f.VsId != null) AddField(lv, "VsId", d, 2, "u16", "");
                    AddField(lv, "VarStoreGuid", d + 2, 16, "hex", "");
                    if (f.VsEfiAttrs != null) AddField(lv, "EfiAttributes", d + 18, 4, "u32", "");
                    if (f.VsSize != null) AddField(lv, "VsSize", d + 22, 2, "u16", "");
                    AddInfo(lv, "VarStoreName", f.VsName ?? "?");
                    break;
                case 0x27:
                    if (f.VsDevicePathId != null) AddField(lv, "VsDevicePathId", d, 2, "strid", "");
                    break;
                case 0x2B: case 0x2C:
                    if (f.VsId != null) AddField(lv, "VsId", d, 2, "u16", "");
                    if (f.VsInfo != null) AddField(lv, "VsInfo", d + 2, 2, "u16", "");
                    if (f.VsType != null) AddField(lv, "VsType", d + 4, 1, "u8", "");
                    break;
            }
        }
        if (op.HasData && op.DataLen > 0)
            AddField(lv, "Data (raw payload)", d, op.DataLen, "hex", "whole op payload — hex edit, length must stay constant");
    }

    // ================= edit engine =================

    void Fields_DoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _fields.Rows.Count) return;
        if (_fields.Rows[e.RowIndex].Tag is not EditSpec spec) return;
        if (spec.Kind == "jump")
        {
            if (_curOp != null) GotoForm(_curOp, spec.Arg);
            return;
        }
        if (spec.Kind == "retarget")
        {
            RetargetRefField(spec);
            return;
        }
        if (spec.Off < 0 || spec.Size <= 0 || spec.Off + spec.Size > _work.Length) return;
        byte[] cur = HexU.Slice(_work, spec.Off, spec.Size);
        using var dlg = new EditDialog(spec, cur, Resolve);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string oldHex = HexU.ToHex(cur), newHex = HexU.ToHex(dlg.NewBytes);
        if (oldHex == newHex) { _statusLabel.Text = "No change"; return; }
        ApplyEdit(spec.Off, dlg.NewBytes, $"{spec.Field}: {oldHex} -> {newHex}");
    }

    // The RefFormId field row opens the destination picker (id + title list, raw-id
    // fallback). With no browser model loaded (or an empty one) it falls back to the
    // plain u16 dialog — the row stays editable in editor-only mode. When the model IS
    // loaded, the ref mirror (q.Fid + ReferencedIn) is kept in sync like EditRefTarget.
    void RetargetRefField(EditSpec spec)
    {
        if (spec.Off < 0 || spec.Size != 2 || spec.Off + 2 > _work.Length) return;
        byte[] cur = HexU.Slice(_work, spec.Off, 2);
        ushort cf = (ushort)HexU.Read(cur, 0, 2);
        var forms = _bmodel?.Forms;
        if (forms == null || forms.Count == 0)
        {
            var u16 = new EditSpec { Off = spec.Off, Size = 2, Field = spec.Field, Kind = "u16", Note = spec.Note };
            using var dlg0 = new EditDialog(u16, cur, Resolve);
            if (dlg0.ShowDialog(this) != DialogResult.OK) return;
            string oHex = HexU.ToHex(cur), nHex = HexU.ToHex(dlg0.NewBytes);
            if (oHex == nHex) { _statusLabel.Text = "No change"; return; }
            ApplyEdit(spec.Off, dlg0.NewBytes, $"{spec.Field}: {oHex} -> {nHex}");
            return;
        }
        string curName = forms.FirstOrDefault(x => x.Fid == cf)?.Name ?? "";
        using var dlg = new FormTargetDialog($"Retarget {spec.Field} — destination form", cf, curName, forms);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        ushort nf = dlg.TargetFid;
        byte[] nb = HexU.Write(2, nf);
        string oldHex = HexU.ToHex(cur), newHex = HexU.ToHex(nb);
        if (oldHex == newHex) { _statusLabel.Text = "No change"; return; }
        ApplyEdit(spec.Off, nb, $"{spec.Field}: {oldHex} -> {newHex}");
        if (_bmodel != null && _curOp != null)
            foreach (var fo in _bmodel.Forms)
                foreach (var q in fo.Questions)
                    if (q.Kind == BKind.Ref && q.Op is IfrOp op && op.DataOff + 11 == spec.Off)
                    {
                        q.Fid = nf;
                        if (q.Form != null)
                        {
                            var oldT = _bmodel.Forms.FirstOrDefault(x => x.Fid == cf);
                            if (oldT != null) oldT.ReferencedIn.Remove(q.Form.Fid);
                            var newT = _bmodel.Forms.FirstOrDefault(x => x.Fid == nf);
                            if (newT != null && !newT.ReferencedIn.Contains(q.Form.Fid)) newT.ReferencedIn.Add(q.Form.Fid);
                        }
                        break;
                    }
        _statusLabel.Text = $"IFR 0x{spec.Off:X8}: ref target 0x{cf:X4} -> 0x{nf:X4}{(dlg.TargetName.Length > 0 ? $" ({Trunc(dlg.TargetName, 40)})" : "")}";
    }

    void ApplyEdit(int off, byte[] nb, string desc)
    {
        if (off < 0 || nb.Length == 0 || off + nb.Length > _work.Length) return;
        if (ReferenceEquals(_work, _orig)) _work = (byte[])_orig.Clone();
        var prev = HexU.Slice(_work, off, nb.Length);
        Array.Copy(nb, 0, _work, off, nb.Length);
        _edits.Add(new EditRec { Off = off, Prev = prev, New = HexU.Slice(nb, 0, nb.Length), Desc = desc });
        UpdateStatus();
        RefreshAffected(off, nb.Length);
    }

    void RefreshAffected(int off, int len)
    {
        var op = _curOp;
        if (op != null && _selNode != null && off < op.Offset + op.Length && op.Offset < off + len)
        {
            _selNode.Text = op.Code == 0x29 ? "[End]" : MakeLabel(op);
            Tree_AfterSelect(this, new TreeViewEventArgs(_selNode));
        }
    }

    void Undo()
    {
        if (_edits.Count == 0)
        {
            // fall through to bound companion docs (setupdata / AMITSE) if the IFR blob has nothing pending
            if (_amitseDoc is { Edits.Count: > 0 } am && (_setupDoc == null || _setupDoc.Edits.Count == 0))
            {
                var ae = am.Edits[am.Edits.Count - 1]; // capture before Undo pops it — the model mirror fixup needs off/prev
                if (am.Undo()) { _statusLabel.Text = $"Undid last AMITSE edit ({am.Edits.Count} remaining)"; FixupModelAfterUndo(ae.Off, ae.Prev, inAmitse: true); BrowserRefreshGrid(); return; }
            }
            if (_setupDoc is { Edits.Count: > 0 } sd && (_amitseDoc == null || _amitseDoc.Edits.Count == 0))
            {
                if (sd.Undo()) { _statusLabel.Text = $"Undid last setupdata edit ({sd.Edits.Count} remaining)"; BrowserRefreshGrid(); return; }
            }
            _statusLabel.Text = "Nothing to undo";
            return;
        }
        var e = _edits[_edits.Count - 1];
        _edits.RemoveAt(_edits.Count - 1);
        Array.Copy(e.Prev, 0, _work, e.Off, e.Prev.Length);
        UpdateStatus();
        RefreshAffected(e.Off, e.Prev.Length);
        ResyncStrings(e.Off, e.Prev.Length); // re-derives string maps/names if the edit touched a string package
        FixupModelAfterUndo(e.Off, e.Prev, inAmitse: false); // ref/menu retarget mirrors follow the bytes back
        _statusLabel.Text = $"Undid last edit ({_edits.Count} remaining)";
    }

    // ================= export =================

    void SaveBlob()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Save edited blob",
            FileName = "edited.bin",
            Filter = "Binary blob (*.bin)|*.bin|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(DialogDir.RomDir),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        byte[] outBytes = _work;
        string note = $"{_edits.Count} edit(s)";
        if (_bmodel != null)
        {
            var evs = Splicer.DeriveSplices(_bmodel);
            if (evs.Count > 0)
            {
                var (mat, warns) = Splicer.Materialize(_work, evs);
                foreach (var w in warns) _statusLabel.Text = $"splice warning: {w}";
                outBytes = mat;
                note += $"; {evs.Count / 2} unsuppressed via 29 02 splice ({mat.Length - _work.Length:+#;-#;0} bytes)";
            }
        }
        _imgForm?.ResyncImageSplices();
        int secImg = 0; foreach (var kv in _imgSecWork) secImg += kv.Value.Patches.Count;
        if (_imgPatches.Count > 0) note += $"; {_imgPatches.Count} image edit(s) NOT included (ROM save only)";
        if (secImg > 0) note += $"; {secImg} off-target image edit(s) NOT included (ROM save only)";
        int csd = _setupDoc?.Edits.Count ?? 0, cam = _amitseDoc?.Edits.Count ?? 0;
        if (csd + cam > 0) note += $"; {csd} setupdata + {cam} AMITSE edit(s) NOT in this blob (separate sections — Ctrl+R writes them back into the ROM, or use Save setupdata…/Save AMITSE…)";
        File.WriteAllBytes(dlg.FileName, outBytes);
        _statusLabel.Text = $"Saved {outBytes.Length:N0} bytes → {dlg.FileName} ({note}; re-insert via UEFITool)";
    }

    // Whole-ROM save: places _work (with browser splices derived from _bmodel) back at
    // _decOff inside the decoded section, re-encodes LZMA, rebuilds the outer FV body,
    // then writes the companion docs (SetupData/AMITSE) back into their own sections
    // when those were re-encodable at bind time (menu retargets / fingerprint edits —
    // the BlobDoc write-back mapping TryOpen attached). Unmappable companion sections
    // (raw / inner-file candidates) stay blob-export-only, as noted in the status line.
    void SaveRom()
    {
        if (_rom == null || _secOff < 0)
        {
            _statusLabel.Text = "ROM save unavailable: this blob was not opened from a decoded ROM section";
            return;
        }
        var evs = _bmodel != null ? Splicer.DeriveSplices(_bmodel) : new List<SpliceEvent>();
        // Merge image splices (Gigabyte raw/freeform swaps) into the browser splice set.
        // Last-wins per Off, mirroring RouteSwapOut; image splices are added after the
        // browser's so an image splice on the same Off wins.
        // COORDINATES: Rebuild shifts EVERY event by +_decOff (browser splices are in
        // _work coords). The hub scans the FULL decoded section, so image splice Offs
        // are already full-blob coords - pre-shift them by -_decOff so Rebuild's shift
        // lands them back on blob coords (decOff==0 whole-blob bind => no-op). Without
        // this the event sits _decOff bytes past its region, Materialize's prev check
        // fails, and the splice is SILENTLY SKIPPED (prev-mismatch warning only): the
        // F4b save wrote input-identical bytes with the swap queued. BlobPatch offsets
        // need no conversion - Rebuild applies them in original-blob coords unshifted.
        _imgForm?.ResyncImageSplices();
        foreach (var e in _imgSplices)
        {
            var ev = new SpliceEvent { Off = e.Off - _decOff, Prev = e.Prev, Next = e.Next, Desc = e.Desc };
            int dup = evs.FindIndex(x => x.Off == ev.Off);
            if (dup >= 0) evs[dup] = ev; else evs.Add(ev);
        }
        evs.Sort((a, b) => a.Off.CompareTo(b.Off));
        _statusLabel.Text = $"Rebuilding ROM (walk + re-encode, a few seconds)…";
        UseWaitCursor = true;
        Application.DoEvents(); // flush the status text before the blocking rebuild
        RomWriter.Report rep;
        string ucodeNote = "", companion = "";
        // Microcode RAW ops are pre-baked into _ucodeBase (offset-neutral in-place
        // splices over the pristine _rom) - they never disturb the bound section's
        // bytes (raw hits sit outside every decoded payload), so the main Rebuild
        // runs on the ucode base when one is queued.
        byte[] baseRom = _ucodeBase ?? _rom;
        try
        {
            rep = RomWriter.Rebuild(baseRom, _secOff, _work, _decOff, evs, _imgPatches.Count > 0 ? _imgPatches : null);
            // Companion docs (SetupData/AMITSE): the bind-time write-back mapping
            // (BlobDoc.SecRomOff/DecOff/CanRomWrite, attached by TryOpen) lets these
            // same-size patches go back into their OWN sections — menu retargets
            // (AMITSE form ids) and fingerprint edits then reach the flashed image
            // instead of dying with the session. Sequential Rebuilds compose; gap
            // mode keeps section sizes, so the offsets the image/logo loops use
            // stay valid (same sequencing caveat as those loops — a companion doc
            // never grows, only the main section can shift later bytes). Sections
            // that were not re-encodable at bind time (raw / inner-file candidates)
            // stay blob-export-only; each companion fails independently.
            int compIn = 0, compSkip = 0;
            foreach (var doc in new[] { _setupDoc, _amitseDoc })
            {
                if (doc == null || doc.Edits.Count == 0) continue;
                if (!doc.CanRomWrite || doc.SecRomOff < 0) { compSkip += doc.Edits.Count; continue; }
                try
                {
                    rep = RomWriter.Rebuild(rep.Rom, doc.SecRomOff, doc.Work, doc.DecOff, new List<SpliceEvent>());
                    foreach (var w in rep.Warnings) Console.WriteLine("romsave warn: " + w);
                    compIn += doc.Edits.Count;
                }
                catch (Exception ex)
                {
                    compSkip += doc.Edits.Count;
                    Console.WriteLine($"romsave companion skip ({doc.Desc}): {ex.Message}");
                }
            }
            if (compIn + compSkip > 0)
                companion = $" | companion docs: {compIn} edit(s) written back" +
                    (compSkip > 0 ? $", {compSkip} skipped (section not re-encodable / rebuild failed)" : "");
            // ROM-wide off-target image work: per-owning-section Rebuilds over the
            // already-rebuilt ROM. Each entry carries that section's PRISTINE decoded
            // blob (GallerySwap commits regions in place, so clearing a swap must
            // rebuild from the pristine base) + the section-local patch list. Gap mode
            // keeps section sizes, so offsets stay valid across sequential rebuilds -
            // same sequencing caveat as the logo loop (a GROWN section shifts bytes
            // after it; warnings surface that).
            foreach (var (sec, sw) in _imgSecWork)
            {
                rep = RomWriter.Rebuild(rep.Rom, sec, sw.Orig, 0, new List<SpliceEvent>(), sw.Patches);
                foreach (var w in rep.Warnings) Console.WriteLine("romsave warn: " + w);
            }
            // Logo-type image targets: content-replacement Rebuilds over the rebuilt ROM.
            // The target section lies before the blob target and gap mode keeps section
            // sizes, so the section offset stays valid (a GROWN shift only moves bytes
            // AFTER the blob) - same sequencing as the CLI ImageSwapMode orchestrator.
            foreach (var (logoSec, lv) in _imgLogoWork)
            {
                rep = RomWriter.Rebuild(rep.Rom, logoSec, lv.New, 0, new List<SpliceEvent>(), null);
                foreach (var w in rep.Warnings) Console.WriteLine("romsave warn: " + w);
            }
            // Microcode compressed-section replay (last writer wins - ucode spans are
            // blind writes over the final image). deltaOf corrects op coordinates for
            // in-session edits/splices that land BEFORE the span inside the BOUND
            // section; ops on other sections assume those sections were not grown by
            // the off-target loops (same caveat class as _imgSecWork sequencing).
            if (_ucodeBase != null && _ucodeSecOps.Count > 0)
            {
                int bSec = _secOff, bDec = _decOff;
                var ulog = new List<string>();
                byte[] romNow = UcodeSwap.ApplySecOps(rep.Rom, _ucodeSecOps,
                    op => op.SecOff == bSec ? UcodeSpanDelta(op, evs) : 0,
                    ulog);
                rep.Rom = romNow;
                foreach (var w in ulog) Console.WriteLine("ucode warn: " + w);
                ucodeNote = $" | microcode: {_ucodeSwaps} swap(s) from {_ucodeSrcName}";
            }
            else if (_ucodeBase != null)
                ucodeNote = $" | microcode: {_ucodeSwaps} swap(s) from {_ucodeSrcName} (raw, pre-baked)";
        }
        catch (Exception ex)
        {
            UseWaitCursor = false;
            _statusLabel.Text = "ROM save failed: " + ex.Message;
            return;
        }
        UseWaitCursor = false;
        using (var dlg = new SaveFileDialog
        {
            Title = "Save edited ROM",
            // Default = the loaded file's FULL name + ".edited.ROM" — version-suffixed
            // extensions (.F4b, .170, .CAP) carry board/version meaning and must not
            // be stripped (GetFileNameWithoutExtension would eat them).
            FileName = DialogDir.RomPath.Length > 0
                ? Path.GetFileName(DialogDir.RomPath) + ".edited.ROM"
                : "bios.saved.ROM",
            Filter = "BIOS images (*.ROM)|*.ROM|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(DialogDir.RomDir),
        })
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) { UpdateStatus(); return; }
            File.WriteAllBytes(dlg.FileName, rep.Rom);
            string warnNote = rep.Warnings.Count > 0 ? $" | {rep.Warnings.Count} warning(s), first: {rep.Warnings[0]}" : "";
            _statusLabel.Text = $"Saved ROM {rep.Rom.Length:N0} bytes → {dlg.FileName} ({rep.Desc}{companion}{ucodeNote}{warnNote})";
            foreach (var w in rep.Warnings) Console.WriteLine("romsave warn: " + w);
        }
    }

    // Customize hub (Ctrl+I). NOTE: the editor's _orig is the carved Setup blob, NOT
    // the whole decoded section — image slots live across the FULL section blob, so
    // this decodes that section itself (once, cached) and the hub scans it. Slot/patch
    // offsets are in full-decoded-blob coordinates; RomWriter.Rebuild translates them
    // through acted splice deltas at save time (same coordinate space as `full` there).
    byte[]? _imgBlob;

    byte[]? DecodeTargetSection()
    {
        // Decode just this one section via the shared FfSecDecode helper (full codec
        // set: type-01 Tiano/EFI11/AMI-LZMA/LZMAF86/RAW + GUID LZMA/Tiano/AMD-Zlib,
        // census-verified on the 14-ROM matrix). A full FfWalker walk would decode
        // every section in the image just for this.
        if (_rom == null || _secOff < 0) return null;
        var dec = FfSecDecode.Decode(_rom, _secOff, out string? codec, out string? warn, out _);
        if (dec != null) Console.WriteLine($"decode-target: 0x{_secOff:X8} codec={codec} -> {dec.Length:N0} B");
        else Console.Error.WriteLine($"decode-target: 0x{_secOff:X8}: {warn}");
        return dec;
    }

    void OpenCustomize()
    {
        if (_rom == null || _secOff < 0)
        {
            _statusLabel.Text = "Customize needs a ROM-opened blob (this one is standalone)";
            return;
        }
        if (_imgForm != null) { _imgForm.Activate(); return; }
        try
        {
            if (_imgBlob == null)
            {
                _statusLabel.Text = $"Decoding ROM section 0x{_secOff:X8} for the customization scan…";
                Application.DoEvents();
                _imgBlob = DecodeTargetSection();
                if (_imgBlob == null)
                {
                    _statusLabel.Text = $"Customization scan failed: 0x{_secOff:X8} is not a decodable section (see console)";
                    return;
                }
            }
            _imgForm = new CustomizeForm(_imgBlob, $"ROM section 0x{_secOff:X8} decoded ({_imgBlob.Length:N0} B)", _imgPatches, () => SaveRom(), _rom, _secOff);
            _imgForm.SetEditorSpliceTarget(_imgSplices, _imgLogoWork, _imgSecWork);
            _imgForm.FormClosed += (_, _) => _imgForm = null;
            _imgForm.Show(this);
        }
        catch (Exception ex)
        {
            _imgForm = null;
            _statusLabel.Text = "Customization scan failed: " + ex.Message;
        }
    }

    // ================= microcode swap (Ctrl+M) =================

    void OpenUcodeSwap()
    {
        if (_rom == null || _secOff < 0)
        {
            _statusLabel.Text = "Microcode swap needs a ROM-opened blob (this one is standalone)";
            return;
        }
        if (_ucodeForm != null) { _ucodeForm.Activate(); return; }
        try
        {
            // The dialog plans against the PRISTINE _rom (never the edited _work blob -
            // microcode lives outside the decoded payload, so edits cannot affect it).
            _ucodeForm = new UcodeSwapForm(_rom, _romName ?? "ROM", ApplyUcodeSwap);
            _ucodeForm.FormClosed += (_, _) => _ucodeForm = null;
            _ucodeForm.Show(this);
        }
        catch (Exception ex)
        {
            _ucodeForm = null;
            _statusLabel.Text = "Microcode dialog failed: " + ex.Message;
        }
    }

    /// <summary>Queue a microcode swap plan (from UcodeSwapForm). Wholesale replacement:
    /// every plan runs against the pristine _rom, so applying another source simply
    /// swaps the bucket - idempotent by construction.</summary>
    public void ApplyUcodeSwap(UcodeSwap.SwapResult r, string srcName)
    {
        if (r.NoOp)
        {
            // Wholesale semantics: a no-op source also REPLACES any queued plan.
            _ucodeBase = null; _ucodeSecOps.Clear(); _ucodeSwaps = 0; _ucodeSrcName = "";
            _statusLabel.Text = $"Microcode: {srcName} adds no newer covering containers - no microcode work queued";
            return;
        }
        _ucodeBase = r.Rom;
        _ucodeSecOps = r.SecOps;
        _ucodeSwaps = r.Swaps;
        _ucodeSrcName = srcName;
        _ucodeLines = r.Lines;
        _statusLabel.Text = $"Microcode: {r.Swaps} swap(s) queued from {srcName}" +
            (r.SecOps.Count > 0 ? $" ({r.SecOps.Count} compressed section op(s))" : " (raw splices)") +
            " - applies on Save ROM (Ctrl+R)";
    }

    // Byte delta that in-session work introduces BEFORE a ucode op's span, inside the
    // bound section (op coordinates are pristine-decode coords; _edits and the merged
    // splice list are _work coords). An event whose whole old range ends at or before
    // the span shifts everything after it by (new - old). Events later SKIPPED by
    // Materialize's prev-check are still counted here - a mild over-count, same caveat
    // class as the splice prev-mismatch warnings.
    int UcodeSpanDelta(UcodeSwap.SecOp op, List<SpliceEvent> evs)
    {
        int spanWork = op.SpanStart - _decOff;
        int d = 0;
        foreach (var e in _edits) if (e.Off + e.Prev.Length <= spanWork) d += e.New.Length - e.Prev.Length;
        foreach (var ev in evs) if (ev.Off + ev.Prev.Length <= spanWork) d += ev.Next.Length - ev.Prev.Length;
        return d;
    }

    void SaveLog()
    {
        _imgForm?.ResyncImageSplices();
        var evs = _bmodel != null ? Splicer.DeriveSplices(_bmodel) : new List<SpliceEvent>();
        int sdEdits = _setupDoc?.Edits.Count ?? 0, amEdits = _amitseDoc?.Edits.Count ?? 0;
        int secImg = 0; foreach (var kv in _imgSecWork) secImg += kv.Value.Patches.Count;
        if (_edits.Count == 0 && evs.Count == 0 && sdEdits == 0 && amEdits == 0 && _imgPatches.Count == 0 && secImg == 0 && _ucodeBase == null)
        {
            _statusLabel.Text = "No modifications have been done.";
            return;
        }
        using var dlg = new SaveFileDialog
        {
            Title = "Save changelog",
            FileName = "changelog.txt",
            Filter = "Text file (*.txt)|*.txt|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(DialogDir.RomDir),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        int total = _edits.Count + evs.Count + sdEdits + amEdits + _imgPatches.Count + secImg + _ucodeSwaps;
        var sb = new StringBuilder();
        sb.AppendLine("HII edit changelog");
        sb.AppendLine($"Source: {_srcDesc}");
        sb.AppendLine($"Blob size: {_work.Length:N0} bytes");
        sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Edits: {total} (IFR {_edits.Count}, splices {evs.Count}, setupdata {sdEdits}, AMITSE {amEdits}, image edits {_imgPatches.Count}{(secImg > 0 ? $" + {secImg} off-target" : "")}{(_ucodeSwaps > 0 ? $", microcode {_ucodeSwaps}" : "")})");
        sb.AppendLine();
        int i = 1;
        if (_edits.Count > 0)
        {
            sb.AppendLine("== IFR blob edits ==");
            foreach (var e in _edits)
                sb.AppendLine($"[{i++}] {PkgDesc(e.Off)}: {e.Desc} @ blob+0x{e.Off:X8}: {HexU.ToHex(e.Prev)} -> {HexU.ToHex(e.New)} ({e.New.Length} byte(s))");
            sb.AppendLine();
        }
        if (evs.Count > 0)
        {
            sb.AppendLine("== Suppression splices (unsuppressed at save time; applied when saving the blob) ==");
            foreach (var ev in evs)
                sb.AppendLine($"[{i++}] {ev.Desc} ({(ev.Prev.Length > 0 ? $"{ev.Prev.Length} byte(s) deleted" : $"{ev.Next.Length} byte(s) inserted")})");
            sb.AppendLine();
        }
        if (sdEdits > 0)
        {
            sb.AppendLine("== setupdata blob edits ==");
            foreach (var e in _setupDoc!.Edits)
                sb.AppendLine($"[{i++}] {_setupDoc.Desc}+0x{e.Off:X8}: {HexU.ToHex(e.Prev)} -> {HexU.ToHex(e.New)} — {e.Desc}");
            sb.AppendLine();
        }
        if (amEdits > 0)
        {
            sb.AppendLine("== AMITSE blob edits ==");
            foreach (var e in _amitseDoc!.Edits)
                sb.AppendLine($"[{i++}] {_amitseDoc.Desc}+0x{e.Off:X8}: {HexU.ToHex(e.Prev)} -> {HexU.ToHex(e.New)} — {e.Desc}");
            sb.AppendLine();
        }
        if (_imgPatches.Count > 0)
        {
            sb.AppendLine("== Image/color edits (applied on ROM save; NOT part of the blob export) ==");
            foreach (var p in _imgPatches.OrderBy(p => p.Off))
                sb.AppendLine($"[{i++}] {p.What} @ blob+0x{p.Off:X8}: {p.Data.Length:N0} framed byte(s)");
            sb.AppendLine();
        }
        if (secImg > 0)
        {
            sb.AppendLine("== Off-target image edits (ROM-wide mode; each section rebuilt on ROM save) ==");
            foreach (var kv in _imgSecWork.OrderBy(x => x.Key))
                foreach (var p in kv.Value.Patches)
                    sb.AppendLine($"[{i++}] {p.What} @ sec 0x{kv.Key:X8} +0x{p.Off:X8}: {p.Data.Length:N0} framed byte(s)");
            sb.AppendLine();
        }
        if (_ucodeBase != null)
        {
            sb.AppendLine($"== Microcode swaps (source: {_ucodeSrcName}; applied on ROM save) ==");
            foreach (var l in _ucodeLines) sb.AppendLine(l);
            sb.AppendLine();
        }
        sb.AppendLine("To apply: Save ROM (Ctrl+R) rebuilds the whole image — the IFR section body always, and the");
        sb.AppendLine("setupdata/AMITSE sections too when they were re-encodable at load (menu retargets and");
        sb.AppendLine("fingerprint edits are written back automatically; otherwise re-insert those blobs by hand).");
        sb.AppendLine("Then re-flash. LZMA-compressed sections are re-compressed on ROM save when sizes change");
        sb.AppendLine("(this tool now encodes LZMA).");
        File.WriteAllText(dlg.FileName, sb.ToString());
        _statusLabel.Text = $"Changelog ({total} edit(s)) saved → {dlg.FileName}";
    }

    string PkgDesc(int off)
    {
        foreach (var r in _frmPkgs)
            if (off >= r.Offset && off < r.Offset + r.Length) return $"form pkg @0x{r.Offset:X8}";
        foreach (var p in _strPkgs)
            if (off >= p.Offset && off < p.Offset + p.Length) return $"string pkg @0x{p.Offset:X8} [{p.Language}]";
        return "outside packages";
    }

    // ================= re-scan / navigation =================

    void Reload()
    {
        _statusLabel.Text = "Re-scanning edited blob…";
        byte[] blob = _work;
        Task.Run(() =>
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var strs = HiiScan.ScanStrings(blob);
                var frms = HiiScan.ScanForms(blob);
                sw.Stop();
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    _strPkgs = strs;
                    _frmPkgs = frms;
                    _swIdx = null; // new packages -> rebuild the suppression index on first use
                    _resolver.Clear();
                    BuildResolver();
                    _selNode = null;
                    _curOp = null;
                    _fields.Rows.Clear();
                    _raw.Clear();
                    BuildRoot();
                    ShowPlaceholder();
                    _baseStatus = $"{strs.Count} string pkgs, {frms.Count} form pkgs, {blob.Length:N0} bytes — re-scan {sw.ElapsedMilliseconds} ms";
                    UpdateStatus();
                    _statusLabel.Text = $"Re-scan done: {strs.Count} string pkgs, {frms.Count} form pkgs ({sw.ElapsedMilliseconds} ms) — edit history kept";
                });
            }
            catch (Exception ex)
            {
                if (!IsDisposed) BeginInvoke(() => _statusLabel.Text = $"Re-scan failed: {ex.Message}");
            }
        });
    }

    void GotoForm(IfrOp fromOp, ushort fid)
    {
        FormPackageRec? rec = null;
        foreach (var r in _frmPkgs)
            if (fromOp.Offset >= r.Offset && fromOp.Offset < r.Offset + r.Length) { rec = r; break; }
        if (rec == null || !_frmPkgNodes.TryGetValue(rec, out var pkgNode))
        {
            _statusLabel.Text = $"Form 0x{fid:X4}: containing package not in tree";
            return;
        }
        if (!pkgNode.IsExpanded) pkgNode.Expand(); // fires BeforeExpand -> FillFrmPkg
        TreeNode? setupNode = null;
        foreach (TreeNode c in pkgNode.Nodes)
            if (c.Tag is SetupTag) { setupNode = c; break; }
        if (setupNode == null) { _statusLabel.Text = $"Form 0x{fid:X4}: setup tree not built"; return; }
        var stTag = (SetupTag)setupNode.Tag!;
        if (!stTag.Built)
        {
            stTag.Built = true;
            BuildSetupTree(setupNode, stTag.R, stTag.FormIndex);
        }
        if (stTag.FormIndex.TryGetValue(fid, out var target))
        {
            setupNode.Expand();
            target.EnsureVisible();
            _tree.SelectedNode = target;
            _statusLabel.Text = $"Jumped to Form 0x{fid:X4}";
        }
        else
            _statusLabel.Text = $"Form 0x{fid:X4} not found in this package";
    }

    // Browser -> editor handoff: focus the structure tree on the form package that
    // owns `fo` (expand, build the setup tree, select the form node). Mirrors GotoForm
    // but locates the package via the browser model's PkgOff instead of an IfrOp.
    public void EditorFocusForm(BForm fo)
    {
        FormPackageRec? rec = null;
        foreach (var r in _frmPkgs)
            if (fo.PkgOff >= r.Offset && fo.PkgOff < r.Offset + r.Length) { rec = r; break; }
        if (rec == null || !_frmPkgNodes.TryGetValue(rec, out var pkgNode))
        {
            _statusLabel.Text = $"Form 0x{fo.Fid:X4}: containing package not in tree";
            return;
        }
        bool wasExp = pkgNode.IsExpanded;
        TDi($"EF-pre: rec=0x{rec.Offset:X8} wasExp={wasExp} pkgHash={pkgNode.GetHashCode()} parent='{pkgNode.Parent?.Text}' parentHash={pkgNode.Parent?.GetHashCode().ToString() ?? "null"} gp='{pkgNode.Parent?.Parent?.Text}' ggp='{pkgNode.Parent?.Parent?.Parent?.Text}' treeKids={_tree.Nodes.Count} treeDisposed={_tree.IsDisposed} treeHash={_tree.GetHashCode()}");
        if (!pkgNode.IsExpanded) pkgNode.Expand(); // fires BeforeExpand -> FillFrmPkg
        TDi($"EF-post: nowExp={pkgNode.IsExpanded} kids={pkgNode.Nodes.Count}");
        TreeNode? setupNode = null;
        foreach (TreeNode c in pkgNode.Nodes)
            if (c.Tag is SetupTag) { setupNode = c; break; }
        if (setupNode == null)
        {
            // TEMP DIAG
            _statusLabel.Text = $"DBG rec=0x{rec.Offset:X8} wasExp={wasExp} nowExp={pkgNode.IsExpanded} kids={pkgNode.Nodes.Count} tag={pkgNode.Tag?.GetType().Name ?? "null"} built={(pkgNode.Tag is FrmPkgTag ft2 ? (ft2.Built ? "T" : "F") : "?")} parent={(pkgNode.Parent != null ? "y" : "N")} treeKids={_tree.Nodes.Count} sameTree={pkgNode.Parent != null}";
            return;
        }
        var stTag = (SetupTag)setupNode.Tag!;
        if (!stTag.Built)
        {
            stTag.Built = true;
            BuildSetupTree(setupNode, stTag.R, stTag.FormIndex);
        }
        if (stTag.FormIndex.TryGetValue(fo.Fid, out var target))
        {
            setupNode.Expand();
            target.EnsureVisible();
            _tree.SelectedNode = target;
            TDi($"EF-ok: form 0x{fo.Fid:X4} target='{target.Text}' targetHash={target.GetHashCode()}");
            string nm = fo.Name ?? "";
            if (nm.Length > 48) nm = nm.Substring(0, 45) + "...";
            _statusLabel.Text = $"Editor: Form 0x{fo.Fid:X4} - {nm}";
        }
        else
            _statusLabel.Text = $"Form 0x{fo.Fid:X4} not found in this package";
    }

    void UpdateStatus()
    {
        _statusLabel.Text = _baseStatus + (_edits.Count > 0 ? $" — {_edits.Count} unsaved edit(s)" : "");
        UpdateEmptyHints();
    }

    // ================= headless self-test =================

    public int SelfTest(TextWriter w)
    {
        int fails = 0;
        foreach (var p in _strPkgs)
            w.WriteLine($"string pkg @0x{p.Offset:X8} [{p.Language}] {p.Map.Count} strings");
        foreach (var r in _frmPkgs)
        {
            var dummy = new TreeNode("pkg");
            var idx = new Dictionary<ushort, TreeNode>();
            BuildSetupTree(dummy, r, idx);
            w.WriteLine($"form pkg @0x{r.Offset:X8}: {r.Ops.Count} ops, setup tree {dummy.GetNodeCount(true)} nodes, {idx.Count} forms indexed");
            int pkgFails = 0;
            var scratch = new DataGridView();
            for (int ci = 0; ci < 5; ci++) scratch.Columns.Add(Ui.GridCol($"c{ci}", 10));
            foreach (var op in r.Ops)
            {
                try
                {
                    _ = MakeLabel(op);
                    scratch.Rows.Clear();
                    BuildFieldRows(scratch, op);
                }
                catch (Exception ex)
                {
                    pkgFails++;
                    fails++;
                    if (fails <= 5)
                        w.WriteLine($"  FAIL op 0x{op.Offset:X8} {IfrOpcodes.Name(op.Code)}: {ex.Message}");
                }
            }
            int unresolved = 0;
            foreach (var id in r.Ids)
                if (id != 0 && !_resolver.ContainsKey(id)) unresolved++;
            w.WriteLine(pkgFails == 0 ? "  — OK" : $"  — opFail {pkgFails}, unresolved ids {unresolved}");
        }
        return fails;
    }
}

sealed class EditDialog : Form
{
    public byte[] NewBytes { get; private set; } = Array.Empty<byte>();

    public EditDialog(EditSpec spec, byte[] cur, Func<ushort, string> preview)
    {
        Text = $"Edit {spec.Field}";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 240);
        KeyPreview = true;
        Ui.DarkForm(this);

        var info = new Label
        {
            Left = 16, Top = 12, Width = 528, Height = 20,
            Text = $"{spec.Field} @ 0x{spec.Off:X8}  ({spec.Size} bytes, kind={spec.Kind})",
        };
        Controls.Add(info);

        string dec = spec.Kind is "u8" or "u16" or "u32" or "u64" && cur.Length > 0
            ? " = " + HexU.Read(cur, 0, cur.Length).ToString()
            : "";
        var curLbl = new Label
        {
            Left = 16, Top = 36, Width = 528, Height = 20,
            Text = $"current: {HexU.ToHex(cur)}{dec}",
            ForeColor = Ui.Muted,
        };
        if (!string.IsNullOrEmpty(spec.Note)) curLbl.Text += $"   {HiiEditorForm.Trunc(spec.Note, 80)}";
        Controls.Add(curLbl);

        var ok = new Button { Text = "OK", Left = 370, Top = 200, Width = 85, Height = 28 };
        var cancel = new Button { Text = "Cancel", Left = 465, Top = 200, Width = 85, Height = 28, DialogResult = DialogResult.Cancel };
        ok.DarkButton(primary: true);
        cancel.DarkButton();
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        ok.Click += (s, e) =>
        {
            if (ok.DialogResult == DialogResult.OK && NewBytes.Length == 0)
                MessageBox.Show(this, "Nothing entered.", "Edit", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };

        switch (spec.Kind)
        {
            case "u8":
            case "u16":
            case "u32":
            case "u64":
            {
                NumericUpDown n = new()
                {
                    Left = 16, Top = 70, Width = 220,
                    Minimum = 0,
                    Maximum = spec.Kind == "u8" ? 255m : spec.Kind == "u16" ? 65535m : spec.Kind == "u32" ? 4294967295m : (decimal)ulong.MaxValue,
                    Value = 0,
                    TextAlign = HorizontalAlignment.Right,
                };
                ulong curVal = cur.Length > 0 ? HexU.Read(cur, 0, cur.Length) : 0;
                if (curVal > n.Maximum) curVal = (ulong)n.Maximum;
                n.Value = (decimal)curVal;
                var hexLbl = new Label { Left = 250, Top = 72, Width = 300, ForeColor = Ui.Muted, Text = $"= 0x{(ulong)n.Value:X}" };
                n.ValueChanged += (s2, e2) => hexLbl.Text = $"= 0x{(ulong)n.Value:X}";
                Ui.DarkNum(n);
                var fn = Ui.WrapFrame(n);
                fn.SetBounds(15, 69, 222, 25);
                Controls.Add(fn);
                Controls.Add(hexLbl);
                ok.Click += (s2, e2) =>
                {
                    NewBytes = HexU.Write(spec.Size, (ulong)n.Value);
                    ok.DialogResult = DialogResult.OK;
                };
                break;
            }
            case "flags":
            {
                byte raw = cur.Length > 0 ? cur[0] : (byte)0;
                string[] names = { "Suppress If (bit0)", "Gray Out If (bit1)", "Disable If (bit2)", "Help Edits (bit3)" };
                var boxes = new CheckBox[4];
                for (int i = 0; i < 4; i++)
                {
                    var b = new CheckBox { Text = names[i], Left = i < 2 ? 16 : 280, Top = 70 + (i % 2) * 26, AutoSize = true, Checked = (raw & (1 << i)) != 0 };
                    boxes[i] = b;
                    Controls.Add(b);
                }
                var rawNum = new NumericUpDown { Left = 16, Top = 140, Width = 100, Minimum = 0, Maximum = 255, Value = raw };
                var hint = new Label { Left = 130, Top = 142, Width = 420, ForeColor = Ui.Dim, Text = "raw byte (upper nibble preserved)" };
                Ui.DarkNum(rawNum);
                var rfn = Ui.WrapFrame(rawNum);
                rfn.SetBounds(15, 139, 102, 25);
                Controls.Add(rfn);
                Controls.Add(hint);
                bool syncing = false;
                foreach (var b in boxes)
                {
                    b.CheckedChanged += (s2, e2) =>
                    {
                        if (syncing) return;
                        syncing = true;
                        int bit = 1 << Array.IndexOf(boxes, b);
                        rawNum.Value = (raw & 0xF0) | (b.Checked ? bit : 0);
                        syncing = false;
                    };
                }
                rawNum.ValueChanged += (s2, e2) =>
                {
                    if (syncing) return;
                    syncing = true;
                    for (int i = 0; i < 4; i++) boxes[i].Checked = ((int)rawNum.Value & (1 << i)) != 0;
                    syncing = false;
                };
                ok.Click += (s2, e2) =>
                {
                    int v = (raw & 0xF0) | ((int)rawNum.Value & 0xF0)
                        | (boxes[0].Checked ? 1 : 0) | (boxes[1].Checked ? 2 : 0)
                        | (boxes[2].Checked ? 4 : 0) | (boxes[3].Checked ? 8 : 0);
                    NewBytes = new[] { (byte)(v & 0xFF) };
                    ok.DialogResult = DialogResult.OK;
                };
                break;
            }
            case "bool":
            {
                var c = new CheckBox { Text = cur.Length > 0 && cur[0] != 0 ? "true" : "false", Left = 16, Top = 70, AutoSize = true, Checked = cur.Length > 0 && cur[0] != 0 };
                c.CheckedChanged += (s2, e2) => c.Text = c.Checked ? "true" : "false";
                Controls.Add(c);
                ok.Click += (s2, e2) => { NewBytes = new[] { (byte)(c.Checked ? 1 : 0) }; ok.DialogResult = DialogResult.OK; };
                break;
            }
            case "strid":
            {
                ushort curId = cur.Length >= 2 ? (ushort)HexU.Read(cur, 0, 2) : (ushort)0;
                var n = new NumericUpDown { Left = 16, Top = 70, Width = 140, Minimum = 0, Maximum = 65535, Value = curId };
                var prev = new Label { Left = 170, Top = 72, Width = 380, ForeColor = Ui.Muted };
                void SyncPrev() => prev.Text = $"→ \"{HiiEditorForm.Trunc(preview((ushort)n.Value), 60)}\"";
                n.ValueChanged += (s2, e2) => SyncPrev();
                SyncPrev();
                Ui.DarkNum(n);
                var sfn = Ui.WrapFrame(n);
                sfn.SetBounds(15, 69, 142, 25);
                Controls.Add(sfn);
                Controls.Add(prev);
                ok.Click += (s2, e2) => { NewBytes = HexU.Write(2, (ushort)n.Value); ok.DialogResult = DialogResult.OK; };
                break;
            }
            default: // hex
            {
                var box = new TextBox { Left = 16, Top = 70, Width = 528, Text = HexU.ToHex(cur) };
                Ui.DarkText(box);
                box.BorderStyle = BorderStyle.None; // WrapFrame draws the palette-colored edge
                box.Font = Ui.MonoFont;
                var hint2 = new Label { Left = 16, Top = 100, Width = 528, ForeColor = Ui.Dim, Text = $"enter exactly {spec.Size} byte(s) as hex (spaces allowed)" };
                var hfb = Ui.WrapFrame(box);
                hfb.SetBounds(15, 69, 530, 27);
                Controls.Add(hfb);
                Controls.Add(hint2);
                ok.Click += (s2, e2) =>
                {
                    if (!HexU.TryParseHex(box.Text, out byte[] parsed) || parsed.Length != spec.Size)
                    {
                        MessageBox.Show(this, $"Expected {spec.Size} byte(s) ({spec.Size * 2} hex chars).\nGot: {box.Text.Trim()}", "Invalid hex", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    NewBytes = parsed;
                    ok.DialogResult = DialogResult.OK;
                };
                break;
            }
        }
        foreach (Control c in Controls)
            if (c is NumericUpDown nu) Ui.DarkNum(nu);
    }
}