// CPU microcode detection and inventory.
// UEFIStudio.exe --ucodelist <rom> [--dumpdir=dir] [--hint]
// Intel update header (SDM Vol.3A, 48 bytes):
// +0x00 HeaderVersion(1B) +0x01 UpdateRevision(1B) +0x02 Date(2B) +0x04 ProcessorSignature(4B)
// +0x08 Checksum(4B) +0x0C LoaderRevision(4B) +0x10 ProcessorFlags(4B)
// +0x14 DataStart(4B, canonically 0x30) +0x18 DataSize(4B) +0x1C TotalSize(4B) +0x20 Reserved(16B)
// The u32 sum over the whole update is 0, which makes a sliding byte-offset scan safe. Tiers and the
// newer EXT container format are described at TryAccept.
// --hint lists plausible but REJECTED sig sites with hexdump context.
// Microcode often hides in decoded payloads or in file bodies the walker cannot parse, so scan every
// decoded section payload (blob coordinates) and then the raw ROM outside those sections' source
// ranges. Overlapping hits: the outermost wins.
namespace BiosEditor;

static class UcodeScan
{
    public sealed class Hit
    {
        public int RomOff;            // physical ROM offset of the header
        public int BlobOff = -1;      // offset inside the containing decoded payload (-1 = raw)
        public int SecOff = -1;       // containing decoded section header offset (-1 = raw)
        public string Codec = "";
        public string Where = "";     // human attribution (vol/file/section context)
        public FfVolume? HostVol;         // host FV instance (null when unattributed)
        public FfFile? HostFile;          // host microcode file instance (swap groups by this)
        public byte[] Bytes = Array.Empty<byte>(); // container bytes copied from the ORIGIN
                                                   // buffer at accept time - RomOff alone cannot
                                                   // recover them for compressed-host hits
        public int Total;
        public int DataStart;
        public int DataSz;         // +0x18 field, reported not gated (padded blobs disagree)
        public byte Ver, Rev;
        public ushort Date;
        public uint Sig, Loader, Flags, CsumField;
        public bool Loose;
        public string Format = "classic";   // classic / loose / ext
        public uint ExtCount;               // ext +0x04 (u16 count + u16 era-reserved:
                                            // 0xFFFF00xx on pre-2020 containers, 0x0000xx modern)
        public uint ExtRev;                 // ext +0x44 (sub-header revision)
        public uint ExtDate;                // ext +0x08 (BCD)
        public uint ExtFlags;               // ext +0x18
        public int Hdr;                     // ext: tot - DataSize (header+sig-table size)
        public uint[] Sigs = Array.Empty<uint>(); // ext sig-table entries (+0x54..hdr); empty
                                                  // when hdr <= 0x54 (single-sig container)

        // CPUID sig decode: family = base (+ extended when base == 0xF); model = (extModel << 4) |
        // model. The "fam-model-step" tag matches linux-firmware's file names.
        public string SigTag
        {
            get
            {
                int step = (int)(Sig & 0xF), model = (int)((Sig >> 4) & 0xF), fam = (int)((Sig >> 8) & 0xF);
                int extModel = (int)((Sig >> 16) & 0xF), extFam = (int)((Sig >> 20) & 0xFF);
                int dispFam = fam == 0xF ? fam + extFam : fam;
                int dispModel = (extModel << 4) | model;
                return $"{Sig:X8} fam{dispFam:X2} mod{dispModel:X2} stp{step:X1} [{dispFam:X2}-{dispModel:X2}-{step:X}]";
            }
        }
    }

    // Short linux-firmware-style tag for a raw sig (e.g. 0x00090675 -> "06-97-05").
    static string SigShort(uint s)
    {
        int step = (int)(s & 0xF), model = (int)((s >> 4) & 0xF), fam = (int)((s >> 8) & 0xF);
        int extModel = (int)((s >> 16) & 0xF), extFam = (int)((s >> 20) & 0xFF);
        int dispFam = fam == 0xF ? fam + extFam : fam;
        int dispModel = (extModel << 4) | model;
        return $"{dispFam:X2}-{dispModel:X2}-{step:X}";
    }

