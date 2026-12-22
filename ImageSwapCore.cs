// ImageSwapCore.cs — image-slot scanner + swap-surgery engine.
//
// Scan(decoded): raw-scans a decoded LZMA blob for image slots in THREE embedding models:
//   Section       - PI-style nested LZMA sections (type 0x02, LZMA GUID) whose content is
//                   [le24 len][wrapper byte][image magic] — one image per section (Z890 G1..G5,
//                   any board's FFS-wrapped image sections).
//   StoreRecord   - ASUS packed image store (x670e CAP): one LZMA section whose content is a
//                   master header + 408 fixed-size records, each holding one PNG. Swap =
//                   place into the shared content + re-encode the whole section (FF-gapped).
//   ContainerItem - ASUS loose-item container (x670e CAP): chains of "AA 02 00" items in raw
//                   blob space (128-item chain: 107 PNG + 1 BMP + ACPI/palette items). Swap =
//                   pin the item's data region (header verbatim); the big blob re-encode
//                   carries the change.
//   RawRecord   - Gigabyte driver-bank records (Z890 A-ELITE-X F4b): typ-0x07 driver files
//                   carry a 0x10 PE32 section whose .rsrc leaf holds a chain of raw image
//                   records [u8 0x18/0x19][u32 LE dataLen][image]. Swap = per-file 0x10-section
//                   splice with the full PE patch set pre-applied (record lens, directory Size,
//                   leaf A, .rsrc VSize/RawSize, .reloc VAddr/RawPtr, SizeOfImage/InitData);
//                   byte-identical twin records in other files are propagated (overwrite).
//   FreeformRec - Gigabyte B-record files: 24B file hdr + one [u24 rsz][0x02][LZMA GUID]
//                   record whose content is [le24][u8][opt GUID][image][trailer <=64B] with
//                   le24 == image natural end (LenAdj 0 measured). Swap = whole-record splice,
//                   unmarked re-encode (no stream pin); smaller -> pad, larger -> grow as-is.
//   GalleryRec  - AMI splash-gallery records in raw blob space. Three verified grammars,
//                   each pinning the image length explicitly, so a same-length pin keeps
//                   every size field invariant:
//                     G-A "cc-record" (AB350/B550/Z490): [cc 00][u8 idx][u8 codec]
//                       [u32 LE size][image], size == image length exact, codec
//                       02=DIB 04=JPEG 07=PNG (header-driven scan - DIB records carry
//                       no magic, and the FUN head can sit ~16 KB before the first
//                       record, so neither anchors detection);
//                     G-B "tag-len" (B650): [u8 18/19][u32 LE len][image], len == image
//                       length exact (contiguous chain on B650; per-record validation);
//                     G-C "rel-end" (Z97Ex4): [le24 B][u8 18/19][image], B == 4 + image
//                       length (the end relative to the record start; gaps 36-43 B).
//                   Swap = ContSwap-pattern pin: record header + image region pinned,
//                   header verbatim except the codec/tag byte where the format mapping
//                   is observed (G-A 02/04/07, G-B 18=JPEG/19=PNG; G-C's u8 is 0x19 on
//                   every format - not format-coded, kept). DIB records keep their 20 B
//                   opaque prefix, get a canonical info header and a pinned pixel area.
// The raw scan does not care which FFS wrapping a board uses.
//
// Swap(slot, img) dispatches on the model. Section slots build new content pinned to the
// ORIGINAL content length:
//   smaller image -> pad: JPEG = COM segments before the final EOI; PNG = factory-grammar
//     re-emit (PngFactory) with bfP0/trailing fallbacks; anything else = trailing bytes.
//   does not fit (byte budget or stream floor) -> format-preserving rescue ladder:
//     a PNG input first tries lossless re-encodes (PngEncode: GDI+ + manual filter /
//     deflate variants, alpha kept), so PNG slots stay PNG; then the JPEG quality ladder
//     runs - same-format for JPEG inputs, cross-format conversion otherwise - gated by
//     allowJpegConvert (GUI default true; the CLI skips the pair instead, via
//     ImageSwapInfeasibleException, unless --allowjpeg). Inputs whose format has no lossless
//     ladder of their own (BMP/GIF/Raw) are never converted unless that gate is open.
//   Then entropy tuning: pad = (pad-M) binary-alphabet bytes + M full-entropy
//   "dither" bytes; bisect M, then seed-sweep at the boundary, then single-byte
//   hill-climb until Lzma7zEnc's stream hits the original stream length EXACTLY.
//   The framed bytes then replace the old payload region 1:1: blob layout invariant,
//   every offset/size field/vendor u32 ref still valid. (Algorithm proven by the
//   V12/V12b work: exact-length purple G1 + python outer + FF gap BOOTS on Z890
//   Taichi OCF — md5 687fa182, hardware-confirmed purple.)
//
// The tuner mirrors v12refine.py: binary-alphabet (A=2) pad body from Random(seed),
// dither tail from the same rng stream; bisect for the largest M with stream <= target;
// sweep seeds 1..60 at M in [lo-2, lo+4]; hill-climb single pad bytes (<=400 tries).

namespace BiosEditor;

using System.Drawing;
using System.Drawing.Imaging;

/// <summary>Thrown when NO placement variant can fit a slot: the image busts the byte
/// budget (and/or the stream floor) in every offered format. Batch callers (the CLI) turn
/// this into a per-pair SKIP - the slot keeps its factory image; structural and internal
/// errors stay plain InvalidOperationException and remain fatal.</summary>
public sealed class ImageSwapInfeasibleException : InvalidOperationException
{
    public ImageSwapInfeasibleException(string message) : base(message) { }
}

static class ImageSwap
{
    public enum ImgKind : byte { Jpeg = 0, Png = 1, Gif = 2, Bmp = 3, Dib = 4, Raw = 9 }

    // How a slot's image is embedded (ASUS x670e-style ROMs need all three):
    //   Section       - a nested LZMA section whose content is [wrapper][image]
    //   StoreRecord   - one record inside a packed LZMA store section (ASUS: 408 PNGs
    //                   in a single 2.5 MB section; swap = re-encode the whole store)
    //   ContainerItem - one item of a loose "AA 02 00" item chain in raw blob space
    //                   (ASUS: 128-item chain after the store; swap = pin the data region)
    //   RawRecord   - one record of a Gigabyte driver-bank PE .rsrc chain (see file header)
    //   FreeformRec - one Gigabyte B-record wrapper file (see file header)
    //   GalleryRec  - one AMI splash-gallery record in raw blob space (see file header)
    public enum SlotModel : byte { Section = 0, StoreRecord = 1, ContainerItem = 2, RawRecord = 3, FreeformRec = 4, GalleryRec = 5 }

    public sealed class Slot
    {
        public int Idx;
        public SlotModel Model = SlotModel.Section;
        public int BlobOff;       // section header offset (section/store) or data offset (container), in the decoded blob
        public int HdrSize;       // 4 or 8
        public int PayOff;        // payload (props byte) offset
        public int SecEnd;        // section end (exclusive)
        public byte Props;
        public uint Dict;
        public int Lc, Lp, Pb;
        public int ContentLen;    // usize == content length (pinned by surgery)
        public int StreamLen;     // target stream length (exact-length tuner goal)
        public int FramedLen;     // StreamLen + 13
        public ImgKind Kind;
        public int Width, Height;
        public byte[] Content = Array.Empty<byte>();   // array holding the image (section: own content; store: shared parent content; container: the blob)
        public int ImgOff;        // image bytes start inside Content
        public int ImgLen;        // image region length inside Content (section: ContentLen-4; store: PngSize; container: data length)
        // StoreRecord:
        public int RecOff;        // record header offset inside the parent content (image at RecOff+32)
        public int PngSize;       // u32 size field at RecOff == pinned image-region length
        public int ImgId;         // u16 image id at RecOff+0xE (preserved verbatim)
        // ContainerItem:
        public int ItemOff;       // item header offset inside the blob (data at ItemOff+28)
        // RawRecord / FreeformRec (Gigabyte):
        public byte[]? Blob;      // the pristine decoded blob the slot was scanned from (PrevRegion carving)
        public int SecOff;        // RawRecord: enclosing 0x10 section header offset (splice = SecOff+4)
        public int OwnSec = -1;   // Hub ROM-wide mode (target section had 0 slots): the ROM offset
                                  // of the section whose decoded blob this slot was scanned from.
                                  // -1 = the hub's target section (patch Offs are target-blob
                                  // coords, the normal single-section mode). >= 0 routes swaps as
                                  // per-section content work (pristine blob + region replay)
                                  // instead of flat target-blob patches.
        public PeFile? Raw;       // RawRecord: owning driver-bank file (mutable PE state)
        public PeRec? Rec;        // RawRecord: this record's live state entry inside Raw
        public bool IsTargetContent; // FreeformRec target chosen via --sec: the section content IS the
                                     // wrapper record (not discoverable by Scan) - swap = content-replacement
        public List<Slot> TwinSlots = new(); // byte-identical image instances elsewhere (propagated on swap)
        // NOTE: BlobOff is LIVE for RawRecord (the record moves as earlier records change size;
        // kept in sync by RawSwap). For every other model it is the scan-time anchor offset.

        /// <summary>Bytes the replacement image must fit (pinned-length budget).</summary>
        public int Budget => Model == SlotModel.Section ? ContentLen - 4 : ImgLen;
        public string ModelName => Model switch
        {
            SlotModel.StoreRecord => "store", SlotModel.ContainerItem => "container",
            SlotModel.RawRecord => "raw", SlotModel.FreeformRec => "freeform",
            SlotModel.GalleryRec => "gallery", _ => "section",
        };
        public string StreamDisplay => Model is SlotModel.ContainerItem or SlotModel.RawRecord or SlotModel.GalleryRec ? "—" : StreamLen.ToString("N0");

        public string KindName => Kind switch
        {
            ImgKind.Jpeg => "JPEG", ImgKind.Png => "PNG", ImgKind.Gif => "GIF",
            ImgKind.Bmp => "BMP", ImgKind.Dib => "DIB", _ => "RAW",
        };
        public string Desc => Model switch
        {
            SlotModel.StoreRecord => $"store slot {Idx}: rec 0x{RecOff:X} id {ImgId} image {PngSize:N0} B " +
                $"in store content {ContentLen:N0} stream {StreamLen:N0} (sec 0x{BlobOff:X8})",
            SlotModel.ContainerItem => $"container slot {Idx}: item 0x{ItemOff:X} data {ImgLen:N0} B " +
                $"@0x{BlobOff:X8} {KindName} {Width}x{Height}",
            SlotModel.RawRecord => $"raw slot {Idx}: rec 0x{BlobOff:X8} {KindName} {Width}x{Height} {ImgLen:N0} B " +
                $"in PE bank sec 0x{SecOff:X8}" + (TwinSlots.Count > 0 ? $" (+{TwinSlots.Count} twin(s))" : ""),
            SlotModel.FreeformRec => $"freeform slot {Idx}: rec 0x{BlobOff:X8} {KindName} {Width}x{Height} {ImgLen:N0} B " +
                $"content {ContentLen:N0} trailer {ContentLen - ImgOff - ImgLen:N0}" +
                (TwinSlots.Count > 0 ? $" (+{TwinSlots.Count} twin(s))" : ""),
            SlotModel.GalleryRec => $"gallery slot {Idx}: rec 0x{BlobOff:X8}" + (OwnSec >= 0 ? $" in sec 0x{OwnSec:X8}" : "") +
                $" {KindName} {Width}x{Height} {ImgLen:N0} B (hdr {HdrSize} B, image pinned)",
            _ => $"slot {Idx}: blob 0x{BlobOff:X8} {KindName} {Width}x{Height} " +
                $"content {ContentLen:N0} stream {StreamLen:N0}",
        };

        /// <summary>The slot's image, trimmed to its natural end (drop pad/trailing junk).
        /// DIB gallery records are wrapped in a synthesized BMP file header so GDI+, the
        /// GUI preview and the vision QC can open them (the pixel payload is untouched).</summary>
        public byte[] ImageBytes()
        {
            byte[] img = TrimImageAt(Content, ImgOff, ImgLen);
            return Kind == ImgKind.Dib ? WrapDib(img) : img;
        }
    }

    // ================= scanner =================

    public static List<Slot> Scan(byte[] d)
    {
        var slots = new List<Slot>();
        int n = d.Length;
        for (int o = 0; o + 28 <= n; o++)
        {
            if (d[o + 3] != 0x02) continue;
            int hdr = 4;
            long ssz = d[o] | ((long)d[o + 1] << 8) | ((long)d[o + 2] << 16);
            int guidAt = o + 4;
            if (ssz == 0xFFFFFF)
            {
                if (o + 8 + 20 > n) continue;
                hdr = 8;
                ssz = (uint)d[o + 4] | ((uint)d[o + 5] << 8) | ((uint)d[o + 6] << 16) | ((uint)d[o + 7] << 24);
                guidAt = o + 8;
            }
            if (!FfConst.GuidAt(d, guidAt, FfConst.LzmaGuid)) continue;
            int body = o + hdr;
            int doff = d[body + 16] | (d[body + 17] << 8);
            long secEnd = (long)o + ssz;
            if (secEnd > n || doff < hdr + 20) continue;
            int pay = o + doff;
            if (pay + 13 > secEnd) continue;
            byte props = d[pay];
            if (props / 45 > 4) continue;                       // pb sanity: kill garbage decodes
            uint dic = (uint)d[pay + 1] | ((uint)d[pay + 2] << 8) | ((uint)d[pay + 3] << 16) | ((uint)d[pay + 4] << 24);
            if (dic < 0x1000 || dic > 512u * 1024 * 1024) continue;
            long usize = 0;
            for (int i = 12; i >= 5; i--) usize = (usize << 8) | d[pay + i];
            if (usize < 8 || usize > 32L * 1024 * 1024) continue;
            byte[]? content;
            try { content = LzmaDecoder.TryDecode(d, pay, (int)secEnd); }
            catch { continue; }
            if (content == null || content.Length != usize) continue;
            long clen = content[0] | ((long)content[1] << 8) | ((long)content[2] << 16);
            ImgKind kind = DetectKind(content, 4);
            if (kind == ImgKind.Raw)
            {
                // Gigabyte GUID-wrapper freeform record (u8 0x18): image sits at +20, past a
                // 16-byte wrapper GUID - check the magic there before giving up on the content.
                ImgKind kind20 = DetectKind(content, 20);
                if (kind20 != ImgKind.Raw && clen != content.Length)
                {
                    var ff = TryFreeformSlot(content, d, o, hdr, pay, (int)secEnd, props, dic, 20);
                    if (ff != null) slots.Add(ff);
                    continue;
                }
                // ASUS packed image store: content = master header + N fixed-size records
                // each holding one PNG (x670e: 408). Not a single-image section.
                var recs = WalkStore(content);
                if (recs != null) AddStoreSlots(slots, recs, o, hdr, pay, (int)secEnd, props, dic, content);
                continue;
            }
            if (clen != content.Length)
            {
                // Gigabyte freeform wrapper with trailer (u8 0x19, image at +4):
                // [le24][u8][image][trailer <= 64B]. Measured LenAdj = 0 (le24 == image natural
                // end) on every Gigabyte wrapper; the +-8 window below keeps robustness.
                var ff = TryFreeformSlot(content, d, o, hdr, pay, (int)secEnd, props, dic, 4);
                if (ff != null) slots.Add(ff);
                continue;
            }
            (int w, int h) = Dims(kind, content, 4);
            slots.Add(new Slot
            {
                Model = SlotModel.Section,
                BlobOff = o, HdrSize = hdr, PayOff = pay, SecEnd = (int)secEnd,
                Props = props, Dict = dic,
                Lc = props % 9, Lp = (props / 9) % 5, Pb = props / 45,
                ContentLen = content.Length, StreamLen = (int)secEnd - pay - 13,
                FramedLen = (int)secEnd - pay,
                Kind = kind, Width = w, Height = h, Content = content,
                ImgOff = 4, ImgLen = content.Length - 4,
            });
        }
        AddContainerSlots(slots, d);
        AddRawRecordSlots(slots, d);
        ScanGallery(slots, d);
        GroupTwins(slots);
        for (int i = 0; i < slots.Count; i++) slots[i].Idx = i;
        return slots;
    }

