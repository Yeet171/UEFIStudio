// PngFactory.cs - factory-grammar ("chunk-minimal") PNG placement mode.
//
// Re-emits the user's PNG as the minimal chunk sequence factory skin records use -
// IHDR [+ sRGB / PLTE / tRNS] + IDAT (each <= 8192) + IEND - at EXACTLY the slot's
// budget bytes, with no ancillary chunks (gAMA/pHYs/bfP0/tEXt/...) for firmware
// decoders to choke on. The X670E black-skin fix: the stock record #0 is exactly
// this grammar; swapped records carrying gAMA/pHYs/bfP0 (or non-factory chunking)
// booted but rendered black.
//
// The byte shortfall between the user's zlib stream and the budget is absorbed
// INSIDE the zlib stream ("deflate bit surgery") as ZERO-OUTPUT filler: the deflate
// stream is walked block-by-block with full output reconstruction (must equal the
// pristine inflate exactly), the last block's BFINAL is cleared, and a filler tail -
// m dynamic EOB-only blocks + B fixed-EOB blocks + one empty stored block, shapes the
// solver picks to land the end bit exactly on the budget boundary - is written AT the
// exact end bit (may straddle byte boundaries). The filler emits NO inflate output,
// so the stream inflates to exactly the user's scan: strict firmware rowloop decoders
// consume deflate output in fixed scanline units, and a tail that changes the output
// length reads short -> black (the X670E green-bg root cause). The user's deflate
// bytes are kept verbatim, so the surgery is stream-neutral (re-deflate variants
// overflow the budget; see _scratch/x670e/scripts/factory_walk.py - the validated
// prototype, and _scratch/x670e/diag2/pngfiller_fuzz.py - the filler design fuzz).
//
// TryMake returns null on ANY infeasibility (malformed PNG, no exact IDAT split,
// deflate region overruns the budget, no filler solution - only tiny slacks are
// unsolvable, walk/verify mismatch) - the caller then falls back to the legacy
// bfP0/trailing placement, so this mode can only improve grammar, never break a fit
// that bfP0 already handled. padBytes is IGNORED: the filler is deterministic (no
// caller-dependent bytes), so pad-tuning loops (SectionSwap bisect/seed-sweep/climb)
// keep working - they vary a now-inert prefix; the memo keeps the one-time walk off
// the per-call path.

namespace BiosEditor;

using System.IO.Compression;

static class PngFactory
{
    // Diagnostics: why the last TryMake returned null (only meaningful right after a null).
    public static string? LastFail;

    // ================= memo =================
    // One entry, keyed by img REFERENCE + budget. Every one-time part (chunk parse,
    // zlib inflate, deflate walk + reconstruction verify, filler geometry, adler
    // state after the scan) is cached; the per-call work is then just the bit surgery
    // + chunk emit (~ms). Tuning loops
    // (SectionSwap bisect/seed-sweep/climb: up to ~840 Build calls per swap) reuse a
    // single walk. Reference equality is the sound key: callers (StoreSwap/SectionSwap/
    // ContSwap/GallerySwap/FreeformApply) pass one img instance through their whole
    // tuning loop and never mutate it.

    sealed class Plan
    {
        public byte[] Ihdr = Array.Empty<byte>();       // full chunk wire, verbatim
        public byte[]? Srgb, Plte, Trns;                // full chunk wires, verbatim (first occurrences)
        public byte[] Db = Array.Empty<byte>();         // D with the last block's BFINAL cleared
        public byte[] Scan = Array.Empty<byte>();       // pristine inflate of the user zlib
        public int Z0, Z1;                             // pristine zlib header bytes (CM/FLEVEL/FDICT)
        public int EBit, LastStart;                     // walker results
        public int D;                                   // filler slack (bits): target end bit - EBit
        public int M, FB, S;                            // filler: dynamic-EOB / fixed-EOB / stored block counts
        public int NChunks, ZT;                         // IDAT chunk count + target zlib length
        public uint AdlerA, AdlerB;                     // adler32 state after Scan
        public bool Verified;                           // surgery shape verified once (pad content is inert)
    }

