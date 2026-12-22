// SuppWhy.cs — readable rendering of suppress-if conditions ("what is this suppressed by?").
//
// Condition structure (empirically established from the IFRExtractor ground-truth TXT,
// m899.bin.0.0.en-US.uefi.ifr.txt, and mirrored by BrowserModel.DetermineSuppStart):
//   0A 82 SuppressIf | <condition expression> | <body statements> | 29 02 End
//   * BARE head (ops[i+1] without the 0x80 scope bit — e.g. "EqIdVal 12 06", "True 46 02"):
//     the condition is EXACTLY ONE op; the body starts at ops[i+2] (the fast path of
//     DetermineSuppStart). The suppression's own End sits after the body.
//   * SCOPED head (0x80 bit — e.g. "EqIdVal 12 86", "QuestionRef1 40 84", "Get 2B 87"):
//     the condition runs until the balance (start 1 for the head, +1 per scope-start op
//     from i+2, -1 per non-scope End 29 02) hits 0 — the same walk as DetermineSuppStart's
//     nested path; the body starts right after that closing End.
// Conditions are FLAT POSTFIX (stack) expressions; the evaluator below rebuilds the tree
// with per-opcode arities and renders infix with full parentheses plus natural-language
// phrasings for the common heads ("when 'I2C Channel' is 'I2C3'", "when 'X' is one of …").
//
// Referenced questions are frequently HIDDEN numerics with empty prompts defined LATER in
// the blob (forward refs) — the index below records every question-style op (Qid → kind,
// prompt id, varstore, offset, OneOf options, enclosing form) so nameless refs still get
// readable fallback context ("'Q 0x2084' (Numeric, SetupVolatileData+0x0)").
//
// Arity table: leaf/unary/binary/ternary per the UEFI HII spec expression grammar. Ops the
// table does not know (or that leave the stack != 1 after evaluation) fail with a reason —
// the --suppwhy census counts them so the 97-board sweep can correct the table from evidence.
namespace BiosEditor;

// ---------------------------------------------------------------- index

sealed class SWOptionRec
{
    public ushort StrId;
    public long? Value;
    public int OpOff;
}

sealed class SWQRec
{
    public ushort Qid, Psid, VsId, VarOff, FormTitleId;
    public byte KindCode;
    public int PkgOff, OpOff;
    public string KindName = "";
    public readonly List<SWOptionRec> Options = new();
}

sealed class SuppWhyIndex
{
    public readonly Dictionary<ushort, List<SWQRec>> Qids = new();
    public readonly Dictionary<ushort, string> VsNames = new();

    static string KindOf(byte code) => code switch
    {
        0x05 => "OneOf", 0x06 => "CheckBox", 0x07 => "Numeric", 0x08 => "Password",
        0x0F => "Ref", 0x1A => "Date", 0x1B => "Time", 0x1C => "String", 0x23 => "OrderedList",
        _ => "?"
    };

    static long? TvLong(object? v) => v switch
    {
        byte b => b, ushort u => u, uint u => u, ulong u => (long)Math.Min(u, long.MaxValue),
        bool bb => bb ? 1 : 0, _ => null
    };

    public static SuppWhyIndex Build(List<FormPackageRec> frms)
    {
        var idx = new SuppWhyIndex();
        foreach (var rec in frms)
        {
            SWQRec? curOne = null;
            ushort curFormTitle = 0;
            foreach (var op in rec.Ops)
            {
                var f = op.F;
                switch (op.Code)
                {
                    case 0x01: // Form — remember its title for nameless-ref context
                        curFormTitle = f?.TitleStringId ?? 0;
                        break;
                    case 0x05: case 0x06: case 0x07: case 0x08: case 0x0F:
                    case 0x1A: case 0x1B: case 0x1C: case 0x23:
                        if (f?.Qid is ushort qid)
                        {
                            var q = new SWQRec
                            {
                                Qid = qid, Psid = f.Psid ?? 0, VsId = f.Vsid ?? 0, VarOff = f.Vsin ?? 0,
                                KindCode = op.Code, KindName = KindOf(op.Code),
                                PkgOff = rec.Offset, OpOff = op.Offset, FormTitleId = curFormTitle
                            };
                            if (!idx.Qids.TryGetValue(qid, out var l)) idx.Qids[qid] = l = new List<SWQRec>();
                            l.Add(q);
                            curOne = op.Code == 0x05 ? q : curOne;
                        }
                        break;
                    case 0x09: // OneOfOption — attach to the most recent OneOf in op order
                        if (curOne != null && f?.OptionStringId is ushort os)
                            curOne.Options.Add(new SWOptionRec { StrId = os, Value = TvLong(f.TvValue), OpOff = op.Offset });
                        break;
                    case 0x24: case 0x26: // VarStore / VarStoreEfi — names for Get/Set rendering
                        if (f?.VsId is ushort vs && !string.IsNullOrEmpty(f.VsName)) idx.VsNames[vs] = f.VsName!;
                        break;
                }
            }
        }
        return idx;
    }

