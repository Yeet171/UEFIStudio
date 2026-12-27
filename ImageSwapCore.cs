// Image-slot scanner and swap engine.
// Scan(decoded) finds slots in these models:
//   Section: nested LZMA section holding [le24 len][wrapper byte][image].
//   StoreRecord: ASUS packed store or MSI "$MsI$" bank, one LZMA section with many image records. A
//   swap re-encodes the whole section.
//   PinnedRec: the same store and bank records directly in raw blob space. The image length is pinned.
//   ContainerItem: ASUS "AA 02 00" item chain in raw blob space. The item's data region is pinned.
//   RawRecord: Gigabyte driver-bank PE .rsrc records [u8 0x18/0x19][u32 LE len][image]. A swap splices
//   the 0x10 section with its PE fields patched; identical twins are swapped too.
//   FreeformRec: Gigabyte [u24 size][0x02][LZMA GUID] record holding [le24][u8][opt
//   GUID][image][trailer]. Spliced whole.
//   GalleryRec: AMI splash gallery in raw blob space. The image length is pinned, so size fields stay
//   valid:
//     G-A: [cc 00][u8 idx][u8 codec 02 DIB/04 JPEG/07 PNG][u32 LE size][image]
//     G-B: [u8 18 JPEG/19 PNG][u32 LE len][image]
//     G-C: [le24 B][u8 0x19][image], B = 4 + image length
// Swap for Section slots keeps the original content length:
//   1. Smaller images are padded: JPEG COM segments, PNG via PngFactory (else a bfP0 chunk or trailing
//   bytes), others trailing bytes.
//   2. If it does not fit, try lossless PNG re-encodes, then the JPEG quality ladder. Converting other
//   formats needs allowJpegConvert.
//   3. Tune the pad's entropy (bisect, seed sweep, hill-climb) until the LZMA stream is EXACTLY the
//   original length, so no blob offset moves.

namespace BiosEditor;

using System.Drawing;
using System.Drawing.Imaging;

/// <summary>No variant of the image fits the slot. The CLI skips the pair; other exceptions stay
/// fatal.</summary>
public sealed class ImageSwapInfeasibleException : InvalidOperationException
{
    public ImageSwapInfeasibleException(string message) : base(message) { }
}

static class ImageSwap
{
    public enum ImgKind : byte { Jpeg = 0, Png = 1, Gif = 2, Bmp = 3, Dib = 4, Raw = 9 }

