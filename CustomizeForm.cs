// "BIOS Customization" hub (Ctrl+I): Images (ImageSwapForm) and Recolor (ColorRecolorPanel) tabs over
// the image slots of the whole ROM. Both tabs edit through one ImageQueue, which keeps the editor's
// ImageWork (the input of SaveRom) up to date.
using System.Drawing;

namespace BiosEditor;

sealed class CustomizeForm : Form
{
    readonly ImageWork _work;                             // shared with the editor
    readonly ImageQueue _queue;
    readonly Dictionary<int, byte[]> _secOrig = new();    // decoded content before any swap, by section offset
    readonly List<ImageSwap.Slot> _slots;
    readonly Action _saveRom;

    readonly Panel _host = new();
    ImageSwapForm? _images;
    ColorRecolorPanel? _recolor;

    readonly Button _bImg = new(), _bRec = new();
    readonly Panel _ulImg = new(), _ulRec = new();   // active-tab accent underline
    readonly string _baseTitle;
    int _module = -1;

    public CustomizeForm(byte[] blob, string srcDesc, ImageWork work, Action saveRom,
        byte[]? rom = null, int targetSecOff = -1)
    {
        _work = work; _saveRom = saveRom;
        _baseTitle = $"BIOS customization — {srcDesc}";
        Text = _baseTitle;
        ClientSize = new Size(1380, 840);
        MinimumSize = new Size(1080, 680);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        Ui.DarkForm(this);

        // The open section's slots first, then those of every other section.
        _slots = ImageSwap.Scan(blob);
        if (rom != null) _slots.AddRange(ScanOtherSections(rom, targetSecOff));
        for (int i = 0; i < _slots.Count; i++) _slots[i].Idx = i;
        _queue = new ImageQueue(work, _secOrig);
        _queue.Changed += UpdateCount;

        BuildUi();
        ShowModule(0);
    }

    // Closing hides the hub, so queued swaps can still be changed or cleared after reopening it. The
    // editor disposes it when another ROM is opened.
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason != CloseReason.UserClosing) return;
        e.Cancel = true;
        Hide();
        Owner?.Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _queue.Detach();
        base.Dispose(disposing);
    }

    // Slots get OwnSec = their section's ROM offset.
    List<ImageSwap.Slot> ScanOtherSections(byte[] rom, int targetSecOff)
    {
        var w = new FfWalker(rom);
        w.ScanImage(Array.Empty<int>());
        var secs = w.Vols.SelectMany(v => v.Files).SelectMany(f => f.Sections)
            .Where(s => s.Decoded != null && s.Off != targetSecOff).DistinctBy(s => s.Off).ToList();
        var found = new List<ImageSwap.Slot>[secs.Count];
        Parallel.For(0, secs.Count, i =>
        {
            var s = secs[i];
            var l = new List<ImageSwap.Slot>();
            try { l = ImageSwap.Scan(s.Decoded!); } catch { /* unreadable section: no slots */ }
            if (l.Count == 0)
            {
                try { if (ImageSwap.TryTargetSlot(rom, s, s.Decoded!) is { } t) l.Add(t); }
                catch { /* not a wrapper record */ }
            }
            foreach (var sl in l) sl.OwnSec = s.Off;
            found[i] = l;
        });
        for (int i = 0; i < secs.Count; i++)
            if (found[i].Count > 0) _secOrig[secs[i].Off] = (byte[])secs[i].Decoded!.Clone();
        return found.SelectMany(l => l).ToList();
    }

    const int TabH = 40, TabW = 112;

    void BuildUi()
    {
        // ---- tab strip (added before the host, which is brought to front so Fill takes the rest)
        // ----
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

        _images = new ImageSwapForm(_slots, Text, _queue, _saveRom);
        _images.EmbedIn(_host);

        _recolor = new ColorRecolorPanel(_slots, _queue, _saveRom, Close);
        _recolor.Visible = false;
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
        if (IsDisposed) return;
        int n = _work.Count;
        Text = n > 0 ? $"{_baseTitle} — {n} edit(s) queued (save the ROM to write them)" : _baseTitle;
    }
}
