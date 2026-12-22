// Provenance: verbatim port of IFRExtractor-RS 1.6.1 (c) 2018 LongSoft, BSD-2-Clause. See THIRD-PARTY-NOTICES.txt item 4.
// HII string-package scanning (SIBT) — verbatim port of IFRExtractor-RS 1.6.1:
//   uefi_parser.rs hii_string_package_candidate / hii_package / hii_string_package /
//   hii_sibt_blocks + hii_sibt_block + scsu/ucs2 string helpers,
//   main.rs:43-191 string-pass map building.
// Semantics that MUST be preserved (quirks included):
//   * candidate: len = raw & 0x00FFFFFF, STRICT > 0x38; top byte 0x04; le_u32@i+4 == 0x34;
//     i+len <= end; le_u16@i+len-2 == 0x0000.
//   * package Data starts at i+4; the string header consumes 48 bytes (hs 4, sio 4,
//     16x lang words 32, lang count 2, 5-byte language tag, 1 NUL); SIBT data = [i+52, i+len).
//   * sibt block: type byte, then per-arm length; consumption = 1 + len. Arms 0x11/0x12/0x15
//     have short-window bugs in the original (font/count bytes not counted in len) -> their
//     string extraction usually fails and the block contributes nothing.
//   * 0x13 has NO switch arm in the original -> the block parse FAILS and many1 terminates.
//   * many1: a string package needs >= 1 successfully parsed sibt block, else i += 1.
//   * map building: per-block extraction failure skips only that block's insert; the package
//     is still pushed. Map starts {0:""}, index starts at 1, u16 wrapping.
namespace BiosEditor;

internal static class HiiStrings
{
    public static uint LeU32(byte[] b, int p) =>
        (uint)(b[p] | (b[p + 1] << 8) | (b[p + 2] << 16) | (b[p + 3] << 24));

    // hii_string_package_candidate — strict > 0x38, type byte 0x04, "hs" == 0x34,
    // trailing le_u16 == 0 (bytes 00 00).
    public static bool TryStringCandidate(byte[] b, int i, int end, out int len)
    {
        len = 0;
        if (i < 0 || i + 8 > end) return false;
        uint raw = LeU32(b, i);
        int l = (int)(raw & 0x00FFFFFFu);
        if (l <= 0x38) return false;                              // STRICT
        if ((raw & 0xFF000000u) != 0x04000000u) return false;     // type = Strings
        if (LeU32(b, i + 4) != 0x34u) return false;               // header size
        if (i + l > end) return false;                            // take!(len-10) bound
        if (b[i + l - 2] != 0x00 || b[i + l - 1] != 0x00) return false; // le_u16 == 0
        len = l;
        return true;
    }

    // String-package header: verify hs==0x34 again, then consume the 48-byte header.
    // Language = 5-byte tag (UTF-8 lossy). SIBT data range = [off+52, off+len).
    public static bool TryParseStringPackage(byte[] b, int off, int len,
        out string language, out int dataOff, out int dataEnd)
    {
        language = ""; dataOff = 0; dataEnd = 0;
        if (off + 4 + 4 > b.Length) return false;
        if (LeU32(b, off + 4) != 0x34u) return false;
        dataOff = off + 4 + 48;      // 4 hs + 4 sio + 32 lw + 2 ln + 5 lg + 1 NUL
        dataEnd = off + len;
        if (dataOff > dataEnd) return false;
        language = System.Text.Encoding.UTF8.GetString(b, off + 46, 5); // from_utf8_lossy
        return true;
    }

    public struct SibtBlock
    {
        public byte Type;
        public int Len;        // body length (consumption = 1 + Len)
        public bool HasData;   // dat = None(Ok) when len == 0
        public int DataOff;
        public int DataLen;
        public int Pos;        // blob offset of the block's type byte (rename rewrite support)
        public List<(int TextOff, int Len)> Strs; // per-string slots when extraction recorded them
    }

    // many_till!(le_u8, verify!(==0)) — length INCLUDING the NUL; fails when no
    // terminator exists before `end`.
    public static bool TryScsuLen(byte[] b, int start, int end, out int len)
    {
        int k = start;
        while (k < end && b[k] != 0) k++;
        if (k >= end) { len = 0; return false; }
        len = k - start + 1;
        return true;
    }

    // many_till!(le_u16, verify!(==0)) — 2-byte steps from `start` (slice-relative
    // alignment, exactly like nom on the sub-slice). Length IN CHARACTERS, excluding
    // the NUL; caller multiplies by 2. Fails when no 0000 before end.
    public static bool TryUcs2Len(byte[] b, int start, int end, out int chars)
    {
        int q = start;
        while (q + 2 <= end)
        {
            if (b[q] == 0 && b[q + 1] == 0)
            {
                chars = (q - start) / 2 + 1;
                return true;
            }
            q += 2;
        }
        chars = 0;
        return false;
    }

