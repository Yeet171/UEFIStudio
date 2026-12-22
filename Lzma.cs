// Provenance: C# port of the LZMA SDK decoder (LzmaDec.c, Igor Pavlov) - public domain. See THIRD-PARTY-NOTICES.txt item 2.
// Faithful C# port of the LZMA SDK decoder (LzmaDec.c, 2018-02-28, Igor Pavlov, public domain).
// Mirrors CLzmaDec field-for-field: probabilities at the same absolute offsets (probs array
// includes the 1664-slot front padding), uint range-coder arithmetic, identical control flow
// including the early SZ_ERROR_DATA write-back quirks.
//
// Public surface:
//   LzmaDecoder.TryDecode(byte[] rom, int pay, int secEnd) - firmware-section wrapper:
//     props/usize parsing, dic-size rounding, FINISH_ANY, +4-byte Intel-legacy retry,
//     partial-output semantics matching Python's LZMADecompressor(FORMAT_RAW).decompress().
//
// Documented deviations from the C original:
//  - C reads p->tempBuf[0..19] (LZMA_REQUIRED_INPUT_MAX = 20) and may over-read adjacent
//    struct memory on truncated streams; tempBuf is allocated 40 bytes (logical 20) so the
//    over-read hits zeros, and TryDecode pads the input with 20 zero bytes as well.
//  - Decoder state is field-based; range/code/dicPos/processedPos/etc. are fields instead of
//    locals in C. Early SZ_ERROR_DATA paths leave the same mid-function values in the fields
//    that C leaves stale in *p; the wrapper treats any non-OK status as failure, so this is
//    unobservable.
//  - probs is ushort[]; C's CLzmaProb is UInt16/UInt32 by platform.
using System;

namespace BiosEditor;

enum SRes { Ok = 0, ErrorData = 1, ErrorUnsupported = 2, ErrorParam = 3, ErrorFail = 4 }
enum ELzmaFinishMode { Any = 0, End = 1 }
enum ELzmaStatus
{
    NotSpecified = 0,
    FinishedWithMark = 1,
    NotFinished = 2,
    NeedsMoreInput = 3,
    MaybeFinishedWithoutMark = 4
}

sealed class LzmaDecoder
{
    // --- constants (LzmaDec.c:11-115) ---
    const uint kTopValue = 1u << 24;
    const uint kBitModelTotal = 2048;
    const int kNumMoveBits = 5;
    const int LZMA_REQUIRED_INPUT_MAX = 20;
    const int RC_INIT_SIZE = 5; // range-coder init consumes exactly 5 bytes (C: LzmaDec.c)

    // --- probability layout (absolute indices into probs, which carries the 1664-slot padding) ---
    const int A_SpecPos = 0;
    const int A_IsRep0Long = 128;
    const int A_RepLenCoder = 384;
    const int A_LenCoder = 896;
    const int A_IsMatch = 1408;
    const int A_Align = 1664;
    const int A_IsRep = 1680;
    const int A_IsRepG0 = 1692;
    const int A_IsRepG1 = 1704;
    const int A_IsRepG2 = 1716;
    const int A_PosSlot = 1728;
    const int A_Literal = 1984;

    const int NumLenProbs = 512; // 2*(16<<3) + 256
    const int kNumStates = 12;
    const int kNumLitStates = 7;
    const int kStartPosModelIndex = 4;
    const int kEndPosModelIndex = 14;
    const int kNumPosSlotBits = 6;
    const int kNumLenToPosStates = 4;
    const int kLenNumLowSymbols = 8;
    const int kNumAlignBits = 4;
    const int kMatchMinLen = 2;
    const int kMatchSpecLenStart = 274;

    // LzmaDec.c:617-622  kBadRepCode = 0xBFFFFC00
    const uint kBadRepCode = ((0xFFFFFFFFu >> 11) << 10) +
        (((0xFFFFFFFFu - ((0xFFFFFFFFu >> 11) << 10)) >> 11) << 10);

    // --- decoder state (CLzmaDec) ---
    public ushort[] probs = Array.Empty<ushort>();
    public byte[] dic = Array.Empty<byte>();
    public int dicBufSize;
    public uint dicPos;
    public uint processedPos;
    public uint checkDicSize;
    public uint remainLen;          // >274 status codes during init, then pending-match length
    public readonly uint[] reps = new uint[4];
    public uint state;
    // C declares tempBuf[LZMA_REQUIRED_INPUT_MAX] inside CLzmaDec and over-reads adjacent
    // struct memory on truncated streams / single-symbol top-up decodes; the extra 20 zero
    // bytes here make that over-read deterministic (zeros) instead of an IndexOutOfRange.
    public readonly byte[] tempBuf = new byte[LZMA_REQUIRED_INPUT_MAX * 2];
    public int tempBufSize;
    public uint range;
    public uint code;
    public byte[] bufArr = Array.Empty<byte>(); // active input array (src or tempBuf), mirrors p->buf
    public int bufPos;                           // p->buf offset within bufArr
    public int bufLimitPos;                      // exclusive input limit within bufArr

    // --- prop values ---
    int _lc, _lp, _pb;
    uint _dicSize;

