// RetargetMode.cs -- headless end-to-end for menu/Ref retargets ("change where menus
// actually take me", by form/id).
//
//   UEFIStudio.exe --retarget <rom> [--setmenu=<oldFid>:<newFid>] [--setref=<qid>:<newFid>]
//                          [--list] [--cmp=<rom>] [--out=dir]
//
// Mirrors the GUI pipeline exactly -- AutoBind.ScanRom -> BrowserModel.Build (+Fingerprint
// Scan/MenuScan) -> BlobDoc edits -> the same sequential RomWriter.Rebuild chain
// HiiEditorForm.SaveRom runs -- so retargets are verifiable at byte level:
//   --list    dumps the navigation map (AMITSE menu entries; every Ref question with
//             Qid/target/source form) for choosing selectors.
//   --setmenu rewrites the AMITSE menu u16 at MenuEntry.EntryOff (every entry currently
//             pointing at oldFid) -- the byte the setup menu walks through.
//   --setref  rewrites the IFR RefFid u16 at Op.DataOff+11 for every Ref question with
//             that Qid (RefFid only exists when the op data is >= 13 bytes).
// Selectors are hex, 0x-prefix optional; flags repeat for multiple retargets.
// After the edits, each edited doc is written back into its own section (only when the
// section was re-encodable at bind time -- same gate as the GUI), the output is written
// as <stem>.retarget.ROM, and verification re-walks it: image length preserved + every
// edited section decodes to pristine-decoded-with-edits-applied, byte for byte.
// Exit: 0 pass · 1 --cmp mismatch · 2 failed check or usage · 3 no-bind/IO.
using System.Globalization;
using System.Security.Cryptography;

namespace BiosEditor;

static class RetargetMode
{
    static int CkFail;
    static void Ck(string name, bool pass, string detail)
    {
        if (!pass) CkFail++;
        Console.WriteLine($"[{(pass ? "OK  " : "FAIL")}] {name} -- {detail}");
    }

    static ushort ParseHex16(string s)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        if (!ushort.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            throw new Usage($"\"{s}\" is not a hexadecimal u16");
        return v;
    }

    static (ushort A, ushort B) ParsePair(string s)
    {
        var parts = s.Split(':', 2);
        if (parts.Length != 2) throw new Usage($"pair \"{s}\" must be old:new (hex, 0x-prefix optional)");
        return (ParseHex16(parts[0]), ParseHex16(parts[1]));
    }

    // Same write-back mapping TryOpen computes for the GUI: the candidate's section must
    // exist in the ROM and pass RomWriter.ReEncodable, else the doc's edits stay
    // blob-export-only (raw section / inner-file candidate with no two-level chain).
    static void MapWriteback(FfWalker w, byte[] rom, HiiEditorForm.AutoCand? cand, BlobDoc doc)
    {
        if (cand is not { SecRomOff: >= 0 }) return;
        doc.SecRomOff = cand.SecRomOff;
        doc.DecOff = cand.DecOff;
        var loc = w.LocateSection(cand.SecRomOff);
        doc.CanRomWrite = loc != null && RomWriter.ReEncodable(rom, loc.Value.Sec);
    }

    static void DumpMap(BrowserModel m)
    {
        Console.WriteLine("== menu entries (AMITSE -- --setmenu=<currentFormId>:<newFormId>) ==");
        if (m.Menu.Count == 0) Console.WriteLine("   (none -- MenuScan found no form-id entries in the AMITSE blob)");
        foreach (var me in m.Menu)
            Console.WriteLine($"   AMITSE+0x{me.EntryOff:X8}  formId=0x{me.FormId:X4}  {HiiEditorForm.Trunc(me.Name, 60)}");
        Console.WriteLine("== Ref questions (IFR -- --setref=<qid>:<newFormId>) ==");
        int n = 0;
        foreach (var q in m.AllQuestions)
        {
            if (q.Kind != BKind.Ref) continue;
            n++;
            string tgt = q.Fid is int f ? $"0x{f & 0xFFFF:X4}" : "????";
            string src = q.Form != null ? $"0x{q.Form.Fid:X4} \"{HiiEditorForm.Trunc(q.Form.Name, 30)}\"" : "(orphan)";
            Console.WriteLine($"   Qid 0x{q.Qid:X4}  -> {tgt}  on {src}  \"{HiiEditorForm.Trunc(q.Name, 44)}\"");
        }
        if (n == 0) Console.WriteLine("   (no Ref questions in the model)");
    }

    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            if (romPath == null)
                throw new Usage("--retarget <rom> [--setmenu=old:new] [--setref=qid:new] [--list] [--cmp=<rom>] [--out=dir]");
            var setMenus = new List<(ushort Old, ushort New)>();
            var setRefs = new List<(ushort Qid, ushort New)>();
            string? cmpPath = null;
            string outDir = Path.GetDirectoryName(romPath) ?? ".";
            bool list = false;
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--setmenu=", StringComparison.OrdinalIgnoreCase)) { var (o, n2) = ParsePair(a[10..]); setMenus.Add((o, n2)); }
                else if (a.StartsWith("--setref=", StringComparison.OrdinalIgnoreCase)) { var (o, n2) = ParsePair(a[9..]); setRefs.Add((o, n2)); }
                else if (a.StartsWith("--cmp=", StringComparison.OrdinalIgnoreCase)) cmpPath = a[6..];
                else if (a.StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outDir = a[6..];
                else if (string.Equals(a, "--list", StringComparison.OrdinalIgnoreCase)) list = true;
            }
            byte[] rom = RomContainer.Load(romPath);
            string stem = Path.GetFileName(romPath); // FULL name -- version-suffixed extensions must survive
            Console.WriteLine($"== RetargetMode: {stem} ({rom.Length:N0} bytes) ==");

