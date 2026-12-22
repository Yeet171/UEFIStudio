// CapsMode.cs -- headless find/widen for capped settings (voltage limits, ranges, string sizes).
//
//   UEFIStudio.exe --caps <rom> [--filter=<regex>] [--setrange=<qid>:<min>:<max>[:<step>]]
//                          [--setstep=<qid>:<step>] [--setopt=<qid>:<idx>=<value>]
//                          [--cmp=<rom>] [--out=dir]
//
// Where the caps live (ground truth = ifrextractor 1.6.1 Rust parser, ported in IfrParser.cs;
// the Rust structs name the triple MinMaxStepData8/16/32/64 and render "Size: N, Min, Max, Step"
// for BOTH 0x05 OneOf and 0x07 Numeric):
//   Numeric/OneOf: 12-byte question header (psid,hsid,qid,vsid,vsin,qf,f), then the Min/Max/Step
//     triple at DataOff+12 / +12+gs / +12+2gs; element size gs = 1/2/4/8 selected by f(d+11) & 3.
//   OneOf options (0x09): the value bytes are the op tail (DataOff+DataLen-vsz). REWRITING an
//     existing option value is same-size (fine); ADDING/REMOVING options changes the op length,
//     which the BlobDoc/RomWriter same-size chain cannot express (resize engine not implemented).
//   String (0x1C): StrMinSize/StrMaxSize u8 at DataOff+11/+12.
// --setrange/--setstep/--setopt are same-size rewrites and ride the exact --retarget pipeline:
// AutoBind.ScanRom -> BrowserModel.Build -> BlobDoc.Apply -> sequential RomWriter.Rebuild, then
// the output is re-walked (section decodes to pristine+edits) AND re-modeled (the new min/max/step
// must be visible in the rebound model -- i.e. what a runtime HII browser would read).
// Values: 0x-prefix = hex, else decimal; leading '-' = negative (wraps to the field width,
// two's complement -- for signed offset ranges like -500..+500 mV). Flags repeat; qid may
// match several questions (all hit).
// Output: <stem>.caps.ROM. Exit: 0 pass · 1 --cmp mismatch · 2 failed check or usage · 3 no-bind/IO.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace BiosEditor;

static class CapsMode
{
    static int CkFail;
    static void Ck(string name, bool pass, string detail)
    {
        if (!pass) CkFail++;
        Console.WriteLine($"[{(pass ? "OK  " : "FAIL")}] {name} -- {detail}");
    }

