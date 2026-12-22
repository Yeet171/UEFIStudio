// Provenance: port of the in-project fvwalk.py prototype; FV/FFS semantics per UEFITool ffsparser.cpp/ffs.h (c) 2015 Nikolaj Schlej, BSD-2-Clause. See THIRD-PARTY-NOTICES.txt item 3.
// FfWalker.cs — FV -> FFS -> section walker, ported from C:\ai\uefitool\fvwalk.py
// (semantics verified against bios.ROM; per UEFITool ffsparser.cpp / ffs.h).
//
//  - Volume start: "_FVH" sig (u32 0x4856465F) at voff+0x28.
//  - FvLength u64@+0x20, Attributes u32@+0x2C, HeaderLength u16@+0x30,
//    ExtHeaderOffset u16@+0x34, Revision u8@+0x37, FileSystemGuid 16B@+0x10.
//  - headerSize: Rev>1 && ExtHeaderOffset!=0 -> ext hdr {FvName 16B, ExtHeaderSize u32}
//    AT voff+ExtHeaderOffset; headerSize = ALIGN8(ExtHeaderOffset+ExtHeaderSize).
//    Else headerSize = ALIGN8(HeaderLength).
//  - emptyByte: volume Attrs & 0x00010000 (ERASE_POLARITY) ? 0xFF : 0x00;
//    file State & 0x80 ? 0xFF : 0x00.
//  - File body walk: sequential; Size LE24@+20; LARGE_FILE (Attr&0x01):
//    FFS3 -> u64@+24 (32B hdr), FFS2 Rev2 -> u32@+24 (28B hdr).
//    Free space = 24 uniform emptyByte bytes -> stop. p += size; p = ALIGN8(p)
//    (pad bytes must be emptyByte; warn only).
//  - Alignment: ALIGN1[(Attr & 0x38)>>3] = {0,4,7,9,10,12,15,16};
//    Rev>1 + Attr&0x02 (DATA_ALIGNMENT2) -> ALIGN2 = {17..24}; align = 1<<power.
//  - Sections: 4B hdr {Size[3] LE24, Type}; Size==0xFFFFFF -> 8B hdr {ExtSize u32@+4}.
//    GUID-defined body: DefGuid(16)+DataOffset u16+Attr u16; payload at SECTION+DataOffset.
//  - LZMA-custom (GUIDs 98584EEE/235ED80E/EA2199BD): payload = [props][dict LE32][usize LE64]
//    [stream]; stream sliced at section end, output capped at usize (see Lzma.TryDecode).
//    Trailing zero bytes past usize = encoder's alignment padding (157 census hits) - kept.
//  - Type-0x01 Compressed: [ulen u32][ctype u8][payload]; ctype 1 = Tiano/EFI1.1 (Tiano.cs,
//    dual-format detection), 2 = AMI custom LZMA (same 13-byte header as the GUID form),
//    0x86 = LZMAF86 (no usize; branch conversion not applied), 0 = RAW. Census: 258 sections.
//  - AMD-Zlib (GUIDs F53332CE/C0FA1E99): 0x100-byte header, CompressedSize u32 @+0x14,
//    plain zlib at +0x100. Tiano GUID (AD8012A3): body = EFI-standard stream.
//  - Embedded volumes: RAW/ALL file bodies (and FV_IMAGE sections) checked for _FVH
//    at body+0x28 (RawAreaSearch rule).
//  - Quirk kept from fvwalk.py: a successfully DECODED section (any codec) advances p by
//    its full size with NO 4-byte alignment padding; other section types DO get the
//    4-byte align-to-next-section pad (pad bytes must be 0x00; warn only). Extension from
//    type-01/GUID-codec census work: decoded Tiano/EFI11/AMD-Zlib sections follow the
//    same no-pad rule (validated by --walkcmp against UEFIExtract reports, 14 ROMs).

namespace BiosEditor;