    static uint Le32(byte[] d, int o) =>
        (uint)d[o] | ((uint)d[o + 1] << 8) | ((uint)d[o + 2] << 16) | ((uint)d[o + 3] << 24);

    enum Fmt { None, Classic, Loose, Ext }

    // EXT container format (linux-firmware intel-ucode style):
    // +0x00 marker u32 == 1, +0x04 count u32, +0x08 date BCD [yy_lo][yy_hi][dd][mm], +0x0C
    // ProcessorSignature
    // +0x10 checksum (whole-container u32 sum == 0), +0x14 = 1, +0x18 flags, +0x1C DataSize, +0x20
    // TotalSize
    // +0x30..0x57 sub-header: +0x3C count, +0x44 revision u32, +0x48 date, +0x50 = 1, +0x54 sig
    // repeated
    // hdr = TotalSize - DataSize has two variants:
    // - 0x30: single-sig, sub-header INSIDE DataSize.
    // - 0x5C / 0x8C / ... (ASRock Z690+): multi-sig, u32 sig table at +0x54..hdr OUTSIDE DataSize.
    // The container is the atomic swap unit; matching must consider the FULL sig table, or a
    // single-sig source would drop the other sigs' updates.
    // Acceptance: EXT, else classic STRICT (DataStart == 0x30) / LOOSE (4-aligned DataStart in [0x30,
    // 0x4000]); all need a sane TotalSize and a zero u32 sum. Classic DataSize is NOT gated: vendors
    // pad payloads and keep the smaller size.
    static Fmt TryAccept(byte[] d, int o, int hi, out int tot, out uint sum, out int hdr)
    {
        tot = 0; sum = 0; hdr = 0;
        if (Le32(d, o) == 1 && o + 0x24 <= hi && PlausibleSig(Le32(d, o + 0x0C)))
        {
            int t = (int)Le32(d, o + 0x20);
            int dsz = (int)Le32(d, o + 0x1C);
            int hd = t - dsz;
            // hdr = tot - DataSize, range-gated rather than == 0x30: ASRock Z690+ multi-sig containers
            // use 0x5C / 0x8C / ... (see above).
            if (t >= 0x100 && t <= 0x100000 && (t & 3) == 0 && o + t <= hi
                && dsz >= 0x40 && hd >= 0x30 && hd <= 0x400)
            {
                uint s = 0;
                for (int k = o; k < o + t; k += 4) s += Le32(d, k);
                if (s == 0) { tot = t; sum = s; hdr = hd; return Fmt.Ext; }
            }
        }
        int ds;
        if (d[o + 0x14] == 0x30 && d[o + 0x15] == 0 && d[o + 0x16] == 0 && d[o + 0x17] == 0) ds = 0x30;
        else
        {
            ds = (int)Le32(d, o + 0x14);
            if (ds < 0x30 || ds > 0x4000 || (ds & 3) != 0) return Fmt.None;
        }
        int t2 = (int)Le32(d, o + 0x1C);
        if (t2 < 0x40 || t2 > 0x100000 || (t2 & 3) != 0) return Fmt.None;
        if (o + t2 > hi) return Fmt.None;
        uint s2 = 0;
        for (int k = o; k < o + t2; k += 4) s2 += Le32(d, k);
        if (s2 != 0) return Fmt.None;
        tot = t2; sum = s2;
        return ds == 0x30 ? Fmt.Classic : Fmt.Loose;
    }

    // BCD date decode for the EXT +0x08 field: bytes [yy_lo][yy_hi][dd][mm], each BCD.
    static string BcdDate(uint v)
    {
        byte b0 = (byte)(v & 0xFF), b1 = (byte)((v >> 8) & 0xFF), b2 = (byte)((v >> 16) & 0xFF), b3 = (byte)((v >> 24) & 0xFF);
        static int Bd(byte x) => ((x >> 4) & 0xF) * 10 + (x & 0xF);
        return $"{Bd(b1)}{Bd(b0):00}-{Bd(b3):00}-{Bd(b2):00}";
    }

    // Scan API shared by --ucodelist and --ucodeswap: deduped, RomOff-sorted hits, the region/skip
    // tables --hint needs, and the walker for host attribution.
    public sealed class ScanOut
    {
        public List<Hit> Hits = new();
        public FfWalker Walker = null!;
        public List<(int Lo, int Hi)> SrcSkip = new();
        public List<(byte[] D, int RomBase, int Lo, int Hi, bool Raw)> Regions = new();
    }

