// Provenance: faithful C# port of 7-Zip 26.02 C (LzFindMt.c / LzFindOpt.c / Threads.c) - upstream Igor Pavlov, public domain. See THIRD-PARTY-NOTICES.txt item 1.
// =====================================================================
// Multithreaded match finder — faithful C# port of 7-Zip 26.02
// LzFindMt.c + LzFindOpt.c (GetMatchesSpecN_2) + Threads.c sync primitives.
//
// 7-Zip's MT LZMA parallelizes ONLY the match finder: the HASH thread
// computes 4-byte hash chains, the BT thread walks the binary trees, and
// the serial LZ encoder thread consumes the results. The encoder core in
// Lzma7zEnc.cs is untouched; MT mode engages only when numThreads > 1 is
// passed, and the output must then be byte-identical to the ST path.
// (C always spawns exactly two worker threads regardless of the requested
// numThreads value; numThreads > 1 merely enables the pipeline — the same
// holds here.)
//
// Pipeline geometry (LzFindMt.c):
//   hashBuf: kMtHashNumBlocks(2) x kMtHashBlockSize(1<<17) uints = 1 MB
//   btBuf:   kMtBtNumBlocks(16) x kMtBtBlockSize(1<<16) uints = 4 MB
//
// btBuf block layout: [blockTotalUint][availSum][per-position records...]
// Per-position record: [X][payload of X uints]; X = 2 * (number of
// (len, dist) pairs in the record) — always even; X = 0 means "no BT match
// at this position". The LZ thread consumes one record at a time:
//   GetMatches: X = *btBufPos; btBufPos advances past the record; the
//               X/2 pairs are appended to _matches after the mix pairs.
//   Skip:       btBufPos += *btBufPos + 1  (X + 1 = record size).
// LONG_MATCH_OPT records in GetMatchesSpecN_2 emit a complete [2][pair]
// record per consecutive same-delta position (the leading 2 IS that
// position's X header), so records always tile the block contiguously.
//
// C pointers become indices into _data / _hash / _mtHashBuf / _mtBtBuf.
// C's failureBuf becomes the trailing pseudo-block at index kMtFailBase in
// _mtBtBuf ([kMtFailBase] = len 0, limit = kMtFailBase + 1).
// C's CriticalSection becomes Monitor.Enter/Exit with csWasEntered
// tracking (NOT `lock` — MtSyncGetNextBlock/MtSyncStopWriting/BtFillBlock
// perform conditional unlock-then-relock sequences around blocking waits).
//
// Thread-ownership split (disjoint state, no cross-thread locks on _hash):
//   h4 table  -> hash thread only (MtGetHeads + Init_HighHash)
//   son tree  -> BT thread only  (MtGetMatchesSpecN2)
//   h2/h3     -> LZ thread only  (MtMixMatches3 / MtSkip)
// All cross-thread ordering is provided by the semaphores/events (and, for
// hashSync.cs, the BT thread's conditional lock in BtFillBlock).
//
// Verification chain (byte-identical output): C# MT == C MT (faithful
// port) == C ST (proven on the corpus) == C# ST (proven). The C#-side
// invariant C# MT == C# ST additionally holds by construction: both modes
// share MatchFinderCreate (same _hash geometry / _hashMask) and the same
// encoder core; only the match-list production differs.
// =====================================================================

namespace BiosEditor;

internal sealed partial class Lzma7zEnc
{
    // ----- MT constants (LzFindMt.c) -----
    const int kMtHashBlockSize = 1 << 17;
    const int kMtHashNumBlocks = 1 << 1;
    const int kMtBtBlockSize = 1 << 16;
    const int kMtBtNumBlocks = 1 << 4;
    const int kHashBufferSize = kMtHashBlockSize * kMtHashNumBlocks;  // 262144 uints = 1 MB
    const int kBtBufferSize = kMtBtBlockSize * kMtBtNumBlocks;        // 1048576 uints = 4 MB
    const int kMtFailBase = kBtBufferSize;  // failure pseudo-block index (C: failureBuf)
    const uint kMtMaxValForNormalize = 0xFFFFFFFF;
    const int kNumHashBytes = 4;  // our settings (numHashBytes = 4)

    bool _mtMode;
    bool _mtBigHash;  // hashMask >= 0xFFFFFF -> GetHeads4b (C: mf->bigHash, LzmaEnc.c)
    uint[] _mtHashBuf = Array.Empty<uint>();
    uint[] _mtBtBuf = Array.Empty<uint>();  // kBtBufferSize + 1: trailing [kMtFailBase] failure pseudo-block

    // Hash-thread state (C: mf-> fields — owned by the hash thread only)
    uint _mtHPos, _mtHStreamPos;
    ulong _mtHDirectInputRem;
    bool _mtHStreamEndWasReached;
    int _mtHBuffer;  // index into _data (C: mf->buffer)

