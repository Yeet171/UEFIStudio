// Provenance: 1:1 C# transliteration of 7-Zip 26.02 C (LzmaEnc.c / LzFind.c / LzHash.h) - upstream Igor Pavlov, public domain. See THIRD-PARTY-NOTICES.txt item 1.
namespace BiosEditor;

/// <summary>
/// LZMA1 encoder — faithful C# port of the 7-Zip 26.02 C encoder (ST path, direct input).
///
/// Transliterated 1:1 from the 7-Zip 26.02 sources (diag/7zsrc-dl/C):
///   LzmaEnc.c  — props/normalize, range encoder, price tables, GetOptimum (Viterbi),
///                CodeOneBlock emission, Flush/WriteEndMarker.
///   LzFind.c   — Bt4 single-thread match finder (HASH4_CALC, GetMatchesSpec1,
///                SkipMatchesSpec), direct-input window model.
///   LzHash.h   — kHash2Size/kHash3Size/kLzHash_CrcShift_1.
///
/// VERIFIED byte-identical to factory payload streams on:
///   ASRock Z890 Taichi OCF (Intel)  and  ASUS ROG Crosshair X670E Gene (AMD).
/// The C reference harness proved: factory == 7-Zip 26.02 LZMA1 @ level 5
/// (algo=1 optimal, fb=32, mc=32, btMode=1, numHashBytes=4, 16 MiB dict, lc3/lp0/pb2,
/// no end mark) AND that numThreads=1 output == numThreads=2 output == factory on both
/// blobs. The MT finder layer (LzFindMt/LzFindOpt/Threads) IS ported now — see
/// Lzma7zEnc.Mt.cs; pass numThreads > 1 to Encode/EncodeStream to engage it. Output is
/// byte-identical to the ST path (C MT == C ST was proven on the corpus; the C# MT port
/// shares MatchFinderCreate and the encoder core with the ST path, so C# MT == C# ST).
///
/// Scope / fixed assumptions (anything else falls back to the greedy LzmaEncoder):
///   - one-shot in-memory encode of a contiguous buffer (directInput model, no MoveBlock;
///     MatchFinder_Normalize3 omitted — it needs pos==0, i.e. a 4 GiB input, impossible
///     for byte[]),
///   - algo=1 (optimal parser; GetOptimumFast/fastMode not ported), writeEndMark=false,
///   - lc/lp/pb/dictSize are parameters; the frame header (props byte, dict LE32,
///     usize LE64) is emitted by Encode() so RomWriter framing checks still apply.
///
/// Arithmetic: every UInt32/UInt64 in the C source maps to uint/ulong with C's wrapping
/// semantics (project builds unchecked). `unsigned` → uint, `ptrdiff_t` → int (inputs
/// are far below 2 GiB), CLzRef → uint (son entries live in _hash past _sonOff).
/// </summary>
internal static class Lzma7zTables
{
    // MatchFinder_Construct crc table (kCrcPoly 0xEDB88320), built once.
    public static readonly uint[] Crc = BuildCrc();

    static uint[] BuildCrc()
    {
        const uint kCrcPoly = 0xEDB88320;
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint r = i;
            for (int j = 0; j < 8; j++)
                r = (r >> 1) ^ (kCrcPoly & (0u - (r & 1)));
            t[i] = r;
        }
        return t;
    }

    // g_FastPos for the x64 non-LZMA_LOG_BSR path: kNumLogBits = 11 + sizeof(size_t)/8*3 = 14.
    // LzmaEnc_FastPosInit: [0]=0,[1]=1, then slot=2..27 fills k = 1<<((slot>>1)-1) entries.
    public static readonly byte[] FastPos = BuildFastPos();

    static byte[] BuildFastPos()
    {
        const int kNumLogBits = 14;
        var t = new byte[1 << kNumLogBits];
        t[0] = 0;
        t[1] = 1;
        int idx = 2;
        for (int slot = 2; slot < kNumLogBits * 2; slot++)
        {
            int k = 1 << ((slot >> 1) - 1);
            for (int j = 0; j < k; j++) t[idx++] = (byte)slot;
        }
        return t;
    }

    // BSR2_RET (non-LZMA_LOG_BSR): zz = (pos < (1 << (kNumLogBits+6))) ? 6 : 6+kNumLogBits-1;
    // res = g_FastPos[pos >> zz] + zz*2.
    public static int GetPosSlot2(uint pos)
    {
        int zz = pos < (1u << 20) ? 6 : 6 + 14 - 1;
        return FastPos[pos >> zz] + zz * 2;
    }
}

internal sealed partial class Lzma7zEnc
{
    // ----- constants (LzmaEnc.c / LzmaEnc.h) -----
    const uint kTopValue = 1u << 24;
    const int kNumBitModelTotalBits = 11;
    const uint kBitModelTotal = 1u << kNumBitModelTotalBits;   // 2048
    const int kNumMoveBits = 5;
    const ushort kProbInitValue = 1024;                        // kBitModelTotal >> 1
    const int kNumMoveReducingBits = 4;
    const int kNumBitPriceShiftBits = 4;
    const int REP_LEN_COUNT = 64;
    const int LZMA_NUM_REPS = 4;
    const int kNumOpts = 1 << 11;                              // 2048 (18.06)
    const int kNumLenToPosStates = 4;
    const int kNumPosSlotBits = 6;
    const int kNumAlignBits = 4;
    const int kAlignTableSize = 1 << kNumAlignBits;            // 16
    const int kAlignMask = kAlignTableSize - 1;
    const int kStartPosModelIndex = 4;
    const int kEndPosModelIndex = 14;
    const int kNumFullDistances = 1 << (kEndPosModelIndex >> 1); // 1024
    const int kLenNumLowBits = 3;
    const int kLenNumLowSymbols = 1 << kLenNumLowBits;         // 8
    const int kLenNumHighBits = 8;
    const int kLenNumHighSymbols = 1 << kLenNumHighBits;       // 256
    const int kLenNumSymbolsTotal = kLenNumLowSymbols * 2 + kLenNumHighSymbols; // 272
    const int LZMA_MATCH_LEN_MIN = 2;
    const int LZMA_MATCH_LEN_MAX = LZMA_MATCH_LEN_MIN + kLenNumSymbolsTotal - 1; // 271
    const int kNumStates = 12;
    const int LZMA_NUM_PB_STATES_MAX = 16;
    const uint kInfinityPrice = 1u << 30;
    const uint MARK_LIT = 0xFFFFFFFF;
    // LzHash.h
    const int kHash2Size = 1 << 10;
    const int kHash3Size = 1 << 16;
    const int kFix3HashSize = kHash2Size;                       // 1024
    const int kFix4HashSize = kHash2Size + kHash3Size;          // 66560
    const int kLzHash_CrcShift_1 = 5;

    static readonly byte[] kLiteralNextStates = { 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 4, 5 };
    static readonly byte[] kMatchNextStates = { 7, 7, 7, 7, 7, 7, 7, 10, 10, 10, 10, 10 };
    static readonly byte[] kRepNextStates = { 8, 8, 8, 8, 8, 8, 8, 11, 11, 11, 11, 11 };
    static readonly byte[] kShortRepNextStates = { 9, 9, 9, 9, 9, 9, 9, 11, 11, 11, 11, 11 };

    const int kState_LitAfterMatch = 4;
    const int kState_LitAfterRep = 5;

    static bool IsLitState(uint s) => s < 7;
    static uint GetLenToPosState2(uint len) => len < (uint)(kNumLenToPosStates - 1) ? len : (uint)(kNumLenToPosStates - 1);
    static uint GetLenToPosState(uint len) => len < (uint)(kNumLenToPosStates + 1) ? len - 2 : (uint)(kNumLenToPosStates - 1);

    // ----- input / match finder state (direct-input model) -----
    byte[] _data = Array.Empty<byte>();
    uint _srcLen;
    uint[] _hash = Array.Empty<uint>();
    int _sonOff;                       // son = _hash[_sonOff + i];  _sonOff == hashSizeSum
    uint _hashMask;
    uint _pos, _streamPos, _cyclicBufferPos, _cyclicBufferSize;
    int _bufPos;                       // C: (p->buffer - src); invariant _bufPos == _pos - 1
    uint _keepSizeAfter, _cutValue, _matchMaxLen;
    uint _lenLimit, _posLimit;
    ulong _directInputRem;
    bool _streamEndWasReached;

    // ----- encoder state -----
    uint _state;
    readonly uint[] _reps = new uint[LZMA_NUM_REPS];
    ushort[] _litProbs = Array.Empty<ushort>();
    readonly uint[] _probPrices = BuildProbPrices();
    uint _additionalOffset;
    uint _pbMask, _lpMask;
    uint _lc, _lp, _pb;
    readonly uint _numFastBytes = 32;  // fb, level-5 class (clamped [5,271] in C)
    bool _writeEndMark;
    bool _finished;
    bool _needInit;   // C: p->needInit — set by AllocAndInit, consumed by the first CodeOneBlock

    // range encoder (CRangeEnc; output goes straight to a growable array, no 64 KiB staging —
    // ShiftLow/FlushData semantics are unchanged, only the byte sink differs)
    uint _rcRange;
    ulong _rcLow;
    uint _rcCache;
    ulong _rcCacheSize;
    byte[] _out = Array.Empty<byte>();
    int _outLen;

    // RC decision log (diagnostic): (tag, off, bit) for every binary coding decision, in
    // coding order. Tags registered by RegisterRcArrays; the decoder side mirrors this with
    // Lzma.RcBitLog (Program.cs maps decoder region indices into this (tag, off) space).
    static readonly Dictionary<ushort[], string> _rcArrNames = new Dictionary<ushort[], string>();
    int _rcLogCount;
    public static Action<string, int, int>? RcOpLog;

    // probability models
    readonly ushort[] _posAlignEncoder = new ushort[kAlignTableSize];
    readonly ushort[] _isRep = new ushort[kNumStates];
    readonly ushort[] _isRepG0 = new ushort[kNumStates];
    readonly ushort[] _isRepG1 = new ushort[kNumStates];
    readonly ushort[] _isRepG2 = new ushort[kNumStates];
    readonly ushort[] _isMatch = new ushort[kNumStates * LZMA_NUM_PB_STATES_MAX];
    readonly ushort[] _isRep0Long = new ushort[kNumStates * LZMA_NUM_PB_STATES_MAX];
    readonly ushort[] _posSlotEncoder = new ushort[kNumLenToPosStates * (1 << kNumPosSlotBits)];
    readonly ushort[] _posEncoders = new ushort[kNumFullDistances];
    readonly ushort[] _lenProbsLow = new ushort[LZMA_NUM_PB_STATES_MAX << (kLenNumLowBits + 1)]; // 256
    readonly ushort[] _lenProbsHigh = new ushort[kLenNumHighSymbols];
    readonly ushort[] _repLenProbsLow = new ushort[LZMA_NUM_PB_STATES_MAX << (kLenNumLowBits + 1)];
    readonly ushort[] _repLenProbsHigh = new ushort[kLenNumHighSymbols];

    // price tables
    readonly uint[] _alignPrices = new uint[kAlignTableSize];
    readonly uint[][] _posSlotPrices = InitPosSlotPrices();
    readonly uint[][] _distancesPrices = InitDistancesPrices();
    readonly uint[] _lenEncPrices = new uint[LZMA_NUM_PB_STATES_MAX * kLenNumSymbolsTotal];
    readonly uint[] _repLenEncPrices = new uint[LZMA_NUM_PB_STATES_MAX * kLenNumSymbolsTotal];
    uint _lenEncTableSize, _repLenEncTableSize;
    readonly uint[] _tempPrices = new uint[kNumFullDistances];
    uint _matchPriceCount;
    int _repLenEncCounter;
    uint _distTableSize;