    // ---- Gigabyte freeform B-record wrapper (shared by the scanner and TryTargetSlot):
    // content = [le24 @0][u8 @3][opt GUID 16B @4..19 (u8 0x18 only)][image @imgoff][trailer].
    // le24 must equal the image's natural end (LenAdj 0 measured; +-8 window), trailer <= 64 B.
    // Returns null when the content is not a well-formed freeform wrapper.
    static Slot? TryFreeformSlot(byte[] content, byte[] d, int secOff, int hdr, int pay, int secEnd,
        byte props, uint dic, int imgoff)
    {
        long clen = content[0] | ((long)content[1] << 8) | ((long)content[2] << 16);
        if (clen < 4 || clen >= content.Length) return null;
        int trailer = content.Length - (int)clen;
        if (trailer > 64) return null;
        byte u8 = content[3];
        if (u8 != 0x18 && u8 != 0x19) return null;
        int expect = u8 == 0x18 ? 20 : 4;
        if (imgoff != expect) return null;
        ImgKind k = DetectKind(content, imgoff);
        if (k != ImgKind.Jpeg && k != ImgKind.Png) return null; // natural end needed to split the trailer
        int imgend = NaturalEnd(content, imgoff, k);
        if (imgend < 0 || Math.Abs(clen - imgend) > 8) return null;
        (int w, int h) = Dims(k, content, imgoff);
        return new Slot
        {
            Model = SlotModel.FreeformRec,
            BlobOff = secOff, RecOff = secOff, HdrSize = hdr, PayOff = pay, SecEnd = secEnd,
            Props = props, Dict = dic,
            Lc = props % 9, Lp = (props / 9) % 5, Pb = props / 45,
            ContentLen = content.Length, StreamLen = secEnd - pay - 13, FramedLen = secEnd - pay,
            Kind = k, Width = w, Height = h, Content = content, Blob = d,
            ImgOff = imgoff, ImgLen = imgend - imgoff,
        };
    }

    // Target-section content probe for --sec-selected sections whose content IS a wrapper
    // record. Two shapes (both verified): the Gigabyte logo file (type-0x02 LZMA-GUID section,
    // content = B-record wrapper) and the standalone wrapper sections (type-0x01 Compressed -
    // 970EX/XAPEX/E7A70/Z97Ex4 logo sections: body [ulen u32][ctype u8], content =
    // [le24][u8][image], le24 == len-1..len). The section header lives outside the content,
    // so Scan can never discover these. Returns a slot flagged IsTargetContent (swap =
    // content-replacement Rebuild, variable length; ReEncodable gates the re-encode path).
    public static Slot? TryTargetSlot(byte[] rom, int secOff, byte[] decoded)
    {
        var rw = new FfWalker(rom);
        var loc = rw.LocateSection(secOff);
        if (loc == null || loc.Value.Sec.Off != secOff) return null;
        return TryTargetSlot(rom, loc.Value.Sec, decoded);
    }

    public static Slot? TryTargetSlot(byte[] rom, FfSection sec, byte[] decoded)
    {
        if (sec.Type == 0x01)
        {
            if (sec.DataOffset < sec.HdrSize + 5) return null;
            if (!RomWriter.ReEncodable(rom, sec)) return null;   // the swap's second Rebuild needs a re-encode path
        }
        else if (!(sec.Type == 0x02 && sec.DataOffset >= sec.HdrSize + 20)) return null;
        int pay = sec.Off + sec.DataOffset;
        int secEnd = sec.Off + (int)sec.Size;
        if (pay + 13 > secEnd || decoded.Length != (int)sec.UncompressedLen) return null;
        byte props = rom[pay];
        uint dic = (uint)rom[pay + 1] | ((uint)rom[pay + 2] << 8) | ((uint)rom[pay + 3] << 16) | ((uint)rom[pay + 4] << 24);
        if (sec.Type == 0x01 && sec.Codec != "AMI-LZMA")
        {
            // Tiano/EFI11 payload = [packedSize][dataSize]: the AMI-header read above is
            // garbage; the verify re-encode only needs in-range parameters (lc3/lp0/pb1, 8 MB).
            props = 48; dic = 1 << 23;
        }
        byte u8 = decoded[3];
        int imgoff = u8 == 0x18 ? 20 : u8 == 0x19 ? 4 : -1;
        if (imgoff < 0) return null;
        ImgKind k = DetectKind(decoded, imgoff);
        if (k != ImgKind.Jpeg && k != ImgKind.Png && k != ImgKind.Bmp) return null;
        int imgend = NaturalEnd(decoded, imgoff, k);
        if (imgend < 0) return null;
        long clen = decoded[0] | ((long)decoded[1] << 8) | ((long)decoded[2] << 16);
        if (clen < 4 || Math.Abs(clen - imgend) > 8) return null;
        int trailer = decoded.Length - (int)clen;
        if (trailer < 0 || trailer > 64) return null;
        (int w, int h) = Dims(k, decoded, imgoff);
        return new Slot
        {
            Model = SlotModel.FreeformRec,
            IsTargetContent = true,
            BlobOff = sec.Off, RecOff = sec.Off, HdrSize = sec.HdrSize, PayOff = pay, SecEnd = secEnd,
            Props = props, Dict = dic,
            Lc = props % 9, Lp = (props / 9) % 5, Pb = props / 45,
            ContentLen = decoded.Length, StreamLen = secEnd - pay - 13, FramedLen = secEnd - pay,
            Kind = k, Width = w, Height = h, Content = decoded, Blob = null,
            ImgOff = imgoff, ImgLen = imgend - imgoff,
        };
    }

    // Natural end (absolute offset past the last byte) of a JPEG (final EOI), PNG (IEND) or
    // BMP (bfSize); -1 when the end is not machine-checkable or inconsistent.
    static int NaturalEnd(byte[] d, int off, ImgKind k)
    {
        if (k == ImgKind.Jpeg)
        {
            int e = LastEoi(d, off, d.Length - off);
            return e >= 0 ? e + 2 : -1;
        }
        if (k == ImgKind.Png)
        {
            int i = LastIend(d, off, d.Length - off);
            return i >= 0 ? i + 12 : -1;
        }
        if (k == ImgKind.Bmp)
        {
            if (off + 6 > d.Length) return -1;
            int bf = d[off + 2] | (d[off + 3] << 8) | (d[off + 4] << 16) | (d[off + 5] << 24);
            if (bf < 26 || (long)off + bf > d.Length) return -1;
            return off + bf;
        }
        return -1;
    }

    // ---- ASUS packed image store (x670e CAP: one LZMA section holding 408 PNG records).
    // Content layout (validated byte-exact on ROG CROSSHAIR X670E GENE 4104):
    //   [le24 len][00] then master header [4:36] = 00000000 | 20000000 | ffff0000 | ffff0000 | 16x00
    //   records from 36: [u32 imgSize@0][u32 0x20@4][u16 ffff@8][u16 000a@0xA][u16 ffff@0xC]
    //                    [u16 imgId@0xE][u32 0@0x10][u32 0x04090030@0x14][u64 0@0x18][PNG@+32]
    //   each record align4-padded; the walk must end at (or align4-truncate to) the content end.
    sealed class StoreRec { public int Off, Size, Id; }

    static List<StoreRec>? WalkStore(byte[] c)
    {
        if (c.Length < 68) return null;
        for (int i = 4; i < 8; i++) if (c[i] != 0) return null;
        if ((c[8] | (c[9] << 8) | (c[10] << 16) | ((uint)c[11] << 24)) != 0x20) return null;
        if (c[12] != 0xFF || c[13] != 0xFF || c[14] != 0 || c[15] != 0) return null;
        if (c[16] != 0xFF || c[17] != 0xFF || c[18] != 0 || c[19] != 0) return null;
        for (int i = 20; i < 36; i++) if (c[i] != 0) return null;
        int len = c.Length;
        var recs = new List<StoreRec>();
        int o = 36;
        while (o + 40 <= len)
        {
            if ((c[o + 4] | (c[o + 5] << 8) | (c[o + 6] << 16) | ((uint)c[o + 7] << 24)) != 0x20) return null;
            int sz = c[o] | (c[o + 1] << 8) | (c[o + 2] << 16) | (c[o + 3] << 24);
            if (sz < 8 || (long)o + 32 + sz > len) break;
            if (DetectKind(c, o + 32) != ImgKind.Png) break;
            int nat = PngChunkWalk(c, o + 32, sz);
            if (nat <= 0 || nat > sz) break;
            recs.Add(new StoreRec { Off = o, Size = sz, Id = c[o + 14] | (c[o + 15] << 8) });
            o = (o + 32 + sz + 3) & ~3;
        }
        return recs.Count >= 16 && o >= len && o <= len + 3 ? recs : null;
    }

    static void AddStoreSlots(List<Slot> slots, List<StoreRec> recs, int secOff, int hdr, int pay, int secEnd,
        byte props, uint dic, byte[] content)
    {
        foreach (var r in recs)
        {
            (int w, int h) = Dims(ImgKind.Png, content, r.Off + 32);
            slots.Add(new Slot
            {
                Model = SlotModel.StoreRecord,
                BlobOff = secOff, HdrSize = hdr, PayOff = pay, SecEnd = secEnd,
                Props = props, Dict = dic,
                Lc = props % 9, Lp = (props / 9) % 5, Pb = props / 45,
                ContentLen = content.Length, StreamLen = secEnd - pay - 13, FramedLen = secEnd - pay,
                Kind = ImgKind.Png, Width = w, Height = h,
                Content = content,               // shared parent content: StoreSwap mutates it in place
                ImgOff = r.Off + 32, ImgLen = r.Size,
                RecOff = r.Off, PngSize = r.Size, ImgId = r.Id,
            });
        }
    }

    // PNG chunk walk: natural size (offset past IEND) if the chunk chain is well-formed
    // within maxLen, else -1.
    static int PngChunkWalk(byte[] d, int off, int maxLen)
    {
        int p = off + 8, end = off + maxLen;
        while (p + 8 <= end)
        {
            int len = (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];
            if (len < 0 || (long)p + 12 + len > end) return -1;
            bool iend = d[p + 4] == (byte)'I' && d[p + 5] == (byte)'E' && d[p + 6] == (byte)'N' && d[p + 7] == (byte)'D';
            p += 12 + len;
            if (iend) return p - off;
        }
        return -1;
    }

    // ---- ASUS loose-item container (x670e CAP: 128-item chain in raw blob space after
    // the store: 107 PNG + 1 BMP + ACPI/palette/etc items). Item layout (validated):
    //   [17B opaque][AA 02 00 @17][u24 tot@20][F8@23][u32 wrapper@24: le24==tot-24, type 18/19]
    //   data @28, len tot-28; next item = align8(o+tot). PNG items have zero trailing pad.
    static bool ContItemOk(byte[] d, int o)
    {
        if (o + 28 > d.Length) return false;
        if (d[o + 17] != 0xAA || d[o + 18] != 0x02 || d[o + 19] != 0x00) return false;
        if (d[o + 23] != 0xF8) return false;
        int tot = d[o + 20] | (d[o + 21] << 8) | (d[o + 22] << 16);
        if (tot < 28 || (long)o + tot > d.Length) return false;
        uint w2 = (uint)d[o + 24] | ((uint)d[o + 25] << 8) | ((uint)d[o + 26] << 16) | ((uint)d[o + 27] << 24);
        if ((int)(w2 & 0xFFFFFF) != tot - 24) return false;
        byte t = (byte)(w2 >> 24);
        return t == 0x18 || t == 0x19;
    }

    static void AddContainerSlots(List<Slot> slots, byte[] d)
    {
        int n = d.Length;
        var visited = new HashSet<int>();
        for (int head = 0; head + 28 <= n; head++)
        {
            if (!ContItemOk(d, head) || visited.Contains(head)) continue;
            var chain = new List<int>();
            int o = head;
            while (o + 28 <= n && ContItemOk(d, o) && !visited.Contains(o))
            {
                chain.Add(o);
                int tot = d[o + 20] | (d[o + 21] << 8) | (d[o + 22] << 16);
                o = (o + tot + 7) & ~7;
            }
            foreach (int h in chain) visited.Add(h);
            if (chain.Count < 3) continue;   // isolated items are noise; only real chains carry images
            foreach (int io in chain)
            {
                ImgKind k = DetectKind(d, io + 28);
                if (k == ImgKind.Raw) continue;
                int tot = d[io + 20] | (d[io + 21] << 8) | (d[io + 22] << 16);
                (int w, int h) = Dims(k, d, io + 28);
                slots.Add(new Slot
                {
                    Model = SlotModel.ContainerItem,
                    BlobOff = io + 28,
                    Kind = k, Width = w, Height = h,
                    Content = d,               // the blob itself: ContSwap commits into it in place
                    ImgOff = io + 28, ImgLen = tot - 28,
                    ItemOff = io,
                });
            }
        }
    }

