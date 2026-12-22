// Provenance: settled against 7-Zip 26.02 LzmaDec.c + LzmaEnc.c (Igor Pavlov, public domain). See THIRD-PARTY-NOTICES.txt items 1-2.
using System.Numerics;

namespace BiosEditor;

/// <summary>
/// LZMA1 encoder — exact mirror of LzmaDecoder (the format spec).
///
/// Contract (settled against LzmaDec.c + LzmaEnc.c + the project decoder + 7-Zip):
///  - Range encoder: SDK form. ShiftLow verbatim (ulong Low, cache/cacheSize carry
///    propagation), branch-version RC_BIT, RC_NORM after EVERY bit (including direct
///    bits), FlushData = 5x ShiftLow, EncodeDirectBits MSB-first.
///  - Probability layout identical to LzmaDecoder (A_* constants), init 1024,
///    ushort[1984 + (0x300 << (lc+lp))].
///  - Reverse trees (align + specPos): UNIFIED REV_BIT-form mirror —
///      idx = startIdx; m = 1;
///      for k = 0..numBits-2: b = (V >> k) & 1 (LSB-FIRST, first bit = weight 1);
///          EncodeBit(base + idx, b); idx += (b == 0 ? m : 2*m); m <<= 1;
///      EncodeBit(base + idx, (V >> (numBits-1)) & 1);   // last bit: no idx update
///    Align: base=A_Align, startIdx=1, V=align(0..15), numBits=4.
///    specPos tree case: base=A_SpecPos, startIdx=1+baseB, V=T-baseB, numBits=ndb.
///  - Len trees (low/mid/high): plain binary descent i=(i<<1)+b, MSB-first.
///  - posSlot Tree6 + direct-bits direct case: slot formula verified contiguous
///    (slot12:[64,95] 13:[96,127] 14:[128,191] 15:[192,255]).
///  - Rep-distance selection: D==reps[0] -> IsRepG0=0 (+IsRep0Long 0=short/1=len);
///    D==reps[1] -> IsRepG0=1,IsRepG1=0, rotate reps[1]<->reps[0]; reps[2]/[3] untouched;
///    D==reps[2] -> rotate reps[2]->[1]->[0]; reps[3] untouched; D==reps[3] -> full rotation.
///    All rep bit indices use the OLD state. Short rep = len 1, no len tree, state=old<7?9:11.
///  - New-match tail state: state = oldS<7 ? 7 : 10.
///  - End marker: IsMatch=1, IsRep=0 (old state), new-match len tree (A_LenCoder) treeVal=0,
///    Tree6(slot=63) at A_PosSlot+0, 26 direct all-ones bits, align all-ones.
///  - checkDicSize is NOT needed by the encoder: only affects (a) the literal-context
///    gate (equiv. pos != 0) and (b) distCheck at the match tail (satisfied by
///    construction since D <= min(pos, dicSize)).
///  - Framing: [props][dict LE32][usize LE64][raw LZMA1 stream] — byte-identical to
///    the 7-Zip .lzma container, and to the ROM section payload.
///  - Matcher: greedy hash chain (4-byte Fibonacci hash, insert-after-scan so head<pos,
///    MaxChain cap with early exit when bestLen==maxLen, min match len 2, D <= min(pos,dicSize),
///    rep0-short fallback when no match >= 2 and input[pos]==input[pos-reps[0]]).
/// </summary>
sealed class LzmaEncoder
{
    // --- probability layout (mirror LzmaDecoder / LzmaDec.c) ---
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

    const int kNumStates = 12;
    const int kNumLitStates = 7;
    const int kEndPosModelIndex = 14;
    const int kNumPosSlotBits = 6;
    const int kNumLenToPosStates = 4;
    const int kMaxMatchLen = 273;      // treeVal 271 + 2
    const int kNumAlignBits = 4;
    const int kMaxChain = 256;

    const uint kTopValue = 1u << 24;
    const uint kProbInit = 1024;

    // --- range encoder state ---
    readonly MemoryStream _out = new(1 << 20);
    ulong _low;
    uint _range = 0xFFFFFFFF;
    uint _cache;
    uint _cacheSize;