    // optimal parser
    readonly uint[] _optPrice = new uint[kNumOpts];
    readonly uint[] _optLen = new uint[kNumOpts];
    readonly uint[] _optDist = new uint[kNumOpts];
    readonly ushort[] _optState = new ushort[kNumOpts];
    readonly ushort[] _optExtra = new ushort[kNumOpts];
    readonly uint[] _optReps0 = new uint[kNumOpts];
    readonly uint[] _optReps1 = new uint[kNumOpts];
    readonly uint[] _optReps2 = new uint[kNumOpts];
    readonly uint[] _optReps3 = new uint[kNumOpts];
    int _optCur, _optEnd;
    uint _backRes;
    uint _longestMatchLen, _numPairs, _numAvail;
    ulong _nowPos64;
    readonly uint[] _matches = new uint[LZMA_MATCH_LEN_MAX * 2 + 2];

    static uint[][] InitPosSlotPrices()
    {
        var a = new uint[kNumLenToPosStates][];
        for (int i = 0; i < a.Length; i++) a[i] = new uint[32 * 2]; // kDistTableSizeMax = kDicLogSizeMax(32)*2 = 64
        return a;
    }

    static uint[][] InitDistancesPrices()
    {
        var a = new uint[kNumLenToPosStates][];
        for (int i = 0; i < a.Length; i++) a[i] = new uint[kNumFullDistances];
        return a;
    }

    // LzmaEnc_InitPriceTables
    static uint[] BuildProbPrices()
    {
        var pp = new uint[kBitModelTotal >> kNumMoveReducingBits]; // 128
        for (uint i = 0; i < pp.Length; i++)
        {
            const int kCyclesBits = kNumBitPriceShiftBits;
            uint w = (i << kNumMoveReducingBits) + (1u << (kNumMoveReducingBits - 1));
            int bitCount = 0;
            for (int j = 0; j < kCyclesBits; j++)
            {
                w = w * w;
                bitCount <<= 1;
                while (w >= (1u << 16))
                {
                    w >>= 1;
                    bitCount++;
                }
            }
            pp[i] = ((uint)kNumBitModelTotalBits << kCyclesBits) - 15u - (uint)bitCount;
        }
        return pp;
    }

    // ================= public API =================

    /// <summary>
    /// Encoder engine selection. Default true: when lzma7zenc.dll (native 7-Zip
    /// 26.02 one-shot LzmaEncode, see native/lzma7zenc/ + Lzma7zNative.cs) loads,
    /// every public encode goes native — ~30% faster than the managed MT core on
    /// large blobs (f4b: 3.5 s vs 4.6 s) and byte-identical (corpus + ROM ladders).
    /// A missing/broken DLL auto-falls-back to the managed engine, so this is safe
    /// to leave on. Force managed with --engine=cs (A/B verification).
    /// </summary>
    public static bool UseNativeEngine = true;

    /// <summary>
    /// Match-finder thread count (default 2 = the saturating value; both engines
    /// are byte-identical to single-threaded at any count — corpus 15/15 for the
    /// managed MT layer at 2/4/8, C-reference cross-checks, ROM-level F4b/X670E).
    /// Like C (LzmaEnc.c:2700), the number only TOGGLES the MT pipeline: the layer
    /// always runs exactly 2 worker threads (hash + BT) beside the serial LZ
    /// thread, so 4/8 add nothing. 1 = single-threaded. Set with --mt N on the
    /// command line; read by every Lzma7zEnc save/swap/encrt call site.
    /// </summary>
    public static int MtThreads = 2;

    /// <summary>One-shot encode; returns the framed payload [props][dict LE32][usize LE64][stream].</summary>
    public static byte[] Encode(byte[] input, int lc, int lp, int pb, uint dicSize, int numThreads = 1) =>
        Encode(input, 0, input.Length, lc, lp, pb, dicSize, writeEndMark: false, numThreads: numThreads);

    public static byte[] Encode(byte[] input, int off, int len, int lc, int lp, int pb, uint dicSize, bool writeEndMark, int numThreads = 1)
    {
        // Native engine first: same one-shot LzmaEncode call the C reference
        // harness used, byte-identical stream, shared 13-byte framing below.
        // off is vestigial (EncodeCore ignores it; every call site passes 0),
        // so any off != 0 falls through to the managed path. TryEncode returns
        // false when the DLL is absent or the encoder errors -> managed fallback.
        if (off == 0 && UseNativeEngine && Lzma7zNative.TryEncode(input, (uint)len, lc, lp, pb, dicSize,
                numThreads, writeEndMark, out byte[] stream, out uint streamLen))
            return Frame(stream, (int)streamLen, lc, lp, pb, dicSize, (uint)len);

        var e = new Lzma7zEnc();
        e.EncodeCore(input, off, len, lc, lp, pb, dicSize, writeEndMark, numThreads);
        return e.BuildFramed();
    }

    /// <summary>One-shot encode; returns the raw LZMA stream (no frame header).</summary>
    public static byte[] EncodeStream(byte[] input, int lc, int lp, int pb, uint dicSize, int numThreads = 1)
    {
        if (UseNativeEngine && Lzma7zNative.TryEncode(input, (uint)input.Length, lc, lp, pb, dicSize,
                numThreads, false, out byte[] stream, out uint streamLen))
        {
            var s = new byte[streamLen];
            Array.Copy(stream, 0, s, 0, (int)streamLen);
            return s;
        }
        var e = new Lzma7zEnc();
        e.EncodeCore(input, 0, input.Length, lc, lp, pb, dicSize, writeEndMark: false, numThreads);
        int n = e._outLen;
        var s2 = new byte[n];
        Array.Copy(e._out, 0, s2, 0, n);
        return s2;
    }

    byte[] BuildFramed() => Frame(_out, _outLen, (int)_lc, (int)_lp, (int)_pb, _dictSize, _srcLen);

    /// <summary>
    /// 13-byte LZMA1 header + stream — single-sourced for BOTH engines (managed
    /// BuildFramed and the native dispatch in Encode/EncodeStream), so framing can
    /// never diverge between them. Header = LzmaEnc_WriteProperties semantics:
    /// [props byte][(dict rounded LE32)][usize LE64].
    /// </summary>
    static byte[] Frame(byte[] stream, int n, int lc, int lp, int pb, uint dictSize, uint srcLen)
    {
        var framed = new byte[13 + n];
        // LzmaEnc_WriteProperties
        framed[0] = (byte)(((int)pb * 5 + (int)lp) * 9 + (int)lc);
        uint v;
        if (dictSize >= (1u << 21))
        {
            const uint kDictMask = (1u << 20) - 1;
            v = (dictSize + kDictMask) & ~kDictMask;
            if (v < dictSize) v = dictSize;
        }
        else
        {
            uint i = 22;
            do
            {
                v = (2 + (i & 1)) << (int)(i >> 1);
                i++;
            }
            while (v < dictSize);
        }
        framed[1] = (byte)v; framed[2] = (byte)(v >> 8); framed[3] = (byte)(v >> 16); framed[4] = (byte)(v >> 24);
        ulong usz = srcLen;
        for (int i = 0; i < 8; i++) framed[5 + i] = (byte)(usz >> (8 * i));
        Array.Copy(stream, 0, framed, 13, n);
        return framed;
    }

    uint _dictSize;

    void EncodeCore(byte[] input, int off, int len, int lc, int lp, int pb, uint dicSize, bool writeEndMark, int numThreads)
    {
        if (lc > 8 || lp > 4 || pb > 4) throw new ArgumentOutOfRangeException(nameof(lc), "lc/lp/pb out of range");

        // Memory discipline: the big arrays below (_hash ~202 MB at dic 16 MB, _out ~1.5x input)
        // land on the LOH, and workstation GC skips Gen2 under allocation pressure alone - so
        // back-to-back encodes (marked -> unmarked ladder step, --romsave stages, repeated GUI
        // saves) stacked ~250 MB each with ZERO reclaim steps: measured 1.2 GB private peak on a
        // 67 MB F4b ladder (2026-12-19, diag/memsample.ps1). A forced blocking Gen2 here reclaims
        // the previous encode's now-unreachable arrays (plus stale decode/surgery intermediates)
        // before the new commit. Cost: one pause inside the already-frozen 12-45 s save window.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);

        _data = input;
        _srcLen = (uint)len;
        _lc = (uint)lc; _lp = (uint)lp; _pb = (uint)pb;
        _dictSize = dicSize;
        _writeEndMark = writeEndMark;
        // C LzmaEnc.c:2700: mtMode = multiThread && !fastMode && btMode. Our fixed config
        // (algo=1 optimal, btMode=1) qualifies whenever numThreads > 1. Like C, the worker
        // thread count is fixed at 2 (hash + BT) regardless of the requested numThreads —
        // >1 only toggles the pipeline on.
        _mtMode = numThreads > 1;
        _pbMask = (1u << pb) - 1;
        _lpMask = (0x100u << lp) - (0x100u >> lc);

        // LzmaEnc_Alloc: litProbs
        _litProbs = new ushort[0x300 << ((int)_lc + (int)_lp)];
        RegisterRcArrays();

        // distTableSize (LzmaEnc_AllocAndInit): first i in [7,32) with dictSize <= 1<<i, *2
        {
            uint i = kEndPosModelIndex / 2;
            for (; i < 32; i++) // kDicLogSizeMax
                if (dicSize <= (1u << (int)i)) break;
            _distTableSize = i * 2;
        }

        // LzmaEnc_Alloc -> MatchFinder_Create(dictSize, beforeSize=kNumOpts, numFastBytes, LZMA_MATCH_LEN_MAX+1)
        // MT: MatchFinderMt_Create — same finder geometry plus the hash/bt pipeline buffers
        // and the two worker threads (LzFindMt.c 856).
        if (_mtMode) MatchFinderMtCreate(dicSize, kNumOpts, _numFastBytes, LZMA_MATCH_LEN_MAX + 1);
        else MatchFinderCreate(dicSize, kNumOpts, _numFastBytes, LZMA_MATCH_LEN_MAX + 1, (ulong)len);

        // LzmaEnc_Init
        LzmaEncInit();
        // LzmaEnc_InitPrices
        LzmaEncInitPrices();

        // output buffer (harness sizing; grows if ever exceeded)
        _out = new byte[Math.Max(64, (long)len + len / 2 + 4096 > int.MaxValue ? int.MaxValue : (int)((long)len + len / 2 + 4096))];
        _outLen = 0;

        // LzmaEnc_Encode2 loop
        _finished = false;
        _nowPos64 = 0;
        _needInit = true;   // C: AllocAndInit sets needInit=1; first CodeOneBlock calls MatchFinder_Init
        try
        {
            while (true)
            {
                bool done = CodeOneBlock(0, 0);
                if (done) break;
            }
        }
        finally
        {
            // C LzmaEnc_Destruct: ReleaseStream (stop btSync, which stops hashSync) then
            // MtSync_Destruct(btSync) + MtSync_Destruct(hashSync) — joins both workers.
            if (_mtMode) MatchFinderMtDestruct();
        }
    }

