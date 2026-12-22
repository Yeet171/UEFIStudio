// RomContainer.cs — ASRock-style container ROM handling (2026-12-22).
//
// Some vendor downloads wrap the EXACT chip image in a small container:
//     [0x1000-byte header/prefix][chip image, 4K-aligned]
// e.g. ASRock Z97 Ex4 "Z97Ex42.60A": 8,392,704 bytes = 4 KB prefix + 8 MB chip,
// chip[y] == rom[y+0x1000] verified over megabytes; flashing rom[0x1000:] is the
// correct chip write (the z97fix_clean.ROM proof). The header starts with the AMI
// container magic GUID 8ba63c4a-2377-fb48-803d-578cc1fec44d — which is SHARED with
// every ASUS .CAP file, so the magic alone must NOT trigger a strip (the CAP
// pipeline is battle-tested with the header kept in-image; EZ Flash / AI Flashback
// consume .CAP files as-is and their headers carry board metadata).
//
// Discriminator (validated over the whole 97-board corpus — 22 GUID-matching
// files: 2 ASRock containers + 20 ASUS CAPs):
//   * magic GUID at 0                                    (shared by both families)
//   * u32 @0x10 == 0x1000 (the header's own prefix len)  (ASRock + modern CAPs;
//                                                         old CAPs say 0x1c/0x800)
//   * chip = size-0x1000 is 4K-aligned and >= 1 MB       (sanity)
//   * bytes 0x640..0x7FF all ZERO: ASRock zero-pads the prefix tail while every
//     ASUS CAP in the corpus 0xFF-fills that exact window (the family separator)
// Failure mode is safe: a file that does not match loads verbatim (old behavior).
// A future ASRock file that FF-pads would simply not strip — never a wrong strip.
//
// Stripping happens at LOAD (RomContainer.Load): the whole tool then works in
// chip coordinates and every save emits a chip-exact, directly flashable image.
// The prefix is vendor metadata for the flash utility; a programmer-flashed chip
// does not need it, and a chip-exact output is what fixes "file is 4 KB larger
// than the factory chip" (secure-flash-violation territory).
static class RomContainer
{
    public const int PrefixLen = 0x1000;

    static readonly byte[] Magic =
    {
        0x8b, 0xa6, 0x3c, 0x4a, 0x23, 0x77, 0xfb, 0x48,
        0x80, 0x3d, 0x57, 0x8c, 0xc1, 0xfe, 0xc4, 0x4d,
    };

    /// <summary>Prefix length in bytes, or 0 when the image is not a container.</summary>
    public static int DetectPrefix(byte[] rom)
    {
        if (rom.Length <= PrefixLen + 0x100000) return 0;          // chip must be >= 1 MB
        if ((rom.Length - PrefixLen) % 0x1000 != 0) return 0;      // chip image is 4K-aligned
        for (int i = 0; i < 16; i++) if (rom[i] != Magic[i]) return 0;
        if (rom[0x10] != 0x00 || rom[0x11] != 0x10 || rom[0x12] != 0x00 || rom[0x13] != 0x00) return 0;
        for (int i = 0x640; i < 0x800; i++) if (rom[i] != 0x00) return 0;  // ASRock zero-pad window
        return PrefixLen;
    }

    /// <summary>Strip the container prefix if present; otherwise return the image unchanged.</summary>
    public static byte[] Strip(byte[] rom)
    {
        int p = DetectPrefix(rom);
        return p > 0 ? rom[PrefixLen..] : rom;
    }

    /// <summary>
    /// Load a ROM file for editing: read + strip a detected container prefix + announce.
    /// Used by every full-ROM load (GUI OpenRom and all CLI modes); blob/stream loaders
    /// keep plain File.ReadAllBytes. Announce line is grep-stable ("container:").
    /// </summary>
    public static byte[] Load(string path)
    {
        byte[] d = File.ReadAllBytes(path);
        int p = DetectPrefix(d);
        if (p > 0)
            Console.WriteLine($"container: stripped 0x{p:X}-byte prefix from '{Path.GetFileName(path)}'" +
                $" — chip image {d.Length - p:N0} bytes (0x{d.Length - p:X}); saves are chip-exact (flashable as-is)");
        return p > 0 ? d[p..] : d;
    }
}