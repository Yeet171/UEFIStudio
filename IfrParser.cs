// Provenance: transcription of IFRExtractor-RS 1.6.1 uefi_parser.rs (c) 2018 LongSoft, BSD-2-Clause. See THIRD-PARTY-NOTICES.txt item 4.
// Transcription of IFRExtractor-RS 1.6.1 (nom 4.2.3) uefi_parser.rs, IFR side:
// Rd cursor, opcode Debug-names, op stream (many1), per-opcode field parsers.
// Every quirk of the Rust original is preserved on purpose (notes per member).
namespace BiosEditor;

sealed class ParseFail : Exception
{
    public ParseFail(string what) : base(what) { }
}

// Cursor reader mirroring nom slice semantics: every read running past _end throws ParseFail.
sealed class Rd
{
    public readonly byte[] B;
    public int P;
    public readonly int End;
    public Rd(byte[] b, int p, int end) { B = b; P = p; End = end; }
    public int Rem => End - P;
    public byte U8()
    {
        if (P + 1 > End) throw new ParseFail("u8");
        return B[P++];
    }
    public ushort U16()
    {
        if (P + 2 > End) throw new ParseFail("u16");
        ushort v = (ushort)(B[P] | (B[P + 1] << 8));
        P += 2;
        return v;
    }
    public uint U32()
    {
        if (P + 4 > End) throw new ParseFail("u32");
        uint v = (uint)B[P] | ((uint)B[P + 1] << 8) | ((uint)B[P + 2] << 16) | ((uint)B[P + 3] << 24);
        P += 4;
        return v;
    }
    public ulong U64()
    {
        if (P + 8 > End) throw new ParseFail("u64");
        ulong v = B[P] | ((ulong)B[P + 1] << 8) | ((ulong)B[P + 2] << 16) | ((ulong)B[P + 3] << 24)
                | ((ulong)B[P + 4] << 32) | ((ulong)B[P + 5] << 40) | ((ulong)B[P + 6] << 48) | ((ulong)B[P + 7] << 56);
        P += 8;
        return v;
    }
    public void Skip(int n)
    {
        if (P + n > End) throw new ParseFail("skip");
        P += n;
    }
    // take_until_and_consume!(b"\x00") — fails without a NUL inside the slice; lossy UTF-8 like from_utf8_lossy.
    public string TakeName()
    {
        int s = P;
        while (P < End && B[P] != 0) P++;
        if (P >= End) throw new ParseFail("name-no-nul");
        string s2 = System.Text.Encoding.UTF8.GetString(B, s, P - s);
        P++; // consume NUL
        return s2;
    }
}

static class IfrOpcodes
{
    // Exact Rust Debug names (enum variants), incl. source typos ("Substract", lowercase-s "StringRef1").
    static readonly string[] N =
    {
        "Unknown(0)", // 0x00 has no variant; Debug prints Unknown(decimal)
        "Form", "Subtitle", "Text", "Image", "OneOf", "CheckBox", "Numeric", "Password", "OneOfOption",
        "SuppressIf", "Locked", "Action", "ResetButton", "FormSet", "Ref", "NoSubmitIf", "InconsistentIf",
        "EqIdVal", "EqIdId", "EqIdValList", "And", "Or", "Not", "Rule", "GrayOutIf", "Date", "Time", "String",
        "Refresh", "DisableIf", "Animation", "ToLower", "ToUpper", "Map", "OrderedList", "VarStore",
        "VarStoreNameValue", "VarStoreEfi", "VarStoreDevice", "Version", "End", "Match", "Get", "Set",
        "Read", "Write", "Equal", "NotEqual", "GreaterThan", "GreaterEqual", "LessThan", "LessEqual",
        "BitwiseAnd", "BitwiseOr", "BitwiseNot", "ShiftLeft", "ShiftRight", "Add", "Substract", "Multiply",
        "Divide", "Modulo", "RuleRef", "QuestionRef1", "QuestionRef2", "Uint8", "Uint16", "Uint32", "Uint64",
        "True", "False", "ToUint", "ToString", "ToBoolean", "Mid", "Find", "Token", "StringRef1", "StringRef2",
        "Conditional", "QuestionRef3", "Zero", "One", "Ones", "Undefined", "Length", "Dup", "This", "Span",
        "Value", "Default", "DefaultStore", "FormMap", "Catenate", "Guid", "Security", "ModalTag", "RefreshId",
        "WarningIf", "Match2",
    };
    public static string Name(byte code) => code < N.Length ? N[code] : "Unknown(" + code + ")";
}