    // Prefer a record from the same package as the suppression (Qids can collide across
    // packages); fall back to the first definition.
    public SWQRec? Find(ushort qid, int preferPkgOff)
    {
        if (!Qids.TryGetValue(qid, out var l)) return null;
        if (preferPkgOff >= 0)
            foreach (var q in l) if (q.PkgOff == preferPkgOff) return q;
        return l[0];
    }
}

// ---------------------------------------------------------------- renderer

static class SuppWhy
{
    public sealed class Result
    {
        public bool Ok;
        public string Text = "";          // readable condition (Ok) or "" (fail)
        public string FailReason = "";    // why parsing failed (never Ok)
        public byte HeadCode;            // ops[i+1].Code
        public bool ScopedHead;          // head had the 0x80 scope bit
        public int CondLen;              // number of condition ops
        public int EndIdx = -1;          // index of the condition's closing End (scoped) or i+1 (bare)
        public int RefTotal, RefNamed, RefNameless, RefMissing, RefOptMatched;
        public readonly List<byte> UnknownOps = new();   // op codes the arity table missed
        // Every question this condition references (deduped by Qid), with the context a full
        // report needs: kind, name (if any), varstore+offset, definition site, form, options.
        public readonly List<(ushort Qid, string Desc)> Refs = new();
        // Structured twin of Refs for click-to-navigate UIs (browser dependency pane):
        // carries the index record + resolved prompt next to the display text.
        public sealed class RefInfo
        {
            public ushort Qid;
            public SWQRec? Rec;          // null = not found in any form package
            public string Name = "";     // resolved prompt ("" = nameless)
            public string Desc = "";     // same text as the Refs tuple
        }
        public readonly List<RefInfo> RefInfos = new();
        internal readonly HashSet<ushort> _refSeen = new();
    }

    enum Role { Pred, Val }   // predicate (truthiness) vs numeric operand context

    sealed class SWNode
    {
        public IfrOp Op = null!;
        public string Name = "";
        public readonly List<SWNode> Ch = new();
        public string Leaf = "";         // pre-rendered operand text (Val role)
        public string LeafPred = "";     // pre-rendered predicate text (Pred role)
    }

    // (pop, push) per opcode; -1 = unknown to the table (census-flagged).
    static (int, int) Arity(byte c) => c switch
    {
        // leaves
        0x12 or 0x13 or 0x14 or 0x2B or 0x2D or 0x3F or 0x40 or 0x41 or 0x51 => (0, 1),
        0x42 or 0x43 or 0x44 or 0x45 or 0x46 or 0x47 or 0x52 or 0x53 or 0x54 or 0x55 => (0, 1),
        0x4E or 0x4F or 0x58 or 0x28 or 0x60 => (0, 1),
        // unary
        0x17 or 0x37 or 0x20 or 0x21 or 0x48 or 0x49 or 0x4A or 0x56 => (1, 1),
        // binary
        0x15 or 0x16 or 0x2A or 0x64 or 0x2F or 0x30 or 0x31 or 0x32 or 0x33 or 0x34 => (2, 1),
        0x35 or 0x36 or 0x38 or 0x39 or 0x3A or 0x3B or 0x3C or 0x3D or 0x3E => (2, 1),
        0x4C or 0x4D or 0x59 or 0x5E => (2, 1),
        // ternary
        0x4B or 0x50 => (3, 1),
        // stack-duplicating
        0x57 => (1, 2),
        // sinks (write a value somewhere; push nothing)
        0x2C or 0x2E => (1, 0),
        _ => (-1, -1)
    };

