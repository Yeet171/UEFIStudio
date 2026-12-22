using System.Diagnostics;

namespace BiosEditor;

static class Program
{
    // Known-good LZMA section in the analyzed target BIOS (Z890 Taichi OCF 3.23):
    // decoded reference = C:\ai\uefitool\lzma_out\dec_010900A8.bin (33,030,160 bytes)
    const int DefaultSelfTestSec = 0x10900A8;

    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        // To customize application configuration such as set high DPI settings or default font,
        // see https://aka.ms/applicationconfiguration.
        // NOTE: Initialize() must come FIRST — it calls SetCompatibleTextRenderingDefault,
        // which throws if any window was created before it. SetColorMode(Dark) creates the
        // hidden theme-tracking window internally, so calling it before Initialize() made
        // every headless mode (--selftest/--imglist/...) crash at startup.
        ApplicationConfiguration.Initialize();
        // OS-themed controls (scrollbars, dialogs, tooltips, menus) must opt into dark
        // before the first window is created; must precede any form construction.
        // .NET 10 native API — drives uxtheme SetPreferredAppMode(ForceDark) internally
        // and themes every window. The manual uxtheme ordinal recipe did NOT work on
        // Win11 24H2 (scrollbars stayed light); SetColorMode is the supported path.
        Application.SetColorMode(SystemColorMode.Dark);

        // --mt N (anywhere in args): match-finder thread count for every Lzma7zEnc
        // save/swap/encrt encode (byte-identical at any count; see Lzma7zEnc.MtThreads).
        // --engine=cs|native (anywhere): force the managed encoder or require the
        // native lzma7zenc.dll engine (default: native when the DLL loads). Both are
        // not mode flags — modes dispatch on args[0] below — so they are consumed here.
        for (int i = 0; i < args.Length; i++)
        {
            if (i + 1 < args.Length && args[i] == "--mt" && int.TryParse(args[i + 1], out int mtN) && mtN >= 1)
                Lzma7zEnc.MtThreads = mtN;
            else if (args[i].StartsWith("--engine=", StringComparison.OrdinalIgnoreCase))
            {
                string eng = args[i][9..];
                if (eng.Equals("cs", StringComparison.OrdinalIgnoreCase)) Lzma7zEnc.UseNativeEngine = false;
                else if (eng.Equals("native", StringComparison.OrdinalIgnoreCase)) Lzma7zEnc.UseNativeEngine = true;
            }
        }

        if (args.Length > 0 && args[0] == "--selftest")
        {
            Environment.Exit(SelfTest(args));
        }

        if (args.Length > 0 && args[0] == "--walk")
        {
            Environment.Exit(WalkMode(args));
        }

        if (args.Length > 0 && args[0] == "--walkcmp")
        {
            Environment.Exit(WalkCmpMode(args));
        }

        if (args.Length > 0 && args[0] == "--ifr")
        {
            Environment.Exit(IfrValidate.Run(args));
        }

        if (args.Length > 0 && args[0] == "--hii")
        {
            Environment.Exit(HiiMode(args));
        }

