using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Regine.Analysis;
using Regine.Simd;
using Regine.Unicode;

namespace Regine.Bytecode;

/// <summary>
/// Tier-0 Irregexp Bytecode Virtual Machine (100% AOT-safe / zero dynamic IL!):
/// - [SkipLocalsInit] + compact 64-int stackalloc backtrack stack &amp; bounds-check-free ref dispatch
/// - SIMD Prefilter skip loop + in-VM SIMD superinstructions (Atomic/Greedy/Lazy/UntilChar/UnicodeNegated/DisjointAltLoop/InlineLookaround)
/// - Dedicated CountMatches entry point reusing stack buffers across the entire global scan
/// - Full forward + backward (lookbehind) execution &amp; exact ECMAScript capture undo
/// - Backtrack budget enforcement for automatic linear-time ReDoS fallback
/// </summary>
[SkipLocalsInit]
public static class BytecodeInterpreter
{
    private const int BtJump = 1;
    private const int BtUndoCapture = 2;
    private const int BtUndoLoopReg = 3;
    private const int BtGreedyCharClass = 4;
    private const int BtLazyCharClass = 5;
    private const int BtLazyUntilChar = 6;
    private const int BtGreedyUnicode = 7;
    private const int BtGreedyUntilChar = 8;

    private const int InitialStackSize = 64;