    static bool IsEnd(IfrOp op) => op.Code == 0x29 && op.Length == 2 && !op.ScopeStart;

    public static bool IsSuppressIfCode(byte c) => c is 0x0A or 0x10 or 0x11 or 0x19 or 0x1E or 0x63;

    // Render the condition of the suppress-if-like op at ops[i]. Pure: no blob edits, no
    // model state — everything comes from the parsed op fields + the index.
    public static Result Describe(byte[] blob, List<IfrOp> ops, int i, SuppWhyIndex idx,
        Func<ushort, string> resolve, int preferPkgOff = -1)
    {
        var r = new Result();
        try { return DescribeCore(blob, ops, i, idx, resolve, preferPkgOff, r); }
        catch (Exception ex) { r.Ok = false; r.FailReason = "exception: " + ex.Message; return r; }
    }

    static Result DescribeCore(byte[] blob, List<IfrOp> ops, int i, SuppWhyIndex idx,
        Func<ushort, string> resolve, int preferPkgOff, Result r)
    {
        if (i < 0 || i >= ops.Count) { r.FailReason = "op index out of range"; return r; }
        if (!IsSuppressIfCode(ops[i].Code)) { r.FailReason = $"op 0x{ops[i].Code:X2} is not a suppress-if-family op"; return r; }
        if (i + 1 >= ops.Count) { r.FailReason = "no condition op after the head"; return r; }
        r.HeadCode = ops[i + 1].Code;

        // ---- extent ----
        int endIdx;
        if (ops[i + 1].ScopeStart)
        {
            r.ScopedHead = true;
            int bal = 1, j = i + 2;
            endIdx = -1;
            while (j < ops.Count)
            {
                if (ops[j].ScopeStart) bal++;
                if (IsEnd(ops[j])) { bal--; if (bal == 0) { endIdx = j; break; } }
                j++;
            }
            if (endIdx < 0) { r.FailReason = "unbalanced scoped condition (no closing End)"; return r; }
        }
        else { r.ScopedHead = false; endIdx = i + 1; } // bare head: condition is exactly one op

        r.EndIdx = endIdx;
        // Condition ops are ops[i+1 .. condEnd): scoped — the head op plus operands up to
        // (not including) the bal-0 End; bare — the single head op itself (endIdx == i+1).
        int condEnd = r.ScopedHead ? endIdx : endIdx + 1;
        r.CondLen = condEnd - (i + 1);

        // ---- postfix evaluation ----
        var stack = new List<SWNode>();
        for (int j = i + 1; j < condEnd; j++)
        {
            var op = ops[j];
            var (pop, push) = Arity(op.Code);
            if (pop < 0)
            {
                r.UnknownOps.Add(op.Code);
                r.FailReason = $"unknown op {IfrOpcodes.Name(op.Code)} (0x{op.Code:X2}) @0x{op.Offset:X8}";
                return r;
            }
            if (stack.Count < pop) { r.FailReason = $"stack underflow at {IfrOpcodes.Name(op.Code)} (0x{op.Code:X2}) @0x{op.Offset:X8}"; return r; }
            var node = new SWNode { Op = op, Name = IfrOpcodes.Name(op.Code) };
            for (int k = 0; k < pop; k++)
            {
                int top = stack.Count - 1 - k; // first popped = top of stack = LAST operand
                node.Ch.Add(stack[top]);
            }
            node.Ch.Reverse(); // Ch[0] = deepest (pushed first), Ch[pop-1] = top
            if (op.Code == 0x57 && node.Ch.Count == 1) node.Ch.Add(node.Ch[0]); // Dup: keep both copies visible
            BuildLeaf(node, idx, resolve, preferPkgOff, r);
            if (pop > 0) stack.RemoveRange(stack.Count - pop, pop); // consume exactly the children
            for (int k = 0; k < push; k++) stack.Add(node);
        }
        if (stack.Count != 1) { r.FailReason = $"condition did not reduce to one value (stack depth {stack.Count})"; return r; }

        r.Ok = true;
        r.Text = Render(stack[0], Root, idx, resolve, preferPkgOff, r);
        return r;
    }

