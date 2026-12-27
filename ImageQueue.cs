// The Customize window's queue of image edits (swaps and recolors). Edits in one store or bank build on
// each other, so they are all added, replaced and undone here. After each change the queue rewrites the
// editor's ImageWork, which SaveRom reads.
using System.Drawing;

namespace BiosEditor;

/// <summary>Queued image edits in the form RomWriter.Rebuild takes. Owned by the editor.</summary>
sealed class ImageWork
{
    /// <summary>Edits of one section other than the target, in that section's coordinates.</summary>
    public sealed class Section
    {
        public byte[] Orig = Array.Empty<byte>();   // decoded content before any swap
        public readonly List<RomWriter.BlobPatch> Patches = new();
        public readonly List<SpliceEvent> Splices = new();
    }

    public readonly List<RomWriter.BlobPatch> Patches = new();    // target section, blob coordinates
    public readonly List<SpliceEvent> Splices = new();            // target section, blob coordinates
    public readonly Dictionary<int, byte[]> Logo = new();         // section offset -> its whole new content
    public readonly Dictionary<int, Section> Sections = new();    // by section offset
    public readonly List<string> Log = new();                     // one line per edit

    public int Count => Log.Count;

    public void Clear()
    {
        Patches.Clear(); Splices.Clear(); Logo.Clear(); Sections.Clear(); Log.Clear();
    }
}

sealed class ImageQueue
{
    public sealed class Entry
    {
        public ImageSwap.Slot Slot = null!;
        public bool Recolor;
        public bool Gap;             // re-encoded stream is shorter than the original
        public string Desc = "";
        public byte[]? Base;         // recolor: the image it started from, so a second one doesn't stack
    }

    readonly Dictionary<ImageSwap.Slot, Entry> _entries = new();
    readonly Dictionary<(int Sec, int Off), ImageSwap.SwapOut> _payloads = new();
    readonly Dictionary<int, byte[]> _secOrig;
    readonly Dictionary<ImageSwap.Slot, string> _failed = new();
    ImageSwap.Slot? _working;
    ImageWork? _work;                // null once the hub is gone

    /// <summary>Raised on the UI thread after the queue or its busy state changed.</summary>
    public event Action? Changed;
    /// <summary>Raised for each slot whose current image changed, before Changed.</summary>
    public event Action<ImageSwap.Slot>? SlotChanged;

    public ImageQueue(ImageWork work, Dictionary<int, byte[]> secOrig) { _work = work; _secOrig = secOrig; }

    public int Count => _entries.Count;
    public bool Busy => _working != null;

    /// <summary>Stop writing to the editor's work; a swap may still be running when the ROM is closed.</summary>
    public void Detach() => _work = null;

    /// <summary>The edit that covers this slot: its own, or that of a byte-identical twin.</summary>
    public Entry? For(ImageSwap.Slot s)
    {
        if (_entries.TryGetValue(s, out var e)) return e;
        foreach (var t in s.TwinSlots) if (_entries.TryGetValue(t, out e)) return e;
        return null;
    }

    public (string Text, Color Color) Status(ImageSwap.Slot s)
    {
        if (ReferenceEquals(_working, s)) return ("working…", Ui.Accent2);
        if (_failed.TryGetValue(s, out var f)) return (f, Ui.NodeRed);
        var e = For(s);
        if (e == null) return ("", Ui.Dim);
        string verb = e.Recolor ? "recolored" : "swapped";
        if (!ReferenceEquals(e.Slot, s)) return ($"{verb} with its twin #{e.Slot.Idx}", Ui.NodeGreen);
        return e.Gap ? ($"{verb} (stream short — gap)", Ui.NodeWarn) : ($"{verb} — pending ROM save", Ui.NodeGreen);
    }

    public Task<ImageSwap.SwapOut> ApplyAsync(ImageSwap.Slot slot, Func<byte[]> image, bool recolor, string desc,
        byte[]? baseImage, Action<string> progress) => Run(slot, recolor ? "recolor FAILED" : "swap FAILED", async () =>
    {
        var so = await Task.Run(() => ImageSwap.Swap(slot, image(), progress));
        foreach (var t in slot.TwinSlots) _entries.Remove(t);
        _entries[slot] = new Entry { Slot = slot, Recolor = recolor, Gap = so.GapFallback, Desc = desc, Base = baseImage };
        Put(so);
        foreach (var x in so.Extras) Put(x);
        return so;
    });

