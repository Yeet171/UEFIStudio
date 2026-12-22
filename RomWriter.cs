// RomWriter.cs — Phase-3 write-back: rebuild the FULL ROM image after HII edits.
//
// Pipeline (Rebuild):
//   1. Discover the target LZMA section in the original ROM (FfWalker.LocateSection).
//   2. Place the editor's work blob back into the decoded section blob at decOff
//      (the editor may be bound to a carved inner file, e.g. the Setup file, or to
//      the whole decoded blob - decOff==0 then).
//   3. Materialize suppression splices (work coords + decOff -> blob coords).
//   4. Walk the reconstructed blob as the inner FV (FfWalker.WalkInnerFv: +0x10 first,
//      scanned fallback for Z97Ex4-class blobs); attribute every acted splice event to
//      the inner file/section whose range contains it.
//   5. Patch size fields in the materialized blob: inner FvLen, ext-hdr ExtSize fields
//      preceding a volume, every inner file Size, every inner section Size. Output
//      coordinate mapping:
//         outOff(Y) = Y + sum(delta_e for acted events with e.Off <= Y)
//      (exact for surviving bytes; proven against Splicer.Materialize's invariant
//      ms.Length - pos == sum(deltas). Deletes at e.Off <= Y shift everything after
//      them left; inserts shift right. Field-intersection guard throws if an event
//      would split a field's own bytes.)
//   6. Re-encode the blob with the ORIGINAL section's props/dict (Lzma7zEnc
//      re-frames [props][dict][usize][stream]). Marked encode first when it fits the
//      original payload region (gap mode); unmarked fallback for exact-fit/growth.
//      Tier 0 (checked before any of this): VERBATIM no-edit - empty events + empty
//      patches + work blob byte-identical to the factory decode => the input image is
//      returned unchanged (zero movement on any board, encoder-fidelity-independent).
//   7. Rebuild the outer FV body: files before the target verbatim; target file with
//      patched Size + patched section header + new payload; in GAP MODE the Size fields
//      keep their ORIGINAL values and the payload shortfall becomes a fill-byte gap up
//      to the old section end, so nothing after the target moves (hardware-proven: the
//      Z890's vendor tables hold absolute u32 refs into the file AFTER the LZMA section;
//      shifting it left when the stream shrank broke 8 of them -> POST 4F hang). In
//      growth mode the old size-patch + right-shift logic applies. Files after verbatim,
//      Align8 pads and free-space fill with the image's actual fill byte (0xFF here),
//      FV header copied VERBATIM (this ROM's FV checksums do not match the standard
//      algorithm - never recompute), everything outside the FV verbatim.
//
// Invariants enforced: image length preserved (body fills exactly to vol.Vend),
// Materialize net delta == sum of acted event deltas, target file Off unchanged in
// the output (all preceding bytes are verbatim), section payload == framing+stream.

namespace BiosEditor;

static class RomWriter
{
    /// <summary>Same-region replacement inside the decoded blob (e.g. image-swap surgery:
    /// new framed payload bytes at the section's PayOff). Off is in ORIGINAL blob coordinates
    /// (as scanned on the pristine decoded blob); Rebuild translates it through the acted
    /// splice deltas. Applied AFTER splice materialize and size-field patching; length-
    /// invariant surgery keeps every offset valid, but shorter patches are allowed (the region
    /// tail keeps its old bytes - usize-capped decoders never read past usize).</summary>
    public sealed class BlobPatch
    {
        public int Off;
        public byte[] Data = Array.Empty<byte>();
        public string What = "";
        public int Seq;   // ImageSwap.Swap sequence number - callers dedup same-Off patches last-wins by Seq
                          // (two store-record swaps share one parent section -> one PayOff; the last
                          // patch's re-encoded stream carries every accumulated record change)
    }

    public sealed class Report
    {
        public byte[] Rom = Array.Empty<byte>();
        public byte[] Blob = Array.Empty<byte>();       // materialized + size-patched decoded blob
        public int SecOff;
        public int DecOff;
        public uint OrigSecSize, NewSecSize;
        public uint OrigFileSize, NewFileSize;
        // True when gap/exact mode kept the ORIGINAL section+file Size fields (actual span
        // = payload+gap+endmark = original size); false on the GROWN+shift path where the
        // fields track the new payload length. Verify paths use this to compute the expected
        // field values mode-independently.
        public bool SizeFieldsKept;
        public int OrigPayloadLen, FramedLen;
        public int Splices, ActedSplices;
        public int InnerPatchedFiles, InnerPatchedSections;
        public bool InnerFv;
        // Size-field patches applied in step 5 (inner file/section Size, FvLen, ext-hdr
        // ExtSize), with offsets ALREADY in output (post-splice) coordinates. Exposed so
        // verify paths can complete an independently assembled expected blob.
        public readonly List<(int Off, int Len, byte[] Val, string What)> PatchedFields = new();
        // Gap-preserving tail (mixed free space): the factory gap after the last walked file
        // was neither all-FF nor all-00 (ASRock X99: 6.4 MB of FF with a 153-byte _FIT_ island
        // at 0xDF0000). The writer then preserves the gap TAIL verbatim - growth eats the gap
        // from its front (validated pure fill), islands keep their absolute addresses, image
        // length and every byte from the (shrunk) gap start to Vend are factory-identical.
        public bool GapPreserved;
        public int GapStart, GapLen;
        public readonly List<string> Warnings = new();
        public string Desc = "";
    }

    sealed class Acted
    {
        public int Off, Delta, PrevLen;
    }

    // ROM-save re-encode capability: a GUID-defined type-02 section with an LZMA/HP/MS
    // GUID, or a type-01 Compressed section whose ctype decode succeeded (codec "AMI-LZMA"
    // = 13-byte AMI LZMA framing, or "TIANO"/"EFI11" = 8-byte Tiano/EFI1.1 framing).
    // AMD-Zlib, LZMAF86 and RAW sections have no re-encode support yet.
    public static bool ReEncodable(byte[] rom, FfSection sec)
    {
        if (sec.Decoded == null) return false;
        if (sec.Type == 0x01) return sec.Codec == "AMI-LZMA" || sec.Codec == "TIANO" || sec.Codec == "EFI11";
        return sec.Type == 0x02 && sec.Guid != null
            && (FfConst.GuidAt(rom, sec.Off + sec.HdrSize, FfConst.LzmaGuid)
                || FfConst.GuidAt(rom, sec.Off + sec.HdrSize, FfConst.LzmaHpGuid)
                || FfConst.GuidAt(rom, sec.Off + sec.HdrSize, FfConst.LzmaMsGuid));
    }