    // ---- leaf pre-rendering (operand + predicate variants) ----
    static void BuildLeaf(SWNode n, SuppWhyIndex idx, Func<ushort, string> resolve, int preferPkgOff, Result r)
    {
        var f = n.Op.F;
        void NoteRef(ushort qid, SWQRec? q, string nm)
        {
            if (!r._refSeen.Add(qid)) return; // one entry per Qid per condition
            if (q == null)
            {
                r.Refs.Add((qid, "not found in any form package"));
                r.RefInfos.Add(new Result.RefInfo { Qid = qid, Rec = null, Name = nm, Desc = "not found in any form package" });
                return;
            }
            string vs = idx.VsNames.TryGetValue(q.VsId, out var vn) ? $"'{vn}'" : $"0x{q.VsId:X4}";
            string ft = q.FormTitleId == 0 ? "" : resolve(q.FormTitleId);
            if (ft.StartsWith("(str ")) ft = "";
            string desc =
                $"{q.KindName}{(nm.Length > 0 ? " '" + nm + "'" : "")}, VS {vs}+0x{q.VarOff:X4}, defined @0x{q.OpOff:X8}" +
                (ft.Length > 0 ? $" on form '{ft}'" : "") +
                (q.Options.Count > 0 ? $", {q.Options.Count} options" : "");
            r.Refs.Add((qid, desc));
            r.RefInfos.Add(new Result.RefInfo { Qid = qid, Rec = q, Name = nm, Desc = desc });

        }
        string QName(ushort qid)
        {
            r.RefTotal++;
            var q = idx.Find(qid, preferPkgOff);
            if (q == null) { r.RefMissing++; NoteRef(qid, null, ""); return $"'Q 0x{qid:X4}' (not in blob)"; }
            string nm = q.Psid == 0 ? "" : resolve(q.Psid);
            if (!string.IsNullOrEmpty(nm) && !nm.StartsWith("(str ")) { r.RefNamed++; NoteRef(qid, q, nm); return $"'{nm}'"; }
            r.RefNameless++; NoteRef(qid, q, "");
            string vs = idx.VsNames.TryGetValue(q.VsId, out var vn) ? vn : $"0x{q.VsId:X4}";
            return $"'Q 0x{qid:X4}' ({q.KindName}, {vs}+0x{q.VarOff:X4})";
        }
        string OptText(ushort qid, long? val)
        {
            var q = idx.Find(qid, preferPkgOff);
            if (q == null || val is null) return null!;
            foreach (var o in q.Options) if (o.Value == val) { r.RefOptMatched++; return resolve(o.StrId); }
            return null!;
        }

        switch (n.Op.Code)
        {
            case 0x12: // EqIdVal
                {
                    ushort qid = f?.EqQuestionId ?? 0;
                    long v = f?.EqValue ?? 0;
                    var q = idx.Find(qid, preferPkgOff);
                    string name = QName(qid);
                    string opt = q?.KindCode == 0x05 ? (OptText(qid, v) ?? "") : "";
                    string val = opt.Length > 0 && !opt.StartsWith("(str ") ? $"'{opt}'" : v.ToString();
                    if (q?.KindCode == 0x06) // CheckBox
                    {
                        n.Leaf = $"{name} == {(v != 0 ? 1 : 0)}";
                        n.LeafPred = v != 0 ? $"{name} is checked" : $"{name} is unchecked";
                    }
                    else if (opt.Length > 0 && !opt.StartsWith("(str "))
                    {
                        n.Leaf = $"{name} == {val}";
                        n.LeafPred = $"{name} is {val}";
                    }
                    else
                    {
                        n.Leaf = $"{name} == {val}";
                        n.LeafPred = $"{name} = {val}";
                    }
                    break;
                }
            case 0x13: // EqIdId
                {
                    ushort a = f?.EqQuestionId ?? 0, b = f?.EqOtherId ?? 0;
                    n.Leaf = n.LeafPred = $"{QName(a)} == {QName(b)}";
                    break;
                }
            case 0x14: // EqIdValList
                {
                    ushort qid = f?.EqQuestionId ?? 0;
                    var vals = f?.EqValues ?? new List<ushort>();
                    string name = QName(qid);
                    var q = idx.Find(qid, preferPkgOff);
                    var texts = new List<string>();
                    bool allOpt = q?.KindCode == 0x05 && vals.Count > 0;
                    foreach (var v in vals)
                    {
                        string? t = allOpt ? OptText(qid, v) : null;
                        texts.Add(t is { Length: > 0 } && !t.StartsWith("(str ") ? $"'{t}'" : v.ToString());
                    }
                    n.Leaf = n.LeafPred = $"{name} is one of [{string.Join(", ", texts)}]";
                    break;
                }
            case 0x40: case 0x41: case 0x51: // QuestionRef1/2/3
                {
                    ushort qid = f?.EqQuestionId ?? 0;
                    string name = QName(qid);
                    n.Leaf = name;
                    n.LeafPred = $"{name} ≠ 0";
                    break;
                }
            case 0x2B: case 0x2C: // Get / Set
                {
                    ushort vs = f?.VsId ?? 0, info = f?.VsInfo ?? 0;
                    string vsName = idx.VsNames.TryGetValue(vs, out var vn) ? $"'{vn}'" : $"0x{vs:X4}";
                    string loc = $"VS {vsName}@0x{info:X4}";
                    n.Leaf = loc;
                    n.LeafPred = $"{loc} ≠ 0";
                    break;
                }
            case 0x42: n.Leaf = n.LeafPred = (f?.U8Val ?? 0).ToString(); break;
            case 0x43: n.Leaf = n.LeafPred = (f?.U16Val ?? 0).ToString(); break;
            case 0x44: n.Leaf = n.LeafPred = (f?.U32Val ?? 0).ToString(); break;
            case 0x45: n.Leaf = n.LeafPred = (f?.U64Val ?? 0).ToString(); break;
            case 0x46: n.Leaf = n.LeafPred = "true"; break;
            case 0x47: n.Leaf = n.LeafPred = "false"; break;
            case 0x52: n.Leaf = n.LeafPred = "0"; break;
            case 0x53: n.Leaf = n.LeafPred = "1"; break;
            case 0x54: n.Leaf = n.LeafPred = "-1 (ones)"; break;
            case 0x55: n.Leaf = n.LeafPred = "undefined"; break;
            case 0x58: n.Leaf = "current question's value"; n.LeafPred = "current question ≠ 0"; break;
            case 0x4E: case 0x4F: n.Leaf = n.LeafPred = $"string 0x{f?.U16Val ?? 0:X4}"; break;
            case 0x2D: n.Leaf = n.LeafPred = "question value or default"; break; // Read
            default:
                n.Leaf = n.LeafPred = $"{n.Name}(...)";
                break;
        }
    }