    // BT-thread state (C: CMatchFinderMt BT section — owned by the BT thread only)
    uint _mtPos, _mtCyclicBufferPos, _mtCyclicBufferSize;
    int _mtBuffer;  // index into _data (C: p->buffer)
    int _mtHashBufPos, _mtHashBufPosLimit;
    uint _mtHashNumAvail;
    bool _mtFailureBT;
    uint _mtCutValue;  // copy of _cutValue (C: p->cutValue)

    // LZ-thread state (C: CMatchFinderMt LZ section). _bufPos doubles as C's
    // pointerToCurPos: both start at 0 and advance with lzPos.
    uint _mtLzPos;
    uint _mtBtNumAvailBytes;
    int _mtBtBufPos, _mtBtBufPosLimit;
    bool _mtFailureLZBT;

    MtSync _mtHashSync = null!, _mtBtSync = null!;
    uint[] _mtCrc0 = Array.Empty<uint>(), _mtCrc1 = Array.Empty<uint>();

    // ----- sync primitives (Threads.c CMtSync port) -----
    sealed class MtSync
    {
        public int numProcessedBlocks;
        public Thread? thread;
        public bool wasCreated;
        public bool csWasEntered;
        public volatile bool exit;
        public volatile bool stopWriting;
        public bool needStart;
        public AutoResetEvent canStart = null!;
        public AutoResetEvent wasStopped = null!;
        public SemaphoreSlim freeSemaphore = null!;
        public SemaphoreSlim filledSemaphore = null!;
        public readonly object cs = new();

        // C: MtSync_Create_WRes — the thread starts blocked on canStart; exit=true
        // initially ("in case of some unexpected code failure we will get fast exit").
        public void MtSyncCreate(ThreadStart proc)
        {
            if (wasCreated) return;
            canStart = new AutoResetEvent(false);
            wasStopped = new AutoResetEvent(false);
            needStart = true;
            exit = true;
            thread = new Thread(proc) { IsBackground = true };
            thread.Start();
            wasCreated = true;
        }

        // C: MtSync_Init — semaphores are (re)created for each encode start.
        // freeSemaphore gets +1 slack over C's max count: token accounting shows the
        // normal path never exceeds numBlocks (the stop token is always consumed by
        // the worker's next Wait), but abnormal/throw paths can transiently exceed —
        // the slack is free insurance against SemaphoreFullException.
        public void MtSyncInit(int numBlocks)
        {
            if (!needStart || csWasEntered)
                throw new InvalidOperationException("MtSyncInit: sync is not in a startable state");
            freeSemaphore = new SemaphoreSlim(numBlocks, numBlocks + 1);
            filledSemaphore = new SemaphoreSlim(0, numBlocks);
        }

        // C: MtSync_GetNextBlock — returns the block index to consume.
        public uint GetNextBlock()
        {
            uint numBlocks = 0;
            if (needStart)
            {
                numProcessedBlocks = 1;
                needStart = false;
                stopWriting = false;
                exit = false;
                wasStopped.Reset();
                canStart.Set();
            }
            else
            {
                if (csWasEntered) { Monitor.Exit(cs); csWasEntered = false; }
                // we free the current block
                numBlocks = (uint)numProcessedBlocks++;
                freeSemaphore.Release();
            }
            // buffer is UNLOCKED here
            filledSemaphore.Wait();
            Monitor.Enter(cs);
            csWasEntered = true;
            return numBlocks;
        }

        // C: MtSync_StopWriting — idempotent (early-returns when needStart), which is
        // what makes the Destruct double-call (ReleaseStream + Destruct) safe.
        public void StopWriting()
        {
            if (!wasCreated || needStart)
                return;
            if (csWasEntered)
            {
                // we don't use the buffer in this thread after StopWriting(); restore
                // the default UNLOCKED state for the stopped thread
                Monitor.Exit(cs);
                csWasEntered = false;
            }
            // Send the stopWriting message and release freeSemaphore to free the current
            // block; the thread sees stopWriting at some iteration after Wait(free).
            stopWriting = true;
            freeSemaphore.Release();  // C comment: "check semaphore count !!!"
            wasStopped.WaitOne();
            needStart = true;
        }

        // C: MtSync_Destruct — StopWriting first ("stop(btSync) will stop (htSync)
        // also"), then exit + canStart + Join. Deadlock-free from any worker position:
        // every worker wait is interruptible by the stop/exit tokens or by canStart.
        public void Destruct()
        {
            if (wasCreated)
            {
                StopWriting();
                exit = true;
                canStart.Set();  // send the EXIT command to the thread
                thread!.Join();
            }
            canStart.Dispose();
            wasStopped.Dispose();
            freeSemaphore?.Dispose();   // null when Destruct runs before InitMt (failure path)
            filledSemaphore?.Dispose();
            csWasEntered = false;
            wasCreated = false;
        }
    }

    // ----- create / init / destruct -----