    public static MatchStatus Execute(
        BytecodeProgram program,
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        Span<int> captureRegisters,
        int backtrackBudget,
        long deadlineTicks = 0)
    {
        int len = text.Length;
        int minLen = program.MinMatchLength;
        if ((uint)startIndex > (uint)len || startIndex + minLen > len)
            return MatchStatus.NoMatch;

        if (program.IsDeterministic)
            return ExecuteDeterministic(program, text, startIndex, sticky, captureRegisters, deadlineTicks);

        ref char textRef = ref MemoryMarshal.GetReference(text);
        int capRegsLen = (program.CaptureCount + 1) * 2;
        int loopRegCount = program.LoopRegCount;
        Span<int> loopRegs = loopRegCount == 0 ? default : (loopRegCount <= 64 ? stackalloc int[loopRegCount] : new int[loopRegCount]);

        // Stack-allocated backtrack stack with ArrayPool spill on deep backtracking
        Span<int> btInitial = stackalloc int[InitialStackSize];
        int[]? rentedBt = null;
        Span<int> btStack = btInitial;

        int budget = backtrackBudget > 0 ? backtrackBudget : int.MaxValue;
        var prefilter = program.Prefilter;
        int pos = startIndex;

        try
        {
            if (sticky)
            {
                if (capRegsLen > 2) captureRegisters.Slice(2, capRegsLen - 2).Fill(-1);
                var status = RunAtPosition(program, text, ref textRef, len, startIndex, startIp: 0, captureRegisters, loopRegs, ref btStack, ref rentedBt, ref budget, ref deadlineTicks, out int endPos);
                if (status == MatchStatus.Matched)
                {
                    captureRegisters[0] = startIndex;
                    captureRegisters[1] = endPos;
                }
                return status;
            }

            int candChecks = 0;
            while (pos + minLen <= len)
            {
                if (deadlineTicks != 0 && (++candChecks & 255) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                    return MatchStatus.TimedOut;

                int cand = prefilter.FindNextCandidate(text, pos, minLen, out int failAdvanceTo);
                if (cand < 0) return MatchStatus.NoMatch;

                if (capRegsLen > 2) captureRegisters.Slice(2, capRegsLen - 2).Fill(-1);
                var status = RunAtPosition(program, text, ref textRef, len, cand, startIp: 0, captureRegisters, loopRegs, ref btStack, ref rentedBt, ref budget, ref deadlineTicks, out int endPos);
                if (status == MatchStatus.Matched)
                {
                    captureRegisters[0] = cand;
                    captureRegisters[1] = endPos;
                    return MatchStatus.Matched;
                }
                if (status != MatchStatus.NoMatch)
                {
                    return status; // BacktrackLimitExceeded or TimedOut
                }

                pos = failAdvanceTo > cand ? failAdvanceTo : cand + 1;
                if (program.UnicodeMode && pos < len && pos > 0
                    && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos))
                    && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos - 1)))
                {
                    pos++;
                }
            }

            return MatchStatus.NoMatch;
        }
        finally
        {
            if (rentedBt is not null) ArrayPool<int>.Shared.Return(rentedBt);
        }
    }

    /// <summary>
    /// Batch global match counter reusing stack buffers across the entire haystack (zero per-match frame setup!).
    /// Returns -1 if backtrack budget is exceeded so the caller can fall back to the Linear Engine, or -2 if timed out.
    /// </summary>
    public static int CountMatches(
        BytecodeProgram program,
        ReadOnlySpan<char> text,
        int startIndex,
        int backtrackBudget,
        long deadlineTicks = 0)
    {
        int len = text.Length;
        int minLen = program.MinMatchLength;
        if ((uint)startIndex > (uint)len || startIndex + minLen > len)
            return 0;

        if (program.IsDeterministic)
            return CountMatchesDeterministic(program, text, startIndex, deadlineTicks);

        ref char textRef = ref MemoryMarshal.GetReference(text);
        int capRegsLen = (program.CaptureCount + 1) * 2;
        Span<int> capRegs = capRegsLen <= 64 ? stackalloc int[capRegsLen] : new int[capRegsLen];
        int loopRegCount = program.LoopRegCount;
        Span<int> loopRegs = loopRegCount == 0 ? default : (loopRegCount <= 64 ? stackalloc int[loopRegCount] : new int[loopRegCount]);

        Span<int> btInitial = stackalloc int[InitialStackSize];
        int[]? rentedBt = null;
        Span<int> btStack = btInitial;

        var prefilter = program.Prefilter;
        bool unicodeMode = program.UnicodeMode;
        int budgetPerMatch = backtrackBudget > 0 ? backtrackBudget : int.MaxValue;
        int pos = startIndex;
        int count = 0;
        int candChecks = 0;

        try
        {
            while (pos <= len && pos + minLen <= len)
            {
                if (deadlineTicks != 0 && (++candChecks & 255) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                    return -2;

                int cand = prefilter.FindNextCandidate(text, pos, minLen, out int failAdvanceTo);
                if (cand < 0) break;

                int budget = budgetPerMatch;
                if (capRegsLen > 2) capRegs.Slice(2, capRegsLen - 2).Fill(-1);
                var status = RunAtPosition(program, text, ref textRef, len, cand, startIp: 0, capRegs, loopRegs, ref btStack, ref rentedBt, ref budget, ref deadlineTicks, out int endPos);
                if (status == MatchStatus.Matched)
                {
                    count++;
                    if (endPos == cand)
                    {
                        pos = (unicodeMode && endPos + 1 < len && char.IsHighSurrogate(Unsafe.Add(ref textRef, endPos)) && char.IsLowSurrogate(Unsafe.Add(ref textRef, endPos + 1)))
                            ? endPos + 2
                            : endPos + 1;
                    }
                    else
                    {
                        pos = endPos;
                    }
                    continue;
                }
                if (status == MatchStatus.BacktrackLimitExceeded)
                {
                    return -1;
                }
                if (status == MatchStatus.TimedOut)
                {
                    return -2;
                }

                pos = failAdvanceTo > cand ? failAdvanceTo : cand + 1;
                if (unicodeMode && pos < len && pos > 0
                    && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos))
                    && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos - 1)))
                {
                    pos++;
                }
            }
            return count;
        }
        finally
        {
            if (rentedBt is not null) ArrayPool<int>.Shared.Return(rentedBt);
        }
    }

    /// <summary>
    /// Zero-stackalloc, zero-try/finally fast path for deterministic bytecode programs
    /// (zero backtracking, zero loop registers — e.g. IsoDate, id-(\d+), Sticky \w+ , JsonString, UUIDs).
    /// </summary>
    private static MatchStatus ExecuteDeterministic(
        BytecodeProgram program,
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        Span<int> captureRegisters,
        long deadlineTicks)
    {
        int len = text.Length;
        int minLen = program.MinMatchLength;
        ref char textRef = ref MemoryMarshal.GetReference(text);
        int capRegsLen = (program.CaptureCount + 1) * 2;
        bool needFill = !program.AllCapturesUnconditional && capRegsLen > 2;

        if (sticky)
        {
            if (needFill) captureRegisters.Slice(2, capRegsLen - 2).Fill(-1);
            int endPos = RunDeterministicAtPosition(program, text, ref textRef, len, startIndex, captureRegisters);
            if (endPos >= 0)
            {
                captureRegisters[0] = startIndex;
                captureRegisters[1] = endPos;
                return MatchStatus.Matched;
            }
            return MatchStatus.NoMatch;
        }

        var prefilter = program.Prefilter;
        bool unicodeMode = program.UnicodeMode;
        int pos = startIndex;
        int candChecks = 0;

        while (pos + minLen <= len)
        {
            if (deadlineTicks != 0 && (++candChecks & 255) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                return MatchStatus.TimedOut;

            int cand = prefilter.FindNextCandidate(text, pos, minLen, out int failAdvanceTo);
            if (cand < 0) return MatchStatus.NoMatch;

            if (needFill) captureRegisters.Slice(2, capRegsLen - 2).Fill(-1);
            int endPos = RunDeterministicAtPosition(program, text, ref textRef, len, cand, captureRegisters);
            if (endPos >= 0)
            {
                captureRegisters[0] = cand;
                captureRegisters[1] = endPos;
                return MatchStatus.Matched;
            }

            pos = failAdvanceTo > cand ? failAdvanceTo : cand + 1;
            if (unicodeMode && pos < len && pos > 0
                && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos))
                && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos - 1)))
            {
                pos++;
            }
        }
        return MatchStatus.NoMatch;
    }

    public static MatchStatus IsMatchDeterministic(
        BytecodeProgram program,
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        long deadlineTicks = 0)
    {
        int len = text.Length;
        int minLen = program.MinMatchLength;
        if ((uint)startIndex > (uint)len || startIndex + minLen > len)
            return MatchStatus.NoMatch;

        ref char textRef = ref MemoryMarshal.GetReference(text);
        if (sticky)
            return RunDeterministicAtPosition(program, text, ref textRef, len, startIndex, default) >= 0 ? MatchStatus.Matched : MatchStatus.NoMatch;

        var prefilter = program.Prefilter;
        bool unicodeMode = program.UnicodeMode;
        int pos = startIndex;
        int candChecks = 0;

        while (pos + minLen <= len)
        {
            if (deadlineTicks != 0 && (++candChecks & 255) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                return MatchStatus.TimedOut;

            int cand = prefilter.FindNextCandidate(text, pos, minLen, out int failAdvanceTo);
            if (cand < 0) return MatchStatus.NoMatch;

            if (RunDeterministicAtPosition(program, text, ref textRef, len, cand, default) >= 0)
                return MatchStatus.Matched;

            pos = failAdvanceTo > cand ? failAdvanceTo : cand + 1;
            if (unicodeMode && pos < len && pos > 0
                && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos))
                && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos - 1)))
            {
                pos++;
            }
        }
        return MatchStatus.NoMatch;
    }

    private static int CountMatchesDeterministic(
        BytecodeProgram program,
        ReadOnlySpan<char> text,
        int startIndex,
        long deadlineTicks)
    {
        int len = text.Length;
        int minLen = program.MinMatchLength;
        ref char textRef = ref MemoryMarshal.GetReference(text);
        var prefilter = program.Prefilter;
        bool unicodeMode = program.UnicodeMode;
        int pos = startIndex;
        int count = 0;
        int candChecks = 0;

        while (pos <= len && pos + minLen <= len)
        {
            if (deadlineTicks != 0 && (++candChecks & 255) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                return -2;

            int cand = prefilter.FindNextCandidate(text, pos, minLen, out int failAdvanceTo);
            if (cand < 0) break;

            int endPos = RunDeterministicAtPosition(program, text, ref textRef, len, cand, default);
            if (endPos >= 0)
            {
                count++;
                if (endPos == cand)
                {
                    pos = (unicodeMode && endPos + 1 < len && char.IsHighSurrogate(Unsafe.Add(ref textRef, endPos)) && char.IsLowSurrogate(Unsafe.Add(ref textRef, endPos + 1)))
                        ? endPos + 2
                        : endPos + 1;
                }
                else
                {
                    pos = endPos;
                }
                continue;
            }

            pos = failAdvanceTo > cand ? failAdvanceTo : cand + 1;
            if (unicodeMode && pos < len && pos > 0
                && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos))
                && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos - 1)))
            {
                pos++;
            }
        }
        return count;
    }

    private static int RunDeterministicAtPosition(
        BytecodeProgram program,
        ReadOnlySpan<char> text,
        ref char textRef,
        int textLen,
        int pos,
        Span<int> capRegs)
    {
        ref int codeRef = ref Polyfill.GetArrayDataReference(program.Code);
        string[] literals = program.Literals;
        var asciiIcLits = program.AsciiIcLiterals;
        var charClasses = program.CharClasses;
        bool writeCaps = capRegs.Length != 0;
        int ip = 0;

        while (true)
        {
            switch ((OpCode)Unsafe.Add(ref codeRef, ip++))
            {
                case OpCode.Success:
                    return pos;

                case OpCode.MatchChar:
                    {
                        int ch = Unsafe.Add(ref codeRef, ip++);
                        if (pos < textLen && Unsafe.Add(ref textRef, pos) == ch) { pos++; continue; }
                        return -1;
                    }

                case OpCode.MatchLiteral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        int nLen = lit.Length;
                        if (pos + nLen <= textLen && SimdScanners.EqualsLiteralAt(ref textRef, pos, lit)) { pos += nLen; continue; }
                        return -1;
                    }

                case OpCode.MatchLiteralAsciiIC:
                    {
                        var ic = asciiIcLits[Unsafe.Add(ref codeRef, ip++)];
                        int nLen = ic.Length;
                        if (pos + nLen <= textLen && SimdScanners.EqualsAsciiIgnoreCaseAt(ref textRef, pos, ic)) { pos += nLen; continue; }
                        return -1;
                    }

                case OpCode.MatchCharClass:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        if (pos >= textLen) return -1;
                        char c = Unsafe.Add(ref textRef, pos);
                        if (!cc.UnicodeMode)
                        {
                            if (cc.MatchesBmp(c)) { pos++; continue; }
                            return -1;
                        }
                        int cp = c;
                        int step = 1;
                        if (char.IsHighSurrogate(c) && pos + 1 < textLen)
                        {
                            char lo = Unsafe.Add(ref textRef, pos + 1);
                            if (char.IsLowSurrogate(lo))
                            {
                                cp = 0x10000 + ((c - 0xD800) << 10) + (lo - 0xDC00);
                                step = 2;
                            }
                        }
                        else if (char.IsLowSurrogate(c) && pos > 0 && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos - 1)))
                        {
                            return -1;
                        }
                        if (cc.MatchesCodePoint(cp)) { pos += step; continue; }
                        return -1;
                    }

                case OpCode.AtomicLoopCharClass:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int avail = textLen - pos;
                        if (avail < min) return -1;
                        int capLen = max < avail ? max : avail;

                        var kind = cc.FastKind;
                        if (kind == SimdScanners.CharClassFastKind.SingleRange)
                        {
                            char c0 = cc.C0;
                            uint rangeLen = (uint)(cc.C1 - c0);
                            if (min == max && min <= 8)
                            {
                                for (int k = 0; k < min; k++)
                                    if ((uint)(Unsafe.Add(ref textRef, pos + k) - c0) > rangeLen) return -1;
                                pos += min;
                                continue;
                            }
                            int limit = capLen < 16 ? capLen : 16;
                            int n = 0;
                            while (n < limit && (uint)(Unsafe.Add(ref textRef, pos + n) - c0) <= rangeLen) n++;
                            if (n == 16 && capLen > 16)
                                n += cc.CountMatchingPrefix(text.Slice(pos + 16, capLen - 16));
                            if (n < min) return -1;
                            pos += n;
                            continue;
                        }
                        if (kind == SimdScanners.CharClassFastKind.AsciiWord)
                        {
                            int limit = capLen < 24 ? capLen : 24;
                            int n = 0;
                            while (n < limit && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref textRef, pos + n))) n++;
                            if (n == 24 && capLen > 24)
                                n += cc.CountMatchingPrefix(text.Slice(pos + 24, capLen - 24));
                            if (n < min) return -1;
                            pos += n;
                            continue;
                        }
                        if (min == max && min <= 8)
                        {
                            for (int k = 0; k < min; k++)
                                if (!cc.MatchesBmp(Unsafe.Add(ref textRef, pos + k))) return -1;
                            pos += min;
                            continue;
                        }
                        int run = cc.CountMatchingPrefix(text.Slice(pos, capLen));
                        if (run < min) return -1;
                        pos += run;
                        continue;
                    }

                case OpCode.DisjointAltLoop:
                    {
                        var cc0 = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        var b1First = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        var b1Second = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int capIndex = Unsafe.Add(ref codeRef, ip++);
                        bool writeLoopCap = writeCaps && capIndex > 0;
                        int loopStartPos = pos;
                        while (pos < textLen)
                        {
                            int run = cc0.CountMatchingPrefix(text.Slice(pos));
                            if (run > 0)
                            {
                                pos += run;
                                if (writeLoopCap)
                                {
                                    capRegs[capIndex * 2] = pos - 1;
                                    capRegs[capIndex * 2 + 1] = pos;
                                }
                            }
                            if (pos + 2 <= textLen
                                && b1First.MatchesBmp(Unsafe.Add(ref textRef, pos))
                                && b1Second.MatchesBmp(Unsafe.Add(ref textRef, pos + 1)))
                            {
                                if (writeLoopCap)
                                {
                                    capRegs[capIndex * 2] = pos;
                                    capRegs[capIndex * 2 + 1] = pos + 2;
                                }
                                pos += 2;
                                continue;
                            }
                            break;
                        }
                        if (min > 0 && pos == loopStartPos) return -1;
                        continue;
                    }

                case OpCode.AtomicLoopUnicodeNegated:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int run = CountUnicodeNegatedPrefix(cc, text, ref textRef, pos, min, max, out _);
                        if (run < 0) return -1;
                        pos += run;
                        continue;
                    }

                case OpCode.SetCaptureRegister:
                    {
                        int regIdx = Unsafe.Add(ref codeRef, ip++);
                        if (writeCaps) capRegs[regIdx] = pos;
                        continue;
                    }

                case OpCode.AssertStartOfInput:
                    if (pos == 0) continue;
                    return -1;

                case OpCode.AssertEndOfInput:
                    if (pos == textLen) continue;
                    return -1;

                case OpCode.AssertStartOfLine:
                    if (pos == 0 || UnicodeData.IsLineTerminator(Unsafe.Add(ref textRef, pos - 1))) continue;
                    return -1;

                case OpCode.AssertEndOfLine:
                    if (pos == textLen || UnicodeData.IsLineTerminator(Unsafe.Add(ref textRef, pos))) continue;
                    return -1;

                case OpCode.AssertWordBoundary:
                    {
                        bool uic = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool prevW = pos > 0 && UnicodeData.IsWordChar(Unsafe.Add(ref textRef, pos - 1), uic);
                        bool nextW = pos < textLen && UnicodeData.IsWordChar(Unsafe.Add(ref textRef, pos), uic);
                        if (prevW != nextW) continue;
                        return -1;
                    }

                case OpCode.AssertNonWordBoundary:
                    {
                        bool uic = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool prevW = pos > 0 && UnicodeData.IsWordChar(Unsafe.Add(ref textRef, pos - 1), uic);
                        bool nextW = pos < textLen && UnicodeData.IsWordChar(Unsafe.Add(ref textRef, pos), uic);
                        if (prevW == nextW) continue;
                        return -1;
                    }

                case OpCode.AssertLookbehindChar:
                    {
                        int ch = Unsafe.Add(ref codeRef, ip++);
                        bool isPos = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool ok = pos > 0 && Unsafe.Add(ref textRef, pos - 1) == ch;
                        if (ok == isPos) continue;
                        return -1;
                    }

                case OpCode.AssertLookbehindLiteral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        bool isPos = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool ok = pos >= lit.Length && SimdScanners.EqualsLiteralAt(ref textRef, pos - lit.Length, lit);
                        if (ok == isPos) continue;
                        return -1;
                    }

                case OpCode.AssertLookaheadChar:
                    {
                        int ch = Unsafe.Add(ref codeRef, ip++);
                        bool isPos = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool ok = pos < textLen && Unsafe.Add(ref textRef, pos) == ch;
                        if (ok == isPos) continue;
                        return -1;
                    }

                case OpCode.AssertLookaheadLiteral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        bool isPos = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool ok = pos + lit.Length <= textLen && SimdScanners.EqualsLiteralAt(ref textRef, pos, lit);
                        if (ok == isPos) continue;
                        return -1;
                    }

                default:
                    return -1;
            }
        }
    }

    private static MatchStatus RunAtPosition(
        BytecodeProgram program,
        ReadOnlySpan<char> text,
        ref char textRef,
        int textLen,
        int startPos,
        int startIp,
        Span<int> capRegs,
        Span<int> loopRegs,
        ref Span<int> btStack,
        ref int[]? rentedBt,
        ref int budget,
        ref long deadlineTicks,
        out int endPos)
    {
        ref int codeRef = ref Polyfill.GetArrayDataReference(program.Code);
        string[] literals = program.Literals;
        var asciiIcLits = program.AsciiIcLiterals;
        var charClasses = program.CharClasses;
        var backRefs = program.BackRefs;

        int ip = startIp;
        int pos = startPos;
        int btTop = 0;
        int timeoutCounter = 1024;

        while (true)
        {
            switch ((OpCode)Unsafe.Add(ref codeRef, ip++))
            {
                case OpCode.Success:
                    endPos = pos;
                    return MatchStatus.Matched;

                case OpCode.Fail:
                    goto Backtrack;

                case OpCode.Jump:
                    ip = Unsafe.Add(ref codeRef, ip);
                    if (deadlineTicks != 0 && --timeoutCounter <= 0)
                    {
                        timeoutCounter = 1024;
                        if (CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                        {
                            endPos = -1;
                            return MatchStatus.TimedOut;
                        }
                    }
                    continue;

                case OpCode.PushBacktrack:
                    {
                        int targetIp = Unsafe.Add(ref codeRef, ip++);
                        EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 3);
                        btStack[btTop++] = targetIp;
                        btStack[btTop++] = pos;
                        btStack[btTop++] = BtJump;
                        continue;
                    }

                case OpCode.MatchChar:
                    {
                        int ch = Unsafe.Add(ref codeRef, ip++);
                        if (pos < textLen && Unsafe.Add(ref textRef, pos) == ch)
                        {
                            pos++;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.MatchCharBackward:
                    {
                        int ch = Unsafe.Add(ref codeRef, ip++);
                        if (pos > 0 && Unsafe.Add(ref textRef, pos - 1) == ch)
                        {
                            pos--;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.MatchLiteral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        int nLen = lit.Length;
                        if (pos + nLen <= textLen && SimdScanners.EqualsLiteralAt(ref textRef, pos, lit))
                        {
                            pos += nLen;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.MatchLiteralBackward:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        int nLen = lit.Length;
                        if (pos >= nLen && SimdScanners.EqualsLiteralAt(ref textRef, pos - nLen, lit))
                        {
                            pos -= nLen;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.MatchLiteralAsciiIC:
                    {
                        var ic = asciiIcLits[Unsafe.Add(ref codeRef, ip++)];
                        int nLen = ic.Length;
                        if (pos + nLen <= textLen && SimdScanners.EqualsAsciiIgnoreCaseAt(ref textRef, pos, ic))
                        {
                            pos += nLen;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.MatchLiteralAsciiICBackward:
                    {
                        var ic = asciiIcLits[Unsafe.Add(ref codeRef, ip++)];
                        int nLen = ic.Length;
                        if (pos >= nLen && SimdScanners.EqualsAsciiIgnoreCaseAt(ref textRef, pos - nLen, ic))
                        {
                            pos -= nLen;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.MatchLiteralGeneral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        int flagsMask = Unsafe.Add(ref codeRef, ip++);
                        bool ic = (flagsMask & 1) != 0;
                        bool uMode = (flagsMask & 2) != 0;
                        bool hasLoneSurr = (flagsMask & 4) != 0;
                        int nLen = lit.Length;
                        if (pos + nLen > textLen) goto Backtrack;

                        // Lone surrogate boundary check in u/v mode: cannot match half of a surrogate pair!
                        if (hasLoneSurr && uMode)
                        {
                            if (char.IsLowSurrogate(lit[0]) && pos > 0 && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos - 1)))
                                goto Backtrack;
                            if (char.IsHighSurrogate(lit[^1]) && pos + nLen < textLen && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos + nLen)))
                                goto Backtrack;
                        }

                        bool matched = ic
                            ? SimdScanners.EqualsUnicodeIgnoreCaseAt(ref textRef, textLen, pos, lit, uMode)
                            : SimdScanners.EqualsLiteralAt(ref textRef, pos, lit);
                        if (matched)
                        {
                            pos += nLen;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.MatchLiteralGeneralBackward:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        int flagsMask = Unsafe.Add(ref codeRef, ip++);
                        bool ic = (flagsMask & 1) != 0;
                        bool uMode = (flagsMask & 2) != 0;
                        bool hasLoneSurr = (flagsMask & 4) != 0;
                        int nLen = lit.Length;
                        if (pos < nLen) goto Backtrack;
                        int start = pos - nLen;

                        if (hasLoneSurr && uMode)
                        {
                            if (char.IsLowSurrogate(lit[0]) && start > 0 && char.IsHighSurrogate(Unsafe.Add(ref textRef, start - 1)))
                                goto Backtrack;
                            if (char.IsHighSurrogate(lit[^1]) && pos < textLen && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos)))
                                goto Backtrack;
                        }

                        bool matched = ic
                            ? SimdScanners.EqualsUnicodeIgnoreCaseAt(ref textRef, textLen, start, lit, uMode)
                            : SimdScanners.EqualsLiteralAt(ref textRef, start, lit);
                        if (matched)
                        {
                            pos = start;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.MatchCharClass:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        if (pos >= textLen) goto Backtrack;
                        char c = Unsafe.Add(ref textRef, pos);
                        if (!cc.UnicodeMode)
                        {
                            if (cc.MatchesBmp(c)) { pos++; continue; }
                            goto Backtrack;
                        }
                        int cp = c;
                        int step = 1;
                        if (char.IsHighSurrogate(c) && pos + 1 < textLen)
                        {
                            char lo = Unsafe.Add(ref textRef, pos + 1);
                            if (char.IsLowSurrogate(lo))
                            {
                                cp = 0x10000 + ((c - 0xD800) << 10) + (lo - 0xDC00);
                                step = 2;
                            }
                        }
                        else if (char.IsLowSurrogate(c) && pos > 0 && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos - 1)))
                        {
                            goto Backtrack; // Cannot match trailing half of surrogate pair in u/v mode!
                        }
                        if (cc.MatchesCodePoint(cp)) { pos += step; continue; }
                        goto Backtrack;
                    }

                case OpCode.MatchCharClassBackward:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        if (pos <= 0) goto Backtrack;
                        char c = Unsafe.Add(ref textRef, pos - 1);
                        if (!cc.UnicodeMode)
                        {
                            if (cc.MatchesBmp(c)) { pos--; continue; }
                            goto Backtrack;
                        }
                        int cp = c;
                        int step = 1;
                        if (char.IsLowSurrogate(c) && pos >= 2)
                        {
                            char hi = Unsafe.Add(ref textRef, pos - 2);
                            if (char.IsHighSurrogate(hi))
                            {
                                cp = 0x10000 + ((hi - 0xD800) << 10) + (c - 0xDC00);
                                step = 2;
                            }
                        }
                        else if (char.IsHighSurrogate(c) && pos < textLen && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos)))
                        {
                            goto Backtrack;
                        }
                        if (cc.MatchesCodePoint(cp)) { pos -= step; continue; }
                        goto Backtrack;
                    }

                case OpCode.AtomicLoopCharClass:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int avail = textLen - pos;
                        if (avail < min) goto Backtrack;
                        int capLen = max < avail ? max : avail;
                        if (min == max && min <= 8)
                        {
                            for (int k = 0; k < min; k++)
                                if (!cc.MatchesBmp(Unsafe.Add(ref textRef, pos + k))) goto Backtrack;
                            pos += min;
                            continue;
                        }
                        int run = cc.CountMatchingPrefix(text.Slice(pos, capLen));
                        if (run < min) goto Backtrack;
                        pos += run;
                        continue;
                    }

                case OpCode.GreedyLoopCharClass:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int afterIp = Unsafe.Add(ref codeRef, ip++);
                        int avail = textLen - pos;
                        if (avail < min) goto Backtrack;
                        int capLen = max < avail ? max : avail;
                        int run = capLen == 0 ? 0
                            : (capLen == 1 ? (cc.MatchesBmp(Unsafe.Add(ref textRef, pos)) ? 1 : 0)
                                : cc.CountMatchingPrefix(text.Slice(pos, capLen)));
                        if (run < min) goto Backtrack;
                        if (run > min)
                        {
                            EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 4);
                            btStack[btTop++] = afterIp;
                            btStack[btTop++] = pos + min;       // minPos
                            btStack[btTop++] = pos + run - 1;   // nextTryPos
                            btStack[btTop++] = BtGreedyCharClass;
                        }
                        pos += run;
                        continue;
                    }

                case OpCode.LazyLoopCharClass:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int afterIp = Unsafe.Add(ref codeRef, ip++);
                        int avail = textLen - pos;
                        if (avail < min) goto Backtrack;
                        int capLen = max < avail ? max : avail;
                        int run = capLen == 0 ? 0
                            : (capLen == 1 ? (cc.MatchesBmp(Unsafe.Add(ref textRef, pos)) ? 1 : 0)
                                : cc.CountMatchingPrefix(text.Slice(pos, capLen)));
                        if (run < min) goto Backtrack;
                        if (run > min)
                        {
                            EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 4);
                            btStack[btTop++] = afterIp;
                            btStack[btTop++] = pos + run;       // maxPos
                            btStack[btTop++] = pos + min + 1;   // nextTryPos
                            btStack[btTop++] = BtLazyCharClass;
                        }
                        pos += min;
                        continue;
                    }

                case OpCode.DisjointAltLoop:
                    {
                        var cc0 = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        var b1First = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        var b1Second = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int capIndex = Unsafe.Add(ref codeRef, ip++);

                        if (capIndex > 0 && btTop > 0)
                        {
                            EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 6);
                            int r0 = capIndex * 2;
                            btStack[btTop++] = r0; btStack[btTop++] = capRegs[r0]; btStack[btTop++] = BtUndoCapture;
                            btStack[btTop++] = r0 + 1; btStack[btTop++] = capRegs[r0 + 1]; btStack[btTop++] = BtUndoCapture;
                        }

                        int loopStartPos = pos;
                        while (pos < textLen)
                        {
                            int run = cc0.CountMatchingPrefix(text.Slice(pos));
                            if (run > 0)
                            {
                                pos += run;
                                if (capIndex > 0)
                                {
                                    capRegs[capIndex * 2] = pos - 1;
                                    capRegs[capIndex * 2 + 1] = pos;
                                }
                            }
                            if (pos + 2 <= textLen
                                && b1First.MatchesBmp(Unsafe.Add(ref textRef, pos))
                                && b1Second.MatchesBmp(Unsafe.Add(ref textRef, pos + 1)))
                            {
                                if (capIndex > 0)
                                {
                                    capRegs[capIndex * 2] = pos;
                                    capRegs[capIndex * 2 + 1] = pos + 2;
                                }
                                pos += 2;
                                continue;
                            }
                            break;
                        }
                        if (min > 0 && pos == loopStartPos) goto Backtrack;
                        continue;
                    }

                case OpCode.LazyLoopUntilChar:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        char stopCh = (char)Unsafe.Add(ref codeRef, ip++);
                        int afterIp = Unsafe.Add(ref codeRef, ip++);

                        int avail = textLen - pos;
                        if (avail < min) goto Backtrack;
                        int capLen = max < avail ? max : avail;
                        int run = capLen == 0 ? 0
                            : (capLen == 1 ? (cc.MatchesBmp(Unsafe.Add(ref textRef, pos)) ? 1 : 0)
                                : cc.CountMatchingPrefix(text.Slice(pos, capLen)));
                        if (run < min) goto Backtrack;

                        int minPos = pos + min;
                        int maxPos = pos + run;
                        int endExcl = maxPos + 1 < textLen ? maxPos + 1 : textLen;
                        int hit = IndexOfChar(text, endExcl, minPos, stopCh);
                        if (hit < 0) goto Backtrack;

                        if (hit < maxPos)
                        {
                            EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 5);
                            btStack[btTop++] = afterIp;
                            btStack[btTop++] = maxPos;
                            btStack[btTop++] = stopCh;
                            btStack[btTop++] = hit + 1;
                            btStack[btTop++] = BtLazyUntilChar;
                        }
                        pos = hit;
                        continue;
                    }

                case OpCode.GreedyLoopUntilChar:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        char stopCh = (char)Unsafe.Add(ref codeRef, ip++);
                        int afterIp = Unsafe.Add(ref codeRef, ip++);

                        int minPos;
                        int run;
                        if (cc.CanStepBmpFast)
                        {
                            int avail = textLen - pos;
                            if (avail < min) goto Backtrack;
                            int capLen = max < avail ? max : avail;
                            run = cc.CountMatchingPrefix(text.Slice(pos, capLen));
                            if (run < min) goto Backtrack;
                            minPos = pos + min;
                        }
                        else
                        {
                            run = CountUnicodeNegatedPrefix(cc, text, ref textRef, pos, min, max, out minPos);
                            if (run < 0) goto Backtrack;
                        }

                        int maxIncl = pos + run < textLen ? pos + run : textLen - 1;
                        int hit = LastIndexOfChar(text, minPos, maxIncl, stopCh);
                        if (hit < 0) goto Backtrack;

                        if (hit > minPos)
                        {
                            EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 5);
                            btStack[btTop++] = afterIp;
                            btStack[btTop++] = minPos;
                            btStack[btTop++] = stopCh;
                            btStack[btTop++] = hit - 1;
                            btStack[btTop++] = BtGreedyUntilChar;
                        }
                        pos = hit;
                        continue;
                    }

                case OpCode.AtomicLoopUnicodeNegated:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int run = CountUnicodeNegatedPrefix(cc, text, ref textRef, pos, min, max, out _);
                        if (run < 0) goto Backtrack;
                        pos += run;
                        continue;
                    }

                case OpCode.GreedyLoopUnicodeNegated:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int afterIp = Unsafe.Add(ref codeRef, ip++);
                        int run = CountUnicodeNegatedPrefix(cc, text, ref textRef, pos, min, max, out int minEndPos);
                        if (run < 0) goto Backtrack;
                        int maxEndPos = pos + run;
                        if (maxEndPos > minEndPos)
                        {
                            EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 4);
                            btStack[btTop++] = afterIp;
                            btStack[btTop++] = minEndPos;
                            btStack[btTop++] = StepBackUnicodeCodePoint(ref textRef, minEndPos, maxEndPos);
                            btStack[btTop++] = BtGreedyUnicode;
                        }
                        pos = maxEndPos;
                        continue;
                    }

                case OpCode.AssertLookbehindChar:
                    {
                        int ch = Unsafe.Add(ref codeRef, ip++);
                        bool isPos = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool ok = pos > 0 && Unsafe.Add(ref textRef, pos - 1) == ch;
                        if (ok == isPos) continue;
                        goto Backtrack;
                    }

                case OpCode.AssertLookbehindLiteral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        bool isPos = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool ok = pos >= lit.Length && SimdScanners.EqualsLiteralAt(ref textRef, pos - lit.Length, lit);
                        if (ok == isPos) continue;
                        goto Backtrack;
                    }

                case OpCode.AssertLookaheadChar:
                    {
                        int ch = Unsafe.Add(ref codeRef, ip++);
                        bool isPos = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool ok = pos < textLen && Unsafe.Add(ref textRef, pos) == ch;
                        if (ok == isPos) continue;
                        goto Backtrack;
                    }

                case OpCode.AssertLookaheadLiteral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        bool isPos = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool ok = pos + lit.Length <= textLen && SimdScanners.EqualsLiteralAt(ref textRef, pos, lit);
                        if (ok == isPos) continue;
                        goto Backtrack;
                    }

                case OpCode.AssertStartOfInput:
                    if (pos == 0) continue;
                    goto Backtrack;

                case OpCode.AssertEndOfInput:
                    if (pos == textLen) continue;
                    goto Backtrack;

                case OpCode.AssertStartOfLine:
                    if (pos == 0 || UnicodeData.IsLineTerminator(Unsafe.Add(ref textRef, pos - 1))) continue;
                    goto Backtrack;

                case OpCode.AssertEndOfLine:
                    if (pos == textLen || UnicodeData.IsLineTerminator(Unsafe.Add(ref textRef, pos))) continue;
                    goto Backtrack;

                case OpCode.AssertWordBoundary:
                    {
                        bool uic = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool prevW = pos > 0 && UnicodeData.IsWordChar(Unsafe.Add(ref textRef, pos - 1), uic);
                        bool nextW = pos < textLen && UnicodeData.IsWordChar(Unsafe.Add(ref textRef, pos), uic);
                        if (prevW != nextW) continue;
                        goto Backtrack;
                    }

                case OpCode.AssertNonWordBoundary:
                    {
                        bool uic = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool prevW = pos > 0 && UnicodeData.IsWordChar(Unsafe.Add(ref textRef, pos - 1), uic);
                        bool nextW = pos < textLen && UnicodeData.IsWordChar(Unsafe.Add(ref textRef, pos), uic);
                        if (prevW == nextW) continue;
                        goto Backtrack;
                    }

                case OpCode.SetCaptureRegister:
                    {
                        int regIdx = Unsafe.Add(ref codeRef, ip++);
                        int oldVal = capRegs[regIdx];
                        if (oldVal != pos)
                        {
                            if (btTop > 0)
                            {
                                EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 3);
                                btStack[btTop++] = regIdx;
                                btStack[btTop++] = oldVal;
                                btStack[btTop++] = BtUndoCapture;
                            }
                            capRegs[regIdx] = pos;
                        }
                        continue;
                    }

                case OpCode.ResetCaptureRange:
                    {
                        int startCap = Unsafe.Add(ref codeRef, ip++);
                        int endCap = Unsafe.Add(ref codeRef, ip++);
                        int rStart = startCap * 2;
                        int rEnd = endCap * 2 + 1;
                        if (btTop > 0)
                        {
                            EnsureBtCapacity(ref btStack, ref rentedBt, btTop + (rEnd - rStart + 1) * 3);
                            for (int r = rStart; r <= rEnd; r++)
                            {
                                int oldVal = capRegs[r];
                                if (oldVal != -1)
                                {
                                    btStack[btTop++] = r;
                                    btStack[btTop++] = oldVal;
                                    btStack[btTop++] = BtUndoCapture;
                                    capRegs[r] = -1;
                                }
                            }
                        }
                        else
                        {
                            for (int r = rStart; r <= rEnd; r++) capRegs[r] = -1;
                        }
                        continue;
                    }

                case OpCode.SetLoopReg:
                    {
                        int regIdx = Unsafe.Add(ref codeRef, ip++);
                        int val = Unsafe.Add(ref codeRef, ip++);
                        int oldVal = loopRegs[regIdx];
                        if (oldVal != val)
                        {
                            if (btTop > 0)
                            {
                                EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 3);
                                btStack[btTop++] = regIdx;
                                btStack[btTop++] = oldVal;
                                btStack[btTop++] = BtUndoLoopReg;
                            }
                            loopRegs[regIdx] = val;
                        }
                        continue;
                    }

                case OpCode.SetLoopRegToPos:
                    {
                        int regIdx = Unsafe.Add(ref codeRef, ip++);
                        int oldVal = loopRegs[regIdx];
                        if (oldVal != pos)
                        {
                            if (btTop > 0)
                            {
                                EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 3);
                                btStack[btTop++] = regIdx;
                                btStack[btTop++] = oldVal;
                                btStack[btTop++] = BtUndoLoopReg;
                            }
                            loopRegs[regIdx] = pos;
                        }
                        continue;
                    }

                case OpCode.IncLoopReg:
                    {
                        int regIdx = Unsafe.Add(ref codeRef, ip++);
                        int oldVal = loopRegs[regIdx];
                        if (btTop > 0)
                        {
                            EnsureBtCapacity(ref btStack, ref rentedBt, btTop + 3);
                            btStack[btTop++] = regIdx;
                            btStack[btTop++] = oldVal;
                            btStack[btTop++] = BtUndoLoopReg;
                        }
                        loopRegs[regIdx] = oldVal + 1;
                        continue;
                    }

                case OpCode.JumpIfLoopRegLt:
                    {
                        int regIdx = Unsafe.Add(ref codeRef, ip++);
                        int limit = Unsafe.Add(ref codeRef, ip++);
                        int targetIp = Unsafe.Add(ref codeRef, ip++);
                        if (loopRegs[regIdx] < limit) ip = targetIp;
                        continue;
                    }

                case OpCode.JumpIfLoopRegGe:
                    {
                        int regIdx = Unsafe.Add(ref codeRef, ip++);
                        int limit = Unsafe.Add(ref codeRef, ip++);
                        int targetIp = Unsafe.Add(ref codeRef, ip++);
                        if (loopRegs[regIdx] >= limit) ip = targetIp;
                        continue;
                    }

                case OpCode.FailIfPosEqualsLoopReg:
                    {
                        int regIdx = Unsafe.Add(ref codeRef, ip++);
                        if (pos == loopRegs[regIdx]) goto Backtrack;
                        continue;
                    }

                case OpCode.CheckEmptyLoop:
                    {
                        int iterReg = Unsafe.Add(ref codeRef, ip++);
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int emptyPosReg = Unsafe.Add(ref codeRef, ip++);
                        if (loopRegs[iterReg] >= min && pos == loopRegs[emptyPosReg]) goto Backtrack;
                        continue;
                    }

                case OpCode.MatchBackRef:
                    {
                        var br = backRefs[Unsafe.Add(ref codeRef, ip++)];
                        int dir = Unsafe.Add(ref codeRef, ip++);
                        int capStart = -1, capEnd = -1;
                        var indices = br.CaptureIndices;
                        for (int k = 0; k < indices.Length; k++)
                        {
                            int s = capRegs[indices[k] * 2];
                            int e = capRegs[indices[k] * 2 + 1];
                            if (s >= 0 && e >= 0)
                            {
                                capStart = s;
                                capEnd = e;
                                break;
                            }
                        }

                        // Per ECMA-262: unmatched capture matches empty string!
                        if (capStart < 0) continue;

                        int capLen = capEnd - capStart;
                        if (capLen == 0) continue;

                        int matchStart = dir > 0 ? pos : pos - capLen;
                        if (matchStart < 0 || matchStart + capLen > textLen) goto Backtrack;

                        if (MatchSlice(text, ref textRef, textLen, capStart, matchStart, capLen, br.IgnoreCase, br.UnicodeMode))
                        {
                            pos = dir > 0 ? pos + capLen : matchStart;
                            continue;
                        }
                        goto Backtrack;
                    }

                case OpCode.RunLookaround:
                    {
                        bool isPositive = Unsafe.Add(ref codeRef, ip++) != 0;
                        int capStart = Unsafe.Add(ref codeRef, ip++);
                        int capEnd = Unsafe.Add(ref codeRef, ip++);
                        int bodyStartIp = Unsafe.Add(ref codeRef, ip++);
                        int afterIp = Unsafe.Add(ref codeRef, ip++);

                        var subStatus = ExecuteLookaroundSubVm(
                            program, text, ref textRef, textLen, pos, bodyStartIp,
                            isPositive, capStart, capEnd,
                            capRegs, loopRegs.Length,
                            ref btStack, ref rentedBt, ref btTop,
                            ref budget, ref deadlineTicks,
                            out bool lookaroundSucceeded);

                        if (subStatus == MatchStatus.BacktrackLimitExceeded || subStatus == MatchStatus.TimedOut)
                        {
                            endPos = -1;
                            return subStatus;
                        }

                        if (lookaroundSucceeded)
                        {
                            ip = afterIp;
                            continue;
                        }
                        goto Backtrack;
                    }
            }

        Backtrack:
            if (deadlineTicks != 0 && --timeoutCounter <= 0)
            {
                timeoutCounter = 1024;
                if (CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                {
                    endPos = -1;
                    return MatchStatus.TimedOut;
                }
            }
            while (btTop > 0)
            {
                int kind = btStack[--btTop];
                switch (kind)
                {
                    case BtUndoCapture:
                        {
                            int oldVal = btStack[--btTop];
                            int regIdx = btStack[--btTop];
                            capRegs[regIdx] = oldVal;
                            break;
                        }
                    case BtUndoLoopReg:
                        {
                            int oldVal = btStack[--btTop];
                            int regIdx = btStack[--btTop];
                            loopRegs[regIdx] = oldVal;
                            break;
                        }
                    case BtJump:
                        {
                            if (--budget <= 0)
                            {
                                endPos = -1;
                                return MatchStatus.BacktrackLimitExceeded;
                            }
                            pos = btStack[--btTop];
                            ip = btStack[--btTop];
                            goto NextInstruction;
                        }
                    case BtGreedyCharClass:
                        {
                            if (--budget <= 0)
                            {
                                endPos = -1;
                                return MatchStatus.BacktrackLimitExceeded;
                            }
                            int tryPos = btStack[btTop - 1];
                            int minPos = btStack[btTop - 2];
                            int afterIp = btStack[btTop - 3];
                            if (tryPos > minPos)
                            {
                                // Keep frame on stack, decrement tryPos for next backtrack!
                                btStack[btTop - 1] = tryPos - 1;
                                btTop++; // keep kind tag intact
                            }
                            else
                            {
                                btTop -= 3; // Pop frame
                            }
                            pos = tryPos;
                            ip = afterIp;
                            goto NextInstruction;
                        }
                    case BtLazyCharClass:
                        {
                            if (--budget <= 0)
                            {
                                endPos = -1;
                                return MatchStatus.BacktrackLimitExceeded;
                            }
                            int tryPos = btStack[btTop - 1];
                            int maxPos = btStack[btTop - 2];
                            int afterIp = btStack[btTop - 3];
                            if (tryPos < maxPos)
                            {
                                btStack[btTop - 1] = tryPos + 1;
                                btTop++;
                            }
                            else
                            {
                                btTop -= 3;
                            }
                            pos = tryPos;
                            ip = afterIp;
                            goto NextInstruction;
                        }
                    case BtLazyUntilChar:
                        {
                            if (--budget <= 0)
                            {
                                endPos = -1;
                                return MatchStatus.BacktrackLimitExceeded;
                            }
                            int searchFrom = btStack[btTop - 1];
                            char stopCh = (char)btStack[btTop - 2];
                            int maxPos = btStack[btTop - 3];
                            int afterIp = btStack[btTop - 4];
                            int endExcl = maxPos + 1 < textLen ? maxPos + 1 : textLen;
                            int hit = IndexOfChar(text, endExcl, searchFrom, stopCh);
                            if (hit < 0)
                            {
                                btTop -= 4;
                                break;
                            }
                            if (hit < maxPos)
                            {
                                btStack[btTop - 1] = hit + 1;
                                btTop++;
                            }
                            else
                            {
                                btTop -= 4;
                            }
                            pos = hit;
                            ip = afterIp;
                            goto NextInstruction;
                        }
                    case BtGreedyUnicode:
                        {
                            if (--budget <= 0)
                            {
                                endPos = -1;
                                return MatchStatus.BacktrackLimitExceeded;
                            }
                            int tryPos = btStack[btTop - 1];
                            int minPos = btStack[btTop - 2];
                            int afterIp = btStack[btTop - 3];
                            if (tryPos > minPos)
                            {
                                btStack[btTop - 1] = StepBackUnicodeCodePoint(ref textRef, minPos, tryPos);
                                btTop++;
                            }
                            else
                            {
                                btTop -= 3;
                            }
                            pos = tryPos;
                            ip = afterIp;
                            goto NextInstruction;
                        }
                    case BtGreedyUntilChar:
                        {
                            if (--budget <= 0)
                            {
                                endPos = -1;
                                return MatchStatus.BacktrackLimitExceeded;
                            }
                            int maxIncl = btStack[btTop - 1];
                            char stopCh = (char)btStack[btTop - 2];
                            int minPos = btStack[btTop - 3];
                            int afterIp = btStack[btTop - 4];
                            int hit = LastIndexOfChar(text, minPos, maxIncl, stopCh);
                            if (hit < 0)
                            {
                                btTop -= 4;
                                break;
                            }
                            if (hit > minPos)
                            {
                                btStack[btTop - 1] = hit - 1;
                                btTop++;
                            }
                            else
                            {
                                btTop -= 4;
                            }
                            pos = hit;
                            ip = afterIp;
                            goto NextInstruction;
                        }
                }
            }

            endPos = -1;
            return MatchStatus.NoMatch;

        NextInstruction:;
        }
    }

    private static bool MatchSlice(ReadOnlySpan<char> text, ref char textRef, int textLen, int srcStart, int dstStart, int length, bool ignoreCase, bool unicodeMode)
    {
        if (!ignoreCase)
        {
            if (unicodeMode)
            {
                // Lone surrogate boundary check
                char first = Unsafe.Add(ref textRef, srcStart);
                char last = Unsafe.Add(ref textRef, srcStart + length - 1);
                if (char.IsLowSurrogate(first) && dstStart > 0 && char.IsHighSurrogate(Unsafe.Add(ref textRef, dstStart - 1)))
                    return false;
                if (char.IsHighSurrogate(last) && dstStart + length < textLen && char.IsLowSurrogate(Unsafe.Add(ref textRef, dstStart + length)))
                    return false;
            }
            var s1 = text.Slice(srcStart, length);
            var s2 = text.Slice(dstStart, length);
            return s1.SequenceEqual(s2);
        }

        if (!unicodeMode)
        {
            for (int i = 0; i < length; i++)
            {
                char a = Unsafe.Add(ref textRef, srcStart + i);
                char b = Unsafe.Add(ref textRef, dstStart + i);
                if (a != b && UnicodeData.CanonicalizeLegacy(a) != UnicodeData.CanonicalizeLegacy(b))
                    return false;
            }
            return true;
        }

        // Unicode mode case-insensitive backreference
        int si = srcStart, sEnd = srcStart + length;
        int di = dstStart, dEnd = dstStart + length;
        while (si < sEnd)
        {
            if (di >= dEnd) return false;
            int scp = Unsafe.Add(ref textRef, si++);
            if (char.IsHighSurrogate((char)scp) && si < sEnd && char.IsLowSurrogate(Unsafe.Add(ref textRef, si)))
                scp = 0x10000 + ((scp - 0xD800) << 10) + (Unsafe.Add(ref textRef, si++) - 0xDC00);

            int dcp = Unsafe.Add(ref textRef, di++);
            if (char.IsHighSurrogate((char)dcp) && di < textLen && char.IsLowSurrogate(Unsafe.Add(ref textRef, di)))
                dcp = 0x10000 + ((dcp - 0xD800) << 10) + (Unsafe.Add(ref textRef, di++) - 0xDC00);

            if (scp != dcp && UnicodeData.CanonicalizeUnicode(scp) != UnicodeData.CanonicalizeUnicode(dcp))
                return false;
        }
        return di == dEnd;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static MatchStatus ExecuteLookaroundSubVm(
        BytecodeProgram program,
        ReadOnlySpan<char> text,
        ref char textRef,
        int textLen,
        int pos,
        int bodyStartIp,
        bool isPositive,
        int capStart,
        int capEnd,
        Span<int> capRegs,
        int loopRegCount,
        ref Span<int> btStack,
        ref int[]? rentedBt,
        ref int btTop,
        ref int budget,
        ref long deadlineTicks,
        out bool lookaroundSucceeded)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        lookaroundSucceeded = false;

        int numCapRegs = capStart > 0 ? (capEnd - capStart + 1) * 2 : 0;
        Span<int> savedCaps = numCapRegs == 0 ? default : (numCapRegs <= 32 ? stackalloc int[numCapRegs] : new int[numCapRegs]);
        if (numCapRegs > 0)
            capRegs.Slice(capStart * 2, numCapRegs).CopyTo(savedCaps);

        Span<int> subLoopRegs = loopRegCount == 0 ? default : (loopRegCount <= 64 ? stackalloc int[loopRegCount] : new int[loopRegCount]);
        Span<int> subBtInitial = stackalloc int[16];
        int[]? subRentedBt = null;
        Span<int> subBt = subBtInitial;
        MatchStatus subStatus;
        try
        {
            subStatus = RunAtPosition(program, text, ref textRef, textLen, pos, bodyStartIp, capRegs, subLoopRegs, ref subBt, ref subRentedBt, ref budget, ref deadlineTicks, out _);
        }
        finally
        {
            if (subRentedBt is not null) ArrayPool<int>.Shared.Return(subRentedBt);
        }

        if (subStatus == MatchStatus.BacktrackLimitExceeded || subStatus == MatchStatus.TimedOut)
            return subStatus;

        bool bodyMatched = subStatus == MatchStatus.Matched;
        if (isPositive)
        {
            if (bodyMatched)
            {
                if (numCapRegs > 0 && btTop > 0)
                {
                    EnsureBtCapacity(ref btStack, ref rentedBt, btTop + numCapRegs * 3);
                    int baseReg = capStart * 2;
                    for (int i = 0; i < numCapRegs; i++)
                    {
                        if (capRegs[baseReg + i] != savedCaps[i])
                        {
                            btStack[btTop++] = baseReg + i;
                            btStack[btTop++] = savedCaps[i];
                            btStack[btTop++] = BtUndoCapture;
                        }
                    }
                }
                lookaroundSucceeded = true;
            }
            else if (numCapRegs > 0)
            {
                savedCaps.CopyTo(capRegs.Slice(capStart * 2, numCapRegs));
            }
        }
        else
        {
            if (numCapRegs > 0)
                savedCaps.CopyTo(capRegs.Slice(capStart * 2, numCapRegs));
            lookaroundSucceeded = !bodyMatched;
        }
        return MatchStatus.Matched;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int IndexOfChar(ReadOnlySpan<char> text, int endExclusive, int startPos, char ch)
    {
        if (startPos >= endExclusive) return -1;
        int rel = text.Slice(startPos, endExclusive - startPos).IndexOf(ch);
        return rel < 0 ? -1 : startPos + rel;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LastIndexOfChar(ReadOnlySpan<char> text, int minPos, int maxPosInclusive, char ch)
    {
        if (maxPosInclusive < minPos) return -1;
        int rel = text.Slice(minPos, maxPosInclusive - minPos + 1).LastIndexOf(ch);
        return rel < 0 ? -1 : minPos + rel;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StepBackUnicodeCodePoint(ref char textRef, int minPos, int curPos)
    {
        int next = curPos - 1;
        if (next > minPos && char.IsLowSurrogate(Unsafe.Add(ref textRef, next)) && char.IsHighSurrogate(Unsafe.Add(ref textRef, next - 1)))
            next--;
        return next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountUnicodeNegatedPrefix(
        SimdScanners.CompiledCharClass cc,
        ReadOnlySpan<char> text,
        ref char textRef,
        int pos,
        int minCps,
        int maxCps,
        out int minEndPos)
    {
        int avail = text.Length - pos;
        if (maxCps == int.MaxValue && minCps <= 1)
        {
            int run = cc.CountMatchingPrefix(text.Slice(pos, avail));
            if (minCps == 0)
            {
                minEndPos = pos;
                return run;
            }
            if (run == 0) { minEndPos = pos; return -1; }
            int firstStep = (run >= 2 && char.IsHighSurrogate(Unsafe.Add(ref textRef, pos)) && char.IsLowSurrogate(Unsafe.Add(ref textRef, pos + 1))) ? 2 : 1;
            minEndPos = pos + firstStep;
            return run;
        }

        int maxUnits = cc.CountMatchingPrefix(text.Slice(pos, Math.Min(avail, maxCps <= 1_000_000 ? maxCps * 2 : avail)));
        int limitPos = pos + maxUnits;
        int cur = pos;
        int cps = 0;
        minEndPos = pos;
        while (cur < limitPos && cps < maxCps)
        {
            char c = Unsafe.Add(ref textRef, cur);
            if (char.IsHighSurrogate(c) && cur + 1 < limitPos && char.IsLowSurrogate(Unsafe.Add(ref textRef, cur + 1)))
                cur += 2;
            else
                cur += 1;
            cps++;
            if (cps == minCps) minEndPos = cur;
        }
        if (cps < minCps) return -1;
        return cur - pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureBtCapacity(ref Span<int> stack, ref int[]? rented, int needed)
    {
        if (needed <= stack.Length) return;
        GrowBtStack(ref stack, ref rented, needed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GrowBtStack(ref Span<int> stack, ref int[]? rented, int needed)
    {
        int newSize = Math.Max(stack.Length * 2, needed);
        int[] next = ArrayPool<int>.Shared.Rent(newSize);
        stack.CopyTo(next);
        if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        rented = next;
        stack = next;
    }
}
