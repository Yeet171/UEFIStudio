// RomSaveMode.cs — headless end-to-end test for ROM rebuilding (--romsave).
//
//   UEFIStudio.exe --romsave <rom> [--sec=0xOFF] [--k=N] [--out=dir]
//
// Target = --sec, else the largest decoded LZMA section (F4b: blob1 32.7 MB is the
// largest but is not an inner FV at +0x10; --sec=0x30B30A8 targets the image blob).
//   970EX-class retarget: if that largest section's blob is a non-editable container -
//   a spurious inner FV with no Setup GUID inside and 0 HII form packages (970EX's
//   PE-blob asset store, where a "_FVH" string inside PE code walks as a 1-file FV), or
//   no inner FV at all with 0 form packages (F4b's image blob) - the ladder retargets
//   to the outer Setup file's largest decoded section, the same preference the GUI
//   AutoBind applies (most HII forms wins). If no Setup-GUID file exists at all (F4b's
//   DUO-X layout hides Setup under a driver file), the retarget falls back to the
//   most-HII-form re-encodable section anywhere. --sec is never retargeted.
// Three ladders:
//   L1 no edits:      Rebuild(rom, sec, decoded, 0, []) -> saved ROM re-walks to a
//                     byte-identical decoded blob; bytes outside the FV body verbatim;
//                     section/file sizes == rebuild arithmetic; next file shifted by
//                     Align8; tail fill uniform; image length preserved.
//   L2 splices only:  carve the Setup file (GUID 899407D7) like AutoBind does, build a
//                     BrowserModel, unsuppress K splicable supps -> saved ROM decodes
//                     byte-exact to Materialize(decoded, evs); inner re-walk size
//                     fields == baseline + INDEPENDENTLY attributed deltas; re-parse of
//                     the re-carved Setup keeps form/question/supp counts (the
//                     BrowserMode test-5 pattern) and splittable drops.
//   L3 edits+splices: same-size byte flips in the carve + K toggles -> decode ==
//                     Materialize(full, evs) (mechanical check of placement+encode).
//
// Container-class fallback (E7A70IMS.170 / ROG-MAXIMUS-X-APEX 2701): those decoded
//   blobs are [u32][PE32 image] with no _FVH anywhere, so WalkInnerFv finds no inner
//   volume. If the blob carries HII form packages the ENTIRE blob becomes the carve
//   (carveOff=0) and only L2's inner-structure checks are skipped; with zero form
//   packages just L1 runs (noedit artifact). GUI Save ROM always worked on these
//   blobs via the blob-level AutoBind path - this brings --romsave to parity.
//
// Net-delta note: each unsuppress splice pair (insert 29 02 + delete 29 02) is length
// neutral, so the L2/L3 decoded blobs keep the original size; the section/file
// size-change arithmetic is exercised by the re-encode itself — L1 with Lzma7zEnc is
// byte-exact vs factory on the verified boards (payload size unchanged), while L2/L3
// payloads shift by a few hundred bytes because the spliced/edited content differs.
namespace BiosEditor;

static class RomSaveMode
{
    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            int k = 100;
            int? secOpt = null;
            string outDir = romPath != null ? (Path.GetDirectoryName(romPath) ?? ".") : ".";
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--k=", StringComparison.OrdinalIgnoreCase)) k = int.Parse(args[i][4..]);
                else if (args[i].StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outDir = args[i][6..];
                else if (args[i].StartsWith("--sec=", StringComparison.OrdinalIgnoreCase)) secOpt = Convert.ToInt32(args[i][6..], 16);
            }
            if (romPath == null) throw new Usage("--romsave <rom> [--sec=0xOFF] [--k=N] [--out=dir]");
            if (!File.Exists(romPath)) throw new Usage($"ROM file not found: {romPath}"); // a typo'd path must not surface as a generic exit-3 exception
            Directory.CreateDirectory(outDir); // --out=dir must not need to pre-exist (DirectoryNotFoundException otherwise)
            byte[] rom = File.ReadAllBytes(romPath);
            string stem = Path.GetFileName(romPath); // FULL name — version-suffixed extensions (.F4b/.170) must survive
            Console.WriteLine($"== RomSaveMode: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) ==");
            // Engine banner: md5-identical engines are indistinguishable by output alone,
            // so every log self-reports which one actually ran (native probe is lazy-safe).
            string eng = !Lzma7zEnc.UseNativeEngine ? "managed (forced)"
                : Lzma7zNative.Available ? "native lzma7zenc.dll 26.02"
                : $"managed (dll unavailable: {Lzma7zNative.LoadError})";
            Console.WriteLine($"   lzma engine: {eng}, mt={Lzma7zEnc.MtThreads}");

