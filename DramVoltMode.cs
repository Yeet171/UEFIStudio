// Extend a fixed OneOf voltage option list (DRAM voltage on Z97Ex4-class boards).
//   UEFIStudio.exe --dramvolt <rom> [--max=<volts>] [--cmp=<rom>] [--out=dir] [--list]
// --caps cannot add options; this appends option ops and labels, patches the owning lengths, and
// rewrites the help text.
// Encoding, derived from the option data: sign-magnitude u8. val < 128: V = base + val*step; otherwise
// V = base - (val-128)*step. Z97Ex4: base 1.600 V, step 0.005 V, factory maximum 1.800 V, highest code
// 2.235 V.
// Per question:
//   1. Append option ops after the last one, so existing indexes and values stay valid in NVRAM.
//   2. Append UCS-2 label blocks (0x14) before the label package's End byte.
//   3. Patch the label package length and each owning form-package length (u24).
//   4. Rewrite the maximum in each language's help string, keeping its character count.
// Checks: image length, blob round-trip, rebind, re-scan, re-model, optional --cmp.
// --list: report the questions, encoding and current range, then stop (no ROM written).
// Output: <stem>.dramvolt.ROM. Exit: 0 pass, 1 --cmp mismatch, 2 failed check or usage, 3 no bind/IO.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BiosEditor;

static class DramVoltMode
{
    static int CkFail;
    static void Ck(string name, bool pass, string detail)
    {
        if (!pass) CkFail++;
        Console.WriteLine($"[{(pass ? "OK  " : "FAIL")}] {name} -- {detail}");
    }

