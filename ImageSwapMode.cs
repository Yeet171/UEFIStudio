// Headless image-swap modes.
//   UEFIStudio.exe --imglist <rom> [--sec=0xOFF] [--dumpdir=dir]
//   UEFIStudio.exe --imgswap <rom> (--slot=N --file=img)... [--out=rom] [--sec=0xOFF] [--allowjpeg]
// Target section: --sec, else the one with the most slots (largest section breaks ties). If Scan finds
// nothing, the section content is probed as a wrapper record.
// --imglist without --sec lists the whole ROM; --dumpdir writes each trimmed image.
// --imgswap skips images that cannot fit in their own format; --allowjpeg converts them to JPEG
// instead. The saved ROM is re-walked and compared with an independently built expected blob.
namespace BiosEditor;

static class ImageSwapMode
{
    public static int Run(string[] args)
    {
        bool listMode = args.Length > 0 && args[0] == "--imglist";
        try
        {
            string? romPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
            string? dumpDir = null, outPath = null;
            int? secOpt = null;
            bool allowJpeg = false;
            var pairs = new List<(int Slot, string File)>();
            int? pendingSlot = null;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].Equals("--allowjpeg", StringComparison.OrdinalIgnoreCase)) allowJpeg = true;
                else if (args[i].StartsWith("--dumpdir=", StringComparison.OrdinalIgnoreCase)) dumpDir = args[i][10..];
                else if (args[i].StartsWith("--out=", StringComparison.OrdinalIgnoreCase)) outPath = args[i][6..];
                else if (args[i].StartsWith("--sec=", StringComparison.OrdinalIgnoreCase)) secOpt = Convert.ToInt32(args[i][6..], 16);
                else if (args[i].StartsWith("--slot=", StringComparison.OrdinalIgnoreCase)) pendingSlot = int.Parse(args[i][7..]);
                else if (args[i].StartsWith("--file=", StringComparison.OrdinalIgnoreCase))
                {
                    if (pendingSlot == null) throw new Usage("--file= without a preceding --slot=N");
                    pairs.Add((pendingSlot.Value, args[i][7..]));
                    pendingSlot = null;
                }
            }
            if (romPath == null)
                throw new Usage(listMode
                    ? "--imglist <rom> [--sec=0xOFF] [--dumpdir=dir]"
                    : "--imgswap <rom> (--slot=N --file=img)... [--out=rom] [--sec=0xOFF] [--allowjpeg]");
            byte[] rom = RomContainer.Load(romPath);
            Console.WriteLine($"== {(listMode ? "ImgList" : "ImgSwap")}Mode: {Path.GetFileName(romPath)} ({rom.Length:N0} bytes) ==");

            var w0 = new FfWalker(rom);
            w0.ScanImage(Array.Empty<int>());

            if (listMode && secOpt == null)
            {
                // Full-ROM inventory: every decoded section. Sections Scan leaves empty get the
                // wrapper probe; images without a slot are counted per section.
                var seenInv = new HashSet<int>();
                int grand = 0, secWith = 0, missed = 0;
                foreach (var v in w0.Vols)
                    foreach (var f in v.Files)
                        foreach (var s in f.Sections)
                        {
                            if (s.Decoded == null || !seenInv.Add(s.Off)) continue;
                            List<ImageSwap.Slot> secSlots;
                            try { secSlots = ImageSwap.Scan(s.Decoded); }
                            catch (Exception ex) { Console.WriteLine($"   note: scan of sec 0x{s.Off:X8} failed: {ex.Message}"); continue; }
                            for (int i = 0; i < secSlots.Count; i++) secSlots[i].Idx = i;
                            var wrap = secSlots.Count == 0 ? TryWrapProbe(rom, s) : null;
                            int total = secSlots.Count + (wrap != null ? 1 : 0);
                            int left = CountUnslotted(s.Decoded, wrap != null ? new List<ImageSwap.Slot> { wrap } : secSlots);
                            missed += left;
                            if (total > 0 || left > 0)
                            {
                                string brk = total == 0 ? ""
                                    : $" [{string.Join(", ", secSlots.GroupBy(x => x.ModelName).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"))}{(wrap != null ? ", wrapper 1" : "")}]";
                                Console.WriteLine($"   sec 0x{s.Off:X8} dec {s.Decoded.Length:N0} B: {total} slot(s){brk}" +
                                    (left > 0 ? $" ({left} image(s) without a slot)" : ""));
                            }
                            if (total > 0) secWith++;
                            grand += total;
                            if (dumpDir != null && total > 0)
                            {
                                Directory.CreateDirectory(dumpDir);
                                foreach (var sl in secSlots) DumpSlotImage(dumpDir, $"sec{s.Off:X8}_{sl.Idx:D3}", sl);
                                if (wrap != null) DumpSlotImage(dumpDir, $"sec{s.Off:X8}_wrap", wrap);
                            }
                        }
                Console.WriteLine($"   TOTAL: {grand} slot(s) in {secWith} section(s)" + (missed > 0 ? $"; {missed} image(s) without a slot" : ""));
                Console.WriteLine("IMGLIST PASS");
                return 0;
            }

            FfSection? tsec = null;
            int bestSlots = -1;
            string selNote;
            if (secOpt != null)
            {
                var loc = w0.LocateSection(secOpt.Value) ?? throw new Usage($"--sec 0x{secOpt:X8}: no section found");
                tsec = loc.Sec;
                if (tsec.Decoded == null) { Console.Error.WriteLine("--sec section is not a decodable LZMA section"); return 3; }
                selNote = $" (payload 0x{tsec.Off + tsec.DataOffset:X8})";
            }
            else
            {
                // Default target: the section with the most image slots (the largest section can hold
                // none).
                var seen = new HashSet<int>();
                foreach (var v in w0.Vols)
                    foreach (var f in v.Files)
                        foreach (var s in f.Sections)
                        {
                            if (s.Decoded == null || !seen.Add(s.Off)) continue;
                            int n;
                            try { n = ImageSwap.Scan(s.Decoded).Count; }
                            catch (Exception ex) { Console.WriteLine($"   note: scan of sec 0x{s.Off:X8} failed: {ex.Message}"); continue; }
                            if (n > bestSlots) { bestSlots = n; tsec = s; }
                        }
                FfSection? wrapSec = null;
                if (bestSlots == 0)
                {
                    // Wrapper-content sections (standalone logos) are only considered when NO section
                    // yielded Scan slots.
                    var dedup = w0.Vols.SelectMany(v => v.Files).SelectMany(f => f.Sections)
                        .Where(s => s.Decoded != null).GroupBy(s => s.Off).Select(g => g.First());
                    foreach (var s in dedup)
                        if (TryWrapProbe(rom, s) != null) { wrapSec = s; break; }
                }
                if (bestSlots > 0) selNote = $" (image-rich: {bestSlots} slot(s))";
                else if (wrapSec != null) { bestSlots = 1; tsec = wrapSec; selNote = " (wrapper-content section)"; }
                else
                {
                    foreach (var v in w0.Vols)
                        foreach (var f in v.Files)
                            foreach (var s in f.Sections)
                                if (s.Decoded != null && (tsec == null || s.Decoded.Length > tsec.Decoded!.Length)) tsec = s;
                    selNote = " (largest - no section had image slots)";
                }
            }
            if (tsec?.Decoded == null) { Console.Error.WriteLine("no decoded LZMA section found"); return 3; }
            byte[] decoded = tsec.Decoded;
            Console.WriteLine($"   target sec 0x{tsec.Off:X8} size 0x{tsec.Size:X} decoded {decoded.Length:N0} B" + selNote);

            var swScan = System.Diagnostics.Stopwatch.StartNew();
            var slots = ImageSwap.Scan(decoded);
            swScan.Stop();
            if (slots.Count == 0)
            {
                var ts = ImageSwap.TryTargetSlot(rom, tsec.Off, decoded);
                if (ts != null)
                {
                    slots.Add(ts);
                    Console.WriteLine("   note: section content is a wrapper record (logo-type target) - 1 content-replacement slot");
                }
            }
            for (int i = 0; i < slots.Count; i++) slots[i].Idx = i;
            Console.WriteLine($"   scan: {slots.Count} image slot(s) in {swScan.ElapsedMilliseconds} ms");
            foreach (var s in slots)
                Console.WriteLine($"   [{s.Idx}] {s.Desc}");

            // Note images in other decoded sections, which this pass cannot swap. Dedup by offset: the
            // walker can reach a section by two paths.
            var notedSecs = new HashSet<int>();
            foreach (var v in w0.Vols)
                foreach (var f in v.Files)
                    foreach (var s in f.Sections)
                    {
                        if (s.Off == tsec.Off || s.Decoded == null || !notedSecs.Add(s.Off)) continue;
                        int nImg = CountUnslotted(s.Decoded, new List<ImageSwap.Slot>());
                        if (nImg > 0)
                            Console.WriteLine($"   note: sec 0x{s.Off:X8}: {nImg} image(s) outside the target (deferred - multi-target rebuild not wired)");
                    }

            if (dumpDir != null)
            {
                Directory.CreateDirectory(dumpDir);
                foreach (var s in slots) DumpSlotImage(dumpDir, $"slot{s.Idx:D3}", s);
            }

            if (listMode) { Console.WriteLine("IMGLIST PASS"); return 0; }

            // ---- imgswap: surgery per pair, routed by model.
            if (pairs.Count == 0) throw new Usage("--imgswap needs at least one (--slot=N --file=img) pair");
            var patches = new List<RomWriter.BlobPatch>();
            var splices = new Dictionary<int, SpliceEvent>();
            var logoWork = new Dictionary<int, (byte[] Orig, byte[] New)>();
            var swTotal = System.Diagnostics.Stopwatch.StartNew();
            int skipped = 0;
            foreach (var (slotIdx, file) in pairs)
            {
                if (slotIdx < 0 || slotIdx >= slots.Count)
                    throw new Usage($"--slot={slotIdx} out of range (0..{slots.Count - 1})");
                if (!File.Exists(file)) throw new Usage($"--file={file} not found");
                var slot = slots[slotIdx];
                byte[] img = File.ReadAllBytes(file);
                Console.WriteLine();
                Console.WriteLine($"   slot {slotIdx} <- {Path.GetFileName(file)} ({img.Length:N0} B, {ImageSwap.DetectKind(img, 0)})");
                ImageSwap.SwapOut so;
                try
                {
                    so = ImageSwap.Swap(slot, img, m => Console.WriteLine($"      {m}"), allowJpeg);
                }
                catch (ImageSwapInfeasibleException ex)
                {
                    // Format-infeasible: no lossless same-format fit and JPEG conversion is
                    // off (the default). Skip the pair - the slot keeps its factory image.
                    skipped++;
                    Console.WriteLine($"      SKIP: {ex.Message}");
                    Console.WriteLine("      WARNING: slot keeps its factory image (no lossless same-format fit; --allowjpeg converts to JPEG anyway)");
                    continue;
                }
                RouteSwapOut(so, slotIdx, patches, splices, logoWork);
                Console.WriteLine($"      => {so.Note}");
                if (so.GapFallback) Console.WriteLine("      WARNING: in-section gap - hardware-unverified framing");
            }
            swTotal.Stop();
            Console.WriteLine($"\n   surgery total: {swTotal.ElapsedMilliseconds:N0} ms - {patches.Count} patch(es), {splices.Count} splice(s), {logoWork.Count} content-replacement(s), {skipped} skipped");

            // ---- rebuild (blob target: splices + patches in one pass).
            var spliceList = splices.Values.OrderBy(e => e.Off).ToList();
            var swRe = System.Diagnostics.Stopwatch.StartNew();
            var rep = RomWriter.Rebuild(rom, tsec.Off, decoded, 0, spliceList, patches);
            swRe.Stop();
            var repMain = rep; // verify uses THIS report's size-field patches (rep is reassigned by the logo loop)
            foreach (var wv in rep.Warnings) Console.WriteLine($"   warn: {wv}");
            Console.WriteLine($"   rebuild {swRe.ElapsedMilliseconds:N0} ms; {rep.Desc}");
            if (!rep.Desc.Contains("GROWN"))
                Console.WriteLine("   (no shift: nothing after the target section moves)");
            else
                Console.WriteLine("   WARNING: GROWN+shift - bytes after the target section moved (FLOP-4F-class risk on boards with absolute refs past it)");

            // Logo targets: content-replacement rebuild over the rebuilt ROM. The logo section lies
            // before the blob, so its offset is still valid.
            foreach (var (logoSec, lv) in logoWork)
            {
                Console.WriteLine($"   content-replacement Rebuild @0x{logoSec:X8}: {lv.Orig.Length:N0} -> {lv.New.Length:N0} B");
                rep = RomWriter.Rebuild(rep.Rom, logoSec, lv.New, 0, new List<SpliceEvent>(), null);
                foreach (var wv in rep.Warnings) Console.WriteLine($"   warn: {wv}");
                Console.WriteLine($"   rebuild2: {rep.Desc}");
            }

            if (outPath == null)
            {
                string stem = Path.GetFileName(romPath); // FULL name — version-suffixed extensions (.F4b/.170) must survive
                outPath = Path.Combine(Path.GetDirectoryName(romPath) ?? ".", stem + ".imgswap.ROM");
            }
            File.WriteAllBytes(outPath, rep.Rom);
            Console.WriteLine($"   wrote {outPath} ({rep.Rom.Length:N0} bytes)");

            // ---- verify: re-walk the final ROM; the target must decode back to the expected
            // blob (pristine + patches + splices, assembled independently of RomWriter).
            var expected = (byte[])decoded.Clone();
            foreach (var pt in patches) Array.Copy(pt.Data, 0, expected, pt.Off, pt.Data.Length);
            long dTot = 0;
            foreach (var ev in spliceList) dTot += (long)ev.Next.Length - ev.Prev.Length;
            var exp2 = new byte[expected.Length + dTot];
            int src = 0, dst = 0;
            foreach (var ev in spliceList)
            {
                int copyLen = ev.Off - src;
                if (copyLen < 0) { Console.Error.WriteLine($"verify: splices out of order/overlapping at 0x{ev.Off:X8}"); return 2; }
                Array.Copy(expected, src, exp2, dst, copyLen);
                dst += copyLen;
                if (!ev.Prev.AsSpan().SequenceEqual(expected.AsSpan(ev.Off, ev.Prev.Length)))
                    Console.WriteLine($"   warn: splice 0x{ev.Off:X8} Prev != pristine bytes there (Materialize would skip it)");
                Array.Copy(ev.Next, 0, exp2, dst, ev.Next.Length);
                dst += ev.Next.Length;
                src = ev.Off + ev.Prev.Length;
            }
            Array.Copy(expected, src, exp2, dst, expected.Length - src);
            // Apply the size-field patches Rebuild reported. Their offsets are already post-splice, so
            // they go straight into exp2.
            foreach (var pf in repMain.PatchedFields)
            {
                if (pf.Off < 0 || pf.Off + pf.Len > exp2.Length)
                { Console.Error.WriteLine($"verify: patched field '{pf.What}' @0x{pf.Off:X8}+{pf.Len} outside the expected blob ({exp2.Length:N0} B)"); return 2; }
                Array.Copy(pf.Val, 0, exp2, pf.Off, pf.Len);
            }
            var w1 = new FfWalker(rep.Rom);
            var loc1 = w1.LocateSection(tsec.Off) ?? throw new InvalidOperationException("saved ROM: target section not found");
            if (loc1.Sec.Decoded == null) { Console.Error.WriteLine("saved ROM: target section failed to decode"); return 2; }
            bool same;
            if (logoWork.ContainsKey(tsec.Off))
            {
                // Content-replacement slot: its content is checked in the per-logo loop below, not
                // against exp2.
                same = true;
                Console.WriteLine("   VERIFY: target section is a content-replacement slot - compared against the new content below");
            }
            else
            {
                same = loc1.Sec.Decoded.AsSpan().SequenceEqual(exp2);
                if (same)
                    Console.WriteLine("   VERIFY OK: saved ROM decodes to the expected blob (pristine + patches + splices)");
                else
                {
                    Console.WriteLine("   VERIFY FAIL: saved ROM decodes to something else");
                    int fl = Math.Min(loc1.Sec.Decoded.Length, exp2.Length);
                    int fm = -1;
                    for (int k = 0; k < fl; k++) if (loc1.Sec.Decoded[k] != exp2[k]) { fm = k; break; }
                    Console.WriteLine($"      lengths: got {loc1.Sec.Decoded.Length:N0} vs expected {exp2.Length:N0}");
                    if (fm < 0) Console.WriteLine("      prefix identical to the shorter length - divergence is length-only");
                    else
                    {
                        Console.WriteLine($"      first mismatch @0x{fm:X8}: got 0x{loc1.Sec.Decoded[fm]:02X} vs expected 0x{exp2[fm]:02X}");
                        int c0 = Math.Max(0, fm - 12), c1 = Math.Min(fl, fm + 12);
                        Console.WriteLine("      got:      " + Convert.ToHexString(loc1.Sec.Decoded.AsSpan(c0, c1 - c0)));
                        Console.WriteLine("      expected: " + Convert.ToHexString(exp2.AsSpan(c0, c1 - c0)));
                        int mism = 0;
                        for (int k = fm; k < fl; k++) if (loc1.Sec.Decoded[k] != exp2[k]) mism++;
                        Console.WriteLine($"      {mism:N0} mismatching bytes in the common prefix");
                    }
                }
            }
            foreach (var (logoSec, lv) in logoWork)
            {
                var locL = w1.LocateSection(logoSec);
                if (locL == null || locL.Value.Sec.Decoded == null || !locL.Value.Sec.Decoded.AsSpan().SequenceEqual(lv.New))
                {
                    same = false;
                    Console.WriteLine($"   VERIFY FAIL: content-replacement sec 0x{logoSec:X8} decodes to something else");
                }
                else Console.WriteLine($"   VERIFY OK: content-replacement sec 0x{logoSec:X8}");
            }
            Console.WriteLine($"   ROM length: {rep.Rom.Length:N0} (input {rom.Length:N0}) {(rep.Rom.Length == rom.Length ? "PRESERVED" : "CHANGED")}");

            // diff confinement vs input
            long diffBytes = 0; int firstDiff = -1, lastDiff = -1; int runs = 0;
            int i0 = 0; int nn = Math.Min(rom.Length, rep.Rom.Length);
            while (i0 < nn)
            {
                if (rom[i0] != rep.Rom[i0])
                {
                    int j = i0;
                    while (j < nn && rom[j] != rep.Rom[j]) j++;
                    if (firstDiff < 0) firstDiff = i0;
                    lastDiff = j;
                    diffBytes += j - i0;
                    runs++;
                    i0 = j;
                }
                else i0++;
            }
            int secStart = tsec.Off, secEnd2 = tsec.Off + (int)tsec.Size;
            Console.WriteLine($"   diff vs input: {diffBytes:N0} B in {runs:N0} runs, [0x{firstDiff:X8}, 0x{lastDiff:X8})");
            if (firstDiff >= 0 && firstDiff >= secStart && lastDiff <= secEnd2)
                Console.WriteLine($"   confinement: OK - every diff byte lies inside the target section [0x{secStart:X8}, 0x{secEnd2:X8})");
            else if (firstDiff >= 0)
                Console.WriteLine("   confinement: diffs extend beyond the target section (splices move inner files, size fields sit outside, GROWN/shift)");

            Console.WriteLine($"   md5 in  {Md5(rom)}");
            Console.WriteLine($"   md5 out {Md5(rep.Rom)}");
            Console.WriteLine(same ? $"IMGSWAP PASS ({pairs.Count - skipped}/{pairs.Count} pairs swapped, {skipped} skipped)" : "IMGSWAP VERIFY FAIL");
            return same ? 0 : 2;
        }
        catch (Usage u)
        {
            Console.Error.WriteLine($"usage: {(args.Length > 0 && args[0] == "--imglist" ? "UEFIStudio --imglist <rom> [--sec=0xOFF] [--dumpdir=dir]" : "UEFIStudio --imgswap <rom> (--slot=N --file=img)... [--out=rom] [--sec=0xOFF] [--allowjpeg]")}  ({u.Message})");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex);
            return 3;
        }
    }

    // Route one swap (and its twins) by model:
    // - IsTargetContent -> content replacement (last wins per section)
    // - PrevRegion != null -> splice event (last wins per Off; live state accumulates earlier swaps)
    // - otherwise -> blob patch (last wins per Off)
    // The GUI does the same in ImageQueue.
    public static void RouteSwapOut(ImageSwap.SwapOut so, int slotIdx,
        List<RomWriter.BlobPatch> patches, Dictionary<int, SpliceEvent> splices,
        Dictionary<int, (byte[] Orig, byte[] New)> logoWork)
    {
        if (so.Slot.IsTargetContent)
        {
            logoWork[so.Slot.BlobOff] = (so.Slot.Content, so.NewContent);
            return;
        }
        if (so.PrevRegion != null)
        {
            splices[so.Off] = new SpliceEvent { Off = so.Off, Prev = so.PrevRegion, Next = so.NewContent, Desc = $"image slot {slotIdx} ({so.Slot.ModelName})" };
            foreach (var ex in so.Extras)
                splices[ex.Off] = new SpliceEvent { Off = ex.Off, Prev = ex.PrevRegion!, Next = ex.NewContent, Desc = $"image slot {slotIdx} twin ({ex.Slot.ModelName})" };
            return;
        }
        var patch = new RomWriter.BlobPatch { Off = so.Off, Data = so.Data, Seq = so.Seq, What = $"image slot {slotIdx} ({so.Slot.ModelName} {so.Slot.KindName} {so.Slot.Width}x{so.Slot.Height})" };
        int dup = patches.FindIndex(p => p.Off == patch.Off);
        if (dup >= 0) patches[dup] = patch; else patches.Add(patch);
    }

    // Wrapper probe: TryTargetSlot without the throw-noise (inventory/picker second tier).
    static ImageSwap.Slot? TryWrapProbe(byte[] rom, FfSection s)
    {
        try { return ImageSwap.TryTargetSlot(rom, s, s.Decoded!); }
        catch { return null; }
    }

    // Write one slot's trimmed original image; extension from the slot kind (DIB slots dump
    // as .bmp - ImageBytes synthesizes the BMP file header so every viewer can open them).
    static void DumpSlotImage(string dir, string namePrefix, ImageSwap.Slot s)
    {
        byte[] img = s.ImageBytes();
        string ext = s.Kind switch { ImageSwap.ImgKind.Jpeg => ".jpg", ImageSwap.ImgKind.Png => ".png", ImageSwap.ImgKind.Gif => ".gif", ImageSwap.ImgKind.Bmp => ".bmp", ImageSwap.ImgKind.Dib => ".bmp", _ => ".bin" };
        string p = Path.Combine(dir, $"{namePrefix}{ext}");
        File.WriteAllBytes(p, img);
        Console.WriteLine($"   dumped {p} ({img.Length:N0} B)");
    }

    // Images in a decoded section that no slot in `slots` covers, including those in nested compressed
    // sections.
    static int CountUnslotted(byte[] d, List<ImageSwap.Slot> slots, int depth = 0)
    {
        var covered = new List<(int Lo, int Hi)>();
        foreach (var s in slots)
        {
            if (s.Model == ImageSwap.SlotModel.RawRecord) covered.Add((s.BlobOff, s.BlobOff + 5 + s.ImgLen));
            else if (ReferenceEquals(s.Content, d)) covered.Add((s.ImgOff, s.ImgOff + s.ImgLen));
        }
        int n = ImageSwap.FindImages(d).Count(im => !covered.Any(c => im.Off < c.Hi && c.Lo < im.End));
        if (depth >= 4) return n;

        // Sections Scan decoded: reuse their content. The rest come from the walker.
        var done = new HashSet<int>();
        foreach (var g in slots.Where(s => s.SecEnd > 0 && !ReferenceEquals(s.Content, d)).GroupBy(s => s.BlobOff))
        {
            done.Add(g.Key);
            n += CountUnslotted(g.First().Content, g.ToList(), depth + 1);
        }
        var none = new List<ImageSwap.Slot>();
        foreach (var s in NestedSections(d))
            if (s.Decoded != null && done.Add(s.Off)) n += CountUnslotted(s.Decoded, none, depth + 1);
        return n;
    }

    static IEnumerable<FfSection> NestedSections(byte[] d)
    {
        var w = new FfWalker(d);
        w.ScanImage(Array.Empty<int>());
        if (w.Vols.Count > 0) return w.Vols.SelectMany(v => v.Files).SelectMany(f => f.Sections).ToList();
        try { return w.WalkFileSections(0, 0, (uint)d.Length); }   // bare sections, no volume
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException) { return Array.Empty<FfSection>(); }
    }

    static string Md5(byte[] d) => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(d)).ToLowerInvariant();
}