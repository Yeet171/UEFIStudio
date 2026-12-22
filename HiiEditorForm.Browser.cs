// HiiEditorForm.Browser.cs — Form Browser overlay (WinForms; UX inspired by
// boringboredom/UEFI-Editor, semantics per FormBrowser.cs rules R1-R13).
//
// Replicates the boringboredom/UEFI-Editor site experience: pick a form (or a menu
// entry), see its questions as a human-readable table, edit values in place, toggle
// suppressions, and save. Write-back targets:
//   * IFR blob      -> main editor path (ApplyEdit, undoable, part of SaveBlob)
//   * setupdata     -> _setupDoc (fingerprint access/failsafe/optimal bytes)
//   * AMITSE blob   -> _amitseDoc (menu-entry formId, 2-byte LE)
//   * suppressions  -> splice events derived from FLAGS AT SAVE TIME (Splicer)
using System.Text;

namespace BiosEditor;

sealed partial class HiiEditorForm
{
    // ---- browser state ----
    BlobDoc? _setupDoc;
    BlobDoc? _amitseDoc;
    BrowserModel? _bmodel;
    BForm? _bCurForm;
    bool _bMenuView;
    Panel? _bPanel;
    TreeView? _bNav;
    SplitContainer? _bSplit;   // hosts _bNav + _bGrid so the nav pane is user-resizable
    DataGridView? _bGrid;
    TextBox? _bSearch;
    ToolStripStatusLabel? _bStat;   // lives in the bottom status strip (was a cramped toolbar label)
    ToolStripLabel? _bTitle;
    readonly Dictionary<ushort, TreeNode> _bFidNodes = new();

    // ---- navigation history (Back/Forward buttons + mouse side buttons) ----
    // Web-browser semantics over the browser's views: every form/menu view a user lands
    // on is pushed; navigating from a mid-history position drops the forward branch;
    // consecutive identical views are not re-pushed. Entries hold BForm references from
    // the CURRENT model only — BrowserBuildModel/BrowserTeardown clear the history.
    sealed class BNavEntry
    {
        public bool Menu;              // true = menu view, false = form view
        public BForm? Form;            // the form (form views)
        public string Label = "";      // tooltip description
    }
    readonly List<BNavEntry> _bHist = new();
    int _bHistPos = -1;
    bool _bHistNav;                    // replay in progress — pushes suppressed
    ToolStripButton? _bBackBtn, _bFwdBtn;

    // ---- suppression-dependency pane ("why is this hidden, and what does it depend on?") ----
    // Sits under the question grid inside the browser: selecting a question row shows each
    // suppression's state + readable condition + clickable "depends on" links that navigate
    // the browser to the referenced question's form (and focus its row).
    Panel? _bDepPanel;
    Ui.PaneHeader? _bDepHdr;
    FlowLayoutPanel? _bDepFlow;
    bool _bGridBuilding;               // suppresses selection-driven pane updates during grid rebuilds

    public void ToggleBrowser()
    {
        if (_bPanel == null) { BrowserStart(); return; }
        _bPanel.Visible = !_bPanel.Visible;
        if (_browserBtn != null) _browserBtn.Checked = _bPanel.Visible; // pressed look = open
        if (_bPanel.Visible) BrowserRefreshNav();
    }

    // Tear down the browser panel + model for a document swap (LoadNew): the model was
    // built over the OLD blob, so nothing survives except the shell. _bStat lives in the
    // status strip (not the panel) — clear its text; the label itself is reused.
    void BrowserTeardown()
    {
        if (_bPanel != null)
        {
            Controls.Remove(_bPanel);
            _bPanel.Dispose(); // disposes _bSplit/_bNav/_bGrid/bar + the search host
        }
        _bPanel = null; _bNav = null; _bSplit = null; _bGrid = null; _bSearch = null; _bTitle = null;
        _bmodel = null; _bCurForm = null; _bMenuView = false;
        _bFidNodes.Clear();
        _bBackBtn = null; _bFwdBtn = null;
        _bDepPanel = null; _bDepHdr = null; _bDepFlow = null;
        BrowserHistClear();
        if (_bStat != null) _bStat.Text = "";
        if (_browserBtn != null) _browserBtn.Checked = false;
    }

    void BrowserStart()
    {
        BrowserBuildModel(rescan: false);
        BrowserBuildUi();
        BrowserRefreshNav();
        _bPanel!.Visible = true;
        if (_browserBtn != null) _browserBtn.Checked = true;
        if (_bmodel != null && _bmodel.Menu.Count > 0) BrowserShowMenu();
        else if (_bmodel != null && _bmodel.Forms.Count > 0) BrowserShowForm(_bmodel.Forms[0]);
    }

    void BrowserBuildModel(bool rescan)
    {
        List<FormPackageRec> frms;
        if (rescan) frms = HiiScan.ScanForms(_work);
        else frms = _frmPkgs;
        var m = BrowserModel.Build(_work, frms, Resolve);
        if (_setupDoc != null) m.FingerprintScan(_setupDoc.Work);
        if (_amitseDoc != null) m.MenuScan(_amitseDoc.Work);
        _bmodel = m;
        _bCurForm = null;
        _bFidNodes.Clear();
        BrowserHistClear(); // history entries reference the OLD model's BForms
    }

    // ---------------------------------------------------------------- UI

    void BrowserBuildUi()
    {
        _bPanel = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Ui.Bg };

        var bar = new ToolStrip { Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden };
        // Back/Forward navigation first (web-browser semantics) — recorded in
        // BrowserShowForm/BrowserShowMenu; mouse side buttons do the same thing
        // anywhere over the browser (Browser_MouseSideButton).
        _bBackBtn = MkBtn("Back", (_, _) => BrowserGoBack(), "Back — previous form/menu view (or mouse side button 1)", UiIcons.Back);
        _bFwdBtn = MkBtn("Forward", (_, _) => BrowserGoForward(), "Forward — next form/menu view (or mouse side button 2)", UiIcons.Forward);
        bar.Items.Add(_bBackBtn);
        bar.Items.Add(_bFwdBtn);
        bar.Items.Add(new ToolStripSeparator());
        var lblSearch = new ToolStripLabel(" Search: ");
        Ui.DarkLabel(lblSearch);
        bar.Items.Add(lblSearch);
        _bSearch = new TextBox();
        Ui.DarkText(_bSearch);
        _bSearch.BorderStyle = BorderStyle.None; // the frame below draws the border instead
        _bSearch.PlaceholderText = "Search all forms…";
        _bSearch.TextChanged += (_, _) => BrowserApplySearch();
        // The search box sits in a 1px frame that lights up cyan on focus — a bare TextBox in a
        // ToolStrip has no focus affordance, and a bare ToolStripControlHost gets squeezed to a
        // few px whenever the bar's items overflow (the stats that used to overflow this bar now
        // live in the status strip; the fixed host size is belt-and-braces).
        var searchFrame = new Panel { BackColor = Ui.Border, Padding = new Padding(1), Margin = new Padding(0) };
        searchFrame.Controls.Add(_bSearch);
        _bSearch.Dock = DockStyle.Fill;
        _bSearch.GotFocus += (_, _) => searchFrame.BackColor = Ui.Accent;
        _bSearch.LostFocus += (_, _) => searchFrame.BackColor = Ui.Border;
        var searchHost = new ToolStripControlHost(searchFrame) { AutoSize = false, Size = new Size(220, 26) };
        bar.Items.Add(searchHost);
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(MkBtn("Unsuppress all", (_, _) => BrowserUnsuppressAll(false), "Turn every splicable suppression off — unsuppressed via 29 02 splice at save", UiIcons.Eye));
        bar.Items.Add(MkBtn("Clear toggles", (_, _) => BrowserUnsuppressAll(true), "Reset every suppression back to active", UiIcons.Clear));
        bar.Items.Add(MkBtn("Reload model", (_, _) => { BrowserBuildModel(rescan: true); BrowserRefreshNav(); if (_bmodel != null && _bmodel.Forms.Count > 0) BrowserShowForm(_bmodel.Forms[0]); }, "Re-scan the blob and rebuild the browser model", UiIcons.Reload));
        if (_setupDoc != null) bar.Items.Add(MkBtn("Save setupdata…", (_, _) => BrowserSaveDoc(_setupDoc, "setupdata.bin"), "Write the edited setupdata blob (fingerprint byte edits) to a file", UiIcons.SaveDoc));
        if (_amitseDoc != null) bar.Items.Add(MkBtn("Save AMITSE…", (_, _) => BrowserSaveDoc(_amitseDoc, "amitse.bin"), "Write the edited AMITSE blob (menu form ids) to a file", UiIcons.SaveDoc));
        // The dense model stats moved to the bottom status strip (_bStat) — they overflowed
        // this bar and were crushing the search box.
        _bTitle = new ToolStripLabel
        {
            Alignment = ToolStripItemAlignment.Right,
            Font = Ui.NameFont,
            Text = "",
            Margin = new Padding(0, 2, 8, 2), // keep the right-aligned title off the window edge
        };
        bar.Items.Add(_bTitle);
        Ui.DarkBar(bar);