    // Decode result
    public bool FinishedWithMark;

    public LzmaDecoder(int lc, int lp, int pb, uint dicSize)
    {
        _lc = lc; _lp = lp; _pb = pb; _dicSize = dicSize;
        probs = new ushort[1984 + (0x300 << (_lc + _lp))];
        dicBufSize = ComputeDicBufSize(dicSize);
        dic = new byte[dicBufSize]; // ComputeDicBufSize(dicSize) >= dicSize always
    }

    // dicBufSize computation, LzmaDec.c:1137-1145
    public static int ComputeDicBufSize(uint dicSize)
    {
        uint mask = (1u << 12) - 1;
        if (dicSize >= (1u << 30)) mask = (1u << 22) - 1;
        else if (dicSize >= (1u << 22)) mask = (1u << 20) - 1;
        long buf = ((long)dicSize + mask) & ~(long)mask;
        if (buf < dicSize) buf = dicSize;
        return (int)buf;
    }

    public void Init()
    {
        dicPos = 0;
        // LzmaDec_InitDicAndState(initDic=True, initState=True)
        tempBufSize = 0;
        processedPos = 0;
        checkDicSize = 0;
        remainLen = (uint)(kMatchSpecLenStart + 2); // 276
        for (int i = 0; i < 4; i++) reps[i] = 1;
        state = 0;
        FinishedWithMark = false;
    }

    public static uint ReadLE32(byte[] b, int off) =>
        (uint)b[off] | ((uint)b[off + 1] << 8) | ((uint)b[off + 2] << 16) | ((uint)b[off + 3] << 24);

    public static ulong ReadLE64(byte[] b, int off) =>
        (ulong)b[off] | ((ulong)b[off + 1] << 8) | ((ulong)b[off + 2] << 16) | ((ulong)b[off + 3] << 24)
        | ((ulong)b[off + 4] << 32) | ((ulong)b[off + 5] << 40) | ((ulong)b[off + 6] << 48) | ((ulong)b[off + 7] << 56);

    // =====================================================================
    //  Range-coder bit primitives
    // =====================================================================

    // Diagnostic: (absolute prob idx, bit) for every GetBit on the real decode path.
    // The CHECK family (GetBitCheck/DummyCore) is speculative and never updates probs, so
    // it is deliberately NOT logged. Program.cs maps idx into encoder (tag, off) space.
    public static Action<int, int>? RcBitLog;

    // GET_BIT: returns 0/1. Reads ttt BEFORE normalize (C macro order).
    int GetBit(int idx)
    {
        ushort ttt = probs[idx];
        if (range < kTopValue)
        {
            range <<= 8;
            code = (code << 8) | bufArr[bufPos++];
        }
        uint bound = (range >> 11) * ttt;
        if (code < bound)
        {
            range = bound;
            probs[idx] = (ushort)(ttt + ((kBitModelTotal - ttt) >> kNumMoveBits));
            RcBitLog?.Invoke(idx, 0);
            return 0;
        }
        range -= bound;
        code -= bound;
        probs[idx] = (ushort)(ttt - (ttt >> kNumMoveBits));
        RcBitLog?.Invoke(idx, 1);
        return 1;
    }

    // GET_BIT_CHECK: 0/1, or -1 if input exhausted before the normalize read.
    // Never writes probs (CHECK family).
    int GetBitCheck(int idx)
    {
        ushort ttt = probs[idx];
        if (range < kTopValue)
        {
            if (bufPos >= bufLimitPos) return -1;
            range <<= 8;
            code = (code << 8) | bufArr[bufPos++];
        }
        uint bound = (range >> 11) * ttt;
        if (code < bound)
        {
            range = bound;
            return 0;
        }
        range -= bound;
        code -= bound;
        return 1;
    }

    // TREE_GET_BIT / TREE_DECODE (probs, limit) -> symbol value
    int TreeDecode(int probBase, int limit)
    {
        int i = 1;
        do { i = (i << 1) + GetBit(probBase + i); } while (i < limit);
        return i - limit;
    }

    // TREE_6_DECODE -> 0..63
    int Tree6Decode(int probBase)
    {
        int i = 1;
        for (int k = 0; k < 6; k++) i = (i << 1) + GetBit(probBase + i);
        return i - 0x40;
    }

    // CHECK variants: -1 on exhaustion
    int TreeDecodeCheck(int probBase, int limit)
    {
        int i = 1;
        do
        {
            int b = GetBitCheck(probBase + i);
            if (b < 0) return -1;
            i = (i << 1) + b;
        } while (i < limit);
        return i - limit;
    }

    int Tree6DecodeCheck(int probBase)
    {
        int i = 1;
        for (int k = 0; k < 6; k++)
        {
            int b = GetBitCheck(probBase + i);
            if (b < 0) return -1;
            i = (i << 1) + b;
        }
        return i - 0x40;
    }

