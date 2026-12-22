namespace BiosEditor;

/// <summary>Main window: load a BIOS image, walk the FV structure, browse it as a tree.
/// Double-click a decoded (LZMA) section (or right-click → Open HII/IFR editor) to browse
/// its HII content in the human-readable <see cref="HiiEditorForm"/>. File &gt; Open HII blob…
/// loads a standalone IFR/string blob directly.</summary>
public sealed class MainForm : Form
{
    readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false };
    readonly StatusStrip _status = new();
    readonly ToolStripStatusLabel _statusLabel = new() { Text = "File > Open ROM… to load a BIOS image" };
    readonly ToolStripMenuItem _openItem = new("&Open ROM…");
    readonly ToolStripMenuItem _hiiItem = new("Open &HII blob…");
    byte[]? _rom;
    string _romPath = "";
    // The live HII editor window, if one is open. Single-window flow: opening another
    // ROM/blob loads INTO this window (HiiEditorForm.LoadNew) instead of spawning a
    // second editor window. Nulled by the editor's FormClosed hook (TrackEditor).
    HiiEditorForm? _editor;

    // File name of the loaded ROM for editor-window titles; null when no ROM is loaded.
    string? RomNameForTitle => _romPath.Length > 0 ? Path.GetFileName(_romPath) : null;

    public MainForm(string? autoOpen = null)
    {
        Text = "UEFI Studio — FFS tree";
        Width = 1100; Height = 760; StartPosition = FormStartPosition.CenterScreen;
        Ui.DarkForm(this);
        Ui.DarkTree(_tree);
        _tree.Font = Ui.UIFont;

        var menu = new MenuStrip();
        var file = new ToolStripMenuItem("&File");
        _openItem.ShortcutKeys = Keys.Control | Keys.O;
        _openItem.Click += (_, _) => OpenDialog();
        _hiiItem.Click += (_, _) => OpenHiiBlobDialog();
        file.DropDownItems.Add(_openItem);
        file.DropDownItems.Add(_hiiItem);
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, (_, _) => Close()));
        menu.Items.Add(file);
        Ui.DarkBar(menu);

        _status.Items.Add(_statusLabel);
        Ui.DarkBar(_status);
        _statusLabel.ForeColor = Ui.Muted;
        Controls.Add(_tree);      // Fill first, docked bars after — standard WinForms order
        Controls.Add(_status);
        Controls.Add(menu);
        MainMenuStrip = menu;
        _tree.NodeMouseDoubleClick += Tree_NodeMouseDoubleClick;

        var ctx = new ContextMenuStrip();
        var ctxEdit = new ToolStripMenuItem("Open HII/IFR editor", null, (_, _) => { if (_tree.SelectedNode?.Tag is FfSection s2 && s2.Decoded != null) OpenHiiEditor(s2.Decoded, $"section 0x{s2.Off:X8}", _rom, s2.Off, 0, RomNameForTitle); });
        var ctxSave = new ToolStripMenuItem("Save decoded section…", null, (_, _) => { if (_tree.SelectedNode?.Tag is FfSection s3) SaveDecoded(s3); });
        ctx.Items.Add(ctxEdit);
        ctx.Items.Add(ctxSave);
        Ui.DarkBar(ctx);
        _tree.ContextMenuStrip = ctx;

        if (autoOpen != null)
        {
            // Startup ROM: begin hidden — the tree window must not pop up at all.
            // Force the handle now so OpenRom's BeginInvoke has a target, and queue
            // the load. Program.cs runs a bare Application.Run() in this mode; the
            // auto-opened editor becomes the only window (Loaded -> OnAutoEditor),
            // or this window shows itself when no browser opens / the load fails.
            Visible = false;
            _ = Handle;
            BeginInvoke(() => OpenRom(autoOpen));
        }
    }

    void OpenDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Open BIOS image",
            // ALL FILES, no extension filter (user decision 2026-12-19): detection is
            // 100% content-driven (_FVH signatures, section GUIDs, LZMA props) and
            // vendors name BIOS files by VERSION ("Z890AELTDUOX.F4b", "E7A70IMS.170")
            // — the extension set is unbounded, so no filter list can cover it. The
            // user picks the file; the walker validates it by content.
            Filter = "All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(DialogDir.RomDir)
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        // Single-window flow: a live editor loads the new ROM in place — gate on
        // discarding its session work FIRST, so a declined switch leaves the tree
        // showing the same ROM the editor still displays.
        if (_editor is { IsDisposed: false } ed && !ed.ConfirmSwitch(Path.GetFileName(dlg.FileName))) return;
        OpenRom(dlg.FileName);
    }

    void OpenHiiBlobDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Open HII/IFR blob",
            Filter = "Binary blobs (*.bin)|*.bin|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(DialogDir.RomDir)
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        byte[] blob;
        try { blob = File.ReadAllBytes(dlg.FileName); }
        catch (Exception ex) { _statusLabel.Text = "Open failed: " + ex.Message; return; }
        OpenHiiEditor(blob, Path.GetFileName(dlg.FileName));
    }

    // rom/secOff/decOff: when set, the editor can save the WHOLE ROM back (RomWriter):
    // blob is a slice of decoded section `secOff`, placed at `decOff` inside it.
    // romName: loaded ROM's file name for the editor's window title (null => blob title).
    // The session-work switch gate lives in HiiScanned (after the scan), so an empty
    // blob never prompts.
    void OpenHiiEditor(byte[] blob, string srcDesc, byte[]? rom = null, int secOff = -1, int decOff = 0, string? romName = null)
    {
        _statusLabel.Text = $"Scanning {blob.Length:N0} bytes for HII packages…";
        Task.Run(() =>
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var strs = HiiScan.ScanStrings(blob);
                var frms = HiiScan.ScanForms(blob);
                sw.Stop();
                BeginInvoke(() => HiiScanned(blob, srcDesc, strs, frms, sw.ElapsedMilliseconds, rom, secOff, decOff, romName));
            }
            catch (Exception ex)
            {
                BeginInvoke(() => _statusLabel.Text = "HII scan failed: " + ex.Message);
            }
        });
    }

    void HiiScanned(byte[] blob, string srcDesc, List<StringPackageRec> strs, List<FormPackageRec> frms, long ms, byte[]? rom = null, int secOff = -1, int decOff = 0, string? romName = null)
    {
        if (strs.Count == 0 && frms.Count == 0)
        {
            _statusLabel.Text = $"{srcDesc}: no HII packages found in {blob.Length:N0} bytes";
            return;
        }
        _statusLabel.Text = $"{srcDesc}: {strs.Count} string pkgs, {frms.Count} form pkgs — scan {ms} ms";
        // Single-window flow: a live editor swaps its document in place. The switch gate
        // runs HERE (post-scan) so a blob/section with no HII content never prompts.
        if (_editor is { IsDisposed: false } ed)
        {
            if (!ed.ConfirmSwitch(srcDesc)) return;
            ed.LoadNew(blob, srcDesc, strs, frms, rom: rom, secOff: secOff, decOff: decOff, romName: romName);
            return;
        }
        var f2 = new HiiEditorForm(blob, srcDesc, strs, frms, rom: rom, secOff: secOff, decOff: decOff, romName: romName);
        TrackEditor(f2);
        f2.Show(this);
    }

    void OpenRom(string path)
    {
        _openItem.Enabled = false;
        _statusLabel.Text = $"Loading {Path.GetFileName(path)}…";
        string p = path;
        Task.Run(() =>
        {
            try
            {
                byte[] raw = File.ReadAllBytes(p);
                int pre = RomContainer.DetectPrefix(raw);   // ASRock-style container: work on the chip image
                byte[] rom = pre > 0 ? raw[RomContainer.PrefixLen..] : raw;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var w = new FfWalker(rom);
                var extra = w.ScanImage(Array.Empty<int>()); // generic scan: every validated _FVH site
                sw.Stop();
                BeginInvoke(() => Loaded(p, rom, w, extra.Count, sw.ElapsedMilliseconds, pre));
            }
            catch (Exception ex)
            {
                BeginInvoke(() => { _statusLabel.Text = "Load failed: " + ex.Message; _openItem.Enabled = true; if (!Visible) Show(); });
            }
        });
    }

    void Loaded(string path, byte[] rom, FfWalker w, int extraCount, long ms, int pre = 0)
    {
        _rom = rom; _romPath = path;
        DialogDir.RomDir = Path.GetDirectoryName(path) ?? "";
        DialogDir.RomPath = path;
        Text = $"UEFI Studio — {Path.GetFileName(path)} — FFS tree";
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        foreach (var v in w.Vols) _tree.Nodes.Add(VolNode(v));
        _tree.EndUpdate();
        _statusLabel.Text = $"{Path.GetFileName(path)}: {rom.Length:N0} bytes — {w.Vols.Count} volumes " +
            $"({extraCount} extra), {w.CountFiles()} files, {w.CountSections()} sections, " +
            $"{w.CountLzma()} LZMA decoded, walked in {ms} ms" +
            (pre > 0 ? $" — container: 0x{pre:X}-byte prefix stripped, saves are chip-exact" : "");
        _openItem.Enabled = true;
        if (_tree.Nodes.Count > 0) _tree.Nodes[0].Expand();
        // A ROM load auto-opens the editor — let it take over: hide the tree window
        // (the editor is the window the user actually edits in). Closing the editor
        // exits the app only while this window stays hidden; re-showing the tree
        // (editor toolbar "Open ROM…") detaches that wiring. A live editor window is
        // REUSED (LoadNew swaps the document in place) — single-window app.
        HiiEditorForm.AutoBind.TryOpen(this, rom, w, _editor, Path.GetFileName(path), OnAutoEditor, OnAutoNoBrowser);
    }

    void OnAutoEditor(HiiEditorForm f)
    {
        TrackEditor(f);
        Hide();
    }

    // Remember the live editor + wire "editor closed => app closed" (fires only while
    // this tree window stays hidden). Idempotent per instance: the reuse flow re-invokes
    // OnAutoEditor with the SAME window after LoadNew, and the hook must be added once.
    // With a re-entrancy guard: MainForm.Close() disposes owned forms, which re-fires
    // the editor's FormClosed, which would call Close() again (observed: a 1033-deep
    // Close/WmClose/OnFormClosed stack overflow at shutdown). The flag makes
    // close-once explicit.
    void TrackEditor(HiiEditorForm f)
    {
        if (ReferenceEquals(_editor, f)) return;
        _editor = f;
        bool closeMain = false;
        f.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_editor, f)) _editor = null;
            if (closeMain || Visible) return;
            closeMain = true;
            Close();
        };
    }

    void OnAutoNoBrowser(string reason)
    {
        // No HII content found (or the open failed): show the tree so the app is
        // never an invisible process in startup-hidden mode, and put the WHY in the
        // status line. A legacy-only dump (zero _FVH volumes) or an early-Aptio
        // image whose Setup modules carry HII metadata but no FormSet packages is
        // not a bug — it's the honest verdict, and the user deserves to see it
        // instead of an unexplained empty pane.
        if (!Visible) Show();
        _statusLabel.Text += $" — editor tree: {reason}";
    }

    /// <summary>From the HII editor toolbar "Open ROM…": re-show this window when the
    /// auto-open flow hid it, then run the normal Open-ROM dialog + load.</summary>
    public void OpenRomFromEditor()
    {
        if (!Visible) Show();
        OpenDialog();
    }

    TreeNode VolNode(FfVolume v)
    {
        var n = new TreeNode(v.Desc) { Tag = v, ForeColor = Ui.NodeGreen };
        foreach (var f in v.Files) n.Nodes.Add(FileNode(f));
        AddWarnings(n, v.Warnings);
        return n;
    }

    TreeNode FileNode(FfFile f)
    {
        var n = new TreeNode(f.Desc + (f.Warnings.Count > 0 ? "  (!)" : "")) { Tag = f, ForeColor = Ui.NodeBlue };
        foreach (var s in f.Sections) n.Nodes.Add(SecNode(s));
        if (f.EmbeddedVol != null) n.Nodes.Add(VolNode(f.EmbeddedVol));
        AddWarnings(n, f.Warnings);
        return n;
    }

    TreeNode SecNode(FfSection s)
    {
        string tail = s.Decoded != null ? $"  [{s.Codec} -> {s.Decoded.Length:N0} B]"
                    : s.Guid != null ? "  " + s.Guid : "";
        var n = new TreeNode(s.Desc + tail) { Tag = s, ForeColor = s.Decoded != null ? Ui.NodeRed : Ui.NodeText };
        if (s.EmbeddedVol != null) n.Nodes.Add(VolNode(s.EmbeddedVol));
        AddWarnings(n, s.Warnings);
        return n;
    }

    static void AddWarnings(TreeNode parent, List<string> warnings)
    {
        foreach (var m in warnings)
            parent.Nodes.Add(new TreeNode("! " + m) { ForeColor = Ui.NodeWarn });
    }

    void Tree_NodeMouseDoubleClick(object? sender, TreeNodeMouseClickEventArgs e)
    {
        if (e.Node?.Tag is FfSection s && s.Decoded != null)
            OpenHiiEditor(s.Decoded, $"section 0x{s.Off:X8}", _rom, s.Off, 0, RomNameForTitle);
    }

    void SaveDecoded(FfSection s)
    {
        using var dlg = new SaveFileDialog
        {
            FileName = $"decoded_{s.Off:X8}.bin",
            Filter = "Binary (*.bin)|*.bin|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(DialogDir.RomDir)
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && s.Decoded != null)
        {
            File.WriteAllBytes(dlg.FileName, s.Decoded);
            _statusLabel.Text = $"Saved {s.Decoded.Length:N0} bytes to {dlg.FileName}";
        }
    }
}