public static class FfConst
{
    public static readonly byte[] Ffs2Guid = Convert.FromHexString("78E58C8C3D8A1C4F9935896185C32DD3");
    public static readonly byte[] Ffs3Guid = Convert.FromHexString("7AC07354CB3DCA4DBD6F1E9689E7349A");
    public static readonly byte[] LzmaGuid = Convert.FromHexString("98584EEE143959429D6EDC7BD79403CF");
    // Same custom-LZMA body layout ([props u8][dict u32][usize u64][stream]) under HP/MS GUIDs
    // (UEFITool uefi_section.cpp: isPlainCompressionGuid - "compressed with a header of no
    // fields of its own"); neither appears physically on the 20-ROM sample matrix.
    public static readonly byte[] LzmaHpGuid = Convert.FromHexString("235ED80E53F23F41A03C901987B04397");
    public static readonly byte[] LzmaMsGuid = Convert.FromHexString("EA2199BD91ED4A408B2FB4D724747C8C");
    public static readonly byte[] TianoGuid = Convert.FromHexString("AD8012A31E48B64195E8127F4C984779");
    public static readonly byte[] LzmaF86Guid = Convert.FromHexString("BDE62AD45213FB4B909ACA72A6EAE889");
    public static readonly byte[] AmdZlibGuid = Convert.FromHexString("F53332CED62C874D91524A238BB6D1C4");
    public static readonly byte[] AmdZlib2Guid = Convert.FromHexString("C0FA1E9960E26B41A4B83B153072B804");
    public static readonly byte[] BrotliGuid = Convert.FromHexString("5020533DDA5CD04F879E0F7F630D5AFB");
    public static readonly byte[] GzipGuid = Convert.FromHexString("E91F301D79BE534391C2D23BC959AE0C");
    public const uint FvSig = 0x4856465F; // "_FVH"

    public static readonly int[] Align1 = { 0, 4, 7, 9, 10, 12, 15, 16 };
    public static readonly int[] Align2 = { 17, 18, 19, 20, 21, 22, 23, 24 };

    static readonly Dictionary<byte, string> TypeNames = new()
    {
        { 0x01, "RAW" }, { 0x02, "FREEFORM" }, { 0x03, "SECURITY_CORE" }, { 0x04, "PEI_CORE" },
        { 0x05, "DXE_CORE" }, { 0x06, "PEIM" }, { 0x07, "DRIVER" }, { 0x08, "COMBINED" },
        { 0x09, "APPLICATION" }, { 0x0A, "FV_IMAGE" }, { 0x0B, "FV_IMAGE" }, { 0x0F, "MM_CORE" },
        { 0x11, "DEBUGGUIDED" }, { 0x12, "DRIVER_CONFIG_DSDT" }, { 0x13, "ACPI_VARDATA" },
        { 0x14, "MICROCODE" }, { 0x15, "MM_CORE_STANDALONE" }, { 0x16, "BDAT" }, { 0xFE, "PAD" },
    };
    static readonly Dictionary<byte, string> SecNames = new()
    {
        { 0x01, "COMPRESSION" }, { 0x02, "GUID_DEFINED" }, { 0x03, "PI1.1_GUID_DEFINED" },
        { 0x04, "DISASSEMBLY" }, { 0x05, "PEI_DEPEX_GUID" }, { 0x10, "PE32" }, { 0x11, "PIC" },
        { 0x12, "TE" }, { 0x13, "DXE_DEPEX" }, { 0x14, "USER_INTERFACE" }, { 0x15, "USER_INTERFACE" },
        { 0x16, "DRV_DEPEX" }, { 0x17, "FV_IMAGE" }, { 0x18, "FV_NAME" }, { 0x19, "RAW" },
        { 0x1A, "FC" }, { 0x1B, "PEI_DEPEX" }, { 0x1C, "VERSION" }, { 0x1D, "UI" },
        { 0x1E, "ENCAPSULATED" }, { 0x1F, "HOB" }, { 0x20, "GUIDED" },
    };

    public static int Align8(int x) => (x + 7) & ~7;

    public static string TypeName(byte t) => TypeNames.TryGetValue(t, out var s) ? s : "?" + t.ToString("X2");
    public static string SecName(byte t) => SecNames.TryGetValue(t, out var s) ? s : "?" + t.ToString("X2");

    // GUID display: LE32-LE16-LE16-8 bytes, canonical uppercase string.
    public static string Canon(byte[] d, int o)
    {
        uint a = (uint)d[o] | ((uint)d[o + 1] << 8) | ((uint)d[o + 2] << 16) | ((uint)d[o + 3] << 24);
        ushort bb = (ushort)(d[o + 4] | (d[o + 5] << 8));
        ushort c = (ushort)(d[o + 6] | (d[o + 7] << 8));
        return string.Format("{0:X8}-{1:X4}-{2:X4}-{3:X2}{4:X2}-{5:X2}{6:X2}{7:X2}{8:X2}{9:X2}{10:X2}",
            a, bb, c, d[o + 8], d[o + 9], d[o + 10], d[o + 11], d[o + 12], d[o + 13], d[o + 14], d[o + 15]);
    }