    static readonly object Sync = new();
    static Plan? _memo;
    static byte[]? _memoImg;
    static int _memoBudget = -1;

    public static byte[]? TryMake(byte[] img, int budget, byte[] padBytes)
    {
        lock (Sync)
        {
            LastFail = null;
            try { return Run(img, budget, padBytes); }
            catch (Exception ex) { LastFail = ex.Message; return null; }
        }
    }

    static byte[]? Run(byte[] img, int budget, byte[] padBytes)
    {
        Plan? plan = (_memo != null && _memoBudget == budget && ReferenceEquals(_memoImg, img)) ? _memo : null;
        if (plan == null)
        {
            plan = BuildPlan(img, budget);
            if (plan == null) return null;
            _memo = plan; _memoImg = img; _memoBudget = budget;
        }

        // padBytes is intentionally ignored: the zero-output filler is deterministic
        // (no caller-dependent bytes), so tuning loops that vary the pad get identical
        // output from an identical plan.

        // ---- one-time shape verification (the surgery is pad-independent; verify once
        // that the surgery'd stream inflates to exactly the user's scan, zero-output).
        if (!plan.Verified)
        {
            plan.Verified = true;
            byte[] vbuf = Surgery(plan);
            byte[] got = Inflate(vbuf, 0, vbuf.Length - 4); // deflate portion only (adler is checked below)
            if (got.Length != plan.Scan.Length) { LastFail = $"verify: inflate {got.Length} != {plan.Scan.Length}"; return null; }
            for (int i = 0; i < plan.Scan.Length; i++) if (got[i] != plan.Scan[i]) { LastFail = $"verify: inflate content differs at {i}"; return null; }
            (uint fa, uint fb) = AdlerUpdate(1, 0, plan.Scan, 0, plan.Scan.Length);
            int o = vbuf.Length - 4;
            uint fin = ((uint)vbuf[o] << 24) | ((uint)vbuf[o + 1] << 16) | ((uint)vbuf[o + 2] << 8) | vbuf[o + 3];
            if (fin != (fb << 16 | fa)) { LastFail = "verify: adler mismatch"; return null; }
        }

        return Emit(plan, budget);
    }

    // ================= plan build (memo miss): parse / solve / inflate / walk / geometry =================

