// GuiTreeMode.cs — headless probe for the GUI auto-open pipeline (UEFIStudio.exe --guitree <rom>).
//
//   UEFIStudio.exe --guitree <rom>
//
// Runs EXACTLY what feeds the editor's left-pane structure tree: FfWalker walk +
// AutoBind.ScanRom (section candidates -> Setup-GUID pick -> HiiScan parse), plus the
// same canRom (RomWriter.ReEncodable) wiring TryOpen does. Reports what the editor
// would show, or the precise reason it would fall back to the hidden FFS-tree window.
//
// exit 0 = editor binds (tree populated)   3 = no-bind (tree window instead)   1 = error
using System.Text;

namespace BiosEditor;

static class GuiTreeMode
{
    public static int Run(string[] args)
    {
        try
        {
            string romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1]
                : throw new Usage("usage: --guitree <rom>");
            byte[] rom = File.ReadAllBytes(romPath);
            Console.WriteLine($"== GuiTree: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) ==");
            var w = new FfWalker(rom);
            var extra = w.ScanImage(Array.Empty<int>());
            Console.WriteLine($"   walk: vols={w.Vols.Count} extra={extra.Count} files={w.CountFiles()} sections={w.CountSections()} lzmaDecoded={w.CountLzma()}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = HiiEditorForm.AutoBind.ScanRom(rom, w);
            sw.Stop();
            Console.WriteLine($"   bind: candidates={r.CandCount} guidHits={r.GuidHitCount} lzmaBlobsScanned={r.DecBlobCount} ({sw.ElapsedMilliseconds} ms)");
            if (r.Setup != null) Console.WriteLine($"   setupdata: {r.Setup.Length:N0} B ({r.SetupDesc})");
            if (r.Amitse != null) Console.WriteLine($"   amitse:    {r.Amitse.Length:N0} B ({r.AmitseDesc})");
            if (r.Ifr == null)
            {
                Console.WriteLine($"[FAIL] editor tree: NO BIND — {r.NoBind}");
                DeepScan(rom, w);
                Console.WriteLine("GUITREE FAIL (no bind)");
                return 3;
            }
            Console.WriteLine($"   chosen: {r.Desc}");
            Console.WriteLine($"   ifr={r.Ifr.Length:N0} B  strings={r.Strs.Count} pkg(s)  forms={r.Frms.Count} pkg(s)  opCounts=[{string.Join(", ", r.Frms.Take(6).Select(f => f.Ops.Count.ToString()))}{(r.Frms.Count > 6 ? ", ..." : "")}]");
            Console.WriteLine($"   secRomOff={(r.SecRomOff >= 0 ? $"0x{r.SecRomOff:X8}" : "none (raw)")}  decOff=0x{r.DecOff:X}");
            // canRom wiring — mirrors TryOpen so the probe reports the same Save-ROM availability.
            bool canRom = false;
            if (r.SecRomOff >= 0)
            {
                var loc = w.LocateSection(r.SecRomOff);
                canRom = loc != null && RomWriter.ReEncodable(rom, loc.Value.Sec);
            }
            Console.WriteLine($"   rom-save binding: {(canRom ? "yes" : "NO (raw or non-re-encodable section)")}");
            Console.WriteLine("[OK  ] editor tree binds");
            Console.WriteLine("GUITREE PASS");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] {ex.Message}");
            Console.WriteLine("GUITREE FAIL");
            return 1;
        }
    }

    static bool SetupFams(string g) =>
        g.StartsWith("899407D7") || g.StartsWith("FE612B72") || g.StartsWith("B1DA0ADF");

    // No-bind diagnostic: scan EVERY walked section (decoded when available, else the raw
    // ROM slice), every decoded blob's INNER FV (WalkInnerFv — nested files, their own
    // sections decoded), embedded volumes, and the whole raw ROM for FormSet packages.
    // Answers "where is the IFR hiding" (or proves there is no FormSet-rich region at
    // all) without guessing.
    static void DeepScan(byte[] rom, FfWalker w)
    {
        var hits = new List<(int N, string Desc)>();
        var warns = new List<string>();
        void VisitVol(FfVolume v, string ctx, int depth)
        {
            if (v == null || depth > 3) return;
            foreach (var f in v.Files)
            {
                foreach (var s in f.Sections)
                {
                    byte[] data; string src;
                    if (s.Decoded != null && s.Decoded.Length > 0) { data = s.Decoded; src = $"dec[{s.Codec}]"; }
                    else
                    {
                        int start = s.Off + s.DataOffset;
                        int len = (int)s.Size - s.DataOffset;
                        if (len < 0 || start < 0 || start + len > rom.Length) continue;
                        data = new byte[len]; Array.Copy(rom, start, data, 0, len); src = "raw";
                        int slen = (int)s.Size;
                        if (slen >= 0x10000 && s.Warnings.Count > 0)
                            warns.Add($"sec 0x{s.Off:X8} len={slen:N0} type={s.Type:X2} file={f.Desc}: {string.Join("; ", s.Warnings.Take(2))}");
                    }
                    int n = HiiScan.ScanForms(data).Count;
                    int ns = HiiScan.ScanStrings(data).Count;
                    int nu = 0;
                    for (int q = 0; q + 24 <= data.Length; q++)
                        if (data[q + 3] == 0x02 && data[q + 4] == 0x0E)
                        {
                            int l2 = data[q] | data[q + 1] << 8 | data[q + 2] << 16;
                            if (l2 > 4 && q + l2 <= data.Length) nu++;
                        }
                    int li = Array.IndexOf(data, (byte)'L');
                    bool lang = li >= 0 && li + 9 <= data.Length && data[li + 1] == 'a' && data[li + 2] == 'n' && data[li + 3] == 'g' && data[li + 4] == 0;
                    if (n > 0 || ns > 0 || nu > 0)
                        hits.Add((n, $"{ctx}{f.Desc} sec 0x{s.Off:X8} type={s.Type:X2} {src} len={data.Length:N0} forms={n} strings={ns} hdrsUngated={nu} lang={(lang ? "Y" : "n")}"));
                    if (SetupFams(f.Guid) && (s.Decoded != null || (int)s.Size >= 0x1000))
                        Console.WriteLine($"     setupfam: {ctx}{f.Guid[..8]} @{f.Off:X8} size={f.Size:N0} sec 0x{s.Off:X8} type={s.Type:X2} {src} len={data.Length:N0} forms={n} strings={ns}");
                    if (s.Decoded != null && s.Decoded.Length > 0x1000)
                    {
                        var (iv, ivOff) = FfWalker.WalkInnerFv(s.Decoded);
                        if (iv != null)
                            VisitVol(iv, $"{ctx}BLOB@sec0x{s.Off:X8} innerFV+0x{ivOff:X} >> ", depth + 1);
                    }
                }
                if (f.EmbeddedVol != null) VisitVol(f.EmbeddedVol, ctx, depth + 1);
            }
        }
        foreach (var v in w.Vols) VisitVol(v, $"vol 0x{v.Off:X8} ", 0);
        int rn = HiiScan.ScanForms(rom).Count;
        int rs = HiiScan.ScanStrings(rom).Count;
        if (rn > 0 || rs > 0) hits.Add((rn, $"RAW WHOLE ROM forms={rn} strings={rs}"));
        hits.Sort((a, b) => b.N.CompareTo(a.N));
        Console.WriteLine($"   deep-scan: {hits.Count} region(s) with >0 FormSet/string packages:");
        foreach (var h in hits.Take(15)) Console.WriteLine($"     {h.N,5} forms  {h.Desc}");
        if (warns.Count > 0)
        {
            Console.WriteLine($"   big undecoded sections with warnings ({warns.Count}):");
            foreach (var t in warns.Take(10)) Console.WriteLine($"     {t}");
        }
    }
}