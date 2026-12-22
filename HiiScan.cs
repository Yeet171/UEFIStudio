// Provenance: transcription of IFRExtractor-RS 1.6.1 src/main.rs (c) 2018 LongSoft, BSD-2-Clause. See THIRD-PARTY-NOTICES.txt item 4.
// HII scanner: two independent passes over the blob, mirroring IFRExtractor-RS 1.6.1
// (src/main.rs:43-191 string pass, :196-701 form pass) with verbatim i-advance rules.
//
// String pass: at each i — string-candidate -> hii_package -> hii_string_package ->
//   hii_sibt_blocks(many1). Any failure => i += 1. Full success => push package,
//   i += candidate.len(). Per-block extraction failures skip only that block's
//   inserts; the package is still pushed.
// Form pass: at each i — form-candidate -> hii_package -> ifr_operations(if-let-Ok;
//   0 ops => i += 1). Per op: parse fields (if-let-Ok; failure skips only that
//   op's ids), then collect ids per the arm table. Tail: sort + dedup; if the id
//   list is non-empty => push package, i += candidate.len(); else i += 1.
using System.Text;

namespace BiosEditor;

internal sealed class StringPackageRec
{
    public int Offset;
    public int Length;
    public string Language = "";
    public Dictionary<ushort, string> Map = new();
    // Parse state of this package's bytes, kept current for the rename feature.
    // Refresh re-derives all of it from the (edited) blob; a package whose bytes
    // no longer parse keeps its previous state.
    public List<HiiStrings.SibtBlock> Blocks = new();
    public Dictionary<ushort, StrLoc> Locs = new();
    public int ParseEnd;

    public bool Refresh(byte[] blob)
    {
        if (!HiiStrings.RefreshPackage(blob, Offset, Length,
                out string lang, out var blocks, out var map, out var locs, out int parseEnd))
            return false;
        Language = lang; Blocks = blocks; Map = map; Locs = locs; ParseEnd = parseEnd;
        return true;
    }
}

internal sealed class FormPackageRec
{
    public int Offset;
    public int Length;
    public List<ushort> Ids = new();   // sorted + deduped
    public List<IfrOp> Ops = new();    // full op stream (tier-2 validation)
    public ushort MinId => Ids.Count > 0 ? Ids[0] : (ushort)0;
    public ushort MaxId => Ids.Count > 0 ? Ids[Ids.Count - 1] : (ushort)0;
    public int UsedStrings => Ids.Count;
}

internal static class HiiScan
{
    // hii_form_package_candidate_helper — NOT the string candidate:
    //   len_raw = le_u32@i; len = len_raw & 0x00FFFFFF, STRICT > 4;
    //   (len_raw & 0xFF000000) == 0x02000000;
    //   le_u8@i+4 == 0x0E (first opcode byte = FormSet);
    //   i + len <= end; le_u16@i+len-2 == 0x0229 (trailing END op "29 02").
    public static bool TryFormCandidate(byte[] b, int i, int end, out int len)
    {
        len = 0;
        if (i + 4 > end || i + 2 > end) return false;
        uint raw = HiiStrings.LeU32(b, i);
        int l = (int)(raw & 0x00FFFFFFu);
        if (l <= 4) return false;
        if ((raw & 0xFF000000u) != 0x02000000u) return false;
        if (b[i + 4] != 0x0E) return false;
        if (i + l > end) return false;
        if ((ushort)(b[i + l - 2] | (b[i + l - 1] << 8)) != 0x0229) return false;
        len = l;
        return true;
    }

    public static List<StringPackageRec> ScanStrings(byte[] blob)
    {
        var res = new List<StringPackageRec>();
        int end = blob.Length;
        int i = 0;
        while (i < end)
        {
            StringPackageRec? rec = null;
            if (HiiStrings.TryStringCandidate(blob, i, end, out int len))
            {
                // candidate guarantees len > 0x38 > 4, so package Data is always Some.
                var map = HiiStrings.BuildMapEx(blob, i, len, out string lang, out var blocks, out var locs, out int parseEnd);
                if (map != null)
                    rec = new StringPackageRec { Offset = i, Length = len, Language = lang, Map = map, Blocks = blocks, Locs = locs, ParseEnd = parseEnd };
            }
            if (rec != null) { res.Add(rec); i += rec.Length; }
            else i += 1;
        }
        return res;
    }

