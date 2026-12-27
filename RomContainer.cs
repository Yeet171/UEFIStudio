// ASRock-style container ROMs: [0x1000-byte prefix][4K-aligned chip image]. The prefix starts with
// GUID 8ba63c4a-2377-fb48-803d-578cc1fec44d, which every ASUS .CAP shares, so the magic alone must NOT
// trigger a strip (CAP headers stay in the image).
// Strip only when: magic at 0; u32 @0x10 == 0x1000; size-0x1000 is 4K-aligned and >= 1 MB; and bytes
// 0x640..0x7FF are all zero (ASUS CAPs fill that window with 0xFF). A non-match loads verbatim.
// Stripping happens at load, so the tool works in chip coordinates and saves a chip-exact image.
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

    /// <summary>Load a ROM for editing, stripping a detected container prefix. Used by every full-ROM
    /// load; blob/stream loaders use File.ReadAllBytes. The "container:" announce line is meant to be
    /// grepped.</summary>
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