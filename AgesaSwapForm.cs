// "AGESA…" dialog (Ctrl+M). HiiEditorForm.OpenUcodeSwap opens it instead of UcodeSwapForm when the ROM
// has a valid AMD directory in its low 16 MB. AgesaSwap.Plan runs on a background thread; Apply hands
// the result to HiiEditorForm.ApplyAgesaSwap as the new Save-ROM base. Force overrides the size and
// package gates.
using System.Drawing;

namespace BiosEditor;

sealed class AgesaSwapForm : Form
{
    readonly byte[] _targetRom;
    readonly string _targetName;
    readonly Action<AgesaSwap.SwapResult, string> _apply;

    string? _srcPath;
    bool _busy;
    AgesaSwap.SwapResult? _result;

    readonly Label _srcBox = new() { AutoSize = false, Text = "(no source selected)", AutoEllipsis = true };
    readonly Button _bBrowse, _bApply, _bClose;
    readonly CheckBox _forceChk;
    readonly Label _verdict = new() { AutoSize = false, AutoEllipsis = true };
    readonly TextBox _report;
    readonly Ui.PaneHeader _hdr = new();

    public AgesaSwapForm(byte[] targetRom, string targetName, Action<AgesaSwap.SwapResult, string> apply)
    {
        _targetRom = targetRom;
        _targetName = targetName;
        _apply = apply;

        Ui.DarkForm(this);
        Text = $"AGESA Swap — {targetName}";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(920, 640);
        MinimumSize = new Size(720, 480);

        // ---- header ----
        _hdr.Accent = Ui.NodeGreen;
        _hdr.Title = "AGESA";
        _hdr.Status = _targetName;
        var hdrWrap = new Panel { Height = 26, Dock = DockStyle.Top, BackColor = Ui.Bar };
        _hdr.Dock = DockStyle.Fill;
        hdrWrap.Controls.Add(_hdr);
        Controls.Add(hdrWrap);

        // ---- source row ----
        var srcPanel = new Panel { Height = 46, Dock = DockStyle.Top, BackColor = Ui.Bar };
        var srcLbl = new Label { Text = "Source ROM:", AutoSize = true, ForeColor = Ui.Muted, Font = Ui.UIFont, Left = 12, Top = 15 };
        _srcBox.Font = Ui.UIFont;
        _srcBox.ForeColor = Ui.Text;
        _srcBox.BackColor = Ui.Input;
        _srcBox.BorderStyle = BorderStyle.FixedSingle;
        _srcBox.Left = 96; _srcBox.Top = 11; _srcBox.Height = 24;
        _srcBox.Width = srcPanel.Width - 96 - 112 - 12;
        _srcBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _bBrowse = new Button { Text = "Browse…", Left = srcPanel.Width - 112 - 12, Top = 9, Width = 100, Height = 28, Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _bBrowse.DarkButton();
        _bBrowse.Click += (_, _) => Browse();
        srcPanel.Controls.AddRange(new Control[] { srcLbl, _srcBox, _bBrowse });
        srcPanel.SizeChanged += (_, _) => { _srcBox.Width = srcPanel.ClientSize.Width - 96 - 112 - 24; };
        Controls.Add(srcPanel);

        // ---- force row (checkbox lives under the source path) ----
        var forcePanel = new Panel { Height = 30, Dock = DockStyle.Top, BackColor = Ui.Bar };
        _forceChk = new CheckBox
        {
            Text = "Force swap even if the chip sizes differ or the AGESA package tokens do not intersect",
            AutoSize = true,
            Left = 12,
            Top = 5,
            ForeColor = Ui.Muted,
            BackColor = Ui.Bar,
            Font = Ui.UIFont,
        };
        _forceChk.CheckedChanged += (_, _) => { if (_srcPath != null) PlanAsync(); };
        forcePanel.Controls.Add(_forceChk);
        Controls.Add(forcePanel);

        // ---- verdict line ----
        var verdictPanel = new Panel { Height = 28, Dock = DockStyle.Top, BackColor = Ui.Panel };
        var vline = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Ui.Hair };
        verdictPanel.Controls.Add(vline);
        _verdict.Font = Ui.UIFont;
        _verdict.ForeColor = Ui.Dim;
        _verdict.AutoSize = false;
        _verdict.Left = 12; _verdict.Top = 6; _verdict.Height = 20;
        _verdict.Width = verdictPanel.Width - 24;
        _verdict.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _verdict.Text = "Pick a source UEFI ROM. Both sides must be Zen-era AMD boards (Zen 1 or later — PSP directories in the low 16 MB) with a chip larger than 16 MB.";
        verdictPanel.Controls.Add(_verdict);
        verdictPanel.SizeChanged += (_, _) => { _verdict.Width = verdictPanel.ClientSize.Width - 24; };
        Controls.Add(verdictPanel);

        // ---- bottom action bar (same-edge dock order lesson: added BEFORE the Fill
        // control; Apply left / Close right, UcodeSwapForm layout idiom) ----
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 52, BackColor = Ui.Bar };
        var barLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Ui.Hair };
        bar.Controls.Add(barLine);
        _bApply = new Button { Text = "Apply to Editor", Size = new Size(140, 34), Left = 12, Top = 9, Enabled = false };
        _bApply.DarkButton(primary: true);
        _bApply.Click += (_, _) => Apply();
        _bClose = new Button { Text = "Close", Size = new Size(88, 34), Top = 9 };
        _bClose.DarkButton();
        _bClose.Click += (_, _) => Close();
        bar.Controls.AddRange(new Control[] { _bApply, _bClose });
        void LayoutBar() => _bClose.SetBounds(bar.ClientSize.Width - 12 - 88, 9, 88, 34);
        bar.SizeChanged += (_, _) => LayoutBar();
        bar.HandleCreated += (_, _) => LayoutBar();
        Controls.Add(bar);

        // ---- report ----
        _report = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = Ui.MonoFont,
            BackColor = Ui.Input,
            ForeColor = Ui.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Dock = DockStyle.Fill,
        };
        Controls.Add(_report);
        _report.BringToFront(); // Fill docks LAST (front of z-order) - UcodeSwapForm idiom

        _report.Text =
            "This is a Zen-era AMD board (Zen 1 or later — AM4/AM5): its low 16 MB holds\r\n" +
            "the AGESA package (PSP firmware, ABL stages, APCB config, ...), described by\r\n" +
            "checksum-valid PSP/BIOS directories.\r\n" +
            "Pick a source UEFI ROM from the SAME platform family and the tool transplants\r\n" +
            "the source's whole low region into this ROM, byte-for-byte.\r\n" +
            "\r\n" +
            "Rules:\r\n" +
            "  - both ROMs must carry PSP directories (Zen-era AMD AMI boards only)\r\n" +
            "  - chip sizes must be equal (ASUS CAP headers stay with their own image)\r\n" +
            "  - the AGESA package token must intersect (ComboAm5 vs ComboAm4 = different\r\n" +
            "    platforms; Force overrides)\r\n" +
            "  - directory checksums travel verbatim; the rest of the ROM never moves\r\n" +
            "  - entries pointing ABOVE 16 MB (GBC/NVAR volumes) must exist on the target\r\n" +
            "    at the same offsets - same-family boards do\r\n" +
            "\r\n" +
            $"Target: {_targetName} ({_targetRom.Length:N0} bytes)\r\n";
    }

    void Browse()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Select source UEFI ROM (AGESA donor)",
            Filter = "BIOS images (*.ROM)|*.ROM|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(DialogDir.RomDir),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _srcPath = dlg.FileName;
        _srcBox.Text = _srcPath;
        PlanAsync();
    }

    async void PlanAsync()
    {
        if (_busy || _srcPath == null) return;
        _busy = true;
        _result = null;
        _bApply.Enabled = false;
        _bBrowse.Enabled = false;
        _forceChk.Enabled = false;
        _verdict.ForeColor = Ui.Muted;
        _verdict.Text = $"Planning AGESA swap from {Path.GetFileName(_srcPath)}… (decoding both ROMs)";
        _report.Text = "Scanning both ROMs (PSP directories + AGESA version strings)…";
        try
        {
            // Argument order is (SOURCE, TARGET), the reverse of UcodeSwap.Plan. Plan clones its
            // inputs.
            var res = await Task.Run(() => AgesaSwap.Plan(RomContainer.Load(_srcPath), _targetRom, _forceChk.Checked));
            _result = res;
            ShowResult(res);
        }
        catch (AgesaSwap.SwapError se)
        {
            _verdict.ForeColor = Ui.NodeRed;
            _verdict.Text = se.Message.Split('\n')[0].Trim();
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"== {_targetName} <- {Path.GetFileName(_srcPath)} ==");
            foreach (var l in se.Lines) sb.AppendLine(l);
            if (se.Lines.Count > 0) sb.AppendLine();
            sb.Append(se.Message);
            _report.Text = sb.ToString();
        }
        catch (Exception ex)
        {
            _verdict.ForeColor = Ui.NodeRed;
            _verdict.Text = ex.Message.Split('\n')[0];
            _report.Text = $"== {_targetName} <- {Path.GetFileName(_srcPath)} ==\r\n\r\n" + ex.Message;
        }
        finally
        {
            _busy = false;
            _bBrowse.Enabled = true;
            _forceChk.Enabled = true;
        }
    }

    void ShowResult(AgesaSwap.SwapResult res)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"== {_targetName} <- {Path.GetFileName(_srcPath)} ==");
        foreach (var l in res.Lines) sb.AppendLine(l);
        _report.Text = sb.ToString();
        _report.SelectionStart = 0;
        _report.ScrollToCaret();

        if (res.NoOp)
        {
            _verdict.ForeColor = Ui.NodeWarn;
            _verdict.Text = "No-op: the source low region is already byte-identical to this ROM's.";
            _bApply.Enabled = false;
            return;
        }
        _verdict.ForeColor = Ui.NodeGreen;
        _verdict.Text = $"{res.SrcDirs} source / {res.DstDirs} target directories - swapping {res.RegionLen:N0} byte(s) of low region " +
            $"(AGESA {res.DstVer} <- {res.SrcVer}). Apply makes it the Save-ROM base.";
        _bApply.Enabled = true;
    }

    void Apply()
    {
        if (_result == null || _srcPath == null) return;
        _apply(_result, Path.GetFileName(_srcPath));
        _verdict.ForeColor = Ui.Accent2;
        _verdict.Text = $"Applied: AGESA low region from {Path.GetFileName(_srcPath)} - Save ROM (Ctrl+R) writes it into the image. " +
            "Picking another source replaces this plan (planning always runs against the pristine ROM).";
    }
}