// OcReportMode.cs — comprehensive, human-readable dump of EVERY HII setup question.
//
//   UEFIStudio.exe --ocreport <rom> [--out=dir] [--txt] [--html] [--filter=<regex>]
//
// Read-only. Writes <stem>.ocreport.txt and/or <stem>.ocreport.html next to the ROM
// (or in --out=dir); never writes a ROM. With neither --txt nor --html, writes both.
//
// Goal: show EVERYTHING the firmware's setup forms carry — every rail, every limit,
// every option, default, variable location and suppression condition — in a form a
// human can read and search even without knowing what a given value means. It does
// NOT hide, filter or interpret away anything: unknown fields are shown raw.
//
// Universal by construction: it only walks the BrowserModel (the same board-agnostic
// pipeline the GUI and --caps use). There is no chipset-, vendor- or board-specific
// logic here. The "category" tag is a best-effort label from generic name keywords
// shared across vendors (Voltage/Offset/Ratio/Load-Line/Current/Temperature/...),
// clearly a hint, never authoritative.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BiosEditor;

static class OcReportMode
{
    // ---- AMI prompt/help display tags + ANSI escapes (same cleaner as CapsMode/DramVoltMode).
    static readonly Regex PromptTags = new(@"\{[A-Za-z0-9]+#", RegexOptions.Compiled);
    static readonly Regex AnsiCsi = new(@"\x1b\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
    static string Clean(string? s) =>
        AnsiCsi.Replace(PromptTags.Replace(s ?? "", ""), "").Replace("\x1b", "").Trim();

    // Signed reading of a zero-extended field value when the range is two's complement
    // (min > max unsigned — e.g. 0xFE0C..0x1F4 = -500..+500). Width in bits.
    static string Sgn(long v, int w) =>
        (w < 64 && v >= 1L << (w - 1)) ? (v - (1L << w)).ToString(CultureInfo.InvariantCulture)
                                       : v.ToString(CultureInfo.InvariantCulture);

    public static int Run(string[] args)
    {
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            if (romPath == null)
                throw new Usage("--ocreport <rom> [--out=dir] [--txt] [--html] [--filter=<regex>]");
            string outDir = Path.GetDirectoryName(romPath) ?? ".";
            Regex? filter = null;
            bool wantTxt = false, wantHtml = false;
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outDir = a[6..];
                else if (a.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase))
                    filter = new Regex(a[9..], RegexOptions.IgnoreCase | RegexOptions.Compiled);
                else if (string.Equals(a, "--txt", StringComparison.OrdinalIgnoreCase)) wantTxt = true;
                else if (string.Equals(a, "--html", StringComparison.OrdinalIgnoreCase)) wantHtml = true;
            }
            if (!wantTxt && !wantHtml) { wantTxt = true; wantHtml = true; } // default: both

            byte[] rom = RomContainer.Load(romPath);
            string stem = Path.GetFileName(romPath);
            Console.WriteLine($"== OcReportMode: {stem} ({rom.Length:N0} bytes) ==");

            // ---- bind (the exact GUI/CapsMode pipeline) ----
            var w0 = new FfWalker(rom);
            w0.ScanImage(Array.Empty<int>());
            var r = HiiEditorForm.AutoBind.ScanRom(rom, w0);
            if (r.Ifr == null) { Console.Error.WriteLine("no-bind: " + r.NoBind); return 3; }
            byte[] ifr = r.Ifr;
            Console.WriteLine($"   bind: {r.Desc} ({ifr.Length:N0} B IFR)");