    // How a slot's image is embedded; see the file header.
    public enum SlotModel : byte { Section = 0, StoreRecord = 1, ContainerItem = 2, RawRecord = 3, FreeformRec = 4, GalleryRec = 5, PinnedRec = 6 }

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
        public bool IsBank;       // StoreRecord / PinnedRec: MSI "$MsI$" bank record instead of an ASUS store record
        // PinnedRec: the same store/bank records lying directly in the decoded blob (no nested LZMA
        // section around them). BlobOff == ImgOff, RecOff = record header.
        // ContainerItem:
        public int ItemOff;       // item header offset inside the blob (data at ItemOff+28)
        // RawRecord / FreeformRec (Gigabyte):
        public byte[]? Blob;      // the pristine decoded blob the slot was scanned from (PrevRegion carving)
        public int SecOff;        // RawRecord: enclosing 0x10 section header offset (splice = SecOff+4)
        public int OwnSec = -1;   // Hub ROM-wide mode (target section had 0 slots): the ROM offset
                                  // of the section this slot was scanned from. -1 = the hub's target
                                  // section; >= 0 = per-section work instead of target-blob patches.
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
            SlotModel.StoreRecord or SlotModel.PinnedRec => IsBank ? "bank" : "store", SlotModel.ContainerItem => "container",
            SlotModel.RawRecord => "raw", SlotModel.FreeformRec => "freeform",
            SlotModel.GalleryRec => "gallery", _ => "section",
        };
        public string StreamDisplay => Model is SlotModel.ContainerItem or SlotModel.RawRecord or SlotModel.GalleryRec or SlotModel.PinnedRec ? "—" : StreamLen.ToString("N0");

        public string KindName => Kind switch
        {
            ImgKind.Jpeg => "JPEG", ImgKind.Png => "PNG", ImgKind.Gif => "GIF",
            ImgKind.Bmp => "BMP", ImgKind.Dib => "DIB", _ => "RAW",
        };
        public string Desc => Model switch
        {
            SlotModel.StoreRecord => $"{ModelName} slot {Idx}: rec 0x{RecOff:X} id {ImgId} {KindName} {Width}x{Height} {PngSize:N0} B " +
                $"in {ModelName} content {ContentLen:N0} stream {StreamLen:N0} (sec 0x{BlobOff:X8})",
            SlotModel.PinnedRec => $"{ModelName} slot {Idx}: rec 0x{RecOff:X8} id {ImgId} {KindName} {Width}x{Height} {ImgLen:N0} B " +
                $"@0x{BlobOff:X8} (record header kept, image pinned)",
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

        /// <summary>The slot's image trimmed to its natural end. DIB records get a BMP file header so
        /// GDI+ can open them.</summary>
        public byte[] ImageBytes()
        {
            if (Applied != null) return Applied;
            byte[] img = TrimImageAt(Content, ImgOff, ImgLen);
            return Kind == ImgKind.Dib ? WrapDib(img) : img;
        }

        // Undo state. OrigRegion = the slot's bytes before its first swap (null = never swapped).
        // Applied = the queued image of a freeform slot, whose swap leaves Content alone.
        public byte[]? OrigRegion;
        public byte[]? Applied;

        /// <summary>The part of Content that a swap rewrites.</summary>
        (int Off, int Len) Region => Model switch
        {
            SlotModel.ContainerItem or SlotModel.PinnedRec => (BlobOff, ImgLen),
            SlotModel.GalleryRec => (BlobOff, HdrSize + ImgLen),
            _ => (ImgOff, ImgLen),
        };

        public void SavePristine()
        {
            var (o, n) = Region;
            OrigRegion ??= Content[o..(o + n)];
        }

        public byte[] CopyRegion() { var (o, n) = Region; return Content[o..(o + n)]; }

        public void PutRegion(byte[] b) => Array.Copy(b, 0, Content, Region.Off, b.Length);

        /// <summary>Like ImageBytes, but always the image the ROM came with.</summary>
        public byte[] OriginalImageBytes()
        {
            if (OrigRegion == null) return ImageBytes();
            int h = Model == SlotModel.GalleryRec ? HdrSize : 0;
            byte[] img = TrimImageAt(OrigRegion, h, OrigRegion.Length - h);
            return Kind == ImgKind.Dib ? WrapDib(img) : img;
        }

        /// <summary>Bit depth of a BMP slot's original image.</summary>
        public int BmpBits
        {
            get
            {
                var (d, o) = OrigRegion != null
                    ? (OrigRegion, Model == SlotModel.GalleryRec ? HdrSize : 0) : (Content, ImgOff);
                return d[o + 28] | d[o + 29] << 8;
            }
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
                // ASUS packed image stores and MSI "$MsI$" banks: many images in one section.
                AddStoreSlots(slots, FindRecords(content), o, hdr, pay, (int)secEnd, props, dic, content);
                continue;
            }
            if (clen != content.Length)
            {
                // Gigabyte freeform wrapper: [le24][u8 0x19][image][trailer <= 64 B].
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
        AddPinnedSlots(slots, d);
        ScanGallery(slots, d);
        GroupTwins(slots);
        for (int i = 0; i < slots.Count; i++) slots[i].Idx = i;
        return slots;
    }

    // ---- Gigabyte freeform wrapper: [le24][u8][opt GUID, u8 0x18 only][image][trailer <= 64 B] ----
    // le24 must equal the image's natural end (+-8). Null when malformed.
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

    // Probe a --sec section whose content IS a wrapper record (Gigabyte logo file, or a standalone
    // type-0x01 logo section). Scan cannot see these because the section header is outside the
    // content. The slot is flagged IsTargetContent: its length may change.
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

    // ---- ASUS packed image store ----
    // [le24 len][u8 type], master header [4:36], then records from 36, each 4-byte aligned:
    // [u32 size][u32 0x20][u16 ffff][u16 000a][u16 ffff][u16 imgId @0xE][u32 0][u32 0x04090030][u64
    // 0][image @+32]. Images are PNG with a few JPEG/BMP. The walk must end at the store end.
    sealed class StoreRec { public int Off, Size, Id, ImgOff; public ImgKind Kind; public bool Bank; }

    // Walk a store at `b` of length `len`; record offsets are relative to `c`.
    static List<StoreRec>? WalkStore(byte[] c, int b, int len)
    {
        if (len < 68 || (long)b + len > c.Length) return null;
        for (int i = 4; i < 8; i++) if (c[b + i] != 0) return null;
        if (Le32u(c, b + 8) != 0x20) return null;
        if (c[b + 12] != 0xFF || c[b + 13] != 0xFF || c[b + 14] != 0 || c[b + 15] != 0) return null;
        if (c[b + 16] != 0xFF || c[b + 17] != 0xFF || c[b + 18] != 0 || c[b + 19] != 0) return null;
        for (int i = 20; i < 36; i++) if (c[b + i] != 0) return null;
        var recs = new List<StoreRec>();
        int o = 36;
        while (o + 40 <= len)
        {
            if (Le32u(c, b + o + 4) != 0x20) return null;
            long sz = Le32u(c, b + o);
            if (sz < 8 || o + 32 + sz > len) return null;
            // A record in another format gets no slot, but must not hide the rest of the store.
            ImgKind k = PinnedKind(c, b + o + 32, (int)sz);
            if (k != ImgKind.Raw)
                recs.Add(new StoreRec { Off = b + o, Size = (int)sz, Id = c[b + o + 14] | (c[b + o + 15] << 8), ImgOff = b + o + 32, Kind = k });
            o = (int)((o + 32 + sz + 3) & ~3L);
        }
        return recs.Count >= 16 && o >= len && o <= len + 3 ? recs : null;
    }

    // ---- MSI image bank ----
    // ["$MsI$"][u16 count] then count records, unaligned: [u16 id][u32 size][image].
    static readonly byte[] MsiMagic = "$MsI$"u8.ToArray();

    static List<StoreRec>? WalkMsiBank(byte[] c, int b)
    {
        int count = c[b + 5] | (c[b + 6] << 8);
        if (count == 0) return null;
        var recs = new List<StoreRec>();
        long o = b + 7;
        for (int i = 0; i < count; i++)
        {
            if (o + 6 > c.Length) return null;
            int id = c[o] | (c[o + 1] << 8);
            long sz = Le32u(c, (int)o + 2);
            if (o + 6 + sz > c.Length) return null;
            ImgKind k = PinnedKind(c, (int)o + 6, (int)sz);
            if (k != ImgKind.Raw)
                recs.Add(new StoreRec { Off = (int)o, Size = (int)sz, Id = id, ImgOff = (int)o + 6, Kind = k, Bank = true });
            o += 6 + sz;
        }
        return recs.Count > 0 ? recs : null;
    }

    // Kind of the image filling a pinned record; Raw when it is no image or does not end inside.
    static ImgKind PinnedKind(byte[] c, int off, int size)
    {
        if (size < 8) return ImgKind.Raw;
        ImgKind k = DetectKind(c, off);
        bool ok = k switch
        {
            ImgKind.Png => PngChunkWalk(c, off, size) > 0,
            ImgKind.Jpeg => LastEoi(c, off, size) > off,
            ImgKind.Bmp => size >= 26 && Le32u(c, off + 2) <= (uint)size,
            ImgKind.Gif => true,
            _ => false,
        };
        return ok ? k : ImgKind.Raw;
    }

    // Every ASUS store and MSI bank in `c`, in offset order.
    static List<StoreRec> FindRecords(byte[] c)
    {
        var all = new List<StoreRec>();
        int next = 0;
        for (int i = 0; i + 13 <= c.Length; i++)
        {
            if (i < next) { i = next - 1; continue; }
            List<StoreRec>? recs = null;
            if (c[i] == (byte)'$' && c.AsSpan(i, 5).SequenceEqual(MsiMagic)) recs = WalkMsiBank(c, i);
            else if (i + 68 <= c.Length && c[i + 8] == 0x20 && c[i + 12] == 0xFF && c[i + 13] == 0xFF && c[i + 4] == 0)
            {
                recs = WalkStore(c, i, c[i] | (c[i + 1] << 8) | (c[i + 2] << 16));
                if (recs == null && i == 0) recs = WalkStore(c, 0, c.Length);
            }
            if (recs == null) continue;
            all.AddRange(recs);
            next = recs[^1].ImgOff + recs[^1].Size;
        }
        return all;
    }

    // Stores and banks lying directly in the decoded blob: only the image bytes are patched.
    static void AddPinnedSlots(List<Slot> slots, byte[] d)
    {
        foreach (var r in FindRecords(d))
        {
            (int w, int h) = Dims(r.Kind, d, r.ImgOff);
            slots.Add(new Slot
            {
                Model = SlotModel.PinnedRec, IsBank = r.Bank,
                BlobOff = r.ImgOff, RecOff = r.Off, ImgId = r.Id,
                Kind = r.Kind, Width = w, Height = h,
                Content = d,               // the blob itself: ContSwap commits into it in place
                ImgOff = r.ImgOff, ImgLen = r.Size,
            });
        }
    }

    static void AddStoreSlots(List<Slot> slots, List<StoreRec> recs, int secOff, int hdr, int pay, int secEnd,
        byte props, uint dic, byte[] content)
    {
        foreach (var r in recs)
        {
            (int w, int h) = Dims(r.Kind, content, r.ImgOff);
            slots.Add(new Slot
            {
                Model = SlotModel.StoreRecord, IsBank = r.Bank,
                BlobOff = secOff, HdrSize = hdr, PayOff = pay, SecEnd = secEnd,
                Props = props, Dict = dic,
                Lc = props % 9, Lp = (props / 9) % 5, Pb = props / 45,
                ContentLen = content.Length, StreamLen = secEnd - pay - 13, FramedLen = secEnd - pay,
                Kind = r.Kind, Width = w, Height = h,
                Content = content,               // shared parent content: StoreSwap mutates it in place
                ImgOff = r.ImgOff, ImgLen = r.Size,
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

    // ---- ASUS item chain: [17 B opaque][AA 02 00][u24 tot @20][F8][u32 wrapper @24: le24 == tot-24,
    // type 18/19][data @28] ----
    // Next item = align8(o + tot).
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

    // ---- AMI gallery records (grammars in the file header) ----
    // Each record is checked by its exact end marker. Ranges already claimed by another model are
    // skipped, because the grammars overlap; among gallery candidates the first start wins.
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
                case SlotModel.PinnedRec: claimed.Add((s.RecOff, s.ImgOff + s.ImgLen)); break;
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
            // G-C: [le24 B][u8 tag][image], end == i + B. Cannot also match G-B at the same i, whose
            // length would exceed the 16 MB cap.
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

    // The end marker must sit exactly at imgOff+imgLen: JPEG EOI, PNG IEND+CRC, GIF ';', or BMP bfSize
    // == imgLen.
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

    // G-A DIB data: [22 B opaque][BITMAPINFOHEADER][pixels + optional AND mask]. There is no magic, so
    // this header check is the verification.
    static bool GalDibOk(byte[] d, int off, int imgLen)
    {
        if (imgLen < 34 || off + 34 > d.Length) return false;
        int biSize = d[off + 22] | (d[off + 23] << 8) | (d[off + 24] << 16) | (d[off + 25] << 24);
        if (biSize is not (12 or 40 or 52 or 56 or 64 or 108 or 124)) return false;
        int w = d[off + 26] | (d[off + 27] << 8) | (d[off + 28] << 16) | (d[off + 29] << 24);
        int h = Math.Abs(d[off + 30] | (d[off + 31] << 8) | (d[off + 32] << 16) | (d[off + 33] << 24));
        return w >= 1 && w <= 8192 && h >= 1 && h <= 8192;
    }

    // Add a BMP file header to a DIB record so GDI+ can open it. biHeight is reduced to the rows
    // present, because records store twice the height (icon + mask).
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

    // ---- Gigabyte driver banks: PE32+ section of typ-0x07 driver files, whose .rsrc leaf holds [u8
    // 0x18/0x19][u32 LE len][image] records ----
    // The PE fields, leaf header and record chain are all validated; any mismatch gives no slots. PE32
    // (0x10B) banks are skipped.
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
            // The data-entry RVA points AT the leaf header; records start at leafHdr+0x20.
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
                // Leaf rejected after its records were added: drop them too, or their LeafIdx points
                // at the wrong leaf.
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

    // Group byte-identical images; a swap is applied to every copy.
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
                    // [22 B opaque][BITMAPINFOHEADER]: width at info+4, height at info+8.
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
        // Splice model: when set, the caller makes a SpliceEvent at Off replacing PrevRegion with
        // NewContent; RomWriter fixes the enclosing sizes.
        public byte[]? PrevRegion;
        public byte[] NewContent = Array.Empty<byte>(); // splice replacement; IsTargetContent: the ENTIRE new section content
        public List<SwapOut> Extras = new();            // twin-file swap-outs from the same swap (same logical image)
    }

    static readonly int[] QualityLadder = { 95, 90, 85, 80, 75, 70, 65, 60, 55, 50, 45, 40, 35, 30, 25, 20, 15, 12, 10, 8, 6, 5, 4, 3, 2, 1 };

    static int _swapSeq;

    // allowJpegConvert: allow converting to JPEG when nothing lossless fits. GUI default true; the CLI
    // passes false unless --allowjpeg.
    public static SwapOut Swap(Slot slot, byte[] img, Action<string>? progress = null, bool allowJpegConvert = true)
    {
        slot.SavePristine();
        foreach (var t in slot.TwinSlots) t.SavePristine();
        if (slot.Model is SlotModel.StoreRecord or SlotModel.PinnedRec) img = KeepFormat(slot, img, progress);
        var so = slot.Model switch
        {
            SlotModel.StoreRecord => StoreSwap(slot, img, allowJpegConvert, progress),
            SlotModel.ContainerItem or SlotModel.PinnedRec => ContSwap(slot, img, allowJpegConvert, progress),
            SlotModel.RawRecord => RawSwap(slot, img, progress),
            SlotModel.FreeformRec => FreeformSwap(slot, img, progress),
            SlotModel.GalleryRec => GallerySwap(slot, img, allowJpegConvert, progress),
            _ => SectionSwap(slot, img, allowJpegConvert, progress),
        };
        if (slot.Model == SlotModel.FreeformRec)
        {
            slot.Applied = img;
            foreach (var t in slot.TwinSlots) t.Applied = img;
        }
        so.Seq = Interlocked.Increment(ref _swapSeq);
        return so;
    }

    /// <summary>Put a swapped slot's original image back. Drop = payload offsets that no longer need
    /// writing; Put = payloads that replace the queued one, because the same store or bank still
    /// carries swaps of <paramref name="others"/>.</summary>
    public static (List<int> Drop, List<SwapOut> Put) Undo(Slot slot, IReadOnlyCollection<Slot> others)
    {
        var drop = new List<int>();
        var put = new List<SwapOut>();
        if (slot.OrigRegion == null) return (drop, put);
        switch (slot.Model)
        {
            case SlotModel.StoreRecord:
            {
                byte[] swapped = slot.CopyRegion();
                slot.PutRegion(slot.OrigRegion);
                if (!others.Any(o => ReferenceEquals(o.Content, slot.Content))) { drop.Add(slot.PayOff); break; }
                byte[] Enc(bool mark) => Lzma7zEnc.Encode(slot.Content, 0, slot.Content.Length, slot.Lc, slot.Lp, slot.Pb,
                    slot.Dict, writeEndMark: mark, numThreads: Lzma7zEnc.MtThreads);
                byte[] framed = Enc(true);
                if (framed.Length > slot.FramedLen) framed = Enc(false);
                if (framed.Length > slot.FramedLen)
                {
                    slot.PutRegion(swapped);
                    throw new ImageSwapInfeasibleException(
                        $"the original image no longer fits next to the other swaps in this {slot.ModelName} " +
                        $"({framed.Length - slot.FramedLen:N0} B over) - clear one of those first");
                }
                var data = new byte[slot.FramedLen];
                Array.Fill(data, (byte)0xFF);
                framed.CopyTo(data, 0);
                var dec = LzmaDecoder.TryDecode(data, 0, data.Length);
                if (dec == null || !dec.AsSpan().SequenceEqual(slot.Content))
                {
                    slot.PutRegion(swapped);
                    throw new InvalidOperationException($"slot {slot.Idx}: internal - {slot.ModelName} re-decode != content");
                }
                put.Add(new SwapOut { Off = slot.PayOff, Slot = slot, OutKind = slot.Kind, Data = data,
                    GapFallback = framed.Length < slot.FramedLen, Seq = Interlocked.Increment(ref _swapSeq) });
                break;
            }
            case SlotModel.RawRecord:
            {
                // Banks whose other records are still swapped keep a splice, with this one restored.
                var last = new Dictionary<PeFile, SwapOut>();
                foreach (var inst in slot.TwinSlots.Prepend(slot))
                    last[inst.Raw!] = RawApply(inst, inst.OrigRegion!).Item1;
                foreach (var (file, so) in last)
                {
                    so.Seq = Interlocked.Increment(ref _swapSeq);
                    if (others.SelectMany(o => o.TwinSlots.Prepend(o)).Any(o => ReferenceEquals(o.Raw, file))) put.Add(so);
                    else drop.Add(so.Off);
                }
                break;
            }
            case SlotModel.FreeformRec:
                foreach (var inst in slot.TwinSlots.Prepend(slot))
                {
                    inst.Applied = null;
                    drop.Add(inst.IsTargetContent ? inst.BlobOff : inst.BlobOff + 4);
                }
                break;
            default:
                slot.PutRegion(slot.OrigRegion);
                drop.Add(slot.Model == SlotModel.Section ? slot.PayOff : slot.BlobOff);
                break;
        }
        return (drop, put);
    }

    /// <summary>True when Swap converts an image of this kind to the slot's own format first.</summary>
    public static bool ConvertsToSlotFormat(Slot slot, ImgKind kind) =>
        slot.Model is SlotModel.StoreRecord or SlotModel.PinnedRec
        && kind != slot.Kind && kind != ImgKind.Raw
        && !(slot.Kind == ImgKind.Png && !slot.IsBank)
        && slot.Kind is (ImgKind.Jpeg or ImgKind.Png or ImgKind.Bmp);

    public static byte[] EncodeBmp(Image src, int bits)
    {
        using var bmp = new Bitmap(src.Width, src.Height, bits == 32 ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp)) g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Bmp);
        return ms.ToArray();
    }

    // Store and bank records carry no format field, and a board's bank may hold only JPEG and BMP, so
    // its firmware may not decode anything else. Convert the image to the slot's own format first;
    // ASUS PNG slots keep taking any format, as before.
    static byte[] KeepFormat(Slot slot, byte[] img, Action<string>? progress)
    {
        ImgKind ikind = DetectKind(img, 0);
        if (!ConvertsToSlotFormat(slot, ikind)) return img;
        using var ms0 = new MemoryStream(img);
        using var src = Image.FromStream(ms0);
        byte[] res;
        if (slot.Kind == ImgKind.Bmp) res = EncodeBmp(src, slot.BmpBits);
        else
        {
            using var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
            res = slot.Kind == ImgKind.Jpeg
                ? ColorRecolorPanel.EncodeJpeg(bmp, 100)   // too big -> the quality ladder
                : ColorRecolorPanel.EncodePng(bmp);
        }
        progress?.Invoke($"converted {ikind} to {slot.Kind}, the slot's format ({res.Length:N0} B)");
        return res;
    }

    // ---- Gigabyte raw-record swap: edit the record in the bank's LIVE content, patch the PE fields,
    // and emit one splice per file (plus twins). CheckSum stays 0, as from the factory ----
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
        // 4b. Re-round the .rsrc raw area so the content changes by deltaR, not deltaRec:
        // SizeOfHeaders + raw sizes must equal the content length.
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
        // 5b. Re-point EVERY record slot at the live content: P.Cur may have been replaced in 4b, and
        // ImgOff/ImgLen must be relative to it, or the next preview reads out of range.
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

    // ---- Freeform swap: adjust le24, keep u8/GUID/trailer, re-encode the whole record ----
    // Smaller images are padded to the original length; larger ones grow, and RomWriter reports
    // overflow. Twins are swapped too.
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
        // Commit, so the previews show the new image as they do for the other models.
        Array.Copy(finalContent, 0, slot.Content, 0, finalContent.Length);
        return so;
    }

    // ---- ASUS store / MSI bank swap: place the image in the SHARED content and re-encode the section; a shorter
    // stream is followed by an FF gap to the old end ----
    static SwapOut StoreSwap(Slot slot, byte[] img, bool allowJpegConvert, Action<string>? progress = null)
    {
        // A lossless image often misses the pinned stream by a few bytes; the stronger search finds
        // them, so try it before giving up or converting to JPEG.
        ImageSwapInfeasibleException first;
        try { return StoreSwap(slot, img, false, false, progress); }
        catch (ImageSwapInfeasibleException ex) { first = ex; }
        if (img.Length <= slot.PngSize || DetectKind(img, 0) == ImgKind.Png)
        {
            progress?.Invoke("stream over its fixed length - retrying with the strongest compression…");
            try { return StoreSwap(slot, img, false, true, progress); }
            catch (ImageSwapInfeasibleException) { }
        }
        if (allowJpegConvert) return StoreSwap(slot, img, true, false, progress);
        throw first;
    }

    static SwapOut StoreSwap(Slot slot, byte[] img, bool allowJpegConvert, bool strongest, Action<string>? progress)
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
            return strongest
                ? Lzma7zEnc.EncodeSmallest(content, slot.Lc, slot.Lp, slot.Pb, slot.Dict, mark)
                : Lzma7zEnc.Encode(content, 0, content.Length, slot.Lc, slot.Lp, slot.Pb, slot.Dict, writeEndMark: mark, numThreads: Lzma7zEnc.MtThreads);
        }
        int EncLen(byte[] content, bool mark) => Enc(content, mark).Length - 13;
        // Build the full store content with the replacement placed at this record's image offset.
        byte[] Build(byte[] imgUse, ImgKind useKind, byte[] pad)
        {
            var content = (byte[])slot.Content.Clone();
            PlaceImage(imgUse, useKind, pad, content, slot.ImgOff, budget);
            if (useKind == ImgKind.Bmp) WriteLe32(content, slot.ImgOff + 2, budget);   // bfSize must equal the record size
            return content;
        }

        // ---- Phase A: byte budget and minimum stream length; over budget -> seeds 1..6 -> JPEG
        // ladder ----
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

        // ---- Phase B: framing. Marked stream + FF gap first, then unmarked (saves about 1-6 B), else
        // fail with both deltas ----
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
        VerifyImageOpens(finalContent, slot.ImgOff, slot.ImgLen, slot.Idx, $"{slot.ModelName} image");
        progress?.Invoke($"done: {encodes} encodes - {so.Note}");

        // Commit into the SHARED content so later store swaps build on it; the last patch per Off then
        // carries them all.
        Array.Copy(finalContent, 0, slot.Content, 0, finalContent.Length);
        return so;
    }

    // ---- ASUS container swap, and store/bank records directly in the blob: record header kept verbatim, data region pinned to its original length
    // ----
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
        if (slot.Model == SlotModel.PinnedRec && useKind == ImgKind.Bmp) WriteLe32(data, 2, budget);   // bfSize must equal the record size
        var so = new SwapOut
        {
            Off = slot.BlobOff,   // == the data offset (container: ItemOff+28)
            Slot = slot,
            OutKind = useKind,
            PadTotal = pad,
            M = 0,
            Encodes = 0,
            GapFallback = false,
            Data = data,
        };
        so.Note = $"{fitNote}; pad {pad:N0} B; data pinned to {budget:N0} B " +
            (slot.Model == SlotModel.PinnedRec ? $"({slot.ModelName} record header kept)"
                : "(item header verbatim; 17 B prefix preserved - hash unverified)");
        VerifyImageOpens(data, 0, data.Length, slot.Idx, $"{slot.ModelName} image");
        progress?.Invoke($"done: {so.Note}");
        // Commit: update the shared blob in place so later container swaps and previews
        // see the new bytes (Rebuild re-applies the same region idempotently).
        Array.Copy(data, 0, slot.Content, slot.BlobOff, budget);
        return so;
    }

    // ---- Gallery swap: record header and image length pinned ----
    // The codec/tag byte is updated for G-A and G-B; G-C's stays 0x19. DIB slots only have their
    // pixels replaced.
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
            // DIB: keep the whole header verbatim (its height counts icon + mask rows) and replace
            // only the pixels, keeping the tail. Width is pinned; height may vary within the pixel
            // budget.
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
            // The info header is at 14, right after the BMP file header; offBits points at the pixels,
            // not at the info header.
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
            // BMP gallery records need bfSize == imgLen, so claim the whole pinned area; readers
            // ignore the pad.
            region[hdr + 2] = (byte)(budget & 0xFF);
            region[hdr + 3] = (byte)((budget >> 8) & 0xFF);
            region[hdr + 4] = (byte)((budget >> 16) & 0xFF);
            region[hdr + 5] = (byte)((budget >> 24) & 0xFF);
            codecNote += "; bfSize -> pinned area";
        }
        if (hdr == 8)
        {
            // G-A codec byte: 02 DIB, 04 JPEG, 07 PNG. Other formats have no known code, so the byte
            // stays and the note says so.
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

    // Fallbacks when the original image fails Phase A:
    //   1. Lossless PNG re-encodes, checked like the original.
    //   2. The JPEG ladder, if allowJpegConvert or the slot is already JPEG.
    //   3. ImageSwapInfeasibleException.
    // hasFloor=false (container/gallery) checks only the byte budget.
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

    // JPEG quality ladder: the first quality that fits the budget and, with hasFloor, the stream
    // floor. `build` assembles the candidate content.
    static (byte[] Img, ImgKind Kind, string Note) JpegSweep(Slot slot, byte[] img, ImgKind ikind, int budget, int target,
        bool hasFloor, Func<byte[], int> streamLenOf, Func<byte[], ImgKind, byte[], byte[]> build, Action<string>? progress)
    {
        using var ms0 = new MemoryStream(img);
        using var gimg = Image.FromStream(ms0);
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        string conv = ikind == ImgKind.Jpeg ? "" : $" (converted {ikind})";
        // Two failures need different advice: no quality fits the budget, or some fit but the stream
        // is too long (report the best overshoot).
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

    // Place img + pad at pos, filling exactly budget bytes; returns the end. JPEG = COM segments
    // before EOI; PNG = "bfP0" chunk before IEND; others = trailing bytes.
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
            // Prefer PngFactory: factory-style chunks at exactly budget bytes, so no unknown chunks
            // reach the firmware decoder (they caused black images on X670E). Null -> the bfP0 path
            // below.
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

    /// <summary>Structurally valid images in d (PNG, JPEG, GIF, BMP) as [Off, End). Images inside
    /// another image, such as thumbnails, are not listed.</summary>
    public static List<(int Off, int End)> FindImages(byte[] d)
    {
        var found = new List<(int, int)>();
        for (int i = 0; i + 26 <= d.Length; i++)
        {
            int len = -1;
            if (d[i] == 0x89 && DetectKind(d, i) == ImgKind.Png) len = PngChunkWalk(d, i, d.Length - i);
            else if (d[i] == 0xFF && d[i + 1] == 0xD8 && d[i + 2] == 0xFF) len = JpegLen(d, i);
            else if (d[i] == (byte)'G' && DetectKind(d, i) == ImgKind.Gif && d[i + 4] is (byte)'7' or (byte)'9' && d[i + 5] == (byte)'a') len = 13;
            else if (d[i] == (byte)'B' && d[i + 1] == (byte)'M' && Le32u(d, i + 6) == 0)
            {
                uint bf = Le32u(d, i + 2), off = Le32u(d, i + 10), dib = Le32u(d, i + 14);
                if (bf >= 26 && bf <= d.Length - i && off < bf && off >= 14 + dib && dib is 12 or 40 or 52 or 56 or 64 or 108 or 124) len = (int)bf;
            }
            if (len <= 0) continue;
            found.Add((i, i + len));
            i += len - 1;
        }
        return found;
    }

    // JPEG length from its marker chain, or -1 when it is not a complete image.
    static int JpegLen(byte[] d, int off)
    {
        int p = off + 2;
        bool frame = false, scan = false;
        while (p + 4 <= d.Length)
        {
            if (d[p] != 0xFF) return -1;
            byte m = d[p + 1];
            if (m == 0xFF) { p++; continue; }
            if (m == 0xD9) return frame && scan ? p + 2 - off : -1;
            if (m < 0xC0 || m is >= 0xD0 and <= 0xD8) return -1;
            int len = (d[p + 2] << 8) | d[p + 3];
            if (len < 2 || (long)p + 2 + len > d.Length) return -1;
            if (m is >= 0xC0 and <= 0xCF && m is not (0xC4 or 0xC8 or 0xCC)) frame = true;
            p += 2 + len;
            if (m != 0xDA) continue;
            scan = true;
            while (p + 1 < d.Length && !(d[p] == 0xFF && d[p + 1] != 0 && d[p + 1] is not (>= 0xD0 and <= 0xD7))) p++;
        }
        return p + 2 <= d.Length && d[p] == 0xFF && d[p + 1] == 0xD9 && frame && scan ? p + 2 - off : -1;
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