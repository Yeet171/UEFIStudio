// FfSecDecode.cs — single-section decode helper: parses ONE section header at an offset
// in the ROM and decodes its payload with whichever codec applies. Shared by:
//   - FfWalker.SecWalk (full-image walk; FfWalker fills its own header fields, then calls
//     this for the payload), and
//   - HiiEditorForm.DecodeTargetSection (Customize hub: decodes just the target section
//     instead of walking the whole image).
// Codec verdicts are census-verified against UEFIExtract reports on the 20-ROM sample
// matrix (C:\ai\uefitool\diag\test_tiano.py + --walkcmp ladder, 14 ROMs, zero failures):
//   type 0x01 Compressed: [ulen u32][ctype u8][payload];
//     ctype 1 = Tiano/EFI1.1 dual-format (Tiano.cs), 2 = AMI custom LZMA (13-byte header,
//     same as the GUID form), 0x86 = LZMAF86 (no usize; x86 branch conversion NOT applied),
//     0 = RAW (uncoded).
//   type 0x02 GUID-defined: body at DataOffset; LZMA GUIDs (98584EEE/235ED80E/EA2199BD) =
//     AMI custom LZMA; AD8012A3 = Tiano/EFI1.1; F53332CE/C0FA1E99 = AMD-Zlib (0x100-byte
//     header, CompressedSize u32 @+0x14, RFC1950 zlib at +0x100).
// Returns null when the section is not decodable; warn explains why.
using System;

namespace BiosEditor;