    // AMI prompt/help tags + ANSI escapes (same cleaner as CapsMode).
    static readonly Regex PromptTags = new(@"\{[A-Za-z0-9]+#", RegexOptions.Compiled);
    static readonly Regex AnsiCsi = new(@"\x1b\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
    static string Clean(string s) => AnsiCsi.Replace(PromptTags.Replace(s, ""), "").Replace("\x1b", "");

    static readonly Regex VoltLabel = new(@"^(\d+\.\d{3})V$", RegexOptions.Compiled);

    static string FormatV(decimal v) => v.ToString("0.000", CultureInfo.InvariantCulture) + "V";
    static decimal VoltOf(int val, decimal baseV, decimal step) =>
        val < 128 ? baseV + val * step : baseV - (val - 128) * step;

    static int CountTok(string s, string tok)
    {
        int c = 0, i = 0;
        while ((i = s.IndexOf(tok, i, StringComparison.Ordinal)) >= 0) { c++; i += tok.Length; }
        return c;
    }

    // One discovered DRAM-voltage question + its validated voltage run.
    sealed class Target
    {
        public BQ Q = null!;
        public List<BOpt> Vopts = new();
        public FormPackageRec Fr = null!;
        public int InsAt;                                   // carve offset to insert the new option ops
        public decimal BaseV, StepV, OldMaxV;
        public int OldMaxCode;
        public List<(string Text, long? Val, ushort StrId)> Snap = new();   // pre-edit model snapshot
    }

    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            if (romPath == null)
                throw new Usage("--dramvolt <rom> [--max=<volts>] [--cmp=<rom>] [--out=dir] [--list]");
            decimal? maxV = null;
            string? cmpPath = null;
            string outDir = Path.GetDirectoryName(romPath) ?? ".";
            bool listed = false;
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--max=", StringComparison.OrdinalIgnoreCase))
                {
                    if (!decimal.TryParse(a[6..], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal mvArg) || mvArg <= 0m)
                        throw new Usage($"--max \"{a[6..]}\" is not a positive decimal voltage");
                    maxV = mvArg;
                }
                else if (a.StartsWith("--cmp=", StringComparison.OrdinalIgnoreCase)) cmpPath = a[6..];
                else if (a.StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outDir = a[6..];
                else if (string.Equals(a, "--list", StringComparison.OrdinalIgnoreCase)) listed = true;
            }
            byte[] rom = RomContainer.Load(romPath);
            string stem = Path.GetFileName(romPath); // FULL name -- version-suffixed extensions must survive
            Console.WriteLine($"== DramVoltMode: {stem} ({rom.Length:N0} bytes) ==");

            // ---- bind (the exact GUI pipeline) ----
            var w0 = new FfWalker(rom);
            w0.ScanImage(Array.Empty<int>());
            var r = HiiEditorForm.AutoBind.ScanRom(rom, w0);
            if (r.Ifr == null)
            { Console.Error.WriteLine("no-bind: " + r.NoBind); return 3; }
            Console.WriteLine($"   bind: {r.Desc} ({r.Ifr.Length:N0} B); IFR sec 0x{r.SecRomOff:X8} decOff 0x{r.DecOff:X8}");
            var loc0 = r.SecRomOff >= 0 ? w0.LocateSection(r.SecRomOff) : null;
            if (r.SecRomOff < 0 || loc0 == null || !RomWriter.ReEncodable(rom, loc0.Value.Sec))
            { Console.Error.WriteLine("IFR candidate is not a re-encodable LZMA section -- edits cannot be written back to the ROM"); return 3; }

            // ---- model (mirror of CapsMode) ----
            var res = new Dictionary<ushort, string>();
            foreach (var p in r.Strs)
                if (p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                    foreach (var kv in p.Map) res.TryAdd(kv.Key, kv.Value);
            foreach (var p in r.Strs)
                foreach (var kv in p.Map) res.TryAdd(kv.Key, kv.Value);
            string Resolve(ushort id) => id == 0 ? "" : res.TryGetValue(id, out var s) ? s : $"(str 0x{id:X4})";
            var m = BrowserModel.Build(r.Ifr, r.Frms, Resolve);
            if (r.Setup != null) m.FingerprintScan(r.Setup);
            if (r.Amitse != null) m.MenuScan(r.Amitse);
            Console.WriteLine($"   model: {m.Forms.Count} forms / {m.AllQuestions.Count} questions");

            // ---- discovery: OneOf questions named DRAM+Volt with a validated voltage run ----
            var targets = new List<Target>();
            var cands = m.AllQuestions.Where(q =>
                q.Kind == BKind.OneOf &&
                Clean(q.Name).Contains("DRAM", StringComparison.OrdinalIgnoreCase) &&
                Clean(q.Name).Contains("Volt", StringComparison.OrdinalIgnoreCase)).ToList();
            Console.WriteLine($"   discovery: {cands.Count} OneOf question(s) named DRAM+Volt");
            foreach (var q in cands)
            {
                string lbl = $"discovery Qid 0x{q.Qid:X4}";
                if (q.Op is not IfrOp qOp || qOp.Code != 0x05)
                { Ck(lbl, false, "question op missing/not 0x05"); continue; }
                // Raw op framing of the whole run (question op + every option op).
                bool framing = true;
                if (q.Options.Count == 0 || q.Options[0].Op is not IfrOp o0 || o0.Offset != qOp.Offset + qOp.Length) framing = false;
                for (int i = 0; framing && i < q.Options.Count - 1; i++)
                    if (q.Options[i].Op is not IfrOp oi || q.Options[i + 1].Op is not IfrOp ni || ni.Offset != oi.Offset + oi.Length)
                        framing = false;
                var vopts = new List<BOpt>();
                foreach (var o in q.Options)
                {
                    if (o.Op is not IfrOp op || op.Code != 0x09 || !op.HasData || op.DataLen < 5) { framing = false; continue; }
                    if (o.Op.Length < 7) { framing = false; continue; }
                    if (!VoltLabel.IsMatch(Clean(o.Text))) continue;
                    if (op.F?.TvTag is not byte tag || tag != 0x00 || op.F?.OptionStringId is not ushort osid || op.F?.TvValue is not byte bv || o.Value != bv)
                    { Ck(lbl, false, $"option \"{HiiEditorForm.Trunc(Clean(o.Text), 24)}\" breaks the u8-value template (tvTag {(o.TvTag is byte t2 ? $"0x{t2:X2}" : "null")})"); framing = false; break; }
                    vopts.Add(o);
                }
                if (!framing) { Ck(lbl, false, "option run is not a contiguous 0x09 chain after the question op"); continue; }
                if (vopts.Count < 8) { Ck(lbl, false, $"only {vopts.Count} voltage-labelled option(s) -- not a voltage list"); continue; }

                // Derive the encoding from the data: uniform step, base, full round-trip.
                var volts = vopts.Select(o => decimal.Parse(VoltLabel.Match(Clean(o.Text)).Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
                var vals = vopts.Select(o => (int)o.Value!).ToList();
                var distinct = volts.Distinct().OrderBy(v => v).ToList();
                if (distinct.Count < 2) { Ck(lbl, false, "voltage labels are not distinct enough to derive a step"); continue; }
                decimal step = distinct.Zip(distinct.Skip(1), (a, b) => b - a).Min();
                if (distinct.Zip(distinct.Skip(1), (a, b) => b - a).Any(d => d != step))
                { Ck(lbl, false, "voltage labels are not on a uniform step"); continue; }
                decimal baseV;
                int bi = vals.FindIndex(v => v < 128);
                if (bi >= 0) baseV = volts[bi] - vals[bi] * step;
                else if (vals.Any(v => v >= 128)) { int j = vals.FindIndex(v => v >= 128); baseV = volts[j] + (vals[j] - 128) * step; }
                else { Ck(lbl, false, "no option code anchors the encoding base"); continue; }
                bool rt = true;
                for (int i = 0; i < vals.Count; i++) if (VoltOf(vals[i], baseV, step) != volts[i]) rt = false;
                if (!rt) { Ck(lbl, false, $"sign-magnitude round-trip fails (base {baseV} step {step})"); continue; }
                int oldMaxCode = vals[volts.IndexOf(volts.Max())];
                if (oldMaxCode >= 128) { Ck(lbl, false, $"current max sits on the low side of the encoding (code {oldMaxCode} >= 128) -- widening upward is not supported"); continue; }

                // Owning form package (exactly one package must contain the question op).
                var owners = r.Frms.Where(f => f.Ops.Exists(o => o.Offset == qOp.Offset)).ToList();
                if (owners.Count != 1) { Ck(lbl, false, $"question op found in {owners.Count} form packages (need exactly 1)"); continue; }

                var t = new Target { Q = q, Vopts = vopts, Fr = owners[0], BaseV = baseV, StepV = step, OldMaxV = volts.Max(), OldMaxCode = oldMaxCode };
                t.InsAt = q.Options[q.Options.Count - 1].Op!.Offset + q.Options[q.Options.Count - 1].Op!.Length;
                t.Snap = q.Options.Select(o => (o.Text, o.Value, o.StrId)).ToList();
                targets.Add(t);
                Console.WriteLine($"   [{targets.Count}] Qid 0x{q.Qid:X4} psid 0x{q.Psid:X4} hsid 0x{q.Hsid:X4} \"{HiiEditorForm.Trunc(Clean(q.Name), 44)}\"");
                Console.WriteLine($"       form 0x{q.Form?.Fid ?? 0:X4} pkg @0x{t.Fr.Offset:X8} len {t.Fr.Length:N0}; run {q.Options.Count} options @0x{qOp.Offset:X8}..0x{t.InsAt:X8} (carve); insert @0x{t.InsAt:X8}");
                Console.WriteLine($"       encoding base {FormatV(baseV).TrimEnd('V')} V step {step * 1000:0} mV; {vopts.Count} voltage options, codes {vals.Min()}..{vals.Max()}; current range {FormatV(volts.Min())}..{FormatV(t.OldMaxV)} (max code {oldMaxCode})");
            }
            if (CkFail > 0) { Console.Error.WriteLine("dramvolt FAIL during discovery -- nothing written"); return 2; }
            if (targets.Count == 0)
            { Console.Error.WriteLine("no DRAM-voltage questions found in this ROM"); return 2; }

            // ---- --list: inspect only. Returns before any planning, so nothing is ever written. ----
            if (listed)
            {
                if (maxV != null || cmpPath != null) Console.WriteLine("   note: --max/--cmp are ignored with --list");
                Console.WriteLine($"dramvolt LIST: {targets.Count} question(s) -- nothing written");
                return 0;
            }

            // Cross-target uniformity (one shared widening plan).
            foreach (var t in targets.Skip(1))
                if (t.BaseV != targets[0].BaseV || t.StepV != targets[0].StepV || t.OldMaxV != targets[0].OldMaxV || t.OldMaxCode != targets[0].OldMaxCode)
                { Ck("uniform encoding", false, $"target Qid 0x{t.Q.Qid:X4} disagrees with Qid 0x{targets[0].Q.Qid:X4} (base/step/old-max)"); }
            if (CkFail > 0) { Console.Error.WriteLine("dramvolt FAIL -- targets are not uniform, nothing written"); return 2; }

            // ---- how far to widen ----
            var t0 = targets[0];
            int valEnd, n;
            if (maxV is decimal mv)
            {
                if (mv <= t0.OldMaxV) throw new Usage($"--max {mv:0.000} V does not exceed the current maximum {FormatV(t0.OldMaxV)}");
                int j = (int)decimal.Ceiling((mv - t0.OldMaxV) / t0.StepV);
                valEnd = t0.OldMaxCode + j; n = j;
                if (valEnd > 127) throw new Usage($"--max {mv:0.000} V needs code {valEnd} -- the encoding tops out at code 127 ({FormatV(VoltOf(127, t0.BaseV, t0.StepV))})");
            }
            else
            {
                valEnd = 127; n = 127 - t0.OldMaxCode;
                if (n < 1) throw new Usage("nothing to add -- current maximum already at code 127");
            }
            decimal newMaxV = VoltOf(valEnd, t0.BaseV, t0.StepV);
            var newLabels = new List<string>();
            for (int j = 1; j <= n; j++) newLabels.Add(FormatV(VoltOf(t0.OldMaxCode + j, t0.BaseV, t0.StepV)));
            Console.WriteLine($"   plan: widen {FormatV(t0.OldMaxV)} -> {FormatV(newMaxV)} (+{n} options, codes {t0.OldMaxCode + 1}..{valEnd}); {targets.Count} question(s)");

            // ---- label string package + next free id ----
            var labelCands = r.Strs.Where(pkg =>
            {
                foreach (var t in targets) foreach (var o in t.Vopts)
                    if (!pkg.Map.TryGetValue(o.StrId, out var s) || s != o.Text) return false;
                return true;
            }).ToList();
            if (labelCands.Count == 0)
            { Ck("label package", false, "no string package carries the voltage option labels"); return 2; }
            var labelPkg = labelCands.FirstOrDefault(p => p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ?? labelCands[0];
            if (labelCands.Count > 1)
                Console.WriteLine($"   note: {labelCands.Count} packages carry the labels ({string.Join(", ", labelCands.Select(p => p.Language))}); using {labelPkg.Language}");
            int globalMax = 0;
            foreach (var p in r.Strs) foreach (var k in p.Map.Keys) if (k > globalMax) globalMax = k;
            if (globalMax > ushort.MaxValue - n) { Ck("next id", false, $"string ids exhausted (global max {globalMax}, need {n} more)"); return 2; }
            ushort nextId = (ushort)(globalMax + 1);
            Ck("label package tail", labelPkg.ParseEnd == labelPkg.Offset + labelPkg.Length &&
               labelPkg.Blocks.Count > 0 && labelPkg.Blocks[^1].Type == 0x00 && labelPkg.Blocks[^1].Pos == labelPkg.ParseEnd - 1,
               $"{labelPkg.Language} @0x{labelPkg.Offset:X8} len {labelPkg.Length:N0}; End block @0x{labelPkg.ParseEnd - 1:X8}; {labelPkg.Map.Count - 1} strings (ids 1..{globalMax})");

            // ---- snapshots + edit plan ----
            int strDelta = 0;
            var strBytes = new List<byte>();
            foreach (string lab in newLabels)
            {
                byte[] enc = Encoding.Unicode.GetBytes(lab);
                strDelta += 1 + enc.Length + 2;                 // [0x14][UCS-2][00 00]
                strBytes.Add(0x14); strBytes.AddRange(enc); strBytes.Add(0); strBytes.Add(0);
            }
            int newPkgLen = labelPkg.Length + strDelta;
            if (newPkgLen > 0xFFFFFF) { Ck("string pkg len", false, $"new length {newPkgLen} exceeds u24"); return 2; }

            // Option template = the last option's own bytes (skeleton-checked), osid/val swapped.
            BOpt lastOpt = t0.Q.Options[t0.Q.Options.Count - 1];
            if (lastOpt.Op is not IfrOp lo || lo.Length < 7) { Ck("option template", false, "last option op too short"); return 2; }
            byte[] tpl = new byte[lo.Length];
            Array.Copy(r.Ifr, lo.Offset, tpl, 0, tpl.Length);
            if (tpl[0] != 0x09 || tpl[1] != 0x0E || tpl[4] != 0x00 || tpl[5] != 0x00 || tpl[6] != (byte)t0.OldMaxCode)
            { Ck("option template", false, $"last option does not match the [09][0E][osid][flgs 00][tag 00][val] skeleton: {HexU.ToHex(tpl, 0, tpl.Length)}"); return 2; }
            int optDelta = n * tpl.Length;
            var optBytes = new List<byte>();
            for (int j = 1; j <= n; j++)
            {
                ushort osid = (ushort)(nextId + j - 1);
                byte[] ob = (byte[])tpl.Clone();
                ob[2] = (byte)(osid & 0xFF); ob[3] = (byte)(osid >> 8); ob[6] = (byte)(t0.OldMaxCode + j);
                optBytes.AddRange(ob);
            }

            // Form-package growth: group targets by owning package.
            var frGrow = new Dictionary<FormPackageRec, int>();
            foreach (var t in targets)
            { frGrow.TryGetValue(t.Fr, out int g); frGrow[t.Fr] = g + optDelta; }
            foreach (var (fr, g) in frGrow)
                if (fr.Length + g > 0xFFFFFF) { Ck("form pkg len", false, $"pkg @0x{fr.Offset:X8}: new length {fr.Length + g} exceeds u24"); return 2; }

            int totalDelta = strDelta + optDelta * targets.Count;
            Console.WriteLine($"   growth: +{strDelta:N0} B labels ({labelPkg.Language}) + {optDelta:N0} B/question x {targets.Count} = +{totalDelta:N0} B total; new ids {nextId}..{nextId + n - 1}");

            // ---- apply same-size edits (length fields + help rewrites) ----
            var doc = new BlobDoc(r.Ifr, "IFR") { DecOff = r.DecOff, SecRomOff = r.SecRomOff, CanRomWrite = true };
            if (!doc.Apply(labelPkg.Offset, HexU.Write(3, (ulong)newPkgLen), $"dramvolt: {labelPkg.Language} pkg len {labelPkg.Length} -> {newPkgLen}"))
            { Ck("string pkg len patch", false, "no-op (already the new length?)"); }
            foreach (var (fr, g) in frGrow)
                if (!doc.Apply(fr.Offset, HexU.Write(3, (ulong)(fr.Length + g)), $"dramvolt: form pkg @0x{fr.Offset:X8} len {fr.Length} -> {fr.Length + g}"))
                    Ck("form pkg len patch", false, $"pkg @0x{fr.Offset:X8}: no-op");

            // Help rewrites: every language package whose Map carries the question's hsid.
            var helpEdits = new List<(StringPackageRec Pkg, ushort Hsid, string NewText)>();
            var labelRewrite = new HashSet<ushort>();   // hsids rewritten inside the label package itself
            string tokDot = t0.OldMaxV.ToString("0.000", CultureInfo.InvariantCulture);
            string tokComma = tokDot.Replace('.', ',');
            string newTokDot = newMaxV.ToString("0.000", CultureInfo.InvariantCulture);
            foreach (ushort hsid in targets.Select(t => t.Q.Hsid).Distinct())
                foreach (var pkg in r.Strs)
                {
                    if (!pkg.Map.TryGetValue(hsid, out string? help)) continue;
                    string? lbl2 = $"help rewrite {pkg.Language} 0x{hsid:X4}";
                    int cd = CountTok(help, tokDot), cc = CountTok(help, tokComma);
                    if (cd + cc != 1)
                    { Ck(lbl2, false, $"max token \"{tokDot}\"/\"{tokComma}\" occurs {cd}+{cc} times (need exactly 1) in \"{HiiEditorForm.Trunc(help.Replace("\r\n", " | "), 60)}\""); continue; }
                    string tok = cd == 1 ? tokDot : tokComma;
                    string newTok = cd == 1 ? newTokDot : newTokDot.Replace('.', ',');
                    string newText = help.Replace(tok, newTok);
                    if (!StrRename.TryPlan(doc.Work, pkg, hsid, newText, out var plan))
                    { Ck(lbl2, false, plan.Detail); continue; }
                    if (plan.Compact)
                    { Ck(lbl2, false, $"Mode B compaction planned -- a same-length rewrite must fit the slot: {plan.Detail}"); continue; }
                    if (!pkg.Locs.TryGetValue(hsid, out var loc) || (loc.Ucs2 ? Encoding.Unicode.GetByteCount(newText) : Encoding.UTF8.GetByteCount(newText)) + (loc.Ucs2 ? 2 : 1) != loc.AllocLen)
                    { Ck(lbl2, false, "slot is not tight -- Mode A would space-pad the map value"); continue; }
                    if (!doc.Apply(plan.Off, plan.Bytes, $"{lbl2}: \"{tok}\" -> \"{newTok}\""))
                    { Ck(lbl2, false, "no-op (text unchanged?)"); continue; }
                    helpEdits.Add((pkg, hsid, newText));
                    if (ReferenceEquals(pkg, labelPkg)) labelRewrite.Add(hsid);
                    Console.WriteLine($"   help {pkg.Language}: \"{HiiEditorForm.Trunc(help.Replace("\r\n", " | "), 56)}\" -> \"{HiiEditorForm.Trunc(newText.Replace("\r\n", " | "), 56)}\"");
                }
            if (helpEdits.Count == 0) { Ck("help rewrites", false, "no language package help text was rewritten"); }

            // ---- splice events (carve coords; pure inserts) ----
            int strInsAt = labelPkg.ParseEnd - 1;
            if (strInsAt <= 0 || strInsAt >= doc.Work.Length || doc.Work[strInsAt] != 0x00)
            { Ck("string insert point", false, $"End byte not at 0x{strInsAt:X8} in the work blob"); }
            var events = new List<SpliceEvent>
            {
                new SpliceEvent { Off = strInsAt, Next = strBytes.ToArray(), Desc = $"dramvolt: {n} label block(s) before End @0x{strInsAt:X8}" },
            };
            foreach (var t in targets)
            {
                if (t.InsAt <= 0 || t.InsAt >= doc.Work.Length)
                { Ck("question insert point", false, $"Qid 0x{t.Q.Qid:X4} insert 0x{t.InsAt:X8} out of range"); continue; }
                byte tail = doc.Work[t.InsAt];
                if (tail != 0x29) Console.WriteLine($"   note: Qid 0x{t.Q.Qid:X4} run tail byte is 0x{tail:X2} (expected 0x29 pop) -- inserting anyway");
                events.Add(new SpliceEvent { Off = t.InsAt, Next = optBytes.ToArray(), Desc = $"dramvolt: {n} option op(s) for Qid 0x{t.Q.Qid:X4} @0x{t.InsAt:X8}" });
            }
            events.Sort((a, b) => a.Off.CompareTo(b.Off));
            for (int i = 1; i < events.Count; i++)
                if (events[i].Off <= events[i - 1].Off)
                { Ck("event order", false, $"events not strictly ascending: 0x{events[i - 1].Off:X8} then 0x{events[i].Off:X8}"); }
            if (CkFail > 0) { Console.Error.WriteLine("dramvolt FAIL before rebuild -- nothing written"); return 2; }

            // ---- rebuild ----
            var rep = RomWriter.Rebuild(rom, r.SecRomOff, doc.Work, r.DecOff, events);
            foreach (var wv in rep.Warnings) Console.WriteLine("   warn: " + wv);
            Console.WriteLine($"   rebuild: {rep.Desc}");
            Console.WriteLine($"   rebuild: SizeFieldsKept={rep.SizeFieldsKept} framed {rep.FramedLen:N0}/{rep.OrigPayloadLen:N0} payload; splices acted {rep.ActedSplices}/{rep.Splices}; innerFv={rep.InnerFv} files+{rep.InnerPatchedFiles} sections+{rep.InnerPatchedSections}; gapPreserved={rep.GapPreserved}");
            int shown = 0;
            foreach (var (off, len, val, what) in rep.PatchedFields)
            {
                if (shown++ >= 16) { Console.WriteLine($"   patch: ... +{rep.PatchedFields.Count - shown + 1} more"); break; }
                Console.WriteLine($"   patch: {what} @0x{off:X8} {len} B");
            }

            // ---- write ----
            byte[] curRom = rep.Rom;
            string outPath = Path.Combine(outDir, stem + ".dramvolt.ROM");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(outPath, curRom);
            Console.WriteLine($"   wrote {outPath} ({curRom.Length:N0} bytes); md5 {Convert.ToHexString(MD5.HashData(curRom)).ToLowerInvariant()}");
            Ck("image length preserved", curRom.Length == rom.Length, $"{rom.Length:N0} -> {curRom.Length:N0}");

            // ---- output blob round-trip ----
            var w1 = new FfWalker(curRom);
            w1.ScanImage(Array.Empty<int>());
            var loc1 = w1.LocateSection(r.SecRomOff);
            Ck("output blob round-trip", loc1 != null && loc1.Value.Sec.Decoded != null && loc1.Value.Sec.Decoded.AsSpan().SequenceEqual(rep.Blob),
                loc1 == null || loc1.Value.Sec.Decoded == null ? "section missing/undecodable in output" : $"sec 0x{r.SecRomOff:X8} decodes to the rebuilt blob ({rep.Blob.Length:N0} B)");

            // ---- reload verify: rebind + re-scan + re-model the OUTPUT ----
            var w2 = new FfWalker(curRom);
            w2.ScanImage(Array.Empty<int>());
            var r2 = HiiEditorForm.AutoBind.ScanRom(curRom, w2);
            if (r2.Ifr == null) { Ck("reload", false, "output ROM no longer binds: " + r2.NoBind); }
            else
            {
                // The reload carve length is the gate for inner-file Size attribution: if
                // WalkInnerFv missed the Setup file, the carve truncates at the stale Size.
                Ck("reload carve length", r2.Ifr!.Length == r.Ifr!.Length + totalDelta,
                    $"IFR carve {r.Ifr.Length:N0} -> {r2.Ifr.Length:N0} (expected +{totalDelta:N0}; a stale inner-file Size would truncate the carve)");

                var res2 = new Dictionary<ushort, string>();
                foreach (var p in r2.Strs)
                    if (p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                        foreach (var kv in p.Map) res2.TryAdd(kv.Key, kv.Value);
                foreach (var p in r2.Strs)
                    foreach (var kv in p.Map) res2.TryAdd(kv.Key, kv.Value);
                string Resolve2(ushort id) => id == 0 ? "" : res2.TryGetValue(id, out var s) ? s : $"(str 0x{id:X4})";

                // Expected re-scan offset: inserts shift everything after them. Each target inserts
                // the same optDelta at its InsAt, so the option-shift is optDelta x (number of targets
                // inserting before x). Count that with a binary search over sorted InsAt values
                // (O(log T) per call) instead of summing all targets each call (Shift is called once
                // per target below, so the naive form is O(T^2)).
                int[] insAtSorted = targets.Select(t => t.InsAt).OrderBy(v => v).ToArray();
                int Shift(int x)
                {
                    int lo = 0, hi = insAtSorted.Length;      // lower_bound: first index with InsAt >= x
                    while (lo < hi) { int mid = (lo + hi) >> 1; if (insAtSorted[mid] < x) lo = mid + 1; else hi = mid; }
                    return x + (x > strInsAt ? strDelta : 0) + optDelta * lo;  // lo == count of InsAt < x
                }

                Ck("reload pkg count", r2.Strs.Count == r.Strs.Count, $"{r.Strs.Count} -> {r2.Strs.Count} string packages");
                var r2Label = r2.Strs.FirstOrDefault(p => p.Offset == labelPkg.Offset);
                if (r2Label == null) Ck("reload label pkg", false, $"{labelPkg.Language} pkg gone from the re-scan");
                else
                {
                    Ck("reload label pkg len", r2Label.Length == newPkgLen && r2Label.ParseEnd == r2Label.Offset + r2Label.Length,
                        $"len {r2Label.Length:N0} (expected {newPkgLen:N0}); ParseEnd {r2Label.ParseEnd - r2Label.Offset:N0} past offset");
                    bool oldSame = true; string worst = ""; int skipN = 0;
                    foreach (var kv in labelPkg.Map)
                    {
                        if (labelRewrite.Contains(kv.Key)) { skipN++; continue; }   // help text intentionally rewritten in place
                        if (!r2Label.Map.TryGetValue(kv.Key, out var s2) || s2 != kv.Value) { oldSame = false; worst = $"id {kv.Key}: \"{kv.Value}\" -> \"{s2}\""; break; }
                    }
                    Ck("reload old ids", oldSame, worst == "" ? $"all {labelPkg.Map.Count - 1 - skipN} pre-existing ids unchanged ({skipN} help-rewritten skipped)" : worst);
                    bool newOk = true; string worst2 = "";
                    for (int j = 1; j <= n; j++)
                        if (!r2Label.Map.TryGetValue((ushort)(nextId + j - 1), out var s2) || s2 != newLabels[j - 1]) { newOk = false; worst2 = $"id {nextId + j - 1}: expected \"{newLabels[j - 1]}\", got \"{s2}\""; break; }
                    Ck("reload new labels", newOk, worst2 == "" ? $"ids {nextId}..{nextId + n - 1} = {newLabels[0]}..{newLabels[n - 1]}" : worst2);
                }
                foreach (var (pkg, hsid, newText) in helpEdits)
                {
                    var r2p = r2.Strs.FirstOrDefault(p => p.Offset == Shift(pkg.Offset));
                    Ck($"reload help {pkg.Language}", r2p != null && r2p.Map.TryGetValue(hsid, out var s3) && s3 == newText,
                        r2p == null ? "package gone" : $"Map[0x{hsid:X4}] = \"{HiiEditorForm.Trunc(r2p.Map.TryGetValue(hsid, out var s4) ? s4 : "(missing)", 60)}\"");
                }

                Ck("reload frm count", r2.Frms.Count == r.Frms.Count, $"{r.Frms.Count} -> {r2.Frms.Count} form packages");
                foreach (var (fr, g) in frGrow)
                {
                    int expOff = Shift(fr.Offset);
                    var r2f = r2.Frms.FirstOrDefault(f => f.Offset == expOff && f.Length == fr.Length + g);
                    Ck($"reload form pkg @0x{fr.Offset:X8}", r2f != null && r2f.Ids.Contains(nextId),
                        r2f == null ? $"pkg len {fr.Length + g} not found at expected offset 0x{expOff:X8}" : $"len {r2f.Length:N0}, ids now {r2f.Ids.Count} (incl. 0x{nextId:X4})");
                }

                var m2 = BrowserModel.Build(r2.Ifr, r2.Frms, Resolve2);
                foreach (var t in targets)
                {
                    // Other questions may share the Qid, so pin the edited one by its shifted op
                    // offset and require an unchanged same-Qid count.
                    var hits = m2.AllQuestions.Where(q => q.Qid == t.Q.Qid && q.Kind == BKind.OneOf).ToList();
                    var hitsPre = m.AllQuestions.Where(q => q.Qid == t.Q.Qid && q.Kind == BKind.OneOf).ToList();
                    string lbl3 = $"reload model Qid 0x{t.Q.Qid:X4}";
                    int expOpOff = t.Q.Op == null ? -1 : Shift(t.Q.Op.Offset);
                    var edited = hits.Where(h => h.Op != null && h.Op.Offset == expOpOff).ToList();
                    if (edited.Count != 1 || hits.Count != hitsPre.Count)
                    {
                        Ck(lbl3, false,
                            $"{hits.Count} OneOf w/ that Qid (pre-edit {hitsPre.Count}; edited-op@0x{expOpOff:X8} matches {edited.Count}) -- " +
                            string.Join(" | ", hits.Select(h => $"op 0x{h.Op?.Offset ?? 0:X8} psid 0x{h.Psid:X4} opts {h.Options.Count} \"{HiiEditorForm.Trunc(h.Name, 20)}\"")));
                        continue;
                    }
                    if (hits.Count > 1)
                        Console.WriteLine($"   note: Qid 0x{t.Q.Qid:X4} also matches {hits.Count - 1} pre-existing question(s) (present before the edit, untouched): " +
                            string.Join(" | ", hits.Where(h => h.Op?.Offset != expOpOff).Select(h => $"op 0x{h.Op?.Offset ?? 0:X8} psid 0x{h.Psid:X4} opts {h.Options.Count} \"{HiiEditorForm.Trunc(h.Name, 24)}\"")));
                    var q2 = edited[0];
                    int oldN = t.Snap.Count;
                    if (q2.Options.Count != oldN + n)
                    { Ck(lbl3, false, $"option count {q2.Options.Count} (expected {oldN + n})"); continue; }
                    bool pre = true; string worst3 = "";
                    for (int i = 0; i < oldN; i++)
                    {
                        var (ot, ov, os) = t.Snap[i]; var o2 = q2.Options[i];
                        if (o2.Text != ot || o2.Value != ov || o2.StrId != os) { pre = false; worst3 = $"option [{i}]: \"{HiiEditorForm.Trunc(ot, 20)}\"/{ov}/0x{os:X4} -> \"{HiiEditorForm.Trunc(o2.Text, 20)}\"/{o2.Value}/0x{o2.StrId:X4}"; break; }
                    }
                    Ck(lbl3 + " prefix", pre, worst3 == "" ? $"{oldN} existing options identical (index/value/label)" : worst3);
                    bool post = true; string worst4 = "";
                    for (int j = 1; j <= n; j++)
                    {
                        var o2 = q2.Options[oldN + j - 1];
                        if (o2.Text != newLabels[j - 1] || o2.Value != t.OldMaxCode + j || o2.StrId != nextId + j - 1)
                        { post = false; worst4 = $"new [{j}]: expected \"{newLabels[j - 1]}\"/{t.OldMaxCode + j}/0x{nextId + j - 1:X4}, got \"{HiiEditorForm.Trunc(o2.Text, 20)}\"/{o2.Value}/0x{o2.StrId:X4}"; break; }
                    }
                    Ck(lbl3 + " new options", post, worst4 == "" ? $"{n} new options {newLabels[0]}..{newLabels[n - 1]} (codes {t.OldMaxCode + 1}..{valEnd})" : worst4);
                }
            }

            // ---- optional byte-diff vs a reference ROM (report only) ----
            if (cmpPath != null)
            {
                byte[] cmp = RomContainer.Load(cmpPath);
                Console.WriteLine($"   cmp: {Path.GetFileName(cmpPath)} md5 {Convert.ToHexString(MD5.HashData(cmp)).ToLowerInvariant()}");
                if (cmp.Length != curRom.Length) { Console.WriteLine("   LENGTH DIFFERS"); return 1; }
                int count = 0, first = -1, last = -1;
                for (int i = 0; i < cmp.Length; i++)
                    if (curRom[i] != cmp[i]) { if (first < 0) first = i; last = i; count++; }
                if (count == 0) Console.WriteLine("   *** IDENTICAL to the reference ROM ***");
                else Console.WriteLine($"   {count:N0} differing byte(s), range 0x{first:X8}..0x{last:X8}");
            }

            Console.WriteLine();
            Console.WriteLine(CkFail == 0 ? "DRAMVOLT PASS" : $"DRAMVOLT FAIL ({CkFail} check(s))");
            return CkFail == 0 ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --dramvolt <rom> [--max=<volts>] [--cmp=<rom>] [--out=dir] [--list]  ({u.Message})");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("dramvolt failed: " + ex);
            return 3;
        }
    }
}