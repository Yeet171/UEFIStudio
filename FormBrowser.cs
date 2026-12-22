// FormBrowser.cs — IFR browser model: parses decoded setup-blob op streams into
// forms / questions / options / suppressions, and materializes edit splices.
// Pure model — no WinForms.
//
// Provenance: ORIGINAL implementation. The parsing rules (R1–R13 below) were
// derived from the binary IFR op format (IfrParser op fields + UEFI HII spec)
// and validated against two independent references:
//   * IFRExtractor ground-truth TXT (e.g. the 84 named VarStores rule R11),
//   * boringboredom/UEFI-Editor site behavior, cross-checked in node
//     (diag/scope_sim.mjs): 297 unique forms incl. 0x2710, 2855 closed
//     suppressions, 9349 questions, 84 var stores, empty scope stack at
//     package end, menu 20/22.
// The site is a behavioral cross-check only — no code is translated from it
// (upstream has no license file; inspired-by credit lives in README.txt).
//
// Rules marked [BYTES] feed the save path (BSupp.Start/End -> Splicer); the
// rest shape the browse tree only. Rules marked [CORPUS] are corpus-validated
// behaviors that LOOK odd but are load-bearing: changing them changes output
// bytes on real boards (the 97-board sweep is the regression gate).

namespace BiosEditor;

// ---------------------------------------------------------------- write-back docs

sealed class BlobEdit
{
    public int Off;
    public byte[] Prev = Array.Empty<byte>();
    public byte[] New = Array.Empty<byte>();
    public string Desc = "";
}

// A same-size-patchable byte range with its own edit log (setupdata / AMITSE blobs).
sealed class BlobDoc
{
    public readonly byte[] Orig;
    public byte[] Work;
    public readonly List<BlobEdit> Edits = new();
    public readonly string Desc;

    // ROM write-back mapping (set at bind time by HiiEditorForm.BindCompanionMaps when
    // the blob was carved out of an LZMA-decoded ROM section): SaveRom re-inserts Work
    // into that section, so companion edits — menu retargets (AMITSE form ids),
    // fingerprint bytes — reach the saved image instead of dying with the session.
    // SecRomOff < 0 or !CanRomWrite => the section is not mappable (raw/non-LZMA
    // section, or inner-file candidate with no two-level chain) and the edits stay
    // blob-export-only, exactly like the pre-write-back behavior.
    public int SecRomOff = -1;
    public int DecOff;
    public bool CanRomWrite;

    public BlobDoc(byte[] orig, string desc) { Orig = orig; Work = orig; Desc = desc; }

    public bool Apply(int off, byte[] nb, string desc)
    {
        if (off < 0 || nb.Length == 0 || off + nb.Length > Work.Length) return false;
        if (ReferenceEquals(Work, Orig)) Work = (byte[])Orig.Clone();
        var prev = new byte[nb.Length];
        Array.Copy(Work, off, prev, 0, nb.Length);
        if (prev.AsSpan().SequenceEqual(nb)) return false;
        Array.Copy(nb, 0, Work, off, nb.Length);
        Edits.Add(new BlobEdit { Off = off, Prev = prev, New = nb, Desc = desc });
        return true;
    }

    public bool Undo()
    {
        if (Edits.Count == 0) return false;
        var e = Edits[Edits.Count - 1];
        Edits.RemoveAt(Edits.Count - 1);
        Array.Copy(e.Prev, 0, Work, e.Off, e.Prev.Length);
        return true;
    }
}

// ---------------------------------------------------------------- suppression splices

sealed class SpliceEvent
{
    public int Off;                                  // blob offset the event acts on
    public byte[] Prev = Array.Empty<byte>();        // bytes removed (empty = pure insert)
    public byte[] Next = Array.Empty<byte>();        // bytes written (empty = pure delete)
    public string Desc = "";
}

static class Splicer
{
    // Materialize work bytes with splice events applied. Events act on ORIGINAL coordinates.
    // Order: ascending Off; at equal Off, deletes (Prev.Length>0) run before inserts.
    // Returns the new bytes plus warnings (prev-byte mismatch, overlap, out of range).
    public static (byte[] Bytes, List<string> Warnings) Materialize(byte[] work, List<SpliceEvent> events)
        => Materialize(work, events, out _);