    public static bool GuidAt(byte[] d, int o, byte[] g)
    {
        for (int i = 0; i < 16; i++)
            if (d[o + i] != g[i]) return false;
        return true;
    }
}

public sealed class FfSection
{
    public int Off;             // file offset of section header
    public uint Size;           // full section size, header INCLUDED
    public int HdrSize;         // 4 (or 8 when Size==0xFFFFFF)
    public byte Type;
    public string? Guid;        // GUID-defined sections only (canonical string)
    public ushort DataOffset;   // GUID-defined: relative to SECTION start
    public ushort Attr;
    public byte[]? Decoded;     // decoded payload, any codec (null = not decoded / failed)
    public string? Codec;       // decoder label: TIANO/EFI11/AMI-LZMA/LZMAF86/RAW/AMD-ZLIB
    public int DecodedLen;      // == Decoded.Length (damaged/short output is trimmed at fill time)
    public uint UncompressedLen;// usize from LZMA header, or ulen from a type-01 header
    public FfVolume? EmbeddedVol; // FV_IMAGE sections (type 0x17) that contain an FV
    public readonly List<string> Warnings = new();

    public string Desc => string.Format("sec 0x{0:X8} sz=0x{1:X} {2}{3}",
        Off, Size, FfConst.SecName(Type), Guid != null ? " " + Guid : "");
}

public sealed class FfFile
{
    public int Off;
    public uint Size;           // full file size, header INCLUDED
    public int HdrSize;         // 24 / 28 (FFS2 rev2 large) / 32 (FFS3 large)
    public byte FileType;
    public byte Attr;
    public byte State;
    public string Guid = "";
    public readonly List<FfSection> Sections = new();
    public FfVolume? EmbeddedVol; // RAW/ALL file body that is itself an FV
    public readonly List<string> Warnings = new();

    public string Desc => string.Format("FFS 0x{0:X8} {1} type={2:X2} {3} size=0x{4:X} state={5:X2} attr={6:X2}",
        Off, Guid, FileType, FfConst.TypeName(FileType), Size, State, Attr);
}

public sealed class FfVolume
{
    public int Off;
    public uint FvLen;
    public uint Attrs;
    public int Rev;
    public string FsGuid = "";
    public int FfsVer;          // 2, 3, or 0 (unknown)
    public int HeaderSize;
    public int BodyOff;         // Off + HeaderSize
    public int Vend;            // min(Off + FvLen, imageLen)
    public byte EmptyByte;      // 0xFF if ERASE_POLARITY else 0x00
    public readonly List<FfFile> Files = new();
    public readonly List<string> Warnings = new();

    public string Desc => string.Format("FV 0x{0:X8} len=0x{1:X} attrs=0x{2:X8} rev={3} fs={4}{5} headersz=0x{6:X} body=0x{7:X}",
        Off, FvLen, Attrs, Rev, FsGuid, FfsVer != 0 ? " FfsVer" + FfsVer : "", HeaderSize, BodyOff);
}

public sealed class FfWalker
{
    readonly byte[] _d;
    readonly int _n;
    readonly HashSet<int> _walked = new();
    public readonly List<FfVolume> Vols = new();
    public int MaxDepth = 4; // fvwalk depth limit for embedded-volume recursion

    public FfWalker(byte[] rom) { _d = rom; _n = rom.Length; }

    static int Le24(byte[] d, int o) => d[o] | (d[o + 1] << 8) | (d[o + 2] << 16);
    static uint Le32(byte[] d, int o) =>
        (uint)d[o] | ((uint)d[o + 1] << 8) | ((uint)d[o + 2] << 16) | ((uint)d[o + 3] << 24);
    static ulong Le64(byte[] d, int o) => Le32(d, o) | ((ulong)Le32(d, o + 4) << 32);

    // UEFITool readValidFileHeader parity: size >= 24, fits inside the volume, and the
    // 8-bit checksum over bytes [0..23) with Checksum.File (@17) and State (@23) zeroed
    // equals 0. Large-file headers state Size = 0 (Lenovo) or 0xFFFFFF (FFSv3), so those
    // fail this check here exactly as they do in UEFITool.
    static bool ValidFileHeader(byte[] d, int p, int vend)
    {
        if (p < 0 || p + 24 > vend) return false;
        int fs = Le24(d, p + 20);
        if (fs < 24 || p + fs > vend) return false;
        int sum = 0;
        for (int i = 0; i < 23; i++) if (i != 17) sum += d[p + i];
        return (sum & 0xFF) == 0;
    }

