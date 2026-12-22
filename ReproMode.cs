// ReproMode.cs — headless reproduction of a GUI rename + Save ROM session (--reproedit).
//
//   UEFIStudio.exe --reproedit <rom> --off=<blobOff> --text=<newText> [--sec=0xOFF] [--cmp=<rom>] [--out=dir]
//
// Target = --sec, else the largest decoded LZMA section (same override as
// RomSaveMode/RenameMode; E7A70/XAPEX setup blobs need it explicitly).
//
// Mimics exactly what HiiEditorForm does on a ROM load + Ctrl+R:
//   1. FfWalker scan, largest decoded LZMA section = target (same as AutoBind's
//      decBlobs[0] for boards with a single big compressed FV).
//   2. Carve the Setup file (GUID 899407D7) out of the decoded blob using the SAME
//      triple validation as AutoBind.ScanDecoded (known file type, size fits,
//      State == 0xF8, LARGE_FILE attr bit -> 32-byte header). First valid hit wins.
//      No hit (container-class blob: [u32][PE32], no FFS headers - E7A70IMS/XAPEX)
//      -> carve = entire decoded blob (decOff=0), same fallback as RomSaveMode.
//   3. Apply a Mode-A style same-size UCS-2 rewrite at --off (blob coordinates):
//      the new text is space-padded to the old slot size (shorter text) or must fit
//      (no growth — Mode B compaction is out of scope here).
//   4. RomWriter.Rebuild(rom, secOff, carve, decOff, evs: []) — evs is empty because
//      on the edited reference ROM the splices DeriveSplices produced were net-zero
//      (decoded blob diff was exactly the edited bytes).
//   5. Write <stem>.repro.ROM to --out and, with --cmp, byte-diff against the
//      reference ROM (md5 + first/last/count) to answer "does the current build
//      reproduce this ROM?".
using System.Security.Cryptography;

namespace BiosEditor;

static class ReproMode
{
    static readonly HashSet<byte> DecTypes = new()
        { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0F, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0xFE };

    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            int off = -1; string? text = null; string? cmpPath = null;
            int? secOpt = null;
            string outDir = romPath != null ? (Path.GetDirectoryName(romPath) ?? ".") : ".";
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--off=", StringComparison.OrdinalIgnoreCase)) off = (int)Convert.ToUInt32(args[i][6..], 16);
                else if (args[i].StartsWith("--text=", StringComparison.OrdinalIgnoreCase)) text = args[i][7..];
                else if (args[i].StartsWith("--cmp=", StringComparison.OrdinalIgnoreCase)) cmpPath = args[i][6..];
                else if (args[i].StartsWith("--sec=", StringComparison.OrdinalIgnoreCase)) secOpt = Convert.ToInt32(args[i][6..], 16);
                else if (args[i].StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outDir = args[i][6..];
            }
            if (romPath == null || off < 0 || text == null)
                throw new Usage("--reproedit <rom> --off=<blobOff> --text=<newText> [--sec=0xOFF] [--cmp=<rom>] [--out=dir]");
            byte[] rom = File.ReadAllBytes(romPath);
            string stem = Path.GetFileName(romPath); // FULL name — version-suffixed extensions (.F4b/.170) must survive
            Console.WriteLine($"== ReproMode: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) ==");

            // 1. target section: --sec, else largest decoded LZMA section.
            var w0 = new FfWalker(rom);
            w0.ScanImage(Array.Empty<int>());
            FfSection? tsec = null;
            if (secOpt != null)
            {
                var loc = w0.LocateSection(secOpt.Value) ?? throw new Usage($"--sec 0x{secOpt.Value:X8}: no section found");
                tsec = loc.Sec;
            }
            else
            foreach (var v in w0.Vols)
                foreach (var f in v.Files)
                    foreach (var s in f.Sections)
                        if (s.Decoded != null && (tsec == null || s.Decoded!.Length > tsec.Decoded!.Length)) tsec = s;
            if (tsec == null || tsec.Decoded == null)
            { Console.Error.WriteLine(secOpt != null ? $"--sec 0x{secOpt.Value:X8}: section is not a decodable LZMA section" : "no decoded LZMA section found"); return 3; }
            byte[] decoded = tsec.Decoded;
            Console.WriteLine($"   target sec 0x{tsec.Off:X8} decoded {decoded.Length:N0} B");

