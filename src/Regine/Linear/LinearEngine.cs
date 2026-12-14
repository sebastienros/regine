using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Regine.Analysis;
using Regine.Ast;
using Regine.Bytecode;
using Regine.Simd;
using Regine.Unicode;

namespace Regine.Linear;

/// <summary>
/// Non-backtracking linear-time regex engine (Thompson NFA PikeVM + Minterm-Compressed Lazy DFA).
/// Guarantees strict O(m * n) execution — 100% immune to catastrophic backtracking (ReDoS),
/// matching V8's experimental linear engine (--enable-experimental-regexp-engine) and RE2/Rust regex!
/// </summary>
public sealed class LinearEngine
{
    private enum NfaOp : byte
    {
        Match = 0,
        Char,
        CharIgnoreCase,
        CharClass,
        Split,      // arg1 = preferred target, arg2 = fallback target
        Jump,       // arg1 = target
        Save,       // arg1 = register index
        ResetCaps,  // arg1 = capStart (1-based), arg2 = capEnd (1-based)
        Assert,     // arg1 = AssertionKind
    }

    private struct NfaInst
    {
        public NfaOp Op;
        public int Arg1;
        public int Arg2;
    }

    private readonly NfaInst[] _insts;
    private readonly SimdScanners.CompiledCharClass[] _charClasses;
    private readonly int _captureCount;
    private readonly int _minMatchLength;
    private readonly Prefilter _prefilter;
    private readonly bool _hasAssertions;
    private readonly bool _hasWordBoundary;
    private readonly bool _dfaAssertionsSupported;
    private readonly bool _isStartAnchored;

    // Lazy DFA state (created lazily on demand for capture-free / assertion-free patterns)
    private LazyDfa? _lazyDfa;

    private LinearEngine(
        NfaInst[] insts,
        SimdScanners.CompiledCharClass[] charClasses,
        int captureCount,
        int minMatchLength,
        Prefilter prefilter,
        bool hasAssertions,
        bool hasWordBoundary,
        bool dfaAssertionsSupported,
        bool isStartAnchored)
    {
        _insts = insts;
        _charClasses = charClasses;
        _captureCount = captureCount;
        _minMatchLength = minMatchLength;
        _prefilter = prefilter;
        _hasAssertions = hasAssertions;
        _hasWordBoundary = hasWordBoundary;
        _dfaAssertionsSupported = dfaAssertionsSupported;
        _isStartAnchored = isStartAnchored;
    }

    public static LinearEngine? TryCompile(AnalyzedRegExp analyzed)
    {
        if (!analyzed.IsLinearEligible) return null;

        var builder = new NfaBuilder();
        if (!builder.TryEmit(analyzed.OptimizedRoot))
            return null;

        builder.Emit(NfaOp.Match, 0, 0);

        return new LinearEngine(
            builder.Insts.ToArray(),
            builder.CharClasses.ToArray(),
            analyzed.Parsed.CaptureCount,
            analyzed.MinLength,
            analyzed.Prefilter,
            builder.HasAssertions,
            builder.HasWordBoundary,
            !builder.HasNonBoundaryAssertion,
            analyzed.IsStartAnchored);
    }

    /// <summary>
    /// True if this linear engine has a built Lazy DFA for ultra-fast O(n) IsMatch.
    /// </summary>
    public bool SupportsLazyDfa =>
        _dfaAssertionsSupported && _insts.Length <= 256
        && (_lazyDfa ??= LazyDfa.TryBuild(_insts, _charClasses, _isStartAnchored)) is not null;