    void LzmaEncInit()
    {
        _state = 0;
        _reps[0] = _reps[1] = _reps[2] = _reps[3] = 1;

        // RangeEnc_Init
        _rcRange = 0xFFFFFFFF;
        _rcCache = 0;
        _rcLow = 0;
        _rcCacheSize = 0;

        for (int i = 0; i < kAlignTableSize; i++) _posAlignEncoder[i] = kProbInitValue;
        for (int i = 0; i < kNumStates; i++)
            for (int j = 0; j < LZMA_NUM_PB_STATES_MAX; j++)
            {
                _isMatch[i * LZMA_NUM_PB_STATES_MAX + j] = kProbInitValue;
                _isRep0Long[i * LZMA_NUM_PB_STATES_MAX + j] = kProbInitValue;
            }
        for (int i = 0; i < kNumStates; i++)
        {
            _isRep[i] = kProbInitValue;
            _isRepG0[i] = kProbInitValue;
            _isRepG1[i] = kProbInitValue;
            _isRepG2[i] = kProbInitValue;
        }
        for (int i = 0; i < kNumLenToPosStates; i++)
            for (int j = 0; j < (1 << kNumPosSlotBits); j++)
                _posSlotEncoder[i * (1 << kNumPosSlotBits) + j] = kProbInitValue;
        for (int i = 0; i < kNumFullDistances; i++) _posEncoders[i] = kProbInitValue;
        for (int k = 0; k < _litProbs.Length; k++) _litProbs[k] = kProbInitValue;

        LenEncInit(_lenProbsLow, _lenProbsHigh);
        LenEncInit(_repLenProbsLow, _repLenProbsHigh);

        _optEnd = 0;
        _optCur = 0;
        for (int i = 0; i < kNumOpts; i++) _optPrice[i] = kInfinityPrice;

        _additionalOffset = 0;
        _pbMask = ((uint)1 << (int)_pb) - 1;
        _lpMask = (0x100u << (int)_lp) - (0x100u >> (int)_lc);
    }

    static void LenEncInit(ushort[] low, ushort[] high)
    {
        for (int i = 0; i < low.Length; i++) low[i] = kProbInitValue;
        for (int i = 0; i < high.Length; i++) high[i] = kProbInitValue;
    }

    void LzmaEncInitPrices()
    {
        // !fastMode:
        FillDistancesPrices();
        FillAlignPrices();

        _lenEncTableSize = _repLenEncTableSize = _numFastBytes + 1 - LZMA_MATCH_LEN_MIN; // 31
        _repLenEncCounter = REP_LEN_COUNT;

        LenPriceEncUpdateTables(_lenEncPrices, (int)_lenEncTableSize, _lenProbsLow, _lenProbsHigh, 1u << (int)_pb);
        LenPriceEncUpdateTables(_repLenEncPrices, (int)_repLenEncTableSize, _repLenProbsLow, _repLenProbsHigh, 1u << (int)_pb);
    }

    // ================= match finder (LzFind.c, ST, direct input, Bt4) =================

    // MatchFinder_GetHashMask for numHashBytes=4 (not 2, not 3, not >=5).
    static uint GetHashMask(uint hs)
    {
        if (hs != 0) hs--;
        hs |= hs >> 1;
        hs |= hs >> 2;
        hs |= hs >> 4;
        hs |= hs >> 8;
        hs >>= 1;
        if (hs >= (1u << 24))
            hs >>= 1;
        hs |= (1u << 16) - 1; // don't change it!
        return hs;
    }

    void MatchFinderCreate(uint historySize, uint keepAddBufferBefore, uint matchMaxLen, uint keepAddBufferAfter, ulong expectedDataSize)
    {
        // keepSizeBefore unused in the direct-input model (no MoveBlock); kept for parity.
        keepAddBufferAfter += matchMaxLen;
        if (keepAddBufferAfter < 4) keepAddBufferAfter = 4; // numHashBytes
        _keepSizeAfter = keepAddBufferAfter;                // 304 for our settings
        _matchMaxLen = matchMaxLen;                         // fb = 32
        _cutValue = 32;                                     // MFB.cutValue = props.mc (level 5)

        uint hs = GetHashMask(historySize);
        uint hsCur = hs;
        if (expectedDataSize < historySize)
        {
            hsCur = GetHashMask((uint)expectedDataSize);
            if (hsCur >= hs) hsCur = hs;
        }
        _hashMask = hsCur;

        // fixedHashSize for numHashBytes=4 (numHashBytes_Min=2): kHash2Size + kHash3Size
        ulong hashSizeSum = (ulong)hs + 1 + (ulong)kFix4HashSize;
        ulong newCyclicBufferSize = (ulong)historySize + 1;
        _cyclicBufferSize = (uint)newCyclicBufferSize;
        ulong numSons = newCyclicBufferSize << 1;           // btMode
        ulong newSize = hashSizeSum + numSons;
        newSize = (newSize + 0xF) & ~0xFul;                  // NUM_REFS_ALIGN_MASK
        _hash = new uint[(int)newSize];
        _sonOff = (int)hashSizeSum;

        _directInputRem = expectedDataSize;
        _streamEndWasReached = false;
    }

    uint GetAvail() => _mtMode ? MtGetNumAvailableBytes() : _streamPos - _pos; // C: Inline_MatchFinder_GetNumAvailableBytes (UInt32 wrap); MT: vtable GetNumAvailableBytes

    void MatchFinderInit()
    {
        // directInput: buffer already points at the data; hash arrays are zeroed by allocation
        // (kEmptyHashValue == 0), matching MatchFinder_Init_LowHash/Init_HighHash.
        _pos = _streamPos = 1; // MatchFinder_Init_4 — smallest optimal value, do not change it

        // MatchFinder_ReadBlock (directInput branch)
        {
            uint curSize = 0xFFFFFFFFu - GetAvail();
            if (curSize > _directInputRem) curSize = (uint)_directInputRem;
            _streamPos += curSize;
            _directInputRem -= curSize;
            if (_directInputRem == 0) _streamEndWasReached = true;
        }

        _cyclicBufferPos = _pos; // CYC_TO_POS_OFFSET == 0
        _bufPos = 0;             // buffer == data base at start
        MatchFinderSetLimits();
    }

    void MatchFinderSetLimits()
    {
        uint n = 0u - _pos; // kMaxValForNormalize(0) - pos
        if (n == 0) n = 0xFFFFFFFF; // we allow (pos == 0) at start even with (kMaxValForNormalize == 0)

        uint k = _cyclicBufferSize - _cyclicBufferPos;
        if (k < n) n = k;

        k = GetAvail();
        {
            uint ksa = _keepSizeAfter;
            uint mm = _matchMaxLen;
            if (k > ksa)
                k -= ksa; // we must limit exactly to keepSizeAfter for ReadBlock
            else if (k >= mm)
            {
                k -= mm;  // optimization : to reduce the number of checks
                k++;
            }
            else
            {
                mm = k;
                if (k != 0) k = 1;
            }
            _lenLimit = mm;
        }
        if (k < n) n = k;

        _posLimit = _pos + n;
    }

    // MOVE_POS: cyclicBufferPos++, buffer++, pos++, CheckLimits at posLimit.
    void MovePosStep()
    {
        _cyclicBufferPos++;
        _bufPos++;
        uint pos1 = _pos + 1;
        _pos = pos1;
        if (pos1 == _posLimit) MatchFinderCheckLimits();
    }

    void MatchFinderCheckLimits()
    {
        // directInput: NeedMove()==0; ReadBlock is a no-op once _streamEndWasReached (always,
        // for inputs < 4 GiB). pos == kMaxValForNormalize(0) needs a 4 GiB wrap — unreachable
        // for byte[] inputs — so MatchFinder_Normalize3 is omitted by design.
        if (_cyclicBufferPos == _cyclicBufferSize) _cyclicBufferPos = 0;
        MatchFinderSetLimits();
    }

    // Bt4_MatchFinder_GetMatches — returns the number of uints written to _matches.
    int MatchFinderGetMatches()
    {
        if (_mtMode) return MtGetMatches(); // C: vtable GetMatches = MatchFinderMt_GetMatches (LzFindMt.c 1282)
        uint lenLimit = _lenLimit;
        if (lenLimit < 4)
        {
            MovePosStep(); // GET_MATCHES_HEADER(4) — MatchFinder_MovePos
            return 0;
        }
        int cur = _bufPos;

        // HASH4_CALC
        uint temp = Lzma7zTables.Crc[_data[cur]] ^ _data[cur + 1];
        uint h2 = temp & (kHash2Size - 1);
        temp ^= (uint)_data[cur + 2] << 8;
        uint h3 = temp & (kHash3Size - 1);
        uint hv = (temp ^ (Lzma7zTables.Crc[_data[cur + 3]] << kLzHash_CrcShift_1)) & _hashMask;

        uint[] hash = _hash;
        uint pos = _pos;

        uint d2 = pos - hash[(int)h2];
        uint d3 = pos - hash[kFix3HashSize + (int)h3];
        uint curMatch = hash[kFix4HashSize + (int)hv];

        hash[(int)h2] = pos;
        hash[kFix3HashSize + (int)h3] = pos;
        hash[kFix4HashSize + (int)hv] = pos;

        // SET_mmm
        uint mmm = _cyclicBufferSize;
        if (pos < mmm) mmm = pos;

        uint maxLen = 3;
        int di = 0;

        for (;;)
        {
            if (d2 < mmm && _data[cur - (int)d2] == _data[cur])
            {
                _matches[di] = 2;
                _matches[di + 1] = d2 - 1;
                di += 2;
                if (_data[cur - (int)d2 + 2] == _data[cur + 2])
                {
                    // distances[-2] stays 2 — nothing to do
                }
                else if (d3 < mmm && _data[cur - (int)d3] == _data[cur])
                {
                    d2 = d3;
                    _matches[di + 1] = d3 - 1; // distances already +=2 (LzFind.c 1251) -> _matches[di+1], not di-1
                    di += 2;
                }
                else
                    break;
            }
            else if (d3 < mmm && _data[cur - (int)d3] == _data[cur])
            {
                d2 = d3;
                _matches[di + 1] = d3 - 1;
                di += 2;
            }
            else
                break;

            // UPDATE_maxLen
            {
                int diff = -(int)d2;
                int c = cur + (int)maxLen;
                int lim = cur + (int)lenLimit;
                while (c != lim && _data[c + diff] == _data[c]) c++;
                maxLen = (uint)(c - cur);
            }
            _matches[di - 2] = maxLen; // distances[-2] = maxLen
            if (maxLen == lenLimit)
            {
                SkipMatchesSpec(lenLimit, curMatch, pos, cur, di, maxLen);
                MovePosStep();
                return di;
            }
            break;
        }

        // GET_MATCHES_FOOTER_BT(maxLen)
        di = GetMatchesSpec1(lenLimit, curMatch, pos, cur, di, maxLen);
        MovePosStep();
        return di;
    }

    void MatchFinderSkip(uint num)
    {
        if (_mtMode) { MtSkip(num); return; } // C: vtable Skip = MatchFinderMt3_Skip (LzFindMt.c 1348)
        for (uint t = 0; t < num; t++)
        {
            // GET_MATCHES_HEADER2 re-reads p->lenLimit at the top of EVERY SKIP iteration
            // (LzFind.c 1114-1122): MovePosStep -> CheckLimits -> SetLimits can change it.
            uint lenLimit = _lenLimit;
            if (lenLimit < 4)
            {
                MovePosStep(); // SKIP_HEADER: continue → --num
                continue;
            }
            int cur = _bufPos;

            // HASH4_CALC
            uint temp = Lzma7zTables.Crc[_data[cur]] ^ _data[cur + 1];
            uint h2 = temp & (kHash2Size - 1);
            temp ^= (uint)_data[cur + 2] << 8;
            uint h3 = temp & (kHash3Size - 1);
            uint hv = (temp ^ (Lzma7zTables.Crc[_data[cur + 3]] << kLzHash_CrcShift_1)) & _hashMask;

            uint[] hash = _hash;
            uint curMatch = hash[kFix4HashSize + (int)hv];
            hash[(int)h2] = hash[kFix3HashSize + (int)h3] = hash[kFix4HashSize + (int)hv] = _pos;

            // SKIP_FOOTER
            SkipMatchesSpec(lenLimit, curMatch, _pos, cur, 0, 0);
            MovePosStep();
        }
    }