    public static List<FormPackageRec> ScanForms(byte[] blob)
    {
        var res = new List<FormPackageRec>();
        int end = blob.Length;
        int i = 0;
        while (i < end)
        {
            FormPackageRec? rec = null;
            if (TryFormCandidate(blob, i, end, out int len))
            {
                // candidate guarantees len > 4, so package Data = blob[i+4 .. i+len).
                List<IfrOp>? ops = null;
                try { ops = IfrOps.ParseOperations(blob, i + 4, i + len); }
                catch (ParseFail) { ops = null; }
                if (ops != null && ops.Count > 0)
                {
                    var ids = new List<ushort>();
                    foreach (var op in ops)
                    {
                        IfrParsers.TryParseFields(blob, op); // if-let-Ok: F stays null on fail
                        CollectIds(op, ids);
                    }
                    ids.Sort();
                    var ded = new List<ushort>();
                    foreach (var id in ids)
                        if (ded.Count == 0 || ded[ded.Count - 1] != id) ded.Add(id);
                    if (ded.Count > 0)
                        rec = new FormPackageRec { Offset = i, Length = len, Ids = ded, Ops = ops };
                }
            }
            if (rec != null) { res.Add(rec); i += rec.Length; }
            else i += 1;
        }
        return res;
    }

    // ---- id collection: the exact arm table from main.rs:196-701 ----

    static void CollectIds(IfrOp op, List<ushort> ids)
    {
        HiiFields? f = op.F;
        if (f == null) return; // field parse failed -> {} for this op
        switch (op.Code)
        {
            case 0x01: // Form
                if (f.TitleStringId != null) ids.Add(f.TitleStringId.Value);
                break;
            case 0x02: // Subtitle
                if (f.SubtitlePrompt != null) ids.Add(f.SubtitlePrompt.Value);
                if (f.SubtitleHelp != null) ids.Add(f.SubtitleHelp.Value);
                break;
            case 0x03: // Text
                if (f.TextPrompt != null) ids.Add(f.TextPrompt.Value);
                if (f.TextHelp != null) ids.Add(f.TextHelp.Value);
                if (f.TextId != null) ids.Add(f.TextId.Value);
                break;
            case 0x05: // OneOf
            case 0x06: // CheckBox
            case 0x07: // Numeric
            case 0x08: // Password
                if (f.Psid != null) ids.Add(f.Psid.Value);
                if (f.Hsid != null) ids.Add(f.Hsid.Value);
                break;
            case 0x09: // OneOfOption
                if (f.OptionStringId != null) ids.Add(f.OptionStringId.Value);
                if (f.TvTag == 0x07 || f.TvTag == 0x0A) // String / Action
                    if (f.TvValue is ushort sv) ids.Add(sv);
                break;
            case 0x0C: // Action
                if (f.Prompt != null) ids.Add(f.Prompt.Value);
                if (f.Help != null) ids.Add(f.Help.Value);
                if (f.ConfigStringId != null) ids.Add(f.ConfigStringId.Value);
                break;
            case 0x0D: // ResetButton
                if (f.Prompt != null) ids.Add(f.Prompt.Value);
                if (f.Help != null) ids.Add(f.Help.Value);
                break;
            case 0x0E: // FormSet
                if (f.FsTitle != null) ids.Add(f.FsTitle.Value);
                if (f.FsHelp != null) ids.Add(f.FsHelp.Value);
                break;
            case 0x0F: // Ref
                if (f.Psid != null) ids.Add(f.Psid.Value);
                if (f.Hsid != null) ids.Add(f.Hsid.Value);
                break;
            case 0x10: // NoSubmitIf
            case 0x11: // InconsistentIf
                if (f.ErrorStringId != null) ids.Add(f.ErrorStringId.Value);
                break;
            case 0x1A: // Date
            case 0x1B: // Time
            case 0x1C: // String
                if (f.Psid != null) ids.Add(f.Psid.Value);
                if (f.Hsid != null) ids.Add(f.Hsid.Value);
                break;
            case 0x23: // OrderedList
                if (f.Psid != null) ids.Add(f.Psid.Value);
                if (f.Hsid != null) ids.Add(f.Hsid.Value);
                break;
            case 0x27: // VarStoreDevice
                if (f.VsDevicePathId != null) ids.Add(f.VsDevicePathId.Value);
                break;
            case 0x4E: // StringRef1 (StringRef2 0x4F does NOT push)
                if (f.U16Val != null) ids.Add(f.U16Val.Value);
                break;
            case 0x51: // QuestionRef3 — HasData guard lives in TryParseFields
                if (f.RefDpid != null) ids.Add(f.RefDpid.Value);
                break;
            case 0x5B: // Default — only the type value, NOT the default id
                if (f.TvTag == 0x07 || f.TvTag == 0x0A)
                    if (f.TvValue is ushort dv) ids.Add(dv);
                break;
            case 0x5C: // DefaultStore — U16Val is NameStringId (first u16)
                if (f.U16Val != null) ids.Add(f.U16Val.Value);
                break;
            case 0x5D: // FormMap — every method title id
                if (f.FmMethods != null)
                    foreach (var m in f.FmMethods) ids.Add(m.TitleId);
                break;
            case 0x5F: // Guid — custom arms below
                CollectGuidIds(f, ids);
                break;
            case 0x63: // WarningIf
                if (f.WarnStringId != null) ids.Add(f.WarnStringId.Value);
                break;
            default: // all other opcodes => {}
                break;
        }
    }