    public static ScanOut Scan(byte[] rom)
    {
        var so = new ScanOut();
        var w = new FfWalker(rom);
        w.ScanImage(Array.Empty<int>());
        so.Walker = w;

        var hits = new List<Hit>();

        // ---- pass 1: decoded section payloads (blob coordinates) ----
        var seenSec = new HashSet<int>();
        foreach (var v in w.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                {
                    if (s.Decoded == null || !seenSec.Add(s.Off)) continue;
                    // DataOffset is from the SECTION start. FV_IMAGE sections have Decoded==null and
                    // are skipped: their embedded vol is walked separately.
                    int pay = s.Off + s.DataOffset;
                    so.SrcSkip.Add((pay, (int)Math.Min((long)s.Off + s.Size, rom.Length)));
                    so.Regions.Add((s.Decoded, pay, 0, s.Decoded.Length, false));
                    var inner = SafeInnerFv(s.Decoded);
                    var ph = new List<Hit>();
                    ScanBuf(s.Decoded, 0, s.Decoded.Length, ph);
                    foreach (var h in ph)
                    {
                        h.BlobOff = h.RomOff; // ScanBuf reports buffer-relative offsets
                        h.RomOff = pay + h.BlobOff;
                        h.SecOff = s.Off;
                        h.Codec = s.Codec ?? "?";
                        h.HostVol = v;
                        h.HostFile = f;
                        var where = $"sec 0x{s.Off:X8} {h.Codec} blob+0x{h.BlobOff:X}";
                        var inf = InnerFile(inner, h.BlobOff);
                        if (inf != null) where += " | " + inf.Desc;
                        h.Where = where;
                        hits.Add(h);
                    }
                }

        // ---- pass 2: raw ROM outside the decoded source ranges ----
        so.Regions.Add((rom, 0, 0, rom.Length, true));
        foreach (var (D, rb, lo, hi, raw) in so.Regions)
        {
            if (!raw) continue; // payload regions already scanned in pass 1
            var rh = new List<Hit>();
            ScanBuf(D, lo, hi, rh);
            foreach (var h in rh)
            {
                bool inSrc = false;
                foreach (var (slo, shi) in so.SrcSkip) if (h.RomOff >= slo && h.RomOff < shi) { inSrc = true; break; }
                if (inSrc) continue; // payload scan owns these bytes
                h.Where = AttributeRaw(w, h.RomOff, out var hv, out var hf);
                h.HostVol = hv;
                h.HostFile = hf;
                hits.Add(h);
            }
        }

        // ---- dedup (first/outermost wins), sort ----
        hits.Sort((a, b) => a.RomOff.CompareTo(b.RomOff));
        int prevEnd = -1;
        foreach (var h in hits)
        {
            if (h.RomOff < prevEnd) continue; // overlapping a previously accepted hit
            so.Hits.Add(h);
            prevEnd = h.RomOff + h.Total;
        }
        return so;
    }

    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            string? dumpDir = null;
            bool hint = false;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--dumpdir=", StringComparison.OrdinalIgnoreCase)) dumpDir = args[i][10..];
                else if (args[i] == "--hint") hint = true;
            }
            if (romPath == null) throw new Usage("--ucodelist <rom> [--dumpdir=dir] [--hint]");
            if (!File.Exists(romPath)) throw new Usage($"--ucodelist: {romPath} not found");
            byte[] rom = RomContainer.Load(romPath);
            Console.WriteLine($"== UcodeList: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) ==");

            var so = Scan(rom);
            var kept = so.Hits;

