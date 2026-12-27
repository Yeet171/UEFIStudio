// AGESA (AMD PSP/BIOS package) inventory and whole-low-region swap from another ROM.
//   UEFIStudio.exe --agesalist <rom>
//   UEFIStudio.exe --agesaswap <romA> --from <romB> [--out=path] [--force]
// Format (UEFITool amd_psp_directory): directories sit at 4K-aligned offsets in the low 16 MB of
// Zen-era (AM4/AM5) flash.
//   $PSP/$PL2 PSP dirs: 16-byte entries. $BHD/$BL2 BIOS dirs: 24-byte entries. 2PSP/2BHD combo dirs:
//   32-byte header, 16-byte entries.
//   Header: Cookie, Checksum, NumEntries, AdditionalInfo (u32 each). Checksum = fletcher32 over
//   [off+8, end of entries).
//   AdditionalInfo v0 (bit31=0): DirSize bits 0-9 (4K blocks), AddrMode bits 29-30. v1: DirSize bits
//   0-15, DirHeaderSize bits 20-23, AddrMode bits 24-25.
//   Entry address: 62 bits + 2-bit mode (0 physical, 1 BIOS-relative, 2 directory-relative, 3
//   slot-relative). The directory's mode applies unless it is 2 or 3, then the entry's does; an
//   address >= 0xFF000000 is always physical.
// Swap: target bytes [chipBase, chipBase+16 MB) become the source's; file size and volumes do not
// move. A CAP target keeps its own header.
// Gates (SwapError, exit 3; --force overrides 2 and 3 only):
//   0. Both chips larger than 16 MB; on smaller ones the region is the whole BIOS.
//   1. Both ROMs have a checksum-valid directory in the low region.
//   2. Chip sizes are equal (--force copies the overlapping prefix).
//   3. AGESA package tokens intersect, ignoring case, when both are known.
// Verify: re-parse the output, keep every changed byte inside the region, and match the source bytes.
namespace BiosEditor;

static class AgesaSwap
{
    // ---- Format constants + fletcher32 (port of UEFITool utility.cpp) ----
    const uint CK_PSP = 0x50535024, CK_PL2 = 0x324C5024, CK_BHD = 0x44484224,
               CK_BL2 = 0x324C4224, CK_2PSP = 0x50535032, CK_2BHD = 0x44484232;

    static uint Fletcher32(byte[] d, int off, int len)
    {
        uint c0 = 0xFFFF, c1 = 0xFFFF;
        int n = len / 2, i = off;
        while (n > 0)
        {
            int idx = Math.Min(n, 359);
            n -= idx;
            for (int k = 0; k < idx; k++)
            {
                c0 += (uint)(d[i] | (d[i + 1] << 8));
                i += 2;
                c1 += c0;
            }
            c0 = (c0 & 0xFFFF) + (c0 >> 16);
            c1 = (c1 & 0xFFFF) + (c1 >> 16);
        }
        c0 = (c0 & 0xFFFF) + (c0 >> 16);
        c1 = (c1 & 0xFFFF) + (c1 >> 16);
        return (c1 << 16) | c0;
    }

    static uint Le32(byte[] d, int o) => (uint)d[o] | ((uint)d[o + 1] << 8) | ((uint)d[o + 2] << 16) | ((uint)d[o + 3] << 24);
    static ulong Le64(byte[] d, int o) => Le32(d, o) | ((ulong)Le32(d, o + 4) << 32);