        if (args.Length > 0 && args[0] == "--browser")
        {
            Environment.Exit(BrowserMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--suppwhy")
        {
            Environment.Exit(SuppWhyMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--encrt")
        {
            Environment.Exit(EncrtMode(args));
        }

        if (args.Length > 0 && args[0] == "--dumpdec")
        {
            Environment.Exit(DumpDecMode(args));
        }

        if (args.Length > 0 && args[0] == "--tianopack")
        {
            Environment.Exit(TianoPackMode(args));
        }

        if (args.Length > 0 && args[0] == "--romsave")
        {
            Environment.Exit(RomSaveMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--rename")
        {
            Environment.Exit(RenameMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--reproedit")
        {
            Environment.Exit(ReproMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--retarget")
        {
            Environment.Exit(RetargetMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--caps")
        {
            Environment.Exit(CapsMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--patchrom")
        {
            Environment.Exit(PatchRomMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--imglist")
        {
            Environment.Exit(ImageSwapMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--imgswap")
        {
            Environment.Exit(ImageSwapMode.Run(args));
        }

        if (args.Length > 0 && args[0] == "--ucodelist")
        {
            Environment.Exit(UcodeScan.Run(args));
        }

        if (args.Length > 0 && args[0] == "--ucodeswap")
        {
            Environment.Exit(UcodeSwap.Run(args));
        }

        if (args.Length > 0 && args[0] == "--guitree")
        {
            Environment.Exit(GuiTreeMode.Run(args));
        }

        // GUI mode: optional bare path arg auto-opens that ROM (anything not --flag).
        string? auto = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : null;
        if (auto != null)
        {
            // Startup ROM: MainForm begins hidden (its ctor force-creates the handle
            // and queues the load) so the FFS-tree window never flashes; the
            // auto-opened HII editor becomes the only visible window. Bare run loop —
            // nothing is force-shown. Exits when the hidden MainForm closes (wired
            // from the editor's FormClosed), or the tree shows itself when no HII
            // browser could be opened / the load failed.
            var mf = new MainForm(auto);
            mf.FormClosed += (_, _) => Application.Exit();
            Application.Run();
        }
        else
        {
            Application.Run(new MainForm(auto));
        }
    }

    // UEFIStudio.exe --selftest <rom> <outBin> [refBin] [--sec=0xOFFSET]
    // Decodes one LZMA-compressed FFS section from the ROM, writes the decoded
    // bytes to outBin, and (if refBin is given) compares byte-for-byte.
    static int SelfTest(string[] args)
    {
        try
        {
            string romPath = args.Length > 1 ? args[1]
                : throw new Usage("missing <rom>");
            string outPath = args.Length > 2 ? args[2]
                : throw new Usage("missing <outBin>");
            string? refPath = args.Length > 3 && !args[3].StartsWith("--") ? args[3] : null;
            int sec = DefaultSelfTestSec;
            bool secGiven = false;
            foreach (var a in args)
                if (a.StartsWith("--sec="))
                { sec = Convert.ToInt32(a.Substring(6), 16); secGiven = true; }

            if (!File.Exists(romPath)) throw new Usage($"ROM file not found: {romPath}");
            byte[] rom = RomContainer.Load(romPath);

            byte[] dec;
            if (!secGiven && (sec + 4 > rom.Length || rom[sec + 3] != 2))
            {
                // The built-in default offset was calibrated on the Z890 dev ROM; on any other
                // board it can land outside the image or on non-header bytes. Auto-pick the
                // largest decoded LZMA section (the --romsave preference) instead of failing
                // opaquely on an offset that only exists on the calibration board.
                Console.WriteLine($"note: default section 0x{sec:X} is not a compressed section on this ROM ({rom.Length:N0} bytes) - auto-picking the largest decoded LZMA section");
                var w = new FfWalker(rom);
                w.ScanImage(Array.Empty<int>());
                FfSection? best = null;
                foreach (var v in w.Vols) foreach (var f in v.Files) foreach (var s in f.Sections)
                    if (s.Decoded != null && (best == null || s.Decoded.Length > best.Decoded!.Length)) best = s;
                if (best == null) throw new Usage("no decoded LZMA section found - pass --sec=0xOFFSET");
                sec = best.Off; dec = best.Decoded;
                Console.WriteLine($"section 0x{sec:X}: auto-picked, decoded {dec.Length:N0} bytes");
            }
            else
            {
                if (sec + 4 > rom.Length)
                    throw new Usage($"section 0x{sec:X} outside ROM ({rom.Length} bytes)");

                // FFS section header: ssz = 3-byte size at sec, styp at sec+3, doff = LE16 at sec+20
                int styp = rom[sec + 3];
                int ssz = rom[sec] | (rom[sec + 1] << 8) | (rom[sec + 2] << 16);
                int doff = rom[sec + 20] | (rom[sec + 21] << 8);
                int pay = sec + doff;
                int secEnd = sec + ssz;
                Console.WriteLine($"section 0x{sec:X}: styp={styp} ssz={ssz} (0x{ssz:X}) doff={doff} pay=0x{pay:X} secEnd=0x{secEnd:X}");
                if (styp != 2)
                    throw new Usage($"section type {styp} is not compressed (expected 2)");

                byte[]? d = LzmaDecoder.TryDecode(rom, pay, secEnd);
                if (d == null)
                {
                    Console.WriteLine("FAIL: TryDecode returned null");
                    if (refPath != null && LzmaDecoder.LastPartial != null)
                    {
                        File.WriteAllBytes(outPath + ".partial", LzmaDecoder.LastPartial);
                        byte[] @ref = File.ReadAllBytes(refPath);
                        int n = Math.Min(@ref.Length, LzmaDecoder.LastPartial.Length);
                        int m = -1;
                        for (int i = 0; i < n; i++)
                            if (LzmaDecoder.LastPartial[i] != @ref[i]) { m = i; break; }
                        if (m < 0)
                            Console.WriteLine($"partial: all {n:N0} compared bytes match ref; wrote {outPath}.partial ({LzmaDecoder.LastPartial.Length:N0} bytes)");
                        else
                            Console.WriteLine($"partial: first mismatch at {m} (0x{m:X}): got 0x{LzmaDecoder.LastPartial[m]:X2}, ref 0x{@ref[m]:X2}; wrote {outPath}.partial ({LzmaDecoder.LastPartial.Length:N0} bytes)");
                    }
                    return 2;
                }
                dec = d;
                Console.WriteLine($"decoded {dec.Length:N0} bytes");
            }
            File.WriteAllBytes(outPath, dec);

            if (refPath != null)
            {
                byte[] @ref = File.ReadAllBytes(refPath);
                if (@ref.Length != dec.Length)
                {
                    Console.WriteLine($"FAIL: length mismatch: got {dec.Length:N0}, ref {@ref.Length:N0}");
                    return 3;
                }
                for (int i = 0; i < dec.Length; i++)
                {
                    if (dec[i] != @ref[i])
                    {
                        Console.WriteLine($"FAIL: first byte mismatch at 0x{i:X} ({i}): got 0x{dec[i]:X2}, ref 0x{@ref[i]:X2}");
                        return 3;
                    }
                }
                Console.WriteLine($"PASS: byte-for-byte match vs {refPath} ({dec.Length:N0} bytes)");
            }
            return 0;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --selftest <rom> <outBin> [refBin] [--sec=0xOFFSET]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 4;
        }
    }

    // UEFIStudio.exe --walk <rom> [refBin]
    // Full-image FfWalker run, validated against the known HITS offsets and the
    // validated LZMA section 0x10900A8 (refBin = expected decoded bytes, optional).
    static int WalkMode(string[] args)
    {
        try
        {
            string romPath = args.Length > 1 ? args[1]
                : throw new Usage("missing <rom>");
            string? refPath = args.Length > 2 && !args[2].StartsWith("--") ? args[2] : null;

            if (!File.Exists(romPath)) throw new Usage($"ROM file not found: {romPath}");
            byte[] rom = RomContainer.Load(romPath);
            var w = new FfWalker(rom);
            int[] known = { 0x1000000, 0x1070000, 0x19D0000, 0x1B10000, 0x1C70000,
                            0x1D30000, 0x1DA0000, 0x1E70000, 0x1E80000 };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var extra = w.ScanImage(known);
            sw.Stop();
            Console.WriteLine($"walked {w.Vols.Count} volumes in {sw.ElapsedMilliseconds} ms ({extra.Count} extra found by scan)");
            Console.WriteLine($"files={w.CountFiles()} sections={w.CountSections()} lzmaSectionsDecoded={w.CountLzma()}");

            int fails = 0;

            // HITS coverage: each known hit offset must lie inside a walked FFS file
            // or section span (same marking rule as fvwalk.py).
            int[] hits = { 0x1070124, 0x10900AC, 0x19D0094, 0x1C70094, 0x1EFA1E0 };
            foreach (int h in hits)
            {
                bool covered = false;
                string where = "";
                foreach (var v in w.Vols)
                {
                    foreach (var f in v.Files)
                    {
                        if (h >= f.Off && h < f.Off + (int)f.Size)
                        { covered = true; where = $"file 0x{f.Off:X8} ({FfConst.TypeName(f.FileType)})"; break; }
                        foreach (var s in f.Sections)
                            if (h >= s.Off && h < s.Off + (int)s.Size)
                            {
                                covered = true;
                                where = $"sec 0x{s.Off:X8} ({FfConst.SecName(s.Type)}) in file 0x{f.Off:X8}";
                                break;
                            }
                        if (covered) break;
                    }
                    if (covered) break;
                }
                Console.WriteLine((covered ? "HIT  " : "MISS ") + $" 0x{h:X}: " + (covered ? where : "NOT COVERED"));
                if (!covered) fails++;
            }

            // The validated LZMA section must appear in the walk, decoded, right length.
            FfSection? big = null;
            foreach (var v in w.Vols) foreach (var f in v.Files) foreach (var s in f.Sections)
                if (s.Off == 0x10900A8) big = s;
            if (big == null)
            {
                Console.WriteLine("FAIL: section 0x10900A8 not found in walk");
                fails++;
            }
            else if (big.Decoded == null)
            {
                Console.WriteLine("FAIL: section 0x10900A8 found but Decoded == null");
                fails++;
            }
            else if (big.Decoded.Length != 33_030_160)
            {
                Console.WriteLine($"FAIL: section 0x10900A8 decoded {big.Decoded.Length:N0} bytes, expected 33,030,160");
                fails++;
            }
            else
            {
                Console.WriteLine($"OK:   section 0x10900A8 decoded {big.Decoded.Length:N0} bytes");
                if (refPath != null)
                {
                    byte[] @ref = File.ReadAllBytes(refPath);
                    if (@ref.Length != big.Decoded.Length)
                    {
                        Console.WriteLine($"FAIL: ref length {@ref.Length:N0} != decoded {big.Decoded.Length:N0}");
                        fails++;
                    }
                    else
                    {
                        bool mismatch = false;
                        for (int i = 0; i < @ref.Length; i++)
                            if (big.Decoded[i] != @ref[i])
                            {
                                Console.WriteLine($"FAIL: ref mismatch at 0x{i:X} ({i}): got 0x{big.Decoded[i]:X2}, ref 0x{@ref[i]:X2}");
                                mismatch = true;
                                break;
                            }
                        if (!mismatch) Console.WriteLine($"PASS: byte-for-byte match vs {refPath}");
                        else fails++;
                    }
                }
            }

            int warnCount = 0;
            foreach (var v in w.Vols)
            {
                warnCount += v.Warnings.Count;
                foreach (var f in v.Files)
                {
                    warnCount += f.Warnings.Count;
                    foreach (var s in f.Sections) warnCount += s.Warnings.Count;
                }
            }
            Console.WriteLine($"warnings={warnCount}");

            if (fails == 0) { Console.WriteLine("WALK PASS"); return 0; }
            Console.WriteLine($"WALK FAIL ({fails})");
            return 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --walk <rom> [refBin]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 4;
        }
    }

    // UEFIStudio.exe --walkcmp <rom> <report.txt>
    // Universality ladder: walk the ROM with FfWalker and diff the walked volumes/files/
    // sections against the PHYSICAL items of a UEFIExtract report (Type = Volume/File/Section
    // lines whose Base is 8 hex digits; N/A-base items are virtual, inside decompressed
    // parents, and are skipped). Exact off+size match required for every physical item.
    // Also verifies decode verdicts (DecodedLen == ulen/usize for every decoded section,
    // every physical "Compressed" report line decoded) and prints a codec census that
    // cross-checks against the Python census (C:\ai\uefitool\diag\test_tiano.py).
    static int WalkCmpMode(string[] args)
    {
        try
        {
            string romPath = args.Length > 1 ? args[1]
                : throw new Usage("missing <rom>");
            string repPath = args.Length > 2 && !args[2].StartsWith("--") ? args[2]
                : throw new Usage("missing <report>");
            byte[] rom = RomContainer.Load(romPath);
            var w = new FfWalker(rom);
            w.ScanImage(Array.Empty<int>());

            var wVol = new HashSet<(long, long)>();
            var wFile = new HashSet<(long, long)>();
            var wSec = new HashSet<(long, long)>();
            var codecCensus = new SortedDictionary<string, int>();
            var lenMismatch = new List<string>();
            foreach (var v in w.Vols)
            {
                wVol.Add((v.Off, v.FvLen));
                foreach (var f in v.Files)
                {
                    wFile.Add((f.Off, f.Size));
                    foreach (var s in f.Sections)
                    {
                        wSec.Add((s.Off, s.Size));
                        if (s.Codec != null)
                            codecCensus[s.Codec] = codecCensus.GetValueOrDefault(s.Codec) + 1;
                        if (s.Decoded != null && s.UncompressedLen != 0
                            && (uint)s.DecodedLen != s.UncompressedLen)
                            lenMismatch.Add($"sec 0x{s.Off:X8} {s.Codec}: DecodedLen {s.DecodedLen:X} != ulen {s.UncompressedLen:X}");
                    }
                }
            }

            var rx = new System.Text.RegularExpressions.Regex(
                @"^\s*(Section|File|Volume)\s+\|\s*([^|]*?)\s*\|\s*(N/A|[0-9A-F]{8})\s*\|\s*([0-9A-F]+)\s*\|",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            int volN = 0, fileN = 0, secN = 0, volMiss = 0, fileMiss = 0, secMiss = 0;
            int compN = 0, compUndec = 0;
            var missList = new List<string>();
            var undecList = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in rx.Matches(File.ReadAllText(repPath)))
            {
                string kind = m.Groups[1].Value;
                string subtype = m.Groups[2].Value;
                if (m.Groups[3].Value == "N/A") continue; // virtual item inside a decompressed parent
                long off = Convert.ToInt64(m.Groups[3].Value, 16);
                long size = Convert.ToInt64(m.Groups[4].Value, 16);
                if (kind == "Volume")
                {
                    volN++;
                    if (!wVol.Contains((off, size))) { volMiss++; if (missList.Count < 12) missList.Add($"Volume 0x{off:X8} size 0x{size:X}"); }
                }
                else if (kind == "File")
                {
                    fileN++;
                    if (!wFile.Contains((off, size))) { fileMiss++; if (missList.Count < 12) missList.Add($"File 0x{off:X8} size 0x{size:X} ({subtype})"); }
                }
                else
                {
                    secN++;
                    if (!wSec.Contains((off, size))) { secMiss++; if (missList.Count < 12) missList.Add($"Section 0x{off:X8} size 0x{size:X} ({subtype})"); }
                    else if (subtype == "Compressed")
                    {
                        compN++;
                        // find the walked section to check its decode verdict
                        foreach (var v in w.Vols) foreach (var f in v.Files) foreach (var s in f.Sections)
                            if (s.Off == off)
                            {
                                if (s.Decoded == null)
                                {
                                    compUndec++;
                                    if (undecList.Count < 12)
                                        undecList.Add($"sec 0x{off:X8} size 0x{size:X}: not decoded"
                                            + (s.Warnings.Count > 0 ? " [" + string.Join("; ", s.Warnings.Take(3)) + "]" : ""));
                                }
                                break;
                            }
                    }
                }
            }

            Console.WriteLine($"volumes: report={volN} walked-match={volN - volMiss} miss={volMiss}");
            Console.WriteLine($"files:   report={fileN} walked-match={fileN - fileMiss} miss={fileMiss}");
            Console.WriteLine($"sections: report={secN} walked-match={secN - secMiss} miss={secMiss}");
            Console.WriteLine($"compressed report lines={compN} undecoded={compUndec}");
            Console.WriteLine("codec census: " + string.Join(" ", codecCensus.Select(kv => $"{kv.Key}={kv.Value}")));
            foreach (var s in missList) Console.WriteLine("MISS " + s);
            foreach (var s in undecList) Console.WriteLine("UNDEC " + s);
            foreach (var s in lenMismatch.Take(12)) Console.WriteLine("LEN " + s);

            int fails = volMiss + fileMiss + secMiss + compUndec + lenMismatch.Count;
            if (fails == 0) { Console.WriteLine("WALKCMP PASS"); return 0; }
            Console.WriteLine($"WALKCMP FAIL ({fails})");
            return 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --walkcmp <rom> <report.txt>  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 4;
        }
    }

    // UEFIStudio.exe --hii <blob>
    // Headless HII editor self-test: scan a decoded blob for string/form packages,
    // run HiiEditorForm.SelfTest (labels + field rows for every op), report PASS/FAIL.
    static int HiiMode(string[] args)
    {
        try
        {
            string blobPath = args.Length > 1 ? args[1]
                : throw new Usage("missing <blob>");
            byte[] blob = File.ReadAllBytes(blobPath);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var strs = HiiScan.ScanStrings(blob);
            var frms = HiiScan.ScanForms(blob);
            sw.Stop();
            Console.WriteLine($"scanned {blob.Length:N0} bytes in {sw.ElapsedMilliseconds} ms: {strs.Count} string pkgs, {frms.Count} form pkgs");
            if (frms.Count == 0)
            {
                Console.WriteLine("FAIL: no form packages found");
                return 2;
            }
            using var ed = new HiiEditorForm(blob, Path.GetFileName(blobPath), strs, frms);
            int fails = ed.SelfTest(Console.Out);
            if (args.Any(a => a == "--show"))
            {
                // Exercise the real window: Load handler, tree rendering, interaction.
                Application.Run(ed);
                return fails == 0 ? 0 : 2;
            }
            if (fails == 0) { Console.WriteLine("HII PASS"); return 0; }
            Console.WriteLine($"HII FAIL ({fails} failing op(s))");
            return 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --hii <blob>  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 4;
        }
    }

    static string DiffInfo(byte[] a, byte[]? b)
    {
        if (b == null)
        {
            byte[]? p = LzmaDecoder.LastPartial;
            int pu = LzmaDecoder.LastPartialUsed;
            if (p != null && pu > 0)
            {
                int n = Math.Min(Math.Min(pu, p.Length), a.Length);
                for (int i = 0; i < n; i++)
                    if (a[i] != p[i]) return $"dec=null; partial({pu}) first diff at {i}: in=0x{a[i]:X2} dec=0x{p[i]:X2}";
                return $"dec=null; partial({pu}) matches input prefix — divergence is in symbol parsing after output byte {n}";
            }
            return "dec=null";
        }
        if (b.Length != a.Length) return $"len: dec={b.Length} vs in={a.Length}";
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return $"first diff at {i}: in=0x{a[i]:X2} dec=0x{b[i]:X2}";
        return "identical?!";
    }

    static void CompareSymLogs(string name, List<string> el, List<string> dl)
    {
        int m = Math.Min(el.Count, dl.Count);
        int first = -1;
        for (int i = 0; i < m; i++) if (el[i] != dl[i]) { first = i; break; }
        if (first < 0 && el.Count != dl.Count) first = m;
        if (first < 0) { Console.WriteLine($"  {name}: symlog identical ({el.Count} symbols)"); return; }
        Console.WriteLine($"  {name}: SYMLOG MISMATCH at symbol {first} (enc={el.Count} dec={dl.Count})");
        int lo = Math.Max(0, first - 8), hi = Math.Min(Math.Max(el.Count, dl.Count), first + 8);
        for (int i = lo; i < hi; i++)
        {
            string e = i < el.Count ? el[i] : "<eof>";
            string d = i < dl.Count ? dl[i] : "<eof>";
            Console.WriteLine(e == d ? $"    [{i}] {e}" : $"    [{i}] ENCMISMATCH enc={e} dec={d}");
        }
    }

    // Map a decoder prob index into encoder (tag, off) space, per the A_* region layout in
    // Lzma.cs (A_SpecPos=0, A_IsRep0Long=128, A_RepLenCoder=384, A_LenCoder=896,
    // A_IsMatch=1408, A_Align=1664, A_IsRep=1680, G0/G1/G2=1692/1704/1716, A_PosSlot=1728,
    // A_Literal=1984). isMatch/rep0Long cells are transposed: decoder (posState<<4)+state
    // vs encoder state*16+posState. Len trees: rel<256 -> low array (direct offset), else
    // high array at rel-256. lp=0 for both test blobs, so literal ctx offset is always 0.
    static string MapDecIdx(int idx)
    {
        if (idx >= 1984) return "lit," + (idx - 1984);
        if (idx >= 1728) return "posSlot," + (idx - 1728);
        if (idx >= 1716) return "isRepG2," + (idx - 1716);
        if (idx >= 1704) return "isRepG1," + (idx - 1704);
        if (idx >= 1692) return "isRepG0," + (idx - 1692);
        if (idx >= 1680) return "isRep," + (idx - 1680);
        if (idx >= 1664) return "align," + (idx - 1664);
        if (idx >= 1408) { int r = idx - 1408; return "isMatch," + ((r & 15) * 16 + (r >> 4)); }
        if (idx >= 896) { int r = idx - 896; return r < 256 ? "lenLow," + r : "lenHigh," + (r - 256); }
        if (idx >= 384) { int r = idx - 384; return r < 256 ? "repLenLow," + r : "repLenHigh," + (r - 256); }
        if (idx >= 128) { int r = idx - 128; return "rep0Long," + ((r & 15) * 16 + (r >> 4)); }
        return "specPos," + idx;
    }

    static void ShowOpDiff(string name, List<string> a, List<string> b, int at)
    {
        Console.WriteLine($"  {name}: first op diff @ {at}");
        int lo = Math.Max(0, at - 3), hi = Math.Min(Math.Min(a.Count, b.Count), at + 2);
        for (int i = lo; i < hi; i++)
            Console.WriteLine($"    op[{i}]: '{a[i]}' vs '{b[i]}'{(a[i] != b[i] ? "   <<<" : "")}");
    }

    // Reverse-tree ops (specPos/align): the 7-Zip encoder (RcTree_ReverseEncode: m=(m<<1)|bit)
    // and decoder (REV_BIT_VAR: i+=m;m+=m / m+=m;i+=m) walk DIFFERENT cell addresses for the
    // same bit sequence — inherent, not a bug (C harness + our decoder round-trip 20 MB with
    // it). Both walks are deterministic functions of (base, numBits, bits), so comparing bits
    // alone is sufficient to detect real divergence in these two regions.
    static string NormOp(string op)
    {
        int c1 = op.IndexOf(',');
        int c2 = op.IndexOf(',', c1 + 1);
        string tag = op.Substring(0, c1);
        return (tag == "specPos" || tag == "align") ? tag + ",|," + op.Substring(c2 + 1) : op;
    }

    // UEFIStudio.exe --encrt [--synth] [<inBin> <outFramed>] [--budget=N] [--lc=N --lp=N --pb=N --dic=0xSIZE]
    // LZMA encoder round-trip: encode -> framed payload -> LzmaDecoder.TryDecode -> byte-compare.
    // --synth runs a fixed suite of synthetic inputs; otherwise <inBin> <outFramed> are required.
    static int EncrtMode(string[] args)
    {
        try
        {
            int lc = 3, lp = 0, pb = 2;
            uint dic = 0x01000000;
            long budget = -1;
            bool synth = false;
            bool symlog = false;
            bool enc7z = false;
            string? payPath = null;
            var pos = new List<string>();
            foreach (var a in args)
            {
                if (a == "--synth") synth = true;
                else if (a == "--symlog") symlog = true;
                else if (a == "--enc7z") enc7z = true;
                else if (a.StartsWith("--pay=")) payPath = a.Substring(6);
                else if (a.StartsWith("--budget=")) budget = long.Parse(a.Substring(9));
                else if (a.StartsWith("--lc=")) lc = int.Parse(a.Substring(5));
                else if (a.StartsWith("--lp=")) lp = int.Parse(a.Substring(5));
                else if (a.StartsWith("--pb=")) pb = int.Parse(a.Substring(5));
                else if (a.StartsWith("--dic=")) dic = Convert.ToUInt32(a.Substring(6), 16);
                else if (!a.StartsWith("--")) pos.Add(a);
            }

            if (synth)
            {
                byte[] ff1k = new byte[1000];
                Array.Fill(ff1k, (byte)0xFF);
                byte[] ff28 = new byte[2_800_000];
                Array.Fill(ff28, (byte)0xFF);
                byte[] rand1m = new byte[1 << 20];
                new Random(12345).NextBytes(rand1m);
                byte[] phrase = "The quick brown fox jumps over the lazy dog. "u8.ToArray();
                byte[] text1m = new byte[1 << 20];
                for (int i = 0; i < text1m.Length; i++) text1m[i] = phrase[i % phrase.Length];
                var ms = new MemoryStream();
                var rnd = new Random(999);
                while (ms.Length < (2 << 20))
                {
                    int runLen = 1024 + rnd.Next(3000);
                    for (int i = 0; i < runLen; i++) ms.WriteByte(0xFF);
                    byte[] rb = new byte[4096];
                    rnd.NextBytes(rb);
                    ms.Write(rb);
                }

                var cases = new (string Name, byte[] Data)[]
                {
                    ("empty", Array.Empty<byte>()),
                    ("1byte", new byte[] { 0x42 }),
                    ("ff1k", ff1k),
                    ("ff2.8M", ff28),
                    ("rand1M", rand1m),
                    ("text1M", text1m),
                    ("mixed2M", ms.ToArray()),
                };
                int fails = 0;
                foreach (var (name, d) in cases)
                {
                    var el = new List<string>();
                    var dl = new List<string>();
                    if (symlog) { LzmaEncoder.SymLog = s => el.Add(s); LzmaDecoder.SymLog = s => dl.Add(s); }
                    var swEnc = Stopwatch.StartNew();
                    byte[] framed = enc7z ? Lzma7zEnc.Encode(d, lc, lp, pb, dic, Lzma7zEnc.MtThreads) : LzmaEncoder.Encode(d, lc, lp, pb, dic);
                    swEnc.Stop();
                    var swDec = Stopwatch.StartNew();
                    byte[]? dec = LzmaDecoder.TryDecode(framed, 0, framed.Length);
                    swDec.Stop();
                    if (symlog) { LzmaEncoder.SymLog = null; LzmaDecoder.SymLog = null; CompareSymLogs(name, el, dl); }
                    bool ok = dec != null && dec.AsSpan().SequenceEqual(d);
                    if (!ok) { fails++; Console.WriteLine($"  {name}: {DiffInfo(d, dec)}"); }
                    Console.WriteLine($"synth {name,-8} in={d.Length,9} framed={framed.Length,9} stream={framed.Length - 13,9} enc={swEnc.ElapsedMilliseconds,6}ms dec={swDec.ElapsedMilliseconds,6}ms  {(ok ? "PASS" : "FAIL")}");
                }
                Console.WriteLine(fails == 0 ? "ENCRT SYNTH PASS" : $"ENCRT SYNTH FAIL ({fails})");
                return fails == 0 ? 0 : 2;
            }

            string inPath = pos.Count > 0 ? pos[0] : throw new Usage("missing <inBin>");
            string outPath = pos.Count > 1 ? pos[1] : throw new Usage("missing <outFramed>");
            byte[] data = File.ReadAllBytes(inPath);
            var el2 = new List<string>();
            var dl2 = new List<string>();
            var eops = new List<string>();
            if (symlog && !enc7z) { LzmaEncoder.SymLog = s => el2.Add(s); LzmaDecoder.SymLog = s => dl2.Add(s); }
            if (symlog && enc7z)
            {
                Lzma7zEnc.EncSymLog = s => { if (el2.Count < 96) el2.Add(s); };
                Lzma7zEnc.RcOpLog = (t, o, b) => { if (eops.Count < 1200) eops.Add($"{t},{o},{b}"); };
            }
            var swE = Stopwatch.StartNew();
            byte[] framed2 = enc7z ? Lzma7zEnc.Encode(data, lc, lp, pb, dic, Lzma7zEnc.MtThreads) : LzmaEncoder.Encode(data, lc, lp, pb, dic);
            swE.Stop();
            if (symlog && enc7z) { Lzma7zEnc.EncSymLog = null; Lzma7zEnc.RcOpLog = null; }
            File.WriteAllBytes(outPath, framed2);
            var swD = Stopwatch.StartNew();
            byte[]? dec2 = LzmaDecoder.TryDecode(framed2, 0, framed2.Length);
            swD.Stop();
            if (symlog && !enc7z) { LzmaEncoder.SymLog = null; LzmaDecoder.SymLog = null; CompareSymLogs("file", el2, dl2); }
            long stream = framed2.Length - 13;
            bool ok2 = dec2 != null && dec2.AsSpan().SequenceEqual(data);
            if (!ok2) Console.WriteLine(DiffInfo(data, dec2));
            double ratio = data.Length > 0 ? 100.0 * stream / data.Length : 0.0;
            Console.WriteLine($"in={data.Length} framed={framed2.Length} stream={stream} ratio={ratio:0.00}% enc={swE.ElapsedMilliseconds}ms dec={swD.ElapsedMilliseconds}ms");
            if (payPath != null)
            {
                byte[] fp = File.ReadAllBytes(payPath);
                int n = Math.Min(framed2.Length, fp.Length);
                int firstDiff = -1;
                for (int i = 0; i < n; i++) if (framed2[i] != fp[i]) { firstDiff = i; break; }
                bool hdrSame = framed2.Length >= 13 && fp.Length >= 13 && framed2.AsSpan(0, 13).SequenceEqual(fp.AsSpan(0, 13));
                Console.WriteLine($"factory payload={fp.Length:N0} B  header13 match={hdrSame}  ours-factory={framed2.Length - fp.Length:+0;-0;0}");
                byte[]? decFac = LzmaDecoder.TryDecode(fp, 0, fp.Length);
                string facVerdict;
                if (decFac == null) facVerdict = "FAIL (null)";
                else if (decFac.Length != data.Length) facVerdict = $"len {decFac.Length} != {data.Length}";
                else
                {
                    int fd = -1;
                    for (int i = 0; i < data.Length; i++) if (decFac[i] != data[i]) { fd = i; break; }
                    facVerdict = fd < 0 ? "OK == dec.bin" : $"first diff @ {fd}";
                }
                Console.WriteLine($"our decoder on FACTORY stream: {facVerdict}");
                var fdl = new List<string>();
                var odl = new List<string>();
                var fops = new List<string>();
                var oops = new List<string>();
                bool rcLog = symlog && enc7z;
                LzmaDecoder.SymLog = s => { if (fdl.Count < 96) fdl.Add(s); };
                if (rcLog) LzmaDecoder.RcBitLog = (i2, b) => { if (fops.Count < 1200) fops.Add(MapDecIdx(i2) + "," + b); };
                LzmaDecoder.TryDecode(fp, 0, fp.Length);
                LzmaDecoder.SymLog = s => { if (odl.Count < 96) odl.Add(s); };
                if (rcLog) LzmaDecoder.RcBitLog = (i2, b) => { if (oops.Count < 1200) oops.Add(MapDecIdx(i2) + "," + b); };
                LzmaDecoder.TryDecode(framed2, 0, framed2.Length);
                LzmaDecoder.SymLog = null;
                LzmaDecoder.RcBitLog = null;
                int symN = Math.Min(Math.Min(fdl.Count, odl.Count), 96);
                for (int i = 0; i < symN; i++)
                {
                    bool hasEnc = symlog && enc7z && i < el2.Count;
                    string encCol = hasEnc ? $"  enc='{el2[i]}'" : "";
                    bool diff = fdl[i] != odl[i] || (hasEnc && el2[i] != fdl[i]);
                    Console.WriteLine($"  sym[{i,2}]: fac='{fdl[i]}'  ours='{odl[i]}'{encCol}{(diff ? "   <<< DIFF" : "")}");
                }
                if (symlog && enc7z)
                {
                    File.WriteAllLines("encrt.eops.txt", eops);
                    File.WriteAllLines("encrt.fops.txt", fops);
                    File.WriteAllLines("encrt.oops.txt", oops);
                    Console.WriteLine($"  RC ops: enc={eops.Count} fac={fops.Count} our={oops.Count}");
                    int cn = Math.Min(eops.Count, Math.Min(fops.Count, oops.Count));
                    int df = -1, dn = -1;
                    for (int i = 0; i < cn; i++)
                    {
                        if (df < 0 && NormOp(eops[i]) != NormOp(fops[i])) df = i;
                        if (dn < 0 && NormOp(eops[i]) != NormOp(oops[i])) dn = i;
                        if (df >= 0 && dn >= 0) break;
                    }
                    if (df >= 0) ShowOpDiff("enc vs FACTORY-decoder", eops, fops, df);
                    if (dn >= 0) ShowOpDiff("enc vs OURS-decoder", eops, oops, dn);
                    if (df < 0 && dn < 0) Console.WriteLine("  RC ops identical over compared prefix");
                }
                if (firstDiff < 0)
                {
                    Console.WriteLine(framed2.Length == fp.Length
                        ? "vs factory: STREAM IDENTICAL (byte-exact)"
                        : $"vs factory: identical prefix of {n - 13:N0} stream B, lengths differ (ours {(framed2.Length > fp.Length ? "longer" : "shorter")})");
                }
                else
                {
                    Console.WriteLine($"vs factory: first diff @ stream byte {firstDiff - 13:N0} (ours {framed2[firstDiff]:X2} vs factory {fp[firstDiff]:X2})");
                }
            }
            if (!ok2 && LzmaDecoder.LastPartial != null)
                Console.WriteLine($"decoder partial: {LzmaDecoder.LastPartialUsed} bytes (diagnostics on stderr)");
            bool budgetOk = true;
            if (budget >= 0)
            {
                budgetOk = stream <= budget;
                Console.WriteLine($"budget={budget} stream<={budget}: {(budgetOk ? "OK" : "OVER")}");
            }
            Console.WriteLine(ok2 && budgetOk ? "ENCRT PASS" : "ENCRT FAIL");
            return ok2 && budgetOk ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio.exe --encrt [--synth] [--enc7z] [<inBin> <outFramed>] [--pay=F] [--budget=N] [--lc=N --lp=N --pb=N --dic=0xSIZE]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 4;
        }
    }

    // UEFIStudio.exe --dumpdec <rom> <outPrefix> [--sec=0xOFF]
    // Dumps the target LZMA section's decoded blob (<prefix>.dec.bin) and the raw
    // factory payload region [sec.Off+DataOffset, sec.Off+sec.Size) (<prefix>.pay.bin)
    // for encoder-vs-factory comparison. Target = --sec offset, else largest decoded.
    static int DumpDecMode(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            string? outPrefix = args.Length > 2 && !args[2].StartsWith("--") ? args[2] : null;
            int? secOff = null;
            foreach (var a in args)
                if (a.StartsWith("--sec=", StringComparison.OrdinalIgnoreCase))
                    secOff = (int)Convert.ToUInt32(a.Substring(6), 16);
            if (romPath == null || outPrefix == null) throw new Usage("--dumpdec <rom> <outPrefix> [--sec=0xOFF]");
            byte[] rom = RomContainer.Load(romPath);
            var w = new FfWalker(rom);
            w.ScanImage(Array.Empty<int>());
            FfSection? tsec = null; FfFile? tfile = null;
            if (secOff.HasValue)
            {
                var loc = w.LocateSection(secOff.Value) ?? throw new Usage($"no FFS section covering 0x{secOff.Value:X8}");
                tsec = loc.Sec; tfile = loc.File;
            }
            else
            {
                foreach (var v in w.Vols)
                    foreach (var f in v.Files)
                        foreach (var s in f.Sections)
                            if (s.Decoded != null && (tsec == null || s.Decoded!.Length > tsec.Decoded!.Length)) { tsec = s; tfile = f; }
            }
            if (tsec == null || tsec.Decoded == null || tfile == null)
            { Console.Error.WriteLine("no decoded LZMA section found"); return 3; }
            int pay = tsec.Off + tsec.DataOffset;
            int secEnd = tsec.Off + (int)tsec.Size;
            if (pay + 13 > secEnd) throw new Usage("payload truncated");
            byte[] payload = new byte[secEnd - pay];
            Array.Copy(rom, pay, payload, 0, payload.Length);
            string decPath = outPrefix + ".dec.bin";
            string payPath = outPrefix + ".pay.bin";
            File.WriteAllBytes(decPath, tsec.Decoded);
            File.WriteAllBytes(payPath, payload);
            byte props = rom[pay];
            uint dic = (uint)rom[pay + 1] | ((uint)rom[pay + 2] << 8) | ((uint)rom[pay + 3] << 16) | ((uint)rom[pay + 4] << 24);
            ulong usz = 0;
            for (int i = 0; i < 8; i++) usz |= (ulong)rom[pay + 5 + i] << (8 * i);
            Console.WriteLine($"file 0x{tfile.Off:X8} size 0x{tfile.Size:X8} type {tfile.FileType:X2}");
            Console.WriteLine($"sec  0x{tsec.Off:X8} size 0x{tsec.Size:X8} type {tsec.Type:X2} guid {tsec.Guid} dataOff 0x{tsec.DataOffset:X4}");
            Console.WriteLine($"payload @0x{pay:X8} len {payload.Length:N0}  props 0x{props:X2} (lc={props % 9} lp={(props / 9) % 5} pb={props / 45}) dic 0x{dic:X8} usize {usz:N0}");
            Console.WriteLine($"stream len (payload-13) = {payload.Length - 13:N0}");
            Console.WriteLine($"decoded -> {decPath} ({tsec.Decoded.Length:N0} B)");
            Console.WriteLine($"payload -> {payPath}");
            return 0;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine("usage: " + u.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 4;
        }
    }

    // UEFIStudio.exe --tianopack <rom>
    // Matrix verification of the Tiano pack side: walks every section and, for each one
    // decoded as TIANO/EFI11 (type-01 ctype=1 or type-02 TianoGuid), re-packs its Decoded
    // blob with the decode-resolved algorithm and compares the result against the factory
    // payload region: 8-byte LE header {packedSize, dataSize} + stream bytes. PASS = every
    // Tiano section of the image re-packs byte-identically (the same property RomWriter's
    // Tiano encode branch relies on for no-edit saves).
    static int TianoPackMode(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            if (romPath == null) throw new Usage("--tianopack <rom>");
            byte[] rom = RomContainer.Load(romPath);
            Console.WriteLine($"== TianoPackMode: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) ==");
            var w = new FfWalker(rom);
            w.ScanImage(Array.Empty<int>());
            int total = 0, pass = 0, fail = 0;
            foreach (var v in w.Vols)
                foreach (var f in v.Files)
                    foreach (var s in f.Sections)
                    {
                        if (s.Decoded == null || (s.Codec != "TIANO" && s.Codec != "EFI11")) continue;
                        total++;
                        int pay = s.Off + s.DataOffset;
                        int secEnd = s.Off + (int)s.Size;
                        string name = $"sec 0x{s.Off:X8} {s.Codec} {s.Decoded.Length:N0} B";
                        if (pay + 8 > secEnd) { fail++; Console.WriteLine($"[FAIL] {name}: payload truncated"); continue; }
                        uint fps = (uint)(rom[pay] | (rom[pay + 1] << 8) | (rom[pay + 2] << 16) | ((uint)rom[pay + 3] << 24));
                        uint fds = (uint)(rom[pay + 4] | (rom[pay + 5] << 8) | (rom[pay + 6] << 16) | ((uint)rom[pay + 7] << 24));
                        int alg = s.Codec == "EFI11" ? Tiano.AlgorithmEfi11 : Tiano.AlgorithmTiano;
                        byte[] re = Tiano.Pack(s.Decoded, alg);
                        uint rps = (uint)(re[0] | (re[1] << 8) | (re[2] << 16) | ((uint)re[3] << 24));
                        uint rds = (uint)(re[4] | (re[5] << 8) | (re[6] << 16) | ((uint)re[7] << 24));
                        bool ok; string why = "";
                        if (rps != fps) { ok = false; why = $"packedSize {rps:N0} != factory {fps:N0}"; }
                        else if (rds != fds) { ok = false; why = $"dataSize {rds:N0} != factory {fds:N0}"; }
                        else if (rds != (uint)s.Decoded.Length) { ok = false; why = $"dataSize {rds:N0} != Decoded.Length {s.Decoded.Length:N0} (walker trim?)"; }
                        else if ((long)pay + 8 + rps > secEnd) { ok = false; why = $"factory stream region exceeds section end"; }
                        else
                        {
                            ok = true;
                            for (int i = 0; i < rps; i++)
                                if (re[8 + i] != rom[pay + 8 + i])
                                { ok = false; why = $"first stream diff @ stream+{i:N0} (0x{pay + 8 + i:X8}): re={re[8 + i]:X2} factory={rom[pay + 8 + i]:X2}"; break; }
                        }
                        if (ok) { pass++; Console.WriteLine($"[OK  ] {name}: re-pack byte-identical ({rps:N0} B stream)"); }
                        else { fail++; Console.WriteLine($"[FAIL] {name}: {why}"); }
                    }
            Console.WriteLine();
            if (total == 0) Console.WriteLine("no Tiano/EFI11 sections found (nothing to verify)");
            Console.WriteLine(fail == 0 && total > 0 ? $"TIANOPACK PASS ({pass}/{total})" : fail == 0 ? "TIANOPACK N/A (0 sections)" : $"TIANOPACK FAIL ({fail}/{total})");
            return fail == 0 ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine("usage: " + u.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 4;
        }
    }

    sealed class Usage : Exception
    {
        public Usage(string m) : base(m) { }
    }
}
