/* lzma7zenc.c -- native LZMA1 encoder DLL: thin export over 7-Zip 26.02's one-shot
 * LzmaEncode at level 5 (algo=1, fb=32, mc=32, btMode=1, numHashBytes=4).
 *
 * Byte-identical to the managed Lzma7zEnc: the one-shot path calls SetDataSize
 * before MatchFinder_Create, so the hash mask derives from min(srcLen, dict) in both.
 * reduceSize stays -1 so Normalize never shrinks the dict.
 * numThreads: 1 = single-threaded; >1 only toggles the MT pipeline.
 *
 * Return: 0 = ok (*dstLen = stream bytes), 1 = dst too small (caller retries with
 * headroom), 2 = encoder error (caller falls back to the managed engine).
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