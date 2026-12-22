// UcodeSwap.cs — microcode swap sourced from ANOTHER UEFI ROM (the user-facing flow:
// "load another BIOS and it swaps the microcode for you").
//
//   UEFIStudio.exe --ucodeswap <romA> --from <romB> [--out=path] [--force]
//
// Two-phase API so the CLI and the GUI editor (Microcode… dialog, Ctrl+M) share ONE
// engine:
//   Plan(srcRom, romB, force)   -> SwapResult. Scans both ROMs, matches containers,
//                                   applies the size-inert RAW ops IN PLACE to its own
//                                   clone (returned as SwapResult.Rom), and records the
//                                   compressed-section ops as fully-specified SecOps
//                                   (NOT applied - the GUI replays them at Save ROM
//                                   time over its edited image; the CLI applies them
//                                   immediately via ApplySecOps).
//   ApplySecOps(rom, ops, ...)  -> replays the section ops (fresh decode per section,
//                                   Rebuild per section, descending offset order). The
//                                   optional deltaOf callback lets the GUI correct op
//                                   coordinates for in-session edits inside the bound
//                                   section (CLI passes null - pristine coordinates).
//   Verify(res, pristine, final)-> re-scan count + diff-window containment.
// Plan NEVER mutates its input arrays; the pristine target stays available for the
// verify diff and for re-planning (wholesale replacement on re-apply is idempotent).
//
// Both ROMs go through the same UcodeScan.Scan core. Design rules:
//
// Chipset check = CPU sig-FAMILY overlap. There is no reliable chipset identifier inside
// a ROM image (vendor board strings are a trap - MSI calls a Z890 board "E7E34" and
// nothing in the image says Z890), but the microcode sig set IS the portable in-ROM
// fingerprint of the chipset/CPU era. Rule: >=1 shared (family, model) sig pair between
// A and B -> same era -> allow; zero overlap -> block with an explanation (--force
// escapes). This is strictly stronger than a chipset-string match because it verifies
// what microcode actually depends on.
//
// Per-container replacement: a B container may replace an A container only if
// sig-set(B) >= sig-set(A) (no silent loss of coverage; sig-set = primary +0x0C sig +
// multi-sig table entries). Among covering candidates the highest revision wins
// (ext: +0x44 sub-header rev, monotonic with date; classic: +0x01). Byte-identical
// candidates are reported "already current" and skipped. Unmatched B containers are
// reported as inject candidates (not applied - v1 swaps, it does not inject).
//
// Application (atomic - capacity is pre-checked for every host before any write):
//   - RAW-body hosts (62/63 catalog boards): the chain span is re-emitted in place at
//     the first container's offset; inter-container gap bytes are preserved verbatim;
//     a span that SHRINKS is FF-padded back to its old end; a span that GROWS may eat
//     the run of FF bytes immediately after it (capacity check). File sizes never
//     change -> zero FV movement.
//   - RAW hosts, TIER-2a (file growth into FV free space): when the growth exceeds the
//     in-file FF run but the file is followed by a run of FF free space inside its FV
//     (the common layout - the microcode file is typically the FV's last file), the file
//     GROWS into that run: the Le24 Size field @+0x14 is patched and the FFS header
//     checksum recomputed. FvLen and every other file keep their offsets -> still zero
//     movement. LARGE_FILE (attr bit0) microcode hosts are rejected (not in catalog).
//   - COMPRESSED hosts (Gigabyte Z77D3H is the only catalog board): the same span
//     re-emit happens inside the decoded blob (same blob length, FF-run capacity),
//     then RomWriter.Rebuild re-encodes the section (gap/grown semantics as for any
//     payload edit). Sections are rebuilt in DESCENDING offset order so each Rebuild's
//     target offset is still valid when called (a GROWN only moves bytes after its own
//     target). Raw splices run first (size-inert).
//   - Multi-instance boards (Gigabyte dual-FV, Z77 compressed+raw pairs): every host
//     instance gets the same replacements independently. Host grouping key is
//     (file.Off, SecOff): raw hits key on their FFS file; section hits key on
//     (owning file, section) so a multi-section file never mixes blob coordinates.
//
// Checksums: every touched FFS header keeps its rules. Size/IntegrityCheck go through the
// FileIcRule cascade (rule validated against the factory header pre-patch; no rule -> warn
// + leave). The data checksum (hdr+0x11) is recomputed wherever a file body changed - raw
// hosts, blob twins (located by backwards GUID+Size search), and the compressed target file
// (via Rebuild) - when the CHECKSUM attribute is set and the factory value follows a rule
// (full body, or tail-stripped for rev-1 tail-present files). A factory value no rule
// reproduces is left alone with a warning, never guessed. Twin rules are validated
// against the PRISTINE decode at PLAN time - validating against replay-time (edited)
// bytes would fail rule-match vs the factory stored value and leave the header stale.
//
// Verification: the output is re-scanned (container count must be preserved), and the
// byte-diff ranges vs the pristine target must lie inside the hosts' write windows - span
// ranges plus the patched file/section header bytes (post-section diff ranges are explained
// by compressed-section rebuilds).
namespace BiosEditor;

static class UcodeSwap
{
    static HashSet<uint> SigSet(UcodeScan.Hit h)
    {
        var s = new HashSet<uint> { h.Sig };
        foreach (var x in h.Sigs) s.Add(x);
        return s;
    }