    static Plan? BuildPlan(byte[] img, int budget)
    {
        if (img.Length < 8 + 25 + 12 || budget < 8 + 25 + 12 + 24) { LastFail = "img/budget too small"; return null; }
        if (img[0] != 0x89 || img[1] != (byte)'P' || img[2] != (byte)'N' || img[3] != (byte)'G'
            || img[4] != 0x0D || img[5] != 0x0A || img[6] != 0x1A || img[7] != 0x0A)
        { LastFail = "no PNG signature"; return null; }

        // ---- chunk walk: CRC-verified; keep IHDR (first, len 13) + first sRGB/PLTE/tRNS;
        // concatenate all IDAT data; stop at IEND (trailing garbage after IEND is ignored,
        // matching the lenient decoders; it is simply dropped from the re-emitted record).
        byte[]? ihdr = null, srgb = null, plte = null, trns = null;
        using var idat = new MemoryStream();
        int p = 8;
        bool first = true, foundIend = false;
        while (p + 12 <= img.Length)
        {
            long lenU = ((long)img[p] << 24) | ((long)img[p + 1] << 16) | ((long)img[p + 2] << 8) | img[p + 3];
            if (lenU > int.MaxValue) { LastFail = "chunk length overflows int"; return null; }
            int len = (int)lenU;
            long endChunk = (long)p + 12 + len;
            if (endChunk > img.Length) { LastFail = "truncated chunk"; return null; }
            int q = p + 8 + len;
            uint crcWant = ((uint)img[q] << 24) | ((uint)img[q + 1] << 16) | ((uint)img[q + 2] << 8) | img[q + 3];
            if (ImageSwap.Crc32(img, p + 4, len + 4) != crcWant) { LastFail = $"CRC mismatch in chunk at {p}"; return null; }
            if (first)
            {
                if (len != 13 || !(img[p + 4] == (byte)'I' && img[p + 5] == (byte)'H' && img[p + 6] == (byte)'D' && img[p + 7] == (byte)'R'))
                { LastFail = "first chunk is not a 13-byte IHDR"; return null; }
                int w = (img[p + 8] << 24) | (img[p + 9] << 16) | (img[p + 10] << 8) | img[p + 11];
                int h = (img[p + 12] << 24) | (img[p + 13] << 16) | (img[p + 14] << 8) | img[p + 15];
                if (w <= 0 || h <= 0) { LastFail = "IHDR width/height not positive"; return null; }
                ihdr = new byte[len + 12];
                Array.Copy(img, p, ihdr, 0, len + 12);
                first = false;
            }
            else if (img[p + 4] == (byte)'I' && img[p + 5] == (byte)'D' && img[p + 6] == (byte)'A' && img[p + 7] == (byte)'T')
            {
                idat.Write(img, p + 8, len);
            }
            else if (img[p + 4] == (byte)'I' && img[p + 5] == (byte)'E' && img[p + 6] == (byte)'N' && img[p + 7] == (byte)'D')
            {
                foundIend = true;
                break; // IEND wire is a constant; nothing to keep
            }
            else if (srgb == null && img[p + 4] == (byte)'s' && img[p + 5] == (byte)'R' && img[p + 6] == (byte)'G' && img[p + 7] == (byte)'B' && len == 1)
            {
                srgb = new byte[len + 12]; Array.Copy(img, p, srgb, 0, len + 12);
            }
            else if (plte == null && img[p + 4] == (byte)'P' && img[p + 5] == (byte)'L' && img[p + 6] == (byte)'T' && img[p + 7] == (byte)'E' && len > 0 && len % 3 == 0)
            {
                plte = new byte[len + 12]; Array.Copy(img, p, plte, 0, len + 12);
            }
            else if (trns == null && img[p + 4] == (byte)'t' && img[p + 5] == (byte)'R' && img[p + 6] == (byte)'N' && img[p + 7] == (byte)'S')
            {
                trns = new byte[len + 12]; Array.Copy(img, p, trns, 0, len + 12);
            }
            // every other chunk (gAMA/pHYs/cHRM/sBIT/bKGD/hIST/tEXt/zTXt/iTXt/iCCP/sCAL/bfP0/unknown)
            // is stripped - that is the point of the mode.
            p = (int)endChunk;
        }
        if (!foundIend) { LastFail = "no IEND"; return null; }
        if (idat.Length == 0) { LastFail = "no IDAT"; return null; }

        // ---- zlib stream checks
        byte[] z = idat.ToArray();
        if (z.Length < 6 || (z[0] & 0x0F) != 8 || (((z[0] << 8) | z[1]) % 31) != 0 || (z[1] & 0x20) != 0)
        { LastFail = "zlib header unexpected (CM/FLEVEL-checksum/FDICT)"; return null; }
        byte[] D = new byte[z.Length - 6];
        Array.Copy(z, 2, D, 0, D.Length);
        byte[] scan;
        try { scan = Inflate(D, 0, D.Length); }
        catch (Exception ex) { LastFail = "inflate: " + ex.Message; return null; }

        // ---- exact-hit solver: K = fixed overhead, E = budget - K must split as z_t + 12*n
        // with n = ceil(z_t / 8192) (canonical factory chunking: full 8192s + one remainder).
        // The valid n window [E/8204, (E+8192)/8204) has length < 1 -> at most one solution;
        // when it contains no integer (rare, ~0.15%) there is no exact hit -> bfP0 fallback.
        int K = 8 + 25 + 12 + (srgb?.Length ?? 0) + (plte?.Length ?? 0) + (trns?.Length ?? 0);
        long E = (long)budget - K;
        if (E < 13) { LastFail = "budget leaves no room for IDAT+IEND"; return null; }
        long n0 = (E + 8203) / 8204; // ceil(E / 8204)
        if (n0 < 1) n0 = 1;
        long zz = E - 12 * n0;
        if (zz < 1 || zz > 8192L * n0 || (n0 > 1 && zz <= 8192L * (n0 - 1)))
        { LastFail = $"no exact IDAT split for budget {budget} (K {K})"; return null; }
        int n = (int)n0, z_t = (int)zz;

        // ---- walk + reconstruct; reconstruction must equal the pristine scan exactly.
        byte[] outBuf = new byte[scan.Length];
        int eBit, lastStart;
        try { eBit = Walk(D, outBuf, out lastStart); }
        catch (Exception ex) { LastFail = "walk: " + ex.Message; return null; }
        if (lastStart < 0) { LastFail = "walk: no final block"; return null; }
        // Walk wrote exactly outBuf.Length or threw; verify content.
        for (int i = 0; i < scan.Length; i++) if (outBuf[i] != scan[i]) { LastFail = $"walk: reconstruction differs at {i}"; return null; }

        // ---- surgery geometry: zero-output filler. The target end bit is the last bit
        // of the deflate region ((z_t - 6) block bytes; the z_t stream also carries the
        // 2-byte zlib header and the 4-byte adler). The slack (bits) between the walked
        // end and the target is what the filler must absorb without emitting output.
        long targetEnd = ((long)z_t - 6) * 8;
        if (eBit > targetEnd) { LastFail = $"stream ends at bit {eBit}, past the budget end bit {targetEnd}"; return null; }
        int slack = (int)(targetEnd - eBit);
        if (D.Length > z_t - 2) { LastFail = "deflate region exceeds the budget"; return null; }
        var (fm, fb2, fs) = SolveFiller(eBit, slack);
        if (fm < 0) return null; // SolveFiller set LastFail

        byte[] db = (byte[])D.Clone();
        db[lastStart >> 3] &= (byte)~(1 << (lastStart & 7));

        var plan = new Plan
        {
            Ihdr = ihdr!, Srgb = srgb, Plte = plte, Trns = trns,
            Db = db, Scan = scan, Z0 = z[0], Z1 = z[1],
            EBit = eBit, LastStart = lastStart, D = slack, M = fm, FB = fb2, S = fs, NChunks = n, ZT = z_t,
        };
        (plan.AdlerA, plan.AdlerB) = AdlerUpdate(1, 0, scan, 0, scan.Length);
        return plan;
    }

