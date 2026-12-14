using Regine.Unicode;

namespace Regine.Ast;

public enum RegExpNodeKind : byte
{
    Empty,
    Atom,
    CharClass,
    Sequence,
    Alternative,
    Quantifier,
    Capture,
    Assertion,
    Lookaround,
    BackReference,
}

public enum QuantifierType : byte
{
    Greedy = 0,
    NonGreedy = 1,
    Possessive = 2, // Internal optimization: auto-atomic (no backtracking needed!)
}

public enum AssertionKind : byte
{
    StartOfInput,   // ^ (non-multiline)
    EndOfInput,     // $ (non-multiline)
    StartOfLine,    // ^ (multiline)
    EndOfLine,      // $ (multiline)
    WordBoundary,   // \b
    NonWordBoundary // \B
}

public abstract class RegExpNode
{
    public abstract RegExpNodeKind Kind { get; }

    // Computed during static analysis
    public int MinLength { get; set; }
    public int MaxLength { get; set; } = int.MaxValue;
    public bool CanMatchEmpty => MinLength == 0;
    public bool IsFixedLength => MinLength == MaxLength;
}

public sealed class EmptyNode : RegExpNode
{
    public static readonly EmptyNode Instance = new();
    private EmptyNode() { MinLength = 0; MaxLength = 0; }
    public override RegExpNodeKind Kind => RegExpNodeKind.Empty;
}

/// <summary>
/// Contiguous literal string of UTF-16 code units (or code points in u/v mode).
/// </summary>
public sealed class AtomNode : RegExpNode
{
    public string Text { get; }
    public bool IgnoreCase { get; }
    public bool UnicodeMode { get; }
    public bool IsAsciiOnly { get; }
    /// <summary>
    /// True if in u/v mode and the atom begins or ends with a lone surrogate (requires surrogate-pair boundary checks).
    /// </summary>
    public bool HasLoneSurrogate { get; }

    public AtomNode(string text, bool ignoreCase, bool unicodeMode)
    {
        Text = text;
        IgnoreCase = ignoreCase;
        UnicodeMode = unicodeMode;
        MinLength = text.Length;
        MaxLength = text.Length;

        bool ascii = true;
        bool loneSurrogate = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c > 0x7F)
            {
                ascii = false;
                if (unicodeMode)
                {
                    if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
                        else loneSurrogate = true;
                    }
                    else if (char.IsLowSurrogate(c))
                    {
                        loneSurrogate = true;
                    }
                }
            }
        }
        IsAsciiOnly = ascii;
        HasLoneSurrogate = loneSurrogate;
    }

    public override RegExpNodeKind Kind => RegExpNodeKind.Atom;
}

/// <summary>
/// Canonicalized character class with sorted disjoint inclusive ranges.
/// Ranges are ALREADY case-folded and ALREADY complemented if the original class was negated!
/// (Normalized positive ranges simplify all downstream intersection, disjointness, SIMD, and DFA algorithms!)
/// </summary>
public sealed class CharClassNode : RegExpNode
{
    /// <summary>
    /// Positive sorted disjoint ranges of matching code points (0..0xFFFF in legacy mode, 0..0x10FFFF in u/v mode).
    /// </summary>
    public CodePointRange[] Ranges { get; }
    public bool UnicodeMode { get; }
    public bool IsAsciiOnly { get; }
    public bool HasAstral { get; }
    public bool HasBmp { get; }
    public bool MatchesSurrogates { get; }
    public ulong AsciiBitmapLo { get; }
    public ulong AsciiBitmapHi { get; }
    public bool IsDotAllAny { get; }
    public bool IsDotNonNewline { get; }

    /// <summary>
    /// Original un-complemented BMP-only hint for fast negated SIMD scanning (e.g., [^"]+ -> scan for '"').
    /// Null if not cheaply representable as a small negated set.
    /// </summary>
    public CodePointRange[]? ComplementRanges { get; }

    public CharClassNode(CodePointRange[] positiveRanges, bool unicodeMode)
    {
        Ranges = positiveRanges;
        UnicodeMode = unicodeMode;
        IsAsciiOnly = CodePointRangeOps.IsAsciiOnly(positiveRanges);
        HasAstral = unicodeMode && CodePointRangeOps.HasAstral(positiveRanges);
        HasBmp = positiveRanges.Length > 0 && positiveRanges[0].Start <= 0xFFFF;

        bool matchesSurr = false;
        if (unicodeMode)
        {
            for (int i = 0; i < positiveRanges.Length; i++)
            {
                if (positiveRanges[i].Start <= 0xDFFF && positiveRanges[i].End >= 0xD800)
                {
                    matchesSurr = true;
                    break;
                }
            }
        }
        MatchesSurrogates = matchesSurr;

        CodePointRangeOps.BuildAsciiBitmap(positiveRanges, out ulong lo, out ulong hi);
        AsciiBitmapLo = lo;
        AsciiBitmapHi = hi;

        int maxCp = unicodeMode ? CodePointRangeOps.MaxUnicode : CodePointRangeOps.MaxBmp;
        IsDotAllAny = positiveRanges.Length == 1 && positiveRanges[0].Start == 0 && positiveRanges[0].End == maxCp;
        IsDotNonNewline = !IsDotAllAny && CodePointRangeOps.SequenceEqual(positiveRanges, unicodeMode ? UnicodeData.DotUnicode : UnicodeData.DotBmp);

        // Compute complement ranges if the class covers a huge portion of the alphabet (like [^\n] or [^"])
        // This lets SIMD use IndexOfAny(excluded) instead of testing inclusion!
        if (!IsDotAllAny && positiveRanges.Length > 0 && positiveRanges[^1].End == maxCp)
        {
            var comp = CodePointRangeOps.Complement(positiveRanges, maxCp);
            if (comp.Length <= 8 && CodePointRangeOps.TotalCount(comp) <= 64)
            {
                ComplementRanges = comp;
            }
        }

        if (positiveRanges.Length == 0)
        {
            MinLength = 0;
            MaxLength = 0;
        }
        else if (HasAstral && !HasBmp)
        {
            MinLength = 2;
            MaxLength = 2;
        }
        else if (HasAstral)
        {
            MinLength = 1;
            MaxLength = 2;
        }
        else
        {
            MinLength = 1;
            MaxLength = 1;
        }
    }