    // Display (family, model) tag per the intel-ucode README decode (same math as
    // UcodeScan's SigTag/SigShort): base family 0xF adds the extended family.
    static string FamTag(uint s)
    {
        int step = (int)(s & 0xF), model = (int)((s >> 4) & 0xF), fam = (int)((s >> 8) & 0xF);
        int extModel = (int)((s >> 16) & 0xF), extFam = (int)((s >> 20) & 0xFF);
        int dispFam = fam == 0xF ? fam + extFam : fam;
        int dispModel = (extModel << 4) | model;
        return $"{dispFam:X2}-{dispModel:X2}";
    }

    static HashSet<string> FamSet(UcodeScan.Hit h)
    {
        var s = new HashSet<string> { FamTag(h.Sig) };
        foreach (var x in h.Sigs) s.Add(FamTag(x));
        return s;
    }

    static string RevOf(UcodeScan.Hit h) => h.Format == "ext" ? $"0x{h.ExtRev:X}" : $"0x{h.Rev:X2}";

    static long RankOf(UcodeScan.Hit h) => h.Format == "ext" ? h.ExtRev : h.Rev;

    // Freshness key: revision first (monotonic with date on ext containers), then the
    // date as the tie-break. The ext date field is BCD [yy_lo][yy_hi][dd][mm], so a raw
    // u32 compare is MONTH-dominated and not monotonic with time - decode to a
    // year*10000+month*100+day ordinal instead. Comparing across formats is ill-defined
    // but harmless: ext ranks (u32 rev) dwarf classic ranks (u8 rev), ext always wins.
    static (long Rev, long Date) FreshOf(UcodeScan.Hit h)
    {
        if (h.Format != "ext") return (h.Rev, h.Date);
        uint v = h.ExtDate;
        byte b0 = (byte)(v & 0xFF), b1 = (byte)((v >> 8) & 0xFF), b2 = (byte)((v >> 16) & 0xFF), b3 = (byte)((v >> 24) & 0xFF);
        static int Bd(byte x) => ((x >> 4) & 0xF) * 10 + (x & 0xF);
        long year = Bd(b1) * 100 + Bd(b0);
        return (h.ExtRev, year * 10000 + Bd(b3) * 100 + Bd(b2));
    }

    static string FreshDesc(UcodeScan.Hit h) =>
        h.Format == "ext" ? $"rev {RevOf(h)} {UcodeDate(h)}" : $"rev {RevOf(h)} date 0x{h.Date:X4}";

    // BCD [yy_lo][yy_hi][dd][mm] - same decode as UcodeScan.BcdDate (private there).
    static string UcodeDate(UcodeScan.Hit h)
    {
        uint v = h.ExtDate;
        static int Bd(byte x) => ((x >> 4) & 0xF) * 10 + (x & 0xF);
        byte b0 = (byte)(v & 0xFF), b1 = (byte)((v >> 8) & 0xFF), b2 = (byte)((v >> 16) & 0xFF), b3 = (byte)((v >> 24) & 0xFF);
        return $"{Bd(b1)}{Bd(b0):00}-{Bd(b3):00}-{Bd(b2):00}";
    }

    // One-line container description for the report.
    static string Desc(UcodeScan.Hit h)
    {
        // Distinct at the DISPLAY level: distinct raw sigs can share a (family, model)
        // tag (stepping differences), and repeating the tag adds nothing to the report.
        string extra = h.Sigs.Length == 0 ? "" :
            "+" + string.Join(" ", h.Sigs.Where(s => s != h.Sig).Select(FamTag).Distinct());
        string date = h.Format == "ext" ? " " + UcodeDate(h) : "";
        return $"{FamTag(h.Sig)}{extra} rev {RevOf(h)}{date} 0x{h.Total:X} B";
    }

    sealed class HostPlan
    {
        public string Kind = "";                 // "raw" | "compressed"
        public FfFile File = null!;
        public FfSection? Sec;                   // compressed only
        public List<UcodeScan.Hit> Conts = new();
        public int SpanStart, SpanEnd;           // old span bounds (host coordinate space)
        public byte[] NewSpan = Array.Empty<byte>(); // empty = no-op host (nothing replaced)
        public int Grown;                        // NewSpan.Length - old span length
        public int FfRun;                        // in-file FF run after the span
        public int AfterRun;                     // FF free space after the file, same FV (tier-2a)
        public int GrowDelta;                    // bytes the file grows into AfterRun (tier-2a)
        public readonly List<string> Lines = new();
        public int OldSpan => SpanEnd - SpanStart;
    }

    // Fatal, user-explainable plan failure (0 containers, chipset mismatch, capacity
    // gates): the CLI prints Message verbatim to stderr and exits 3. Lines carries the
    // report accumulated BEFORE the throw so the CLI stdout keeps its exact partial
    // order (the old monolith printed those lines as it went; a throwing Plan would
    // otherwise drop them).
    sealed class SwapError : Exception
    {
        public List<string> Lines = new();
        public SwapError(string m, List<string>? lines = null) : base(m) { Lines = lines ?? new(); }
    }