    // GetMatchesSpec1 — BT chain walk; returns updated distances write index.
    int GetMatchesSpec1(uint lenLimit, uint curMatch, uint pos, int cur, int di, uint maxLen)
    {
        int ptr0 = ((int)_cyclicBufferPos << 1) + 1; // son-relative
        int ptr1 = (int)_cyclicBufferPos << 1;
        uint len0 = 0, len1 = 0;

        uint cmCheck = pos - _cyclicBufferSize;
        if (pos < _cyclicBufferSize) cmCheck = 0;

        uint cut = _cutValue;
        if (cmCheck < curMatch)
            do
            {
                uint delta = pos - curMatch;
                {
                    int pair = ((int)_cyclicBufferPos - (int)delta + (_cyclicBufferPos < delta ? (int)_cyclicBufferSize : 0)) << 1;
                    int pb = cur - (int)delta;
                    uint len = len0 < len1 ? len0 : len1;
                    uint pair0 = _hash[_sonOff + pair];
                    if (_data[pb + (int)len] == _data[cur + (int)len])
                    {
                        if (++len != lenLimit && _data[pb + (int)len] == _data[cur + (int)len])
                            while (++len != lenLimit)
                                if (_data[pb + (int)len] != _data[cur + (int)len])
                                    break;
                        if (maxLen < len)
                        {
                            maxLen = len;
                            _matches[di++] = len;
                            _matches[di++] = delta - 1;
                            if (len == lenLimit)
                            {
                                _hash[_sonOff + ptr1] = pair0;
                                _hash[_sonOff + ptr0] = _hash[_sonOff + pair + 1];
                                return di;
                            }
                        }
                    }
                    if (_data[pb + (int)len] < _data[cur + (int)len])
                    {
                        _hash[_sonOff + ptr1] = curMatch;
                        curMatch = _hash[_sonOff + pair + 1];
                        ptr1 = pair + 1;
                        len1 = len;
                    }
                    else
                    {
                        _hash[_sonOff + ptr0] = curMatch;
                        curMatch = _hash[_sonOff + pair];
                        ptr0 = pair;
                        len0 = len;
                    }
                }
            }
            while (--cut != 0 && cmCheck < curMatch);

        _hash[_sonOff + ptr0] = 0;
        _hash[_sonOff + ptr1] = 0;
        return di;
    }

    // SkipMatchesSpec — same walk, no output.
    void SkipMatchesSpec(uint lenLimit, uint curMatch, uint pos, int cur, int di, uint maxLen)
    {
        int ptr0 = ((int)_cyclicBufferPos << 1) + 1;
        int ptr1 = (int)_cyclicBufferPos << 1;
        uint len0 = 0, len1 = 0;

        uint cmCheck = pos - _cyclicBufferSize;
        if (pos < _cyclicBufferSize) cmCheck = 0;

        uint cut = _cutValue;
        if (cmCheck < curMatch)
            do
            {
                uint delta = pos - curMatch;
                {
                    int pair = ((int)_cyclicBufferPos - (int)delta + (_cyclicBufferPos < delta ? (int)_cyclicBufferSize : 0)) << 1;
                    int pb = cur - (int)delta;
                    uint len = len0 < len1 ? len0 : len1;
                    if (_data[pb + (int)len] == _data[cur + (int)len])
                    {
                        while (++len != lenLimit)
                            if (_data[pb + (int)len] != _data[cur + (int)len])
                                break;
                        if (len == lenLimit)
                        {
                            _hash[_sonOff + ptr1] = _hash[_sonOff + pair];
                            _hash[_sonOff + ptr0] = _hash[_sonOff + pair + 1];
                            return;
                        }
                    }
                    if (_data[pb + (int)len] < _data[cur + (int)len])
                    {
                        _hash[_sonOff + ptr1] = curMatch;
                        curMatch = _hash[_sonOff + pair + 1];
                        ptr1 = pair + 1;
                        len1 = len;
                    }
                    else
                    {
                        _hash[_sonOff + ptr0] = curMatch;
                        curMatch = _hash[_sonOff + pair];
                        ptr0 = pair;
                        len0 = len;
                    }
                }
            }
            while (--cut != 0 && cmCheck < curMatch);

        _hash[_sonOff + ptr0] = 0;
        _hash[_sonOff + ptr1] = 0;
    }

    // ================= range encoder =================

    void RcLog(ushort[] probs, int off, int bit)
    {
        if (RcOpLog == null) return;
        if (++_rcLogCount > 1200) return;
        RcOpLog(_rcArrNames.TryGetValue(probs, out string tag) ? tag : "?", off, bit);
    }

    void RegisterRcArrays()
    {
        // _rcArrNames is STATIC and strong-refs the prob arrays as dictionary keys - populating it
        // outside harness mode would root ~14 arrays per encode for the life of the process.
        if (RcOpLog == null) return;
        _rcArrNames[_posAlignEncoder] = "align";
        _rcArrNames[_isRep] = "isRep";
        _rcArrNames[_isRepG0] = "isRepG0";
        _rcArrNames[_isRepG1] = "isRepG1";
        _rcArrNames[_isRepG2] = "isRepG2";
        _rcArrNames[_isMatch] = "isMatch";
        _rcArrNames[_isRep0Long] = "rep0Long";
        _rcArrNames[_posSlotEncoder] = "posSlot";
        _rcArrNames[_posEncoders] = "specPos";
        _rcArrNames[_lenProbsLow] = "lenLow";
        _rcArrNames[_lenProbsHigh] = "lenHigh";
        _rcArrNames[_repLenProbsLow] = "repLenLow";
        _rcArrNames[_repLenProbsHigh] = "repLenHigh";
        _rcArrNames[_litProbs] = "lit";
    }

    void OutByte(byte b)
    {
        if (_outLen == _out.Length) Array.Resize(ref _out, _out.Length * 2);
        _out[_outLen++] = b;
    }

    // RangeEnc_ShiftLow — verbatim; byte sink replaced by OutByte.
    void ShiftLow()
    {
        uint low = (uint)_rcLow;
        uint high = (uint)(_rcLow >> 32);
        _rcLow = (ulong)(low << 8);
        if (low < 0xFF000000u || high != 0)
        {
            OutByte((byte)(_rcCache + high));
            _rcCache = low >> 24;
            if (_rcCacheSize == 0) return;
            high += 0xFF;
            for (;;)
            {
                OutByte((byte)high);
                if (--_rcCacheSize == 0) return;
            }
        }
        _rcCacheSize++;
    }

    void FlushData()
    {
        for (int i = 0; i < 5; i++) ShiftLow();
    }

    // RC_NORM on a local range variable.
    uint RcNorm(uint range)
    {
        if (range < kTopValue)
        {
            range <<= 8;
            ShiftLow();
        }
        return range;
    }

    // RC_BIT (branchless form, with RC_NORM) — operates on the caller's local range.
    uint RcBit(ushort[] probs, int off, uint bit, uint range)
    {
        RcLog(probs, off, (int)bit);
        uint ttt = probs[off];
        uint newBound = (range >> kNumBitModelTotalBits) * ttt;
        uint mask = 0u - bit;
        range &= mask;
        mask &= newBound;
        range -= mask;
        _rcLow += mask;
        mask = bit - 1;
        range += newBound & mask;
        mask &= kBitModelTotal - ((1u << kNumMoveBits) - 1);
        mask += (1u << kNumMoveBits) - 1;
        ttt += (uint)((int)(mask - ttt) >> kNumMoveBits);
        probs[off] = (ushort)ttt;
        return RcNorm(range);
    }

    // RC_BIT_0 / RC_BIT_1 (with norm)
    uint RcBit0(ushort[] probs, int off, uint range)
    {
        RcLog(probs, off, 0);
        uint ttt = probs[off];
        uint newBound = (range >> kNumBitModelTotalBits) * ttt;
        range = newBound;
        probs[off] = (ushort)(ttt + ((kBitModelTotal - ttt) >> kNumMoveBits));
        return RcNorm(range);
    }

    uint RcBit1(ushort[] probs, int off, uint range)
    {
        RcLog(probs, off, 1);
        uint ttt = probs[off];
        uint newBound = (range >> kNumBitModelTotalBits) * ttt;
        range -= newBound;
        _rcLow += newBound;
        probs[off] = (ushort)(ttt - (ttt >> kNumMoveBits));
        return RcNorm(range);
    }

    // RC_BIT_0_BASE / RC_BIT_1_BASE (no norm)
    uint RcBit0Base(ushort[] probs, int off, uint range)
    {
        RcLog(probs, off, 0);
        uint ttt = probs[off];
        uint newBound = (range >> kNumBitModelTotalBits) * ttt;
        range = newBound;
        probs[off] = (ushort)(ttt + ((kBitModelTotal - ttt) >> kNumMoveBits));
        return range;
    }

    uint RcBit1Base(ushort[] probs, int off, uint range)
    {
        RcLog(probs, off, 1);
        uint ttt = probs[off];
        uint newBound = (range >> kNumBitModelTotalBits) * ttt;
        range -= newBound;
        _rcLow += newBound;
        probs[off] = (ushort)(ttt - (ttt >> kNumMoveBits));
        return range;
    }

    // RangeEnc_EncodeBit_0
    void RcEncodeBit0(ushort[] probs, int off)
    {
        RcLog(probs, off, 0);
        uint range = _rcRange;
        uint ttt = probs[off];
        uint newBound = (range >> kNumBitModelTotalBits) * ttt;
        range = newBound;
        probs[off] = (ushort)(ttt + ((kBitModelTotal - ttt) >> kNumMoveBits));
        range = RcNorm(range);
        _rcRange = range;
    }

    // LitEnc_Encode
    void LitEncode(ushort[] probs, int baseOff, uint sym)
    {
        uint range = _rcRange;
        sym |= 0x100;
        do
        {
            int off = baseOff + (int)(sym >> 8);
            uint bit = (sym >> 7) & 1;
            sym <<= 1;
            range = RcBit(probs, off, bit, range);
        }
        while (sym < 0x10000);
        _rcRange = range;
    }

    // LitEnc_EncodeMatched
    void LitEncodeMatched(ushort[] probs, int baseOff, uint sym, uint matchByte)
    {
        uint range = _rcRange;
        uint offs = 0x100;
        sym |= 0x100;
        do
        {
            matchByte <<= 1;
            int off = baseOff + (int)(offs + (matchByte & offs) + (sym >> 8));
            uint bit = (sym >> 7) & 1;
            sym <<= 1;
            offs &= ~(matchByte ^ sym);
            range = RcBit(probs, off, bit, range);
        }
        while (sym < 0x10000);
        _rcRange = range;
    }

    // RcTree_ReverseEncode
    void RcTreeReverseEncode(ushort[] probs, int off, int numBits, uint sym)
    {
        uint range = _rcRange;
        uint m = 1;
        do
        {
            uint bit = sym & 1;
            sym >>= 1;
            range = RcBit(probs, off + (int)m, bit, range);
            m = (m << 1) | bit;
        }
        while (--numBits != 0);
        _rcRange = range;
    }