    readonly int _lc, _lp, _pb;
    readonly uint _dicSize;
    uint _lpMask, _pbMask;

    // --- matcher state ---
    readonly byte[] _in;
    readonly int _n;
    const int HashBits = 22;
    readonly int[] _head = new int[1 << HashBits];   // int[], -1 = empty (0 is a valid position)
    readonly int[] _chain;

    uint[] _reps;
    uint _state;
    int _pos;
    readonly ushort[] _probs;

    /// <summary>Optional per-symbol trace (debug). One line per encoded symbol.</summary>
    public static Action<string>? SymLog;

    LzmaEncoder(byte[] input, int lc, int lp, int pb, uint dicSize)
    {
        _in = input;
        _n = input.Length;
        _lc = lc; _lp = lp; _pb = pb; _dicSize = dicSize;
        _probs = new ushort[1984 + (0x300 << (lc + lp))];
        for (int i = 0; i < _probs.Length; i++) _probs[i] = (ushort)kProbInit;
        Array.Fill(_head, -1);
        _chain = new int[_n == 0 ? 1 : _n];
        _reps = new uint[] { 1, 1, 1, 1 };
    }

    /// <summary>Encode input; returns the framed payload [props][dict LE32][usize LE64][stream].</summary>
    public static byte[] Encode(byte[] input, int lc, int lp, int pb, uint dicSize)
    {
        var enc = new LzmaEncoder(input, lc, lp, pb, dicSize);
        enc.Run();
        byte[] stream = enc._out.ToArray();
        byte[] result = new byte[13 + stream.Length];
        result[0] = (byte)(lc + 9 * lp + 45 * pb);
        WriteLE32(result, 1, dicSize);
        WriteLE64(result, 5, (ulong)input.Length);
        Array.Copy(stream, 0, result, 13, stream.Length);
        return result;
    }

    static void WriteLE32(byte[] b, int off, uint v)
    {
        b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
    }

    static void WriteLE64(byte[] b, int off, ulong v)
    {
        for (int i = 0; i < 8; i++) b[off + i] = (byte)(v >> (8 * i));
    }

    // =====================================================================
    //  Range encoder (SDK LzmaEnc.c:666-731 verbatim ports)
    // =====================================================================
    void ShiftLow()
    {
        uint low = (uint)_low;
        uint high = (uint)(_low >> 32);
        _low = low << 8;   // uint wrap — C: const UInt32 low2 = low << 8; p->low = low2
        if (low < 0xFF000000 || high != 0) {
            _out.WriteByte((byte)(_cache + high));
            _cache = (uint)(low >> 24);
            if (_cacheSize == 0) return;
            high += 0xFF;
            for (;;) {
                _out.WriteByte((byte)high);
                if (--_cacheSize == 0) return;
            }
        }
        _cacheSize++;
    }

    void Normalize()
    {
        if (_range < kTopValue) { _range <<= 8; ShiftLow(); }
    }

    void EncodeBit(int idx, int bit)
    {
        uint ttt = _probs[idx];
        uint newBound = (_range >> 11) * ttt;
        if (bit == 0) { _range = newBound; ttt += (2048 - ttt) >> 5; }
        else { _low += (ulong)newBound; _range -= newBound; ttt -= ttt >> 5; }
        _probs[idx] = (ushort)ttt;
        if (_range < kTopValue) { _range <<= 8; ShiftLow(); }
    }

    void EncodeDirectBits(uint value, int numBits)
    {
        for (int i = numBits - 1; i >= 0; i--) {
            _range >>= 1;
            if (((value >> i) & 1) != 0) _low += _range;
            Normalize();
        }
    }