    // C: MatchFinderMt_Create (LzFindMt.c 856-878): allocate the pipeline buffers,
    // run MatchFinder_Create with adjusted keep sizes (before += hash+bt buffers,
    // after += kMtHashBlockSize), then start both worker threads.
    void MatchFinderMtCreate(uint historySize, uint keepAddBufferBefore, uint matchMaxLen, uint keepAddBufferAfter)
    {
        if (kMtBtBlockSize <= matchMaxLen * 4)
            throw new ArgumentException("matchMaxLen too large for MT mode");
        _mtHashBuf = new uint[kHashBufferSize];
        _mtBtBuf = new uint[kBtBufferSize + 1];  // +1: failure pseudo-block at kMtFailBase
        // expectedDataSize = _srcLen — the same hash-mask computation as the ST path
        // (C hands MatchFinder_Create expectedDataSize=-1; for inputs >= 8 MiB both
        // compute the same mask, and keeping the C# computation preserves the
        // structural C# MT == C# ST invariant for any input size).
        MatchFinderCreate(historySize,
            keepAddBufferBefore + (uint)(kHashBufferSize + kBtBufferSize),
            matchMaxLen,
            keepAddBufferAfter + kMtHashBlockSize,
            _srcLen);
        _mtHashSync = new MtSync();
        _mtBtSync = new MtSync();
        _mtHashSync.MtSyncCreate(MtHashThread);
        _mtBtSync.MtSyncCreate(MtBtThread);
    }

    // C: MatchFinderMt_InitMt — (re)initialize the semaphores for a new encode.
    void MatchFinderMtInitMt()
    {
        _mtHashSync.MtSyncInit(kMtHashNumBlocks);
        _mtBtSync.MtSyncInit(kMtBtNumBlocks);
    }

    // C: MatchFinderMt_Init (vtable Init) — runs on the LZ thread.
    void MatchFinderMtInit()
    {
        _mtBtBufPos = 0;
        _mtBtBufPosLimit = 0;
        _mtHashBufPos = 0;
        _mtHashBufPosLimit = 0;
        _mtHashNumAvail = 0;
        _mtFailureBT = false;

        // C: MatchFinder_Init_4 — "Init without data reading"; pos = streamPos = 1 is
        // the optimal smallest value. The hash thread's directInputRem mirrors C's
        // MatchFinder_SET_DIRECT_INPUT_BUF (set at SetInputBuf time = srcLen).
        _mtHPos = _mtHStreamPos = 1;
        _mtHDirectInputRem = _srcLen;
        _mtHStreamEndWasReached = false;
        _mtHBuffer = 0;

        // C: MatchFinder_Init_LowHash — zero the h2/h3 region (the h4 region is zeroed
        // by the hash thread via Init_HighHash at canStart). _hash is freshly
        // allocated per encode (CLR-zeroed); the loop mirrors C anyway.
        MtInitLowHash();

        _bufPos = 0;  // pointerToCurPos == data base at start (C# _bufPos doubles as pointerToCurPos)
        _mtBtNumAvailBytes = 0;
        _mtFailureLZBT = false;

        _mtLzPos = 1;  // optimal smallest value

        // "we must init (p->pos = mf->pos) for BT, because BT code needs
        //  (p->pos == delta_value_for_empty_hash_record == mf->pos)"
        _mtPos = _mtHPos;  // = 1 — do not change it
        _mtCyclicBufferPos = _mtPos;  // CYC_TO_POS_OFFSET == 0
        _mtCyclicBufferSize = _cyclicBufferSize;
        _mtBuffer = 0;  // p->buffer = mf->buffer = data base (directInput)
        _mtCutValue = _cutValue;

        _mtBigHash = _hashMask >= 0xFFFFFF;  // C: LzmaEnc.c bigHash

        // GetHeads4/4b local crc tables: C builds crc0/crc1 on the stack per call;
        // hashMask is fixed per encode, so precompute the identical values here.
        _mtCrc0 = new uint[256];
        _mtCrc1 = new uint[256];
        {
            uint hm = _hashMask;
            var crc = Lzma7zTables.Crc;
            for (int i = 0; i < 256; i++)
            {
                uint v = crc[i];
                _mtCrc0[i] = v & hm;
                _mtCrc1[i] = (v << kLzHash_CrcShift_1) & hm;
            }
        }
    }

    void MtInitLowHash()
    {
        uint[] hash = _hash;
        for (int i = 0; i < kFix4HashSize; i++)
            hash[i] = 0;
    }

    // C: MatchFinderMt_ReleaseStream — required to finish multithreading.
    void MatchFinderMtReleaseStream()
    {
        _mtBtSync.StopWriting();
    }

    // C: MatchFinderMt_Destruct — ReleaseStream (StopWrote btSync, which StopWrote
    // hashSync if required), then Destruct both syncs (btSync first), then free.
    void MatchFinderMtDestruct()
    {
        if (_mtBtSync == null)
            return; // MatchFinderMtCreate threw before thread start (matchMaxLen guard)
        MatchFinderMtReleaseStream();
        _mtBtSync.Destruct();
        _mtHashSync.Destruct();
        _mtHashBuf = Array.Empty<uint>();
        _mtBtBuf = Array.Empty<uint>();
    }

    // ----- LZ-thread consumption -----