    static bool UniformFill(byte[] d, int a, int b, byte v)
    {
        for (int i = a; i < b; i++) if (d[i] != v) return false;
        return true;
    }

    static int FindFvSig(byte[] d, int from)
    {
        for (int i = from < 0 ? 0 : from; i + 4 <= d.Length; i++)
            if (d[i] == 0x5F && d[i + 1] == 0x46 && d[i + 2] == 0x56 && d[i + 3] == 0x48)
                return i;
        return -1;
    }

    // RawAreaSearch validation (ffsparser.cpp:3198-3239) for scan-found _FVH sites.
    public bool ValidateFv(int voff)
    {
        if (voff < 0 || voff + 0x48 > _n) return false;
        if (Le32(_d, voff + 0x28) != FfConst.FvSig) return false;
        int rev = _d[voff + 0x37];
        if (rev != 1 && rev != 2) return false;
        ulong fvlen = Le64(_d, voff + 0x20);
        if (fvlen < 0x48 || fvlen >= 0xFFFFFFFF) return false;
        int vend = (int)Math.Min((long)voff + (long)fvlen, (long)_n);
        int e = voff + 0x38;
        for (int i = 0; i < 8192; i++)
        {
            if (e + 8 > vend) return false;
            uint nb = Le32(_d, e), ln = Le32(_d, e + 4);
            if (nb == 0 || ln == 0) return true;
            e += 8;
        }
        return false;
    }

    // Find the (volume, file, section) triple whose section covers the given ROM offset.
    // Scans every validated _FVH site (validation is weak - raw-area zero-pair search -
    // so false positives get walked too; the section containment check disambiguates).
    public (FfVolume Vol, FfFile File, FfSection Sec)? LocateSection(int off)
    {
        int o = FindFvSig(_d, 0);
        while (o >= 0)
        {
            int v = o - 0x28;
            if (v >= 0 && ValidateFv(v))
            {
                var vol = WalkFv(v);
                if (vol != null)
                    foreach (var f in vol.Files)
                    {
                        if (off < f.Off || off >= f.Off + (int)f.Size) continue;
                        foreach (var s in f.Sections)
                            if (off >= s.Off && off < s.Off + (int)s.Size)
                                return (vol, f, s);
                    }
            }
            o = FindFvSig(_d, o + 4);
        }
        return null;
    }

    // Inner-FV detection for a decoded section blob: Z890-class blobs carry the inner
    // FV at +0x10, but Z97Ex4's blob is an FV at +0x4 (fvLen == blobLen-0x28 exactly).
    // Try +0x10 first (keeps the long-standing behavior verbatim), then scan for _FVH
    // sites (sig at voff+0x28, same convention as LocateSection) and take the first
    // volume that walks with at least one file.
    public static (FfVolume? Vol, int Off) WalkInnerFv(byte[] blob)
    {
        var w = new FfWalker(blob);
        var v10 = w.WalkFv(0x10);
        if (v10 != null && v10.Files.Count > 0) return (v10, 0x10);
        for (int i = 0x28; i + 4 <= blob.Length; i++) // Le32 reads 4 bytes: bound the scan (overread crashed on blobs with no _FVH)
        {
            if (Le32(blob, i) != FfConst.FvSig) continue;
            var vol = w.WalkFv(i - 0x28);
            if (vol != null && vol.Files.Count > 0) return (vol, i - 0x28);
        }
        return (v10, 0x10);
    }

    // Section walk for an ALREADY-VALIDATED FFS file header inside an arbitrary buffer
    // (AutoBind uses this for inner files carved out of decoded LZMA blobs: Z17EX47.51's
    // inner Setup IFR lives in AMI-LZMA-compressed sections inside the blob, and the raw
    // carved file bytes are LZMA garbage to HiiScan). The caller parsed the file header
    // (hdrSize/size) at the carve site; SecWalk semantics — including its decode paths —
    // are reused verbatim.
    public List<FfSection> WalkFileSections(int foff, int hdrSize, uint size)
    {
        var f = new FfFile { Off = foff, HdrSize = hdrSize, Size = size };
        SecWalk(f, foff + hdrSize, foff + (int)size, 0);
        return f.Sections;
    }