    // =====================================================================
    //  DecodeReal (LzmaDec.c:217-586).  limit = absolute output limit in dic.
    //  Input: bufArr[bufPos..bufLimitPos).  Returns 0 = SZ_OK, 1 = SZ_ERROR_DATA.
    // =====================================================================
    public int DecodeReal(uint limit)
    {
        byte[] dic = this.dic;
        int dbs = dicBufSize;
        int lc = _lc;
        uint pbMask = (1u << _pb) - 1;
        uint lpMask = (0x100u << _lp) - (0x100u >> lc);

        uint len = 0; // local; initialized once, never reset on literal/rep0Long continues

        do
        {
            int posState = (int)((processedPos & pbMask) << 4);
            int probMatch = A_IsMatch + posState + (int)state;
            if (GetBit(probMatch) == 0)
            {
                // ---- LITERAL ----
                int probLit = A_Literal;
                if (processedPos != 0 || checkDicSize != 0)
                {
                    int prevIdx = dicPos == 0 ? dbs - 1 : (int)dicPos - 1;
                    uint ctx = ((processedPos << 8) + (uint)dic[prevIdx]) & lpMask;
                    probLit += (int)((ctx << lc) * 3);
                }
                processedPos++;
                if (state < kNumLitStates)
                {
                    state -= state < 4 ? state : 3;
                    int symbol = 1;
                    for (int i = 0; i < 8; i++) symbol = (symbol << 1) + GetBit(probLit + symbol);
                    dic[dicPos++] = (byte)symbol;
                    SymLog?.Invoke($"LIT n {processedPos - 1} {symbol & 255}");
                }
                else
                {
                    int matchByte = dic[(int)(dicPos - reps[0] + (dicPos < reps[0] ? (uint)dbs : 0))];
                    int mb0 = matchByte;
                    int offs = 0x100;
                    state -= state < 10 ? 3u : 6u;
                    int symbol = 1;
                    for (int i = 0; i < 8; i++)
                    {
                        matchByte += matchByte;
                        int bit = offs;
                        offs &= matchByte;
                        int pIdx = probLit + offs + bit + symbol;
                        if (GetBit(pIdx) == 0) { symbol <<= 1; offs ^= bit; }
                        else symbol = (symbol << 1) + 1;
                    }
                    dic[dicPos++] = (byte)symbol;
                    SymLog?.Invoke($"LIT m {processedPos - 1} {symbol & 255} mb={mb0}");
                }
                continue;
            }

            // ---- match / rep path (IsMatch=1 already applied by GetBit) ----
            if (GetBit(A_IsRep + (int)state) == 0)
            {
                // new match: state += kNumStates; len tree on LenCoder
                state += kNumStates;
                len = (uint)DecodeLenTree(A_LenCoder, posState);
            }
            else
            {
                // rep path
                uint distance;
                int repG = 0;
                if (GetBit(A_IsRepG0 + (int)state) == 0)
                {
                    if (GetBit(A_IsRep0Long + posState + (int)state) == 0)
                    {
                        // short rep: copy one byte, no length coding
                        SymLog?.Invoke($"REP0L {processedPos} {reps[0]}");
                        dic[dicPos] = dic[(int)(dicPos - reps[0] + (dicPos < reps[0] ? (uint)dbs : 0))];
                        dicPos++;
                        processedPos++;
                        state = state < kNumLitStates ? 9u : 11u;
                        continue;
                    }
                    // IsRep0Long=1: fall through to rep length coding
                }
                else if (GetBit(A_IsRepG1 + (int)state) == 0)
                {
                    // rep1 case (C: LzmaDec.c:345-349, 367-368): ONLY rep1=rep0; rep0=distance.
                    // rep2 / rep3 must stay UNTOUCHED (the old code overwrote reps[2] here,
                    // corrupting rep history — latent while all reps equal 1 at stream start).
                    repG = 1;
                    distance = reps[1];
                    reps[1] = reps[0];
                    reps[0] = distance;
                }
                else if (GetBit(A_IsRepG2 + (int)state) == 0)
                {
                    // rep2 case (C: LzmaDec.c:353-357, 365, 367-368): rep2=rep1; rep1=rep0;
                    // rep0=distance. rep3 stays UNTOUCHED.
                    repG = 2;
                    distance = reps[2];
                    reps[2] = reps[1];
                    reps[1] = reps[0];
                    reps[0] = distance;
                }
                else
                {
                    repG = 3;
                    distance = reps[3];
                    reps[3] = reps[2];
                    reps[2] = reps[1];
                    reps[1] = reps[0];
                    reps[0] = distance;
                }
                state = state < kNumLitStates ? 8u : 11u;
                len = (uint)DecodeLenTree(A_RepLenCoder, posState);
                SymLog?.Invoke($"REP {repG} {processedPos} len={len + 2} D={reps[0]}");
            }

            // ---- match tail ----
            if (state >= kNumStates)
            {
                uint distance;
                int lenToPos = len < kNumLenToPosStates ? (int)len : kNumLenToPosStates - 1;
                distance = (uint)Tree6Decode(A_PosSlot + (lenToPos << kNumPosSlotBits));
                if (distance >= kStartPosModelIndex)
                {
                    uint posSlot = distance;
                    int numDirectBits = (int)((distance >> 1) - 1);
                    distance = 2u | (distance & 1u);
                    if (posSlot < kEndPosModelIndex)
                    {
                        distance <<= numDirectBits;
                        int probP = A_SpecPos;
                        int m = 1;
                        distance++;
                        do
                        {
                            // REV_BIT_VAR: asymmetric m update
                            int b = GetBit(probP + (int)distance);
                            if (b == 0) { distance += (uint)m; m += m; }
                            else { m += m; distance += (uint)m; }
                        } while (--numDirectBits != 0);
                        distance -= (uint)m;
                    }
                    else
                    {
                        numDirectBits -= kNumAlignBits;
                        do
                        {
                            // NORMALIZE
                            if (range < kTopValue) { range <<= 8; code = (code << 8) | bufArr[bufPos++]; }
                            range >>= 1;
                            code -= range;
                            uint t = 0u - (code >> 31);
                            distance = (distance << 1) + (t + 1);
                            code += range & t;
                        } while (--numDirectBits != 0);
                        int probP = A_Align;
                        distance <<= kNumAlignBits;
                        // REV_BIT_CONST x3 + REV_BIT_LAST (walk running tree index ai)
                        int ai = 1;
                        int b;
                        b = GetBit(probP + ai); ai += b == 0 ? 1 : 2;
                        b = GetBit(probP + ai); ai += b == 0 ? 2 : 4;
                        b = GetBit(probP + ai); ai += b == 0 ? 4 : 8;
                        b = GetBit(probP + ai); if (b == 0) ai -= 8;
                        distance |= (uint)ai;
                        if (distance == 0xFFFFFFFF)
                        {
                            // end marker: skip copy, remainLen=274
                            SymLog?.Invoke("END");
                            len = kMatchSpecLenStart;
                            state -= kNumStates;
                            break;
                        }
                    }
                }
                // rep shift + state update + distance validity check
                reps[3] = reps[2];
                reps[2] = reps[1];
                reps[1] = reps[0];
                reps[0] = distance + 1;
                SymLog?.Invoke($"NEW {processedPos} len={len + 2} D={distance + 1}");
                state = state < kNumStates + kNumLitStates ? (uint)kNumLitStates : (uint)(kNumLitStates + 3);
                uint distCheck = checkDicSize == 0 ? processedPos : checkDicSize;
                if (distance >= distCheck) return (int)SRes.ErrorData;
            }

            // ---- copy ----
            len += kMatchMinLen;
            uint rem = limit - dicPos;
            if (rem == 0) return (int)SRes.ErrorData;
            uint curLen = rem < len ? rem : len;
            int pos = (int)(dicPos - reps[0] + (dicPos < reps[0] ? (uint)dbs : 0));
            processedPos += curLen;
            len -= curLen;
            if (curLen <= (uint)(dbs - pos))
            {
                int start = (int)dicPos;
                int srcOff = pos - start;
                int end = start + (int)curLen;
                dicPos = (uint)end;
                for (int d = start; d < end; d++) dic[d] = dic[d + srcOff];
            }
            else
            {
                int p2 = pos;
                uint n = curLen;
                do
                {
                    dic[(int)dicPos++] = dic[p2];
                    if (++p2 == dbs) p2 = 0;
                } while (--n != 0);
            }
        } while (dicPos < limit && bufPos < bufLimitPos);

        // trailing NORMALIZE (may read one byte past bufLimitPos; input is padded)
        if (range < kTopValue) { range <<= 8; code = (code << 8) | bufArr[bufPos++]; }

        remainLen = len;
        return (int)SRes.Ok;
    }