    // Two-pass round-trip support: outOffs[i] = output-coordinate offset at which input
    // event i acted (-1 if the event was skipped). For an insert event that is where the
    // inserted bytes landed; for a delete, the output position where the deleted bytes
    // were. Undoing pass 1 with a second Materialize over the output: an insert event is
    // undone by a delete event (Prev = inserted bytes) at its outOff; a delete event is
    // undone by an insert event (Next = deleted bytes) at its outOff. Pass-1 outOffs are
    // strictly increasing, so pass-2 events never overlap and prev-checks read untouched
    // M1 bytes — the composition is byte-exact regardless of nesting/order of supps.
    public static (byte[] Bytes, List<string> Warnings) Materialize(byte[] work, List<SpliceEvent> events, out int[] outOffs)
    {
        outOffs = new int[events.Count];
        Array.Fill(outOffs, -1);
        var warns = new List<string>();
        if (events.Count == 0) return (work, warns);
        var sorted = events
            .Select((e, i) => (e, i))
            .OrderBy(x => x.e.Off)
            .ThenBy(x => x.e.Prev.Length > 0 ? 0 : 1)
            .ToList();
        using var ms = new MemoryStream(work.Length + 256);
        int pos = 0;
        foreach (var (e, i) in sorted)
        {
            if (e.Off < pos) { warns.Add($"overlap at 0x{e.Off:X8}: {e.Desc}"); continue; }
            if (e.Off > pos) { ms.Write(work, pos, e.Off - pos); pos = e.Off; }
            outOffs[i] = (int)ms.Length; // output coordinate (pos here is input coordinate == e.Off)
            if (e.Prev.Length > 0)
            {
                if (e.Off + e.Prev.Length > work.Length)
                {
                    warns.Add($"out of range at 0x{e.Off:X8}: {e.Desc}");
                    outOffs[i] = -1;
                    continue;
                }
                if (!work.AsSpan(e.Off, e.Prev.Length).SequenceEqual(e.Prev))
                {
                    warns.Add($"prev mismatch at 0x{e.Off:X8}: {e.Desc}");
                    outOffs[i] = -1;
                    continue;
                }
                pos = e.Off + e.Prev.Length; // delete
            }
            if (e.Next.Length > 0) ms.Write(e.Next, 0, e.Next.Length); // insert / replace
        }
        ms.Write(work, pos, work.Length - pos);
        return (ms.ToArray(), warns);
    }

    // R-SPLICE [BYTES]: at save time, every suppression that is unsuppressed and
    // splicable contributes a pair of events:
    //   insert 29 02 @ Start   +   delete 29 02 @ End.
    public static List<SpliceEvent> DeriveSplices(BrowserModel m)
    {
        var ev = new List<SpliceEvent>();
        foreach (var s in m.Supps)
        {
            if (s.Suppressed || !s.CanSplice) continue;
            ev.Add(new SpliceEvent { Off = s.Start, Next = new byte[] { 0x29, 0x02 }, Desc = $"unsuppress S{s.Index}: insert 2902 @0x{s.Start:X8}" });
            ev.Add(new SpliceEvent { Off = s.End, Prev = new byte[] { 0x29, 0x02 }, Desc = $"unsuppress S{s.Index}: delete 2902 @0x{s.End:X8}" });
        }
        return ev;
    }
}

// ---------------------------------------------------------------- browser records

enum BKind { OneOf, Numeric, CheckBox, String, Ref }

sealed class BSupp
{
    public int Index;                 // S# in parse order (R1: global across packages)
    public IfrOp? Op;
    public int Start = -1;            // R2/R3 result — early-End insertion point [BYTES]
    public int End = -1;              // offset of the closing 29 02 (set at End dispatch) [BYTES]
    public bool Suppressed = true;    // true = suppression in effect
    public readonly List<BQ> Questions = new();
    public bool CanSplice => Start >= 0 && End >= 0 && Start != End;
    // readable-condition support (SuppWhy): the owning package's op stream + this op's
    // index in it + the package's blob offset (same-package preference for Qid lookups).
    public List<IfrOp>? Ops;
    public int OpIdx = -1;
    public int PkgOff = -1;
}