    // =====================================================================
    //  Trees
    // =====================================================================
    /// <summary>
    /// Unified REV_BIT-form reverse-tree encode (align + specPos). Bits of V are consumed
    /// LSB-FIRST: first encoded bit = weight 1 (decoder REV_BIT reads node 1 first, then
    /// 2+b0, 4+b0+2b1, ...). Verified by trace vs Lzma.cs:352-363 / LzmaDec.c:495-510.
    /// </summary>
    void EncodeRevTree(int baseIdx, int startIdx, int numBits, uint V)
    {
        int idx = startIdx;
        int m = 1;
        for (int k = 0; k < numBits - 1; k++) {
            int b = (int)((V >> k) & 1);
            EncodeBit(baseIdx + idx, b);
            idx += (b == 0 ? m : 2 * m);
            m <<= 1;
        }
        EncodeBit(baseIdx + idx, (int)((V >> (numBits - 1)) & 1));
    }

    /// <summary>3-bit binary-descent tree (len low/mid): reads probBase+1, +2+b0, +4+2b0+b1.</summary>
    void EncodeTree3(int probBase, int val)
    {
        int i = 1;
        for (int k = 2; k >= 0; k--) {
            int b = (val >> k) & 1;
            EncodeBit(probBase + i, b);
            i = (i << 1) + b;
        }
    }

    /// <summary>8-bit binary-descent tree (len high): reads probBase+1 .. probBase+255.</summary>
    void EncodeTree8(int probBase, int val)
    {
        int i = 1;
        for (int k = 7; k >= 0; k--) {
            int b = (val >> k) & 1;
            EncodeBit(probBase + i, b);
            i = (i << 1) + b;
        }
    }

    /// <summary>6-bit pos-slot tree (Tree6Decode mirror): reads base+1 .. base+63, MSB-first.</summary>
    void EncodeTree6(int baseIdx, int slot)
    {
        int i = 1;
        for (int k = 5; k >= 0; k--) {
            int b = (slot >> k) & 1;
            EncodeBit(baseIdx + i, b);
            i = (i << 1) + b;
        }
    }

    /// <summary>Len-tree encode. treeVal = totalLen - 2 (the value DecodeLenTree returns).</summary>
    void EncodeLenTree(int probBase, int posState, uint treeVal)
    {
        if (treeVal < 8) {
            EncodeBit(probBase, 0);
            EncodeTree3(probBase + posState, (int)treeVal);
        } else if (treeVal < 16) {
            EncodeBit(probBase, 1);              // decoder mid case: GetBit(probBase)==1 THEN GetBit(probBase+8)==0
            EncodeBit(probBase + 8, 0);
            EncodeTree3(probBase + posState + 8, (int)(treeVal - 8));
        } else {
            EncodeBit(probBase, 1);
            EncodeBit(probBase + 8, 1);
            EncodeTree8(probBase + 256, (int)(treeVal - 16));
        }
    }

    // =====================================================================
    //  Symbol encoding
    // =====================================================================
    void EncodeLiteral(int posState, int pos, byte b)
    {
        EncodeBit(A_IsMatch + posState + (int)_state, 0);   // decoder: literal path starts with IsMatch=0
        int probLit = A_Literal;
        if (pos != 0) {
            uint ctx = (((uint)pos << 8) + _in[pos - 1]) & _lpMask;
            probLit += (int)((ctx << _lc) * 3);
        }
        if (_state < kNumLitStates) {
            _state -= _state < 4 ? _state : 3u;
            int symbol = 1;
            for (int i = 0; i < 8; i++) {
                int bit = (b >> (7 - i)) & 1;
                EncodeBit(probLit + symbol, bit);
                symbol = (symbol << 1) + bit;
            }
            SymLog?.Invoke($"LIT n {_pos} {b}");
        } else {
            // matched literal — reps[0] <= pos guaranteed when state >= 7
            int mb0 = _in[pos - (int)_reps[0]];
            int matchByte = mb0;
            int offs = 0x100;
            _state -= _state < 10 ? 3u : 6u;
            int symbol = 1;
            for (int i = 0; i < 8; i++) {
                matchByte += matchByte;
                int bit = offs;
                offs &= matchByte;
                int pIdx = probLit + offs + bit + symbol;
                int v = (b >> (7 - i)) & 1;
                EncodeBit(pIdx, v);
                if (v == 0) { symbol <<= 1; offs ^= bit; }
                else symbol = (symbol << 1) + 1;
            }
            SymLog?.Invoke($"LIT m {_pos} {b} mb={mb0}");
        }
        _pos++;
    }

