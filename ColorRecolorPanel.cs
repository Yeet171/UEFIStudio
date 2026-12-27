using System.Buffers.Binary;
// Recolor sliders of the Images window (hue, saturation, brightness), and the pixel work behind them:
// the HSV shift and the encoders that put the result back in the slot's format.
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BiosEditor;

sealed class ColorRecolorPanel : UserControl
{
    /// <summary>What the sliders say: hue in degrees, the others in percent.</summary>
    public readonly record struct Shift(int Hue, int Sat, int Val, bool KeepGrays)
    {
        public bool IsZero => Hue == 0 && Sat == 0 && Val == 0;
        public override string ToString() =>
            $"H{FmtSigned(Hue)}° S{FmtSigned(Sat)} V{FmtSigned(Val)}{(KeepGrays ? ", gray-prot" : "")}";
    }

    readonly DarkTrackBar _tHue = new(), _tSat = new(), _tVal = new();
    readonly Label _lHue = new(), _lSat = new(), _lVal = new();
    readonly CheckBox _chkGray = new();
    readonly Button _bReset = new();
    bool _quiet;                                       // Value is being set by code

    /// <summary>Raised when the user moves a slider, resets them or ticks the box.</summary>
    public event Action? Changed;

    public const int FixedHeight = 140;

    public ColorRecolorPanel()
    {
        BackColor = Ui.Panel;
        var rows = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 4,
            BackColor = Ui.Panel,
            Padding = new Padding(0, 2, 0, 0),
        };
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64f));
        for (int r = 0; r < 3; r++) rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
        rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));
        AddSliderRow(rows, 0, "hue", _tHue, _lHue, -180, 180);
        AddSliderRow(rows, 1, "saturation", _tSat, _lSat, -100, 100);
        AddSliderRow(rows, 2, "brightness", _tVal, _lVal, -100, 100);

        var last = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Panel, Margin = new Padding(0) };
        _chkGray.AutoSize = true;
        _chkGray.Checked = true;
        _chkGray.Text = "protect grays (black, white and gray stay as they are)";
        _chkGray.ForeColor = Ui.Muted;
        _chkGray.Font = Ui.UIFont;
        _chkGray.Location = new Point(3, 8);
        _chkGray.CheckedChanged += (_, _) => Raise();
        _bReset.Text = "Reset Sliders";
        _bReset.AutoSize = false;
        _bReset.DarkButton(false);
        _bReset.Dock = DockStyle.Right;
        _bReset.Width = 112;
        _bReset.Click += (_, _) => { Value = Value with { Hue = 0, Sat = 0, Val = 0 }; Changed?.Invoke(); };
        last.Controls.Add(_chkGray);
        last.Controls.Add(_bReset);
        last.Padding = new Padding(0, 4, 0, 4);
        rows.Controls.Add(last, 0, 3);
        rows.SetColumnSpan(last, 3);
        Controls.Add(rows);

        foreach (var t in new[] { _tHue, _tSat, _tVal }) t.ValueChanged += (_, _) => Raise();
        UpdateLabels();
    }

    /// <summary>Whether the sliders can be moved. Use this, not Enabled: Windows draws the labels of a
    /// disabled panel in near-black, unreadable on the dark background.</summary>
    public bool Active
    {
        set { foreach (var c in new Control[] { _tHue, _tSat, _tVal, _bReset }) c.Enabled = value; }
    }

    /// <summary>Setting it does not raise Changed.</summary>
    public Shift Value
    {
        get => new(_tHue.Value, _tSat.Value, _tVal.Value, _chkGray.Checked);
        set
        {
            _quiet = true;
            (_tHue.Value, _tSat.Value, _tVal.Value, _chkGray.Checked) = (value.Hue, value.Sat, value.Val, value.KeepGrays);
            _quiet = false;
            UpdateLabels();
        }
    }

    void Raise()
    {
        if (_quiet) return;
        UpdateLabels();
        Changed?.Invoke();
    }

    void UpdateLabels()
    {
        _lHue.Text = FmtSigned(_tHue.Value) + "°";
        _lSat.Text = FmtSigned(_tSat.Value);
        _lVal.Text = FmtSigned(_tVal.Value);
    }

    static string FmtSigned(int v) => (v >= 0 ? "+" : "") + v;

    void AddSliderRow(TableLayoutPanel tlp, int row, string name, DarkTrackBar tb, Label valLbl, int min, int max)
    {
        var l = new Label
        {
            Text = name,
            AutoSize = true,
            ForeColor = Ui.Muted,
            Font = Ui.UIFont,
            Margin = new Padding(3, 8, 0, 0),
        };
        tb.Minimum = min; tb.Maximum = max; tb.Value = 0;
        tb.TickStyle = TickStyle.None;
        tb.Dock = DockStyle.Fill;
        valLbl.AutoSize = false;
        valLbl.Size = new Size(58, 22);
        valLbl.TextAlign = ContentAlignment.MiddleLeft;
        valLbl.ForeColor = Ui.Text;
        valLbl.Font = Ui.MonoFont;
        valLbl.Margin = new Padding(3, 4, 0, 0);
        tlp.Controls.Add(l, 0, row);
        tlp.Controls.Add(tb, 1, row);
        tlp.Controls.Add(valLbl, 2, row);
    }

    /// <summary>The recolored image, in the slot's format where that fits. Null data: no pixel would
    /// change. Note names any loss.</summary>
    internal static (byte[]? Data, string Note) Render(ImageSwap.Slot s, byte[] data, Bitmap src, Shift v, out Bitmap picture)
    {
        lock (src)
        {
            picture = Recolor(src, v.Hue, v.Sat, v.Val, v.KeepGrays);
            if (SamePixels(src, picture)) return (null, "");
        }
        return RecolorPalette(data, v.Hue, v.Sat, v.Val, v.KeepGrays) is { } own ? (own, "") : EncodeFor(s, picture);
    }

    /// <summary>Exact copy of the picture as 32-bit pixels: drawing it would round see-through ones.
    /// Null when it cannot be decoded.</summary>
    internal static Bitmap? Decode(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data);
            using var tmp = new Bitmap(ms);
            return Recolor(tmp, 0, 0, 0, false);
        }
        catch { return null; }
    }

    // The recolored picture in the slot's own format where that fits. A PNG with transparency that is
    // still too big gets its colors rounded, since JPEG would turn the transparent parts black; JPEG
    // is the last resort. Note tells the user about any such loss.
    internal static (byte[] Data, string Note) EncodeFor(ImageSwap.Slot s, Bitmap bmp)
    {
        byte[]? own = s.Kind switch
        {
            ImageSwap.ImgKind.Png or ImageSwap.ImgKind.Dib => EncodePng(bmp),
            ImageSwap.ImgKind.Bmp => ImageSwap.EncodeBmp(bmp, s.BmpBits),
            _ => null,
        };
        string lost = "";
        if (s.Kind == ImageSwap.ImgKind.Png && own!.Length > s.Budget)
        {
            byte[] tight = EncodePngTight(bmp, 8, out bool alpha);
            if (tight.Length < own.Length) own = tight;
            if (own.Length > s.Budget && alpha && !ImageSwap.ConvertsToSlotFormat(s, ImageSwap.ImgKind.Jpeg))
            {
                for (int bits = 7; bits >= 4; bits--)
                {
                    byte[] less = EncodePngTight(bmp, bits, out _);
                    if (less.Length <= s.Budget) return (less, $"colors rounded to {bits} bits to fit");
                }
                lost = "no PNG fits: becomes a JPEG, transparent parts turn black";
            }
        }
        bool keep = own != null && (own.Length <= s.Budget || s.Kind == ImageSwap.ImgKind.Dib
            || ImageSwap.ConvertsToSlotFormat(s, ImageSwap.ImgKind.Jpeg));
        return keep ? (own!, "") : (EncodeJpeg(bmp, 92), lost);
    }

    // ================= HSV math =================

    static int ShiftColor(int p, float hs, float ss, float vs, bool protectGrays)
    {
        RgbToHsv((p >>> 16) & 0xFF, (p >>> 8) & 0xFF, p & 0xFF, out float hh, out float sat, out float val);
        if (protectGrays && sat < 0.30f) return p;   // grays stay untouched
        hh = (hh + hs % 1f + 1f) % 1f;
        sat = Clamp01(sat + ss);
        val = Clamp01(val + vs);
        HsvToRgb(hh, sat, val, out int r2, out int g2, out int b2);
        return (p & unchecked((int)0xFF000000)) | (r2 << 16) | (g2 << 8) | b2;
    }

    // A palette image (BMP up to 8 bpp, indexed PNG) is recolored in its color table alone: format
    // and size stay exactly as they were. Null when the image has no palette.
    internal static byte[]? RecolorPalette(byte[] img, int hueShift, int satShift, int valShift, bool protectGrays)
    {
        float hs = hueShift / 360f, ss = satShift / 100f, vs = valShift / 100f;
        var kind = ImageSwap.DetectKind(img, 0);
        if (kind == ImageSwap.ImgKind.Bmp && img.Length > 54)
        {
            int bits = BitConverter.ToUInt16(img, 28);
            long at = 14L + BitConverter.ToUInt32(img, 14), pixels = BitConverter.ToUInt32(img, 10);
            if (bits is not (1 or 4 or 8) || at < 54 || pixels > img.Length) return null;
            uint used = BitConverter.ToUInt32(img, 46);
            long n = used is 0 or > 256 ? 1L << bits : used;
            n = Math.Min(n, (pixels - at) / 4);
            if (n <= 0) return null;
            var res = (byte[])img.Clone();
            for (int o = (int)at; n > 0; n--, o += 4)
            {
                int c = ShiftColor(res[o + 2] << 16 | res[o + 1] << 8 | res[o], hs, ss, vs, protectGrays);
                (res[o + 2], res[o + 1], res[o]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c);
            }
            return res;
        }
        if (kind == ImageSwap.ImgKind.Png && img.Length > 33 && img[25] == 3)
        {
            for (long o = 8; o + 12 <= img.Length;)
            {
                long len = BinaryPrimitives.ReadUInt32BigEndian(img.AsSpan((int)o));
                if (o + 12 + len > img.Length) return null;
                if (img.AsSpan((int)o + 4, 4).SequenceEqual("PLTE"u8))
                {
                    var res = (byte[])img.Clone();
                    int d = (int)o + 8;
                    for (int i = d; i + 3 <= d + len; i += 3)
                    {
                        int c = ShiftColor(res[i] << 16 | res[i + 1] << 8 | res[i + 2], hs, ss, vs, protectGrays);
                        (res[i], res[i + 1], res[i + 2]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c);
                    }
                    BinaryPrimitives.WriteUInt32BigEndian(res.AsSpan(d + (int)len), Crc32(res.AsSpan((int)o + 4, (int)len + 4)));
                    return res;
                }
                o += 12 + len;
            }
        }
        return null;
    }

    internal static Bitmap Recolor(Bitmap src, int hueShift, int satShift, int valShift, bool protectGrays)
    {
        int w = src.Width, h = src.Height;
        var rect = new Rectangle(0, 0, w, h);
        // Source is normalized to tightly-strided 32bpp ARGB by GetSrc; read it
        // defensively anyway (stride handling for anything else).
        int[] px = ReadArgb(src, w, h, rect);

        if (hueShift != 0 || satShift != 0 || valShift != 0)
        {
            float hs = hueShift / 360f;
            float ss = satShift / 100f;
            float vs = valShift / 100f;
            for (int i = 0; i < px.Length; i++) px[i] = ShiftColor(px[i], hs, ss, vs, protectGrays);
        }

        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(px, 0, data.Scan0, px.Length); }
        finally { dst.UnlockBits(data); }
        return dst;
    }

    internal static int[] ReadArgb(Bitmap src, int w, int h, Rectangle rect)
    {
        var px = new int[w * h];
        if (src.PixelFormat == PixelFormat.Format32bppArgb || src.PixelFormat == PixelFormat.Format32bppPArgb)
        {
            var sd = src.LockBits(rect, ImageLockMode.ReadOnly, src.PixelFormat);
            try
            {
                int stride = Math.Abs(sd.Stride);
                if (stride == w * 4) Marshal.Copy(sd.Scan0, px, 0, px.Length);
                else
                {
                    var row = new byte[w * 4];
                    for (int y = 0; y < h; y++)
                    {
                        Marshal.Copy(IntPtr.Add(sd.Scan0, y * stride), row, 0, w * 4);
                        Buffer.BlockCopy(row, 0, px, y * w * 4, w * 4);
                    }
                }
            }
            finally { src.UnlockBits(sd); }
            return px;
        }
        // Any other pixel format: normalize through GDI+ first.
        using var tmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(tmp)) g.DrawImage(src, new Rectangle(0, 0, w, h));
        var td = tmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(td.Scan0, px, 0, px.Length); }
        finally { tmp.UnlockBits(td); }
        return px;
    }

    static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    internal static void RgbToHsv(int r8, int g8, int b8, out float h, out float s, out float v)
    {
        float r = r8 / 255f, g = g8 / 255f, b = b8 / 255f;
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        v = max;
        float d = max - min;
        s = max <= 0f ? 0f : d / max;
        if (d <= 0f) { h = 0f; return; }
        if (max == r) h = (g - b) / d % 6f;
        else if (max == g) h = (b - r) / d + 2f;
        else h = (r - g) / d + 4f;
        h /= 6f;
        if (h < 0f) h += 1f;
    }

    internal static void HsvToRgb(float h, float s, float v, out int r8, out int g8, out int b8)
    {
        if (s <= 0f)
        {
            r8 = g8 = b8 = (int)Math.Round(v * 255f);
            return;
        }
        float hh = h * 6f;
        int i = (int)Math.Floor(hh);
        float f = hh - i;
        float p = v * (1 - s);
        float q = v * (1 - s * f);
        float t = v * (1 - s * (1 - f));
        float r, g, b;
        switch (((i % 6) + 6) % 6)
        {
            case 0: r = v; g = t; b = p; break;
            case 1: r = q; g = v; b = p; break;
            case 2: r = p; g = v; b = t; break;
            case 3: r = p; g = q; b = v; break;
            case 4: r = t; g = p; b = v; break;
            default: r = v; g = p; b = q; break;
        }
        r8 = (int)Math.Round(r * 255f);
        g8 = (int)Math.Round(g * 255f);
        b8 = (int)Math.Round(b * 255f);
    }

    internal static byte[] EncodePng(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    // GDI+ compresses PNG poorly: try every filter and the per-row choice at the highest level, keep
    // the smallest. Fully transparent pixels lose their unseen color; below 8 bits colors are rounded.
    internal static byte[] EncodePngTight(Bitmap bmp, int bits, out bool alpha)
    {
        int w = bmp.Width, h = bmp.Height;
        int[] px = ReadArgb(bmp, w, h, new Rectangle(0, 0, w, h));
        alpha = px.Any(p => (p >>> 24) != 255);
        int bpp = alpha ? 4 : 3, stride = w * bpp;
        var tone = new byte[256];
        int max = (1 << bits) - 1;
        for (int i = 0; i < 256; i++) tone[i] = (byte)(((i * max + 127) / 255 * 255 + max / 2) / max);
        var raw = new byte[stride * h];
        for (int i = 0, o = 0; i < px.Length; i++, o += bpp)
        {
            int p = px[i] >>> 24 == 0 ? 0 : px[i];
            (raw[o], raw[o + 1], raw[o + 2]) = (tone[(p >> 16) & 0xFF], tone[(p >> 8) & 0xFF], tone[p & 0xFF]);
            if (alpha) raw[o + 3] = (byte)(p >>> 24);
        }
        var tries = new byte[6][];      // none, left, up, average, Paeth, best filter of each row
        for (int f = 0; f < 6; f++) tries[f] = new byte[(stride + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * (stride + 1), pick = 0;
            long least = long.MaxValue;
            for (int f = 0; f < 5; f++)
            {
                var buf = tries[f];
                long sum = 0;
                buf[row] = (byte)f;
                for (int x = 0; x < stride; x++)
                {
                    int at = y * stride + x;
                    int l = x >= bpp ? raw[at - bpp] : 0, u = y > 0 ? raw[at - stride] : 0;
                    int c = x >= bpp && y > 0 ? raw[at - stride - bpp] : 0;
                    int guess = f switch { 0 => 0, 1 => l, 2 => u, 3 => (l + u) / 2, _ => Paeth(l, u, c) };
                    byte d = (byte)(raw[at] - guess);
                    buf[row + 1 + x] = d;
                    sum += Math.Min(d, 256 - d);
                }
                if (sum < least) (least, pick) = (sum, f);
            }
            Array.Copy(tries[pick], row, tries[5], row, stride + 1);
        }
        var packed = new byte[6][];
        System.Threading.Tasks.Parallel.For(0, 6, f =>
        {
            using var z = new MemoryStream();
            using (var c = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.SmallestSize, true)) c.Write(tries[f]);
            packed[f] = z.ToArray();
        });
        byte[] best = packed.MinBy(z => z.Length)!;
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8;
        ihdr[9] = (byte)(bpp == 4 ? 6 : 2);
        Chunk("IHDR"u8, ihdr);
        Chunk("IDAT"u8, best);
        Chunk("IEND"u8, []);
        return ms.ToArray();

        void Chunk(ReadOnlySpan<byte> type, byte[] body)
        {
            var c = new byte[body.Length + 12];
            BinaryPrimitives.WriteInt32BigEndian(c, body.Length);
            type.CopyTo(c.AsSpan(4));
            body.CopyTo(c, 8);
            BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(body.Length + 8), Crc32(c.AsSpan(4, body.Length + 4)));
            ms.Write(c);
        }
    }

    static int Paeth(int l, int u, int c)
    {
        int p = l + u - c, a = Math.Abs(p - l), b = Math.Abs(p - u), d = Math.Abs(p - c);
        return a <= b && a <= d ? l : b <= d ? u : c;
    }

    static uint Crc32(ReadOnlySpan<byte> d)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in d)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }

    internal static bool SamePixels(Bitmap a, Bitmap b)
    {
        var rect = new Rectangle(0, 0, a.Width, a.Height);
        return ReadArgb(a, a.Width, a.Height, rect).AsSpan().SequenceEqual(ReadArgb(b, a.Width, a.Height, rect));
    }

    internal static byte[] EncodeJpeg(Bitmap bmp, long q)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var ms = new MemoryStream();
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, q);
        bmp.Save(ms, codec, ep);
        return ms.ToArray();
    }
}