    /// <summary>
    /// Fast boolean test using Lazy DFA when eligible, otherwise PikeVM (strict linear time!).
    /// </summary>
    public MatchStatus IsMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, long deadlineTicks = 0)
    {
        if (!sticky && _dfaAssertionsSupported && _insts.Length <= 256)
        {
            var dfa = _lazyDfa ??= LazyDfa.TryBuild(_insts, _charClasses, _isStartAnchored);
            if (dfa is not null)
            {
                int res = dfa.IsMatch(text, startIndex, _prefilter, _minMatchLength, deadlineTicks);
                if (res == 1) return MatchStatus.Matched;
                if (res == 0) return MatchStatus.NoMatch;
                if (res == -2) return MatchStatus.TimedOut;
            }
        }

        int regLen = (_captureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
        return TryMatch(text, startIndex, sticky, regs, deadlineTicks);
    }

    /// <summary>
    /// Finds the leftmost-first ECMAScript match and populates capture registers in strict O(m * n) time.
    /// </summary>
    public MatchStatus TryMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, Span<int> captureRegisters, long deadlineTicks = 0)
    {
        int len = text.Length;
        if ((uint)startIndex > (uint)len || startIndex + _minMatchLength > len)
            return MatchStatus.NoMatch;

        int numStates = _insts.Length;
        int numRegs = (_captureCount + 1) * 2;
        bool trackCaptures = _captureCount > 0;

        // If we have a strong prefilter and not sticky, use it to jump to the first possible start!
        int searchStart = startIndex;
        if (!sticky && _prefilter.Kind != PrefilterKind.None)
        {
            int cand = _prefilter.FindNextCandidate(text, startIndex, _minMatchLength, out _);
            if (cand < 0) return MatchStatus.NoMatch;
            searchStart = cand;
        }

        // PikeVM: simultaneous NFA thread simulation with leftmost-first priority!
        // Thread slot i holds state PC and its own capture register slice (when captures exist, or just matchStart when capture-free!)
        int slotsPerThread = trackCaptures ? numRegs : 1; // slot 0 = matchStart!

        int[]? rentedCurPc = null;
        int[]? rentedNextPc = null;
        int[]? rentedVisited = null;
        int[]? rentedCurRegs = null;
        int[]? rentedNextRegs = null;

        try
        {
            Span<int> curPcs = numStates <= 128 ? stackalloc int[numStates] : (rentedCurPc = ArrayPool<int>.Shared.Rent(numStates)).AsSpan(0, numStates);
            Span<int> nextPcs = numStates <= 128 ? stackalloc int[numStates] : (rentedNextPc = ArrayPool<int>.Shared.Rent(numStates)).AsSpan(0, numStates);
            Span<int> visitedGen = numStates <= 128 ? stackalloc int[numStates] : (rentedVisited = ArrayPool<int>.Shared.Rent(numStates)).AsSpan(0, numStates);
            visitedGen.Clear();

            int totalRegBuf = numStates * slotsPerThread;
            Span<int> curRegs = totalRegBuf <= 512 ? stackalloc int[totalRegBuf] : (rentedCurRegs = ArrayPool<int>.Shared.Rent(totalRegBuf)).AsSpan(0, totalRegBuf);
            Span<int> nextRegs = totalRegBuf <= 512 ? stackalloc int[totalRegBuf] : (rentedNextRegs = ArrayPool<int>.Shared.Rent(totalRegBuf)).AsSpan(0, totalRegBuf);

            Span<int> seedRegs = slotsPerThread <= 64 ? stackalloc int[slotsPerThread] : new int[slotsPerThread];
            Span<int> bestRegs = slotsPerThread <= 64 ? stackalloc int[slotsPerThread] : new int[slotsPerThread];

            int curCount = 0;
            int nextCount = 0;
            int gen = 0;
            bool matched = false;
            int bestEnd = -1;

            ref char textRef = ref MemoryMarshal.GetReference(text);

            for (int pos = searchStart; pos <= len; pos++)
            {
                if (deadlineTicks != 0 && (pos & 255) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks)
                    return MatchStatus.TimedOut;

                // Spawn a new start thread at `pos` ONLY if we haven't found a match yet (and if sticky, ONLY at startIndex!)
                if (!matched && (!sticky || pos == startIndex))
                {
                    // If curCount == 0 and we have a prefilter, jump ahead immediately!
                    if (curCount == 0 && !sticky && pos > searchStart && _prefilter.Kind != PrefilterKind.None)
                    {
                        int cand = _prefilter.FindNextCandidate(text, pos, _minMatchLength, out _);
                        if (cand < 0) break;
                        pos = cand;
                    }

                    gen++;
                    seedRegs.Fill(-1);
                    seedRegs[0] = pos; // match start!
                    AddThread(0, pos, ref textRef, len, seedRegs, slotsPerThread, curPcs, ref curCount, curRegs, visitedGen, gen);
                }

                if (curCount == 0)
                {
                    if (matched || sticky) break;
                    continue;
                }

                // Step all active threads in priority order!
                gen++;
                nextCount = 0;
                bool hasChar = pos < len;
                char ch = hasChar ? Unsafe.Add(ref textRef, pos) : '\0';

                for (int t = 0; t < curCount; t++)
                {
                    int pc = curPcs[t];
                    var inst = _insts[pc];
                    var tRegs = curRegs.Slice(t * slotsPerThread, slotsPerThread);

                    if (inst.Op == NfaOp.Match)
                    {
                        // First Match reached in priority order wins over all lower-priority threads!
                        matched = true;
                        bestEnd = pos;
                        tRegs.CopyTo(bestRegs);
                        break; // Drop all lower-priority threads (ECMAScript leftmost-first!)
                    }

                    if (!hasChar) continue;

                    bool charMatch = inst.Op switch
                    {
                        NfaOp.Char => ch == inst.Arg1,
                        NfaOp.CharIgnoreCase => ch == inst.Arg1 || UnicodeData.CanonicalizeLegacy(ch) == inst.Arg1,
                        NfaOp.CharClass => _charClasses[inst.Arg1].MatchesBmp(ch),
                        _ => false
                    };

                    if (charMatch)
                    {
                        AddThread(pc + 1, pos + 1, ref textRef, len, tRegs, slotsPerThread, nextPcs, ref nextCount, nextRegs, visitedGen, gen);
                    }
                }

                // Swap cur and next
                var tmpPcs = curPcs; curPcs = nextPcs; nextPcs = tmpPcs;
                var tmpRegs = curRegs; curRegs = nextRegs; nextRegs = tmpRegs;
                curCount = nextCount;
            }

            if (matched)
            {
                if (trackCaptures)
                {
                    bestRegs.CopyTo(captureRegisters);
                    captureRegisters[1] = bestEnd;
                }
                else
                {
                    captureRegisters[0] = bestRegs[0];
                    captureRegisters[1] = bestEnd;
                }
                return MatchStatus.Matched;
            }
            return MatchStatus.NoMatch;
        }
        finally
        {
            if (rentedCurPc is not null) ArrayPool<int>.Shared.Return(rentedCurPc);
            if (rentedNextPc is not null) ArrayPool<int>.Shared.Return(rentedNextPc);
            if (rentedVisited is not null) ArrayPool<int>.Shared.Return(rentedVisited);
            if (rentedCurRegs is not null) ArrayPool<int>.Shared.Return(rentedCurRegs);
            if (rentedNextRegs is not null) ArrayPool<int>.Shared.Return(rentedNextRegs);
        }
    }

    private void AddThread(
        int pc,
        int pos,
        ref char textRef,
        int textLen,
        ReadOnlySpan<int> regs,
        int slotsPerThread,
        Span<int> threadPcs,
        ref int threadCount,
        Span<int> threadRegs,
        Span<int> visitedGen,
        int gen)
    {
        if (visitedGen[pc] == gen) return;
        visitedGen[pc] = gen;

        var inst = _insts[pc];
        switch (inst.Op)
        {
            case NfaOp.Jump:
                AddThread(inst.Arg1, pos, ref textRef, textLen, regs, slotsPerThread, threadPcs, ref threadCount, threadRegs, visitedGen, gen);
                return;

            case NfaOp.Split:
                AddThread(inst.Arg1, pos, ref textRef, textLen, regs, slotsPerThread, threadPcs, ref threadCount, threadRegs, visitedGen, gen);
                AddThread(inst.Arg2, pos, ref textRef, textLen, regs, slotsPerThread, threadPcs, ref threadCount, threadRegs, visitedGen, gen);
                return;

            case NfaOp.Save:
                if (slotsPerThread > 1)
                {
                    Span<int> copy = slotsPerThread <= 64 ? stackalloc int[slotsPerThread] : new int[slotsPerThread];
                    regs.CopyTo(copy);
                    copy[inst.Arg1] = pos;
                    AddThread(pc + 1, pos, ref textRef, textLen, copy, slotsPerThread, threadPcs, ref threadCount, threadRegs, visitedGen, gen);
                }
                else
                {
                    AddThread(pc + 1, pos, ref textRef, textLen, regs, slotsPerThread, threadPcs, ref threadCount, threadRegs, visitedGen, gen);
                }
                return;

            case NfaOp.ResetCaps:
                if (slotsPerThread > 1)
                {
                    Span<int> copy = slotsPerThread <= 64 ? stackalloc int[slotsPerThread] : new int[slotsPerThread];
                    regs.CopyTo(copy);
                    int rStart = inst.Arg1 * 2;
                    int rEnd = inst.Arg2 * 2 + 1;
                    for (int r = rStart; r <= rEnd; r++) copy[r] = -1;
                    AddThread(pc + 1, pos, ref textRef, textLen, copy, slotsPerThread, threadPcs, ref threadCount, threadRegs, visitedGen, gen);
                }
                else
                {
                    AddThread(pc + 1, pos, ref textRef, textLen, regs, slotsPerThread, threadPcs, ref threadCount, threadRegs, visitedGen, gen);
                }
                return;

            case NfaOp.Assert:
                if (CheckAssertion((AssertionKind)inst.Arg1, ref textRef, textLen, pos))
                {
                    AddThread(pc + 1, pos, ref textRef, textLen, regs, slotsPerThread, threadPcs, ref threadCount, threadRegs, visitedGen, gen);
                }
                return;

            default:
                // Consuming instruction or Match: enqueue active thread
                int idx = threadCount++;
                threadPcs[idx] = pc;
                regs.CopyTo(threadRegs.Slice(idx * slotsPerThread, slotsPerThread));
                return;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CheckAssertion(AssertionKind kind, ref char textRef, int textLen, int pos) => kind switch
    {
        AssertionKind.StartOfInput => pos == 0,
        AssertionKind.EndOfInput => pos == textLen,
        AssertionKind.StartOfLine => pos == 0 || UnicodeData.IsLineTerminator(Unsafe.Add(ref textRef, pos - 1)),
        AssertionKind.EndOfLine => pos == textLen || UnicodeData.IsLineTerminator(Unsafe.Add(ref textRef, pos)),
        AssertionKind.WordBoundary =>
            (pos > 0 && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref textRef, pos - 1))) !=
            (pos < textLen && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref textRef, pos))),
        AssertionKind.NonWordBoundary =>
            (pos > 0 && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref textRef, pos - 1))) ==
            (pos < textLen && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref textRef, pos))),
        _ => false
    };

    // ---- Thompson NFA Compiler ----

    private sealed class NfaBuilder
    {
        public readonly List<NfaInst> Insts = new(64);
        public readonly List<SimdScanners.CompiledCharClass> CharClasses = new(8);
        public bool HasAssertions;
        public bool HasWordBoundary;
        public bool HasNonBoundaryAssertion;
        private const int MaxNfaStates = 2048; // Prevent huge unrolling like a{10000}

        public int Emit(NfaOp op, int arg1 = 0, int arg2 = 0)
        {
            int idx = Insts.Count;
            Insts.Add(new NfaInst { Op = op, Arg1 = arg1, Arg2 = arg2 });
            return idx;
        }

        public bool TryEmit(RegExpNode node)
        {
            if (Insts.Count > MaxNfaStates) return false;

            switch (node.Kind)
            {
                case RegExpNodeKind.Empty:
                    return true;

                case RegExpNodeKind.Atom:
                    {
                        var a = (AtomNode)node;
                        for (int i = 0; i < a.Text.Length; i++)
                        {
                            if (a.IgnoreCase)
                                Emit(NfaOp.CharIgnoreCase, UnicodeData.CanonicalizeLegacy(a.Text[i]));
                            else
                                Emit(NfaOp.Char, a.Text[i]);
                        }
                        return true;
                    }

                case RegExpNodeKind.CharClass:
                    {
                        var cc = (CharClassNode)node;
                        int idx = CharClasses.Count;
                        CharClasses.Add(new SimdScanners.CompiledCharClass(cc.Ranges, unicodeMode: false, cc.ComplementRanges));
                        Emit(NfaOp.CharClass, idx);
                        return true;
                    }

                case RegExpNodeKind.Assertion:
                    {
                        var a = (AssertionNode)node;
                        HasAssertions = true;
                        if (a.AssertionKind is AssertionKind.WordBoundary or AssertionKind.NonWordBoundary)
                            HasWordBoundary = true;
                        if (a.AssertionKind is not (AssertionKind.StartOfInput or AssertionKind.EndOfInput))
                            HasNonBoundaryAssertion = true;
                        Emit(NfaOp.Assert, (int)a.AssertionKind);
                        return true;
                    }

                case RegExpNodeKind.Sequence:
                    {
                        var seq = (SequenceNode)node;
                        for (int i = 0; i < seq.Items.Length; i++)
                            if (!TryEmit(seq.Items[i])) return false;
                        return true;
                    }

                case RegExpNodeKind.Alternative:
                    {
                        var alt = (AlternativeNode)node;
                        if (alt.Branches.Length == 0) return true;
                        if (alt.Branches.Length == 1) return TryEmit(alt.Branches[0]);

                        var endJumps = new int[alt.Branches.Length - 1];
                        for (int i = 0; i < alt.Branches.Length; i++)
                        {
                            int splitIdx = -1;
                            if (i < alt.Branches.Length - 1)
                            {
                                splitIdx = Emit(NfaOp.Split, Insts.Count + 1, 0);
                            }
                            if (!TryEmit(alt.Branches[i])) return false;
                            if (i < alt.Branches.Length - 1)
                            {
                                endJumps[i] = Emit(NfaOp.Jump, 0);
                                var s = Insts[splitIdx];
                                s.Arg2 = Insts.Count;
                                Insts[splitIdx] = s;
                            }
                        }
                        int after = Insts.Count;
                        for (int i = 0; i < endJumps.Length; i++)
                        {
                            var j = Insts[endJumps[i]];
                            j.Arg1 = after;
                            Insts[endJumps[i]] = j;
                        }
                        return true;
                    }

                case RegExpNodeKind.Capture:
                    {
                        var cap = (CaptureNode)node;
                        Emit(NfaOp.Save, cap.Index * 2);
                        if (!TryEmit(cap.Body)) return false;
                        Emit(NfaOp.Save, cap.Index * 2 + 1);
                        return true;
                    }

                case RegExpNodeKind.Quantifier:
                    {
                        var q = (QuantifierNode)node;
                        if (q.Min > 100 || (q.Max != int.MaxValue && q.Max > 100)) return false;

                        // Emit Min mandatory copies
                        for (int i = 0; i < q.Min; i++)
                        {
                            if (q.CaptureStart > 0) Emit(NfaOp.ResetCaps, q.CaptureStart, q.CaptureEnd);
                            if (!TryEmit(q.Body)) return false;
                        }

                        if (q.Max == int.MaxValue)
                        {
                            // Unbounded tail: Body*
                            int splitIdx = Emit(NfaOp.Split, 0, 0);
                            int bodyStart = Insts.Count;
                            if (q.CaptureStart > 0) Emit(NfaOp.ResetCaps, q.CaptureStart, q.CaptureEnd);
                            if (!TryEmit(q.Body)) return false;
                            Emit(NfaOp.Jump, splitIdx);
                            int after = Insts.Count;

                            var s = Insts[splitIdx];
                            if (q.QuantifierType != QuantifierType.NonGreedy)
                            {
                                s.Arg1 = bodyStart;
                                s.Arg2 = after;
                            }
                            else
                            {
                                s.Arg1 = after;
                                s.Arg2 = bodyStart;
                            }
                            Insts[splitIdx] = s;
                            return true;
                        }
                        else
                        {
                            // Bounded optional tail: (Max - Min) copies of Body?
                            int opt = q.Max - q.Min;
                            for (int i = 0; i < opt; i++)
                            {
                                int splitIdx = Emit(NfaOp.Split, 0, 0);
                                int bodyStart = Insts.Count;
                                if (q.CaptureStart > 0) Emit(NfaOp.ResetCaps, q.CaptureStart, q.CaptureEnd);
                                if (!TryEmit(q.Body)) return false;
                                int after = Insts.Count;
                                var s = Insts[splitIdx];
                                if (q.QuantifierType != QuantifierType.NonGreedy)
                                {
                                    s.Arg1 = bodyStart;
                                    s.Arg2 = after;
                                }
                                else
                                {
                                    s.Arg1 = after;
                                    s.Arg2 = bodyStart;
                                }
                                Insts[splitIdx] = s;
                            }
                            return true;
                        }
                    }

                default:
                    return false;
            }
        }
    }

    // ---- Minterm-Compressed Lazy DFA (for ultra-fast O(n) IsMatch!) ----

    private sealed class LazyDfa
    {
        private const int MaxDfaStates = 2048;
        private readonly NfaInst[] _nfa;
        private readonly SimdScanners.CompiledCharClass[] _charClasses;
        private readonly int _numClasses;
        private readonly byte[] _asciiClassMap; // 128-byte O(1) lookup for ASCII chars!
        private readonly int[] _nonAsciiBounds; // Sorted boundary starts for non-ASCII
        private readonly byte[] _nonAsciiClasses;

        // Flat transition table indexed by pre-multiplied stateOffset + cls:
        //   0 = uncomputed (slow path), -1 = immediate accept, -2 = dead state (fail immediately), > 0 = next stateOffset!
        private readonly object _lock = new();
        private readonly Dictionary<StateSetKey, int> _stateMap = new();
        private readonly List<ulong[]> _stateSets = new();
        private volatile bool[] _isAccept = new bool[64];
        private volatile bool[] _isAcceptAtEnd = new bool[64];
        private volatile int[] _transitions;
        private readonly int _numWords;
        private readonly bool _isStartAnchored;
        private readonly int _startStateAtZero;
        private readonly int _startStateUnanchored;
        private readonly int _deadState;
        private readonly bool _acceptsEmptyInput;
        private const int TransAccept = -1;
        private const int TransDead = -2;

        private LazyDfa(
            NfaInst[] nfa,
            SimdScanners.CompiledCharClass[] charClasses,
            int numClasses,
            byte[] asciiClassMap,
            int[] nonAsciiBounds,
            byte[] nonAsciiClasses,
            bool isStartAnchored)
        {
            _nfa = nfa;
            _charClasses = charClasses;
            _numClasses = numClasses;
            _asciiClassMap = asciiClassMap;
            _nonAsciiBounds = nonAsciiBounds;
            _nonAsciiClasses = nonAsciiClasses;
            _numWords = (nfa.Length + 63) / 64;
            _isStartAnchored = isStartAnchored;
            _transitions = new int[64 * numClasses];

            // State 0 is reserved for "uncomputed" sentinel!
            _stateSets.Add([]); // 0 unused

            var deadSet = new ulong[_numWords];
            _deadState = GetOrCreateState(deadSet);

            var zeroSet = new ulong[_numWords];
            EpsilonClosure(zeroSet, 0, atStart: true, atEnd: false);
            _startStateAtZero = GetOrCreateState(zeroSet);

            // Empty input (pos == 0 && len == 0) satisfies BOTH StartOfInput and EndOfInput simultaneously
            // (e.g., `/$^/`, `/^(?:[^a]|$)+(^|.){1,}/`)!
            var emptySet = new ulong[_numWords];
            EpsilonClosure(emptySet, 0, atStart: true, atEnd: true);
            bool acceptsEmpty = false;
            for (int w = 0; w < _numWords && !acceptsEmpty; w++)
            {
                ulong bits = emptySet[w];
                while (bits != 0)
                {
                    int b = System.Numerics.BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (_nfa[(w << 6) + b].Op == NfaOp.Match) { acceptsEmpty = true; break; }
                }
            }
            _acceptsEmptyInput = acceptsEmpty;

            if (isStartAnchored)
            {
                _startStateUnanchored = _deadState;
            }
            else
            {
                var unanchSet = new ulong[_numWords];
                EpsilonClosure(unanchSet, 0, atStart: false, atEnd: false);
                _startStateUnanchored = GetOrCreateState(unanchSet);
            }
        }

        public static LazyDfa? TryBuild(NfaInst[] nfa, SimdScanners.CompiledCharClass[] charClasses, bool isStartAnchored)
        {
            // Partition 0..0xFFFF into equivalence classes (minterms) via sorted split points!
            var splitPoints = new HashSet<int> { 0, 0x10000 };
            for (int i = 0; i < nfa.Length; i++)
            {
                var inst = nfa[i];
                if (inst.Op == NfaOp.Char)
                {
                    splitPoints.Add(inst.Arg1);
                    splitPoints.Add(inst.Arg1 + 1);
                }
                else if (inst.Op == NfaOp.CharIgnoreCase)
                {
                    var eq = UnicodeData.GetCaseFoldEquivalents(inst.Arg1, unicodeMode: false);
                    if (eq.IsEmpty)
                    {
                        splitPoints.Add(inst.Arg1);
                        splitPoints.Add(inst.Arg1 + 1);
                    }
                    else
                    {
                        for (int j = 0; j < eq.Length; j++)
                        {
                            splitPoints.Add(eq[j]);
                            splitPoints.Add(eq[j] + 1);
                        }
                    }
                }
                else if (inst.Op == NfaOp.CharClass)
                {
                    var ranges = charClasses[inst.Arg1].Ranges;
                    for (int j = 0; j < ranges.Length; j++)
                    {
                        splitPoints.Add(ranges[j].Start);
                        splitPoints.Add(ranges[j].End + 1);
                    }
                }
            }

            if (splitPoints.Count > 256) return null; // Keep alphabet table ultra-compact!

            var sorted = splitPoints.ToArray();
            Array.Sort(sorted);

            // Deduplicate equivalence classes by signature across all consuming NFA instructions
            // Simple & fast: each interval [sorted[k]..sorted[k+1]-1] has representative char `rep = sorted[k]`.
            var sigMap = new Dictionary<ulong, byte>();
            var intervalClass = new byte[sorted.Length - 1];
            int nextClass = 0;

            for (int k = 0; k < sorted.Length - 1; k++)
            {
                int rep = sorted[k];
                // Compute exact 64-bit hash + fallback if >64 states (use simple direct class ID if <= 255 intervals!)
                // Even simpler and 100% collision-free: if sorted.Length - 1 <= 255, every interval can directly get a class ID or merge identical ones!
                intervalClass[k] = (byte)nextClass++;
            }

            if (nextClass > 255) return null;

            byte[] asciiMap = new byte[128];
            var nonAsciiBoundsList = new List<int>();
            var nonAsciiClassesList = new List<byte>();

            for (int k = 0; k < sorted.Length - 1; k++)
            {
                int s = sorted[k];
                int e = sorted[k + 1] - 1;
                byte cls = intervalClass[k];
                if (s < 128)
                {
                    int aEnd = Math.Min(e, 127);
                    for (int c = s; c <= aEnd; c++) asciiMap[c] = cls;
                }
                if (e >= 128)
                {
                    nonAsciiBoundsList.Add(Math.Max(s, 128));
                    nonAsciiClassesList.Add(cls);
                }
            }

            return new LazyDfa(nfa, charClasses, nextClass, asciiMap, nonAsciiBoundsList.ToArray(), nonAsciiClassesList.ToArray(), isStartAnchored);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Classify(char c)
        {
            if (c < 128) return _asciiClassMap[c];
            int lo = 0, hi = _nonAsciiBounds.Length - 1;
            int idx = 0;
            while (lo <= hi)
            {
                int mid = (int)((uint)(lo + hi) >> 1);
                if (_nonAsciiBounds[mid] <= c) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return _nonAsciiClasses[idx];
        }

        /// <summary>
        /// Returns 1 if matched, 0 if no match, -1 if DFA state cache overflowed (caller should fall back to PikeVM), or -2 if timed out.
        /// </summary>
        public int IsMatch(ReadOnlySpan<char> text, int startIndex, Prefilter prefilter, int minLen, long deadlineTicks = 0)
        {
            int len = text.Length;
            if (startIndex + minLen > len) return 0;
            if (_isStartAnchored && startIndex != 0) return 0;

            int pos = startIndex;
            if (!_isStartAnchored && prefilter.Kind != PrefilterKind.None)
            {
                int cand = prefilter.FindNextCandidate(text, pos, minLen, out _);
                if (cand < 0) return 0;
                pos = cand;
            }

            int state = pos == 0 ? _startStateAtZero : _startStateUnanchored;
            if (pos == len) return pos == 0 ? (_acceptsEmptyInput ? 1 : 0) : (_isAcceptAtEnd[state] ? 1 : 0);
            if (_isAccept[state]) return 1;
            if (state == _deadState) return 0;

            ref char textRef = ref MemoryMarshal.GetReference(text);
            int numClasses = _numClasses;
            byte[] asciiMap = _asciiClassMap;
            ref byte asciiRef = ref MemoryMarshal.GetArrayDataReference(asciiMap);
            int[] trans = _transitions;
            ref int transRef = ref MemoryMarshal.GetArrayDataReference(trans);
            bool isStartAnchored = _isStartAnchored;
            int startUnanchoredOff = _startStateUnanchored * numClasses;
            bool hasPrefilter = !isStartAnchored && prefilter.Kind != PrefilterKind.None;

            int stateOff = state * numClasses;

            if (!hasPrefilter)
            {
                // Tightest hot loop (start-anchored & unprefiltered): ZERO imul, ZERO bounds checks, SINGLE branch!
                for (int i = pos; i < len; i++)
                {
                    if (deadlineTicks != 0 && (i & 4095) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks)
                        return -2;
                    char ch = Unsafe.Add(ref textRef, i);
                    int cls = ch < 128 ? Unsafe.Add(ref asciiRef, ch) : ClassifyNonAscii(ch);
                    int next = Unsafe.Add(ref transRef, stateOff + cls);
                    if (next > 0)
                    {
                        stateOff = next;
                        continue;
                    }
                    if (next == TransAccept) return 1;
                    if (next == TransDead) return 0;

                    next = ComputeTransitionEncoded(stateOff / numClasses, cls, ch);
                    if (next == int.MinValue) return -1;
                    if (next == TransAccept) return 1;
                    if (next == TransDead) return 0;
                    trans = _transitions;
                    transRef = ref MemoryMarshal.GetArrayDataReference(trans);
                    stateOff = next;
                }
            }
            else
            {
                for (int i = pos; i < len; i++)
                {
                    if (deadlineTicks != 0 && (i & 4095) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks)
                        return -2;
                    char ch = Unsafe.Add(ref textRef, i);
                    int cls = ch < 128 ? Unsafe.Add(ref asciiRef, ch) : ClassifyNonAscii(ch);
                    int next = Unsafe.Add(ref transRef, stateOff + cls);
                    if (next <= 0)
                    {
                        if (next == TransAccept) return 1;
                        if (next == TransDead) return 0;
                        next = ComputeTransitionEncoded(stateOff / numClasses, cls, ch);
                        if (next == int.MinValue) return -1;
                        if (next == TransAccept) return 1;
                        if (next == TransDead) return 0;
                        trans = _transitions;
                        transRef = ref MemoryMarshal.GetArrayDataReference(trans);
                    }
                    stateOff = next;
                    if (stateOff == startUnanchoredOff && i + 1 < len)
                    {
                        int cand = prefilter.FindNextCandidate(text, i + 1, minLen, out _);
                        if (cand < 0) return 0;
                        i = cand - 1;
                    }
                }
            }

            return _isAcceptAtEnd[stateOff / numClasses] ? 1 : 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int ClassifyNonAscii(char c)
        {
            int lo = 0, hi = _nonAsciiBounds.Length - 1;
            int idx = 0;
            while (lo <= hi)
            {
                int mid = (int)((uint)(lo + hi) >> 1);
                if (_nonAsciiBounds[mid] <= c) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return _nonAsciiClasses[idx];
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int ComputeTransitionEncoded(int state, int cls, char repChar)
        {
            lock (_lock)
            {
                int offset = state * _numClasses + cls;
                if (offset < _transitions.Length && _transitions[offset] != 0)
                    return _transitions[offset];

                if (_stateSets.Count >= MaxDfaStates)
                    return int.MinValue;

                var curSet = _stateSets[state];
                var nextSet = new ulong[_numWords];
                if (!_isStartAnchored)
                    EpsilonClosure(nextSet, 0, atStart: false, atEnd: false);

                for (int w = 0; w < _numWords; w++)
                {
                    ulong bits = curSet[w];
                    while (bits != 0)
                    {
                        int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                        bits &= bits - 1;
                        int pc = (w << 6) + bit;
                        var inst = _nfa[pc];
                        bool ok = inst.Op switch
                        {
                            NfaOp.Char => repChar == inst.Arg1,
                            NfaOp.CharIgnoreCase => repChar == inst.Arg1 || UnicodeData.CanonicalizeLegacy(repChar) == inst.Arg1,
                            NfaOp.CharClass => _charClasses[inst.Arg1].MatchesBmp(repChar),
                            _ => false
                        };
                        if (ok) EpsilonClosure(nextSet, pc + 1, atStart: false, atEnd: false);
                    }
                }

                int nextState = GetOrCreateState(nextSet);
                int encoded = _isAccept[nextState] ? TransAccept
                    : (nextState == _deadState ? TransDead : nextState * _numClasses);
                EnsureTransitionCapacity(Math.Max(state, nextState) + 1);
                _transitions[state * _numClasses + cls] = encoded;
                return encoded;
            }
        }

        private void EpsilonClosure(ulong[] set, int pc, bool atStart, bool atEnd)
        {
            int w = pc >> 6;
            ulong bit = 1UL << (pc & 63);
            if ((set[w] & bit) != 0) return;
            set[w] |= bit;

            var inst = _nfa[pc];
            switch (inst.Op)
            {
                case NfaOp.Jump:
                    EpsilonClosure(set, inst.Arg1, atStart, atEnd);
                    break;
                case NfaOp.Split:
                    EpsilonClosure(set, inst.Arg1, atStart, atEnd);
                    EpsilonClosure(set, inst.Arg2, atStart, atEnd);
                    break;
                case NfaOp.Save:
                case NfaOp.ResetCaps:
                    EpsilonClosure(set, pc + 1, atStart, atEnd);
                    break;
                case NfaOp.Assert:
                    if ((AssertionKind)inst.Arg1 == AssertionKind.StartOfInput && atStart)
                        EpsilonClosure(set, pc + 1, atStart, atEnd);
                    else if ((AssertionKind)inst.Arg1 == AssertionKind.EndOfInput && atEnd)
                        EpsilonClosure(set, pc + 1, atStart, atEnd);
                    break;
            }
        }

        private int GetOrCreateState(ulong[] set)
        {
            var key = new StateSetKey(set);
            if (_stateMap.TryGetValue(key, out int existing))
                return existing;

            int id = _stateSets.Count;
            _stateSets.Add(set);
            bool accept = false;
            for (int w = 0; w < _numWords; w++)
            {
                ulong bits = set[w];
                while (bits != 0)
                {
                    int b = System.Numerics.BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (_nfa[(w << 6) + b].Op == NfaOp.Match) { accept = true; break; }
                }
                if (accept) break;
            }

            bool acceptAtEnd = accept;
            if (!acceptAtEnd)
            {
                // Compute end-of-input closure to see if traversing EndOfInput assertions reaches Match!
                var endSet = new ulong[_numWords];
                for (int w = 0; w < _numWords; w++)
                {
                    ulong bits = set[w];
                    while (bits != 0)
                    {
                        int b = System.Numerics.BitOperations.TrailingZeroCount(bits);
                        bits &= bits - 1;
                        EpsilonClosure(endSet, (w << 6) + b, atStart: false, atEnd: true);
                    }
                }
                for (int w = 0; w < _numWords; w++)
                {
                    ulong bits = endSet[w];
                    while (bits != 0)
                    {
                        int b = System.Numerics.BitOperations.TrailingZeroCount(bits);
                        bits &= bits - 1;
                        if (_nfa[(w << 6) + b].Op == NfaOp.Match) { acceptAtEnd = true; break; }
                    }
                    if (acceptAtEnd) break;
                }
            }

            if (id >= _isAccept.Length)
            {
                int newLen = Math.Max(_isAccept.Length * 2, id + 1);
                var nextAccept = new bool[newLen];
                Array.Copy(_isAccept, nextAccept, _isAccept.Length);
                _isAccept = nextAccept;

                var nextAcceptEnd = new bool[newLen];
                Array.Copy(_isAcceptAtEnd, nextAcceptEnd, _isAcceptAtEnd.Length);
                _isAcceptAtEnd = nextAcceptEnd;
            }
            _isAccept[id] = accept;
            _isAcceptAtEnd[id] = acceptAtEnd;
            _stateMap[key] = id;
            EnsureTransitionCapacity(id + 1);
            return id;
        }

        private void EnsureTransitionCapacity(int stateCount)
        {
            int needed = stateCount * _numClasses;
            if (needed <= _transitions.Length) return;
            int newSize = Math.Max(_transitions.Length * 2, needed);
            var next = new int[newSize];
            Array.Copy(_transitions, next, _transitions.Length);
            _transitions = next;
        }

        private readonly struct StateSetKey : IEquatable<StateSetKey>
        {
            private readonly ulong[] _words;
            private readonly int _hash;

            public StateSetKey(ulong[] words)
            {
                _words = words;
                var hc = new HashCode();
                for (int i = 0; i < words.Length; i++) hc.Add(words[i]);
                _hash = hc.ToHashCode();
            }

            public bool Equals(StateSetKey other)
            {
                if (_words.Length != other._words.Length) return false;
                for (int i = 0; i < _words.Length; i++)
                    if (_words[i] != other._words[i]) return false;
                return true;
            }

            public override bool Equals(object? obj) => obj is StateSetKey k && Equals(k);
            public override int GetHashCode() => _hash;
        }
    }
}
