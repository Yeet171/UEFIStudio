// Hidden validation mode for the HII scanner. Compares HiiScan results against the
// ground truth captured from ifrextractor.exe 1.6.1 (verbose + list modes) on the
// same blob:
//   Tier 1: gt_list.txt — package counts, offsets, lengths, languages, used/min/max
//           string ids, Total strings (both map.Count and map.Count-1 hypotheses).
//   Tier 2: *.uefi.ifr.txt — per-op (offset, tab-depth, opcode-name) lines. Depth
//           simulation: End (0x29) decrements depth BEFORE print when depth>=1;
//           ScopeStart increments AFTER print. Op stream is string-package
//           independent, so all txt files of one form must agree and match sim.
//   Tier 3: every collected form id must resolve in >= 1 en-US string package.
// Usage: UEFIStudio --ifr <blob.bin> <gt_list.txt> <gtDir>
namespace BiosEditor;

using System.Text.RegularExpressions;

static class IfrValidate
{
    const string ExpectedSha = "10824909784d65a13b12e51d50129718619008cb3d6a54b2f0937813b3e66042";

    static readonly Regex OpLine = new(@"^0x([0-9A-Fa-f]+): (\t*)([A-Za-z][A-Za-z0-9]*(?:\(\d+\))?)", RegexOptions.Compiled);
    static readonly Regex GtForm = new(@"^Index: (\d+), Offset: 0x([0-9A-Fa-f]+), Length: 0x([0-9A-Fa-f]+), Used strings: (\d+), Min StringId: 0x([0-9A-Fa-f]+), Max StringId: 0x([0-9A-Fa-f]+)$", RegexOptions.Compiled);
    static readonly Regex GtStr = new(@"^Index: (\d+), Offset: 0x([0-9A-Fa-f]+), Length: 0x([0-9A-Fa-f]+), Language: ([a-z]{2}-[A-Z]{2}), Total strings: (\d+)$", RegexOptions.Compiled);
    static readonly Regex VerboseName = new(@".*\.(\d+)\.(\d+)\.[a-z]{2}-[A-Z]{2}\.uefi\.ifr\.txt$", RegexOptions.Compiled);

    sealed class Usage : Exception { public Usage(string m) : base(m) { } }
    sealed class GtOp { public long Off; public int Depth; public string Name = ""; }
    sealed class GtFormRec { public int Off, Len, Used, Min, Max; }
    sealed class GtStrRec { public int Off, Len, Total; public string Lang = ""; }