    /// <summary>
    /// Encode a repeat of _reps[g] (D = _reps[g]) with totalLen >= 1.
    /// totalLen == 1 → short rep (no len tree, no rotation). Handles rotation + state.
    /// </summary>
    void EncodeRep(int posState, int g, uint totalLen)
    {
        uint oldState = _state;
        uint D = _reps[g];
        EncodeBit(A_IsMatch + posState + (int)oldState, 1);
        EncodeBit(A_IsRep + (int)oldState, 1);
        if (g == 0) {
            EncodeBit(A_IsRepG0 + (int)oldState, 0);
            if (totalLen == 1) {
                EncodeBit(A_IsRep0Long + posState + (int)oldState, 0);
                _state = oldState < kNumLitStates ? 9u : 11u;
                SymLog?.Invoke($"REP0L {_pos} {D}");
                _pos += 1;
                return;
            }
            EncodeBit(A_IsRep0Long + posState + (int)oldState, 1);
        } else if (g == 1) {
            EncodeBit(A_IsRepG0 + (int)oldState, 1);
            EncodeBit(A_IsRepG1 + (int)oldState, 0);
            (_reps[1], _reps[0]) = (_reps[0], D);
        } else if (g == 2) {
            EncodeBit(A_IsRepG0 + (int)oldState, 1);
            EncodeBit(A_IsRepG1 + (int)oldState, 1);
            EncodeBit(A_IsRepG2 + (int)oldState, 0);
            (_reps[2], _reps[1], _reps[0]) = (_reps[1], _reps[0], D);
        } else {
            EncodeBit(A_IsRepG0 + (int)oldState, 1);
            EncodeBit(A_IsRepG1 + (int)oldState, 1);
            EncodeBit(A_IsRepG2 + (int)oldState, 1);
            (_reps[3], _reps[2], _reps[1], _reps[0]) = (_reps[2], _reps[1], _reps[0], D);
        }
        _state = oldState < kNumLitStates ? 8u : 11u;
        SymLog?.Invoke($"REP {g} {_pos} len={totalLen} D={D}");
        EncodeLenTree(A_RepLenCoder, posState, totalLen - 2);
        _pos += (int)totalLen;
    }

    /// <summary>Encode a NEW match (not a repeat) of distance D, total length >= 2.</summary>
    void EncodeNewMatch(int posState, uint D, uint totalLen)
    {
        uint oldState = _state;
        uint treeVal = totalLen - 2;
        SymLog?.Invoke($"NEW {_pos} len={totalLen} D={D}");
        EncodeBit(A_IsMatch + posState + (int)oldState, 1);
        EncodeBit(A_IsRep + (int)oldState, 0);
        _state = oldState + kNumStates;
        EncodeLenTree(A_LenCoder, posState, treeVal);
        // match tail: posSlot tree + direct/specPos
        int lenToPos = treeVal < kNumLenToPosStates ? (int)treeVal : kNumLenToPosStates - 1;
        uint T = D - 1;
        if (T <= 3) {
            EncodeTree6(A_PosSlot + (lenToPos << kNumPosSlotBits), (int)T);
        } else {
            int k = 31 - BitOperations.LeadingZeroCount(T);
            int slot = 2 * k + (T >= 3 * (1 << (k - 1)) ? 1 : 0);
            EncodeTree6(A_PosSlot + (lenToPos << kNumPosSlotBits), slot);
            if (slot < kEndPosModelIndex) {
                int ndb = (slot >> 1) - 1;
                uint baseB = (uint)((2 | (slot & 1)) << ndb);
                EncodeRevTree(A_SpecPos, 1 + (int)baseB, ndb, T - baseB);
            } else {
                int ndbTotal = (slot >> 1) - 1;
                uint baseV = (uint)(2 | (slot & 1));
                uint rest = T - (baseV << ndbTotal);
                EncodeDirectBits(rest >> 4, ndbTotal - 4);
                EncodeRevTree(A_Align, 1, kNumAlignBits, rest & 15);
            }
        }
        // rep shift + state (decoder: state(=oldS+12) < 19 ? 7 : 10)
        (_reps[3], _reps[2], _reps[1], _reps[0]) = (_reps[2], _reps[1], _reps[0], D);
        _state = oldState < kNumLitStates ? kNumLitStates : (uint)(kNumLitStates + 3);
        _pos += (int)totalLen;
    }