    // LenEnc_Encode (LzmaEnc.c 934-967). probsOff mirrors the C `probs` pointer: it starts at
    // low[0] and advances by kLenNumLowSymbols ONLY on the sym>=8 path, so the trailing
    // RC_BIT_0 and the 3-bit tree land at the path-correct base — low[0 + ps*16] for sym<8,
    // low[8 + ps*16] for sym>=8. (The old draft pinned the base at 8+ps*16 and skipped the
    // RC_BIT_0 entirely for sym<8 — both wrong.)
    void LenEncEncode(ushort[] low, ushort[] high, uint sym, uint posState)
    {
        uint range = _rcRange;
        int probsOff = 0;
        uint ttt, newBound;
        // RC_BIT_PRE(rc, probs)
        ttt = low[probsOff];
        newBound = (range >> kNumBitModelTotalBits) * ttt;
        if (sym >= kLenNumLowSymbols)
        {
            // RC_BIT_1(rc, probs)
            RcLog(low, probsOff, 1);
            range -= newBound;
            _rcLow += newBound;
            low[probsOff] = (ushort)(ttt - (ttt >> kNumMoveBits));
            range = RcNorm(range);
            probsOff += kLenNumLowSymbols;
            // RC_BIT_PRE(rc, probs)
            ttt = low[probsOff];
            newBound = (range >> kNumBitModelTotalBits) * ttt;
            if (sym >= kLenNumLowSymbols * 2)
            {
                // RC_BIT_1(rc, probs)
                RcLog(low, probsOff, 1);
                range -= newBound;
                _rcLow += newBound;
                low[probsOff] = (ushort)(ttt - (ttt >> kNumMoveBits));
                range = RcNorm(range);
                _rcRange = range;
                LitEncode(high, 0, sym - kLenNumLowSymbols * 2);
                return;
            }
            sym -= kLenNumLowSymbols;
        }
        // RC_BIT_0(rc, probs) — always executed (C line 960, outside the if)
        RcLog(low, probsOff, 0);
        range = newBound;
        low[probsOff] = (ushort)(ttt + ((kBitModelTotal - ttt) >> kNumMoveBits));
        range = RcNorm(range);
        // RcTree_Encode — 3-bit tree at probs[probsOff + posState*16 + {1, m, m}]
        {
            uint m;
            uint bit;
            probsOff += (int)(posState << (1 + kLenNumLowBits));
            bit = sym >> 2;       range = RcBit(low, probsOff + 1, bit, range);      m = (1u << 1) + bit;
            bit = (sym >> 1) & 1; range = RcBit(low, probsOff + (int)m, bit, range); m = (m << 1) + bit;
            bit = sym & 1;        range = RcBit(low, probsOff + (int)m, bit, range);
            _rcRange = range;
        }
    }

    // ================= price helpers =================

    uint GetPrice(uint prob, uint bit) => _probPrices[(prob ^ ((0u - bit) & (kBitModelTotal - 1))) >> kNumMoveReducingBits];
    uint GetPrice0(uint prob) => _probPrices[prob >> kNumMoveReducingBits];
    uint GetPrice1(uint prob) => _probPrices[(prob ^ (kBitModelTotal - 1)) >> kNumMoveReducingBits];

    // LitEnc_GetPrice (LzmaEnc.c 874-886). C passes `probs` as a POINTER (LIT_PROBS(...) =
    // litProbs + 3*(((pos<<8)+prevByte)&lpMask)<<lc); the draft passes that offset separately
    // as baseOff, so every probs[] index here must add it.
    uint LitGetPrice(ushort[] probs, int baseOff, uint sym)
    {
        uint price = 0;
        sym |= 0x100;
        do
        {
            uint bit = sym & 1;
            sym >>= 1;
            price += GetPrice(probs[baseOff + (int)sym], bit);
        }
        while (sym >= 2);
        return price;
    }

    // LitEnc_Matched_GetPrice (LzmaEnc.c 889-903) — same baseOff offsetting as above.
    uint LitMatchedGetPrice(ushort[] probs, int baseOff, uint sym, uint matchByte)
    {
        uint price = 0;
        uint offs = 0x100;
        sym |= 0x100;
        do
        {
            matchByte <<= 1;
            price += GetPrice(probs[baseOff + (int)offs + (int)(matchByte & offs) + (int)(sym >> 8)], (sym >> 7) & 1);
            sym <<= 1;
            offs &= ~(matchByte ^ sym);
        }
        while (sym < 0x10000);
        return price;
    }

    // SetPrices_3
    void SetPrices3(ushort[] probs, int pOff, uint startPrice, uint[] prices, int prOff)
    {
        for (int i = 0; i < 8; i += 2)
        {
            uint price = startPrice;
            price += GetPrice(probs[pOff + 1], (uint)(i >> 2));
            price += GetPrice(probs[pOff + 2 + (i >> 2)], (uint)((i >> 1) & 1));
            uint prob = probs[pOff + 4 + (i >> 1)];
            prices[prOff + i] = price + GetPrice0(prob);
            prices[prOff + i + 1] = price + GetPrice1(prob);
        }
    }

    // LenPriceEnc_UpdateTables
    void LenPriceEncUpdateTables(uint[] prices, int tableSize, ushort[] low, ushort[] high, uint numPosStates)
    {
        {
            uint prob = low[0];
            uint b = GetPrice1(prob);
            uint a = GetPrice0(prob);
            uint c = b + GetPrice0(low[kLenNumLowSymbols]);
            for (uint posState = 0; posState < numPosStates; posState++)
            {
                int rowOff = (int)(posState * kLenNumSymbolsTotal);
                int pOff = (int)(posState << (1 + kLenNumLowBits));
                SetPrices3(low, pOff, a, prices, rowOff);
                SetPrices3(low, pOff + kLenNumLowSymbols, c, prices, rowOff + kLenNumLowSymbols);
            }
        }
        {
            int i = tableSize;
            if (i > kLenNumLowSymbols * 2)
            {
                const int baseOff = kLenNumLowSymbols * 2; // 16
                i -= kLenNumLowSymbols * 2 - 1;
                i >>= 1;
                // C carries b = GET_PRICEa_1(low[0]) from the first block, then (line 1036)
                // b += GET_PRICEa_1(low[8]). The GET_PRICEa_0(low[8]) term belongs to `c`
                // (the sym>=8 & sym<16 start price) only — NOT to b (the sym>=16 high path).
                uint b = GetPrice1(low[0]) + GetPrice1(low[kLenNumLowSymbols]);
                do
                {
                    i--;
                    uint sym = (uint)i + (1u << (kLenNumHighBits - 1));
                    uint price = b;
                    do
                    {
                        uint bit = sym & 1;
                        sym >>= 1;
                        price += GetPrice(high[sym], bit);
                    }
                    while (sym >= 2);
                    uint prob2 = high[i + (1 << (kLenNumHighBits - 1))];
                    prices[baseOff + i * 2] = price + GetPrice0(prob2);
                    prices[baseOff + i * 2 + 1] = price + GetPrice1(prob2);
                }
                while (i != 0);

                for (uint posState = 1; posState < numPosStates; posState++)
                    Array.Copy(prices, baseOff, prices, (int)(posState * kLenNumSymbolsTotal) + baseOff, tableSize - kLenNumLowSymbols * 2);
            }
        }
    }

    // FillAlignPrices
    void FillAlignPrices()
    {
        for (int i = 0; i < kAlignTableSize / 2; i++)
        {
            uint price = 0;
            uint sym = (uint)i;
            uint m = 1;
            uint bit;
            bit = sym & 1; sym >>= 1; price += GetPrice(_posAlignEncoder[m], bit); m = (m << 1) + bit;
            bit = sym & 1; sym >>= 1; price += GetPrice(_posAlignEncoder[m], bit); m = (m << 1) + bit;
            bit = sym & 1; sym >>= 1; price += GetPrice(_posAlignEncoder[m], bit); m = (m << 1) + bit;
            uint prob = _posAlignEncoder[m];
            _alignPrices[i] = price + GetPrice0(prob);
            _alignPrices[i + 8] = price + GetPrice1(prob);
        }
    }

    // FillDistancesPrices
    void FillDistancesPrices()
    {
        uint[] tempPrices = _tempPrices;
        _matchPriceCount = 0;

        for (int i = kStartPosModelIndex / 2; i < kNumFullDistances / 2; i++)
        {
            uint posSlot = Lzma7zTables.FastPos[i];
            uint footerBits = (posSlot >> 1) - 1;
            uint basev = ((2 | (posSlot & 1)) << (int)footerBits);
            int pOff = (int)(basev * 2);
            uint price = 0;
            uint m = 1;
            uint sym = (uint)i;
            uint offset = 1u << (int)footerBits;
            basev += (uint)i;

            if (footerBits != 0)
                do
                {
                    uint bit = sym & 1;
                    sym >>= 1;
                    price += GetPrice(_posEncoders[pOff + (int)m], bit);
                    m = (m << 1) + bit;
                }
                while (--footerBits != 0);

            uint prob = _posEncoders[pOff + (int)m];
            tempPrices[basev] = price + GetPrice0(prob);
            tempPrices[basev + offset] = price + GetPrice1(prob);
        }

        for (uint lps = 0; lps < kNumLenToPosStates; lps++)
        {
            uint distTableSize2 = (_distTableSize + 1) >> 1;
            uint[] posSlotPrices = _posSlotPrices[lps];
            int psOff = (int)(lps << kNumPosSlotBits);
            ushort[] probs = _posSlotEncoder;

            for (uint slot = 0; slot < distTableSize2; slot++)
            {
                uint price;
                uint bit;
                uint sym = slot + (1u << (kNumPosSlotBits - 1));
                bit = sym & 1; sym >>= 1; price = GetPrice(probs[psOff + (int)sym], bit);
                bit = sym & 1; sym >>= 1; price += GetPrice(probs[psOff + (int)sym], bit);
                bit = sym & 1; sym >>= 1; price += GetPrice(probs[psOff + (int)sym], bit);
                bit = sym & 1; sym >>= 1; price += GetPrice(probs[psOff + (int)sym], bit);
                bit = sym & 1; sym >>= 1; price += GetPrice(probs[psOff + (int)sym], bit);
                uint prob = probs[psOff + (int)slot + (1 << (kNumPosSlotBits - 1))];
                posSlotPrices[slot * 2] = price + GetPrice0(prob);
                posSlotPrices[slot * 2 + 1] = price + GetPrice1(prob);
            }

            {
                uint delta = (uint)((kEndPosModelIndex / 2 - 1) - kNumAlignBits) << kNumBitPriceShiftBits;
                for (uint slot = kEndPosModelIndex / 2; slot < distTableSize2; slot++)
                {
                    posSlotPrices[slot * 2] += delta;
                    posSlotPrices[slot * 2 + 1] += delta;
                    delta += 1u << kNumBitPriceShiftBits;
                }
            }

            {
                uint[] dp = _distancesPrices[lps];
                dp[0] = posSlotPrices[0];
                dp[1] = posSlotPrices[1];
                dp[2] = posSlotPrices[2];
                dp[3] = posSlotPrices[3];
                for (int i = 4; i < kNumFullDistances; i += 2)
                {
                    uint slotPrice = posSlotPrices[Lzma7zTables.FastPos[i]];
                    dp[i] = slotPrice + tempPrices[i];
                    dp[i + 1] = slotPrice + tempPrices[i + 1];
                }
            }
        }
    }

    // ================= optimal parser =================

    uint PriceLenEnc(uint posState, uint len) => _lenEncPrices[posState * kLenNumSymbolsTotal + (int)len - LZMA_MATCH_LEN_MIN];
    uint PriceRepLenEnc(uint posState, uint len) => _repLenEncPrices[posState * kLenNumSymbolsTotal + (int)len - LZMA_MATCH_LEN_MIN];