    /// <summary>Undo the edit that covers this slot. False when there is none.</summary>
    public async Task<bool> ClearAsync(ImageSwap.Slot slot)
    {
        var e = For(slot);
        if (e == null) return false;
        return await Run(e.Slot, "clear FAILED", async () =>
        {
            var others = _entries.Keys.Where(k => !ReferenceEquals(k, e.Slot)).ToList();
            var (drop, put) = await Task.Run(() => ImageSwap.Undo(e.Slot, others));
            _entries.Remove(e.Slot);
            foreach (int off in drop) _payloads.Remove((e.Slot.OwnSec, off));
            foreach (var so in put) Put(so);
            return true;
        });
    }

    // Newest wins: it was built on the slot's shared content, so it carries every earlier swap.
    void Put(ImageSwap.SwapOut so) => _payloads[(so.Slot.OwnSec, so.Off)] = so;

    async Task<T> Run<T>(ImageSwap.Slot slot, string failText, Func<Task<T>> job)
    {
        if (Busy) throw new InvalidOperationException("another image is still being processed");
        _working = slot;
        _failed.Remove(slot);
        Changed?.Invoke();
        try { return await job(); }
        catch { _failed[slot] = failText; throw; }
        finally
        {
            _working = null;
            if (_work != null)
            {
                WriteWork(_work);
                SlotChanged?.Invoke(slot);
                foreach (var t in slot.TwinSlots) SlotChanged?.Invoke(t);
                Changed?.Invoke();
            }
        }
    }

    void WriteWork(ImageWork w)
    {
        w.Clear();
        foreach (var (key, so) in _payloads.OrderBy(kv => kv.Key.Sec).ThenBy(kv => kv.Key.Off))
        {
            var s = so.Slot;
            if (s.IsTargetContent) { w.Logo[s.BlobOff] = so.NewContent; continue; }
            var patches = w.Patches;
            var splices = w.Splices;
            if (key.Sec >= 0)
            {
                if (!w.Sections.TryGetValue(key.Sec, out var sec))
                    w.Sections[key.Sec] = sec = new ImageWork.Section { Orig = _secOrig[key.Sec] };
                (patches, splices) = (sec.Patches, sec.Splices);
            }
            string what = $"image slot {s.Idx} ({s.ModelName} {s.KindName} {s.Width}x{s.Height})";
            if (so.PrevRegion != null)
                splices.Add(new SpliceEvent { Off = so.Off, Prev = so.PrevRegion, Next = so.NewContent, Desc = what });
            else
                patches.Add(new RomWriter.BlobPatch { Off = so.Off, Data = so.Data, Seq = so.Seq, What = what });
        }
        foreach (var e in _entries.Values.OrderBy(e => e.Slot.Idx))
        {
            var s = e.Slot;
            string where = s.OwnSec >= 0 ? $"section 0x{s.OwnSec:X8}" : "the open section";
            string twins = s.TwinSlots.Count > 0 ? $", and {s.TwinSlots.Count} identical cop{(s.TwinSlots.Count == 1 ? "y" : "ies")}" : "";
            w.Log.Add($"slot {s.Idx} {s.KindName} {s.Width}x{s.Height} in {where}, {s.ModelName} @0x{Offset(s):X}{twins}: {e.Desc}");
        }
    }

    // ================= texts for the user =================

    /// <summary>Offset that tells slots apart: the record inside its store or bank, else the section
    /// offset.</summary>
    public static int Offset(ImageSwap.Slot s) =>
        s.Model == ImageSwap.SlotModel.StoreRecord ? s.RecOff : s.BlobOff;

    public static string Describe(ImageSwap.Slot s) => $"{s.KindName} {s.Width}x{s.Height} — " + s.Model switch
    {
        ImageSwap.SlotModel.StoreRecord =>
            $"{s.ModelName} record id {s.ImgId} @0x{s.RecOff:X}: {s.PngSize:N0} B. All images in this {s.ModelName} are compressed together, so a swap re-encodes the whole {s.ModelName}",
        ImageSwap.SlotModel.ContainerItem => $"container item @0x{s.ItemOff:X}: {s.ImgLen:N0} B",
        ImageSwap.SlotModel.PinnedRec => $"{s.ModelName} record id {s.ImgId} @0x{s.RecOff:X8}: {s.ImgLen:N0} B",
        ImageSwap.SlotModel.GalleryRec => $"gallery record @0x{s.BlobOff:X8}: {s.ImgLen:N0} B",
        ImageSwap.SlotModel.RawRecord or ImageSwap.SlotModel.FreeformRec =>
            $"{s.ModelName} record @0x{s.BlobOff:X8}: {s.OriginalImageBytes().Length:N0} B" +
            (s.TwinSlots.Count > 0 ? $"; {s.TwinSlots.Count} identical cop{(s.TwinSlots.Count == 1 ? "y is" : "ies are")} swapped with it" : ""),
        _ => $"content {s.ContentLen:N0} B, stream {s.StreamLen:N0} B, budget {s.Budget:N0} B",
    };

