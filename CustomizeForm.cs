// "BIOS Customization" window (Ctrl+I): scans the whole ROM for image slots and hosts ImageSwapForm over
// them. Its edits go through an ImageQueue, which keeps the editor's ImageWork (the input of SaveRom)
// up to date.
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
    readonly string _baseTitle;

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
        UpdateCount();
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

    void BuildUi()
    {
        _host.Dock = DockStyle.Fill;
        _host.BackColor = Ui.Panel;
        Controls.Add(_host);

        new ImageSwapForm(_slots, Text, _queue, _saveRom).EmbedIn(_host);

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { e.Handled = true; Close(); }
        };
    }

    void UpdateCount()
    {
        if (IsDisposed) return;
        int n = _work.Count;
        Text = n > 0 ? $"{_baseTitle} — {n} edit(s) queued (save the ROM to write them)" : _baseTitle;
    }
}