    // One unapplied compressed-section replacement (Plan output; ApplySecOps input).
    // Coordinates are PRISTINE blob coordinates of the section decode; the GUI replay
    // shifts them by deltaOf(op) for in-session edits before the span.
    public sealed class SecOp
    {
        public int SecOff;
        public int SpanStart, SpanEnd;
        public byte[] NewSpan = Array.Empty<byte>();
        public int Grown;                        // NewSpan.Length - (SpanEnd - SpanStart)
        public int TwinOff = -1;                 // blob-side owning FFS file (-1 = none found)
        public int TwinHdrSize, TwinSize;
        public int DcRule = -2;                  // data-checksum rule validated against the PRISTINE decode
                                                 // (-2 = skip: no twin / LARGE_FILE / attr clear; -1 = no rule; 0/1 = recompute)
        public string TwinWarn = "";             // prebuilt warning text (pristine coords) for replay
        public string Desc = "";                 // short op description for replay logging
    }

    public sealed class SwapResult
    {
        public byte[] Rom = Array.Empty<byte>();       // target with RAW ops applied (offset-neutral)
        public List<SecOp> SecOps = new();             // compressed ops, UNAPPLIED, descending SecOff
        public List<string> Lines = new();             // full report, exact CLI order (header excluded)
        public int Swaps, Current, Kept, Uncovered;
        public int RawApplied;                         // raw hosts spliced in place
        public int CompGroups;                         // distinct sections to rebuild
        public int TargetCount;                        // containers in the target (verify baseline)
        public bool NoOp;                              // nothing to swap - Rom is byte-identical to input
        public bool ForceInEffect;
        public List<string> SharedFams = new();
        public string ChipsetLine = "";                // the verdict line, for GUI display
        public List<(int Lo, int Hi)> Windows = new(); // verify: allowed diff windows
        public List<int> CompOffs = new();             // verify: compressed section offsets
    }

