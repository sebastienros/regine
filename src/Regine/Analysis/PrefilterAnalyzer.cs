using System.Buffers;
using System.Runtime.CompilerServices;
using Regine.Ast;
using Regine.Simd;
using Regine.Unicode;

namespace Regine.Analysis;

public enum PrefilterKind : byte
{
    None = 0,
    StartAnchor,                 // ^ (non-multiline)
    MultilineStartAnchor,        // ^ with /m -> startIndex, then after each line terminator via SIMD
    LeadingLiteral,              // Exact literal at offset 0 (case-sensitive)
    LeadingLiteralIgnoreCase,    // BMP literal at offset 0 (case-insensitive 2-anchor AVX2 SIMD, supports /i & /ui!)
    LeadingMultiLiteral,         // Top-level alternation of literals -> AVX2 UTF-16 Teddy (CS or /i, ASCII/Cyrillic/CJK!)
    LeadingCharClass,            // First character class -> AVX2 / SearchValues<char> / PSHUFB SIMD
    FixedDistanceLiteral,        // Required literal at fixed offset d > 0 (e.g. '-' at offset 4, 'shing' at offset 1)
    FixedDistanceCharClass,      // Rarest char class at fixed offset d > 0
    InnerLiteralWithPrefixClass, // 1 or 2 prefix char-class runs + required inner literal (Email `@`, URI `://`, IPv4 `.`, `\w+\s+Holmes`, `[a-zA-Z]+ing`, `\b\w+n\b`)
    LookbehindLiteral,           // Positive fixed-literal lookbehind at start: `(?<=$)\d+` -> AVX2 IndexOf('$') + 1!
    BoundedInnerLiteral,         // Bounded-length prefix (minBack..maxBack) + required literal (e.g. `[a-q][^u-z]{13}x`, `\s[a-zA-Z]{0,12}ing\s`)
    BoundedInnerMultiLiteral,    // Bounded-length prefix (minBack..maxBack) + required multi-literal Teddy (e.g. `.{0,2}(Tom|Sawyer|...)`, `([A-Za-z]awyer|[A-Za-z]inn)\s`)
}

/// <summary>
/// Precomputed SIMD prefilter for rapidly skipping non-matching regions of the haystack.
/// </summary>
public sealed class Prefilter
{
    public static readonly Prefilter None = new() { Kind = PrefilterKind.None };

    public required PrefilterKind Kind { get; init; }
    public string? Literal { get; init; }
    public SimdScanners.UnicodeIgnoreCaseLiteral? IgnoreCaseLiteral { get; init; }
    public TeddyScanner? MultiLiteralTeddy { get; init; }
    public SimdScanners.CompiledCharClass? CharClass { get; init; }
    public int FixedOffset { get; init; }

    // For InnerLiteralWithPrefixClass (1 or 2 prefix classes, e.g. Email, URI, IPv4, `\w+\s+Holmes`, `[a-zA-Z]+ing`, `\b\w+n\b`)
    public SimdScanners.CompiledCharClass? PrefixLoopClass { get; init; }
    public CharClassNode? PrefixLoopCharClassNode { get; init; }
    public int PrefixLoopMin { get; init; }
    public int PrefixLoopMax { get; init; }
    public SimdScanners.CompiledCharClass? PrefixLoopClass2 { get; init; } // Closer to literal when 2-stage (e.g. `\s+` in `\w+\s+Holmes`)
    public int PrefixLoopMin2 { get; init; }
    public int PrefixLoopMax2 { get; init; }
    public bool SkipPastInnerLiteralOnFail { get; init; }
    public bool RequireTrailingAsciiNonWord { get; init; }

    // For BoundedInnerLiteral / BoundedInnerMultiLiteral
    public int MinBack { get; init; }
    public int MaxBack { get; init; }
    public int FixedCodePointBack { get; init; } // > 0 when prefix is exact N code points in /u mode (e.g. `[a-q][^u-z]{13}x` -> 14!)
    public SimdScanners.CompiledCharClass? TrailingRequiredClass { get; init; }
    // For LeadingCharClass when non-multiline ^ appears in a leading alternation (e.g. `(?:^|:|,)`)
    public bool AllowPositionZero { get; init; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int FindNextCandidate(ReadOnlySpan<char> text, int pos, int minMatchLen, out int failAdvanceTo)
    {
        int len = text.Length;
        failAdvanceTo = pos + 1;
        if (pos + minMatchLen > len) return -1;

        switch (Kind)
        {
            case PrefilterKind.None:
                return pos;

            case PrefilterKind.StartAnchor:
                failAdvanceTo = len + 1;
                return pos == 0 ? 0 : -1;

            case PrefilterKind.MultilineStartAnchor:
                if (pos == 0) return 0;
                if (UnicodeData.IsLineTerminator(text[pos - 1])) return pos;
                {
                    int idx = SimdScanners.IndexOfLineTerminator(text.Slice(pos));
                    if (idx < 0) return -1;
                    int next = pos + idx + 1;
                    failAdvanceTo = next + 1;
                    return next + minMatchLen <= len ? next : -1;
                }

            case PrefilterKind.LeadingLiteral:
                {
                    string lit = Literal!;
                    int idx = lit.Length == 1
                        ? text.Slice(pos).IndexOf(lit[0])
                        : SimdScanners.IndexOfLiteralFast(text.Slice(pos), lit);
                    if (idx < 0) return -1;
                    int cand = pos + idx;
                    failAdvanceTo = cand + 1;
                    return cand + minMatchLen <= len ? cand : -1;
                }

            case PrefilterKind.LeadingLiteralIgnoreCase:
                {
                    int idx = SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(pos), IgnoreCaseLiteral!);
                    if (idx < 0) return -1;
                    int cand = pos + idx;
                    failAdvanceTo = cand + 1;
                    return cand + minMatchLen <= len ? cand : -1;
                }

            case PrefilterKind.LeadingMultiLiteral:
                {
                    int idx = MultiLiteralTeddy!.IndexOfAny(text.Slice(pos), out _);
                    if (idx < 0) return -1;
                    int cand = pos + idx;
                    failAdvanceTo = cand + 1;
                    return cand + minMatchLen <= len ? cand : -1;
                }

            case PrefilterKind.LeadingCharClass:
                {
                    if (pos == 0 && AllowPositionZero)
                    {
                        failAdvanceTo = 1;
                        return 0;
                    }
                    int idx = CharClass!.IndexOfMatch(text.Slice(pos));
                    if (idx < 0) return -1;
                    int cand = pos + idx;
                    failAdvanceTo = cand + 1;
                    return cand + minMatchLen <= len ? cand : -1;
                }

            case PrefilterKind.FixedDistanceLiteral:
                {
                    int searchFrom = pos + FixedOffset;
                    if (searchFrom >= len) return -1;
                    int idx = IgnoreCaseLiteral is not null
                        ? SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(searchFrom), IgnoreCaseLiteral)
                        : (Literal!.Length == 1
                            ? text.Slice(searchFrom).IndexOf(Literal[0])
                            : SimdScanners.IndexOfLiteralFast(text.Slice(searchFrom), Literal));
                    if (idx < 0) return -1;
                    int cand = searchFrom + idx - FixedOffset;
                    failAdvanceTo = cand + 1;
                    return cand + minMatchLen <= len ? cand : -1;
                }

            case PrefilterKind.FixedDistanceCharClass:
                {
                    int searchFrom = pos + FixedOffset;
                    if (searchFrom >= len) return -1;
                    int idx = CharClass!.IndexOfMatch(text.Slice(searchFrom));
                    if (idx < 0) return -1;
                    int cand = searchFrom + idx - FixedOffset;
                    failAdvanceTo = cand + 1;
                    return cand + minMatchLen <= len ? cand : -1;
                }

            case PrefilterKind.LookbehindLiteral:
                {
                    string lit = Literal!;
                    int litLen = lit.Length;
                    int searchFrom = pos >= litLen ? pos - litLen : 0;
                    if (searchFrom + litLen + minMatchLen > len) return -1;
                    int idx = IgnoreCaseLiteral is not null
                        ? SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(searchFrom), IgnoreCaseLiteral)
                        : (litLen == 1
                            ? text.Slice(searchFrom).IndexOf(lit[0])
                            : SimdScanners.IndexOfLiteralFast(text.Slice(searchFrom), lit));
                    if (idx < 0) return -1;
                    int cand = searchFrom + idx + litLen;
                    failAdvanceTo = cand + 1;
                    return cand + minMatchLen <= len ? cand : -1;
                }