    // ---- Gallery records (AMI splash galleries in raw blob space). Three verified grammars
    // (see file header): G-A cc-record / G-B tag-len / G-C rel-end. Detection is per-record
    // and header-driven (no FUN anchor, no chain requirement); the strict tail check at the
    // computed end IS the verification - every grammar's length field is exact. Records that
    // overlap an already-claimed range are skipped: the grammars deliberately overlap other
    // models' records (G-B == the RawRecord .rsrc shape; G-C passes exact-fill ContainerItems;
    // nested-section footprints hold their own images), so the first model to claim a range
    // wins. Candidate-vs-candidate overlaps resolve first-start-wins (a contained/crossing
    // record drops - a JPEG's entropy data can embed a whole inner JPEG).
    static void ScanGallery(List<Slot> slots, byte[] d)
    {
        int n = d.Length;
        var claimed = new List<(int Lo, int Hi)>();
        foreach (var s in slots)
        {
            switch (s.Model)
            {
                case SlotModel.ContainerItem: claimed.Add((s.ItemOff, s.ItemOff + 28 + s.ImgLen)); break;
                case SlotModel.RawRecord: claimed.Add((s.BlobOff, s.BlobOff + 5 + s.ImgLen)); break;
                default:
                    // Section/StoreRecord/FreeformRec: their compressed stream occupies
                    // [BlobOff, SecEnd) of this blob; images inside belong to those models.
                    if (s.SecEnd > s.BlobOff) claimed.Add((s.BlobOff, s.SecEnd));
                    break;
            }
        }
        bool Claimed(int lo, int hi)
        {
            foreach (var (a, b) in claimed) if (lo < b && a < hi) return true;
            return false;
        }
        var cands = new List<Slot>();
        for (int i = 0; i + 8 < n; i++)
        {
            // G-A: [cc 00][u8 idx][u8 codec][u32 LE size][image] - header at i.
            if (d[i] == 0xCC && d[i + 1] == 0x00)
            {
                byte codec = d[i + 3];
                if (codec == 0x02 || codec == 0x04 || codec == 0x07)
                {
                    int size = d[i + 4] | (d[i + 5] << 8) | (d[i + 6] << 16) | (d[i + 7] << 24);
                    if (size >= 8 && size <= 0x1000000 && (long)i + 8 + size <= n)
                    {
                        int at = i + 8;
                        bool ok = codec == 0x02
                            ? GalDibOk(d, at, size)
                            : DetectKind(d, at) == (codec == 0x04 ? ImgKind.Jpeg : ImgKind.Png) && GalTail(d, at, size, codec == 0x04 ? ImgKind.Jpeg : ImgKind.Png);
                        if (ok && !Claimed(i, i + 8 + size))
                        {
                            ImgKind k = codec == 0x02 ? ImgKind.Dib : codec == 0x04 ? ImgKind.Jpeg : ImgKind.Png;
                            (int w, int h) = Dims(k, d, at);
                            cands.Add(new Slot
                            {
                                Model = SlotModel.GalleryRec,
                                BlobOff = i, HdrSize = 8, ImgOff = at, ImgLen = size,
                                Content = d, Kind = k, Width = w, Height = h,
                            });
                            continue;
                        }
                    }
                }
            }
            // G-B: [u8 tag@i][u32 LE len@i+1][image@i+5] - len == image length exact
            // (B650: 234/234 strict-verified; convention 18=JPEG, 19=PNG).
            byte t = d[i];
            if (t == 0x18 || t == 0x19)
            {
                int len = d[i + 1] | (d[i + 2] << 8) | (d[i + 3] << 16) | (d[i + 4] << 24);
                if (len >= 4 && len <= 0x1000000 && (long)i + 5 + len <= n)
                {
                    int at = i + 5;
                    ImgKind k = DetectKind(d, at);
                    if (k != ImgKind.Raw && GalTail(d, at, len, k) && !Claimed(i, i + 5 + len))
                    {
                        (int w, int h) = Dims(k, d, at);
                        cands.Add(new Slot
                        {
                            Model = SlotModel.GalleryRec,
                            BlobOff = i, HdrSize = 5, ImgOff = at, ImgLen = len,
                            Content = d, Kind = k, Width = w, Height = h,
                        });
                        continue;
                    }
                }
            }
            // G-C: [le24 B@i][u8 tag@i+3][image@i+4] - B == 4 + image length; end == i + B
            // (Z97Ex4 0x25B3D8: 259/259 strict-verified; the u8 is 0x19 on every format).
            // Mutually exclusive with G-B at the same i: the image's first byte (FF/89/47/42,
            // never 0) pushes G-B's le32@i+1 past the 16 MB cap whenever G-C passes here.
            if (d[i + 3] == 0x18 || d[i + 3] == 0x19)
            {
                int B = d[i] | (d[i + 1] << 8) | (d[i + 2] << 16);
                if (B >= 8 && B <= 0x1000000 && (long)i + B <= n)
                {
                    int at = i + 4;
                    int imgLen = B - 4;
                    ImgKind k = DetectKind(d, at);
                    if (k != ImgKind.Raw && GalTail(d, at, imgLen, k) && !Claimed(i, i + B))
                    {
                        (int w, int h) = Dims(k, d, at);
                        cands.Add(new Slot
                        {
                            Model = SlotModel.GalleryRec,
                            BlobOff = i, HdrSize = 4, ImgOff = at, ImgLen = imgLen,
                            Content = d, Kind = k, Width = w, Height = h,
                        });
                    }
                }
            }
        }
        // First-start-wins overlap filter (kept records are pairwise disjoint).
        cands.Sort((a, b) => a.BlobOff != b.BlobOff ? a.BlobOff.CompareTo(b.BlobOff)
            : (b.BlobOff + b.HdrSize + b.ImgLen).CompareTo(a.BlobOff + a.HdrSize + a.ImgLen));
        int keptEnd = 0; bool have = false;
        foreach (var c in cands)
        {
            int end = c.BlobOff + c.HdrSize + c.ImgLen;
            if (have && c.BlobOff < keptEnd) continue;
            slots.Add(c);
            keptEnd = end; have = true;
        }
    }

    // Strict tail check at imgOff+imgLen: the grammar length fields are exact, so the end
    // marker must sit exactly there. JPEG EOI / PNG IEND+CRC (AE 42 60 82 as stored) /
    // GIF ';' / BMP bfSize == imgLen.
    static bool GalTail(byte[] d, int imgOff, int imgLen, ImgKind k)
    {
        long end = (long)imgOff + imgLen;
        if (end > d.Length) return false;
        switch (k)
        {
            case ImgKind.Jpeg:
                return end >= 2 && d[end - 2] == 0xFF && d[end - 1] == 0xD9;
            case ImgKind.Png:
                return end >= 8
                    && d[end - 8] == (byte)'I' && d[end - 7] == (byte)'E' && d[end - 6] == (byte)'N' && d[end - 5] == (byte)'D'
                    && d[end - 4] == 0xAE && d[end - 3] == 0x42 && d[end - 2] == 0x60 && d[end - 1] == 0x82;
            case ImgKind.Gif:
                return end >= 1 && d[end - 1] == 0x3B;
            case ImgKind.Bmp:
                if (imgOff + 6 > d.Length) return false;
                uint bf = (uint)(d[imgOff + 2] | (d[imgOff + 3] << 8) | (d[imgOff + 4] << 16) | (d[imgOff + 5] << 24));
                return bf == (uint)imgLen;
        }
        return false;
    }

    // G-A codec-02 record data: [22 B opaque][BITMAPINFOHEADER @+22][pixels (+ optional AND
    // mask)]. Verified on the AB350 records: u16@+20 is 00 00 (not a header length), biSize
    // @+22 = 40, dims at info+4/+8, biSizeImage = the IMAGE rows only (h field = 2x rows:
    // icon + mask). No image magic, so this header check IS the verification.
    static bool GalDibOk(byte[] d, int off, int imgLen)
    {
        if (imgLen < 34 || off + 34 > d.Length) return false;
        int biSize = d[off + 22] | (d[off + 23] << 8) | (d[off + 24] << 16) | (d[off + 25] << 24);
        if (biSize is not (12 or 40 or 52 or 56 or 64 or 108 or 124)) return false;
        int w = d[off + 26] | (d[off + 27] << 8) | (d[off + 28] << 16) | (d[off + 29] << 24);
        int h = Math.Abs(d[off + 30] | (d[off + 31] << 8) | (d[off + 32] << 16) | (d[off + 33] << 24));
        return w >= 1 && w <= 8192 && h >= 1 && h <= 8192;
    }

    // DIB record data = [22 B opaque][BITMAPINFOHEADER][pixels (+ optional AND mask)].
    // Synthesize the 14-byte BMP file header (offBits = 14) so GDI+, the GUI preview and
    // the vision QC can open the record. biHeight is normalized to the rows that actually
    // fit: the observed AB350 records use h = 2x the image height (icon + AND mask, with
    // biSizeImage counting the IMAGE bytes only), so a verbatim h would make GDI+ expect
    // more pixel bytes than the record holds and the open would fail.
    public static byte[] WrapDib(byte[] dib)
    {
        if (dib.Length < 34) return dib;
        int biSize = dib[22] | (dib[23] << 8) | (dib[24] << 16) | (dib[25] << 24);
        if (biSize is not (12 or 40 or 52 or 56 or 64 or 108 or 124) || 22 + biSize > dib.Length) return dib;
        int w = dib[26] | (dib[27] << 8) | (dib[28] << 16) | (dib[29] << 24);
        int h = Math.Abs(dib[30] | (dib[31] << 8) | (dib[32] << 16) | (dib[33] << 24));
        int bpp = biSize >= 40 ? (dib[36] | (dib[37] << 8)) : (dib[32] | (dib[33] << 8)); // INFO biBitCount@info+14 / CORE bcBitCount@info+10
        if (w < 1 || w > 8192 || h < 1 || h > 8192 || bpp < 1) return dib;
        int rowBytes = ((w * bpp + 31) / 32) * 4;
        int avail = dib.Length - 22 - biSize;
        int biSizeImage = biSize >= 40 ? (dib[42] | (dib[43] << 8) | (dib[44] << 16) | (dib[45] << 24)) : 0;
        int imgRows = biSizeImage > 0 ? biSizeImage / rowBytes : avail / rowBytes;
        if (imgRows > h) imgRows = h;
        if (imgRows * rowBytes > avail) imgRows = avail / rowBytes;
        if (imgRows < 1) return dib;
        int len = 14 + biSize + imgRows * rowBytes;
        var b = new byte[len];
        b[0] = (byte)'B'; b[1] = (byte)'M';
        b[2] = (byte)len; b[3] = (byte)(len >> 8); b[4] = (byte)(len >> 16); b[5] = (byte)(len >> 24);
        b[10] = 14; b[11] = 0; b[12] = 0; b[13] = 0;   // offBits = 14
        Array.Copy(dib, 22, b, 14, biSize);            // info header verbatim
        b[22] = (byte)imgRows; b[23] = (byte)(imgRows >> 8); b[24] = (byte)(imgRows >> 16); b[25] = (byte)(imgRows >> 24);   // biHeight = rows included
        if (biSize >= 40)
        {
            int isi = imgRows * rowBytes;
            b[34] = (byte)isi; b[35] = (byte)(isi >> 8); b[36] = (byte)(isi >> 16); b[37] = (byte)(isi >> 24);               // biSizeImage
        }
        Array.Copy(dib, 22 + biSize, b, 14 + biSize, imgRows * rowBytes);
        return b;
    }

    // ---- Gigabyte driver banks (A-bank): typ-0x07 driver files inside the blob's inner FV
    // carry a 0x10 PE32+ section; its .rsrc leaf holds a chain of raw image records
    // [u8 0x18/0x19][u32 LE dataLen][image] (dataLen == natural end for JPEG/PNG). Discovery
    // is structure-validated end-to-end: PE magic + SizeOfHeaders+SigmaRawSize == content
    // length + .rsrc/.reloc present + SizeOfImage formula + directory parse + leaf header
    // (A == leafSize-1 window, u32@+24 == 0x0C, u32@+28 == 0) + record chain (natural-end
    // exact for JPEG/PNG, tail <= 8 B). Anything short of that yields no slots for the file.
    // Optional-header layout is the probe-verified empirical one (SoC@4 SID@8 SecAlign@0x20
    // FileAlign@0x24 SoI@0x38 SoH@0x3C); PE32 (0x10B) banks are skipped, not guessed at.
    public sealed class PeRec
    {
        public int ContentOff;   // LIVE absolute blob offset of the record header ([u8][u32 len])
        public int CurLen;       // LIVE current record length (5 + dataLen)
        public byte TypeByte;
        public Slot Slot = null!;
        public int LeafIdx;      // index into PeFile.Leaves (owning leaf / directory data entry)
    }

    public sealed class PeLeaf
    {
        public int LeafHdr;      // absolute blob offset of the 32-byte leaf header
        public int DataEntryOff; // absolute blob offset of the directory data entry ([RVA][Size][CodeView][Flags])
        public long CurSize;     // LIVE directory Size field (leafSize = 32 + recordsSpan + tail)
        public long CurA;        // LIVE leaf A field (== leafSize-1 at scan time)
    }

    public sealed class PeFile
    {
        public int Sec10Off;                 // 0x10 section header offset (absolute)
        public int Ssz10;                    // original section size
        public byte[] Pristine = Array.Empty<byte>(); // original 0x10 content (PrevRegion source)
        public byte[] Cur = Array.Empty<byte>();      // LIVE content (PE patches accumulate across swaps)
        public int BlobOff;                  // == Sec10Off + HdrSize: content start (absolute)
        public int OptOff, SecDirOff, Nsec;  // PE geometry (absolute)
        public int SecAlign, FileAlign;      // alignment VALUES (u32 fields, probe-verified)
        public int SidOff, SoIOff;           // optional-header field offsets (absolute)
        public long SID;                     // LIVE SizeOfInitData
        public int RsrcVSizeOff, RsrcRawOff, RsrcVAOff;   // .rsrc section-table entry fields
        public int RelocVAOff, RelocRawOff;               // .reloc entry: VAddr/RawPtr
        public long RsrcVA, RelocVSize;       // constants: .rsrc VAddr; .reloc VSize (never changes)
        public long RsrcRawCur, RsrcVSizeCur; // LIVE
        public int RsrcStart;                 // absolute .rsrc data start (= RawPtr)
        public List<PeLeaf> Leaves = new();
        public List<PeRec> Recs = new();      // sorted by ContentOff; non-overlapping across leaves
    }