    // Filler solver: m dynamic EOB-only blocks (94 bits each, first), B fixed-EOB blocks
    // (10 bits each), one empty stored block (35 + p1 bits when it starts unaligned; the
    // last stored block carries BFINAL=1). Returns (m, B, S), or (-1, 0, 0) when no
    // solution fits - only tiny slacks are unsolvable: slack < 35 bits for any residue,
    // or slack < 94 bits with residue (slack - 5) % 10 in {8, 9} (the m=1 dynamic rescue
    // needs 94 bits of room). Mirrors pngfiller_fuzz.py solve() exactly.
    static (int M, int B, int S) SolveFiller(int eBit, int slack)
    {
        if (slack == 0) return (0, 0, 0);
        for (int m = 0; m < 10; m++)
        {
            int eb = eBit + 94 * m;
            int dd = slack - 94 * m;
            if (dd < 0) break;
            int C = (-(eb + 3)) & 7;
            for (int r = 0; r < 4; r++)
            {
                int p1 = (C - 2 * r) & 7;
                int t = dd - 35 - p1;
                if (t < 0 || t % 10 != 0) continue;
                int b0 = t / 10;
                if (b0 % 4 != r) continue;
                return (m, b0, 1);
            }
        }
        LastFail = $"no filler solution for slack {slack} bits at end bit {eBit}";
        return (-1, 0, 0);
    }

    // ================= surgery + emit (per call, ~ms) =================