            case PrefilterKind.InnerLiteralWithPrefixClass:
                return FindNextInnerLiteralWithPrefix(text, pos, minMatchLen, out failAdvanceTo);

            case PrefilterKind.BoundedInnerLiteral:
                return FindNextBoundedInnerLiteral(text, pos, minMatchLen, out failAdvanceTo);

            case PrefilterKind.BoundedInnerMultiLiteral:
                return FindNextBoundedInnerMultiLiteral(text, pos, minMatchLen, out failAdvanceTo);

            default:
                return pos;
        }
    }

    private int FindNextInnerLiteralWithPrefix(ReadOnlySpan<char> text, int pos, int minMatchLen, out int failAdvanceTo)
    {
        int len = text.Length;
        int pMin = PrefixLoopMin;
        int pMax = PrefixLoopMax;
        var pClass = PrefixLoopClass!;
        var pClass2 = PrefixLoopClass2;
        int pMin2 = PrefixLoopMin2;
        int pMax2 = PrefixLoopMax2;
        string lit = Literal!;
        int litLen = lit.Length;
        bool singleCharLit = IgnoreCaseLiteral is null && litLen == 1;
        char litCh = singleCharLit ? lit[0] : '\0';
        int litSearchStart = pos + pMin + pMin2;
        failAdvanceTo = pos + 1;

        while (litSearchStart < len)
        {
            int idx = singleCharLit
                ? text.Slice(litSearchStart).IndexOf(litCh)
                : (IgnoreCaseLiteral is not null
                    ? SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(litSearchStart), IgnoreCaseLiteral)
                    : SimdScanners.IndexOfLiteralFast(text.Slice(litSearchStart), lit));
            if (idx < 0) return -1;

            int litPos = litSearchStart + idx;

            if (RequireTrailingAsciiNonWord)
            {
                int afterLit = litPos + litLen;
                if (afterLit < len && UnicodeData.IsAsciiWordChar(text[afterLit]))
                {
                    litSearchStart = litPos + 1;
                    continue;
                }
            }

            if (pClass2 is not null)
            {
                // 2-stage reverse walk: walk back over pClass2 (e.g. `\s+`), then over pClass (e.g. `\w+`)!
                int minMid = pMax2 == int.MaxValue ? pos + pMin : Math.Max(pos + pMin, litPos - pMax2);
                int mid = litPos;
                while (mid > minMid && pClass2.MatchesBmp(text[mid - 1])) mid--;
                if (litPos - mid < pMin2)
                {
                    litSearchStart = litPos + 1;
                    continue;
                }

                int minStart = pMax == int.MaxValue ? pos : Math.Max(pos, mid - pMax);
                int cur = mid;
                while (cur > minStart && pClass.MatchesBmp(text[cur - 1])) cur--;
                if (mid - cur >= pMin)
                {
                    failAdvanceTo = SkipPastInnerLiteralOnFail ? litPos + 1 : cur + 1;
                    if (cur + minMatchLen <= len) return cur;
                    return -1;
                }
            }
            else
            {
                int minPossibleStart = pMax == int.MaxValue ? pos : Math.Max(pos, litPos - pMax);
                int cur = litPos;
                while (cur > minPossibleStart && pClass.MatchesBmp(text[cur - 1]))
                {
                    cur--;
                }

                if (litPos - cur >= pMin)
                {
                    failAdvanceTo = SkipPastInnerLiteralOnFail ? litPos + 1 : cur + 1;
                    if (cur + minMatchLen <= len) return cur;
                    return -1;
                }
            }

            litSearchStart = litPos + 1;
        }

        return -1;
    }

    private int FindNextBoundedInnerLiteral(ReadOnlySpan<char> text, int pos, int minMatchLen, out int failAdvanceTo)
    {
        int len = text.Length;
        string lit = Literal!;
        int litLen = lit.Length;
        bool singleCharLit = IgnoreCaseLiteral is null && litLen == 1;
        char litCh = singleCharLit ? lit[0] : '\0';
        int minBack = MinBack;
        int maxBack = MaxBack;
        int fixedCpBack = FixedCodePointBack;
        var trailingClass = TrailingRequiredClass;
        int searchFrom = pos + minBack;
        failAdvanceTo = pos + 1;

        while (searchFrom < len)
        {
            int idx = singleCharLit
                ? text.Slice(searchFrom).IndexOf(litCh)
                : (IgnoreCaseLiteral is not null
                    ? SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(searchFrom), IgnoreCaseLiteral)
                    : SimdScanners.IndexOfLiteralFast(text.Slice(searchFrom), lit));
            if (idx < 0) return -1;

            int hit = searchFrom + idx;

            if (trailingClass is not null)
            {
                int after = hit + litLen;
                if (after >= len || !trailingClass.MatchesBmp(text[after]))
                {
                    searchFrom = hit + 1;
                    continue;
                }
            }

            if (fixedCpBack > 0)
            {
                // Exact surrogate-aware walk back of `fixedCpBack` code points (e.g., `[a-q][^u-z]{13}x` -> exact single cand!)
                int cur = hit;
                int remaining = fixedCpBack;
                while (remaining > 0 && cur > pos)
                {
                    cur--;
                    if (cur > pos && char.IsLowSurrogate(text[cur]) && char.IsHighSurrogate(text[cur - 1]))
                        cur--;
                    remaining--;
                }
                if (remaining == 0)
                {
                    // Skip straight past this hit if the single exact candidate fails!
                    int nextMinCand = hit + 1 - minBack;
                    failAdvanceTo = Math.Max(cur + 1, nextMinCand);
                    return cur + minMatchLen <= len ? cur : -1;
                }
                searchFrom = hit + 1;
                continue;
            }

            int cand = Math.Max(pos, hit - maxBack);
            if (cand + minMatchLen > len) return -1;
            failAdvanceTo = cand + 1;
            return cand;
        }

        return -1;
    }

    private int FindNextBoundedInnerMultiLiteral(ReadOnlySpan<char> text, int pos, int minMatchLen, out int failAdvanceTo)
    {
        int len = text.Length;
        int minBack = MinBack;
        int maxBack = MaxBack;
        int searchFrom = pos + minBack;
        failAdvanceTo = pos + 1;

        if (searchFrom >= len) return -1;

        int idx = MultiLiteralTeddy!.IndexOfAny(text.Slice(searchFrom), out _);
        if (idx < 0) return -1;

        int hit = searchFrom + idx;
        int cand = Math.Max(pos, hit - maxBack);
        if (cand + minMatchLen > len) return -1;
        failAdvanceTo = cand + 1;
        return cand;
    }
}