            int fails = 0;
            void Ck(string name, bool pass, string detail)
            {
                if (!pass) fails++;
                Console.WriteLine($"[{(pass ? "OK  " : "FAIL")}] {name,-38} {detail}");
            }
            int Finish()
            {
                Console.WriteLine();
                Console.WriteLine(fails == 0 ? "ROMSAVE PASS" : $"ROMSAVE FAIL ({fails})");
                return fails == 0 ? 0 : 2;
            }

            // -- target selection: --sec, else largest decoded LZMA section.
            var w0 = new FfWalker(rom);
            w0.ScanImage(Array.Empty<int>());
            FfSection? tsec = null; FfFile? tfile = null; FfVolume? tvol = null;
            if (secOpt != null)
            {
                var loc = w0.LocateSection(secOpt.Value) ?? throw new Usage($"--sec 0x{secOpt.Value:X8}: no section found");
                tsec = loc.Sec; tfile = loc.File; tvol = loc.Vol;
                if (tsec.Decoded == null) { Console.Error.WriteLine("--sec section is not a decodable LZMA section"); return 3; }
            }
            else
                foreach (var v in w0.Vols)
                    foreach (var f in v.Files)
                        foreach (var s in f.Sections)
                            if (s.Decoded != null && (tsec == null || s.Decoded!.Length > tsec.Decoded!.Length)) { tsec = s; tfile = f; tvol = v; }
            if (tsec == null || tsec.Decoded == null || tfile == null || tvol == null)
            { Console.Error.WriteLine("no decoded LZMA section found"); return 3; }
            // 970EX-class retarget (--sec NOT given): the largest decoded section may be a
            // non-editable container - either a spurious inner FV with no Setup GUID inside
            // (970EX PE-blob class) or no inner FV at all with 0 form packages (F4b's 32.7 MB
            // image blob). Nothing to carve or splice either way -> retarget to the outer
            // Setup file's largest decoded re-encodable section. Boards with a real inner
            // Setup FV or a container-class blob (form packages > 0) are untouched.
            if (secOpt == null)
            {
                var (ivR, _) = FfWalker.WalkInnerFv(tsec.Decoded);
                bool hfR = ivR != null && ivR.Files.Count > 0;
                bool hasSetupR = hfR && ivR!.Files.Any(f => f.Guid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase));
                if (!hasSetupR && HiiScan.ScanForms(tsec.Decoded).Count == 0)
                {
                    FfSection? best = null; FfFile? bestFile = null; FfVolume? tvolR = null;
                    foreach (var v in w0.Vols)
                        foreach (var f in v.Files)
                            if (f.Guid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase))
                                foreach (var s in f.Sections)
                                    if (s.Decoded != null && RomWriter.ReEncodable(rom, s)
                                        && (best == null || s.Decoded!.Length > best.Decoded!.Length))
                                    { best = s; bestFile = f; tvolR = v; }
                    if (best != null)
                    {
                        string why = hfR ? "spurious inner FV, no Setup GUID" : "no inner FV";
                        Console.WriteLine($"   target 0x{tsec.Off:X8} blob is not carve-able ({why}, 0 form pkgs) - retargeting to Setup file 0x{bestFile!.Off:X8} sec 0x{best.Off:X8} ({best.Decoded!.Length:N0} B)");
                        tsec = best; tfile = bestFile; tvol = tvolR!;
                    }
                    else
                    {
                        // No re-encodable section under an outer Setup-GUID file. F4b class
                        // (Gigabyte DUO-X layout): the Setup/HII blob lives under a type-02
                        // driver file with a different GUID, so the GUID search comes up
                        // empty even though the board's HII is perfectly editable. Fall back
                        // to AutoBind's own preference - the decoded re-encodable section
                        // with the most HII form packages (tie: largest decoded).
                        FfSection? bestH = null; FfFile? bestHF = null; FfVolume? tvolH = null; int bestHPk = 0;
                        foreach (var v in w0.Vols)
                            foreach (var f in v.Files)
                                foreach (var s in f.Sections)
                                    if (s.Decoded != null && RomWriter.ReEncodable(rom, s))
                                    {
                                        int pk = HiiScan.ScanForms(s.Decoded).Count;
                                        if (pk > 0 && (bestH == null || pk > bestHPk || (pk == bestHPk && s.Decoded!.Length > bestH.Decoded!.Length)))
                                        { bestH = s; bestHF = f; tvolH = v; bestHPk = pk; }
                                    }
                        if (bestH != null)
                        {
                            Console.WriteLine($"   target 0x{tsec.Off:X8} blob is not carve-able and no Setup-GUID section exists - retargeting to the most-HII section: file 0x{bestHF!.Off:X8} sec 0x{bestH.Off:X8} ({bestHPk} form pkg(s), {bestH.Decoded!.Length:N0} B)");
                            tsec = bestH; tfile = bestHF; tvol = tvolH!;
                        }
                        else
                            Console.WriteLine($"   target 0x{tsec.Off:X8} blob is not carve-able and no HII-bearing re-encodable section found anywhere - L1-only coverage");
                    }
                }
            }
            byte[] decoded = tsec.Decoded;
            Console.WriteLine($"   target: vol 0x{tvol.Off:X8} file 0x{tfile.Off:X8} sec 0x{tsec.Off:X8} decoded {decoded.Length:N0} B");
            Console.WriteLine($"      vol BodyOff 0x{tvol.BodyOff:X8} Vend 0x{tvol.Vend:X8} files {tvol.Files.Count}");
            foreach (var ff in tvol.Files)
                Console.WriteLine($"      outer file 0x{ff.Off:X8} size 0x{ff.Size:X8} end 0x{ff.Off + (int)ff.Size:X8} type {ff.FileType:X2} hdr {ff.HdrSize}");
            foreach (var wv in tvol.Warnings.Take(4)) Console.WriteLine($"      vol warn: {wv}");

            // -- baseline inner structure (decoded blob as inner FV: +0x10 on Z890-class
            // blobs, +0x4 on Z97Ex4 - WalkInnerFv detects). Container-class fallback:
            // blobs with no _FVH anywhere (E7A70IMS/XAPEX = [u32][PE32 image]) carve the
            // ENTIRE blob when HII form packages exist; with none, L1-only coverage.
            var (ivol0, fvOff) = FfWalker.WalkInnerFv(decoded);
            bool haveFv = ivol0 != null && ivol0.Files.Count > 0;
            if (haveFv && !ivol0!.Files.Any(f => f.Guid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase)))
            {
                // Spurious inner FV (970EX PE-blob class: a "_FVH" string inside PE code -
                // 1 file, 0 sections, FvLen overruns the image). There is no Setup file to
                // carve: with form packages the blob still takes a container-class ladder,
                // otherwise the L1-only note below ends the run gracefully instead of the
                // old "no Setup file in inner blob" error.
                int spuriousPkgs = HiiScan.ScanForms(decoded).Count;
                Console.WriteLine($"   inner FV @+0x{fvOff:X} carries no Setup file (GUID 899407D7) - spurious; {spuriousPkgs} HII form pkg(s) in blob");
                haveFv = false;
                ivol0 = null;
            }
            int containerPkgs = haveFv ? 0 : HiiScan.ScanForms(decoded).Count;
            List<(int Off, uint Size, string Guid)> baseFiles = new();
            List<(int Off, uint Size)> baseSecs = new();
            if (haveFv)
            {
                baseFiles = ivol0!.Files.Select(f => (f.Off, f.Size, f.Guid)).ToList();
                baseSecs = ivol0!.Files.SelectMany(f => f.Sections).Select(s => (s.Off, s.Size)).ToList();
                Console.WriteLine($"   inner FV @+0x{fvOff:X}: {ivol0!.Files.Count} files, {baseSecs.Count} sections");
                foreach (var wv in ivol0!.Warnings.Take(4)) Console.WriteLine($"      inner warn: {wv}");
            }
            else if (containerPkgs > 0)
                Console.WriteLine($"   no inner FV - container-class blob ({containerPkgs} HII form pkg(s)); carve = entire decoded blob");
            else
                Console.WriteLine("   no inner FV and 0 HII form packages - L1-only coverage (noedit artifact only)");

            (FfVolume Vol, FfFile File, FfSection Sec) Rewalk(byte[] r)
            {
                var w = new FfWalker(r);
                var loc = w.LocateSection(tsec.Off) ?? throw new InvalidOperationException($"saved ROM: section 0x{tsec.Off:X8} not found");
                if (loc.Sec.Decoded == null) throw new InvalidOperationException("saved ROM: target section failed to decode");
                return (loc.Vol, loc.File, loc.Sec);
            }

            // ================= L1: no edits =================
            Console.WriteLine();
            Console.WriteLine("== L1: no-edit rebuild ==");
            var sw1 = System.Diagnostics.Stopwatch.StartNew();
            var rep1 = RomWriter.Rebuild(rom, tsec.Off, decoded, 0, new List<SpliceEvent>());
            sw1.Stop();
            string p1 = Path.Combine(outDir, stem + ".noedit.ROM");
            File.WriteAllBytes(p1, rep1.Rom);
            Console.WriteLine($"   {sw1.ElapsedMilliseconds} ms -> {p1}");
            foreach (var wv in rep1.Warnings) Console.WriteLine($"      warn: {wv}");
            Console.WriteLine($"   {rep1.Desc}");

            Ck("L1 image length preserved", rep1.Rom.Length == rom.Length, $"{rep1.Rom.Length:N0} vs {rom.Length:N0}");
            Ck("L1 prefix verbatim", rep1.Rom.AsSpan(0, tvol.Off).SequenceEqual(rom.AsSpan(0, tvol.Off)), $"[0,0x{tvol.Off:X8})");
            Ck("L1 FV header verbatim", rep1.Rom.AsSpan(tvol.Off, tvol.BodyOff - tvol.Off).SequenceEqual(rom.AsSpan(tvol.Off, tvol.BodyOff - tvol.Off)), $"[0x{tvol.Off:X8},0x{tvol.BodyOff:X8})");
            Ck("L1 suffix verbatim", rep1.Rom.AsSpan(tvol.Vend).SequenceEqual(rom.AsSpan(tvol.Vend)), $"[0x{tvol.Vend:X8},end)");
            var (vol1, file1, sec1) = Rewalk(rep1.Rom);
            Ck("L1 decode byte-identical", sec1.Decoded!.SequenceEqual(decoded), $"{sec1.Decoded!.Length:N0} B");
            Ck("L1 target Offs unchanged", sec1.Off == tsec.Off && file1.Off == tfile.Off, $"sec 0x{sec1.Off:X8} file 0x{file1.Off:X8}");
            // Mode-aware expected section size: gap/exact mode keeps the ORIGINAL Size field
            // (the real span = new payload + fill-gap + end marker = original size, so nothing
            // outside the file can move); only the GROWN+shift path rewrites the field to track
            // the new payload length. (The old single formula assumed GROWN arithmetic and
            // false-FAILed every gap-mode L1 - first exercised by the AB350/B550/E7A38/Z490
            // 14-board verification run, 2026-12-19.)
            long expSecSize = rep1.SizeFieldsKept
                ? (long)tsec.Size
                : (long)tsec.Size - rep1.OrigPayloadLen + rep1.FramedLen;
            Ck("L1 section size arithmetic", sec1.Size == (uint)expSecSize, $"0x{sec1.Size:X8} vs expected 0x{expSecSize:X8}");
            long expFileSize = (long)tfile.Size + (expSecSize - (long)tsec.Size);
            Ck("L1 file size arithmetic", file1.Size == (uint)expFileSize, $"0x{file1.Size:X8} vs expected 0x{expFileSize:X8}");
            int fi1 = vol1.Files.FindIndex(f => ReferenceEquals(f, file1));
            if (fi1 >= 0 && fi1 + 1 < vol1.Files.Count)
            {
                int expNext = FfConst.Align8((int)(tfile.Off + expFileSize));
                Ck("L1 next file shifted", vol1.Files[fi1 + 1].Off == expNext, $"0x{vol1.Files[fi1 + 1].Off:X8} vs expected 0x{expNext:X8}");
            }
            else if (fi1 >= 0 && fi1 == vol1.Files.Count - 1)
            {
                // Target is the LAST file of its FV (Z97Ex4: ~758 KB of free space follows the
                // stream) - there is no next file to shift; the growth must instead be absorbed
                // by the trailing free space, which the tail-fill check below verifies.
                int expTail = FfConst.Align8((int)(tfile.Off + expFileSize));
                Ck("L1 next file shifted", expTail <= (int)vol1.Vend && vol1.Files.Count == tvol.Files.Count,
                    $"last-file FV: tail 0x{expTail:X8} <= Vend 0x{vol1.Vend:X8}, files {vol1.Files.Count} vs factory {tvol.Files.Count}");
            }
            else Ck("L1 next file shifted", false, "target file not found in re-walk");
            var lastF1 = vol1.Files.Last(x => (long)x.Off + x.Size <= vol1.Vend); // skip walker tail phantom
            int tailStart1 = Math.Min(FfConst.Align8(lastF1.Off + (int)lastF1.Size), vol1.Vend);
            bool tailOk1; string tailDetail1;
            if (tailStart1 >= vol1.Vend)
            {
                // FV body ends flush at Vend (MSI Z77/Z97: next volume's _FVH starts exactly
                // at the body end): no tail gap exists - vacuously uniform, not a FAIL.
                tailOk1 = true;
                tailDetail1 = $"no tail gap (body ends at Vend 0x{vol1.Vend:X8})";
            }
            else
            {
                var lastF0 = tvol.Files.Last(x => (long)x.Off + x.Size <= tvol.Vend);
                int tailStart0 = Math.Min(FfConst.Align8(lastF0.Off + (int)lastF0.Size), tvol.Vend);
                // facMixed = factory gap is NOT byte-uniform (data islands inside it)
                bool facMixed = false;
                if (tailStart0 < tvol.Vend)
                {
                    byte fb = rom[tailStart0];
                    for (int i = tailStart0 + 1; i < tvol.Vend; i++)
                        if (rom[i] != fb) { facMixed = true; break; }
                }
                if (facMixed)
                {
                    // Mixed factory gap (data islands, e.g. ASRock X99's _FIT_ @0xDF0000 inside
                    // a 6.4 MB FF gap): L1 is a verbatim clone, so the correct rule is IDENTITY
                    // over the factory gap range - a uniformity demand false-FAILs the islands.
                    bool same = tailStart1 == tailStart0
                        && rep1.Rom.AsSpan(tailStart1, vol1.Vend - tailStart1)
                              .SequenceEqual(rom.AsSpan(tailStart0, tvol.Vend - tailStart0));
                    tailOk1 = same;
                    tailDetail1 = $"mixed factory gap 0x{tailStart0:X8}..0x{tvol.Vend:X8}: L1 tail {(same ? "verbatim-identical" : "DIFFERS")}";
                }
                else
                {
                    tailOk1 = true;
                    byte fillB1 = rep1.Rom[tailStart1];
                    for (int i = tailStart1; i < vol1.Vend; i++)
                        if (rep1.Rom[i] != fillB1) { tailOk1 = false; break; }
                    tailDetail1 = $"fill=0x{fillB1:X2} from 0x{tailStart1:X8} to 0x{vol1.Vend:X8}";
                }
            }
            Ck("L1 tail fill", tailOk1, tailDetail1);

            if (!haveFv && containerPkgs == 0)
            {
                Console.WriteLine("      note: L2/L3 skipped - no inner FV and no HII form packages to carve or splice");
                return Finish();
            }

            // ================= L2: splices only =================
            Console.WriteLine();
            Console.WriteLine("== L2: unsuppress-K rebuild (splices only) ==");
            int carveOff, carveLen; byte[] carve;
            if (haveFv)
            {
                var setupF = ivol0!.Files.FirstOrDefault(f => f.Guid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase));
                if (setupF == null) { Console.Error.WriteLine("no Setup file (GUID 899407D7) in inner blob"); return 3; }
                carveOff = setupF.Off; carveLen = (int)setupF.Size;
                carve = new byte[carveLen];
                Array.Copy(decoded, carveOff, carve, 0, carveLen);
                Console.WriteLine($"   Setup carve @0x{carveOff:X8} ({carveLen:N0} B)");
            }
            else
            {
                carveOff = 0; carveLen = decoded.Length;
                carve = (byte[])decoded.Clone();
                Console.WriteLine($"   container-class carve: entire blob @0x0 ({carveLen:N0} B)");
            }
            var frms2 = HiiScan.ScanForms(carve);
            var model2 = BrowserModel.Build(carve, frms2, id => $"(str 0x{id:X4})");
            int baseForms = model2.Forms.Count, baseQs = model2.AllQuestions.Count, baseSupps = model2.Supps.Count;
            var spl2 = model2.Supps.Where(s => s.CanSplice).ToList();
            int spl2n = spl2.Count;
            var K2 = spl2.Where((_, i) => i % 7 == 0).Take(k).ToList();
            foreach (var s in K2) s.Suppressed = false;
            var evs2 = Splicer.DeriveSplices(model2);
            var evs2Full = evs2.Select(e => new SpliceEvent { Off = e.Off + carveOff, Prev = e.Prev, Next = e.Next, Desc = e.Desc }).ToList();
            byte[] full2 = new byte[decoded.Length];
            Array.Copy(decoded, full2, decoded.Length);
            Array.Copy(carve, 0, full2, carveOff, carve.Length);
            var (blob2, warn2) = Splicer.Materialize(full2, evs2Full);
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            var rep2 = RomWriter.Rebuild(rom, tsec.Off, carve, carveOff, evs2);
            sw2.Stop();
            string p2 = Path.Combine(outDir, $"{stem}.edited_k{K2.Count}.ROM");
            File.WriteAllBytes(p2, rep2.Rom);
            Console.WriteLine($"   {sw2.ElapsedMilliseconds} ms -> {p2}; K={K2.Count} events={evs2.Count} blob2={blob2.Length:N0}");
            foreach (var wv in rep2.Warnings) Console.WriteLine($"      warn: {wv}");
            foreach (var wv in warn2.Take(4)) Console.WriteLine($"      mat warn: {wv}");
            Console.WriteLine($"   {rep2.Desc}");

            Ck("L2 image length preserved", rep2.Rom.Length == rom.Length, $"{rep2.Rom.Length:N0} vs {rom.Length:N0}");
            Ck("L2 blob net delta zero", blob2.Length == full2.Length, $"{blob2.Length:N0} vs {full2.Length:N0}");
            var (vol2, file2, sec2) = Rewalk(rep2.Rom);
            Ck("L2 decode == Materialize", sec2.Decoded!.SequenceEqual(blob2), $"{sec2.Decoded!.Length:N0} B");
            FfVolume? ivol2 = null;
            if (haveFv)
            {
                ivol2 = new FfWalker(blob2).WalkFv(fvOff); // baseline offset, not a re-detect
                Ck("L2 inner file count", ivol2 != null && ivol2.Files.Count == baseFiles.Count,
                    $"{(ivol2?.Files.Count ?? -1)} vs {baseFiles.Count}");
                if (ivol2 != null && ivol2.Files.Count == baseFiles.Count)
                {
                    bool guidSeq = true; int guidBad = -1;
                    for (int i = 0; i < baseFiles.Count; i++)
                        if (ivol2.Files[i].Guid != baseFiles[i].Guid) { guidSeq = false; guidBad = i; break; }
                    Ck("L2 inner GUID sequence", guidSeq, guidSeq ? "all files" : $"diverges at index {guidBad}");

                    // Independent attribution of evs2Full over the BASELINE structure.
                    var dF = new Dictionary<int, long>();
                    var dS = new Dictionary<int, long>();
                    foreach (var e in evs2Full)
                    {
                        (int Off, uint Size, string Guid)? hit = null;
                        foreach (var bf in baseFiles)
                            if (e.Off >= bf.Off && e.Off < bf.Off + (int)bf.Size) { hit = bf; break; }
                        if (hit == null) continue;
                        int d = e.Next.Length - e.Prev.Length;
                        dF[hit.Value.Off] = dF.TryGetValue(hit.Value.Off, out long fd) ? fd + d : d;
                        foreach (var bs in baseSecs)
                            if (e.Off >= bs.Off && e.Off < bs.Off + (int)bs.Size) { dS[bs.Off] = dS.TryGetValue(bs.Off, out long sd) ? sd + d : d; break; }
                    }
                    bool sizesOk = true; string bad = "all files";
                    for (int i = 0; i < baseFiles.Count; i++)
                    {
                        long exp = baseFiles[i].Size + (dF.TryGetValue(baseFiles[i].Off, out long d) ? d : 0);
                        if (ivol2.Files[i].Size != (uint)exp) { sizesOk = false; bad = $"file 0x{baseFiles[i].Off:X8}: 0x{ivol2.Files[i].Size:X8} != 0x{exp:X8}"; break; }
                    }
                    Ck("L2 inner file sizes patched", sizesOk, bad);
                    bool secsOk = true; string badS = "all sections";
                    if (sizesOk)
                        for (int i = 0; i < ivol0!.Files.Count && secsOk; i++)
                        {
                            var f0 = ivol0!.Files[i]; var f2 = ivol2.Files[i];
                            if (f0.Sections.Count != f2.Sections.Count) { secsOk = false; badS = $"file 0x{f0.Off:X8}: section count {f2.Sections.Count} != {f0.Sections.Count}"; break; }
                            for (int j = 0; j < f0.Sections.Count; j++)
                            {
                                var s0 = f0.Sections[j]; var s2 = f2.Sections[j];
                                long exp = s0.Size + (dS.TryGetValue(s0.Off, out long d) ? d : 0);
                                if (s2.Size != (uint)exp) { secsOk = false; badS = $"sec 0x{s0.Off:X8}: 0x{s2.Size:X8} != 0x{exp:X8}"; break; }
                            }
                        }
                    Ck("L2 inner section sizes patched", secsOk, badS);
                }
                // L2 splices are length-neutral, so the delta-based FvLen patch is a no-op:
                // the field must equal the FACTORY value (convention-independent: Z890's
                // factory FvLen is blobLen-0x10, Z97Ex4's is blobLen-0x28).
                Ck("L2 inner FvLen patched", ivol2 != null && ivol2.FvLen == ivol0!.FvLen,
                    $"0x{(ivol2 != null ? ivol2.FvLen : 0):X8} vs factory 0x{ivol0!.FvLen:X8}");
            }
            else Console.WriteLine("      note: inner-structure checks skipped (container-class: no inner FV)");
            // Re-carve: FV class locates the Setup file in blob2; container class re-carves
            // the whole blob (the original carve IS the blob).
            byte[]? carve2 = null;
            if (haveFv)
            {
                var setup2 = ivol2?.Files.FirstOrDefault(f => f.Guid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase));
                if (setup2 != null)
                {
                    carve2 = new byte[setup2.Size];
                    Array.Copy(blob2, setup2.Off, carve2, 0, (int)setup2.Size);
                }
                else Ck("L2 re-carve found", false, "no Setup GUID file in blob2 walk");
            }
            else carve2 = blob2;
            if (carve2 != null)
            {
                var frms2b = HiiScan.ScanForms(carve2);
                var model2b = BrowserModel.Build(carve2, frms2b, id => $"(str 0x{id:X4})");
                Ck("L2 reparse forms", model2b.Forms.Count == baseForms, $"{model2b.Forms.Count} vs {baseForms}");
                Ck("L2 reparse questions", model2b.AllQuestions.Count == baseQs, $"{model2b.AllQuestions.Count} vs {baseQs}");
                Ck("L2 reparse supps", model2b.Supps.Count == baseSupps, $"{model2b.Supps.Count} vs {baseSupps}");
                int spl2b = model2b.Supps.Count(s => s.CanSplice);
                int emptyShells = model2b.Supps.Count(s => s.Start >= 0 && s.Start == s.End);
                Console.WriteLine($"      splittable: {spl2n} -> {spl2b} (K={K2.Count}); Start==End shells: {emptyShells}");
                if (spl2n == 0)
                    // No splittable suppression records -> the splice pass is simply untestable
                    // on this board (e.g. E7E20IMSI.1AB0: its Setup IFR is not in the AMI form-ex
                    // container format ScanForms recognizes - 2 full container matches in 2.98 MB
                    // of carve vs hundreds on E7A38). Coverage note, not a reconstruction failure.
                    Console.WriteLine("      warn: no splittable suppression records - splice ladder NOT exercised on this board (IFR container/dialect unrecognized)");
                else
                    Ck("L2 splittable dropped", spl2b < spl2n, $"{spl2n} -> {spl2b}");
            }

            // ================= L3: byte edits + splices =================
            Console.WriteLine();
            Console.WriteLine("== L3: same-size byte edits + splices ==");
            byte[] work3 = (byte[])carve.Clone();
            // Fixed flip offsets; post-census decodes can yield carves < 1 MiB (e.g. AB350
            // 397,850 B), so skip out-of-range offsets instead of crashing. Boards with a
            // >= 1 MiB+1 carve keep the exact same three flips (byte-identical artifacts).
            foreach (int o in new[] { 0x100, 0x2000, 0x100000 }) if (o < work3.Length) work3[o] ^= 0x5A;
            var frms3 = HiiScan.ScanForms(work3);
            var model3 = BrowserModel.Build(work3, frms3, id => $"(str 0x{id:X4})");
            var spl3 = model3.Supps.Where(s => s.CanSplice).ToList();
            var K3 = spl3.Where((_, i) => i % 7 == 0).Take(k).ToList();
            foreach (var s in K3) s.Suppressed = false;
            var evs3 = Splicer.DeriveSplices(model3);
            var evs3Full = evs3.Select(e => new SpliceEvent { Off = e.Off + carveOff, Prev = e.Prev, Next = e.Next, Desc = e.Desc }).ToList();
            byte[] full3 = new byte[decoded.Length];
            Array.Copy(decoded, full3, decoded.Length);
            Array.Copy(work3, 0, full3, carveOff, work3.Length);
            var (blob3, warn3) = Splicer.Materialize(full3, evs3Full);
            var sw3 = System.Diagnostics.Stopwatch.StartNew();
            var rep3 = RomWriter.Rebuild(rom, tsec.Off, work3, carveOff, evs3);
            sw3.Stop();
            string p3 = Path.Combine(outDir, $"{stem}.edited3_k{K3.Count}.ROM");
            File.WriteAllBytes(p3, rep3.Rom);
            Console.WriteLine($"   {sw3.ElapsedMilliseconds} ms -> {p3}");
            foreach (var wv in rep3.Warnings) Console.WriteLine($"      warn: {wv}");
            foreach (var wv in warn3.Take(4)) Console.WriteLine($"      mat warn: {wv}");
            Console.WriteLine($"   {rep3.Desc}");
            Ck("L3 image length preserved", rep3.Rom.Length == rom.Length, $"{rep3.Rom.Length:N0} vs {rom.Length:N0}");
            var (vol3, file3, sec3) = Rewalk(rep3.Rom);
            Ck("L3 decode == Materialize", sec3.Decoded!.SequenceEqual(blob3), $"{sec3.Decoded!.Length:N0} B");

            return Finish();
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --romsave <rom> [--k=N] [--out=dir]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex);
            return 3;
        }
    }
}