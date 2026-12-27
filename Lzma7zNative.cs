using System.Runtime.InteropServices;

namespace BiosEditor;

/// <summary>P/Invoke bridge to lzma7zenc.dll: 7-Zip 26.02's one-shot LzmaEncode (source and build
/// script in native/lzma7zenc/). Output is byte-identical to the managed Lzma7zEnc, and faster.
/// Availability is probed once; if the DLL is missing or broken, callers use the managed
/// engine.</summary>
static class Lzma7zNative
{
    const int kVersion = 260201;

    [DllImport("lzma7zenc.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int Lzma7zVersion();

    [DllImport("lzma7zenc.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int Lzma7zEncode(byte[] src, uint srcLen, int lc, int lp, int pb,
        uint dictSize, int numThreads, int writeEndMark, byte[] dst, uint dstCap, out uint dstLen);

    /// <summary>True when the DLL loaded and its export answers with the expected version.</summary>
    public static readonly bool Available;

    /// <summary>Why the DLL is unusable (null when Available) — diagnostics only.</summary>
    public static readonly string? LoadError;

    static Lzma7zNative()
    {
        // Never throws: a failing static ctor would poison every later access with
        // TypeInitializationException, so all load failures land in Available/LoadError.
        try
        {
            Available = Lzma7zVersion() == kVersion;
            LoadError = Available ? null : "version mismatch";
        }
        catch (Exception ex)
        {
            Available = false;
            LoadError = ex is DllNotFoundException or EntryPointNotFoundException ? "dll not found" : ex.Message;
        }
    }

    /// <summary>Encode src[0..srcLen). False when the DLL is unavailable or errors. One retry with more
    /// headroom covers OUTPUT_EOF.</summary>
    public static bool TryEncode(byte[] src, uint srcLen, int lc, int lp, int pb, uint dictSize,
        int numThreads, bool writeEndMark, out byte[] dst, out uint dstLen)
    {
        dst = Array.Empty<byte>();
        dstLen = 0;
        if (!Available) return false;

        // Harness sizing: len + len/2 + 4096 (LZMA1 worst case ~ +6.25% + header).
        uint cap = (uint)(srcLen + srcLen / 2 + 4096);
        byte[] buf = new byte[cap];
        int rc = Lzma7zEncode(src, srcLen, lc, lp, pb, dictSize, numThreads, writeEndMark ? 1 : 0, buf, cap, out dstLen);
        if (rc == 1)
        {
            uint cap2 = dstLen + Math.Max(65536u, srcLen / 16);
            if (cap2 <= cap) cap2 = cap * 2;
            buf = new byte[cap2];
            rc = Lzma7zEncode(src, srcLen, lc, lp, pb, dictSize, numThreads, writeEndMark ? 1 : 0, buf, cap2, out dstLen);
        }
        if (rc != 0) return false;
        dst = buf;
        return true;
    }
}