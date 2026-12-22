// BrowserMode.cs — headless self-test for the Form Browser model (UEFIStudio.exe --browser).
//
//   UEFIStudio.exe --browser <ifrblob> [--setup=<setupdata.bin>] [--amitse=<amitse.bin>]
//
// Ground truth (staged files, site-verified): 297 forms / 9349 questions
// (Num 5764, OneOf 3087, Ref 351, CheckBox 126, String 21) / 2855 suppressions /
// 84 varStores / 20 menu entries / 7 fingerprint-null questions -> 9342 FP hits.
//
// PASS criteria: tests 1-5 + 7. Test 6 (double-unsuppress round-trip) is a
// REPORTED diagnostic: after M1 the fast-path suppressions re-parse with
// Start'==End', so a second unsuppress-all is a no-op and M2==M1 by design —
// the original End offset is unrecoverable from M1's parse.
using System.Text;

namespace BiosEditor;

sealed class Usage : Exception { public Usage(string m) : base(m) { } }

static class BrowserMode
{
    sealed class Expect
    {
        public string Name = "";
        public int Actual;
        public int? Want;
        public bool Pass => Want is null || Actual == Want;
    }

    public static int Run(string[] args)
    {
        try
        {
            string? blobPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            byte[]? setup = null, amitse = null;
            string setupName = "", amitseName = "";
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--setup=", StringComparison.OrdinalIgnoreCase)) { setup = File.ReadAllBytes(args[i][8..]); setupName = Path.GetFileName(args[i][8..]); }
                else if (args[i].StartsWith("--amitse=", StringComparison.OrdinalIgnoreCase)) { amitse = File.ReadAllBytes(args[i][9..]); amitseName = Path.GetFileName(args[i][9..]); }
            }
            if (blobPath == null) throw new Usage("--browser <ifrblob> [--setup=file] [--amitse=file]");
            var blob = File.ReadAllBytes(blobPath);
            Console.WriteLine($"== BrowserMode: {Path.GetFileName(blobPath)} ({blob.Length:N0} bytes) ==");
            if (setup != null) Console.WriteLine($"   setupdata: {setupName} ({setup.Length:N0} bytes)");
            if (amitse != null) Console.WriteLine($"   AMITSE:    {amitseName} ({amitse.Length:N0} bytes)");
            Console.WriteLine();

            var exps = new List<Expect>();
            void Ck(string name, int actual, int? want) { var e = new Expect { Name = name, Actual = actual, Want = want }; exps.Add(e); Console.WriteLine($"[{(e.Pass ? "OK  " : "FAIL")}] {name,-28} actual={actual,-8} want={(want is null ? "(any)" : want.Value.ToString("N0"))}"); }

            // ---- test 1: parse counts ----
            var strs = HiiScan.ScanStrings(blob);
            var frms = HiiScan.ScanForms(blob);
            var m = BrowserModel.Build(blob, frms, id => $"(str 0x{id:X4})");
            Ck("forms", m.Forms.Count, 297);
            Ck("questions", m.AllQuestions.Count, 9349);
            Ck("Numeric", m.AllQuestions.Count(q => q.Kind == BKind.Numeric), 5764);
            Ck("OneOf", m.AllQuestions.Count(q => q.Kind == BKind.OneOf), 3087);
            Ck("Ref", m.AllQuestions.Count(q => q.Kind == BKind.Ref), 351);
            Ck("CheckBox", m.AllQuestions.Count(q => q.Kind == BKind.CheckBox), 126);
            Ck("String", m.AllQuestions.Count(q => q.Kind == BKind.String), 21);
            Ck("suppressions", m.Supps.Count, 2855);
            Ck("varStores", m.VarStores.Count, 84);
            Console.WriteLine($"      notes: orphans={m.OrphanQuestions} unframedLeft={m.UnframedLeft}");
            foreach (var n in m.Notes.Take(8)) Console.WriteLine($"      note: {n}");

            // ---- test 2: fingerprint ----
            if (setup != null)
            {
                m.FingerprintScan(setup);
                Ck("fp hits", m.FpHit, 9342);
                Ck("fp nulls", m.FpNull, 7);
                Console.WriteLine($"      fp multi-candidate: {m.FpMulti}");
            }

            // ---- test 3: menu ----
            if (amitse != null)
            {
                m.MenuScan(amitse);
                Ck("menu entries", m.Menu.Count, 20);
                foreach (var me in m.Menu.Take(25)) Console.WriteLine($"      menu 0x{me.EntryOff:X8} formId=0x{me.FormId:X4} {HiiEditorForm.Trunc(me.Name, 50)}");
            }

            // ---- test 4: splice sanity ----
            int openStart = m.Supps.Count(s => s.Start < 0), openEnd = m.Supps.Count(s => s.End < 0);
            int splittable = m.Supps.Count(s => s.CanSplice);
            Ck("supp missing start", openStart, 0);
            Ck("supp missing end", openEnd, 0);
            Console.WriteLine($"      splittable (Start!=End): {splittable}/{m.Supps.Count}");

            // ---- test 5: materialize A — unsuppress-all -> M1 ----
            // (toggle BEFORE DeriveSplices: it skips Suppressed supps, and Suppressed defaults true)
            var all = m.Supps.Where(s => s.CanSplice).ToList();
            foreach (var s in all) s.Suppressed = false;
            var ev1 = Splicer.DeriveSplices(m);
            var (m1, warn1) = Splicer.Materialize(blob, ev1);
            Console.WriteLine();
            Console.WriteLine($"== test 5: unsuppress-all ({all.Count} splicable) -> M1 ==");
            Console.WriteLine($"      events={ev1.Count} warnings={warn1.Count} M1={m1.Length:N0} orig={blob.Length:N0}");
            Ck("M1 length == orig", m1.Length, blob.Length);
            foreach (var w in warn1.Take(6)) Console.WriteLine($"      warn: {w}");
            var strs1 = HiiScan.ScanStrings(m1);
            var frms1 = HiiScan.ScanForms(m1);
            var m1Model = BrowserModel.Build(m1, frms1, id => $"(str 0x{id:X4})");
            Ck("M1 reparse forms", m1Model.Forms.Count, 297);
            Ck("M1 reparse questions", m1Model.AllQuestions.Count, 9349);
            Ck("M1 reparse supps", m1Model.Supps.Count, 2855);
            Ck("M1 reparse missing start", m1Model.Supps.Count(s => s.Start < 0), 0);
            Ck("M1 reparse missing end", m1Model.Supps.Count(s => s.End < 0), 0);

            // ---- test 6: materialize B (DIAGNOSTIC, not pass/fail) ----
            var all1 = m1Model.Supps.Where(s => s.CanSplice).ToList();
            foreach (var s in all1) s.Suppressed = false;
            var (m2, warn2) = Splicer.Materialize(m1, Splicer.DeriveSplices(m1Model));
            Console.WriteLine();
            Console.WriteLine("== test 6 (diagnostic): unsuppress again from M1 -> M2 ==");
            Console.WriteLine($"      splittable in M1: {all1.Count} (fast-path supps re-parse Start'==End' -> not splittable, by design)");
            Console.WriteLine($"      warnings={warn2.Count} M2={m2.Length:N0}");
            Console.WriteLine($"      M2 == M1 : {m2.SequenceEqual(m1)}");
            Console.WriteLine($"      M2 == orig: {m2.SequenceEqual(blob)}");
            // per-supp offsets, first 6, both parses (original vs M1)
            for (int i = 0; i < Math.Min(6, m.Supps.Count); i++)
            {
                var s0 = m.Supps[i];
                var s1 = i < m1Model.Supps.Count ? m1Model.Supps[i] : null;
                Console.WriteLine($"      S{i}: orig 0x{s0.Start:X8}..0x{s0.End:X8}   M1 0x{(s1?.Start ?? -1):X8}..0x{(s1?.End ?? -1):X8}");
            }

            // ---- test 7: symmetry — unsuppress subset K, then re-suppress, == orig ----
            // Two-pass: pass 1 = DeriveSplices (K unsuppressed) over the original blob,
            // recording each event's output coordinate. Pass 2 undoes every pass-1 event
            // at its M1 coordinate: insert undone by delete(Prev=inserted bytes), delete
            // undone by insert(Next=deleted bytes). Result must be byte-identical to orig.
            Console.WriteLine();
            Console.WriteLine("== test 7 (PASS criterion): symmetry — K unsuppressed then re-suppressed ==");
            var model7 = BrowserModel.Build(blob, frms, id => $"(str 0x{id:X4})");
            var spl7 = model7.Supps.Where(s => s.CanSplice).ToList();
            var K = spl7.Where((_, i) => i % 7 == 0).Take(100).ToList();
            foreach (var s in K) s.Suppressed = false;
            var ev17 = Splicer.DeriveSplices(model7);
            var (m17, warn17) = Splicer.Materialize(blob, ev17, out var outOffs17);
            var ev2 = new List<SpliceEvent>();
            int undone = 0;
            for (int i = 0; i < ev17.Count; i++)
            {
                if (outOffs17[i] < 0) continue; // pass-1 event skipped; nothing to undo
                var e = ev17[i];
                if (e.Next.Length > 0)
                    ev2.Add(new SpliceEvent { Off = outOffs17[i], Prev = e.Next, Desc = $"undo: delete {Convert.ToHexString(e.Next)} @0x{outOffs17[i]:X8}" });
                else if (e.Prev.Length > 0)
                    ev2.Add(new SpliceEvent { Off = outOffs17[i], Next = e.Prev, Desc = $"undo: insert {Convert.ToHexString(e.Prev)} @0x{outOffs17[i]:X8}" });
                undone++;
            }
            foreach (var s in K) s.Suppressed = true;
            var (mR, warnR) = Splicer.Materialize(m17, ev2);
            Console.WriteLine($"      K={K.Count} pass1={ev17.Count} pass2={ev2.Count} (undone={undone}) warnings={warn17.Count + warnR.Count}");
            Ck("roundtrip == orig", mR.Length == blob.Length && mR.SequenceEqual(blob) ? 1 : 0, 1);
            foreach (var w in warn17.Take(6)) Console.WriteLine($"      warn1: {w}");
            foreach (var w in warnR.Take(6)) Console.WriteLine($"      warn2: {w}");

            bool pass = exps.TrueForAll(e => e.Pass);
            Console.WriteLine();
            Console.WriteLine(pass ? "BROWSER PASS" : "BROWSER FAIL");
            return pass ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --browser <ifrblob> [--setup=file] [--amitse=file]  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex);
            return 3;
        }
    }
}