            // 2. carve Setup (899407D7) like AutoBind.ScanDecoded — first valid hit.
            byte[] pre = { 0xd7, 0x07, 0x94, 0x89 };
            int decOff = -1, carveLen = 0;
            for (int i = 0; i + 24 <= decoded.Length; i++)
            {
                if (decoded[i] != pre[0] || decoded[i + 1] != pre[1] || decoded[i + 2] != pre[2] || decoded[i + 3] != pre[3]) continue;
                int hdr = (decoded[i + 19] & 0x01) != 0 ? 32 : 24;
                int to = hdr == 32 ? 30 : 18, so = hdr == 32 ? 24 : 20, sto = hdr == 32 ? 31 : 23;
                if (i + hdr > decoded.Length) continue;
                if (!DecTypes.Contains(decoded[i + to])) continue;
                long size = hdr == 32
                    ? (long)decoded[i + so] | ((long)decoded[i + so + 1] << 8) | ((long)decoded[i + so + 2] << 16) | ((long)decoded[i + so + 3] << 24)
                    : decoded[i + so] | (decoded[i + so + 1] << 8) | (decoded[i + so + 2] << 16);
                if (size < 0x40 || size > decoded.Length - i) continue;
                if (decoded[i + sto] != 0xF8) continue;
                decOff = i; carveLen = (int)size;
                break;
            }
            if (decOff < 0)
            {
                // Container-class fallback (E7A70IMS/XAPEX): the [u32][PE32] blob carries no
                // FFS file headers, so the Setup GUID scan finds nothing. The entire blob is
                // the carve frame - same fallback as RomSaveMode/RenameMode/GUI AutoBind.
                // ReproMode is byte-level (--off is in blob coordinates), so no HII structure
                // is required for this to be meaningful.
                decOff = 0; carveLen = decoded.Length;
                Console.WriteLine("   no valid Setup file in decoded blob - container-class: carve = entire blob");
            }
            else Console.WriteLine($"   Setup carve @blob+0x{decOff:X8} len 0x{carveLen:X8} ({carveLen:N0} B)");
            if (off < decOff || off + 2 > decOff + carveLen)
            { Console.Error.WriteLine($"--off 0x{off:X8} outside carve [0x{decOff:X8},0x{decOff + carveLen:X8})"); return 3; }

            // 3. Mode-A style same-size UCS-2 rewrite at blob offset.
            byte[] work = new byte[carveLen];
            Array.Copy(decoded, decOff, work, 0, carveLen);
            int wOff = off - decOff;
            int oldLen = 0;
            while (wOff + oldLen + 2 <= carveLen)
            {
                byte b0 = work[wOff + oldLen], b1 = work[wOff + oldLen + 1];
                if (b1 != 0 || b0 == 0) break;
                oldLen += 2;
            }
            if (oldLen == 0) { Console.Error.WriteLine($"no UCS-2 text at blob+0x{off:X8}"); return 3; }
            string oldText = System.Text.Encoding.Unicode.GetString(work, wOff, oldLen);
            byte[] newText = System.Text.Encoding.Unicode.GetBytes(text);
            if (newText.Length > oldLen)
            { Console.Error.WriteLine($"new text {newText.Length} B > slot {oldLen} B (Mode-B growth not supported here)"); return 3; }
            byte[] slot = new byte[oldLen];
            Array.Copy(newText, slot, newText.Length);
            for (int i = newText.Length; i < oldLen; i += 2) { slot[i] = 0x20; slot[i + 1] = 0x00; }
            Array.Copy(slot, 0, work, wOff, oldLen);
            Console.WriteLine($"   rewrite @blob+0x{off:X8}: '{oldText}' ({oldLen} B) -> '{text}' ({newText.Length} B, slot space-padded)");

            // 4. rebuild (GUI path: carve placed back at decOff, no splices).
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rep = RomWriter.Rebuild(rom, tsec.Off, work, decOff, new List<SpliceEvent>());
            sw.Stop();
            foreach (var wv in rep.Warnings) Console.WriteLine($"   warn: {wv}");
            Console.WriteLine($"   rebuild {sw.ElapsedMilliseconds} ms; {rep.Desc}");

            // 5. write + compare.
            string outPath = Path.Combine(outDir, stem + ".repro.ROM");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(outPath, rep.Rom);
            static string Md5(byte[] d) => Convert.ToHexString(MD5.HashData(d)).ToLowerInvariant();
            Console.WriteLine($"   wrote {outPath}");
            Console.WriteLine($"   repro md5 {Md5(rep.Rom)}");
            if (cmpPath != null)
            {
                byte[] cmp = File.ReadAllBytes(cmpPath);
                Console.WriteLine($"   cmp   md5 {Md5(cmp)}  ({Path.GetFileName(cmpPath)})");
                if (cmp.Length != rep.Rom.Length) { Console.WriteLine("   LENGTH DIFFERS"); return 1; }
                int count = 0, first = -1, last = -1;
                for (int i = 0; i < cmp.Length; i++)
                    if (rep.Rom[i] != cmp[i]) { if (first < 0) first = i; last = i; count++; }
                if (count == 0) { Console.WriteLine("   *** IDENTICAL — current build reproduces the reference ROM byte-for-byte ***"); return 0; }
                Console.WriteLine($"   {count} differing byte(s), range 0x{first:X8}..0x{last:X8}");
                // show first few diffs
                int shown = 0;
                for (int i = first; i <= last && shown < 12; i++)
                    if (rep.Rom[i] != cmp[i]) { Console.WriteLine($"     0x{i:X8}: repro {rep.Rom[i]:02X} vs cmp {cmp[i]:02X}"); shown++; }
                return 1;
            }
            return 0;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --reproedit <rom> --off=<blobOff> --text=<newText> [--sec=0xOFF] [--cmp=<rom>] [--out=dir]  ({u.Message})");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("reproedit failed: " + ex);
            return 2;
        }
    }
}