    // 0x5F Guid: TIANO (0F0B1735-87A0-4193-B266-538C38AF48CE) edk2 layout
    //   ext u8 + Data=rest; ext 0x01 Banner => TitleId u16 + LineNumber u16 +
    //   Alignment u8 (needs 5 bytes of Data) -> push TitleId.
    // FRAMEWORK (1A5DCA31-11D5-3149-B782-AE6B2B178CD7) edk layout
    //   ext u8 + QuestionId u16 + Data=rest; ext 0x00 OptionKey => {} (QuestionId
    //   NOT pushed); ext 0x01 VarEqName => if Data.len()==2 exactly, push
    //   Data[1]*100 + Data[0] (DECIMAL-100 quirk). Other GUIDs => {}.
    static void CollectGuidIds(HiiFields f, List<ushort> ids)
    {
        var g = f.GuidOpGuid;
        if (g == null || f.GuidRest == null) return;
        if (g.IsTiano)
        {
            if (f.GuidRest.Length >= 1 && f.GuidExt == 0x01 && f.EdkRest != null && f.EdkRest.Length >= 5)
                ids.Add((ushort)(f.EdkRest[0] | (f.EdkRest[1] << 8))); // Banner TitleId
        }
        else if (g.IsFramework)
        {
            if (f.GuidRest.Length >= 3 && f.GuidExt == 0x01 && f.EdkRest != null && f.EdkRest.Length == 4)
                ids.Add((ushort)(f.EdkRest[3] * 100 + f.EdkRest[2])); // VarEqName decimal-100
        }
    }
}