    // hii_sibt_block — exact per-arm length computation. Consumption = 1 + len.
    // Unknown type bytes (incl. 0x13) FAIL -> many1 terminates.
    public static bool TrySibtBlock(byte[] b, int pos, int end, out SibtBlock blk)
    {
        blk = default;
        if (pos + 1 > end) return false;
        byte typ = b[pos];
        int q = pos + 1;
        int len;
        switch (typ)
        {
            case 0x00: len = 0; break;                                  // End: value!(0)
            case 0x10:                                                   // StringScsu
                if (!TryScsuLen(b, q, end, out len)) return false;
                break;
            case 0x11:                                                   // StringScsuFont — font NOT in len
                if (!TryScsuLen(b, q + 1, end, out len)) return false;
                break;
            case 0x12:                                                   // StringsScsu — count NOT in len
                {
                    if (q + 2 > end) return false;
                    int cnt = b[q] | (b[q + 1] << 8);
                    int p2 = q + 2, sum = 0;
                    for (int k = 0; k < cnt; k++)
                    {
                        if (!TryScsuLen(b, p2, end, out int l2)) return false;
                        sum += l2; p2 += l2;
                    }
                    len = sum;
                    break;
                }
            case 0x13: return false;                                     // no arm -> block fails
            case 0x14:                                                   // StringUcs2
                if (!TryUcs2Len(b, q, end, out int c14)) return false;
                len = c14 * 2;
                break;
            case 0x15:                                                   // StringUcs2Font — font NOT in len
                if (!TryUcs2Len(b, q + 1, end, out int c15)) return false;
                len = c15 * 2;
                break;
            case 0x16:                                                   // StringsUcs2 — count IS in len
                {
                    if (q + 2 > end) return false;
                    int cnt = b[q] | (b[q + 1] << 8);
                    int p2 = q + 2, sum = 2;
                    for (int k = 0; k < cnt; k++)
                    {
                        if (!TryUcs2Len(b, p2, end, out int l2)) return false;
                        sum += l2 * 2; p2 += l2 * 2;
                    }
                    len = sum;
                    break;
                }
            case 0x17:                                                   // StringsUcs2Font — font + count in len
                {
                    if (q + 3 > end) return false;
                    int cnt = b[q + 1] | (b[q + 2] << 8);
                    int p2 = q + 3, sum = 3;
                    for (int k = 0; k < cnt; k++)
                    {
                        if (!TryUcs2Len(b, p2, end, out int l2)) return false;
                        sum += l2 * 2; p2 += l2 * 2;
                    }
                    len = sum;
                    break;
                }
            case 0x20: case 0x21: len = 2; break;                        // value!(2)
            case 0x22: len = 1; break;                                   // value!(1)
            case 0x30:                                                   // Ext1 — skips 1 byte, len = SECOND byte (quirk)
                if (q + 2 > end) return false;
                len = b[q + 1];
                break;
            case 0x31:                                                   // Ext2
                if (q + 3 > end) return false;
                len = b[q + 1] | (b[q + 2] << 8);
                break;
            case 0x32:                                                   // Ext4
                if (q + 5 > end) return false;
                len = b[q + 1] | (b[q + 2] << 8) | (b[q + 3] << 16) | (b[q + 4] << 24);
                break;
            default: return false;                                       // unknown type -> switch fails
        }
        if (len < 0) return false;
        if (len > 0 && q + len > end) return false;                      // take!(len) bound
        blk.Type = typ;
        blk.Len = len;
        blk.Pos = pos;
        blk.Strs = null;
        if (len > 0) { blk.HasData = true; blk.DataOff = q; blk.DataLen = len; }
        return true;
    }

    // Bytes a block actually occupies in the blob, for verbatim re-emission during a
    // package rewrite. Equals the parse consumption (1 + Len) except for the
    // short-window arms, whose Len excludes leading body bytes (0x11/0x15: font,
    // 0x12: count) yet whose true span includes them.
    public static int BlockSpan(byte typ, int len) =>
        typ is 0x11 or 0x15 ? 2 + len : typ == 0x12 ? 3 + len : 1 + len;