// One IFR operation: header only. Boundaries depend solely on the len byte — field-parse failures can
// never break the op stream (faithful to ifr_operation / ifr_operations in uefi_parser.rs).
sealed class IfrOp
{
    public int Offset;        // offset of the opcode byte (absolute in blob)
    public byte Code;
    public int Length;        // masked len (len_raw & 0x7F); the op stream advances by this
    public bool ScopeStart;   // (len_raw & 0x80) != 0
    public bool HasData;      // len > 2; Rust: Data: Option<&[u8]>, None when len==2
    public int DataOff;
    public int DataLen;
    public HiiFields? F;      // parsed fields (transient; null when the field parse failed)
}

static class IfrOps
{
    // many1!(complete!(ifr_operation)): >=1 op required; stops at first failure, returns accumulated.
    public static List<IfrOp> ParseOperations(byte[] blob, int off, int end)
    {
        var ops = new List<IfrOp>();
        int p = off;
        while (p < end)
        {
            if (p + 2 > end) break;               // incomplete header -> stop
            int lenRaw = blob[p + 1];
            int len = lenRaw & 0x7F;
            if (len < 2) break;                   // verify!(len_raw & 0x7F >= 2) fails -> many1 stops
            if (p + len > end) break;             // take!(len-2) past slice end -> stop
            var op = new IfrOp
            {
                Offset = p,
                Code = blob[p],
                Length = len,
                ScopeStart = (lenRaw & 0x80) != 0,
            };
            if (len > 2)
            {
                op.HasData = true;
                op.DataOff = p + 2;
                op.DataLen = len - 2;
            }
            ops.Add(op);
            p += len;
        }
        if (ops.Count == 0) throw new ParseFail("no-ops");
        return ops;
    }

    public static string RawHex(IfrOp op, byte[] blob)
    {
        // Display for IfrOperation (uefi_parser.rs:746-774): "{ XX LL b1 b2 ... }"; raw_len restores the 0x80 bit.
        int rawLen = op.ScopeStart ? op.Length | 0x80 : op.Length;
        var sb = new System.Text.StringBuilder();
        sb.Append("{ ").Append(op.Code.ToString("X2")).Append(' ').Append(rawLen.ToString("X2"));
        if (op.HasData)
            for (int k = 0; k < op.DataLen; k++)
                sb.Append(' ').Append(blob[op.DataOff + k].ToString("X2"));
        sb.Append(" }");
        return sb.ToString();
    }
}

sealed class IfrGuidRec
{
    public uint D1; public ushort D2, D3; public byte[] D4 = new byte[8];
    public bool IsTiano => D1 == 0x0F0B1735u && D2 == 0x87A0 && D3 == 0x4193
        && D4[0] == 0xB2 && D4[1] == 0x66 && D4[2] == 0x53 && D4[3] == 0x8C
        && D4[4] == 0x38 && D4[5] == 0xAF && D4[6] == 0x48 && D4[7] == 0xCE;
    public bool IsFramework => D1 == 0x1A5DCA31u && D2 == 0x11D5 && D3 == 0x3149
        && D4[0] == 0xB7 && D4[1] == 0x82 && D4[2] == 0xAE && D4[3] == 0x6B
        && D4[4] == 0x2B && D4[5] == 0x17 && D4[6] == 0x8C && D4[7] == 0xD7;
    public override string ToString() =>
        string.Format("{0:X8}-{1:X4}-{2:X4}-{3:X2}{4:X2}-{5:X2}{6:X2}{7:X2}{8:X2}{9:X2}{10:X2}",
            D1, D2, D3, D4[0], D4[1], D4[2], D4[3], D4[4], D4[5], D4[6], D4[7]);
}

