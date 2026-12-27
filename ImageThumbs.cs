// Small pictures for the image list. Only rows on screen are decoded, one at a time in the background.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;

namespace BiosEditor;

sealed class ImageThumbs : IDisposable
{
    public const int MaxW = 64, MaxH = 36;

    readonly DataGridView _grid;
    readonly ImageQueue _queue;
    readonly Dictionary<ImageSwap.Slot, DataGridViewRow> _rows = new();
    readonly HashSet<DataGridViewRow> _asked = new();   // loaded, or in line to be
    readonly Stack<DataGridViewRow> _line = new();      // newest first: that is what is on screen now
    bool _running, _disposed;

    /// <summary>The grid must already hold its rows (ImageQueue.FillGrid).</summary>
    public ImageThumbs(DataGridView grid, ImageQueue queue)
    {
        (_grid, _queue) = (grid, queue);
        foreach (DataGridViewRow r in grid.Rows) _rows[(ImageSwap.Slot)r.Tag!] = r;
        grid.CellFormatting += OnFormatting;
        queue.SlotChanged += OnSlotChanged;
        queue.Changed += Pump;
    }

    void OnFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.ColumnIndex != ImageQueue.ColThumb || e.RowIndex < 0) return;
        var row = _grid.Rows[e.RowIndex];
        if (!_asked.Add(row)) return;
        _line.Push(row);
        if (!_running && _grid.IsHandleCreated) _grid.BeginInvoke(Pump);
    }

    void OnSlotChanged(ImageSwap.Slot s)
    {
        if (_disposed || !_rows.TryGetValue(s, out var row)) return;
        _asked.Remove(row);
        _grid.InvalidateRow(row.Index);
    }

    async void Pump()
    {
        if (_running) return;
        _running = true;
        try
        {
            // A swap rewrites the bytes read here, so wait until it is done (Changed calls again).
            while (!_disposed && !_queue.Busy && _line.TryPop(out var row))
            {
                if (!row.Displayed) { _asked.Remove(row); continue; }      // scrolled away meanwhile
                Bitmap? bmp = null;
                try
                {
                    byte[] data = ((ImageSwap.Slot)row.Tag!).ImageBytes();
                    bmp = await Task.Run(() => Make(data));
                }
                catch { /* not decodable: the cell stays empty */ }
                if (_disposed || !_asked.Contains(row)) { bmp?.Dispose(); continue; }
                var cell = row.Cells[ImageQueue.ColThumb];
                var old = cell.Value as Image;
                cell.Value = bmp;
                old?.Dispose();
            }
        }
        finally { _running = false; }
    }

    static Bitmap Make(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var src = Image.FromStream(ms);
        double k = Math.Min(1, Math.Min((double)MaxW / src.Width, (double)MaxH / src.Height));
        var bmp = new Bitmap(Math.Max(1, (int)Math.Round(src.Width * k)), Math.Max(1, (int)Math.Round(src.Height * k)));
        using var g = Graphics.FromImage(bmp);
        if (Image.IsAlphaPixelFormat(src.PixelFormat) || (src.Flags & (int)System.Drawing.Imaging.ImageFlags.HasAlpha) != 0)
            Ui.Checkerboard(g, new Rectangle(0, 0, bmp.Width, bmp.Height), 4);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(src, 0, 0, bmp.Width, bmp.Height);
        return bmp;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _grid.CellFormatting -= OnFormatting;
        _queue.SlotChanged -= OnSlotChanged;
        _queue.Changed -= Pump;
        foreach (var row in _rows.Values)
            if (row.Cells.Count > ImageQueue.ColThumb) (row.Cells[ImageQueue.ColThumb].Value as Image)?.Dispose();
    }
}
