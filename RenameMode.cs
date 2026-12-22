// RenameMode.cs — headless self-test for string renaming (--rename).
//
//   UEFIStudio.exe --rename <rom> [--sec=0xOFF] [--k=N] [--out=dir] [--pkginfo] [--showstr=<sub>]
//
// Target = --sec, else the largest decoded LZMA section. E7A70/XAPEX: the largest
// decoded section is the big PE32 blob (0 form pkgs); the HII setup blob needs an
// explicit --sec (E7A70 0x32F5E8, XAPEX 0x39FBA8). Container-class fallback: a blob
// with no inner FV at +0x10 but string/form packages carves the ENTIRE blob (same
// pattern as RomSaveMode/GUI AutoBind).
//
// Inner-payload substitution (ASRock Z17EX47.51 class): the Setup file's IFR can hide
// entirely behind a GUID-defined AMI-LZMA section inside the file, so the raw carve
// carries no HII content (0 string/form packages). When that happens the decoded
// payload becomes the carve (RomWriter.TrySubstitute) and R4 reassembles the file
// around the re-encoded stream (RomWriter.RebuildPayload). Boards whose raw carve
// scans non-empty never substitute, and zero-change rebuilds keep the verbatim path.
//
// Probe phase prints per-package parse stats (block types, parse stop vs region end,
// slot distribution) so the compaction slack is visible; the ladder then validates:
//   R1 slot rewrite (shrink): map/layout/model invariance outside the edited id,
//      exact space-padded display, byte-exact outside the edit region.
//   R2 package compaction (grow): same, plus exact new text (no padding) and the
//      zero-filled tail; growth budget is the package's invisible tail.
//   R3 undo: LIFO prev restore -> work byte-identical to the baseline carve, maps
//      exactly baseline.
//   R4 ROM rebuild: renames + optional K splices -> decode == Materialize, re-carved
//      Setup re-parses to the expected strings/counts/names; saved ROM written to --out.
namespace BiosEditor;

static class RenameMode
{
    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            int k = 100;
            string outDir = romPath != null ? (Path.GetDirectoryName(romPath) ?? ".") : ".";
            bool pkgInfo = false;
            int? secOpt = null;
            var showStrs = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--k=", StringComparison.OrdinalIgnoreCase)) k = int.Parse(args[i][4..]);
                else if (args[i].StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outDir = args[i][6..];
                else if (args[i].StartsWith("--sec=", StringComparison.OrdinalIgnoreCase)) secOpt = Convert.ToInt32(args[i][6..], 16);
                else if (args[i] == "--pkginfo") pkgInfo = true;
                else if (args[i].StartsWith("--showstr=", StringComparison.OrdinalIgnoreCase)) showStrs.Add(args[i][10..]);
            }
            if (romPath == null) throw new Usage("--rename <rom> [--sec=0xOFF] [--k=N] [--out=dir] [--pkginfo] [--showstr=<sub>]");
            byte[] rom = File.ReadAllBytes(romPath);
            string stem = Path.GetFileName(romPath); // FULL name — version-suffixed extensions (.F4b/.170) must survive
            Console.WriteLine($"== RenameMode: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) ==");

            int fails = 0;
            void Ck(string name, bool pass, string detail)
            {
                if (!pass) fails++;
                Console.WriteLine($"[{(pass ? "OK  " : "FAIL")}] {name,-38} {detail}");
            }