    // ReadMatchDistances
    uint ReadMatchDistances()
    {
        _additionalOffset++;
        _numAvail = GetAvail();
        int numPairs = MatchFinderGetMatches();
        _numPairs = (uint)numPairs;

        if (numPairs == 0)
            return 0;
        {
            uint len = _matches[numPairs - 2];
            if (len != _numFastBytes)
                return len;
            {
                uint numAvail = _numAvail;
                if (numAvail > LZMA_MATCH_LEN_MAX)
                    numAvail = LZMA_MATCH_LEN_MAX;
                {
                    int p1 = _bufPos - 1;
                    int p2 = p1 + (int)len;
                    int dif = -1 - (int)_matches[numPairs - 1];
                    int lim = p1 + (int)numAvail;
                    while (p2 != lim && _data[p2] == _data[p2 + dif]) p2++;
                    return (uint)(p2 - p1);
                }
            }
        }
    }

    void MovePos(uint num)
    {
        _additionalOffset += num;
        MatchFinderSkip(num);
    }

    uint GetPrice_PureRep(uint repIndex, uint state, uint posState)
    {
        uint price;
        uint prob = _isRepG0[state];
        if (repIndex == 0)
        {
            price = GetPrice0(prob);
            price += GetPrice1(_isRep0Long[state * LZMA_NUM_PB_STATES_MAX + posState]);
        }
        else
        {
            price = GetPrice1(prob);
            prob = _isRepG1[state];
            if (repIndex == 1)
                price += GetPrice0(prob);
            else
            {
                price += GetPrice1(prob);
                price += GetPrice(_isRepG2[state], repIndex - 2);
            }
        }
        return price;
    }

    // Backward
    uint Backward(uint cur)
    {
        int wr = (int)cur + 1;
        _optEnd = wr;

        for (;;)
        {
            uint dist = _optDist[cur];
            uint len = _optLen[cur];
            uint extra = _optExtra[cur];
            cur -= len;

            if (extra != 0)
            {
                wr--;
                _optLen[wr] = len;
                cur -= extra;
                len = extra;
                if (extra == 1)
                {
                    _optDist[wr] = dist;
                    dist = MARK_LIT;
                }
                else
                {
                    _optDist[wr] = 0;
                    len--;
                    wr--;
                    _optDist[wr] = MARK_LIT;
                    _optLen[wr] = 1;
                }
            }

            if (cur == 0)
            {
                _backRes = dist;
                _optCur = wr;
                return len;
            }

            wr--;
            _optDist[wr] = dist;
            _optLen[wr] = len;
        }
    }

    // GetOptimum
    uint GetOptimum(uint position)
    {
        uint last, cur;
        uint[] reps = new uint[LZMA_NUM_REPS];
        uint[] repLens = new uint[LZMA_NUM_REPS];

        {
            uint numAvail;
            uint mainLen, repMaxIndex = 0;
            uint matchPrice, repMatchPrice;
            byte curByte, matchByte;
            int data;

            _optCur = _optEnd = 0;

            if (_additionalOffset == 0)
                mainLen = ReadMatchDistances();
            else
            {
                mainLen = _longestMatchLen;
                // _numPairs already stored
            }

            numAvail = _numAvail;
            if (numAvail < 2)
            {
                _backRes = MARK_LIT;
                return 1;
            }
            if (numAvail > LZMA_MATCH_LEN_MAX)
                numAvail = LZMA_MATCH_LEN_MAX;

            data = _bufPos - 1;

            for (int i = 0; i < LZMA_NUM_REPS; i++)
            {
                uint len;
                int data2 = data - (int)_reps[i];
                reps[i] = _reps[i];
                if (_data[data] != _data[data2] || _data[data + 1] != _data[data2 + 1])
                {
                    repLens[i] = 0;
                    continue;
                }
                for (len = 2; len < numAvail && _data[data + (int)len] == _data[data2 + (int)len]; len++) ;
                repLens[i] = len;
                if (len > repLens[repMaxIndex])
                    repMaxIndex = (uint)i;
                if (len == LZMA_MATCH_LEN_MAX) // 21.03 : optimization
                    break;
            }

            if (repLens[repMaxIndex] >= _numFastBytes)
            {
                uint len;
                _backRes = repMaxIndex;
                len = repLens[repMaxIndex];
                MovePos(len - 1);
                return len;
            }

            if (mainLen >= _numFastBytes)
            {
                _backRes = _matches[(int)_numPairs - 1] + LZMA_NUM_REPS;
                MovePos(mainLen - 1);
                return mainLen;
            }

            curByte = _data[data];
            matchByte = _data[data - (int)reps[0]];

            last = repLens[repMaxIndex];
            if (last <= mainLen)
                last = mainLen;

            if (last < 2 && curByte != matchByte)
            {
                _backRes = MARK_LIT;
                return 1;
            }

            _optState[0] = (ushort)_state;

            uint posState = position & _pbMask;

            {
                int lpo = LIT_PROBS(position, _data[data - 1]);
                _optPrice[1] = GetPrice0(_isMatch[_state * LZMA_NUM_PB_STATES_MAX + posState]) +
                    (!IsLitState(_state) ?
                        LitMatchedGetPrice(_litProbs, lpo, curByte, matchByte) :
                        LitGetPrice(_litProbs, lpo, curByte));
            }

            // MakeAs_Lit(&opt[1])
            _optDist[1] = MARK_LIT;
            _optExtra[1] = 0;

            matchPrice = GetPrice1(_isMatch[_state * LZMA_NUM_PB_STATES_MAX + posState]);
            repMatchPrice = matchPrice + GetPrice1(_isRep[_state]);

            // 18.06
            if (matchByte == curByte && repLens[0] == 0)
            {
                uint shortRepPrice = repMatchPrice + GetPrice_ShortRep(_state, posState);
                if (shortRepPrice < _optPrice[1])
                {
                    _optPrice[1] = shortRepPrice;
                    // MakeAs_ShortRep
                    _optDist[1] = 0;
                    _optExtra[1] = 0;
                }
                if (last < 2)
                {
                    _backRes = _optDist[1];
                    return 1;
                }
            }

            _optLen[1] = 1;

            _optReps0[0] = reps[0];
            _optReps1[0] = reps[1];
            _optReps2[0] = reps[2];
            _optReps3[0] = reps[3];

            // ---------- REP ----------

            for (int i = 0; i < LZMA_NUM_REPS; i++)
            {
                uint repLen = repLens[i];
                uint price;
                if (repLen < 2)
                    continue;
                price = repMatchPrice + GetPrice_PureRep((uint)i, _state, posState);
                do
                {
                    uint price2 = price + PriceRepLenEnc(posState, repLen);
                    int oi = (int)repLen;
                    if (price2 < _optPrice[oi])
                    {
                        _optPrice[oi] = price2;
                        _optLen[oi] = repLen;
                        _optDist[oi] = (uint)i;
                        _optExtra[oi] = 0;
                    }
                }
                while (--repLen >= 2);
            }

            // ---------- MATCH ----------
            {
                uint len = repLens[0] + 1;
                if (len <= mainLen)
                {
                    uint offs = 0;
                    uint normalMatchPrice = matchPrice + GetPrice0(_isRep[_state]);

                    if (len < 2)
                        len = 2;
                    else
                        while (len > _matches[offs])
                            offs += 2;

                    for (;;)
                    {
                        uint dist = _matches[offs + 1];
                        uint price = normalMatchPrice + PriceLenEnc(posState, len);
                        uint lenToPosState = GetLenToPosState(len);

                        if (dist < kNumFullDistances)
                            price += _distancesPrices[lenToPosState][dist & (kNumFullDistances - 1)];
                        else
                        {
                            int slot = Lzma7zTables.GetPosSlot2(dist);
                            price += _alignPrices[dist & kAlignMask];
                            price += _posSlotPrices[lenToPosState][slot];
                        }

                        int oi = (int)len;
                        if (price < _optPrice[oi])
                        {
                            _optPrice[oi] = price;
                            _optLen[oi] = len;
                            _optDist[oi] = dist + LZMA_NUM_REPS;
                            _optExtra[oi] = 0;
                        }

                        if (len == _matches[offs])
                        {
                            offs += 2;
                            if (offs == _numPairs)
                                break;
                        }
                        len++;
                    }
                }
            }

            cur = 0;
        }

        // ---------- Optimal Parsing ----------

        for (;;)
        {
            uint newLen, prev, state, posState, startLen;
            uint litPrice, matchPrice, repMatchPrice;
            bool nextIsLit;
            byte curByte, matchByte;
            int data;

            if (++cur == last)
                break;

            // 18.06
            if (cur >= kNumOpts - 64)
            {
                uint price = _optPrice[cur];
                int best = (int)cur;
                for (int j = (int)cur + 1; j <= last; j++)
                {
                    uint price2 = _optPrice[j];
                    if (price >= price2)
                    {
                        price = price2;
                        best = j;
                    }
                }
                {
                    uint delta = (uint)(best - (int)cur);
                    if (delta != 0)
                        MovePos(delta);
                }
                cur = (uint)best;
                break;
            }

            newLen = ReadMatchDistances();

            if (newLen >= _numFastBytes)
            {
                _longestMatchLen = newLen;
                break;
            }

            position++;

            prev = cur - _optLen[cur];

            if (_optLen[cur] == 1)
            {
                state = _optState[prev];
                if (_optDist[cur] == 0) // IsShortRep
                    state = kShortRepNextStates[state];
                else
                    state = kLiteralNextStates[state];
            }
            else
            {
                uint b0;
                uint dist = _optDist[cur];

                if (_optExtra[cur] != 0)
                {
                    prev -= _optExtra[cur];
                    state = kState_RepAfterLitDef();
                    if (_optExtra[cur] == 1)
                        state = dist < LZMA_NUM_REPS ? kState_RepAfterLitDef() : kState_MatchAfterLitDef();
                }
                else
                {
                    state = _optState[prev];
                    if (dist < LZMA_NUM_REPS)
                        state = kRepNextStates[state];
                    else
                        state = kMatchNextStates[state];
                }

                b0 = _optReps0[prev];

                if (dist < LZMA_NUM_REPS)
                {
                    if (dist == 0)
                    {
                        reps[0] = b0;
                        reps[1] = _optReps1[prev];
                        reps[2] = _optReps2[prev];
                        reps[3] = _optReps3[prev];
                    }
                    else
                    {
                        reps[1] = b0;
                        b0 = _optReps1[prev];
                        if (dist == 1)
                        {
                            reps[0] = b0;
                            reps[2] = _optReps2[prev];
                            reps[3] = _optReps3[prev];
                        }
                        else
                        {
                            reps[2] = b0;
                            reps[0] = _optRepsN((int)prev, dist);
                            reps[3] = _optRepsN((int)prev, dist ^ 1);
                        }
                    }
                }
                else
                {
                    reps[0] = dist - LZMA_NUM_REPS + 1;
                    reps[1] = b0;
                    reps[2] = _optReps1[prev];
                    reps[3] = _optReps2[prev];
                }
            }

            _optState[cur] = (ushort)state;
            _optReps0[cur] = reps[0];
            _optReps1[cur] = reps[1];
            _optReps2[cur] = reps[2];
            _optReps3[cur] = reps[3];

            data = _bufPos - 1;
            curByte = _data[data];
            matchByte = _data[data - (int)reps[0]];

            posState = position & _pbMask;

            {
                uint curPrice = _optPrice[cur];
                uint prob = _isMatch[state * LZMA_NUM_PB_STATES_MAX + posState];
                matchPrice = curPrice + GetPrice1(prob);
                litPrice = curPrice + GetPrice0(prob);
            }

            int nextOpt = (int)cur + 1;
            nextIsLit = false;

            if ((_optPrice[nextOpt] < kInfinityPrice && matchByte == curByte) || litPrice > _optPrice[nextOpt])
                litPrice = 0;
            else
            {
                int lpo = LIT_PROBS(position, _data[data - 1]);
                litPrice += (!IsLitState(state) ?
                    LitMatchedGetPrice(_litProbs, lpo, curByte, matchByte) :
                    LitGetPrice(_litProbs, lpo, curByte));

                if (litPrice < _optPrice[nextOpt])
                {
                    _optPrice[nextOpt] = litPrice;
                    _optLen[nextOpt] = 1;
                    // MakeAs_Lit
                    _optDist[nextOpt] = MARK_LIT;
                    _optExtra[nextOpt] = 0;
                    nextIsLit = true;
                }
            }

            repMatchPrice = matchPrice + GetPrice1(_isRep[state]);

            uint numAvailFull = _numAvail;
            {
                uint temp = (uint)(kNumOpts - 1) - cur;
                if (numAvailFull > temp)
                    numAvailFull = temp;
            }

            // ---------- SHORT_REP ----------
            if (IsLitState(state))
                if (matchByte == curByte)
                    if (repMatchPrice < _optPrice[nextOpt])
                        if (_optLen[nextOpt] < 2 || _optDist[nextOpt] != 0)
                        {
                            uint shortRepPrice = repMatchPrice + GetPrice_ShortRep(state, posState);
                            if (shortRepPrice < _optPrice[nextOpt])
                            {
                                _optPrice[nextOpt] = shortRepPrice;
                                _optLen[nextOpt] = 1;
                                // MakeAs_ShortRep
                                _optDist[nextOpt] = 0;
                                _optExtra[nextOpt] = 0;
                                nextIsLit = false;
                            }
                        }

            if (numAvailFull < 2)
                continue;
            uint numAvail = numAvailFull <= _numFastBytes ? numAvailFull : _numFastBytes;

            // ---------- LIT : REP_0 ----------

            if (!nextIsLit && litPrice != 0 && matchByte != curByte && numAvailFull > 2)
            {
                int data2 = data - (int)reps[0];
                if (_data[data + 1] == _data[data2 + 1] && _data[data + 2] == _data[data2 + 2])
                {
                    uint len;
                    uint limit = _numFastBytes + 1;
                    if (limit > numAvailFull)
                        limit = numAvailFull;
                    for (len = 3; len < limit && _data[data + (int)len] == _data[data2 + (int)len]; len++) ;

                    {
                        uint state2 = kLiteralNextStates[state];
                        uint posState2 = (position + 1) & _pbMask;
                        uint price = litPrice + GetPrice_Rep_0(state2, posState2);
                        {
                            uint offset = cur + len;

                            if (last < offset)
                                last = offset;

                            len--;
                            uint price2 = price + PriceRepLenEnc(posState2, len);

                            int oi = (int)offset;
                            if (price2 < _optPrice[oi])
                            {
                                _optPrice[oi] = price2;
                                _optLen[oi] = len;
                                _optDist[oi] = 0;
                                _optExtra[oi] = 1;
                            }
                        }
                    }
                }
            }

            startLen = 2; /* speed optimization */

            {
                // ---------- REP ----------
                for (uint repIndex = 0; repIndex < LZMA_NUM_REPS; repIndex++)
                {
                    uint len;
                    uint price;
                    int data2 = data - (int)reps[repIndex];
                    if (_data[data] != _data[data2] || _data[data + 1] != _data[data2 + 1])
                        continue;

                    for (len = 2; len < numAvail && _data[data + (int)len] == _data[data2 + (int)len]; len++) ;

                    {
                        uint offset = cur + len;
                        if (last < offset)
                            last = offset;
                    }
                    {
                        uint len2 = len;
                        price = repMatchPrice + GetPrice_PureRep(repIndex, state, posState);
                        do
                        {
                            uint price2 = price + PriceRepLenEnc(posState, len2);
                            int oi = (int)(cur + len2);
                            if (price2 < _optPrice[oi])
                            {
                                _optPrice[oi] = price2;
                                _optLen[oi] = len2;
                                _optDist[oi] = repIndex;
                                _optExtra[oi] = 0;
                            }
                        }
                        while (--len2 >= 2);
                    }

                    if (repIndex == 0) startLen = len + 1; // 17.old

                    /* if (_maxMode) */
                    {
                        // ---------- REP : LIT : REP_0 ----------
                        uint len2 = len + 1;
                        uint limit = len2 + _numFastBytes;
                        if (limit > numAvailFull)
                            limit = numAvailFull;

                        len2 += 2;
                        if (len2 <= limit)
                            if (_data[data + (int)(len2 - 2)] == _data[data2 + (int)(len2 - 2)])
                                if (_data[data + (int)(len2 - 1)] == _data[data2 + (int)(len2 - 1)])
                                {
                                    uint state2 = kRepNextStates[state];
                                    uint posState2 = (position + len) & _pbMask;
                                    price += PriceRepLenEnc(posState, len)
                                        + GetPrice0(_isMatch[state2 * LZMA_NUM_PB_STATES_MAX + posState2])
                                        + LitMatchedGetPrice(_litProbs, LIT_PROBS(position + len, _data[data + (int)len - 1]),
                                            _data[data + (int)len], _data[data2 + (int)len]);

                                    state2 = kState_LitAfterRep;
                                    posState2 = (posState2 + 1) & _pbMask;

                                    price += GetPrice_Rep_0(state2, posState2);

                                    while (len2 < limit && _data[data + (int)len2] == _data[data2 + (int)len2]) len2++;

                                    len2 -= len;
                                    {
                                        uint offset = cur + len + len2;

                                        if (last < offset)
                                            last = offset;
                                        len2--;
                                        uint price2 = price + PriceRepLenEnc(posState2, len2);

                                        int oi = (int)offset;
                                        if (price2 < _optPrice[oi])
                                        {
                                            _optPrice[oi] = price2;
                                            _optLen[oi] = len2;
                                            _optExtra[oi] = (ushort)(len + 1);
                                            _optDist[oi] = repIndex;
                                        }
                                    }
                                }
                    }
                }
            }

            // ---------- MATCH ----------
            if (newLen > numAvail)
            {
                newLen = numAvail;
                for (_numPairs = 0; newLen > _matches[_numPairs]; _numPairs += 2) ;
                _matches[_numPairs] = newLen;
                _numPairs += 2;
            }

            if (newLen >= startLen)
            {
                uint normalMatchPrice = matchPrice + GetPrice0(_isRep[state]);
                uint dist;
                uint offs2, posSlot;

                {
                    uint offset = cur + newLen;
                    if (last < offset)
                        last = offset;
                }

                offs2 = 0;
                while (startLen > _matches[offs2])
                    offs2 += 2;
                dist = _matches[offs2 + 1];

                posSlot = (uint)Lzma7zTables.GetPosSlot2(dist);

                for (uint len = startLen;; len++)
                {
                    uint price = normalMatchPrice + PriceLenEnc(posState, len);
                    {
                        uint lenNorm = len - 2;
                        lenNorm = GetLenToPosState2(lenNorm);
                        if (dist < kNumFullDistances)
                            price += _distancesPrices[lenNorm][dist & (kNumFullDistances - 1)];
                        else
                            price += _posSlotPrices[lenNorm][posSlot] + _alignPrices[dist & kAlignMask];

                        int oi = (int)(cur + len);
                        if (price < _optPrice[oi])
                        {
                            _optPrice[oi] = price;
                            _optLen[oi] = len;
                            _optDist[oi] = dist + LZMA_NUM_REPS;
                            _optExtra[oi] = 0;
                        }
                    }

                    if (len == _matches[offs2])
                    {
                        // MATCH : LIT : REP_0
                        int data2 = data - (int)dist - 1;
                        uint len2 = len + 1;
                        uint limit = len2 + _numFastBytes;
                        if (limit > numAvailFull)
                            limit = numAvailFull;

                        len2 += 2;
                        if (len2 <= limit)
                            if (_data[data + (int)(len2 - 2)] == _data[data2 + (int)(len2 - 2)])
                                if (_data[data + (int)(len2 - 1)] == _data[data2 + (int)(len2 - 1)])
                                {
                                    while (len2 < limit && _data[data + (int)len2] == _data[data2 + (int)len2]) len2++;

                                    len2 -= len;

                                    {
                                        uint state2 = kMatchNextStates[state];
                                        uint posState2 = (position + len) & _pbMask;
                                        uint offset;
                                        price += GetPrice0(_isMatch[state2 * LZMA_NUM_PB_STATES_MAX + posState2]);
                                        price += LitMatchedGetPrice(_litProbs, LIT_PROBS(position + len, _data[data + (int)len - 1]),
                                            _data[data + (int)len], _data[data2 + (int)len]);

                                        state2 = kState_LitAfterMatch;

                                        posState2 = (posState2 + 1) & _pbMask;
                                        price += GetPrice_Rep_0(state2, posState2);

                                        offset = cur + len + len2;

                                        if (last < offset)
                                            last = offset;
                                        len2--;
                                        uint price2 = price + PriceRepLenEnc(posState2, len2);
                                        int oi = (int)offset;
                                        if (price2 < _optPrice[oi])
                                        {
                                            _optPrice[oi] = price2;
                                            _optLen[oi] = len2;
                                            _optExtra[oi] = (ushort)(len + 1);
                                            _optDist[oi] = dist + LZMA_NUM_REPS;
                                        }
                                    }
                                }

                        offs2 += 2;
                        if (offs2 == _numPairs)
                            break;
                        dist = _matches[offs2 + 1];
                        posSlot = (uint)Lzma7zTables.GetPosSlot2(dist);
                    }
                }
            }
        }

        do
            _optPrice[last] = kInfinityPrice;
        while (--last != 0);

        return Backward(cur);
    }