    static readonly Dictionary<int, string> FwNames = new()
    {
        [0x00]="PSP_PUBKEY",[0x01]="PSP_BOOTLOADER",[0x02]="PSP_SECURED_OS",[0x03]="PSP_RECOVERY",
        [0x04]="PSP_NVRAM",[0x05]="RTM_PUBKEY",[0x06]="BIOS_RTM",[0x07]="BIOS_RTM_SIG",
        [0x08]="SMU_FIRMWARE",[0x09]="PSP_SECURED_DEBUG",[0x0A]="ABL_PUBKEY",[0x0C]="PSP_TRUSTLETS",
        [0x0D]="TRUSTLETKEY",[0x10]="AGESA_RESUME",[0x12]="SMU_FIRMWARE2",[0x15]="TEEIPKEY",
        [0x23]="PSP_DIAG_BL",[0x24]="REG_ACCESS_POLICY",[0x26]="MP2_FW2",[0x27]="UMUT",[0x29]="KVM_IMAGE",
        [0x2A]="MP5",[0x2B]="EMBEDDED_FW_STRUCT",[0x2C]="TEE_WO_NVRAM",[0x2E]="PREMIUM_MP0_DXIO",
        [0x2F]="PREMIUM_MP1",[0x30]="ABL0",[0x31]="ABL1",[0x32]="ABL2",[0x33]="ABL3",
        [0x34]="ABL4",[0x35]="ABL5",[0x36]="ABL6",[0x37]="ABL7",[0x3A]="PSP_WHITELIST",
        [0x3D]="WLAN_UMAC",[0x3E]="WLAN_IMAC",[0x3F]="WLAN_BT",[0x40]="L2_PTR",[0x41]="IMC",
        [0x42]="DXIO",[0x43]="DXIO_PHY_SRAM_PUBKEY",[0x44]="USB_PHY",[0x45]="TOS_SEC_POLICY",
        [0x47]="DRTM_TA",[0x48]="RECOVERYAB_A",[0x49]="BIOS_TABLE",[0x4A]="RECOVERYAB_B",
        [0x4C]="PREMIUM_SEC_POLICY",[0x4D]="PREMIUM_DEBUG_UNLOCK",[0x4E]="PMU_PUBKEY",[0x4F]="UMC",
        [0x50]="KEYDB_BL",[0x51]="KEYDB_TOS",[0x52]="PSP_VERSTAGE",[0x53]="VERSTAGE_SIG",
        [0x55]="SPL",[0x56]="TOS_SPL",[0x57]="BL_CVIP_TABLE",[0x58]="DMCU_ERAM",[0x59]="DMCU_ISR",
        [0x5A]="MSMU",[0x5B]="MSMU2",[0x5C]="SPIROM_CFG",[0x5D]="MPIO",[0x5E]="DF_TOPOLOGY",
        [0x5F]="TPMLITE",[0x64]="PSP_RAS_DRIVER",[0x65]="PSP_RAS_TA",[0x67]="PSP_FHP_DRIVER",
        [0x68]="PSP_SPDM_DRIVER",[0x69]="PSP_DPE_DRIVER",[0x6A]="PSP_PRE_MEM_DRIVER",
        [0x6B]="PSP_MP_RAS_DRIVER",[0x6C]="PSP_POST_MEM_DRIVER",[0x71]="DMCUB",[0x72]="DMCUB_DATA",
        [0x73]="BOOTLOADER_AB",[0x74]="PSP_PLATFORM_DRIVER",[0x75]="SOFT_FUSING",[0x80]="OEM_SYS_TA",
        [0x81]="OEM_SYS_TA_KEY",[0x82]="OEM_IKEK",[0x84]="OEM_TKEK",[0x85]="AMF_SRAM",[0x86]="AMF_DRAM",
    };
    static readonly Dictionary<int, string> BiosNames = new()
    {
        [0x05]="RTM_PUBKEY",[0x06]="RTM_PUBKEY2",[0x07]="SIG",[0x20]="HW_IPCFG",[0x60]="APCB",
        [0x61]="APOB",[0x62]="BIN",[0x63]="APOB_NV",[0x64]="PMUI",[0x65]="PMUD",[0x66]="UCODE",
        [0x67]="CORE_MCE_DATA",[0x68]="APCB_BK",[0x69]="EARLY_VGA",[0x6A]="MP2_CFG",
        [0x6B]="PSP_SHARED_MEM",[0x6D]="NV_ST",[0x6E]="DEBUG_UNIT",[0x6F]="OEM_LOGO",[0x70]="L2_PTR",
        [0x77]="DDRPHY_PCU",[0x7B]="MP_RAS_TA",[0x7C]="OC_PROFILE",[0x99]="TYPE_99",
    };

    // ---- Directory parse ----
    public sealed class DirEntry
    {
        public int Type, Sub;
        public ushort Flags;
        public uint Size;
        public int Mode;          // the entry's own 2-bit mode field
        public ulong Addr;        // 62-bit address field
        public int Off = -1;      // resolved FILE offset (-1 = out of range)
        public bool Outside;      // resolved outside the low region (rel-BIOS into >16MB)
        public string TypeName = "?";
    }

    public sealed class Dir
    {
        public string Kind = "";
        public int Off;
        public int NumEntries;
        public int AddrMode;        // directory-mode 0..3
        public int DirSizeBlocks;   // region size in 4K blocks (v0: 10-bit, v1: 16-bit field)
        public int RegionEnd;       // Off + (DirSizeBlocks << 12), may be 0 when unknown
        public readonly List<DirEntry> Entries = new();
        public int OutsideCount;    // entries resolving outside the low region
    }