    public static int Run(string[] args)
    {
        try
        {
            string blobPath = args.Length > 1 ? args[1] : throw new Usage("missing <blob>");
            string gtPath = args.Length > 2 ? args[2] : throw new Usage("missing <gtList>");
            string gtDir = args.Length > 3 ? args[3] : throw new Usage("missing <gtDir>");

            int fails = 0;
            byte[] blob = File.ReadAllBytes(blobPath);
            Console.WriteLine($"blob: {blob.Length:N0} bytes");

            string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(blob)).ToLowerInvariant();
            if (sha == ExpectedSha) Console.WriteLine("PASS sha256");
            else { Console.WriteLine($"FAIL sha256: got {sha}, expected {ExpectedSha}"); fails++; }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            List<StringPackageRec> strs;
            List<FormPackageRec> frms;
            try
            {
                strs = HiiScan.ScanStrings(blob);
                frms = HiiScan.ScanForms(blob);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL: scan threw: {ex.Message}");
                return 4;
            }
            sw.Stop();
            Console.WriteLine($"scan done in {sw.ElapsedMilliseconds} ms: {strs.Count} string pkgs, {frms.Count} form pkgs");

            // ---- parse ground truth ----
            var gtForms = new List<GtFormRec>();
            var gtStrs = new List<GtStrRec>();
            foreach (var ln in File.ReadAllLines(gtPath))
            {
                var m = GtForm.Match(ln);
                if (m.Success)
                {
                    gtForms.Add(new GtFormRec
                    {
                        Off = (int)Convert.ToInt64(m.Groups[2].Value, 16),
                        Len = (int)Convert.ToInt64(m.Groups[3].Value, 16),
                        Used = int.Parse(m.Groups[4].Value),
                        Min = (int)Convert.ToInt64(m.Groups[5].Value, 16),
                        Max = (int)Convert.ToInt64(m.Groups[6].Value, 16),
                    });
                    continue;
                }
                m = GtStr.Match(ln);
                if (m.Success)
                {
                    gtStrs.Add(new GtStrRec
                    {
                        Off = (int)Convert.ToInt64(m.Groups[2].Value, 16),
                        Len = (int)Convert.ToInt64(m.Groups[3].Value, 16),
                        Lang = m.Groups[4].Value,
                        Total = int.Parse(m.Groups[5].Value),
                    });
                }
            }
            Console.WriteLine($"gt parsed: {gtForms.Count} form rows, {gtStrs.Count} string rows");

            // ---- tier 1: form packages ----
            if (frms.Count != gtForms.Count)
            {
                Console.WriteLine($"FAIL form pkg count: got {frms.Count}, gt {gtForms.Count}");
                fails++;
            }
            int n = Math.Min(frms.Count, gtForms.Count);
            int shown = 0;
            for (int k = 0; k < n; k++)
            {
                var a = frms[k]; var g = gtForms[k];
                if (a.Offset != g.Off || a.Length != g.Len || a.UsedStrings != g.Used || a.MinId != g.Min || a.MaxId != g.Max)
                {
                    if (shown++ < 10)
                        Console.WriteLine($"FAIL form[{k}]: got 0x{a.Offset:X}/0x{a.Length:X}/used {a.UsedStrings}/min 0x{a.MinId:X}/max 0x{a.MaxId:X}, gt 0x{g.Off:X}/0x{g.Len:X}/used {g.Used}/min 0x{g.Min:X}/max 0x{g.Max:X}");
                }
            }
            if (shown > 0)
            {
                Console.WriteLine($"(form mismatches shown: {shown})");
                fails++;
                // Debug: ops whose field parse failed contribute no ids — Rust parses
                // each arm independently, so a too-strict sub-parser loses ids here.
                for (int k = 0; k < n; k++)
                {
                    var a = frms[k]; var g = gtForms[k];
                    if (a.Offset != g.Off || a.Length != g.Len || a.UsedStrings != g.Used || a.MinId != g.Min || a.MaxId != g.Max)
                    {
                        int nullOps = 0;
                        Console.WriteLine($"--- debug form[{k}] (0x{a.Offset:X}): ops with F==null && HasData:");
                        foreach (var op in a.Ops)
                        {
                            if (op.F == null && op.HasData)
                            {
                                nullOps++;
                                if (nullOps <= 25)
                                    Console.WriteLine($"  0x{op.Offset:X}: {IfrOpcodes.Name(op.Code)} {IfrOps.RawHex(op, blob)}");
                            }
                        }
                        Console.WriteLine($"  total F==null ops: {nullOps}");
                    }
                }
            }
            else if (frms.Count == gtForms.Count && n > 0) Console.WriteLine("PASS tier-1 forms");

            // Informational: any ops left with F == null (TryParseFields failed) but with data.
            // Rust parses each arm independently; a null here means our field layout is still
            // too strict/loose for that opcode even if ids happen to match.
            int nullAll = 0;
            for (int k = 0; k < n; k++)
                foreach (var op in frms[k].Ops)
                    if (op.F == null && op.HasData)
                    {
                        if (nullAll++ < 25)
                            Console.WriteLine($"  NULL-F 0x{op.Offset:X}: {IfrOpcodes.Name(op.Code)} {IfrOps.RawHex(op, blob)}");
                    }
            Console.WriteLine($"ops with F==null && HasData: {nullAll}");

            // ---- tier 1: string packages ----
            if (strs.Count != gtStrs.Count)
            {
                Console.WriteLine($"FAIL string pkg count: got {strs.Count}, gt {gtStrs.Count}");
                fails++;
            }
            n = Math.Min(strs.Count, gtStrs.Count);
            int totA = 0, totB = 0;
            shown = 0;
            for (int k = 0; k < n; k++)
            {
                var a = strs[k]; var g = gtStrs[k];
                if (a.Offset != g.Off || a.Length != g.Len || a.Language != g.Lang)
                {
                    if (shown++ < 10)
                        Console.WriteLine($"FAIL str[{k}]: got 0x{a.Offset:X}/0x{a.Length:X}/{a.Language}, gt 0x{g.Off:X}/0x{g.Len:X}/{g.Lang}");
                }
                if (a.Map.Count == g.Total) totA++;
                if (a.Map.Count - 1 == g.Total) totB++;
            }
            if (shown > 0) { Console.WriteLine($"(string mismatches shown: {shown})"); fails++; }
            Console.WriteLine($"Total-strings hypothesis A (map.Count): {totA}/{n}; hypothesis B (map.Count-1): {totB}/{n}");
            if (shown == 0 && totA != n && totB != n) fails++;
            if (shown == 0 && (totA == n || totB == n)) Console.WriteLine("PASS tier-1 strings (offsets/len/lang)");

            // ---- tier 2: verbose op lines ----
            var files = Directory.GetFiles(gtDir, "*.uefi.ifr.txt").OrderBy(f => f, StringComparer.Ordinal).ToArray();
            Console.WriteLine($"gt verbose files: {files.Length}");
            if (files.Length == 0) { Console.WriteLine("FAIL: no verbose txt files found"); fails++; }
            int shaBad = 0, rawBad = 0;
            var byForm = new SortedDictionary<int, List<(string File, List<GtOp> Ops)>>();
            foreach (var file in files)
            {
                var m = VerboseName.Match(Path.GetFileName(file));
                if (!m.Success)
                {
                    Console.WriteLine($"FAIL: cannot parse filename {Path.GetFileName(file)}");
                    fails++;
                    continue;
                }
                int formIdx = int.Parse(m.Groups[1].Value);
                string[] lines = File.ReadAllLines(file);
                if (lines.Length == 0 || !lines[0].StartsWith("Program version: 1.6.1, Extraction mode: UEFI, SHA256: " + ExpectedSha))
                    shaBad++;
                foreach (var l in lines)
                    if (l.Contains("RawData:")) { rawBad++; break; }
                var ops = new List<GtOp>();
                foreach (var l in lines)
                {
                    var om = OpLine.Match(l);
                    if (om.Success)
                        ops.Add(new GtOp { Off = Convert.ToInt64(om.Groups[1].Value, 16), Depth = om.Groups[2].Value.Length, Name = om.Groups[3].Value });
                }
                if (!byForm.TryGetValue(formIdx, out var lst)) byForm[formIdx] = lst = new List<(string, List<GtOp>)>();
                lst.Add((Path.GetFileName(file), ops));
            }
            if (shaBad > 0) { Console.WriteLine($"FAIL: {shaBad} txt files have a wrong header line (version/mode/sha256)"); fails += shaBad; }
            if (rawBad > 0) { Console.WriteLine($"FAIL: {rawBad} txt files contain RawData:"); fails += rawBad; }

            int grpFails = 0;
            foreach (var kv in byForm)
            {
                int formIdx = kv.Key;
                if (formIdx >= frms.Count)
                {
                    Console.WriteLine($"FAIL: txt files for form pkg {formIdx} but only {frms.Count} form pkgs found");
                    grpFails++;
                    continue;
                }
                var rec = frms[formIdx];
                // simulate the print loop
                var exp = new List<GtOp>();
                int depth = 0;
                long off = rec.Offset + 4;
                foreach (var op in rec.Ops)
                {
                    if (op.Code == 0x29 && depth >= 1) depth--;
                    exp.Add(new GtOp { Off = off, Depth = depth, Name = IfrOpcodes.Name(op.Code) });
                    if (op.ScopeStart) depth++;
                    off += op.Length;
                }
                // within-group consistency (op stream is string-package independent)
                var first = kv.Value[0];
                foreach (var t in kv.Value)
                {
                    bool same = t.Ops.Count == first.Ops.Count;
                    if (same)
                        for (int k = 0; k < t.Ops.Count; k++)
                            if (t.Ops[k].Off != first.Ops[k].Off || t.Ops[k].Depth != first.Ops[k].Depth || t.Ops[k].Name != first.Ops[k].Name) { same = false; break; }
                    if (!same)
                    {
                        Console.WriteLine($"FAIL: txt {t.File} op list differs from {first.File} within form {formIdx}");
                        grpFails++;
                    }
                }
                // compare against simulation
                if (first.Ops.Count != exp.Count)
                {
                    Console.WriteLine($"FAIL form[{formIdx}] op count: gt {first.Ops.Count}, simulated {exp.Count}");
                    grpFails++;
                }
                else
                {
                    int shown2 = 0;
                    for (int k = 0; k < exp.Count; k++)
                    {
                        if (first.Ops[k].Off != exp[k].Off || first.Ops[k].Depth != exp[k].Depth || first.Ops[k].Name != exp[k].Name)
                        {
                            if (shown2++ < 5)
                                Console.WriteLine($"FAIL form[{formIdx}] op[{k}]: gt 0x{first.Ops[k].Off:X}:/{new string('\t', first.Ops[k].Depth)}/{first.Ops[k].Name}, sim 0x{exp[k].Off:X}:/{new string('\t', exp[k].Depth)}/{exp[k].Name}");
                        }
                    }
                    if (shown2 > 0)
                    {
                        Console.WriteLine($"FAIL form[{formIdx}]: {shown2} op lines differ (first 5 shown)");
                        grpFails++;
                    }
                }
            }
            if (grpFails == 0 && byForm.Count > 0) Console.WriteLine($"PASS tier-2 ({byForm.Count} form groups, {files.Length} txt files)");
            fails += grpFails;

            // ---- tier 3: id resolvability + sample resolutions ----
            var union = new HashSet<ushort>();
            foreach (var s in strs)
                if (s.Language == "en-US")
                    foreach (var k in s.Map.Keys) union.Add(k);
            int unresolved = 0;
            ushort firstUnresId = 0;
            foreach (var f in frms)
                foreach (var id in f.Ids)
                    if (!union.Contains(id)) { if (unresolved == 0) firstUnresId = id; unresolved++; }
            if (unresolved == 0) Console.WriteLine("PASS tier-3: every collected form id resolves in >=1 en-US string package");
            else { Console.WriteLine($"FAIL tier-3: {unresolved} unresolvable ids (first: 0x{firstUnresId:X})"); fails++; }

            if (frms.Count > 0)
            {
                var f0 = frms[0];
                IfrOp? fsOp = null;
                foreach (var o in f0.Ops) if (o.Code == 0x0E) { fsOp = o; break; }
                if (fsOp != null && fsOp.F != null && fsOp.F.FsTitle != null && fsOp.F.FsHelp != null)
                {
                    string Resolve(ushort id)
                    {
                        foreach (var s in strs)
                            if (s.Language == "en-US" && s.Map.TryGetValue(id, out var v))
                                return $"[pkg 0x{s.Offset:X}] \"{v}\"";
                        return "<unresolved>";
                    }
                    Console.WriteLine($"sample: form0 FormSet title 0x{fsOp.F.FsTitle.Value:X} -> {Resolve(fsOp.F.FsTitle.Value)}");
                    Console.WriteLine($"sample: form0 FormSet help  0x{fsOp.F.FsHelp.Value:X} -> {Resolve(fsOp.F.FsHelp.Value)}");
                }
            }

            // ---- informational: SIBT block-type histogram ----
            var hist = new SortedDictionary<byte, int>();
            foreach (var s in strs)
            {
                HiiStrings.BuildMap(blob, s.Offset, s.Length, out _, out var blocks);
                foreach (var b in blocks)
                {
                    hist.TryGetValue(b.Type, out int c);
                    hist[b.Type] = c + 1;
                }
            }
            Console.Write("SIBT histogram:");
            foreach (var kv in hist) Console.Write($" {kv.Key:X2}x{kv.Value}");
            Console.WriteLine();

            if (fails == 0) { Console.WriteLine("IFR PASS"); return 0; }
            Console.WriteLine($"IFR FAIL ({fails})");
            return 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --ifr <blob> <gtList> <gtDir>  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex}");
            return 4;
        }
    }
}