sealed class BOpt
{
    public IfrOp? Op;
    public string Text = "";
    public ushort StrId;            // OptionStringId — rename write-back target
    public long? Value;
    public byte? TvTag;
    public int ValOff = -1;           // offset of the value bytes in the IFR blob (-1 = not editable)
    public int ValSize;
}

sealed class BQ
{
    public IfrOp? Op;
    public BKind Kind;
    public string KindName => Kind switch
    {
        BKind.OneOf => "OneOf", BKind.Numeric => "Numeric", BKind.CheckBox => "CheckBox",
        BKind.String => "String", BKind.Ref => "Ref", _ => "?"
    };
    public string Name = "";
    public string Help = "";
    public ushort Psid, Hsid, Qid, VsId, VarOff;
    public byte? QFlags, Flags;
    public int GrpSize;
    public long? G0, G1, G2;          // Min/Max/Step for Numeric/OneOf
    public byte? StrMin, StrMax;      // String sizes
    public int? Fid;                  // Ref target form id
    public readonly List<BOpt> Options = new();
    public ushort? DefaultId;
    public long? DefaultVal;
    public string VsName = "";
    // setupdata fingerprint (see BrowserModel.FingerprintScan)
    public readonly List<int> FpCands = new();
    public int FpMatch = -1;          // byte offset of the unique match in setupdata (-1 = none/ambiguous)
    public bool FpIsRef;              // isRef gate: pageId only extracted for Ref
    public int PageId, Access, Failsafe, Optimal;   // valid when FpMatch >= 0
    public readonly List<BSupp> Supps = new();
    public BForm? Form;
}

sealed class BForm
{
    public IfrOp? Op;
    public ushort Fid;
    public ushort TitleId;          // Form TitleStringId — rename write-back target
    public string Name = "";
    public int PkgOff;
    public readonly List<BQ> Questions = new();
    public readonly List<BSupp> Supps = new();
    public readonly List<ushort> ReferencedIn = new();   // fids of forms whose Refs point here
}

sealed class VsRec
{
    public ushort Id, Size;
    public string Name = "";
}

sealed class MenuEntry
{
    public int EntryOff;              // offset of the 2-byte formId in the AMITSE blob
    public ushort FormId;
    public string Name = "";
}

// ---------------------------------------------------------------- scope frames

enum FrameKind { Plain, Form, SuppressIf, Numeric, CheckBox, OneOf, String }

// One stack entry per scope-started op (R9). Typed frames dispatch at their End;
// Plain frames (conditionals, FormSet, VarStore, ...) pop silently.
sealed class Frame
{
    public readonly FrameKind Kind;
    public readonly BSupp? Supp;
    public Frame(FrameKind kind, BSupp? supp = null) { Kind = kind; Supp = supp; }
}

// ---------------------------------------------------------------- the model

sealed class BrowserModel
{
    public readonly List<BForm> Forms = new();
    public readonly List<BSupp> Supps = new();
    public readonly List<VsRec> VarStores = new();
    public readonly List<BQ> AllQuestions = new();       // parse order, every created question
    public readonly List<MenuEntry> Menu = new();
    public int OrphanQuestions;                          // questions whose current form was null
    public int UnframedLeft;                             // scope-opens never closed (sanity)
    public readonly List<string> Notes = new();

    public byte[] SetupBlob = Array.Empty<byte>();
    public IfrOp? LastFormSetOp;
    public int FpNull, FpHit, FpMulti;                   // fingerprint statistics