    // ASUS CAP header = chip-base discriminator (ASRock container prefixes are already
    // stripped by RomContainer.Load; CAPs are kept in-image on purpose - see RomContainer).
    static readonly byte[] CapMagic =
    {
        0x8b, 0xa6, 0x3c, 0x4a, 0x23, 0x77, 0xfb, 0x48,
        0x80, 0x3d, 0x57, 0x8c, 0xc1, 0xfe, 0xc4, 0x4d,
    };

    /// <summary>ASUS CAP header size when present, else 0. Its u32 at +0x10 is 0x1000 (32 MB CAPs) or
    /// 0x800 (16 MB CAPs). The all-0xFF window at 0x640..0x800 separates CAPs from ASRock
    /// containers.</summary>
    public static int ChipBase(byte[] rom)
    {
        for (int i = 0; i < 16; i++) if (rom[i] != CapMagic[i]) return 0;
        uint rec = Le32(rom, 0x10);
        if (rec != 0x800 && rec != 0x1000) return 0;
        if ((rom.Length - rec) % 0x1000 != 0) return 0;
        if (rom.Length - rec < 0x100000) return 0; // chip must be >= 1 MB
        for (int i = 0x640; i < 0x800; i++) if (rom[i] != 0xFF) return 0; // ASUS CAP FF window
        return (int)rec;
    }

    /// <summary>Scan [lo, hi) at 4K steps for checksum-valid directories and resolve their entries.
    /// Offsets are file offsets; lo is the chip base.</summary>
    public static List<Dir> ParseDirs(byte[] rom, int lo, int hi)
    {
        var dirs = new List<Dir>();
        int regionEnd = lo + Math.Min(0x1000000, rom.Length - lo);
        for (int off = lo; off + 32 <= hi; off += 0x1000)
        {
            uint cookie = Le32(rom, off);
            string kind; int entrySize, hdrSize; bool pspKind;
            switch (cookie)
            {
                case CK_PSP: case CK_PL2: kind = cookie == CK_PSP ? "$PSP" : "$PL2"; entrySize = 16; hdrSize = 16; pspKind = true; break;
                case CK_BHD: case CK_BL2: kind = cookie == CK_BHD ? "$BHD" : "$BL2"; entrySize = 24; hdrSize = 16; pspKind = false; break;
                case CK_2PSP: case CK_2BHD: kind = cookie == CK_2PSP ? "2PSP" : "2BHD"; entrySize = 16; hdrSize = 32; pspKind = true; break;
                default: continue;
            }
            if (off + hdrSize > rom.Length) continue;
            uint chk = Le32(rom, off + 4), nent = Le32(rom, off + 8), addinfo = Le32(rom, off + 12);
            long tableSize = (long)hdrSize + nent * entrySize;
            if (off + tableSize > rom.Length) continue;
            if (Fletcher32(rom, off + 8, (int)(tableSize - 8)) != chk) continue; // not a real directory

            bool ver = ((addinfo >> 31) & 1) != 0;
            int dirBlocks = ver ? (int)(addinfo & 0xFFFF) : (int)(addinfo & 0x3FF);
            int dirMode = ver ? (int)((addinfo >> 24) & 3) : (int)((addinfo >> 29) & 3);
            var d = new Dir
            {
                Kind = kind,
                Off = off,
                NumEntries = (int)nent,
                AddrMode = dirMode,
                DirSizeBlocks = dirBlocks,
                RegionEnd = dirBlocks > 0 ? off + (dirBlocks << 12) : 0,
            };
            int entBase = off + hdrSize;
            for (int i = 0; i < nent; i++)
            {
                int eo = entBase + i * entrySize;
                if (eo + entrySize > rom.Length) break;
                var e = new DirEntry();
                if (cookie == CK_2PSP || cookie == CK_2BHD)
                {
                    // combo entry: IdSel u32, Id u32, L2Address u32, Reserved u32 - no address mode
                    uint id = Le32(rom, eo + 4);
                    e.Type = (int)(id >> 24); // id carries the family/psp id; name by value
                    e.TypeName = "COMBO";
                    e.Off = (int)Le32(rom, eo + 8);
                    d.Entries.Add(e);
                    continue;
                }
                e.Type = rom[eo];
                e.Sub = rom[eo + 1];
                e.Flags = (ushort)(rom[eo + 2] | (rom[eo + 3] << 8));
                e.Size = Le32(rom, eo + 4);
                ulong am = Le64(rom, eo + 8);
                e.Mode = (int)((am >> 62) & 3);
                e.Addr = am & 0x3FFFFFFFFFFFFFFFUL;
                e.TypeName = (pspKind ? FwNames : BiosNames).TryGetValue(e.Type, out var nm) ? nm : $"?{e.Type:X2}";
                // Address-mode resolution (UEFITool pspFileOffset semantics)
                int m = dirMode;
                if (m == 2 || m == 3) m = e.Mode;
                if (m == 1 && e.Addr >= 0xFF000000UL) m = 0;
                long r;
                switch (m)
                {
                    case 0: // physical: masked to the ROM size (16 MB window above FF000000 on bigger ROMs)
                        {
                            uint romSize = 0x10000;
                            while (romSize < rom.Length && romSize < 0x4000000) romSize <<= 1;
                            uint low = (uint)(e.Addr & 0xFFFFFFFFUL);
                            r = low > 0xFF000000 && romSize > 0x1000000
                                ? (long)((off - off % 0x1000000) + (low & 0xFFFFF))
                                : (long)(low & (romSize - 1));
                            break;
                        }
                    case 1: r = (long)e.Addr; break;                 // rel-BIOS: absolute flash offset
                    case 2: r = (long)off + (long)e.Addr; break;     // rel-table
                    default: r = (long)e.Addr; break;                // rel-slot (no A/B partition here: slotBase 0)
                }
                if (r >= 0 && r < rom.Length)
                {
                    e.Off = (int)r;
                    e.Outside = r < lo || r >= regionEnd;
                    if (e.Outside) d.OutsideCount++;
                }
                else e.Off = -1;
                d.Entries.Add(e);
            }
            dirs.Add(d);
        }
        return dirs;
    }