// All fields of all opcodes; null = absent/failed. Transient container shared by every op.
sealed class HiiFields
{
    // Form / Subtitle / Text / Image
    public ushort? FormId, TitleStringId;
    public ushort? SubtitlePrompt, SubtitleHelp;
    public byte? SubtitleFlags;
    public ushort? TextPrompt, TextHelp, TextId;
    public ushort? ImageId;
    // Question-style: psid hsid qid vsid vsin (5x u16) + qf + f. psid/hsid ARE the prompt/help string ids.
    public ushort? Psid, Hsid, Qid, Vsid, Vsin;
    public byte? QFlags;
    public byte? Flags;
    // OneOf/Numeric conditional group (f&3 selects element size; 3 values; GrpSize = bytes per value)
    public long? G0, G1, G2;
    public int GrpSize;
    // Password
    public ushort? MinSize, MaxSize;
    // String (0x1C) uses u8 sizes
    public byte? StrMinSize, StrMaxSize;
    // OneOfOption / Default value
    public ushort? OptionStringId;
    public byte? TvTag;
    public object? TvValue;   // byte/ushort/uint/ulong/bool/TimeT/DateT/ushort(str|action)/byte[]/HiiRefRec
    // Action / ResetButton prompt+help
    public ushort? Prompt, Help;
    public ushort? ConfigStringId;
    public ushort? ResetDefaultId;
    // FormSet
    public IfrGuidRec? FormSetGuid;
    public ushort? FsTitle, FsHelp;
    public byte? FsFlags;
    public List<IfrGuidRec>? FsClassGuids;
    // Ref / QuestionRef3
    public ushort? RefFid, RefRQid, RefDpid;
    public IfrGuidRec? RefFsg;
    // suppress-like
    public ushort? ErrorStringId;
    // EqId*
    public ushort? EqQuestionId, EqValue, EqOtherId, EqLen;
    public List<ushort>? EqValues;
    // Rule / RuleRef
    public byte? RuleId;
    // VarStores
    public IfrGuidRec? VsGuid;
    public ushort? VsId, VsSize, VsInfo;
    public string? VsName;
    public uint? VsEfiAttrs;
    public ushort? VsDevicePathId;
    public byte? VsType;      // Get/Set VarStoreType
    // Immediates
    public byte? U8Val;
    public ushort? U16Val;
    public uint? U32Val;
    public ulong? U64Val;
    public byte? FormatByte;  // ToString / Find
    // FormMap
    public ushort? FmFormId;
    public List<(ushort TitleId, IfrGuidRec M)>? FmMethods;
    // Guid op (0x5F)
    public IfrGuidRec? GuidOpGuid;
    public byte? GuidExt;
    public byte[]? GuidRest;
    public ushort? EdkQuestionId;
    public byte[]? EdkRest;
    public ushort? Edk2BannerTitleId, Edk2LineNumber;
    public byte? Edk2Alignment;
    // Security / RefreshId / Match2
    public IfrGuidRec? PlainGuid;
    // WarningIf
    public ushort? WarnStringId;
    public byte? WarnTimeout;

    public sealed class TimeT { public byte H, M, S; }
    public sealed class DateT { public ushort Year; public byte Month, Day; }
    public sealed class HiiRefRec { public ushort? Qid, Fid, Dpid; public IfrGuidRec? Fsg; }
}