    // Length tree shared by LenCoder / RepLenCoder (LzmaDec.c:407-441)
    int DecodeLenTree(int probBase, int posState)
    {
        // LenChoice
        if (GetBit(probBase) == 0)
        {
            int probLen = probBase + posState; // LenLow + GET_LEN_STATE; tree indices probLen+len
            int len = 1;
            for (int i = 0; i < 3; i++) len = (len << 1) + GetBit(probLen + len);
            return len - 8;
        }
        // LenChoice2
        if (GetBit(probBase + 8) == 0)
        {
            int probLen = probBase + posState + 8; // LenLow + GET_LEN_STATE + (1<<kLenNumLowBits)
            int len = 1;
            for (int i = 0; i < 3; i++) len = (len << 1) + GetBit(probLen + len);
            return len; // [8,15], no subtract
        }
        // LenHigh
        int lenHi = TreeDecode(probBase + 256, 256);
        return lenHi + kLenNumLowSymbols * 2;
    }

    // =====================================================================
    //  WriteRem (LzmaDec.c:588-614)
    // =====================================================================
    public void WriteRem(uint limit)
    {
        if (remainLen != 0 && remainLen < kMatchSpecLenStart)
        {
            byte[] dic = this.dic;
            uint dicPos = this.dicPos;
            int dbs = dicBufSize;
            uint len = remainLen;
            uint rep0 = reps[0];
            uint rem = limit - dicPos;
            if (rem < len) len = rem;
            if (checkDicSize == 0 && _dicSize - processedPos <= len) checkDicSize = _dicSize;
            processedPos += len;
            remainLen -= len;
            while (len != 0)
            {
                len--;
                dic[dicPos] = dic[(int)(dicPos - rep0 + (dicPos < rep0 ? (uint)dbs : 0))];
                dicPos++;
            }
            this.dicPos = dicPos;
        }
    }

