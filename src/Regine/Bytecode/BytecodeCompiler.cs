using Regine.Analysis;
using Regine.Ast;
using Regine.Simd;
using Regine.Unicode;

namespace Regine.Bytecode;

/// <summary>
/// Compiles an optimized <see cref="AnalyzedRegExp"/> AST into a compact <see cref="BytecodeProgram"/>
/// supporting forward matching, variable-length reverse lookbehinds, SIMD char-class loops,
/// ES2025 duplicate named backreferences, and exact ECMA-262 capture-reset &amp; empty-check semantics.
/// </summary>
public sealed class BytecodeCompiler
{
    private readonly List<int> _code = new(128);
    private readonly List<string> _literals = new(8);
    private readonly List<SimdScanners.AsciiIgnoreCaseLiteral> _asciiIcLiterals = new(4);
    private readonly List<SimdScanners.CompiledCharClass> _charClasses = new(8);
    private readonly List<BackRefInfo> _backRefs = new(2);
    private int _loopRegCount;
    private int _unrollBudget = 128;
    private bool _isDeterministic = true;
    private ulong _uncondCapRegMask;

    public static BytecodeProgram Compile(AnalyzedRegExp analyzed)
    {
        var compiler = new BytecodeCompiler();
        compiler.EmitNode(analyzed.OptimizedRoot, forward: true, nextNode: null);
        compiler.Emit(OpCode.Success);

        int capCount = analyzed.Parsed.CaptureCount;
        bool isDet = compiler._isDeterministic && compiler._loopRegCount == 0;
        bool allCapsUncond = isDet && capCount <= 31;
        if (allCapsUncond && capCount > 0)
        {
            for (int r = 2; r < (capCount + 1) * 2; r++)
            {
                if ((compiler._uncondCapRegMask & (1UL << r)) == 0)
                {
                    allCapsUncond = false;
                    break;
                }
            }
        }

        return new BytecodeProgram
        {
            Code = compiler._code.ToArray(),
            Literals = compiler._literals.ToArray(),
            AsciiIcLiterals = compiler._asciiIcLiterals.ToArray(),
            CharClasses = compiler._charClasses.ToArray(),
            BackRefs = compiler._backRefs.ToArray(),
            CaptureCount = capCount,
            LoopRegCount = compiler._loopRegCount,
            MinMatchLength = analyzed.MinLength,
            UnicodeMode = analyzed.Parsed.Flags.IsUnicodeMode(),
            Prefilter = analyzed.Prefilter,
            IsDeterministic = isDet,
            AllCapturesUnconditional = allCapsUncond,
        };
    }

    private void TrackOp(OpCode op)
    {
        if (_isDeterministic && !IsDeterministicOp(op))
            _isDeterministic = false;
    }

    private static bool IsDeterministicOp(OpCode op) => op switch
    {
        OpCode.Success or
        OpCode.MatchChar or
        OpCode.MatchLiteral or
        OpCode.MatchLiteralAsciiIC or
        OpCode.MatchCharClass or
        OpCode.AtomicLoopCharClass or
        OpCode.DisjointAltLoop or
        OpCode.AtomicLoopUnicodeNegated or
        OpCode.AssertStartOfInput or
        OpCode.AssertEndOfInput or
        OpCode.AssertStartOfLine or
        OpCode.AssertEndOfLine or
        OpCode.AssertWordBoundary or
        OpCode.AssertNonWordBoundary or
        OpCode.AssertLookbehindChar or
        OpCode.AssertLookbehindLiteral or
        OpCode.AssertLookaheadChar or
        OpCode.AssertLookaheadLiteral or
        OpCode.SetCaptureRegister => true,
        _ => false,
    };

    private void Emit(int v) => _code.Add(v);
    private void Emit(OpCode op) { TrackOp(op); _code.Add((int)op); }
    private void Emit(OpCode op, int a)
    {
        TrackOp(op);
        if (op == OpCode.SetCaptureRegister && _isDeterministic && (uint)a < 64)
            _uncondCapRegMask |= 1UL << a;
        _code.Add((int)op); _code.Add(a);
    }
    private void Emit(OpCode op, int a, int b) { TrackOp(op); _code.Add((int)op); _code.Add(a); _code.Add(b); }
    private void Emit(OpCode op, int a, int b, int c) { TrackOp(op); _code.Add((int)op); _code.Add(a); _code.Add(b); _code.Add(c); }
    private void Emit(OpCode op, int a, int b, int c, int d) { TrackOp(op); _code.Add((int)op); _code.Add(a); _code.Add(b); _code.Add(c); _code.Add(d); }
    private void Emit(OpCode op, int a, int b, int c, int d, int e) { TrackOp(op); _code.Add((int)op); _code.Add(a); _code.Add(b); _code.Add(c); _code.Add(d); _code.Add(e); }