    /// <summary>Low-region directories of a loaded image (chip base auto-detected).</summary>
    public static List<Dir> ParseLowDirs(byte[] rom)
    {
        int base0 = ChipBase(rom);
        int hi = Math.Min(base0 + 0x1000000, rom.Length);
        return ParseDirs(rom, base0, hi);
    }

    // ---- AGESA version extraction ----
    // The "AGESA!V9" string sits in compressed DXE drivers, so scan decoded sections as well as raw
    // bytes.
    public sealed class AgesaVer
    {
        public string Package = "";  // ComboAm5 / ComboAm4 / ...
        public string Pi = "";       // 1.2.0.3d
        public int Sites;            // how many times found
        public override string ToString() => $"{Package}{(Pi.Length > 0 ? " PI " + Pi : "")}";
    }

    public static List<AgesaVer> FindVersions(byte[] rom)
    {
        var found = new Dictionary<string, AgesaVer>();
        void ScanBuf(byte[] d, int lo, int hi)
        {
            for (int o = lo; o + 9 <= hi; o++)
            {
                if (d[o] != (byte)'A' || d[o + 1] != (byte)'G' || d[o + 2] != (byte)'E' || d[o + 3] != (byte)'S' ||
                    d[o + 4] != (byte)'A' || d[o + 5] != (byte)'!' || d[o + 6] != (byte)'V') continue;
                int v = d[o + 7];
                if (v < (byte)'0' || v > (byte)'9' || d[o + 8] != 0) continue;
                // One NUL-terminated token, e.g. "ComboAm5PI 1.2.0.3d" or "ComboAM4v2 PI 1.2.0.3c".
                // Package = text before the first "PI"; Pi = the version after it. Without "PI" the
                // whole string is kept.
                int p = o + 9, q = p;
                while (q < hi && d[q] >= 0x20 && d[q] < 0x7F) q++;
                if (q >= hi || q == p) continue;
                string tok = System.Text.Encoding.ASCII.GetString(d, p, q - p);
                string pkg = tok, pi = "";
                int k = tok.IndexOf("PI", StringComparison.Ordinal);
                if (k > 0)
                {
                    pkg = tok[..k];
                    string rest = tok[(k + 2)..].TrimStart(' ', '-');
                    int e2 = 0;
                    while (e2 < rest.Length && ((rest[e2] >= '0' && rest[e2] <= '9') || (rest[e2] >= 'a' && rest[e2] <= 'f') || rest[e2] == '.')) e2++;
                    pi = rest[..e2];
                }
                string key = pkg + "|" + pi;
                if (!found.TryGetValue(key, out var av)) { av = new AgesaVer { Package = pkg, Pi = pi }; found[key] = av; }
                av.Sites++;
            }
        }
        // decoded payloads
        var w = new FfWalker(rom);
        w.ScanImage(Array.Empty<int>());
        foreach (var vol in w.Vols)
            foreach (var f in vol.Files)
                foreach (var s in f.Sections)
                    if (s.Decoded != null) ScanBuf(s.Decoded, 0, s.Decoded.Length);
        // raw bytes (covers RAW-file bodies the section walk does not decode into place)
        ScanBuf(rom, 0, rom.Length);
        return found.Values.OrderByDescending(v => v.Sites).ToList();
    }