    // ---- R2/R3 [BYTES] — suppression Start offset (where an unsuppressed save
    // inserts the early-closing 29 02; consumed by Splicer.DeriveSplices).
    // i = index of the SuppressIf op in the package op list.
    //   R2 fast path: the condition is a single NON-scope op at i+1 (a bare head,
    //     e.g. "True 46 02" / "EqIdVal 12 06"); the body therefore starts at i+2,
    //     so inserting the End there uncovers the whole body:
    //     Start = ops[i+2].Offset.
    //   R3 nested path: the condition op at i+1 opens a scope (e.g. "Eq {...} 48 82").
    //     Balance the condition subtree starting at i+2 with open=1 (presuming the
    //     scope it opened), counting further scope-starts (+1) and bare Ends (29 02,
    //     -1); Start = first op after the balance point.
    //     [CORPUS] Known consequence: on some layouts the balance lands on the
    //     suppression's own closing End -> Start==End -> CanSplice=false -> an honest
    //     no-op shell (RomSaveMode counts these as emptyShells). Kept as-is because
    //     the 97-board corpus validates these starts; a "corrected" balance would
    //     move splice bytes on those boards.
    internal static int DetermineSuppStart(List<IfrOp> ops, int i)
    {
        if (i + 1 >= ops.Count) return -1;               // no condition op; nothing to anchor on
        var next = ops[i + 1];
        if (!next.ScopeStart)
        {
            // R2: skip the condition op; body starts at i+2.
            return (i + 2 < ops.Count) ? ops[i + 2].Offset : -1;
        }
        // R3: balance the condition subtree from i+2 (open=1 presumes its scope).
        int open = 1, ci = i + 2;
        while (open != 0)
        {
            if (ci >= ops.Count) return -1;
            var l = ops[ci];
            if (l.ScopeStart) open++;
            if (l.Code == 0x29 && l.Length == 2 && !l.ScopeStart) open--;
            ci++;
        }
        return (ci < ops.Count) ? ops[ci].Offset : -1;
    }

    // ---- parse: walk every form package's op stream (see PkgWalker for the rules)
    public static BrowserModel Build(byte[] setupBlob, List<FormPackageRec> frms, Func<ushort, string> resolve)
    {
        var m = new BrowserModel { SetupBlob = setupBlob };
        string R(ushort id) { try { return resolve(id); } catch { return ""; } }

        foreach (var pkg in frms)
            new PkgWalker(m, pkg, R).Run();

        // R13 sanity: a suppression whose End never arrived stays End<0 -> never spliced.
        if (m.Supps.Any(s => s.End < 0))
            m.Notes.Add($"{m.Supps.Count(s => s.End < 0)} suppression(s) never closed");
        return m;
    }

    // ---- fingerprint (R-FP): locate each question's 54-byte setupdata record.
    // Pattern layout (from the record structure, cross-checked against the site's
    // getAdditionalData): qid@0(2), pageId@12(2), access@16(1), hsid@20(2),
    // psid@48(2), failsafe@52(1), optimal@53(1). Site rule: exactly ONE byte-aligned
    // match wins. v1 = byte-aligned anchored full enumeration (qid+hsid dict anchor,
    // psid verify). If the null count diverges from ground truth (7), upgrade to a
    // nibble-accurate scan.
    public void FingerprintScan(byte[] setupData)
    {
        var anchor = new Dictionary<int, List<BQ>>();
        foreach (var q in AllQuestions)
        {
            int key = q.Qid | (q.Hsid << 16);
            if (!anchor.TryGetValue(key, out var l)) anchor[key] = l = new List<BQ>();
            l.Add(q);
        }
        int n = setupData.Length;
        for (int p = 0; p + 54 <= n; p++)
        {
            int key = setupData[p] | (setupData[p + 1] << 8) | (setupData[p + 20] << 16) | (setupData[p + 21] << 24);
            if (!anchor.TryGetValue(key, out var l)) continue;
            foreach (var q in l)
            {
                if (setupData[p + 48] == (q.Psid & 0xFF) && setupData[p + 49] == (q.Psid >> 8))
                    q.FpCands.Add(p);
            }
        }
        foreach (var q in AllQuestions)
        {
            if (q.FpCands.Count == 1)
            {
                int p = q.FpCands[0];
                q.FpMatch = p;
                q.FpIsRef = q.Kind == BKind.Ref;
                q.PageId = setupData[p + 12] | (setupData[p + 13] << 8);
                q.Access = setupData[p + 16];
                q.Failsafe = setupData[p + 52];
                q.Optimal = setupData[p + 53];
                FpHit++;
            }
            else
            {
                FpNull++;
                if (q.FpCands.Count > 1) FpMulti++;
            }
        }
    }