    // Re-scan a string package's bytes and refresh its parsed state (map, blocks,
    // per-string locations, parse stop). Used after an in-place rename rewrite so
    // the record matches what a fresh ScanStrings would produce for this package.
    // Returns false when the package no longer parses at all (caller keeps the old state).
    public static bool RefreshPackage(byte[] b, int off, int len,
        out string language, out List<SibtBlock> blocks,
        out Dictionary<ushort, string> map, out Dictionary<ushort, StrLoc> locs, out int parseEnd)
    {
        map = new Dictionary<ushort, string>();
        var m = BuildMapEx(b, off, len, out language, out blocks, out locs, out parseEnd);
        if (m == null) return false;
        map = m;
        return true;
    }

    // hii_sibt_blocks = many1!(complete!(hii_sibt_block)) — >= 1 block required.
    // Returns null when zero blocks parsed (package rejected, i += 1).
    // stop = blob offset where the walk terminated (first byte that failed to parse
    // as a block, or `end`) — rename rewrites re-emits everything before it.
    public static List<SibtBlock> TrySibtBlocks(byte[] b, int start, int end, out int stop)
    {
        var blocks = new List<SibtBlock>();
        int p = start;
        while (TrySibtBlock(b, p, end, out SibtBlock blk))
        {
            blocks.Add(blk);
            p += 1 + blk.Len;
        }
        stop = p;
        return blocks.Count > 0 ? blocks : null;
    }

    // String extraction helpers. The original works on `block.Data` — the take!(len)
    // window — so the short-window arms (0x11/0x12/0x15) usually find no terminator.
    // Strings include no NUL; scsu = from_utf8_lossy, ucs2 = from_utf16_lossy.

    // sibt_string_scsu on Data window [dOff, dOff+dLen): NUL must be inside the window.
    public static bool TryExtractScsu(byte[] b, int dOff, int dLen, out string s)
    {
        s = "";
        if (!TryScsuLen(b, dOff, dOff + dLen, out int len)) return false;
        s = System.Text.Encoding.UTF8.GetString(b, dOff, len - 1);       // drop NUL
        return true;
    }

    // sibt_string_scsu_font: take!(1) font, then scsu inside remaining window.
    public static bool TryExtractScsuFont(byte[] b, int dOff, int dLen, out string s)
    {
        s = "";
        if (dLen < 1) return false;
        if (!TryScsuLen(b, dOff + 1, dOff + dLen, out int len)) return false;
        s = System.Text.Encoding.UTF8.GetString(b, dOff + 1, len - 1);
        return true;
    }

    // sibt_string_ucs2: window must contain an even-length run ending in 0000.
    public static bool TryExtractUcs2(byte[] b, int dOff, int dLen, out string s)
    {
        s = "";
        int end = dOff + dLen;
        if (dLen % 2 != 0) return false;
        if (!TryUcs2Len(b, dOff, end, out int chars)) return false;
        s = System.Text.Encoding.Unicode.GetString(b, dOff, (chars - 1) * 2);
        return true;
    }

    // sibt_string_ucs2_font: take!(1) font, then ucs2. Odd remaining window -> fails
    // (le_u16 needs 2 bytes; the original Errs).
    public static bool TryExtractUcs2Font(byte[] b, int dOff, int dLen, out string s)
    {
        s = "";
        if (dLen < 3) return false;
        if ((dLen - 1) % 2 != 0) return false;
        if (!TryUcs2Len(b, dOff + 1, dOff + dLen, out int chars)) return false;
        s = System.Text.Encoding.Unicode.GetString(b, dOff + 1, (chars - 1) * 2);
        return true;
    }

    // sibt_strings_scsu: le_u16 count, then that many scsu strings; ALL must terminate
    // inside the window (one failure -> whole block inserts nothing).
    public static bool TryExtractStringsScsu(byte[] b, int dOff, int dLen, out List<string> list)
    {
        list = null;
        if (dLen < 2) return false;
        int cnt = b[dOff] | (b[dOff + 1] << 8);
        var res = new List<string>(cnt);
        int p = dOff + 2, end = dOff + dLen;
        for (int k = 0; k < cnt; k++)
        {
            if (!TryScsuLen(b, p, end, out int len)) return false;
            res.Add(System.Text.Encoding.UTF8.GetString(b, p, len - 1));
            p += len;
        }
        list = res;
        return true;
    }