    public static Report Rebuild(byte[] rom, int secOff, byte[] work, int decOff, List<SpliceEvent> evs, List<BlobPatch>? patches = null)
    {
        var rep = new Report { SecOff = secOff, DecOff = decOff, Splices = evs.Count };

        // -- 1. discover target section in the original ROM.
        var rw = new FfWalker(rom);
        var loc = rw.LocateSection(secOff)
            ?? throw new InvalidOperationException($"no FFS section covering ROM offset 0x{secOff:X8} (walked {rw.Vols.Count} volumes)");
        var vol = loc.Vol; var file = loc.File; var sec = loc.Sec;
        if (sec.Off != secOff)
            rep.Warnings.Add($"secOff 0x{secOff:X8} lies inside section 0x{sec.Off:X8}; using the section start");
        if (!ReEncodable(rom, sec))
            throw new InvalidOperationException(
                $"section 0x{sec.Off:X8} is not re-encodable (type={sec.Type:X2}, codec={sec.Codec ?? "-"}) - ROM save supports GUID LZMA/HP/MS sections and Compressed sections with ctype=1 (Tiano/EFI1.1) or ctype=2 (AMI LZMA)");
        if (sec.Decoded == null)
            throw new InvalidOperationException($"section 0x{sec.Off:X8}: decode failed - cannot rebuild");
        byte[] decoded = sec.Decoded;
        // Tiano/EFI1.1 sections carry an 8-byte framing {packedSize, dataSize} at the
        // payload instead of the 13-byte AMI LZMA header (props/dic/usize). The codec
        // strings come from the decode-side algorithm resolution (Decompress maps
        // AlgorithmEfi11 -> "EFI11", everything else -> "TIANO") and map 1:1 back onto
        // Tiano.Pack's algorithm argument, so re-packing with it reproduces the decode.
        bool tiano = sec.Codec == "TIANO" || sec.Codec == "EFI11";
        int pay = sec.Off + sec.DataOffset;
        int secEnd = sec.Off + (int)sec.Size;
        int payFloor = tiano ? 8 : 13;
        if (pay + payFloor > secEnd)
            throw new InvalidOperationException($"section 0x{sec.Off:X8}: payload truncated (DataOffset={sec.DataOffset}, size=0x{sec.Size:X})");
        byte props = 0; uint dic = 0; int lc = 0, lp = 0, pb = 0;
        if (!tiano)
        {
            props = rom[pay];
            dic = (uint)rom[pay + 1] | ((uint)rom[pay + 2] << 8) | ((uint)rom[pay + 3] << 16) | ((uint)rom[pay + 4] << 24);
            lc = props % 9; lp = (props / 9) % 5; pb = props / 45;
        }
        int origPayloadLen = (int)sec.Size - sec.DataOffset;
        rep.OrigSecSize = sec.Size; rep.OrigFileSize = file.Size; rep.OrigPayloadLen = origPayloadLen;

        // -- 2. place the work blob back into the decoded blob.
        // Content-replacement (Gigabyte logo): decOff==0 with a work length DIFFERENT from
        // the decoded blob means the work IS the entire new blob - the section content is a
        // single wrapper record (not an FV), so no inner size-field patching applies.
        byte[] full;
        if (decOff == 0 && work.Length != decoded.Length)
        {
            full = (byte[])work.Clone();
        }
        else
        {
            // ASSUMPTION: work.Length == the carved region's original length. HiiEditorForm's
            // ApplyEdit overwrites in place and never resizes _work, so this holds for every
            // GUI-reachable state. If resizing edits are ever added, extend this to a 3-piece
            // re-span AND shift-patch the inner FFS size fields between the edit and blob end.
            if (decOff < 0 || decOff + work.Length > decoded.Length)
                throw new InvalidOperationException($"decOff 0x{decOff:X8} + work {work.Length:N0} B exceeds decoded blob {decoded.Length:N0} B");
            full = new byte[decoded.Length];
            Array.Copy(decoded, full, decoded.Length);
            Array.Copy(work, 0, full, decOff, work.Length);
        }

        // -- 2b. VERBATIM no-edit fallback: when the caller changed nothing (no splice events,
        // no blob patches, and the placed work blob is byte-identical to the factory decode),
        // the correct rebuild is the input image itself. Zero movement guaranteed on ANY board
        // regardless of encoder fidelity - e.g. Z97Ex4-class boards (dic=0x00800000) whose
        // factory stream the C# port cannot reproduce byte-exactly (+7.5 KB on a pure no-edit
        // re-encode would otherwise GROWN+shift everything past the target file).
        if (evs.Count == 0 && (patches == null || patches.Count == 0)
            && full.Length == decoded.Length && full.AsSpan().SequenceEqual(decoded))
        {
            rep.Rom = (byte[])rom.Clone();
            rep.Blob = (byte[])decoded.Clone();
            rep.NewSecSize = sec.Size;
            rep.NewFileSize = file.Size;
            rep.SizeFieldsKept = true;
            rep.Desc = $"sec 0x{sec.Off:X8} payload {origPayloadLen:N0}->{origPayloadLen:N0} [verbatim no-edit] " +
                       $"file 0x{file.Off:X8} size {file.Size:N0}, 0/0 splices acted, no re-encode, zero movement by construction";
            return rep;
        }

        // -- 3. materialize splices (work coords shifted into blob coords).
        var shifted = new List<SpliceEvent>(evs.Count);
        foreach (var e in evs)
            shifted.Add(new SpliceEvent { Off = e.Off + decOff, Prev = e.Prev, Next = e.Next, Desc = e.Desc });
        var (blob, matWarns) = Splicer.Materialize(full, shifted, out var outOffs);
        foreach (var w in matWarns) rep.Warnings.Add("materialize: " + w);

        var acted = new List<Acted>();
        long netDelta = 0;
        for (int i = 0; i < shifted.Count; i++)
        {
            if (outOffs[i] < 0) continue; // skipped by Materialize (overlap / prev mismatch)
            int d = shifted[i].Next.Length - shifted[i].Prev.Length;
            acted.Add(new Acted { Off = shifted[i].Off, Delta = d, PrevLen = shifted[i].Prev.Length });
            netDelta += d;
        }
        rep.ActedSplices = acted.Count;
        acted.Sort((a, b) => a.Off.CompareTo(b.Off)); // OutOff binary-searches this order
        if ((long)blob.Length - full.Length != netDelta)
            throw new InvalidOperationException($"Materialize net {blob.Length - full.Length:+#;-#;0} != sum of acted event deltas {netDelta:+#;-#;0}");

        // -- 4. inner FV walk (structure in ORIGINAL coordinates) + attribution.
        var patchOff = new List<int>();     // output offsets of patched size fields
        var patchLen = new List<int>();
        var patchVal = new List<byte[]>();
        var patchWhat = new List<string>();
        // Deferred inner-file data-checksum tasks (applied AFTER the 5b blob patches: a
        // patch region can overwrite body bytes, so the sums must run on the final blob).
        var innerCksum = new List<(FfFile F, long NewSize, int Rule)>();

        void AddPatch(int origOff, int len, byte[] val, string what)
        {
            // Guard: no acted event may split the field's own bytes.
            foreach (var a in acted)
            {
                bool hits = a.PrevLen > 0
                    ? a.Off < origOff + len && a.Off + a.PrevLen > origOff   // delete range overlaps field
                    : a.Off > origOff && a.Off < origOff + len;              // insert strictly inside field
                if (hits)
                    throw new InvalidOperationException(
                        $"splice event @0x{a.Off:X8} ({(a.PrevLen > 0 ? "delete" : "insert")}) intersects {what} at 0x{origOff:X8} ({len} B) - field would be split");
            }
            int oo = OutOff(origOff, acted);
            patchOff.Add(oo);
            patchLen.Add(len);
            patchVal.Add(val);
            patchWhat.Add(what);
            rep.PatchedFields.Add((oo, len, val, what));
        }

        var (ivol, innerFvOff) = FfWalker.WalkInnerFv(full); // +0x10 first; Z97Ex4-class blobs scan
        bool inner = ivol != null && ivol.Files.Count > 0;
        rep.InnerFv = inner;
        if (!inner)
        {
            rep.Warnings.Add("decoded blob has no walkable inner FV (+0x10 or scanned) - inner size fields not patched");
        }
        else
        {
            // Flatten the inner structure: embedded-volume files/nested volumes included
            // (their offsets are absolute blob coordinates, so range checks just work).
            var allVols = new List<FfVolume>();
            var allFiles = new List<FfFile>();
            void Collect(FfVolume? v)
            {
                if (v == null) return;
                allVols.Add(v);
                foreach (var f in v.Files) { allFiles.Add(f); if (f.EmbeddedVol != null) Collect(f.EmbeddedVol); }
            }
            Collect(ivol);

            // FvLen fields (walker convention: FvLength at voff+0x20): each volume's field
            // covers [Off, Off+fieldValue); every acted event inside that span grows/shrinks it.
            // (For the top volume this equals blob.Length - Off, since its span covers the blob.)
            foreach (var v in allVols)
            {
                long fv = ReadLe64(full, v.Off + 0x20);
                long d = 0;
                foreach (var a in acted)
                    if (a.Off >= v.Off && a.Off < v.Off + fv) d += a.Delta;
                if (d != 0) AddPatch(v.Off + 0x20, 8, LeBytes(fv + d, 8), $"FvLen @0x{v.Off + 0x20:X8}");
            }

            // Extended section header immediately preceding a volume (u24 0xFFFFFF MARKER at
            // v.Off-8, type at v.Off-5, ExtSize u32 at v.Off-4): its ExtSize covers
            // [extStart, extStart+ExtSize), which includes this volume's whole span, so the
            // delta rule is ExtSize += d. (Gigabyte F4b blob2: rec2 @0x08 ExtSize = 8+FvLen =
            // 0x1D0B008 - u32-sized, far beyond the u24 marker's own range.)
            foreach (var v in allVols)
            {
                if (v.Off < 8) continue;
                if (full[v.Off - 8] != 0xFF || full[v.Off - 7] != 0xFF || full[v.Off - 6] != 0xFF) continue;
                long fv = ReadLe64(full, v.Off + 0x20);
                long d = 0;
                foreach (var a in acted)
                    if (a.Off >= v.Off && a.Off < v.Off + fv) d += a.Delta;
                if (d == 0) continue;
                long es = ReadLe32(full, v.Off - 4);
                if (es + d < 0 || es + d > 0xFFFFFFFF)
                    throw new InvalidOperationException($"ext-hdr ExtSize @0x{v.Off - 4:X8}: patched size {es + d} out of u32 range");
                AddPatch(v.Off - 4, 4, LeBytes(es + d, 4), $"ext-hdr ExtSize @0x{v.Off - 4:X8}");
            }

            var fileDelta = new Dictionary<int, long>();
            var secDelta = new Dictionary<int, long>();
            int unattributed = 0;
            foreach (var a in acted)
            {
                FfFile? ff = null;
                foreach (var f in allFiles)
                    if (a.Off >= f.Off && a.Off < f.Off + (int)f.Size) { ff = f; break; }
                if (ff == null) { unattributed++; continue; } // gap / free space: position shift only
                fileDelta[ff.Off] = fileDelta.TryGetValue(ff.Off, out long fd) ? fd + a.Delta : a.Delta;
                FfSection? ss = null;
                foreach (var s in ff.Sections)
                    if (a.Off >= s.Off && a.Off < s.Off + (int)s.Size) { ss = s; break; }
                if (ss != null) secDelta[ss.Off] = secDelta.TryGetValue(ss.Off, out long sd) ? sd + a.Delta : a.Delta;
                // else: event sits in an inter-section gap inside the file - the file Size absorbs it
            }
            if (unattributed > 0)
                rep.Warnings.Add($"{unattributed} splice event(s) not inside any inner file (gap/free space) - position shift only");

            foreach (var f in allFiles)
            {
                if (!fileDelta.TryGetValue(f.Off, out long d) || d == 0) continue;
                long nv = (long)f.Size + d;
                if (nv < 0 || nv > 0xFFFFFFFF) throw new InvalidOperationException($"inner file 0x{f.Off:X8}: patched size {nv} out of range");
                if (f.HdrSize != 24 && f.HdrSize != 28 && f.HdrSize != 32)
                    throw new InvalidOperationException($"inner file 0x{f.Off:X8}: unexpected HdrSize {f.HdrSize}");
                int so = f.HdrSize == 24 ? 20 : 24, sn = f.HdrSize == 24 ? 3 : (f.HdrSize == 28 ? 4 : 8);
                // Scratch copy of the FACTORY header: FileIcRule validates against
                // pre-patch bytes, then the Size patch lands here too, then FileIcFix
                // recomputes the lo byte (hi byte stays factory - see FileIcRule).
                byte[] fhdr = new byte[f.HdrSize];
                Array.Copy(full, f.Off, fhdr, 0, f.HdrSize);
                int icRule = FileIcRule(fhdr, f.HdrSize);
                WriteLe(fhdr, so, nv, sn);
                AddPatch(f.Off + so, sn, fhdr[so..(so + sn)], $"inner file Size @0x{f.Off + so:X8}");
                if (icRule > 0)
                {
                    FileIcFix(fhdr, f.HdrSize, icRule);
                    AddPatch(f.Off + 16, 1, new[] { fhdr[16] }, $"inner file IC lo @0x{f.Off + 16:X8}");
                }
                else
                    rep.Warnings.Add($"inner file 0x{f.Off:X8}: IntegrityCheck lo NOT recomputed - no rule reproduces the factory value");
                // Data checksum (hdr+0x11) task - the file's body grew/shrank or its content
                // changed via materialized splices, so the stored complement is stale. Rule
                // validated against the pre-materialize bytes in `full`; applied post-5b.
                if ((f.Attr & 0x40) != 0)
                {
                    int tRule = DataCksumRule(full[f.Off + 0x11], full, f.Off + f.HdrSize, (int)f.Size - f.HdrSize);
                    if (tRule >= 0) innerCksum.Add((f, nv, tRule));
                    else rep.Warnings.Add($"inner file 0x{f.Off:X8}: data checksum NOT recomputed - no rule reproduces the factory value");
                }
                rep.InnerPatchedFiles++;
            }
            foreach (var f in allFiles)
                foreach (var s in f.Sections)
                {
                    if (!secDelta.TryGetValue(s.Off, out long d) || d == 0) continue;
                    long nv = (long)s.Size + d;
                    if (nv < 0 || nv > 0xFFFFFF) throw new InvalidOperationException($"inner section 0x{s.Off:X8}: patched size {nv} out of range");
                    if (s.HdrSize == 4) AddPatch(s.Off, 3, LeBytes(nv, 3), $"inner section Size @0x{s.Off:X8}");
                    else if (s.HdrSize == 8) AddPatch(s.Off + 4, 4, LeBytes(nv, 4), $"inner section Size @0x{s.Off + 4:X8}");
                    else throw new InvalidOperationException($"inner section 0x{s.Off:X8}: unexpected HdrSize {s.HdrSize}");
                    rep.InnerPatchedSections++;
                }
        }

        // -- 5. apply patches (sorted, non-overlapping).
        if (patchOff.Count > 0)
        {
            var order = Enumerable.Range(0, patchOff.Count).OrderBy(i => patchOff[i]).ToArray();
            int prevEnd = -1;
            foreach (int i in order)
            {
                if (patchOff[i] < prevEnd)
                    throw new InvalidOperationException($"patched fields overlap at output 0x{patchOff[i]:X8} ({patchWhat[i]})");
                prevEnd = patchOff[i] + patchLen[i];
            }
            foreach (int i in order) Array.Copy(patchVal[i], 0, blob, patchOff[i], patchLen[i]);
        }

        // -- 5b. blob-level patches (image-swap surgery): region replacements applied after
        // splice materialize + size patching. Patch offsets are ORIGINAL coordinates (the
        // scanner ran on the pristine decoded blob), so each is translated through OutOff
        // like every other size field. Length-invariant patches keep all offsets valid;
        // shorter ones leave the region tail's old bytes in place (gap semantics).
        if (patches != null && patches.Count > 0)
        {
            var ptrans = new List<(int OutOff, BlobPatch Pt)>();
            foreach (var pt in patches)
            {
                if (pt.Off < 0 || pt.Off + pt.Data.Length > full.Length)
                    throw new InvalidOperationException(
                        $"blob patch '{pt.What}' @0x{pt.Off:X8}+{pt.Data.Length:N0} outside original blob {full.Length:N0} B");
                // Same split guard as AddPatch: an acted delete overlapping the region (or an
                // insert strictly inside it) would mean materialize already reshaped these bytes.
                foreach (var a in acted)
                {
                    bool hits = a.PrevLen > 0
                        ? a.Off < pt.Off + pt.Data.Length && a.Off + a.PrevLen > pt.Off
                        : a.Off > pt.Off && a.Off < pt.Off + pt.Data.Length;
                    if (hits)
                        throw new InvalidOperationException(
                            $"splice event @0x{a.Off:X8} ({(a.PrevLen > 0 ? "delete" : "insert")}) intersects blob patch '{pt.What}' at 0x{pt.Off:X8} ({pt.Data.Length:N0} B) - region would be split");
                }
                int oo = OutOff(pt.Off, acted);
                if (oo + pt.Data.Length > blob.Length)
                    throw new InvalidOperationException(
                        $"blob patch '{pt.What}' shifted to 0x{oo:X8}+{pt.Data.Length:N0} outside blob {blob.Length:N0} B");
                ptrans.Add((oo, pt));
            }
            var porder = ptrans.OrderBy(t => t.OutOff).ToList();
            for (int i = 1; i < porder.Count; i++)
                if (porder[i].OutOff < porder[i - 1].OutOff + porder[i - 1].Pt.Data.Length)
                    throw new InvalidOperationException($"blob patches overlap: '{porder[i - 1].Pt.What}' and '{porder[i].Pt.What}'");
            foreach (var (oo, pt) in ptrans) Array.Copy(pt.Data, 0, blob, oo, pt.Data.Length);
        }

        // Inner-file data checksums on the FINAL blob content (post-5b - a blob patch may have
        // overwritten body bytes since the step-4 validation). Offsets are output coordinates:
        // the header sits at OutOff(f.Off) and the (new-size) body follows it.
        foreach (var (f, nv, rule) in innerCksum)
        {
            int hOut = OutOff(f.Off, acted);
            int ckLen = (int)nv - f.HdrSize - (rule == 1 ? 2 : 0);
            if (hOut < 0 || hOut + nv > blob.Length || ckLen < 0)
                throw new InvalidOperationException($"inner file 0x{f.Off:X8}: data-checksum range out of blob (header 0x{hOut:X8}, new size {nv}, body {ckLen})");
            blob[hOut + 0x11] = Cksum8(blob, hOut + f.HdrSize, ckLen);
        }

        // -- 6. re-encode with the original framing parameters.
        // Lzma7zEnc = port of 7-Zip 26.02's LZMA1 optimal parser (algo=1, fb=32, mc=32,
        // btMode=1, 4-byte hash, lc/lp/pb/dic from the section header).
        // Verified byte-exact vs factory payload on ASUS X670E CAP and ASRock Z890 BIOS.ROM;
        // a no-edit save therefore reproduces the original section size exactly.
        //
        // Payload sizing strategy (hardware-verified on Z890 OCF, 2026-12-19):
        //   a) Encode WITH end marker first. If it fits the original payload region
        //      (framed.Length <= origPayloadLen) -> GAP MODE: section/file Size fields keep
        //      their original values, the shortfall becomes a fill-byte gap after the stream,
        //      and nothing after the target section moves. The end marker matters: a decoder
        //      reading past usize stops cleanly at the marker instead of decoding the gap
        //      (E3 "FLOP-unshift.ROM" boots; an unmarked stream + gap decodes the gap as
        //      garbage under an uncapped model).
        //   b) Marked doesn't fit (only when the unmarked stream is within ~6 B of exact -
        //      i.e. no-edit saves): re-encode WITHOUT marker. Exact fit keeps no-edit saves
        //      byte-identical to factory; a sub-exact fit in this tiny window uses an
        //      unmarked gap (hardware-unverified - flagged with a warning).
        //   c) Neither fits -> try the python liblzma fallback (OuterPy): compresses better
        //      (~34 KB on the Z890), end-marked; if it fits -> GAP MODE, zero movement.
        //      V12b (python outer + FF gap, everything else stock) BOOTED purple on Z890.
        //   d) Python fails/absent -> the stream GREW: unmarked stream, old size-patch +
        //      shift path (FLOP-4F risk on boards with absolute refs past the section).
        // Tiano/EFI1.1 sections take the separate branch below: Tiano.Pack (verified port
        // of tiano.cpp's packer - byte-identical to the factory streams and to the
        // TianoCompress.exe oracle), no end-marker cascade, no python fallback.
        byte[] framed;
        bool marked, gap;
        string encNote = "";
        if (tiano)
        {
            int alg = sec.Codec == "EFI11" ? Tiano.AlgorithmEfi11 : Tiano.AlgorithmTiano;
            framed = Tiano.Pack(blob, alg);
            long ps = framed[0] | ((long)framed[1] << 8) | ((long)framed[2] << 16) | ((long)framed[3] << 24);
            long ds = framed[4] | ((long)framed[5] << 8) | ((long)framed[6] << 16) | ((long)framed[7] << 24);
            if (ps != framed.Length - 8) throw new InvalidOperationException($"Tiano encoder packedSize {ps:N0} != stream {framed.Length - 8:N0}");
            if (ds != blob.Length) throw new InvalidOperationException($"Tiano encoder dataSize {ds:N0} != blob {blob.Length:N0}");
            // The 8-byte header self-sizes the stream: a decoder stops at dataSize and
            // never reads a gap, so no end marker exists or is needed.
            marked = true;
            gap = framed.Length <= origPayloadLen;
        }
        else
        {
            byte[] framedM = Lzma7zEnc.Encode(blob, 0, blob.Length, lc, lp, pb, dic, writeEndMark: true, numThreads: Lzma7zEnc.MtThreads);
            marked = framedM.Length <= origPayloadLen;
            framed = marked ? framedM : Lzma7zEnc.Encode(blob, 0, blob.Length, lc, lp, pb, dic, writeEndMark: false, numThreads: Lzma7zEnc.MtThreads);
            gap = framed.Length <= origPayloadLen;
            if (!gap)
            {
                if (OuterPy.TryEncode(blob, lc, lp, pb, dic, origPayloadLen, out byte[] framedPy, out string pyNote))
                {
                    framed = framedPy; marked = true; gap = true; encNote = ", python";
                    rep.Warnings.Add($"outer stream via {pyNote} - C# encoder did not fit the payload region");
                }
            }
        }
        if (framed.Length < (tiano ? 8 : 13)) throw new InvalidOperationException($"encoder output too short ({framed.Length} B)");
        if (!tiano)
        {
            if (framed[0] != props) rep.Warnings.Add($"encoder props 0x{framed[0]:X2} != original 0x{props:X2}");
            uint dic2 = (uint)framed[1] | ((uint)framed[2] << 8) | ((uint)framed[3] << 16) | ((uint)framed[4] << 24);
            if (dic2 != dic) rep.Warnings.Add($"encoder dict 0x{dic2:X8} != original 0x{dic:X8}");
            long usz2 = 0; for (int i = 12; i >= 5; i--) usz2 = (usz2 << 8) | framed[i];
            if (usz2 != blob.Length) throw new InvalidOperationException($"encoder usize {usz2:N0} != blob {blob.Length:N0}");
        }
        if (gap && !marked && framed.Length < origPayloadLen)
            rep.Warnings.Add($"unmarked stream {origPayloadLen - framed.Length:N0} B short of the payload region - gap without end marker (hardware-unverified window)");
        int newSecSize = gap ? (int)sec.Size : (int)sec.Size - origPayloadLen + framed.Length;
        if (newSecSize < sec.DataOffset + (tiano ? 8 : 13)) throw new InvalidOperationException($"new section size {newSecSize} below payload floor");
        rep.NewSecSize = (uint)newSecSize; rep.FramedLen = framed.Length; rep.SizeFieldsKept = gap;

        // -- 7. outer FV rebuild.
        // Fill byte: the image's actual free-space byte after the last walked file. A MIXED
        // gap (neither all-FF nor all-00) no longer throws: ASRock X99EX43.81 carries a
        // 153-byte _FIT_ island inside a 6.46 MB all-FF gap and the old uniformity demand
        // made the whole board unsupportable (2026-12-20). Majority byte decides the fill
        // (alignment pads + section gap pads), and the gap itself is preserved verbatim at
        // the tail (step 7b): growth eats the gap from its FRONT after the dropped prefix is
        // validated pure fill, so islands keep their absolute addresses and a no-edit rebuild
        // reproduces the factory gap byte-exactly. The old "walk may have stopped early"
        // danger is now confined to the dropped prefix, which is checked at write time.
        byte fill = vol.EmptyByte;
        byte[]? gapOrig = null;
        if (vol.Files.Count > 0)
        {
            var lf = vol.Files[vol.Files.Count - 1];
            int lastEnd = Math.Min(FfConst.Align8(lf.Off + (int)lf.Size), vol.Vend);
            if (lastEnd < vol.Vend)
            {
                bool allFF = true, all00 = true; long nFF = 0;
                for (int i = lastEnd; i < vol.Vend; i++)
                {
                    byte b = rom[i];
                    if (b != 0xFF) allFF = false;
                    if (b != 0x00) all00 = false;
                    if (b == 0xFF) nFF++;
                }
                if (allFF) fill = 0xFF;
                else if (all00) fill = 0x00;
                else
                {
                    fill = nFF * 2 > vol.Vend - lastEnd ? (byte)0xFF : (byte)0x00;
                    gapOrig = new byte[vol.Vend - lastEnd];
                    Array.Copy(rom, lastEnd, gapOrig, 0, gapOrig.Length);
                    rep.GapPreserved = true; rep.GapStart = lastEnd; rep.GapLen = gapOrig.Length;
                    rep.Warnings.Add($"mixed free space 0x{lastEnd:X8}..0x{vol.Vend:X8}: fill=0x{fill:X2} by majority ({nFF:N0}/{gapOrig.Length:N0} = 0xFF), gap tail preserved verbatim (islands keep absolute addresses)");
                }
            }
        }

        long newFileSize = (long)file.Size + (newSecSize - (int)sec.Size);
        if (newFileSize < 0 || newFileSize > 0xFFFFFFFF) throw new InvalidOperationException($"target file patched size {newFileSize} out of range");

        using var body = new MemoryStream();
        for (int i = 0; i < vol.Files.Count; i++)
        {
            var f = vol.Files[i];
            // The walker appends the tail "phantom" record (0xFF free space read as a file
            // header, size 0xFFFFFFFF) before breaking on it, so invalid records are always
            // last — stop here and let the tail fill cover the rest.
            if ((long)f.Off + f.Size > rom.Length) break;
            if (!ReferenceEquals(f, file))
            {
                body.Write(rom, f.Off, (int)f.Size); // content verbatim (source offsets stay old coords)
                // Walkers re-tile sequentially: the next file sits at Align8 of THIS file's
                // actual end, so the pad count must be measured from the actual body
                // position - not from old-coord fend+shift. Those coincide only when the
                // target growth is a multiple of 8; with any other delta the old formula
                // left every later file misaligned by the accumulated drift and the FV
                // walk desynced (X299 GROWN+shift +210 ≡ 2 mod 8: the file after the next
                // one landed 2 B early, UEFIExtract lost 800 of 893 files, found only by
                // report-mode comparison 2026-12-20). Position-based padding is
                // byte-identical to the old formula whenever shift == 0 (all FFS offsets
                // are 8-aligned, so both reduce to (-Size) mod 8) and keeps the output
                // walkable for any shift.
                int aEnd = (int)(vol.BodyOff + body.Position);
                for (int j = aEnd; j < FfConst.Align8(aEnd); j++) body.WriteByte(fill);
            }
            else
            {
                // Target file: header with patched Size, sections with gaps verbatim.
                byte[] hdr = new byte[f.HdrSize];
                Array.Copy(rom, f.Off, hdr, 0, f.HdrSize);
                // IntegrityCheck lo tracks header contents incl. Size, so the patch below
                // stales it - validate the factory rule BEFORE patching (FileIcRule).
                int icRule = FileIcRule(hdr, f.HdrSize);
                switch (f.HdrSize)
                {
                    case 24: WriteLe(hdr, 20, newFileSize, 3); break;
                    case 28: WriteLe(hdr, 24, newFileSize, 4); break;
                    case 32: WriteLe(hdr, 24, newFileSize, 8); break;
                    default: throw new InvalidOperationException($"target file 0x{f.Off:X8}: unexpected HdrSize {f.HdrSize}");
                }
                if (icRule > 0) FileIcFix(hdr, f.HdrSize, icRule);
                else if (newFileSize != file.Size)
                    rep.Warnings.Add($"target file 0x{f.Off:X8}: IntegrityCheck lo NOT recomputed - no rule reproduces the factory value (HdrSize {f.HdrSize}); firmware that validates it may reject the file");
                body.Write(hdr, 0, hdr.Length);
                int cursor = f.Off + f.HdrSize;
                foreach (var s in f.Sections)
                {
                    if (s.Off < cursor) throw new InvalidOperationException($"section 0x{s.Off:X8} overlaps previous section end 0x{cursor:X8}");
                    if (s.Off > cursor) body.Write(rom, cursor, s.Off - cursor);
                    if (ReferenceEquals(s, sec))
                    {
                        byte[] shdr = new byte[s.HdrSize];
                        Array.Copy(rom, s.Off, shdr, 0, s.HdrSize);
                        if (s.HdrSize == 4) WriteLe(shdr, 0, newSecSize, 3);
                        else if (s.HdrSize == 8) WriteLe(shdr, 4, newSecSize, 4);
                        else throw new InvalidOperationException($"target section 0x{s.Off:X8}: unexpected HdrSize {s.HdrSize}");
                        body.Write(shdr, 0, shdr.Length);
                        // Between the section header and the payload sits the body header:
                        // GUID-defined Name+Attributes for type-02, or [ulen u32][ctype u8]
                        // for type-01 Compressed. Copy verbatim, EXCEPT type-01's ulen must
                        // track the new blob length (the encoder's size field - AMI usize /
                        // Tiano dataSize - already says blob.Length, step 6 verified, and
                        // decoders cap at ulen, so a stale value would truncate the
                        // re-encoded stream).
                        int payOff = s.Off + s.DataOffset;
                        if (payOff < s.Off + s.HdrSize)
                            throw new InvalidOperationException($"target section 0x{s.Off:X8}: DataOffset {s.DataOffset} < HdrSize {s.HdrSize}");
                        if (payOff > s.Off + s.HdrSize)
                        {
                            int bhLen = payOff - (s.Off + s.HdrSize);
                            if (s.Type == 0x01 && bhLen >= 5)
                            {
                                byte[] bh = new byte[bhLen];
                                Array.Copy(rom, s.Off + s.HdrSize, bh, 0, bhLen);
                                WriteLe(bh, 0, blob.Length, 4);
                                body.Write(bh, 0, bhLen);
                            }
                            else body.Write(rom, s.Off + s.HdrSize, bhLen);
                        }
                        body.Write(framed, 0, framed.Length);
                        // Gap mode: Size fields keep their original values, so pad the payload
                        // shortfall with the fill byte up to the OLD section end. The end marker
                        // (when used) stops an over-reading decoder before it reaches the gap.
                        int secEndOld = s.Off + (int)s.Size;
                        for (int j = payOff + framed.Length; j < secEndOld; j++) body.WriteByte(fill);
                        cursor = secEndOld; // old span prefix (hdr+bodyhdr) + new payload(+gap) replace the old section
                    }
                    else
                    {
                        body.Write(rom, s.Off, (int)s.Size);
                        cursor = s.Off + (int)s.Size;
                    }
                }
                int fEndOld = f.Off + (int)f.Size;
                if (cursor > fEndOld) throw new InvalidOperationException($"target file pieces end 0x{cursor:X8} past old file end 0x{fEndOld:X8}");
                if (cursor < fEndOld) body.Write(rom, cursor, fEndOld - cursor);
                // Data checksum (hdr+0x11): the file DATA just changed (payload / gap / tail),
                // so the stored complement must track it when the CHECKSUM attribute is set.
                // Validate the factory rule against the factory body first (DataCksumRule),
                // then recompute over the new body range in the stream and patch the byte back.
                long fileStartBody = f.Off - vol.BodyOff;
                if (body.Position - fileStartBody != newFileSize)
                    throw new InvalidOperationException($"target file 0x{f.Off:X8}: written content {body.Position - fileStartBody} != patched size {newFileSize}");
                if ((f.Attr & 0x40) != 0)
                {
                    int dcRule = DataCksumRule(rom[f.Off + 0x11], rom, f.Off + f.HdrSize, (int)f.Size - f.HdrSize);
                    if (dcRule < 0)
                        rep.Warnings.Add($"target file 0x{f.Off:X8}: data checksum NOT recomputed - no rule reproduces the factory value; firmware that validates it may reject the file");
                    else
                    {
                        long bodyStart = fileStartBody + f.HdrSize;
                        long left = body.Position - bodyStart - (dcRule == 1 ? 2 : 0); // tail-present files exclude the 2-byte tail
                        if (left < 0) throw new InvalidOperationException($"target file 0x{f.Off:X8}: data range negative ({left})");
                        long posRestore = body.Position, s = 0;
                        var cbuf = new byte[1 << 16];
                        body.Position = bodyStart;
                        while (left > 0)
                        {
                            int got = body.Read(cbuf, 0, (int)Math.Min((long)cbuf.Length, left));
                            if (got <= 0) break;
                            for (int k = 0; k < got; k++) s += cbuf[k];
                            left -= got;
                        }
                        hdr[0x11] = (byte)((0x100 - (s & 0xFF)) & 0xFF);
                        body.Position = fileStartBody + 0x11;
                        body.WriteByte(hdr[0x11]);
                        body.Position = posRestore;
                    }
                }
                int newFEnd = (int)(f.Off + newFileSize);
                int padEnd = FfConst.Align8(newFEnd);
                for (int j = newFEnd; j < padEnd; j++) body.WriteByte(fill);
                rep.NewFileSize = (uint)newFileSize;
            }
        }
        // Vend is fixed: the body must come out exactly Vend-BodyOff bytes. Need-based
        // fill absorbs any pad/alignment remainder and turns overflow into a clean error.
        long need = (long)(vol.Vend - vol.BodyOff) - body.Length;
        if (need < 0)
            throw new InvalidOperationException(
                $"rebuilt FV body is {-need:N0} bytes longer than the old body (0x{vol.BodyOff:X8}..0x{vol.Vend:X8}) - FV full");
        if (need > 0)
        {
            if (gapOrig != null)
            {
                // 7b. Gap-preserving tail. The gap shrinks/grows from its FRONT only; the
                // preserved suffix stays anchored at Vend, so every byte from the new gap
                // start to Vend is factory-identical (islands, end-of-gap padding, all of it).
                // Growth (need < g0): drop the first g0-need gap bytes - each MUST be the fill
                // byte, else real data (a too-early walk stop, an island near the gap start)
                // would be silently erased and we throw instead. Shrink (need >= g0): body got
                // smaller - prepend fill, then the WHOLE original gap (island absolute address
                // still preserved: newGapStart+islOff+(need-g0) == oldGapStart+islOff).
                int g0 = gapOrig.Length;
                if (need >= g0)
                {
                    for (int j = 0; j < need - g0; j++) body.WriteByte(fill);
                    body.Write(gapOrig, 0, g0);
                }
                else
                {
                    int drop = g0 - (int)need;
                    for (int j = 0; j < drop; j++)
                        if (gapOrig[j] != fill)
                            throw new InvalidOperationException(
                                $"gap-preserving tail: drop-prefix byte {j} = 0x{gapOrig[j]:X2} != fill 0x{fill:X2} - growth would erase non-fill free-space data at 0x{rep.GapStart + j:X8} (file walk may have stopped early)");
                    body.Write(gapOrig, drop, g0 - drop);
                }
            }
            else
            {
                byte[] fillBuf = new byte[need];
                Array.Fill(fillBuf, fill);
                body.Write(fillBuf, 0, fillBuf.Length);
            }
        }
        int bodyLen = (int)body.Length;
        if (bodyLen != vol.Vend - vol.BodyOff)
            throw new InvalidOperationException($"internal: body {bodyLen} != Vend-BodyOff {vol.Vend - vol.BodyOff}");

        // -- 8. final assembly: everything outside the FV body verbatim.
        byte[] bodyBuf = body.ToArray();
        byte[] romOut = new byte[vol.BodyOff + bodyLen + (rom.Length - vol.Vend)];
        Array.Copy(rom, 0, romOut, 0, vol.Off);
        Array.Copy(rom, vol.Off, romOut, vol.Off, vol.BodyOff - vol.Off); // FV header VERBATIM (checksums stale on purpose)
        Array.Copy(bodyBuf, 0, romOut, vol.BodyOff, bodyLen);
        Array.Copy(rom, vol.Vend, romOut, vol.BodyOff + bodyLen, rom.Length - vol.Vend);
        if (romOut.Length != rom.Length)
            throw new InvalidOperationException($"internal: output length {romOut.Length} != input {rom.Length}");

        rep.Rom = romOut; rep.Blob = blob;
        string modeNote = !gap ? "GROWN+shift"
            : framed.Length == origPayloadLen ? "exact"
            : tiano ? $"gap {origPayloadLen - framed.Length:N0} B{encNote}"
            : $"gap {origPayloadLen - framed.Length:N0} B{(marked ? ", endMark" : ", unmarked")}{encNote}";
        rep.Desc = $"sec 0x{sec.Off:X8} payload {origPayloadLen:N0}->{framed.Length:N0} [{modeNote}] " +
                  (tiano ? $"codec={sec.Codec}" : $"(lc={lc} lp={lp} pb={pb} dic=0x{dic:X8})") + ", " +
                  $"file 0x{file.Off:X8} size {file.Size:N0}->{newFileSize:N0}, {acted.Count}/{evs.Count} splices acted" +
                  (patches != null && patches.Count > 0 ? $", {patches.Count} blob patch(es): {string.Join("; ", patches.Select(p => p.What))}" : "") +
                  (inner ? $", inner FV: {rep.InnerPatchedFiles} file(s)/{rep.InnerPatchedSections} section(s) patched" : ", no inner FV") +
                  $", fill=0x{fill:X2}";
        return rep;
    }