            if (dumpDir != null && kept.Count > 0) Directory.CreateDirectory(dumpDir);
            for (int i = 0; i < kept.Count; i++)
            {
                var h = kept[i];
                Console.WriteLine($"   [{i:D3}] ROM 0x{h.RomOff:X8} {h.Where}");
                if (h.Format == "ext")
                {
                    uint cnt = (h.ExtCount >> 16) == 0xFFFF ? h.ExtCount & 0xFFFF : h.ExtCount;
                    string extra = h.Sigs.Length == 0 ? "" :
                        " table=[" + string.Join(" ", h.Sigs.Where(s => s != h.Sig).Select(SigShort)) + "]";
                    Console.WriteLine($"        fmt=EXT count={cnt} rev=0x{h.ExtRev:X} date={BcdDate(h.ExtDate)} sig {h.SigTag}{extra} flags=0x{h.ExtFlags:X} hdr=0x{h.Hdr:X} tot=0x{h.Total:X}");
                }
                else
                    Console.WriteLine($"        ver={h.Ver:X2} rev=0x{h.Rev:X} date=0x{h.Date:X4} sig {h.SigTag} loader=0x{h.Loader:X} flags=0x{h.Flags:X8} tot=0x{h.Total:X} dsz=0x{h.DataSz:X} dstart=0x{h.DataStart:X} {(h.DataSz == h.Total - h.DataStart ? "" : "[DSZ-MISMATCH]")} {(h.Loose ? "[LOOSE]" : "[STRICT]")}");
                if (dumpDir != null)
                {
                    string p = Path.Combine(dumpDir, $"ucode{i:D3}.bin");
                    File.WriteAllBytes(p, h.Bytes); // origin-correct (works for compressed hosts)
                    Console.WriteLine($"        dumped {p}");
                }
            }

            // summary grouped by sig tag
            var groups = kept.GroupBy(h => h.SigTag).OrderBy(g => g.Key);
            foreach (var g in groups)
                Console.WriteLine($"   sig {g.Key}: {g.Count()} update(s), revs [{string.Join(", ", g.Select(h => $"0x{h.Rev:X2}").Distinct())}], dates [{string.Join(", ", g.Select(h => $"0x{h.Date:X4}").Distinct())}], sizes [{string.Join(", ", g.Select(h => $"0x{h.Total:X}").Distinct())}]");
            Console.WriteLine($"   TOTAL: {kept.Count} microcode update(s) [ext {kept.Count(h => h.Format == "ext")}, classic {kept.Count(h => h.Format == "classic")}, loose {kept.Count(h => h.Loose)}]");

            if (hint) HintScan(so.SrcSkip, so.Regions);

