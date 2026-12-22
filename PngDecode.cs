// PngDecode.cs — GDI+-free PNG pixel decode for the image-swap rescue ladder.
//
// Why this exists: GDI+'s PNG round-trip (Image.FromStream -> DrawImage -> LockBits) stores
// pixels premultiplied and un-premultiplies with rounding on readback, so RGB is distorted at
// semi-transparent pixels (Z890 probe: 56% of bytes differed on a 26x27 icon - (112,220,255,0)
// came back (0,0,0,0), (4,246,255,9) came back (0,254,254,9)). The distorted scanlines cost the
// manual encoder ~85% more deflate than the file's true pixels (1,289 B vs 695 B on one icon),
// which alone pushed rescue candidates past the stream floor. Decoding the IDAT directly hands
// PngEncode the file's exact bytes: faithful colors AND maximum compressibility.
//
// Scope: non-interlaced, bit depth 8 or 16 (16 -> high byte), color types 0/2/3/4/6, PLTE and
// tRNS honored. Everything else (Adam7, sub-8-bit depths, corrupt streams) returns false and the
// caller keeps the GDI+ path, so unsupported formats degrade to the old behavior, never fail.

using System.IO.Compression;

namespace BiosEditor;

static class PngDecode
{
    /// <summary>Decodes a PNG to straight (non-premultiplied) RGBA8 bytes in R,G,B,A order.
    /// Returns false for formats outside the documented scope; the caller falls back to GDI+.</summary>
    public static bool TryGetRgba(byte[] img, out int width, out int height, out byte[] rgba)
    {
        width = 0; height = 0; rgba = Array.Empty<byte>();
        if (img.Length < 45) return Fail("len<45");
        if (img[0] != 0x89 || img[1] != 0x50 || img[2] != 0x4E || img[3] != 0x47 ||
            img[4] != 0x0D || img[5] != 0x0A || img[6] != 0x1A || img[7] != 0x0A) return Fail("magic");

        int w = 0, h = 0, bd = 0, ct = 0, il = 0;
        byte[]? plte = null, trns = null;
        using var idat = new MemoryStream();
        bool haveIhdr = false, haveIdat = false;
        int off = 8;
        while (off + 12 <= img.Length)
        {
            uint len = ((uint)img[off] << 24) | ((uint)img[off + 1] << 16) | ((uint)img[off + 2] << 8) | img[off + 3];
            if (len > img.Length - off - 12) return Fail("chunk-len");
            int t = off + 4; // chunk type
            int d = off + 8; // chunk data
            if (img[t] == 73 && img[t + 1] == 72 && img[t + 2] == 68 && img[t + 3] == 82) // IHDR
            {
                if (len != 13 || haveIhdr) return Fail("ihdr");
                w = (int)Be32(img, d); h = (int)Be32(img, d + 4);
                bd = img[d + 8]; ct = img[d + 9]; il = img[d + 12];
                haveIhdr = true;
            }
            else if (img[t] == 80 && img[t + 1] == 76 && img[t + 2] == 84 && img[t + 3] == 69 && plte == null) plte = Slice(img, d, (int)len); // PLTE
            else if (img[t] == 116 && img[t + 1] == 82 && img[t + 2] == 78 && img[t + 3] == 83 && trns == null) trns = Slice(img, d, (int)len); // tRNS
            else if (img[t] == 73 && img[t + 1] == 68 && img[t + 2] == 65 && img[t + 3] == 84) { idat.Write(img, d, (int)len); haveIdat = true; } // IDAT
            else if (img[t] == 73 && img[t + 1] == 69 && img[t + 2] == 78 && img[t + 3] == 68) break; // IEND
            off += 12 + (int)len;
        }
        if (!haveIhdr || !haveIdat || w <= 0 || h <= 0) return Fail($"missing ihdr/idat ({haveIhdr}/{haveIdat})");
        if ((long)w * h > 100_000_000) return Fail("huge");
        if (il != 0) return Fail("interlace");
        if (bd != 8 && bd != 16) return Fail($"depth {bd}");
        int channels = ct == 0 ? 1 : ct == 2 ? 3 : ct == 3 ? 1 : ct == 4 ? 2 : 4;
        if (ct == 3 && (plte == null || plte.Length < 3)) return Fail("palette");
        if (ct == 3 && bd == 16) return Fail("palette16");
        long strideL = ((long)w * channels * bd + 7) / 8;
        if (strideL > int.MaxValue - 16) return Fail("stride");
        int stride = (int)strideL;
        int bpp = Math.Max(1, channels * bd / 8);

        // IDAT is zlib-wrapped (CMF/FLG header + raw deflate + adler32); DeflateStream is
        // raw-deflate only, so slice off the 2-byte header and the 4-byte checksum.
        byte[] z = idat.ToArray();
        if (z.Length < 6) return Fail("zshort");
        if ((z[0] & 0x0F) != 8) return Fail($"zmethod {z[0]:X2}");
        if ((z[1] & 0x20) != 0) return Fail($"zfdict {z[1]:X2}");
        byte[] raw;
        try
        {
            using var body = new MemoryStream(z, 2, z.Length - 6);
            using var ds = new DeflateStream(body, CompressionMode.Decompress);
            using var ms = new MemoryStream((int)((strideL + 1) * h) + 64);
            ds.CopyTo(ms);
            raw = ms.ToArray();
        }
        catch (Exception ex) { return Fail($"inflate {ex.GetType().Name}: {ex.Message}"); }
        if ((long)raw.Length < (strideL + 1) * h) return Fail($"rawshort {raw.Length} vs {(strideL + 1) * h}");

        // Unfilter row by row, then expand samples to straight RGBA8.
        rgba = new byte[w * h * 4];
        var prev = new byte[stride];
        var cur = new byte[stride];
        for (int y = 0; y < h; y++)
        {
            int ro = y * (stride + 1);
            int f = raw[ro];
            Array.Copy(raw, ro + 1, cur, 0, stride);
            switch (f)
            {
                case 0: break;
                case 1:
                    for (int x = bpp; x < stride; x++) cur[x] = (byte)(cur[x] + cur[x - bpp]);
                    break;
                case 2:
                    for (int x = 0; x < stride; x++) cur[x] = (byte)(cur[x] + prev[x]);
                    break;
                case 3:
                    for (int x = 0; x < stride; x++)
                    {
                        int a = x >= bpp ? cur[x - bpp] : 0;
                        cur[x] = (byte)(cur[x] + ((a + prev[x]) >> 1));
                    }
                    break;
                case 4:
                    for (int x = 0; x < stride; x++)
                    {
                        int a = x >= bpp ? cur[x - bpp] : 0;
                        int b = prev[x];
                        int c = x >= bpp ? prev[x - bpp] : 0;
                        cur[x] = (byte)(cur[x] + Paeth(a, b, c));
                    }
                    break;
                default: return Fail($"filter {f}");
            }
            ExpandRow(cur, w, ct, bd, plte, trns, rgba, y * w * 4);
            (prev, cur) = (cur, prev);
        }
        width = w; height = h;
        return true;
    }