/// <summary>
/// Extracts the highest-throughput SIMD prefilter from an optimized RegExp AST.
/// </summary>
public static class PrefilterAnalyzer
{
    public static Prefilter Extract(
        RegExpNode root,
        RegExpFlags flags,
        bool isStartAnchored,
        bool isMultilineStartAnchored,
        bool hasBackreferences = false,
        bool hasLookbehind = false)
    {
        if ((flags & RegExpFlags.Sticky) != 0)
            return Prefilter.None;

        if (isStartAnchored)
            return new Prefilter { Kind = PrefilterKind.StartAnchor };

        if (isMultilineStartAnchored)
            return new Prefilter { Kind = PrefilterKind.MultilineStartAnchor };

        bool unicodeMode = flags.IsUnicodeMode();

        // 0. Check for positive fixed-literal Lookbehind at the very start (e.g. `(?<=\$)\d+` -> AVX2 IndexOf('$') + 1!)
        if (TryExtractLeadingLookbehindLiteral(root, out var lbPrefilter))
        {
            return lbPrefilter!;
        }

        // 1. Check for leading literal (length >= 2)
        if (TryExtractLeadingLiteral(root, out string? leadLit, out bool leadIgnoreCase, out bool leadUnicode))
        {
            if (leadLit!.Length >= 2)
            {
                if (!leadIgnoreCase)
                {
                    return new Prefilter { Kind = PrefilterKind.LeadingLiteral, Literal = leadLit };
                }
                if (SimdScanners.CanUseUnicodeIgnoreCaseFast(leadLit, leadUnicode))
                {
                    return new Prefilter
                    {
                        Kind = PrefilterKind.LeadingLiteralIgnoreCase,
                        Literal = leadLit,
                        IgnoreCaseLiteral = new SimdScanners.UnicodeIgnoreCaseLiteral(leadLit, leadUnicode)
                    };
                }
            }
        }

        // 2. Check for top-level multi-literal alternation (CS or /i or /ui, ASCII/Cyrillic/CJK -> AVX2 Teddy!)
        if (TryExtractLeadingMultiLiterals(root, out string[]? multiLits, out bool multiIgnoreCase, out bool multiUnicode))
        {
            if (multiLits!.Length is >= 2 and <= 64)
            {
                // Deduplicate identical branch prefixes (e.g. `^Sherlock Holmes|Sherlock Holmes$ /m` -> single LeadingLiteral!)
                bool allSame = true;
                for (int i = 1; i < multiLits.Length; i++)
                {
                    if (!string.Equals(multiLits[i], multiLits[0], StringComparison.Ordinal)) { allSame = false; break; }
                }
                if (allSame && multiLits[0].Length >= 2)
                {
                    if (!multiIgnoreCase)
                        return new Prefilter { Kind = PrefilterKind.LeadingLiteral, Literal = multiLits[0] };
                    if (SimdScanners.CanUseUnicodeIgnoreCaseFast(multiLits[0], multiUnicode))
                        return new Prefilter
                        {
                            Kind = PrefilterKind.LeadingLiteralIgnoreCase,
                            Literal = multiLits[0],
                            IgnoreCaseLiteral = new SimdScanners.UnicodeIgnoreCaseLiteral(multiLits[0], multiUnicode)
                        };
                }

                bool allOk = true;
                int leadMinLen = int.MaxValue;
                for (int i = 0; i < multiLits.Length; i++)
                {
                    string ml = multiLits[i];
                    if (ml.Length < 2 || !IsBmpNonSurrogateString(ml)
                        || (multiIgnoreCase && !SimdScanners.CanUseUnicodeIgnoreCaseFast(ml, multiUnicode)))
                    {
                        allOk = false;
                        break;
                    }
                    if (ml.Length < leadMinLen) leadMinLen = ml.Length;
                }

                if (allOk)
                {
                    // When leading multi-literal prefixes are very short (2 chars -> 2-byte Teddy, or 3 chars vs >=5-char inner),
                    // prefer BoundedInnerMultiLiteral if every branch has a longer inner literal (e.g. 5-char `gtaaa`/`tttac`).
                    if (leadMinLen < 4
                        && TryExtractBoundedInnerAnchor(root, unicodeMode, out var boundedMulti)
                        && boundedMulti!.Kind == PrefilterKind.BoundedInnerMultiLiteral
                        && (leadMinLen < 3
                            ? boundedMulti.MultiLiteralTeddy!.MinLength > leadMinLen
                            : boundedMulti.MultiLiteralTeddy!.MinLength >= leadMinLen + 2))
                    {
                        return boundedMulti;
                    }

                    return new Prefilter
                    {
                        Kind = PrefilterKind.LeadingMultiLiteral,
                        MultiLiteralTeddy = new TeddyScanner(multiLits, multiIgnoreCase, multiUnicode)
                    };
                }
            }
        }

        // 3. Check for Inner Literal preceded by 1 or 2 char-class runs OR bounded char-set prefix
        //    (Email `@`, URI `://`, IPv4 `.`, `\w+\s+Holmes`, `[a-zA-Z]+ing`, `\b\w+n\b`, `(?:^|:|,)(?:\s*\[)+`!)
        if (TryExtractInnerLiteralWithPrefix(root, hasBackreferences, hasLookbehind, out var innerPrefilter))
        {
            return innerPrefilter!;
        }

        // 4. Analyze fixed-distance prefix elements (e.g. `[a-z]shing`, `\d{4}-\d{2}-\d{2}`)
        if (TryExtractBestFixedDistanceFilter(root, out var fixedDistPrefilter))
        {
            return fixedDistPrefilter!;
        }

        // 5. Bounded inner literal / multi-literal anchor (e.g. `[a-q][^u-z]{13}x`, `\s[a-zA-Z]{0,12}ing\s`,
        //    `.{0,2}(Tom|Sawyer|Huckleberry|Finn)`, `([A-Za-z]awyer|[A-Za-z]inn)\s`!)
        if (TryExtractBoundedInnerAnchor(root, unicodeMode, out var boundedPrefilter))
        {
            return boundedPrefilter!;
        }

        // 6. Leading 1-char literal
        if (leadLit is { Length: 1 })
        {
            if (!leadIgnoreCase)
            {
                return new Prefilter { Kind = PrefilterKind.LeadingLiteral, Literal = leadLit };
            }
            if (SimdScanners.CanUseUnicodeIgnoreCaseFast(leadLit, leadUnicode))
            {
                return new Prefilter
                {
                    Kind = PrefilterKind.LeadingLiteralIgnoreCase,
                    Literal = leadLit,
                    IgnoreCaseLiteral = new SimdScanners.UnicodeIgnoreCaseLiteral(leadLit, leadUnicode)
                };
            }
        }

        // 7. Leading selective character class (handles optional leading items like `[01]?\d` and non-multiline `^` in `(?:^|:|,)`!)
        if (TryExtractFirstCharClass(root, unicodeMode, out var firstRanges, out bool canMatchAtPosGt0, out bool canEmptyAtPosGt0, out bool allowPosZero)
            && !canEmptyAtPosGt0)
        {
            if (!canMatchAtPosGt0 && allowPosZero)
            {
                return new Prefilter { Kind = PrefilterKind.StartAnchor };
            }
            int maxCp = unicodeMode ? CodePointRangeOps.MaxUnicode : CodePointRangeOps.MaxBmp;
            int total = CodePointRangeOps.TotalCount(firstRanges);
            if (total > 0 && total < maxCp - 10)
            {
                CodePointRangeOps.BuildAsciiBitmap(firstRanges, out ulong lo, out ulong hi);
                int asciiMatchCount = Polyfill.PopCount(lo) + Polyfill.PopCount(hi);
                bool matchesAlmostAllAscii = asciiMatchCount >= 95 && total > 1000;
                if (!matchesAlmostAllAscii)
                {
                    return new Prefilter
                    {
                        Kind = PrefilterKind.LeadingCharClass,
                        CharClass = new SimdScanners.CompiledCharClass(firstRanges, unicodeMode),
                        AllowPositionZero = allowPosZero,
                    };
                }
            }
        }

        return Prefilter.None;
    }

    private static bool IsBmpNonSurrogateString(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (char.IsSurrogate(s[i])) return false;
        return true;
    }