    // ---- menu (R-MENU): AMITSE form-id entries for the browser's top level.
    // The formSetId pattern = GUID Data4 (8 bytes) of the LAST FormSet in the IFR
    // blob = blob[FormSetOp.DataOff+8 .. +16). Scan the AMITSE blob for the 8-byte
    // pattern; on a hit, the le_u16 formId sits at p+8 and the entry offset is p+8;
    // stride 10 bytes after a hit (record pitch); name = first form (parse order)
    // with an equal numeric fid; unnamed entries are kept out.
    public void MenuScan(byte[] amitse)
    {
        var fso = LastFormSetOp;
        if (fso == null) { Notes.Add("no FormSet found — menu scan skipped"); return; }
        int po = fso.DataOff;
        if (po < 0 || po + 16 > SetupBlob.Length) { Notes.Add($"FormSet GUID out of range (DataOff=0x{po:X8})"); return; }
        var pat = new byte[8];
        Array.Copy(SetupBlob, po + 8, pat, 0, 8);
        int p = 0;
        while (p + 10 <= amitse.Length)
        {
            bool hit = true;
            for (int k = 0; k < 8; k++) if (amitse[p + k] != pat[k]) { hit = false; break; }
            if (hit)
            {
                ushort fid = (ushort)(amitse[p + 8] | (amitse[p + 9] << 8));
                var fo = Forms.FirstOrDefault(x => x.Fid == fid);
                if (fo != null) Menu.Add(new MenuEntry { EntryOff = p + 8, FormId = fid, Name = fo.Name });
                p += 10;
            }
            else p++;
        }
    }
}

// ---------------------------------------------------------------- one-package op-stream walk
//
// State machine over a single form package's op stream. All rules are corpus-
// validated (97-board sweep + scope_sim.mjs cross-check); [BYTES] rules feed
// the save path, the rest shape the browse tree.
//
//   R1  [BYTES] One BSupp per bare "0A 82" SuppressIf, Index global across all
//       packages in parse order. Start from R2/R3; End set when its frame pops.
//   R2  [BYTES] SuppStart fast path — see BrowserModel.DetermineSuppStart.
//   R3  [BYTES] SuppStart nested path — see BrowserModel.DetermineSuppStart.
//   R4  The Form flushed at a Form-frame End is the MOST RECENT Form op
//       (curForm), not necessarily the one that opened the frame; an unscoped
//       Form op replaces curForm but never opens a frame, so it is only ever
//       flushed by a later Form frame's End (or never).
//   R5  A question frame's End flushes the most recent question OF THAT KIND
//       (curNum/curCB/curOne/curStr) into curForm, else counts an orphan.
//       Same-kind nesting therefore re-flushes/loses — [CORPUS], validated.
//   R6  A question created while k SuppressIf frames are open belongs to ALL k
//       (both directions: q.Supps and supp.Questions).
//   R7  OneOfOption attaches to the most recent OneOf of the package (curOne —
//       may be stale across closed frames), gated on the innermost TYPED frame
//       being OneOf or SuppressIf. Plain scopes are invisible to the gate.
//   R8  Default writes DefaultId/DefaultVal into the persistent question of
//       the kind named by the innermost typed frame (Numeric/CheckBox/OneOf
//       only), and only when such a frame is open.
//   R9  [BYTES] Every scope-started op pushes a frame (typed or Plain); a bare
//       "29 02" End pops the innermost frame and dispatches on its kind; "29 82"
//       is inert; a pop on an empty stack is inert. A SuppressIf pop closes the
//       innermost still-open suppression (openSupps LIFO): End = this op's offset.
//   R10 Ref is a question but never a typed frame; it attaches to curForm
//       immediately (or orphans) and records target->source fids for R10b.
//       (No scoped Ref exists in the corpus — validated — so a scoped Ref would
//       only push a Plain frame.)
//   R10b After each package's walk, every recorded Ref target fid gains the
//       source form in ReferencedIn (dedup), matched across all forms parsed
//       so far.
//   R11 Only bare VarStore (0x24) is recorded as a VsRec; VarStoreEfi (0x26) is
//       deliberately NOT recorded — it carries an extra Attributes field and
//       counting it would double stores / collide VsIds. Ground truth: 84
//       named stores, all 0x24.
//   R12 The last FormSet op (with a GUID) is remembered for MenuScan.
//   R13 A suppression never closed keeps End<0 -> not splicable; noted.