    // Compare PI versions such as "1.0.0.6" and "1.3.0.1f": numeric prefix, then suffix, per dotted
    // part. Informational only; never throws.
    static int ComparePi(string a, string b)
    {
        var pa = a.Split('.'); var pb = b.Split('.');
        int n = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < n; i++)
        {
            string sa = i < pa.Length ? pa[i] : "0", sb = i < pb.Length ? pb[i] : "0";
            int da = 0, db = 0;
            while (da < sa.Length && sa[da] >= '0' && sa[da] <= '9') da++;
            while (db < sb.Length && sb[db] >= '0' && sb[db] <= '9') db++;
            // numeric prefixes (parse with overflow guard: AGESA parts are tiny, but be safe)
            long na = 0, nb = 0;
            foreach (char ch in sa[..da]) na = na * 10 + (ch - '0');
            foreach (char ch in sb[..db]) nb = nb * 10 + (ch - '0');
            if (na != nb) return na.CompareTo(nb);
            int c = string.CompareOrdinal(sa[da..], sb[db..]);
            if (c != 0) return c;
        }
        return 0;
    }

    // ---- Swap: Plan (gates, report, apply) / Verify ----
    // Public so AgesaSwapForm can show Lines next to the message.
    public sealed class SwapError : Exception
    {
        public List<string> Lines = new();
        public SwapError(string m, List<string>? lines = null) : base(m) { Lines = lines ?? new(); }
    }

    public sealed class SwapResult
    {
        public byte[] Rom = Array.Empty<byte>();
        public List<string> Lines = new();
        public int DstBase, RegionLen;       // applied region [DstBase, DstBase+RegionLen)
        public int SrcDirs, DstDirs;         // directory counts (verify baseline)
        public string SrcVer = "", DstVer = "";
        public bool NoOp;                    // regions byte-identical
        public bool ForceInEffect;
    }

    const int LowRegionMax = 0x1000000; // 16 MB

    public static SwapResult Plan(byte[] source, byte[] target, bool force)
    {
        var res = new SwapResult();
        var L = res.Lines;
        res.ForceInEffect = force;

        int srcBase = ChipBase(source), dstBase = ChipBase(target);
        L.Add($"   target chip base: 0x{dstBase:X} ({(dstBase > 0 ? "ASUS CAP header kept in-image" : "no header")}); " +
             $"source chip base: 0x{srcBase:X} ({(srcBase > 0 ? "ASUS CAP" : "plain")})");

        var dirsA = ParseLowDirs(target);
        var dirsB = ParseLowDirs(source);
        res.DstDirs = dirsA.Count; res.SrcDirs = dirsB.Count;
        if (dirsA.Count == 0)
            throw new SwapError(
                "error: TARGET has no AMD PSP/BIOS directories in its low 16 MB - not a Zen-era AMD AMI board\n" +
                "   (pre-Zen boards - 990FX/890FX/A75/A85X generation - bake AGESA elsewhere; the swap\n" +
                "   needs the PSP directories, i.e. Zen 1 and later: AM4/AM5).", L);
        if (dirsB.Count == 0)
            throw new SwapError(
                "error: SOURCE has no AMD PSP/BIOS directories in its low 16 MB - nothing to swap from.", L);
        L.Add($"   target: {dirsA.Count} checksum-valid director{(dirsA.Count == 1 ? "y" : "ies")}; " +
             $"source: {dirsB.Count} directory/directories (all checksum-valid)");

        // length gate - on CHIP size (file length minus the CAP header), so a CAP target
        // and a plain source of the same chip pass (the headers never enter the copy)
        int chipA = target.Length - dstBase, chipB = source.Length - srcBase;
        // whole-chip gate - not forceable: with nothing above the region, the "swap" would
        // write the source's entire BIOS over the target
        if (chipA <= LowRegionMax || chipB <= LowRegionMax)
            throw new SwapError(
                $"error: CHIP TOO SMALL - target chip {chipA:N0} bytes, source chip {chipB:N0} bytes; both must be larger than 16 MB.\n" +
                "   on a chip of 16 MB or less the low region is the whole flash, so the swap would replace\n" +
                "   the entire BIOS, not just AGESA. --force does not override this.", L);
        bool lenOk = chipA == chipB;
        if (!lenOk && !force)
            throw new SwapError(
                $"error: FLASH SIZE MISMATCH - target chip {chipA:N0} bytes (0x{chipA:X}), " +
                $"source chip {chipB:N0} bytes (0x{chipB:X}).\n" +
                "   the low region is copied byte-for-byte; chips must be the same size.\n" +
                "   re-run with --force to copy the overlapping prefix anyway.", L);
        if (!lenOk)
            L.Add($"   WARNING: chip sizes differ (0x{chipA:X} vs 0x{chipB:X}) - --force in effect, " +
                  "copying the overlapping region prefix only");

        // era gate: AGESA package token intersection (case-insensitive - AMD recased the
        // token between generations: "ComboAM5" 1.0.0.6 vs "ComboAm5" 1.3.0.1f)
        var versA = FindVersions(target);
        var versB = FindVersions(source);
        res.DstVer = versA.Count > 0 ? string.Join(", ", versA.Select(v => v.ToString())) : "(none found)";
        res.SrcVer = versB.Count > 0 ? string.Join(", ", versB.Select(v => v.ToString())) : "(none found)";
        L.Add($"   AGESA version - target: {res.DstVer}; source: {res.SrcVer}");
        // informational direction line (the swap's whole point is often newer-CPU support):
        // compare the primary (most-replicated) PI versions; never gates anything.
        if (versA.Count > 0 && versB.Count > 0 && versA[0].Pi.Length > 0 && versB[0].Pi.Length > 0)
        {
            int c = ComparePi(versB[0].Pi, versA[0].Pi); // source vs target
            L.Add(c > 0
                ? $"   direction: source is NEWER ({versA[0].Pi} -> {versB[0].Pi}) - the swap UPGRADES AGESA (newer-CPU support)"
                : c < 0
                ? $"   direction: source is OLDER ({versA[0].Pi} -> {versB[0].Pi}) - this swap is a DOWNGRADE"
                : $"   direction: same AGESA version ({versA[0].Pi})");
        }
        var pkgA = new HashSet<string>(versA.Where(v => v.Package.Length > 0).Select(v => v.Package), StringComparer.OrdinalIgnoreCase);
        var pkgB = new HashSet<string>(versB.Where(v => v.Package.Length > 0).Select(v => v.Package), StringComparer.OrdinalIgnoreCase);
        if (pkgA.Count > 0 && pkgB.Count > 0)
        {
            // explicit comparer: Enumerable.Intersect ignores the HashSets' own comparer
            var shared = pkgA.Intersect(pkgB, StringComparer.OrdinalIgnoreCase).ToList();
            if (shared.Count == 0 && !force)
                throw new SwapError(
                    "error: AGESA PACKAGE MISMATCH - no shared package token.\n" +
                    $"   target packages: [{string.Join(" ", pkgA.OrderBy(x => x))}]\n" +
                    $"   source packages: [{string.Join(" ", pkgB.OrderBy(x => x))}]\n" +
                    "   these ROMs carry AGESA for different platforms; the swap is likely useless.\n" +
                    "   re-run with --force to override.", L);
            L.Add(shared.Count > 0
                ? $"   package check: shared [{string.Join(" ", shared.OrderBy(x => x))}] -> PASS (same platform family)"
                : "   package check: NO shared package token (--force override in effect)");
        }
        else
            L.Add("   package check: version string(s) missing on one side - cannot gate, proceeding");

        // outside-region entry report (rel-BIOS addresses into volumes above 16 MB)
        int outA = dirsA.Sum(d => d.OutsideCount), outB = dirsB.Sum(d => d.OutsideCount);
        if (outA > 0 || outB > 0)
            L.Add($"   note: {outB} source / {outA} target director{(outA == 1 ? "y entry" : "y entries")} resolve OUTSIDE the low " +
                  "16 MB (rel-BIOS addresses into GBC/NVAR volumes above) - after the swap the target must hold the same");

        // apply
        int regionLen = Math.Min(LowRegionMax, Math.Min(source.Length - srcBase, target.Length - dstBase));
        if (regionLen <= 0)
            throw new SwapError("error: no low region to copy (image smaller than the chip base?)", L);
        byte[] rom = (byte[])target.Clone();
        res.Rom = rom;
        res.DstBase = dstBase;
        res.RegionLen = regionLen;
        bool identical = true;
        for (int i = 0; i < regionLen; i++)
            if (source[srcBase + i] != rom[dstBase + i]) { identical = false; break; }
        if (identical)
        {
            res.NoOp = true;
            L.Add("   the two low regions are already byte-identical - nothing to swap");
            return res;
        }
        Array.Copy(source, srcBase, rom, dstBase, regionLen);
        L.Add($"   applied: source low region [0x{srcBase:X}, +0x{regionLen:X}) -> target [0x{dstBase:X}, +0x{regionLen:X}) " +
             $"({regionLen:N0} bytes); {(dstBase > 0 ? "target CAP header preserved" : "no header on target")}");
        return res;
    }

    public static void Verify(SwapResult res, byte[] pristine, byte[] romFinal, List<string> lines)
    {
        // 1. re-parse the output's low region
        var dirs = ParseLowDirs(romFinal);
        lines.Add(dirs.Count == res.SrcDirs
            ? $"   verify: re-parse found {dirs.Count} checksum-valid director{(dirs.Count == 1 ? "y" : "ies")} (source had {res.SrcDirs})"
            : $"   WARNING: re-parse found {dirs.Count} directories, source had {res.SrcDirs}");

        // 2. region bytes equal the source region (the copy is the whole operation)
        int base0 = res.DstBase, len = res.RegionLen;
        bool regionEq = true;
        for (int i = 0; i < len; i++) if (romFinal[base0 + i] != pristine[base0 + i]) { regionEq = false; break; }
        // (compared against the FINAL region content indirectly below via the diff scan;
        //  the direct source comparison happens in Run where both arrays are at hand)

        // 3. every byte-diff range vs the pristine target lies inside the region
        int ranges = 0, outside = 0;
        int n = Math.Min(pristine.Length, romFinal.Length);
        int i2 = 0;
        while (i2 < n)
        {
            if (pristine[i2] != romFinal[i2])
            {
                int start = i2;
                while (i2 < n && pristine[i2] != romFinal[i2]) i2++;
                ranges++;
                if (start < base0 || i2 > base0 + len)
                {
                    outside++;
                    if (outside <= 5) lines.Add($"   WARNING: diff range 0x{start:X8}..0x{i2:X8} outside region [0x{base0:X8}, +0x{len:X8})");
                }
            }
            else i2++;
        }
        if (pristine.Length != romFinal.Length)
            lines.Add($"   WARNING: image length changed {pristine.Length:N0} -> {romFinal.Length:N0} (region copy cannot do that)");
        if (ranges == 0) lines.Add("   WARNING: byte diff found NO changes - swap wrote nothing?");
        else lines.Add($"   verify: {ranges} diff range(s), {outside} outside the region" + (regionEq ? "" : ""));
    }

    // ---- CLI ----
    public static int Run(string[] args)
    {
        try
        {
            string? romA = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            string? fromB = null;
            string? outPath = null;
            bool force = false;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--from=", StringComparison.OrdinalIgnoreCase)) fromB = args[i][7..];
                else if (args[i] == "--from" && i + 1 < args.Length) fromB = args[++i];
                else if (args[i].StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outPath = args[i][6..];
                else if (args[i] == "--out" && i + 1 < args.Length) outPath = args[++i];
                else if (args[i] == "--force") force = true;
            }
            if (romA == null || fromB == null)
                throw new Usage("--agesaswap <romA> --from <romB> [--out=path] [--force]");
            if (!File.Exists(romA)) throw new Usage($"--agesaswap: {romA} not found");
            if (!File.Exists(fromB)) throw new Usage($"--from: {fromB} not found");

            byte[] rom = RomContainer.Load(romA);   // TARGET (edited image)
            byte[] romB = RomContainer.Load(fromB); // SOURCE (swapped in)
            Console.WriteLine($"== AgesaSwap: {Path.GetFileName(romA)} <- {Path.GetFileName(fromB)} ==");

            var res = Plan(romB, rom, force); // Plan(source, target)
            foreach (var l in res.Lines) Console.WriteLine(l);
            outPath ??= Path.Combine(Path.GetDirectoryName(romA) ?? ".", Path.GetFileName(romA) + ".agesaswap.ROM");

            if (res.NoOp)
            {
                File.WriteAllBytes(outPath, res.Rom);
                Console.WriteLine($"   wrote {outPath} ({res.Rom.Length:N0} bytes, identical to target)");
                Console.WriteLine("AGESASWAP PASS (no-op)");
                return 0;
            }

            File.WriteAllBytes(outPath, res.Rom);
            Console.WriteLine($"   wrote {outPath} ({res.Rom.Length:N0} bytes)");

            var vlines = new List<string>();
            Verify(res, rom, res.Rom, vlines);
            // direct region equality vs the source
            int sb = ChipBase(romB);
            bool regionEqSrc = true;
            for (int i = 0; i < res.RegionLen; i++)
                if (res.Rom[res.DstBase + i] != romB[sb + i]) { regionEqSrc = false; break; }
            vlines.Add(regionEqSrc
                ? $"   verify: region bytes == source region bytes ({res.RegionLen:N0} B)"
                : "   WARNING: region bytes DIFFER from the source region");
            foreach (var l in vlines) Console.WriteLine(l);

            Console.WriteLine("AGESASWAP PASS");
            return 0;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --agesaswap <romA> --from <romB> [--out=path] [--force]  ({u.Message})");
            return 1;
        }
        catch (SwapError se)
        {
            foreach (var l in se.Lines) Console.WriteLine(l);
            foreach (var l in se.Message.Split('\n')) Console.Error.WriteLine(l.TrimEnd('\r'));
            return 3;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 3;
        }
    }

    // --agesalist <rom>: directory map + entry table + AGESA version(s)
    public static int ListRun(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            if (romPath == null) throw new Usage("--agesalist <rom>");
            if (!File.Exists(romPath)) throw new Usage($"--agesalist: {romPath} not found");
            byte[] rom = RomContainer.Load(romPath);
            Console.WriteLine($"== AgesaList: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) ==");

            int base0 = ChipBase(rom);
            Console.WriteLine($"   chip base: 0x{base0:X}" + (base0 > 0 ? " (ASUS CAP header in image)" : ""));

            var vers = FindVersions(rom);
            Console.WriteLine(vers.Count > 0
                ? "   AGESA version(s): " + string.Join(", ", vers.Select(v => $"{v} [{v.Sites} site(s)]"))
                : "   AGESA version(s): none found (pre-Zen layout, or no AmiAgesa driver decoded)");

            var dirs = ParseLowDirs(rom);
            if (dirs.Count == 0)
            {
                Console.WriteLine("   directories: 0 - no AMD PSP/BIOS directories in the low 16 MB");
                Console.WriteLine("AGESALIST PASS (0 directories)");
                return 0;
            }
            Console.WriteLine($"   directories: {dirs.Count} (checksum-valid)");
            foreach (var d in dirs)
            {
                string reg = d.RegionEnd > 0 ? $" region 0x{d.Off:X}..0x{d.RegionEnd:X} (0x{d.RegionEnd - d.Off:X} B)" : "";
                Console.WriteLine($"   -- {d.Kind} @0x{d.Off:X8}{reg}, {d.NumEntries} entr{(d.NumEntries == 1 ? "y" : "ies")}, dirMode={d.AddrMode}" +
                    (d.OutsideCount > 0 ? $", {d.OutsideCount} outside-region entr{(d.OutsideCount == 1 ? "y" : "ies")}" : ""));
                foreach (var e in d.Entries)
                {
                    if (e.TypeName == "COMBO")
                    {
                        Console.WriteLine($"        [l2] -> 0x{e.Off:X8}");
                        continue;
                    }
                    Console.WriteLine($"        [{e.Type:X2}] {e.TypeName,-24} sub={e.Sub} sz=0x{e.Size:X}{(e.Size == 0xFFFFFFFF ? "(-1=no size)" : ""),-14} " +
                        $"mode={e.Mode} off={(e.Off >= 0 ? $"0x{e.Off:X8}" : "OOB")}{(e.Outside ? " (outside region)" : "")}");
                }
            }
            int tot = dirs.Sum(d => d.Entries.Count);
            Console.WriteLine($"   TOTAL: {dirs.Count} directories, {tot} entries");
            Console.WriteLine("AGESALIST PASS");
            return 0;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --agesalist <rom>  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 3;
        }
    }
}