    private static bool TryExtractLeadingLookbehindLiteral(RegExpNode root, out Prefilter? prefilter)
    {
        prefilter = null;
        RegExpNode cur = root;
        while (cur is CaptureNode cap) cur = cap.Body;
        if (cur is SequenceNode seq && seq.Items.Length > 0) cur = seq.Items[0];
        if (cur is not LookaroundNode { IsPositive: true, IsLookbehind: true } lb) return false;
        if (lb.Body is not AtomNode atom || atom.Text.Length == 0 || atom.HasLoneSurrogate) return false;

        if (!atom.IgnoreCase)
        {
            prefilter = new Prefilter { Kind = PrefilterKind.LookbehindLiteral, Literal = atom.Text };
            return true;
        }
        if (SimdScanners.CanUseUnicodeIgnoreCaseFast(atom.Text, atom.UnicodeMode))
        {
            prefilter = new Prefilter
            {
                Kind = PrefilterKind.LookbehindLiteral,
                Literal = atom.Text,
                IgnoreCaseLiteral = new SimdScanners.UnicodeIgnoreCaseLiteral(atom.Text, atom.UnicodeMode),
            };
            return true;
        }
        return false;
    }

    private static bool TryExtractLeadingLiteral(RegExpNode node, out string? literal, out bool ignoreCase, out bool unicodeMode)
    {
        literal = null;
        ignoreCase = false;
        unicodeMode = false;

        switch (node.Kind)
        {
            case RegExpNodeKind.Atom:
                {
                    var a = (AtomNode)node;
                    if (a.Text.Length == 0 || a.HasLoneSurrogate) return false;
                    literal = a.Text;
                    ignoreCase = a.IgnoreCase;
                    unicodeMode = a.UnicodeMode;
                    return true;
                }
            case RegExpNodeKind.Capture:
                return TryExtractLeadingLiteral(((CaptureNode)node).Body, out literal, out ignoreCase, out unicodeMode);
            case RegExpNodeKind.Sequence:
                {
                    var items = ((SequenceNode)node).Items;
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (items[i].Kind is RegExpNodeKind.Assertion or RegExpNodeKind.Lookaround) continue;
                        return TryExtractLeadingLiteral(items[i], out literal, out ignoreCase, out unicodeMode);
                    }
                    return false;
                }
            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    if (q.Min >= 1)
                        return TryExtractLeadingLiteral(q.Body, out literal, out ignoreCase, out unicodeMode);
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool TryExtractLeadingMultiLiterals(RegExpNode node, out string[]? literals, out bool ignoreCase, out bool unicodeMode)
    {
        literals = null;
        ignoreCase = false;
        unicodeMode = false;

        while (node is CaptureNode cap) node = cap.Body;
        if (node is not AlternativeNode alt || alt.Branches.Length < 2 || alt.Branches.Length > 64)
            return false;

        var list = new string[alt.Branches.Length];
        for (int i = 0; i < alt.Branches.Length; i++)
        {
            if (!TryExtractLeadingLiteral(alt.Branches[i], out string? lit, out bool ic, out bool um) || lit is null || lit.Length == 0)
                return false;
            if (i == 0) { ignoreCase = ic; unicodeMode = um; }
            else if (ic != ignoreCase || um != unicodeMode) return false;
            list[i] = lit;
        }

        literals = list;
        return true;
    }

    /// <summary>
    /// Detects:
    /// 1. 2-class prefix + required literal: `[class1]+ [class2]+ literal` (e.g. `\w+\s+Holmes`, `\w+\s+Holmes\s+\w+`)
    /// 2. 1-class prefix + required literal: `[class]+ literal` (e.g. Email `[\w\.+-]+@`, URI `[\w]+://`, `[a-zA-Z]+ing`, `\b\w+n\b`)
    /// 3. Bounded-length prefix over a BMP char-set + required literal, even inside leading `Quantifier(min >= 1)`
    ///    (e.g. IPv4 `(?:(?:25[0-5]|2[0-4][0-9]|[01]?[0-9][0-9])\.){3}...`!)
    /// Works identically in BOTH non-/u and /u modes whenever prefix classes are BMP non-surrogate!
    /// </summary>
    private static bool TryExtractInnerLiteralWithPrefix(RegExpNode root, bool hasBackreferences, bool hasLookbehind, out Prefilter? prefilter)
    {
        prefilter = null;

        // Also support top-level Quantifier(min >= 1) wrapping a SequenceNode (e.g. `(?:\s*\[)+`)!
        RegExpNode unwrappedRoot = UnwrapCapture(root);
        if (unwrappedRoot is QuantifierNode rootQ && rootQ.Min >= 1 && rootQ.Body is SequenceNode rootInnerSeq && rootInnerSeq.Items.Length >= 2)
        {
            return TryExtractInnerLiteralWithPrefix(rootInnerSeq, hasBackreferences, hasLookbehind, out prefilter);
        }

        if (unwrappedRoot is not SequenceNode seq || seq.Items.Length < 2) return false;

        // Skip leading zero-width assertions (e.g., `\b` in IPv4 or `\b\w+n\b`!)
        int idx = 0;
        bool hadLeadingAssertion = false;
        bool hadLeadingAsciiWordBoundary = false;
        while (idx < seq.Items.Length && seq.Items[idx].Kind == RegExpNodeKind.Assertion)
        {
            hadLeadingAssertion = true;
            if (seq.Items[idx] is AssertionNode an && an.AssertionKind == AssertionKind.WordBoundary && !an.UnicodeIgnoreCase)
                hadLeadingAsciiWordBoundary = true;
            idx++;
        }
        if (idx >= seq.Items.Length) return false;

        // Subcase 0: 2-stage char-class prefix + literal (e.g. `\w+\s+Holmes`, `\w+\s+Holmes\s+\w+`)!
        if (idx + 2 < seq.Items.Length)
        {
            RegExpNode p0 = UnwrapCapture(seq.Items[idx]);
            RegExpNode p1 = UnwrapCapture(seq.Items[idx + 1]);
            if (p0 is QuantifierNode q0 && q0.Min >= 1 && q0.Body is CharClassNode cc0 && !cc0.IsEmpty && cc0.GetCompiled().CanStepBmpFast
                && p1 is QuantifierNode q1 && q1.Min >= 1 && q1.Body is CharClassNode cc1 && !cc1.IsEmpty && cc1.GetCompiled().CanStepBmpFast
                && TryExtractLeadingLiteral(seq.Items[idx + 2], out string? lit2, out bool lit2Ic, out bool lit2U)
                && lit2 is { Length: >= 2 }
                && (!lit2Ic || SimdScanners.CanUseUnicodeIgnoreCaseFast(lit2, lit2U))
                && CodePointRangeOps.AreDisjoint(cc0.Ranges, cc1.Ranges)
                && IsLiteralDisjointFromRanges(lit2, lit2Ic, lit2U, cc1.Ranges))
            {
                bool skipPast = !hadLeadingAssertion && !hasBackreferences && !hasLookbehind
                    && q0.Max == int.MaxValue && q1.Max == int.MaxValue
                    && CodePointRangeOps.TotalCount(cc0.Ranges) >= 6;
                prefilter = new Prefilter
                {
                    Kind = PrefilterKind.InnerLiteralWithPrefixClass,
                    Literal = lit2,
                    IgnoreCaseLiteral = lit2Ic ? new SimdScanners.UnicodeIgnoreCaseLiteral(lit2, lit2U) : null,
                    PrefixLoopClass = cc0.GetCompiled(),
                    PrefixLoopCharClassNode = cc0,
                    PrefixLoopMin = q0.Min,
                    PrefixLoopMax = q0.Max,
                    PrefixLoopClass2 = cc1.GetCompiled(),
                    PrefixLoopMin2 = q1.Min,
                    PrefixLoopMax2 = q1.Max,
                    SkipPastInnerLiteralOnFail = skipPast,
                };
                return true;
            }
        }

        // Subcase 0b: Bounded BMP prefix (e.g. `(?:^|:|,)`) + (direct OR `Quantifier(min >= 1, Sequence)` containing)
        // `Quantifier(min >= 0, CharClass)` + required inner literal (e.g. `(?:^|:|,)(?:\s*\[)+` or `[:,]\s*\[`)!
        if (idx + 1 < seq.Items.Length)
        {
            RegExpNode p0 = UnwrapCapture(seq.Items[idx]);
            if (p0.MaxLength is >= 1 and <= 8 && p0.MinLength <= 8)
            {
                QuantifierNode? stage2Q = null;
                RegExpNode? stage2LitHolder = null;
                RegExpNode nextItem = UnwrapCapture(seq.Items[idx + 1]);
                if (nextItem is QuantifierNode qOuter && qOuter.Min >= 1 && qOuter.Body is SequenceNode qInnerSeq && qInnerSeq.Items.Length >= 2)
                {
                    if (UnwrapCapture(qInnerSeq.Items[0]) is QuantifierNode q2)
                    {
                        stage2Q = q2;
                        stage2LitHolder = qInnerSeq.Items[1];
                    }
                }
                else if (idx + 2 < seq.Items.Length && nextItem is QuantifierNode q2Direct)
                {
                    stage2Q = q2Direct;
                    stage2LitHolder = seq.Items[idx + 2];
                }

                if (stage2Q is not null && stage2LitHolder is not null
                    && stage2Q.Body is CharClassNode cc2 && !cc2.IsEmpty && cc2.GetCompiled().CanStepBmpFast
                    && TryExtractLeadingLiteral(stage2LitHolder, out string? litS2, out bool litS2Ic, out bool litS2U)
                    && litS2 is { Length: >= 1 }
                    && (!litS2Ic || SimdScanners.CanUseUnicodeIgnoreCaseFast(litS2, litS2U))
                    && IsLiteralDisjointFromRanges(litS2, litS2Ic, litS2U, cc2.Ranges))
                {
                    var p0Ranges = new List<CodePointRange>(8);
                    if (TryCollectAllBmpRanges(p0, p0Ranges))
                    {
                        var norm0 = CodePointRangeOps.Normalize(p0Ranges);
                        int p0Count = CodePointRangeOps.TotalCount(norm0);
                        if (norm0.Length > 0 && CodePointRangeOps.AreDisjoint(norm0, cc2.Ranges)
                            && (p0.MinLength == 0 || litS2.Length >= 2 || p0Count >= 2))
                        {
                            var synthCc0 = new CharClassNode(norm0, unicodeMode: false);
                            prefilter = new Prefilter
                            {
                                Kind = PrefilterKind.InnerLiteralWithPrefixClass,
                                Literal = litS2,
                                IgnoreCaseLiteral = litS2Ic ? new SimdScanners.UnicodeIgnoreCaseLiteral(litS2, litS2U) : null,
                                PrefixLoopClass = synthCc0.GetCompiled(),
                                PrefixLoopCharClassNode = synthCc0,
                                PrefixLoopMin = p0.MinLength,
                                PrefixLoopMax = p0.MaxLength,
                                PrefixLoopClass2 = cc2.GetCompiled(),
                                PrefixLoopMin2 = stage2Q.Min,
                                PrefixLoopMax2 = stage2Q.Max,
                                SkipPastInnerLiteralOnFail = false,
                            };
                            return true;
                        }
                    }
                }
            }
        }

        // Case A: Direct sequence `seq.Items[idx]` + `seq.Items[idx+1]`
        // Case B: `seq.Items[idx]` is a Quantifier(min >= 1) whose body is a SequenceNode `[prefix, literal, ...]` (e.g., `(?:octet\.){3}` or `(?:\s*\[)+`)!
        RegExpNode prefixNode;
        RegExpNode literalHolder;
        bool isDirectSeq = false;

        RegExpNode first = UnwrapCapture(seq.Items[idx]);

        if (first is QuantifierNode outerQ && outerQ.Min >= 1 && outerQ.Body is SequenceNode innerSeq && innerSeq.Items.Length >= 2)
        {
            prefixNode = innerSeq.Items[0];
            literalHolder = innerSeq.Items[1];
        }
        else if (idx + 1 < seq.Items.Length)
        {
            prefixNode = seq.Items[idx];
            literalHolder = seq.Items[idx + 1];
            isDirectSeq = true;
        }
        else
        {
            return false;
        }

        if (!TryExtractLeadingLiteral(literalHolder, out string? lit, out bool litIc, out bool litU) || lit is null || lit.Length == 0)
            return false;
        if (litIc && !SimdScanners.CanUseUnicodeIgnoreCaseFast(lit, litU))
            return false;

        // Check for trailing `\b` immediately after a word-char literal (e.g. `\b\w+n\b`!)
        bool requireTrailingNonWord = false;
        if (isDirectSeq && idx + 2 < seq.Items.Length
            && literalHolder is AtomNode
            && seq.Items[idx + 2] is AssertionNode tailA
            && tailA.AssertionKind == AssertionKind.WordBoundary && !tailA.UnicodeIgnoreCase
            && UnicodeData.IsAsciiWordChar(lit[^1]))
        {
            requireTrailingNonWord = true;
        }

        // Subcase 1: Direct Quantifier(CharClassNode) (can be unbounded like `[\w\.+-]+`, `[\w]+`, `[a-zA-Z]+`, or `\s*` before `[`)
        RegExpNode unwrappedPrefix = UnwrapCapture(prefixNode);

        if (unwrappedPrefix is QuantifierNode q && q.Body is CharClassNode cc && !cc.IsEmpty && cc.GetCompiled().CanStepBmpFast)
        {
            int prefixCardinality = CodePointRangeOps.TotalCount(cc.Ranges);
            if (prefixCardinality < 10) return false;

            bool disjoint = IsLiteralDisjointFromRanges(lit, litIc, litU, cc.Ranges);
            if (q.Min == 0 && !disjoint) return false;
            // Allow non-disjoint literal when literal is selective (len >= 2 like `ing` in `[a-zA-Z]+ing`, OR trailing `\b` like `\b\w+n\b`)!
            if (!disjoint && lit.Length < 2 && !requireTrailingNonWord) return false;

            bool skipPastOnFail = q.Min >= 1 && disjoint && !hadLeadingAssertion && q.QuantifierType == QuantifierType.Possessive
                && q.Max == int.MaxValue && !hasBackreferences && !hasLookbehind;

            prefilter = new Prefilter
            {
                Kind = PrefilterKind.InnerLiteralWithPrefixClass,
                Literal = lit,
                IgnoreCaseLiteral = litIc ? new SimdScanners.UnicodeIgnoreCaseLiteral(lit, litU) : null,
                PrefixLoopClass = cc.GetCompiled(),
                PrefixLoopCharClassNode = cc,
                PrefixLoopMin = q.Min,
                PrefixLoopMax = q.Max,
                SkipPastInnerLiteralOnFail = skipPastOnFail,
                RequireTrailingAsciiNonWord = requireTrailingNonWord,
            };
            return true;
        }

        // Subcase 2: Bounded general prefix node (MinLength >= 1, MaxLength <= 8) whose allowed chars are all in a BMP non-surrogate set!
        // Covers IPv4 octet `(?:25[0-5]|2[0-4][0-9]|[01]?[0-9][0-9])` followed by '.' (BOTH non-u and /u!)
        if (unwrappedPrefix.MinLength >= 1 && unwrappedPrefix.MaxLength <= 8)
        {
            var allRanges = new List<CodePointRange>(8);
            if (TryCollectAllBmpRanges(unwrappedPrefix, allRanges))
            {
                var norm = CodePointRangeOps.Normalize(allRanges);
                if (norm.Length > 0 && CodePointRangeOps.TotalCount(norm) >= 6 && IsLiteralDisjointFromRanges(lit, litIc, litU, norm))
                {
                    bool allWordChars = hadLeadingAsciiWordBoundary && idx == 1 && IsSubsetOfAsciiWord(norm);
                    var synthCc = new CharClassNode(norm, unicodeMode: false);
                    prefilter = new Prefilter
                    {
                        Kind = PrefilterKind.InnerLiteralWithPrefixClass,
                        Literal = lit,
                        IgnoreCaseLiteral = litIc ? new SimdScanners.UnicodeIgnoreCaseLiteral(lit, litU) : null,
                        PrefixLoopClass = synthCc.GetCompiled(),
                        PrefixLoopCharClassNode = synthCc,
                        PrefixLoopMin = unwrappedPrefix.MinLength,
                        PrefixLoopMax = unwrappedPrefix.MaxLength,
                        SkipPastInnerLiteralOnFail = allWordChars,
                    };
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Extracts a bounded-prefix inner literal or multi-literal anchor!
    /// Handles:
    /// - `[a-q][^u-z]{13}x` (exact 14 code points before `'x'`!)
    /// - `\s[a-zA-Z]{0,12}ing\s` (`"ing"` at distance 1..13, with trailing `\s` check!)
    /// - `.{0,2}(Tom|Sawyer|Huckleberry|Finn)` &amp; `.{2,4}(Tom|Sawyer|Huckleberry|Finn)` (Teddy at distance 0..4 / 2..8!)
    /// - `([A-Za-z]awyer|[A-Za-z]inn)\s` (every branch of leading alternation has literal at fixed offset 1!)
    /// </summary>
    private static bool TryExtractBoundedInnerAnchor(RegExpNode root, bool unicodeMode, out Prefilter? prefilter)
    {
        prefilter = null;

        // Pattern shape A: Top-level alternation (possibly wrapped in Sequence/Capture, e.g. `([A-Za-z]awyer|[A-Za-z]inn)\s`)
        // where EVERY branch has a literal at a small bounded prefix distance!
        RegExpNode leadNode = root;
        if (leadNode is SequenceNode rootSeq && rootSeq.Items.Length >= 1) leadNode = rootSeq.Items[0];
        leadNode = UnwrapCapture(leadNode);
        if (leadNode is AlternativeNode alt && alt.Branches.Length is >= 2 and <= 64)
        {
            var lits = new string[alt.Branches.Length];
            int minBack = int.MaxValue;
            int maxBack = 0;
            bool ic = false;
            bool um = false;
            bool allOk = true;

            for (int i = 0; i < alt.Branches.Length; i++)
            {
                if (!TryFindFirstBoundedLiteralInBranch(alt.Branches[i], unicodeMode, out string? bl, out bool bIc, out bool bUm, out int bMin, out int bMax)
                    || bl is null || bl.Length < 2 || bMax > 16 || !IsBmpNonSurrogateString(bl)
                    || (bIc && !SimdScanners.CanUseUnicodeIgnoreCaseFast(bl, bUm)))
                {
                    allOk = false;
                    break;
                }
                if (i == 0) { ic = bIc; um = bUm; }
                else if (bIc != ic || bUm != um) { allOk = false; break; }
                lits[i] = bl;
                if (bMin < minBack) minBack = bMin;
                if (bMax > maxBack) maxBack = bMax;
            }

            if (allOk && maxBack > 0)
            {
                prefilter = new Prefilter
                {
                    Kind = PrefilterKind.BoundedInnerMultiLiteral,
                    MultiLiteralTeddy = new TeddyScanner(lits, ic, um),
                    MinBack = minBack,
                    MaxBack = maxBack,
                };
                return true;
            }
        }

        // Pattern shape B: SequenceNode `P_0 P_1 ... P_{k-1} Anchor ...` where `P_0..P_{k-1}` has bounded UTF-16 length <= 32!
        if (root is not SequenceNode seq || seq.Items.Length < 2) return false;

        int minUnits = 0;
        int maxUnits = 0;
        int fixedCps = 0;
        bool isExactCpCount = true;

        int bestIdx = -1;
        int bestScore = int.MaxValue;
        string? bestLit = null;
        bool bestLitIc = false;
        bool bestLitU = false;
        string[]? bestMulti = null;
        bool bestMultiIc = false;
        bool bestMultiU = false;
        int bestMinBack = 0, bestMaxBack = 0, bestFixedCp = 0;
        SimdScanners.CompiledCharClass? bestTrailing = null;

        for (int i = 0; i < seq.Items.Length && maxUnits <= 32; i++)
        {
            RegExpNode item = UnwrapCapture(seq.Items[i]);

            if (i > 0 && maxUnits > 0)
            {
                // Candidate 1: Required Literal at seq.Items[i]
                if (item is AtomNode a && a.Text.Length > 0 && !a.HasLoneSurrogate && IsBmpNonSurrogateString(a.Text)
                    && (!a.IgnoreCase || SimdScanners.CanUseUnicodeIgnoreCaseFast(a.Text, a.UnicodeMode)))
                {
                    int score = a.Text.Length >= 3 ? (a.IgnoreCase ? 2 : 1)
                        : a.Text.Length == 2 ? (a.IgnoreCase ? 4 : 3)
                        : (a.IgnoreCase ? 8 : 5);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                        bestLit = a.Text;
                        bestLitIc = a.IgnoreCase;
                        bestLitU = a.UnicodeMode;
                        bestMulti = null;
                        bestMinBack = minUnits;
                        bestMaxBack = maxUnits;
                        bestFixedCp = unicodeMode && isExactCpCount ? fixedCps : 0;
                        bestTrailing = TryExtractTrailingBmpCharClass(seq, i + 1);
                    }
                }
                // Candidate 2: Required Multi-Literal Alternation at seq.Items[i] (e.g. `.{0,2}(Tom|Sawyer|Huckleberry|Finn)`)
                else if (TryExtractLeadingMultiLiterals(item, out string[]? mLits, out bool mIc, out bool mU)
                    && mLits is { Length: >= 2 and <= 64 })
                {
                    bool mOk = true;
                    for (int k = 0; k < mLits.Length; k++)
                    {
                        if (mLits[k].Length < 2 || !IsBmpNonSurrogateString(mLits[k])
                            || (mIc && !SimdScanners.CanUseUnicodeIgnoreCaseFast(mLits[k], mU)))
                        {
                            mOk = false;
                            break;
                        }
                    }
                    if (mOk && 2 < bestScore)
                    {
                        bestScore = 2;
                        bestIdx = i;
                        bestLit = null;
                        bestMulti = mLits;
                        bestMultiIc = mIc;
                        bestMultiU = mU;
                        bestMinBack = minUnits;
                        bestMaxBack = maxUnits;
                        bestFixedCp = 0;
                        bestTrailing = null;
                    }
                }
            }

            // Accumulate UTF-16 length bounds of `item`
            if (!TryAccumulateBoundedUnits(item, unicodeMode, ref minUnits, ref maxUnits, ref fixedCps, ref isExactCpCount))
                break;
        }

        if (bestIdx > 0)
        {
            if (bestLit is not null)
            {
                prefilter = new Prefilter
                {
                    Kind = PrefilterKind.BoundedInnerLiteral,
                    Literal = bestLit,
                    IgnoreCaseLiteral = bestLitIc ? new SimdScanners.UnicodeIgnoreCaseLiteral(bestLit, bestLitU) : null,
                    MinBack = bestMinBack,
                    MaxBack = bestMaxBack,
                    FixedCodePointBack = bestFixedCp,
                    TrailingRequiredClass = bestTrailing,
                };
                return true;
            }
            if (bestMulti is not null)
            {
                prefilter = new Prefilter
                {
                    Kind = PrefilterKind.BoundedInnerMultiLiteral,
                    MultiLiteralTeddy = new TeddyScanner(bestMulti, bestMultiIc, bestMultiU),
                    MinBack = bestMinBack,
                    MaxBack = bestMaxBack,
                };
                return true;
            }
        }

        return false;
    }

    private static SimdScanners.CompiledCharClass? TryExtractTrailingBmpCharClass(SequenceNode seq, int nextIdx)
    {
        if (nextIdx >= seq.Items.Length) return null;
        RegExpNode next = UnwrapCapture(seq.Items[nextIdx]);
        if (next is CharClassNode cc && !cc.IsEmpty && cc.GetCompiled().CanStepBmpFast)
        {
            int count = CodePointRangeOps.TotalCount(cc.Ranges);
            if (count > 0 && count <= 32) return cc.GetCompiled();
        }
        return null;
    }

    private static bool TryFindFirstBoundedLiteralInBranch(
        RegExpNode branch,
        bool unicodeMode,
        out string? lit,
        out bool ic,
        out bool um,
        out int minBack,
        out int maxBack)
    {
        lit = null; ic = false; um = false; minBack = 0; maxBack = 0;
        branch = UnwrapCapture(branch);
        if (branch is AtomNode directAtom && directAtom.Text.Length >= 2 && !directAtom.HasLoneSurrogate
            && IsBmpNonSurrogateString(directAtom.Text)
            && (!directAtom.IgnoreCase || SimdScanners.CanUseUnicodeIgnoreCaseFast(directAtom.Text, directAtom.UnicodeMode)))
        {
            lit = directAtom.Text; ic = directAtom.IgnoreCase; um = directAtom.UnicodeMode;
            minBack = 0; maxBack = 0;
            return true;
        }
        if (branch is not SequenceNode seq || seq.Items.Length < 2) return false;

        int minU = 0, maxU = 0, fixedCp = 0;
        bool exactCp = true;
        int bestLen = 0;
        for (int i = 0; i < seq.Items.Length && maxU <= 16; i++)
        {
            RegExpNode item = UnwrapCapture(seq.Items[i]);
            if (item is AtomNode a && a.Text.Length >= 2 && !a.HasLoneSurrogate
                && IsBmpNonSurrogateString(a.Text)
                && (!a.IgnoreCase || SimdScanners.CanUseUnicodeIgnoreCaseFast(a.Text, a.UnicodeMode)))
            {
                if (a.Text.Length > bestLen)
                {
                    bestLen = a.Text.Length;
                    lit = a.Text; ic = a.IgnoreCase; um = a.UnicodeMode;
                    minBack = minU; maxBack = maxU;
                }
            }
            if (!TryAccumulateBoundedUnits(item, unicodeMode, ref minU, ref maxU, ref fixedCp, ref exactCp))
                break;
        }
        return bestLen >= 2;
    }

    private static bool TryAccumulateBoundedUnits(
        RegExpNode item,
        bool unicodeMode,
        ref int minUnits,
        ref int maxUnits,
        ref int fixedCps,
        ref bool isExactCpCount)
    {
        switch (item.Kind)
        {
            case RegExpNodeKind.Empty:
            case RegExpNodeKind.Assertion:
            case RegExpNodeKind.Lookaround:
                return true;

            case RegExpNodeKind.Atom:
                {
                    var a = (AtomNode)item;
                    if (a.HasLoneSurrogate) return false;
                    minUnits += a.Text.Length;
                    maxUnits += a.Text.Length;
                    // Count BMP chars (each is 1 cp if no surrogates)
                    if (IsBmpNonSurrogateString(a.Text)) fixedCps += a.Text.Length;
                    else isExactCpCount = false;
                    return true;
                }

            case RegExpNodeKind.CharClass:
                {
                    var cc = (CharClassNode)item;
                    if (cc.IsEmpty) return false;
                    var comp = cc.GetCompiled();
                    minUnits += 1;
                    maxUnits += comp.CanStepBmpFast ? 1 : 2;
                    fixedCps += 1;
                    return true;
                }

            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)item;
                    if (q.Max == int.MaxValue || q.Max > 32) return false;
                    RegExpNode body = UnwrapCapture(q.Body);
                    if (body is CharClassNode qcc && !qcc.IsEmpty)
                    {
                        var comp = qcc.GetCompiled();
                        int maxPer = comp.CanStepBmpFast ? 1 : 2;
                        minUnits += q.Min;
                        maxUnits += q.Max * maxPer;
                        if (q.Min == q.Max) fixedCps += q.Min;
                        else isExactCpCount = false;
                        return true;
                    }
                    return false;
                }

            default:
                return false;
        }
    }

    private static RegExpNode UnwrapCapture(RegExpNode node)
    {
        while (node is CaptureNode c) node = c.Body;
        return node;
    }

    private static bool IsSubsetOfAsciiWord(CodePointRange[] ranges)
    {
        for (int i = 0; i < ranges.Length; i++)
        {
            for (int c = ranges[i].Start; c <= ranges[i].End; c++)
            {
                if (!UnicodeData.IsAsciiWordChar(c)) return false;
            }
        }
        return true;
    }

    private static bool IsLiteralDisjointFromRanges(string lit, bool litIc, bool litU, CodePointRange[] ranges)
    {
        char firstLitChar = lit[0];
        if (litIc)
        {
            var eq = UnicodeData.GetCaseFoldEquivalents(firstLitChar, litU);
            if (eq.IsEmpty) return !CodePointRangeOps.Contains(ranges, firstLitChar);
            for (int i = 0; i < eq.Length; i++)
                if (CodePointRangeOps.Contains(ranges, eq[i])) return false;
            return true;
        }
        return !CodePointRangeOps.Contains(ranges, firstLitChar);
    }

    private static bool TryCollectAllBmpRanges(RegExpNode node, List<CodePointRange> output)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
            case RegExpNodeKind.Assertion:
                return true;
            case RegExpNodeKind.Atom:
                {
                    var a = (AtomNode)node;
                    if (a.HasLoneSurrogate || !IsBmpNonSurrogateString(a.Text)) return false;
                    for (int i = 0; i < a.Text.Length; i++)
                    {
                        int ch = a.Text[i];
                        if (a.IgnoreCase)
                        {
                            var exp = UnicodeData.ExpandCaseFold([new CodePointRange(ch, ch)], a.UnicodeMode);
                            output.AddRange(exp);
                        }
                        else
                        {
                            output.Add(new CodePointRange(ch, ch));
                        }
                    }
                    return true;
                }
            case RegExpNodeKind.CharClass:
                {
                    var cc = (CharClassNode)node;
                    if (!cc.GetCompiled().CanStepBmpFast) return false;
                    output.AddRange(cc.Ranges);
                    return true;
                }
            case RegExpNodeKind.Capture:
                return TryCollectAllBmpRanges(((CaptureNode)node).Body, output);
            case RegExpNodeKind.Quantifier:
                return TryCollectAllBmpRanges(((QuantifierNode)node).Body, output);
            case RegExpNodeKind.Sequence:
                {
                    var s = (SequenceNode)node;
                    for (int i = 0; i < s.Items.Length; i++)
                        if (!TryCollectAllBmpRanges(s.Items[i], output)) return false;
                    return true;
                }
            case RegExpNodeKind.Alternative:
                {
                    var alt = (AlternativeNode)node;
                    for (int i = 0; i < alt.Branches.Length; i++)
                        if (!TryCollectAllBmpRanges(alt.Branches[i], output)) return false;
                    return true;
                }
            default:
                return false;
        }
    }