    // ---- infix rendering ----
    // Roles: the tree ROOT gets natural-language phrasings ("always", "when 'X' is …");
    // Pred children render their predicate text ("'X' ≠ 0", "'X' == v"); Val children
    // render their operand text (numbers, "'X'", "VS 'Setup'@0x12").
    const int Root = 2, Pred = 1, Val = 0;

    static string Render(SWNode n, int role, SuppWhyIndex idx, Func<ushort, string> resolve, int preferPkgOff, Result r)
    {
        if (n.Ch.Count == 0)
        {
            if (role == Root)
                switch (n.Op.Code)
                {
                    case 0x46: return "always";
                    case 0x47: return "never";
                    case 0x45 when n.Op.F?.U64Val == 0: return "never";
                    case 0x42 when n.Op.F?.U8Val == 0: return "never";
                    case 0x52: return "never";
                    case 0x12: case 0x13: case 0x14: case 0x40: case 0x41: case 0x2B:
                        return "when " + n.LeafPred;
                }
            return role == Val ? n.Leaf : n.LeafPred;
        }

        string P(SWNode c) => Render(c, Pred, idx, resolve, preferPkgOff, r);   // predicate child
        string V(SWNode c) => Render(c, Val, idx, resolve, preferPkgOff, r);    // operand child

        switch (n.Op.Code)
        {
            case 0x17: return $"!({P(n.Ch[0])})";                                        // Not
            case 0x37: return $"~({V(n.Ch[0])})";                                        // BitwiseNot
            case 0x15: return $"({P(n.Ch[0])} && {P(n.Ch[1])})";                         // And
            case 0x16: return $"({P(n.Ch[0])} || {P(n.Ch[1])})";                         // Or
            case 0x2F: return $"({V(n.Ch[0])} == {V(n.Ch[1])})";                         // Equal
            case 0x30: return $"({V(n.Ch[0])} != {V(n.Ch[1])})";                         // NotEqual
            case 0x31: return $"({V(n.Ch[0])} > {V(n.Ch[1])})";                          // GreaterThan
            case 0x32: return $"({V(n.Ch[0])} >= {V(n.Ch[1])})";                         // GreaterEqual
            case 0x33: return $"({V(n.Ch[0])} < {V(n.Ch[1])})";                          // LessThan
            case 0x34: return $"({V(n.Ch[0])} <= {V(n.Ch[1])})";                         // LessEqual
            case 0x35: return $"({V(n.Ch[0])} & {V(n.Ch[1])})";                          // BitwiseAnd
            case 0x36: return $"({V(n.Ch[0])} | {V(n.Ch[1])})";                          // BitwiseOr
            case 0x38: return $"({V(n.Ch[0])} << {V(n.Ch[1])})";                         // ShiftLeft
            case 0x39: return $"({V(n.Ch[0])} >> {V(n.Ch[1])})";                         // ShiftRight
            case 0x3A: return $"({V(n.Ch[0])} + {V(n.Ch[1])})";                          // Add
            case 0x3B: return $"({V(n.Ch[0])} - {V(n.Ch[1])})";                          // Substract
            case 0x3C: return $"({V(n.Ch[0])} * {V(n.Ch[1])})";                          // Multiply
            case 0x3D: return $"({V(n.Ch[0])} / {V(n.Ch[1])})";                          // Divide
            case 0x3E: return $"({V(n.Ch[0])} % {V(n.Ch[1])})";                          // Modulo
            case 0x50: return $"({P(n.Ch[0])}) ? ({P(n.Ch[1])}) : ({P(n.Ch[2])})";       // Conditional
            case 0x4B: return $"Mid({V(n.Ch[0])}, {V(n.Ch[1])}, {V(n.Ch[2])})";          // Mid
            case 0x57: return $"({V(n.Ch[0])})";                                         // Dup (renders its source)
            default:
                // remaining known-arity ops render generically; string ops keep their names
                string sym = n.Op.Code switch
                {
                    0x2A or 0x64 => "match", 0x4C => "find", 0x4D => "token", 0x59 => "span",
                    0x5E => "catenate", 0x20 => "lower", 0x21 => "upper", 0x48 => "toUint",
                    0x49 => "toString", 0x4A => "toBool", 0x56 => "length",
                    _ => n.Name.ToLowerInvariant()
                };
                if (n.Ch.Count == 1) return $"{sym}({P(n.Ch[0])})";
                if (n.Ch.Count == 3) return $"({P(n.Ch[0])} {sym} {P(n.Ch[1])} {P(n.Ch[2])})";
                return $"({P(n.Ch[0])} {sym} {P(n.Ch[1])})";
        }
    }

    // ---- convenience wrappers ----

    public static string Text(Result r) => r.Ok ? r.Text : "(unparsed: " + r.FailReason + ")";

    // One-line summary for menus/tooltips: state-agnostic.
    public static string OneLine(Result r, int max)
    {
        string t = Text(r);
        return t.Length <= max ? t : t.Substring(0, max) + "…";
    }
}