    // Applies the zero-output filler; returns the surgery'd DEFLATE region (z_t - 2
    // bytes: blocks + adler32 BE; the caller prepends the zlib header). Every filler
    // bit is written set-or-clear (Db junk bits past the last user block never leak)
    // and the filler emits NO inflate output, so the adler is simply the plan's
    // scan-state value. Slack == 0: no filler - restore the BFINAL bit BuildPlan
    // cleared, and the region is Db + adler.
    static byte[] Surgery(Plan plan)
    {
        int zt = plan.ZT;
        byte[] buf = new byte[zt - 2];
        Array.Copy(plan.Db, 0, buf, 0, plan.Db.Length);
        int pos = plan.EBit;
        for (int i = 0; i < plan.M; i++) pos = WriteDynEob(buf, pos, 0);
        for (int i = 0; i < plan.FB; i++)
        {
            pos = WriteBits(buf, pos, 0b010, 3);        // BFINAL=0, BTYPE=01 (LSB-first)
            pos = WriteBits(buf, pos, 0, 7);            // fixed EOB (0000000)
        }
        for (int i = 0; i < plan.S; i++)
        {
            pos = WriteBits(buf, pos, i == plan.S - 1 ? 1 : 0, 1); // BFINAL (last stored = last block)
            pos = WriteBits(buf, pos, 0, 2);             // BTYPE=00
            int pad = (8 - (pos & 7)) & 7;
            pos = WriteBits(buf, pos, 0, pad);           // align-skip (explicit zeros)
            pos = WriteBits(buf, pos, 0, 16);            // LEN=0
            pos = WriteBits(buf, pos, 0xFFFF, 16);       // NLEN=0xFFFF
        }
        if (plan.D == 0) buf[plan.LastStart >> 3] |= (byte)(1 << (plan.LastStart & 7)); // restore BFINAL
        int endBit = plan.EBit + plan.D;
        if (pos != endBit) throw new InvalidOperationException($"filler ended at bit {pos} != target {endBit}");
        uint fin = (plan.AdlerB << 16) | plan.AdlerA;
        int o = buf.Length - 4;
        buf[o] = (byte)((fin >> 24) & 0xFF); buf[o + 1] = (byte)((fin >> 16) & 0xFF);
        buf[o + 2] = (byte)((fin >> 8) & 0xFF); buf[o + 3] = (byte)(fin & 0xFF);
        return buf;
    }

    // n bits of v, LSB-first (RFC 1951 integer fields); set-or-clear per bit.
    static int WriteBits(byte[] buf, int pos, int v, int n)
    {
        for (int k = 0; k < n; k++)
        {
            if (((v >> k) & 1) != 0) buf[pos >> 3] |= (byte)(1 << (pos & 7));
            else buf[pos >> 3] &= (byte)~(1 << (pos & 7));
            pos++;
        }
        return pos;
    }

    // An n-bit Huffman code, MSB-first (the decoder reads code = (code << 1) | bit).
    static int WriteCode(byte[] buf, int pos, int code, int n)
    {
        for (int k = n - 1; k >= 0; k--)
        {
            if (((code >> k) & 1) != 0) buf[pos >> 3] |= (byte)(1 << (pos & 7));
            else buf[pos >> 3] &= (byte)~(1 << (pos & 7));
            pos++;
        }
        return pos;
    }

    // The EOB-only dynamic block "D0a" (94 bits, zlib-validated; pngfiller_fuzz.py
    // build_dyn_block): BFINAL + BTYPE=10; HLIT field 1 (hlit=258: litl[256]=
    // litl[257]=1 -> COMPLETE 1-bit tree, EOB="0"; zlib rejects incomplete lit
    // trees); HDIST field 0 (hdist=1: distl[0]=0 -> NO distance codes, never
    // decoded; zlib rejects a single Kraft-0.25 dist code); HCLEN field 14
    // (hclen=18: clt {1:1, 0:2, 18:2} -> codes 1="0", 0="10", 18="11"); lens =
    // 256 zeros via sym18(+127) + sym18(+107), then litl 1,1 and distl 0.
    static int WriteDynEob(byte[] buf, int pos, int bfinal)
    {
        pos = WriteBits(buf, pos, bfinal, 1);
        pos = WriteBits(buf, pos, 0b10, 2);               // BTYPE=10 -> LSB-first bits 0,1
        pos = WriteBits(buf, pos, 1, 5);                  // HLIT field 1 (hlit=258)
        pos = WriteBits(buf, pos, 0, 5);                  // HDIST field 0 (hdist=1)
        pos = WriteBits(buf, pos, 14, 4);                 // HCLEN field 14 (hclen=18)
        int[] order = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
        for (int i = 0; i < 18; i++)
        {
            int s = order[i];
            pos = WriteBits(buf, pos, s == 1 ? 1 : (s == 0 || s == 18 ? 2 : 0), 3);
        }
        pos = WriteCode(buf, pos, 0b11, 2); pos = WriteBits(buf, pos, 127, 7); // sym18: 138 zeros
        pos = WriteCode(buf, pos, 0b11, 2); pos = WriteBits(buf, pos, 107, 7); // sym18: 118 zeros
        pos = WriteCode(buf, pos, 0, 1); pos = WriteCode(buf, pos, 0, 1);      // litl[256..257] = 1
        pos = WriteCode(buf, pos, 0b10, 2);                                          // distl[0] = 0
        pos = WriteCode(buf, pos, 0, 1);                                             // EOB (256 -> "0")
        return pos;
    }