    // ============================================================================
    // Phase 1: scan + match + raw apply + sec-op capture. Input arrays untouched.
    // ============================================================================
    public static SwapResult Plan(byte[] srcRom, byte[] romB, bool force)
    {
        var res = new SwapResult();
        byte[] rom = (byte[])srcRom.Clone(); // raw ops apply in place on OUR clone; caller's array stays pristine
        res.Rom = rom; // same array object throughout - raw ops mutate it in place (NoOp path returns early)
        var L = res.Lines;

        var hitsA = UcodeScan.Scan(rom).Hits;
        var hitsB = UcodeScan.Scan(romB).Hits;
        L.Add($"   target: {hitsA.Count} container(s); source: {hitsB.Count} container(s)");
        if (hitsA.Count == 0) throw new SwapError("error: target ROM has no microcode containers - nothing to swap into", L);
        if (hitsB.Count == 0) throw new SwapError("error: source ROM has no microcode containers - nothing to swap from", L);
        res.TargetCount = hitsA.Count;

        // ---- chipset check: sig-family overlap ----
        var famA = new HashSet<string>(); var famB = new HashSet<string>();
        foreach (var h in hitsA) foreach (var f in FamSet(h)) famA.Add(f);
        foreach (var h in hitsB) foreach (var f in FamSet(h)) famB.Add(f);
        var shared = famA.OrderBy(x => x).Intersect(famB).OrderBy(x => x).ToList();
        res.SharedFams = shared;
        res.ForceInEffect = force;
        if (shared.Count == 0 && !force)
            throw new SwapError(
                "error: CHIPSET/CPU-ERA MISMATCH - no shared sig family.\n" +
                $"   target families: [{string.Join(" ", famA.OrderBy(x => x))}]\n" +
                $"   source families: [{string.Join(" ", famB.OrderBy(x => x))}]\n" +
                "   microcode from these ROMs covers different CPU eras; swapping is likely useless.\n" +
                "   re-run with --force to override.", L);
        if (shared.Count == 0)
        {
            res.ChipsetLine = "   chipset check: NO shared sig family (--force override in effect)";
            L.Add(res.ChipsetLine);
        }
        else
        {
            res.ChipsetLine = $"   chipset check: shared CPU families [{string.Join(" ", shared)}] -> PASS (same era)";
            L.Add(res.ChipsetLine);
        }

        // ---- group target containers by host: (file.Off, SecOff) ----
        var unattr = hitsA.Where(h => h.HostFile == null).ToList();
        if (unattr.Count > 0)
        {
            L.Add($"   WARNING: {unattr.Count} target container(s) NOT swapped - they live outside any FFS file");
            L.Add("            (bare flash region, no FV/file header to re-emit against; legacy boards only):");
            foreach (var h in unattr)
                L.Add($"            0x{h.RomOff:X8}  {UcodeSwap.Desc(h)}");
        }
        var groups = hitsA.Where(h => h.HostFile != null)
            .GroupBy(h => (h.HostFile!.Off, h.SecOff))
            .OrderBy(g => g.Key.Item1)
            .ToList();

        // ---- match + plan (no writes yet) ----
        var plans = new List<HostPlan>();
        var matchedB = new HashSet<UcodeScan.Hit>(); // B containers consumed by a decision (swap or keep)
        int nSwap = 0, nCurrent = 0, nUncovered = 0, nKept = 0;
        foreach (var g in groups)
        {
            var conts = g.OrderBy(h => h.RomOff).ToList();
            var file = conts[0].HostFile!;
            var first = conts[0];
            bool compressed = first.SecOff >= 0;
            FfSection? sec = null;
            if (compressed)
            {
                sec = file.Sections.FirstOrDefault(s => s.Off == first.SecOff);
                if (sec == null || sec.Decoded == null)
                    throw new SwapError($"error: host file 0x{file.Off:X8}: section 0x{first.SecOff:X8} not found/decoded", L);
                if (!RomWriter.ReEncodable(rom, sec))
                    throw new SwapError($"error: host file 0x{file.Off:X8}: section 0x{sec.Off:X8} codec '{sec.Codec ?? "-"}' is not re-encodable - compressed-host swap needs LZMA/HP/MS or AMI-LZMA/Tiano/EFI1.1", L);
            }

            var hp = new HostPlan { Kind = compressed ? "compressed" : "raw", File = file, Sec = sec, Conts = conts };
            // span bounds in the host's coordinate space: raw = physical ROM offsets;
            // compressed = blob offsets (SecOff groups guarantee one section per plan).
            hp.SpanStart = compressed ? first.BlobOff : first.RomOff;
            var last = conts[conts.Count - 1];
            hp.SpanEnd = (compressed ? last.BlobOff : last.RomOff) + last.Total;

            // contiguity check (containers pack contiguously on every catalog board)
            for (int i = 1; i < conts.Count; i++)
            {
                int prevEnd = (compressed ? conts[i - 1].BlobOff : conts[i - 1].RomOff) + conts[i - 1].Total;
                int curStart = compressed ? conts[i].BlobOff : conts[i].RomOff;
                if (curStart != prevEnd)
                    hp.Lines.Add($"      note: gap 0x{prevEnd:X}..0x{curStart:X} between containers - preserved verbatim");
            }

            // FF run available after the span (capacity for growth)
            byte[] spaceBuf = compressed ? sec!.Decoded! : rom;
            int spaceHi = compressed ? spaceBuf.Length : (int)(file.Off + file.Size);
            int ffRun = 0;
            while (hp.SpanEnd + ffRun < spaceHi && spaceBuf[hp.SpanEnd + ffRun] == 0xFF) ffRun++;
            hp.FfRun = ffRun;

            // per-container matching against the flat source pool
            var repl = new Dictionary<UcodeScan.Hit, byte[]>();
            foreach (var c in conts)
            {
                var setA = SigSet(c);
                UcodeScan.Hit? best = null; long bestRank = -1;
                UcodeScan.Hit? newerNarrow = null; long newerNarrowRank = -1;
                foreach (var b in hitsB)
                {
                    var setB = SigSet(b);
                    if (!setB.IsSupersetOf(setA))
                    {
                        // coverage fails because B is narrower: remember the newest such B
                        // for the report (swapping it would drop sigs the target covers)
                        if (setA.Intersect(setB).Any() && RankOf(b) > newerNarrowRank)
                        { newerNarrow = b; newerNarrowRank = RankOf(b); }
                        continue;
                    }
                    long r = RankOf(b);
                    if (best == null || r > bestRank) { best = b; bestRank = r; }
                }
                if (best == null)
                {
                    nUncovered++;
                    string why = newerNarrow != null
                        ? $"source has {Desc(newerNarrow)} but covers only [{string.Join(" ", setA.Intersect(SigSet(newerNarrow)).Select(FamTag))}] of the needed sigs - coverage would shrink, kept target"
                        : "no source container covers this sig set";
                    hp.Lines.Add($"      [{FamTag(c.Sig)}] {Desc(c)}  <- {why}");
                    continue;
                }
                if (best.Total == c.Total && best.Bytes.AsSpan().SequenceEqual(c.Bytes))
                {
                    nCurrent++;
                    matchedB.Add(best);
                    hp.Lines.Add($"      [{FamTag(c.Sig)}] {Desc(c)}  <- already current (byte-identical)");
                    continue;
                }
                // Freshness gate: never DOWNGRADE the target. Swap only when the best
                // covering source candidate is newer (rev, then date tie-break).
                var (bRev, bDate) = FreshOf(best);
                var (cRev, cDate) = FreshOf(c);
                if (bRev < cRev || (bRev == cRev && bDate < cDate))
                {
                    nKept++;
                    matchedB.Add(best);
                    hp.Lines.Add($"      [{FamTag(c.Sig)}] {Desc(c)}  <- target newer ({FreshDesc(c)} vs source {FreshDesc(best)}) - kept");
                    continue;
                }
                repl[c] = best.Bytes;
                matchedB.Add(best);
                nSwap++;
                hp.Lines.Add($"      [{FamTag(c.Sig)}] {Desc(c)}  <- SWAP {Desc(best)} ({c.Total:N0} -> {best.Total:N0} B)");
            }

            if (repl.Count > 0)
            {
                // build the new span: replacement bytes at container slots, inter-container
                // gap bytes verbatim. TWO coordinates: gap/tail reads index spanOld in OLD
                // coordinates (oldPos advances by each container's OLD length); the MemoryStream
                // position is implicitly NEW. A single shared cursor let growth drift the read
                // offset into spanOld's wrong bytes (or skip gaps entirely once a replacement
                // grew past one), silently corrupting gap content.
                byte[] spanOld = new byte[hp.OldSpan];
                Array.Copy(spaceBuf, hp.SpanStart, spanOld, 0, hp.OldSpan);
                using var ms = new MemoryStream();
                int oldPos = 0;
                foreach (var c in conts)
                {
                    int cStart = (compressed ? c.BlobOff : c.RomOff) - hp.SpanStart;
                    if (cStart > oldPos) ms.Write(spanOld, oldPos, cStart - oldPos);
                    byte[] nb = repl.TryGetValue(c, out var rb) ? rb : c.Bytes;
                    ms.Write(nb, 0, nb.Length);
                    oldPos = cStart + c.Bytes.Length;
                }
                if (oldPos < hp.OldSpan) ms.Write(spanOld, oldPos, hp.OldSpan - oldPos);
                hp.NewSpan = ms.ToArray();
                hp.Grown = hp.NewSpan.Length - hp.OldSpan;
                if (hp.Grown > ffRun)
                {
                    // Tier-2a (raw hosts): grow the FILE into the FF free space that
                    // follows it inside its FV. The run is capped at the FV's Vend so a
                    // following _FVH header is never eaten.
                    int need = hp.Grown - ffRun;
                    if (compressed)
                        throw new SwapError(
                            $"error: host file 0x{file.Off:X8} (compressed): chain grows {hp.Grown:+#,0} B but the decoded blob has only {ffRun:N0} B of FF after the span - blob growth would need inner-FV size patching (not supported)", L);
                    if ((file.Attr & 0x01) != 0)
                        throw new SwapError(
                            $"error: host file 0x{file.Off:X8}: LARGE_FILE microcode host (attr 0x{file.Attr:X2}) + growth - Le64/Le32 size-field patching not implemented (not in catalog)", L);
                    int fEnd = (int)(file.Off + file.Size);
                    int volEnd = Math.Min(conts[0].HostVol?.Vend ?? rom.Length, rom.Length);
                    int after = 0;
                    while (fEnd + after < volEnd && rom[fEnd + after] == 0xFF) after++;
                    hp.AfterRun = after;
                    if (need > after)
                        throw new SwapError(
                            $"error: host file 0x{file.Off:X8} (raw): chain grows {hp.Grown:+#,0} B; available FF = {ffRun:N0} in-file + {after:N0} after-file (capped at FV end 0x{volEnd:X8}) < needed - no room", L);
                    if (file.Size + (uint)need >= 0x1000000)
                        throw new SwapError(
                            $"error: host file 0x{file.Off:X8}: grown size would exceed the Le24 Size field (16 MB)", L);
                    hp.GrowDelta = need;
                }
            }
            plans.Add(hp);
        }

        // ---- report ----
        int hostNo = 0;
        foreach (var hp in plans)
        {
            hostNo++;
            string fv = hp.Conts[0].HostVol is { } hv ? $"FV 0x{hv.Off:X8}" : "FV ?";
            L.Add($"   host {hostNo}: {hp.Kind} file 0x{hp.File.Off:X8} GUID {hp.File.Guid} ({fv}), {hp.Conts.Count} container(s){(hp.NewSpan.Length == 0 ? " - NO CHANGES" : "")}");
            foreach (var l in hp.Lines) L.Add(l);
            if (hp.NewSpan.Length > 0)
            {
                string cap = hp.GrowDelta > 0
                    ? $"tier-2a: file grows 0x{hp.File.Size:X} -> 0x{hp.File.Size + (uint)hp.GrowDelta:X} (+{hp.GrowDelta:N0} B into {hp.AfterRun:N0} B of post-file FV free space, zero shift)"
                    : $"FF run after span {hp.FfRun:N0} B";
                L.Add($"      span 0x{hp.SpanStart:X}..0x{hp.SpanEnd:X} ({hp.OldSpan:N0} B) -> {hp.NewSpan.Length:N0} B ({hp.Grown:+#,0;-#,0;0}), {cap}");
            }
        }
        // Inject candidates: source containers whose CONTENT was not consumed by any
        // decision. Multi-instance sources (Gigabyte dual-FV) ship byte-identical twins;
        // a twin of a matched/kept container is not an inject candidate.
        static (uint, string, int, uint, uint) ContentKey(UcodeScan.Hit h) =>
            (h.Sig, string.Join(",", h.Sigs), h.Total, h.ExtRev, h.ExtDate);
        var consumedKeys = new HashSet<(uint, string, int, uint, uint)>(matchedB.Select(ContentKey));
        var unmatched = hitsB.Where(h => !matchedB.Contains(h) && !consumedKeys.Contains(ContentKey(h)))
            .DistinctBy(ContentKey)
            .OrderBy(h => h.RomOff).ToList();
        if (unmatched.Count > 0)
        {
            L.Add($"   source containers with no target slot ({unmatched.Count} unique) - inject candidates, NOT applied (v1 swaps only):");
            foreach (var b in unmatched)
                L.Add($"      [inject?] {Desc(b)} @0x{b.RomOff:X8}");
        }
        L.Add($"   totals: {nSwap} swap(s), {nCurrent} already-current, {nKept} target-newer-kept, {nUncovered} uncovered target container(s)");
        res.Swaps = nSwap; res.Current = nCurrent; res.Kept = nKept; res.Uncovered = nUncovered;
        if (nSwap == 0)
        {
            res.NoOp = true;
            L.Add("   nothing to swap - source adds no newer covering microcode");
            return res; // Rom == pristine clone; no SecOps
        }

        // ---- apply: raw hosts in place (size-inert splices) ----
        foreach (var hp in plans.Where(p => p.NewSpan.Length > 0 && p.Kind == "raw"))
        {
            int fOff = hp.File.Off;
            // Validate the header IC rule and the data-checksum rule against the FACTORY
            // bytes BEFORE the span write / Size patch stales them (FileIcRule /
            // DataCksumRule philosophy: a factory value no rule reproduces is left alone).
            byte[] fhdr = new byte[hp.File.HdrSize];
            Array.Copy(rom, fOff, fhdr, 0, hp.File.HdrSize);
            int icRule = RomWriter.FileIcRule(fhdr, hp.File.HdrSize);
            int dcRule = (hp.File.Attr & 0x40) != 0
                ? RomWriter.DataCksumRule(rom[fOff + 0x11], rom, fOff + hp.File.HdrSize, (int)hp.File.Size - hp.File.HdrSize)
                : -2; // CHECKSUM attr clear: fixed 0xAA/0x5A, body-independent
            Array.Copy(hp.NewSpan, 0, rom, hp.SpanStart, hp.NewSpan.Length);
            if (hp.Grown < 0)
                for (int k = 0; k < -hp.Grown; k++) rom[hp.SpanStart + hp.NewSpan.Length + k] = 0xFF;
            if (hp.GrowDelta > 0)
            {
                // Tier-2a: patch the FFS header - Le24 Size @+0x14 (HdrSize is 24 here:
                // the LARGE_FILE gate above rejects attr bit0) + header checksum under
                // the factory-validated rule (the old hardcoded exclude-+0x10-only rule
                // matched no known factory variant).
                uint newSize = hp.File.Size + (uint)hp.GrowDelta;
                rom[fOff + 0x14] = (byte)(newSize & 0xFF);
                rom[fOff + 0x15] = (byte)((newSize >> 8) & 0xFF);
                rom[fOff + 0x16] = (byte)((newSize >> 16) & 0xFF);
                if (icRule > 0)
                {
                    Array.Copy(rom, fOff, fhdr, 0, hp.File.HdrSize); // size-patched header
                    RomWriter.FileIcFix(fhdr, hp.File.HdrSize, icRule);
                    Array.Copy(fhdr, 0, rom, fOff, hp.File.HdrSize);
                }
                else
                    L.Add($"      WARNING: host file 0x{fOff:X8}: IntegrityCheck NOT recomputed after tier-2a growth - no rule reproduces the factory value");
                hp.File.Size = newSize; // keep the plan object truthful for later reports
            }
            // Data checksum (hdr+0x11): the body changed (span re-emit / FF fill / tier-2a
            // growth), so recompute the stored complement over the NEW body range.
            if (dcRule >= 0)
            {
                int bodyLen = (int)hp.File.Size - hp.File.HdrSize - (dcRule == 1 ? 2 : 0);
                rom[fOff + 0x11] = RomWriter.Cksum8(rom, fOff + hp.File.HdrSize, bodyLen);
            }
            else if (dcRule == -1)
                L.Add($"      WARNING: host file 0x{fOff:X8}: data checksum NOT recomputed - no rule reproduces the factory value");
            res.RawApplied++;
        }

        // ---- compressed hosts: capture SecOps (NOT applied here) ----
        // Twin identity + data-checksum rule are validated against the PRISTINE decode
        // (sec.Decoded) - at GUI replay time the bytes may already carry edits, and a
        // rule re-validated against edited bytes would fail vs the factory stored value.
        var compPlans = plans.Where(p => p.NewSpan.Length > 0 && p.Kind == "compressed")
            .OrderByDescending(p => p.Sec!.Off)
            .ToList();
        foreach (var hp in compPlans)
        {
            byte[] pristine = hp.Sec!.Decoded!;
            var op = new SecOp
            {
                SecOff = hp.Sec.Off,
                SpanStart = hp.SpanStart,
                SpanEnd = hp.SpanEnd,
                NewSpan = hp.NewSpan,
                Grown = hp.Grown,
                Desc = $"{hp.Conts.Count} container(s) @ 0x{hp.SpanStart:X8}..0x{hp.SpanEnd:X8}",
            };
            // Locate the blob-side owner of the span (an inner FFS file - NOT hp.File,
            // which is the compressed container's file in ROM coords). The owner's data
            // checksum goes stale with the span re-emit: validate the factory rule
            // against pristine bytes NOW. Rebuild's own inner pass leaves the twin alone
            // (called with no splice events, so its delta-driven loops skip it) and its
            // target-file path fixes the COMPRESSED file's own header.
            var twin = FindOwningFile(pristine, hp.SpanStart, hp.SpanEnd);
            if (twin == null)
                op.TwinWarn = $"WARNING: no inner file owns host span 0x{hp.SpanStart:X8}..0x{hp.SpanEnd:X8} in blob - data checksum skipped";
            else if ((twin.Attr & 0x01) != 0)
                op.TwinWarn = $"WARNING: twin file 0x{twin.Off:X8} is LARGE_FILE - data checksum skipped";
            else
            {
                op.TwinOff = twin.Off;
                op.TwinHdrSize = twin.HdrSize;
                op.TwinSize = (int)twin.Size;
                if ((twin.Attr & 0x40) != 0)
                {
                    op.DcRule = RomWriter.DataCksumRule(pristine[twin.Off + 0x11], pristine, twin.Off + twin.HdrSize, (int)twin.Size - twin.HdrSize);
                    if (op.DcRule == -1)
                        op.TwinWarn = $"WARNING: twin file 0x{twin.Off:X8}: data checksum NOT recomputed - no rule reproduces the factory value";
                }
                // attr clear -> DcRule stays -2: fixed 0xAA/0x5A, body-independent, silent skip
            }
            res.SecOps.Add(op);
        }
        res.SecOps = res.SecOps.OrderByDescending(o => o.SecOff).ToList();
        res.CompGroups = res.SecOps.Select(o => o.SecOff).Distinct().Count();

        // ---- verify windows (computed from the plans; apply-inert values) ----
        res.Windows = plans.Where(p => p.NewSpan.Length > 0)
            .SelectMany(p =>
            {
                var w = new List<(int Lo, int Hi)>();
                if (p.Kind == "raw")
                {
                    w.Add((p.SpanStart, p.SpanStart + Math.Max(p.NewSpan.Length, p.OldSpan)));
                    w.Add((p.File.Off, p.File.Off + p.File.HdrSize)); // Size/IC/data-checksum fields
                }
                else
                {
                    w.Add((p.File.Off, p.File.Off + p.File.HdrSize)); // Rebuild patches the file header
                    w.Add((p.Sec!.Off, p.Sec.Off + p.Sec.HdrSize));   // section Size field
                }
                return w;
            })
            .ToList();
        res.CompOffs = res.SecOps.Select(o => o.SecOff).Distinct().ToList();

        return res;
    }