            // ---- bind (the exact GUI pipeline) ----
            var w0 = new FfWalker(rom);
            w0.ScanImage(Array.Empty<int>());
            var r = HiiEditorForm.AutoBind.ScanRom(rom, w0);
            if (r.Ifr == null)
            { Console.Error.WriteLine("no-bind: " + r.NoBind); return 3; }
            Console.WriteLine($"   bind: {r.Desc} ({r.Ifr.Length:N0} B); IFR sec 0x{r.SecRomOff:X8} decOff 0x{r.DecOff:X8}");
            if (r.SecRomOff < 0)
                Console.WriteLine("   NOTE: IFR candidate is not a direct LZMA section (inner-file) - IFR edits cannot be written back to the ROM (same limitation as the GUI)");
            Console.WriteLine($"   companions: setupdata {(r.Setup != null ? $"{r.Setup.Length:N0} B ({r.SetupDesc})" : "NONE")} | AMITSE {(r.Amitse != null ? $"{r.Amitse.Length:N0} B ({r.AmitseDesc})" : "NONE")}");

            // ---- model (mirror of BrowserBuildModel: resolver, forms, fingerprint, menu) ----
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
            Console.WriteLine($"   model: {m.Forms.Count} forms / {m.AllQuestions.Count} questions / {m.Menu.Count} menu entries");

            if (list) DumpMap(m);
            if (setMenus.Count == 0 && setRefs.Count == 0)
            {
                if (list) return CkFail == 0 ? 0 : 2;
                throw new Usage("nothing to do -- pass --setmenu/--setref (or --list to see the navigation map)");
            }

            // ---- docs (mirror ctor/LoadNew + BindCompanionMaps) ----
            var ifrDoc = new BlobDoc(r.Ifr, "IFR");
            // The IFR Data is a carve that Rebuild places at r.DecOff inside the decoded
            // section (the GUI's _decOff) -- mirror that onto the doc so the verify
            // expected-construction (doc.DecOff + edit offset) lands at the right spot.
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
            if (setupDoc != null) Console.WriteLine($"   setupdata writeback: sec 0x{setupDoc.SecRomOff:X8} decOff 0x{setupDoc.DecOff:X8} canRom={setupDoc.CanRomWrite}");
            if (amitseDoc != null) Console.WriteLine($"   AMITSE writeback: sec 0x{amitseDoc.SecRomOff:X8} decOff 0x{amitseDoc.DecOff:X8} canRom={amitseDoc.CanRomWrite}");