    // C: MatchFinderMt_GetNextBlock_Bt — returns btNumAvailBytes.
    uint MtGetNextBlockBt()
    {
        if (_mtFailureLZBT)
        {
            _mtBtBufPos = kMtFailBase;
            _mtBtBufPosLimit = kMtFailBase + 1;
        }
        else
        {
            uint bi = _mtBtSync.GetNextBlock();
            int blk = (int)((bi & (kMtBtNumBlocks - 1)) * kMtBtBlockSize);
            uint numItems = _mtBtBuf[blk];
            _mtBtBufPosLimit = blk + (int)numItems;
            _mtBtNumAvailBytes = _mtBtBuf[blk + 1];
            _mtBtBufPos = blk + 2;
            if (numItems < 2 || numItems > kMtBtBlockSize)
            {
                // Bad/empty block: switch to the failure pseudo-block. btNumAvailBytes is
                // deliberately NOT decreased ("that can be unexpected for the code that
                // have loaded another value before").
                _mtBtBuf[kMtFailBase] = 0;
                _mtBtBufPos = kMtFailBase;
                _mtBtBufPosLimit = kMtFailBase + 1;
                _mtFailureLZBT = true;
            }
            if (_mtLzPos >= kMtMaxValForNormalize - (uint)kMtBtBlockSize)
            {
                // Unreachable for < 4 GiB inputs; ported for completeness.
                // (C: p->historySize == _dictSize.)
                uint subValue = _mtLzPos - _dictSize - 1;
                _mtLzPos -= subValue;
                MtNormalize3(subValue, 0, kFix4HashSize);
            }
        }
        return _mtBtNumAvailBytes;
    }

    // C: MatchFinderMt_GetNumAvailableBytes (vtable).
    uint MtGetNumAvailableBytes()
    {
        if (_mtBtBufPos != _mtBtBufPosLimit)
            return _mtBtNumAvailBytes;
        return MtGetNextBlockBt();
    }

    // C: MatchFinderMt_GetMatches (vtable, numHashBytes=4). Returns the number of
    // uints written to _matches. Record: len = X (payload uint count, even); the
    // record is consumed wholesale; X/2 (len, dist) pairs are appended after the
    // mix pairs. X <= 64 always (tree walk: <= 32 cutValue iterations x 2 uints;
    // LONG_MATCH_OPT records: X = 2), so _matches (548) cannot overflow.
    int MtGetMatches()
    {
        uint[] buf = _mtBtBuf;
        int bt = _mtBtBufPos;
        uint len = buf[bt];
        bt++;
        uint avail = _mtBtNumAvailBytes - 1;  // UInt32 wrap (C: btNumAvailBytes - 1)
        _mtBtNumAvailBytes = avail;
        _mtBtBufPos = bt + (int)len;
        int di = 0;
        if (len == 0)
        {
            // BT_HASH_BYTES_MAX = 5 -> mix only when avail >= 3.
            if (avail >= 3)
            {
                uint m = _mtLzPos;
                if (m > _dictSize)
                    m -= _dictSize;
                else
                    m = 1;
                di = MtMixMatches3(m, di);
            }
        }
        else
        {
            // First BT pair is (match_len, match_dist); MixMatches3 inserts only hash
            // matches nearer than the first BT match distance (buf[bt+1] = first dist).
            di = MtMixMatches3(_mtLzPos - buf[bt + 1], di);
            do
            {
                _matches[di] = buf[bt];
                _matches[di + 1] = buf[bt + 1];
                bt += 2;
                di += 2;
            }
            while ((len -= 2) != 0);
        }
        // INCREASE_LZ_POS
        _mtLzPos++;
        _bufPos++;
        return di;
    }

    // C: MixMatches3 — updates h2/h3 at lzPos and emits the recent hash matches inside
    // the window. Returns the updated _matches write index.
    int MtMixMatches3(uint matchMinPos, int di)
    {
        int cur = _bufPos;  // C: cur = p->pointerToCurPos
        byte[] data = _data;
        uint[] hash = _hash;
        uint m = _mtLzPos;  // C: m = p->lzPos

        // MT_HASH3_CALC
        uint temp = Lzma7zTables.Crc[data[cur]] ^ data[cur + 1];
        uint h2 = temp & (kHash2Size - 1);
        uint h3 = (temp ^ ((uint)data[cur + 2] << 8)) & (kHash3Size - 1);

        uint c2 = hash[(int)h2];
        uint c3 = hash[kFix3HashSize + (int)h3];
        hash[(int)h2] = m;
        hash[kFix3HashSize + (int)h3] = m;

        // (int)(c2 - m): C uses ptrdiff_t (c2 - m); the magnitude is bounded by
        // max(firstDist, historySize) < 2^31, so the wrapped uint cast is exact.
        if (c2 >= matchMinPos && data[cur + (int)(c2 - m)] == data[cur])
        {
            _matches[di + 1] = m - c2 - 1;
            if (data[cur + (int)(c2 - m) + 2] == data[cur + 2])
            {
                _matches[di] = 3;
                return di + 2;
            }
            _matches[di] = 2;
            di += 2;
        }
        if (c3 >= matchMinPos && data[cur + (int)(c3 - m)] == data[cur])
        {
            _matches[di] = 3;
            _matches[di + 1] = m - c3 - 1;
            di += 2;
        }
        return di;
    }