    // =====================================================================
    //  DecodeReal2 (LzmaDec.c:624-650)
    // =====================================================================
    public int DecodeReal2(uint limit)
    {
        do
        {
            uint limit2 = limit;
            if (checkDicSize == 0)
            {
                uint rem = _dicSize - processedPos;
                if (limit - dicPos > rem) limit2 = dicPos + rem;
                if (processedPos == 0 && code >= kBadRepCode) return (int)SRes.ErrorData;
            }
            if (DecodeReal(limit2) != 0) return (int)SRes.ErrorData;
            if (checkDicSize == 0 && processedPos >= _dicSize) checkDicSize = _dicSize;
            WriteRem(limit);
        } while (dicPos < limit && bufPos < bufLimitPos && remainLen < kMatchSpecLenStart);
        return 0;
    }

    // =====================================================================
    //  TryDummy (LzmaDec.c:660-850): lookahead decode of ONE symbol without
    //  committing state.  Returns DUMMY_LIT(1)/DUMMY_MATCH(2)/DUMMY_REP(3),
    //  or 0 (DUMMY_ERROR) on input exhaustion.  probs are never written;
    //  range/code/buffer position are saved and restored.
    // =====================================================================
    const int DUMMY_LIT = 1, DUMMY_MATCH = 2, DUMMY_REP = 3;

    public int TryDummy(byte[] arr, int pos, int len)
    {
        uint svRange = range, svCode = code;
        byte[] svArr = bufArr;
        int svPos = bufPos, svLimit = bufLimitPos;

        bufArr = arr;
        bufPos = pos;
        bufLimitPos = pos + len;

        int res = DummyCore();

        range = svRange;
        code = svCode;
        bufArr = svArr;
        bufPos = svPos;
        bufLimitPos = svLimit;
        return res;
    }

    int DummyCore()
    {
        // state is LOCAL in C (mutations 0/12 never written back)
        int st = (int)state;
        int posState = (int)((processedPos & ((1u << _pb) - 1)) << 4);

        int probMatch = A_IsMatch + posState + st;
        int res;
        int b0 = GetBitCheck(probMatch);
        if (b0 < 0) return 0;
        if (b0 == 0)
        {
            // ---- LITERAL ----
            int probLit = A_Literal;
            if (checkDicSize != 0 || processedPos != 0)
            {
                int prevIdx = dicPos == 0 ? dicBufSize - 1 : (int)dicPos - 1;
                uint ctx = ((processedPos & ((1u << _lp) - 1)) << _lc) + ((uint)dic[prevIdx] >> (8 - _lc));
                probLit += (int)(0x300u * ctx);
            }
            if (st < kNumLitStates)
            {
                int symbol = 1;
                for (int i = 0; i < 8; i++)
                {
                    int b = GetBitCheck(probLit + symbol);
                    if (b < 0) return 0;
                    symbol = (symbol << 1) + b;
                }
            }
            else
            {
                int matchByte = dic[(int)(dicPos - reps[0] + (dicPos < reps[0] ? (uint)dicBufSize : 0))];
                int offs = 0x100;
                int symbol = 1;
                for (int i = 0; i < 8; i++)
                {
                    matchByte += matchByte;
                    int bit = offs;
                    offs &= matchByte;
                    int b = GetBitCheck(probLit + offs + bit + symbol);
                    if (b < 0) return 0;
                    if (b == 0) { symbol <<= 1; offs ^= bit; }
                    else symbol = (symbol << 1) + 1;
                }
            }
            res = DUMMY_LIT;
        }
        else
        {
            // ---- match / rep ----
            int b1 = GetBitCheck(A_IsRep + st);
            if (b1 < 0) return 0;
            int len;
            int resMatch;
            if (b1 == 0)
            {
                // new match: local state = 0, length tree on LenCoder
                st = 0;
                len = DummyLenTree(A_LenCoder, posState);
                if (len < 0) return 0;
                resMatch = DUMMY_MATCH;
            }
            else
            {
                // rep chain (uses ORIGINAL st)
                int g0 = GetBitCheck(A_IsRepG0 + st);
                if (g0 < 0) return 0;
                if (g0 == 0)
                {
                    int rl = GetBitCheck(A_IsRep0Long + posState + st);
                    if (rl < 0) return 0;
                    if (rl == 0)
                    {
                        // UPDATE_0_CHECK; NORMALIZE_CHECK; return DUMMY_REP (early)
                        if (range < kTopValue)
                        {
                            if (bufPos >= bufLimitPos) return 0;
                            range <<= 8;
                            code = (code << 8) | bufArr[bufPos++];
                        }
                        return DUMMY_REP;
                    }
                }
                else
                {
                    int g1 = GetBitCheck(A_IsRepG1 + st);
                    if (g1 < 0) return 0;
                    if (g1 != 0)
                    {
                        int g2 = GetBitCheck(A_IsRepG2 + st);
                        if (g2 < 0) return 0;
                    }
                }
                st = kNumStates; // 12, AFTER the g0/g1/g2 chain (chain used original st)
                len = DummyLenTree(A_RepLenCoder, posState);
                if (len < 0) return 0;
                resMatch = DUMMY_REP;
            }

            // ---- posSlot: C gates on `state < 4`; st is 0 (new match) or 12 (rep) ----
            if (st < kNumLenToPosStates)
            {
                int lenToPos = len < kNumLenToPosStates - 1 ? len : kNumLenToPosStates - 1;
                int posSlot = Tree6DecodeCheck(A_PosSlot + (lenToPos << kNumPosSlotBits));
                if (posSlot < 0) return 0;
                if (posSlot >= kStartPosModelIndex)
                {
                    int ndb = (posSlot >> 1) - 1;
                    int probP;
                    if (posSlot < kEndPosModelIndex)
                    {
                        probP = A_SpecPos + ((2 | (posSlot & 1)) << ndb);
                    }
                    else
                    {
                        ndb -= kNumAlignBits;
                        do
                        {
                            if (range < kTopValue)
                            {
                                if (bufPos >= bufLimitPos) return 0;
                                range <<= 8;
                                code = (code << 8) | bufArr[bufPos++];
                            }
                            range >>= 1;
                            code -= range & (((code - range) >> 31) - 1);
                        } while (--ndb != 0);
                        probP = A_Align;
                        ndb = kNumAlignBits;
                    }
                    // REV_BIT_CHECK: asymmetric i/m updates, no prob writes
                    int i = 1, m = 1;
                    do
                    {
                        int bb = GetBitCheck(probP + i);
                        if (bb < 0) return 0;
                        if (bb == 0) { i += m; m += m; }
                        else { m += m; i += m; }
                    } while (--ndb != 0);
                }
            }
            res = resMatch;
        }

        // shared tail (C: NORMALIZE_CHECK; return res)
        if (range < kTopValue)
        {
            if (bufPos >= bufLimitPos) return 0;
            range <<= 8;
            code = (code << 8) | bufArr[bufPos++];
        }
        return res;
    }