// ---------------------------------------------------------------- string rename
//
// Renaming a string rewrites its bytes inside the string package. Two modes:
//   A "slot": the re-encoded string fits the existing slot. Only the slot bytes are
//     rewritten, space-padded (0x20) so the slot length stays EXACT — every block
//     consumption re-parses to the same length, so the whole blob layout is bit-stable
//     outside the string's own bytes.
//   B "compact": the string must GROW past its slot. The package's whole SIBT region
//     [Offset+52, Offset+Length) is re-emitted: every parsed block is copied as its
//     CONSUMPTION slice [Pos, Pos+1+Len) (blocks tile the region by consumption —
//     ParseEnd-dataOff == sum(1+Len) exactly; short-window arms' true spans would
//     overlap the tail otherwise), the edited block gets the new slot, and the
//     invisible tail [ParseEnd, dataEnd) is replaced by zero fill. Tail bytes are by
//     definition unreachable by the parser, so zeroing them keeps the re-parse
//     identical (trailing zeros re-parse as inert End blocks) and makes the whole
//     tail the growth budget: compaction fits iff newSlot-oldSlot <= tail. The
//     package's declared length is unchanged, so nothing outside the package moves —
//     form packages, suppressions, fingerprints and the ROM writer's offsets all stay
//     valid. String ids keep their values (same block order => same sequential idx
//     assignment).
internal static class StrRename
{
    public sealed class Plan
    {
        public bool Compact;                    // false = Mode A slot rewrite
        public int Off;                         // blob offset the write starts at
        public byte[] Bytes = Array.Empty<byte>();
        public string OldText = "";
        public string NewDisplay = "";          // map value a re-scan would produce
        public int NewSlotLen;                  // rewritten string slot length in bytes
        public string Detail = "";              // human budget summary for the status line
    }

    public static byte[] Encode(string s, bool ucs2) =>
        ucs2 ? Encoding.Unicode.GetBytes(s) : Encoding.UTF8.GetBytes(s);

