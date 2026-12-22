// PngEncode.cs — lossless PNG re-encode candidates for the image-swap rescue ladder.
//
// Why this exists: section/store slots pin the replacement image's byte budget and (for
// sections) the LZMA stream length. When the user's PNG fits neither as-is nor across pad
// seeds 1..60, the old code fell straight through to the JPEG quality ladder - converting
// PNG -> JPEG, dropping alpha, and turning the small icons to mush (Z890 12-22 transplant:
// 21 of 112 swaps converted; the small-icon cluster took all of them). A zlib IDAT is
// near-incompressible under LZMA, but the PNG itself can still shrink: factory PNGs carry
// LZMA-recoverable redundancy, and better per-row filter selection plus a stronger deflate
// recovers most of it. PngFactory re-emits an EXISTING png (bit surgery - it preserves the
// input's zlib entropy); encoding from pixels is the only lever that lowers the stream
// floor, which is what this file does.
//
// Pixels come from PngDecode (direct IDAT inflate + unfilter) whenever the file is a plain
// non-interlaced 8/16-bit PNG: GDI+'s load/blit round-trip premultiplies alpha and rounds on
// the way back, distorting RGB at semi-transparent pixels (Z890 probe: 56% of bytes differed
// on a 26x27 icon), which alone cost ~85% more deflate. Exotic formats (Adam7, sub-8-bit)
// fall back to the GDI+ blit path.
//
// Candidates (each acceptance-tested by the caller: byte budget + stream floor), best
// compression first when pixels decoded:
//   1. manual encoder, per-row filter by min sum-abs, DeflateStream Optimal.
//   2. manual encoder, per-row filter by min sum-of-squares, DeflateStream Optimal.
//   3. manual encoder RGB (color type 2) - only when the source is fully opaque, so no
//      transparency is dropped (the whole point of keeping the PNG).
//   4. GDI+ native encoder (off the decoded pixels when available - faithful; off a GDI+
//      blit otherwise).
// Manual output is 8-bit non-interlaced with the factory chunk grammar (IHDR + IDAT<=8192
// + IEND, zlib 78 DA), so PngFactory can re-emit it at the exact budget like a factory PNG.

using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace BiosEditor;

static class PngEncode
{
    enum ScoreMode { SumAbs, SumSq }