            // ---- resolve strings (en-US first, then any language as fallback) ----
            var res = new Dictionary<ushort, string>();
            foreach (var p in r.Strs)
                if (p.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                    foreach (var kv in p.Map) res.TryAdd(kv.Key, kv.Value);
            foreach (var p in r.Strs)
                foreach (var kv in p.Map) res.TryAdd(kv.Key, kv.Value);
            string Resolve(ushort id) => id == 0 ? "" : res.TryGetValue(id, out var s) ? s : $"(str 0x{id:X4})";

            // ---- model + fingerprint (current/failsafe/optimal) + menu ----
            var m = BrowserModel.Build(ifr, r.Frms, Resolve);
            if (r.Setup != null) m.FingerprintScan(r.Setup);
            if (r.Amitse != null) m.MenuScan(r.Amitse);
            var swIdx = SuppWhyIndex.Build(r.Frms);
            Console.WriteLine($"   model: {m.Forms.Count:N0} forms / {m.AllQuestions.Count:N0} questions / "
                            + $"{m.VarStores.Count:N0} var stores / {m.Supps.Count:N0} suppressions"
                            + (r.Setup != null ? $"; fingerprint {m.FpHit:N0} hit / {m.FpNull:N0} miss" : "; no setupdata"));

            // ---- build the flat record list (every question, every field) ----
            var recs = BuildRecords(m, ifr, swIdx, Resolve, filter, out var formOrder);
            Console.WriteLine($"   report: {recs.Count:N0} question(s){(filter != null ? " after --filter" : "")}");

            Directory.CreateDirectory(outDir);
            string md5 = Convert.ToHexString(MD5.HashData(rom)).ToLowerInvariant();
            int written = 0;
            if (wantTxt)
            {
                string path = Path.Combine(outDir, stem + ".ocreport.txt");
                File.WriteAllText(path, RenderText(stem, rom.Length, md5, r, m, recs, formOrder, filter), new UTF8Encoding(false));
                Console.WriteLine($"   wrote {path} ({new FileInfo(path).Length:N0} bytes)");
                written++;
            }
            if (wantHtml)
            {
                string path = Path.Combine(outDir, stem + ".ocreport.html");
                File.WriteAllText(path, RenderHtml(stem, rom.Length, md5, r, m, recs, formOrder, filter), new UTF8Encoding(false));
                Console.WriteLine($"   wrote {path} ({new FileInfo(path).Length:N0} bytes)");
                written++;
            }
            Console.WriteLine(written > 0 ? "OCREPORT DONE" : "OCREPORT: nothing written");
            return 0;
        }
        catch (Usage u) { Console.Error.WriteLine("usage: UEFIStudio " + u.Message); return 1; }
        catch (Exception ex) { Console.Error.WriteLine("error: " + ex); return 3; }
    }

    // ------------------------------------------------------------------ records

    sealed class Rec
    {
        public string Form = "", FormHex = "";
        public int FormId;
        public string Domain = "";
        public string Name = "", Help = "";
        public string Kind = "";
        public ushort Qid;
        public string VarStore = "";
        public ushort VarOff;
        public int WidthBits;            // GrpSize*8, or 0
        public string Category = "";
        public string Range = "";        // min/max/step, human
        public string Default = "";      // IFR default (0x5B), mapped to option text where possible
        public string Failsafe = "", Optimal = "", Access = "";  // from setupdata fingerprint
        public readonly List<string> Options = new();            // "idx: text = value"
        public readonly List<string> HiddenWhen = new();         // readable suppression conditions
        public string Raw = "";          // extra raw facts (string sizes, ref target, flags)
    }

    // category: best-effort generic label from name keywords (vendor-neutral).
    static string Categorize(string name)
    {
        string n = name.ToLowerInvariant();
        bool Has(params string[] k) { foreach (var s in k) if (n.Contains(s)) return true; return false; }
        if (Has("load-line", "load line", "loadline", "llc")) return "Load-line";
        if (Has("offset") && Has("volt", "vid", "vcore", "vccsa", "vccio", "vdd", "vnn", "vtt", "pll")) return "Voltage offset";
        if (Has("voltage", "vcore", "vccsa", "vccio", "vccin", "vdd", "vddq", "vddq", "vpp", "vtt", "vnn", "svid", "vid ", "dlvr")) return "Voltage";
        if (Has("offset")) return "Offset";
        if (Has("ratio", "multiplier", "core clock")) return "Ratio / multiplier";
        if (Has("frequency", "clock", "bclk", "mhz", "gear", "dram speed", "memory speed")) return "Frequency / clock";
        if (Has("current", "ampere", " amp ", " tdc", "iccmax", "icc max", "limit (a)")) return "Current limit";
        if (Has("power limit", " pl1", " pl2", " pl3", " pl4", "watt", " tdp", "psys", "package power")) return "Power limit";
        if (Has("temperature", "thermal", "tjmax", "tcc ", " tj ", "prochot")) return "Temperature / thermal";
        if (Has("timing", "trcd", "trfc", "tras", "cas latency", "trefi", "command rate", "trp ", "twr ")) return "Memory timing";
        if (Has("spread spectrum", "ssc")) return "Spread spectrum";
        if (Has("enable", "disable", "support", "mode", "lock", "control")) return "Toggle / mode";
        return "";
    }

    // Top-level subsystem domains, in tab order. "Overclocking & Voltage" leads because it is
    // what this tool is for; "Other" is the catch-all and always last.
    static readonly string[] DomainOrder =
    {
        "Overclocking & Voltage", "CPU", "Memory", "Graphics", "PCIe", "Storage",
        "USB & Thunderbolt", "Network", "Audio", "Thermal & Fan", "Power & ACPI",
        "Security", "Management Engine", "Boot", "Chipset / Platform", "Debug", "Other",
    };

    // Assign a setting to one subsystem. First match wins, so the order of the blocks below is
    // the priority. Vendor-neutral: it reads the prompt + help + owning-form name, with the
    // variable store as a fallback hint. A best-effort bucket, never authoritative.
    static string Domain(string name, string help, string formName, string varStore)
    {
        string t = (name + " \u0001 " + formName + " \u0001 " + help).ToLowerInvariant();
        string vs = varStore.ToLowerInvariant();
        bool H(params string[] k) { foreach (var s in k) if (t.Contains(s)) return true; return false; }

        // 0. Wireless / connectivity / RF — BEFORE overclocking on purpose: Wi-Fi SAR fields say
        // "Tx Power Limit" and band fields carry "MHz", which otherwise collide with the OC
        // power-limit / frequency keywords. The owning form name ("Connectivity Configuration")
        // is part of the matched text, so a whole Wi-Fi/BT form routes here as one unit.
        if (H("connectiv", "wi-fi", "wifi", " wlan", "wlan ", "wireless", "bluetooth", " bt ",
              "cnvi", "antenna", " sar ", "sar ", "regulatory", "country identifier", "11ax",
              "11ac", "tx power", " rf ", "radio", "zigbee", "wwan", " wan ", "ism band"))
            return "Network";

        // 1. Overclocking & voltage (wins over everything, incl. its own CPU/memory context).
        if (H("voltage", "vcore", "vccsa", "vccio", "vccin", "vddq", "vddg", "vdd2", "vpp", "vtt",
              "vnnaon", "vnn ", "svid", "dlvr", "load-line", "load line", "loadline", "llc",
              "overclock", "v/f", "vf offset", "vf point", "bclk", " ratio", "multiplier",
              "uncore", "ring down", "cep ", "spread spectrum", " pll", "avx ", "avx2", "avx512",
              "power limit", " pl1", " pl2", " pl3", " pl4", "iccmax", "icc max", " tdc", " tdp",
              "turbo ratio", "thermal velocity", "tvb", "undervolt", "vmin", "vmax", "ia ac", "ia dc",
              "adaptive voltage", "override voltage", "offset voltage", "core ratio", "cache ratio"))
            return "Overclocking & Voltage";

        // 2. Memory (DRAM, timings, training) — before CPU so "memory controller" doesn't fall to CPU.
        if (H("dram", "dimm", " xmp", "expo", "memory timing", "timing config", "trcd", "trfc",
              "tras", "trp ", "tcl ", "cas latency", "command rate", "gear ", "memory frequency",
              "memory speed", "mrc ", "rank ", "odt", "refresh interval", "trefi", "two dimm",
              "memory controller", "mem ss", "memss", "sagv", "round trip", "memory overclock"))
            return "Memory";

        // 3. CPU (features/cores, non-OC).
        if (H("hyper-threading", "hyper threading", "smt ", "c-state", "c state", "c1e", "speedstep",
              "speed shift", "eist", "virtualiz", "vt-d", "vt-x", "vmx", " cache", "prefetch",
              "p-core", "e-core", "efficient-core", "performance-core", "active cores", "core count",
              "package c", "cpu feature", "cpuid", "microcode", "x2apic", "processor", "hwp",
              "turbo boost", "sgx", "tme", "txt", "monitor mwait", "intel speed", "cpu ratio"))
            return "CPU";

        // 4. Graphics / iGPU.
        if (H("graphics", "igpu", "igd", "igfx", "onboard vga", "primary display", "primary video",
              "dvmt", "aperture", "display port", "internal graphics", "gpu ", "igd "))
            return "Graphics";

        // 5. PCIe / PCI.
        if (H("pcie", "pci-e", "pci express", " pci ", "bifurcat", " lane", "aspm", " slot ",
              "link speed", "gen3", "gen4", "gen5", "re-size bar", "resizable bar", "above 4g", "sr-iov"))
            return "PCIe";

        // 6. Storage.
        if (H("sata", "nvme", "ahci", " raid", " rst ", "rapid storage", "m.2", " m2 ", " ssd",
              "hard disk", " hdd", "optane", " vmd", "hot plug", "storage"))
            return "Storage";

        // 7. USB / Thunderbolt.
        if (H(" usb", "xhci", "ehci", "type-c", "type c", "thunderbolt", " tbt", "usb4"))
            return "USB & Thunderbolt";

        // 8. Network.
        if (H(" lan", "ethernet", "wifi", "wi-fi", "wlan", "wireless", " pxe", "network stack",
              " nic", "bluetooth", "realtek", "intel i2", "killer "))
            return "Network";

        // 9. Audio.
        if (H(" audio", "hd audio", "azalia", " codec", "sound"))
            return "Audio";

        // 10. Thermal & fan.
        if (H(" fan", "q-fan", "qfan", "cooling", "temperature", "thermal", "pwm", "tjmax", "tcc ",
              "prochot", "fan curve", "fan speed"))
            return "Thermal & Fan";

        // 11. Power & ACPI.
        if (H("power management", " acpi", " s3 ", " s4 ", " s5 ", "suspend", "wake on", "wake up",
              "erp ", "deep sleep", "resume", "standby", "power loss", "power-on", "power on",
              "restore on ac", "energy", "low power", "modern standby"))
            return "Power & ACPI";

        // 12. Security.
        if (H(" tpm", "trusted platform", "secure boot", "password", "bios lock", "boot guard",
              " ptt", "flash protection", "rollback", "smm ", "chassis intrusion", "security"))
            return "Security";

        // 13. Management engine.
        if (H("management engine", " me ", "intel me", " amt", " csme", "serial redirect",
              " ipmi", " bmc", "me fw", "firmware update"))
            return "Management Engine";

        // 14. Boot.
        if (H(" boot", " csm", "compatibility support", "legacy", "fast boot", "option rom",
              "boot order", "boot option", "logo", "setup prompt", "post "))
            return "Boot";

        // 15. Debug.
        if (H("debug", " trace", "test mode", "reserved", "scratch", "diagnostic"))
            return "Debug";

        // Fallback by variable store, so platform/chipset stores land somewhere sensible.
        if (vs.Contains("cpusetup")) return "CPU";
        if (vs.Contains("sasetup")) return "Chipset / Platform";
        if (vs.Contains("pchsetup")) return "Chipset / Platform";
        if (vs.Contains("mesetup")) return "Management Engine";
        if (vs.Contains("sisetup")) return "Chipset / Platform";
        if (vs.Length > 0 && (vs.Contains("pch") || vs.Contains("chipset") || vs.Contains("platform")))
            return "Chipset / Platform";

        return "Other";
    }

    static List<Rec> BuildRecords(BrowserModel m, byte[] ifr, SuppWhyIndex swIdx,
        Func<ushort, string> resolve, Regex? filter, out List<(int Fid, string Name)> formOrder)
    {
        formOrder = new List<(int, string)>();
        var recs = new List<Rec>();

        // Forms in model order; orphan questions (no form) collected under a synthetic group.
        var groups = new List<(BForm? Form, IEnumerable<BQ> Qs)>();
        foreach (var f in m.Forms) groups.Add((f, f.Questions));
        var orphans = m.AllQuestions.Where(q => q.Form == null).ToList();
        if (orphans.Count > 0) groups.Add((null, orphans));

        foreach (var (f, qs) in groups)
        {
            string formName = f != null ? Clean(f.Name) : "(orphan questions — no owning form)";
            int fid = f?.Fid ?? -1;
            bool anyInForm = false;

            foreach (var q in qs)
            {
                string name = Clean(q.Name);
                if (filter != null && !(filter.IsMatch(name) || filter.IsMatch(Clean(q.Help)) || filter.IsMatch(formName)))
                    continue;

                var rec = new Rec
                {
                    Form = formName,
                    FormHex = fid >= 0 ? $"0x{fid & 0xFFFF:X4}" : "-",
                    FormId = fid,
                    Name = name.Length > 0 ? name : "(no prompt)",
                    Help = Clean(q.Help),
                    Kind = q.KindName,
                    Qid = q.Qid,
                    VarStore = q.VsName.Length > 0 ? q.VsName : (q.VsId != 0 ? $"vsid {q.VsId}" : ""),
                    VarOff = q.VarOff,
                    WidthBits = q.GrpSize > 0 ? q.GrpSize * 8 : 0,
                    Category = Categorize(name),
                    Domain = Domain(name, Clean(q.Help), formName, q.VsName),
                };

                // range (min/max/step), signed-aware
                if (q.GrpSize > 0 && q.G0 is long g0)
                {
                    int w = q.GrpSize * 8;
                    bool sgn = w < 64 && q.G1 is long g1u && (ulong)g0 > (ulong)g1u;
                    string g0s = sgn ? Sgn(g0, w) : g0.ToString(CultureInfo.InvariantCulture);
                    string g1s = q.G1 is long g1 ? (sgn ? Sgn(g1, w) : g1.ToString(CultureInfo.InvariantCulture)) : "?";
                    string g2s = q.G2 is long g2 ? g2.ToString(CultureInfo.InvariantCulture) : "?";
                    rec.Range = $"min {g0s} … max {g1s} (step {g2s})" + (sgn ? "  [signed]" : "");
                }

                // IFR default (0x5B), mapped to option text for OneOf
                if (q.DefaultVal is long dv)
                {
                    string mapped = q.Kind == BKind.OneOf ? OptName(q, dv) : "";
                    rec.Default = mapped.Length > 0 ? $"{dv} ({mapped})" : dv.ToString(CultureInfo.InvariantCulture);
                }
                else if (q.DefaultId is ushort did && did != 0)
                    rec.Default = $"str 0x{did:X4}";

                // setupdata fingerprint (failsafe / optimal / access)
                if (q.FpMatch >= 0)
                {
                    rec.Failsafe = q.Kind == BKind.OneOf ? $"{q.Failsafe} ({OptName(q, q.Failsafe)})" : q.Failsafe.ToString();
                    rec.Optimal = q.Kind == BKind.OneOf ? $"{q.Optimal} ({OptName(q, q.Optimal)})" : q.Optimal.ToString();
                    rec.Access = AccessName(q.Access);
                }

                // options
                for (int i = 0; i < q.Options.Count; i++)
                {
                    var o = q.Options[i];
                    string t = Clean(o.Text);
                    rec.Options.Add(o.Value is long v ? $"{i}: {t} = {v}" : $"{i}: {t}");
                }

                // suppression conditions (why hidden)
                foreach (var s in q.Supps)
                {
                    if (s.Ops == null || s.OpIdx < 0) continue;
                    var sr = SuppWhy.Describe(ifr, s.Ops!, s.OpIdx, swIdx, resolve, s.PkgOff);
                    string txt = SuppWhy.Text(sr);
                    if (!string.IsNullOrWhiteSpace(txt)) rec.HiddenWhen.Add(txt);
                }

                // extra raw facts
                var raw = new List<string>();
                if (q.Kind == BKind.String)
                    raw.Add($"string length {q.StrMin?.ToString() ?? "?"}..{q.StrMax?.ToString() ?? "?"}");
                if (q.Kind == BKind.Ref && q.Fid is int tfid)
                    raw.Add($"jumps to form 0x{tfid & 0xFFFF:X4}");
                if (q.QFlags is byte qf) raw.Add($"qflags 0x{qf:X2}");
                if (q.Flags is byte fl) raw.Add($"flags 0x{fl:X2}");
                rec.Raw = string.Join("; ", raw);

                recs.Add(rec);
                anyInForm = true;
            }
            if (anyInForm) formOrder.Add((fid, formName));
        }
        return recs;
    }

    static string OptName(BQ q, long val)
    {
        foreach (var o in q.Options) if (o.Value is long v && v == val) return Clean(o.Text);
        return "";
    }

    static string AccessName(int a) => a switch
    {
        0 => "USER",
        1 => "user (1)",
        2 => "ADMIN/supervisor",
        _ => $"level {a}",
    };

    // ------------------------------------------------------------------ text

    static string RenderText(string stem, int romLen, string md5, HiiEditorForm.AutoBind.BindResult r,
        BrowserModel m, List<Rec> recs, List<(int Fid, string Name)> formOrder, Regex? filter)
    {
        var sb = new StringBuilder();
        sb.AppendLine("UEFI Studio — comprehensive setup report");
        sb.AppendLine(new string('=', 64));
        sb.AppendLine($"ROM            : {stem} ({romLen:N0} bytes)");
        sb.AppendLine($"MD5            : {md5}");
        sb.AppendLine($"Generated      : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Forms          : {m.Forms.Count:N0}");
        sb.AppendLine($"Questions      : {m.AllQuestions.Count:N0} (reported: {recs.Count:N0}{(filter != null ? ", filtered" : "")})");
        sb.AppendLine($"Variable stores: {m.VarStores.Count:N0}");
        sb.AppendLine($"Setupdata      : {(r.Setup != null ? $"yes — failsafe/optimal/access shown ({m.FpHit:N0} matched)" : "no — defaults from IFR only")}");
        sb.AppendLine();
        sb.AppendLine("NOTE: every setting the firmware's forms define is listed, including ones");
        sb.AppendLine("the menus hide. A value you don't recognise is shown raw on purpose.");
        sb.AppendLine("'Hidden when' is the firmware's own condition for not showing the item.");
        sb.AppendLine();

        // variable store table
        sb.AppendLine("VARIABLE STORES");
        sb.AppendLine(new string('-', 64));
        foreach (var vs in m.VarStores)
            sb.AppendLine($"  id {vs.Id,-6} size {vs.Size,-6} {vs.Name}");
        sb.AppendLine();

        // category summary (counts per subsystem)
        sb.AppendLine("CATEGORIES");
        sb.AppendLine(new string('-', 64));
        foreach (var dn in DomainOrder)
        {
            int c = recs.Count(x => x.Domain == dn);
            if (c > 0) sb.AppendLine($"  {dn,-24} {c,6:N0}");
        }
        sb.AppendLine();

        // grouped: subsystem -> form -> question
        foreach (var dn in DomainOrder)
        {
            var dgroup = recs.Where(x => x.Domain == dn).ToList();
            if (dgroup.Count == 0) continue;
            sb.AppendLine();
            sb.AppendLine(new string('#', 64));
            sb.AppendLine($"##  {dn}  —  {dgroup.Count:N0} setting(s)");
            sb.AppendLine(new string('#', 64));
            foreach (var g in dgroup.GroupBy(x => (x.FormId, x.Form)))
            {
                sb.AppendLine();
                sb.AppendLine(new string('=', 64));
                sb.AppendLine($"FORM {(g.Key.FormId >= 0 ? $"0x{g.Key.FormId & 0xFFFF:X4}" : "-")}  {g.Key.Form}   ({g.Count()} setting(s))");
                sb.AppendLine(new string('=', 64));
                foreach (var rec in g)
                {
                    sb.AppendLine();
                    sb.AppendLine($"  {rec.Name}");
                    sb.Append($"    type {rec.Kind}  qid 0x{rec.Qid:X4}");
                    if (rec.WidthBits > 0) sb.Append($"  width u{rec.WidthBits}");
                    if (rec.Category.Length > 0) sb.Append($"  [{rec.Category}]");
                    sb.AppendLine();
                    if (rec.VarStore.Length > 0)
                        sb.AppendLine($"    stored in {rec.VarStore} @ offset 0x{rec.VarOff:X4}");
                    if (rec.Help.Length > 0) sb.AppendLine($"    help: {rec.Help}");
                    if (rec.Range.Length > 0) sb.AppendLine($"    range: {rec.Range}");
                    if (rec.Default.Length > 0) sb.AppendLine($"    default (IFR): {rec.Default}");
                    if (rec.Failsafe.Length > 0 || rec.Optimal.Length > 0)
                        sb.AppendLine($"    failsafe: {rec.Failsafe}    optimal: {rec.Optimal}    access: {rec.Access}");
                    if (rec.Raw.Length > 0) sb.AppendLine($"    {rec.Raw}");
                    if (rec.Options.Count > 0)
                    {
                        sb.AppendLine($"    options ({rec.Options.Count}):");
                        foreach (var o in rec.Options) sb.AppendLine($"        {o}");
                    }
                    if (rec.HiddenWhen.Count > 0)
                        foreach (var h in rec.HiddenWhen) sb.AppendLine($"    hidden when: {h}");
                }
            }
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ html

    static string H(string? s) => (s ?? "")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    static string RenderHtml(string stem, int romLen, string md5, HiiEditorForm.AutoBind.BindResult r,
        BrowserModel m, List<Rec> recs, List<(int Fid, string Name)> formOrder, Regex? filter)
    {
        var sb = new StringBuilder();
        sb.Append(@"<!DOCTYPE html><html lang=""en""><head><meta charset=""utf-8"">");
        sb.Append($"<title>UEFI Studio report — {H(stem)}</title>");
        sb.Append(@"<style>
:root{--bg:#14161a;--pan:#1b1e24;--ln:#2a2f38;--tx:#dfe3ea;--mut:#9aa3b2;--acc:#5aa9ff;--warn:#ffb454;--ok:#7bd88f;}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--tx);font:14px/1.5 system-ui,Segoe UI,Roboto,sans-serif}
header{position:sticky;top:0;background:var(--pan);border-bottom:1px solid var(--ln);padding:12px 16px;z-index:10}
h1{font-size:16px;margin:0 0 6px}
.meta{color:var(--mut);font-size:12px}
.controls{margin-top:8px;display:flex;gap:8px;flex-wrap:wrap;align-items:center}
input[type=text]{background:var(--bg);color:var(--tx);border:1px solid var(--ln);border-radius:6px;padding:6px 10px;min-width:280px}
label.chk{color:var(--mut);font-size:12px;user-select:none}
main{padding:12px 16px}
.form{margin:18px 0;border:1px solid var(--ln);border-radius:8px;overflow:hidden}
.form>summary{cursor:pointer;background:var(--pan);padding:10px 12px;font-weight:600;list-style:none}
.form>summary::-webkit-details-marker{display:none}
.form>summary .fid{color:var(--mut);font-weight:400;font-size:12px;margin-left:8px}
.q{border-top:1px solid var(--ln);padding:10px 12px}
.q .nm{font-weight:600}
.q .tags{color:var(--mut);font-size:12px;margin-left:8px}
.cat{display:inline-block;background:#223;border:1px solid var(--ln);border-radius:10px;padding:0 8px;color:var(--acc);font-size:11px;margin-left:6px}
.kv{color:var(--mut);font-size:13px;margin-top:3px}
.kv b{color:var(--tx);font-weight:600}
.help{color:var(--mut);font-size:12.5px;margin-top:3px;font-style:italic}
.opts{margin:4px 0 0 0;padding:0;list-style:none;font-size:12.5px;color:var(--tx)}
.opts li{padding:1px 0 1px 14px}
.hid{color:var(--warn);font-size:12.5px;margin-top:3px}
.sig{color:var(--mut);font-size:11px;margin-top:2px}
code{background:#0d0f12;border:1px solid var(--ln);border-radius:4px;padding:0 4px}
.hidden{display:none}
mark{background:#44506b;color:#fff;border-radius:2px}
.tabs{margin-top:10px;display:flex;gap:6px;flex-wrap:wrap}
.tab{cursor:pointer;background:var(--bg);color:var(--mut);border:1px solid var(--ln);border-radius:16px;padding:4px 12px;font-size:12.5px;user-select:none}
.tab:hover{color:var(--tx)}
.tab.active{background:var(--acc);color:#07121f;border-color:var(--acc);font-weight:600}
.tab .n{opacity:.7;margin-left:6px;font-size:11px}
.domain>h2{font-size:13px;color:var(--acc);margin:20px 0 6px;letter-spacing:.3px;text-transform:uppercase}
.tab:focus-visible{outline:2px solid var(--acc);outline-offset:2px}
#noresults{color:var(--mut);padding:28px 4px;font-size:13px}
</style></head><body>");

        sb.Append("<header>");
        sb.Append($"<h1>UEFI Studio — comprehensive setup report</h1>");
        sb.Append($"<div class=meta>{H(stem)} · {romLen:N0} bytes · md5 {md5} · "
                + $"{m.Forms.Count:N0} forms · {recs.Count:N0} settings"
                + (r.Setup != null ? $" · failsafe/optimal shown" : " · defaults from IFR only")
                + $" · generated {DateTime.Now:yyyy-MM-dd HH:mm}</div>");
        sb.Append(@"<div class=controls>
<input id=q type=text placeholder=""filter — name, help, var store, value, qid… (regex ok)"" autofocus>
<label class=chk><input type=checkbox id=onlyhidden> only hidden settings</label>
<label class=chk><input type=checkbox id=onlyrange> only settings with a range</label>
<span id=count class=meta></span></div>");

        // subsystem tab bar: one tab per non-empty domain (in DomainOrder), plus All.
        var domCounts = DomainOrder.Where(d => recs.Any(x => x.Domain == d))
                                   .Select(d => (Dom: d, N: recs.Count(x => x.Domain == d))).ToList();
        sb.Append("<div class=tabs role=tablist>");
        sb.Append($"<span class=tab role=tab tabindex=0 data-dom=\"*\">All<span class=n>{recs.Count:N0}</span></span>");
        foreach (var (dom, n) in domCounts)
            sb.Append($"<span class=tab role=tab tabindex=0 data-dom=\"{H(dom)}\">{H(dom)}<span class=n>{n:N0}</span></span>");
        sb.Append("</div>");
        sb.Append("</header><main>");

        // content grouped: subsystem section -> form -> question.
        foreach (var (dom, n) in domCounts)
        {
            sb.Append($"<section class=domain data-domain=\"{H(dom)}\"><h2>{H(dom)} — {n:N0} setting(s)</h2>");
            foreach (var g in recs.Where(x => x.Domain == dom).GroupBy(x => (x.FormId, x.Form)))
            {
            sb.Append($"<details class=form open><summary>{H(g.Key.Form)}"
                    + $"<span class=fid>{(g.Key.FormId >= 0 ? $"form 0x{g.Key.FormId & 0xFFFF:X4}" : "")} · {g.Count()} setting(s)</span></summary>");
            foreach (var rec in g)
            {
                // data-* attributes power the client-side filter without re-rendering.
                string hay = H((rec.Name + " " + rec.Help + " " + rec.VarStore + " " + rec.Category + " "
                                + string.Join(" ", rec.Options) + " qid" + rec.Qid.ToString("X4")).ToLowerInvariant());
                sb.Append($"<div class=q data-hay=\"{hay}\" data-hidden=\"{(rec.HiddenWhen.Count > 0 ? 1 : 0)}\" data-range=\"{(rec.Range.Length > 0 ? 1 : 0)}\">");
                sb.Append($"<div><span class=nm>{H(rec.Name)}</span>");
                sb.Append($"<span class=tags>{rec.Kind} · qid 0x{rec.Qid:X4}"
                        + (rec.WidthBits > 0 ? $" · u{rec.WidthBits}" : "") + "</span>");
                if (rec.Category.Length > 0) sb.Append($"<span class=cat>{H(rec.Category)}</span>");
                sb.Append("</div>");
                if (rec.Help.Length > 0) sb.Append($"<div class=help>{H(rec.Help)}</div>");
                if (rec.VarStore.Length > 0)
                    sb.Append($"<div class=kv>stored in <b>{H(rec.VarStore)}</b> @ <code>0x{rec.VarOff:X4}</code></div>");
                if (rec.Range.Length > 0) sb.Append($"<div class=kv><b>range</b> {H(rec.Range)}</div>");
                if (rec.Default.Length > 0) sb.Append($"<div class=kv><b>default</b> {H(rec.Default)}</div>");
                if (rec.Failsafe.Length > 0 || rec.Optimal.Length > 0)
                    sb.Append($"<div class=kv><b>failsafe</b> {H(rec.Failsafe)} · <b>optimal</b> {H(rec.Optimal)} · <b>access</b> {H(rec.Access)}</div>");
                if (rec.Raw.Length > 0) sb.Append($"<div class=kv>{H(rec.Raw)}</div>");
                if (rec.Options.Count > 0)
                {
                    sb.Append($"<div class=kv><b>options</b> ({rec.Options.Count}):</div><ul class=opts>");
                    foreach (var o in rec.Options) sb.Append($"<li>{H(o)}</li>");
                    sb.Append("</ul>");
                }
                foreach (var h in rec.HiddenWhen) sb.Append($"<div class=hid>hidden when: {H(h)}</div>");
                sb.Append("</div>");
            }
            sb.Append("</details>");
            }
            sb.Append("</section>");
        }
        sb.Append("<div id=noresults class=hidden>No settings match this filter.</div>");
        sb.Append("</main>");

        // client-side: subsystem tabs + regex filter over data-hay + the two checkboxes.
        sb.Append(@"<script>
var qbox=document.getElementById('q'),oh=document.getElementById('onlyhidden'),
    orr=document.getElementById('onlyrange'),cnt=document.getElementById('count'),
    none=document.getElementById('noresults'),
    qs=[].slice.call(document.querySelectorAll('.q')),
    forms=[].slice.call(document.querySelectorAll('.form')),
    doms=[].slice.call(document.querySelectorAll('.domain')),
    tabs=[].slice.call(document.querySelectorAll('.tab'));
var active='*';
function run(){
  var rx=null,t=qbox.value.trim();
  if(t){try{rx=new RegExp(t,'i')}catch(e){rx=new RegExp(t.replace(/[.*+?^${}()|[\]\\]/g,'\\$&'),'i')}}
  var n=0;
  qs.forEach(function(e){
    var dm=e.closest('.domain');
    var ok=(active==='*'||(dm&&dm.getAttribute('data-domain')===active))
        &&(!rx||rx.test(e.getAttribute('data-hay')))
        &&(!oh.checked||e.getAttribute('data-hidden')==='1')
        &&(!orr.checked||e.getAttribute('data-range')==='1');
    e.classList.toggle('hidden',!ok); if(ok)n++;
  });
  forms.forEach(function(f){
    var any=f.querySelector('.q:not(.hidden)')!==null;   // stop at first match (cheaper than counting)
    f.classList.toggle('hidden',!any);
    if(t&&any)f.open=true;
  });
  doms.forEach(function(d){
    d.classList.toggle('hidden',d.querySelector('.q:not(.hidden)')===null);
  });
  tabs.forEach(function(tb){tb.classList.toggle('active',tb.getAttribute('data-dom')===active);});
  none.classList.toggle('hidden',n!==0);
  cnt.textContent=n+' shown';
}
var deb;function schedule(){clearTimeout(deb);deb=setTimeout(run,140);} // debounce: don't re-filter ~9k nodes per keystroke
function pick(d){active=d;run();}
tabs.forEach(function(tb){
  var d=tb.getAttribute('data-dom');
  tb.addEventListener('click',function(){pick(d);});
  tb.addEventListener('keydown',function(ev){if(ev.key==='Enter'||ev.key===' '){ev.preventDefault();pick(d);}});
});
// Starting a search (empty -> text) jumps to All, so a match in another subsystem is never hidden
// behind the current tab. Clicking a tab afterwards narrows the search to it; clearing resets.
var prevEmpty=true;
qbox.addEventListener('input',function(){var cur=qbox.value.trim();if(cur!==''&&prevEmpty)active='*';prevEmpty=(cur==='');schedule();});
oh.addEventListener('change',run);orr.addEventListener('change',run);
active=(tabs.length>1?tabs[1].getAttribute('data-dom'):'*'); // land on the first subsystem for browsing
run();
</script></body></html>");
        return sb.ToString();
    }
}