    static bool Fail(string reason)
    {
        if (Environment.GetEnvironmentVariable("PNGDECODE_DEBUG") == "1")
            Console.Error.WriteLine($"PNGDECODE FAIL: {reason}");
        return false;
    }

    // One unfiltered row -> RGBA8 at rgba[o..]. bd16 keeps the high byte of each sample.
    static void ExpandRow(byte[] cur, int w, int ct, int bd, byte[]? plte, byte[]? trns, byte[] rgba, int o)
    {
        int s = bd == 16 ? 2 : 1; // bytes per sample
        switch (ct)
        {
            case 6: // RGBA (alpha present at both depths)
                for (int x = 0; x < w; x++)
                {
                    rgba[o + x * 4] = cur[x * 4 * s];
                    rgba[o + x * 4 + 1] = cur[x * 4 * s + s];
                    rgba[o + x * 4 + 2] = cur[x * 4 * s + 2 * s];
                    rgba[o + x * 4 + 3] = cur[x * 4 * s + 3 * s];
                }
                break;
            case 2: // RGB (+ optional tRNS triple)
                for (int x = 0; x < w; x++)
                {
                    byte r8 = cur[x * 3 * s], g8 = cur[x * 3 * s + s], b8 = cur[x * 3 * s + 2 * s];
                    rgba[o + x * 4] = r8; rgba[o + x * 4 + 1] = g8; rgba[o + x * 4 + 2] = b8;
                    byte a = 255;
                    if (trns != null && trns.Length >= 6)
                    {
                        int tr = Sample16(trns, 0, bd), tg = Sample16(trns, 2, bd), tb = Sample16(trns, 4, bd);
                        bool hit = bd == 16
                            ? ((r8 << 8) | cur[x * 3 * s + 1]) == tr && ((g8 << 8) | cur[x * 3 * s + s + 1]) == tg && ((b8 << 8) | cur[x * 3 * s + 2 * s + 1]) == tb
                            : r8 == tr && g8 == tg && b8 == tb;
                        if (hit) a = 0;
                    }
                    rgba[o + x * 4 + 3] = a;
                }
                break;
            case 0: // grayscale (+ optional tRNS)
                for (int x = 0; x < w; x++)
                {
                    byte g8 = cur[x * s];
                    rgba[o + x * 4] = g8; rgba[o + x * 4 + 1] = g8; rgba[o + x * 4 + 2] = g8;
                    byte a = 255;
                    if (trns != null && trns.Length >= 2)
                    {
                        int tv = Sample16(trns, 0, bd);
                        int gv = bd == 16 ? (cur[x * 2] << 8) | cur[x * 2 + 1] : g8;
                        if (gv == tv) a = 0;
                    }
                    rgba[o + x * 4 + 3] = a;
                }
                break;
            case 4: // grayscale + alpha
                for (int x = 0; x < w; x++)
                {
                    byte g8 = cur[x * 2 * s], a8 = cur[x * 2 * s + s];
                    rgba[o + x * 4] = g8; rgba[o + x * 4 + 1] = g8; rgba[o + x * 4 + 2] = g8;
                    rgba[o + x * 4 + 3] = a8;
                }
                break;
            case 3: // palette (+ optional tRNS alphas)
                for (int x = 0; x < w; x++)
                {
                    int idx = cur[x * s];
                    rgba[o + x * 4] = idx * 3 + 2 < plte!.Length ? plte[idx * 3] : (byte)0;
                    rgba[o + x * 4 + 1] = idx * 3 + 2 < plte.Length ? plte[idx * 3 + 1] : (byte)0;
                    rgba[o + x * 4 + 2] = idx * 3 + 2 < plte.Length ? plte[idx * 3 + 2] : (byte)0;
                    rgba[o + x * 4 + 3] = (byte)(trns != null && idx < trns.Length ? trns[idx] : 255);
                }
                break;
        }
    }

    // tRNS truecolor/gray samples are stored 16-bit BE even for 8-bit images; writers justify
    // the value either way, so accept both (value <= 255 -> low byte, else high byte).
    static int Sample16(byte[] t, int o, int bd)
    {
        int v = (t[o] << 8) | t[o + 1];
        if (bd == 16) return v;
        return v > 255 ? v >> 8 : v & 0xFF;
    }

    static int Be32(byte[] d, int o) => (d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3];

    static byte[] Slice(byte[] d, int o, int n)
    {
        var r = new byte[n]; Array.Copy(d, o, r, 0, n); return r;
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}