    // ============================================================================
    // Phase 2: replay the compressed-section ops over a (possibly edited) image.
    // Sections are rebuilt in DESCENDING offset order so each Rebuild's target
    // offset is still valid when called (a GROWN only moves bytes after its own
    // target). deltaOf returns the byte delta, introduced by in-session edits
    // BEFORE the op's span, that shifts pristine blob coordinates (GUI: edits +
    // splices inside the bound section; CLI: null = pristine coordinates).
    // ============================================================================
    public static byte[] ApplySecOps(byte[] rom, List<SecOp> ops, Func<SecOp, int>? deltaOf, List<string>? log)
    {
        void Emit(string s) => log?.Add(s);
        var compSections = ops.Where(o => o.NewSpan.Length > 0)
            .GroupBy(o => o.SecOff)
            .OrderByDescending(g => g.Key)
            .ToList();
        foreach (var cg in compSections)
        {
            int secOff = cg.Key;
            var w2 = new FfWalker(rom);
            var loc = w2.LocateSection(secOff) ?? throw new InvalidOperationException($"compressed host section 0x{secOff:X8} vanished");
            byte[] full = (byte[])loc.Sec.Decoded!.Clone();
            foreach (var op in cg)
            {
                int delta = deltaOf?.Invoke(op) ?? 0;
                int spanStart = op.SpanStart + delta;
                int twinOff = op.TwinOff >= 0 ? op.TwinOff + delta : -1;
                if (op.TwinWarn.Length > 0) Emit(op.TwinWarn);
                Array.Copy(op.NewSpan, 0, full, spanStart, op.NewSpan.Length);
                if (op.Grown < 0)
                    for (int k = 0; k < -op.Grown; k++) full[spanStart + op.NewSpan.Length + k] = 0xFF;
                if (twinOff >= 0 && op.DcRule >= 0)
                {
                    int bodyLen = op.TwinSize - op.TwinHdrSize - (op.DcRule == 1 ? 2 : 0);
                    full[twinOff + 0x11] = RomWriter.Cksum8(full, twinOff + op.TwinHdrSize, bodyLen);
                }
            }
            Emit($"   compressed host section 0x{secOff:X8}: rebuilding ({cg.Count()} host plan(s), re-encode)…");
            var rep = RomWriter.Rebuild(rom, secOff, full, 0, new List<SpliceEvent>());
            rom = rep.Rom;
            foreach (var wv in rep.Warnings) Emit($"      warn: {wv}");
            Emit($"      {rep.Desc}");
        }
        return rom;
    }