    public bool IsEmpty => Ranges.Length == 0;

    private Simd.SimdScanners.CompiledCharClass? _compiled;
    public Simd.SimdScanners.CompiledCharClass GetCompiled() =>
        _compiled ??= new Simd.SimdScanners.CompiledCharClass(Ranges, UnicodeMode, ComplementRanges);

    public override RegExpNodeKind Kind => RegExpNodeKind.CharClass;
}

public sealed class SequenceNode : RegExpNode
{
    public RegExpNode[] Items { get; }
    public SequenceNode(RegExpNode[] items) => Items = items;
    public override RegExpNodeKind Kind => RegExpNodeKind.Sequence;
}

public sealed class AlternativeNode : RegExpNode
{
    public RegExpNode[] Branches { get; }
    public AlternativeNode(RegExpNode[] branches) => Branches = branches;
    public override RegExpNodeKind Kind => RegExpNodeKind.Alternative;
}

public sealed class QuantifierNode : RegExpNode
{
    public RegExpNode Body { get; set; }
    public int Min { get; }
    public int Max { get; } // int.MaxValue = infinity
    public QuantifierType QuantifierType { get; set; }
    /// <summary>
    /// 1-based inclusive range [CaptureStart..CaptureEnd] of captures inside Body that must be reset on each iteration.
    /// CaptureStart == 0 if Body contains no captures.
    /// </summary>
    public int CaptureStart { get; set; }
    public int CaptureEnd { get; set; }

    public QuantifierNode(RegExpNode body, int min, int max, QuantifierType type)
    {
        Body = body;
        Min = min;
        Max = max;
        QuantifierType = type;
    }

    public override RegExpNodeKind Kind => RegExpNodeKind.Quantifier;
}

public sealed class CaptureNode : RegExpNode
{
    public RegExpNode Body { get; set; }
    public int Index { get; } // 1-based capture index
    public string? Name { get; }

    public CaptureNode(RegExpNode body, int index, string? name = null)
    {
        Body = body;
        Index = index;
        Name = name;
    }

    public override RegExpNodeKind Kind => RegExpNodeKind.Capture;
}

public sealed class AssertionNode : RegExpNode
{
    public AssertionKind AssertionKind { get; }
    public bool UnicodeIgnoreCase { get; }

    public AssertionNode(AssertionKind kind, bool unicodeIgnoreCase = false)
    {
        AssertionKind = kind;
        UnicodeIgnoreCase = unicodeIgnoreCase;
        MinLength = 0;
        MaxLength = 0;
    }

    public override RegExpNodeKind Kind => RegExpNodeKind.Assertion;
}

public sealed class LookaroundNode : RegExpNode
{
    public RegExpNode Body { get; set; }
    public bool IsPositive { get; }
    public bool IsLookbehind { get; }
    public int CaptureStart { get; set; }
    public int CaptureEnd { get; set; }

    public LookaroundNode(RegExpNode body, bool isPositive, bool isLookbehind)
    {
        Body = body;
        IsPositive = isPositive;
        IsLookbehind = isLookbehind;
        MinLength = 0;
        MaxLength = 0;
    }

    public override RegExpNodeKind Kind => RegExpNodeKind.Lookaround;
}

public sealed class BackReferenceNode : RegExpNode
{
    /// <summary>
    /// 1-based capture indices referenced. Length is 1 for numeric refs and unique named refs;
    /// >1 for ES2025 duplicate named capture groups across alternatives.
    /// </summary>
    public int[] CaptureIndices { get; set; }
    public string? Name { get; }
    public bool IgnoreCase { get; }
    public bool UnicodeMode { get; }

    public BackReferenceNode(int[] indices, string? name, bool ignoreCase, bool unicodeMode)
    {
        CaptureIndices = indices;
        Name = name;
        IgnoreCase = ignoreCase;
        UnicodeMode = unicodeMode;
        MinLength = 0;
        MaxLength = int.MaxValue;
    }

    public override RegExpNodeKind Kind => RegExpNodeKind.BackReference;
}

/// <summary>
/// Complete parsed result from <see cref="Parser.RegExpParser"/>.
/// </summary>
public sealed class ParsedRegExp
{
    public required RegExpNode Root { get; init; }
    public required RegExpFlags Flags { get; init; }
    public required int CaptureCount { get; init; }
    /// <summary>
    /// Map from capture group name -> array of 1-based capture indices (multiple for ES2025 duplicate named groups).
    /// Null if pattern has no named captures.
    /// </summary>
    public Dictionary<string, int[]>? NamedCaptures { get; init; }
    /// <summary>
    /// Ordered list of distinct group names in order of first appearance (for JS `groups` property ordering).
    /// </summary>
    public string[]? CaptureGroupNames { get; init; }
    /// <summary>
    /// Per-capture-index name (length = CaptureCount + 1, index 0 is null).
    /// </summary>
    public string?[]? CaptureNamesByIndex { get; init; }
}