    private static bool TryExtractBestFixedDistanceFilter(RegExpNode root, out Prefilter? prefilter)
    {
        prefilter = null;
        if (root is not SequenceNode seq || seq.Items.Length < 2) return false;

        int offset = 0;
        int bestOffset = -1;
        int bestScore = int.MaxValue;
        string? bestLiteral = null;
        bool bestLitIc = false;
        bool bestLitU = false;
        CodePointRange[]? bestRanges = null;
        bool bestUnicode = false;
        int offset0Score = int.MaxValue;

        for (int i = 0; i < seq.Items.Length && offset <= 32; i++)
        {
            RegExpNode item = UnwrapCapture(seq.Items[i]);

            if (item is AssertionNode) continue;
            if (item is AtomNode a && a.Text.Length > 0 && !a.HasLoneSurrogate)
            {
                if (!a.IgnoreCase || SimdScanners.CanUseUnicodeIgnoreCaseFast(a.Text, a.UnicodeMode))
                {
                    int score = a.Text.Length >= 2 ? (a.IgnoreCase ? 2 : 1) : (a.IgnoreCase ? 6 : 3);
                    if (offset == 0) offset0Score = Math.Min(offset0Score, score);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestOffset = offset;
                        bestLiteral = a.Text;
                        bestLitIc = a.IgnoreCase;
                        bestLitU = a.UnicodeMode;
                        bestRanges = null;
                    }
                }
                offset += a.Text.Length;
                continue;
            }
            if (item is CharClassNode cc && !cc.IsEmpty && cc.GetCompiled().CanStepBmpFast)
            {
                int count = CodePointRangeOps.TotalCount(cc.Ranges);
                int score = count <= 3 ? count * 4 : Math.Min(count * 2, 1000);
                if (offset == 0) offset0Score = Math.Min(offset0Score, score);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestOffset = offset;
                    bestLiteral = null;
                    bestRanges = cc.Ranges;
                    bestUnicode = cc.UnicodeMode;
                }
                offset += 1;
                continue;
            }
            if (item is QuantifierNode q && q.Min == q.Max && q.Min > 0 && q.Body is CharClassNode qcc && !qcc.IsEmpty && qcc.GetCompiled().CanStepBmpFast)
            {
                int count = CodePointRangeOps.TotalCount(qcc.Ranges);
                int score = count <= 3 ? count * 4 : Math.Min(count * 2, 1000);
                if (offset == 0) offset0Score = Math.Min(offset0Score, score);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestOffset = offset;
                    bestLiteral = null;
                    bestRanges = qcc.Ranges;
                    bestUnicode = qcc.UnicodeMode;
                }
                offset += q.Min;
                continue;
            }

            break;
        }

        if (bestOffset > 0 && bestScore < offset0Score)
        {
            if (bestLiteral is not null)
            {
                prefilter = new Prefilter
                {
                    Kind = PrefilterKind.FixedDistanceLiteral,
                    Literal = bestLiteral,
                    IgnoreCaseLiteral = bestLitIc ? new SimdScanners.UnicodeIgnoreCaseLiteral(bestLiteral, bestLitU) : null,
                    FixedOffset = bestOffset,
                };
                return true;
            }
            if (bestRanges is not null && bestScore < 64)
            {
                prefilter = new Prefilter
                {
                    Kind = PrefilterKind.FixedDistanceCharClass,
                    CharClass = new SimdScanners.CompiledCharClass(bestRanges, bestUnicode),
                    FixedOffset = bestOffset,
                };
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the set of possible first characters of <paramref name="node"/> at positions &gt; 0,
    /// properly propagating through optional (`min=0`) leading items while treating non-multiline `^`
    /// as position-0-only (<paramref name="allowPosZero"/>) so it never pollutes `pos &gt; 0` scanning!
    /// </summary>
    private static bool TryExtractFirstCharClass(
        RegExpNode node,
        bool unicodeMode,
        out CodePointRange[] ranges,
        out bool canMatchAtPosGt0,
        out bool canEmptyAtPosGt0,
        out bool allowPosZero)
    {
        ranges = [];
        canMatchAtPosGt0 = true;
        canEmptyAtPosGt0 = false;
        allowPosZero = false;
        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
            case RegExpNodeKind.Lookaround:
                canEmptyAtPosGt0 = true;
                return true;

            case RegExpNodeKind.Assertion:
                {
                    var a = (AssertionNode)node;
                    if (a.AssertionKind == AssertionKind.StartOfInput)
                    {
                        canMatchAtPosGt0 = false;
                        canEmptyAtPosGt0 = false;
                        allowPosZero = true;
                        return true;
                    }
                    canEmptyAtPosGt0 = true;
                    return true;
                }

            case RegExpNodeKind.Atom:
                {
                    var a = (AtomNode)node;
                    if (a.Text.Length == 0) { canEmptyAtPosGt0 = true; return true; }
                    if (a.HasLoneSurrogate) return false;
                    int cp = a.UnicodeMode && a.Text.Length >= 2 && char.IsSurrogatePair(a.Text[0], a.Text[1])
                        ? char.ConvertToUtf32(a.Text[0], a.Text[1])
                        : a.Text[0];
                    CodePointRange[] r = [new CodePointRange(cp, cp)];
                    if (a.IgnoreCase) r = UnicodeData.ExpandCaseFold(r, a.UnicodeMode);
                    ranges = r;
                    return true;
                }

            case RegExpNodeKind.CharClass:
                ranges = ((CharClassNode)node).Ranges;
                return true;

            case RegExpNodeKind.Capture:
                return TryExtractFirstCharClass(((CaptureNode)node).Body, unicodeMode, out ranges, out canMatchAtPosGt0, out canEmptyAtPosGt0, out allowPosZero);

            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    if (!TryExtractFirstCharClass(q.Body, unicodeMode, out ranges, out bool bodyCanMatchGt0, out bool bodyEmptyGt0, out bool bodyAllowZero))
                        return false;
                    if (q.Min == 0)
                    {
                        canMatchAtPosGt0 = true;
                        canEmptyAtPosGt0 = true;
                        allowPosZero = bodyAllowZero;
                    }
                    else
                    {
                        canMatchAtPosGt0 = bodyCanMatchGt0;
                        canEmptyAtPosGt0 = bodyEmptyGt0;
                        allowPosZero = bodyAllowZero;
                    }
                    return true;
                }

            case RegExpNodeKind.Sequence:
                {
                    var items = ((SequenceNode)node).Items;
                    var list = new List<CodePointRange>(4);
                    canEmptyAtPosGt0 = true;
                    for (int i = 0; i < items.Length && canEmptyAtPosGt0; i++)
                    {
                        if (!TryExtractFirstCharClass(items[i], unicodeMode, out var itemRanges, out bool itemCanMatchGt0, out bool itemEmptyGt0, out bool itemAllowZero))
                            return false;
                        if (itemAllowZero) allowPosZero = true;
                        if (!itemCanMatchGt0)
                        {
                            canMatchAtPosGt0 = false;
                            canEmptyAtPosGt0 = false;
                            break;
                        }
                        list.AddRange(itemRanges);
                        if (!itemEmptyGt0) canEmptyAtPosGt0 = false;
                    }
                    ranges = CodePointRangeOps.Normalize(list);
                    return true;
                }

            case RegExpNodeKind.Alternative:
                {
                    var branches = ((AlternativeNode)node).Branches;
                    if (branches.Length == 0) { canEmptyAtPosGt0 = true; return true; }
                    var list = new List<CodePointRange>(branches.Length * 2);
                    canMatchAtPosGt0 = false;
                    for (int i = 0; i < branches.Length; i++)
                    {
                        if (!TryExtractFirstCharClass(branches[i], unicodeMode, out var bRanges, out bool bCanMatchGt0, out bool bEmptyGt0, out bool bAllowZero))
                            return false;
                        if (bAllowZero) allowPosZero = true;
                        if (bCanMatchGt0)
                        {
                            canMatchAtPosGt0 = true;
                            list.AddRange(bRanges);
                            if (bEmptyGt0) canEmptyAtPosGt0 = true;
                        }
                    }
                    ranges = CodePointRangeOps.Normalize(list);
                    return true;
                }

            default:
                return false;
        }
    }
}