            Console.WriteLine(kept.Count > 0 ? "UCLIST PASS" : "UCLIST PASS (0 updates detected)");
            return 0;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --ucodelist <rom> [--dumpdir=dir] [--hint]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex);
            return 3;
        }
    }

    // Sliding scan of [lo, hi) in buffer d; accepted hits carry buffer-relative RomOff
    // (the caller re-bases). TryAccept is the cheap-reject cascade.
    static void ScanBuf(byte[] d, int lo, int hi, List<Hit> outHits)
    {
        for (int o = lo; o + 0x20 <= hi; o++)
        {
            var f = TryAccept(d, o, hi, out int tot, out _, out int hdr);
            if (f == Fmt.None) continue;
            var h = new Hit
            {
                RomOff = o,
                Total = tot,
                DataSz = (int)Le32(d, o + 0x18),
                Sig = f == Fmt.Ext ? Le32(d, o + 0x0C) : Le32(d, o + 4),
                Format = f == Fmt.Ext ? "ext" : f == Fmt.Loose ? "loose" : "classic",
            };
            h.Bytes = d.AsSpan(o, tot).ToArray(); // origin-correct container bytes (dump/swap)
            if (f == Fmt.Ext)
            {
                h.ExtCount = Le32(d, o + 4);
                h.ExtDate = Le32(d, o + 8);
                h.CsumField = Le32(d, o + 0x10);
                h.ExtFlags = Le32(d, o + 0x18);
                h.ExtRev = tot >= 0x48 ? Le32(d, o + 0x44) : 0;
                h.Hdr = hdr;
                // Sig table: u32s from +0x54 to hdr; the plausible-sig filter drops inter-entry
                // fields. hdr <= 0x54: no table, single-sig.
                var tbl = new List<uint>();
                for (int k = o + 0x54; k + 4 <= o + hdr; k += 4)
                {
                    uint s = Le32(d, k);
                    if (PlausibleSig(s)) tbl.Add(s);
                }
                h.Sigs = tbl.ToArray();
            }
            else
            {
                h.DataStart = f == Fmt.Classic ? 0x30 : (int)Le32(d, o + 0x14);
                h.Loose = f == Fmt.Loose;
                h.Ver = d[o];
                h.Rev = d[o + 1];
                h.Date = (ushort)(d[o + 2] | (d[o + 3] << 8));
                h.CsumField = Le32(d, o + 8);
                h.Loader = Le32(d, o + 0x0C);
                h.Flags = Le32(d, o + 0x10);
            }
            outHits.Add(h);
        }
    }

    // --hint: sig-plausible sites the tiers REJECTED, at +0x04 (classic) and +0x0C (ext), over decoded
    // payloads and raw regions, capped.
    static void HintScan(List<(int Lo, int Hi)> srcSkip, List<(byte[] D, int RomBase, int Lo, int Hi, bool Raw)> regions)
    {
        const int CAP = 20;
        int n4 = 0, nC = 0;
        Console.WriteLine("   --hint: sig-plausible sites rejected by the acceptance tiers:");
        foreach (var (D, rb, lo, hi, raw) in regions)
        {
            for (int o = lo; o + 0x20 < hi && (n4 < CAP || nC < CAP); o++)
            {
                int abs = rb + o;
                if (raw)
                {
                    bool inSrc = false;
                    foreach (var (slo, shi) in srcSkip) if (abs >= slo && abs < shi) { inSrc = true; break; }
                    if (inSrc) continue;
                }
                uint s4 = Le32(D, o + 4);
                if (n4 < CAP && PlausibleSig(s4) && TryAccept(D, o, hi, out _, out _, out _) == Fmt.None)
                {
                    n4++;
                    Console.WriteLine($"        +0x04 sig @0x{abs:X8}: {HexDump(D, o)}");
                }
                uint sC = Le32(D, o + 0x0C);
                // +0x0C-slot sites: the ext container's header starts AT o with the sig at
                // +0x0C; the !accepted test only suppresses sites already accepted at o.
                if (nC < CAP && PlausibleSig(sC) && TryAccept(D, o, hi, out _, out _, out _) == Fmt.None)
                {
                    nC++;
                    Console.WriteLine($"        +0x0C sig @0x{abs:X8}: {HexDump(D, o)}");
                }
            }
        }
        if (n4 == 0 && nC == 0) Console.WriteLine("        (none)");
    }

    static bool PlausibleSig(uint s)
    {
        if (s == 0) return false;
        int fam = (int)((s >> 8) & 0xF);
        if (fam != 6 && fam != 0xF) return false;
        // Bits 31:28 and 23:20 are reserved-zero on real Intel sigs; this rejects ASCII text and JPEG
        // tables.
        return (s & 0xF0000000) == 0 && ((s >> 20) & 0xF0) == 0;
    }

    static string HexDump(byte[] d, int o)
    {
        int end = Math.Min(d.Length, o + 32);
        return Convert.ToHexString(d, o, end - o);
    }

    static string AttributeRaw(FfWalker w, int off, out FfVolume? vol, out FfFile? file)
    {
        vol = null; file = null;
        var parts = new List<string>();
        foreach (var v in w.Vols)
        {
            if (off < v.Off || off >= v.Vend) continue;
            vol = v;
            parts.Add(v.Desc);
            foreach (var f in v.Files)
            {
                if (off < f.Off || off >= (long)f.Off + f.Size) continue;
                file = f;
                parts.Add(f.Desc);
                foreach (var s in f.Sections)
                    if (off >= s.Off && off < (long)s.Off + s.Size) { parts.Add(s.Desc); break; }
                break;
            }
            break;
        }
        return parts.Count > 0 ? string.Join(" | ", parts) : $"RAW area @0x{off:X8} (outside any FV)";
    }

    static FfVolume? SafeInnerFv(byte[] blob)
    {
        try { return FfWalker.WalkInnerFv(blob).Vol; } catch { return null; }
    }

    static FfFile? InnerFile(FfVolume? vol, int blobOff)
    {
        if (vol == null) return null;
        foreach (var f in vol.Files)
            if (blobOff >= f.Off && blobOff < (long)f.Off + f.Size) return f;
        return null;
    }
}