    // TREE_DECODE_CHECK on the length tree (C: LzmaDec_TryDummy lines 771-802)
    int DummyLenTree(int probBase, int posState)
    {
        int b = GetBitCheck(probBase); // LenChoice
        if (b < 0) return -1;
        int probLen, offset, limit;
        if (b == 0)
        {
            probLen = probBase + posState;
            offset = 0;
            limit = 8;
        }
        else
        {
            b = GetBitCheck(probBase + 8); // LenChoice2
            if (b < 0) return -1;
            if (b == 0)
            {
                probLen = probBase + posState + 8;
                offset = kLenNumLowSymbols; // 8
                limit = 8;
            }
            else
            {
                probLen = probBase + 256; // LenHigh tree
                offset = 16;
                limit = 1 << 8;
            }
        }
        int len = TreeDecodeCheck(probLen, limit);
        if (len < 0) return -1;
        return len + offset;
    }

    // =====================================================================
    //  DecodeToDic (LzmaDec.c:875-1019)
    // =====================================================================
    public SRes DecodeToDic(int dicLimit, byte[] src, int srcStart, int srcLen,
        ELzmaFinishMode finishMode, out ELzmaStatus status, out int srcLenUsed)
    {
        status = ELzmaStatus.NotSpecified;
        srcLenUsed = 0;
        int srcPos = srcStart;
        int inSize = srcLen;

        if (remainLen > kMatchSpecLenStart)
        {
            // range-coder init (C: LzmaDec.c:883-914): first byte must be 0, next 4 bytes
            // are the init code (assembled big-endian). Fill ONLY RC_INIT_SIZE=5 bytes —
            // the remaining input must stay in src for the main decode loop.
            for (; inSize > 0 && tempBufSize < RC_INIT_SIZE; )
            {
                tempBuf[tempBufSize++] = src[srcPos++];
                srcLenUsed++;
                inSize--;
            }
            if (tempBufSize != 0 && tempBuf[0] != 0)
                return SRes.ErrorData;
            if (tempBufSize < RC_INIT_SIZE)
            {
                status = ELzmaStatus.NeedsMoreInput;
                return SRes.Ok;
            }
            code = ((uint)tempBuf[1] << 24) | ((uint)tempBuf[2] << 16) |
                ((uint)tempBuf[3] << 8) | tempBuf[4];
            range = 0xFFFFFFFF;
            tempBufSize = 0;
            if (remainLen > kMatchSpecLenStart + 1)
            {
                for (int i = 0; i < probs.Length; i++)
                    probs[i] = (ushort)(kBitModelTotal >> 1);
                reps[0] = reps[1] = reps[2] = reps[3] = 1;
                state = 0;
            }
            remainLen = 0;
        }

        WriteRem((uint)dicLimit);

        while (remainLen != kMatchSpecLenStart)
        {
            int checkEndMarkNow = 0;
            if (dicPos >= (uint)dicLimit)
            {
                if (remainLen == 0 && code == 0)
                {
                    status = ELzmaStatus.MaybeFinishedWithoutMark;
                    return SRes.Ok;
                }
                if (finishMode == ELzmaFinishMode.Any)
                {
                    status = ELzmaStatus.NotFinished;
                    return SRes.Ok;
                }
                if (remainLen != 0)
                {
                    status = ELzmaStatus.NotFinished;
                    return SRes.ErrorData;
                }
                checkEndMarkNow = 1;
            }

            if (tempBufSize == 0)
            {
                int limitPos;
                if (inSize < LZMA_REQUIRED_INPUT_MAX || checkEndMarkNow != 0)
                {
                    int dummyRes = TryDummy(src, srcPos, inSize);
                    if (dummyRes == 0)
                    {
                        Array.Copy(src, srcPos, tempBuf, 0, inSize);
                        tempBufSize = inSize;
                        srcLenUsed += inSize;
                        status = ELzmaStatus.NeedsMoreInput;
                        return SRes.Ok;
                    }
                    if (checkEndMarkNow != 0 && dummyRes != DUMMY_MATCH)
                    {
                        status = ELzmaStatus.NotFinished;
                        return SRes.ErrorData;
                    }
                    limitPos = srcPos; // C: p->bufLimit = src -> single-symbol decode pass
                }
                else
                {
                    limitPos = srcPos + inSize - LZMA_REQUIRED_INPUT_MAX;
                }
                bufArr = src;
                bufPos = srcPos;
                bufLimitPos = limitPos;
                if (DecodeReal2((uint)dicLimit) != 0)
                    return SRes.ErrorData;
                int processed = bufPos - srcPos;
                srcLenUsed += processed;
                srcPos += processed;
                inSize -= processed;
            }
            else
            {
                // top tempBuf up to 20 bytes from src, then decode a single symbol from tempBuf
                int rem = tempBufSize;
                int lookAhead = 0;
                while (rem < LZMA_REQUIRED_INPUT_MAX && lookAhead < inSize)
                    tempBuf[rem++] = src[srcPos + lookAhead++];
                tempBufSize = rem;
                if (rem < LZMA_REQUIRED_INPUT_MAX || checkEndMarkNow != 0)
                {
                    int dummyRes = TryDummy(tempBuf, 0, rem);
                    if (dummyRes == 0)
                    {
                        srcLenUsed += lookAhead;
                        status = ELzmaStatus.NeedsMoreInput;
                        return SRes.Ok;
                    }
                    if (checkEndMarkNow != 0 && dummyRes != DUMMY_MATCH)
                    {
                        status = ELzmaStatus.NotFinished;
                        return SRes.ErrorData;
                    }
                }
                // C passes p->buf (== start of tempBuf) as the limit: single-symbol pass
                bufArr = tempBuf;
                bufPos = 0;
                bufLimitPos = 0;
                if (DecodeReal2((uint)dicLimit) != 0)
                    return SRes.ErrorData;
                int kkk = bufPos; // bytes consumed from tempBuf (C: p->buf - p->tempBuf)
                if (rem < kkk)
                    return SRes.ErrorFail;
                rem -= kkk;
                if (lookAhead < rem)
                    return SRes.ErrorFail;
                lookAhead -= rem;
                srcLenUsed += lookAhead;
                srcPos += lookAhead;
                inSize -= lookAhead;
                tempBufSize = 0;
            }
        }

        if (code != 0)
            return SRes.ErrorData;
        status = ELzmaStatus.FinishedWithMark;
        FinishedWithMark = true;
        return SRes.Ok;
    }

