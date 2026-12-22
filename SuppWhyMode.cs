// SuppWhyMode.cs — headless verification of the readable suppression conditions
// (UEFIStudio.exe --suppwhy <ifrblob|rom>).
//
//   UEFIStudio.exe --suppwhy <file> [--verbose]
//
// <file> is either a full ROM (AutoBind pipeline — the exact GUI path) or a bare
// IFR blob (HiiScan best-effort). Every suppression in the browser model gets its
// condition rendered by SuppWhy.Describe; the gates are universal self-consistency
// checks (no per-board ground truth needed):
//   1. rendered == total suppressions (zero unparsed)
//   2. start cross-check: for every scoped/bare condition, the op AFTER the condition's
//      closing End must sit at exactly BSupp.Start (the DetermineSuppStart result) —
//      two independent walks agreeing on every suppression
//   3. zero ops outside the arity table
// Census output (head histogram, condition-length histogram, question-reference stats,
// unknown-op list) is the evidence the 97-board sweep uses to correct the arity table.
//
// exit 0 = PASS   2 = gate FAIL   3 = unsupported (no bind / no form packages)
// exit 1 = usage  4 = exception
using System.Text;

namespace BiosEditor;

static class SuppWhyMode
{
    public static int Run(string[] args)
    {
        try
        {
            string? path = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            bool verbose = args.Any(a => a == "--verbose");
            if (path == null) throw new Usage("--suppwhy <ifrblob|rom> [--verbose]");
            if (!File.Exists(path)) throw new Usage($"file not found: {path}");
            byte[] input = File.ReadAllBytes(path);
            Console.WriteLine($"== SuppWhy: {Path.GetFileName(path)} ({input.Length:N0} bytes) ==");

            byte[] blob;
            List<FormPackageRec> frms;
            List<StringPackageRec> strs;
            string mode;

            // ROM vs bare-blob discrimination: an FfWalker volume hit means a real image.
            var w = new FfWalker(input);
            w.ScanImage(Array.Empty<int>());
            if (w.Vols.Count > 0)
            {
                mode = "ROM (AutoBind pipeline)";
                var r = HiiEditorForm.AutoBind.ScanRom(input, w);
                if (r.Ifr == null)
                {
                    Console.WriteLine($"[FAIL] no bind — {r.NoBind}");
                    Console.WriteLine($"       candidates={r.CandCount} guidHits={r.GuidHitCount} lzmaBlobsScanned={r.DecBlobCount}");
                    Console.WriteLine("SUPPWHY UNSUPPORTED (no bind)");
                    return 3;
                }
                blob = r.Ifr; frms = r.Frms; strs = r.Strs;
                Console.WriteLine($"   {mode}: {r.Desc}");
                Console.WriteLine($"   ifr={blob.Length:N0} B  strings={strs.Count} pkg(s)  forms={frms.Count} pkg(s)");
            }
            else
            {
                mode = "raw IFR blob";
                blob = input;
                strs = HiiScan.ScanStrings(blob);
                frms = HiiScan.ScanForms(blob);
                if (frms.Count == 0)
                {
                    Console.WriteLine("[FAIL] no form packages found in the blob");
                    Console.WriteLine("SUPPWHY UNSUPPORTED (no form packages)");
                    return 3;
                }
                Console.WriteLine($"   {mode}: strings={strs.Count} pkg(s)  forms={frms.Count} pkg(s)");
            }

            // Resolver: en-* packages first, then everything else; first writer wins (GUI parity).
            var resolver = new Dictionary<ushort, string>();
            foreach (var p in strs)
                if (p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                    foreach (var kv in p.Map) resolver.TryAdd(kv.Key, kv.Value);
            foreach (var p in strs)
                foreach (var kv in p.Map) resolver.TryAdd(kv.Key, kv.Value);
            string Resolve(ushort id) => id == 0 ? "" : resolver.TryGetValue(id, out var s) ? s : $"(str 0x{id:X4})";

            var idx = SuppWhyIndex.Build(frms);
            var m = BrowserModel.Build(blob, frms, Resolve);
            Console.WriteLine($"   questions={m.AllQuestions.Count:N0}  suppressions={m.Supps.Count:N0}  indexed Qids={idx.Qids.Count:N0}");
            Console.WriteLine();

            // ---- render every suppression ----
            int total = m.Supps.Count, rendered = 0, startMismatch = 0, noStart = 0;
            int refTotal = 0, refNamed = 0, refNameless = 0, refMissing = 0, refOptMatched = 0;
            var headHist = new SortedDictionary<string, int>();
            var lenHist = new SortedDictionary<int, int>();
            var unknownHist = new SortedDictionary<string, int>();
            var fails = new List<string>();
            var mismatches = new List<string>();
            int bareN = 0, scopedN = 0;

            for (int k = 0; k < m.Supps.Count; k++)
            {
                var s = m.Supps[k];
                var rr = s.Ops is { Count: > 0 } && s.OpIdx >= 0 && s.OpIdx < s.Ops.Count
                    ? SuppWhy.Describe(blob, s.Ops, s.OpIdx, idx, Resolve, s.PkgOff)
                    : new SuppWhy.Result { FailReason = "op stream not recorded (stale model?)" };

                string hn = $"{IfrOpcodes.Name(rr.HeadCode)} (0x{rr.HeadCode:X2})";
                headHist[hn] = headHist.GetValueOrDefault(hn) + 1;
                lenHist[rr.CondLen] = lenHist.GetValueOrDefault(rr.CondLen) + 1;
                if (rr.ScopedHead) scopedN++; else bareN++;
                refTotal += rr.RefTotal; refNamed += rr.RefNamed; refNameless += rr.RefNameless;
                refMissing += rr.RefMissing; refOptMatched += rr.RefOptMatched;
                foreach (var c in rr.UnknownOps)
                {
                    string un = $"{IfrOpcodes.Name(c)} (0x{c:X2})";
                    unknownHist[un] = unknownHist.GetValueOrDefault(un) + 1;
                }

                // start cross-check: ops[EndIdx+1].Offset must equal BSupp.Start
                if (s.Start < 0) noStart++;
                else if (s.Ops is { Count: > 0 } && rr.EndIdx >= 0 && rr.EndIdx + 1 < s.Ops.Count)
                {
                    int expected = s.Ops[rr.EndIdx + 1].Offset;
                    if (expected != s.Start)
                    {
                        startMismatch++;
                        if (mismatches.Count < 12)
                            mismatches.Add($"S{k} op@0x{s.Ops[s.OpIdx].Offset:X8}: cond-End+1 = 0x{expected:X8} != Start 0x{s.Start:X8} ({SuppWhy.Text(rr)})");
                    }
                }

                long opOff = s.Ops is { Count: > 0 } && s.OpIdx >= 0 && s.OpIdx < s.Ops.Count ? s.Ops[s.OpIdx].Offset : -1;
                if (rr.Ok)
                {
                    rendered++;
                    if (verbose)
                        Console.WriteLine($"S{k,-5} op@{(opOff >= 0 ? $"0x{opOff:X8}" : "????????")} 0x{s.Start:X8}..{(s.End >= 0 ? $"0x{s.End:X8}" : "open")}  {SuppWhy.Text(rr)}");
                }
                else
                {
                    if (fails.Count < 12)
                        fails.Add($"S{k} op@{(opOff >= 0 ? $"0x{opOff:X8}" : "????????")} head {hn}: {rr.FailReason}");
                }
            }

            // ---- census ----
            Console.WriteLine("== census ==");
            Console.WriteLine($"   heads:  " + string.Join("  ", headHist.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
            Console.WriteLine($"   shape:  bare={bareN}  scoped={scopedN}");
            Console.WriteLine($"   cond len: " + string.Join("  ", lenHist.Select(kv => $"{kv.Key}:{kv.Value}")));
            Console.WriteLine($"   refs:   total={refTotal}  named={refNamed}  nameless={refNameless}  missing={refMissing}  optionTextMatched={refOptMatched}");
            if (unknownHist.Count > 0)
                Console.WriteLine($"   unknown-arity ops: " + string.Join("  ", unknownHist.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
            else
                Console.WriteLine("   unknown-arity ops: none");
            foreach (var t in fails) Console.WriteLine($"   [unparsed] {t}");
            if (fails.Count > 12) Console.WriteLine($"   ... {fails.Count - 12} more unparsed");
            foreach (var t in mismatches) Console.WriteLine($"   [start-mismatch] {t}");
            if (mismatches.Count > 12) Console.WriteLine($"   ... {mismatches.Count - 12} more mismatches");
            if (noStart > 0) Console.WriteLine($"   [note] {noStart} suppression(s) have Start<0 (open-ended; cross-check skipped)");
            Console.WriteLine();

            // ---- gates ----
            int gFails = 0;
            void Gate(string name, int actual, int want)
            {
                bool ok = actual == want;
                if (!ok) gFails++;
                Console.WriteLine($"[{(ok ? "OK  " : "FAIL")}] {name,-28} actual={actual,-8} want={want:N0}");
            }
            Gate("rendered == total", rendered, total);
            Gate("start cross-check", startMismatch, 0);
            Gate("unknown-arity ops", unknownHist.Values.Sum(), 0);

            Console.WriteLine();
            if (gFails == 0) { Console.WriteLine($"SUPPWHY PASS ({rendered:N0}/{total:N0} rendered, mode: {mode})"); return 0; }
            Console.WriteLine($"SUPPWHY FAIL ({gFails} gate(s), {total:N0} suppressions, mode: {mode})");
            return 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --suppwhy <ifrblob|rom> [--verbose]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex);
            return 4;
        }
    }
}