    // A parsed cap value. 0x-prefix -> hex, else decimal; leading '-' -> negative, which wraps
    // to the field width at apply time (two's complement -- signed offset ranges exist: Z890
    // DLVR "Core Voltage Offset" stores min 0xFE0C max 0x1F4 = -500..+500 mV). Width fit is
    // validated per question at apply time (gs known there).
    readonly struct CapVal
    {
        public readonly ulong Raw;     // non-negative: the value; negative: two's-complement bits
        public readonly bool Neg;
        public readonly string Text;   // as typed, for messages
        CapVal(ulong raw, bool neg, string text) { Raw = raw; Neg = neg; Text = text; }
        public static CapVal Parse(string s)
        {
            s = s.Trim();
            bool neg = s.StartsWith('-');
            if (neg) s = s[1..].TrimStart();
            bool hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            string body = hex ? s.Substring(2) : s;
            try
            {
                ulong raw = hex
                    ? ulong.Parse(body, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : ulong.Parse(body, NumberStyles.Integer, CultureInfo.InvariantCulture);
                if (neg) raw = unchecked(0UL - raw);
                return new CapVal(raw, neg, (neg ? "-" : "") + body);
            }
            catch (FormatException)
            {
                throw new Usage($"\"{s}\" is not a number (0x-prefix = hex, else decimal, optional leading '-')");
            }
        }
        // Semantic value for comparisons/warnings (saturating; min>max heuristic only).
        public long Sgn => Neg ? unchecked((long)Raw) : Raw > long.MaxValue ? long.MaxValue : (long)Raw;
        // Negative always fits via wrap; non-negative must fit the width (unless 64-bit).
        public bool Fits(int gs) => Neg || gs * 8 >= 64 || Raw < (1UL << (gs * 8));
        public ulong Wrap(int gs) => gs * 8 >= 64 ? Raw : Raw & ((1UL << (gs * 8)) - 1);
    }

    // AMI prompt strings carry display tags ({a1# color, {f3# font, {p200# format …}, each
    // stored with its own leading ESC byte, plus ANSI color escapes (ESC [1;37;m … ESC [;;m)
    // mixed into the text (Z890-era boards, verified by byte dump). Strip tags + CSI + any
    // leftover ESC for readability in listings/messages. Filters run against the CLEANED
    // name -- what the user sees. Display-only: byte edits still go through raw offsets.
    static readonly Regex PromptTags = new(@"\{[A-Za-z0-9]+#", RegexOptions.Compiled);
    static readonly Regex AnsiCsi = new(@"\x1b\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
    static string Clean(string s) => AnsiCsi.Replace(PromptTags.Replace(s, ""), "").Replace("\x1b", "");

    sealed class SetRange { public ushort Qid; public CapVal Min, Max, Step; public bool HasStep; }
    sealed class SetStep { public ushort Qid; public CapVal Step; }
    sealed class SetOpt { public ushort Qid; public int Idx; public CapVal Val; }

    static ushort ParseHex16(string s)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        if (!ushort.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            throw new Usage($"\"{s}\" is not a hexadecimal u16");
        return v;
    }

    // Same write-back mapping TryOpen computes for the GUI (copied from RetargetMode).
    static void MapWriteback(FfWalker w, byte[] rom, HiiEditorForm.AutoCand? cand, BlobDoc doc)
    {
        if (cand is not { SecRomOff: >= 0 }) return;
        doc.SecRomOff = cand.SecRomOff;
        doc.DecOff = cand.DecOff;
        var loc = w.LocateSection(cand.SecRomOff);
        doc.CanRomWrite = loc != null && RomWriter.ReEncodable(rom, loc.Value.Sec);
    }

    // Signed reading of a zero-extended field value when the range is two's complement
    // (min > max unsigned, e.g. 0xFE0C..0x1F4 = -500..+500).
    static string Sgn(long v, int w) => v >= 1L << (w - 1) ? (v - (1L << w)).ToString() : v.ToString();

    static string RangeText(BQ q)
    {
        if (q.GrpSize <= 0 || q.G0 is not long g0) return "(no MinMaxStep group parsed)";
        int w = q.GrpSize * 8;
        bool sgn = w < 64 && q.G1 is long g1 && (ulong)g0 > (ulong)g1;
        string g0s = sgn ? $"{Sgn(g0, w)} (0x{(ulong)g0:X})" : $"{g0} (0x{(ulong)g0:X})";
        string g1s = q.G1 is long g1v ? $"{(sgn ? Sgn(g1v, w) : g1v.ToString())} (0x{(ulong)g1v:X})" : "?";
        string g2s = q.G2 is long g2v ? $"{g2v} (0x{(ulong)g2v:X})" : "?";
        return $"u{w}  min {g0s}  max {g1s}  step {g2s}";
    }

    static string OptListText(BQ q)
    {
        var parts = new List<string>();
        for (int i = 0; i < q.Options.Count && i < 24; i++)
        {
            var o = q.Options[i];
            parts.Add(o.Value is long v ? $"{i}:{HiiEditorForm.Trunc(Clean(o.Text), 18)}={v}" : $"{i}:{HiiEditorForm.Trunc(Clean(o.Text), 18)}");
        }
        if (q.Options.Count > 24) parts.Add($"...+{q.Options.Count - 24} more");
        return q.Options.Count == 0 ? "(no options parsed)" : string.Join("  ", parts);
    }

    static void DumpCaps(BrowserModel m, Regex? filter)
    {
        int nNum = 0, nOne = 0, nStr = 0;
        Console.WriteLine(filter == null
            ? "== every capped question (Numeric/OneOf/String) -- narrow with --filter=<regex> =="
            : $"== questions matching /{filter}/ ==");
        foreach (var q in m.AllQuestions)
        {
            bool keep = q.Kind switch
            {
                BKind.Numeric => true,
                BKind.OneOf => true,
                BKind.String => true,
                _ => false,
            };
            if (!keep) continue;
            string qname = Clean(q.Name);
            if (filter != null && !filter.IsMatch(qname)) continue;
            string form = q.Form != null ? $"form 0x{q.Form.Fid & 0xFFFF:X4} \"{HiiEditorForm.Trunc(Clean(q.Form.Name), 28)}\"" : "(orphan)";
            string vs = q.VsName.Length > 0 ? $"VS {q.VsName} off 0x{q.VarOff:X4}" : $"vsid {q.VsId} off 0x{q.VarOff:X4}";
            switch (q.Kind)
            {
                case BKind.Numeric:
                    nNum++;
                    Console.WriteLine($"   Numeric  \"{qname}\"  Qid 0x{q.Qid:X4}  {form}  {vs}  {RangeText(q)}");
                    break;
                case BKind.OneOf:
                    nOne++;
                    string mms = q.GrpSize > 0 && q.G0 != null ? $"  [{RangeText(q)}]" : "";
                    Console.WriteLine($"   OneOf    \"{qname}\"  Qid 0x{q.Qid:X4}  {form}  {vs}{mms}");
                    Console.WriteLine($"              options: {OptListText(q)}");
                    break;
                case BKind.String:
                    nStr++;
                    Console.WriteLine($"   String   \"{qname}\"  Qid 0x{q.Qid:X4}  {form}  {vs}  strsize {q.StrMin?.ToString() ?? "?"}..{q.StrMax?.ToString() ?? "?"}");
                    break;
            }
        }
        Console.WriteLine($"   totals: {nNum:N0} Numeric, {nOne:N0} OneOf, {nStr:N0} String");
    }

    // Bounds-check + apply one MinMaxStep write; returns false when the check failed (reported).
    static bool ApplyTriple(BlobDoc doc, BQ q, string label, int slot, CapVal cv)
    {
        if (q.Op is not IfrOp op || !op.HasData) { Ck(label, false, "question carries no op"); return false; }
        if (q.GrpSize is not (1 or 2 or 4 or 8) || q.G0 == null)
        { Ck(label, false, "no MinMaxStep group parsed (GrpSize=0) -- caps not locatable"); return false; }
        int gs = q.GrpSize;
        if (!cv.Fits(gs))
        { Ck(label, false, $"value {cv.Text} does not fit the u{gs * 8} MinMaxStep width of this question"); return false; }
        ulong val = cv.Wrap(gs);
        int off = op.DataOff + 12 + slot * gs;
        if (op.DataLen < 12 + 3 * gs || off + gs > doc.Work.Length)
        { Ck(label, false, $"op data too short for slot {slot} (DataLen {op.DataLen}, need {12 + 3 * gs})"); return false; }
        byte[] nb = HexU.Write(gs, val);
        string what = slot == 0 ? "min" : slot == 1 ? "max" : "step";
        ulong cur = HexU.Read(doc.Work, off, gs);
        if (!doc.Apply(off, nb, $"caps: {what} of \"{Clean(q.Name)}\" {cur} -> {val}"))
        { Ck(label, true, $"\"{HiiEditorForm.Trunc(Clean(q.Name), 40)}\" {what} already {val} -- no-op"); return true; }
        Ck(label, true, $"\"{HiiEditorForm.Trunc(Clean(q.Name), 40)}\" (Qid 0x{q.Qid:X4}) {what} {cur} -> {val} @IFR+0x{off:X8}");
        return true;
    }

    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            if (romPath == null)
                throw new Usage("--caps <rom> [--filter=<regex>] [--setrange=<qid>:<min>:<max>[:<step>]] [--setstep=<qid>:<step>] [--setopt=<qid>:<idx>=<value>] [--cmp=<rom>] [--out=dir]");
            var setRanges = new List<SetRange>();
            var setSteps = new List<SetStep>();
            var setOpts = new List<SetOpt>();
            Regex? filter = null;
            string? cmpPath = null;
            string outDir = Path.GetDirectoryName(romPath) ?? ".";
            bool listed = false;
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase))
                    filter = new Regex(a[9..], RegexOptions.IgnoreCase | RegexOptions.Compiled);
                else if (a.StartsWith("--setrange=", StringComparison.OrdinalIgnoreCase))
                {
                    var p = a[11..].Split(':');
                    if (p.Length is < 3 or > 4) throw new Usage($"setrange \"{a[11..]}\" must be qid:min:max[:step]");
                    var sr = new SetRange { Qid = ParseHex16(p[0]), Min = CapVal.Parse(p[1]), Max = CapVal.Parse(p[2]) };
                    if (p.Length == 4) { sr.Step = CapVal.Parse(p[3]); sr.HasStep = true; }
                    setRanges.Add(sr);
                }
                else if (a.StartsWith("--setstep=", StringComparison.OrdinalIgnoreCase))
                {
                    var p = a[10..].Split(':');
                    if (p.Length != 2) throw new Usage($"setstep \"{a[10..]}\" must be qid:step");
                    setSteps.Add(new SetStep { Qid = ParseHex16(p[0]), Step = CapVal.Parse(p[1]) });
                }
                else if (a.StartsWith("--setopt=", StringComparison.OrdinalIgnoreCase))
                {
                    var p = a[9..].Split(':', 2);
                    if (p.Length != 2 || !p[1].Contains('=')) throw new Usage($"setopt \"{a[9..]}\" must be qid:idx=value");
                    var ip = p[1].Split('=', 2);
                    if (!int.TryParse(ip[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) || idx < 0)
                        throw new Usage($"setopt index \"{ip[0]}\" is not a non-negative integer");
                    setOpts.Add(new SetOpt { Qid = ParseHex16(p[0]), Idx = idx, Val = CapVal.Parse(ip[1]) });
                }
                else if (a.StartsWith("--cmp=", StringComparison.OrdinalIgnoreCase)) cmpPath = a[6..];
                else if (a.StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outDir = a[6..];
                else if (string.Equals(a, "--list", StringComparison.OrdinalIgnoreCase)) listed = true;
            }
            byte[] rom = RomContainer.Load(romPath);
            string stem = Path.GetFileName(romPath); // FULL name -- version-suffixed extensions must survive
            Console.WriteLine($"== CapsMode: {stem} ({rom.Length:N0} bytes) ==");

            // ---- bind (the exact GUI pipeline) ----
            var w0 = new FfWalker(rom);
            w0.ScanImage(Array.Empty<int>());
            var r = HiiEditorForm.AutoBind.ScanRom(rom, w0);
            if (r.Ifr == null)
            { Console.Error.WriteLine("no-bind: " + r.NoBind); return 3; }
            Console.WriteLine($"   bind: {r.Desc} ({r.Ifr.Length:N0} B); IFR sec 0x{r.SecRomOff:X8} decOff 0x{r.DecOff:X8}");
            if (r.SecRomOff < 0)
                Console.WriteLine("   NOTE: IFR candidate is not a direct LZMA section (inner-file) - IFR edits cannot be written back to the ROM (same limitation as the GUI)");

            // ---- model (mirror of RetargetMode) ----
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

            if (listed || filter != null) DumpCaps(m, filter);
            if (setRanges.Count == 0 && setSteps.Count == 0 && setOpts.Count == 0)
            {
                if (listed || filter != null) return CkFail == 0 ? 0 : 2;
                throw new Usage("nothing to do -- pass --filter/--setrange/--setstep/--setopt (or --list for every capped question)");
            }

            // ---- docs (mirror RetargetMode) ----
            var ifrDoc = new BlobDoc(r.Ifr, "IFR");
            if (r.SecRomOff >= 0) ifrDoc.DecOff = r.DecOff;
            bool ifrCanRom = false;
            if (r.SecRomOff >= 0)
            {
                var loc = w0.LocateSection(r.SecRomOff);
                ifrCanRom = loc != null && RomWriter.ReEncodable(rom, loc.Value.Sec);
            }
            BlobDoc? setupDoc = null, amitseDoc = null;
            if (r.Setup != null) { setupDoc = new BlobDoc(r.Setup, r.SetupDesc); MapWriteback(w0, rom, r.SetupCand, setupDoc); }
            if (r.Amitse != null) { amitseDoc = new BlobDoc(r.Amitse, r.AmitseDesc); MapWriteback(w0, rom, r.AmitseCand, amitseDoc); }

            // ---- apply setrange / setstep / setopt ----
            foreach (var sr in setRanges)
            {
                var hits = m.AllQuestions.Where(q => (q.Kind == BKind.Numeric || q.Kind == BKind.OneOf) && q.Qid == sr.Qid).ToList();
                if (hits.Count == 0) { Ck($"setrange qid 0x{sr.Qid:X4}", false, "no Numeric/OneOf question with that Qid (--filter/--list to find it)"); continue; }
                foreach (var q in hits)
                {
                    string lbl = $"setrange qid 0x{sr.Qid:X4}";
                    if (sr.Min.Sgn > sr.Max.Sgn) Console.WriteLine($"   warn: \"{HiiEditorForm.Trunc(Clean(q.Name), 40)}\" min {sr.Min.Text} > max {sr.Max.Text} -- applied anyway");
                    ApplyTriple(ifrDoc, q, lbl + " min", 0, sr.Min);
                    ApplyTriple(ifrDoc, q, lbl + " max", 1, sr.Max);
                    if (sr.HasStep) ApplyTriple(ifrDoc, q, lbl + " step", 2, sr.Step);
                }
            }
            foreach (var ss in setSteps)
            {
                var hits = m.AllQuestions.Where(q => (q.Kind == BKind.Numeric || q.Kind == BKind.OneOf) && q.Qid == ss.Qid).ToList();
                if (hits.Count == 0) { Ck($"setstep qid 0x{ss.Qid:X4}", false, "no Numeric/OneOf question with that Qid"); continue; }
                foreach (var q in hits) ApplyTriple(ifrDoc, q, $"setstep qid 0x{ss.Qid:X4}", 2, ss.Step);
            }
            foreach (var so in setOpts)
            {
                var hits = m.AllQuestions.Where(q => q.Kind == BKind.OneOf && q.Qid == so.Qid).ToList();
                if (hits.Count == 0) { Ck($"setopt qid 0x{so.Qid:X4}", false, "no OneOf question with that Qid"); continue; }
                foreach (var q in hits)
                {
                    string lbl = $"setopt qid 0x{so.Qid:X4} [{so.Idx}]";
                    if (so.Idx >= q.Options.Count) { Ck(lbl, false, $"only {q.Options.Count} option(s) parsed"); continue; }
                    var o = q.Options[so.Idx];
                    if (o.ValOff < 0 || o.ValSize <= 0) { Ck(lbl, false, $"option \"{HiiEditorForm.Trunc(Clean(o.Text), 30)}\" has no fixed-size value bytes (tvTag {(o.TvTag is byte t ? $"0x{t:X2}" : "null")}) -- resizing the op would be needed only to ADD options, not to rewrite values"); continue; }
                    if (o.ValSize == 3) { Ck(lbl, false, "3-byte value (tvTag 0x05/0x06) -- not a plain-width write"); continue; }
                    int bits = o.ValSize * 8;
                    if (!so.Val.Fits(o.ValSize)) { Ck(lbl, false, $"value {so.Val.Text} does not fit u{bits}"); continue; }
                    ulong oval = so.Val.Wrap(o.ValSize);
                    long cur = o.Value is long cv ? cv : -1;
                    if (!ifrDoc.Apply(o.ValOff, HexU.Write(o.ValSize, oval), $"caps: option [{so.Idx}] \"{Clean(q.Name)}\" = {cur} -> {oval}"))
                    { Ck(lbl, true, $"option [{so.Idx}] \"{HiiEditorForm.Trunc(Clean(o.Text), 30)}\" already {oval} -- no-op"); continue; }
                    Ck(lbl, true, $"\"{HiiEditorForm.Trunc(Clean(q.Name), 40)}\" option [{so.Idx}] \"{HiiEditorForm.Trunc(Clean(o.Text), 24)}\" = {cur} -> {oval} @IFR+0x{o.ValOff:X8}");
                }
            }

            // ---- rebuild chain (mirror RetargetMode/SaveRom) ----
            byte[] curRom = rom;
            var rebuiltDocs = new List<BlobDoc>();
            if (ifrDoc.Edits.Count > 0)
            {
                if (r.SecRomOff >= 0 && ifrCanRom)
                {
                    var rep = RomWriter.Rebuild(curRom, r.SecRomOff, ifrDoc.Work, r.DecOff, new List<SpliceEvent>());
                    foreach (var wv in rep.Warnings) Console.WriteLine("   warn: " + wv);
                    curRom = rep.Rom;
                    rebuiltDocs.Add(ifrDoc);
                    Console.WriteLine($"   IFR writeback: sec 0x{r.SecRomOff:X8} ({rep.Desc})");
                }
                else Ck("IFR writeback", false, "section not re-encodable (or inner-file candidate) -- IFR edits stay blob-only");
            }
            foreach (var doc in new[] { setupDoc, amitseDoc })
            {
                if (doc == null || doc.Edits.Count == 0) continue;
                if (doc.CanRomWrite && doc.SecRomOff >= 0)
                {
                    var rep = RomWriter.Rebuild(curRom, doc.SecRomOff, doc.Work, doc.DecOff, new List<SpliceEvent>());
                    foreach (var wv in rep.Warnings) Console.WriteLine("   warn: " + wv);
                    curRom = rep.Rom;
                    rebuiltDocs.Add(doc);
                    Console.WriteLine($"   {doc.Desc} writeback: sec 0x{doc.SecRomOff:X8} ({rep.Desc})");
                }
                else Ck($"{doc.Desc} writeback", false, "section not re-encodable (raw / inner-file candidate) -- edits stay blob-only");
            }
            if (rebuiltDocs.Count == 0)
            { Console.Error.WriteLine("no doc had writeable edits -- nothing rebuilt"); return 2; }

            // ---- write + section-level verify (same GroupBy shared-section logic as RetargetMode) ----
            string outPath = Path.Combine(outDir, stem + ".caps.ROM");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(outPath, curRom);
            Console.WriteLine($"   wrote {outPath} ({curRom.Length:N0} bytes); md5 {Convert.ToHexString(MD5.HashData(curRom)).ToLowerInvariant()}");
            Ck("image length preserved", curRom.Length == rom.Length, $"{rom.Length:N0} -> {curRom.Length:N0}");

            var w1 = new FfWalker(curRom);
            w1.ScanImage(Array.Empty<int>());
            foreach (var grp in rebuiltDocs.GroupBy(d => ReferenceEquals(d, ifrDoc) ? r.SecRomOff : d.SecRomOff))
            {
                int secOff = grp.Key;
                var loc0 = w0.LocateSection(secOff);
                var loc1 = w1.LocateSection(secOff);
                if (loc0?.Sec.Decoded == null || loc1 == null || loc1.Value.Sec.Decoded == null)
                { foreach (var doc in grp) Ck($"{doc.Desc} verify", false, $"section 0x{secOff:X8} missing or undecodable in input/output"); continue; }
                byte[] exp = (byte[])loc0.Value.Sec.Decoded.Clone();
                bool oob = false;
                foreach (var doc in grp)
                    foreach (var e in doc.Edits)
                    {
                        int at = doc.DecOff + e.Off;
                        if (at < 0 || at + e.New.Length > exp.Length)
                        { Ck($"{doc.Desc} verify", false, $"edit @0x{e.Off:X8} outside the decoded section"); oob = true; }
                        else Array.Copy(e.New, 0, exp, at, e.New.Length);
                    }
                if (oob) continue;
                bool same = loc1.Value.Sec.Decoded.AsSpan().SequenceEqual(exp);
                foreach (var doc in grp)
                {
                    if (!same)
                    {
                        var act = loc1.Value.Sec.Decoded;
                        int n = Math.Min(act.Length, exp.Length), first = -1, cnt = 0;
                        var ranges = new List<string>();
                        for (int i = 0; i < n; i++)
                        {
                            if (act[i] == exp[i]) continue;
                            if (first < 0) first = i;
                            int j = i; while (j < n && act[j] != exp[j]) j++;
                            cnt += j - i;
                            if (ranges.Count < 8)
                            {
                                int cl = Math.Min(16, j - i);
                                long rel = (long)i - doc.DecOff;
                                ranges.Add($"@0x{i:X8}(doc{(rel < 0 ? "-" : "+")}0x{Math.Abs(rel):X8}) act[{HexU.ToHex(act, i, cl)}] exp[{HexU.ToHex(exp, i, cl)}]");
                            }
                            i = j - 1;
                        }
                        string where = first < 0 ? "length-only" : string.Join("; ", ranges);
                        Ck($"{doc.Desc} verify", false,
                            $"sec 0x{secOff:X8} decodes to something else (len {act.Length:N0} vs {exp.Length:N0}; {cnt} byte(s) differ: {where})");
                    }
                    else
                        Ck($"{doc.Desc} verify", true, $"sec 0x{secOff:X8} decodes to pristine + {doc.Edits.Count} edit(s), byte-for-byte");
                }
            }

            // ---- reload verify: rebind + re-model the OUTPUT; every requested value must be visible ----
            var w2 = new FfWalker(curRom);
            w2.ScanImage(Array.Empty<int>());
            var r2 = HiiEditorForm.AutoBind.ScanRom(curRom, w2);
            if (r2.Ifr == null) { Ck("reload", false, "output ROM no longer binds: " + r2.NoBind); }
            else
            {
                var res2 = new Dictionary<ushort, string>();
                foreach (var p in r2.Strs)
                    if (p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                        foreach (var kv in p.Map) res2.TryAdd(kv.Key, kv.Value);
                foreach (var p in r2.Strs)
                    foreach (var kv in p.Map) res2.TryAdd(kv.Key, kv.Value);
                string Resolve2(ushort id) => id == 0 ? "" : res2.TryGetValue(id, out var s) ? s : $"(str 0x{id:X4})";
                var m2 = BrowserModel.Build(r2.Ifr, r2.Frms, Resolve2);
                foreach (var sr in setRanges)
                {
                    var hits = m2.AllQuestions.Where(q => q.Qid == sr.Qid && (q.Kind == BKind.Numeric || q.Kind == BKind.OneOf)).ToList();
                    if (hits.Count == 0) { Ck($"reload setrange 0x{sr.Qid:X4}", false, "question gone from the reloaded model"); continue; }
                    foreach (var q in hits)
                    {
                        int gsr = q.GrpSize;
                        bool okMin = gsr is 1 or 2 or 4 or 8 && q.G0 is long gm && gm == (long)sr.Min.Wrap(gsr);
                        bool okMax = gsr is 1 or 2 or 4 or 8 && q.G1 is long gx && gx == (long)sr.Max.Wrap(gsr);
                        bool okStep = !sr.HasStep || (gsr is 1 or 2 or 4 or 8 && q.G2 is long gs2 && gs2 == (long)sr.Step.Wrap(gsr));
                        Ck($"reload setrange 0x{sr.Qid:X4}", okMin && okMax && okStep,
                            $"\"{HiiEditorForm.Trunc(Clean(q.Name), 40)}\" now min {q.G0} max {q.G1} step {q.G2}");
                    }
                }
                foreach (var ss in setSteps)
                {
                    var hits = m2.AllQuestions.Where(q => q.Qid == ss.Qid && (q.Kind == BKind.Numeric || q.Kind == BKind.OneOf)).ToList();
                    if (hits.Count == 0) { Ck($"reload setstep 0x{ss.Qid:X4}", false, "question gone from the reloaded model"); continue; }
                    foreach (var q in hits)
                    {
                        int gsw = q.GrpSize;
                        Ck($"reload setstep 0x{ss.Qid:X4}", gsw is 1 or 2 or 4 or 8 && q.G2 is long gv && gv == (long)ss.Step.Wrap(gsw),
                            $"\"{HiiEditorForm.Trunc(Clean(q.Name), 40)}\" now step {q.G2}");
                    }
                }
                foreach (var so in setOpts)
                {
                    var hits = m2.AllQuestions.Where(q => q.Qid == so.Qid && q.Kind == BKind.OneOf).ToList();
                    if (hits.Count == 0) { Ck($"reload setopt 0x{so.Qid:X4}", false, "question gone from the reloaded model"); continue; }
                    foreach (var q in hits)
                    {
                        if (so.Idx >= q.Options.Count) { Ck($"reload setopt 0x{so.Qid:X4}", false, "option gone"); continue; }
                        var o = q.Options[so.Idx];
                        Ck($"reload setopt 0x{so.Qid:X4}", o.ValSize > 0 && o.Value is long ov && ov == (long)so.Val.Wrap(o.ValSize),
                            $"option [{so.Idx}] \"{HiiEditorForm.Trunc(Clean(o.Text), 24)}\" now = {o.Value}");
                    }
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
            Console.WriteLine(CkFail == 0 ? "CAPS PASS" : $"CAPS FAIL ({CkFail} check(s))");
            return CkFail == 0 ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --caps <rom> [--filter=<regex>] [--setrange=<qid>:<min>:<max>[:<step>]] [--setstep=<qid>:<step>] [--setopt=<qid>:<idx>=<value>] [--cmp=<rom>] [--out=dir]  ({u.Message})");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("caps failed: " + ex);
            return 3;
        }
    }
}