    // =====================================================================
    //  DecodeToBuf (LzmaDec.c:1022-1060): chunked output so the dic can wrap
    //  when the requested output exceeds dicBufSize (needed: usz can be ~33 MB).
    // =====================================================================
    public SRes DecodeToBuf(byte[] dest, int destStart, int outSize, byte[] src, int srcStart,
        int srcLen, ELzmaFinishMode finishMode, out ELzmaStatus status,
        out int destLenUsed, out int srcLenUsed)
    {
        status = ELzmaStatus.NotSpecified;
        destLenUsed = 0;
        srcLenUsed = 0;
        int destPos = destStart;
        int srcPos = srcStart;
        int inRemain = srcLen;
        int outRemain = outSize;

        for (;;)
        {
            int inSizeCur = inRemain;
            if (dicPos == (uint)dicBufSize)
                dicPos = 0;
            int dicPos0 = (int)dicPos;
            int dicLimit;
            ELzmaFinishMode curFinishMode;
            if (outRemain > dicBufSize - dicPos0)
            {
                dicLimit = dicBufSize;
                curFinishMode = ELzmaFinishMode.Any;
            }
            else
            {
                dicLimit = dicPos0 + outRemain;
                curFinishMode = finishMode;
            }
            ELzmaStatus st;
            int used;
            SRes res = DecodeToDic(dicLimit, src, srcPos, inSizeCur, curFinishMode, out st, out used);
            status = st;
            srcPos += used;
            inRemain -= used;
            srcLenUsed += used;
            int copied = (int)dicPos - dicPos0;
            Array.Copy(dic, dicPos0, dest, destPos, copied);
            destPos += copied;
            outRemain -= copied;
            destLenUsed += copied;
            if (res != SRes.Ok)
                return res;
            if (copied == 0 || outRemain == 0)
                return SRes.Ok;
        }
    }