    /// <summary>Lossless re-encode candidates for one image, best-effort order. The caller
    /// acceptance-tests each (byte budget + stream floor) and takes the first that fits.</summary>
    public static List<byte[]> Candidates(byte[] img)
    {
        var list = new List<byte[]>();
        int w, h;
        byte[]? px = null;
        if (PngDecode.TryGetRgba(img, out w, out h, out px))
        {
            // Faithful pixels: manual encoders first (best compression = smallest stream gap).
            list.Add(EncodePng(w, h, px, ScoreMode.SumAbs, false));
            list.Add(EncodePng(w, h, px, ScoreMode.SumSq, false));
            if (!HasAlphaPx(px)) list.Add(EncodePng(w, h, px, ScoreMode.SumAbs, true));
            using (var b = PxToBitmap(w, h, px))
            using (var m = new MemoryStream())
            {
                b.Save(m, ImageFormat.Png);
                list.Add(m.ToArray());
            }
            return list;
        }
        // GDI+ path for formats PngDecode declines.
        using var ms0 = new MemoryStream(img);
        using var src = Image.FromStream(ms0);
        using (var m1 = new MemoryStream())
        {
            src.Save(m1, ImageFormat.Png);
            list.Add(m1.ToArray());
        }
        using var b32 = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(b32))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.DrawImage(src, 0, 0, src.Width, src.Height);
        }
        BitmapToRgba(b32, out int bw, out int bh, out byte[] bpx);
        list.Add(EncodePng(bw, bh, bpx, ScoreMode.SumAbs, false));
        list.Add(EncodePng(bw, bh, bpx, ScoreMode.SumSq, false));
        if (!HasAlphaPx(bpx)) list.Add(EncodePng(bw, bh, bpx, ScoreMode.SumAbs, true));
        return list;
    }

    static bool HasAlphaPx(byte[] rgba)
    {
        for (int i = 3; i < rgba.Length; i += 4) if (rgba[i] != 255) return true;
        return false;
    }

    // LockBits a 32bpp bitmap into straight R,G,B,A pixels (GDI+ memory order is B,G,R,A).
    static void BitmapToRgba(Bitmap bmp, out int w, out int h, out byte[] px)
    {
        w = bmp.Width; h = bmp.Height;
        int stride = w * 4;
        px = new byte[h * stride];
        var rect = new Rectangle(0, 0, w, h);
        var cd = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (cd.Stride != stride) throw new InvalidOperationException("unexpected 32bpp stride");
            var strip = new byte[cd.Stride * h];
            Marshal.Copy(cd.Scan0, strip, 0, strip.Length);
            for (int i = 0; i < strip.Length; i += 4)
            {
                px[i] = strip[i + 2]; px[i + 1] = strip[i + 1]; px[i + 2] = strip[i]; px[i + 3] = strip[i + 3];
            }
        }
        finally { bmp.UnlockBits(cd); }
    }

    // Straight R,G,B,A pixels -> a 32bpp bitmap (for the faithful GDI+ encoder candidate).
    static Bitmap PxToBitmap(int w, int h, byte[] rgba)
    {
        var b = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, w, h);
        var cd = b.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (cd.Stride != w * 4) throw new InvalidOperationException("unexpected 32bpp stride");
            var strip = new byte[cd.Stride * h];
            for (int i = 0; i < strip.Length; i += 4)
            {
                strip[i + 2] = rgba[i]; strip[i + 1] = rgba[i + 1]; strip[i] = rgba[i + 2]; strip[i + 3] = rgba[i + 3];
            }
            Marshal.Copy(strip, 0, cd.Scan0, strip.Length);
        }
        finally { b.UnlockBits(cd); }
        return b;
    }

    // One manual PNG: 8-bit, non-interlaced, color type rgb?2:6, per-row filter chosen by
    // the score mode, zlib(78 DA)+DeflateStream Optimal, factory chunk grammar. Pixels are
    // straight R,G,B,A; rgb strips the alpha channel (caller guarantees it is all 255).
    static byte[] EncodePng(int w, int h, byte[] rgba, ScoreMode mode, bool rgb)
    {
        int bpp = rgb ? 3 : 4;
        int stride = w * bpp;
        var px = new byte[h * stride];
        if (rgb)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < stride; x += 3)
                {
                    px[y * stride + x] = rgba[y * w * 4 + x / 3 * 4];
                    px[y * stride + x + 1] = rgba[y * w * 4 + x / 3 * 4 + 1];
                    px[y * stride + x + 2] = rgba[y * w * 4 + x / 3 * 4 + 2];
                }
        }
        else Array.Copy(rgba, px, px.Length);

        // Filtered scanlines: one filter byte + stride bytes per row.
        var data = new byte[h * (stride + 1)];
        var prev = new byte[stride];   // raw previous row (zeros above the first)
        var cur = new byte[stride];    // raw current row (rebuilt from the chosen filter)
        var row = new byte[stride];
        var f = new byte[5][];
        for (int m = 0; m < 5; m++) f[m] = new byte[stride];
        for (int y = 0; y < h; y++)
        {
            Array.Copy(px, y * stride, row, 0, stride);
            for (int x = 0; x < stride; x++)
            {
                int a = x >= bpp ? row[x - bpp] : 0;
                int b = prev[x];
                int c = x >= bpp ? prev[x - bpp] : 0;
                int v = row[x];
                f[0][x] = (byte)v;
                f[1][x] = (byte)(v - a);
                f[2][x] = (byte)(v - b);
                f[3][x] = (byte)(v - ((a + b) >> 1));
                f[4][x] = (byte)(v - Paeth(a, b, c));
            }
            int best = 0;
            long bestScore = long.MaxValue;
            for (int m = 0; m < 5; m++)
            {
                long sc = 0;
                for (int x = 0; x < stride; x++)
                {
                    int sb = f[m][x];
                    if (sb > 127) sb -= 256;
                    sc += mode == ScoreMode.SumAbs ? Math.Abs(sb) : (long)sb * sb;
                }
                if (sc < bestScore) { bestScore = sc; best = m; }
            }
            data[y * (stride + 1)] = (byte)best;
            Array.Copy(f[best], 0, data, y * (stride + 1) + 1, stride);
            // Rebuild the raw row from the chosen filter (next row's predictor input).
            for (int x = 0; x < stride; x++)
            {
                int fv = f[best][x];
                int a = x >= bpp ? cur[x - bpp] : 0;
                int b = prev[x];
                int c = x >= bpp ? prev[x - bpp] : 0;
                cur[x] = (byte)(fv + (best switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) >> 1,
                    _ => Paeth(a, b, c),
                }));
            }
            (prev, cur) = (cur, prev); // swap buffers; prev now holds this row's raw bytes
            Array.Clear(cur, 0, stride);
        }

        // zlib: header + deflate(scanlines) + adler32(scanlines).
        using var body = new MemoryStream();
        using (var ds = new DeflateStream(body, CompressionLevel.Optimal, true))
            ds.Write(data, 0, data.Length);
        byte[] deflate = body.ToArray();
        uint adler = Adler32(data, 0, data.Length);

        var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
        var ihdr = new byte[13];
        Be32(ihdr, 0, (uint)w); Be32(ihdr, 4, (uint)h);
        ihdr[8] = 8; ihdr[9] = (byte)(rgb ? 2 : 6); ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        Chunk(png, "IHDR", ihdr);
        var zl = new MemoryStream();
        zl.Write(new byte[] { 0x78, 0xDA }, 0, 2);
        zl.Write(deflate, 0, deflate.Length);
        var tail = new byte[4]; Be32(tail, 0, adler); zl.Write(tail, 0, 4);
        byte[] z = zl.ToArray();
        for (int o = 0; o < z.Length; o += 8192)
        {
            int n = Math.Min(8192, z.Length - o);
            var part = new byte[n]; Array.Copy(z, o, part, 0, n);
            Chunk(png, "IDAT", part);
        }
        Chunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    static void Be32(byte[] d, int off, uint v)
    {
        d[off] = (byte)(v >> 24); d[off + 1] = (byte)(v >> 16); d[off + 2] = (byte)(v >> 8); d[off + 3] = (byte)v;
    }

    // PNG chunk: len + type + data + crc(type+data).
    static void Chunk(MemoryStream ms, string type, byte[] data)
    {
        var len = new byte[4]; Be32(len, 0, (uint)data.Length); ms.Write(len, 0, 4);
        var t = new byte[4];
        t[0] = (byte)type[0]; t[1] = (byte)type[1]; t[2] = (byte)type[2]; t[3] = (byte)type[3];
        ms.Write(t, 0, 4);
        ms.Write(data, 0, data.Length);
        var cd = new byte[4 + data.Length];
        Array.Copy(t, 0, cd, 0, 4); Array.Copy(data, 0, cd, 4, data.Length);
        var crc = new byte[4]; Be32(crc, 0, ImageSwap.Crc32(cd, 0, cd.Length));
        ms.Write(crc, 0, 4);
    }

    // adler32 with the zlib NMAX=5552 reduction (same algorithm as PngFactory.AdlerUpdate).
    static uint Adler32(byte[] d, int off, int len)
    {
        const int NMAX = 5552;
        uint a = 1, b = 0;
        while (len > 0)
        {
            int take = Math.Min(len, NMAX);
            for (int i = 0; i < take; i++) { a += d[off + i]; b += a; }
            a %= 65521u; b %= 65521u;
            off += take; len -= take;
        }
        return (b << 16) | a;
    }
}