    // sibt_strings_ucs2: le_u16 count, then that many ucs2 strings (each an even-byte
    // run ending in 0000); ALL must fit inside the window.
    public static bool TryExtractStringsUcs2(byte[] b, int dOff, int dLen, out List<string> list)
    {
        list = null;
        if (dLen < 2) return false;
        int cnt = b[dOff] | (b[dOff + 1] << 8);
        var res = new List<string>(cnt);
        int p = dOff + 2, end = dOff + dLen;
        for (int k = 0; k < cnt; k++)
        {
            if ((end - p) < 2 || (end - p) % 2 != 0) return false;       // le_u16 window
            if (!TryUcs2Len(b, p, end, out int chars)) return false;
            res.Add(System.Text.Encoding.Unicode.GetString(b, p, (chars - 1) * 2));
            p += chars * 2;
        }
        list = res;
        return true;
    }

    // strings_scsu_font / strings_ucs2_font: the 0x13 arm exists in main.rs but is
    // UNREACHABLE (0x13 fails at the block switch), so no extractors are needed for it.

    // main.rs:53-176 map building. Returns null when the package is rejected
    // (string header fail or zero sibt blocks); per-block extraction failures skip
    // only that block's inserts — the package is still pushed.
    public static Dictionary<ushort, string>? BuildMap(byte[] b, int off, int len,
        out string language, out List<SibtBlock> blocks)
    {
        return BuildMapEx(b, off, len, out language, out blocks, out _, out _);
    }

    // Location-recording variant used by the rename feature. Same map semantics as
    // BuildMap, plus: locs[id] = where the string's bytes live (TextOff + allocated
    // slot length, encoding), blocks[i].Strs = the slot list that fed each block's
    // inserts (parallel to the map order), and parseEnd = blob offset where the
    // sibt-block walk stopped (first unparsed byte, or dataEnd) — the rewrite
    // re-emits [dataOff, parseEnd) and copies the invisible tail [parseEnd, dataEnd).
    public static Dictionary<ushort, string>? BuildMapEx(byte[] b, int off, int len,
        out string language, out List<SibtBlock> blocks, out Dictionary<ushort, StrLoc> locs, out int parseEnd)
    {
        language = ""; blocks = new List<SibtBlock>(); locs = new(); parseEnd = 0;
        if (!TryParseStringPackage(b, off, len, out language, out int dataOff, out int dataEnd))
            return null;
        var sb = TrySibtBlocks(b, dataOff, dataEnd, out int stop);
        if (sb == null) return null;
        blocks = sb;
        parseEnd = stop;

        var map = new Dictionary<ushort, string> { [0] = "" };
        ushort idx = 1;
        for (int bi = 0; bi < blocks.Count; bi++)
        {
            var blk = blocks[bi];
            switch (blk.Type)
            {
                case 0x00: // End
                    break;
                case 0x10:
                    if (blk.HasData && TryEnumSlotsScsu(b, blk.DataOff, blk.DataOff + blk.DataLen, out var sl10))
                    { RecordSlots(map, ref idx, locs, b, sl10, false); blocks[bi] = WithStrs(blk, sl10); }
                    break;
                case 0x11:
                    // Short-window arm: the re-scan window [DataOff+1, DataOff+Len) excludes
                    // the final NUL byte by construction, so extraction fails whenever the
                    // string ends exactly at the block boundary (the normal case). Enumerated
                    // anyway — locs stay correct if a string ever ends early.
                    if (blk.HasData && TryEnumSlotsScsu(b, blk.DataOff + 1, blk.DataOff + blk.DataLen, out var sl11))
                    { RecordSlots(map, ref idx, locs, b, sl11, false); blocks[bi] = WithStrs(blk, sl11); }
                    break;
                case 0x12:
                    if (blk.HasData && TryEnumSlotsMultiScsu(b, blk.DataOff, blk.DataOff + blk.DataLen, out var sl12))
                    { RecordSlots(map, ref idx, locs, b, sl12, false); blocks[bi] = WithStrs(blk, sl12); }
                    break;
                case 0x14:
                    if (blk.HasData && TryEnumSlotsUcs2(b, blk.DataOff, blk.DataOff + blk.DataLen, out var sl14))
                    { RecordSlots(map, ref idx, locs, b, sl14, true); blocks[bi] = WithStrs(blk, sl14); }
                    break;
                case 0x15:
                    if (blk.HasData && (blk.DataLen - 1) % 2 == 0 && blk.DataLen >= 3 &&
                        TryEnumSlotsUcs2(b, blk.DataOff + 1, blk.DataOff + blk.DataLen, out var sl15))
                    { RecordSlots(map, ref idx, locs, b, sl15, true); blocks[bi] = WithStrs(blk, sl15); }
                    break;
                case 0x16:
                    if (blk.HasData && TryEnumSlotsMultiUcs2(b, blk.DataOff, blk.DataOff + blk.DataLen, out var sl16))
                    { RecordSlots(map, ref idx, locs, b, sl16, true); blocks[bi] = WithStrs(blk, sl16); }
                    break;
                case 0x17:
                    // Data window = [font][cnt:2][strings]; count and strings start at +1/+3.
                    if (blk.HasData && blk.DataLen >= 3 &&
                        TryEnumSlotsMultiUcs2(b, blk.DataOff + 1, blk.DataOff + blk.DataLen, out var sl17))
                    { RecordSlots(map, ref idx, locs, b, sl17, true); blocks[bi] = WithStrs(blk, sl17); }
                    break;
                case 0x20: // Duplicate
                    idx++;
                    break;
                case 0x21: // Skip2: count[0] + 0x100*count[1], u16 wrapping
                    if (blk.HasData)
                        idx = (ushort)(idx + (blk.DataLen >= 2 ? (b[blk.DataOff] | (b[blk.DataOff + 1] << 8)) : 0));
                    break;
                case 0x22: // Skip1
                    if (blk.HasData)
                        idx = (ushort)(idx + (b[blk.DataOff] & 0xFF));
                    break;
                case 0x30: case 0x31: case 0x32: // Ext1/2/4 — no effect
                    break;
                default:
                    break; // Unknown(_) — unreachable in practice
            }
        }
        return map;
    }