    // C: MatchFinderMt3_Skip via SKIP_HEADER_MT(3) / SKIP_FOOTER_MT.
    void MtSkip(uint num)
    {
        for (uint t = 0; t < num; t++)
        {
            // GET_NEXT_BLOCK_IF_REQUIRED
            if (_mtBtBufPos == _mtBtBufPosLimit) MtGetNextBlockBt();
            // SKIP_HEADER_MT: if (btNumAvailBytes-- >= 3) { ...h2/h3 update... }
            // (post-decrement wraps like C when btNumAvailBytes == 0)
            if (_mtBtNumAvailBytes-- >= 3)
            {
                int cur = _bufPos;
                byte[] data = _data;
                uint temp = Lzma7zTables.Crc[data[cur]] ^ data[cur + 1];
                uint h2 = temp & (kHash2Size - 1);
                uint h3 = (temp ^ ((uint)data[cur + 2] << 8)) & (kHash3Size - 1);
                uint[] hash = _hash;
                hash[(int)h2] = _mtLzPos;
                hash[kFix3HashSize + (int)h3] = _mtLzPos;
            }
            // SKIP_FOOTER_MT: INCREASE_LZ_POS; btBufPos += *btBufPos + 1
            _mtLzPos++;
            _bufPos++;
            _mtBtBufPos += (int)_mtBtBuf[_mtBtBufPos] + 1;
        }
    }

    // ----- hash thread -----

    // C: HashThreadFunc. directInput => NeedMove is always 0 (LzFind.c:210), so the
    // MoveBlock branch is unreachable for byte[] inputs and is omitted (documented).
    void MtHashThread()
    {
        for (;;)
        {
            uint blockIndex = 0;
            _mtHashSync.canStart.WaitOne();
            if (_mtHashSync.exit)
                return;

            // MatchFinder_Init_HighHash — zero the h4 region at every start.
            {
                uint[] hash = _hash;
                int n = (int)_hashMask + 1;
                int off = kFix4HashSize;
                for (int i = 0; i < n; i++)
                    hash[off + i] = 0;
            }

            for (;;)
            {
                _mtHashSync.freeSemaphore.Wait();
                if (_mtHashSync.exit)
                    return;  // unexpected here, but checked for failure cases
                // for faster stop: check stopWriting after Wait(freeSemaphore)
                if (_mtHashSync.stopWriting)
                    break;

                // MatchFinder_ReadIfRequired (directInput): keepSizeAfter >= avail -> ReadBlock
                MtHashReadIfRequired();
                {
                    int headsOff = (int)((blockIndex++ & (kMtHashNumBlocks - 1)) * kMtHashBlockSize);
                    uint num = _mtHStreamPos - _mtHPos;  // GET_AVAIL_BYTES (UInt32 wrap)
                    uint[] hashBuf = _mtHashBuf;
                    hashBuf[headsOff] = 2;
                    hashBuf[headsOff + 1] = num;

                    // heads[1] = the number of avail bytes. If (avail < numHashBytes) the
                    // stream was finished: HASH_THREAD and BT_THREAD must move position for
                    // heads[1] bytes; the thread keeps emitting header-only blocks {2, num}.
                    if (num >= kNumHashBytes)
                    {
                        num = num - kNumHashBytes + 1;
                        if (num > kMtHashBlockSize - 2)
                            num = (uint)(kMtHashBlockSize - 2);

                        if (_mtHPos > kMtMaxValForNormalize - num)
                        {
                            // Unreachable for < 4 GiB; ported (REDUCE_OFFSETS + Normalize3 on h4).
                            uint subValue = _mtHPos - _dictSize - 1;
                            _mtHPos -= subValue;
                            _mtHStreamPos -= subValue;
                            MtNormalize3(subValue, kFix4HashSize, (int)_hashMask + 1);
                        }

                        hashBuf[headsOff] = (uint)(2 + num);
                        MtGetHeads(num, headsOff + 2);
                    }

                    _mtHPos += num;   // wrap over zero is allowed at the end of stream
                    _mtHBuffer += (int)num;
                }
                _mtHashSync.filledSemaphore.Release();
            }
            _mtHashSync.wasStopped.Set();
        }
    }

    // C: MatchFinder_ReadIfRequired + MatchFinder_ReadBlock (directInput branch).
    void MtHashReadIfRequired()
    {
        if (_keepSizeAfter >= _mtHStreamPos - _mtHPos)
            MtHashReadBlock();
    }

    void MtHashReadBlock()
    {
        if (_mtHStreamEndWasReached)
            return;
        // directInput: curSize = 0xFFFFFFFF - avail, clamped to the remaining bytes.
        uint curSize = 0xFFFFFFFFu - (_mtHStreamPos - _mtHPos);
        if (curSize > _mtHDirectInputRem)
            curSize = (uint)_mtHDirectInputRem;
        _mtHStreamPos += curSize;
        _mtHDirectInputRem -= curSize;
        if (_mtHDirectInputRem == 0)
            _mtHStreamEndWasReached = true;
    }