    /// <summary>End marker (decoder: distance == 0xFFFFFFFF → len=274, loop exits).</summary>
    void WriteEndMarker()
    {
        SymLog?.Invoke("END");
        int posState = (int)((((uint)_pos) & _pbMask) << 4);
        uint oldState = _state;
        EncodeBit(A_IsMatch + posState + (int)oldState, 1);
        EncodeBit(A_IsRep + (int)oldState, 0);
        _state = oldState + kNumStates;
        EncodeLenTree(A_LenCoder, posState, 0);        // IsRep=0 -> new-match path -> A_LenCoder (SDK LzmaEnc.c:2127 lenProbs)
        EncodeTree6(A_PosSlot, 63);                       // lenToPos = 0 (len=0 < 4)
        EncodeDirectBits((1u << 26) - 1, 26);             // 26 all-ones direct bits
        EncodeRevTree(A_Align, 1, kNumAlignBits, 15);     // align all-ones
    }

    // =====================================================================
    //  Matcher (greedy hash chain) + main loop
    // =====================================================================
    static int Compare(byte[] a, int pos, int cand, int maxLen)
    {
        int len = 0;
        while (len < maxLen && a[cand + len] == a[pos + len]) len++;
        return len;
    }

    void Run()
    {
        _pbMask = (1u << _pb) - 1;
        _lpMask = (0x100u << _lp) - (0x100u >> _lc);
        _pos = 0;
        _state = 0;
        int n = _n;
        while (_pos < n) {
            int pos = _pos;
            int posState = (int)((((uint)pos) & _pbMask) << 4);
            int bestLen = 0, bestD = 0;
            if (pos + 4 <= n) {
                uint key = (uint)(_in[pos] | (_in[pos + 1] << 8) | (_in[pos + 2] << 16) | (_in[pos + 3] << 24));
                uint h = (key * 2654435761u) >> (32 - HashBits);   // 32-bit WRAPPING multiply -> top 22 bits
                int maxLen = Math.Min(kMaxMatchLen, n - pos);
                uint maxD = (uint)Math.Min(pos, (int)_dicSize);
                int chain = _head[h];
                int count = 0;
                while (chain >= 0 && count < kMaxChain) {
                    count++;
                    int cand = chain;
                    chain = _chain[cand];
                    uint D = (uint)(pos - cand);
                    if (D > maxD) break;   // chain is newest-first: D only grows
                    int len = Compare(_in, pos, cand, maxLen);
                    if (len > bestLen) {
                        bestLen = len;
                        bestD = (int)D;
                        if (bestLen == maxLen) break;
                    }
                }
                int oldHead = _head[h];
                _chain[pos] = oldHead;
                _head[h] = pos;
            }
            if (bestLen >= 2) {
                uint D = (uint)bestD;
                if (D == _reps[0]) EncodeRep(posState, 0, (uint)bestLen);
                else if (D == _reps[1]) EncodeRep(posState, 1, (uint)bestLen);
                else if (D == _reps[2]) EncodeRep(posState, 2, (uint)bestLen);
                else if (D == _reps[3]) EncodeRep(posState, 3, (uint)bestLen);
                else EncodeNewMatch(posState, D, (uint)bestLen);
            } else if (pos >= 1 && _in[pos] == _in[pos - (int)_reps[0]]) {
                EncodeRep(posState, 0, 1);   // short rep0
            } else {
                EncodeLiteral(posState, pos, _in[pos]);
            }
        }
        WriteEndMarker();
        for (int i = 0; i < 5; i++) ShiftLow();   // FlushData
    }
}