    // Verify a finished swap: re-scan count preserved + every byte-diff range inside
    // the hosts' write windows. Appends the report lines to `lines`.
    public static void Verify(SwapResult res, byte[] pristine, byte[] romFinal, List<string> lines)
    {
        var rescan = UcodeScan.Scan(romFinal).Hits;
        if (rescan.Count != res.TargetCount)
            lines.Add($"   WARNING: re-scan found {rescan.Count} containers, target had {res.TargetCount}");
        else
            lines.Add($"   verify: re-scan {rescan.Count} containers (count preserved)");

        int ranges = 0, outside = 0;
        int n = Math.Min(pristine.Length, romFinal.Length);
        int i2 = 0;
        while (i2 < n)
        {
            if (pristine[i2] != romFinal[i2])
            {
                int start = i2;
                while (i2 < n && pristine[i2] != romFinal[i2]) i2++;
                ranges++;
                bool inWin = res.Windows.Any(w => start >= w.Lo && i2 <= w.Hi);
                bool inComp = res.CompOffs.Any(co => start >= co); // rebuilt/shifted region at/after a compressed section
                if (!inWin && !inComp)
                {
                    outside++;
                    if (outside <= 5) lines.Add($"   WARNING: diff range 0x{start:X8}..0x{i2:X8} outside all host windows");
                }
            }
            else i2++;
        }
        if (pristine.Length != romFinal.Length)
            lines.Add($"   note: image length {pristine.Length:N0} -> {romFinal.Length:N0} ({romFinal.Length - pristine.Length:+#,0;-#,0;0}) - compressed-section re-encode moved the tail");
        if (ranges == 0) lines.Add("   WARNING: byte diff found NO changes - swap wrote nothing?");
        else lines.Add($"   verify: {ranges} diff range(s), {outside} outside host windows" +
            (res.CompOffs.Count > 0 ? $" (compressed section(s) at {string.Join(", ", res.CompOffs.Select(c => $"0x{c:X8}"))} explain post-section shifts)" : ""));
    }

