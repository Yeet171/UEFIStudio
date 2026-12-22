// UcodeSwapForm.cs — "Microcode…" dialog (Ctrl+M) for the HII editor (ROM-opened blobs).
//
// The user-facing microcode flow: pick ANOTHER UEFI ROM as the source, and the tool
// finds the microcode in it and queues the swaps for you (UcodeSwap.Plan):
//   - Chipset check = CPU sig-FAMILY overlap (>=1 shared (family, model) sig pair):
//     there is no reliable chipset string inside a ROM image, but the microcode sig
//     set is the portable in-ROM fingerprint of the chipset/CPU era. Zero overlap
//     blocks the swap with an explanation; the Force checkbox overrides (--force).
//   - Per container: the source must COVER the target's sig set (no silent coverage
//     loss) and be NEWER (rev, then date); byte-identical = already current; target
//     newer = kept. Unmatched source containers are reported as inject candidates
//     (v1 swaps, it does not inject).
//
// The plan runs on a background thread (both ROMs are scanned). RAW-op results are
// pre-baked into the plan (offset-neutral); compressed-section ops replay at ROM-save
// time. Apply hands the SwapResult to HiiEditorForm.ApplyUcodeSwap (wholesale bucket
// replacement - planning always runs against the pristine ROM, so re-applying from a
// different source is safe and idempotent).
using System.Drawing;

namespace BiosEditor;

sealed class UcodeSwapForm : Form
{
    readonly byte[] _targetRom;
    readonly string _targetName;
    readonly Action<UcodeSwap.SwapResult, string> _apply;

    string? _srcPath;
    bool _busy;
    UcodeSwap.SwapResult? _result;

    readonly Label _srcBox = new() { AutoSize = false, Text = "(no source selected)", AutoEllipsis = true };
    readonly Button _bBrowse, _bApply, _bClose;
    readonly CheckBox _forceChk;
    readonly Label _verdict = new() { AutoSize = false, AutoEllipsis = true };
    readonly TextBox _report;
    readonly Ui.PaneHeader _hdr = new();

    public UcodeSwapForm(byte[] targetRom, string targetName, Action<UcodeSwap.SwapResult, string> apply)
    {
        _targetRom = targetRom;
        _targetName = targetName;
        _apply = apply;

        Ui.DarkForm(this);
        Text = $"Microcode Swap — {targetName}";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(920, 640);
        MinimumSize = new Size(720, 480);

        // ---- header ----
        _hdr.Accent = Ui.NodeCyan;
        _hdr.Title = "MICROCODE";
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
            Text = "Force swap even if the CPU-sig families do not overlap (chipset-era check)",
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
        _verdict.Text = "Pick a source UEFI ROM to scan. The chipset-era check requires >=1 shared CPU-sig family.";
        verdictPanel.Controls.Add(_verdict);
        verdictPanel.SizeChanged += (_, _) => { _verdict.Width = verdictPanel.ClientSize.Width - 24; };
        Controls.Add(verdictPanel);

        // ---- bottom action bar (same-edge dock order lesson: added BEFORE the Fill
        // control; Apply left / Close right, ImageSwapForm layout idiom) ----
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
        _report.BringToFront(); // Fill docks LAST (front of z-order) - ImageSwapForm idiom

        _report.Text =
            "Pick a source UEFI ROM (Browse…) - the tool scans both images, checks the\r\n" +
            "CPU-sig-family overlap (the in-ROM chipset-era fingerprint), matches every\r\n" +
            "microcode container, and queues the newer covering replacements for you.\r\n" +
            "\r\n" +
            "Rules:\r\n" +
            "  - a source container may replace a target container only if it COVERS its\r\n" +
            "    sig set (primary sig + multi-sig table) and is NEWER (rev, then date)\r\n" +
            "  - byte-identical source = already current (skipped); target newer = kept\r\n" +
            "  - RAW-body hosts are spliced in place (zero ROM movement); compressed\r\n" +
            "    hosts (e.g. Gigabyte Z77D3H) re-encode their section at Save ROM time\r\n" +
            "  - unmatched source containers are listed as inject candidates (v1 swaps)\r\n" +
            "\r\n" +
            $"Target: {_targetName} ({_targetRom.Length:N0} bytes)\r\n";
    }

    void Browse()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Select source UEFI ROM (microcode donor)",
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
        _verdict.Text = $"Planning microcode swap from {Path.GetFileName(_srcPath)}… (scanning both ROMs)";
        _report.Text = "Scanning both ROMs and matching microcode containers…";
        try
        {
            // Plan clones its inputs internally - the editor's pristine _rom is safe
            // to hand over, and re-planning after a Force toggle is always vs pristine.
            var res = await Task.Run(() => UcodeSwap.Plan(_targetRom, RomContainer.Load(_srcPath), _forceChk.Checked));
            _result = res;
            ShowResult(res);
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

    void ShowResult(UcodeSwap.SwapResult res)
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
            _verdict.Text = "No-op: the source adds no newer covering microcode for this ROM.";
            _bApply.Enabled = false;
            return;
        }
        _verdict.ForeColor = res.SharedFams.Count > 0 ? Ui.NodeGreen : Ui.NodeWarn;
        _verdict.Text = $"{res.Swaps} swap(s): {res.RawApplied} raw host(s) spliced, {res.CompGroups} compressed section(s) to rebuild - " +
            $"{res.Current} already-current, {res.Kept} kept (target newer), {res.Uncovered} uncovered. Apply queues them for Save ROM.";
        _bApply.Enabled = true;
    }

    void Apply()
    {
        if (_result == null || _srcPath == null) return;
        _apply(_result, Path.GetFileName(_srcPath));
        _verdict.ForeColor = Ui.Accent2;
        _verdict.Text = $"Applied: {_result.Swaps} microcode swap(s) queued from {Path.GetFileName(_srcPath)} - Save ROM (Ctrl+R) writes them into the image. " +
            "Picking another source replaces this plan (planning always runs against the pristine ROM).";
    }
}