sealed class PkgWalker
{
    readonly BrowserModel m;
    readonly FormPackageRec pkg;
    readonly List<IfrOp> ops;
    readonly Func<ushort, string> R;

    readonly List<Frame> frames = new();      // R9 scope stack
    readonly List<BSupp> openSupps = new();   // R1/R9 LIFO of still-open suppressions
    readonly Dictionary<ushort, List<ushort>> refMap = new();  // R10/R10b

    // Persistent "most recent X of the package" state — deliberate (R4/R5/R7/R8),
    // NOT accidental: the flush/attach rules name the most recent op of a kind,
    // which can differ from the frame that opened the scope. [CORPUS]-validated.
    BForm? curForm;
    BQ? curNum, curCB, curOne, curStr;

    public PkgWalker(BrowserModel m, FormPackageRec pkg, Func<ushort, string> R)
    {
        this.m = m; this.pkg = pkg; this.ops = pkg.Ops; this.R = R;
    }

    public void Run()
    {
        for (int idx = 0; idx < ops.Count; idx++) Walk(ops[idx], idx);

        if (frames.Count != 0 || openSupps.Count != 0)
            m.Notes.Add($"package 0x{pkg.Offset:X8}: {frames.Count} scope(s), {openSupps.Count} suppression(s) left open");
        FillReferencedIn();
    }

    void Walk(IfrOp op, int idx)
    {
        var f = op.F;
        switch (op.Code)
        {
            case 0x0E: OnFormSet(op, f); break;
            case 0x24: OnVarStore(op, f); break;
            case 0x26: OnVarStoreEfi(op); break;
            case 0x0A when op.Length == 2 && op.ScopeStart: OnSuppressIf(op, idx); break;
            case 0x01: OnForm(op, f); break;
            case 0x0F: OnRef(op, f); break;
            case 0x1C: OnQuestion(op, f, BKind.String); break;
            case 0x07: OnQuestion(op, f, BKind.Numeric); break;
            case 0x06: OnQuestion(op, f, BKind.CheckBox); break;
            case 0x05: OnQuestion(op, f, BKind.OneOf); break;
            case 0x09: OnOneOfOption(op, f); break;
            case 0x5B: OnDefault(op, f); break;
            case 0x29 when op.Length == 2: OnEnd(op); break;
            default:
                // conditionals (19/1E/63/46/48...), FormMap, Guid, ... — Plain scopes (R9)
                if (op.ScopeStart) frames.Add(new Frame(FrameKind.Plain));
                break;
        }
    }

    // R12: FormSet is not a typed frame; the last one with a GUID feeds MenuScan.
    void OnFormSet(IfrOp op, HiiFields? f)
    {
        if (f?.FormSetGuid != null) m.LastFormSetOp = op;
        if (op.ScopeStart) frames.Add(new Frame(FrameKind.Plain));
    }

    // R11: only 0x24 VarStore is recorded.
    void OnVarStore(IfrOp op, HiiFields? f)
    {
        m.VarStores.Add(new VsRec { Id = f?.VsId ?? 0, Size = f?.VsSize ?? 0, Name = f?.VsName ?? "" });
        if (op.ScopeStart) frames.Add(new Frame(FrameKind.Plain));
    }

    // R11: 0x26 VarStoreEfi deliberately unrecorded (extra Attributes field;
    // would double-count stores / collide VsIds — ground truth: 84 named stores).
    void OnVarStoreEfi(IfrOp op)
    {
        if (op.ScopeStart) frames.Add(new Frame(FrameKind.Plain));
    }

    // R1 [BYTES]: one BSupp per bare "0A 82"; Index is global across packages.
    void OnSuppressIf(IfrOp op, int idx)
    {
        var s = new BSupp
        {
            Index = m.Supps.Count,
            Op = op,
            Start = BrowserModel.DetermineSuppStart(ops, idx),   // R2/R3 [BYTES]
            Ops = ops, OpIdx = idx, PkgOff = pkg.Offset
        };
        m.Supps.Add(s);
        frames.Add(new Frame(FrameKind.SuppressIf, s));
        openSupps.Add(s);
    }