static class FfSecDecode
{
    /// <summary>
    /// Decode the section at secOff. codec: TIANO/EFI11/AMI-LZMA/LZMAF86/RAW/AMD-ZLIB
    /// (null when not decoded). ulen: declared uncompressed length when known.
    /// warn: failure/partial reason (null when clean).
    /// </summary>
    public static byte[]? Decode(byte[] rom, int secOff, out string? codec, out string? warn, out uint ulen)
    {
        codec = null; warn = null; ulen = 0;
        int p = secOff;
        if (p < 0 || p + 4 > rom.Length) { warn = "section header truncated"; return null; }
        uint ssz = (uint)(rom[p] | (rom[p + 1] << 8) | (rom[p + 2] << 16));
        byte styp = rom[p + 3];
        int hdr = 4;
        if (ssz == 0xFFFFFF)
        {
            if (p + 8 > rom.Length) { warn = "ext section header truncated"; return null; }
            ssz = (uint)(rom[p + 4] | (rom[p + 5] << 8) | (rom[p + 6] << 16) | ((uint)rom[p + 7] << 24));
            hdr = 8;
        }
        int secEnd = p + (int)ssz;
        if (secEnd > rom.Length) secEnd = rom.Length;
        int body = p + hdr;

        if (styp == 0x01)
        {
            if (body + 5 > secEnd) { warn = "compressed body truncated"; return null; }
            ulen = (uint)(rom[body] | (rom[body + 1] << 8) | (rom[body + 2] << 16) | ((uint)rom[body + 3] << 24));
            byte ctype = rom[body + 4];
            int pay = body + 5;
            if (ctype == 1)
            {
                var data = Tiano.Decompress(rom, pay, secEnd, out int alg, out string? dmg, out int outLen);
                if (data == null) { warn = "tiano: " + dmg; return null; }
                if (outLen != data.Length) data = data.AsSpan(0, outLen).ToArray();
                codec = alg == Tiano.AlgorithmTiano ? "TIANO" : "EFI11";
                if (dmg != null) warn = "tiano: " + dmg;
                return data;
            }
            if (ctype == 2)
            {
                var dec = LzmaDecoder.TryDecode(rom, pay, secEnd);
                codec = "AMI-LZMA";
                if (dec == null) warn = "LZMA decode failed";
                return dec;
            }
            if (ctype == 0x86)
            {
                // LZMAF86: [props u8][dict u32][stream], no usize - decode size = ulen.
                // NOTE: x86 branch conversion (z7_BranchConvSt_X86_Dec) NOT applied; no 0x86
                // sections exist on the sample matrix (UEFITool utility.cpp does convert).
                if (pay + 5 + 20 > secEnd) { warn = "LZMAF86 payload truncated"; return null; }
                byte props = rom[pay];
                uint dicRaw = (uint)(rom[pay + 1] | (rom[pay + 2] << 8) | (rom[pay + 3] << 16) | ((uint)rom[pay + 4] << 24));
                uint dicSize = dicRaw < 4096 ? 4096u : dicRaw;
                var d86 = new LzmaDecoder(props % 9, (props / 9) % 5, props / 45, dicSize);
                d86.Init();
                int inLen = secEnd - (pay + 5);
                byte[] input = new byte[inLen + 20];
                Array.Copy(rom, pay + 5, input, 0, inLen);
                byte[] dest = new byte[ulen];
                SRes res = d86.DecodeToBuf(dest, 0, (int)ulen, input, 0, inLen,
                    ELzmaFinishMode.Any, out _, out int destUsed, out _);
                if (res != SRes.Ok) { warn = $"LZMAF86 decode failed ({res})"; return null; }
                codec = "LZMAF86";
                return destUsed == (int)ulen ? dest : dest.AsSpan(0, destUsed).ToArray();
            }
            if (ctype == 0)
            {
                int inLen = secEnd - pay;
                if (inLen < 0) { warn = "RAW payload negative"; return null; }
                var raw = new byte[inLen];
                Array.Copy(rom, pay, raw, 0, inLen);
                codec = "RAW";
                if ((uint)inLen != ulen) warn = $"RAW len {inLen:X} != ulen {ulen:X}";
                return raw;
            }
            warn = $"unknown compression type 0x{ctype:X2}";
            return null;
        }

        if (styp == 0x02)
        {
            if (body + 20 > secEnd) { warn = "guided header truncated"; return null; }
            int doff = rom[body + 16] | (rom[body + 17] << 8);
            int pay = p + doff;
            if (FfConst.GuidAt(rom, body, FfConst.LzmaGuid)
                || FfConst.GuidAt(rom, body, FfConst.LzmaHpGuid)
                || FfConst.GuidAt(rom, body, FfConst.LzmaMsGuid))
            {
                if (pay + 13 > secEnd) { warn = "LZMA payload truncated"; return null; }
                ulen = (uint)((ulong)rom[pay + 5] | ((ulong)rom[pay + 6] << 8) | ((ulong)rom[pay + 7] << 16)
                            | ((ulong)rom[pay + 8] << 24) | ((ulong)rom[pay + 9] << 32) | ((ulong)rom[pay + 10] << 40)
                            | ((ulong)rom[pay + 11] << 48) | ((ulong)rom[pay + 12] << 56));
                var dec = LzmaDecoder.TryDecode(rom, pay, secEnd);
                codec = "AMI-LZMA";
                if (dec == null) warn = "LZMA decode failed";
                return dec;
            }
            if (FfConst.GuidAt(rom, body, FfConst.TianoGuid))
            {
                var data = Tiano.Decompress(rom, pay, secEnd, out int alg, out string? dmg, out int outLen);
                if (data == null) { warn = "tiano: " + dmg; return null; }
                if (outLen != data.Length) data = data.AsSpan(0, outLen).ToArray();
                codec = alg == Tiano.AlgorithmTiano ? "TIANO" : "EFI11";
                if (dmg != null) warn = "tiano: " + dmg;
                return data;
            }
            if (FfConst.GuidAt(rom, body, FfConst.AmdZlibGuid)
                || FfConst.GuidAt(rom, body, FfConst.AmdZlib2Guid))
            {
                // EFI_AMD_ZLIB_SECTION_HEADER: 0x100 bytes of zeros with LE_UINT32
                // CompressedSize @+0x14; plain zlib (RFC1950, "78 DA") follows.
                if (pay + 0x118 > secEnd) { warn = "AMD-Zlib payload truncated"; return null; }
                uint csize = (uint)(rom[pay + 0x14] | (rom[pay + 0x15] << 8) | (rom[pay + 0x16] << 16) | ((uint)rom[pay + 0x17] << 24));
                int dataOff = pay + 0x100;
                if (csize == 0 || dataOff + csize > secEnd) { warn = "AMD-Zlib payload truncated"; return null; }
                try
                {
                    using var ms = new System.IO.MemoryStream();
                    using (var zs = new System.IO.Compression.ZLibStream(
                        new System.IO.MemoryStream(rom, dataOff, (int)csize),
                        System.IO.Compression.CompressionMode.Decompress, true))
                        zs.CopyTo(ms);
                    var outBytes = ms.ToArray();
                    codec = "AMD-ZLIB";
                    ulen = (uint)outBytes.Length;
                    if (secEnd - dataOff != csize) warn = $"AMD-Zlib body {secEnd - dataOff:X} vs 0x100+{csize:X}";
                    return outBytes;
                }
                catch (Exception ex) { warn = "AMD-Zlib decode failed: " + ex.Message; return null; }
            }
            warn = "GUID " + FfConst.Canon(rom, body) + " not decodable";
            return null;
        }

        warn = $"section type 0x{styp:X2} not decodable";
        return null;
    }
}