    // =====================================================================
    //  Firmware-section wrapper
    // =====================================================================
    // Decodes one LZMA-compressed FFS section payload from a ROM image.
    //   pay    - offset of the compressed payload (right after the 13-byte section header)
    //   secEnd - end offset of the section (the stream may be shorter than secEnd - pay - 13)
    // Returns the decompressed bytes, or null if the stream is not decodable LZMA.
    // The stream is padded with 20 zero bytes: C relies on adjacent heap memory there.
    // Diagnostics: partial output of the last FAILED TryDecode attempt (valid only while
    // the failure is inside the first dic chunk, i.e. dicPos never wrapped).
    public static byte[]? LastPartial;
    public static int LastPartialUsed;
    /// <summary>Optional per-symbol trace (debug). One line per decoded symbol.</summary>
    public static Action<string>? SymLog;

    public static byte[]? TryDecode(byte[] rom, int pay, int secEnd)
    {
        if (pay + 13 > secEnd || pay + 13 > rom.Length)
            return null;
        int props = rom[pay];
        if (props >= 225)
            return null;
        uint dicRaw = ReadLE32(rom, pay + 1);
        ulong usz = ReadLE64(rom, pay + 5);
        if (usz == 0)
            return Array.Empty<byte>();
        if (usz > int.MaxValue)
            return null;
        int uszI = (int)usz;
        int lc = props % 9;
        int lp = (props / 9) % 5;
        int pb = props / 45;
        uint dicSize = dicRaw < 4096 ? (uint)4096 : dicRaw;

        int streamEnd = Math.Min(secEnd, rom.Length);
        int streamLen = streamEnd - (pay + 13);
        if (streamLen < 0)
            return null;

        byte[] input = new byte[streamLen + LZMA_REQUIRED_INPUT_MAX];
        Array.Copy(rom, pay + 13, input, 0, streamLen);

        var dec = new LzmaDecoder(lc, lp, pb, dicSize);
        dec.Init();
        byte[] dest = new byte[uszI];
        SRes res = dec.DecodeToBuf(dest, 0, uszI, input, 0, streamLen,
            ELzmaFinishMode.Any, out ELzmaStatus status, out int destUsed, out int srcUsed);

        if (res != SRes.Ok)
        {
            int partial = (int)Math.Min((long)dec.dicPos, (long)dec.dicBufSize);
            LastPartial = dec.dic.AsSpan(0, partial).ToArray();
            LastPartialUsed = partial;
            Console.Error.WriteLine(
                $"TryDecode @0x{pay:X}: DecodeToBuf -> {res} (status {status}) after " +
                $"out {destUsed:N0}/{uszI}, src {srcUsed:N0}/{streamLen}; " +
                $"dicPos={dec.dicPos} processedPos={dec.processedPos} bufPos={dec.bufPos} " +
                $"remainLen={dec.remainLen} range=0x{dec.range:X8} code=0x{dec.code:X8}");
            // Intel-legacy retry: some old compressors leave a 4-byte prefix (uefitool common/utility.cpp)
            int pay2 = pay + 4;
            if (pay2 + 13 <= streamEnd && rom[pay2] < 225)
            {
                uint dicRaw2 = ReadLE32(rom, pay2 + 1);
                ulong usz2 = ReadLE64(rom, pay2 + 5);
                if (usz2 > 0 && usz2 <= (ulong)int.MaxValue)
                {
                    int streamLen2 = streamEnd - (pay2 + 13);
                    if (streamLen2 >= 0)
                    {
                        byte[] input2 = new byte[streamLen2 + LZMA_REQUIRED_INPUT_MAX];
                        Array.Copy(rom, pay2 + 13, input2, 0, streamLen2);
                        int lc2 = rom[pay2] % 9;
                        int lp2 = (rom[pay2] / 9) % 5;
                        int pb2 = rom[pay2] / 45;
                        uint dicSize2 = dicRaw2 < 4096 ? (uint)4096 : dicRaw2;
                        var dec2 = new LzmaDecoder(lc2, lp2, pb2, dicSize2);
                        dec2.Init();
                        byte[] dest2 = new byte[(int)usz2];
                        SRes res2 = dec2.DecodeToBuf(dest2, 0, (int)usz2, input2, 0, streamLen2,
                            ELzmaFinishMode.Any, out _, out int destUsed2, out _);
                        if (res2 == SRes.Ok)
                        {
                            if (destUsed2 != (int)usz2)
                                Console.Error.WriteLine($"TryDecode @0x{pay2:X}: legacy retry decoded {destUsed2} of {usz2} bytes");
                            return destUsed2 == (int)usz2 ? dest2 : dest2.AsSpan(0, destUsed2).ToArray();
                        }
                    }
                }
            }
            return null;
        }

        if (destUsed != uszI)
            Console.Error.WriteLine($"TryDecode @0x{pay:X}: decoded {destUsed} of {uszI} bytes (status {status})");
        return destUsed == uszI ? dest : dest.AsSpan(0, destUsed).ToArray();
    }
}