    // R4: curForm replaced unconditionally; only scoped Forms open frames.
    void OnForm(IfrOp op, HiiFields? f)
    {
        curForm = new BForm
        {
            Op = op, Fid = f?.FormId ?? 0, TitleId = f?.TitleStringId ?? 0,
            Name = R(f?.TitleStringId ?? 0), PkgOff = pkg.Offset
        };
        if (op.ScopeStart) frames.Add(new Frame(FrameKind.Form)); // unscoped: never flushed on its own (R4)
    }

    // R10/R10b: Ref attaches immediately; never a typed frame.
    void OnRef(IfrOp op, HiiFields? f)
    {
        var q = NewQuestion(op, f, BKind.Ref);
        q.Fid = f?.RefFid;
        q.Form = curForm;
        if (curForm != null) curForm.Questions.Add(q); else m.OrphanQuestions++;
        if (q.Fid is int tf)
        {
            if (!refMap.TryGetValue((ushort)tf, out var l)) refMap[(ushort)tf] = l = new List<ushort>();
            if (curForm != null) l.Add(curForm.Fid);
        }
        if (op.ScopeStart) frames.Add(new Frame(FrameKind.Plain));
    }

    // R5/R6: question kinds String(0x1C)/Numeric(0x07)/CheckBox(0x06)/OneOf(0x05).
    void OnQuestion(IfrOp op, HiiFields? f, BKind kind)
    {
        var q = NewQuestion(op, f, kind);
        switch (kind)
        {
            case BKind.String:
                curStr = q;
                q.StrMin = f?.StrMinSize; q.StrMax = f?.StrMaxSize;
                break;
            case BKind.Numeric:
                // 0x07 carries the Min/Max/Step group (ground-truth count 5764).
                curNum = q;
                q.G0 = f?.G0; q.G1 = f?.G1; q.G2 = f?.G2;
                q.GrpSize = f?.GrpSize ?? 0;
                break;
            case BKind.CheckBox:
                // 0x06 has no Min/Max/Step group (ground-truth count 126).
                curCB = q;
                break;
            case BKind.OneOf:
                curOne = q;
                q.G0 = f?.G0; q.G1 = f?.G1; q.G2 = f?.G2;
                q.GrpSize = f?.GrpSize ?? 0;
                break;
        }
        AttachSupps(q);                                        // R6
        if (op.ScopeStart) frames.Add(new Frame(KindToFrame(kind)));
    }

    // R7: attach to the persistent curOne (may be stale), gated on the innermost
    // typed frame being OneOf or SuppressIf.
    void OnOneOfOption(IfrOp op, HiiFields? f)
    {
        var top = TopTypedFrame();
        if (top != null && (top.Kind == FrameKind.OneOf || top.Kind == FrameKind.SuppressIf))
        {
            if (curOne != null)
            {
                var tag = f?.TvTag;
                int vsz = tag is null ? 0 : TvValueSize(tag.Value);
                int voff = (vsz > 0 && op.HasData && op.DataLen >= vsz) ? op.DataOff + op.DataLen - vsz : -1;
                curOne.Options.Add(new BOpt
                {
                    Op = op,
                    StrId = f?.OptionStringId ?? 0,
                    Text = R(f?.OptionStringId ?? 0),
                    Value = TvValueToLong(f?.TvValue),
                    TvTag = tag,
                    ValOff = voff,
                    ValSize = vsz
                });
            }
            else m.Notes.Add($"oneOfOption with no persistent OneOf @0x{op.Offset:X8}");
        }
        if (op.ScopeStart) frames.Add(new Frame(FrameKind.Plain));
    }

    // R8: Default writes into the persistent question named by the innermost
    // typed frame's kind, only when one is open.
    void OnDefault(IfrOp op, HiiFields? f)
    {
        var top = TopTypedFrame();
        if (top != null)
        {
            var target = top.Kind switch
            {
                FrameKind.Numeric => curNum,
                FrameKind.CheckBox => curCB,
                FrameKind.OneOf => curOne,
                _ => null
            };
            if (target != null)
            {
                target.DefaultId = f?.ResetDefaultId;
                target.DefaultVal = TvValueToLong(f?.TvValue);
            }
        }
        if (op.ScopeStart) frames.Add(new Frame(FrameKind.Plain)); // scoped Defaults close via their own End
    }

