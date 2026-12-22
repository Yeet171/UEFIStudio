/* lzma7zenc.c -- native LZMA1 encoder DLL for BiosEditor.
 *
 * Thin export surface over 7-Zip 26.02's one-shot LzmaEncode: the exact call the
 * diag/harness reference used (Init + level=5 + explicit dictSize/lc/lp/pb/
 * numThreads/writeEndMark; reduceSize stays -1 so Normalize never shrinks the
 * dict). Built with the harness's /O2 flags from diag/7zsrc-dl/C, plus /MT so
 * the packaged app carries no CRT dependency.
 *
 * Byte-identity with the managed Lzma7zEnc: the one-shot path runs
 * LzmaEncode -> LzmaEnc_MemEncode -> LzmaEnc_MemPrepare -> SetDataSize(srcLen)
 * BEFORE MatchFinder_Create, so hashMask derives from min(srcLen, dict) exactly
 * like the managed engine (LzFind.c:423-441). Verified byte-identical on the
 * 5-blob corpus (ST + MT2) and the ROM ladders.
 *
 * level=5 -> Normalize yields the factory config: algo=1 (optimal), fb=32,
 * mc=32, btMode=1, numHashBytes=4. numThreads: 1 = single-threaded; >1 only
 * TOGGLES the MT pipeline (worker count fixed at 2, C: LzmaEnc.c multiThread).
 *
 * Return: 0 = ok (*dstLen = stream bytes), 1 = dst too small (*dstLen = bytes
 * written; caller retries with headroom), 2 = encoder error (caller falls back
 * to the managed engine).
 */
#include <stdlib.h>
#include "7zTypes.h"
#include "LzmaEnc.h"

static void *NAlloc(ISzAllocPtr p, size_t size) { (void)p; return malloc(size != 0 ? size : 1); }
static void NFree(ISzAllocPtr p, void *a) { (void)p; free(a); }
static ISzAlloc gA = { NAlloc, NFree };

__declspec(dllexport) int __cdecl Lzma7zVersion(void) { return 260201; }

__declspec(dllexport) int __cdecl Lzma7zEncode(
    const unsigned char *src, unsigned srcLen,
    int lc, int lp, int pb,
    unsigned dictSize,
    int numThreads,
    int writeEndMark,
    unsigned char *dst, unsigned dstCap,
    unsigned *dstLen)
{
  CLzmaEncProps props;
  size_t cap = dstCap;
  Byte propsEnc[LZMA_PROPS_SIZE];
  size_t propsSize = LZMA_PROPS_SIZE;
  SRes res;

  LzmaEncProps_Init(&props);
  props.level = 5;
  props.dictSize = dictSize;
  props.lc = lc;
  props.lp = lp;
  props.pb = pb;
  props.numThreads = numThreads;
  props.writeEndMark = writeEndMark ? 1 : 0;

  res = LzmaEncode(dst, &cap, src, (SizeT)srcLen, &props, propsEnc, &propsSize,
      writeEndMark ? 1 : 0, NULL, &gA, &gA);

  if (res == SZ_OK)
  {
    *dstLen = (unsigned)cap;
    return 0;
  }
  if (res == SZ_ERROR_OUTPUT_EOF)
  {
    /* MemEncode: *destLen -= outStream.rem -> cap bytes written on overflow. */
    *dstLen = (unsigned)cap;
    return 1;
  }
  return 2;
}