    // C: GetHeads4 / GetHeads4b via GetHeads_LOOP. Heads are written to
    // _mtHashBuf[headsOff..]; p = _mtHBuffer, pos = _mtHPos, hash = the h4 region.
    // crc0/crc1 were precomputed in MatchFinderMtInit (identical values to C's
    // per-call stack tables). The value needs no mask: crc0/crc1 are masked and the
    // raw byte terms fit in hashMask's low bits (GetHashMask guarantees >= 0xFFFF).
    void MtGetHeads(uint numHeads, int headsOff)
    {
        byte[] data = _data;
        uint[] hash = _hash;
        uint[] buf = _mtHashBuf;
        uint[] crc0 = _mtCrc0;
        int p = _mtHBuffer;
        uint pos = _mtHPos;
        const int hashOff = kFix4HashSize;
        int hi = headsOff;
        if (_mtBigHash)
        {
            // GetHeads4b: crc0[p[0]] ^ GetUi24hi_from32(p)  (= p[1] | p[2]<<8 | p[3]<<16)
            for (; numHeads != 0; numHeads--)
            {
                uint value = crc0[data[p]] ^ ((uint)data[p + 1] | ((uint)data[p + 2] << 8) | ((uint)data[p + 3] << 16));
                p++;
                buf[hi++] = pos - hash[hashOff + (int)value];
                hash[hashOff + (int)value] = pos;
                pos++;
            }
        }
        else
        {
            // GetHeads4: crc0[p[0]] ^ crc1[p[3]] ^ GetUi16(p+1)
            uint[] crc1 = _mtCrc1;
            for (; numHeads != 0; numHeads--)
            {
                uint value = crc0[data[p]] ^ crc1[data[p + 3]] ^ ((uint)data[p + 1] | ((uint)data[p + 2] << 8));
                p++;
                buf[hi++] = pos - hash[hashOff + (int)value];
                hash[hashOff + (int)value] = pos;
                pos++;
            }
        }
    }

    // ----- BT thread -----

    // C: BtThreadFunc.
    void MtBtThread()
    {
        for (;;)
        {
            uint blockIndex = 0;
            _mtBtSync.canStart.WaitOne();
            for (;;)
            {
                // (C checks exit only after canStart / after each Wait(free) iteration)
                if (_mtBtSync.exit)
                    return;
                _mtBtSync.freeSemaphore.Wait();
                if (_mtBtSync.stopWriting)
                    break;
                MtBtFillBlock(blockIndex++);
                _mtBtSync.filledSemaphore.Release();
            }
            _mtHashSync.StopWriting();
            _mtBtSync.wasStopped.Set();
        }
    }

    // C: BtFillBlock — lock hashSync.cs only when !needStart (the first GetNextBlock
    // inside BtGetMatches will re-enter/re-exit as needed); unconditional unlock after
    // ("We suppose that we have called GetNextBlock() from start. So buffer is LOCKED").
    // In practice needStart is always false here: canStart(hashSync) is set by the LZ
    // thread's first GetNextBlock, which clears needStart first.
    void MtBtFillBlock(uint globalBlockIndex)
    {
        MtSync sync = _mtHashSync;
        if (!sync.needStart)
        {
            Monitor.Enter(sync.cs);
            sync.csWasEntered = true;
        }
        MtBtGetMatches((int)((globalBlockIndex & (kMtBtNumBlocks - 1)) * kMtBtBlockSize));
        Monitor.Exit(sync.cs);
        sync.csWasEntered = false;
    }

