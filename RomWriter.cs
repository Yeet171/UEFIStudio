// Rebuilds the full ROM image after HII edits. Rebuild pipeline:
// 0. No edits at all: return the input image unchanged.
// 1. Locate the target LZMA section.
// 2. Place the work blob into the decoded section at decOff (0 = whole blob).
// 3. Materialize splices (work coords + decOff -> blob coords).
// 4. Walk the blob as the inner FV; attribute each acted splice to its file/section.
// 5. Patch inner FvLen, ext-hdr ExtSize, file and section sizes. outOff(Y) = Y + sum(delta_e for acted
// events with e.Off <= Y); throws if an event would split a field.
// 6. Re-encode with the original props/dict: marked if it fits the original region, else unmarked.
// 7. Rebuild the outer FV. GAP MODE keeps the Size fields and fills the shortfall so nothing after the
// target moves (vendor tables hold absolute refs past the section; shifting them hung a Z890 at POST
// 4F). Growth mode patches sizes and shifts right. The FV header is copied verbatim, never recomputed.
// Invariants: image length preserved; Materialize net delta == sum of acted deltas; target file Off
// unchanged; section payload == framing+stream.

namespace BiosEditor;

static class RomWriter
{
    /// <summary>Same-region replacement inside the decoded blob. Off is in ORIGINAL blob coordinates;
    /// Rebuild translates it through the splice deltas and applies it after size patching. A shorter
    /// patch leaves the region tail's old bytes.</summary>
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
        // True when gap/exact mode kept the ORIGINAL section+file Size fields; false on the
        // GROWN+shift path. Verify paths use it to compute expected values.
        public bool SizeFieldsKept;
        public int OrigPayloadLen, FramedLen;
        public int Splices, ActedSplices;
        public int InnerPatchedFiles, InnerPatchedSections;
        public bool InnerFv;
        // Size-field patches from step 5, offsets ALREADY in output coordinates. Exposed for verify
        // paths that assemble an expected blob.
        public readonly List<(int Off, int Len, byte[] Val, string What)> PatchedFields = new();
        // Mixed free space (e.g. a _FIT_ island inside FF fill): the gap TAIL is preserved verbatim
        // and growth eats the gap from its front, so islands keep their absolute addresses.
        public bool GapPreserved;
        public int GapStart, GapLen;
        public readonly List<string> Warnings = new();
        public string Desc = "";
    }

    sealed class Acted
    {
        public int Off, Delta, PrevLen;
    }

    // Re-encodable: type-02 GUID-defined with an LZMA/HP/MS GUID, or type-01 Compressed that decoded
    // as AMI-LZMA, TIANO or EFI11. AMD-Zlib, LZMAF86 and RAW are not supported.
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
        // Tiano/EFI1.1 payloads have an 8-byte {packedSize, dataSize} framing instead of the 13-byte
        // LZMA header. The codec string maps 1:1 to Tiano.Pack's algorithm.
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

        // -- 2. place the work blob back. decOff==0 with a DIFFERENT work length means the work IS the
        // entire new blob (Gigabyte logo wrapper record, not an FV): no inner size patching.
        byte[] full;
        if (decOff == 0 && work.Length != decoded.Length)
        {
            full = (byte[])work.Clone();
        }
        else
        {
            // ASSUMPTION: work.Length == the carved region's original length (GUI edits never resize
            // _work). Resizing edits would need a 3-piece re-span and shifted inner FFS size fields
            // here.
            if (decOff < 0 || decOff + work.Length > decoded.Length)
                throw new InvalidOperationException($"decOff 0x{decOff:X8} + work {work.Length:N0} B exceeds decoded blob {decoded.Length:N0} B");
            full = new byte[decoded.Length];
            Array.Copy(decoded, full, decoded.Length);
            Array.Copy(work, 0, full, decOff, work.Length);
        }

        // -- 2b. Nothing changed: return the input image. Some factory streams cannot be reproduced
        // byte-exactly, so a no-edit re-encode could otherwise grow and shift later files.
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
        var patchOrig = new List<int>();    // ORIGINAL offsets of patched size fields
        var patchLen = new List<int>();
        var patchVal = new List<byte[]>();
        var patchWhat = new List<string>();
        var padEvents = new List<SpliceEvent>(); // alignment-pad events (filled in the file loop)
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
            // Resolve output offsets at apply time (step 5): alignment-pad events found below can
            // still shift them.
            patchOrig.Add(origOff);
            patchLen.Add(len);
            patchVal.Add(val);
            patchWhat.Add(what);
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
                // Scratch copy of the FACTORY header: FileIcRule validates pre-patch bytes, then the
                // Size patch lands here and FileIcFix recomputes the lo byte.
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
                // Data checksum (hdr+0x11): body changed, so the stored byte is stale. Validate the
                // rule against `decoded` (pre-edit bytes), not `full`, which already carries the work
                // overlay. Applied after 5b.
                if ((f.Attr & 0x40) != 0)
                {
                    int tRule = DataCksumRule(decoded[f.Off + 0x11], decoded, f.Off + f.HdrSize, (int)f.Size - f.HdrSize);
                    if (tRule >= 0) innerCksum.Add((f, nv, tRule));
                    else rep.Warnings.Add($"inner file 0x{f.Off:X8}: data checksum NOT recomputed - no rule reproduces the factory value");
                }
                rep.InnerPatchedFiles++;
            }

            // Alignment padding: the next file starts 8-byte aligned (from the volume BODY), so a size
            // delta can change the pad there. Packed boundaries (FfFile.NextPacked) have no pad and
            // must not gain or lose bytes. The shift is carried along the chain until a padded
            // boundary absorbs it.
            // Boundary events belong to NO file body, so they stay out of fileDelta/secDelta and are
            // folded in by a second Materialize pass below.
            foreach (var v in allVols)
            {
                long shift = 0; // displacement of the current file's start inside this volume
                foreach (var f in v.Files)
                {
                    long oldEnd = (long)f.Off + f.Size;
                    if (f.Size < 24 || oldEnd > v.Vend) break; // raw area: the walk stopped here
                    long d = fileDelta.TryGetValue(f.Off, out long fd) ? fd : 0;
                    shift += d;
                    if (shift == 0 || f.NextPacked) continue;
                    long oldPad = -(oldEnd - v.BodyOff) & 7;
                    if (oldEnd + oldPad > v.Vend) break; // last file, volume ends before the boundary
                    long newPad = -(oldEnd + shift - v.BodyOff) & 7;
                    long padDelta = newPad - oldPad;
                    if (padDelta == 0) continue;
                    int gapAt = (int)oldEnd;
                    string why = $"(file 0x{f.Off:X8} size {f.Size:X}->{f.Size + d:X}, pad {oldPad}->{newPad})";
                    if (padDelta > 0)
                    {
                        int pOff = gapAt + (int)oldPad; // old next-file position
                        byte padFill = 0xFF;
                        if (oldPad > 0)
                        {
                            bool allSame = true;
                            for (int i = 1; i < oldPad; i++)
                                if (full[gapAt + i] != full[gapAt]) { allSame = false; break; }
                            if (allSame) padFill = full[gapAt];
                        }
                        var padBytes = new byte[padDelta];
                        Array.Fill(padBytes, padFill);
                        padEvents.Add(new SpliceEvent { Off = pOff, Next = padBytes, Desc = $"align pad +{padDelta} @0x{pOff:X8} {why}" });
                    }
                    else
                    {
                        int delLen = (int)(-padDelta);
                        int delAt = gapAt + (int)newPad; // tail of the old padding
                        padEvents.Add(new SpliceEvent { Off = delAt, Prev = full[delAt..(delAt + delLen)], Desc = $"align pad -{delLen} @0x{delAt:X8} {why}" });
                    }
                    shift += padDelta;
                }
            }

            // Second Materialize pass: alignment-pad events shift everything past each boundary, so
            // recompute the blob, acted list and patch offsets with the combined events (`full`
            // coordinates).
            if (padEvents.Count > 0)
            {
                var shifted2 = new List<SpliceEvent>(shifted);
                foreach (var pe in padEvents) shifted2.Add(pe);
                var (blob2, matWarns2) = Splicer.Materialize(full, shifted2, out var outOffs2);
                foreach (var w in matWarns2) rep.Warnings.Add("materialize(pad): " + w);
                acted.Clear();
                long netDelta2 = 0;
                for (int i = 0; i < shifted2.Count; i++)
                {
                    if (outOffs2[i] < 0) continue; // skipped by Materialize (overlap / prev mismatch)
                    int d = shifted2[i].Next.Length - shifted2[i].Prev.Length;
                    acted.Add(new Acted { Off = shifted2[i].Off, Delta = d, PrevLen = shifted2[i].Prev.Length });
                    netDelta2 += d;
                }
                acted.Sort((a, b) => a.Off.CompareTo(b.Off));
                if ((long)blob2.Length - full.Length != netDelta2)
                    throw new InvalidOperationException($"Materialize(pad) net {blob2.Length - full.Length:+#;-#;0} != sum of acted event deltas {netDelta2:+#;-#;0}");
                blob = blob2;
                rep.ActedSplices = acted.Count;
                long padNet = 0;
                foreach (var pe in padEvents) padNet += pe.Next.Length - pe.Prev.Length;
                rep.Warnings.Add($"alignment padding: {padEvents.Count} boundary event(s) folded in (net {padNet:+#;-#;0} B)");
            }

            // FvLen (voff+0x20) covers [Off, Off+value): add every acted event inside the span,
            // content splices AND alignment pads.
            foreach (var v in allVols)
            {
                long fv = ReadLe64(full, v.Off + 0x20);
                long d = 0;
                foreach (var a in acted)
                    if (a.Off >= v.Off && a.Off < v.Off + fv) d += a.Delta;
                if (d != 0) AddPatch(v.Off + 0x20, 8, LeBytes(fv + d, 8), $"FvLen @0x{v.Off + 0x20:X8}");
                // Pre-FV u24 length record equal to the FV's end offset (v.Off + FvLen), on some
                // nested FVs. Patched only when the factory value satisfies that identity.
                if (v.Off >= 4 && d != 0)
                {
                    long pre = full[v.Off - 4] | ((long)full[v.Off - 3] << 8) | ((long)full[v.Off - 2] << 16);
                    if (pre == v.Off + fv)
                        AddPatch(v.Off - 4, 3, LeBytes(v.Off + fv + d, 3), $"inner pre-FV u24 @0x{v.Off - 4:X8}");
                }
                // FV header checksum (voff+0x32): u16 words over the header sum to 0. A resized
                // FvLength must rebalance it or firmware rejects the volume (Z97Ex4 hung at D7). Only
                // done when the factory value satisfies the rule.
                if (d != 0)
                {
                    int hl = full[v.Off + 0x30] | (full[v.Off + 0x31] << 8);
                    if (hl >= 0x34 && hl <= full.Length - v.Off && (hl & 1) == 0)
                    {
                        long s0 = 0;
                        for (int k = 0; k < hl; k += 2)
                            s0 += full[v.Off + k] | (full[v.Off + k + 1] << 8);
                        if ((s0 & 0xFFFF) == 0)
                        {
                            // Simulate the patched header (new FvLength field, old checksum
                            // field kept) and solve for the value that restores sum == 0.
                            var nf = LeBytes(fv + d, 8);
                            long s1 = 0;
                            for (int k = 0; k < hl; k += 2)
                            {
                                int w = (k >= 0x20 && k < 0x28)
                                    ? nf[k - 0x20] | (nf[k - 0x20 + 1] << 8)
                                    : full[v.Off + k] | (full[v.Off + k + 1] << 8);
                                s1 += w;
                            }
                            int csum = full[v.Off + 0x32] | (full[v.Off + 0x33] << 8);
                            int cNew = (csum - (int)(s1 & 0xFFFF)) & 0xFFFF;
                            AddPatch(v.Off + 0x32, 2, LeBytes(cNew, 2), $"FV hdr checksum @0x{v.Off + 0x32:X8}");
                        }
                    }
                }
            }

            // Extended section header right before a volume (u24 0xFFFFFF at v.Off-8, type at v.Off-5,
            // ExtSize u32 at v.Off-4): ExtSize covers the whole volume, so ExtSize += d.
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
        if (patchOrig.Count > 0)
        {
            // Resolve output offsets through the FINAL acted list (alignment-pad events may
            // have been folded in after the patches were recorded).
            var patchOff = new List<int>(patchOrig.Count);
            foreach (var o in patchOrig) patchOff.Add(OutOff(o, acted));
            var order = Enumerable.Range(0, patchOff.Count).OrderBy(i => patchOff[i]).ToArray();
            int prevEnd = -1;
            foreach (int i in order)
            {
                if (patchOff[i] < prevEnd)
                    throw new InvalidOperationException($"patched fields overlap at output 0x{patchOff[i]:X8} ({patchWhat[i]})");
                prevEnd = patchOff[i] + patchLen[i];
            }
            foreach (int i in order)
            {
                Array.Copy(patchVal[i], 0, blob, patchOff[i], patchLen[i]);
                rep.PatchedFields.Add((patchOff[i], patchLen[i], patchVal[i], patchWhat[i]));
            }
        }

        // -- 5b. blob-level patches, after splices and size patching. Offsets are ORIGINAL
        // coordinates, translated through OutOff; shorter patches leave the region tail's old bytes.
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

        // Inner-file data checksums on the FINAL blob (5b may have overwritten body bytes). Offsets
        // are output coordinates.
        foreach (var (f, nv, rule) in innerCksum)
        {
            int hOut = OutOff(f.Off, acted);
            int ckLen = (int)nv - f.HdrSize - (rule == 1 ? 2 : 0);
            if (hOut < 0 || hOut + nv > blob.Length || ckLen < 0)
                throw new InvalidOperationException($"inner file 0x{f.Off:X8}: data-checksum range out of blob (header 0x{hOut:X8}, new size {nv}, body {ckLen})");
            blob[hOut + 0x11] = Cksum8(blob, hOut + f.HdrSize, ckLen);
        }

        // -- 6. re-encode with the original framing parameters (Lzma7zEnc: byte-exact vs factory on
        // verified boards). Payload sizing:
        // a) WITH end marker first. If it fits the original region: GAP MODE, sizes kept, shortfall
        // filled. The marker stops a decoder that reads past usize before it reaches the gap.
        // b) Only the unmarked stream fits: exact fit keeps no-edit saves byte-identical; a sub-exact
        // unmarked gap is hardware-unverified and warns.
        // c) Neither fits: python liblzma fallback (OuterPy, end-marked, compresses better); if it
        // fits, GAP MODE.
        // d) Otherwise the stream GREW: unmarked, size-patch + shift (risky on boards with absolute
        // refs past the section).
        // Tiano/EFI1.1 takes the separate branch below: no end-marker cascade, no python fallback.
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

        // -- 7. outer FV rebuild. Fill byte = majority byte of the free space after the last walked
        // file. A mixed gap is preserved verbatim at the tail (7b); the prefix dropped by growth is
        // checked to be pure fill at write time.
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
            // The walker appends a tail "phantom" record (free space read as a header) last: stop here
            // and let the tail fill cover the rest.
            if ((long)f.Off + f.Size > rom.Length) break;
            if (!ReferenceEquals(f, file))
            {
                body.Write(rom, f.Off, (int)f.Size); // content verbatim (source offsets stay old coords)
                // The next file sits at Align8 of THIS file's actual end, so measure the pad from the
                // actual body position, not old-coord fend+shift (wrong whenever the shift is not a
                // multiple of 8).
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
                        // Body header between section header and payload: GUID+Attributes (type-02) or
                        // [ulen u32][ctype u8] (type-01). Copied verbatim, except type-01's ulen must
                        // track the new blob length or decoders truncate.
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
                        // Gap mode: Size fields are kept, so pad the payload shortfall with the fill
                        // byte up to the OLD section end.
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
                // Data checksum (hdr+0x11) must track the new file data when the CHECKSUM attribute is
                // set: validate the factory rule, then recompute over the new body and patch.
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
                // 7b. Gap-preserving tail: the gap changes from its FRONT only, so the suffix stays
                // anchored at Vend. Growth drops the first g0-need bytes, each of which MUST be fill
                // or we throw (real data would be erased). Shrink prepends fill, then the whole
                // original gap.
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

    // FFS header IntegrityCheck (u16 at +16). The LO byte is a header checksum whose rule differs by
    // board, so validate against FACTORY bytes; the HI byte has no known rule and stays factory.
    // R1: (-sum(header bytes except IC[16..18])) & 0xFF
    // R2: same, also excluding the last header byte (State at HdrSize 24)
    // Returns the matching rule, or -1 (caller leaves the IC alone and warns).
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

    // ---- FFS data checksum (hdr+0x11) ----
    // With FFS_ATTRIB_CHECKSUM (0x40) set: 8-bit two's complement of the file data sum. When clear:
    // fixed 0xAA (rev2+) / 0x5A (rev1), skipped.
    // DataCksumRule validates the factory byte BEFORE the edit: 0 = full body, 1 = without the
    // trailing 2 bytes (rev-1 tail), -1 = no match (caller warns and leaves it).
    // Header-checksum rules exclude +0x11, so updating it never stales +0x10.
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

    // ---- Inner-payload substitution (ASRock Z17EX47.51 class) ----
    // A Setup file's IFR can sit entirely behind a GUID-defined AMI-LZMA section inside the file, so a
    // raw carve is LZMA noise. TrySubstitute carves the decoded payload instead. RebuildPayload
    // re-encodes it (unmarked, factory lc/lp/pb/dic), reassembles the file, rewrites the size fields
    // (file Size + IntegrityCheck, section Size, LZMA usize, FvLen, optional ExtSize) and hands the
    // blob to Rebuild.
    // Only tried when the raw scans come up empty. A zero-change rebuild hits Rebuild's verbatim step
    // 2b, because this re-encode is NOT byte-exact vs factory.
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

        // -- 3. reassemble the file: Pre (usize patched) + stream + Post. usize sits past the file
        // header, so the header is still factory when the IC rule is validated.
        int preLen = ctx.StreamOff - ctx.FileOff;
        int newFileLen = preLen + stream.Length + ctx.PostLen;
        byte[] fileBytes = new byte[newFileLen];
        Array.Copy(ctx.Pre, 0, fileBytes, 0, preLen);
        Array.Copy(stream, 0, fileBytes, preLen, stream.Length);
        Array.Copy(ctx.Post, 0, fileBytes, preLen + stream.Length, ctx.Post.Length);
        WriteLe(fileBytes, ctx.PayOff + 5 - ctx.FileOff, pm.Length, 8);

        // -- 4. size fields: validate the IC rule on factory bytes BEFORE the size patch, then
        // recompute the lo byte (hi stays factory).
        long newSecLen = (long)(ctx.PayOff - ctx.SecOff) + 13 + stream.Length; // the section excludes trailing post bytes
        if (newSecLen < 0 || newSecLen > 0xFFFFFF) throw new InvalidOperationException($"inner section would grow to {newSecLen:N0} - out of the u24/u32 size field");
        int so = ctx.FileHdr == 24 ? 20 : 24, sn = ctx.FileHdr == 24 ? 3 : (ctx.FileHdr == 28 ? 4 : 8);
        int icRule = FileIcRule(fileBytes, ctx.FileHdr);
        WriteLe(fileBytes, so, newFileLen, sn);
        var notes = new List<string>();
        foreach (var w in pmWarns) notes.Add("payload materialize: " + w);
        if (icRule > 0) FileIcFix(fileBytes, ctx.FileHdr, icRule);
        else notes.Add($"Setup file IntegrityCheck lo NOT recomputed - no rule reproduces the factory value (hdr[16]=0x{fileBytes[16]:X2})");
        // Data checksum (hdr+0x11) is stale: validate the rule against the FACTORY body, then sum the
        // new fileBytes.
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

        // -- 6. hand off to Rebuild in whole-blob mode (decOff=0, different length). Inner size fields
        // are already written, so no splice events are passed.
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