    // outOff(Y) = Y + sum(deltas of acted events with e.Off <= Y). `acted` must be sorted by Off.
    static int OutOff(int y, List<Acted> acted)
    {
        int lo = 0, hi = acted.Count - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (acted[mid].Off <= y) { idx = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        long sum = 0;
        for (int i = 0; i <= idx; i++) sum += acted[i].Delta;
        long r = (long)y + sum;
        if (r < 0 || r > int.MaxValue) throw new InvalidOperationException($"outOff({y:X8}) = {r} out of range");
        return (int)r;
    }

    static long ReadLe64(byte[] d, int o)
    {
        long v = 0;
        for (int i = 7; i >= 0; i--) v = (v << 8) | d[o + i];
        return v;
    }

    static long ReadLe32(byte[] d, int o)
    {
        return (long)d[o] | ((long)d[o + 1] << 8) | ((long)d[o + 2] << 16) | ((long)d[o + 3] << 24);
    }

    static byte[] LeBytes(long v, int n)
    {
        byte[] r = new byte[n];
        for (int i = 0; i < n; i++) { r[i] = (byte)(v & 0xFF); v >>= 8; }
        return r;
    }

    static void WriteLe(byte[] d, int o, long v, int n)
    {
        for (int i = 0; i < n; i++) { d[o + i] = (byte)(v & 0xFF); v >>= 8; }
    }

    // FFS file header IntegrityCheck: u16 at +16. The LO byte is a size-dependent
    // checksum; the HI byte has no derivable rule (searched all 76 Z97Ex4 factory
    // headers - every candidate ~1/76 by chance), so hi stays the factory copy.
    // The rule differs by board, so it is validated against the FACTORY (pre-patch)
    // header bytes instead of assumed. Candidate rules for the lo byte:
    //   R1: (-sum(all header bytes except IC[16..18])) & 0xFF
    //   R2: same but also excluding the last header byte (at HdrSize 24 that is
    //       the State byte; the two rules differ by the last byte's value -
    //       Z97Ex4 validates R2 76/76, R1 0/76)
    // Returns the rule that reproduces the factory lo byte, or -1 if none does
    // (caller then leaves the IC alone and warns).
    internal static int FileIcRule(byte[] hdr, int hdrSize)
    {
        if (hdrSize < 18) return -1;
        byte ic = hdr[16];
        long s1 = 0, s2 = 0;
        for (int i = 0; i < hdrSize; i++)
        {
            if (i >= 16 && i < 18) continue;
            s1 += hdr[i];
            if (i < hdrSize - 1) s2 += hdr[i];
        }
        if ((-s1 & 0xFF) == ic) return 1;
        if ((-s2 & 0xFF) == ic) return 2;
        return -1;
    }

    // Recompute the IntegrityCheck lo byte of hdr (already size-patched) under the
    // rule FileIcRule returned. The hi byte is deliberately untouched.
    internal static void FileIcFix(byte[] hdr, int hdrSize, int rule)
    {
        long s = 0;
        for (int i = 0; i < hdrSize; i++)
        {
            if (i >= 16 && i < 18) continue;
            if (rule == 2 && i == hdrSize - 1) continue;
            s += hdr[i];
        }
        hdr[16] = (byte)(-s & 0xFF);
    }

    // ========================================================================
    // FFS data checksum (hdr+0x11). When FFS_ATTRIB_CHECKSUM (0x40) is set the
    // stored byte is the 8-bit two's complement of the file DATA sum (UEFIExtract
    // FILE-010: data + stored == 0 mod 256). When the attribute is clear it holds
    // a fixed 0xAA (rev2+) / 0x5A (rev1) that is body-independent - skip entirely.
    // DataCksumRule validates the factory byte against the factory data BEFORE the
    // edit (same philosophy as FileIcRule): the full body, or stripped of a trailing
    // 2 bytes (rev-1 volume tail-present files - UEFIExtract excludes the tail from
    // the data sum). Returns 0 (full body), 1 (tail-stripped) or -1 (no rule
    // reproduces the factory - the caller warns and leaves the byte alone).
    // NOTE: the header-checksum rules (FileIcRule R1/R2 and UEFIExtract) all EXCLUDE
    // +0x11, so updating it never stales +0x10 - the two are order-independent.
    // ========================================================================
    internal static byte Cksum8(byte[] data, int off, int len)
    {
        long s = 0;
        for (int i = 0; i < len; i++) s += data[off + i];
        return (byte)((0x100 - (s & 0xFF)) & 0xFF);
    }

    internal static int DataCksumRule(byte stored, byte[] data, int off, int len)
    {
        if (stored == Cksum8(data, off, len)) return 0;
        if (len >= 2 && stored == Cksum8(data, off, len - 2)) return 1;
        return -1;
    }

    // ========================================================================
    // Inner-payload substitution (ASRock Z17EX47.51 class).
    //
    // A Setup file's IFR can live entirely BEHIND a GUID-defined AMI-LZMA
    // section inside the file itself (Z17EX: section EE4E5898, 167,151-byte
    // stream -> 881,794-byte payload). The raw carve is then LZMA noise:
    // HiiScan records 0 string/form packages and the rename ladder exits 3
    // with "nothing editable" even though the decoded payload is fully
    // dialect-recognized (6 string pkgs, 153 forms).
    //
    // TrySubstitute carves the decoded payload instead. RebuildPayload
    // re-encodes it (unmarked AMI framing, factory lc/lp/pb/dic), reassembles
    // the file around the new stream (pre + stream + post), rewrites the size
    // fields (file Size + IntegrityCheck, section Size, LZMA usize, FvLen,
    // optional ext-header ExtSize) and hands the reconstructed blob to the
    // regular Rebuild for the outer cascade.
    //
    // Substitution is EDITS-ONLY by design: the caller only tries it when the
    // raw scans come up empty, and a zero-change rebuild then falls through
    // to Rebuild's verbatim step 2b, so the inner stream's encoder fidelity
    // never affects the zero-movement guarantee. Measured on Z17EX: this
    // ladder engine (Lzma7zEnc) re-encodes the factory payload to 166,943 B
    // vs the factory 167,151 (-0.12% - close, but NOT byte-exact), while the
    // legacy ST port (LzmaEncoder - what a bare --encrt run measures) lands
    // at 217,258 (+30%). The +160 B stream growth on the renamed artifact is
    // content (renames + splice edits), not encoder drift.
    // ========================================================================
    public sealed class InnerPayloadCtx
    {
        public int FileOff, FileLen;         // Setup file span in the blob
        public int FileHdr;                  // file header size (24/28/32) - size-field offset
        public int SecOff, SecLen;           // LZMA section span in the blob
        public int SecHdr;                   // section header size (4/8) - size-field offset
        public int PayOff;                   // = SecOff + DataOffset: the 13-byte LZMA header
        public int StreamOff;                // = PayOff + 13
        public int StreamLen;                // raw stream span (StreamOff..section end)
        public int PostLen;                  // bytes between section end and file end (verbatim)
        public int FvOff;                    // inner FV offset (FvLen field at FvOff+0x20)
        public byte Props; public uint Dic;  // factory LZMA framing
        public byte[] Decoded = Array.Empty<byte>(); // pristine decoded blob (reference, not cloned)
        public byte[] Pre = Array.Empty<byte>();     // blob[FileOff..StreamOff) verbatim
        public byte[] Post = Array.Empty<byte>();    // blob[SecOff+SecLen..FileOff+FileLen)
        public byte[] Payload = Array.Empty<byte>(); // decoded IFR payload (the carve)
    }

    public static InnerPayloadCtx? TrySubstitute(byte[] blob, FfFile setupF, FfVolume ivol)
    {
        // Pick the largest decoded AMI-LZMA type-02 section whose payload carries HII content.
        FfSection? best = null;
        foreach (var s in setupF.Sections)
            if (s.Type == 0x02 && s.Codec == "AMI-LZMA" && s.Decoded != null && s.Decoded.Length > 0
                && (best == null || s.Decoded!.Length > best.Decoded!.Length)) best = s;
        if (best == null || best.Decoded == null) return null;
        if (best.HdrSize != 4 && best.HdrSize != 8) return null;
        if (setupF.HdrSize != 24 && setupF.HdrSize != 28 && setupF.HdrSize != 32) return null;
        int fileOff = setupF.Off, fileEnd = fileOff + (int)setupF.Size;
        int pay = best.Off + best.DataOffset;
        int secEnd = best.Off + (int)best.Size;
        if (pay < best.Off + best.HdrSize || pay + 13 > fileEnd) return null; // DataOffset clears the section header; room for the LZMA header
        if (secEnd > fileEnd || secEnd < pay + 13) return null;               // section inside the file; stream span >= 0
        long usize = ReadLe64(blob, pay + 5);
        if (usize != best.Decoded.Length || usize <= 0) return null;          // decoder caps at usize: require an exact account
        if (HiiScan.ScanStrings(best.Decoded).Count == 0 && HiiScan.ScanForms(best.Decoded).Count == 0) return null;
        var ctx = new InnerPayloadCtx
        {
            FileOff = fileOff, FileLen = (int)setupF.Size, FileHdr = setupF.HdrSize,
            SecOff = best.Off, SecLen = (int)best.Size, SecHdr = best.HdrSize,
            PayOff = pay, StreamOff = pay + 13, StreamLen = secEnd - (pay + 13),
            PostLen = fileEnd - secEnd,
            FvOff = ivol.Off,
            Props = blob[pay],
            Dic = (uint)blob[pay + 1] | ((uint)blob[pay + 2] << 8) | ((uint)blob[pay + 3] << 16) | ((uint)blob[pay + 4] << 24),
            Decoded = blob,
        };
        ctx.Pre = HexU.Slice(blob, fileOff, ctx.StreamOff - fileOff);
        ctx.Post = ctx.PostLen > 0 ? HexU.Slice(blob, secEnd, ctx.PostLen) : Array.Empty<byte>();
        ctx.Payload = best.Decoded;
        return ctx;
    }

    public static Report RebuildPayload(byte[] rom, int secOff, byte[] work, List<SpliceEvent> evs, InnerPayloadCtx ctx)
    {
        // -- 1. materialize splices in PAYLOAD coordinates (DeriveSplices is length-neutral;
        //    materializing just makes sure the re-encoded stream carries the unsuppressed ops).
        var (pm, pmWarns) = Splicer.Materialize(work, evs);

        // -- 2. re-encode with the factory framing, UNMARKED: the new stream defines the
        //    section end exactly, so there is no gap an end marker has to protect.
        int lc = ctx.Props % 9, lp = (ctx.Props / 9) % 5, pb = ctx.Props / 45;
        byte[] framed = Lzma7zEnc.Encode(pm, 0, pm.Length, lc, lp, pb, ctx.Dic, writeEndMark: false, numThreads: Lzma7zEnc.MtThreads);
        if (framed.Length < 13) throw new InvalidOperationException("inner re-encode: framed shorter than the 13-byte header");
        if (framed[0] != ctx.Props) throw new InvalidOperationException($"inner re-encode: props 0x{framed[0]:X2} != factory 0x{ctx.Props:X2}");
        uint fDic = (uint)framed[1] | ((uint)framed[2] << 8) | ((uint)framed[3] << 16) | ((uint)framed[4] << 24);
        if (fDic != ctx.Dic) throw new InvalidOperationException($"inner re-encode: dic 0x{fDic:X8} != factory 0x{ctx.Dic:X8}");
        long fUsize = ReadLe64(framed, 5);
        if (fUsize != pm.Length) throw new InvalidOperationException($"inner re-encode: usize {fUsize} != payload {pm.Length}");
        byte[] stream = new byte[framed.Length - 13];
        Array.Copy(framed, 13, stream, 0, stream.Length);

        // -- 3. reassemble the file: Pre (usize patched) + stream + Post. The usize field
        //    sits past every legal file header (PayOff >= FileOff+HdrSize+4+16), so the
        //    header bytes below are still factory when the IC rule is validated.
        int preLen = ctx.StreamOff - ctx.FileOff;
        int newFileLen = preLen + stream.Length + ctx.PostLen;
        byte[] fileBytes = new byte[newFileLen];
        Array.Copy(ctx.Pre, 0, fileBytes, 0, preLen);
        Array.Copy(stream, 0, fileBytes, preLen, stream.Length);
        Array.Copy(ctx.Post, 0, fileBytes, preLen + stream.Length, ctx.Post.Length);
        WriteLe(fileBytes, ctx.PayOff + 5 - ctx.FileOff, pm.Length, 8);

        // -- 4. size fields on the file bytes (same field offsets and IC ordering as the
        //    step-4 inner patching: rule validated against factory bytes BEFORE the size
        //    patch, then the lo byte recomputed, hi byte stays factory).
        long newSecLen = (long)(ctx.PayOff - ctx.SecOff) + 13 + stream.Length; // the section excludes trailing post bytes
        if (newSecLen < 0 || newSecLen > 0xFFFFFF) throw new InvalidOperationException($"inner section would grow to {newSecLen:N0} - out of the u24/u32 size field");
        int so = ctx.FileHdr == 24 ? 20 : 24, sn = ctx.FileHdr == 24 ? 3 : (ctx.FileHdr == 28 ? 4 : 8);
        int icRule = FileIcRule(fileBytes, ctx.FileHdr);
        WriteLe(fileBytes, so, newFileLen, sn);
        var notes = new List<string>();
        foreach (var w in pmWarns) notes.Add("payload materialize: " + w);
        if (icRule > 0) FileIcFix(fileBytes, ctx.FileHdr, icRule);
        else notes.Add($"Setup file IntegrityCheck lo NOT recomputed - no rule reproduces the factory value (hdr[16]=0x{fileBytes[16]:X2})");
        // Data checksum (hdr+0x11): the stream replacement changed the file body, so the
        // stored complement is stale. Rule validated against the FACTORY body in the decoded
        // blob; the new sum runs over fileBytes (header-checksum rules all exclude +0x11,
        // so this is order-independent of the IC fix above).
        if ((ctx.Decoded[ctx.FileOff + 0x19] & 0x40) != 0)
        {
            int dcRule = DataCksumRule(ctx.Decoded[ctx.FileOff + 0x11], ctx.Decoded, ctx.FileOff + ctx.FileHdr, ctx.FileLen - ctx.FileHdr);
            if (dcRule < 0)
                notes.Add("Setup file data checksum NOT recomputed - no rule reproduces the factory value");
            else
                fileBytes[0x11] = Cksum8(fileBytes, ctx.FileHdr, fileBytes.Length - ctx.FileHdr - (dcRule == 1 ? 2 : 0));
        }
        int secSizeOff = ctx.SecOff - ctx.FileOff + (ctx.SecHdr == 4 ? 0 : 4);
        WriteLe(fileBytes, secSizeOff, newSecLen, ctx.SecHdr == 4 ? 3 : 4);

        // -- 5. splice the reconstructed file back into the blob; FvLen += delta (and the
        //    ext-header ExtSize when the 0xFFFFFF marker precedes the volume).
        long delta = (long)newFileLen - ctx.FileLen;
        if (delta < int.MinValue || delta > int.MaxValue) throw new InvalidOperationException($"inner file delta {delta} out of range");
        byte[] blob2 = new byte[ctx.Decoded.Length + (int)delta];
        Array.Copy(ctx.Decoded, 0, blob2, 0, ctx.FileOff);
        Array.Copy(fileBytes, 0, blob2, ctx.FileOff, fileBytes.Length);
        Array.Copy(ctx.Decoded, ctx.FileOff + ctx.FileLen, blob2, ctx.FileOff + newFileLen, ctx.Decoded.Length - (ctx.FileOff + ctx.FileLen));
        int fvLenOff = ctx.FvOff + 0x20;
        if (fvLenOff < ctx.FileOff + ctx.FileLen && fvLenOff + 8 > ctx.FileOff)
            throw new InvalidOperationException($"FvLen field @0x{fvLenOff:X8} lies inside the replaced file span");
        long fv = ReadLe64(ctx.Decoded, fvLenOff);
        if (fv + delta < 0) throw new InvalidOperationException($"FvLen {fv} + delta {delta} < 0");
        WriteLe(blob2, fvLenOff, fv + delta, 8);
        if (ctx.FvOff >= 8 && ctx.Decoded[ctx.FvOff - 8] == 0xFF && ctx.Decoded[ctx.FvOff - 7] == 0xFF && ctx.Decoded[ctx.FvOff - 6] == 0xFF)
        {
            long es = ReadLe32(ctx.Decoded, ctx.FvOff - 4);
            if (es + delta < 0 || es + delta > 0xFFFFFFFF) throw new InvalidOperationException($"ext-hdr ExtSize {es} + delta {delta} out of u32 range");
            WriteLe(blob2, ctx.FvOff - 4, es + delta, 4);
            notes.Add($"ext-hdr ExtSize @0x{ctx.FvOff - 4:X8} patched {es}->{es + delta}");
        }

        // -- 6. hand off to the regular Rebuild: whole-blob mode (decOff=0, different
        //    length), no blob-space events - the inner size fields are already written,
        //    so step 4's delta-driven patch loops are no-ops (acted=[]) and steps 5-7 run
        //    the normal outer cascade (growth eats the outer free space).
        var rep = Rebuild(rom, secOff, blob2, 0, new List<SpliceEvent>());
        rep.Splices = evs.Count; rep.ActedSplices = evs.Count;
        rep.Warnings.InsertRange(0, notes);
        rep.Desc = $"inner-payload sub: stream {ctx.StreamLen:N0}->{stream.Length:N0} ({stream.Length - ctx.StreamLen:+0;-0;0} B), " +
                   $"file 0x{ctx.FileOff:X8} size {ctx.FileLen:N0}->{newFileLen:N0} (delta {delta:+0;-0;0} B), " +
                   $"usize {pm.Length:N0}, IC rule {(icRule > 0 ? icRule.ToString() : "none")}, " +
                   $"FvLen @0x{fvLenOff:X8} {fv:X}->{fv + delta:X} | outer: " + rep.Desc;
        return rep;
    }
}