    // C: BtGetMatches (LzFindMt.c 579-737). d = _mtBtBuf at block offset dOff.
    void MtBtGetMatches(int dOff)
    {
        uint numProcessed = 0;
        uint curPos = 2;
        // "GetMatchesSpec() functions don't create (len = 1) in [len, dist] pairs when
        //  numHashBytes >= 2; also we suppose matchMaxLen >= 2" -> reserve not required.
        uint limit = (uint)(kMtBtBlockSize - _matchMaxLen * 2);  // 65472 for fb = 32

        uint[] d = _mtBtBuf;
        uint[] hashBuf = _mtHashBuf;

        d[dOff + 1] = _mtHashNumAvail;
        if (_mtFailureBT)
        {
            d[dOff] = 0;
            return;
        }

        while (curPos < limit)
        {
            if (_mtHashBufPos == _mtHashBufPosLimit)
            {
                uint avail;
                {
                    uint bi = _mtHashSync.GetNextBlock();
                    int k = (int)((bi & (kMtHashNumBlocks - 1)) * kMtHashBlockSize);
                    avail = hashBuf[k + 1];
                    _mtHashBufPosLimit = k + (int)hashBuf[k];
                    _mtHashNumAvail = avail;
                    _mtHashBufPos = k + 2;
                }
                {
                    // prevent UInt32 overflow of the avail total when a new hash block
                    // increased avail
                    uint availSum = numProcessed + avail;
                    if (availSum < numProcessed)
                        availSum = 0xFFFFFFFF;
                    d[dOff + 1] = availSum;
                }
                if (avail >= kNumHashBytes)
                    continue;

                // (avail < numHashBytes): the stream was finished. Fill (d) for (avail)
                // remaining bytes — one [X=0] record per byte — for the LZ_THREAD
                // (receiver). pos/cyclicBufferPos are NOT updated here.
                _mtHashNumAvail = 0;
                d[dOff] = curPos + avail;
                int di = dOff + (int)curPos;
                for (; avail != 0; avail--)
                    d[di++] = 0;
                return;
            }
            {
                uint size = (uint)(_mtHashBufPosLimit - _mtHashBufPos);
                uint pos = _mtPos;
                uint cyc = _mtCyclicBufferPos;
                uint lenLimit = _matchMaxLen;
                if (lenLimit >= _mtHashNumAvail)
                    lenLimit = _mtHashNumAvail;
                {
                    uint size2 = _mtHashNumAvail - lenLimit + 1;
                    if (size2 < size) size = size2;
                    size2 = _mtCyclicBufferSize - cyc;
                    if (size2 < size) size = size2;
                }

                if (pos > kMtMaxValForNormalize - size)
                {
                    // Unreachable for < 4 GiB; ported.
                    uint subValue = pos - _mtCyclicBufferSize;
                    pos -= subValue;
                    _mtPos = pos;
                    MtNormalize3(subValue, _sonOff, (int)_mtCyclicBufferSize * 2);
                }

                uint posRes = pos;
                int dEnd = MtGetMatchesSpecN2(
                    _mtBuffer + (int)lenLimit - 1,  // C: lenLimit pointer = buffer + lenLimit - 1
                    pos, _mtBuffer, _mtCutValue, dOff + (int)curPos,
                    kNumHashBytes - 1,  // _maxLen = numHashBytes - 1 = 3
                    _mtHashBufPos, dOff + (int)limit, _mtHashBufPos + (int)size,
                    cyc, _mtCyclicBufferSize,
                    out posRes);
                if (dEnd < 0)
                {
                    _mtFailureBT = true;
                    d[dOff] = 0;
                    return;
                }
                curPos = (uint)(dEnd - dOff);
                {
                    uint processed = posRes - pos;
                    pos = posRes;
                    _mtHashBufPos += (int)processed;
                    cyc += processed;
                    _mtBuffer += (int)processed;
                }
                {
                    uint processed2 = pos - _mtPos;
                    numProcessed += processed2;
                    _mtHashNumAvail -= processed2;
                    _mtPos = pos;
                }
                if (cyc == _mtCyclicBufferSize)
                    cyc = 0;
                _mtCyclicBufferPos = cyc;
            }
        }

        d[dOff] = curPos;
    }

    // C: MatchFinder_Normalize3 (SASUB_32 semantics: v < subValue -> v = subValue,
    // then subtract). Unreachable for < 4 GiB inputs; ported for completeness.
    void MtNormalize3(uint subValue, int off, int count)
    {
        uint[] items = _hash;
        for (int i = 0; i < count; i++)
        {
            uint v = items[off + i];
            if (v < subValue) v = subValue;
            items[off + i] = v - subValue;
        }
    }