        _bGrid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
        };
        Ui.DarkGrid(_bGrid);
        _bGrid.CellDoubleClick += Browser_CellDoubleClick;
        _bGrid.MouseUp += BrowserGrid_MouseUp;
        _bGrid.MouseDown += Browser_MouseSideButton;   // XButton1/2 = back/forward
        _bGrid.SelectionChanged += BrowserGrid_SelectionChanged; // dep pane follows the selection

        _bNav = new TreeView { Dock = DockStyle.Fill };
        Ui.DarkTree(_bNav);
        _bNav.Font = Ui.UIFont;
        _bNav.AfterSelect += BrowserNav_AfterSelect;
        _bNav.NodeMouseClick += BrowserNav_NodeMouseClick;
        _bNav.MouseDown += Browser_MouseSideButton;    // XButton1/2 = back/forward

        // The nav tree lives in a SplitContainer: as a fixed Dock=Left tree it had no
        // resize affordance, so long form names past 320px were ellipsized with no way
        // to widen. Min sizes + SplitterDistance must wait until layout has sized the
        // container (the panel starts invisible) — same rule as the main editor split.
        _bSplit = new SplitContainer { Dock = DockStyle.Fill, BackColor = Ui.Bg, SplitterWidth = 5 };
        _bSplit.Panel1.BackColor = Ui.Panel;
        _bSplit.Panel2.BackColor = Ui.Panel;
        _bSplit.Panel1.Controls.Add(_bNav);
        _bSplit.Panel2.Controls.Add(_bGrid);

        // Suppression-dependency pane under the grid (same fill-first, siblings-after dock
        // pattern as the main editor's DETAILS/RAW panes).
        _bDepHdr = new Ui.PaneHeader { Title = "SUPPRESSION DEPENDENCIES", Accent = Ui.Accent2 };
        _bDepHdr.Dock = DockStyle.Top;
        _bDepFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = Ui.Panel,
            Padding = new Padding(10, 6, 10, 6),
        };
        _bDepPanel = new Panel { Dock = DockStyle.Bottom, Height = 158, BackColor = Ui.Panel };
        _bDepPanel.Controls.Add(_bDepFlow);
        _bDepPanel.Controls.Add(_bDepHdr);
        _bSplit.Panel2.Controls.Add(_bDepPanel);

        void ApplyNavSplit()
        {
            if (_bSplit == null) return;
            try
            {
                _bSplit.Panel1MinSize = 180;
                _bSplit.Panel2MinSize = 320;
                int maxDist = _bSplit.Width - _bSplit.Panel2MinSize - _bSplit.SplitterWidth;
                if (maxDist >= _bSplit.Panel1MinSize)
                    _bSplit.SplitterDistance = Math.Min(340, maxDist);
            }
            catch (ArgumentOutOfRangeException) { }
            catch (InvalidOperationException) { }
        }
        EventHandler? navApply = null;
        navApply = (_, _) =>
        {
            if (_bSplit != null && _bSplit.Width > 0)
            {
                _bSplit.SizeChanged -= navApply; // detach: must not snap back user drags
                ApplyNavSplit();
            }
        };
        if (IsHandleCreated) ApplyNavSplit();
        else { Load += (_, _) => ApplyNavSplit(); _bSplit.SizeChanged += navApply; }

        _bPanel.Controls.Add(_bSplit);
        _bPanel.Controls.Add(bar);

        // Side buttons over the toolbar and the panel's bare background too (the grid and
        // tree carry their own hooks above).
        bar.MouseDown += Browser_MouseSideButton;
        _bPanel.MouseDown += Browser_MouseSideButton;

        Controls.Add(_bPanel);
        _bPanel.BringToFront();
        BrowserUpdateNavBtns();
    }

    void BrowserSaveDoc(BlobDoc doc, string defaultName)
    {
        using var dlg = new SaveFileDialog { FileName = defaultName, Filter = "Binary blob (*.bin)|*.bin|All files (*.*)|*.*", InitialDirectory = DialogDir.Pick(DialogDir.RomDir) };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var bytes = doc.Work;
        File.WriteAllBytes(dlg.FileName, bytes);
        _statusLabel.Text = $"Saved {bytes.Length} byte(s) to {dlg.FileName} ({doc.Desc}; {doc.Edits.Count} edit(s))";
    }

    void BrowserRefreshNav()
    {
        if (_bNav == null || _bmodel == null) return;
        _bNav.BeginUpdate();
        _bNav.Nodes.Clear();
        _bFidNodes.Clear();
        // Menu root is a REAL hierarchy now: each menu entry nests the form it points at,
        // and every form nests its Ref targets (the links the firmware actually walks),
        // so "what leads where" is visible in the tree instead of hidden in the grid.
        // The flat Forms root stays as the full index + jump target for BrowserJumpToForm.
        var menuRoot = new TreeNode($"Menu ({_bmodel.Menu.Count})") { Tag = "menu" };
        foreach (var me in _bmodel.Menu)
        {
            var meNode = new TreeNode($"{Trunc(me.Name, 56)}  [0x{me.FormId:X4}]") { Tag = me };
            var fo = _bmodel.Forms.FirstOrDefault(x => x.Fid == me.FormId);
            if (fo != null) AddRefBranch(meNode, fo, new HashSet<ushort> { fo.Fid }, 0);
            menuRoot.Nodes.Add(meNode);
        }
        _bNav.Nodes.Add(menuRoot);
        var formRoot = new TreeNode($"Forms ({_bmodel.Forms.Count})");
        foreach (var fo in _bmodel.Forms)
        {
            var n = new TreeNode($"0x{fo.Fid:X4}  {Trunc(fo.Name, 52)}") { Tag = fo };
            _bFidNodes[fo.Fid] = n;
            formRoot.Nodes.Add(n);
        }
        _bNav.Nodes.Add(formRoot);
        // Both roots open by default: a collapsed browser shows two empty root labels and
        // looks identical to the editor view - the form list IS the content. Nested ref
        // nodes stay collapsed (the tree would otherwise explode on diamond ref graphs).
        menuRoot.Expand();
        formRoot.Expand();
        _bNav.EndUpdate();
        BrowserUpdateStat();
    }

    // Nest one form's Ref questions as child nodes. `path` holds the fids on the current
    // branch (cycle guard: a target already on the path renders as a dim "cycle" leaf
    // instead of recursing — forms legitimately reference each other). `seen` de-dupes
    // multiple Refs to the same target under one parent. Depth cap keeps pathological
    // ref graphs from building mile-long chains; the node still shows and is clickable.
    void AddRefBranch(TreeNode parent, BForm fo, HashSet<ushort> path, int depth)
    {
        if (_bmodel == null || depth >= 10) return;
        var seen = new HashSet<ushort>();
        foreach (var q in fo.Questions)
        {
            if (q.Kind != BKind.Ref || q.Fid is not int tf) continue;
            ushort tgt = (ushort)tf;
            if (!seen.Add(tgt)) continue;
            var tfo = _bmodel.Forms.FirstOrDefault(x => x.Fid == tgt);
            if (tfo == null)
            {
                // dangling Ref: target form has no package in this blob — keep it visible
                // so the link isn't silently lost (label falls back to the ref prompt).
                var dn = new TreeNode($"? 0x{tgt:X4}  {Trunc(q.Name.Length > 0 ? q.Name : "(form not in model)", 44)}") { ForeColor = Ui.Dim };
                parent.Nodes.Add(dn);
                continue;
            }
            bool cyc = path.Contains(tgt);
            var label = cyc
                ? $"↩ 0x{tgt:X4}  {Trunc(tfo.Name, 44)}  (cycle)"
                : $"0x{tgt:X4}  {Trunc(tfo.Name, 48)}";
            var child = new TreeNode(label) { Tag = tfo };
            if (!cyc)
            {
                path.Add(tgt);
                AddRefBranch(child, tfo, path, depth + 1);
                path.Remove(tgt);
            }
            parent.Nodes.Add(child);
        }
    }

    void BrowserNav_AfterSelect(object? sender, TreeViewEventArgs e)
    {
        if (_bmodel == null) return;
        switch (e.Node.Tag)
        {
            case "menu": BrowserShowMenu(); break;
            case BForm fo: BrowserShowForm(fo); break;
            case MenuEntry me:
                // Show the pointed-at form WITHOUT moving the selection out of the menu
                // hierarchy (the old jump-to-Forms-root behavior yanked the user out of
                // the tree context they clicked into).
                BrowserShowForm(_bmodel.Forms.FirstOrDefault(x => x.Fid == me.FormId) ?? _bmodel.Forms[0]);
                break;
        }
    }

    void BrowserUpdateStat()
    {
        if (_bStat == null || _bmodel == null) return;
        int unsup = _bmodel.Supps.Count(s => !s.Suppressed);
        int splittable = _bmodel.Supps.Count(s => s.CanSplice);
        _bStat.Text = $"{_bmodel.Forms.Count} forms · {_bmodel.AllQuestions.Count} questions · {_bmodel.Supps.Count} suppressions ({unsup} toggled off, {splittable} splicable) · menu {_bmodel.Menu.Count} · fp {_bmodel.FpHit} hits/{_bmodel.FpNull} null";
    }

    // ---------------------------------------------------------------- grid

    void ShowCols(params (string Text, int Width)[] cols)
    {
        var g = _bGrid!;
        g.Columns.Clear();
        foreach (var (t, w) in cols)
            g.Columns.Add(t, t);
        for (int i = 0; i < cols.Length; i++) g.Columns[i].Width = cols[i].Width;
        g.Columns[0].DefaultCellStyle.Font = Ui.NameFont; // name column: semibold for hierarchy
    }

    // ---------------------------------------------------------------- nav history

    void BrowserHistClear()
    {
        _bHist.Clear();
        _bHistPos = -1;
        BrowserUpdateNavBtns();
    }

    // Record a view change. Navigating from a mid-history position drops the forward
    // branch (standard browser semantics); re-landing on the current view is a no-op.
    void BrowserHistPush(bool menu, BForm? fo)
    {
        if (_bHistNav) return;
        if (_bHistPos >= 0 && _bHistPos < _bHist.Count)
        {
            var cur = _bHist[_bHistPos];
            if (cur.Menu == menu && (menu || ReferenceEquals(cur.Form, fo))) return;
        }
        if (_bHistPos < _bHist.Count - 1) _bHist.RemoveRange(_bHistPos + 1, _bHist.Count - _bHistPos - 1);
        _bHist.Add(new BNavEntry
        {
            Menu = menu,
            Form = fo,
            Label = menu ? "Menu view" : $"0x{fo?.Fid & 0xFFFF:X4} · {Trunc(fo?.Name ?? "", 44)}",
        });
        _bHistPos = _bHist.Count - 1;
        BrowserUpdateNavBtns();
    }

    void BrowserUpdateNavBtns()
    {
        if (_bBackBtn != null)
        {
            bool canBack = _bHistPos > 0;
            _bBackBtn.Enabled = canBack;
            _bBackBtn.ToolTipText = canBack
                ? $"Back — {_bHist[_bHistPos - 1].Label}  (or mouse side button 1)"
                : "Back — nothing behind you  (or mouse side button 1)";
        }
        if (_bFwdBtn != null)
        {
            bool canFwd = _bHistPos >= 0 && _bHistPos < _bHist.Count - 1;
            _bFwdBtn.Enabled = canFwd;
            _bFwdBtn.ToolTipText = canFwd
                ? $"Forward — {_bHist[_bHistPos + 1].Label}  (or mouse side button 2)"
                : "Forward — nothing ahead  (or mouse side button 2)";
        }
    }

    void BrowserGoBack()
    {
        if (_bHistPos <= 0) return;
        _bHistNav = true;
        try { ShowNavEntry(_bHist[--_bHistPos]); }
        finally { _bHistNav = false; }
        BrowserUpdateNavBtns();
    }

    void BrowserGoForward()
    {
        if (_bHistPos >= _bHist.Count - 1) return;
        _bHistNav = true;
        try { ShowNavEntry(_bHist[++_bHistPos]); }
        finally { _bHistNav = false; }
        BrowserUpdateNavBtns();
    }

    void ShowNavEntry(BNavEntry e)
    {
        if (e.Menu) { BrowserShowMenu(); return; }
        if (e.Form == null) return;
        // Drag the nav tree along so the back/forward state stays visible there too.
        // Setting SelectedNode fires AfterSelect synchronously -> BrowserShowForm; only
        // show directly when the tree cannot carry the selection (fid node missing).
        if (_bNav != null && _bFidNodes.TryGetValue(e.Form.Fid, out var n) && _bNav.SelectedNode != n)
            _bNav.SelectedNode = n;
        else
            BrowserShowForm(e.Form);
    }

    // Mouse side buttons (XButton1 = back, XButton2 = forward) — the browser is a
    // navigation surface, so it behaves like a web browser under the side buttons.
    void Browser_MouseSideButton(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.XButton1) BrowserGoBack();
        else if (e.Button == MouseButtons.XButton2) BrowserGoForward();
    }

    // ---------------------------------------------------------------- dependency pane
    //
    // Selecting a question row renders "why is this hidden (or could it be visible?)"
    // under the grid: one block per suppression — state line (active/unsuppressed*,
    // splicable), the readable condition (SuppWhy), and a clickable link per referenced
    // question. Clicking a link navigates the browser to the target: tree selection
    // follows, history records the trip, the grid scrolls to and selects the target's
    // row, and the pane re-renders for it (the chain is followable hop by hop).

    void BrowserGrid_SelectionChanged(object? sender, EventArgs e)
    {
        if (_bGridBuilding) return; // grid rebuilds drive the pane once, at the end
        BrowserUpdateDepPanel();
    }

    object? BrowserSelectedRowTag()
    {
        var g = _bGrid;
        if (g == null || g.IsDisposed) return null;
        foreach (DataGridViewRow r in g.SelectedRows)
            if (r.Tag != null) return r.Tag;
        return g.CurrentRow?.Tag;
    }

    void BrowserUpdateDepPanel()
    {
        if (_bDepFlow == null) return;
        _bDepFlow.SuspendLayout();
        _bDepFlow.Controls.Clear();
        string status = "";
        try
        {
            switch (BrowserSelectedRowTag())
            {
                case BQ q:
                    BuildDepForQuestion(q);
                    status = Trunc(q.Name.Length > 0 ? q.Name : $"Q 0x{q.Qid:X4}", 60);
                    break;
                case BOpt:
                    AddDepHint("Option row — select its question row to see why the question is (or could be) suppressed.");
                    break;
                case MenuEntry:
                    AddDepHint("Menu view — open a form (nav tree, or double-click a row's FormId cell) and select a question to trace its suppressions.");
                    break;
                default:
                    AddDepHint("Select a question row to see WHY it is suppressed (or could be): every condition, what it depends on — click a dependency to go there.");
                    break;
            }
        }
        finally { _bDepFlow.ResumeLayout(); }
        if (_bDepHdr != null) _bDepHdr.Status = status;
    }

    int DepTextWidth => Math.Max(320, (_bDepFlow?.ClientSize.Width ?? 640) - 28);

    void AddDepHint(string text) => AddDepLabel(text, Ui.Dim);

    void AddDepLabel(string text, Color color)
    {
        if (_bDepFlow == null) return;
        var l = new Label
        {
            Text = text,
            ForeColor = color,
            AutoSize = true,
            MaximumSize = new Size(DepTextWidth, 0), // wrap long conditions instead of clipping
            Margin = new Padding(0, 2, 0, 2),
            Font = Ui.UIFont,
            BackColor = Color.Transparent,
        };
        _bDepFlow.Controls.Add(l);
    }

    LinkLabel MkDepLink(string text, Action onClick)
    {
        if (_bDepFlow == null) throw new InvalidOperationException();
        var l = new LinkLabel
        {
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(DepTextWidth, 0),
            Margin = new Padding(16, 1, 0, 1), // indented under "depends on:"
            LinkColor = Ui.Accent,
            ActiveLinkColor = Ui.AccentHot,
            VisitedLinkColor = Ui.Accent,
            LinkBehavior = LinkBehavior.HoverUnderline,
            Font = Ui.UIFont,
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand,
        };
        l.Click += (_, _) => onClick();
        _bDepFlow.Controls.Add(l);
        return l;
    }

    string DepQName(BQ q) => Trunc(q.Name.Length > 0 ? q.Name : $"Q 0x{q.Qid:X4}", 80);

    void BuildDepForQuestion(BQ q)
    {
        if (q.Supps.Count == 0)
        {
            AddDepLabel($"\"{DepQName(q)}\" — {q.KindName}: not inside any SuppressIf, always visible.", Ui.Muted);
            if (q.Kind == BKind.Ref && q.Fid is int tf)
            {
                var tfo = _bmodel?.Forms.FirstOrDefault(x => x.Fid == (ushort)tf);
                if (tfo != null)
                    MkDepLink($"↪ Ref target: form 0x{tf & 0xFFFF:X4} '{Trunc(tfo.Name, 52)}' — click to open it", () => BrowserGotoForm(tfo, null));
                else
                    AddDepLabel($"    ↪ Ref target form 0x{tf & 0xFFFF:X4} is not in the model (no package with that id).", Ui.Dim);
            }
            return;
        }
        AddDepLabel($"\"{DepQName(q)}\" — {q.KindName}, visibility gated by {q.Supps.Count} suppression(s):", Ui.Muted);
        foreach (var s in q.Supps)
        {
            string state = s.Suppressed
                ? (s.CanSplice ? "ACTIVE — hidden now; toggling it off splices 29 02 at save" : "ACTIVE — hidden now (range not splicable)")
                : "unsuppressed* — VISIBLE now; save splices the body out";
            AddDepLabel($"S{s.Index}  ·  {s.Questions.Count} question(s) inside  ·  {state}", s.Suppressed ? Ui.Accent2 : Ui.NodeGreen);
            var rr = SuppWhyOf(s);
            if (!rr.Ok) { AddDepLabel("    condition unparsed: " + rr.FailReason, Ui.Dim); continue; }
            AddDepLabel("    " + SuppWhy.OneLine(rr, 240), Ui.Text);
            if (rr.RefInfos.Count > 0)
            {
                AddDepLabel("    depends on:", Ui.Dim);
                foreach (var ri in rr.RefInfos) BuildRefLink(ri);
            }
            else AddDepLabel("    depends on no other question (constant-only condition).", Ui.Dim);
        }
    }

    void BuildRefLink(SuppWhy.Result.RefInfo ri)
    {
        string nm = ri.Name.Length > 0 ? $"'{Trunc(ri.Name, 52)}'" : $"Q 0x{ri.Qid:X4}";
        // the model's own record (row-navigable) wins; the index record is the fallback
        var bq = _bmodel?.AllQuestions.FirstOrDefault(x => x.Qid == ri.Qid);
        if (ri.Rec == null && bq == null)
        {
            MkDepLink($"↪ {nm} — not found in any form package", () => _statusLabel.Text = $"Q 0x{ri.Qid:X4}: not found in any form package of the current blob.");
            return;
        }
        MkDepLink($"↪ {nm} — {Trunc(ri.Desc, 140)}   [click: go there]", () => BrowserGotoQuestion(bq, ri));
    }

    // ---------------------------------------------------------------- dependency navigation

    // Open `fo` in the browser (nav-tree selection follows when the form has a flat-list
    // node, so history + tree stay coherent) and focus `focusQ`'s row when given.
    void BrowserGotoForm(BForm fo, BQ? focusQ)
    {
        if (_bNav != null && _bFidNodes.TryGetValue(fo.Fid, out var n) && _bNav.SelectedNode != n)
            _bNav.SelectedNode = n;          // AfterSelect -> BrowserShowForm(fo)
        else
            BrowserShowForm(fo);
        if (focusQ != null) BrowserFocusQuestionRow(focusQ);
    }

    void BrowserFocusQuestionRow(BQ q)
    {
        var g = _bGrid;
        if (g == null) return;
        for (int i = 0; i < g.Rows.Count; i++)
        {
            if (!ReferenceEquals(g.Rows[i].Tag, q)) continue;
            g.CurrentCell = g.Rows[i].Cells[0]; // selects the row (FullRowSelect) + scrolls
            try { g.FirstDisplayedScrollingRowIndex = Math.Max(0, i - 1); } catch (ArgumentOutOfRangeException) { }
            return;
        }
        _statusLabel.Text = $"Q 0x{q.Qid:X4} has no row in the current view (search filter active?) — clear the search to see it.";
    }

    // Click-to-navigate for a "depends on" link: prefer the model's question record
    // (its Form is authoritative); fall back to the index record's form title.
    void BrowserGotoQuestion(BQ? bq, SuppWhy.Result.RefInfo ri)
    {
        if (_bmodel == null) return;
        BForm? fo = bq?.Form;
        if (fo == null && ri.Rec != null && ri.Rec.FormTitleId != 0)
            fo = _bmodel.Forms.FirstOrDefault(x => x.TitleId == ri.Rec.FormTitleId);
        if (fo == null)
        {
            _statusLabel.Text = bq != null
                ? $"Q 0x{ri.Qid:X4} is parsed but has no open form (orphan question) — nothing to navigate to."
                : $"Q 0x{ri.Qid:X4}: no form to navigate to (index record carries no form title).";
            return;
        }
        BrowserGotoForm(fo, bq);
        _statusLabel.Text = $"dep link -> Q 0x{ri.Qid:X4}{(ri.Name.Length > 0 ? $" '{Trunc(ri.Name, 44)}'" : "")} on 0x{fo.Fid & 0xFFFF:X4} '{Trunc(fo.Name, 40)}'";
    }

    void BrowserShowMenu()
    {
        if (_bmodel == null) return;
        _bMenuView = true;
        ShowCols(("Name", 560), ("FormId", 90), ("EntryOffset", 130), ("Note", 300));
        var g = _bGrid!;
        _bGridBuilding = true;
        g.Rows.Clear();
        foreach (var me in _bmodel.Menu)
        {
            int ri = g.Rows.Add(me.Name, $"0x{me.FormId:X4}", $"0x{me.EntryOff:X8}", "double-click FormId (or right-click) to retarget — pick a form by id/title");
            g.Rows[ri].Tag = me;
        }
        _bGridBuilding = false;
        if (_bTitle != null) _bTitle.Text = $"Menu — {_bmodel.Menu.Count} entries";
        BrowserHistPush(true, null);
        BrowserUpdateStat();
        BrowserUpdateDepPanel();
    }

    void ShowFormCols() => ShowCols(("Name", 470), ("Type", 80), ("Access Lvl", 70), ("Failsafe", 65), ("Optimal", 65), ("Suppress If", 85), ("Range", 78), ("Info", 430));

    void BrowserShowForm(BForm fo)
    {
        if (_bmodel == null) return;
        _bMenuView = false;
        _bCurForm = fo;
        ShowFormCols();
        var g = _bGrid!;
        g.SuspendLayout();
        _bGridBuilding = true;
        g.Rows.Clear();
        if (_bTitle != null) _bTitle.Text = $"0x{fo.Fid & 0xFFFF:X4} · {Trunc(fo.Name, 52)} · {fo.Questions.Count:N0} questions";
        string filter = (_bSearch?.Text ?? "").Trim();
        foreach (var q in fo.Questions) AppendQuestionRow(g, q, filter, null);
        _bGridBuilding = false;
        g.ResumeLayout();
        BrowserHistPush(false, fo);
        BrowserUpdateStat();
        BrowserUpdateDepPanel();
    }

    // One question row + its matching option rows (empty filter = every option).
    // formCtx (non-null only in search results) prefixes the Info cell with "in <form>".
    void AppendQuestionRow(DataGridView g, BQ q, string filter, string? formCtx)
    {
        bool qMatch = filter.Length == 0 || q.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
        var matchingOpts = q.Options.Where(o => filter.Length == 0 || o.Text.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!qMatch && matchingOpts.Count == 0) return;
        string info = InfoCellText(q);
        if (formCtx != null) info = formCtx + (info.Length > 0 ? " · " + info : "");
        int qi = g.Rows.Add(
            q.Kind == BKind.Ref ? "↪ " + q.Name : q.Name,
            q.KindName,
            q.FpMatch >= 0 ? q.Access.ToString("X2") : "—",
            q.FpMatch >= 0 ? q.Failsafe.ToString("X2") : "—",
            q.FpMatch >= 0 ? q.Optimal.ToString("X2") : "—",
            SuppCellText(q),
            RangeCellText(q),
            info);
        var qr = g.Rows[qi];
        qr.Tag = q;
        // hover the "Suppress If" cell to read WHAT each suppression is conditioned on
        if (q.Supps.Count > 0) qr.Cells[5].ToolTipText = SuppCellTip(q);
        // hover the "Range" cell for step/units; double-click opens the caps editor
        string rtip = RangeCellTip(q);
        if (rtip.Length > 0) qr.Cells[6].ToolTipText = rtip;
        // kind color-coding on name+type makes the table scannable at a glance
        Color kc = q.Kind switch
        {
            BKind.Ref => Ui.Accent,
            BKind.OneOf => Ui.Accent2,
            BKind.Numeric => Ui.NodeGreen,
            BKind.CheckBox => Ui.NodeBlue,
            _ => Ui.Text,
        };
        qr.Cells[0].Style.ForeColor = kc;
        qr.Cells[1].Style.ForeColor = kc;
        foreach (var o in matchingOpts)
        {
            int oi = g.Rows.Add("    ▸ " + o.Text, "", "", "", "", "", "", OptInfoText(o));
            g.Rows[oi].Tag = o;
            g.Rows[oi].DefaultCellStyle.ForeColor = Ui.Dim; // option rows recede under their question
        }
    }

    // Cross-form search: scans every form's questions AND option texts (the old
    // filter only applied while a single form was open, so typing from the default
    // menu view did nothing at all). Results cap at 3000 question rows; the title
    // carries the match count. Clearing the box restores the view underneath
    // (BrowserApplySearch), and edits/toggles while searching rebuild via
    // BrowserRefreshGrid so results never silently revert to a form view.
    void BrowserShowSearch(string filter)
    {
        if (_bmodel == null) return;
        _bMenuView = false;
        ShowFormCols();
        var g = _bGrid!;
        g.SuspendLayout();
        _bGridBuilding = true;
        g.Rows.Clear();
        const int cap = 3000;
        int matches = 0;
        bool capped = false;
        foreach (var fo in _bmodel.Forms)
        {
            string ctx = $"in {Trunc(fo.Name, 36)} (0x{fo.Fid & 0xFFFF:X4})";
            foreach (var q in fo.Questions)
            {
                bool qMatch = q.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
                int optN = 0;
                foreach (var o in q.Options) if (o.Text.Contains(filter, StringComparison.OrdinalIgnoreCase)) optN++;
                if (!qMatch && optN == 0) continue;
                if (matches >= cap) { capped = true; break; }
                matches++;
                AppendQuestionRow(g, q, filter, ctx);
            }
            if (capped) break;
        }
        if (_bTitle != null)
            _bTitle.Text = capped
                ? $"search \"{Trunc(filter, 36)}\": first {matches:N0}+ matches — refine"
                : matches == 0
                    ? $"search \"{Trunc(filter, 36)}\": no matches"
                    : $"search \"{Trunc(filter, 36)}\": {matches:N0} matching question(s)";
        _bGridBuilding = false;
        g.ResumeLayout();
        BrowserUpdateStat();
        BrowserUpdateDepPanel();
    }

    void BrowserApplySearch()
    {
        string f = (_bSearch?.Text ?? "").Trim();
        if (f.Length > 0) { BrowserShowSearch(f); return; }
        // search cleared — restore the view that was underneath it
        if (_bNav?.SelectedNode?.Tag is BForm fo) BrowserShowForm(fo);
        else if (_bmodel != null && _bmodel.Menu.Count > 0) BrowserShowMenu();
        else if (_bCurForm != null) BrowserShowForm(_bCurForm);
    }

    static string SuppCellText(BQ q)
    {
        if (q.Supps.Count == 0) return "";
        int off = q.Supps.Count(s => !s.Suppressed);
        return off == 0 ? $"{q.Supps.Count} active" : $"{q.Supps.Count} supp ({off} off*)";
    }

    // ---- readable suppression conditions (SuppWhy) ----

    SuppWhy.Result SuppWhyOf(BSupp s) =>
        s.Ops is { Count: > 0 } && s.OpIdx >= 0 && s.OpIdx < s.Ops.Count
            ? SuppWhy.Describe(_work, s.Ops, s.OpIdx, SwIdx, Resolve, s.PkgOff)
            : new SuppWhy.Result { FailReason = "op stream not recorded (stale model?)" };

    // Multi-line hover text for the "Suppress If" cell: one readable line per suppression.
    string SuppCellTip(BQ q)
    {
        var sb = new StringBuilder();
        foreach (var s in q.Supps)
        {
            var rr = SuppWhyOf(s);
            sb.Append("S").Append(s.Index).Append(s.Suppressed ? " (active): " : " (unsuppressed*): ")
              .AppendLine(SuppWhy.Text(rr));
        }
        sb.Append("Double-click the cell to toggle / see the full report.");
        return sb.ToString();
    }

    static string InfoCellText(BQ q)
    {
        var sb = new StringBuilder();
        if (q.Kind == BKind.Ref && q.Fid is int tf) sb.Append($"→ form 0x{tf & 0xFFFF:X4}");
        if (q.VsName.Length > 0 || q.VarOff != 0) sb.Append($"{(sb.Length > 0 ? " · " : "")}VS {q.VsName} off 0x{q.VarOff:X4}");
        if (q.DefaultId is ushort di) sb.Append($"{(sb.Length > 0 ? " · " : "")}default id {di}");
        else if (q.DefaultVal is long dv) sb.Append($"{(sb.Length > 0 ? " · " : "")}default {dv}");
        // Caps live in the dedicated "Range" column now (RangeCellText below) — they used to
        // be appended here, where long Info strings (VS offset + default id + search-context
        // prefix) pushed them past the visible cell width.
        return sb.ToString();
    }

    // The currently-effective cap, at a glance: Numeric min..max in RAW HII units (display
    // scaling like mV->V is applied by the setup UI on top), String size bounds. Step and
    // unit notes ride in the cell tooltip; double-clicking the cell opens the caps editor.
    static string RangeCellText(BQ q)
    {
        if (q.Kind == BKind.Numeric && q.GrpSize > 0 && q.G0 is long g0)
            return $"{g0}..{(q.G1 is long g1 ? g1.ToString() : "?")}";
        if (q.Kind == BKind.String && (q.StrMin is not null || q.StrMax is not null))
            return $"{q.StrMin?.ToString() ?? "?"}..{q.StrMax?.ToString() ?? "?"}";
        return "";
    }

    static string RangeCellTip(BQ q)
    {
        if (q.Kind == BKind.Numeric && q.GrpSize > 0 && q.G0 is long g0)
            return $"range {g0}..{(q.G1 is long g1 ? g1.ToString() : "?")} step {(q.G2 is long g2 ? g2.ToString() : "?")} — raw HII units (the setup UI applies display scaling on top). Double-click to edit.";
        if (q.Kind == BKind.String && (q.StrMin is not null || q.StrMax is not null))
            return $"string size bounds {q.StrMin?.ToString() ?? "?"}..{q.StrMax?.ToString() ?? "?"}. Double-click to edit.";
        return "";
    }

    static string OptInfoText(BOpt o)
    {
        if (o.Value is long v) return o.TvTag == 7 ? $"strid {v} ({ResolvePreview(v)})" : $"Value: {v}";
        return o.TvTag is byte t ? $"tvTag 0x{t:X2}" : "";
        string ResolvePreview(long id) => "";
    }

    void BrowserRefreshGrid()
    {
        string f = (_bSearch?.Text ?? "").Trim();
        if (f.Length > 0) { BrowserShowSearch(f); return; } // keep search results across edits/toggles
        if (_bMenuView) BrowserShowMenu();
        else if (_bCurForm != null) BrowserShowForm(_bCurForm);
    }

    // ---------------------------------------------------------------- editing

    void Browser_CellDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        var g = _bGrid!;
        if (e.RowIndex < 0 || e.RowIndex >= g.Rows.Count) return;
        var tag = g.Rows[e.RowIndex].Tag;
        var pt = g.GetCellDisplayRectangle(e.ColumnIndex, e.RowIndex, true).Location;

        if (_bMenuView)
        {
            if (tag is MenuEntry me && e.ColumnIndex == 1) EditMenuFormId(me);
            return;
        }

        switch (tag)
        {
            case BOpt o:
                if (e.ColumnIndex == 0) RenameOptionText(o);
                else EditOpt(o);
                break;
            case BQ q:
                switch (e.ColumnIndex)
                {
                    case 0: case 1: case 6: case 7: // name/type/Range/Info -> Ref jump or caps+field menu
                        if (q.Kind == BKind.Ref && q.Fid is int tf) BrowserJumpToForm((ushort)tf);
                        else BrowserQuestionMenu(q, pt);
                        break;
                    case 2: EditFpByte(q, 16, "Access Level"); break;
                    case 3: EditFpByte(q, 52, "Failsafe"); break;
                    case 4: EditFpByte(q, 53, "Optimal"); break;
                    case 5: BrowserSuppMenu(q, pt); break;
                }
                break;
        }
    }

    void EditFpByte(BQ q, int deltaFromMatch, string fieldName)
    {
        if (_setupDoc == null) { _statusLabel.Text = "No setupdata blob bound — fingerprint edits unavailable."; return; }
        if (q.FpMatch < 0) { _statusLabel.Text = $"{Trunc(q.Name, 40)}: no unique fingerprint match ({q.FpCands.Count} candidate(s)) — {fieldName} not editable."; return; }
        int off = q.FpMatch + deltaFromMatch;
        var spec = new EditSpec { Off = off, Size = 1, Field = $"{Trunc(q.Name, 30)} · {fieldName}", Kind = "u8", Note = $"setupdata+0x{off:X8}" };
        byte[] cur = HexU.Slice(_setupDoc.Work, off, 1);
        using var dlg = new EditDialog(spec, cur, Resolve);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string oldHex = HexU.ToHex(cur), newHex = HexU.ToHex(dlg.NewBytes);
        if (_setupDoc.Apply(off, dlg.NewBytes, $"browser: {q.Name} {fieldName}"))
        {
            q.Access = q.FpMatch >= 0 && deltaFromMatch == 16 ? dlg.NewBytes[0] : q.Access;
            if (deltaFromMatch == 52) q.Failsafe = dlg.NewBytes[0];
            if (deltaFromMatch == 53) q.Optimal = dlg.NewBytes[0];
            _statusLabel.Text = $"setupdata 0x{off:X8}: {oldHex} -> {newHex} ({fieldName} of {Trunc(q.Name, 40)})";
            BrowserRefreshGrid();
        }
    }

    void EditOpt(BOpt o)
    {
        if (o.ValOff < 0) { _statusLabel.Text = $"Option \"{Trunc(o.Text, 40)}\" has no fixed-size value bytes — not editable."; return; }
        string kind = o.TvTag switch
        {
            0 => "u8", 1 => "u16", 2 => "u32", 3 => "u64", 4 => "bool", 7 => "strid", 0x0A => "u16",
            _ => "hex"
        };
        int size = o.ValSize > 0 ? o.ValSize : (kind == "u8" ? 1 : kind == "u16" || kind == "strid" ? 2 : kind == "u32" ? 4 : kind == "u64" ? 8 : 1);
        var spec = new EditSpec { Off = o.ValOff, Size = size, Field = $"Option \"{Trunc(o.Text, 40)}\"", Kind = kind, Note = $"IFR+0x{o.ValOff:X8}" };
        byte[] cur = HexU.Slice(_work, o.ValOff, size);
        using var dlg = new EditDialog(spec, cur, Resolve);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        ApplyEdit(o.ValOff, dlg.NewBytes, $"browser: option \"{Trunc(o.Text, 40)}\" = {HexU.ToHex(dlg.NewBytes)}");
        BrowserRefreshGrid();
    }

    void EditQField(BQ q, int dataOff, int size, string fieldName)
    {
        string kind = size switch { 1 => "u8", 2 => "u16", 4 => "u32", 8 => "u64", _ => "hex" };
        var spec = new EditSpec { Off = dataOff, Size = size, Field = $"{Trunc(q.Name, 30)} · {fieldName}", Kind = kind, Note = $"IFR+0x{dataOff:X8}" };
        byte[] cur = HexU.Slice(_work, dataOff, size);
        using var dlg = new EditDialog(spec, cur, Resolve);
        DialogResult dr = dlg.ShowDialog(this);
        if (dr != DialogResult.OK) return;
        ApplyEdit(dataOff, dlg.NewBytes, $"browser: {fieldName} of {Trunc(q.Name, 40)} = {HexU.ToHex(dlg.NewBytes)}");
        // Mirror the caps fields into the cached model: BrowserShowForm re-renders rows from
        // the BQ objects parsed at load, so without this the grid would keep showing the old
        // range until the form is reopened (same mirror-fixup idea as the retarget feature).
        // Header fields (QuestionId/QueryFlags/...) keep the pre-existing stale-until-reopen
        // behavior.
        if ((fieldName is "Minimum" or "Maximum" or "Step") && q.GrpSize is 1 or 2 or 4 or 8)
        {
            long nv = (long)HexU.Read(_work, dataOff, size);
            if (fieldName == "Minimum") q.G0 = nv;
            else if (fieldName == "Maximum") q.G1 = nv;
            else q.G2 = nv;
        }
        else if (fieldName == "StrMinSize") q.StrMin = _work[dataOff];
        else if (fieldName == "StrMaxSize") q.StrMax = _work[dataOff];
        BrowserRefreshGrid();
    }

    void BrowserQuestionMenu(BQ q, Point pt)
    {
        if (q.Op is not IfrOp op || !op.HasData) return;
        var menu = new ContextMenuStrip();
        int d = op.DataOff;
        menu.Items.Add($"{q.KindName} \"{Trunc(q.Name, 60)}\" (Qid 0x{q.Qid:X4}) — double-click a field to edit");
        menu.Items.Add("-");
        menu.Items.Add($"Rename prompt…  (str id 0x{q.Psid:X4})", null, (_, _) => RenameQuestionPrompt(q));
        if (q.Hsid != 0)
            menu.Items.Add($"Rename help…  (str id 0x{q.Hsid:X4})", null, (_, _) => RenameStringCore(q.Hsid, $"Rename help — {Trunc(q.Name, 44)}", q.Help));
        menu.Items.Add("-");
        // Header layout (pQuestion6/7, IfrParser.cs): psid@0 hsid@2 qid@4 vsid@6 vsin@8 qf@10 f@11.
        menu.Items.Add("PromptStringId (u16)", null, (_, _) => EditQField(q, d + 0, 2, "PromptStringId"));
        menu.Items.Add("HelpStringId (u16)", null, (_, _) => EditQField(q, d + 2, 2, "HelpStringId"));
        menu.Items.Add("QuestionId (u16)", null, (_, _) => EditQField(q, d + 4, 2, "QuestionId"));
        menu.Items.Add("VarStoreId (u16)", null, (_, _) => EditQField(q, d + 6, 2, "VarStoreId"));
        menu.Items.Add("VarOffset (u16)", null, (_, _) => EditQField(q, d + 8, 2, "VarOffset"));
        menu.Items.Add("QuestionFlags (u8)", null, (_, _) => EditQField(q, d + 10, 1, "QuestionFlags"));
        if ((q.Kind is BKind.OneOf or BKind.Numeric or BKind.CheckBox))
            menu.Items.Add("QueryFlags (u8)", null, (_, _) => EditQField(q, d + 11, 1, "QueryFlags"));
        if (q.Kind == BKind.String)
        {
            menu.Items.Add($"MinSize (u8) — currently {q.StrMin?.ToString() ?? "?"}", null, (_, _) => EditQField(q, d + 11, 1, "StrMinSize"));
            menu.Items.Add($"MaxSize (u8) — currently {q.StrMax?.ToString() ?? "?"}", null, (_, _) => EditQField(q, d + 12, 1, "StrMaxSize"));
        }
        if (q.Kind is BKind.Numeric or BKind.OneOf && q.GrpSize is 1 or 2 or 4 or 8)
        {
            menu.Items.Add("-");
            // MinMaxStep triple (ifrextractor MinMaxStepData8/16/32/64) — current values in the
            // menu text so the cap is readable without opening the dialog.
            menu.Items.Add($"Minimum (u{q.GrpSize * 8}) — currently {q.G0?.ToString() ?? "?"}", null, (_, _) => EditQField(q, d + 12, q.GrpSize, "Minimum"));
            menu.Items.Add($"Maximum (u{q.GrpSize * 8}) — currently {q.G1?.ToString() ?? "?"}", null, (_, _) => EditQField(q, d + 12 + q.GrpSize, q.GrpSize, "Maximum"));
            menu.Items.Add($"Step/Poll (u{q.GrpSize * 8}) — currently {q.G2?.ToString() ?? "?"}", null, (_, _) => EditQField(q, d + 12 + 2 * q.GrpSize, q.GrpSize, "Step"));
        }
        if (q.Kind == BKind.Ref)
        {
            menu.Items.Add("-");
            if (q.Fid is int tf)
                menu.Items.Add($"Go to form 0x{tf & 0xFFFF:X4}", null, (_, _) => BrowserJumpToForm((ushort)tf));
            menu.Items.Add(q.Fid is int tf2
                ? $"Set destination form…  (currently → 0x{tf2 & 0xFFFF:X4})"
                : "Set destination form…  (no RefFid parsed)", null, (_, _) => EditRefTarget(q));
        }
        Ui.DarkBar(menu);
        menu.Items[0].ForeColor = Ui.Muted; // header row recedes
        menu.Show(_bGrid, pt);
    }

    void BrowserSuppMenu(BQ q, Point pt)
    {
        if (q.Supps.Count == 0) { _statusLabel.Text = $"{Trunc(q.Name, 40)}: not inside any SuppressIf."; return; }
        var menu = new ContextMenuStrip();
        menu.Items.Add($"{q.Name}: {q.Supps.Count} suppression(s) — click to toggle (unsuppressed = splice 29 02 at save)");
        menu.Items.Add("-");
        foreach (var s in q.Supps)
        {
            string range = s.End >= 0 ? $"0x{s.Start:X8}..0x{s.End:X8}" : s.Start >= 0 ? "open (no End)" : "no start";
            string splice = s.CanSplice ? "splicable" : "NOT splicable";
            var rr = SuppWhyOf(s);
            var it = (ToolStripMenuItem)menu.Items.Add($"S{s.Index} [{s.Questions.Count} q] {range} — {(s.Suppressed ? "active" : "unsuppressed*")} ({splice}) — {SuppWhy.OneLine(rr, 64)}");
            it.Checked = !s.Suppressed;
            it.Tag = s;
            it.ToolTipText =
                $"Condition: {SuppWhy.Text(rr)}\n" +
                $"Head: {IfrOpcodes.Name(rr.HeadCode)} (0x{rr.HeadCode:X2}), {(rr.ScopedHead ? "scoped" : "bare")}, {rr.CondLen} cond op(s)\n" +
                $"Range: {range} · {splice} · {s.Questions.Count} question(s) inside";
            it.Click += (_, _) =>
            {
                s.Suppressed = !s.Suppressed;
                BrowserRefreshGrid();
                _statusLabel.Text = $"S{s.Index}: {(s.Suppressed ? "active" : "unsuppressed — will splice at save")} ({s.Questions.Count} question(s)) — {SuppWhy.OneLine(rr, 72)}";
            };
        }
        menu.Items.Add("-");
        menu.Items.Add("Why suppressed? — full report…", null, (_, _) => ShowSuppReport(q));
        menu.Items.Add("Unsuppress ALL splicable", null, (_, _) => BrowserUnsuppressAll(false));
        menu.Items.Add("Reset ALL to active", null, (_, _) => BrowserUnsuppressAll(true));
        Ui.DarkBar(menu);
        menu.Items[0].ForeColor = Ui.Muted; // header row recedes
        menu.Show(_bGrid, pt);
    }

    // Full readable report: per-suppression condition, head shape, op-stream hex, and every
    // question the condition references (with kind / varstore / definition site / options).
    void ShowSuppReport(BQ q)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Question: {q.Name}  (Qid 0x{q.Qid:X4}, {q.KindName})");
        sb.AppendLine($"Suppressions: {q.Supps.Count}");
        sb.AppendLine();
        foreach (var s in q.Supps)
        {
            var rr = SuppWhyOf(s);
            string range = s.End >= 0 ? $"0x{s.Start:X8}..0x{s.End:X8}" : s.Start >= 0 ? $"0x{s.Start:X8}.. (open, no End)" : "no start";
            sb.AppendLine($"━━━ S{s.Index} — {(s.Suppressed ? "ACTIVE" : "unsuppressed* (will splice 29 02 at save)")} — {range} — {(s.CanSplice ? "splicable" : "NOT splicable")} — {s.Questions.Count} question(s) inside");
            sb.AppendLine($"Condition:  {SuppWhy.Text(rr)}");
            sb.AppendLine($"Shape:      {IfrOpcodes.Name(rr.HeadCode)} (0x{rr.HeadCode:X2}) " +
                (rr.ScopedHead ? $"scoped head, {rr.CondLen} condition op(s), closing End at op index {rr.EndIdx}"
                               : "bare head, single-op condition (body starts at the next op)"));
            if (!rr.Ok && rr.FailReason.Length > 0) sb.AppendLine($"Parse:      FAILED — {rr.FailReason}");
            if (rr.UnknownOps.Count > 0)
                sb.AppendLine($"Unknown ops: {string.Join(", ", rr.UnknownOps.Select(c => $"{IfrOpcodes.Name(c)} (0x{c:X2})"))}");
            // raw op-stream hex around the suppression, so the condition can be checked by eye
            if (s.Ops is { Count: > 0 } && s.OpIdx >= 0 && s.OpIdx < s.Ops.Count)
            {
                sb.AppendLine("Op stream (raw):");
                int from = Math.Max(0, s.OpIdx), to = Math.Min(s.Ops.Count - 1, s.OpIdx + Math.Max(rr.CondLen + 2, 24));
                for (int j = from; j <= to; j++)
                {
                    var op = s.Ops[j];
                    string mark = j == s.OpIdx ? " <== SuppressIf" : j == s.OpIdx + 1 ? " <== head" : j == rr.EndIdx ? " <== End of condition" : "";
                    sb.AppendLine($"  0x{op.Offset:X8}: {IfrOps.RawHex(op, _work)}{mark}");
                    if (j == to && to < s.Ops.Count - 1) sb.AppendLine("  ...");
                }
            }
            if (rr.Refs.Count > 0)
            {
                sb.AppendLine($"References ({rr.RefTotal} ref(s), {rr.RefNamed} named, {rr.RefNameless} nameless, {rr.RefMissing} missing, {rr.RefOptMatched} option-text match(es)):");
                foreach (var (qid, desc) in rr.Refs) sb.AppendLine($"  Q 0x{qid:X4}: {desc}");
            }
            sb.AppendLine();
        }
        sb.AppendLine("* unsuppressed suppressions are removed at save by splicing 29 02 (End) over the body.");
        using var dlg = new SuppDetailDialog($"Why is \"{Trunc(q.Name, 48)}\" suppressed?", sb.ToString());
        dlg.ShowDialog(this);
    }

    void BrowserUnsuppressAll(bool reset)
    {
        if (_bmodel == null) return;
        int n = 0;
        foreach (var s in _bmodel.Supps)
        {
            if (reset) { if (!s.Suppressed) { s.Suppressed = true; n++; } }
            else if (s.CanSplice && s.Suppressed) { s.Suppressed = false; n++; }
        }
        BrowserRefreshGrid();
        _statusLabel.Text = reset
            ? $"Cleared {n} toggle(s) — all suppressions active again."
            : $"Toggled {n} suppression(s) off (splicable only) — they will be unsuppressed at save via 29 02 splice.";
    }

    // ---------------------------------------------------------------- retarget ("change where menus actually take me")
    //
    // Two navigation layers, one picker (FormTargetDialog):
    //   AMITSE menu entries — the u16 at MenuEntry.EntryOff is where the setup menu
    //     walks to; retargeting rewrites it in _amitseDoc (Save ROM writes it back
    //     when the AMITSE section is re-encodable).
    //   IFR Ref questions (0x0F) — RefFid lives at Op.DataOff+11 in the blob; the
    //     retarget goes through ApplyEdit (undoable, part of SaveBlob/SaveLog).
    // Both keep the model mirrors in sync (me.FormId/Name, q.Fid, ReferencedIn R10b)
    // so the grid, nav tree and jump-to-form all follow immediately.

    void EditMenuFormId(MenuEntry me) => RetargetMenu(me);

    void RetargetMenu(MenuEntry me)
    {
        if (_amitseDoc == null) { _statusLabel.Text = "No AMITSE blob bound — menu edits unavailable."; return; }
        ushort cur = me.FormId;
        var curName = _bmodel?.Forms.FirstOrDefault(x => x.Fid == cur)?.Name ?? "";
        using var dlg = new FormTargetDialog($"Retarget menu — {Trunc(me.Name, 44)}", cur, curName, _bmodel?.Forms ?? (IReadOnlyList<BForm>)Array.Empty<BForm>());
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        ushort nf = dlg.TargetFid;
        if (_amitseDoc.Apply(me.EntryOff, HexU.Write(2, nf), $"browser: menu \"{Trunc(me.Name, 40)}\" formId 0x{cur:X4} -> 0x{nf:X4}"))
        {
            me.FormId = nf;
            var target = _bmodel?.Forms.FirstOrDefault(x => x.Fid == nf);
            if (target != null) me.Name = target.Name;   // menu entries mirror their form's title
            _statusLabel.Text = $"AMITSE 0x{me.EntryOff:X8}: menu formId 0x{cur:X4} -> 0x{nf:X4}{(target != null ? $" ({Trunc(target.Name, 40)})" : " (no such form in IFR)")}";
            BrowserRefreshGrid();
            BrowserRefreshNav();
        }
        else _statusLabel.Text = "No change";
    }

    void EditRefTarget(BQ q)
    {
        if (q.Op is not IfrOp op || !op.HasData || op.DataLen < 13 || op.DataOff + 13 > _work.Length)
        { _statusLabel.Text = $"{Trunc(q.Name, 40)}: Ref op carries no RefFid field (short entry) — not editable."; return; }
        int off = op.DataOff + 11;
        ushort cur = q.Fid is int f ? (ushort)f : (ushort)HexU.Read(_work, off, 2);
        var curName = _bmodel?.Forms.FirstOrDefault(x => x.Fid == cur)?.Name ?? "";
        using var dlg = new FormTargetDialog($"Retarget \"{Trunc(q.Name, 44)}\" — destination form", cur, curName, _bmodel?.Forms ?? (IReadOnlyList<BForm>)Array.Empty<BForm>());
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        ushort nf = dlg.TargetFid;
        byte[] nb = HexU.Write(2, nf);
        if (_work.AsSpan(off, 2).SequenceEqual(nb)) { _statusLabel.Text = "No change"; return; }
        ApplyEdit(off, nb, $"browser: ref \"{Trunc(q.Name, 40)}\" target 0x{cur:X4} -> 0x{nf:X4}");
        // R10b mirror: move the source form in the ReferencedIn lists of old/new target.
        if (_bmodel != null && q.Form != null)
        {
            ushort src = q.Form.Fid;
            var oldT = _bmodel.Forms.FirstOrDefault(x => x.Fid == cur);
            if (oldT != null) oldT.ReferencedIn.Remove(src);
            var newT = _bmodel.Forms.FirstOrDefault(x => x.Fid == nf);
            if (newT != null && !newT.ReferencedIn.Contains(src)) newT.ReferencedIn.Add(src);
        }
        q.Fid = nf;
        var t2 = _bmodel?.Forms.FirstOrDefault(x => x.Fid == nf);
        _statusLabel.Text = $"IFR 0x{off:X8}: ref target 0x{cur:X4} -> 0x{nf:X4}{(t2 != null ? $" ({Trunc(t2.Name, 40)})" : " (no such form in IFR)")}";
        BrowserRefreshGrid();
        BrowserRefreshNav();
    }

    // Undo awareness: byte-undo restores _work/_amitseDoc but NOT the model records that
    // mirror them (q.Fid / me.FormId + ReferencedIn). Patch the mirrors from the undo'd
    // Prev bytes so grid/nav never show a stale destination after Ctrl+Z. A full model
    // rebuild would also fix this, but it would drop every suppression toggle too.
    // Match guards keep it inert for unrelated edits: exact 2-byte prev, Ref questions
    // only, offsets exactly DataOff+11 (IFR) or a menu EntryOff (AMITSE).
    void FixupModelAfterUndo(int off, byte[] prev, bool inAmitse)
    {
        if (_bmodel == null || prev.Length != 2) return;
        ushort pf = (ushort)(prev[0] | prev[1] << 8);
        bool changed = false;
        if (inAmitse && _amitseDoc != null)
        {
            foreach (var me in _bmodel.Menu)
                if (me.EntryOff == off)
                {
                    me.FormId = pf;
                    var t = _bmodel.Forms.FirstOrDefault(x => x.Fid == pf);
                    if (t != null) me.Name = t.Name;
                    changed = true;
                }
        }
        if (!inAmitse)
        {
            foreach (var fo in _bmodel.Forms)
                foreach (var q in fo.Questions)
                    if (q.Kind == BKind.Ref && q.Op is IfrOp op && op.DataOff + 11 == off)
                    {
                        q.Fid = pf;
                        changed = true;
                    }
            // Rebuild ReferencedIn from the corrected Refs — one honest pass beats
            // patching both sides (the model is small; undo is rare).
            foreach (var fo in _bmodel.Forms) fo.ReferencedIn.Clear();
            foreach (var fo in _bmodel.Forms)
                foreach (var q in fo.Questions)
                    if (q.Kind == BKind.Ref && q.Fid is int tf && q.Form != null)
                    {
                        var t = _bmodel.Forms.FirstOrDefault(x => x.Fid == (ushort)tf);
                        if (t != null && !t.ReferencedIn.Contains(q.Form.Fid)) t.ReferencedIn.Add(q.Form.Fid);
                    }
        }
        if (changed) { BrowserRefreshGrid(); BrowserRefreshNav(); }
    }

    // Attach the bind-time ROM write-back mapping (TryOpen computed it on the companion
    // candidates) to the docs LoadNew/ctor just created — SaveRom re-inserts edited
    // companion blobs into their sections so menu retargets reach the flashed image.
    public void BindCompanionMaps(HiiEditorForm.AutoCand? setup, HiiEditorForm.AutoCand? amitse)
    {
        if (setup != null && _setupDoc != null)
        { _setupDoc.SecRomOff = setup.SecRomOff; _setupDoc.DecOff = setup.DecOff; _setupDoc.CanRomWrite = setup.CanWriteRom && setup.SecRomOff >= 0; }
        if (amitse != null && _amitseDoc != null)
        { _amitseDoc.SecRomOff = amitse.SecRomOff; _amitseDoc.DecOff = amitse.DecOff; _amitseDoc.CanRomWrite = amitse.CanWriteRom && amitse.SecRomOff >= 0; }
    }

    void BrowserJumpToForm(ushort fid)
    {
        if (_bNav == null) return;
        if (_bFidNodes.TryGetValue(fid, out var n)) { _bNav.SelectedNode = n; n.EnsureVisible(); }
        else _statusLabel.Text = $"Form 0x{fid:X4} is not in the model (no form package with that id).";
    }

    // Browser -> editor handoff: hide the browser panel if it covers the editor,
    // then focus `fo`'s node in the structure tree.
    void BrowserOpenInEditor(BForm fo)
    {
        if (_bPanel != null && _bPanel.Visible) ToggleBrowser();
        EditorFocusForm(fo);
        _tree.Focus();
    }

    void BrowserGrid_MouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;
        var g = _bGrid!;
        var hit = g.HitTest(e.X, e.Y);
        if (hit.RowIndex < 0 || hit.RowIndex >= g.Rows.Count) return;
        int col = hit.ColumnIndex < 0 ? 0 : hit.ColumnIndex;
        var tag = g.Rows[hit.RowIndex].Tag;
        var menu = new ContextMenuStrip();
        if (_bMenuView)
        {
            if (tag is not MenuEntry me) return;
            menu.Items.Add($"Set destination form…  (currently → 0x{me.FormId:X4})", null, (_, _) => RetargetMenu(me));
            var fo = _bmodel?.Forms.FirstOrDefault(x => x.Fid == me.FormId);
            if (fo != null)
            {
                menu.Items.Add($"Open in HII editor — source form 0x{me.FormId:X4}", null, (_, _) => BrowserOpenInEditor(fo));
                menu.Items.Add($"Rename source form title…  (0x{fo.Fid:X4})", null, (_, _) => RenameFormTitle(fo));
            }
            else menu.Items.Add($"Form 0x{me.FormId:X4} not in the model — nothing to open");
        }
        else
        {
            BForm? fo = tag switch { BQ q => q.Form, BOpt => _bCurForm, _ => null };
            if (fo != null)
                menu.Items.Add($"Open in HII editor — {Trunc(fo.Name, 44)} (form 0x{fo.Fid:X4})", null, (_, _) => BrowserOpenInEditor(fo));
            if (tag is BQ q2 && q2.Kind == BKind.Ref)
            {
                if (q2.Fid is int tf)
                    menu.Items.Add($"Go to form 0x{tf & 0xFFFF:X4}", null, (_, _) => BrowserJumpToForm((ushort)tf));
                menu.Items.Add("Set destination form…", null, (_, _) => EditRefTarget(q2));
            }
        }
        if (menu.Items.Count == 0) return;
        Ui.DarkBar(menu);
        menu.Show(g, g.GetCellDisplayRectangle(col, hit.RowIndex, true).Location);
    }

    // ---------------------------------------------------------------- rename (strings)
    //
    // A rename rewrites the string's bytes inside its string package (StrRename picks
    // slot-rewrite vs package-compaction), goes through ApplyEdit (undoable, part of
    // SaveBlob/SaveLog/Save ROM), then refreshes the edited packages, the resolver and
    // every model name that resolved from the changed ids. Both modes keep every
    // package boundary and every IFR offset stable, so suppression splices and the
    // ROM writer's offset bookkeeping are unaffected.

    void BrowserNav_NodeMouseClick(object? sender, TreeNodeMouseClickEventArgs e)
    {
        if (e.Button != MouseButtons.Right || e.Node == null) return;
        var menu = new ContextMenuStrip();
        switch (e.Node.Tag)
        {
            case BForm fo:
                menu.Items.Add($"Open in HII editor — jump to this form  (0x{fo.Fid:X4})", null, (_, _) => BrowserOpenInEditor(fo));
                menu.Items.Add($"Rename form title…  (0x{fo.Fid:X4}, str id 0x{fo.TitleId:X4})", null, (_, _) => RenameFormTitle(fo));
                break;
            case MenuEntry me:
            {
                menu.Items.Add($"Set destination form…  (currently → 0x{me.FormId:X4})", null, (_, _) => RetargetMenu(me));
                var fo = _bmodel?.Forms.FirstOrDefault(x => x.Fid == me.FormId);
                if (fo != null)
                {
                    menu.Items.Add($"Open in HII editor — source form 0x{fo.Fid:X4}", null, (_, _) => BrowserOpenInEditor(fo));
                    menu.Items.Add($"Rename source form title…  (0x{fo.Fid:X4})", null, (_, _) => RenameFormTitle(fo));
                }
                else
                    menu.Items.Add($"Form 0x{me.FormId:X4} not in the model — nothing to rename");
                break;
            }
        }
        if (menu.Items.Count == 0) return;
        menu.Items.Add(Trunc(e.Node.Text, 64));
        Ui.DarkBar(menu);
        menu.Items[menu.Items.Count - 1].ForeColor = Ui.Dim; // context echo recedes
        menu.Show(_bNav.PointToScreen(new Point(e.Node.Bounds.Right - 4, e.Node.Bounds.Top)));
    }

    // Package whose location map wins this id — same priority as BuildResolver
    // (en-* packages first, then the rest; first writer wins).
    StringPackageRec? FindLocPkg(ushort id)
    {
        foreach (var p in _strPkgs)
            if (p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) && p.Locs.ContainsKey(id)) return p;
        foreach (var p in _strPkgs)
            if (p.Locs.ContainsKey(id)) return p;
        return null;
    }

    void RenameQuestionPrompt(BQ q) => RenameStringCore(q.Psid, $"Rename prompt — {Trunc(q.Name, 44)}", q.Name);
    void RenameOptionText(BOpt o) => RenameStringCore(o.StrId, $"Rename option — {Trunc(o.Text, 48)}", o.Text);
    void RenameFormTitle(BForm fo) => RenameStringCore(fo.TitleId, $"Rename form 0x{fo.Fid:X4} title", fo.Name);

    void RenameStringCore(ushort id, string title, string current)
    {
        var pkg = FindLocPkg(id);
        if (pkg == null)
        {
            _statusLabel.Text = id == 0
                ? "String id 0 is the empty placeholder — nothing to rename."
                : $"String id 0x{id:X4} was not extracted from any SIBT block — no byte location to rename.";
            return;
        }
        string info = id == 0 ? "" : pkg.Locs.TryGetValue(id, out var loc)
            ? $"id 0x{id:X4} · pkg @0x{pkg.Offset:X8} [{pkg.Language}] · {(loc.Ucs2 ? "UCS-2" : "SCSU")} · slot {loc.AllocLen} B"
            : $"id 0x{id:X4} · pkg @0x{pkg.Offset:X8} [{pkg.Language}]";
        using var dlg = new RenameDialog(title, (current ?? "").TrimEnd(), info);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (!StrRename.TryPlan(_work, pkg, id, dlg.NewText, out var plan))
        {
            _statusLabel.Text = $"Rename failed: {plan.Detail}";
            return;
        }
        ApplyEdit(plan.Off, plan.Bytes,
            $"rename: \"{Trunc(plan.OldText.TrimEnd(), 40)}\" -> \"{Trunc(dlg.NewText.TrimEnd(), 40)}\" (str id 0x{id:X4}, {(plan.Compact ? "package compaction" : "slot rewrite")})");
        ResyncStrings(plan.Off, plan.Bytes.Length);
        _statusLabel.Text = $"Renamed str id 0x{id:X4} -> \"{Trunc(plan.NewDisplay.TrimEnd(), 60)}\" ({plan.Detail})";
    }

    // Re-derive string-package parse state for every package the edit region touches,
    // rebuild the resolver, and refresh all model names. No-op for edits outside
    // string packages (called from Undo for arbitrary edits too).
    void ResyncStrings(int editOff, int editLen)
    {
        bool touched = false;
        foreach (var p in _strPkgs)
            if (editOff < p.Offset + p.Length && p.Offset < editOff + editLen)
            {
                if (!p.Refresh(_work))
                    _statusLabel.Text = $"string pkg @0x{p.Offset:X8} no longer parses after the edit — keeping its previous map";
                touched = true;
            }
        if (!touched) return;
        _resolver.Clear();
        BuildResolver();
        ResyncModelNames();
        if (_bPanel != null && _bPanel.Visible) { BrowserRefreshNav(); BrowserRefreshGrid(); }
    }

    void ResyncModelNames()
    {
        if (_bmodel == null) return;
        foreach (var q in _bmodel.AllQuestions)
        {
            q.Name = Resolve(q.Psid);
            q.Help = Resolve(q.Hsid);
            foreach (var o in q.Options) o.Text = Resolve(o.StrId);
        }
        foreach (var fo in _bmodel.Forms) fo.Name = Resolve(fo.TitleId);
        foreach (var me in _bmodel.Menu)
        {
            var fo = _bmodel.Forms.FirstOrDefault(x => x.Fid == me.FormId);
            if (fo != null) me.Name = fo.Name;   // menu entries mirror their form's title
        }
    }

    // ---------------------------------------------------------------- auto-bind (ROM load -> editor view, zero clicks; the Form Browser is one Ctrl+B away)

    public sealed class AutoCand
    {
        public byte[] Data = Array.Empty<byte>();
        public string FileGuid = "", SecGuid = "", Desc = "";
        // Phase-3 write-back mapping (set when Data was carved out of an LZMA-decoded blob):
        // Data[k] lived at decoded-blob offset DecOff + k, and blob offset 0 lived at ROM offset DecRomStart.
        public int DecRomStart = -1;
        public int DecOff = -1;
        // ROM offset of the LZMA section this candidate was decoded from; -1 => raw
        // (non-decoded) candidate => whole-ROM save unavailable (RomWriter re-encodes LZMA).
        public int SecRomOff = -1;
        // Section passed RomWriter.ReEncodable at bind time (TryOpen computes this for the
        // companion candidates) => SaveRom may write the doc's edits back into SecRomOff.
        public bool CanWriteRom;
    }

    public static class AutoBind
    {
        // ---- headless bind result ----
        // Everything the editor's left-pane tree needs, or the reason it cannot bind.
        // ScanRom is the EXACT GUI pipeline (extracted from TryOpen 2026-12-20 — "the tree
        // does not work on every bios"), so UEFIStudio.exe --guitree <rom> probes offline
        // what the auto-open flow would do for any ROM.
        public sealed class BindResult
        {
            public byte[]? Ifr;
            public string Desc = "";
            public List<StringPackageRec> Strs = new();
            public List<FormPackageRec> Frms = new();
            public byte[]? Setup;
            public string SetupDesc = "";
            public byte[]? Amitse;
            public string AmitseDesc = "";
            // The AutoCand the companion blob was picked from — carries the write-back
            // mapping (SecRomOff/DecOff) that Setup/Amitse alone drop. TryOpen turns these
            // into HiiEditorForm.BindCompanionMaps so SaveRom can re-insert companion edits.
            public AutoCand? SetupCand;
            public AutoCand? AmitseCand;
            public int SecRomOff = -1;   // chosen candidate's LZMA section in the ROM; -1 => raw section
            public int DecOff;           // offset of Ifr inside that section's decoded content
            public int CandCount;        // section candidates collected
            public int GuidHitCount;     // candidates carrying a Setup-family GUID
            public int DecBlobCount;     // LZMA blobs scanned for inner FFS files
            public string? NoBind;       // null => bind succeeded
        }

        // Pure pipeline — no UI, no threading: walk the volumes, collect section candidates,
        // scan decoded blobs for inner Setup-family files, pick the IFR blob, parse it.
        public static BindResult ScanRom(byte[] rom, FfWalker w)
        {
            var res = new BindResult();
            var cands = new List<AutoCand>();
            var decBlobs = new List<(byte[] Dec, int RomStart, int SecOff)>();
            var visited = new HashSet<int>();

            void AddVol(FfVolume? v, int depth)
            {
                if (v == null || depth > 4 || !visited.Add(v.Off)) return;
                foreach (var f in v.Files)
                {
                    foreach (var s in f.Sections)
                    {
                        int start = s.Off + s.DataOffset;
                        int len = (int)s.Size - s.DataOffset;
                        // Setup-family GUID hits make a section a candidate at ANY size
                        // (small boards carry <64KB Setup sections); the 64KB floor only
                        // gates the generic fallback pool. Decoded sections now carry a
                        // write-back mapping (SecRomOff/DecOff/DecRomStart) like ScanDecoded's,
                        // so direct LZMA sections (MSI E7A70IMS etc.) can offer Save ROM.
                        bool guidHit = Guid8(f.Guid) || Guid8(s.Guid ?? "");
                        if (len >= 0 && start >= 0 && start + len <= rom.Length && (len >= 0x10000 || guidHit))
                        {
                            byte[] data;
                            int secRom = -1, decRom = -1;
                            if (s.Decoded != null && s.Decoded.Length > 0) { data = s.Decoded; secRom = s.Off; decRom = start; }
                            else { data = new byte[len]; Array.Copy(rom, start, data, 0, len); }
                            cands.Add(new AutoCand { Data = data, FileGuid = f.Guid, SecGuid = s.Guid ?? "", Desc = $"FV 0x{v.Off:X8} / {f.Desc}",
                                SecRomOff = secRom, DecOff = secRom >= 0 ? 0 : -1, DecRomStart = decRom });
                        }
                        // FfWalker's LZMA path decodes but never walks the content as a volume, so
                        // inner FFS files stay invisible above — remember the blob for ScanDecoded.
                        if (s.Decoded != null && s.Decoded.Length > 0 && start >= 0 && start + len <= rom.Length)
                            decBlobs.Add((s.Decoded, start, s.Off));
                        if (s.EmbeddedVol != null) AddVol(s.EmbeddedVol, depth + 1);
                    }
                    if (f.EmbeddedVol != null) AddVol(f.EmbeddedVol, depth + 1);
                }
            }
            foreach (var v in w.Vols) AddVol(v, 0);

            foreach (var (d, rs, so) in decBlobs) ScanDecoded(d, rs, so, cands);
            res.CandCount = cands.Count;
            res.GuidHitCount = cands.Count(c => Guid8(c.FileGuid) || Guid8(c.SecGuid));
            res.DecBlobCount = decBlobs.Count;

            var ifrHits = new List<AutoCand>();
            byte[]? setup = null, amitse = null;
            string setupD = "", amitseD = "";
            AutoCand? setupC = null, amitseC = null;
            foreach (var c in cands)
            {
                if (!Guid8(c.FileGuid) && !Guid8(c.SecGuid)) continue;
                if (c.FileGuid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase) || c.SecGuid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase)) ifrHits.Add(c);
                else if (setup == null && (c.FileGuid.StartsWith("FE612B72", StringComparison.OrdinalIgnoreCase) || c.SecGuid.StartsWith("FE612B72", StringComparison.OrdinalIgnoreCase))) { setup = c.Data; setupD = c.Desc; setupC = c; }
                else if (amitse == null && (c.FileGuid.StartsWith("B1DA0ADF", StringComparison.OrdinalIgnoreCase) || c.SecGuid.StartsWith("B1DA0ADF", StringComparison.OrdinalIgnoreCase))) { amitse = c.Data; amitseD = c.Desc; amitseC = c; }
            }
            // Among multiple Setup-GUID candidates pick the one with the MOST form
            // packages ("whatever pattern indicates settings live there") — a lone GUID
            // hit can be a decoy (nested IFR copies, old-gen variants). Hits are few,
            // so scoring every one is cheap. Ties keep walk order (first wins).
            byte[]? ifr = null; AutoCand? ifrC = null; int ifrN = 0; string ifrD = "";
            foreach (var c in ifrHits)
            {
                int n = HiiScan.ScanForms(c.Data).Count;
                if (n <= ifrN) continue;
                ifrN = n; ifr = c.Data; ifrC = c;
                ifrD = c.Desc + (ifrHits.Count > 1 ? $" - best of {ifrHits.Count} Setup-GUID candidates ({n} forms)" : "");
            }
            if (ifr == null)
            {
                // fallback: the form-richest >=64KB candidate (cap the scan at 40 sections)
                int best = 4;
                foreach (var c in cands.OrderByDescending(x => x.Data.Length).Take(40))
                {
                    var fr = HiiScan.ScanForms(c.Data);
                    if (fr.Count > best) { best = fr.Count; ifr = c.Data; ifrD = c.Desc + " (fallback)"; ifrC = c; }
                }
            }

            if (ifr == null)
            {
                res.NoBind = w.Vols.Count == 0
                    ? "FfWalker found no _FVH volumes to walk"
                    : $"no IFR bound: {res.CandCount} candidate(s), {res.GuidHitCount} Setup-GUID hit(s), " +
                      $"fallback (largest-40 >=64KB scan) found no blob with >4 form packages";
                res.Setup = setup; res.SetupDesc = setupD; res.SetupCand = setupC;
                res.Amitse = amitse; res.AmitseDesc = amitseD; res.AmitseCand = amitseC;
                return res;
            }
            var strs = HiiScan.ScanStrings(ifr);
            var frms2 = HiiScan.ScanForms(ifr);
            if (frms2.Count == 0)
            {
                res.NoBind = $"best candidate bound ({ifrD}, {ifr.Length:N0} B) but HiiScan parsed 0 form packages";
                res.Setup = setup; res.SetupDesc = setupD; res.SetupCand = setupC;
                res.Amitse = amitse; res.AmitseDesc = amitseD; res.AmitseCand = amitseC;
                return res;
            }
            res.Ifr = ifr; res.Desc = ifrD;
            res.Strs = strs; res.Frms = frms2;
            res.Setup = setup; res.SetupDesc = setupD; res.SetupCand = setupC;
            res.Amitse = amitse; res.AmitseDesc = amitseD; res.AmitseCand = amitseC;
            res.SecRomOff = ifrC!.SecRomOff;
            res.DecOff = ifrC.DecOff;
            return res;
        }

        // reuse: the LIVE editor window, when one is already open — the new ROM then
        // loads INTO it via LoadNew (single-window flow) instead of spawning a second
        // window. romName: file name of `rom` for the editor's window title.
        public static void TryOpen(Form owner, byte[] rom, FfWalker w, HiiEditorForm? reuse = null, string? romName = null,
            Action<HiiEditorForm>? onOpened = null, Action<string>? onNoBrowser = null)
        {
            Task.Run(() =>
            {
                BindResult r;
                try { r = ScanRom(rom, w); }
                catch (Exception ex) { r = new BindResult { NoBind = "scan exception: " + ex.Message }; }
                if (r.Ifr == null)
                {
                    Console.Error.WriteLine($"autobind no-bind: {r.NoBind}");
                    string why = r.NoBind ?? "no HII content found";
                    owner.BeginInvoke(() =>
                    {
                        onNoBrowser?.Invoke(why);
                        // Switch mode: a live editor keeps its document — tell the user WHY
                        // the file that was just loaded did not take over, instead of
                        // leaving a silently unchanged pane (reads as "tree did not update").
                        if (reuse != null && !reuse.IsDisposed) reuse.NotifyNoBind(romName ?? "the file", why);
                    });
                    return;
                }
                owner.BeginInvoke(() =>
                {
                    try
                    {
                        // ROM save wiring: enabled only when the chosen blob came from a
                        // section the writer can actually re-encode (GUID LZMA/HP/MS, or
                        // Compressed ctype=1 Tiano/EFI1.1 / ctype=2 AMI LZMA; AMD-Zlib and
                        // LZMAF86 sections have no pack side yet), and the carved work blob
                        // sits at DecOff inside that section's decoded content.
                        bool canRom = false;
                        if (r.SecRomOff >= 0)
                        {
                            var loc = w.LocateSection(r.SecRomOff);
                            canRom = loc != null && RomWriter.ReEncodable(rom, loc.Value.Sec);
                        }
                        // Companion write-back (setupdata/AMITSE): same re-encodability gate as
                        // the IFR section, per companion candidate. Inner-file candidates carry
                        // SecRomOff = -1 (no two-level chain) => they stay blob-export-only.
                        foreach (var cc in new[] { r.SetupCand, r.AmitseCand })
                            if (cc is { SecRomOff: >= 0 })
                            {
                                var loc2 = w.LocateSection(cc.SecRomOff);
                                cc.CanWriteRom = loc2 != null && RomWriter.ReEncodable(rom, loc2.Value.Sec);
                            }
                        byte[]? saveRom = canRom ? rom : null;
                        int saveSec = canRom ? r.SecRomOff : -1;
                        int saveDec = r.DecOff >= 0 ? r.DecOff : 0;
                        HiiEditorForm f;
                        if (reuse != null && !reuse.IsDisposed)
                        {
                            // Single-window flow: load the new ROM into the live editor
                            // window (LoadNew swaps the document in place) — no second window.
                            reuse.LoadNew(r.Ifr, r.Desc, r.Strs, r.Frms, r.Setup, r.SetupDesc, r.Amitse, r.AmitseDesc,
                                startBrowser: true, rom: saveRom, secOff: saveSec, decOff: saveDec, romName: romName);
                            f = reuse;
                        }
                        else
                        {
                            f = new HiiEditorForm(r.Ifr, r.Desc, r.Strs, r.Frms, r.Setup, r.SetupDesc, r.Amitse, r.AmitseDesc,
                                startBrowser: true, rom: saveRom, secOff: saveSec, decOff: saveDec, romName: romName);
                            f.Show(owner);
                        }
                        // LoadNew/ctor create the BlobDocs; attach the write-back maps AFTER
                        // (a ctor param would mean touching both signatures for two fields).
                        f.BindCompanionMaps(r.SetupCand, r.AmitseCand);
                        onOpened?.Invoke(f);
                    }
                    catch (Exception ex)
                    {
                        // Show the tree first (startup-hidden mode) so the MessageBox
                        // has a visible owner.
                        onNoBrowser?.Invoke("form browser failed: " + ex.Message);
                        MessageBox.Show(owner, $"Form browser failed to open:\n{ex.Message}", "HII editor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                });
            });
        }

        // Setup-family GUID prefixes (file or section); the 8-hex LE canon prefix is enough
        // to disambiguate on real images.
        static bool Guid8(string g) =>
            g.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase)
            || g.StartsWith("FE612B72", StringComparison.OrdinalIgnoreCase)
            || g.StartsWith("B1DA0ADF", StringComparison.OrdinalIgnoreCase);

        // FFS file GUIDs to look for inside LZMA-decoded blobs, as they appear in the file (LE prefix bytes).
        static readonly (string C, byte[] Pre)[] DecGuids =
        {
            ("899407D7", new byte[] { 0xd7, 0x07, 0x94, 0x89 }),  // Setup (IFR driver)
            ("FE612B72", new byte[] { 0x72, 0x2b, 0x61, 0xfe }),  // SetupData
            ("B1DA0ADF", new byte[] { 0xdf, 0x0a, 0xda, 0xb1 }),  // AMITSE
        };
        static readonly HashSet<byte> DecTypes = new()
            { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0F, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0xFE };

        // Scan a decoded LZMA blob for inner FFS file headers matching DecGuids.
        // Validation (probed on Z890 OCF: 9 raw prefix hits, only 3 real): size must fit the blob,
        // file type must be a known FFS type, and State == 0xF8 — a plain size/type check passes
        // false positives (data references to the same GUID), this triple narrows each GUID to one hit.
        static void ScanDecoded(byte[] d, int romStart, int secRomOff, List<AutoCand> outC)
        {
            var iw = new FfWalker(d); // sub-walker over the decoded blob for inner-file section walks
            foreach (var (g8, pre) in DecGuids)
            {
                for (int i = 0; i + 24 <= d.Length; i++)
                {
                    if (d[i] != pre[0] || d[i + 1] != pre[1] || d[i + 2] != pre[2] || d[i + 3] != pre[3]) continue;
                    int hdr = (d[i + 19] & 0x01) != 0 ? 32 : 24;          // LARGE_FILE attr bit -> 32-byte header
                    int to = hdr == 32 ? 30 : 18, so = hdr == 32 ? 24 : 20, sto = hdr == 32 ? 31 : 23;
                    if (i + hdr > d.Length) continue;
                    if (!DecTypes.Contains(d[i + to])) continue;
                    long size = hdr == 32
                        ? (long)d[i + so] | ((long)d[i + so + 1] << 8) | ((long)d[i + so + 2] << 16) | ((long)d[i + so + 3] << 24)
                        : d[i + so] | (d[i + so + 1] << 8) | (d[i + so + 2] << 16);
                    if (size < 0x40 || size > d.Length - i) continue;
                    if (d[i + sto] != 0xF8) continue;
                    var data = new byte[size];
                    Array.Copy(d, i, data, 0, (int)size);
                    outC.Add(new AutoCand
                    {
                        Data = data,
                        FileGuid = FfConst.Canon(d, i),
                        SecGuid = "",
                        Desc = $"LZMA blob 0x{romStart:X8}+0x{i:X} ({FfConst.TypeName(d[i + to])})",
                        DecRomStart = romStart,
                        DecOff = i,
                        SecRomOff = secRomOff,
                    });
                    // Inner compressed sections: Z17EX47.51's inner Setup IFR lives in
                    // AMI-LZMA-compressed sections INSIDE the blob — the carved raw file
                    // bytes are LZMA garbage to HiiScan, so the file GUID hit scored 0 forms
                    // and the board no-bound. Walk the inner file's sections and offer every
                    // decoded section as its own candidate. Added AFTER the raw candidate (and
                    // after all AddVol candidates) so boards that already bind keep their
                    // exact winner: form-count scoring replaces only on strictly more forms,
                    // ties keep walk order. Write-back: the two-level chain (blob section ->
                    // inner file -> inner section) is not implemented in the ROM-save path
                    // yet, so these carry SecRomOff = -1 — tree/bind works, Save ROM stays
                    // disabled for them (honest limitation, same as AMD-Zlib sections).
                    foreach (var sec in iw.WalkFileSections(i, hdr, (uint)size))
                        if (sec.Decoded != null && sec.Decoded.Length > 0)
                            outC.Add(new AutoCand
                            {
                                Data = sec.Decoded,
                                FileGuid = FfConst.Canon(d, i),
                                SecGuid = sec.Guid ?? "",
                                Desc = $"LZMA blob 0x{romStart:X8}+0x{i:X} inner-sec+0x{sec.Off - i:X} ({FfConst.TypeName(d[i + to])}, {sec.Codec})",
                                DecRomStart = romStart,
                                DecOff = 0,
                                SecRomOff = -1,
                            });
                }
            }
        }
    }
}

// Text-entry dialog for renames: shows the current string's package/slot budget and
// live byte counts for the typed text in both encodings (the slot fits when the
// encoding's byte count + terminator <= slot; longer names compact the package).
sealed class RenameDialog : Form
{
    public string NewText { get; private set; } = "";

    public RenameDialog(string title, string current, string info)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(680, 210);
        Ui.DarkForm(this);

        var infoLbl = new Label
        {
            Left = 16, Top = 12, Width = 648, Height = 20,
            ForeColor = Ui.Muted,
            Text = string.IsNullOrEmpty(info) ? "String rename" : info,
        };
        Controls.Add(infoLbl);

        var box = new TextBox { Left = 16, Top = 40, Width = 648, Text = current };
        Ui.DarkText(box);
        box.BorderStyle = BorderStyle.None; // WrapFrame draws the palette-colored edge
        var fbox = Ui.WrapFrame(box);
        fbox.SetBounds(15, 39, 650, 27);
        Controls.Add(fbox);

        var budget = new Label { Left = 16, Top = 72, Width = 648, Height = 40, ForeColor = Ui.Dim };
        Controls.Add(budget);
        void UpdateBudget()
        {
            string t = box.Text;
            int u8 = System.Text.Encoding.UTF8.GetByteCount(t);
            int u16 = System.Text.Encoding.Unicode.GetByteCount(t);
            budget.Text = $"UTF-8: {u8} byte(s)    UTF-16: {u16} byte(s)\r\n" +
                "Fits the existing slot when bytes + 1 (SCSU) or + 2 (UCS-2) <= slot size; a longer name compacts the whole string package (package must have slack).";
        }
        box.TextChanged += (_, _) => UpdateBudget();
        UpdateBudget();

        var ok = new Button { Text = "Rename", Left = 480, Top = 160, Width = 90, Height = 30 };
        var cancel = new Button { Text = "Cancel", Left = 574, Top = 160, Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
        ok.DarkButton(primary: true);
        cancel.DarkButton();
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;
        ok.Click += (_, _) => { NewText = box.Text.TrimEnd(); DialogResult = DialogResult.OK; };
        box.SelectAll();
        box.Focus();
    }
}

// Read-only full-report view for "Why suppressed?" (ShowSuppReport builds the text).
sealed class SuppDetailDialog : Form
{
    public SuppDetailDialog(string title, string report)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(920, 600);
        MinimumSize = new Size(560, 320);
        Ui.DarkForm(this);

        var box = new TextBox
        {
            Left = 16, Top = 12, Width = 888, Height = 530,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
            WordWrap = false, Font = Ui.MonoFont, Text = report, TabStop = true,
        };
        Ui.DarkText(box);
        box.BorderStyle = BorderStyle.None; // WrapFrame draws the palette-colored edge
        var fbox = Ui.WrapFrame(box);
        fbox.SetBounds(15, 11, 890, 532);
        fbox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(fbox);

        var ok = new Button { Text = "Close", Width = 90, Height = 30, Left = 814, Top = 556, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        ok.DarkButton(primary: true);
        Controls.Add(ok);
        AcceptButton = ok;
        CancelButton = ok;
        ok.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        box.SelectionStart = 0;
        box.Focus();
    }
}

// Destination picker for retargets ("change where menus actually take me"). Lists every
// form of the browser model (id + resolved title + question count + inbound-ref count)
// with a live filter, and a raw-hex-id fallback for destinations outside the model
// (nested/foreign formsets). The current destination is preselected. OK precedence:
// the raw-id box (when it parses as 1-2 hex bytes) beats the selected grid row.
sealed class FormTargetDialog : Form
{
    public ushort TargetFid { get; private set; }
    public string TargetName { get; private set; } = "";

    readonly DataGridView _g;
    readonly TextBox _raw;
    readonly Label _warn;
    readonly List<BForm> _forms;
    readonly ushort _current;

    public FormTargetDialog(string title, ushort current, string currentName, IReadOnlyList<BForm> forms)
    {
        _forms = forms.ToList();
        _current = current;
        Text = title;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = true;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(720, 480);
        MinimumSize = new Size(540, 320);
        Ui.DarkForm(this);

        var info = new Label
        {
            Left = 16, Top = 12, Width = 688, Height = 20, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            ForeColor = Ui.Muted,
            Text = $"Current destination: 0x{current:X4}" + (currentName.Length > 0 ? $" · {HiiEditorForm.Trunc(currentName, 60)}" : "  (not in model)"),
        };
        Controls.Add(info);

        var lblFilter = new Label { Left = 16, Top = 40, Width = 56, Height = 20, ForeColor = Ui.Dim, Text = "Filter:" };
        Controls.Add(lblFilter);
        var box = new TextBox { Left = 76, Top = 37, Width = 628, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        Ui.DarkText(box);
        box.BorderStyle = BorderStyle.None; // WrapFrame draws the palette-colored edge
        var fbox = Ui.WrapFrame(box);
        fbox.SetBounds(75, 36, 630, 27);
        fbox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(fbox);

        _g = new DataGridView
        {
            Left = 16, Top = 70, Width = 688, Height = 318,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
            MultiSelect = false,
        };
        Ui.DarkGrid(_g);
        _g.Columns.Add("fid", "FormId"); _g.Columns.Add("title", "Title");
        _g.Columns.Add("qs", "Questions"); _g.Columns.Add("refs", "RefBy");
        _g.Columns[0].Width = 90;
        _g.Columns[1].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        _g.Columns[2].Width = 90; _g.Columns[3].Width = 70;
        _g.Columns[0].DefaultCellStyle.Font = Ui.NameFont;
        _g.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && _g.Rows[e.RowIndex].Tag is BForm) Commit(); };
        Controls.Add(_g);

        _warn = new Label { Left = 16, Top = 392, Width = 688, Height = 20, ForeColor = Ui.Accent2, Text = "" };
        Controls.Add(_warn);

        var lblRaw = new Label { Left = 16, Top = 420, Width = 190, Height = 20, Anchor = AnchorStyles.Bottom | AnchorStyles.Left, ForeColor = Ui.Dim, Text = "Raw form id (hex):" };
        Controls.Add(lblRaw);
        _raw = new TextBox { Left = 210, Top = 417, Width = 120, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        Ui.DarkText(_raw);
        _raw.BorderStyle = BorderStyle.None;
        var fraw = Ui.WrapFrame(_raw);
        fraw.SetBounds(209, 416, 122, 27);
        fraw.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        Controls.Add(fraw);
        var hint = new Label { Left = 344, Top = 420, Width = 360, Height = 20, Anchor = AnchorStyles.Bottom | AnchorStyles.Left, ForeColor = Ui.Dim, Text = "e.g. 3A12 or 0x3A12 — for ids not in the list (overrides it)" };
        Controls.Add(hint);

        var ok = new Button { Text = "Retarget", Left = 514, Top = 446, Width = 90, Height = 30, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        var cancel = new Button { Text = "Cancel", Left = 614, Top = 446, Width = 90, Height = 30, Anchor = AnchorStyles.Bottom | AnchorStyles.Right, DialogResult = DialogResult.Cancel };
        ok.DarkButton(primary: true);
        cancel.DarkButton();
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        box.TextChanged += (_, _) => Rebuild();
        ok.Click += (_, _) => Commit();

        void Rebuild()
        {
            string f = box.Text.Trim();
            _g.SuspendLayout();
            _g.Rows.Clear();
            foreach (var fo in _forms)
            {
                if (f.Length > 0 &&
                    !fo.Name.Contains(f, StringComparison.OrdinalIgnoreCase) &&
                    !fo.Fid.ToString("X4").Contains(f, StringComparison.OrdinalIgnoreCase))
                    continue;
                int ri = _g.Rows.Add($"0x{fo.Fid:X4}", fo.Name, fo.Questions.Count.ToString("N0"), fo.ReferencedIn.Count.ToString());
                _g.Rows[ri].Tag = fo;
            }
            _g.ResumeLayout();
            // Preselect the current destination; with an empty filter and exactly one
            // match, select that (Enter commits it straight away).
            DataGridViewRow? sel = null;
            foreach (DataGridViewRow r in _g.Rows)
                if (r.Tag is BForm fo && fo.Fid == _current) { sel = r; break; }
            if (sel == null && _g.Rows.Count == 1) sel = _g.Rows[0];
            if (sel != null) { sel.Selected = true; _g.FirstDisplayedScrollingRowIndex = Math.Max(0, sel.Index - 3); }
        }

        void Commit()
        {
            string raw = _raw.Text.Trim();
            if (raw.Length > 0)
            {
                if (!HexU.TryParseHex(raw, out var rb) || rb.Length == 0 || rb.Length > 2)
                { _warn.Text = $"\"{raw}\" is not 1-2 bytes of hex — fix the raw id or pick a row."; return; }
                // TryParseHex yields STRING-order bytes ("271C" -> [0x27,0x1C]), so the
                // typed value reads big-endian -- NOT the LE storage layout.
                ushort v = rb.Length == 1 ? rb[0] : (ushort)((rb[0] << 8) | rb[1]);
                TargetFid = v;
                TargetName = _forms.FirstOrDefault(x => x.Fid == v)?.Name ?? "";
            }
            else if (_g.SelectedRows.Count > 0 && _g.SelectedRows[0].Tag is BForm fo2)
            {
                TargetFid = fo2.Fid;
                TargetName = fo2.Name;
            }
            else { _warn.Text = "Pick a form row, or type a raw id."; return; }
            DialogResult = DialogResult.OK;
        }

        Rebuild();
        _raw.Focus();
    }
}