    // kState_RepAfterLit / kState_MatchAfterLit (named to avoid clashing with the C names)
    static uint kState_RepAfterLitDef() => 8;
    static uint kState_MatchAfterLitDef() => 7;

    uint _optRepsN(int idx, uint n) => n == 0 ? _optReps0[idx] : n == 1 ? _optReps1[idx] : n == 2 ? _optReps2[idx] : _optReps3[idx];

    int LIT_PROBS(uint pos, byte prevByte) =>
        (int)(3u * ((((pos << 8) + prevByte) & _lpMask) << (int)_lc));

    uint GetPrice_ShortRep(uint state, uint posState) =>
        GetPrice0(_isRepG0[state]) + GetPrice0(_isRep0Long[state * LZMA_NUM_PB_STATES_MAX + posState]);

    uint GetPrice_Rep_0(uint state, uint posState) =>
        (GetPrice1(_isMatch[state * LZMA_NUM_PB_STATES_MAX + posState])
       + GetPrice1(_isRep0Long[state * LZMA_NUM_PB_STATES_MAX + posState]))
      + GetPrice1(_isRep[state])
      + GetPrice0(_isRepG0[state]);

    // ================= emission =================

    void WriteEndMarker(uint posState)
    {
        EncSymLog?.Invoke("END");
        uint range = _rcRange;
        {
            range = RcBit1(_isMatch, (int)_state * LZMA_NUM_PB_STATES_MAX + (int)posState, range);
            range = RcBit0(_isRep, (int)_state, range);
        }
        _state = kMatchNextStates[_state];
        _rcRange = range;

        LenEncEncode(_lenProbsLow, _lenProbsHigh, 0, posState);
        range = _rcRange;

        {
            int psOff = 0;
            uint m = 1;
            do
            {
                range = RcBit1(_posSlotEncoder, psOff + (int)m, range);
                m = (m << 1) + 1;
            }
            while (m < (1 << kNumPosSlotBits));
        }
        {
            int numBits = 30 - kNumAlignBits;
            do
            {
                range >>= 1;
                _rcLow += range;
                range = RcNorm(range);
            }
            while (--numBits != 0);
        }
        {
            uint m = 1;
            do
            {
                range = RcBit1(_posAlignEncoder, (int)m, range);
                m = (m << 1) + 1;
            }
            while (m < kAlignTableSize);
        }
        _rcRange = range;
    }