            // -- target selection: --sec, else largest decoded LZMA section (RomSaveMode pattern).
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
            var iw0 = new FfWalker(decoded);
            var ivol0 = iw0.WalkFv(0x10);
            bool haveFv = ivol0 != null && ivol0.Files.Count > 0;
            int carveOff, carveLen; byte[] carve;
            RomWriter.InnerPayloadCtx? subCtx = null;
            if (haveFv)
            {
                var setupF = ivol0!.Files.FirstOrDefault(f => f.Guid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase));
                if (setupF == null) { Console.Error.WriteLine("no Setup file (GUID 899407D7) in inner blob"); return 3; }
                carveOff = setupF.Off; carveLen = (int)setupF.Size;
                carve = new byte[carveLen];
                Array.Copy(decoded, carveOff, carve, 0, carveLen);
                Console.WriteLine($"   target sec 0x{tsec.Off:X8} decoded {decoded.Length:N0} B; Setup carve @0x{carveOff:X8} ({carveLen:N0} B)");
                // Inner-payload substitution (Z17EX47.51 class): the raw carve can be pure
                // LZMA noise - the entire IFR hides behind a GUID-defined AMI-LZMA section
                // inside the Setup file, so the raw scans record 0 string/form packages.
                // Carve the decoded payload instead (Z17EX: 6 pkgs, 153 forms) and remember
                // the file geometry so R4 can reassemble the file around the new stream.
                if (HiiScan.ScanStrings(carve).Count == 0 && HiiScan.ScanForms(carve).Count == 0)
                {
                    var sub = RomWriter.TrySubstitute(decoded, setupF, ivol0!);
                    if (sub == null) { Console.Error.WriteLine("raw Setup carve carries no HII content and no decodable AMI-LZMA inner section was found"); return 3; }
                    subCtx = sub;
                    carve = sub.Payload;
                    Console.WriteLine($"   inner IFR substitution: sec 0x{sub.SecOff:X8} ({sub.SecLen:N0} B) AMI-LZMA -> payload {sub.Payload.Length:N0} B becomes the carve");
                }
            }
            else if (HiiScan.ScanStrings(decoded).Count > 0 || HiiScan.ScanForms(decoded).Count > 0)
            {
                // Container-class (E7A70IMS/XAPEX): [u32][PE32] blob, no inner FV at +0x10.
                // The entire blob becomes the carve - same fallback as RomSaveMode/GUI AutoBind.
                // Rename operates on STRING packages (R1/R2 pick string slots), so strings
                // alone qualify; forms are optional (0 forms -> 0 supps -> K=0 splices).
                carveOff = 0; carveLen = decoded.Length;
                carve = (byte[])decoded.Clone();
                Console.WriteLine($"   target sec 0x{tsec.Off:X8} decoded {decoded.Length:N0} B; no inner FV - container-class carve = entire blob");
            }
            else { Console.Error.WriteLine("decoded blob is not an inner FV at +0x10 and carries no HII content (string/form packages)"); return 3; }

            // ================= probe: package parse stats =================
            var strs0 = HiiScan.ScanStrings(carve);
            if (pkgInfo) PkgInfo(strs0);

            // ================= baseline snapshots =================
            var baseMaps = strs0.Select(p => p.Map.ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
            var baseOffsets = strs0.Select(p => (p.Offset, p.Length)).ToList();
            var frmsBase = HiiScan.ScanForms(carve);
            var formSnap = FormSnap(frmsBase);
            var resBase = MergeResolver(strs0);
            var model0 = BrowserModel.Build(carve, frmsBase, ResolverFn(resBase));
            var suppSnap = model0.Supps.Select(s => (s.Start, s.End)).ToList();
            int baseSpl = model0.Supps.Count(s => s.CanSplice);
            Console.WriteLine($"   baseline: {strs0.Count} string pkgs ({strs0.Sum(p => p.Map.Count)} map entries, {strs0.Sum(p => p.Locs.Count)} located), " +
                $"{frmsBase.Count} form pkgs, {model0.Forms.Count} forms / {model0.AllQuestions.Count} questions / {model0.Supps.Count} supps ({baseSpl} splittable)");
            // -- showstr probe: dump every map entry whose decoded text contains the needle
            //    (case-insensitive substring), with package/language/id/slot/text.
            foreach (var needle in showStrs)
            {
                int hits = 0;
                for (int pi = 0; pi < strs0.Count; pi++)
                {
                    var pkg = strs0[pi];
                    foreach (var kv in pkg.Map)
                    {
                        if (kv.Value != null && kv.Value.Contains(needle, StringComparison.OrdinalIgnoreCase))
                        {
                            hits++;
                            if (hits <= 20)
                            {
                                string slot = pkg.Locs.TryGetValue(kv.Key, out var l) ? $"{l.AllocLen} B {(l.Ucs2 ? "UCS-2" : "SCSU")}" : "no loc";
                                Console.WriteLine($"   showstr '{needle}': pkg[{pi}] {pkg.Language,-5} id=0x{kv.Key:X4} slot {slot} text='{HiiEditorForm.Trunc(kv.Value, 60)}'");
                            }
                        }
                    }
                }
                Console.WriteLine($"   showstr '{needle}': {hits} hit(s) across {strs0.Count} packages");
            }
            if (strs0.Sum(p => p.Locs.Count) == 0) { Console.Error.WriteLine("no string locations recorded — nothing editable"); return 3; }

            byte[] work = (byte[])carve.Clone();

            // -- helpers ----------------------------------------------------------
            void ApplyPlan(StrRename.Plan plan) => Array.Copy(plan.Bytes, 0, work, plan.Off, plan.Bytes.Length);
            void RestorePrev(StrRename.Plan plan, byte[] prev) => Array.Copy(prev, 0, work, plan.Off, prev.Length);
            byte[] PrevOf(StrRename.Plan plan) => HexU.Slice(work, plan.Off, plan.Bytes.Length);
            void RefreshAll(string label)
            {
                foreach (var p in strs0)
                    if (!p.Refresh(work)) Ck($"{label}: pkg refresh", false, $"pkg @0x{p.Offset:X8} [{p.Language}] no longer parses");
            }
            void DiffOutside(string label, StrRename.Plan plan)
            {
                int diffs = 0;
                int end = plan.Off + plan.Bytes.Length;
                for (int i = 0; i < work.Length; i++)
                    if ((i < plan.Off || i >= end) && work[i] != carve[i]) diffs++;
                Ck($"{label}: bytes outside region unchanged", diffs == 0, $"{diffs} differing byte(s)");
            }
            // Full-blob rescan must agree with the refreshed state: package
            // count/offsets/lengths, per-pkg maps (= baseline + overrides), per-pkg
            // loc counts, form packages, and the rebuilt model (forms/questions/sups).
            void VerifyMaps(string label, Dictionary<int, (ushort Id, string Text)>? overrides)
            {
                var rescan = HiiScan.ScanStrings(work);
                bool samePkgCount = rescan.Count == baseOffsets.Count;
                Ck($"{label}: rescan pkg count", samePkgCount, $"{rescan.Count} vs {baseOffsets.Count}");
                bool offsetsOk = samePkgCount && Enumerable.Range(0, rescan.Count).All(i =>
                    rescan[i].Offset == baseOffsets[i].Offset && rescan[i].Length == baseOffsets[i].Length);
                Ck($"{label}: pkg offsets/lengths", offsetsOk, samePkgCount ? "all packages" : "pkg count mismatch");
                bool mapsOk = samePkgCount && offsetsOk && Enumerable.Range(0, rescan.Count).All(i =>
                {
                    var expect = baseMaps[i];
                    if (overrides != null && overrides.TryGetValue(i, out var ov))
                    {
                        var e2 = expect.ToDictionary(kv => kv.Key, kv => kv.Value);
                        e2[ov.Id] = ov.Text;
                        expect = e2;
                    }
                    if (rescan[i].Map.Count != expect.Count) return false;
                    foreach (var kv in expect)
                        if (!rescan[i].Map.TryGetValue(kv.Key, out var got) || got != kv.Value) return false;
                    return true;
                });
                Ck($"{label}: maps == baseline{(overrides is { Count: > 0 } ? " + overrides" : "")}", mapsOk,
                    $"{rescan.Sum(p => p.Map.Count)} entries");
                bool locsOk = samePkgCount && Enumerable.Range(0, rescan.Count).All(i => rescan[i].Locs.Count == strs0[i].Locs.Count);
                Ck($"{label}: locs counts", locsOk, $"{rescan.Sum(p => p.Locs.Count)} located");
                var frmsN = HiiScan.ScanForms(work);
                Ck($"{label}: form pkgs", FormSnap(frmsN).SequenceEqual(formSnap), $"{frmsN.Count} vs {frmsBase.Count}");
                var modelN = BrowserModel.Build(work, frmsN, ResolverFn(MergeResolver(rescan)));
                bool modelOk = modelN.Forms.Count == model0.Forms.Count && modelN.AllQuestions.Count == model0.AllQuestions.Count
                    && modelN.Supps.Count == suppSnap.Count
                    && modelN.Supps.Select(s => (s.Start, s.End)).SequenceEqual(suppSnap);
                Ck($"{label}: model invariant", modelOk,
                    $"{modelN.Forms.Count} forms / {modelN.AllQuestions.Count} questions / {modelN.Supps.Count} supps");
            }

            // held state for the undo + ROM stages (pi < 0 = stage skipped)
            int pi1 = -1; ushort id1 = 0; StrRename.Plan plan1 = default; byte[] prev1 = Array.Empty<byte>();
            int pi2 = -1; ushort id2 = 0; StrRename.Plan plan2 = default; byte[] prev2 = Array.Empty<byte>();

            // ================= R1: slot rewrite (shrink) =================
            Console.WriteLine();
            Console.WriteLine("== R1: slot rewrite (6 chars shorter, same slot) ==");
            (int Pkg, ushort Id, string Old)? pick1 = null;
            // Two-pass pick: pass 0 prefers strings whose id the baseline merged resolver
            // (en-first first-wins) maps to exactly this package's text. Multi-pack ROMs
            // reuse ids across packages; renaming a SHADOWED id is invisible to the
            // resolver and fails R4 "renamed strings resolve" even though the slot
            // rewrite is byte-correct (Z77EXT43.00 / Z97Ex42.60A / Z77D3H.F22 /
            // Z97HD3.10c, 2026-12-20 BIOSES sweep). Pass 1 falls back to the old
            // unconditional pick for ROMs with no winner-qualified string.
            for (int pass = 0; pass < 2 && pick1 == null; pass++)
                for (int pi = 0; pi < strs0.Count && pick1 == null; pi++)
                    foreach (var id in strs0[pi].Locs.Keys.OrderBy(x => x))
                    {
                        if (id == 0 || !strs0[pi].Map.TryGetValue(id, out var t)) continue;
                        if (t.Length < 20 || t.Any(char.IsSurrogate)) continue;
                        if (pass == 0 && !(resBase.TryGetValue(id, out var rb1) && rb1 == t)) continue;
                        pick1 = (pi, id, t);
                        break;
                    }
            if (pick1 == null) Ck("R1: pick shrinkable string", false, "no string >= 20 chars (no surrogates) found");
            else
            {
                (int, ushort, string) p1t = pick1.Value;
                string newText1 = p1t.Item3.Substring(0, p1t.Item3.Length - 6);
                if (!StrRename.TryPlan(work, strs0[p1t.Item1], p1t.Item2, newText1, out plan1))
                    Ck("R1: TryPlan", false, plan1.Detail);
                else
                {
                    pi1 = p1t.Item1; id1 = p1t.Item2;
                    var loc1 = strs0[pi1].Locs[id1];
                    Ck("R1: TryPlan mode A", !plan1.Compact && plan1.Bytes.Length == loc1.AllocLen, plan1.Detail);
                    prev1 = PrevOf(plan1);
                    ApplyPlan(plan1);
                    DiffOutside("R1", plan1);
                    RefreshAll("R1");
                    VerifyMaps("R1", new Dictionary<int, (ushort, string)> { [pi1] = (id1, plan1.NewDisplay) });
                    Console.WriteLine($"   str id 0x{id1:X4}: \"{Trunc(p1t.Item3, 48)}\" -> \"{Trunc(plan1.NewDisplay.TrimEnd(), 48)}\" + pad");
                    string nd1 = plan1.NewDisplay;
                    Console.WriteLine($"      NewDisplay {nd1.Length} chars; tail cps: {string.Join(" ", nd1.Skip(Math.Max(0, nd1.Length - 10)).Select(c => $"U+{(int)c:X4}"))}");
                }
            }

            // ================= R2: package compaction (grow) =================
            Console.WriteLine();
            Console.WriteLine("== R2: package compaction (grow into tail slack) ==");
            (int Pkg, ushort Id, string Old, string New, StrRename.Plan Plan)? pick2 = null;
            // Same two-pass resolver-observability rule as pick1: pass 0 only considers
            // ids whose merged-resolver text equals this package's text.
            for (int pass = 0; pass < 2 && pick2 == null; pass++)
                for (int pi = 0; pi < strs0.Count && pick2 == null; pi++)
                {
                    var p = strs0[pi];
                    int tail = p.Offset + p.Length - p.ParseEnd;
                    if (tail < 8) continue;
                    foreach (var id in p.Locs.Keys.OrderBy(x => x))
                    {
                        if (id == 0 || !p.Map.TryGetValue(id, out var t)) continue;
                        if (t.Length < 4 || t.Any(char.IsSurrogate)) continue;
                        if (pass == 0 && !(resBase.TryGetValue(id, out var rb2) && rb2 == t)) continue;
                        int unit = p.Locs[id].Ucs2 ? 2 : 1;
                        for (int n = Math.Min(tail, 64) / unit; n >= 4; n--)
                        {
                            string cand = t + new string('G', n);
                            if (StrRename.TryPlan(work, p, id, cand, out var pl) && pl.Compact)
                            { pick2 = (pi, id, t, cand, pl); break; }
                        }
                        if (pick2 != null) break;
                    }
                }
            if (pick2 == null)
            {
                // No package has tail slack: per scope, growth past the file's space is
                // expected to be REJECTED cleanly — prove the boundary both ways.
                int maxTail = strs0.Max(p => p.Offset + p.Length - p.ParseEnd);
                (int Pkg, ushort Id, string Old)? anyStr = null;
                for (int pi = 0; pi < strs0.Count && anyStr == null; pi++)
                    foreach (var id in strs0[pi].Locs.Keys.OrderBy(x => x))
                    {
                        if (id == 0 || !strs0[pi].Map.TryGetValue(id, out var t)) continue;
                        if (t.Length < 8 || t.Any(char.IsSurrogate)) continue;
                        anyStr = (pi, id, t);
                        break;
                    }
                if (anyStr == null) Ck("R2: pick boundary string", false, "no string >= 8 chars found");
                else
                {
                    var (pb, idb, tb) = anyStr.Value;
                    int unitB = strs0[pb].Locs[idb].Ucs2 ? 2 : 1;
                    int gN = Math.Max(4, 8 / unitB);
                    bool rejected = !StrRename.TryPlan(work, strs0[pb], idb, tb + new string('G', gN), out var rejPlan);
                    Ck("R2: growth past slot rejected", rejected && rejPlan.Detail.Contains("budget"),
                        $"max tail {maxTail} B; +{gN * unitB} B try: {rejPlan.Detail}");
                    bool shrunk = StrRename.TryPlan(work, strs0[pb], idb, tb.Substring(0, tb.Length - 4), out var shrPlan);
                    Ck("R2: shorter name stays mode A", shrunk && !shrPlan.Compact, shrPlan.Detail);
                }
            }
            else
            {
                var (pi2t, id2t, old2, cand2, pl2) = pick2.Value;
                pi2 = pi2t; id2 = id2t; plan2 = pl2;
                var p2 = strs0[pi2];
                int dataEnd2 = p2.Offset + p2.Length;
                Ck("R2: TryPlan mode B", plan2.Compact && plan2.Bytes.Length == p2.Length - 52 && plan2.Off == p2.Offset + 52,
                    plan2.Detail);
                prev2 = PrevOf(plan2);
                ApplyPlan(plan2);
                DiffOutside("R2", plan2);
                Ck("R2: region end zero-filled", work[dataEnd2 - 2] == 0 && work[dataEnd2 - 1] == 0,
                    $"tail bytes 0x{work[dataEnd2 - 2]:X2} 0x{work[dataEnd2 - 1]:X2}");
                RefreshAll("R2");
                VerifyMaps("R2", new Dictionary<int, (ushort, string)> { [pi2] = (id2, plan2.NewDisplay) });
                Ck("R2: exact round-trip (no padding)",
                    plan2.NewDisplay == cand2.TrimEnd() && MergeResolver(strs0).TryGetValue(id2, out var rt) && rt == plan2.NewDisplay,
                    $"\"{Trunc(plan2.NewDisplay, 56)}\"");
                Console.WriteLine($"   str id 0x{id2:X4} (pkg {p2.Language} @0x{p2.Offset:X8}): \"{Trunc(old2, 40)}\" -> \"{Trunc(plan2.NewDisplay, 56)}\"");
            }

            // ================= R3: undo =================
            Console.WriteLine();
            Console.WriteLine("== R3: undo (LIFO prev restore) ==");
            if (pi2 >= 0) RestorePrev(plan2, prev2);
            if (pi1 >= 0) RestorePrev(plan1, prev1);
            Ck("R3: work byte-identical to carve", work.SequenceEqual(carve), $"{work.Length:N0} B");
            RefreshAll("R3");
            VerifyMaps("R3", null);
            var resBack = MergeResolver(strs0);
            bool resOk = resBack.Count == resBase.Count && resBase.All(kv => resBack.TryGetValue(kv.Key, out var v) && v == kv.Value);
            Ck("R3: resolver == baseline", resOk, $"{resBack.Count} entries");

            // ================= R4: ROM rebuild =================
            Console.WriteLine();
            Console.WriteLine("== R4: ROM rebuild (renames + unsuppress-K) ==");
            if (pi1 >= 0) ApplyPlan(plan1);
            if (pi2 >= 0) ApplyPlan(plan2);
            RefreshAll("R4");
            var expected = new Dictionary<int, (ushort Id, string Text)>();
            if (pi1 >= 0) expected[pi1] = (id1, plan1.NewDisplay);
            if (pi2 >= 0) expected[pi2] = (id2, plan2.NewDisplay);
            var frms4 = HiiScan.ScanForms(work);
            var model4 = BrowserModel.Build(work, frms4, ResolverFn(MergeResolver(strs0)));
            Ck("R4: model counts == baseline",
                model4.Forms.Count == model0.Forms.Count && model4.AllQuestions.Count == model0.AllQuestions.Count
                && model4.Supps.Count == suppSnap.Count,
                $"{model4.Forms.Count} forms / {model4.AllQuestions.Count} questions / {model4.Supps.Count} supps");
            var spl4 = model4.Supps.Where(s => s.CanSplice).ToList();
            var K4 = spl4.Where((_, i) => i % 7 == 0).Take(k).ToList();
            foreach (var s in K4) s.Suppressed = false;
            var evs4 = Splicer.DeriveSplices(model4);
            byte[] blob4; RomWriter.Report rep4; List<string> warn4;
            var sw4 = System.Diagnostics.Stopwatch.StartNew();
            if (subCtx != null)
            {
                // Substitution mode: splices live in PAYLOAD coordinates - materialize against
                // work directly and let RebuildPayload re-encode the payload and reassemble the
                // Setup file around the new stream (net-delta-zero keeps the payload length
                // invariant, so package offsets survive for the re-carve checks below).
                var (pm4, w4a) = Splicer.Materialize(work, evs4);
                warn4 = w4a;
                Ck("R4: splice net delta zero", pm4.Length == work.Length, $"{pm4.Length:N0} vs {work.Length:N0}");
                rep4 = RomWriter.RebuildPayload(rom, tsec.Off, work, evs4, subCtx);
                blob4 = rep4.Blob;
            }
            else
            {
                var evs4Full = evs4.Select(e => new SpliceEvent { Off = e.Off + carveOff, Prev = e.Prev, Next = e.Next, Desc = e.Desc }).ToList();
                byte[] full4 = new byte[decoded.Length];
                Array.Copy(decoded, full4, decoded.Length);
                Array.Copy(work, 0, full4, carveOff, work.Length);
                var (b4, w4b) = Splicer.Materialize(full4, evs4Full);
                warn4 = w4b;
                Ck("R4: splice net delta zero", b4.Length == full4.Length, $"{b4.Length:N0} vs {full4.Length:N0}");
                rep4 = RomWriter.Rebuild(rom, tsec.Off, work, carveOff, evs4);
                blob4 = b4;
            }
            sw4.Stop();
            string p4 = Path.Combine(outDir, $"{stem}.renamed_k{K4.Count}.ROM");
            File.WriteAllBytes(p4, rep4.Rom);
            Console.WriteLine($"   {sw4.ElapsedMilliseconds} ms -> {p4}; K={K4.Count} events={evs4.Count} blob4={blob4.Length:N0}");
            foreach (var wv in rep4.Warnings) Console.WriteLine($"      warn: {wv}");
            foreach (var wv in warn4.Take(4)) Console.WriteLine($"      mat warn: {wv}");
            Console.WriteLine($"   {rep4.Desc}");

            Ck("R4: image length preserved", rep4.Rom.Length == rom.Length, $"{rep4.Rom.Length:N0} vs {rom.Length:N0}");
            var w4 = new FfWalker(rep4.Rom);
            var loc4 = w4.LocateSection(tsec.Off);
            if (loc4 == null || loc4.Value.Sec.Decoded == null) { Ck("R4: saved ROM re-walk", false, "section not found / decode failed"); }
            else
            {
                Ck("R4: decode == Materialize", loc4.Value.Sec.Decoded!.SequenceEqual(blob4), $"{loc4.Value.Sec.Decoded!.Length:N0} B");
                byte[]? carve4 = null;
                if (haveFv)
                {
                    var iw4 = new FfWalker(blob4);
                    var ivol4 = iw4.WalkFv(0x10);
                    var setup4 = ivol4?.Files.FirstOrDefault(f => f.Guid.StartsWith("899407D7", StringComparison.OrdinalIgnoreCase));
                    if (setup4 == null) Ck("R4: re-carve found", false, "no Setup GUID file in blob4 walk");
                    else if (subCtx != null)
                    {
                        // Re-carve through the same substitution path: pull the re-encoded
                        // payload back out of the saved blob's Setup file.
                        var sub4 = ivol4 == null ? null : RomWriter.TrySubstitute(blob4, setup4, ivol4);
                        if (sub4 == null) Ck("R4: re-substitute", false, "no AMI-LZMA IFR section with HII content in the re-walked Setup file");
                        else carve4 = sub4.Payload;
                    }
                    else
                    {
                        carve4 = new byte[setup4.Size];
                        Array.Copy(blob4, setup4.Off, carve4, 0, (int)setup4.Size);
                    }
                }
                else carve4 = blob4; // container-class: the carve IS the blob
                if (carve4 != null)
                {
                    var strs4 = HiiScan.ScanStrings(carve4);
                    Ck("R4: re-carve pkgs", strs4.Count == baseOffsets.Count
                        && strs4.Select((p, i) => p.Offset == baseOffsets[i].Offset && p.Length == baseOffsets[i].Length).All(x => x),
                        $"{strs4.Count} pkgs");
                    bool r4Maps = strs4.Count == baseOffsets.Count && Enumerable.Range(0, strs4.Count).All(i =>
                    {
                        var exp = baseMaps[i];
                        if (expected.TryGetValue(i, out var ov)) { var e2 = exp.ToDictionary(kv => kv.Key, kv => kv.Value); e2[ov.Id] = ov.Text; exp = e2; }
                        if (strs4[i].Map.Count != exp.Count) return false;
                        foreach (var kv in exp)
                            if (!strs4[i].Map.TryGetValue(kv.Key, out var got) || got != kv.Value) return false;
                        return true;
                    });
                    Ck("R4: re-carve maps == baseline + renames", r4Maps, $"{strs4.Sum(p => p.Map.Count)} entries");
                    var frms4b = HiiScan.ScanForms(carve4);
                    var model4b = BrowserModel.Build(carve4, frms4b, ResolverFn(MergeResolver(strs4)));
                    Ck("R4: re-carve model counts",
                        model4b.Forms.Count == model0.Forms.Count && model4b.AllQuestions.Count == model0.AllQuestions.Count
                        && model4b.Supps.Count == suppSnap.Count,
                        $"{model4b.Forms.Count} forms / {model4b.AllQuestions.Count} questions / {model4b.Supps.Count} supps");
                    int spl4b = model4b.Supps.Count(s => s.CanSplice);
                    int shells4 = model4b.Supps.Count(s => s.Start >= 0 && s.Start == s.End);
                    Ck("R4: splittable == baseline - K", spl4b == baseSpl - K4.Count,
                        $"{baseSpl} -> {spl4b} (K={K4.Count}); Start==End shells: {shells4}");
                    bool names4 = (pi1 < 0 || MergeResolver(strs4).TryGetValue(id1, out var n1) && n1 == plan1.NewDisplay)
                               && (pi2 < 0 || MergeResolver(strs4).TryGetValue(id2, out var n2) && n2 == plan2.NewDisplay);
                    Ck("R4: renamed strings resolve", names4,
                        (pi1 >= 0 ? $"0x{id1:X4}->\"{Trunc(plan1.NewDisplay.TrimEnd(), 30)}\"" : "R1 skipped")
                        + (pi2 >= 0 ? $"; 0x{id2:X4}->\"{Trunc(plan2.NewDisplay, 30)}\"" : "; R2 skipped"));
                }
            }

            Console.WriteLine();
            Console.WriteLine(fails == 0 ? "RENAME PASS" : $"RENAME FAIL ({fails})");
            return fails == 0 ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --rename <rom> [--sec=0xOFF] [--k=N] [--out=dir] [--pkginfo] [--showstr=<sub>]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex);
            return 3;
        }
    }

    static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    static void PkgInfo(List<StringPackageRec> strs)
    {
        foreach (var p in strs)
        {
            int dataOff = p.Offset + 52, dataEnd = p.Offset + p.Length;
            var hist = new Dictionary<byte, int>();
            foreach (var blk in p.Blocks)
                hist[blk.Type] = hist.TryGetValue(blk.Type, out int n) ? n + 1 : 1;
            var slots = p.Locs.Values.Select(l => l.AllocLen).OrderBy(x => x).ToList();
            Console.WriteLine($"   pkg @0x{p.Offset:X8} [{p.Language}] len {p.Length:N0}: {p.Map.Count} map / {p.Locs.Count} locs; " +
                $"blocks {p.Blocks.Count} (types {string.Join(" ", hist.OrderBy(h => h.Key).Select(h => $"{h.Key:X2}x{h.Value}"))})");
            Console.WriteLine($"      parseEnd-dataOff = {p.ParseEnd - dataOff} (tail {dataEnd - p.ParseEnd} B of {dataEnd - dataOff} B region); " +
                $"slots min/avg/max {(slots.Count > 0 ? slots[0] : 0)}/{(slots.Count > 0 ? slots.Average() : 0):F0}/{(slots.Count > 0 ? slots[slots.Count - 1] : 0)}");
        }
    }

    static List<(int Off, int Len)> FormSnap(List<FormPackageRec> frms) =>
        frms.Select(f => (f.Offset, f.Length)).ToList();

    static Dictionary<ushort, string> MergeResolver(List<StringPackageRec> pkgs)
    {
        var res = new Dictionary<ushort, string>();
        foreach (var p in pkgs)
            if (p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                foreach (var kv in p.Map) res.TryAdd(kv.Key, kv.Value);
        foreach (var p in pkgs)
            foreach (var kv in p.Map) res.TryAdd(kv.Key, kv.Value);
        return res;
    }

    static Func<ushort, string> ResolverFn(Dictionary<ushort, string> res) =>
        id => id == 0 ? "" : res.TryGetValue(id, out var s) ? s : $"(str 0x{id:X4})";
}