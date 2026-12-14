using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Regine.Analysis;
using Regine.Ast;
using Regine.Bytecode;
using Regine.Simd;
using Regine.Unicode;

namespace Regine.Compiler;

public unsafe delegate MatchStatus CompiledMatchDelegate(
    char* pText,
    int startIndex,
    bool sticky,
    int* pCaps,
    CompiledResources resources,
    int backtrackBudget,
    ref int[]? btArr,
    long deadlineTicks,
    int textLen);

/// <summary>
/// Immutable bundle pairing a compiled Tier-1 <see cref="CompiledMatchDelegate"/> with its <see cref="CompiledResources"/>
/// so <see cref="CompiledRegExpCore"/> can atomically swap or evict both in a single volatile reference operation.
/// </summary>
public sealed class CompiledIlArtifact
{
    public readonly CompiledMatchDelegate Delegate;
    public readonly CompiledResources Resources;

    public CompiledIlArtifact(CompiledMatchDelegate matchDelegate, CompiledResources resources)
    {
        Delegate = matchDelegate;
        Resources = resources;
    }
}

/// <summary>
/// Immutable auxiliary objects referenced by Tier-1 DynamicMethod IL code via direct readonly fields (Ldfld).
/// </summary>
public sealed class CompiledResources
{
    public readonly Prefilter Prefilter;
    public readonly string[] Literals;
    public readonly SimdScanners.AsciiIgnoreCaseLiteral[] AsciiIcLiterals;
    public readonly SimdScanners.CompiledCharClass[] CharClasses;
    public readonly byte[][] AsciiTables;
    public readonly BackRefInfo[] BackRefs;
    public readonly int CaptureCount;
    public readonly int MinMatchLength;
    public readonly bool UnicodeMode;
    public readonly bool NeedsBacktrack;

    public CompiledResources(
        Prefilter prefilter,
        string[] literals,
        SimdScanners.AsciiIgnoreCaseLiteral[] asciiIcLiterals,
        SimdScanners.CompiledCharClass[] charClasses,
        byte[][] asciiTables,
        BackRefInfo[] backRefs,
        int captureCount,
        int minMatchLength,
        bool unicodeMode,
        bool needsBacktrack)
    {
        Prefilter = prefilter;
        Literals = literals;
        AsciiIcLiterals = asciiIcLiterals;
        CharClasses = charClasses;
        AsciiTables = asciiTables;
        BackRefs = backRefs;
        CaptureCount = captureCount;
        MinMatchLength = minMatchLength;
        UnicodeMode = unicodeMode;
        NeedsBacktrack = needsBacktrack;
    }
}