static class IfrParsers
{
    // Dispatch: parse fields for one op. False on any field-parse failure (Rust: if-let-Ok guard in the
    // form pass). Opcodes with no known field layout parse as "nothing" (Ok, no fields): they have no
    // id-collection arm and no editor display need yet; op-stream boundaries never depend on them.
    // NOTE: like nom-without-complete!, trailing unconsumed bytes are allowed (parser succeeds anyway).
    public static bool TryParseFields(byte[] blob, IfrOp op)
    {
        if (!op.HasData) return false; // Rust would Data.unwrap()-panic here; id arms never see len==2 in this blob.
        var f = new HiiFields();
        var r = new Rd(blob, op.DataOff, op.DataOff + op.DataLen);
        try
        {
            switch (op.Code)
            {
                case 0x01: f.FormId = r.U16(); f.TitleStringId = r.U16(); break; // Form
                case 0x02: f.SubtitlePrompt = r.U16(); f.SubtitleHelp = r.U16(); f.SubtitleFlags = r.U8(); break;
                case 0x03: f.TextPrompt = r.U16(); f.TextHelp = r.U16(); f.TextId = r.U16(); break;
                case 0x04: f.ImageId = r.U16(); break; // Image
                case 0x05: pQuestion7(r, f); pCondGroup(r, f); break; // OneOf
                case 0x06: pQuestion7(r, f); break; // CheckBox
                case 0x07: pQuestion7(r, f); pCondGroup(r, f); break; // Numeric
                case 0x08: pQuestion6(r, f); f.MinSize = r.U16(); f.MaxSize = r.U16(); break; // Password (Rust ifr_password: qf then min/max le_u16, NO Flags byte)
                case 0x09: pOneOfOption(r, f); break;
                case 0x0C: pAction(r, f); break;
                case 0x0D: f.Prompt = r.U16(); f.Help = r.U16(); f.ResetDefaultId = r.U16(); break; // ResetButton
                case 0x0E: pFormSet(r, f); break;
                case 0x0F: pRef(r, f); break;
                case 0x10: case 0x11: f.ErrorStringId = r.U16(); break; // NoSubmitIf / InconsistentIf
                case 0x12: f.EqQuestionId = r.U16(); f.EqValue = r.U16(); break; // EqIdVal
                case 0x13: f.EqQuestionId = r.U16(); f.EqOtherId = r.U16(); break; // EqIdId
                case 0x14: // EqIdValList
                    f.EqQuestionId = r.U16(); f.EqLen = r.U16();
                    f.EqValues = new List<ushort>();
                    for (int k = 0; k < (int)f.EqLen; k++) f.EqValues.Add(r.U16());
                    break;
                case 0x18: f.RuleId = r.U8(); break; // Rule
                case 0x1A: case 0x1B: pQuestion7(r, f); break; // Date / Time
                case 0x1C: pQuestion6(r, f); f.StrMinSize = r.U8(); f.StrMaxSize = r.U8(); f.Flags = r.U8(); break; // String (Rust ifr_string: qf then min/max/flags le_u8)
                case 0x1D: f.U8Val = r.U8(); break;  // Refresh
                case 0x1F: f.U16Val = r.U16(); break; // Animation
                case 0x23: pQuestion6(r, f); f.U8Val = r.U8(); f.Flags = r.U8(); break; // OrderedList (Rust ifr_ordered_list: qf then maxcontainers/flags le_u8)
                case 0x24: f.VsGuid = pGuid(r); f.VsId = r.U16(); f.VsSize = r.U16(); f.VsName = r.TakeName(); break; // VarStore
                case 0x25: f.VsId = r.U16(); f.VsGuid = pGuid(r); break; // VarStoreNameValue
                case 0x26: pVarStoreEfi(r, f); break;
                case 0x27: f.VsDevicePathId = r.U16(); break; // VarStoreDevice
                case 0x2A: f.PlainGuid = pGuid(r); break; // Match
                case 0x2B: case 0x2C: f.VsId = r.U16(); f.VsInfo = r.U16(); f.VsType = r.U8(); break; // Get / Set
                case 0x3F: f.RuleId = r.U8(); break; // RuleRef
                case 0x40: case 0x41: f.EqQuestionId = r.U16(); break; // QuestionRef1 / QuestionRef2
                case 0x42: f.U8Val = r.U8(); break;
                case 0x43: f.U16Val = r.U16(); break;
                case 0x44: f.U32Val = r.U32(); break;
                case 0x45: f.U64Val = r.U64(); break;
                case 0x49: case 0x4C: f.FormatByte = r.U8(); break; // ToString / Find
                case 0x4E: case 0x4F: f.U16Val = r.U16(); break;    // StringRef1 / StringRef2 (StringId)
                case 0x51: pQuestionRef3(r, f); break;
                case 0x59: f.Flags = r.U8(); break;                 // Span
                case 0x5B: f.ResetDefaultId = r.U16(); f.TvValue = pTypeValue(r, f); break; // Default (Rust ifr_default: defaultid le_u16 + ifr_type_value; tag read inside pTypeValue)
                case 0x5C: f.U16Val = r.U16(); f.ResetDefaultId = r.U16(); break; // DefaultStore: NameStringId FIRST, then DefaultId
                case 0x5D: pFormMap(r, f); break;
                case 0x5F: pGuidOp(r, f); break;
                case 0x60: case 0x62: case 0x64: f.PlainGuid = pGuid(r); break; // Security / RefreshId / Match2
                case 0x63: f.WarnStringId = r.U16(); f.WarnTimeout = r.U8(); break; // WarningIf
                default: return true; // no known fields (stack ops, SuppressIf, End, ...) — Ok, nothing collected
            }
        }
        catch (ParseFail) { return false; }
        op.F = f;
        return true;
    }