    public FfVolume? WalkFv(int voff, int depth = 0)
    {
        if (voff < 0 || voff + 0x38 > _n) return null;
        if (Le32(_d, voff + 0x28) != FfConst.FvSig) return null;
        _walked.Add(voff);
        ulong fvlenRaw = Le64(_d, voff + 0x20);
        var vol = new FfVolume
        {
            Off = voff,
            FvLen = fvlenRaw > 0xFFFFFFFF ? uint.MaxValue : (uint)fvlenRaw,
            Attrs = Le32(_d, voff + 0x2C),
            Rev = _d[voff + 0x37],
            FsGuid = FfConst.Canon(_d, voff + 0x10),
        };
        vol.FfsVer = FfConst.GuidAt(_d, voff + 0x10, FfConst.Ffs3Guid) ? 3
                   : FfConst.GuidAt(_d, voff + 0x10, FfConst.Ffs2Guid) ? 2 : 0;
        int extoff = _d[voff + 0x34] | (_d[voff + 0x35] << 8);
        int hdrlenF = _d[voff + 0x30] | (_d[voff + 0x31] << 8);
        if (vol.Rev > 1 && extoff != 0 && voff + extoff + 20 <= _n)
        {
            long hs = extoff + (long)Le32(_d, voff + extoff + 16);
            vol.HeaderSize = hs >= int.MaxValue - 16 ? int.MaxValue : FfConst.Align8((int)hs);
        }
        else
        {
            vol.HeaderSize = FfConst.Align8(hdrlenF);
        }
        vol.EmptyByte = (vol.Attrs & 0x00010000) != 0 ? (byte)0xFF : (byte)0x00;
        // Python bignum semantics: fvlen may exceed uint; clamp vend at image end, never truncate.
        bool overrun = fvlenRaw > (ulong)(_n - voff);
        vol.Vend = fvlenRaw >= (ulong)(_n - voff) ? _n : voff + (int)fvlenRaw;
        if (overrun) vol.Warnings.Add($"len overruns image/next vol (0x{vol.FvLen:X} @0x{voff:X})");
        Vols.Add(vol);

        vol.BodyOff = (int)Math.Min((long)voff + vol.HeaderSize, _n);
        int p = vol.BodyOff;
        long fileIter = 0;
        while (p + 24 <= vol.Vend)
        {
            fileIter++;
            if (fileIter > 4_000_000)
            {
                vol.Warnings.Add("file-loop cap (4M iterations) hit - possible misparse");
                Console.Error.WriteLine($"[FfWalker] CAP vol 0x{voff:X}: 4M file iterations, stopped at 0x{p:X}");
                break;
            }
            if (fileIter % 262144 == 0)
                Console.Error.WriteLine($"[FfWalker] vol 0x{voff:X}: {fileIter:N0} file iterations, p=0x{p:X}");
            bool free = true;
            for (int i = 0; i < 24; i++)
                if (_d[p + i] != vol.EmptyByte) { free = false; break; }
            if (free)
            {
                vol.Warnings.Add($"free space at 0x{p:X}: {vol.Vend - p} bytes of {vol.EmptyByte:X2}");
                break;
            }
            int rem = vol.Vend - p;
            if (rem < 24)
            {
                vol.Warnings.Add($"tail <24B (raw area) at 0x{p:X}");
                break;
            }
            var f = new FfFile
            {
                Off = p,
                Guid = FfConst.Canon(_d, p),
                FileType = _d[p + 18],
                Attr = _d[p + 19],
                State = _d[p + 23],
            };
            // Python bignum semantics: keep size wide (u64), cast to int only after the checks.
            // A truncated/negative (int)size used to slip past "rem < size" and made p jump
            // backwards, re-parsing garbage headers forever (12 GB + minutes of CPU spin).
            long size = Le24(_d, p + 20);
            int hdrsize = 24;
            if ((f.Attr & 0x01) != 0) // LARGE_FILE
            {
                if (vol.FfsVer == 3 && p + 32 <= _n) { size = (long)Le64(_d, p + 24); hdrsize = 32; }
                else if (vol.FfsVer == 2 && vol.Rev == 2 && p + 28 <= _n) { size = Le32(_d, p + 24); hdrsize = 28; }
            }
            f.HdrSize = hdrsize;
            f.Size = size > uint.MaxValue ? uint.MaxValue : (uint)size;
            vol.Files.Add(f);
            if (size == 0)
            {
                f.Warnings.Add("zero-size file, stop");
                break;
            }
            if (size < 24 || size > rem)
            {
                f.Warnings.Add($"size 0x{size:X} exceeds remaining 0x{rem:X} (raw area), stop");
                break;
            }
            int apow = FfConst.Align1[(f.Attr & 0x38) >> 3];
            if (vol.Rev > 1 && (f.Attr & 0x02) != 0) apow = FfConst.Align2[(f.Attr & 0x38) >> 3];
            int align = apow != 0 ? 1 << apow : 1;
            if (p % align != 0) f.Warnings.Add($"unaligned (align={align})");
            byte fempty = (f.State & 0x80) != 0 ? (byte)0xFF : (byte)0x00;
            int body = p + hdrsize;
            int bodyend = p + (int)size;
            if (depth < MaxDepth)
            {
                if ((f.FileType == 0x01 || f.FileType == 0x00) && body + 0x2C <= _n &&
                    Le32(_d, body + 0x28) == FfConst.FvSig)
                {
                    f.EmbeddedVol = WalkFv(body, depth + 1);
                }
                else
                {
                    SecWalk(f, body, bodyend, depth);
                }
            }
            p += (int)size;
            // Alignment frame = the volume BODY, not the image (UEFITool parity: files sit on
            // 8-byte boundaries relative to the body start). Z97Ex4's blob body starts at 0x4C
            // (4 mod 8) - absolute-frame Align8 overshot by 4 and derailed the whole chain.
            int aligned = vol.BodyOff + FfConst.Align8(p - vol.BodyOff);
            // Old-style packed volumes (UEFITool nextFileIsUnaligned): the gap to the boundary
            // holds real data and a checksum-valid next header sits exactly at the file end
            // (and not at the aligned place) -> the next file starts right at the end.
            bool packed = aligned != p
                && !UniformFill(_d, p, Math.Min(aligned, vol.Vend), vol.EmptyByte)
                && ValidFileHeader(_d, f.Off, vol.Vend)
                && ValidFileHeader(_d, p, vol.Vend)
                && !ValidFileHeader(_d, aligned, vol.Vend);
            if (packed)
            {
                f.Warnings.Add("next file packed at exact end (no align)");
            }
            else
            {
                int pad = aligned - p;
                if (pad != 0)
                {
                    if (p + pad <= vol.Vend)
                    {
                        for (int i = 0; i < pad; i++)
                            if (_d[p + i] != fempty) { f.Warnings.Add($"align pad 0x{pad:X} bytes not {fempty:X2}"); break; }
                    }
                    p += pad;
                }
            }
        }
        return vol;
    }