    // ============================================================================
    // CLI shell: --ucodeswap <romA> --from <romB> [--out=path] [--force]
    // ============================================================================
    public static int Run(string[] args)
    {
        try
        {
            string? romA = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            string? fromB = null;
            string? outPath = null;
            bool force = false;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--from=", StringComparison.OrdinalIgnoreCase)) fromB = args[i][7..];
                else if (args[i] == "--from" && i + 1 < args.Length) fromB = args[++i];
                else if (args[i].StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outPath = args[i][6..];
                else if (args[i] == "--out" && i + 1 < args.Length) outPath = args[++i];
                else if (args[i] == "--force") force = true;
            }
            if (romA == null || fromB == null)
                throw new Usage("--ucodeswap <romA> --from <romB> [--out=path] [--force]");
            if (!File.Exists(romA)) throw new Usage($"--ucodeswap: {romA} not found");
            if (!File.Exists(fromB)) throw new Usage($"--from: {fromB} not found");

            byte[] rom = File.ReadAllBytes(romA);
            byte[] romB = File.ReadAllBytes(fromB);
            Console.WriteLine($"== UcodeSwap: {Path.GetFileName(romA)} <- {Path.GetFileName(fromB)} ==");

            var res = Plan(rom, romB, force);
            foreach (var l in res.Lines) Console.WriteLine(l);
            outPath ??= DefaultOut(romA);

            if (res.NoOp)
            {
                File.WriteAllBytes(outPath, res.Rom);
                Console.WriteLine($"   wrote {outPath} ({res.Rom.Length:N0} bytes, identical to target)");
                Console.WriteLine("UCODESWAP PASS (no-op)");
                return 0;
            }

            var log = new List<string>();
            byte[] final = ApplySecOps(res.Rom, res.SecOps, null, log);
            foreach (var l in log) Console.WriteLine(l);
            File.WriteAllBytes(outPath, final);
            Console.WriteLine($"   wrote {outPath} ({final.Length:N0} bytes); raw hosts spliced: {res.RawApplied}, compressed sections rebuilt: {res.CompGroups}");

            var vlines = new List<string>();
            Verify(res, rom, final, vlines);
            foreach (var l in vlines) Console.WriteLine(l);

            Console.WriteLine("UCODESWAP PASS");
            return 0;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: UEFIStudio --ucodeswap <romA> --from <romB> [--out=path] [--force]  ({u.Message})");
            return 1;
        }
        catch (SwapError se)
        {
            // Keep the CLI's exact partial stdout order: report lines accumulated
            // before the failure still print, then the error goes to stderr. Multi-line
            // messages print line-by-line so redirected stderr keeps \r\n endings
            // (an embedded \n in a single WriteLine would NOT be translated).
            foreach (var l in se.Lines) Console.WriteLine(l);
            foreach (var l in se.Message.Split('\n')) Console.Error.WriteLine(l.TrimEnd('\r'));
            return 3;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 3;
        }
    }

    static string DefaultOut(string romA)
    {
        string stem = Path.GetFileName(romA); // FULL name - version-suffixed extensions must survive
        return Path.Combine(Path.GetDirectoryName(romA) ?? ".", stem + ".ucodeswap.ROM");
    }

    // The inner-FV file whose body contains the span, in blob coordinates (walked, not
    // guessed: hp.File is the compressed container's file in ROM coords - the blob-side
    // owner is a DIFFERENT FFS file inside the decoded section). Null when the blob has
    // no walkable inner FV or the span sits outside every walked file.
    static FfFile? FindOwningFile(byte[] data, int spanStart, int spanEnd)
    {
        var (ivol, _) = FfWalker.WalkInnerFv(data);
        FfFile? Seek(FfVolume? v)
        {
            if (v == null) return null;
            foreach (var f in v.Files)
            {
                // Require the WHOLE span inside the file body: a span straddling two inner
                // files has no single header whose data checksum could cover it.
                if (f.Off + f.HdrSize <= spanStart && spanEnd <= f.Off + (int)f.Size) return f;
                var r = Seek(f.EmbeddedVol);
                if (r != null) return r;
            }
            return null;
        }
        return Seek(ivol);
    }
}