    // Encoder-intent symbol log (same format as LzmaDecoder.SymLog) for divergence hunting.
    public static Action<string>? EncSymLog;

    // CodeOneBlock — returns true when the stream is finished (Flush done).
    bool CodeOneBlock(uint maxPackSize, uint maxUnpackSize)
    {
        // C 2391-2401: the first CodeOneBlock runs MatchFinder_Init via the needInit flag.
        // MT: MatchFinderMt_InitMt (semaphores) + MatchFinderMt_Init (vtable Init).
        if (_needInit)
        {
            if (_mtMode) { MatchFinderMtInitMt(); MatchFinderMtInit(); }
            else MatchFinderInit();
            _needInit = false;
        }
        if (_finished) return true;

        uint nowPos32 = (uint)_nowPos64;
        uint startPos32 = nowPos32;

        if (_nowPos64 == 0)
        {
            if (GetAvail() == 0)
                return Flush(nowPos32);
            ReadMatchDistances();
            RcEncodeBit0(_isMatch, 0 * LZMA_NUM_PB_STATES_MAX + 0); // isMatch[kState_Start][0]
            int curIdx = _bufPos - (int)_additionalOffset;
            byte curByte = _data[curIdx];
            LitEncode(_litProbs, 0, curByte);
            EncSymLog?.Invoke($"LIT n 0 {curByte}");
            _additionalOffset--;
            nowPos32++;
        }

        if (GetAvail() != 0)
            for (;;)
            {
                uint dist;
                uint len, posState;
                uint range;

                {
                    int oci = _optCur;
                    if (_optEnd == oci)
                        len = GetOptimum(nowPos32);
                    else
                    {
                        len = _optLen[oci];
                        _backRes = _optDist[oci];
                        _optCur = oci + 1;
                    }
                }

                posState = nowPos32 & _pbMask;
                range = _rcRange;
                int isMatchOff = (int)_state * LZMA_NUM_PB_STATES_MAX + (int)posState;

                dist = _backRes;

                if (dist == MARK_LIT)
                {
                    byte curByte;
                    int data;
                    uint state;

                    range = RcBit0(_isMatch, isMatchOff, range);
                    _rcRange = range;
                    data = _bufPos - (int)_additionalOffset;
                    int lpo = LIT_PROBS(nowPos32, _data[data - 1]);
                    curByte = _data[data];
                    state = _state;
                    _state = kLiteralNextStates[state];
                    if (IsLitState(state))
                    {
                        LitEncode(_litProbs, lpo, curByte);
                        EncSymLog?.Invoke($"LIT n {nowPos32} {curByte}");
                    }
                    else
                    {
                        byte mb = _data[data - (int)_reps[0]];
                        LitEncodeMatched(_litProbs, lpo, curByte, mb);
                        EncSymLog?.Invoke($"LIT m {nowPos32} {curByte} mb={mb}");
                    }
                }
                else
                {
                    range = RcBit1(_isMatch, isMatchOff, range);
                    // isRep chain — C 2483-2484 does RC_BIT_PRE(isRep[state]) BEFORE the branch;
                    // PRE only reads ttt/newBound, so the full op lives in each branch:
                    // RC_BIT_1 for rep (C 2488), RC_BIT_0 for new (C 2552). Emitting the PRE as a
                    // full op here doubled the isRep write on NEW matches (bit 1 then bit 0).
                    {
                        if (dist < LZMA_NUM_REPS)
                        {
                            int isRepOff = (int)_state;
                            range = RcBit1(_isRep, isRepOff, range); // C 2484 PRE + 2488 RC_BIT_1
                            int repG = 0;
                            int g0Off = (int)_state;
                            // C 2490: RC_BIT_PRE(isRepG0) before the branch; the full op is
                            // RC_BIT_0 (C 2493, rep0) or RC_BIT_1 (C 2508, rep1/2/3) inside it.
                            // Emitting the PRE as a full op here doubled the isRepG0 write on
                            // rep1/2/3 (bit 0 then bit 1), desyncing the decoder's rep branch.
                            if (dist == 0)
                            {
                                // RC_BIT_0 (with norm)
                                range = RcBit0(_isRepG0, g0Off, range);
                                // C 2494-2504: probs = isRep0Long[state][posState]; RC_BIT_PRE + RC_BIT_x_BASE.
                                // PRE only READS ttt/newBound; the BASE macros below recompute both from the same
                                // untouched range/prob, so each BASE call IS the full single op (no norm).
                                // (A full RcBit0 here first would double-shrink range and double-update the prob,
                                // desyncing the decoder's RC stream after every rep0 short/long.)
                                int rlOff = (int)_state * LZMA_NUM_PB_STATES_MAX + (int)posState;
                                if (len != 1)
                                {
                                    // RC_BIT_PRE + RC_BIT_1_BASE (no norm)
                                    range = RcBit1Base(_isRep0Long, rlOff, range);
                                }
                                else
                                {
                                    // RC_BIT_PRE + RC_BIT_0_BASE (no norm)
                                    range = RcBit0Base(_isRep0Long, rlOff, range);
                                    _state = kShortRepNextStates[_state];
                                    EncSymLog?.Invoke($"REP0L {nowPos32} {_reps[0]}");
                                }
                            }
                            else
                            {
                                // RC_BIT_PRE + RC_BIT_1 (with norm)
                                int g1Off = (int)_state;
                                range = RcBit1(_isRepG0, g1Off, range);
                                if (dist == 1)
                                {
                                    // RC_BIT_PRE + RC_BIT_0_BASE
                                    range = RcBit0Base(_isRepG1, g1Off, range);
                                    dist = _reps[1];
                                    repG = 1;
                                }
                                else
                                {
                                    // RC_BIT_PRE + RC_BIT_1 (with norm)
                                    int g2Off = (int)_state;
                                    range = RcBit1(_isRepG1, g2Off, range);
                                    // RC_BIT_PRE(isRepG2)
                                    if (dist == 2)
                                    {
                                        // RC_BIT_0_BASE
                                        range = RcBit0Base(_isRepG2, g2Off, range);
                                        dist = _reps[2];
                                        repG = 2;
                                    }
                                    else
                                    {
                                        // RC_BIT_1_BASE
                                        range = RcBit1Base(_isRepG2, g2Off, range);
                                        dist = _reps[3];
                                        _reps[3] = _reps[2];
                                        repG = 3;
                                    }
                                    _reps[2] = _reps[1];
                                }
                                _reps[1] = _reps[0];
                                _reps[0] = dist;
                            }

                            range = RcNorm(range); // RC_NORM

                            _rcRange = range;

                            if (len != 1)
                            {
                                LenEncEncode(_repLenProbsLow, _repLenProbsHigh, len - LZMA_MATCH_LEN_MIN, posState);
                                // len here is already raw+2 (LenEncEncode gets len-2); decoder logs raw+2 too.
                                EncSymLog?.Invoke($"REP {repG} {nowPos32} len={len} D={_reps[0]}");
                                --_repLenEncCounter;
                                _state = kRepNextStates[_state];
                            }
                        }
                        else
                        {
                            // normal match
                            int isRepOff2 = (int)_state;
                            range = RcBit0(_isRep, isRepOff2, range); // RC_BIT_0 (with norm)
                            _rcRange = range;
                            _state = kMatchNextStates[_state];

                            LenEncEncode(_lenProbsLow, _lenProbsHigh, len - LZMA_MATCH_LEN_MIN, posState);

                            dist -= LZMA_NUM_REPS;
                            _reps[3] = _reps[2];
                            _reps[2] = _reps[1];
                            _reps[1] = _reps[0];
                            _reps[0] = dist + 1;
                            EncSymLog?.Invoke($"NEW {nowPos32} len={len} D={dist + 1}");

                            _matchPriceCount++;
                            uint posSlot = dist < kNumFullDistances
                                ? Lzma7zTables.FastPos[dist & (kNumFullDistances - 1)]
                                : (byte)Lzma7zTables.GetPosSlot2(dist);
                            {
                                uint sym = posSlot + (1u << kNumPosSlotBits);
                                range = _rcRange;
                                int psOff = (int)(GetLenToPosState(len) << kNumPosSlotBits);
                                do
                                {
                                    range = RcBit(_posSlotEncoder, psOff + (int)(sym >> kNumPosSlotBits), (sym >> (kNumPosSlotBits - 1)) & 1, range);
                                    sym <<= 1;
                                }
                                while (sym < (1u << (kNumPosSlotBits * 2)));
                                _rcRange = range;
                            }

                            if (dist >= kStartPosModelIndex)
                            {
                                uint footerBits = (posSlot >> 1) - 1;

                                if (dist < kNumFullDistances)
                                {
                                    uint basev = ((2 | (posSlot & 1)) << (int)footerBits);
                                    RcTreeReverseEncode(_posEncoders, (int)basev, (int)footerBits, dist);
                                }
                                else
                                {
                                    uint pos2 = (dist | 0xF) << (32 - (int)footerBits);
                                    range = _rcRange;
                                    do
                                    {
                                        range >>= 1;
                                        _rcLow += range & (0u - (pos2 >> 31));
                                        pos2 += pos2;
                                        range = RcNorm(range);
                                    }
                                    while (pos2 != 0xF0000000u);

                                    // RcTree_ReverseEncode inlined (C 2618-2627): 4 align bits,
                                    // three dist>>=1 steps then a final bit with no shift.
                                    {
                                        uint m = 1;
                                        uint bit;
                                        bit = dist & 1; dist >>= 1; range = RcBit(_posAlignEncoder, (int)m, bit, range); m = (m << 1) + bit;
                                        bit = dist & 1; dist >>= 1; range = RcBit(_posAlignEncoder, (int)m, bit, range); m = (m << 1) + bit;
                                        bit = dist & 1; dist >>= 1; range = RcBit(_posAlignEncoder, (int)m, bit, range); m = (m << 1) + bit;
                                        bit = dist & 1;             range = RcBit(_posAlignEncoder, (int)m, bit, range);
                                    }
                                    _rcRange = range;
                                }
                            }
                        }
                    }
                }

                nowPos32 += len;
                _additionalOffset -= len;

                if (_additionalOffset == 0)
                {
                    if (!_writeEndMarkIsFast())
                    {
                        if (_matchPriceCount >= 64)
                        {
                            FillAlignPrices();
                            FillDistancesPrices();
                            LenPriceEncUpdateTables(_lenEncPrices, (int)_lenEncTableSize, _lenProbsLow, _lenProbsHigh, 1u << (int)_pb);
                        }
                        if (_repLenEncCounter <= 0)
                        {
                            _repLenEncCounter = REP_LEN_COUNT;
                            LenPriceEncUpdateTables(_repLenEncPrices, (int)_repLenEncTableSize, _repLenProbsLow, _repLenProbsHigh, 1u << (int)_pb);
                        }
                    }

                    if (GetAvail() == 0)
                        break;
                    uint processed = nowPos32 - startPos32;

                    if (maxPackSize != 0)
                    {
                        if (processed + kNumOpts + 300 >= maxUnpackSize
                            || (ulong)_outLen + (ulong)kNumOpts * 8 >= maxPackSize)
                            break;
                    }
                    else if (processed >= (1 << 17))
                    {
                        _nowPos64 += nowPos32 - startPos32;
                        return false;
                    }
                }
            }

        _nowPos64 += nowPos32 - startPos32;
        return Flush(nowPos32);
    }

    // fastMode is always false in this port (algo=1); kept as a named predicate for parity.
    static bool _writeEndMarkIsFast() => false;

    bool Flush(uint nowPos)
    {
        _finished = true;
        if (_writeEndMark)
            WriteEndMarker(nowPos & _pbMask);
        FlushData();
        return true;
    }
}