    void SecWalk(FfFile f, int bo, int boEnd, int depth)
    {
        int p = bo;
        long secIter = 0;
        while (p + 4 <= boEnd)
        {
            secIter++;
            if (secIter > 2_000_000)
            {
                f.Warnings.Add("section-loop cap (2M iterations) hit - possible misparse");
                Console.Error.WriteLine($"[FfWalker] CAP file 0x{f.Off:X}: 2M section iterations, stopped at 0x{p:X}");
                break;
            }
            uint ssz = (uint)Le24(_d, p);
            byte styp = _d[p + 3];
            int hdr = 4;
            if (ssz == 0xFFFFFF)
            {
                if (p + 8 > boEnd) break;
                ssz = Le32(_d, p + 4);
                hdr = 8;
            }
            if (ssz < 4 || p + ssz > boEnd)
            {
                f.Warnings.Add($"non-UEFI data at 0x{p:X} ({boEnd - p} bytes left)");
                break;
            }
            var s = new FfSection { Off = p, Size = ssz, HdrSize = hdr, Type = styp };
            f.Sections.Add(s);
            int body = p + hdr;
            int secEnd = p + (int)ssz;
            bool decOk = false;
            if (styp == 0x01 && body + 5 <= boEnd)
            {
                // EFI compression section: [ulen u32][ctype u8][payload]
                // (census-verified on the 20-ROM matrix: ctype 1 = Tiano/EFI1.1, 2 = AMI custom LZMA)
                uint ulen = Le32(_d, body);
                byte ctype = _d[body + 4];
                int pay = body + 5;
                s.UncompressedLen = ulen;
                // Payload offset from section start: type-01's [ulen u32][ctype u8] body
                // header has no size field of its own (RomWriter's verbatim-copy path and
                // AutoBind's payload sizing both consume DataOffset).
                s.DataOffset = (ushort)(hdr + 5);
                byte[]? dec = null;
                if (ctype == 1)
                {
                    var data = Tiano.Decompress(_d, pay, secEnd, out int alg, out string? dmg, out int outLen);
                    if (data != null)
                    {
                        if (outLen != data.Length) data = data.AsSpan(0, outLen).ToArray();
                        s.Decoded = dec = data;
                        s.Codec = alg == Tiano.AlgorithmTiano ? "TIANO" : "EFI11";
                        if (dmg != null) s.Warnings.Add("tiano: " + dmg);
                    }
                    else s.Warnings.Add("tiano: " + dmg);
                }
                else if (ctype == 2)
                {
                    dec = LzmaDecoder.TryDecode(_d, pay, secEnd);
                    s.Codec = "AMI-LZMA";
                    if (dec == null) s.Warnings.Add("LZMA decode failed");
                }
                else if (ctype == 0x86)
                {
                    // LZMAF86: [props u8][dict u32][stream], no usize - decode size = ulen.
                    // NOTE: x86 branch conversion (z7_BranchConvSt_X86_Dec) NOT applied; no 0x86
                    // sections exist on the sample matrix (UEFITool utility.cpp does convert).
                    if (pay + 5 + 20 <= secEnd && pay + 5 <= _n)
                    {
                        byte props = _d[pay];
                        uint dicRaw = Le32(_d, pay + 1);
                        uint dicSize = dicRaw < 4096 ? 4096u : dicRaw;
                        var d86 = new LzmaDecoder(props % 9, (props / 9) % 5, props / 45, dicSize);
                        d86.Init();
                        int inLen = secEnd - (pay + 5);
                        byte[] input = new byte[inLen + 20];
                        Array.Copy(_d, pay + 5, input, 0, inLen);
                        byte[] dest = new byte[ulen];
                        SRes res = d86.DecodeToBuf(dest, 0, (int)ulen, input, 0, inLen,
                            ELzmaFinishMode.Any, out _, out int destUsed, out _);
                        if (res == SRes.Ok)
                        {
                            if (destUsed != (int)ulen) dest = dest.AsSpan(0, destUsed).ToArray();
                            s.Decoded = dec = dest;
                            s.Codec = "LZMAF86";
                        }
                        else s.Warnings.Add($"LZMAF86 decode failed ({res})");
                    }
                    else s.Warnings.Add("LZMAF86 payload truncated");
                }
                else if (ctype == 0)
                {
                    int inLen = Math.Min(secEnd, _n) - pay;
                    if (inLen >= 0)
                    {
                        dec = new byte[inLen];
                        Array.Copy(_d, pay, dec, 0, inLen);
                        s.Codec = "RAW";
                        if ((uint)inLen != ulen) s.Warnings.Add($"RAW len {inLen:X} != ulen {ulen:X}");
                    }
                }
                else s.Warnings.Add($"unknown compression type 0x{ctype:X2}");
                if (dec != null) { s.Decoded = dec; s.DecodedLen = dec.Length; decOk = true; }
            }
            else if (styp == 0x02)
            {
                if (body + 20 <= boEnd)
                {
                    s.Guid = FfConst.Canon(_d, body);
                    s.DataOffset = (ushort)(_d[body + 16] | (_d[body + 17] << 8));
                    s.Attr = (ushort)(_d[body + 18] | (_d[body + 19] << 8));
                    int pay = p + s.DataOffset; // DataOffset is relative to SECTION start
                    if (FfConst.GuidAt(_d, body, FfConst.LzmaGuid)
                        || FfConst.GuidAt(_d, body, FfConst.LzmaHpGuid)
                        || FfConst.GuidAt(_d, body, FfConst.LzmaMsGuid))
                    {
                        if (pay + 13 <= secEnd && pay + 13 <= _n)
                        {
                            s.UncompressedLen = (uint)Le64(_d, pay + 5);
                            s.Decoded = LzmaDecoder.TryDecode(_d, pay, secEnd);
                            if (s.Decoded == null) s.Warnings.Add("LZMA decode failed");
                            else { s.Codec = "AMI-LZMA"; s.DecodedLen = s.Decoded.Length; decOk = true; }
                        }
                        else s.Warnings.Add("LZMA payload truncated");
                    }
                    else if (FfConst.GuidAt(_d, body, FfConst.TianoGuid))
                    {
                        var data = Tiano.Decompress(_d, pay, secEnd, out int alg, out string? dmg, out int outLen);
                        if (data != null)
                        {
                            if (outLen != data.Length) data = data.AsSpan(0, outLen).ToArray();
                            s.Decoded = data;
                            s.DecodedLen = data.Length;
                            s.Codec = alg == Tiano.AlgorithmTiano ? "TIANO" : "EFI11";
                            if (dmg != null) s.Warnings.Add("tiano: " + dmg);
                            decOk = true;
                        }
                        else s.Warnings.Add("tiano: " + dmg);
                    }
                    else if (FfConst.GuidAt(_d, body, FfConst.AmdZlibGuid)
                             || FfConst.GuidAt(_d, body, FfConst.AmdZlib2Guid))
                    {
                        // EFI_AMD_ZLIB_SECTION_HEADER: 0x100 bytes of zeros with LE_UINT32
                        // CompressedSize @+0x14; plain zlib (RFC1950, "78 DA") follows.
                        // Hexdump-verified on B650 0x01C01FE8 (census: 7/7 ROM-wide OK).
                        if (pay + 0x118 <= secEnd && pay + 0x118 <= _n)
                        {
                            uint csize = Le32(_d, pay + 0x14);
                            int dataOff = pay + 0x100;
                            if (csize > 0 && dataOff + csize <= secEnd && dataOff + csize <= _n)
                            {
                                try
                                {
                                    using var ms = new System.IO.MemoryStream();
                                    using (var zs = new System.IO.Compression.ZLibStream(
                                        new System.IO.MemoryStream(_d, dataOff, (int)csize),
                                        System.IO.Compression.CompressionMode.Decompress, true))
                                        zs.CopyTo(ms);
                                    s.Decoded = ms.ToArray();
                                    s.DecodedLen = s.Decoded.Length;
                                    s.UncompressedLen = (uint)s.Decoded.Length;
                                    s.Codec = "AMD-ZLIB";
                                    decOk = true;
                                    if (secEnd - dataOff != csize)
                                        s.Warnings.Add($"AMD-Zlib body {secEnd - dataOff:X} vs 0x100+{csize:X}");
                                }
                                catch (Exception ex) { s.Warnings.Add("AMD-Zlib decode failed: " + ex.Message); }
                            }
                            else s.Warnings.Add("AMD-Zlib payload truncated");
                        }
                    }
                    else if (FfConst.GuidAt(_d, body, FfConst.BrotliGuid))
                        s.Warnings.Add("Brotli section not decoded (no port)");
                    else if (FfConst.GuidAt(_d, body, FfConst.GzipGuid))
                        s.Warnings.Add("GZip section not decoded (no port)");
                }
            }
            if (decOk)
            {
                p += (int)ssz; // decoded section: NO align pad (fvwalk quirk, kept)
                continue;
            }
            if (styp == 0x17 && depth < MaxDepth && body + 0x2C <= boEnd &&
                Le32(_d, body + 0x28) == FfConst.FvSig)
            {
                s.EmbeddedVol = WalkFv(body, depth + 1);
            }
            p += (int)ssz;
            if (p % 4 != 0 && p + 4 <= boEnd)
            {
                int pad = 4 - p % 4;
                for (int i = 0; i < pad; i++)
                    if (_d[p + i] != 0) { f.Warnings.Add($"section align pad at 0x{p:X} not 00"); break; }
                p += pad;
            }
        }
    }

    // Walk the given offsets first (sig-check only, like fvwalk's KNOWN list), then scan
    // the whole image for additional validated _FVH sites. Returns scan-found extras.
    public List<int> ScanImage(int[] known)
    {
        foreach (int v in known)
            if (!_walked.Contains(v)) WalkFv(v);
        var extra = new List<int>();
        int o = FindFvSig(_d, 0);
        while (o >= 0)
        {
            int v = o - 0x28;
            if (v >= 0 && !_walked.Contains(v) && v + 0x48 <= _n && ValidateFv(v))
            {
                extra.Add(v);
                WalkFv(v);
            }
            o = FindFvSig(_d, o + 4);
        }
        return extra;
    }

    public int CountFiles() { int c = 0; foreach (var v in Vols) c += v.Files.Count; return c; }
    public int CountSections() { int c = 0; foreach (var v in Vols) foreach (var f in v.Files) c += f.Sections.Count; return c; }
    public int CountLzma()
    {
        int c = 0;
        foreach (var v in Vols) foreach (var f in v.Files) foreach (var s in f.Sections) if (s.Decoded != null) c++;
        return c;
    }
}