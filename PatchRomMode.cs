// Replace a whole decoded blob and rebuild the ROM.
//   UEFIStudio.exe --patchrom <rom> --blob=<blobBin> [--sec=0xOFF] [--out=<rom>]
// <blobBin> must be exactly as long as the target section's decoded blob (--sec, else the largest
// decoded LZMA section). The saved ROM is re-walked to verify.
namespace BiosEditor;

static class PatchRomMode
{
    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            string? blobPath = null;
            string? outPath = null;
            int? secOpt = null;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--blob=", StringComparison.OrdinalIgnoreCase)) blobPath = args[i][7..];
                else if (args[i].StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outPath = args[i][6..];
                else if (args[i].StartsWith("--sec=", StringComparison.OrdinalIgnoreCase)) secOpt = (int)Convert.ToUInt32(args[i][6..], 16);
            }
            if (romPath == null || blobPath == null)
                throw new Usage("--patchrom <rom> --blob=<blobBin> [--sec=0xOFF] [--out=<rom>]");
            byte[] rom = RomContainer.Load(romPath);
            byte[] patch = File.ReadAllBytes(blobPath);
            Console.WriteLine($"== PatchRomMode: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) + {Path.GetFileName(blobPath)} ({patch.Length:N0} bytes) ==");

            var w0 = new FfWalker(rom);
            w0.ScanImage(Array.Empty<int>());
            FfSection? tsec = null;
            if (secOpt != null)
            {
                var sloc = w0.LocateSection(secOpt.Value) ?? throw new Usage($"--sec 0x{secOpt.Value:X8}: no section found");
                tsec = sloc.Sec;
                if (tsec.Decoded == null) { Console.Error.WriteLine("--sec section is not a decodable LZMA section"); return 3; }
            }
            else
                foreach (var v in w0.Vols)
                    foreach (var f in v.Files)
                        foreach (var s in f.Sections)
                            if (s.Decoded != null && (tsec == null || s.Decoded!.Length > tsec.Decoded!.Length)) tsec = s;
            if (tsec?.Decoded == null) { Console.Error.WriteLine("no decoded LZMA section found"); return 3; }
            if (patch.Length != tsec.Decoded.Length)
            {
                Console.Error.WriteLine($"patch blob {patch.Length:N0} B != decoded blob {tsec.Decoded!.Length:N0} B (same-size patch only)");
                return 2;
            }
            Console.WriteLine($"   target sec 0x{tsec.Off:X8} decoded {tsec.Decoded.Length:N0} B");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rep = RomWriter.Rebuild(rom, tsec.Off, patch, 0, new List<SpliceEvent>());
            sw.Stop();
            foreach (var wv in rep.Warnings) Console.WriteLine($"   warn: {wv}");
            Console.WriteLine($"   rebuild {sw.ElapsedMilliseconds} ms; {rep.Desc}");

            if (outPath == null)
            {
                string stem = Path.GetFileName(romPath); // FULL name — version-suffixed extensions (.F4b/.170) must survive
                outPath = Path.Combine(Path.GetDirectoryName(romPath) ?? ".", stem + ".patched.ROM");
            }
            File.WriteAllBytes(outPath, rep.Rom);
            Console.WriteLine($"   wrote {outPath} ({rep.Rom.Length:N0} bytes)");

            // verify: re-walk the saved ROM; the target section must decode to the patch blob
            var w1 = new FfWalker(rep.Rom);
            var loc = w1.LocateSection(tsec.Off) ?? throw new InvalidOperationException("saved ROM: target section not found");
            if (loc.Sec.Decoded == null) { Console.Error.WriteLine("saved ROM: target section failed to decode"); return 2; }
            bool same = loc.Sec.Decoded.AsSpan().SequenceEqual(patch);
            Console.WriteLine(same
                ? "   VERIFY OK: saved ROM decodes to the patch blob"
                : "   VERIFY FAIL: saved ROM decodes to something else");
            return same ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --patchrom <rom> --blob=<blobBin> [--out=<rom>]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 3;
        }
    }
}