    static byte[] Emit(Plan plan, int budget)
    {
        int z_t = plan.ZT, n = plan.NChunks;
        byte[] defl = Surgery(plan);
        byte[] newZlib = new byte[z_t];
        newZlib[0] = (byte)plan.Z0; newZlib[1] = (byte)plan.Z1;
        Array.Copy(defl, 0, newZlib, 2, z_t - 2);

        byte[] png = new byte[budget];
        int q = 0;
        png[q++] = 0x89; png[q++] = (byte)'P'; png[q++] = (byte)'N'; png[q++] = (byte)'G';
        png[q++] = 0x0D; png[q++] = 0x0A; png[q++] = 0x1A; png[q++] = 0x0A;
        foreach (byte[]? w in new[] { plan.Ihdr, plan.Srgb, plan.Plte, plan.Trns })
        {
            if (w == null) continue;
            Array.Copy(w, 0, png, q, w.Length); q += w.Length;
        }
        int rem = z_t;
        for (int i = 0; i < n; i++)
        {
            int cs = Math.Min(8192, rem); rem -= cs;
            png[q++] = (byte)((cs >> 24) & 0xFF); png[q++] = (byte)((cs >> 16) & 0xFF);
            png[q++] = (byte)((cs >> 8) & 0xFF); png[q++] = (byte)(cs & 0xFF);
            png[q++] = (byte)'I'; png[q++] = (byte)'D'; png[q++] = (byte)'A'; png[q++] = (byte)'T';
            Array.Copy(newZlib, i * 8192, png, q, cs); q += cs;
            uint crc = ImageSwap.Crc32(png, q - cs - 4, cs + 4);
            png[q++] = (byte)((crc >> 24) & 0xFF); png[q++] = (byte)((crc >> 16) & 0xFF);
            png[q++] = (byte)((crc >> 8) & 0xFF); png[q++] = (byte)(crc & 0xFF);
        }
        if (rem != 0) throw new InvalidOperationException($"IDAT split leftover {rem}");
        png[q++] = 0; png[q++] = 0; png[q++] = 0; png[q++] = 0;
        png[q++] = (byte)'I'; png[q++] = (byte)'E'; png[q++] = (byte)'N'; png[q++] = (byte)'D';
        png[q++] = 0xAE; png[q++] = 0x42; png[q++] = 0x60; png[q++] = 0x82;
        if (q != budget) throw new InvalidOperationException($"emit ended at {q} != budget {budget}");
        return png;
    }

    // ================= deflate block walker (port of the validated walk_dbg2.py) =================