    /// <summary>What a swap will do with an image of this kind and size.</summary>
    public static string Plan(ImageSwap.Slot s, ImageSwap.ImgKind kind, int len)
    {
        int budget = s.Budget, over = len - budget;
        if (kind == ImageSwap.ImgKind.Raw) return $"unknown format — written as it is ({len:N0} B, slot holds {budget:N0} B)";
        if (s.Kind == ImageSwap.ImgKind.Dib) return $"converted to the slot's 32-bit pixels; the image must be {s.Width} px wide";
        if (ImageSwap.ConvertsToSlotFormat(s, kind))
            return $"converted to {s.KindName}, the slot's format, then fitted into {budget:N0} B";
        if (s.Model == ImageSwap.SlotModel.RawRecord)
        {
            over = len - s.OriginalImageBytes().Length;
            return over <= 0 ? $"fits — the record shrinks by {-over:N0} B" : $"{over:N0} B larger than the original — the record grows";
        }
        if (s.Model == ImageSwap.SlotModel.FreeformRec)
            return over <= 0 ? $"fits — padded by {-over:N0} B to the original size" : $"{over:N0} B larger than the original — the record grows";
        return over <= 0 ? $"fits — padded by {-over:N0} B to the slot's {budget:N0} B"
            : $"{over:N0} B too large — recompressed, as JPEG if needed, to fit {budget:N0} B";
    }

    // ================= slot grid =================

    public const int ColThumb = 1, ColSection = 2, ColOffset = 3, ColKind = 4, ColDims = 5;

    public static void FillGrid(DataGridView grid, List<ImageSwap.Slot> slots)
    {
        foreach (var (name, w) in new[] { ("#", 48), ("section", 92), ("offset", 92), ("kind", 56), ("dimensions", 92),
            ("budget", 84), ("stream", 84), ("model", 76) })
            grid.Columns.Add(Ui.GridCol(name, w));
        var thumb = new DataGridViewImageColumn
        {
            HeaderText = "image",
            Width = ImageThumbs.MaxW + 12,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            ImageLayout = DataGridViewImageCellLayout.Normal,
        };
        thumb.DefaultCellStyle.NullValue = null;        // no red X while it is still loading
        thumb.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        grid.Columns.Insert(ColThumb, thumb);
        var st = Ui.GridCol("status", 180);
        st.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        st.FillWeight = 100;
        grid.Columns.Add(st);
        var rows = new DataGridViewRow[slots.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            var s = slots[i];
            object?[] v = [s.Idx.ToString(), null, s.OwnSec >= 0 ? $"0x{s.OwnSec:X8}" : "main", $"0x{Offset(s):X8}",
                s.KindName, $"{s.Width}x{s.Height}", s.Budget.ToString("N0"),
                s.StreamDisplay, s.ModelName, ""];
            rows[i] = new DataGridViewRow { Tag = s, Height = ImageThumbs.MaxH + 6 };
            rows[i].CreateCells(grid, v!);
        }
        grid.Rows.AddRange(rows);
    }

    public void RefreshStatus(DataGridView grid)
    {
        int col = grid.Columns.Count - 1;
        foreach (DataGridViewRow row in grid.Rows)
        {
            var (text, color) = Status((ImageSwap.Slot)row.Tag!);
            var cell = row.Cells[col];
            if (!Equals(cell.Value, text)) cell.Value = text;
            if (text.Length > 0) cell.Style.ForeColor = color;
        }
    }

    public static void Filter(DataGridView grid, string text)
    {
        string f = text.Trim();
        foreach (DataGridViewRow row in grid.Rows)
        {
            var slot = (ImageSwap.Slot)row.Tag!;
            bool hit = f.Length == 0 || slot.Desc.Contains(f, StringComparison.OrdinalIgnoreCase)
                || slot.ModelName.Contains(f, StringComparison.OrdinalIgnoreCase);
            for (int c = ColSection; c <= ColDims && !hit; c++)
                hit = row.Cells[c].Value?.ToString()?.Contains(f, StringComparison.OrdinalIgnoreCase) == true;
            if (row.Visible != hit) row.Visible = hit;
        }
        int first = grid.Rows.GetFirstRow(DataGridViewElementStates.Visible);
        if (first >= 0) grid.FirstDisplayedScrollingRowIndex = first;
        // The buttons act on the selected row, so it must be one the user can see.
        if (grid.SelectedRows.Count > 0 && grid.SelectedRows[0].Visible) return;
        grid.ClearSelection();
        if (first >= 0) grid.Rows[first].Selected = true;
    }
}