    static SibtBlock WithStrs(SibtBlock blk, List<(int, int)> slots)
    {
        blk.Strs = slots;
        return blk;
    }

    static void RecordSlots(Dictionary<ushort, string> map, ref ushort idx, Dictionary<ushort, StrLoc> locs,
        byte[] b, List<(int TextOff, int Len)> slots, bool ucs2)
    {
        foreach (var (to, tl) in slots)
        {
            map[idx] = ucs2
                ? System.Text.Encoding.Unicode.GetString(b, to, tl - 2)
                : System.Text.Encoding.UTF8.GetString(b, to, tl - 1);
            locs[idx] = new StrLoc { TextOff = to, AllocLen = tl, Ucs2 = ucs2 };
            idx++;
        }
    }

    // ---- slot enumerators: same windows/failure conditions as the TryExtract* helpers,
    // but returning each string's (TextOff, allocated length) instead of only its text.

    public static bool TryEnumSlotsScsu(byte[] b, int start, int end, out List<(int, int)> slots)
    {
        slots = new List<(int, int)>();
        int p = start;
        while (true)
        {
            if (!TryScsuLen(b, p, end, out int l)) return false;
            slots.Add((p, l));
            p += l;
            if (p >= end) return true;
        }
    }

    public static bool TryEnumSlotsUcs2(byte[] b, int start, int end, out List<(int, int)> slots)
    {
        slots = new List<(int, int)>();
        int p = start;
        while (true)
        {
            if ((end - p) < 2 || (end - p) % 2 != 0) return false;
            if (!TryUcs2Len(b, p, end, out int chars)) return false;
            slots.Add((p, chars * 2));
            p += chars * 2;
            if (p >= end) return true;
        }
    }

    // Multi-string arms carry a le_u16 count inside the window; the enumerated slots
    // must match that count exactly (extra trailing bytes = caller error, not parsed).
    public static bool TryEnumSlotsMultiUcs2(byte[] b, int windowStart, int end, out List<(int, int)> slots)
    {
        slots = new List<(int, int)>();
        if (windowStart + 2 > end) return false;
        int cnt = b[windowStart] | (b[windowStart + 1] << 8);
        int p = windowStart + 2;
        for (int k = 0; k < cnt; k++)
        {
            if ((end - p) < 2 || (end - p) % 2 != 0) return false;
            if (!TryUcs2Len(b, p, end, out int chars)) return false;
            slots.Add((p, chars * 2));
            p += chars * 2;
        }
        return true;
    }

    public static bool TryEnumSlotsMultiScsu(byte[] b, int windowStart, int end, out List<(int, int)> slots)
    {
        slots = new List<(int, int)>();
        if (windowStart + 2 > end) return false;
        int cnt = b[windowStart] | (b[windowStart + 1] << 8);
        int p = windowStart + 2;
        for (int k = 0; k < cnt; k++)
        {
            if (!TryScsuLen(b, p, end, out int l)) return false;
            slots.Add((p, l));
            p += l;
        }
        return true;
    }
}

// Where one string's bytes live inside a string package (blob coordinates).
public struct StrLoc
{
    public int TextOff;      // offset of the string's first byte (after any font byte)
    public int AllocLen;     // slot length in bytes: scsu = text+NUL, ucs2 = (chars+1)*2
    public bool Ucs2;        // false = SCSU (UTF-8), true = UCS-2 (UTF-16LE)
}