    static readonly int[] LEN_BASE = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
    static readonly int[] LEN_EXTRA = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
    static readonly int[] DIST_BASE = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
    static readonly int[] DIST_EXTRA = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };

    sealed class BitReader
    {
        public byte[] B = Array.Empty<byte>();
        public int Pos;
        public int Bit()
        {
            int v = (B[Pos >> 3] >> (Pos & 7)) & 1;
            Pos++;
            return v;
        }
        public int Bits(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++) v |= Bit() << i;
            return v;
        }
    }

    // canonical Huffman: counts per length + symbols ordered by (length, symbol value)
    static (int[] Count, int[] Symbols) BuildDecode(int[] lengths)
    {
        var count = new int[17];
        int nsym = 0;
        foreach (int L in lengths) if (L != 0) { count[L]++; nsym++; }
        var symbols = new int[nsym];
        int idx = 0;
        for (int L = 1; L <= 15; L++)
            for (int s = 0; s < lengths.Length; s++)
                if (lengths[s] == L) symbols[idx++] = s;
        return (count, symbols);
    }

    // generic zlib/puff loop - also correct for single-code trees (a lone code's canonical
    // value is 0; the loop matches it at its own length).
    static int DecodeSym(BitReader br, int[] count, int[] symbols)
    {
        int code = 0, first = 0, index = 0;
        for (int l = 1; l < 16; l++)
        {
            code |= br.Bit();
            int c = count[l];
            if (code - first < c) return symbols[index + (code - first)];
            index += c;
            first = (first + c) << 1;
            code <<= 1;
        }
        throw new InvalidDataException("invalid literal/length code (>15 bits)");
    }

    // Walks every block, reconstructs the output into outBuf (sized scan.Length), and
    // returns the end bit; lastStart = start bit of the final (BFINAL) block. Throws on
    // any malformed structure. The caller compares the reconstruction with the scan.
    static int Walk(byte[] D, byte[] outBuf, out int lastStart)
    {
        var br = new BitReader { B = D };
        int outLen = 0;
        lastStart = -1;

        var fixedLit = new int[288];
        for (int i = 0; i < 144; i++) fixedLit[i] = 8;
        for (int i = 144; i < 256; i++) fixedLit[i] = 9;
        for (int i = 256; i < 280; i++) fixedLit[i] = 7;
        for (int i = 280; i < 288; i++) fixedLit[i] = 8;
        var fixedDist = new int[30];
        for (int i = 0; i < 30; i++) fixedDist[i] = 5;
        var (flC, flS) = BuildDecode(fixedLit);
        var (fdC, fdS) = BuildDecode(fixedDist);

        while (true)
        {
            int bs = br.Pos;
            int bfinal = br.Bit();
            int btype = br.Bits(2);
            if (btype == 0)
            {
                br.Pos = (br.Pos + 7) & ~7;
                int ln = br.Bits(16), nln = br.Bits(16);
                if (nln != ((~ln) & 0xFFFF)) throw new InvalidDataException($"stored LEN/NLEN mismatch (LEN={ln}, NLEN={nln}, at bit {bs})");
                int doff = br.Pos >> 3;
                if (doff + ln > D.Length) throw new InvalidDataException($"stored block runs past end of stream (LEN={ln} at byte {doff})");
                for (int i = 0; i < ln; i++) outBuf[outLen++] = D[doff + i];
                br.Pos += ln * 8;
            }
            else if (btype == 1)
            {
                while (true)
                {
                    int s = DecodeSym(br, flC, flS);
                    if (s < 256) outBuf[outLen++] = (byte)s;
                    else if (s == 256) break;
                    else
                    {
                        int li = s - 257;
                        if ((uint)li >= 29) throw new InvalidDataException($"fixed-branch length symbol s={s} at bit {br.Pos}");
                        int ln = LEN_BASE[li] + br.Bits(LEN_EXTRA[li]);
                        int d = DecodeSym(br, fdC, fdS);
                        if ((uint)d >= 30) throw new InvalidDataException($"fixed-branch distance symbol d={d} at bit {br.Pos}");
                        int dist = DIST_BASE[d] + br.Bits(DIST_EXTRA[d]);
                        if (outLen < dist) throw new InvalidDataException($"fixed-branch distance {dist} > out len {outLen} at bit {br.Pos}");
                        int src = outLen - dist;
                        for (int k = 0; k < ln; k++) outBuf[outLen++] = outBuf[src + k];
                    }
                }
            }
            else if (btype == 2)
            {
                int hlit = br.Bits(5) + 257;
                int hdist = br.Bits(5) + 1;
                int hclen = br.Bits(4) + 4;
                int[] order = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
                var cl = new int[19];
                for (int i = 0; i < hclen; i++) cl[order[i]] = br.Bits(3);
                var (clC, clS) = BuildDecode(cl);
                var lens = new int[hlit + hdist];
                int lc = 0;
                while (lc < lens.Length)
                {
                    int s = DecodeSym(br, clC, clS);
                    if (s < 16) lens[lc++] = s;
                    else if (s == 16)
                    {
                        if (lc == 0) throw new InvalidDataException("code-length repeat with no previous");
                        int prev = lens[lc - 1];
                        int r = 3 + br.Bits(2);
                        if (lc + r > lens.Length) throw new InvalidDataException("code-length table overrun");
                        for (int i = 0; i < r; i++) lens[lc++] = prev;
                    }
                    else if (s == 17)
                    {
                        int r = 3 + br.Bits(3);
                        if (lc + r > lens.Length) throw new InvalidDataException("code-length table overrun");
                        for (int i = 0; i < r; i++) lens[lc++] = 0;
                    }
                    else if (s == 18)
                    {
                        int r = 11 + br.Bits(7);
                        if (lc + r > lens.Length) throw new InvalidDataException("code-length table overrun");
                        for (int i = 0; i < r; i++) lens[lc++] = 0;
                    }
                    else throw new InvalidDataException("bad code-length symbol");
                }
                var litl = new int[hlit];
                Array.Copy(lens, 0, litl, 0, hlit);
                var distl = new int[hdist];
                Array.Copy(lens, hlit, distl, 0, hdist);
                bool anyDist = false;
                foreach (int x in distl) if (x != 0) { anyDist = true; break; }
                if (!anyDist) { distl = new int[30]; distl[0] = 1; } // single-code distance tree
                var (ltC, ltS) = BuildDecode(litl);
                var (dtC, dtS) = BuildDecode(distl);
                while (true)
                {
                    int s = DecodeSym(br, ltC, ltS);
                    if (s < 256) outBuf[outLen++] = (byte)s;
                    else if (s == 256) break;
                    else
                    {
                        int li = s - 257;
                        if ((uint)li >= 29) throw new InvalidDataException($"dynamic-branch length symbol s={s} at bit {br.Pos}");
                        int ln = LEN_BASE[li] + br.Bits(LEN_EXTRA[li]);
                        int d = DecodeSym(br, dtC, dtS);
                        if ((uint)d >= 30) throw new InvalidDataException($"dynamic-branch distance symbol d={d} at bit {br.Pos}");
                        int dist = DIST_BASE[d] + br.Bits(DIST_EXTRA[d]);
                        if (outLen < dist) throw new InvalidDataException($"dynamic-branch distance {dist} > out len {outLen} at bit {br.Pos}");
                        int src = outLen - dist;
                        for (int k = 0; k < ln; k++) outBuf[outLen++] = outBuf[src + k];
                    }
                }
            }
            else throw new InvalidDataException($"reserved BTYPE=3 at bit {bs}");
            if (bfinal != 0) { lastStart = bs; break; }
        }
        if (outLen != outBuf.Length) throw new InvalidDataException($"walk produced {outLen} bytes, expected {outBuf.Length}");
        return br.Pos;
    }

    // ================= helpers =================

    static byte[] Inflate(byte[] data, int off, int len)
    {
        using var ms = new MemoryStream(data, off, len);
        using var ds = new DeflateStream(ms, CompressionMode.Decompress);
        using var o = new MemoryStream();
        ds.CopyTo(o);
        return o.ToArray();
    }

    // adler32 with the zlib NMAX=5552 reduction; resumable via (a, b) state.
    static (uint A, uint B) AdlerUpdate(uint a, uint b, byte[] d, int off, int len)
    {
        const int NMAX = 5552;
        while (len > 0)
        {
            int take = Math.Min(len, NMAX);
            for (int i = 0; i < take; i++) { a += d[off + i]; b += a; }
            a %= 65521u; b %= 65521u;
            off += take; len -= take;
        }
        return (a, b);
    }
}