            // ---- apply retargets ----
            foreach (var (o, n) in setMenus)
            {
                string label = $"setmenu 0x{o:X4}->0x{n:X4}";
                if (amitseDoc == null) { Ck(label, false, "no AMITSE blob bound -- menu retarget unavailable"); continue; }
                var hits = m.Menu.Where(x => x.FormId == o).ToList();
                if (hits.Count == 0) { Ck(label, false, "no menu entry currently points at that form id (--list to see entries)"); continue; }
                var tgt = m.Forms.FirstOrDefault(x => x.Fid == n);
                foreach (var me in hits)
                {
                    if (me.EntryOff < 0 || me.EntryOff + 2 > amitseDoc.Work.Length)
                    { Ck($"{label} @AMITSE+0x{me.EntryOff:X8}", false, "entry offset outside the AMITSE blob"); continue; }
                    if (!amitseDoc.Apply(me.EntryOff, HexU.Write(2, n), $"retarget: menu \"{me.Name}\" 0x{o:X4} -> 0x{n:X4}"))
                    { Ck($"{label} @AMITSE+0x{me.EntryOff:X8}", true, $"menu \"{HiiEditorForm.Trunc(me.Name, 40)}\" already points at 0x{n:X4} -- no-op"); continue; }
                    Ck($"{label} @AMITSE+0x{me.EntryOff:X8}", true,
                        $"menu \"{HiiEditorForm.Trunc(me.Name, 40)}\" -> 0x{n:X4}" +
                        (tgt != null ? $" \"{HiiEditorForm.Trunc(tgt.Name, 40)}\"" : " (no such form in IFR -- retargeted anyway)"));
                }
            }
            foreach (var (qid, n) in setRefs)
            {
                string label = $"setref qid 0x{qid:X4}->0x{n:X4}";
                var hits = m.AllQuestions.Where(q => q.Kind == BKind.Ref && q.Qid == qid).ToList();
                if (hits.Count == 0) { Ck(label, false, "no Ref question with that Qid (--list to see refs)"); continue; }
                var tgt = m.Forms.FirstOrDefault(x => x.Fid == n);
                foreach (var q in hits)
                {
                    if (q.Op is not IfrOp op || !op.HasData || op.DataLen < 13 || op.DataOff + 13 > ifrDoc.Work.Length)
                    { Ck($"{label} Q 0x{qid:X4}", false, "Ref op carries no RefFid field (short entry)"); continue; }
                    int off = op.DataOff + 11;
                    ushort cur = q.Fid is int f ? (ushort)f : (ushort)HexU.Read(ifrDoc.Work, off, 2);
                    if (!ifrDoc.Apply(off, HexU.Write(2, n), $"retarget: ref \"{q.Name}\" 0x{cur:X4} -> 0x{n:X4}"))
                    { Ck($"{label} Q 0x{qid:X4}", true, $"\"{HiiEditorForm.Trunc(q.Name, 40)}\" already points at 0x{n:X4} -- no-op"); continue; }
                    Ck($"{label} Q 0x{qid:X4}", true,
                        $"\"{HiiEditorForm.Trunc(q.Name, 40)}\" (on {(q.Form != null ? $"0x{q.Form.Fid:X4}" : "orphan")}) 0x{cur:X4} -> 0x{n:X4}" +
                        (tgt != null ? $" \"{HiiEditorForm.Trunc(tgt.Name, 40)}\"" : " (no such form in IFR -- retargeted anyway)"));
                }
            }

            // ---- rebuild chain (mirror SaveRom: edited docs only, sequential Rebuilds) ----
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

            // ---- write + verify ----
            string outPath = Path.Combine(outDir, stem + ".retarget.ROM");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(outPath, curRom);
            Console.WriteLine($"   wrote {outPath} ({curRom.Length:N0} bytes); md5 {Convert.ToHexString(MD5.HashData(curRom)).ToLowerInvariant()}");
            Ck("image length preserved", curRom.Length == rom.Length, $"{rom.Length:N0} -> {curRom.Length:N0}");

            // Re-walk the output: every rebuilt section must decode to pristine-decoded
            // with the edits applied (ImageSwapMode's verification pattern). NB: several
            // docs can be CARVES OF THE SAME SECTION (Z890-era Intel boards bind IFR and
            // AMITSE inside one LZMA blob), so the expected buffer must apply the edits of
            // EVERY doc sharing the section -- act carries all of them, and a per-doc exp
            // would "fail" exactly at the sibling docs' edit sites.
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
                        // First-diff census: is the delta at the edit site (bad offset) or spread
                        // through the blob (rebuild fidelity)?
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
                                long rel = (long)i - doc.DecOff;   // signed: a sibling doc's edit can sit "before" this doc's carve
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

            // ---- optional byte-diff vs a reference ROM (repro-style, report only) ----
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
            Console.WriteLine(CkFail == 0 ? "RETARGET PASS" : $"RETARGET FAIL ({CkFail} check(s))");
            return CkFail == 0 ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --retarget <rom> [--setmenu=old:new] [--setref=qid:new] [--list] [--cmp=<rom>] [--out=dir]  ({u.Message})");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("retarget failed: " + ex);
            return 3;
        }
    }
}