public static unsafe class IlRuntimeHelpers
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetIntSpanItem(int* pCaps, int index) => pCaps[index];

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool IsTimedOut(ref long deadlineTicks) => CompiledRegExpCore.CheckDeadline(ref deadlineTicks);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetIntSpanItem(int* pCaps, int index, int value) => pCaps[index] = value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FillCaptureReset(int* pCaps, int count)
    {
        if (count > 2) new Span<int>(pCaps + 2, count - 2).Fill(-1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static char ReadChar(char* pText, int pos) => pText[pos];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ReadUInt32(char* pText, int pos) => Unsafe.ReadUnaligned<uint>(pText + pos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ReadUInt64(char* pText, int pos) => Unsafe.ReadUnaligned<ulong>(pText + pos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfChar(char* pText, int endExclusive, int startPos, char ch)
    {
        if (startPos >= endExclusive) return -1;
        int rel = new ReadOnlySpan<char>(pText + startPos, endExclusive - startPos).IndexOf(ch);
        return rel < 0 ? -1 : startPos + rel;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfString(char* pText, int textLen, int startPos, string lit)
    {
        if (startPos + lit.Length > textLen) return -1;
        int rel = SimdScanners.IndexOfLiteralFast(new ReadOnlySpan<char>(pText + startPos, textLen - startPos), lit);
        return rel < 0 ? -1 : startPos + rel;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LastIndexOfChar(char* pText, int minPos, int maxPosInclusive, char ch)
    {
        if (maxPosInclusive < minPos) return -1;
        int rel = new ReadOnlySpan<char>(pText + minPos, maxPosInclusive - minPos + 1).LastIndexOf(ch);
        return rel < 0 ? -1 : minPos + rel;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int StepBackUnicodeCodePoint(char* pText, int minPos, int curPos)
    {
        int next = curPos - 1;
        if (next > minPos && char.IsLowSurrogate(pText[next]) && char.IsHighSurrogate(pText[next - 1]))
            next--;
        return next;
    }

    /// <summary>
    /// Counts up to <paramref name="maxCps"/> Unicode code points matching a BMP-non-surrogate negated class
    /// (e.g. `.`, `[^/\s?#]`, `[^\s#]`, `[^u-z]`). Returns UTF-16 code units consumed, or -1 if fewer than <paramref name="minCps"/> matched;
    /// outputs <paramref name="minEndPos"/> = UTF-16 position after consuming exactly <paramref name="minCps"/> code points.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountUnicodeNegatedPrefix(
        SimdScanners.CompiledCharClass cc,
        char* pText,
        int textLen,
        int pos,
        int minCps,
        int maxCps,
        out int minEndPos)
    {
        int avail = textLen - pos;
        if (maxCps == int.MaxValue && minCps <= 1)
        {
            int run = avail <= 0 ? 0 : cc.CountMatchingPrefix(new ReadOnlySpan<char>(pText + pos, avail));
            if (minCps == 0)
            {
                minEndPos = pos;
                return run;
            }
            if (run == 0) { minEndPos = pos; return -1; }
            int firstStep = (run >= 2 && char.IsHighSurrogate(pText[pos]) && char.IsLowSurrogate(pText[pos + 1])) ? 2 : 1;
            minEndPos = pos + firstStep;
            return run;
        }

        // Bounded code-point count (e.g. `.{0,25}`, `.{10,25}`, `.{2,4}`, `[^u-z]{13}`)
        int sliceLen = Math.Min(avail, maxCps <= 1_000_000 ? maxCps * 2 : avail);
        int maxUnits = sliceLen <= 0 ? 0 : cc.CountMatchingPrefix(new ReadOnlySpan<char>(pText + pos, sliceLen));
        int limitPos = pos + maxUnits;
        int cur = pos;
        int cps = 0;
        minEndPos = pos;
        while (cur < limitPos && cps < maxCps)
        {
            char c = pText[cur];
            if (char.IsHighSurrogate(c) && cur + 1 < limitPos && char.IsLowSurrogate(pText[cur + 1]))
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
    public static bool EqualsLiteralAt(char* pText, int pos, string literal) =>
        literal.Length == 0 || SimdScanners.EqualsLiteralAt(ref *pText, pos, literal);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsAsciiIcAt(char* pText, int pos, SimdScanners.AsciiIgnoreCaseLiteral lit) =>
        lit.Length == 0 || SimdScanners.EqualsAsciiIgnoreCaseAt(ref *pText, pos, lit);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsGeneralLiteralAt(char* pText, int textLen, int pos, string lit, bool ic, bool uMode, bool hasLoneSurr)
    {
        int nLen = lit.Length;
        if (nLen == 0) return true;
        if (pos + nLen > textLen) return false;
        if (hasLoneSurr && uMode)
        {
            if (char.IsLowSurrogate(lit[0]) && pos > 0 && char.IsHighSurrogate(pText[pos - 1]))
                return false;
            if (char.IsHighSurrogate(lit[^1]) && pos + nLen < textLen && char.IsLowSurrogate(pText[pos + nLen]))
                return false;
        }
        return ic
            ? SimdScanners.EqualsUnicodeIgnoreCaseAt(ref *pText, textLen, pos, lit, uMode)
            : SimdScanners.EqualsLiteralAt(ref *pText, pos, lit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool MatchCharClassBmp(SimdScanners.CompiledCharClass cc, char c) => cc.MatchesBmp(c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int MatchCharClassUnicode(SimdScanners.CompiledCharClass cc, char* pText, int textLen, int pos)
    {
        if (pos >= textLen) return 0;
        char c = pText[pos];
        int cp = c;
        int step = 1;
        if (char.IsHighSurrogate(c) && pos + 1 < textLen)
        {
            char lo = pText[pos + 1];
            if (char.IsLowSurrogate(lo))
            {
                cp = 0x10000 + ((c - 0xD800) << 10) + (lo - 0xDC00);
                step = 2;
            }
        }
        else if (char.IsLowSurrogate(c) && pos > 0 && char.IsHighSurrogate(pText[pos - 1]))
        {
            return 0;
        }
        return cc.MatchesCodePoint(cp) ? step : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountCharClassPrefix(SimdScanners.CompiledCharClass cc, char* pText, int pos, int maxLen)
    {
        if (maxLen <= 0) return 0;
        return cc.CountMatchingPrefix(new ReadOnlySpan<char>(pText + pos, maxLen));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsLineTerminator(char c) => UnicodeData.IsLineTerminator(c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNotWhiteSpace(char c) => !UnicodeData.IsWhiteSpace(c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWordBoundary(char* pText, int textLen, int pos, bool unicodeIgnoreCase)
    {
        bool prevW = pos > 0 && UnicodeData.IsWordChar(pText[pos - 1], unicodeIgnoreCase);
        bool nextW = pos < textLen && UnicodeData.IsWordChar(pText[pos], unicodeIgnoreCase);
        return prevW != nextW;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FindNextCandidate(Prefilter prefilter, char* pText, int textLen, int pos, int minLen, out int failAdvanceTo)
    {
        var span = textLen == 0 ? ReadOnlySpan<char>.Empty : new ReadOnlySpan<char>(pText, textLen);
        return prefilter.FindNextCandidate(span, pos, minLen, out failAdvanceTo);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AdvanceUnicodePos(char* pText, int textLen, int pos)
    {
        if (pos < textLen && pos > 0
            && char.IsLowSurrogate(pText[pos])
            && char.IsHighSurrogate(pText[pos - 1]))
        {
            return pos + 1;
        }
        return pos;
    }

    public static int MatchBackRefForward(char* pText, int textLen, int pos, int* pCaps, BackRefInfo br)
    {
        int capStart = -1, capEnd = -1;
        var indices = br.CaptureIndices;
        for (int k = 0; k < indices.Length; k++)
        {
            int s = pCaps[indices[k] * 2];
            int e = pCaps[indices[k] * 2 + 1];
            if (s >= 0 && e >= 0) { capStart = s; capEnd = e; break; }
        }
        if (capStart < 0) return pos;
        int capLen = capEnd - capStart;
        if (capLen == 0) return pos;
        if (pos + capLen > textLen) return -1;

        if (!br.IgnoreCase)
        {
            if (br.UnicodeMode)
            {
                char first = pText[capStart];
                char last = pText[capStart + capLen - 1];
                if (char.IsLowSurrogate(first) && pos > 0 && char.IsHighSurrogate(pText[pos - 1]))
                    return -1;
                if (char.IsHighSurrogate(last) && pos + capLen < textLen && char.IsLowSurrogate(pText[pos + capLen]))
                    return -1;
            }
            var s1 = new ReadOnlySpan<char>(pText + capStart, capLen);
            var s2 = new ReadOnlySpan<char>(pText + pos, capLen);
            return s1.SequenceEqual(s2) ? pos + capLen : -1;
        }

        if (!br.UnicodeMode)
        {
            for (int i = 0; i < capLen; i++)
            {
                char a = pText[capStart + i];
                char b = pText[pos + i];
                if (a != b && UnicodeData.CanonicalizeLegacy(a) != UnicodeData.CanonicalizeLegacy(b))
                    return -1;
            }
            return pos + capLen;
        }

        int si = capStart, sEnd = capStart + capLen;
        int di = pos, dEnd = pos + capLen;
        while (si < sEnd)
        {
            if (di >= dEnd) return -1;
            int scp = pText[si++];
            if (char.IsHighSurrogate((char)scp) && si < sEnd && char.IsLowSurrogate(pText[si]))
                scp = 0x10000 + ((scp - 0xD800) << 10) + (pText[si++] - 0xDC00);
            int dcp = pText[di++];
            if (char.IsHighSurrogate((char)dcp) && di < textLen && char.IsLowSurrogate(pText[di]))
                dcp = 0x10000 + ((dcp - 0xD800) << 10) + (pText[di++] - 0xDC00);
            if (scp != dcp && UnicodeData.CanonicalizeUnicode(scp) != UnicodeData.CanonicalizeUnicode(dcp))
                return -1;
        }
        return di == dEnd ? pos + capLen : -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int[] GrowBtStack(ref int[]? btArr, int needed)
    {
        int curLen = btArr?.Length ?? 0;
        int newLen = Math.Max(needed, Math.Max(128, curLen * 2));
        if (btArr is null)
            btArr = new int[newLen];
        else
            Array.Resize(ref btArr, newLen);
        return btArr;
    }
}

/// <summary>
/// Tier-1 DynamicMethod IL JIT Compiler!
/// Uses raw pinned pointers (<c>char*</c>/<c>int*</c>) for zero-bounds-check x64 codegen that runs identically
/// on .NET 10, .NET 11, AND .NET Framework 4.8.1 (<c>netstandard2.0</c>)!
/// Optimizations:
/// - Direct readonly-field resource access (zero Callvirt, lazy local loading)
/// - Inlined hot prefilters (LeadingChar, LeadingLiteral, LookbehindLiteral, StartAnchor)
/// - Inlined 1/2/3/4/8-char unaligned literal &amp; ASCII case-insensitive bitmask checks
/// - Inlined fixed-literal &amp; single-char-class lookahead / lookbehind assertions
/// - Auto-atomic disjoint-alternation SIMD loops (e.g., JSON string `"([^"\\]|\\.)*"`!)
/// - Lazy-loop target-skip via AVX2 `IndexOf(stopChar)` (e.g., HTML `.*?&lt;/\1&gt;`!)
/// - Adaptive short-run (&lt;24 chars inline register loop) + long-run AVX2 SIMD loops
/// - 3-instruction possessive optional (`s?`) &amp; unrolled fixed-count loops (`\d{4}`)
/// - Zero-backtrack mode skips backtrack stack entirely for deterministic patterns!
/// </summary>
public sealed class IlCompiler
{
    private const int BtJump = 1;
    private const int BtUndoCapture = 2;
    private const int BtGreedyCharClass = 4;
    private const int BtLazyCharClass = 5;
    private const int BtLazyUntilChar = 6;
    private const int BtGreedyUnicode = 7;
    private const int BtGreedyUntilChar = 8;

    private static readonly MethodInfo s_growBtStack = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.GrowBtStack))!;
    private static readonly MethodInfo s_getIntSpanItem = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.GetIntSpanItem))!;
    private static readonly MethodInfo s_setIntSpanItem = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.SetIntSpanItem))!;
    private static readonly MethodInfo s_fillCaptureReset = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.FillCaptureReset))!;
    private static readonly MethodInfo s_readChar = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.ReadChar))!;
    private static readonly MethodInfo s_readUInt32 = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.ReadUInt32))!;
    private static readonly MethodInfo s_readUInt64 = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.ReadUInt64))!;
    private static readonly MethodInfo s_indexOfChar = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.IndexOfChar))!;
    private static readonly MethodInfo s_lastIndexOfChar = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.LastIndexOfChar))!;
    private static readonly MethodInfo s_stepBackUnicode = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.StepBackUnicodeCodePoint))!;
    private static readonly MethodInfo s_countUnicodeNegated = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.CountUnicodeNegatedPrefix))!;
    private static readonly MethodInfo s_indexOfString = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.IndexOfString))!;
    private static readonly MethodInfo s_equalsLiteralAt = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.EqualsLiteralAt))!;
    private static readonly MethodInfo s_equalsAsciiIcAt = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.EqualsAsciiIcAt))!;
    private static readonly MethodInfo s_equalsGeneralLit = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.EqualsGeneralLiteralAt))!;
    private static readonly MethodInfo s_matchCcBmp = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.MatchCharClassBmp))!;
    private static readonly MethodInfo s_matchCcUnicode = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.MatchCharClassUnicode))!;
    private static readonly MethodInfo s_countCcPrefix = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.CountCharClassPrefix))!;
    private static readonly MethodInfo s_isLineTerm = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.IsLineTerminator))!;
    private static readonly MethodInfo s_isNotWhiteSpace = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.IsNotWhiteSpace))!;
    private static readonly MethodInfo s_isWordBoundary = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.IsWordBoundary))!;
    private static readonly MethodInfo s_findNextCand = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.FindNextCandidate))!;
    private static readonly MethodInfo s_advanceUnicodePos = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.AdvanceUnicodePos))!;
    private static readonly MethodInfo s_matchBackRef = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.MatchBackRefForward))!;
    private static readonly MethodInfo s_isTimedOut = typeof(IlRuntimeHelpers).GetMethod(nameof(IlRuntimeHelpers.IsTimedOut))!;

    private static readonly FieldInfo s_resPrefilter = typeof(CompiledResources).GetField(nameof(CompiledResources.Prefilter))!;
    private static readonly FieldInfo s_resLiterals = typeof(CompiledResources).GetField(nameof(CompiledResources.Literals))!;
    private static readonly FieldInfo s_resAsciiIcLits = typeof(CompiledResources).GetField(nameof(CompiledResources.AsciiIcLiterals))!;
    private static readonly FieldInfo s_resCharClasses = typeof(CompiledResources).GetField(nameof(CompiledResources.CharClasses))!;
    private static readonly FieldInfo s_resAsciiTables = typeof(CompiledResources).GetField(nameof(CompiledResources.AsciiTables))!;
    private static readonly FieldInfo s_resBackRefs = typeof(CompiledResources).GetField(nameof(CompiledResources.BackRefs))!;

    private readonly ILGenerator _il;
    private readonly List<string> _literals = new(8);
    private readonly List<SimdScanners.AsciiIgnoreCaseLiteral> _asciiIcLits = new(4);
    private readonly List<SimdScanners.CompiledCharClass> _charClasses = new(8);
    private readonly List<byte[]> _asciiTables = new(4);
    private readonly List<BackRefInfo> _backRefs = new(2);
    private readonly List<Label> _btTargets = new(16);

    private LocalBuilder _locTextRef = null!;
    private LocalBuilder _locTextLen = null!;
    private LocalBuilder _locPos = null!;
    private LocalBuilder _locCand = null!;
    private LocalBuilder _locSearchPos = null!;
    private LocalBuilder _locFailAdvance = null!;
    private LocalBuilder _locChar = null!;
    private LocalBuilder _locMaskShift = null!;
    private LocalBuilder _locTmp = null!;
    private LocalBuilder _locTmp2 = null!;
    private LocalBuilder _locTmp3 = null!;
    private LocalBuilder _locTimeoutCounter = null!;

    private bool _needsBacktrack;
    private LocalBuilder? _locBtRef;
    private LocalBuilder? _locBtCap;
    private LocalBuilder? _locBtTop;
    private LocalBuilder? _locBudget;

    private Label _lblBacktrack;
    private Label _lblCandidateFailed;
    private Label _lblReturnMatched;
    private Label _lblReturnNoMatch;
    private Label _lblReturnBudgetExceeded;
    private Label _lblReturnTimedOut;

    private readonly bool _unicodeMode;
    private readonly int _captureCount;

    private IlCompiler(ILGenerator il, bool unicodeMode, int captureCount, bool needsBacktrack)
    {
        _il = il;
        _unicodeMode = unicodeMode;
        _captureCount = captureCount;
        _needsBacktrack = needsBacktrack;
    }

    public static CompiledIlArtifact? TryCompile(
        AnalyzedRegExp analyzed,
        int maxExpandedNodes = RegExpOptions.DefaultMaxIlExpandedNodes)
    {
        if (!Polyfill.IsDynamicCodeSupported || maxExpandedNodes <= 0)
            return null;

        int remainingNodes = maxExpandedNodes;
        if (!IsSupportedByIl(analyzed.OptimizedRoot, nextNode: null, ref remainingNodes, out bool needsBacktrack))
            return null;

#pragma warning disable IL3050 // Guarded by Polyfill.IsDynamicCodeSupported above
        var dm = new DynamicMethod(
            name: "Regine_Tier1_Match",
            returnType: typeof(MatchStatus),
            parameterTypes:
            [
                typeof(char*),                // arg 0: pText
                typeof(int),                  // arg 1: startIndex
                typeof(bool),                 // arg 2: sticky
                typeof(int*),                 // arg 3: pCaps
                typeof(CompiledResources),    // arg 4: resources
                typeof(int),                  // arg 5: backtrackBudget
                typeof(int[]).MakeByRefType(),// arg 6: ref btArr
                typeof(long),                 // arg 7: deadlineTicks (0 = no timeout)
                typeof(int),                  // arg 8: textLen
            ],
            m: typeof(IlCompiler).Module,
            skipVisibility: true);
#pragma warning restore IL3050

        var compiler = new IlCompiler(dm.GetILGenerator(), analyzed.Parsed.Flags.IsUnicodeMode(), analyzed.Parsed.CaptureCount, needsBacktrack);
        compiler.EmitMethod(analyzed);

        var del = (CompiledMatchDelegate)dm.CreateDelegate(typeof(CompiledMatchDelegate));
        var res = new CompiledResources(
            analyzed.Prefilter,
            compiler._literals.ToArray(),
            compiler._asciiIcLits.ToArray(),
            compiler._charClasses.ToArray(),
            compiler._asciiTables.ToArray(),
            compiler._backRefs.ToArray(),
            analyzed.Parsed.CaptureCount,
            analyzed.MinLength,
            analyzed.Parsed.Flags.IsUnicodeMode(),
            needsBacktrack);
        return new CompiledIlArtifact(del, res);
    }

    // Detects atomic disjoint-alternation loop like `([^"\\]|\\.)*` followed by `"`!
    private static bool TryMatchDisjointAltLoop(
        QuantifierNode q,
        RegExpNode? nextNode,
        out CharClassNode? cc0,
        out CharClassNode? branch1First,
        out CharClassNode? branch1Second,
        out int captureIndex)
    {
        cc0 = null;
        branch1First = null;
        branch1Second = null;
        captureIndex = 0;

        if (q.QuantifierType == QuantifierType.NonGreedy || q.Max != int.MaxValue || q.Min > 1)
            return false;

        RegExpNode body = q.Body;
        if (body is CaptureNode cap)
        {
            captureIndex = cap.Index;
            body = cap.Body;
        }
        else if (q.CaptureStart > 0)
        {
            return false;
        }

        if (body is not AlternativeNode alt || alt.Branches.Length != 2)
            return false;

        cc0 = ExtractFastCharClass(alt.Branches[0]);
        if (cc0 is null || cc0.UnicodeMode || cc0.IsEmpty) return false;

        // branch1 must be a 2-item sequence of fast BMP single-char matchers (like `\\` + `.`)
        if (alt.Branches[1] is not SequenceNode b1Seq || b1Seq.Items.Length != 2)
            return false;

        branch1First = ExtractFastCharClass(b1Seq.Items[0]);
        branch1Second = ExtractFastCharClass(b1Seq.Items[1]);
        if (branch1First is null || branch1Second is null || branch1First.UnicodeMode || branch1Second.UnicodeMode)
            return false;

        // Must be mutually disjoint on first char!
        if (!CodePointRangeOps.AreDisjoint(cc0.Ranges, branch1First.Ranges))
            return false;

        // Next node (e.g. closing `"`) must exist and start with a char disjoint from BOTH cc0 and branch1First!
        // (Or if nextNode is null at end of pattern, also disjoint because greedy takes max!)
        if (nextNode is not null)
        {
            var nextFirst = ExtractFastLeadingCharSet(nextNode);
            if (nextFirst is null) return false;
            if (!CodePointRangeOps.AreDisjoint(cc0.Ranges, nextFirst)) return false;
            if (!CodePointRangeOps.AreDisjoint(branch1First.Ranges, nextFirst)) return false;
        }

        return true;
    }

    private static CodePointRange[]? ExtractFastLeadingCharSet(RegExpNode node)
    {
        while (node is CaptureNode c) node = c.Body;
        if (node is SequenceNode s && s.Items.Length > 0) node = s.Items[0];
        if (node is AtomNode a && a.Text.Length > 0 && !a.UnicodeMode && !a.HasLoneSurrogate)
        {
            int ch = a.Text[0];
            CodePointRange[] r = [new(ch, ch)];
            if (a.IgnoreCase) r = UnicodeData.ExpandCaseFold(r, false);
            return r;
        }
        if (node is CharClassNode cc && !cc.UnicodeMode) return cc.Ranges;
        return null;
    }

    private static bool IsInlineLookaroundSupported(LookaroundNode la)
    {
        if (la.CaptureStart > 0) return false;
        if (la.Body is AtomNode a && a.Text.Length > 0 && !a.HasLoneSurrogate)
        {
            return !a.IgnoreCase || SimdScanners.CanUseAsciiIgnoreCase(a.Text, a.UnicodeMode);
        }
        if (la.Body is CharClassNode cc && cc.GetCompiled().CanStepBmpFast)
        {
            return true;
        }
        return false;
    }

    private static bool IsSupportedByIl(
        RegExpNode node,
        RegExpNode? nextNode,
        ref int remainingNodes,
        out bool needsBacktrack)
    {
        needsBacktrack = false;
        if (--remainingNodes < 0)
            return false;

        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
            case RegExpNodeKind.Atom:
            case RegExpNodeKind.CharClass:
            case RegExpNodeKind.Assertion:
            case RegExpNodeKind.BackReference:
                return true;

            case RegExpNodeKind.Lookaround:
                return IsInlineLookaroundSupported((LookaroundNode)node);

            case RegExpNodeKind.Capture:
                return IsSupportedByIl(((CaptureNode)node).Body, nextNode, ref remainingNodes, out needsBacktrack);

            case RegExpNodeKind.Sequence:
                {
                    var seq = (SequenceNode)node;
                    for (int i = 0; i < seq.Items.Length; i++)
                    {
                        RegExpNode? next = i + 1 < seq.Items.Length ? seq.Items[i + 1] : nextNode;
                        if (!IsSupportedByIl(seq.Items[i], next, ref remainingNodes, out bool subBt)) return false;
                        if (subBt) needsBacktrack = true;
                    }
                    return true;
                }

            case RegExpNodeKind.Alternative:
                {
                    var alt = (AlternativeNode)node;
                    if (alt.Branches.Length > 1) needsBacktrack = true;
                    for (int i = 0; i < alt.Branches.Length; i++)
                    {
                        if (!IsSupportedByIl(alt.Branches[i], nextNode, ref remainingNodes, out bool subBt)) return false;
                        if (subBt) needsBacktrack = true;
                    }
                    return true;
                }

            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    if (q.CaptureStart == 0 && ExtractFastCharClass(q.Body) is not null)
                    {
                        if (q.Min == q.Max && q.Min <= 8)
                        {
                            remainingNodes -= q.Min;
                            if (remainingNodes < 0) return false;
                        }
                        if (q.QuantifierType != QuantifierType.Possessive && q.Min != q.Max)
                            needsBacktrack = true;
                        return true;
                    }
                    // Unicode negated-BMP-non-surrogate fast quantifier (`.`, `[^/\s?#]`, `[^\s#]`, `[^u-z]` in /u mode!)
                    if (q.CaptureStart == 0 && ExtractUnicodeNegatedFastClass(q.Body) is not null
                        && q.QuantifierType != QuantifierType.NonGreedy
                        && (q.Max == int.MaxValue ? q.Min <= 1 : q.Max <= 1024))
                    {
                        if (q.QuantifierType != QuantifierType.Possessive && q.Min != q.Max)
                            needsBacktrack = true;
                        return true;
                    }
                    // Auto-atomic disjoint alternation loop (e.g. JSON string `([^"\\]|\\.)*`!)
                    if (TryMatchDisjointAltLoop(q, nextNode, out _, out _, out _, out _))
                    {
                        return true; // Zero backtracking needed!
                    }
                    if (q.Min == 0 && q.Max == 1 && !q.Body.CanMatchEmpty)
                    {
                        needsBacktrack = true;
                        return IsSupportedByIl(q.Body, nextNode, ref remainingNodes, out _);
                    }
                    if (q.Min == q.Max && q.Min <= 8)
                    {
                        if (q.Min == 0) return true;
                        int beforeBody = remainingNodes;
                        if (!IsSupportedByIl(q.Body, nextNode, ref remainingNodes, out needsBacktrack))
                            return false;
                        int bodyCost = beforeBody - remainingNodes;
                        if (q.Min > 1)
                        {
                            long extraCost = (long)bodyCost * (q.Min - 1);
                            if (extraCost > remainingNodes)
                                return false;
                            remainingNodes -= (int)extraCost;
                        }
                        return true;
                    }
                    // Deterministic-body non-empty greedy/possessive quantifier (e.g. `(?:\s*\[)+`, `(?:[a-z0-9-]+\.)+`)
                    if (q.CaptureStart == 0 && !q.Body.CanMatchEmpty
                        && q.QuantifierType != QuantifierType.NonGreedy
                        && IsPureDeterministic(q.Body))
                    {
                        if (!IsSupportedByIl(q.Body, nextNode, ref remainingNodes, out _))
                            return false;
                        if (q.QuantifierType != QuantifierType.Possessive && q.Min != q.Max)
                            needsBacktrack = true;
                        return true;
                    }
                    return false;
                }

            default:
                return false;
        }
    }

    private void EmitMethod(AnalyzedRegExp analyzed)
    {
        int minLen = analyzed.MinLength;
        int capRegsLen = (_captureCount + 1) * 2;

        _locTextRef = _il.DeclareLocal(typeof(char*));
        _locTextLen = _il.DeclareLocal(typeof(int));
        _locPos = _il.DeclareLocal(typeof(int));
        _locCand = _il.DeclareLocal(typeof(int));
        _locSearchPos = _il.DeclareLocal(typeof(int));
        _locFailAdvance = _il.DeclareLocal(typeof(int));
        _locChar = _il.DeclareLocal(typeof(char));
        _locMaskShift = _il.DeclareLocal(typeof(int));
        _locTmp = _il.DeclareLocal(typeof(int));
        _locTmp2 = _il.DeclareLocal(typeof(int));
        _locTmp3 = _il.DeclareLocal(typeof(int));
        _locTimeoutCounter = _il.DeclareLocal(typeof(int));

        if (_needsBacktrack)
        {
            _locBtRef = _il.DeclareLocal(typeof(int[]));
            _locBtCap = _il.DeclareLocal(typeof(int));
            _locBtTop = _il.DeclareLocal(typeof(int));
            _locBudget = _il.DeclareLocal(typeof(int));
        }

        _lblBacktrack = _il.DefineLabel();
        _lblCandidateFailed = _il.DefineLabel();
        _lblReturnMatched = _il.DefineLabel();
        _lblReturnNoMatch = _il.DefineLabel();
        _lblReturnBudgetExceeded = _il.DefineLabel();
        _lblReturnTimedOut = _il.DefineLabel();

        // textLen = arg 8
        _il.Emit(OpCodes.Ldarg_S, (byte)8);
        _il.Emit(OpCodes.Stloc, _locTextLen);

        // if ((uint)startIndex > (uint)textLen) return NoMatch
        _il.Emit(OpCodes.Ldarg_1);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Bgt_Un, _lblReturnNoMatch);

        if (minLen > 0)
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldc_I4, minLen);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Bgt, _lblReturnNoMatch);
        }

        // textRef = pText (arg 0)
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Stloc, _locTextRef);

        if (_needsBacktrack)
        {
            Label lblBudgetOk = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarg_S, (byte)5);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Bgt, lblBudgetOk);
            _il.Emit(OpCodes.Pop);
            _il.Emit(OpCodes.Ldc_I4, int.MaxValue);
            _il.MarkLabel(lblBudgetOk);
            _il.Emit(OpCodes.Stloc, _locBudget!);

            // Load caller's reusable backtrack array (arg 6: ref int[]?), lazily allocating once per thread.
            _il.Emit(OpCodes.Ldarg_S, (byte)6);
            _il.Emit(OpCodes.Ldind_Ref);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, _locBtRef!);
            Label lblHasBt = _il.DefineLabel();
            _il.Emit(OpCodes.Brtrue, lblHasBt);
            _il.Emit(OpCodes.Ldarg_S, (byte)6);
            _il.Emit(OpCodes.Ldc_I4, 128);
            _il.Emit(OpCodes.Call, s_growBtStack);
            _il.Emit(OpCodes.Stloc, _locBtRef!);
            _il.MarkLabel(lblHasBt);
            _il.Emit(OpCodes.Ldloc, _locBtRef!);
            _il.Emit(OpCodes.Ldlen);
            _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Stloc, _locBtCap!);
        }

        _il.Emit(OpCodes.Ldarg_1);
        _il.Emit(OpCodes.Stloc, _locSearchPos);

        // Initialize periodic timeout counter (only checked when arg 7 deadlineTicks != 0)
        _il.Emit(OpCodes.Ldc_I4, 256);
        _il.Emit(OpCodes.Stloc, _locTimeoutCounter);

        // ---- Outer candidate scan loop ----
        Label lblLoopTop = _il.DefineLabel();
        Label lblTryMatch = _il.DefineLabel();

        _il.MarkLabel(lblLoopTop);

        Label lblNotSticky = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg_2);
        _il.Emit(OpCodes.Brfalse, lblNotSticky);
        _il.Emit(OpCodes.Ldloc, _locSearchPos);
        _il.Emit(OpCodes.Stloc, _locCand);
        _il.Emit(OpCodes.Br, lblTryMatch);

        _il.MarkLabel(lblNotSticky);

        _il.Emit(OpCodes.Ldloc, _locSearchPos);
        if (minLen > 0)
        {
            _il.Emit(OpCodes.Ldc_I4, minLen);
            _il.Emit(OpCodes.Add);
        }
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Bgt, _lblReturnNoMatch);

        // Inline hot prefilters directly in IL (zero FindNextCandidate dispatch overhead!)
        EmitPrefilterCandidateSearch(analyzed.Prefilter, minLen);

        // ---- Attempt match at cand ----
        _il.MarkLabel(lblTryMatch);
        _il.Emit(OpCodes.Ldloc, _locCand);
        _il.Emit(OpCodes.Stloc, _locPos);

        if (_needsBacktrack)
        {
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, _locBtTop!);
        }

        if (_captureCount > 0)
        {
            _il.Emit(OpCodes.Ldarg_3);
            _il.Emit(OpCodes.Ldc_I4, capRegsLen);
            _il.Emit(OpCodes.Call, s_fillCaptureReset);
        }

        EmitNode(analyzed.OptimizedRoot, nextNode: null);

        // Matched!
        _il.MarkLabel(_lblReturnMatched);
        _il.Emit(OpCodes.Ldarg_3);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ldloc, _locCand);
        _il.Emit(OpCodes.Call, s_setIntSpanItem);

        _il.Emit(OpCodes.Ldarg_3);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Call, s_setIntSpanItem);

        _il.Emit(OpCodes.Ldc_I4, (int)MatchStatus.Matched);
        _il.Emit(OpCodes.Ret);

        // ---- Backtrack dispatcher ----
        _il.MarkLabel(_lblBacktrack);
        if (_needsBacktrack && _btTargets.Count > 0)
        {
            EmitBacktrackDispatcher();
        }

        // ---- Candidate failed -> advance searchPos ----
        _il.MarkLabel(_lblCandidateFailed);
        _il.Emit(OpCodes.Ldarg_2);
        _il.Emit(OpCodes.Brtrue, _lblReturnNoMatch);

        // Periodic timeout check when deadlineTicks (arg 7) != 0 (zero cost when deadlineTicks == 0!)
        Label lblSkipCandTimeout = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg_S, (byte)7);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Conv_I8);
        _il.Emit(OpCodes.Beq, lblSkipCandTimeout);
        _il.Emit(OpCodes.Ldloc, _locTimeoutCounter);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, _locTimeoutCounter);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Bgt, lblSkipCandTimeout);
        _il.Emit(OpCodes.Ldc_I4, 256);
        _il.Emit(OpCodes.Stloc, _locTimeoutCounter);
        _il.Emit(OpCodes.Ldarga_S, (byte)7);
        _il.Emit(OpCodes.Call, s_isTimedOut);
        _il.Emit(OpCodes.Brtrue, _lblReturnTimedOut);
        _il.MarkLabel(lblSkipCandTimeout);

        Label lblUseFailAdv = _il.DefineLabel();
        Label lblAfterAdv = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locFailAdvance);
        _il.Emit(OpCodes.Ldloc, _locCand);
        _il.Emit(OpCodes.Bgt, lblUseFailAdv);
        _il.Emit(OpCodes.Ldloc, _locCand);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locSearchPos);
        _il.Emit(OpCodes.Br, lblAfterAdv);
        _il.MarkLabel(lblUseFailAdv);
        _il.Emit(OpCodes.Ldloc, _locFailAdvance);
        _il.Emit(OpCodes.Stloc, _locSearchPos);
        _il.MarkLabel(lblAfterAdv);

        if (_unicodeMode)
        {
            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Ldloc, _locSearchPos);
            _il.Emit(OpCodes.Call, s_advanceUnicodePos);
            _il.Emit(OpCodes.Stloc, _locSearchPos);
        }

        _il.Emit(OpCodes.Br, lblLoopTop);

        _il.MarkLabel(_lblReturnNoMatch);
        _il.Emit(OpCodes.Ldc_I4, (int)MatchStatus.NoMatch);
        _il.Emit(OpCodes.Ret);

        _il.MarkLabel(_lblReturnBudgetExceeded);
        _il.Emit(OpCodes.Ldc_I4, (int)MatchStatus.BacktrackLimitExceeded);
        _il.Emit(OpCodes.Ret);

        _il.MarkLabel(_lblReturnTimedOut);
        _il.Emit(OpCodes.Ldc_I4, (int)MatchStatus.TimedOut);
        _il.Emit(OpCodes.Ret);
    }

    private void EmitPrefilterCandidateSearch(Prefilter prefilter, int minLen)
    {
        if (prefilter.Kind == PrefilterKind.None)
        {
            _il.Emit(OpCodes.Ldloc, _locSearchPos);
            _il.Emit(OpCodes.Stloc, _locCand);
            _il.Emit(OpCodes.Ldloc, _locSearchPos);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locFailAdvance);
            return;
        }

        if (prefilter.Kind == PrefilterKind.StartAnchor)
        {
            _il.Emit(OpCodes.Ldloc, _locSearchPos);
            _il.Emit(OpCodes.Brtrue, _lblReturnNoMatch);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, _locCand);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locFailAdvance);
            return;
        }

        // Inline 1-char LeadingLiteral (e.g. '"' for JsonString, '<' for HtmlTag)
        if (prefilter.Kind == PrefilterKind.LeadingLiteral && prefilter.Literal is { Length: 1 } l1)
        {
            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Ldloc, _locSearchPos);
            _il.Emit(OpCodes.Ldc_I4, (int)l1[0]);
            _il.Emit(OpCodes.Call, s_indexOfChar);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, _locCand);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Blt, _lblReturnNoMatch);

            if (minLen > 1)
            {
                _il.Emit(OpCodes.Ldloc, _locCand);
                _il.Emit(OpCodes.Ldc_I4, minLen);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bgt, _lblReturnNoMatch);
            }
            _il.Emit(OpCodes.Ldloc, _locCand);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locFailAdvance);
            return;
        }

        // Inline multi-char LeadingLiteral (e.g. "http" for Url!)
        if (prefilter.Kind == PrefilterKind.LeadingLiteral && prefilter.Literal is { Length: > 1 } lMulti)
        {
            int litIdx = _literals.Count;
            _literals.Add(lMulti);
            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Ldloc, _locSearchPos);
            _il.Emit(OpCodes.Ldarg_S, (byte)4);
            _il.Emit(OpCodes.Ldfld, s_resLiterals);
            _il.Emit(OpCodes.Ldc_I4, litIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Call, s_indexOfString);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, _locCand);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Blt, _lblReturnNoMatch);

            if (minLen > lMulti.Length)
            {
                _il.Emit(OpCodes.Ldloc, _locCand);
                _il.Emit(OpCodes.Ldc_I4, minLen);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bgt, _lblReturnNoMatch);
            }
            _il.Emit(OpCodes.Ldloc, _locCand);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locFailAdvance);
            return;
        }

        // Inline 1-char LookbehindLiteral (e.g. `(?<=\$)` -> AVX2 IndexOf('$') + 1!)
        if (prefilter.Kind == PrefilterKind.LookbehindLiteral && prefilter.IgnoreCaseLiteral is null && prefilter.Literal is { Length: 1 } lb1)
        {
            // searchFrom = searchPos > 0 ? searchPos - 1 : 0
            Label lblZero = _il.DefineLabel();
            Label lblSearch = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _locSearchPos);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Bge, lblSearch);
            _il.Emit(OpCodes.Pop);
            _il.MarkLabel(lblZero);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.MarkLabel(lblSearch);
            _il.Emit(OpCodes.Stloc, _locTmp);

            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Ldloc, _locTmp);
            _il.Emit(OpCodes.Ldc_I4, (int)lb1[0]);
            _il.Emit(OpCodes.Call, s_indexOfChar);
            _il.Emit(OpCodes.Stloc, _locTmp);
            _il.Emit(OpCodes.Ldloc, _locTmp);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Blt, _lblReturnNoMatch);

            _il.Emit(OpCodes.Ldloc, _locTmp);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locCand);

            _il.Emit(OpCodes.Ldloc, _locCand);
            if (minLen > 0) { _il.Emit(OpCodes.Ldc_I4, minLen); _il.Emit(OpCodes.Add); }
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Bgt, _lblReturnNoMatch);

            _il.Emit(OpCodes.Ldloc, _locCand);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locFailAdvance);
            return;
        }

        // Inline 1-char InnerLiteralWithPrefixClass (e.g. Email '@', IsoDate '-', IPv4 '.')!
        if (prefilter.Kind == PrefilterKind.InnerLiteralWithPrefixClass
            && prefilter.IgnoreCaseLiteral is null
            && prefilter.PrefixLoopClass2 is null
            && !prefilter.RequireTrailingAsciiNonWord
            && prefilter.Literal is { Length: 1 } inner1
            && prefilter.PrefixLoopCharClassNode is { } prefixCc)
        {
            int pMin = prefilter.PrefixLoopMin;
            int pMax = prefilter.PrefixLoopMax;
            char litCh = inner1[0];
            bool skipPast = prefilter.SkipPastInnerLiteralOnFail;

            // _locTmp2 = litSearchStart = searchPos + pMin
            _il.Emit(OpCodes.Ldloc, _locSearchPos);
            if (pMin > 0) { _il.Emit(OpCodes.Ldc_I4, pMin); _il.Emit(OpCodes.Add); }
            _il.Emit(OpCodes.Stloc, _locTmp2);

            Label lblInnerLoop = _il.DefineLabel();
            Label lblBackWalk = _il.DefineLabel();
            Label lblBackWalkDone = _il.DefineLabel();
            Label lblFoundCand = _il.DefineLabel();

            _il.MarkLabel(lblInnerLoop);
            // if (litSearchStart >= textLen) return NoMatch
            _il.Emit(OpCodes.Ldloc, _locTmp2);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Bge, _lblReturnNoMatch);

            // litPos (_locTmp3) = IndexOfChar(textRef, textLen, litSearchStart, litCh)
            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Ldloc, _locTmp2);
            _il.Emit(OpCodes.Ldc_I4, (int)litCh);
            _il.Emit(OpCodes.Call, s_indexOfChar);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, _locTmp3); // litPos
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Blt, _lblReturnNoMatch);

            // minPossibleStart (_locTmp2) = pMax == MaxValue ? searchPos : Math.Max(searchPos, litPos - pMax)
            if (pMax == int.MaxValue)
            {
                _il.Emit(OpCodes.Ldloc, _locSearchPos);
                _il.Emit(OpCodes.Stloc, _locTmp2);
            }
            else
            {
                Label lblUseSearchPos = _il.DefineLabel();
                Label lblMinReady = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _locTmp3);
                _il.Emit(OpCodes.Ldc_I4, pMax);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldloc, _locSearchPos);
                _il.Emit(OpCodes.Bge, lblMinReady);
                _il.Emit(OpCodes.Pop);
                _il.MarkLabel(lblUseSearchPos);
                _il.Emit(OpCodes.Ldloc, _locSearchPos);
                _il.MarkLabel(lblMinReady);
                _il.Emit(OpCodes.Stloc, _locTmp2);
            }

            // cur (_locCand) = litPos; while (cur > minPossibleStart && matches(text[cur - 1])) cur--;
            _il.Emit(OpCodes.Ldloc, _locTmp3);
            _il.Emit(OpCodes.Stloc, _locCand);

            _il.MarkLabel(lblBackWalk);
            _il.Emit(OpCodes.Ldloc, _locCand);
            _il.Emit(OpCodes.Ldloc, _locTmp2);
            _il.Emit(OpCodes.Ble, lblBackWalkDone);

            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locCand);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Call, s_readChar);
            _il.Emit(OpCodes.Stloc, _locChar);
            EmitInlineCharTest(prefixCc, _locChar, lblBackWalkDone);

            _il.Emit(OpCodes.Ldloc, _locCand);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Stloc, _locCand);
            _il.Emit(OpCodes.Br, lblBackWalk);

            _il.MarkLabel(lblBackWalkDone);
            // if (litPos - cur >= pMin) goto FoundCand
            _il.Emit(OpCodes.Ldloc, _locTmp3);
            _il.Emit(OpCodes.Ldloc, _locCand);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldc_I4, pMin);
            _il.Emit(OpCodes.Bge, lblFoundCand);

            // litSearchStart = litPos + 1; continue;
            _il.Emit(OpCodes.Ldloc, _locTmp3);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locTmp2);
            _il.Emit(OpCodes.Br, lblInnerLoop);

            _il.MarkLabel(lblFoundCand);
            // if (cand + minLen > textLen) return NoMatch
            if (minLen > 0)
            {
                _il.Emit(OpCodes.Ldloc, _locCand);
                _il.Emit(OpCodes.Ldc_I4, minLen);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bgt, _lblReturnNoMatch);
            }
            // failAdvance = skipPast ? litPos + 1 : cand + 1
            _il.Emit(OpCodes.Ldloc, skipPast ? _locTmp3 : _locCand);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locFailAdvance);
            return;
        }

        // General prefilter call via direct Ldfld
        _il.Emit(OpCodes.Ldarg_S, (byte)4);
        _il.Emit(OpCodes.Ldfld, s_resPrefilter);
        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Ldloc, _locSearchPos);
        _il.Emit(OpCodes.Ldc_I4, minLen);
        _il.Emit(OpCodes.Ldloca, _locFailAdvance);
        _il.Emit(OpCodes.Call, s_findNextCand);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, _locCand);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Blt, _lblReturnNoMatch);
    }

    private void EmitBacktrackDispatcher()
    {
        Label lblLoop = _il.DefineLabel();
        Label lblUndoCap = _il.DefineLabel();
        Label lblJump = _il.DefineLabel();
        Label lblGreedy = _il.DefineLabel();
        Label lblLazy = _il.DefineLabel();
        Label lblLazyUntil = _il.DefineLabel();
        Label lblGreedyUnicode = _il.DefineLabel();
        Label lblGreedyUntil = _il.DefineLabel();

        _il.MarkLabel(lblLoop);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ble, _lblCandidateFailed);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp); // kind

        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Ldc_I4, BtUndoCapture);
        _il.Emit(OpCodes.Beq, lblUndoCap);

        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Ldc_I4, BtJump);
        _il.Emit(OpCodes.Beq, lblJump);

        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Ldc_I4, BtGreedyCharClass);
        _il.Emit(OpCodes.Beq, lblGreedy);

        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Ldc_I4, BtLazyCharClass);
        _il.Emit(OpCodes.Beq, lblLazy);

        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Ldc_I4, BtLazyUntilChar);
        _il.Emit(OpCodes.Beq, lblLazyUntil);

        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Ldc_I4, BtGreedyUnicode);
        _il.Emit(OpCodes.Beq, lblGreedyUnicode);

        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Ldc_I4, BtGreedyUntilChar);
        _il.Emit(OpCodes.Beq, lblGreedyUntil);

        _il.Emit(OpCodes.Br, lblLoop);

        // ---- BtUndoCapture ----
        _il.MarkLabel(lblUndoCap);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);

        _il.Emit(OpCodes.Ldarg_3);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Call, s_setIntSpanItem);
        _il.Emit(OpCodes.Br, lblLoop);

        // ---- BtJump ----
        _il.MarkLabel(lblJump);
        EmitDecrementBudget();
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locPos);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Switch, _btTargets.ToArray());
        _il.Emit(OpCodes.Br, _lblCandidateFailed);

        // ---- BtGreedyCharClass ----
        _il.MarkLabel(lblGreedy);
        EmitDecrementBudget();
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locPos);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp);

        Label lblGreedyPop = _il.DefineLabel();
        Label lblGreedySwitch = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Ble, lblGreedyPop);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
        _il.Emit(OpCodes.Br, lblGreedySwitch);

        _il.MarkLabel(lblGreedyPop);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);

        _il.MarkLabel(lblGreedySwitch);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Switch, _btTargets.ToArray());
        _il.Emit(OpCodes.Br, _lblCandidateFailed);

        // ---- BtLazyCharClass ----
        _il.MarkLabel(lblLazy);
        EmitDecrementBudget();
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locPos);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp);

        Label lblLazyPop = _il.DefineLabel();
        Label lblLazySwitch = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Bge, lblLazyPop);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
        _il.Emit(OpCodes.Br, lblLazySwitch);

        _il.MarkLabel(lblLazyPop);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);

        _il.MarkLabel(lblLazySwitch);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Switch, _btTargets.ToArray());
        _il.Emit(OpCodes.Br, _lblCandidateFailed);

        // ---- BtLazyUntilChar ----
        _il.MarkLabel(lblLazyUntil);
        EmitDecrementBudget();
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp2);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locChar);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp3);

        Label lblCapEnd = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locTmp3);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Ble, lblCapEnd);
        _il.Emit(OpCodes.Pop);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.MarkLabel(lblCapEnd);
        _il.Emit(OpCodes.Stloc, _locTmp);

        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Ldloc, _locTmp2);
        _il.Emit(OpCodes.Ldloc, _locChar);
        _il.Emit(OpCodes.Call, s_indexOfChar);
        _il.Emit(OpCodes.Stloc, _locPos);

        Label lblFoundStop = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Bge, lblFoundStop);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_4);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
        _il.Emit(OpCodes.Br, lblLoop);

        _il.MarkLabel(lblFoundStop);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_4);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp);

        Label lblLazyUntilPop = _il.DefineLabel();
        Label lblLazyUntilSwitch = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldloc, _locTmp3);
        _il.Emit(OpCodes.Bge, lblLazyUntilPop);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
        _il.Emit(OpCodes.Br, lblLazyUntilSwitch);

        _il.MarkLabel(lblLazyUntilPop);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_4);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);

        _il.MarkLabel(lblLazyUntilSwitch);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Switch, _btTargets.ToArray());
        _il.Emit(OpCodes.Br, _lblCandidateFailed);

        // ---- BtGreedyUnicode: [btId, minPos, nextTryPos, BtGreedyUnicode] ----
        _il.MarkLabel(lblGreedyUnicode);
        EmitDecrementBudget();
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locPos); // curTryPos

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp2); // minPos

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp); // btId

        Label lblGuPop = _il.DefineLabel();
        Label lblGuSwitch = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldloc, _locTmp2);
        _il.Emit(OpCodes.Ble, lblGuPop);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locTmp2);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Call, s_stepBackUnicode);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
        _il.Emit(OpCodes.Br, lblGuSwitch);

        _il.MarkLabel(lblGuPop);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);

        _il.MarkLabel(lblGuSwitch);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Switch, _btTargets.ToArray());
        _il.Emit(OpCodes.Br, _lblCandidateFailed);

        // ---- BtGreedyUntilChar: [btId, minPos, stopChar, maxSearchInclusive, BtGreedyUntilChar] ----
        _il.MarkLabel(lblGreedyUntil);
        EmitDecrementBudget();
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp3); // maxSearchInclusive

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locChar); // stopChar

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp2); // minPos

        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locTmp2);
        _il.Emit(OpCodes.Ldloc, _locTmp3);
        _il.Emit(OpCodes.Ldloc, _locChar);
        _il.Emit(OpCodes.Call, s_lastIndexOfChar);
        _il.Emit(OpCodes.Stloc, _locPos);

        Label lblGuFound = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Bge, lblGuFound);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_4);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
        _il.Emit(OpCodes.Br, lblLoop);

        _il.MarkLabel(lblGuFound);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_4);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldelem_I4);
        _il.Emit(OpCodes.Stloc, _locTmp); // btId

        Label lblGucPop = _il.DefineLabel();
        Label lblGucSwitch = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldloc, _locTmp2);
        _il.Emit(OpCodes.Ble, lblGucPop);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
        _il.Emit(OpCodes.Br, lblGucSwitch);

        _il.MarkLabel(lblGucPop);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_4);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Stloc, _locBtTop!);

        _il.MarkLabel(lblGucSwitch);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Switch, _btTargets.ToArray());
        _il.Emit(OpCodes.Br, _lblCandidateFailed);
    }

    private void EmitDecrementBudget()
    {
        _il.Emit(OpCodes.Ldloc, _locBudget!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, _locBudget!);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ble, _lblReturnBudgetExceeded);

        // Periodic timeout check every 1024 backtrack steps when deadlineTicks (arg 7) != 0
        Label lblSkipBtTimeout = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locBudget!);
        _il.Emit(OpCodes.Ldc_I4, 1023);
        _il.Emit(OpCodes.And);
        _il.Emit(OpCodes.Brtrue, lblSkipBtTimeout);
        _il.Emit(OpCodes.Ldarg_S, (byte)7);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Conv_I8);
        _il.Emit(OpCodes.Beq, lblSkipBtTimeout);
        _il.Emit(OpCodes.Ldarga_S, (byte)7);
        _il.Emit(OpCodes.Call, s_isTimedOut);
        _il.Emit(OpCodes.Brtrue, _lblReturnTimedOut);
        _il.MarkLabel(lblSkipBtTimeout);
    }

    private int RegisterBtTarget(Label lbl)
    {
        int id = _btTargets.Count;
        _btTargets.Add(lbl);
        return id;
    }

    private void EmitEnsureBt(int extra)
    {
        Label lblDone = _il.DefineLabel();

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4, extra);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldloc, _locBtCap!);
        _il.Emit(OpCodes.Ble, lblDone);

        // Grow reusable backtrack stack array when btTop + extra > btCap!
        _il.Emit(OpCodes.Ldarg_S, (byte)6);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4, extra);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Call, s_growBtStack);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, _locBtRef!);
        _il.Emit(OpCodes.Ldlen);
        _il.Emit(OpCodes.Conv_I4);
        _il.Emit(OpCodes.Stloc, _locBtCap!);

        _il.MarkLabel(lblDone);
    }

    private void EmitPushBtJump(int targetId)
    {
        EmitEnsureBt(3);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4, targetId);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldc_I4, BtJump);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
    }

    // ---- AST Node IL Emission ----

    private void EmitNode(RegExpNode node, RegExpNode? nextNode)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
                break;

            case RegExpNodeKind.Atom:
                EmitAtom((AtomNode)node);
                break;

            case RegExpNodeKind.CharClass:
                EmitCharClass((CharClassNode)node);
                break;

            case RegExpNodeKind.Assertion:
                EmitAssertion((AssertionNode)node);
                break;

            case RegExpNodeKind.Lookaround:
                EmitInlineLookaround((LookaroundNode)node);
                break;

            case RegExpNodeKind.Sequence:
                {
                    var seq = (SequenceNode)node;
                    for (int i = 0; i < seq.Items.Length; i++)
                    {
                        RegExpNode? next = i + 1 < seq.Items.Length ? seq.Items[i + 1] : nextNode;
                        EmitNode(seq.Items[i], next);
                    }
                    break;
                }

            case RegExpNodeKind.Alternative:
                EmitAlternative((AlternativeNode)node, nextNode);
                break;

            case RegExpNodeKind.Capture:
                EmitCapture((CaptureNode)node, nextNode);
                break;

            case RegExpNodeKind.Quantifier:
                EmitQuantifier((QuantifierNode)node, nextNode);
                break;

            case RegExpNodeKind.BackReference:
                EmitBackReference((BackReferenceNode)node);
                break;
        }
    }

    private void EmitInlineLookaround(LookaroundNode la)
    {
        Label lblFail = la.IsPositive ? _lblBacktrack : _il.DefineLabel();
        Label lblDone = _il.DefineLabel();

        if (la.Body is AtomNode atom)
        {
            string text = atom.Text;
            int len = text.Length;
            if (la.IsLookbehind)
            {
                // Check pos >= len
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4, len);
                _il.Emit(OpCodes.Blt, lblFail);

                // Check literal at pos - len
                if (!atom.IgnoreCase && len == 1)
                {
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Call, s_readChar);
                    _il.Emit(OpCodes.Ldc_I4, (int)text[0]);
                    _il.Emit(OpCodes.Bne_Un, lblFail);
                }
                else if (!atom.IgnoreCase)
                {
                    int litIdx = _literals.Count;
                    _literals.Add(text);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4, len);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Ldarg_S, (byte)4);
                    _il.Emit(OpCodes.Ldfld, s_resLiterals);
                    _il.Emit(OpCodes.Ldc_I4, litIdx);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Call, s_equalsLiteralAt);
                    _il.Emit(OpCodes.Brfalse, lblFail);
                }
                else
                {
                    int icIdx = _asciiIcLits.Count;
                    _asciiIcLits.Add(new SimdScanners.AsciiIgnoreCaseLiteral(text));
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4, len);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Ldarg_S, (byte)4);
                    _il.Emit(OpCodes.Ldfld, s_resAsciiIcLits);
                    _il.Emit(OpCodes.Ldc_I4, icIdx);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Call, s_equalsAsciiIcAt);
                    _il.Emit(OpCodes.Brfalse, lblFail);
                }
            }
            else // Lookahead
            {
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4, len);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bgt, lblFail);

                if (!atom.IgnoreCase && len == 1)
                {
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Call, s_readChar);
                    _il.Emit(OpCodes.Ldc_I4, (int)text[0]);
                    _il.Emit(OpCodes.Bne_Un, lblFail);
                }
                else if (!atom.IgnoreCase)
                {
                    int litIdx = _literals.Count;
                    _literals.Add(text);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldarg_S, (byte)4);
                    _il.Emit(OpCodes.Ldfld, s_resLiterals);
                    _il.Emit(OpCodes.Ldc_I4, litIdx);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Call, s_equalsLiteralAt);
                    _il.Emit(OpCodes.Brfalse, lblFail);
                }
                else
                {
                    int icIdx = _asciiIcLits.Count;
                    _asciiIcLits.Add(new SimdScanners.AsciiIgnoreCaseLiteral(text));
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldarg_S, (byte)4);
                    _il.Emit(OpCodes.Ldfld, s_resAsciiIcLits);
                    _il.Emit(OpCodes.Ldc_I4, icIdx);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Call, s_equalsAsciiIcAt);
                    _il.Emit(OpCodes.Brfalse, lblFail);
                }
            }
        }
        else if (la.Body is CharClassNode cc)
        {
            if (la.IsLookbehind)
            {
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ble, lblFail);

                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Call, s_readChar);
                _il.Emit(OpCodes.Stloc, _locChar);
                EmitInlineCharTest(cc, _locChar, lblFail);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bge, lblFail);

                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Call, s_readChar);
                _il.Emit(OpCodes.Stloc, _locChar);
                EmitInlineCharTest(cc, _locChar, lblFail);
            }
        }

        if (!la.IsPositive)
        {
            // Body matched -> negative lookaround FAILS!
            _il.Emit(OpCodes.Br, _lblBacktrack);
            _il.MarkLabel(lblFail); // Body failed -> negative lookaround SUCCEEDS!
        }
        _il.MarkLabel(lblDone);
    }

    private void EmitAtom(AtomNode atom)
    {
        string text = atom.Text;
        int len = text.Length;
        if (len == 0) return;

        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4, len);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Bgt, _lblBacktrack);

        if (!atom.IgnoreCase && !atom.HasLoneSurrogate)
        {
            if (len <= 8)
            {
                int off = 0;
                while (off + 4 <= len)
                {
                    ulong packed = (ulong)text[off]
                        | ((ulong)text[off + 1] << 16)
                        | ((ulong)text[off + 2] << 32)
                        | ((ulong)text[off + 3] << 48);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    EmitPosPlusOffset(off);
                    _il.Emit(OpCodes.Call, s_readUInt64);
                    _il.Emit(OpCodes.Ldc_I8, unchecked((long)packed));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    off += 4;
                }
                if (off + 2 <= len)
                {
                    uint packed = (uint)text[off] | ((uint)text[off + 1] << 16);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    EmitPosPlusOffset(off);
                    _il.Emit(OpCodes.Call, s_readUInt32);
                    _il.Emit(OpCodes.Ldc_I4, unchecked((int)packed));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    off += 2;
                }
                if (off < len)
                {
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    EmitPosPlusOffset(off);
                    _il.Emit(OpCodes.Call, s_readChar);
                    _il.Emit(OpCodes.Ldc_I4, (int)text[off]);
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                }
            }
            else
            {
                int litIdx = _literals.Count;
                _literals.Add(text);
                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldarg_S, (byte)4);
                _il.Emit(OpCodes.Ldfld, s_resLiterals);
                _il.Emit(OpCodes.Ldc_I4, litIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Call, s_equalsLiteralAt);
                _il.Emit(OpCodes.Brfalse, _lblBacktrack);
            }

            EmitAdvancePos(len);
            return;
        }

        if (atom.IgnoreCase && !atom.HasLoneSurrogate && SimdScanners.CanUseAsciiIgnoreCase(text, atom.UnicodeMode))
        {
            var icLit = new SimdScanners.AsciiIgnoreCaseLiteral(text);
            if (len <= 8)
            {
                int off = 0;
                while (off + 4 <= len)
                {
                    ulong mask = (ulong)icLit.Mask[off]
                        | ((ulong)icLit.Mask[off + 1] << 16)
                        | ((ulong)icLit.Mask[off + 2] << 32)
                        | ((ulong)icLit.Mask[off + 3] << 48);
                    ulong low = (ulong)icLit.Lowered[off]
                        | ((ulong)icLit.Lowered[off + 1] << 16)
                        | ((ulong)icLit.Lowered[off + 2] << 32)
                        | ((ulong)icLit.Lowered[off + 3] << 48);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    EmitPosPlusOffset(off);
                    _il.Emit(OpCodes.Call, s_readUInt64);
                    if (mask != 0)
                    {
                        _il.Emit(OpCodes.Ldc_I8, unchecked((long)mask));
                        _il.Emit(OpCodes.Or);
                    }
                    _il.Emit(OpCodes.Ldc_I8, unchecked((long)low));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    off += 4;
                }
                if (off + 2 <= len)
                {
                    uint mask = (uint)icLit.Mask[off] | ((uint)icLit.Mask[off + 1] << 16);
                    uint low = (uint)icLit.Lowered[off] | ((uint)icLit.Lowered[off + 1] << 16);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    EmitPosPlusOffset(off);
                    _il.Emit(OpCodes.Call, s_readUInt32);
                    if (mask != 0)
                    {
                        _il.Emit(OpCodes.Ldc_I4, unchecked((int)mask));
                        _il.Emit(OpCodes.Or);
                    }
                    _il.Emit(OpCodes.Ldc_I4, unchecked((int)low));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    off += 2;
                }
                if (off < len)
                {
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    EmitPosPlusOffset(off);
                    _il.Emit(OpCodes.Call, s_readChar);
                    if (icLit.Mask[off] != 0)
                    {
                        _il.Emit(OpCodes.Ldc_I4, (int)icLit.Mask[off]);
                        _il.Emit(OpCodes.Or);
                    }
                    _il.Emit(OpCodes.Ldc_I4, (int)icLit.Lowered[off]);
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                }
            }
            else
            {
                int icIdx = _asciiIcLits.Count;
                _asciiIcLits.Add(icLit);
                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldarg_S, (byte)4);
                _il.Emit(OpCodes.Ldfld, s_resAsciiIcLits);
                _il.Emit(OpCodes.Ldc_I4, icIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Call, s_equalsAsciiIcAt);
                _il.Emit(OpCodes.Brfalse, _lblBacktrack);
            }
            EmitAdvancePos(len);
            return;
        }

        int genIdx = _literals.Count;
        _literals.Add(text);
        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldarg_S, (byte)4);
        _il.Emit(OpCodes.Ldfld, s_resLiterals);
        _il.Emit(OpCodes.Ldc_I4, genIdx);
        _il.Emit(OpCodes.Ldelem_Ref);
        _il.Emit(atom.IgnoreCase ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        _il.Emit(atom.UnicodeMode ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        _il.Emit(atom.HasLoneSurrogate ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Call, s_equalsGeneralLit);
        _il.Emit(OpCodes.Brfalse, _lblBacktrack);
        EmitAdvancePos(len);
    }

    private void EmitCharClass(CharClassNode cc)
    {
        if (cc.IsEmpty)
        {
            _il.Emit(OpCodes.Br, _lblBacktrack);
            return;
        }

        if (cc.GetCompiled().CanStepBmpFast)
        {
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Bge, _lblBacktrack);

            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Call, s_readChar);
            _il.Emit(OpCodes.Stloc, _locChar);

            EmitInlineCharTest(cc, _locChar, _lblBacktrack);
            EmitAdvancePos(1);
            return;
        }

        int ccIdx = AddCharClass(cc);
        _il.Emit(OpCodes.Ldarg_S, (byte)4);
        _il.Emit(OpCodes.Ldfld, s_resCharClasses);
        _il.Emit(OpCodes.Ldc_I4, ccIdx);
        _il.Emit(OpCodes.Ldelem_Ref);
        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Call, s_matchCcUnicode);
        _il.Emit(OpCodes.Stloc, _locTmp);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Brfalse, _lblBacktrack);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locPos);
    }

    private bool HasFastInlineCharTest(CharClassNode cc)
    {
        return cc.GetCompiled().CanStepBmpFast;
    }

    private void EmitInlineCharTest(CharClassNode cc, LocalBuilder charLocal, Label lblFail)
    {
        var ranges = cc.Ranges;
        if (cc.IsDotAllAny) return;
        if (ranges.Length == 0)
        {
            _il.Emit(OpCodes.Br, lblFail);
            return;
        }

        if (ranges.Length == 1 && ranges[0].Start == ranges[0].End)
        {
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Ldc_I4, ranges[0].Start);
            _il.Emit(OpCodes.Bne_Un, lblFail);
            return;
        }

        if (ranges.Length == 1)
        {
            _il.Emit(OpCodes.Ldloc, charLocal);
            if (ranges[0].Start != 0)
            {
                _il.Emit(OpCodes.Ldc_I4, ranges[0].Start);
                _il.Emit(OpCodes.Sub);
            }
            _il.Emit(OpCodes.Ldc_I4, ranges[0].End - ranges[0].Start);
            _il.Emit(OpCodes.Bgt_Un, lblFail);
            return;
        }

        if (cc.IsAsciiOnly && ranges.Length == 2 && ranges[0] == new CodePointRange('A', 'Z') && ranges[1] == new CodePointRange('a', 'z'))
        {
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Ldc_I4, 0x20);
            _il.Emit(OpCodes.Or);
            _il.Emit(OpCodes.Ldc_I4, (int)'a');
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldc_I4, 25);
            _il.Emit(OpCodes.Bgt_Un, lblFail);
            return;
        }

        var compiled = cc.GetCompiled();
        if (compiled.FastKind == SimdScanners.CharClassFastKind.NegatedWhiteSpace)
        {
            // Fast printable ASCII non-whitespace: if ((uint)(c - 0x21) <= 0x7E) ok! else check !IsWhiteSpace(c)
            Label lblOk = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Ldc_I4, 0x21);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldc_I4, 0x9F - 0x21);
            _il.Emit(OpCodes.Ble_Un, lblOk);
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Call, s_isNotWhiteSpace);
            _il.Emit(OpCodes.Brfalse, lblFail);
            _il.MarkLabel(lblOk);
            return;
        }

        if (cc.ComplementRanges is { Length: > 0 } comp && !cc.UnicodeMode)
        {
            if (comp.Length == 1 && comp[0].Start == comp[0].End)
            {
                _il.Emit(OpCodes.Ldloc, charLocal);
                _il.Emit(OpCodes.Ldc_I4, comp[0].Start);
                _il.Emit(OpCodes.Beq, lblFail);
                return;
            }
            if (comp.Length == 1)
            {
                _il.Emit(OpCodes.Ldloc, charLocal);
                if (comp[0].Start != 0)
                {
                    _il.Emit(OpCodes.Ldc_I4, comp[0].Start);
                    _il.Emit(OpCodes.Sub);
                }
                _il.Emit(OpCodes.Ldc_I4, comp[0].End - comp[0].Start);
                _il.Emit(OpCodes.Ble_Un, lblFail);
                return;
            }
            if (CodePointRangeOps.TryExtractSmallBmpChars(comp, 4, out var negChars))
            {
                for (int i = 0; i < negChars.Length; i++)
                {
                    _il.Emit(OpCodes.Ldloc, charLocal);
                    _il.Emit(OpCodes.Ldc_I4, (int)negChars[i]);
                    _il.Emit(OpCodes.Beq, lblFail);
                }
                return;
            }
        }

        int span = ranges[^1].End - ranges[0].Start;
        if (span < 64)
        {
            int baseCh = ranges[0].Start;
            ulong mask = 0;
            for (int i = 0; i < ranges.Length; i++)
                for (int c = ranges[i].Start; c <= ranges[i].End; c++)
                    mask |= 1UL << (c - baseCh);

            _il.Emit(OpCodes.Ldloc, charLocal);
            if (baseCh != 0)
            {
                _il.Emit(OpCodes.Ldc_I4, baseCh);
                _il.Emit(OpCodes.Sub);
            }
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, _locMaskShift);
            _il.Emit(OpCodes.Ldc_I4, 64);
            _il.Emit(OpCodes.Bge_Un, lblFail);

            _il.Emit(OpCodes.Ldc_I8, unchecked((long)mask));
            _il.Emit(OpCodes.Ldloc, _locMaskShift);
            _il.Emit(OpCodes.Shr_Un);
            _il.Emit(OpCodes.Ldc_I8, 1L);
            _il.Emit(OpCodes.And);
            _il.Emit(OpCodes.Brfalse, lblFail);
            return;
        }

        // Branchless 128-byte ASCII lookup table (zero c < 64 branch mispredictions on mixed alphanumeric classes like Email/Url!)
        if (cc.IsAsciiOnly)
        {
            int tblIdx = AddAsciiTable(cc);
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Ldc_I4, 128);
            _il.Emit(OpCodes.Bge_Un, lblFail);

            _il.Emit(OpCodes.Ldarg_S, (byte)4);
            _il.Emit(OpCodes.Ldfld, s_resAsciiTables);
            _il.Emit(OpCodes.Ldc_I4, tblIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Ldelem_U1);
            _il.Emit(OpCodes.Brfalse, lblFail);
            return;
        }

        // Non-ASCII BMP class (like [^\s/$.?#], \W): branchless 128-byte ASCII table for c < 128, fallback ONLY when c >= 128!
        if (cc.GetCompiled().CanStepBmpFast)
        {
            int tblIdx = AddAsciiTable(cc);
            Label lblNonAscii = _il.DefineLabel();
            Label lblOk = _il.DefineLabel();

            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Ldc_I4, 128);
            _il.Emit(OpCodes.Bge_Un, lblNonAscii);

            _il.Emit(OpCodes.Ldarg_S, (byte)4);
            _il.Emit(OpCodes.Ldfld, s_resAsciiTables);
            _il.Emit(OpCodes.Ldc_I4, tblIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Ldelem_U1);
            _il.Emit(OpCodes.Brfalse, lblFail);
            _il.Emit(OpCodes.Br, lblOk);

            _il.MarkLabel(lblNonAscii);
            int ccIdx2 = AddCharClass(cc);
            _il.Emit(OpCodes.Ldarg_S, (byte)4);
            _il.Emit(OpCodes.Ldfld, s_resCharClasses);
            _il.Emit(OpCodes.Ldc_I4, ccIdx2);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Call, s_matchCcBmp);
            _il.Emit(OpCodes.Brfalse, lblFail);

            _il.MarkLabel(lblOk);
            return;
        }

        int ccIdx = AddCharClass(cc);
        _il.Emit(OpCodes.Ldarg_S, (byte)4);
        _il.Emit(OpCodes.Ldfld, s_resCharClasses);
        _il.Emit(OpCodes.Ldc_I4, ccIdx);
        _il.Emit(OpCodes.Ldelem_Ref);
        _il.Emit(OpCodes.Ldloc, charLocal);
        _il.Emit(OpCodes.Call, s_matchCcBmp);
        _il.Emit(OpCodes.Brfalse, lblFail);
    }

    private void EmitAssertion(AssertionNode a)
    {
        switch (a.AssertionKind)
        {
            case AssertionKind.StartOfInput:
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Brtrue, _lblBacktrack);
                break;

            case AssertionKind.EndOfInput:
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                break;

            case AssertionKind.StartOfLine:
                {
                    Label lblOk = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Brfalse, lblOk);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Call, s_readChar);
                    _il.Emit(OpCodes.Call, s_isLineTerm);
                    _il.Emit(OpCodes.Brfalse, _lblBacktrack);
                    _il.MarkLabel(lblOk);
                    break;
                }

            case AssertionKind.EndOfLine:
                {
                    Label lblOk = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldloc, _locTextLen);
                    _il.Emit(OpCodes.Beq, lblOk);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Call, s_readChar);
                    _il.Emit(OpCodes.Call, s_isLineTerm);
                    _il.Emit(OpCodes.Brfalse, _lblBacktrack);
                    _il.MarkLabel(lblOk);
                    break;
                }

            case AssertionKind.WordBoundary:
                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(a.UnicodeIgnoreCase ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Call, s_isWordBoundary);
                _il.Emit(OpCodes.Brfalse, _lblBacktrack);
                break;

            case AssertionKind.NonWordBoundary:
                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(a.UnicodeIgnoreCase ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Call, s_isWordBoundary);
                _il.Emit(OpCodes.Brtrue, _lblBacktrack);
                break;
        }
    }

    private void EmitPushBtJumpWithPos(int targetId, LocalBuilder posLocal)
    {
        EmitEnsureBt(3);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4, targetId);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldloc, posLocal);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldc_I4, BtJump);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locBtTop!);
    }

    private static bool IsPureDeterministic(RegExpNode node)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
                return true;
            case RegExpNodeKind.Atom:
                {
                    var a = (AtomNode)node;
                    return !a.HasLoneSurrogate && (!a.IgnoreCase || SimdScanners.CanUseAsciiIgnoreCase(a.Text, a.UnicodeMode));
                }
            case RegExpNodeKind.CharClass:
                return ((CharClassNode)node).GetCompiled().CanStepBmpFast;
            case RegExpNodeKind.Sequence:
                {
                    var s = (SequenceNode)node;
                    for (int i = 0; i < s.Items.Length; i++)
                        if (!IsPureDeterministic(s.Items[i])) return false;
                    return true;
                }
            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    return q.CaptureStart == 0
                        && (q.QuantifierType == QuantifierType.Possessive || q.Min == q.Max)
                        && ExtractFastCharClass(q.Body) is { IsEmpty: false };
                }
            default:
                return false;
        }
    }

    private void EmitDeterministicNode(RegExpNode node, Label lblFail)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
                break;
            case RegExpNodeKind.Sequence:
                {
                    var s = (SequenceNode)node;
                    for (int i = 0; i < s.Items.Length; i++)
                        EmitDeterministicNode(s.Items[i], lblFail);
                    break;
                }
            case RegExpNodeKind.CharClass:
                {
                    var cc = (CharClassNode)node;
                    if (cc.IsEmpty) { _il.Emit(OpCodes.Br, lblFail); return; }
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldloc, _locTextLen);
                    _il.Emit(OpCodes.Bge, lblFail);
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Call, s_readChar);
                    _il.Emit(OpCodes.Stloc, _locChar);
                    EmitInlineCharTest(cc, _locChar, lblFail);
                    EmitAdvancePos(1);
                    break;
                }
            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    CharClassNode cc = ExtractFastCharClass(q.Body)!;
                    if (q.Min == 0 && q.Max == 1)
                    {
                        Label lblSkip = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldloc, _locPos);
                        _il.Emit(OpCodes.Ldloc, _locTextLen);
                        _il.Emit(OpCodes.Bge, lblSkip);
                        _il.Emit(OpCodes.Ldloc, _locTextRef);
                        _il.Emit(OpCodes.Ldloc, _locPos);
                        _il.Emit(OpCodes.Call, s_readChar);
                        _il.Emit(OpCodes.Stloc, _locChar);
                        EmitInlineCharTest(cc, _locChar, lblSkip);
                        EmitAdvancePos(1);
                        _il.MarkLabel(lblSkip);
                        break;
                    }
                    if (q.Min == q.Max && q.Min <= 8)
                    {
                        _il.Emit(OpCodes.Ldloc, _locPos);
                        _il.Emit(OpCodes.Ldc_I4, q.Min);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Ldloc, _locTextLen);
                        _il.Emit(OpCodes.Bgt, lblFail);
                        for (int i = 0; i < q.Min; i++)
                        {
                            _il.Emit(OpCodes.Ldloc, _locTextRef);
                            EmitPosPlusOffset(i);
                            _il.Emit(OpCodes.Call, s_readChar);
                            _il.Emit(OpCodes.Stloc, _locChar);
                            EmitInlineCharTest(cc, _locChar, lblFail);
                        }
                        EmitAdvancePos(q.Min);
                        break;
                    }
                    if (q.Min > 0)
                    {
                        _il.Emit(OpCodes.Ldloc, _locPos);
                        _il.Emit(OpCodes.Ldc_I4, q.Min);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Ldloc, _locTextLen);
                        _il.Emit(OpCodes.Bgt, lblFail);
                    }

                    // capLen = min(textLen - pos, q.Max) -> _locTmp2
                    _il.Emit(OpCodes.Ldloc, _locTextLen);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Sub);
                    if (q.Max != int.MaxValue)
                    {
                        Label lblKeep = _il.DefineLabel();
                        _il.Emit(OpCodes.Dup);
                        _il.Emit(OpCodes.Ldc_I4, q.Max);
                        _il.Emit(OpCodes.Ble, lblKeep);
                        _il.Emit(OpCodes.Pop);
                        _il.Emit(OpCodes.Ldc_I4, q.Max);
                        _il.MarkLabel(lblKeep);
                    }
                    _il.Emit(OpCodes.Stloc, _locTmp2);

                    if (cc.IsDotAllAny)
                    {
                        _il.Emit(OpCodes.Ldloc, _locTmp2);
                        _il.Emit(OpCodes.Stloc, _locTmp);
                    }
                    else if (q.Max <= 16 && HasFastInlineCharTest(cc))
                    {
                        EmitInlineCountPrefixLoop(cc, _locTmp2, _locTmp);
                    }
                    else if (HasFastInlineCharTest(cc))
                    {
                        Label lblLimitReady = _il.DefineLabel();
                        Label lblCountDone = _il.DefineLabel();

                        _il.Emit(OpCodes.Ldloc, _locTmp2);
                        _il.Emit(OpCodes.Dup);
                        _il.Emit(OpCodes.Ldc_I4, 32);
                        _il.Emit(OpCodes.Ble, lblLimitReady);
                        _il.Emit(OpCodes.Pop);
                        _il.Emit(OpCodes.Ldc_I4, 32);
                        _il.MarkLabel(lblLimitReady);
                        _il.Emit(OpCodes.Stloc, _locTmp3);

                        EmitInlineCountPrefixLoop(cc, _locTmp3, _locTmp);

                        _il.Emit(OpCodes.Ldloc, _locTmp);
                        _il.Emit(OpCodes.Ldc_I4, 32);
                        _il.Emit(OpCodes.Blt, lblCountDone);
                        _il.Emit(OpCodes.Ldloc, _locTmp2);
                        _il.Emit(OpCodes.Ldc_I4, 32);
                        _il.Emit(OpCodes.Ble, lblCountDone);

                        int ccIdx = AddCharClass(cc);
                        _il.Emit(OpCodes.Ldarg_S, (byte)4);
                        _il.Emit(OpCodes.Ldfld, s_resCharClasses);
                        _il.Emit(OpCodes.Ldc_I4, ccIdx);
                        _il.Emit(OpCodes.Ldelem_Ref);
                        _il.Emit(OpCodes.Ldloc, _locTextRef);
                        _il.Emit(OpCodes.Ldloc, _locPos);
                        _il.Emit(OpCodes.Ldc_I4, 32);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Ldloc, _locTmp2);
                        _il.Emit(OpCodes.Ldc_I4, 32);
                        _il.Emit(OpCodes.Sub);
                        _il.Emit(OpCodes.Call, s_countCcPrefix);
                        _il.Emit(OpCodes.Ldloc, _locTmp);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Stloc, _locTmp);

                        _il.MarkLabel(lblCountDone);
                    }
                    else
                    {
                        int ccIdx = AddCharClass(cc);
                        _il.Emit(OpCodes.Ldarg_S, (byte)4);
                        _il.Emit(OpCodes.Ldfld, s_resCharClasses);
                        _il.Emit(OpCodes.Ldc_I4, ccIdx);
                        _il.Emit(OpCodes.Ldelem_Ref);
                        _il.Emit(OpCodes.Ldloc, _locTextRef);
                        _il.Emit(OpCodes.Ldloc, _locPos);
                        _il.Emit(OpCodes.Ldloc, _locTmp2);
                        _il.Emit(OpCodes.Call, s_countCcPrefix);
                        _il.Emit(OpCodes.Stloc, _locTmp);
                    }

                    if (q.Min > 0)
                    {
                        _il.Emit(OpCodes.Ldloc, _locTmp);
                        _il.Emit(OpCodes.Ldc_I4, q.Min);
                        _il.Emit(OpCodes.Blt, lblFail);
                    }
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldloc, _locTmp);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, _locPos);
                    break;
                }
            case RegExpNodeKind.Atom:
                {
                    var atom = (AtomNode)node;
                    string text = atom.Text;
                    int len = text.Length;
                    if (len == 0) return;

                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4, len);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldloc, _locTextLen);
                    _il.Emit(OpCodes.Bgt, lblFail);

                    if (!atom.IgnoreCase && len <= 8)
                    {
                        int off = 0;
                        while (off + 4 <= len)
                        {
                            ulong packed = (ulong)text[off] | ((ulong)text[off + 1] << 16) | ((ulong)text[off + 2] << 32) | ((ulong)text[off + 3] << 48);
                            _il.Emit(OpCodes.Ldloc, _locTextRef);
                            EmitPosPlusOffset(off);
                            _il.Emit(OpCodes.Call, s_readUInt64);
                            _il.Emit(OpCodes.Ldc_I8, unchecked((long)packed));
                            _il.Emit(OpCodes.Bne_Un, lblFail);
                            off += 4;
                        }
                        if (off + 2 <= len)
                        {
                            uint packed = (uint)text[off] | ((uint)text[off + 1] << 16);
                            _il.Emit(OpCodes.Ldloc, _locTextRef);
                            EmitPosPlusOffset(off);
                            _il.Emit(OpCodes.Call, s_readUInt32);
                            _il.Emit(OpCodes.Ldc_I4, unchecked((int)packed));
                            _il.Emit(OpCodes.Bne_Un, lblFail);
                            off += 2;
                        }
                        if (off < len)
                        {
                            _il.Emit(OpCodes.Ldloc, _locTextRef);
                            EmitPosPlusOffset(off);
                            _il.Emit(OpCodes.Call, s_readChar);
                            _il.Emit(OpCodes.Ldc_I4, (int)text[off]);
                            _il.Emit(OpCodes.Bne_Un, lblFail);
                        }
                    }
                    else if (!atom.IgnoreCase)
                    {
                        int litIdx = _literals.Count;
                        _literals.Add(text);
                        _il.Emit(OpCodes.Ldloc, _locTextRef);
                        _il.Emit(OpCodes.Ldloc, _locPos);
                        _il.Emit(OpCodes.Ldarg_S, (byte)4);
                        _il.Emit(OpCodes.Ldfld, s_resLiterals);
                        _il.Emit(OpCodes.Ldc_I4, litIdx);
                        _il.Emit(OpCodes.Ldelem_Ref);
                        _il.Emit(OpCodes.Call, s_equalsLiteralAt);
                        _il.Emit(OpCodes.Brfalse, lblFail);
                    }
                    else
                    {
                        int icIdx = _asciiIcLits.Count;
                        _asciiIcLits.Add(new SimdScanners.AsciiIgnoreCaseLiteral(text));
                        _il.Emit(OpCodes.Ldloc, _locTextRef);
                        _il.Emit(OpCodes.Ldloc, _locPos);
                        _il.Emit(OpCodes.Ldarg_S, (byte)4);
                        _il.Emit(OpCodes.Ldfld, s_resAsciiIcLits);
                        _il.Emit(OpCodes.Ldc_I4, icIdx);
                        _il.Emit(OpCodes.Ldelem_Ref);
                        _il.Emit(OpCodes.Call, s_equalsAsciiIcAt);
                        _il.Emit(OpCodes.Brfalse, lblFail);
                    }
                    EmitAdvancePos(len);
                    break;
                }
        }
    }

    private void EmitAlternative(AlternativeNode alt, RegExpNode? nextNode)
    {
        var branches = alt.Branches;
        if (branches.Length == 0) return;
        if (branches.Length == 1) { EmitNode(branches[0], nextNode); return; }

        Label lblAfterAlt = _il.DefineLabel();

        for (int i = 0; i < branches.Length; i++)
        {
            if (i < branches.Length - 1 && IsPureDeterministic(branches[i]))
            {
                // Speculative try-then-push-only-on-success: ZERO backtrack pushes for failing branches (e.g., IPv4 25[0-5] | 2[0-4]\d)!
                var savedPosLoc = _il.DeclareLocal(typeof(int));
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Stloc, savedPosLoc);

                Label lblSpecFail = _il.DefineLabel();
                Label lblNext = _il.DefineLabel();
                int btId = RegisterBtTarget(lblNext);

                EmitDeterministicNode(branches[i], lblSpecFail);
                EmitPushBtJumpWithPos(btId, savedPosLoc);
                _il.Emit(OpCodes.Br, lblAfterAlt);

                _il.MarkLabel(lblSpecFail);
                _il.Emit(OpCodes.Ldloc, savedPosLoc);
                _il.Emit(OpCodes.Stloc, _locPos);

                _il.MarkLabel(lblNext);
                continue;
            }

            Label lblNextStd = default;
            if (i < branches.Length - 1)
            {
                lblNextStd = _il.DefineLabel();
                int btId = RegisterBtTarget(lblNextStd);
                EmitPushBtJump(btId);
            }

            EmitNode(branches[i], nextNode);

            if (i < branches.Length - 1)
            {
                _il.Emit(OpCodes.Br, lblAfterAlt);
                _il.MarkLabel(lblNextStd);
            }
        }

        _il.MarkLabel(lblAfterAlt);
    }

    private void EmitCapture(CaptureNode cap, RegExpNode? nextNode)
    {
        int startReg = cap.Index * 2;
        int endReg = startReg + 1;
        EmitSetCaptureReg(startReg);
        EmitNode(cap.Body, nextNode);
        EmitSetCaptureReg(endReg);
    }

    private void EmitSetCaptureReg(int regIdx)
    {
        if (_needsBacktrack)
        {
            Label lblSkipUndo = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _locBtTop!);
            _il.Emit(OpCodes.Brfalse, lblSkipUndo);

            _il.Emit(OpCodes.Ldarg_3);
            _il.Emit(OpCodes.Ldc_I4, regIdx);
            _il.Emit(OpCodes.Call, s_getIntSpanItem);
            _il.Emit(OpCodes.Stloc, _locTmp);

            _il.Emit(OpCodes.Ldloc, _locTmp);
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Beq, lblSkipUndo);

            EmitEnsureBt(3);
            _il.Emit(OpCodes.Ldloc, _locBtRef!);
            _il.Emit(OpCodes.Ldloc, _locBtTop!);
            _il.Emit(OpCodes.Ldc_I4, regIdx);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _locBtRef!);
            _il.Emit(OpCodes.Ldloc, _locBtTop!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldloc, _locTmp);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _locBtRef!);
            _il.Emit(OpCodes.Ldloc, _locBtTop!);
            _il.Emit(OpCodes.Ldc_I4_2);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldc_I4, BtUndoCapture);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _locBtTop!);
            _il.Emit(OpCodes.Ldc_I4_3);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _locBtTop!);

            _il.MarkLabel(lblSkipUndo);
        }

        _il.Emit(OpCodes.Ldarg_3);
        _il.Emit(OpCodes.Ldc_I4, regIdx);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Call, s_setIntSpanItem);
    }

    private void EmitSaveCaptureUndoOnly(int regIdx)
    {
        Label lblSkip = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Brfalse, lblSkip);

        _il.Emit(OpCodes.Ldarg_3);
        _il.Emit(OpCodes.Ldc_I4, regIdx);
        _il.Emit(OpCodes.Call, s_getIntSpanItem);
        _il.Emit(OpCodes.Stloc, _locTmp);

        EmitEnsureBt(3);
        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4, regIdx);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtRef!);
        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldc_I4, BtUndoCapture);
        _il.Emit(OpCodes.Stelem_I4);

        _il.Emit(OpCodes.Ldloc, _locBtTop!);
        _il.Emit(OpCodes.Ldc_I4_3);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locBtTop!);

        _il.MarkLabel(lblSkip);
    }

    private void EmitSetCaptureRegValue(int regIdx, LocalBuilder valLocal)
    {
        _il.Emit(OpCodes.Ldarg_3);
        _il.Emit(OpCodes.Ldc_I4, regIdx);
        _il.Emit(OpCodes.Ldloc, valLocal);
        _il.Emit(OpCodes.Call, s_setIntSpanItem);
    }

    private static bool TryGetRequiredNextChar(RegExpNode? nextNode, out char stopChar)
    {
        stopChar = '\0';
        if (nextNode is null) return false;
        while (nextNode is CaptureNode c) nextNode = c.Body;
        if (nextNode is SequenceNode s && s.Items.Length > 0) nextNode = s.Items[0];
        if (nextNode is AtomNode a && a.Text.Length > 0 && !a.IgnoreCase && !a.HasLoneSurrogate)
        {
            stopChar = a.Text[0];
            return true;
        }
        return false;
    }

    private void EmitQuantifier(QuantifierNode q, RegExpNode? nextNode)
    {
        // 0. Auto-atomic disjoint-alternation SIMD loop (e.g., JSON string `([^"\\]|\\.)*`!)
        if (TryMatchDisjointAltLoop(q, nextNode, out var cc0, out var b1First, out var b1Second, out int capIndex))
        {
            EmitDisjointAltLoop(q.Min, cc0!, b1First!, b1Second!, capIndex);
            return;
        }

        // 1. Fast BMP single-char-class or 1-char atom quantifier!
        CharClassNode? cc = q.CaptureStart == 0 ? ExtractFastCharClass(q.Body) : null;
        if (cc is not null)
        {
            if (cc.IsEmpty)
            {
                if (q.Min > 0) _il.Emit(OpCodes.Br, _lblBacktrack);
                return;
            }

            // Ultra-fast 3-instruction possessive optional `s?` (min=0, max=1, Possessive)!
            if (q.Min == 0 && q.Max == 1 && q.QuantifierType == QuantifierType.Possessive)
            {
                Label lblSkip = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bge, lblSkip);

                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Call, s_readChar);
                _il.Emit(OpCodes.Stloc, _locChar);
                EmitInlineCharTest(cc, _locChar, lblSkip);
                EmitAdvancePos(1);
                _il.MarkLabel(lblSkip);
                return;
            }

            // Ultra-fast 5-instruction greedy optional `[01]?` (min=0, max=1, Greedy): skip BtJump push when char doesn't match!
            if (q.Min == 0 && q.Max == 1 && q.QuantifierType == QuantifierType.Greedy)
            {
                Label lblAfterOpt = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bge, lblAfterOpt);

                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Call, s_readChar);
                _il.Emit(OpCodes.Stloc, _locChar);
                EmitInlineCharTest(cc, _locChar, lblAfterOpt);

                // Matched 1 char: push BtJump(lblAfterOpt, current pos) then pos++!
                int btId = RegisterBtTarget(lblAfterOpt);
                EmitPushBtJump(btId);
                EmitAdvancePos(1);
                _il.MarkLabel(lblAfterOpt);
                return;
            }

            // Ultra-fast unrolled fixed-length check (e.g. \d{4}, \d{2}, [0-9a-f]{8})!
            if (q.Min == q.Max && q.Min <= 8)
            {
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4, q.Min);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bgt, _lblBacktrack);

                for (int i = 0; i < q.Min; i++)
                {
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    EmitPosPlusOffset(i);
                    _il.Emit(OpCodes.Call, s_readChar);
                    _il.Emit(OpCodes.Stloc, _locChar);
                    EmitInlineCharTest(cc, _locChar, _lblBacktrack);
                }
                EmitAdvancePos(q.Min);
                return;
            }

            // Bounds check for min
            if (q.Min > 0)
            {
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4, q.Min);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Bgt, _lblBacktrack);
            }

            // Compute capLen = min(textLen - pos, q.Max) into _locTmp2
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Sub);
            if (q.Max != int.MaxValue)
            {
                Label lblKeep = _il.DefineLabel();
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I4, q.Max);
                _il.Emit(OpCodes.Ble, lblKeep);
                _il.Emit(OpCodes.Pop);
                _il.Emit(OpCodes.Ldc_I4, q.Max);
                _il.MarkLabel(lblKeep);
            }
            _il.Emit(OpCodes.Stloc, _locTmp2); // capLen

            // Compute matching run length into _locTmp!
            if (cc.IsDotAllAny)
            {
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Stloc, _locTmp);
            }
            else if (q.Max <= 16 && HasFastInlineCharTest(cc))
            {
                // Always inline small bounded loops (e.g. \d{1,3} in IPv4!) — zero call overhead!
                EmitInlineCountPrefixLoop(cc, _locTmp2, _locTmp);
            }
            else if (HasFastInlineCharTest(cc))
            {
                // Adaptive: ALWAYS scan first 32 chars inline in native registers (0 call overhead on short tokens like Email/Url/Date!),
                // and ONLY call SIMD CountCharClassPrefix if all 32 matched AND capLen > 32!
                Label lblLimitReady = _il.DefineLabel();
                Label lblCountDone = _il.DefineLabel();

                // _locTmp3 = inlineLimit = min(capLen, 32)
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I4, 32);
                _il.Emit(OpCodes.Ble, lblLimitReady);
                _il.Emit(OpCodes.Pop);
                _il.Emit(OpCodes.Ldc_I4, 32);
                _il.MarkLabel(lblLimitReady);
                _il.Emit(OpCodes.Stloc, _locTmp3);

                EmitInlineCountPrefixLoop(cc, _locTmp3, _locTmp);

                // If run == 32 && capLen > 32: continue with AVX2 SIMD CountCharClassPrefix!
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Ldc_I4, 32);
                _il.Emit(OpCodes.Blt, lblCountDone);
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Ldc_I4, 32);
                _il.Emit(OpCodes.Ble, lblCountDone);

                int ccIdx = AddCharClass(cc);
                _il.Emit(OpCodes.Ldarg_S, (byte)4);
                _il.Emit(OpCodes.Ldfld, s_resCharClasses);
                _il.Emit(OpCodes.Ldc_I4, ccIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4, 32);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Ldc_I4, 32);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Call, s_countCcPrefix);
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _locTmp);

                _il.MarkLabel(lblCountDone);
            }
            else
            {
                int ccIdx = AddCharClass(cc);
                _il.Emit(OpCodes.Ldarg_S, (byte)4);
                _il.Emit(OpCodes.Ldfld, s_resCharClasses);
                _il.Emit(OpCodes.Ldc_I4, ccIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Call, s_countCcPrefix);
                _il.Emit(OpCodes.Stloc, _locTmp);
            }

            if (q.Min > 0)
            {
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Ldc_I4, q.Min);
                _il.Emit(OpCodes.Blt, _lblBacktrack);
            }

            if (q.QuantifierType == QuantifierType.Possessive || q.Min == q.Max)
            {
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _locPos);
                return;
            }

            if (q.QuantifierType == QuantifierType.Greedy)
            {
                // GREEDY-LOOP TARGET-SKIP OPTIMIZATION: if immediately followed by a single literal char `stopChar`
                // (e.g. `a.*a`!), jump STRAIGHT to LastIndexOf(stopChar) in [pos+min .. min(pos+run, textLen-1)] via AVX2!
                if (q.Max == int.MaxValue && TryGetRequiredNextChar(nextNode, out char stopChar))
                {
                    Label lblAfter = _il.DefineLabel();
                    Label lblNoMore = _il.DefineLabel();
                    int btId = RegisterBtTarget(lblAfter);

                    _il.Emit(OpCodes.Ldloc, _locPos);
                    if (q.Min > 0) { _il.Emit(OpCodes.Ldc_I4, q.Min); _il.Emit(OpCodes.Add); }
                    _il.Emit(OpCodes.Stloc, _locTmp2);

                    Label lblMaxOk = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldloc, _locTmp);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Ldloc, _locTextLen);
                    _il.Emit(OpCodes.Blt, lblMaxOk);
                    _il.Emit(OpCodes.Pop);
                    _il.Emit(OpCodes.Ldloc, _locTextLen);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Sub);
                    _il.MarkLabel(lblMaxOk);
                    _il.Emit(OpCodes.Stloc, _locTmp3);

                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locTmp2);
                    _il.Emit(OpCodes.Ldloc, _locTmp3);
                    _il.Emit(OpCodes.Ldc_I4, (int)stopChar);
                    _il.Emit(OpCodes.Call, s_lastIndexOfChar);
                    _il.Emit(OpCodes.Stloc, _locPos);

                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);

                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldloc, _locTmp2);
                    _il.Emit(OpCodes.Ble, lblNoMore);

                    EmitEnsureBt(5);
                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4, btId);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldloc, _locTmp2);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_2);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldc_I4, (int)stopChar);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_3);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_4);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldc_I4, BtGreedyUntilChar);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_5);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, _locBtTop!);

                    _il.MarkLabel(lblNoMore);
                    _il.MarkLabel(lblAfter);
                    return;
                }

                Label lblAfter2 = _il.DefineLabel();
                Label lblNoBt = _il.DefineLabel();
                int btId2 = RegisterBtTarget(lblAfter2);

                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Ldc_I4, q.Min);
                _il.Emit(OpCodes.Ble, lblNoBt);

                EmitEnsureBt(4);
                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4, btId2);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locPos);
                if (q.Min > 0) { _il.Emit(OpCodes.Ldc_I4, q.Min); _il.Emit(OpCodes.Add); }
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_2);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_3);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldc_I4, BtGreedyCharClass);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_4);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _locBtTop!);

                _il.MarkLabel(lblNoBt);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _locPos);
                _il.MarkLabel(lblAfter2);
                return;
            }
            else // NonGreedy (Lazy)
            {
                // LAZY-LOOP TARGET-SKIP OPTIMIZATION: if immediately followed by a known literal char `stopChar` (e.g. `.*?<`),
                // jump STRAIGHT to the next `stopChar` within [pos+min .. pos+run] via AVX2 IndexOf instead of stepping 1 char at a time!
                if (TryGetRequiredNextChar(nextNode, out char stopChar))
                {
                    Label lblAfter = _il.DefineLabel();
                    Label lblNoMore = _il.DefineLabel();
                    int btId = RegisterBtTarget(lblAfter);

                    // maxPos = pos + run -> _locTmp3
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldloc, _locTmp);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, _locTmp3); // maxPos

                    // minPos = pos + min -> _locTmp2
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    if (q.Min > 0) { _il.Emit(OpCodes.Ldc_I4, q.Min); _il.Emit(OpCodes.Add); }
                    _il.Emit(OpCodes.Stloc, _locTmp2); // minPos

                    // endExclusive = min(maxPos + 1, textLen) -> _locTmp
                    Label lblCapOk = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, _locTmp3);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Ldloc, _locTextLen);
                    _il.Emit(OpCodes.Ble, lblCapOk);
                    _il.Emit(OpCodes.Pop);
                    _il.Emit(OpCodes.Ldloc, _locTextLen);
                    _il.MarkLabel(lblCapOk);
                    _il.Emit(OpCodes.Stloc, _locTmp);

                    // firstHit = IndexOfChar(textRef, endExclusive, minPos, stopChar)
                    _il.Emit(OpCodes.Ldloc, _locTextRef);
                    _il.Emit(OpCodes.Ldloc, _locTmp);
                    _il.Emit(OpCodes.Ldloc, _locTmp2);
                    _il.Emit(OpCodes.Ldc_I4, (int)stopChar);
                    _il.Emit(OpCodes.Call, s_indexOfChar);
                    _il.Emit(OpCodes.Stloc, _locPos);

                    // If firstHit < 0: cannot possibly match stopChar -> Backtrack immediately!
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);

                    // If firstHit < maxPos: push BtLazyUntilChar [btId, maxPos, stopChar, firstHit + 1, BtLazyUntilChar]
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldloc, _locTmp3);
                    _il.Emit(OpCodes.Bge, lblNoMore);

                    EmitEnsureBt(5);
                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4, btId);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldloc, _locTmp3);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_2);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldc_I4, (int)stopChar);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_3);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_4);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldc_I4, BtLazyUntilChar);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_5);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, _locBtTop!);

                    _il.MarkLabel(lblNoMore);
                    _il.MarkLabel(lblAfter);
                    return;
                }

                // General lazy char-class loop
                {
                    Label lblAfter = _il.DefineLabel();
                    Label lblNoBt = _il.DefineLabel();
                    int btId = RegisterBtTarget(lblAfter);

                    _il.Emit(OpCodes.Ldloc, _locTmp);
                    _il.Emit(OpCodes.Ldc_I4, q.Min);
                    _il.Emit(OpCodes.Ble, lblNoBt);

                    EmitEnsureBt(4);
                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4, btId);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldloc, _locTmp);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_2);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldloc, _locPos);
                    _il.Emit(OpCodes.Ldc_I4, q.Min + 1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtRef!);
                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_3);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldc_I4, BtLazyCharClass);
                    _il.Emit(OpCodes.Stelem_I4);

                    _il.Emit(OpCodes.Ldloc, _locBtTop!);
                    _il.Emit(OpCodes.Ldc_I4_4);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, _locBtTop!);

                    _il.MarkLabel(lblNoBt);
                    if (q.Min > 0) EmitAdvancePos(q.Min);
                    _il.MarkLabel(lblAfter);
                    return;
                }
            }
        }

        // 1b. Unicode negated-BMP-non-surrogate quantifier (`.`, `[^/\s?#]`, `[^\s#]`, `[^u-z]` in /u mode!)
        CharClassNode? ucc = q.CaptureStart == 0 ? ExtractUnicodeNegatedFastClass(q.Body) : null;
        if (ucc is not null && q.QuantifierType != QuantifierType.NonGreedy
            && (q.Max == int.MaxValue ? q.Min <= 1 : q.Max <= 1024))
        {
            int ccIdx = AddCharClass(ucc);
            _il.Emit(OpCodes.Ldarg_S, (byte)4);
            _il.Emit(OpCodes.Ldfld, s_resCharClasses);
            _il.Emit(OpCodes.Ldc_I4, ccIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locTextLen);
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Ldc_I4, q.Min);
            _il.Emit(OpCodes.Ldc_I4, q.Max);
            _il.Emit(OpCodes.Ldloca, _locTmp2); // minEndPos
            _il.Emit(OpCodes.Call, s_countUnicodeNegated);
            _il.Emit(OpCodes.Stloc, _locTmp); // runLen

            _il.Emit(OpCodes.Ldloc, _locTmp);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Blt, _lblBacktrack);

            if (q.QuantifierType == QuantifierType.Possessive || q.Min == q.Max)
            {
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _locPos);
                return;
            }

            // Greedy target-skip via LastIndexOfChar when followed by a BMP literal char (e.g. `a.*a /u`!)
            if (TryGetRequiredNextChar(nextNode, out char stopChar))
            {
                Label lblAfter = _il.DefineLabel();
                Label lblNoMore = _il.DefineLabel();
                int btId = RegisterBtTarget(lblAfter);

                Label lblMaxOk = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Blt, lblMaxOk);
                _il.Emit(OpCodes.Pop);
                _il.Emit(OpCodes.Ldloc, _locTextLen);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Sub);
                _il.MarkLabel(lblMaxOk);
                _il.Emit(OpCodes.Stloc, _locTmp3);

                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locTmp2); // minEndPos
                _il.Emit(OpCodes.Ldloc, _locTmp3);
                _il.Emit(OpCodes.Ldc_I4, (int)stopChar);
                _il.Emit(OpCodes.Call, s_lastIndexOfChar);
                _il.Emit(OpCodes.Stloc, _locPos);

                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Blt, _lblBacktrack);

                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Ble, lblNoMore);

                EmitEnsureBt(5);
                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4, btId);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_2);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldc_I4, (int)stopChar);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_3);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_4);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldc_I4, BtGreedyUntilChar);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_5);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _locBtTop!);

                _il.MarkLabel(lblNoMore);
                _il.MarkLabel(lblAfter);
                return;
            }

            // General Greedy Unicode negated loop (e.g. `[^/\s?#]+[^\s?#]+`, `.{0,2}(Tom|...)`)
            {
                Label lblAfter = _il.DefineLabel();
                Label lblNoBt = _il.DefineLabel();
                int btId = RegisterBtTarget(lblAfter);

                _il.Emit(OpCodes.Ldloc, _locPos);
                _il.Emit(OpCodes.Ldloc, _locTmp);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _locTmp3);

                _il.Emit(OpCodes.Ldloc, _locTmp3);
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Ble, lblNoBt);

                EmitEnsureBt(4);
                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4, btId);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_2);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _locTextRef);
                _il.Emit(OpCodes.Ldloc, _locTmp2);
                _il.Emit(OpCodes.Ldloc, _locTmp3);
                _il.Emit(OpCodes.Call, s_stepBackUnicode);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtRef!);
                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_3);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldc_I4, BtGreedyUnicode);
                _il.Emit(OpCodes.Stelem_I4);

                _il.Emit(OpCodes.Ldloc, _locBtTop!);
                _il.Emit(OpCodes.Ldc_I4_4);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _locBtTop!);

                _il.MarkLabel(lblNoBt);
                _il.Emit(OpCodes.Ldloc, _locTmp3);
                _il.Emit(OpCodes.Stloc, _locPos);
                _il.MarkLabel(lblAfter);
                return;
            }
        }

        // 2. Simple optional `?` (min=0, max=1, non-empty body; captures automatically undone on backtrack via BtUndoCapture!)
        if (q.Min == 0 && q.Max == 1)
        {
            if (q.QuantifierType != QuantifierType.NonGreedy)
            {
                Label lblSkip = _il.DefineLabel();
                int btId = RegisterBtTarget(lblSkip);
                EmitPushBtJump(btId);
                EmitNode(q.Body, nextNode);
                _il.MarkLabel(lblSkip);
            }
            else
            {
                Label lblTry = _il.DefineLabel();
                Label lblAfter = _il.DefineLabel();
                int btId = RegisterBtTarget(lblTry);
                EmitPushBtJump(btId);
                _il.Emit(OpCodes.Br, lblAfter);
                _il.MarkLabel(lblTry);
                EmitNode(q.Body, nextNode);
                _il.MarkLabel(lblAfter);
            }
            return;
        }

        // 3. Small exact repetition `{n}`
        if (q.Min == q.Max && q.Min <= 8)
        {
            for (int i = 0; i < q.Min; i++)
            {
                if (i > 0 && q.CaptureStart > 0)
                {
                    for (int c = q.CaptureStart; c <= q.CaptureEnd; c++)
                    {
                        if (_needsBacktrack)
                        {
                            EmitSaveCaptureUndoOnly(c * 2);
                            EmitSaveCaptureUndoOnly(c * 2 + 1);
                        }
                        _il.Emit(OpCodes.Ldarg_3);
                        _il.Emit(OpCodes.Ldc_I4, c * 2);
                        _il.Emit(OpCodes.Ldc_I4_M1);
                        _il.Emit(OpCodes.Call, s_setIntSpanItem);
                        _il.Emit(OpCodes.Ldarg_3);
                        _il.Emit(OpCodes.Ldc_I4, c * 2 + 1);
                        _il.Emit(OpCodes.Ldc_I4_M1);
                        _il.Emit(OpCodes.Call, s_setIntSpanItem);
                    }
                }
                EmitNode(q.Body, i == q.Min - 1 ? nextNode : q.Body);
            }
            return;
        }

        // 4. Deterministic-body non-empty greedy/possessive quantifier (e.g., `(?:\s*\[)+`, `(?:[a-z0-9-]+\.)+`, `(?:ab)+`)
        if (q.CaptureStart == 0 && !q.Body.CanMatchEmpty
            && q.QuantifierType != QuantifierType.NonGreedy
            && IsPureDeterministic(q.Body))
        {
            EmitDeterministicBodyQuantifier(q, nextNode);
        }
    }

    private void EmitDeterministicBodyQuantifier(QuantifierNode q, RegExpNode? nextNode)
    {
        bool needBt = q.QuantifierType != QuantifierType.Possessive && q.Min != q.Max && nextNode is not null;
        bool trackCount = q.Min > 0 || q.Max != int.MaxValue;

        var locSavedPos = _il.DeclareLocal(typeof(int));
        LocalBuilder? locCount = trackCount ? _il.DeclareLocal(typeof(int)) : null;

        Label lblLoop = _il.DefineLabel();
        Label lblIterFail = _il.DefineLabel();
        Label lblLoopDone = _il.DefineLabel();
        Label lblAfter = _il.DefineLabel();
        int btIdAfter = needBt ? RegisterBtTarget(lblAfter) : -1;

        if (trackCount)
        {
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, locCount!);
        }

        _il.MarkLabel(lblLoop);
        if (q.Max != int.MaxValue)
        {
            _il.Emit(OpCodes.Ldloc, locCount!);
            _il.Emit(OpCodes.Ldc_I4, q.Max);
            _il.Emit(OpCodes.Bge, lblLoopDone);
        }

        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Stloc, locSavedPos);

        EmitDeterministicNode(q.Body, lblIterFail);

        if (needBt)
        {
            if (q.Min > 0)
            {
                Label lblSkipPush = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, locCount!);
                _il.Emit(OpCodes.Ldc_I4, q.Min);
                _il.Emit(OpCodes.Blt, lblSkipPush);
                EmitPushBtJumpWithPos(btIdAfter, locSavedPos);
                _il.MarkLabel(lblSkipPush);
            }
            else
            {
                EmitPushBtJumpWithPos(btIdAfter, locSavedPos);
            }
        }

        if (trackCount)
        {
            _il.Emit(OpCodes.Ldloc, locCount!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, locCount!);
        }

        _il.Emit(OpCodes.Br, lblLoop);

        _il.MarkLabel(lblIterFail);
        _il.Emit(OpCodes.Ldloc, locSavedPos);
        _il.Emit(OpCodes.Stloc, _locPos);

        _il.MarkLabel(lblLoopDone);
        if (q.Min > 0)
        {
            _il.Emit(OpCodes.Ldloc, locCount!);
            _il.Emit(OpCodes.Ldc_I4, q.Min);
            _il.Emit(OpCodes.Blt, _lblBacktrack);
        }

        _il.MarkLabel(lblAfter);
    }

    private void EmitInlineCountPrefixLoop(CharClassNode cc, LocalBuilder capLenLocal, LocalBuilder outRunLocal)
    {
        Label lblLoop = _il.DefineLabel();
        Label lblLoopEnd = _il.DefineLabel();
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Stloc, outRunLocal);

        _il.MarkLabel(lblLoop);
        _il.Emit(OpCodes.Ldloc, outRunLocal);
        _il.Emit(OpCodes.Ldloc, capLenLocal);
        _il.Emit(OpCodes.Bge, lblLoopEnd);

        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldloc, outRunLocal);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Call, s_readChar);
        _il.Emit(OpCodes.Stloc, _locChar);

        EmitInlineCharTest(cc, _locChar, lblLoopEnd);

        _il.Emit(OpCodes.Ldloc, outRunLocal);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, outRunLocal);
        _il.Emit(OpCodes.Br, lblLoop);

        _il.MarkLabel(lblLoopEnd);
    }

    /// <summary>
    /// Emits a zero-backtrack, SIMD-accelerated loop for disjoint alternations like JSON string `([^"\\]|\\.)*`!
    /// </summary>
    private void EmitDisjointAltLoop(int min, CharClassNode cc0, CharClassNode b1First, CharClassNode b1Second, int captureIndex)
    {
        // If outer pattern has backtrack points and we overwrite a capture group, push undo once before looping!
        if (captureIndex > 0 && _needsBacktrack)
        {
            EmitSaveCaptureUndoOnly(captureIndex * 2);
            EmitSaveCaptureUndoOnly(captureIndex * 2 + 1);
        }

        int cc0Idx = AddCharClass(cc0);
        Label lblLoop = _il.DefineLabel();
        Label lblDone = _il.DefineLabel();
        Label lblTryB1 = _il.DefineLabel();

        // Save startPos in _locTmp3 if min > 0
        if (min > 0)
        {
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Stloc, _locTmp3);
        }

        _il.MarkLabel(lblLoop);
        // avail = textLen - pos
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, _locTmp2); // avail
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ble, lblDone);

        // Adaptive short-run (<= 24) inline vs SIMD CountCharClassPrefix for cc0 (`[^"\\]`)!
        if (HasFastInlineCharTest(cc0))
        {
            Label lblUseSimd = _il.DefineLabel();
            Label lblHaveRun = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _locTmp2);
            _il.Emit(OpCodes.Ldc_I4, 24);
            _il.Emit(OpCodes.Bgt, lblUseSimd);
            EmitInlineCountPrefixLoop(cc0, _locTmp2, _locTmp);
            _il.Emit(OpCodes.Br, lblHaveRun);

            _il.MarkLabel(lblUseSimd);
            _il.Emit(OpCodes.Ldarg_S, (byte)4);
            _il.Emit(OpCodes.Ldfld, s_resCharClasses);
            _il.Emit(OpCodes.Ldc_I4, cc0Idx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Ldloc, _locTmp2);
            _il.Emit(OpCodes.Call, s_countCcPrefix);
            _il.Emit(OpCodes.Stloc, _locTmp);
            _il.MarkLabel(lblHaveRun);
        }
        else
        {
            _il.Emit(OpCodes.Ldarg_S, (byte)4);
            _il.Emit(OpCodes.Ldfld, s_resCharClasses);
            _il.Emit(OpCodes.Ldc_I4, cc0Idx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, _locTextRef);
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Ldloc, _locTmp2);
            _il.Emit(OpCodes.Call, s_countCcPrefix);
            _il.Emit(OpCodes.Stloc, _locTmp);
        }

        // If run > 0: pos += run; if (captureIndex > 0) set cap = (pos - 1, pos)
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Brfalse, lblTryB1);

        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldloc, _locTmp);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locPos);

        if (captureIndex > 0)
        {
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Stloc, _locTmp);
            EmitSetCaptureRegValue(captureIndex * 2, _locTmp);
            EmitSetCaptureRegValue(captureIndex * 2 + 1, _locPos);
        }

        // Now try branch1 (`\\.`) at pos: requires pos + 2 <= textLen!
        _il.MarkLabel(lblTryB1);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Bgt, lblDone);

        // Check b1First at pos
        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Call, s_readChar);
        _il.Emit(OpCodes.Stloc, _locChar);
        EmitInlineCharTest(b1First, _locChar, lblDone);

        // Check b1Second at pos + 1
        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Call, s_readChar);
        _il.Emit(OpCodes.Stloc, _locChar);
        EmitInlineCharTest(b1Second, _locChar, lblDone);

        // Matched branch1!
        if (captureIndex > 0)
        {
            EmitSetCaptureRegValue(captureIndex * 2, _locPos);
        }
        EmitAdvancePos(2);
        if (captureIndex > 0)
        {
            EmitSetCaptureRegValue(captureIndex * 2 + 1, _locPos);
        }
        _il.Emit(OpCodes.Br, lblLoop);

        _il.MarkLabel(lblDone);
        if (min > 0)
        {
            _il.Emit(OpCodes.Ldloc, _locPos);
            _il.Emit(OpCodes.Ldloc, _locTmp3);
            _il.Emit(OpCodes.Beq, _lblBacktrack);
        }
    }

    private void EmitBackReference(BackReferenceNode br)
    {
        int brIdx = _backRefs.Count;
        _backRefs.Add(new BackRefInfo(br.CaptureIndices, br.IgnoreCase, br.UnicodeMode));

        _il.Emit(OpCodes.Ldloc, _locTextRef);
        _il.Emit(OpCodes.Ldloc, _locTextLen);
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldarg_3);
        _il.Emit(OpCodes.Ldarg_S, (byte)4);
        _il.Emit(OpCodes.Ldfld, s_resBackRefs);
        _il.Emit(OpCodes.Ldc_I4, brIdx);
        _il.Emit(OpCodes.Ldelem, typeof(BackRefInfo));
        _il.Emit(OpCodes.Call, s_matchBackRef);
        _il.Emit(OpCodes.Dup);
        _il.Emit(OpCodes.Stloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Blt, _lblBacktrack);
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
        if (body is CharClassNode cc && cc.GetCompiled().CanStepBmpFast)
            return cc;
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

    private int AddAsciiTable(CharClassNode cc)
    {
        var tbl = cc.GetCompiled().GetAsciiLookupTable();
        for (int i = 0; i < _asciiTables.Count; i++)
            if (ReferenceEquals(_asciiTables[i], tbl)) return i;
        int idx = _asciiTables.Count;
        _asciiTables.Add(tbl);
        return idx;
    }

    private int AddCharClass(CharClassNode cc)
    {
        int idx = _charClasses.Count;
        _charClasses.Add(cc.GetCompiled());
        return idx;
    }

    private void EmitPosPlusOffset(int offset)
    {
        _il.Emit(OpCodes.Ldloc, _locPos);
        if (offset > 0)
        {
            _il.Emit(OpCodes.Ldc_I4, offset);
            _il.Emit(OpCodes.Add);
        }
    }

    private void EmitAdvancePos(int delta)
    {
        _il.Emit(OpCodes.Ldloc, _locPos);
        _il.Emit(OpCodes.Ldc_I4, delta);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, _locPos);
    }
}