    // C: GetMatchesSpecN_2 (LzFindOpt.c 223-400) — verbatim transcription with
    // pointers -> indices. son is accessed as _hash[_sonOff + rel]; d / hash /
    // limit / size are indices into _mtBtBuf / _mtHashBuf; lenLimit / cur are
    // indices into _data. Returns the final d index, or -1 for C's NULL (the
    // caller then sets failure_BT).
    //
    // Index notes:
    //  - C uses size_t for pos / _cyclicBufferPos / _maxLen to dodge an old-MSVC
    //    movsx bug; all values are < 2^32 here, so uint is equivalent.
    //  - len0/len1/len are Byte* in C; every use is a comparison or an offset into
    //    the same array (_data), so index arithmetic is equivalent.
    //  - pair/ptr0/ptr1/dest/src are CLzRef* (son); the son-relative offset can be
    //    negative before the wrap adjustment
    //    (cyc - delta + (cyc < delta ? cbs : 0)), which equals the signed int
    //    arithmetic used here (|offset| <= cyclicBufferSize < 2^31).
    int MtGetMatchesSpecN2(int lenLimitIdx, uint pos, int cur, uint cutValue, int dIdx,
        uint maxLenParam, int hashIdx, int limitIdx, int sizeIdx, uint cycParam, uint cbsParam, out uint posRes)
    {
        byte[] data = _data;
        uint[] son = _hash;
        int sonOff = _sonOff;
        uint[] hb = _mtHashBuf;
        uint[] buf = _mtBtBuf;

        int d = dIdx;
        uint posL = pos;
        uint cyc = cycParam;
        uint cbs = cbsParam;
        uint cut = cutValue;
        int l0 = cur, l1 = cur;  // C: len0 = len1 = cur (per position, inside the else)

        do
        {
            if (hashIdx >= sizeIdx)
                break;

            uint delta = hb[hashIdx++];
            if (delta == 0)
            {
                posRes = posL;  // C: return NULL — caller ignores posRes on failure
                return -1;
            }

            lenLimitIdx++;  // C: lenLimit++

            uint cbsL = cbs;
            if (posL < cbsL)
            {
                if (delta > posL)
                {
                    posRes = posL;
                    return -1;  // C: return NULL
                }
                cbsL = posL;
            }

            if (delta >= cbsL)
            {
                int ptr1 = sonOff + ((int)cyc << 1);
                buf[d++] = 0;
                son[ptr1] = 0;      // kEmptyHashValue
                son[ptr1 + 1] = 0;
            }
            else
            {
                int distancesIdx = ++d;  // C: _distances = ++d
                int ptr0 = sonOff + ((int)cyc << 1) + 1;
                int ptr1 = sonOff + ((int)cyc << 1);
                cut = cutValue;  // C: cutValue = _cutValue (reset per position)
                l0 = l1 = cur;   // C: len0 = len1 = cur (reset per position)
                int maxLenIdx = cur + (int)maxLenParam;  // C: maxLen = cur + _maxLen (per position)

                for (;;)  // tree iterations
                {
                    int pairRel = (int)cyc - (int)delta + ((cyc < delta) ? (int)cbsL : 0);
                    int pair = sonOff + (pairRel << 1);
                    int diff = -(int)delta;  // C: diff = 0 - delta (ptrdiff_t)
                    int len = l0 < l1 ? l0 : l1;  // C: len = min(len0, len1)

                    uint pair0 = son[pair];  // USE_SON_PREFETCH

                    // C: len[diff] == len[0] — the candidate match byte vs the byte at the
                    // advancing len pointer (len0/len1 track verified prefixes from cur).
                    // lenLimitIdx is only the BOUND (++len != lenLimitIdx), not the comparee.
                    if (data[len + diff] == data[len])
                    {
                        if (++len != lenLimitIdx && data[len + diff] == data[len])
                            while (++len != lenLimitIdx)
                                if (data[len + diff] != data[len])
                                    break;
                        if (maxLenIdx < len)
                        {
                            maxLenIdx = len;
                            buf[d++] = (uint)(len - cur);
                            buf[d++] = delta - 1;

                            if (len == lenLimitIdx)
                            {
                                uint pair1 = son[pair + 1];  // USE_SON_PREFETCH: pair1 = pair[1]
                                son[ptr1] = pair0;  // *ptr1 = pair0
                                son[ptr0] = pair1;  // *ptr0 = pair1

                                buf[distancesIdx - 1] = (uint)(d - distancesIdx);  // _distances[-1]

                                // USE_LONG_MATCH_OPT: the following positions share delta and
                                // the maximal match; each emits a complete [2][pair] record
                                // (the leading 2 is that position's X header).
                                if (hashIdx >= sizeIdx || hb[hashIdx] != delta ||
                                    data[lenLimitIdx + diff] != data[lenLimitIdx] ||
                                    d >= limitIdx)
                                    break;

                                for (;;)
                                {
                                    buf[d++] = 2;
                                    buf[d++] = (uint)(lenLimitIdx - cur);
                                    buf[d++] = delta - 1;
                                    cur++;
                                    lenLimitIdx++;
                                    cyc++;
                                    {
                                        int dest = sonOff + ((int)cyc << 1);
                                        // C: src = dest + ((diff + (cyc < delta ? cbs : 0)) << 1)
                                        int src = dest + ((diff + ((cyc < delta) ? (int)cbsL : 0)) << 1);
                                        uint p0 = son[src];
                                        uint p1 = son[src + 1];
                                        son[dest] = p0;
                                        son[dest + 1] = p1;
                                    }
                                    posL++;
                                    hashIdx++;
                                    if (hashIdx >= sizeIdx || hb[hashIdx] != delta ||
                                        data[lenLimitIdx + diff] != data[lenLimitIdx] ||
                                        d >= limitIdx)
                                        break;
                                }
                                break;  // break from TREE iterations
                            }
                        }
                    }
                    {
                        uint curMatch = posL - delta;
                        if (data[len + diff] < data[len])  // C: len[diff] < len[0]
                        {
                            delta = son[pair + 1];
                            son[ptr1] = curMatch;
                            ptr1 = pair + 1;
                            l1 = len;
                            if (delta >= curMatch)
                            {
                                posRes = posL;
                                return -1;  // C: return NULL
                            }
                        }
                        else
                        {
                            delta = son[pair];
                            son[ptr0] = curMatch;
                            ptr0 = pair;
                            l0 = len;
                            if (delta >= curMatch)
                            {
                                posRes = posL;
                                return -1;  // C: return NULL
                            }
                        }
                        delta = posL - delta;

                        if (--cut == 0 || delta >= cbsL)
                        {
                            son[ptr0] = 0;
                            son[ptr1] = 0;
                            buf[distancesIdx - 1] = (uint)(d - distancesIdx);  // _distances[-1]
                            break;
                        }
                    }
                }
            }
            posL++;
            cyc++;
            cur++;
        }
        while (d < limitIdx);

        posRes = posL;
        return d;
    }
}