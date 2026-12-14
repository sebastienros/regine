using Regine.Analysis;
using Regine.Simd;

namespace Regine.Bytecode;

public enum OpCode : int
{
    Success = 0,
    Fail = 1,
    Jump = 2,                     // [targetIp]
    PushBacktrack = 3,            // [targetIp]

    // Character / Literal matching (Forward)
    MatchChar = 10,               // [charCode]
    MatchLiteral = 11,            // [litIdx]
    MatchLiteralAsciiIC = 12,     // [asciiIcIdx]
    MatchLiteralGeneral = 13,     // [litIdx, flagsBitmask: bit0=ignoreCase, bit1=unicode, bit2=hasLoneSurrogate]
    MatchCharClass = 14,          // [ccIdx]

    // Character / Literal matching (Backward — for Lookbehind!)
    MatchCharBackward = 20,           // [charCode]
    MatchLiteralBackward = 21,        // [litIdx]
    MatchLiteralAsciiICBackward = 22, // [asciiIcIdx]
    MatchLiteralGeneralBackward = 23, // [litIdx, flagsBitmask]
    MatchCharClassBackward = 24,      // [ccIdx]

    // SIMD-Accelerated Loop Super-Instructions (Forward BMP/ASCII & Unicode Negated)
    AtomicLoopCharClass = 30,       // [ccIdx, min, max]
    GreedyLoopCharClass = 31,       // [ccIdx, min, max, afterIp]
    LazyLoopCharClass = 32,         // [ccIdx, min, max, afterIp]
    DisjointAltLoop = 33,           // [cc0Idx, b1FirstIdx, b1SecondIdx, min, capIndex]
    LazyLoopUntilChar = 34,         // [ccIdx, min, max, stopChar, afterIp]
    GreedyLoopUntilChar = 35,       // [ccIdx, min, max, stopChar, afterIp]
    AtomicLoopUnicodeNegated = 36,  // [ccIdx, min, max]
    GreedyLoopUnicodeNegated = 37,  // [ccIdx, min, max, afterIp]

    // Assertions (including zero-recursion inline lookarounds!)
    AssertStartOfInput = 40,
    AssertEndOfInput = 41,
    AssertStartOfLine = 42,
    AssertEndOfLine = 43,
    AssertWordBoundary = 44,        // [unicodeIgnoreCase: 0 or 1]
    AssertNonWordBoundary = 45,     // [unicodeIgnoreCase: 0 or 1]
    AssertLookbehindChar = 46,      // [charCode, isPositive]
    AssertLookbehindLiteral = 47,   // [litIdx, isPositive]
    AssertLookaheadChar = 48,       // [charCode, isPositive]
    AssertLookaheadLiteral = 49,    // [litIdx, isPositive]

    // Captures & Loop Registers
    SetCaptureRegister = 50,      // [regIdx]  (sets registers[regIdx] = pos, pushing undo entry)
    ResetCaptureRange = 51,       // [startCap1Based, endCap1Based]
    SetLoopReg = 52,              // [loopRegIdx, value]
    SetLoopRegToPos = 53,         // [loopRegIdx]
    IncLoopReg = 54,              // [loopRegIdx]
    JumpIfLoopRegLt = 55,         // [loopRegIdx, limit, targetIp]
    JumpIfLoopRegGe = 56,         // [loopRegIdx, limit, targetIp]
    FailIfPosEqualsLoopReg = 57,  // [loopRegIdx]
    CheckEmptyLoop = 58,          // [iterRegIdx, min, emptyPosRegIdx] (fail if loopRegs[iterReg] >= min && pos == loopRegs[emptyPosReg])

    // Backreferences (Forward & Backward)
    MatchBackRef = 60,            // [backRefIdx, direction: 1 or -1]

    // Lookaround (sub-execution at current pos without advancing pos)
    RunLookaround = 70,           // [isPositive: 0/1, capStart, capEnd, bodyStartIp, afterIp]
}

public readonly record struct BackRefInfo(int[] CaptureIndices, bool IgnoreCase, bool UnicodeMode);

public enum MatchStatus : byte
{
    NoMatch = 0,
    Matched = 1,
    BacktrackLimitExceeded = 2,
    TimedOut = 3,
}

/// <summary>
/// Immutable compiled Irregexp bytecode program (shared across threads, zero mutable state!).
/// </summary>
public sealed class BytecodeProgram
{
    public required int[] Code { get; init; }
    public required string[] Literals { get; init; }
    public required SimdScanners.AsciiIgnoreCaseLiteral[] AsciiIcLiterals { get; init; }
    public required SimdScanners.CompiledCharClass[] CharClasses { get; init; }
    public required BackRefInfo[] BackRefs { get; init; }
    public required int CaptureCount { get; init; }
    public required int LoopRegCount { get; init; }
    public required int MinMatchLength { get; init; }
    public required bool UnicodeMode { get; init; }
    public required Prefilter Prefilter { get; init; }
    /// <summary>
    /// True when the program uses only straight-line deterministic opcodes (zero backtracking, zero loop registers,
    /// zero jumps), enabling the zero-stackalloc, zero-try/finally deterministic fast VM path.
    /// </summary>
    public bool IsDeterministic { get; init; }
    /// <summary>
    /// True when <see cref="IsDeterministic"/> is true and every capture register (2..capRegsLen-1) is
    /// unconditionally written before <see cref="OpCode.Success"/>, allowing callers to skip per-candidate -1 fills.
    /// </summary>
    public bool AllCapturesUnconditional { get; init; }
}