    public static bool TryPlan(byte[] blob, StringPackageRec pkg, ushort id, string text, out Plan plan)
    {
        plan = new Plan();
        text = (text ?? "").TrimEnd();
        if (text.Contains('\0')) { plan.Detail = "text contains NUL"; return false; }
        if (!pkg.Locs.TryGetValue(id, out var loc))
        {
            plan.Detail = id == 0
                ? "string id 0 is the empty-string placeholder"
                : $"string id 0x{id:X4} was not extracted from any SIBT block — no byte location to rewrite";
            return false;
        }
        plan.OldText = loc.Ucs2
            ? Encoding.Unicode.GetString(blob, loc.TextOff, Math.Max(0, loc.AllocLen - 2))
            : Encoding.UTF8.GetString(blob, loc.TextOff, Math.Max(0, loc.AllocLen - 1));

        byte[] enc = Encode(text, loc.Ucs2);
        int term = loc.Ucs2 ? 2 : 1;

        // ---- Mode A: exact-length slot rewrite (space padded) ----
        if (enc.Length + term <= loc.AllocLen)
        {
            int slot = loc.AllocLen;
            byte[] nb = new byte[slot];
            Array.Copy(enc, 0, nb, 0, enc.Length);
            // Pad with SPACE CHARACTERS. In UCS-2 a raw 0x20 run would decode as
            // paired bytes -> U+2020 (dagger) characters, so pad (0x20,0x00) pairs.
            if (loc.Ucs2)
                for (int i = enc.Length; i < slot - term; i += 2) { nb[i] = 0x20; nb[i + 1] = 0; }
            else
                for (int i = enc.Length; i < slot - term; i++) nb[i] = 0x20;
            for (int i = slot - term; i < slot; i++) nb[i] = 0;               // terminator
            plan.Off = loc.TextOff;
            plan.Bytes = nb;
            plan.NewSlotLen = slot;
            plan.NewDisplay = loc.Ucs2
                ? Encoding.Unicode.GetString(nb, 0, slot - 2)
                : Encoding.UTF8.GetString(nb, 0, slot - 1);
            plan.Detail = $"slot rewrite @0x{loc.TextOff:X8}: {loc.AllocLen} B slot, new slot {enc.Length + term} B (space-padded), {(loc.AllocLen - enc.Length - term)} B pad left";
            return true;
        }

        // ---- Mode B: compact the package's SIBT region ----
        int dataOff = pkg.Offset + 52, dataEnd = pkg.Offset + pkg.Length;
        int tail = dataEnd - pkg.ParseEnd;                 // growth budget (see header)
        int delta = (enc.Length + term) - loc.AllocLen;    // newSlot - oldSlot
        if (delta > tail)
        {
            plan.Detail = tail == 0
                ? $"new name needs {enc.Length + term} B in a {loc.AllocLen} B slot (+{delta} B); compaction budget is 0 B — the package is fully packed, so the new name must fit the existing slot (max {loc.AllocLen - term} B of text)"
                : $"new name needs {enc.Length + term} B in a {loc.AllocLen} B slot (+{delta} B); compaction budget is the {tail} B invisible tail — grow the name by <= {tail} B or shorten another string first";
            return false;
        }
        // Locate the owning block + slot index by TextOff (blocks never overlap).
        HiiStrings.SibtBlock eb = default; int eslot = -1; bool found = false;
        foreach (var blk in pkg.Blocks)
        {
            if (blk.Strs == null) continue;
            for (int k = 0; k < blk.Strs.Count; k++)
                if (blk.Strs[k].TextOff == loc.TextOff) { eb = blk; eslot = k; found = true; break; }
            if (found) break;
        }
        if (!found) { plan.Detail = "internal: no block owns this string location"; return false; }

        int newSlotLen = enc.Length + term;
        using var ms = new MemoryStream(dataEnd - dataOff + newSlotLen);
        foreach (var blk in pkg.Blocks)
        {
            bool edited = blk.Pos == eb.Pos;
            if (!edited)
            {
                ms.Write(blob, blk.Pos, 1 + blk.Len);      // consumption slice — exact tiling
                continue;
            }
            switch (blk.Type)
            {
                case 0x10: case 0x14:
                    ms.WriteByte(blk.Type);
                    ms.Write(enc, 0, enc.Length);
                    for (int i = 0; i < term; i++) ms.WriteByte(0);
                    break;
                case 0x11: case 0x15:
                    ms.WriteByte(blk.Type);
                    ms.WriteByte(blob[blk.DataOff]);                     // font byte
                    ms.Write(enc, 0, enc.Length);
                    for (int i = enc.Length; i < newSlotLen; i++) ms.WriteByte(0);
                    break;
                case 0x12: case 0x16: case 0x17:
                {
                    int fontSkip = blk.Type == 0x17 ? 1 : 0;
                    ms.WriteByte(blk.Type);
                    if (fontSkip > 0) ms.Write(blob, blk.DataOff, 1);    // font
                    ms.Write(blob, blk.DataOff + fontSkip, 2);           // count (verbatim)
                    var slots = blk.Strs ?? new List<(int, int)>();
                    for (int k = 0; k < slots.Count; k++)
                    {
                        if (k == eslot)
                        {
                            ms.Write(enc, 0, enc.Length);
                            for (int i = enc.Length; i < newSlotLen; i++) ms.WriteByte(0);
                        }
                        else ms.Write(blob, slots[k].Item1, slots[k].Item2);
                    }
                    break;
                }
                default:
                    ms.Write(blob, blk.Pos, 1 + blk.Len);
                    break;
            }
        }
        // Zero-fill to the region end (replaces the invisible tail; last two bytes stay
        // 00 00 so the package candidate check keeps passing on re-scan).
        long fill = (dataEnd - dataOff) - ms.Length;
        if (fill < 0)
        {
            plan.Detail = $"internal: compaction overflow {-fill} B (budget said {tail} B tail)";
            return false;
        }
        byte[] region = ms.ToArray();
        Array.Clear(region, region.Length - (int)fill, (int)fill);
        plan.Compact = true;
        plan.Off = dataOff;
        plan.Bytes = region;
        plan.NewSlotLen = newSlotLen;
        plan.NewDisplay = text;
        plan.Detail = $"package compaction @0x{dataOff:X8}: slot {loc.AllocLen} -> {newSlotLen} B (+{delta}), tail budget {tail} B, {(tail - delta)} B left";
        return true;
    }
}