    // R9 [BYTES]: bare "29 02" pops the innermost frame and dispatches.
    void OnEnd(IfrOp op)
    {
        if (op.ScopeStart) return;              // "29 82": inert
        if (frames.Count == 0) return;          // pop on empty stack: inert
        var top = frames[frames.Count - 1];
        frames.RemoveAt(frames.Count - 1);
        switch (top.Kind)
        {
            case FrameKind.Plain:
                break;                          // non-typed scope: pop only
            case FrameKind.Form:
                if (curForm != null) m.Forms.Add(curForm);   // R4
                break;
            case FrameKind.Numeric:
                FlushQuestion(curNum);          // R5
                break;
            case FrameKind.CheckBox:
                FlushQuestion(curCB);
                break;
            case FrameKind.OneOf:
                FlushQuestion(curOne);
                break;
            case FrameKind.String:
                FlushQuestion(curStr);
                break;
            case FrameKind.SuppressIf:
                // R9: close the innermost still-open suppression; End = this offset [BYTES].
                if (openSupps.Count == 0) m.Notes.Add($"suppression pop on empty @0x{op.Offset:X8}");
                else
                {
                    var s = openSupps[openSupps.Count - 1];
                    openSupps.RemoveAt(openSupps.Count - 1);
                    s.End = op.Offset;
                }
                break;
        }
    }

    // R5: flush the persistent question of that kind into curForm, else orphan.
    void FlushQuestion(BQ? q)
    {
        if (curForm != null && q != null) curForm.Questions.Add(q); else m.OrphanQuestions++;
    }

    // R6: a question belongs to ALL SuppressIf frames currently open.
    void AttachSupps(BQ q)
    {
        q.Form = curForm;
        foreach (var fr in frames)
            if (fr.Kind == FrameKind.SuppressIf && fr.Supp != null)
            {
                q.Supps.Add(fr.Supp);
                fr.Supp.Questions.Add(q);
            }
    }

    // R7/R8 gate: innermost TYPED frame (Plain scopes are invisible to it).
    Frame? TopTypedFrame()
    {
        for (int k = frames.Count - 1; k >= 0; k--)
            if (frames[k].Kind != FrameKind.Plain) return frames[k];
        return null;
    }

    // R10b: Ref target -> source-form cross reference (dedup), per package.
    void FillReferencedIn()
    {
        foreach (var kv in refMap)
            foreach (var src in kv.Value)
                foreach (var fo in m.Forms)
                    if (fo.Fid == kv.Key && !fo.ReferencedIn.Contains(src)) fo.ReferencedIn.Add(src);
    }

    BQ NewQuestion(IfrOp op, HiiFields? f, BKind kind)
    {
        var q = new BQ
        {
            Op = op, Kind = kind,
            Name = R(f?.Psid ?? 0), Help = R(f?.Hsid ?? 0),
            Psid = f?.Psid ?? 0, Hsid = f?.Hsid ?? 0, Qid = f?.Qid ?? 0,
            VsId = f?.Vsid ?? 0, VarOff = f?.Vsin ?? 0,
            QFlags = f?.QFlags, Flags = f?.Flags
        };
        var vs = m.VarStores.FirstOrDefault(v => v.Id == q.VsId);
        if (vs != null) q.VsName = vs.Name;
        m.AllQuestions.Add(q);
        return q;
    }

    static FrameKind KindToFrame(BKind kind) => kind switch
    {
        BKind.String => FrameKind.String,
        BKind.Numeric => FrameKind.Numeric,
        BKind.CheckBox => FrameKind.CheckBox,
        BKind.OneOf => FrameKind.OneOf,
        _ => FrameKind.Plain
    };

    static int TvValueSize(byte tag) => tag switch
    {
        0x00 => 1, 0x01 => 2, 0x02 => 4, 0x03 => 8, 0x04 => 1,
        0x05 => 3, 0x06 => 3, 0x07 => 2, 0x0A => 2,
        _ => 0   // 0x08 other / 0x09 undefined / 0x0B buffer / 0x0C hii-ref: size not fixed here
    };

    static long? TvValueToLong(object? v) => v switch
    {
        byte b => b, ushort u => u, uint u => u, ulong u => (long)Math.Min(u, long.MaxValue),
        bool bb => bb ? 1 : 0, _ => null
    };
}