    // Rust question-op common prefix: psid, hsid, qid, vsid, vsin (5x le_u16) + qf (le_u8) = 11 bytes.
    static void pQuestion6(Rd r, HiiFields f)
    {
        f.Psid = r.U16(); f.Hsid = r.U16(); f.Qid = r.U16(); f.Vsid = r.U16(); f.Vsin = r.U16();
        f.QFlags = r.U8();
    }
    // + f (le_u8): the ops whose Rust parser reads a Flags byte after qf (0x05/0x06/0x07/0x1A/0x1B).
    static void pQuestion7(Rd r, HiiFields f)
    {
        pQuestion6(r, f);
        f.Flags = r.U8();
    }
    static void pCondGroup(Rd r, HiiFields f)
    {
        // cond!(f&3==k, le_uN) x3 groups; only the matching group parses; missing bytes -> Err.
        switch ((f.Flags ?? 0) & 3)
        {
            case 0: f.G0 = r.U8(); f.G1 = r.U8(); f.G2 = r.U8(); f.GrpSize = 1; break;
            case 1: f.G0 = r.U16(); f.G1 = r.U16(); f.G2 = r.U16(); f.GrpSize = 2; break;
            case 2: f.G0 = r.U32(); f.G1 = r.U32(); f.G2 = r.U32(); f.GrpSize = 4; break;
            case 3: f.G0 = (long)r.U64(); f.G1 = (long)r.U64(); f.G2 = (long)r.U64(); f.GrpSize = 8; break;
        }
    }
    static void pOneOfOption(Rd r, HiiFields f)
    {
        // Rust ifr_one_of_option: osid le_u16 + flgs le_u8 + ifr_type_value (tag read inside pTypeValue).
        f.OptionStringId = r.U16();
        f.Flags = r.U8();
        f.TvValue = pTypeValue(r, f);
    }
    static void pAction(Rd r, HiiFields f)
    {
        f.Prompt = r.U16(); f.Help = r.U16();
        f.EqQuestionId = r.U16(); f.Vsid = r.U16(); f.Vsin = r.U16();
        f.QFlags = r.U8();
        int entryLen = r.Rem;
        f.ConfigStringId = entryLen >= 2 ? r.U16() : null; // cond_with_error!(r.len()>=2, le_u16)
    }
    static void pRef(Rd r, HiiFields f)
    {
        f.Psid = r.U16(); f.Hsid = r.U16(); f.Qid = r.U16(); f.Vsid = r.U16(); f.Vsin = r.U16();
        f.QFlags = r.U8();
        int entryLen = r.Rem;
        // All guards test the SAME pre-consumption rest length (Rust peeked r before any consumption).
        f.RefFid = entryLen >= 2 ? r.U16() : null;
        f.RefRQid = entryLen >= 4 ? r.U16() : null;
        f.RefFsg = entryLen >= 20 ? pGuid(r) : null;
        f.RefDpid = entryLen >= 24 ? r.U16() : null;
    }
    static IfrGuidRec? pGuid(Rd r)
    {
        uint d1 = r.U32(); ushort d2 = r.U16(); ushort d3 = r.U16();
        var d4 = new byte[8];
        for (int k = 0; k < 8; k++) d4[k] = r.U8();
        return new IfrGuidRec { D1 = d1, D2 = d2, D3 = d3, D4 = d4 };
    }
    static void pFormSet(Rd r, HiiFields f)
    {
        f.FormSetGuid = pGuid(r);
        f.FsTitle = r.U16();
        f.FsHelp = r.U16();
        if (r.Rem > 0) // empty rest -> flags/guids all None (Ok); non-empty -> flags byte required, then (flags&3) GUIDs
        {
            f.FsFlags = r.U8();
            int n = f.FsFlags.Value & 3;
            f.FsClassGuids = new List<IfrGuidRec>();
            for (int k = 0; k < n; k++) f.FsClassGuids.Add(pGuid(r)); // short -> Err propagates
        }
    }
    static void pVarStoreEfi(Rd r, HiiFields f)
    {
        int entryLen = r.Rem;
        f.VsId = r.U16();
        f.VsGuid = pGuid(r);
        f.VsEfiAttrs = r.U32(); // 22 consumed
        if (entryLen >= 24) f.VsSize = r.U16();
        if (entryLen >= 26) f.VsName = r.TakeName();
    }
    static void pQuestionRef3(Rd r, HiiFields f)
    {
        int entryLen = r.Rem;
        f.RefDpid = entryLen >= 2 ? r.U16() : null;
        f.RefFsg = entryLen >= 18 ? pGuid(r) : null;
    }
    static object? pTypeValue(Rd r, HiiFields f)
    {
        // switch!(le_u8, ...) with default arm Unknown(x) — always Ok. Tag recorded for id-collection arms.
        byte tag = r.U8();
        f.TvTag = tag;
        switch (tag)
        {
            case 0x00: return r.U8();
            case 0x01: return r.U16();
            case 0x02: return r.U32();
            case 0x03: return r.U64();
            case 0x04: return r.U8() != 0;
            case 0x05: return new HiiFields.TimeT { H = r.U8(), M = r.U8(), S = r.U8() };
            case 0x06: return new HiiFields.DateT { Year = r.U16(), Month = r.U8(), Day = r.U8() };
            case 0x07: return r.U16(); // String id
            case 0x08: return null;    // Other
            case 0x09: return null;    // Undefined
            case 0x0A: return r.U16(); // Action id
            case 0x0B: // Buffer = rest
                {
                    int n = r.Rem;
                    var b = new byte[n];
                    Array.Copy(r.B, r.P, b, 0, n);
                    r.Skip(n);
                    return b;
                }
            case 0x0C: return pHiiRef(r);
            default: return null; // Unknown(x)
        }
    }
    static HiiFields.HiiRefRec? pHiiRef(Rd r)
    {
        // hii_ref: each field guarded by the SAME pre-consumption rest length.
        int entryLen = r.Rem;
        var h = new HiiFields.HiiRefRec();
        h.Qid = entryLen >= 2 ? r.U16() : null;
        h.Fid = entryLen >= 4 ? r.U16() : null;
        h.Fsg = entryLen >= 20 ? pGuid(r) : null;
        h.Dpid = entryLen >= 24 ? r.U16() : null;
        return h;
    }
    static void pFormMap(Rd r, HiiFields f)
    {
        f.FmFormId = r.U16();
        f.FmMethods = new List<(ushort, IfrGuidRec)>();
        while (r.Rem >= 18) // method = MethodTitleId u16 + MethodIdentifier guid (18 bytes); short -> loop ends
            f.FmMethods.Add((r.U16(), pGuid(r)));
        if (f.FmMethods.Count == 0) throw new ParseFail("formmap-no-methods"); // many1 of methods: >=1 required
    }
    static void pGuidOp(Rd r, HiiFields f)
    {
        // IfrGuid: Guid + Data=rest (everything after the 16-byte guid).
        f.GuidOpGuid = pGuid(r);
        int n = r.Rem;
        f.GuidRest = Slice(r.B, r.P, n);
        if (n > 0) f.GuidExt = r.B[r.P];
        if (n > 1) f.EdkRest = Slice(r.B, r.P + 1, n - 1);
        f.EdkQuestionId = (n > 3) ? (ushort)(r.B[r.P + 1] | (r.B[r.P + 2] << 8)) : (ushort?)null; // ifr_guid_edk QuestionId
    }
    static byte[] Slice(byte[] b, int off, int len) { var x = new byte[len]; Array.Copy(b, off, x, 0, len); return x; }
}