    private int ReservePatch()
    {
        int pos = _code.Count;
        _code.Add(0);
        return pos;
    }

    private void Patch(int patchPos, int targetIp) => _code[patchPos] = targetIp;

    private int AddLiteral(string lit)
    {
        int idx = _literals.Count;
        _literals.Add(lit);
        return idx;
    }

    private int AddAsciiIcLiteral(string lit)
    {
        int idx = _asciiIcLiterals.Count;
        _asciiIcLiterals.Add(new SimdScanners.AsciiIgnoreCaseLiteral(lit));
        return idx;
    }

    private int AddCharClass(CharClassNode cc)
    {
        int idx = _charClasses.Count;
        _charClasses.Add(cc.GetCompiled());
        return idx;
    }

    private void EmitNode(RegExpNode node, bool forward, RegExpNode? nextNode = null, bool requirePosZero = false)
    {
        if (forward && requirePosZero && node.MinLength > 0)
        {
            Emit(OpCode.Fail);
            return;
        }

        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
                break;

            case RegExpNodeKind.Atom:
                EmitAtom((AtomNode)node, forward);
                break;

            case RegExpNodeKind.CharClass:
                {
                    var cc = (CharClassNode)node;
                    if (cc.IsEmpty)
                    {
                        Emit(OpCode.Fail);
                    }
                    else
                    {
                        int ccIdx = AddCharClass(cc);
                        Emit(forward ? OpCode.MatchCharClass : OpCode.MatchCharClassBackward, ccIdx);
                    }
                    break;
                }

            case RegExpNodeKind.Assertion:
                EmitAssertion((AssertionNode)node);
                break;

            case RegExpNodeKind.Sequence:
                {
                    var seq = (SequenceNode)node;
                    if (forward)
                    {
                        int lastStartAnchor = -1;
                        if (!requirePosZero)
                        {
                            for (int i = seq.Items.Length - 1; i >= 0; i--)
                            {
                                if (seq.Items[i] is AssertionNode { AssertionKind: AssertionKind.StartOfInput })
                                {
                                    lastStartAnchor = i;
                                    break;
                                }
                            }
                        }

                        for (int i = 0; i < seq.Items.Length; i++)
                        {
                            RegExpNode? next = i + 1 < seq.Items.Length ? seq.Items[i + 1] : nextNode;
                            bool itemReqZero = requirePosZero || i < lastStartAnchor;
                            EmitNode(seq.Items[i], forward: true, next, itemReqZero);
                        }
                    }
                    else
                    {
                        for (int i = seq.Items.Length - 1; i >= 0; i--)
                            EmitNode(seq.Items[i], forward: false, nextNode: null, requirePosZero: false);
                    }
                    break;
                }

            case RegExpNodeKind.Alternative:
                EmitAlternative((AlternativeNode)node, forward, nextNode, requirePosZero);
                break;

            case RegExpNodeKind.Capture:
                {
                    var cap = (CaptureNode)node;
                    int startReg = cap.Index * 2;
                    int endReg = startReg + 1;
                    if (forward)
                    {
                        Emit(OpCode.SetCaptureRegister, startReg);
                        EmitNode(cap.Body, forward: true, nextNode, requirePosZero);
                        Emit(OpCode.SetCaptureRegister, endReg);
                    }
                    else
                    {
                        Emit(OpCode.SetCaptureRegister, endReg);
                        EmitNode(cap.Body, forward: false, nextNode: null, requirePosZero: false);
                        Emit(OpCode.SetCaptureRegister, startReg);
                    }
                    break;
                }

            case RegExpNodeKind.Quantifier:
                EmitQuantifier((QuantifierNode)node, forward, nextNode, requirePosZero);
                break;

            case RegExpNodeKind.BackReference:
                {
                    var br = (BackReferenceNode)node;
                    int brIdx = _backRefs.Count;
                    _backRefs.Add(new BackRefInfo(br.CaptureIndices, br.IgnoreCase, br.UnicodeMode));
                    Emit(OpCode.MatchBackRef, brIdx, forward ? 1 : -1);
                    if (forward && requirePosZero) Emit(OpCode.AssertStartOfInput);
                    break;
                }

            case RegExpNodeKind.Lookaround:
                EmitLookaround((LookaroundNode)node);
                break;
        }
    }

    private void EmitAtom(AtomNode atom, bool forward)
    {
        if (atom.Text.Length == 0) return;

        if (!atom.IgnoreCase && !atom.HasLoneSurrogate)
        {
            if (atom.Text.Length == 1)
            {
                Emit(forward ? OpCode.MatchChar : OpCode.MatchCharBackward, atom.Text[0]);
            }
            else
            {
                int litIdx = AddLiteral(atom.Text);
                Emit(forward ? OpCode.MatchLiteral : OpCode.MatchLiteralBackward, litIdx);
            }
            return;
        }

        if (atom.IgnoreCase && !atom.HasLoneSurrogate && SimdScanners.CanUseAsciiIgnoreCase(atom.Text, atom.UnicodeMode))
        {
            int icIdx = AddAsciiIcLiteral(atom.Text);
            Emit(forward ? OpCode.MatchLiteralAsciiIC : OpCode.MatchLiteralAsciiICBackward, icIdx);
            return;
        }

        int genIdx = AddLiteral(atom.Text);
        int flagsMask = (atom.IgnoreCase ? 1 : 0) | (atom.UnicodeMode ? 2 : 0) | (atom.HasLoneSurrogate ? 4 : 0);
        Emit(forward ? OpCode.MatchLiteralGeneral : OpCode.MatchLiteralGeneralBackward, genIdx, flagsMask);
    }

    private void EmitAssertion(AssertionNode a)
    {
        switch (a.AssertionKind)
        {
            case AssertionKind.StartOfInput: Emit(OpCode.AssertStartOfInput); break;
            case AssertionKind.EndOfInput: Emit(OpCode.AssertEndOfInput); break;
            case AssertionKind.StartOfLine: Emit(OpCode.AssertStartOfLine); break;
            case AssertionKind.EndOfLine: Emit(OpCode.AssertEndOfLine); break;
            case AssertionKind.WordBoundary: Emit(OpCode.AssertWordBoundary, a.UnicodeIgnoreCase ? 1 : 0); break;
            case AssertionKind.NonWordBoundary: Emit(OpCode.AssertNonWordBoundary, a.UnicodeIgnoreCase ? 1 : 0); break;
        }
    }

    private void EmitAlternative(AlternativeNode alt, bool forward, RegExpNode? nextNode, bool requirePosZero)
    {
        var branches = alt.Branches;
        if (branches.Length == 0) return;
        if (branches.Length == 1) { EmitNode(branches[0], forward, nextNode, requirePosZero); return; }

        int[] endJumps = new int[branches.Length - 1];
        for (int i = 0; i < branches.Length; i++)
        {
            int nextBranchPatch = -1;
            if (i < branches.Length - 1)
            {
                Emit(OpCode.PushBacktrack);
                nextBranchPatch = ReservePatch();
            }

            EmitNode(branches[i], forward, nextNode, requirePosZero);

            if (i < branches.Length - 1)
            {
                Emit(OpCode.Jump);
                endJumps[i] = ReservePatch();
                Patch(nextBranchPatch, _code.Count);
            }
        }

        int afterAlt = _code.Count;
        for (int i = 0; i < endJumps.Length; i++)
            Patch(endJumps[i], afterAlt);
    }

    private void EmitQuantifier(QuantifierNode q, bool forward, RegExpNode? nextNode, bool requirePosZero)
    {
        // If a non-multiline StartOfInput (^) unconditionally follows in this forward sequence,
        // `pos` must remain 0 throughout `q`, so no optional iteration (>= q.Min) can ever pass the empty-check!
        int effectiveMax = q.Max;
        if (forward && requirePosZero)
        {
            Emit(OpCode.AssertStartOfInput);
            if (q.Min == 0)
                return;
            effectiveMax = q.Min;
        }
        // 0. Auto-atomic disjoint-alternation SIMD loop (e.g. JSON string `([^"\\]|\\.)*`!)
        if (forward && TryMatchDisjointAltLoop(q, nextNode, out var dCc0, out var dB1First, out var dB1Second, out int dCapIndex))
        {
            Emit(OpCode.DisjointAltLoop, AddCharClass(dCc0!), AddCharClass(dB1First!), AddCharClass(dB1Second!), q.Min, dCapIndex);
            return;
        }

        // 1. Fast SIMD single-instruction super-instructions for forward BMP-fast-step CharClass loops!
        if (forward && q.CaptureStart == 0 && q.Body is CharClassNode cc && cc.GetCompiled().CanStepBmpFast)
        {
            if (cc.IsEmpty)
            {
                if (q.Min > 0) Emit(OpCode.Fail);
                return;
            }

            int ccIdx = AddCharClass(cc);
            if (q.QuantifierType == QuantifierType.Possessive)
            {
                Emit(OpCode.AtomicLoopCharClass, ccIdx, q.Min, q.Max);
                return;
            }
            if (q.QuantifierType == QuantifierType.Greedy)
            {
                if (q.Max == int.MaxValue && TryGetRequiredNextChar(nextNode, out char stopCh))
                {
                    Emit(OpCode.GreedyLoopUntilChar, ccIdx, q.Min, q.Max);
                    Emit(stopCh);
                    int afterPatch = ReservePatch();
                    Patch(afterPatch, _code.Count);
                    return;
                }
                Emit(OpCode.GreedyLoopCharClass, ccIdx, q.Min, q.Max);
                int afterPatch2 = ReservePatch();
                Patch(afterPatch2, _code.Count);
                return;
            }
            if (q.QuantifierType == QuantifierType.NonGreedy)
            {
                if (TryGetRequiredNextChar(nextNode, out char stopCh))
                {
                    Emit(OpCode.LazyLoopUntilChar, ccIdx, q.Min, q.Max);
                    Emit(stopCh);
                    int afterPatch = ReservePatch();
                    Patch(afterPatch, _code.Count);
                    return;
                }
                Emit(OpCode.LazyLoopCharClass, ccIdx, q.Min, q.Max);
                int afterPatch2 = ReservePatch();
                Patch(afterPatch2, _code.Count);
                return;
            }
        }

        // 1b. Unicode negated-BMP-non-surrogate fast SIMD loop (e.g. `a.*a /u`, `mariomka/uri` `[^/\s?#]+`, `[^u-z]{13}`, `.{0,25}`)!
        if (forward && q.CaptureStart == 0 && q.QuantifierType != QuantifierType.NonGreedy
            && ExtractUnicodeNegatedFastClass(q.Body) is { } ucc
            && (q.Max == int.MaxValue ? q.Min <= 1 : q.Max <= 1024))
        {
            int ccIdx = AddCharClass(ucc);
            if (q.QuantifierType == QuantifierType.Possessive || q.Min == q.Max)
            {
                Emit(OpCode.AtomicLoopUnicodeNegated, ccIdx, q.Min, q.Max);
                return;
            }
            if (q.Max == int.MaxValue && TryGetRequiredNextChar(nextNode, out char stopCh))
            {
                Emit(OpCode.GreedyLoopUntilChar, ccIdx, q.Min, q.Max);
                Emit(stopCh);
                int afterPatch = ReservePatch();
                Patch(afterPatch, _code.Count);
                return;
            }
            Emit(OpCode.GreedyLoopUnicodeNegated, ccIdx, q.Min, q.Max);
            int afterPatch2 = ReservePatch();
            Patch(afterPatch2, _code.Count);
            return;
        }

        // Also promote forward 1-char BMP AtomNode loops (case-sensitive or ASCII-IC) into CharClass SIMD loops!
        if (forward && q.CaptureStart == 0 && q.Body is AtomNode singleAtom && singleAtom.Text.Length == 1 && !singleAtom.HasLoneSurrogate)
        {
            if (!singleAtom.IgnoreCase || SimdScanners.CanUseAsciiIgnoreCase(singleAtom.Text, singleAtom.UnicodeMode))
            {
                int ch = singleAtom.Text[0];
                Unicode.CodePointRange[] ranges = [new(ch, ch)];
                if (singleAtom.IgnoreCase) ranges = Unicode.UnicodeData.ExpandCaseFold(ranges, singleAtom.UnicodeMode);
                var synthCc = new CharClassNode(ranges, singleAtom.UnicodeMode);
                if (!synthCc.UnicodeMode || synthCc.IsAsciiOnly)
                {
                    int ccIdx = AddCharClass(synthCc);
                    if (q.QuantifierType == QuantifierType.Possessive)
                    {
                        Emit(OpCode.AtomicLoopCharClass, ccIdx, q.Min, q.Max);
                        return;
                    }
                    if (q.QuantifierType == QuantifierType.Greedy)
                    {
                        Emit(OpCode.GreedyLoopCharClass, ccIdx, q.Min, q.Max);
                        int afterPatch = ReservePatch();
                        Patch(afterPatch, _code.Count);
                        return;
                    }
                    if (q.QuantifierType == QuantifierType.NonGreedy)
                    {
                        Emit(OpCode.LazyLoopCharClass, ccIdx, q.Min, q.Max);
                        int afterPatch = ReservePatch();
                        Patch(afterPatch, _code.Count);
                        return;
                    }
                }
            }
        }

        // Special fast path for simple optional `?` (min=0, max=1) with no empty-check issue
        if (q.Min == 0 && q.Max == 1)
        {
            bool needEmptyCheck = q.Body.CanMatchEmpty;
            int posReg = needEmptyCheck ? _loopRegCount++ : -1;

            if (q.QuantifierType != QuantifierType.NonGreedy)
            {
                Emit(OpCode.PushBacktrack);
                int skipPatch = ReservePatch();
                if (needEmptyCheck) Emit(OpCode.SetLoopRegToPos, posReg);
                if (q.CaptureStart > 0) Emit(OpCode.ResetCaptureRange, q.CaptureStart, q.CaptureEnd);
                EmitNode(q.Body, forward);
                if (needEmptyCheck) Emit(OpCode.FailIfPosEqualsLoopReg, posReg);
                Patch(skipPatch, _code.Count);
            }
            else
            {
                Emit(OpCode.PushBacktrack);
                int tryBodyPatch = ReservePatch();
                Emit(OpCode.Jump);
                int afterPatch = ReservePatch();
                Patch(tryBodyPatch, _code.Count);
                if (needEmptyCheck) Emit(OpCode.SetLoopRegToPos, posReg);
                if (q.CaptureStart > 0) Emit(OpCode.ResetCaptureRange, q.CaptureStart, q.CaptureEnd);
                EmitNode(q.Body, forward);
                if (needEmptyCheck) Emit(OpCode.FailIfPosEqualsLoopReg, posReg);
                Patch(afterPatch, _code.Count);
            }
            return;
        }

        // Unroll small fixed-count repetitions (e.g. IPv4 `(?:...\.){3}`, UUIDs, MAC addresses)
        // when body has no captures and fits within the cumulative unroll budget -> eliminates loop registers & BtUndoLoopReg pushes!
        if (q.Min == effectiveMax && q.Min >= 1 && q.Min <= 4 && q.CaptureStart == 0 && _unrollBudget > 0)
        {
            int bodyNodes = CountNodes(q.Body, 32);
            int expandedCost = bodyNodes * q.Min;
            if (bodyNodes <= 32 && expandedCost <= _unrollBudget)
            {
                _unrollBudget -= expandedCost;
                for (int i = 0; i < q.Min; i++)
                    EmitNode(q.Body, forward, i == q.Min - 1 ? nextNode : null, requirePosZero);
                return;
            }
        }

        // General loop (exact ECMA-262 RepeatMatcher semantics, single emitted body to avoid 2^depth code explosion!)
        bool needIterReg = q.Min > 0 || effectiveMax != int.MaxValue;
        int iterReg = needIterReg ? _loopRegCount++ : -1;
        bool checkEmpty = q.Body.CanMatchEmpty && effectiveMax > q.Min;
        int emptyPosReg = checkEmpty ? _loopRegCount++ : -1;

        if (needIterReg)
            Emit(OpCode.SetLoopReg, iterReg, 0);
        int loopStart = _code.Count;

        // Mandatory iterations (iter < min): jump directly to body (no max-check, no skip backtrack!)
        int mandatoryBodyPatch = -1;
        if (q.Min > 0)
        {
            Emit(OpCode.JumpIfLoopRegLt, iterReg, q.Min);
            mandatoryBodyPatch = ReservePatch();
        }

        // Now iter >= min: check upper bound max
        int doneMaxPatch = -1;
        if (effectiveMax != int.MaxValue)
        {
            Emit(OpCode.JumpIfLoopRegGe, iterReg, effectiveMax);
            doneMaxPatch = ReservePatch();
        }

        // Optional iteration (min <= iter < max)
        int loopSkipPatch = -1;
        if (effectiveMax > q.Min)
        {
            if (q.QuantifierType != QuantifierType.NonGreedy)
            {
                // Greedy optional iteration: push skip backtrack, fall through to body
                Emit(OpCode.PushBacktrack);
                loopSkipPatch = ReservePatch();
            }
            else
            {
                // Lazy optional iteration: push tryBody backtrack, jump directly to afterLoop
                Emit(OpCode.PushBacktrack);
                int tryBodyPatch = ReservePatch();
                Emit(OpCode.Jump);
                loopSkipPatch = ReservePatch();
                Patch(tryBodyPatch, _code.Count);
            }
        }

        if (mandatoryBodyPatch >= 0)
            Patch(mandatoryBodyPatch, _code.Count);

        if (checkEmpty) Emit(OpCode.SetLoopRegToPos, emptyPosReg);
        if (q.CaptureStart > 0) Emit(OpCode.ResetCaptureRange, q.CaptureStart, q.CaptureEnd);
        EmitNode(q.Body, forward, nextNode: null, requirePosZero);
        if (checkEmpty)
        {
            if (q.Min == 0)
                Emit(OpCode.FailIfPosEqualsLoopReg, emptyPosReg);
            else
                Emit(OpCode.CheckEmptyLoop, iterReg, q.Min, emptyPosReg);
        }
        if (needIterReg)
            Emit(OpCode.IncLoopReg, iterReg);
        Emit(OpCode.Jump, loopStart);

        int afterLoop = _code.Count;
        if (loopSkipPatch >= 0) Patch(loopSkipPatch, afterLoop);
        if (doneMaxPatch >= 0) Patch(doneMaxPatch, afterLoop);
    }

    private void EmitLookaround(LookaroundNode la)
    {
        // Zero-recursion inline lookbehind / lookahead for plain BMP literals (e.g. `(?<=\$)` in LookbehindPrice!)
        if (la.CaptureStart == 0 && la.Body is AtomNode a && !a.IgnoreCase && !a.HasLoneSurrogate && a.Text.Length > 0)
        {
            int posFlag = la.IsPositive ? 1 : 0;
            if (la.IsLookbehind)
            {
                if (a.Text.Length == 1)
                    Emit(OpCode.AssertLookbehindChar, a.Text[0], posFlag);
                else
                    Emit(OpCode.AssertLookbehindLiteral, AddLiteral(a.Text), posFlag);
                return;
            }
            else
            {
                if (a.Text.Length == 1)
                    Emit(OpCode.AssertLookaheadChar, a.Text[0], posFlag);
                else
                    Emit(OpCode.AssertLookaheadLiteral, AddLiteral(a.Text), posFlag);
                return;
            }
        }

        Emit(OpCode.RunLookaround, la.IsPositive ? 1 : 0, la.CaptureStart, la.CaptureEnd);
        int bodyStartPatch = ReservePatch();
        int afterPatch = ReservePatch();

        int bodyStart = _code.Count;
        Patch(bodyStartPatch, bodyStart);

        EmitNode(la.Body, forward: !la.IsLookbehind);
        Emit(OpCode.Success);

        Patch(afterPatch, _code.Count);
    }

    private static bool TryGetRequiredNextChar(RegExpNode? nextNode, out char ch)
    {
        ch = '\0';
        while (nextNode is CaptureNode cap) nextNode = cap.Body;
        if (nextNode is SequenceNode seq && seq.Items.Length > 0)
            return TryGetRequiredNextChar(seq.Items[0], out ch);
        if (nextNode is AtomNode a && !a.IgnoreCase && !a.HasLoneSurrogate && a.Text.Length > 0 && !char.IsSurrogate(a.Text[0]))
        {
            ch = a.Text[0];
            return true;
        }
        return false;
    }

    private static CharClassNode? ExtractUnicodeNegatedFastClass(RegExpNode body)
    {
        if (body is CharClassNode cc && cc.UnicodeMode && !cc.IsEmpty && !cc.GetCompiled().CanStepBmpFast)
        {
            var fk = cc.GetCompiled().FastKind;
            if (fk is SimdScanners.CharClassFastKind.Any
                or SimdScanners.CharClassFastKind.NegatedSingleChar
                or SimdScanners.CharClassFastKind.NegatedSingleRange
                or SimdScanners.CharClassFastKind.NegatedTwoChars
                or SimdScanners.CharClassFastKind.NegatedThreeChars
                or SimdScanners.CharClassFastKind.NegatedWhiteSpace
                or SimdScanners.CharClassFastKind.NegatedSearchValues)
            {
                return cc;
            }
        }
        return null;
    }

    private static CharClassNode? ExtractFastCharClass(RegExpNode body)
    {
        if (body is CharClassNode cc && cc.GetCompiled().CanStepBmpFast) return cc;
        if (body is AtomNode a && a.Text.Length == 1 && !a.HasLoneSurrogate)
        {
            if (!a.IgnoreCase || SimdScanners.CanUseAsciiIgnoreCase(a.Text, a.UnicodeMode))
            {
                int ch = a.Text[0];
                CodePointRange[] r = [new(ch, ch)];
                if (a.IgnoreCase) r = UnicodeData.ExpandCaseFold(r, a.UnicodeMode);
                var synth = new CharClassNode(r, a.UnicodeMode);
                if (synth.GetCompiled().CanStepBmpFast) return synth;
            }
        }
        return null;
    }

    private static bool TryMatchDisjointAltLoop(
        QuantifierNode q,
        RegExpNode? nextNode,
        out CharClassNode? cc0,
        out CharClassNode? branch1First,
        out CharClassNode? branch1Second,
        out int captureIndex)
    {
        cc0 = null; branch1First = null; branch1Second = null; captureIndex = 0;
        if (q.Max != int.MaxValue || q.QuantifierType == QuantifierType.NonGreedy) return false;

        RegExpNode body = q.Body;
        if (body is CaptureNode cap) { captureIndex = cap.Index; body = cap.Body; }
        else if (q.CaptureStart > 0) return false;

        if (body is not AlternativeNode alt || alt.Branches.Length != 2) return false;

        cc0 = ExtractFastCharClass(alt.Branches[0]);
        if (cc0 is null || cc0.UnicodeMode || cc0.IsEmpty) return false;

        if (alt.Branches[1] is not SequenceNode b1Seq || b1Seq.Items.Length != 2) return false;
        branch1First = ExtractFastCharClass(b1Seq.Items[0]);
        branch1Second = ExtractFastCharClass(b1Seq.Items[1]);
        if (branch1First is null || branch1Second is null || branch1First.UnicodeMode || branch1Second.UnicodeMode) return false;

        if (!CodePointRangeOps.AreDisjoint(cc0.Ranges, branch1First.Ranges)) return false;

        if (nextNode is not null)
        {
            var nextCc = ExtractFastCharClass(nextNode is SequenceNode ns && ns.Items.Length > 0 ? ns.Items[0] : nextNode);
            if (nextCc is null) return false;
            if (!CodePointRangeOps.AreDisjoint(cc0.Ranges, nextCc.Ranges)
                || !CodePointRangeOps.AreDisjoint(branch1First.Ranges, nextCc.Ranges))
                return false;
        }
        return true;
    }

    private static int CountNodes(RegExpNode node, int limit)
    {
        int total = 1;
        switch (node.Kind)
        {
            case RegExpNodeKind.Sequence:
                foreach (var item in ((SequenceNode)node).Items)
                {
                    total += CountNodes(item, limit - total);
                    if (total > limit) return total;
                }
                break;
            case RegExpNodeKind.Alternative:
                foreach (var b in ((AlternativeNode)node).Branches)
                {
                    total += CountNodes(b, limit - total);
                    if (total > limit) return total;
                }
                break;
            case RegExpNodeKind.Capture:
                total += CountNodes(((CaptureNode)node).Body, limit - total);
                break;
            case RegExpNodeKind.Quantifier:
                total += CountNodes(((QuantifierNode)node).Body, limit - total);
                break;
            case RegExpNodeKind.Lookaround:
                total += CountNodes(((LookaroundNode)node).Body, limit - total);
                break;
        }
        return total;
    }
}