    static uint Le32u(byte[] d, int o) => (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24));

    static long RoundUp(long v, long align) => (v + align - 1) / align * align;

    static void WriteLe32(byte[] d, int o, long v)
    {
        d[o] = (byte)(v & 0xFF); d[o + 1] = (byte)((v >> 8) & 0xFF);
        d[o + 2] = (byte)((v >> 16) & 0xFF); d[o + 3] = (byte)((v >> 24) & 0xFF);
    }

    static readonly bool RawDbg = Environment.GetEnvironmentVariable("RAWDGB") == "1";

    static void AddRawRecordSlots(List<Slot> slots, byte[] d)
    {
        // Inner FV near the blob start (Gigabyte F4b: _FVH at 0x38 -> voff 0x10).
        int fv = -1;
        int lim = Math.Min(d.Length, 0x200);
        for (int i = 0; i + 4 <= lim; i++)
            if (d[i] == (byte)'_' && d[i + 1] == (byte)'F' && d[i + 2] == (byte)'V' && d[i + 3] == (byte)'H')
            { fv = i - 0x28; break; }
        if (fv < 0) { if (RawDbg) Console.Error.WriteLine("[raw] no _FVH in first 0x200 B"); return; }
        FfVolume? vol;
        try { vol = new FfWalker(d).WalkFv(fv); }
        catch (Exception ex) { if (RawDbg) Console.Error.WriteLine($"[raw] WalkFv(0x{fv:X}) threw: {ex.Message}"); return; }
        if (vol == null) { if (RawDbg) Console.Error.WriteLine($"[raw] WalkFv(0x{fv:X}) -> null"); return; }
        if (RawDbg) Console.Error.WriteLine($"[raw] FV@0x{fv:X}: {vol.Files.Count} files, Vend 0x{vol.Vend:X}, hdr {vol.HeaderSize:X}");
        foreach (var f in vol.Files)
            foreach (var s in f.Sections)
            {
                if (s.Type != 0x10) continue;
                int contentOff = s.Off + s.HdrSize;
                int clen10 = (int)s.Size - s.HdrSize;
                if (RawDbg) Console.Error.WriteLine($"[raw] 0x10 sec @0x{s.Off:X8} file 0x{f.Off:X8} clen10 {clen10:N0}");
                if (clen10 < 0x200 || contentOff + clen10 > d.Length) continue;
                var P = TryParsePeBank(d, contentOff, s.Off, (int)s.Size, clen10);
                if (P == null) { if (RawDbg) Console.Error.WriteLine($"[raw]   TryParsePeBank -> null"); continue; }
                if (RawDbg) Console.Error.WriteLine($"[raw]   bank OK: {P.Recs.Count} recs, {P.Leaves.Count} leaves, nsec {P.Nsec}");
                foreach (var R in P.Recs)
                {
                    int imgOff = R.ContentOff + 5;
                    int dataLen = R.CurLen - 5;
                    ImgKind k = DetectKind(d, imgOff);
                    (int w, int h) = Dims(k, d, imgOff);
                    var slot = new Slot
                    {
                        Model = SlotModel.RawRecord,
                        BlobOff = R.ContentOff,
                        SecOff = P.Sec10Off,
                        Kind = k, Width = w, Height = h,
                        Content = d, Blob = d,
                        ImgOff = imgOff, ImgLen = dataLen,
                        Raw = P, Rec = R,
                    };
                    R.Slot = slot;
                    slots.Add(slot);
                }
            }
    }

    static PeFile? TryParsePeBank(byte[] d, int contentOff, int sec10Off, int ssz10, int clen10)
    {
        void Bail(string m) { if (RawDbg) Console.Error.WriteLine($"[raw]   why @0x{contentOff:X8}: {m}"); }
        if (d[contentOff] != (byte)'M' || d[contentOff + 1] != (byte)'Z') { Bail("no MZ"); return null; }
        int elf = (int)Le32u(d, contentOff + 0x3C);
        if (elf < 0x40 || (long)contentOff + elf + 0x100 > contentOff + clen10) { Bail($"elf 0x{elf:X} out of range"); return null; }
        int nt = contentOff + elf;
        if (d[nt] != (byte)'P' || d[nt + 1] != (byte)'E' || d[nt + 2] != 0 || d[nt + 3] != 0) { Bail("no PE sig"); return null; }
        int nsec = d[nt + 6] | (d[nt + 7] << 8);
        if (nsec < 1 || nsec > 64) { Bail($"nsec {nsec}"); return null; }
        int optsz = d[nt + 20] | (d[nt + 21] << 8);
        if (optsz < 0xE0 || optsz > 0x200) { Bail($"optsz 0x{optsz:X}"); return null; }
        int opt = nt + 24;
        int magic = d[opt] | (d[opt + 1] << 8);
        if (magic != 0x20B) { Bail($"magic 0x{magic:X}"); return null; }   // PE32+ only in v1 (fail-safe: bank skipped)
        int secdir = opt + optsz;
        long soc = Le32u(d, opt + 4);
        long sid = Le32u(d, opt + 8);
        long soi = Le32u(d, opt + 0x38);
        long soh = Le32u(d, opt + 0x3C);
        long sa = Le32u(d, opt + 0x20);
        long fa = Le32u(d, opt + 0x24);
        if (soh < 0x200 || soh > clen10) { Bail($"soh 0x{soh:X}"); return null; }
        if (sa < 0x1000 || sa > 0x100000 || (sa & (sa - 1)) != 0) { Bail($"sa 0x{sa:X}"); return null; }
        if (fa < 0x100 || fa > 0x1000 || (fa & (fa - 1)) != 0) { Bail($"fa 0x{fa:X}"); return null; }
        var names = new string[nsec];
        var vs = new long[nsec]; var va = new long[nsec]; var rs = new long[nsec]; var rp = new long[nsec];
        long sumRaw = 0;
        for (int i = 0; i < nsec; i++)
        {
            int e = secdir + i * 40;
            if ((long)e + 40 > contentOff + clen10) { Bail($"sec table entry {i} out of range"); return null; }
            int z = 0;
            while (z < 8 && d[e + z] != 0) z++;
            names[i] = System.Text.Encoding.ASCII.GetString(d, e, z);
            vs[i] = Le32u(d, e + 8); va[i] = Le32u(d, e + 12); rs[i] = Le32u(d, e + 16); rp[i] = Le32u(d, e + 20);
            sumRaw += rs[i];
            if (rp[i] < 0 || (long)rp[i] + rs[i] > clen10) { Bail($"sec '{names[i]}' rp 0x{rp[i]:X}+rs 0x{rs[i]:X} > clen10"); return null; }
        }
        if (soh + sumRaw != clen10) { Bail($"soh 0x{soh:X}+sumRaw 0x{sumRaw:X} != clen10 0x{clen10:X}"); return null; }   // strong structural validation
        int ri = Array.FindIndex(names, n => n == ".rsrc");
        int li = Array.FindIndex(names, n => n == ".reloc");
        if (ri < 0 || li < 0) { Bail($"names: {string.Join(",", names)}"); return null; }
        // SizeOfImage formula (probe-verified): reloc VAddr + roundup(reloc VSize, SecAlign).
        if (soi != va[li] + RoundUp(vs[li], sa)) { Bail($"soi 0x{soi:X} != relocVA 0x{va[li]:X}+roundup(0x{vs[li]:X})"); return null; }
        // Resource directory (ffshdr7 algorithm: counts @+12/+14, entries @+16+i*8,
        // dat high bit -> subdir, else data entry at rstart+dat = [RVA][Size][CodeView][Flags]).
        int rstart = contentOff + (int)rp[ri];
        var dirLeaves = new List<(int dataEntryOff, int rva, int size)>();
        int budget = 200;
        try { WalkRsrcDir(d, rstart, 0, 0, ref budget, dirLeaves); }
        catch (Exception ex) { Bail($"dir walk threw: {ex.Message}"); return null; }
        if (dirLeaves.Count == 0) { Bail("no dir leaves"); return null; }
        var recs = new List<PeRec>();
        var leaves = new List<PeLeaf>();
        for (int ldi = 0; ldi < dirLeaves.Count; ldi++)
        {
            var (deOff, rva, size) = dirLeaves[ldi];
            // Data-entry rva is a VA pointing AT the leaf header (records start at leafHdr+0x20):
            // leafHdr = rstart + (rva - .rsrc VAddr). Probe-verified on F4b banks (solo file:
            // rva 0x7060 - va 0x7000 = 0x60 = leaf hdr; chain1 probe: leaf hdr @rstart+0x60).
            int leafHdr = rstart + (rva - (int)va[ri]);
            int recArea = leafHdr + 0x20;
            if (leafHdr < rstart || (long)recArea > contentOff + clen10) { Bail($"leaf {ldi} hdr out of range (rva 0x{rva:X}, size 0x{size:X})"); return null; }
            if (Le32u(d, leafHdr + 24) != 0x0C) { if (RawDbg) Console.Error.WriteLine($"[raw]   leaf {ldi}: +24 = 0x{Le32u(d, leafHdr + 24):X} != 0x0C"); continue; }
            if (Le32u(d, leafHdr + 28) != 0) { if (RawDbg) Console.Error.WriteLine($"[raw]   leaf {ldi}: +28 = 0x{Le32u(d, leafHdr + 28):X} != 0"); continue; }
            long a = Le32u(d, leafHdr + 16);
            long leafSize = size;
            if (a - leafSize < -2 || a - leafSize > 1) { if (RawDbg) Console.Error.WriteLine($"[raw]   leaf {ldi}: A 0x{a:X} - size 0x{leafSize:X} outside [-2,1]"); continue; }   // A == leafSize-1 (window)
            int leafEnd = (int)(leafHdr + leafSize);
            if ((long)leafEnd > rstart + rs[ri]) { if (RawDbg) Console.Error.WriteLine($"[raw]   leaf {ldi}: end 0x{leafEnd:X} > rsrc end 0x{rstart + rs[ri]:X}"); continue; }          // leaf within .rsrc RawSize
            // Record chain walk: [u8 0x18/0x19][u32 LE len][image], natural end exact for JPEG/PNG.
            int o = recArea;
            int count = 0;
            int recStart = recs.Count;   // records added by THIS leaf's walk (dropped if the leaf is rejected below)
            while (o + 5 <= leafEnd)
            {
                byte t = d[o];
                if (t != 0x18 && t != 0x19) break;
                int len = (int)Le32u(d, o + 1);
                int imgAt = o + 5;
                if (len < 4 || (long)imgAt + len > leafEnd) break;
                ImgKind k = DetectKind(d, imgAt);
                if (k == ImgKind.Raw) break;
                if (k == ImgKind.Jpeg)
                {
                    int e = LastEoi(d, imgAt, len);
                    if (e < 0 || e + 2 - imgAt != len) break;   // dataLen == natural end (exact)
                }
                else if (k == ImgKind.Png)
                {
                    if (PngChunkWalk(d, imgAt, len) != len) break;
                }
                recs.Add(new PeRec { ContentOff = o, CurLen = 5 + len, TypeByte = t, LeafIdx = leaves.Count });
                count++;
                o += 5 + len;
            }
            if (count == 0) { if (RawDbg) Console.Error.WriteLine($"[raw]   leaf {ldi}: chain empty at 0x{o:X8} (type 0x{d[o]:X2})"); continue; }
            int tail = leafEnd - o;
            if (tail < 0 || tail > 8)
            {
                // Leaf rejected AFTER its records were added: drop those records too, or they keep a
                // LeafIdx pointing at a leaf that never made the list (crash if past the end, or a
                // silent wrong-leaf collision when a LATER leaf is validated into that slot).
                if (RawDbg) Console.Error.WriteLine($"[raw]   leaf {ldi}: tail {tail} outside [0,8]; dropping {count} rec(s) added by this leaf");
                recs.RemoveRange(recStart, recs.Count - recStart);
                continue;
            }   // end-marker slack window
            leaves.Add(new PeLeaf { LeafHdr = leafHdr, DataEntryOff = deOff, CurSize = leafSize, CurA = a });
        }
        if (recs.Count == 0) { Bail($"no records ({leaves.Count} leaves validated, {dirLeaves.Count} dir leaves)"); return null; }
        recs.Sort((a, b) => a.ContentOff.CompareTo(b.ContentOff));
        for (int i = 1; i < recs.Count; i++)
            if (recs[i].ContentOff < recs[i - 1].ContentOff + recs[i - 1].CurLen)
            { Bail("overlapping chains across leaves"); return null; }   // ambiguous, skip the file
        var P = new PeFile
        {
            Sec10Off = sec10Off,
            Ssz10 = ssz10,
            BlobOff = contentOff,
            Pristine = d[contentOff..(contentOff + clen10)],
            OptOff = opt, SecDirOff = secdir, Nsec = nsec,
            SecAlign = (int)sa, FileAlign = (int)fa,
            SidOff = opt + 8, SoIOff = opt + 0x38,
            SID = sid,
            RsrcVSizeOff = secdir + ri * 40 + 8, RsrcRawOff = secdir + ri * 40 + 16, RsrcVAOff = secdir + ri * 40 + 12,
            RelocVAOff = secdir + li * 40 + 12, RelocRawOff = secdir + li * 40 + 20,
            RsrcVA = va[ri], RelocVSize = vs[li],
            RsrcRawCur = rs[ri], RsrcVSizeCur = vs[ri],
            RsrcStart = rstart,
            Leaves = leaves,
            Recs = recs,
        };
        P.Cur = (byte[])P.Pristine.Clone();
        return P;
    }

    static void WalkRsrcDir(byte[] d, int rstart, int off, int depth, ref int budget,
        List<(int dataEntryOff, int rva, int size)> outLeaves)
    {
        if (budget <= 0 || depth > 8) return;
        budget--;
        long base0 = rstart + off;
        if (base0 + 16 > d.Length) return;
        int nn = d[(int)base0 + 12] | (d[(int)base0 + 13] << 8);
        int ni = d[(int)base0 + 14] | (d[(int)base0 + 15] << 8);
        if (nn > 512 || ni > 512) return;
        if (base0 + 16 + (nn + ni) * 8L > d.Length) return;
        for (int i = 0; i < nn + ni; i++)
        {
            int eo = (int)base0 + 16 + i * 8;
            uint dat = Le32u(d, eo + 4);
            if ((dat & 0x80000000) != 0)
                WalkRsrcDir(d, rstart, (int)(dat & 0x7FFFFFFF), depth + 1, ref budget, outLeaves);
            else if (dat != 0)
            {
                int deOff = (int)(rstart + dat);
                if (deOff + 16 > d.Length) continue;
                int rva = (int)Le32u(d, deOff);
                int size = (int)Le32u(d, deOff + 4);
                if (size < 8 || rva < 0 || (long)rstart + rva + size > d.Length) continue;
                outLeaves.Add((deOff, rva, size));
            }
        }
    }

    // Byte-identical images across RawRecord/FreeformRec slots = one logical image displayed in
    // several places (F4b: 515 records -> 322 distinct). A swap propagates to every instance
    // (overwrite semantics; re-application converges).
    static void GroupTwins(List<Slot> slots)
    {
        var cand = new List<Slot>();
        foreach (var s in slots)
            if (s.Model is SlotModel.RawRecord or SlotModel.FreeformRec) cand.Add(s);
        var byHash = new Dictionary<ulong, List<Slot>>();
        foreach (var s in cand)
        {
            ulong h = FnvHash(s.ImageBytes());
            if (!byHash.TryGetValue(h, out var l)) { l = new List<Slot>(); byHash[h] = l; }
            l.Add(s);
        }
        foreach (var l in byHash.Values)
        {
            if (l.Count < 2) continue;
            for (int i = 0; i < l.Count; i++)
                for (int j = i + 1; j < l.Count; j++)
                {
                    if (l[i].ImgLen != l[j].ImgLen) continue;
                    if (!l[i].ImageBytes().AsSpan().SequenceEqual(l[j].ImageBytes().AsSpan())) continue;
                    l[i].TwinSlots.Add(l[j]);
                    l[j].TwinSlots.Add(l[i]);
                }
        }
    }

    static ulong FnvHash(byte[] b)
    {
        ulong h = 0xCBF29CE484222325UL;
        foreach (byte x in b) { h ^= x; h *= 0x100000001B3UL; }
        return h;
    }

    public static ImgKind DetectKind(byte[] d, int off)
    {
        if (off + 8 > d.Length) return ImgKind.Raw;
        if (d[off] == 0xFF && d[off + 1] == 0xD8) return ImgKind.Jpeg;
        if (d[off] == 0x89 && d[off + 1] == 0x50 && d[off + 2] == 0x4E && d[off + 3] == 0x47
            && d[off + 4] == 0x0D && d[off + 5] == 0x0A && d[off + 6] == 0x1A && d[off + 7] == 0x0A) return ImgKind.Png;
        if (d[off] == (byte)'G' && d[off + 1] == (byte)'I' && d[off + 2] == (byte)'F' && d[off + 3] == (byte)'8') return ImgKind.Gif;
        if (d[off] == (byte)'B' && d[off + 1] == (byte)'M') return ImgKind.Bmp;
        return ImgKind.Raw;
    }

    public static (int W, int H) Dims(ImgKind kind, byte[] d, int off)
    {
        try
        {
            switch (kind)
            {
                case ImgKind.Jpeg: return JpegDims(d, off);
                case ImgKind.Png:
                    return ((d[off + 16] << 24) | (d[off + 17] << 16) | (d[off + 18] << 8) | d[off + 19],
                            (d[off + 20] << 24) | (d[off + 21] << 16) | (d[off + 22] << 8) | d[off + 23]);
                case ImgKind.Gif: return (d[off + 6] | (d[off + 7] << 8), d[off + 8] | (d[off + 9] << 8));
                case ImgKind.Bmp:
                {
                    int w = d[off + 18] | (d[off + 19] << 8) | (d[off + 20] << 16) | (d[off + 21] << 24);
                    int h = d[off + 22] | (d[off + 23] << 8) | (d[off + 24] << 16) | (d[off + 25] << 24);
                    return (w, Math.Abs(h));
                }
                case ImgKind.Dib:
                {
                    // [22 B opaque][BITMAPINFOHEADER @+22]: biWidth/biHeight at info+4/+8.
                    // (u16 @+20 is 00 00 padding, NOT a header length — verified against the
                    //  AB350 records at blob 0x863D9D/0x865690/0x866756; GalDibOk gates callers.)
                    if (off + 34 > d.Length) return (0, 0);
                    return (d[off + 26] | (d[off + 27] << 8) | (d[off + 28] << 16) | (d[off + 29] << 24),
                            Math.Abs(d[off + 30] | (d[off + 31] << 8) | (d[off + 32] << 16) | (d[off + 33] << 24)));
                }
            }
        }
        catch { }
        return (0, 0);
    }

    static (int W, int H) JpegDims(byte[] d, int off)
    {
        int i = off + 2; // skip SOI
        int end = d.Length;
        while (i + 9 <= end)
        {
            if (d[i] != 0xFF) { i++; continue; }
            int m = d[i + 1];
            if (m == 0x01 || (m >= 0xD0 && m <= 0xD9)) { i += 2; continue; } // no payload
            int sz = (d[i + 2] << 8) | d[i + 3];
            if (sz < 2) break;
            if (m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC)
                return ((d[i + 7] << 8) | d[i + 8], (d[i + 5] << 8) | d[i + 6]); // H, W
            i += 2 + sz;
        }
        return (0, 0);
    }

    // Trim a content's image to its natural end (drop pad/trailing junk) for display/dump.
    public static byte[] TrimImage(byte[] content) => TrimImageAt(content, 4, content.Length - 4);

    public static byte[] TrimImageAt(byte[] d, int off, int len)
    {
        if (len <= 0) return Array.Empty<byte>();
        ImgKind k = DetectKind(d, off);
        if (k == ImgKind.Jpeg)
        {
            int eoi = LastEoi(d, off, len);
            if (eoi >= 0) return d[off..(eoi + 2)];
        }
        else if (k == ImgKind.Png)
        {
            int iend = LastIend(d, off, len);
            if (iend >= 0) return d[off..(iend + 12)]; // iend = chunk start; IEND = len4+type4+CRC4
        }
        return d[off..(off + len)];
    }

    // ================= surgery =================

    public sealed class SwapOut
    {
        public int Off;                 // blob offset of the replacement region (section/store: slot.PayOff; container: the data offset)
        public byte[] Data = Array.Empty<byte>(); // replacement bytes (section/store: framed 13+stream, FF-gapped to slot.FramedLen; container: the pinned data region)
        public Slot Slot = null!;
        public ImgKind OutKind;
        public int PadTotal;
        public int M;
        public int Encodes;
        public string Note = "";
        public bool GapFallback;        // stream came in SHORT of the slot budget (gap inside section/store)
        public int Seq;                 // global monotonic swap number - same-Off patches dedup last-wins by Seq
        // Splice model (Gigabyte RawRecord/FreeformRec): PrevRegion != null => the orchestrator
        // turns this into a SpliceEvent at Off replacing PrevRegion with NewContent (the walk in
        // RomWriter step 4 patches every enclosing Size/FvLen/ExtSize field from the delta).
        public byte[]? PrevRegion;
        public byte[] NewContent = Array.Empty<byte>(); // splice replacement; IsTargetContent: the ENTIRE new section content
        public List<SwapOut> Extras = new();            // twin-file swap-outs from the same swap (same logical image)
    }

    static readonly int[] QualityLadder = { 95, 90, 85, 80, 75, 70, 65, 60, 55, 50, 45, 40, 35, 30, 25, 20, 15, 12, 10, 8, 6, 5, 4, 3, 2, 1 };

    static int _swapSeq;

    // allowJpegConvert: when the as-is image and the lossless same-format rescue ladder both
    // fail, may the JPEG quality ladder convert the image to JPEG anyway? GUI default true
    // (historical behavior); the CLI passes false so infeasible pairs SKIP instead (the user
    // can re-run with --allowjpeg for the old convert-at-all-costs behavior).
    public static SwapOut Swap(Slot slot, byte[] img, Action<string>? progress = null, bool allowJpegConvert = true)
    {
        var so = slot.Model switch
        {
            SlotModel.StoreRecord => StoreSwap(slot, img, allowJpegConvert, progress),
            SlotModel.ContainerItem => ContSwap(slot, img, allowJpegConvert, progress),
            SlotModel.RawRecord => RawSwap(slot, img, progress),
            SlotModel.FreeformRec => FreeformSwap(slot, img, progress),
            SlotModel.GalleryRec => GallerySwap(slot, img, allowJpegConvert, progress),
            _ => SectionSwap(slot, img, allowJpegConvert, progress),
        };
        so.Seq = Interlocked.Increment(ref _swapSeq);
        return so;
    }

    // ---- Raw-record surgery (Gigabyte A-bank): replace the record inside the owning PE
    // bank's LIVE content, apply the full PE patch set, and emit one splice per touched
    // file (primary + one Extra per twin instance). The walk in RomWriter step 4 patches
    // the FFS file Size, the 0x10 section Size and every enclosing FvLen/ExtSize field
    // from the splice delta; CheckSum stays 0 (factory-invalid).
    static SwapOut RawSwap(Slot slot, byte[] img, Action<string>? progress = null)
    {
        if (slot.Raw == null || slot.Rec == null)
            throw new InvalidOperationException($"slot {slot.Idx}: RawRecord missing bank/record state");
        if (img.Length < 4 || img.Length > 0xFFFFFFF0)
            throw new ImageSwapInfeasibleException($"slot {slot.Idx}: image {img.Length:N0} B outside record length range");
        var instances = new List<Slot> { slot };
        instances.AddRange(slot.TwinSlots);
        var outs = new List<SwapOut>();
        long totDelta = 0;
        foreach (var inst in instances)
        {
            var (so, delta) = RawApply(inst, img, progress);
            outs.Add(so);
            totDelta += delta;
        }
        var primary = outs[0];
        primary.Extras.AddRange(outs.GetRange(1, outs.Count - 1));
        progress?.Invoke($"done: {instances.Count} file instance(s); total delta {totDelta:+#;-#;0} B");
        return primary;
    }

    static (SwapOut, long) RawApply(Slot inst, byte[] img, Action<string>? progress = null)
    {
        var P = inst.Raw!;
        var R = inst.Rec!;
        int newRecLen = 5 + img.Length;
        int deltaRec = newRecLen - R.CurLen;
        int recRel = R.ContentOff - P.BlobOff;
        // 1. record splice inside the live content (shift the tail when the length changes).
        if (deltaRec != 0)
        {
            var next = new byte[P.Cur.Length + deltaRec];
            Array.Copy(P.Cur, 0, next, 0, recRel);
            Array.Copy(P.Cur, recRel + R.CurLen, next, recRel + newRecLen, P.Cur.Length - recRel - R.CurLen);
            P.Cur = next;
        }
        P.Cur[recRel] = R.TypeByte;
        WriteLe32(P.Cur, recRel + 1, img.Length);
        Array.Copy(img, 0, P.Cur, recRel + 5, img.Length);
        R.CurLen = newRecLen;
        // 2. shift later records (live offsets) and their slots.
        foreach (var r2 in P.Recs)
        {
            if (ReferenceEquals(r2, R) || r2.ContentOff <= R.ContentOff) continue;
            r2.ContentOff += deltaRec;
            r2.Slot.BlobOff = r2.ContentOff;
            r2.Slot.ImgOff = r2.ContentOff + 5;
        }
        // 3. leaf + directory patches.
        var leaf = P.Leaves[R.LeafIdx];
        leaf.CurSize += deltaRec;
        leaf.CurA += deltaRec;
        WriteLe32(P.Cur, leaf.DataEntryOff + 4 - P.BlobOff, leaf.CurSize);
        WriteLe32(P.Cur, leaf.LeafHdr + 16 - P.BlobOff, leaf.CurA);
        // 4. .rsrc RawSize = roundup(max leaf need, FileAlign); VSize += delta (delta rule).
        long need = 0x60;
        foreach (var lf in P.Leaves) need = Math.Max(need, lf.LeafHdr + lf.CurSize - P.RsrcStart);
        long rawSizeNew = RoundUp(need, P.FileAlign);
        long deltaR = rawSizeNew - P.RsrcRawCur;
        long vSizeNew = P.RsrcVSizeCur + deltaRec;
        // 4b. physical area-tail re-round. Step 1 changed the content length by deltaRec,
        // but the section-table identity (SizeOfHeaders + SigmaRawSize == content length,
        // factory-exact on every F4b bank) requires the net change to be deltaR. The
        // .rsrc raw area tail is re-rounded to rawSizeNew so sections after the area move
        // rigidly by deltaR (factory area pad is zeros - verified on the solo bank).
        long areaEndPristineRel = (P.RsrcStart - P.BlobOff) + P.RsrcRawCur;
        long shift = rawSizeNew - (P.RsrcRawCur + deltaRec); // == deltaR - deltaRec
        if (shift != 0)
        {
            int aes = (int)(areaEndPristineRel + deltaRec); // spliced area end, content-relative
            var next2 = new byte[P.Cur.Length + shift];
            Array.Copy(P.Cur, 0, next2, 0, aes);
            Array.Copy(P.Cur, aes, next2, aes + shift, P.Cur.Length - aes);
            // shift > 0: the gap stays zero-filled (Array.Copy default) = factory pad.
            P.Cur = next2;
        }
        WriteLe32(P.Cur, P.RsrcRawOff - P.BlobOff, rawSizeNew);
        WriteLe32(P.Cur, P.RsrcVSizeOff - P.BlobOff, vSizeNew);
        // 4c. RawPtr of every section after the .rsrc area shifts by deltaR (in every F4b
        // bank .reloc is the sole follower; the rule is generic: rp >= pristine area end).
        if (deltaR != 0)
            for (int i = 0; i < P.Nsec; i++)
            {
                int baseOff = P.SecDirOff + i * 40;
                if (baseOff == P.RsrcRawOff - 16) continue; // .rsrc's own entry
                long rp = Le32u(P.Cur, baseOff + 20 - P.BlobOff);
                if (rp >= areaEndPristineRel)
                    WriteLe32(P.Cur, baseOff + 20 - P.BlobOff, rp + deltaR);
            }
        // 5. .reloc VA shifts; SizeOfImage/SizeOfInitData recomputed.
        long relocVANew = P.RsrcVA + RoundUp(vSizeNew, P.SecAlign);
        WriteLe32(P.Cur, P.RelocVAOff - P.BlobOff, relocVANew);
        long soINew = relocVANew + RoundUp(P.RelocVSize, P.SecAlign);
        P.SID += deltaR;
        WriteLe32(P.Cur, P.SidOff - P.BlobOff, P.SID);
        WriteLe32(P.Cur, P.SoIOff - P.BlobOff, soINew);
        P.RsrcRawCur = rawSizeNew;
        P.RsrcVSizeCur = vSizeNew;
        // 5b. Re-point EVERY record slot of this bank at the live content. P.Cur is
        // bank-RELATIVE (P.Cur[0] == d[P.BlobOff]) and may have been REPLACED by the
        // 4b re-round, while ContentOff/BlobOff stay absolute (display + splice routing).
        // ImageBytes slices Content[ImgOff..+ImgLen], so ImgOff/ImgLen must be
        // Content-relative and current too. The old code set only inst.Content = P.Cur
        // with an ABSOLUTE ImgOff -> TrimImageAt's d[off..] slice ran past the bank end
        // -> Range ArgumentOutOfRangeException('length') on the next preview refresh
        // (ShowSlot); the shifted later records kept Content = d with shifted absolute
        // ImgOffs -> preview read stale-layout bytes. The CLI never hit this: it
        // re-scans the saved ROM instead of re-rendering mutated slots.
        foreach (var r2 in P.Recs)
        {
            r2.Slot.Content = P.Cur;
            r2.Slot.ImgOff = r2.ContentOff + 5 - P.BlobOff;
            r2.Slot.ImgLen = r2.CurLen - 5;
        }
        // 6. structural re-validation of the patched content.
        if (!ValidateBank(P))
            throw new InvalidOperationException($"slot {inst.Idx}: patched bank content fails structural re-validation");
        var so = new SwapOut
        {
            Off = P.BlobOff,
            Slot = inst,
            OutKind = DetectKind(img, 0),
            PadTotal = 0,
            M = 0,
            Encodes = 0,
            GapFallback = false,
            Data = Array.Empty<byte>(),
            PrevRegion = P.Pristine,
            NewContent = (byte[])P.Cur.Clone(),
        };
        so.Note = $"raw swap: rec 0x{R.ContentOff:X8} len {R.CurLen - deltaRec:N0} -> {newRecLen:N0} " +
            $"(delta {deltaRec:+#;-#;0}); bank sec 0x{P.Sec10Off:X8}; rsrc RawSize delta {deltaR:+#;-#;0}";
        progress?.Invoke(so.Note);
        return (so, deltaRec);
    }

    // Re-checks the two strong structural identities on the patched content:
    // SizeOfHeaders + SigmaRawSize == content length; SizeOfImage == relocVA + roundup(relocVSize).
    static bool ValidateBank(PeFile P)
    {
        byte[] c = P.Cur;
        if (c.Length < 0x200) return false;
        long soh = Le32u(c, P.OptOff + 0x3C - P.BlobOff);
        long sumRaw = 0;
        for (int i = 0; i < P.Nsec; i++) sumRaw += Le32u(c, P.SecDirOff + i * 40 + 16 - P.BlobOff);
        if (soh + sumRaw != c.Length) return false;
        long relocVA = Le32u(c, P.RelocVAOff - P.BlobOff);
        long soi = Le32u(c, P.SoIOff - P.BlobOff);
        if (soi != relocVA + RoundUp(P.RelocVSize, P.SecAlign)) return false;
        if (Le32u(c, P.SidOff - P.BlobOff) != (uint)P.SID) return false;
        return true;
    }

    // ---- Freeform-record surgery (Gigabyte B-records + logo-type targets): wrapper content
    // surgery (le24 += image delta, u8/GUID/trailer verbatim) + whole-record unmarked
    // re-encode (no stream pin). Smaller -> structural pad to the original image length
    // (delta 0); larger -> grow as-is (no quality sweep - freeform records have no stream
    // pin; the enclosing FV gap absorbs growth, RomWriter step 7 gives a clean error on
    // overflow). Twins propagate like RawRecord.
    static SwapOut FreeformSwap(Slot slot, byte[] img, Action<string>? progress = null)
    {
        var outs = new List<SwapOut> { FreeformApply(slot, img, progress) };
        foreach (var tw in slot.TwinSlots) outs.Add(FreeformApply(tw, img, progress));
        var primary = outs[0];
        primary.Extras.AddRange(outs.GetRange(1, outs.Count - 1));
        return primary;
    }

    static SwapOut FreeformApply(Slot s, byte[] img, Action<string>? progress = null)
    {
        int budget = s.ImgLen;
        if (budget < 8) throw new InvalidOperationException($"slot {s.Idx}: freeform image budget {budget:N0} too small");
        ImgKind ikind = DetectKind(img, 0);
        if (ikind == ImgKind.Raw) progress?.Invoke("note: unknown image format - padding as trailing bytes");
        byte[] imgUse = img;
        int pad = img.Length <= budget ? budget - img.Length : 0;
        string fitNote = img.Length <= budget
            ? "as-is"
            : $"grown as-is (+{img.Length - budget:N0} B over the original - no quality sweep)";
        int imgRegion = imgUse.Length + pad;
        // F4b wrappers all have le24 == natural image end (LenAdj 0); the trailer is whatever
        // follows the image region up to the content end.
        int trailer = s.ContentLen - s.ImgOff - budget;
        if (trailer < 0) throw new InvalidOperationException($"slot {s.Idx}: negative trailer ({trailer})");
        int newLen = s.ImgOff + imgRegion + trailer;
        var content = new byte[newLen];
        Array.Copy(s.Content, 0, content, 0, s.ImgOff);            // le24/u8/GUID verbatim
        PlaceImage(imgUse, ikind, MakePad(pad, 0, 7), content, s.ImgOff, imgRegion);
        Array.Copy(s.Content, s.ImgOff + budget, content, s.ImgOff + imgRegion, trailer);
        // le24 delta rule: le24' = le24 + delta(image region).
        long clenOld = s.Content[0] | ((long)s.Content[1] << 8) | ((long)s.Content[2] << 16);
        long clenNew = clenOld + (imgRegion - budget);
        if (clenNew < 4 || clenNew > 0xFFFFFF)
            throw new ImageSwapInfeasibleException($"slot {s.Idx}: le24' {clenNew:N0} out of range (image too large for the record)");
        content[0] = (byte)(clenNew & 0xFF);
        content[1] = (byte)((clenNew >> 8) & 0xFF);
        content[2] = (byte)((clenNew >> 16) & 0xFF);
        int doff = s.PayOff - s.BlobOff;
        if (doff < 20 || doff > 0xFFFFFF)
            throw new InvalidOperationException($"slot {s.Idx}: data offset {doff:N0} out of range");
        byte[] framed = Lzma7zEnc.Encode(content, 0, content.Length, s.Lc, s.Lp, s.Pb, s.Dict, writeEndMark: false, numThreads: Lzma7zEnc.MtThreads);
        long rszNew = doff + framed.Length;
        if (rszNew > 0xFFFFFF)
            throw new ImageSwapInfeasibleException($"slot {s.Idx}: section size' {rszNew:N0} > 0xFFFFFF (image too large for the record)");
        // Current record bytes: pristine header verbatim + new framing (scanned records only;
        // content-replacement targets carry no record in the blob).
        byte[]? curRec = null;
        if (!s.IsTargetContent)
        {
            if (s.Blob == null) throw new InvalidOperationException($"slot {s.Idx}: freeform record missing blob");
            curRec = new byte[rszNew];
            Array.Copy(s.Blob, s.BlobOff, curRec, 0, doff);
            Array.Copy(framed, 0, curRec, doff, framed.Length);
            curRec[0] = (byte)(rszNew & 0xFF);
            curRec[1] = (byte)((rszNew >> 8) & 0xFF);
            curRec[2] = (byte)((rszNew >> 16) & 0xFF);
        }
        // Verify: the new framing decodes back to the content; the image still opens.
        var dec = LzmaDecoder.TryDecode(framed, 0, framed.Length);
        if (dec == null || !dec.AsSpan().SequenceEqual(content))
            throw new InvalidOperationException($"slot {s.Idx}: internal - re-decode of the new framing != content");
        VerifyImageOpens(content, s.ImgOff, imgRegion, s.Idx, "freeform image");
        var so = new SwapOut
        {
            Off = s.IsTargetContent ? s.BlobOff : s.BlobOff + 4,
            Slot = s,
            OutKind = ikind,
            PadTotal = pad,
            M = 0,
            Encodes = 1,
            GapFallback = false,
            Data = framed,
            PrevRegion = s.IsTargetContent ? null : s.Blob![(s.BlobOff + 4)..s.SecEnd],
            NewContent = s.IsTargetContent ? content : curRec!,
        };
        so.Note = $"{fitNote}; pad {pad:N0} B; le24 {clenOld:N0} -> {clenNew:N0}; " +
            $"rsz {s.SecEnd - s.BlobOff:N0} -> {rszNew:N0}; unmarked re-encode" +
            (s.IsTargetContent ? "; CONTENT-REPLACEMENT (logo-type target)" : "");
        progress?.Invoke(so.Note);
        return so;
    }

    static SwapOut SectionSwap(Slot slot, byte[] img, bool allowJpegConvert, Action<string>? progress = null)
    {
        int budget = slot.ContentLen - 4;
        if (budget < 8) throw new InvalidOperationException($"slot {slot.Idx}: content budget {budget} too small");
        ImgKind ikind = DetectKind(img, 0);
        if (ikind == ImgKind.Raw) progress?.Invoke("note: unknown image format - padding as trailing bytes");

        int encodes = 0;
        int target = slot.StreamLen;
        byte[] Enc(byte[] content)
        {
            encodes++;
            return Lzma7zEnc.Encode(content, 0, content.Length, slot.Lc, slot.Lp, slot.Pb, slot.Dict, writeEndMark: false, numThreads: Lzma7zEnc.MtThreads);
        }
        int EncLen(byte[] content) => Enc(content).Length - 13;

        // ---- Phase A: pick the image variant (byte-fit + stream floor).
        byte[] imgUse; ImgKind useKind; string fitNote; int seedBase;
        if (img.Length <= budget)
        {
            int pad0 = budget - img.Length;
            if (EncLen(BuildContent(slot, img, ikind, MakePad(pad0, 0, 7))) <= target)
            { imgUse = img; useKind = ikind; fitNote = "as-is"; seedBase = 7; }
            else
            {
                int okSeed = -1;
                for (int seed = 1; seed <= 60; seed++)
                    if (EncLen(BuildContent(slot, img, ikind, MakePad(pad0, 0, seed))) <= target) { okSeed = seed; break; }
                if (okSeed >= 0) { imgUse = img; useKind = ikind; fitNote = "as-is"; seedBase = okSeed; }
                else
                {
                    var (ci, ck, cn) = FallbackVariant(slot, img, ikind, budget, target, true, EncLen,
                        (c, k2, p) => BuildContent(slot, c, k2, p), allowJpegConvert, progress);
                    imgUse = ci; useKind = ck; fitNote = cn; seedBase = 7;
                }
            }
        }
        else
        {
            var (ci, ck, cn) = FallbackVariant(slot, img, ikind, budget, target, true, EncLen,
                (c, k2, p) => BuildContent(slot, c, k2, p), allowJpegConvert, progress);
            imgUse = ci; useKind = ck; fitNote = cn; seedBase = 7;
        }
        int pad = budget - imgUse.Length;
        progress?.Invoke($"variant: {fitNote}; pad {pad:N0} B; tuning toward stream {target:N0}…");

        // ---- Phase B: bisect M for the largest M with stream(M) <= target (seedBase, A=2).
        int s0 = EncLen(BuildContent(slot, imgUse, useKind, MakePad(pad, 0, seedBase)));
        int lo = 0;
        if (s0 == target)
        {
            progress?.Invoke($"tuning: stream EXACT at M=0 (encodes={encodes})");
        }
        else if (s0 > target)
        {
            // Phase A guaranteed floor <= target for the chosen variant; a sweep candidate can
            // still miss when pad==0 leaves nothing to tune. Surface it clearly.
            throw new ImageSwapInfeasibleException(
                $"slot {slot.Idx}: variant '{fitNote}' streams {s0 - target:N0} B over budget with pad {pad:N0} - " +
                $"no tuning room; pick a different image");
        }
        else
        {
            int hi = pad;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                int s = EncLen(BuildContent(slot, imgUse, useKind, MakePad(pad, mid, seedBase)));
                progress?.Invoke($"tuning: M={mid:N0} stream={s:N0} ({s - target:+#;-#;0}) encodes={encodes}");
                if (s <= target) lo = mid; else hi = mid - 1;
            }
        }
        byte[] finalPad = MakePad(pad, lo, seedBase);
        byte[] finalContent = BuildContent(slot, imgUse, useKind, finalPad);
        byte[] finalFramed = Enc(finalContent);
        int bestDelta = (finalFramed.Length - 13) - target;
        progress?.Invoke($"tuning: bisect done M={lo:N0} stream={(finalFramed.Length - 13):N0} ({bestDelta:+#;-#;0}) encodes={encodes}");

        // ---- Phase C: seed sweep near the boundary.
        if (bestDelta != 0 && pad > 0)
        {
            int bestM = lo, bestSeed = seedBase;
            for (int dM = -2; dM <= 4 && bestDelta != 0; dM++)
            {
                int m = lo + dM;
                if (m < 0 || m > pad) continue;
                for (int seed = 1; seed <= 60 && bestDelta != 0; seed++)
                {
                    int s = EncLen(BuildContent(slot, imgUse, useKind, MakePad(pad, m, seed)));
                    if (s == target) { bestM = m; bestSeed = seed; bestDelta = 0; break; }
                    if (Math.Abs(s - target) < Math.Abs(bestDelta)) { bestDelta = s - target; bestM = m; bestSeed = seed; }
                }
                if (bestDelta != 0) progress?.Invoke($"tuning: seed sweep encodes={encodes} best delta {bestDelta:+#;-#;0}");
            }
            if (bestDelta == 0)
            {
                finalPad = MakePad(pad, bestM, bestSeed);
                finalContent = BuildContent(slot, imgUse, useKind, finalPad);
                finalFramed = Enc(finalContent);
                lo = bestM;
            }
        }

        // ---- Phase D: single-byte hill-climb (random walk, <=400 tries), V12-style.
        if (finalFramed.Length - 13 != target && pad > 0)
        {
            var climb = (byte[])finalPad.Clone();
            int cur = finalFramed.Length - 13;
            var rng = new Random(999);
            int tries = 0;
            progress?.Invoke("tuning: hill-climbing pad bytes…");
            while (cur != target && tries < 400)
            {
                tries++;
                int i = rng.Next(pad);
                byte old = climb[i];
                climb[i] = rng.Next(2) == 0 ? (byte)rng.Next(256) : (byte)rng.Next(2);
                if (climb[i] == old) climb[i] = (byte)((old + 1) & 0xFF);
                cur = EncLen(BuildContent(slot, imgUse, useKind, climb));
                if (cur == target) break;
                if (tries % 50 == 0) progress?.Invoke($"tuning: climb {tries} delta {cur - target:+#;-#;0} encodes={encodes}");
            }
            if (cur == target)
            {
                finalPad = climb;
                finalContent = BuildContent(slot, imgUse, useKind, finalPad);
                finalFramed = Enc(finalContent);
            }
            else progress?.Invoke($"tuning: hill-climb gave up at delta {cur - target:+#;-#;0} after {tries} tries");
        }

        // ---- Phase E: assemble result; exact -> 1:1 replacement; short -> in-section gap.
        int stream = finalFramed.Length - 13;
        var so = new SwapOut
        {
            Off = slot.PayOff,
            Slot = slot,
            OutKind = useKind,
            PadTotal = pad,
            M = lo,
            Encodes = encodes,
            GapFallback = stream < target,
            Data = finalFramed,
        };
        so.Note = $"{fitNote}; pad {pad:N0} B (M={lo:N0}, {encodes} encodes); " +
            (stream == target ? "stream EXACT" :
             $"stream {target - stream:N0} B short - in-section gap (usize-capped decoders safe, hardware-unverified)");
        if (stream > target)
            throw new ImageSwapInfeasibleException($"slot {slot.Idx}: stream {stream - target:N0} B OVER budget after tuning ({fitNote})");

        // verify: framed decodes back to the pinned content
        var dec = LzmaDecoder.TryDecode(finalFramed, 0, finalFramed.Length);
        if (dec == null || !dec.AsSpan().SequenceEqual(finalContent))
            throw new InvalidOperationException($"slot {slot.Idx}: internal - re-decode of the new framed bytes != content");
        // verify: the assembled image still opens
        VerifyImageOpens(finalContent, 4, finalContent.Length - 4, slot.Idx, "assembled image");
        progress?.Invoke($"done: {encodes} encodes - {so.Note}");
        return so;
    }

    // ---- Store surgery (ASUS packed store): the replacement image is placed into the
    // SHARED parent content and the whole store section is re-encoded. The section's
    // stream length is pinned: a short stream becomes an FF gap up to the old section
    // end (V12b hardware-proven framing), so the blob layout stays invariant.
    static SwapOut StoreSwap(Slot slot, byte[] img, bool allowJpegConvert, Action<string>? progress = null)
    {
        int budget = slot.PngSize;
        if (budget < 8) throw new InvalidOperationException($"slot {slot.Idx}: store image budget {budget:N0} too small");
        ImgKind ikind = DetectKind(img, 0);
        if (ikind == ImgKind.Raw) progress?.Invoke("note: unknown image format - padding as trailing bytes");

        int encodes = 0;
        int target = slot.StreamLen;
        byte[] Enc(byte[] content, bool mark)
        {
            encodes++;
            return Lzma7zEnc.Encode(content, 0, content.Length, slot.Lc, slot.Lp, slot.Pb, slot.Dict, writeEndMark: mark, numThreads: Lzma7zEnc.MtThreads);
        }
        int EncLen(byte[] content, bool mark) => Enc(content, mark).Length - 13;
        // Build the full store content with the replacement placed at this record's image offset.
        byte[] Build(byte[] imgUse, ImgKind useKind, byte[] pad)
        {
            var content = (byte[])slot.Content.Clone();
            PlaceImage(imgUse, useKind, pad, content, slot.RecOff + 32, budget);
            return content;
        }

        // ---- Phase A: byte-fit + stream floor (unmarked probe = cheapest signal; the
        // encoder round-trips the pristine content byte-exact on ASUS, so a no-edit
        // re-encode reproduces the factory stream). Over budget -> seeds 1..6 -> JPEG ladder.
        byte[] imgUse; ImgKind useKind; string fitNote;
        if (img.Length <= budget)
        {
            int pad0 = budget - img.Length;
            if (EncLen(Build(img, ikind, MakePad(pad0, 0, 7)), false) <= target) { imgUse = img; useKind = ikind; fitNote = "as-is"; }
            else if (pad0 > 0)
            {
                int okSeed = -1;
                for (int seed = 1; seed <= 6; seed++)
                    if (EncLen(Build(img, ikind, MakePad(pad0, 0, seed)), false) <= target) { okSeed = seed; break; }
                if (okSeed >= 0) { imgUse = img; useKind = ikind; fitNote = "as-is"; }
                else
                {
                    var (ci, ck, cn) = FallbackVariant(slot, img, ikind, budget, target, true,
                        c => EncLen(c, false), (c, k2, p) => Build(c, k2, p), allowJpegConvert, progress);
                    imgUse = ci; useKind = ck; fitNote = cn;
                }
            }
            else
            {
                var (ci, ck, cn) = FallbackVariant(slot, img, ikind, budget, target, true,
                    c => EncLen(c, false), (c, k2, p) => Build(c, k2, p), allowJpegConvert, progress);
                imgUse = ci; useKind = ck; fitNote = cn;
            }
        }
        else
        {
            var (ci, ck, cn) = FallbackVariant(slot, img, ikind, budget, target, true,
                c => EncLen(c, false), (c, k2, p) => Build(c, k2, p), allowJpegConvert, progress);
            imgUse = ci; useKind = ck; fitNote = cn;
        }
        int pad = budget - imgUse.Length;
        progress?.Invoke($"variant: {fitNote}; pad {pad:N0} B; re-encoding store content {slot.ContentLen:N0} B toward stream {target:N0}…");

        // ---- Phase B: framing ladder. Marked first (marked stream + FF gap is the
        // hardware-proven V12b framing); if the marked stream misses the pin, try
        // unmarked (recovers the ~1-6 B marker overhead); else fail with both deltas.
        byte[] finalContent = Build(imgUse, useKind, MakePad(pad, 0, 7));
        byte[] framedM = Enc(finalContent, true);
        int streamM = framedM.Length - 13;
        byte[] framed; bool useMarked; int stream;
        if (streamM <= target) { framed = framedM; useMarked = true; stream = streamM; }
        else
        {
            byte[] framedU = Enc(finalContent, false);
            int streamU = framedU.Length - 13;
            if (streamU <= target) { framed = framedU; useMarked = false; stream = streamU; }
            else
                throw new ImageSwapInfeasibleException(
                    $"slot {slot.Idx}: store re-encode over the pinned stream {target:N0} - " +
                    $"marked +{streamM - target:N0} B, unmarked +{streamU - target:N0} B; pick a smaller image");
        }
        progress?.Invoke($"framing: {(useMarked ? "marked" : "unmarked")} stream {stream:N0} (pin {target:N0}, gap {target - stream:N0}) encodes={encodes}");

        // ---- Assemble: framed bytes + FF gap up to the pinned payload region length.
        var data = new byte[slot.FramedLen];
        Array.Copy(framed, 0, data, 0, framed.Length);
        for (int i = framed.Length; i < data.Length; i++) data[i] = 0xFF;
        var so = new SwapOut
        {
            Off = slot.PayOff,
            Slot = slot,
            OutKind = useKind,
            PadTotal = pad,
            M = 0,
            Encodes = encodes,
            GapFallback = stream < target,
            Data = data,
        };
        so.Note = $"{fitNote}; pad {pad:N0} B ({encodes} encodes); {(useMarked ? "marked" : "unmarked")} " +
            (stream == target ? "stream EXACT" : $"stream {target - stream:N0} B short - FF gap") +
            "; whole-store re-encode";

        // verify: the new payload decodes back to the final content (usize-capped; the FF
        // gap sits past the usize/marker stop, so it is never decoded).
        var dec = LzmaDecoder.TryDecode(data, 0, data.Length);
        if (dec == null || !dec.AsSpan().SequenceEqual(finalContent))
            throw new InvalidOperationException($"slot {slot.Idx}: internal - store re-decode != content");
        VerifyImageOpens(finalContent, slot.ImgOff, slot.ImgLen, slot.Idx, "store image");
        progress?.Invoke($"done: {encodes} encodes - {so.Note}");

        // Commit: mutate the SHARED parent content in place so later store swaps (same
        // section -> same patch Off) build on this one. Callers dedup same-Off patches
        // last-wins (Seq-ordered); the surviving patch's stream encodes the full
        // accumulated content, so one application lands every store swap.
        Array.Copy(finalContent, 0, slot.Content, 0, finalContent.Length);
        return so;
    }

    // ---- Container surgery (ASUS loose-item chain): the item header (28 B, incl. the
    // opaque 17 B prefix and the u24 length) is preserved verbatim and the data region
    // is pinned to its original length - the blob layout is invariant and RomWriter's
    // single big blob re-encode carries the change. No item-level re-encode.
    static SwapOut ContSwap(Slot slot, byte[] img, bool allowJpegConvert, Action<string>? progress = null)
    {
        int budget = slot.ImgLen;
        if (budget < 8) throw new InvalidOperationException($"slot {slot.Idx}: container data budget {budget:N0} too small");
        ImgKind ikind = DetectKind(img, 0);
        if (ikind == ImgKind.Raw) progress?.Invoke("note: unknown image format - padding as trailing bytes");

        byte[] imgUse; ImgKind useKind; string fitNote;
        if (img.Length <= budget)
        {
            imgUse = img; useKind = ikind; fitNote = "as-is";
        }
        else
        {
            // Byte-fit only (no stream floor - the item pins the data length, not a stream).
            var (ci, ck, cn) = FallbackVariant(slot, img, ikind, budget, 0, false,
                _ => 0, (c, _, _) => c, allowJpegConvert, progress);
            imgUse = ci; useKind = ck; fitNote = cn;
        }
        int pad = budget - imgUse.Length;
        byte[] data = new byte[budget];
        PlaceImage(imgUse, useKind, MakePad(pad, 0, 7), data, 0, budget);
        var so = new SwapOut
        {
            Off = slot.BlobOff,   // == the data offset (ItemOff+28)
            Slot = slot,
            OutKind = useKind,
            PadTotal = pad,
            M = 0,
            Encodes = 0,
            GapFallback = false,
            Data = data,
        };
        so.Note = $"{fitNote}; pad {pad:N0} B; data pinned to {budget:N0} B (item header verbatim; " +
            $"17 B prefix preserved - hash unverified)";
        VerifyImageOpens(data, 0, data.Length, slot.Idx, "container image");
        progress?.Invoke($"done: {so.Note}");
        // Commit: update the shared blob in place so later container swaps and previews
        // see the new bytes (Rebuild re-applies the same region idempotently).
        Array.Copy(data, 0, slot.Content, slot.BlobOff, budget);
        return so;
    }

    // ---- Gallery surgery (AMI splash galleries): the record header AND the image region
    // are pinned to their original lengths - every grammar length field is a function of the
    // image length (G-A size / G-B len / G-C B), so a same-length pin keeps the record
    // self-describing and the blob layout invariant (ContSwap pattern; the big-blob re-
    // encode carries the change). The codec/tag byte is rewritten where the format mapping
    // is observed (G-A 02/04/07; G-B 18=JPEG/19=PNG on B650); G-C's u8 (0x19 on every
    // format) stays verbatim. DIB slots keep their 20 B opaque prefix and get a canonical
    // info header + pinned pixel area (any GDI+-openable input converts via BMP).
    static SwapOut GallerySwap(Slot slot, byte[] img, bool allowJpegConvert, Action<string>? progress = null)
    {
        int hdr = slot.HdrSize;              // 8 G-A / 5 G-B / 4 G-C
        int budget = slot.ImgLen;
        if (budget < 8) throw new InvalidOperationException($"slot {slot.Idx}: gallery image budget {budget:N0} B too small");
        ImgKind ikind = DetectKind(img, 0);
        if (ikind == ImgKind.Raw) progress?.Invoke("note: unknown image format - padding as trailing bytes");

        byte[] region = new byte[hdr + budget];
        Array.Copy(slot.Content, slot.BlobOff, region, 0, hdr);   // header verbatim (codec/tag rewritten below)

        if (slot.Kind == ImgKind.Dib)
        {
            // DIB: record data = [22 B opaque][BITMAPINFOHEADER][pixels (+ optional AND
            // mask)]. Keep the WHOLE header region verbatim - the observed records use
            // biHeight = 2x the image height (icon + mask), so rewriting biSize/biHeight
            // would change the firmware's row interpretation - and replace only the pixel
            // block, preserving the original tail bytes (mask/pad) beyond it. Width is
            // pinned (the verbatim header fixes the row stride); height is flexible within
            // the pixel budget. No GDI+ open-verify (the record is not a standalone image).
            int data = hdr;
            int biSize = (int)Le32u(slot.Content, slot.BlobOff + data + 22);
            int origW = (int)Le32u(slot.Content, slot.BlobOff + data + 26);
            if (biSize is < 12 or > 124 || data + 22 + biSize > region.Length)
                throw new InvalidOperationException($"slot {slot.Idx}: DIB record header unexpected (biSize {biSize})");
            Array.Copy(slot.Content, slot.BlobOff + data, region, data, budget);   // whole original data (tail-preserving)
            using var ms0 = new MemoryStream(img);
            using var gimg = Image.FromStream(ms0);
            if (gimg.Width != origW)
                throw new InvalidOperationException(
                    $"slot {slot.Idx}: DIB swap requires width {origW} (the verbatim header pins the row stride) - image is {gimg.Width} wide");
            // Force 32bpp BI_RGB: GDI+ may emit 24bpp for alpha-less sources, and the record
            // header pins the pixel format.
            using var bmpImg = new Bitmap(gimg.Width, gimg.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var gg = Graphics.FromImage(bmpImg)) gg.DrawImage(gimg, 0, 0, gimg.Width, gimg.Height);
            using var msB = new MemoryStream();
            bmpImg.Save(msB, ImageFormat.Bmp);
            byte[] bmp = msB.ToArray();
            // GDI+ BMP layout: 14-byte file header (offBits field @10 = pixel offset),
            // info header IMMEDIATELY after it (@14: biSize @14, biCompression @30),
            // pixels @offBits (= 14 + biSize for GDI+ output). offBits is NOT the info
            // header base - parsing biSize/comp from offBits reads pixel bytes instead.
            int offBits = (int)Le32u(bmp, 10);
            int biSize2 = (int)Le32u(bmp, 14);
            int comp = (int)Le32u(bmp, 30);
            if (offBits < 18 || biSize2 is < 12 or > 124 || 14 + biSize2 != offBits || offBits > bmp.Length)
                throw new InvalidOperationException($"slot {slot.Idx}: GDI+ BMP header unexpected (offBits {offBits}, biSize {biSize2})");
            if (comp != 0) throw new InvalidOperationException($"slot {slot.Idx}: GDI+ BMP compressed (biCompression {comp}) - DIB pixel swap supports BI_RGB only");
            int pixStart = offBits;
            int pixLen = bmp.Length - pixStart;
            int pixBudget = budget - 22 - biSize;
            int rowBytes = ((origW * 32 + 31) / 32) * 4;
            if (pixBudget < rowBytes) throw new InvalidOperationException($"slot {slot.Idx}: DIB record {budget:N0} B too small for header {22 + biSize} + one {rowBytes}-B row");
            if (pixLen > pixBudget)
                throw new ImageSwapInfeasibleException(
                    $"slot {slot.Idx}: DIB pixels {pixLen:N0} B over the pinned pixel budget {pixBudget:N0} B (max {pixBudget / rowBytes} rows at {origW}px 32bpp) - use a smaller image");
            Array.Copy(bmp, pixStart, region, data + 22 + biSize, pixLen);   // tail beyond = original bytes (mask/pad preserved)
            var soD = new SwapOut
            {
                Off = slot.BlobOff, Slot = slot, OutKind = ImgKind.Dib,
                PadTotal = pixBudget - pixLen, M = 0, Encodes = 0, GapFallback = false,
                Data = region,
            };
            soD.Note = $"DIB pixel swap: {gimg.Width}x{gimg.Height} -> pixels {pixLen:N0} B within budget {pixBudget:N0} B " +
                $"(header verbatim incl. biHeight semantics; mask/pad tail preserved)";
            progress?.Invoke($"done: {soD.Note}");
            Array.Copy(region, 0, slot.Content, slot.BlobOff, region.Length);
            return soD;
        }

        byte[] imgUse; ImgKind useKind; string fitNote;
        if (img.Length <= budget)
        {
            imgUse = img; useKind = ikind; fitNote = "as-is";
        }
        else
        {
            // Byte-fit only (no stream floor - the record pins the image length, not a stream).
            var (ci, ck, cn) = FallbackVariant(slot, img, ikind, budget, 0, false,
                _ => 0, (c, _, _) => c, allowJpegConvert, progress);
            imgUse = ci; useKind = ck; fitNote = cn;
        }
        int pad = budget - imgUse.Length;
        PlaceImage(imgUse, useKind, MakePad(pad, 0, 7), region, hdr, budget);
        string codecNote = "";
        if (useKind == ImgKind.Bmp)
        {
            // BMP gallery records carry the factory invariant bfSize == imgLen (GalTail
            // enforces it). Generic placement appends pad AFTER the raw file, leaving bf
            // pointing at the un-padded size - bf-driven readers and re-scans would then
            // treat the image as ending early. Claim the whole pinned area: the trailing
            // pad sits inside the claimed file and GDI+ ignores it (pixel extent comes
            // from the dimensions, not bfSize).
            region[hdr + 2] = (byte)(budget & 0xFF);
            region[hdr + 3] = (byte)((budget >> 8) & 0xFF);
            region[hdr + 4] = (byte)((budget >> 16) & 0xFF);
            region[hdr + 5] = (byte)((budget >> 24) & 0xFF);
            codecNote += "; bfSize -> pinned area";
        }
        if (hdr == 8)
        {
            // G-A codec byte (02 DIB / 04 JPEG / 07 PNG observed): keep the record
            // self-describing across format changes. BMP/GIF/Raw outputs have no observed
            // codec - the byte stays and the note says so.
            byte nc = useKind switch { ImgKind.Jpeg => 0x04, ImgKind.Png => 0x07, _ => region[3] };
            if (nc != region[3]) { region[3] = nc; codecNote = $"; codec -> {nc:X2}"; }
            else if (useKind is ImgKind.Bmp or ImgKind.Gif) codecNote = "; no codec byte for this format - kept (firmware may misread)";
        }
        else if (hdr == 5)
        {
            // G-B tag (B650: 18 = JPEG, 19 = PNG on 234/234 records): keep it truthful.
            byte nt = useKind switch { ImgKind.Jpeg => 0x18, ImgKind.Png => 0x19, _ => region[0] };
            if (nt != region[0]) { region[0] = nt; codecNote = $"; tag -> {nt:X2}"; }
        }
        var so = new SwapOut
        {
            Off = slot.BlobOff,
            Slot = slot,
            OutKind = useKind,
            PadTotal = pad,
            M = 0,
            Encodes = 0,
            GapFallback = false,
            Data = region,
        };
        so.Note = $"{fitNote}; pad {pad:N0} B; rec pinned to {region.Length:N0} B (hdr {hdr} B verbatim{codecNote})";
        VerifyImageOpens(region, hdr, budget, slot.Idx, "gallery image");
        progress?.Invoke($"done: {so.Note}");
        // Commit: update the shared blob in place so later gallery swaps and previews see
        // the new bytes (Rebuild re-applies the same regions idempotently).
        Array.Copy(region, 0, slot.Content, slot.BlobOff, region.Length);
        return so;
    }

    // Fallback variant picker - runs ONLY when the as-is image failed Phase A (over the byte
    // budget, or every pad seed 1..60 missed the stream floor). Order:
    //   1. same-format lossless rescue: a PNG input is re-encoded losslessly (PngEncode -
    //      GDI+ plus manual filter/deflate variants, alpha kept) so PNG slots stay PNG;
    //      each candidate is acceptance-tested exactly like the as-is path (byte budget, and
    //      the stream floor at seed 7 when the model has one).
    //   2. the JPEG quality ladder (JpegSweep): same-format for JPEG inputs, and the
    //      cross-format conversion for everything else - gated by allowJpegConvert, or run
    //      ungated when the slot's own format IS JPEG (then converting preserves format).
    //   3. otherwise ImageSwapInfeasibleException -> batch callers SKIP the pair (the slot
    //      keeps its factory image); --allowjpeg re-opens the conversion.
    // hasFloor=false models (container/gallery: the item/record pins the data length, not a
    // stream) skip the stream check entirely - byte-fit only.
    static (byte[] Img, ImgKind Kind, string Note) FallbackVariant(Slot slot, byte[] img, ImgKind ikind,
        int budget, int target, bool hasFloor, Func<byte[], int> streamLenOf,
        Func<byte[], ImgKind, byte[], byte[]> build, bool allowJpegConvert, Action<string>? progress)
    {
        if (ikind == ImgKind.Png)
        {
            int n = 0;
            foreach (var cand in PngEncode.Candidates(img))
            {
                n++;
                progress?.Invoke($"sweep: PNG re-encode #{n} -> {cand.Length:N0} B (budget {budget:N0})");
                if (cand.Length > budget) continue;
                if (hasFloor)
                {
                    int pad = budget - cand.Length;
                    if (streamLenOf(build(cand, ImgKind.Png, MakePad(pad, 0, 7))) > target) continue;
                }
                return (cand, ImgKind.Png, $"PNG re-encode #{n} ({cand.Length:N0} B)");
            }
            progress?.Invoke("sweep: no lossless PNG re-encode fits - falling back");
        }
        if (ikind == ImgKind.Jpeg || allowJpegConvert || slot.Kind == ImgKind.Jpeg)
            return JpegSweep(slot, img, ikind, budget, target, hasFloor, streamLenOf, build, progress);
        throw new ImageSwapInfeasibleException(
            $"slot {slot.Idx}: {ikind} image ({img.Length:N0} B) cannot be placed losslessly - " +
            $"budget {budget:N0} B{(hasFloor ? $", stream floor {target:N0} B" : "")} unreachable and the slot format is " +
            $"{slot.KindName} (JPEG conversion off); pass --allowjpeg to convert to JPEG anyway");
    }

    // JPEG quality ladder: first candidate that fits the byte budget AND (hasFloor) clears
    // the stream floor. hasFloor=false (byte-fit-only models): first quality <= budget wins.
    // `build` assembles the candidate content (section: BuildContent; store: whole-store rebuild).
    static (byte[] Img, ImgKind Kind, string Note) JpegSweep(Slot slot, byte[] img, ImgKind ikind, int budget, int target,
        bool hasFloor, Func<byte[], int> streamLenOf, Func<byte[], ImgKind, byte[], byte[]> build, Action<string>? progress)
    {
        using var ms0 = new MemoryStream(img);
        using var gimg = Image.FromStream(ms0);
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        string conv = ikind == ImgKind.Jpeg ? "" : $" (converted {ikind})";
        // Failure diagnostics: the two failure modes need different advice. (a) No quality
        // fits the byte budget at all - the image can never reach the record size. (b) Some
        // qualities fit the budget but the re-encoded stream busts the pin - carry the best
        // overshoot so the caller sees how far off it was.
        int bestQ = -1, bestLen = int.MaxValue;
        int fitCount = 0, overBest = int.MaxValue, overBestQ = -1, overBestLen = 0;
        foreach (int q in QualityLadder)
        {
            using var ms = new MemoryStream();
            using (var ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)q);
                gimg.Save(ms, codec, ep);
            }
            byte[] cand = ms.ToArray();
            progress?.Invoke($"sweep: JPEG q={q} -> {cand.Length:N0} B (budget {budget:N0}){conv}");
            if (cand.Length < bestLen) { bestLen = cand.Length; bestQ = q; }
            if (cand.Length > budget) continue;
            if (!hasFloor)
                return (cand, ImgKind.Jpeg, $"JPEG q={q} ({cand.Length:N0} B){conv}");
            fitCount++;
            int pad = budget - cand.Length;
            int sl = streamLenOf(build(cand, ImgKind.Jpeg, MakePad(pad, 0, 7)));
            if (sl <= target)
                return (cand, ImgKind.Jpeg, $"JPEG q={q} ({cand.Length:N0} B){conv}");
            if (sl - target < overBest) { overBest = sl - target; overBestQ = q; overBestLen = cand.Length; }
        }
        if (!hasFloor)
            throw new ImageSwapInfeasibleException(
                $"slot {slot.Idx}: image too large - no JPEG quality (down to q=1{conv}) fits budget {budget:N0} B " +
                $"(smallest q={bestQ} is {bestLen:N0} B, {bestLen - budget:N0} B over)");
        if (fitCount == 0)
            throw new ImageSwapInfeasibleException(
                $"slot {slot.Idx}: image never fits budget {budget:N0} B - smallest JPEG q={bestQ}{conv} is " +
                $"{bestLen:N0} B ({bestLen - budget:N0} B over); the stream floor {target:N0} B is unreachable at any quality");
        throw new ImageSwapInfeasibleException(
            $"slot {slot.Idx}: image fits budget {budget:N0} B but no quality clears the stream floor {target:N0} B - " +
            $"best of {fitCount} fitting qualities is +{overBest:N0} B over (q={overBestQ}, {overBestLen:N0} B); use a smaller image");
    }

    // ================= padding construction =================

    // Pad bytes: (pad-M) binary-alphabet bytes then M full-entropy dither bytes, one rng stream.
    static byte[] MakePad(int pad, int m, int seed)
    {
        var rng = new Random(seed);
        var b = new byte[pad];
        for (int i = 0; i < pad - m; i++) b[i] = (byte)rng.Next(2);
        for (int i = pad - m; i < pad; i++) b[i] = (byte)rng.Next(256);
        return b;
    }

    static byte[] BuildContent(Slot slot, byte[] img, ImgKind ikind, byte[] padBytes)
    {
        var content = new byte[slot.ContentLen];
        Array.Copy(slot.Content, 0, content, 0, 4); // wrapper [le24 len][type byte] verbatim (len pinned == original)
        PlaceImage(img, ikind, padBytes, content, 4, slot.ContentLen - 4);
        return content;
    }

    // Place img + pad into buf starting at pos, filling exactly budget bytes; returns the
    // end pos. JPEG = COM segments before the final EOI; PNG = private ancillary chunk
    // "bfP0" before IEND; anything else = trailing bytes. (Extracted from BuildContent so
    // store/container surgery can place into their own buffers at their own offsets.)
    static bool sFactoryFailNoted;

    static int PlaceImage(byte[] img, ImgKind ikind, byte[] padBytes, byte[] buf, int pos, int budget)
    {
        int pad = padBytes.Length;
        int start = pos;
        if ((long)img.Length + pad != budget)
            throw new InvalidOperationException($"internal: image {img.Length:N0} + pad {pad:N0} != budget {budget:N0}");
        bool structural = false;
        if (ikind == ImgKind.Jpeg && pad > 0)
        {
            int eoi = LastEoi(img, 0, img.Length);
            var parts = eoi >= 0 ? ComParts(pad) : null;
            if (eoi >= 0 && parts != null)
            {
                Array.Copy(img, 0, buf, pos, eoi); pos += eoi;
                int consumed = 0;
                foreach (int t in parts) // t = wire total: FF FE len16(=t-2) payload(=t-4)
                {
                    buf[pos++] = 0xFF; buf[pos++] = 0xFE;
                    buf[pos++] = (byte)(((t - 2) >> 8) & 0xFF); buf[pos++] = (byte)((t - 2) & 0xFF);
                    Array.Copy(padBytes, consumed, buf, pos, t - 4);
                    consumed += t - 4; pos += t - 4;
                }
                buf[pos++] = 0xFF; buf[pos++] = 0xD9;
                structural = true;
            }
        }
        else if (ikind == ImgKind.Png && pad > 0)
        {
            // Factory-grammar mode (PngFactory): re-emit the user PNG as the minimal chunk
            // sequence factory records use (IHDR [+sRGB/PLTE/tRNS] + IDAT<=8192 + IEND) at
            // EXACTLY budget bytes - the shortfall is absorbed inside the zlib stream as an
            // appended stored-block pad (deflate bit surgery), so no gAMA/pHYs/bfP0 or
            // unknown chunks reach the firmware decoder (X670E black-skin fix). The surgery
            // pad consumes padBytes[0..N], keeping the pad-tuning loops functional. Any
            // infeasibility -> null -> the bfP0 path below (byte-identical to the old behavior).
            byte[]? fac = PngFactory.TryMake(img, budget, padBytes);
            if (fac != null)
            {
                Array.Copy(fac, 0, buf, pos, budget); pos += budget;
                structural = true;
            }
            else
            {
                if (!sFactoryFailNoted) { sFactoryFailNoted = true; Console.Error.WriteLine($"[pngfactory] bfP0 fallback: {PngFactory.LastFail}"); }
                int iend = LastIend(img, 0, img.Length);
                if (iend >= 0 && pad >= 12)
                {
                    int dataLen = pad - 12;
                    Array.Copy(img, 0, buf, pos, iend); pos += iend;
                    buf[pos++] = (byte)((dataLen >> 24) & 0xFF); buf[pos++] = (byte)((dataLen >> 16) & 0xFF);
                    buf[pos++] = (byte)((dataLen >> 8) & 0xFF); buf[pos++] = (byte)(dataLen & 0xFF);
                    buf[pos++] = (byte)'b'; buf[pos++] = (byte)'f'; buf[pos++] = (byte)'P'; buf[pos++] = (byte)'0';
                    int typeAt = pos - 4;
                    Array.Copy(padBytes, 0, buf, pos, dataLen); pos += dataLen;
                    uint crc = Crc32(buf, typeAt, dataLen + 4);
                    buf[pos++] = (byte)((crc >> 24) & 0xFF); buf[pos++] = (byte)((crc >> 16) & 0xFF);
                    buf[pos++] = (byte)((crc >> 8) & 0xFF); buf[pos++] = (byte)(crc & 0xFF);
                    Array.Copy(img, iend, buf, pos, img.Length - iend); pos += img.Length - iend;
                    structural = true;
                }
            }
        }
        if (!structural)
        {
            Array.Copy(img, 0, buf, pos, img.Length); pos += img.Length;
            if (pad > 0) { Array.Copy(padBytes, 0, buf, pos, pad); pos += pad; }
        }
        if (pos != start + budget)
            throw new InvalidOperationException($"internal: placement ended at {pos} != {start + budget}");
        return pos;
    }

    static void VerifyImageOpens(byte[] d, int off, int len, int slotIdx, string what)
    {
        try
        {
            using var ims = new MemoryStream(d, off, len);
            using var gi = Image.FromStream(ims);
            if (gi.Width <= 0 || gi.Height <= 0) throw new Exception("zero size");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"slot {slotIdx}: {what} fails to open ({ex.Message}) - padding broke the container");
        }
    }

    // Split pad into COM segment totals, each within [4, 65535]; null when impossible (pad 1..3).
    static List<int>? ComParts(int pad)
    {
        if (pad == 0) return new List<int>();
        if (pad < 4) return null;
        var parts = new List<int>();
        int rem = pad;
        while (rem > 0)
        {
            int t = Math.Min(rem, 65535);
            int left = rem - t;
            if (left > 0 && left < 4) t -= (4 - left);
            parts.Add(t);
            rem -= t;
        }
        return parts;
    }

    static int LastEoi(byte[] d, int off, int len)
    {
        for (int i = off + len - 2; i >= off; i--)
            if (d[i] == 0xFF && d[i + 1] == 0xD9) return i;
        return -1;
    }

    static int LastIend(byte[] d, int off, int len)
    {
        for (int i = off + len - 8; i >= off + 4; i--)
            if (d[i] == (byte)'I' && d[i + 1] == (byte)'E' && d[i + 2] == (byte)'N' && d[i + 3] == (byte)'D'
                && d[i - 4] == 0 && d[i - 3] == 0 && d[i - 2] == 0 && d[i - 1] == 0)
                return i - 4;
        return -1;
    }

    // ================= CRC32 (PNG/zlib) =================

    static readonly uint[] CrcTable = BuildCrcTable();
    static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint v = i;
            for (int k = 0; k < 8; k++) v = (v & 1) != 0 ? 0xEDB88320u ^ (v >> 1) : v >> 1;
            t[i] = v;
        }
        return t;
    }
    internal static uint Crc32(byte[] d, int off, int len)
    {
        uint c = 0xFFFFFFFFu;
        for (int i = off; i < off + len; i++) c = CrcTable[(c ^ d[i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}