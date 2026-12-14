using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Regine.Analysis;
using Regine.Ast;
using Regine.Simd;
using Regine.Unicode;

namespace Regine.FastPaths;

/// <summary>
/// Base class for zero-compile specialized SIMD matchers (V8's ATOM engine taken to the next level!).
/// Zero IL compilation overhead (instant first run!) AND hardware-accelerated AVX2/SearchValues throughput!
/// </summary>
public abstract class SpecializedMatcher
{
    public abstract bool TryFindMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, out int matchStart, out int matchEnd);

    /// <summary>
    /// Fast boolean match test (may avoid computing maximal run length when only existence matters, e.g. `[a-z]+`).
    /// </summary>
    public virtual bool IsMatchFast(ReadOnlySpan<char> text, int startIndex, bool sticky) =>
        TryFindMatch(text, startIndex, sticky, out _, out _);

    /// <summary>
    /// Fast batch counter for global matches (avoids per-match overhead).
    /// </summary>
    public virtual int CountMatches(ReadOnlySpan<char> text, int startIndex)
    {
        int count = 0;
        int pos = startIndex;
        int len = text.Length;
        while (pos <= len && TryFindMatch(text, pos, sticky: false, out int s, out int e))
        {
            count++;
            if (e == s) pos = e + 1;
            else pos = e;
        }
        return count;
    }

    /// <summary>
    /// Batch forward match scan filling up to <paramref name="destination"/>.Length consecutive non-overlapping matches.
    /// Stops after an empty match (caller decides how to advance) or when <paramref name="destination"/> is full.
    /// </summary>
    public virtual int FindMatches(ReadOnlySpan<char> text, int startIndex, Span<RegExpMatchSpan> destination)
    {
        int count = 0;
        int pos = startIndex;
        int len = text.Length;
        while (count < destination.Length && pos <= len && TryFindMatch(text, pos, sticky: false, out int s, out int e))
        {
            int mLen = e - s;
            destination[count++] = new RegExpMatchSpan(s, mLen);
            if (mLen == 0)
            {
                break;
            }
            pos = e;
        }
        return count;
    }

    /// <summary>
    /// Attempts to build a specialized zero-compile SIMD matcher for common regex shapes.
    /// Returns null if the pattern requires the general bytecode VM / Tier-1 IL JIT.
    /// </summary>
    public static SpecializedMatcher? TryCreate(AnalyzedRegExp analyzed)
    {
        // Only handle capture-free patterns here (or single-capture wrapping whole pattern handled via registers[0..1] only!)
        if (analyzed.HasCaptures || analyzed.HasBackreferences || analyzed.HasLookaround)
            return null;

        RegExpNode root = analyzed.OptimizedRoot;
        bool unicodeMode = analyzed.Parsed.Flags.IsUnicodeMode();

        // 1. Empty pattern
        if (root.Kind == RegExpNodeKind.Empty)
        {
            return new EmptyFastMatcher();
        }

        // 2. Pure literal (ATOM) — with optional ^ / $ anchors!
        if (TryMatchAnchoredLiteral(root, out var litAtom, out bool anchorStart, out bool anchorStartMl, out bool anchorEnd, out bool anchorEndMl))
        {
            if (!litAtom!.HasLoneSurrogate)
            {
                if (!litAtom.IgnoreCase)
                {
                    return new LiteralFastMatcher(litAtom.Text, anchorStart, anchorStartMl, anchorEnd, anchorEndMl);
                }
                if (SimdScanners.CanUseAsciiIgnoreCase(litAtom.Text, litAtom.UnicodeMode))
                {
                    return new AsciiIgnoreCaseLiteralFastMatcher(litAtom.Text, anchorStart, anchorStartMl, anchorEnd, anchorEndMl);
                }
                if (SimdScanners.CanUseUnicodeIgnoreCaseFast(litAtom.Text, litAtom.UnicodeMode))
                {
                    return new UnicodeIgnoreCaseLiteralFastMatcher(litAtom.Text, litAtom.UnicodeMode, anchorStart, anchorStartMl, anchorEnd, anchorEndMl);
                }
            }
        }

        // 3. Pure alternation of BMP literals: foo|bar|baz (CS or /i or /ui, ASCII or Cyrillic/CJK, 2..64 branches!)
        if (root is AlternativeNode alt && alt.Branches.Length is >= 2 and <= 64)
        {
            bool allPlainLits = true;
            bool anyIgnoreCase = false;
            bool sameIgnoreCase = true;
            var lits = new string[alt.Branches.Length];
            for (int i = 0; i < alt.Branches.Length; i++)
            {
                if (alt.Branches[i] is AtomNode a && a.Text.Length > 0 && !a.HasLoneSurrogate && IsBmpNonSurrogateString(a.Text))
                {
                    if (i == 0) anyIgnoreCase = a.IgnoreCase;
                    else if (a.IgnoreCase != anyIgnoreCase) { sameIgnoreCase = false; break; }
                    if (a.IgnoreCase && !SimdScanners.CanUseUnicodeIgnoreCaseFast(a.Text, a.UnicodeMode))
                    {
                        allPlainLits = false;
                        break;
                    }
                    lits[i] = a.Text;
                }
                else
                {
                    allPlainLits = false;
                    break;
                }
            }
            if (allPlainLits && sameIgnoreCase)
            {
                return new MultiLiteralFastMatcher(lits, anyIgnoreCase, unicodeMode);
            }
        }

        // 4. Single CharClassNode (including Unicode properties with astral ranges like \p{L}, \p{Lu}, \p{Ll}, \p{Sm}!)
        if (root is CharClassNode singleCc && !singleCc.IsEmpty)
        {
            return new CharClassRunFastMatcher(singleCc.GetCompiled(), 1, 1, QuantifierType.Possessive, false, false, false);
        }

        // 5. Wildcard greedy zero-or-more runs: `.*`, `.* /s`, `[^\n]*`, `[^x]*` (both non-u and /u!)
        if (root is QuantifierNode wq && wq.Min == 0 && wq.Max == int.MaxValue && wq.QuantifierType != QuantifierType.NonGreedy
            && wq.Body is CharClassNode wcc && !wcc.IsEmpty)
        {
            var wcomp = wcc.GetCompiled();
            if (wcomp.FastKind is SimdScanners.CharClassFastKind.Any
                or SimdScanners.CharClassFastKind.NegatedSingleChar
                or SimdScanners.CharClassFastKind.NegatedTwoChars
                or SimdScanners.CharClassFastKind.NegatedThreeChars
                or SimdScanners.CharClassFastKind.NegatedSearchValues
                or SimdScanners.CharClassFastKind.NegatedWhiteSpace)
            {
                return new WildcardFastMatcher(wcomp);
            }
        }

        // 6. Pure quantified character class (e.g. \d+, \w+, [a-z]+, [^\s]+, [0-9]{4}, \b\w+\b, \p{Script=Greek}+, [[a-z]--[aeiou]]{5,})
        if (TryMatchCharClassRun(root, out var runCc, out int rMin, out int rMax, out var rType, out bool rAnchorStart, out bool rAnchorEnd, out bool rWordBounded))
        {
            return new CharClassRunFastMatcher(runCc!.GetCompiled(), rMin, rMax, rType, rAnchorStart, rAnchorEnd, rWordBounded);
        }

        return null;
    }

    private static bool IsBmpNonSurrogateString(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (char.IsSurrogate(s[i])) return false;
        return true;
    }

    private static bool TryMatchAnchoredLiteral(
        RegExpNode root,
        out AtomNode? atom,
        out bool anchorStart,
        out bool anchorStartMl,
        out bool anchorEnd,
        out bool anchorEndMl)
    {
        atom = null;
        anchorStart = false;
        anchorStartMl = false;
        anchorEnd = false;
        anchorEndMl = false;

        if (root is AtomNode direct)
        {
            atom = direct;
            return true;
        }

        if (root is SequenceNode seq && seq.Items.Length is >= 2 and <= 3)
        {
            int idx = 0;
            if (seq.Items[idx] is AssertionNode startA)
            {
                if (startA.AssertionKind == AssertionKind.StartOfInput) { anchorStart = true; idx++; }
                else if (startA.AssertionKind == AssertionKind.StartOfLine) { anchorStartMl = true; idx++; }
                else return false;
            }
            if (idx >= seq.Items.Length || seq.Items[idx] is not AtomNode mid) return false;
            atom = mid;
            idx++;
            if (idx < seq.Items.Length)
            {
                if (seq.Items[idx] is AssertionNode endA)
                {
                    if (endA.AssertionKind == AssertionKind.EndOfInput) { anchorEnd = true; idx++; }
                    else if (endA.AssertionKind == AssertionKind.EndOfLine) { anchorEndMl = true; idx++; }
                    else return false;
                }
                else return false;
            }
            return idx == seq.Items.Length;
        }

        return false;
    }

    private static bool TryMatchCharClassRun(
        RegExpNode root,
        out CharClassNode? cc,
        out int min,
        out int max,
        out QuantifierType qType,
        out bool anchorStart,
        out bool anchorEnd,
        out bool wordBounded)
    {
        cc = null;
        min = 0;
        max = 0;
        qType = QuantifierType.Greedy;
        anchorStart = false;
        anchorEnd = false;
        wordBounded = false;

        if (root is QuantifierNode q && q.Min >= 1 && q.Body is CharClassNode qcc && !qcc.IsEmpty)
        {
            var comp = qcc.GetCompiled();
            // Allow full Unicode-mode classes (even with astral ranges like \p{Script=Greek}+ or \p{Letter}+)
            // when min == 1 and max == int.MaxValue (greedy/possessive): >= 1 UTF-16 code unit == >= 1 code point!
            if (comp.CanStepBmpFast || (q.Min == 1 && q.Max == int.MaxValue && q.QuantifierType != QuantifierType.NonGreedy))
            {
                cc = qcc;
                min = q.Min;
                max = q.Max;
                qType = q.QuantifierType;
                return true;
            }
        }

        if (root is SequenceNode seq && seq.Items.Length is >= 2 and <= 3)
        {
            // Check \b\w+\b specifically!
            if (seq.Items.Length == 3
                && seq.Items[0] is AssertionNode a0 && a0.AssertionKind == AssertionKind.WordBoundary && !a0.UnicodeIgnoreCase
                && seq.Items[1] is QuantifierNode qMid && qMid.Min >= 1 && qMid.Max == int.MaxValue && qMid.QuantifierType != QuantifierType.NonGreedy
                && qMid.Body is CharClassNode wcc && wcc.GetCompiled().CanStepBmpFast && CodePointRangeOps.SequenceEqual(wcc.Ranges, UnicodeData.AsciiWord)
                && seq.Items[2] is AssertionNode a2 && a2.AssertionKind == AssertionKind.WordBoundary && !a2.UnicodeIgnoreCase)
            {
                cc = wcc;
                min = qMid.Min;
                max = qMid.Max;
                qType = QuantifierType.Possessive;
                wordBounded = true;
                return true;
            }

            // Check ^[class]+$, ^[class]+, [class]+$
            int idx = 0;
            if (seq.Items[idx] is AssertionNode sA && sA.AssertionKind == AssertionKind.StartOfInput)
            {
                anchorStart = true;
                idx++;
            }
            if (idx >= seq.Items.Length || seq.Items[idx] is not QuantifierNode q2 || q2.Min < 1 || q2.Body is not CharClassNode cc2 || cc2.IsEmpty || !cc2.GetCompiled().CanStepBmpFast)
                return false;
            idx++;
            if (idx < seq.Items.Length)
            {
                if (seq.Items[idx] is AssertionNode eA && eA.AssertionKind == AssertionKind.EndOfInput)
                {
                    anchorEnd = true;
                    idx++;
                }
                else return false;
            }
            if (idx != seq.Items.Length) return false;
            cc = cc2;
            min = q2.Min;
            max = q2.Max;
            qType = q2.QuantifierType;
            return true;
        }

        return false;
    }
}

public sealed class EmptyFastMatcher : SpecializedMatcher
{
    public override bool TryFindMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, out int matchStart, out int matchEnd)
    {
        if ((uint)startIndex <= (uint)text.Length)
        {
            matchStart = startIndex;
            matchEnd = startIndex;
            return true;
        }
        matchStart = -1;
        matchEnd = -1;
        return false;
    }
}

public sealed class LiteralFastMatcher : SpecializedMatcher
{
    private readonly string _literal;
    private readonly bool _anchorStart;
    private readonly bool _anchorStartMl;
    private readonly bool _anchorEnd;
    private readonly bool _anchorEndMl;

    public LiteralFastMatcher(string literal, bool anchorStart, bool anchorStartMl, bool anchorEnd, bool anchorEndMl)
    {
        _literal = literal;
        _anchorStart = anchorStart;
        _anchorStartMl = anchorStartMl;
        _anchorEnd = anchorEnd;
        _anchorEndMl = anchorEndMl;
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, out int matchStart, out int matchEnd)
    {
        int nLen = _literal.Length;
        int tLen = text.Length;
        if (startIndex + nLen > tLen) { matchStart = matchEnd = -1; return false; }

        // Fastest unanchored non-sticky path: 2-anchor AVX2 or Span.IndexOf!
        if (!sticky && !_anchorStart && !_anchorStartMl && !_anchorEnd && !_anchorEndMl)
        {
            int idx = nLen == 1
                ? text.Slice(startIndex).IndexOf(_literal[0])
                : SimdScanners.IndexOfLiteralFast(text.Slice(startIndex), _literal);
            if (idx < 0) { matchStart = matchEnd = -1; return false; }
            matchStart = startIndex + idx;
            matchEnd = matchStart + nLen;
            return true;
        }

        if (_anchorStart || sticky)
        {
            int pos = startIndex;
            if (_anchorStart && pos != 0) { matchStart = matchEnd = -1; return false; }
            if (_anchorStartMl && pos != 0 && !UnicodeData.IsLineTerminator(text[pos - 1])) { matchStart = matchEnd = -1; return false; }
            if (_anchorEnd && pos + nLen != tLen) { matchStart = matchEnd = -1; return false; }
            if (_anchorEndMl && pos + nLen != tLen && !UnicodeData.IsLineTerminator(text[pos + nLen])) { matchStart = matchEnd = -1; return false; }
            ref char hRef = ref MemoryMarshal.GetReference(text);
            if (SimdScanners.EqualsLiteralAt(ref hRef, pos, _literal))
            {
                matchStart = pos;
                matchEnd = pos + nLen;
                return true;
            }
            matchStart = matchEnd = -1;
            return false;
        }

        if (_anchorEnd && !_anchorStartMl)
        {
            int pos = tLen - nLen;
            if (pos < startIndex) { matchStart = matchEnd = -1; return false; }
            ref char hRef = ref MemoryMarshal.GetReference(text);
            if (SimdScanners.EqualsLiteralAt(ref hRef, pos, _literal))
            {
                matchStart = pos;
                matchEnd = tLen;
                return true;
            }
            matchStart = matchEnd = -1;
            return false;
        }

        // Multiline anchored search
        int cur = startIndex;
        while (cur + nLen <= tLen)
        {
            int idx = text.Slice(cur).IndexOf(_literal.AsSpan());
            if (idx < 0) break;
            int cand = cur + idx;
            bool okStart = !_anchorStartMl || cand == 0 || UnicodeData.IsLineTerminator(text[cand - 1]);
            bool okEnd = (!_anchorEnd || cand + nLen == tLen)
                && (!_anchorEndMl || cand + nLen == tLen || UnicodeData.IsLineTerminator(text[cand + nLen]));
            if (okStart && okEnd)
            {
                matchStart = cand;
                matchEnd = cand + nLen;
                return true;
            }
            cur = cand + 1;
        }

        matchStart = matchEnd = -1;
        return false;
    }

    public override int CountMatches(ReadOnlySpan<char> text, int startIndex)
    {
        if (!_anchorStart && !_anchorStartMl && !_anchorEnd && !_anchorEndMl && _literal.Length > 0)
        {
            int count = 0;
            int nLen = _literal.Length;
            ReadOnlySpan<char> rem = text.Slice(startIndex);
            if (nLen == 1)
            {
                char ch = _literal[0];
                int idx;
                while ((idx = rem.IndexOf(ch)) >= 0)
                {
                    count++;
                    rem = rem.Slice(idx + 1);
                }
            }
            else
            {
                int idx;
                while ((idx = SimdScanners.IndexOfLiteralFast(rem, _literal)) >= 0)
                {
                    count++;
                    rem = rem.Slice(idx + nLen);
                }
            }
            return count;
        }
        return base.CountMatches(text, startIndex);
    }

    public override int FindMatches(ReadOnlySpan<char> text, int startIndex, Span<RegExpMatchSpan> destination)
    {
        if (!_anchorStart && !_anchorStartMl && !_anchorEnd && !_anchorEndMl && _literal.Length > 0)
        {
            int count = 0;
            int maxCount = destination.Length;
            int nLen = _literal.Length;
            int pos = startIndex;
            int tLen = text.Length;
            if (nLen == 1)
            {
                char ch = _literal[0];
                while (count < maxCount && pos < tLen)
                {
                    int idx = text.Slice(pos).IndexOf(ch);
                    if (idx < 0) break;
                    int matchStart = pos + idx;
                    destination[count++] = new RegExpMatchSpan(matchStart, 1);
                    pos = matchStart + 1;
                }
            }
            else
            {
                ReadOnlySpan<char> litSpan = _literal.AsSpan();
                while (count < maxCount && pos + nLen <= tLen)
                {
                    int idx = text.Slice(pos).IndexOf(litSpan);
                    if (idx < 0) break;
                    int matchStart = pos + idx;
                    destination[count++] = new RegExpMatchSpan(matchStart, nLen);
                    pos = matchStart + nLen;
                }
            }
            return count;
        }
        return base.FindMatches(text, startIndex, destination);
    }
}

public sealed class AsciiIgnoreCaseLiteralFastMatcher : SpecializedMatcher
{
    private readonly SimdScanners.AsciiIgnoreCaseLiteral _lit;
    private readonly bool _anchorStart;
    private readonly bool _anchorStartMl;
    private readonly bool _anchorEnd;
    private readonly bool _anchorEndMl;

    public AsciiIgnoreCaseLiteralFastMatcher(string literal, bool anchorStart, bool anchorStartMl, bool anchorEnd, bool anchorEndMl)
    {
        _lit = new SimdScanners.AsciiIgnoreCaseLiteral(literal);
        _anchorStart = anchorStart;
        _anchorStartMl = anchorStartMl;
        _anchorEnd = anchorEnd;
        _anchorEndMl = anchorEndMl;
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, out int matchStart, out int matchEnd)
    {
        int nLen = _lit.Length;
        int tLen = text.Length;
        if (startIndex + nLen > tLen) { matchStart = matchEnd = -1; return false; }

        if (!sticky && !_anchorStart && !_anchorStartMl && !_anchorEnd && !_anchorEndMl)
        {
            int idx = SimdScanners.IndexOfIgnoreCaseAscii(text.Slice(startIndex), _lit);
            if (idx < 0) { matchStart = matchEnd = -1; return false; }
            matchStart = startIndex + idx;
            matchEnd = matchStart + nLen;
            return true;
        }

        if (_anchorStart || sticky)
        {
            int pos = startIndex;
            if (_anchorStart && pos != 0) { matchStart = matchEnd = -1; return false; }
            if (_anchorStartMl && pos != 0 && !UnicodeData.IsLineTerminator(text[pos - 1])) { matchStart = matchEnd = -1; return false; }
            if (_anchorEnd && pos + nLen != tLen) { matchStart = matchEnd = -1; return false; }
            if (_anchorEndMl && pos + nLen != tLen && !UnicodeData.IsLineTerminator(text[pos + nLen])) { matchStart = matchEnd = -1; return false; }
            ref char hRef = ref MemoryMarshal.GetReference(text);
            if (SimdScanners.EqualsAsciiIgnoreCaseAt(ref hRef, pos, _lit))
            {
                matchStart = pos;
                matchEnd = pos + nLen;
                return true;
            }
            matchStart = matchEnd = -1;
            return false;
        }

        int cur = startIndex;
        while (cur + nLen <= tLen)
        {
            int idx = SimdScanners.IndexOfIgnoreCaseAscii(text.Slice(cur), _lit);
            if (idx < 0) break;
            int cand = cur + idx;
            bool okStart = !_anchorStartMl || cand == 0 || UnicodeData.IsLineTerminator(text[cand - 1]);
            bool okEnd = (!_anchorEnd || cand + nLen == tLen)
                && (!_anchorEndMl || cand + nLen == tLen || UnicodeData.IsLineTerminator(text[cand + nLen]));
            if (okStart && okEnd)
            {
                matchStart = cand;
                matchEnd = cand + nLen;
                return true;
            }
            cur = cand + 1;
        }

        matchStart = matchEnd = -1;
        return false;
    }

    public override int CountMatches(ReadOnlySpan<char> text, int startIndex)
    {
        if (!_anchorStart && !_anchorStartMl && !_anchorEnd && !_anchorEndMl && _lit.Length > 0)
        {
            int count = 0;
            int nLen = _lit.Length;
            ReadOnlySpan<char> rem = text.Slice(startIndex);
            int idx;
            while ((idx = SimdScanners.IndexOfIgnoreCaseAscii(rem, _lit)) >= 0)
            {
                count++;
                rem = rem.Slice(idx + nLen);
            }
            return count;
        }
        return base.CountMatches(text, startIndex);
    }
}

public sealed class UnicodeIgnoreCaseLiteralFastMatcher : SpecializedMatcher
{
    private readonly SimdScanners.UnicodeIgnoreCaseLiteral _lit;
    private readonly bool _anchorStart;
    private readonly bool _anchorStartMl;
    private readonly bool _anchorEnd;
    private readonly bool _anchorEndMl;

    public UnicodeIgnoreCaseLiteralFastMatcher(string literal, bool unicodeMode, bool anchorStart, bool anchorStartMl, bool anchorEnd, bool anchorEndMl)
    {
        _lit = new SimdScanners.UnicodeIgnoreCaseLiteral(literal, unicodeMode);
        _anchorStart = anchorStart;
        _anchorStartMl = anchorStartMl;
        _anchorEnd = anchorEnd;
        _anchorEndMl = anchorEndMl;
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, out int matchStart, out int matchEnd)
    {
        int nLen = _lit.Length;
        int tLen = text.Length;
        if (startIndex + nLen > tLen) { matchStart = matchEnd = -1; return false; }

        if (!sticky && !_anchorStart && !_anchorStartMl && !_anchorEnd && !_anchorEndMl)
        {
            int idx = SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(startIndex), _lit);
            if (idx < 0) { matchStart = matchEnd = -1; return false; }
            matchStart = startIndex + idx;
            matchEnd = matchStart + nLen;
            return true;
        }

        if (_anchorStart || sticky)
        {
            int pos = startIndex;
            if (_anchorStart && pos != 0) { matchStart = matchEnd = -1; return false; }
            if (_anchorStartMl && pos != 0 && !UnicodeData.IsLineTerminator(text[pos - 1])) { matchStart = matchEnd = -1; return false; }
            if (_anchorEnd && pos + nLen != tLen) { matchStart = matchEnd = -1; return false; }
            if (_anchorEndMl && pos + nLen != tLen && !UnicodeData.IsLineTerminator(text[pos + nLen])) { matchStart = matchEnd = -1; return false; }
            ref char hRef = ref MemoryMarshal.GetReference(text);
            if (SimdScanners.EqualsUnicodeIgnoreCaseAt(ref hRef, tLen, pos, _lit.Original, _lit.UnicodeMode))
            {
                matchStart = pos;
                matchEnd = pos + nLen;
                return true;
            }
            matchStart = matchEnd = -1;
            return false;
        }

        int cur = startIndex;
        while (cur + nLen <= tLen)
        {
            int idx = SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(cur), _lit);
            if (idx < 0) break;
            int cand = cur + idx;
            bool okStart = !_anchorStartMl || cand == 0 || UnicodeData.IsLineTerminator(text[cand - 1]);
            bool okEnd = (!_anchorEnd || cand + nLen == tLen)
                && (!_anchorEndMl || cand + nLen == tLen || UnicodeData.IsLineTerminator(text[cand + nLen]));
            if (okStart && okEnd)
            {
                matchStart = cand;
                matchEnd = cand + nLen;
                return true;
            }
            cur = cand + 1;
        }

        matchStart = matchEnd = -1;
        return false;
    }

    public override int CountMatches(ReadOnlySpan<char> text, int startIndex)
    {
        if (!_anchorStart && !_anchorStartMl && !_anchorEnd && !_anchorEndMl && _lit.Length > 0)
        {
            int count = 0;
            int nLen = _lit.Length;
            ReadOnlySpan<char> rem = text.Slice(startIndex);
            int idx;
            while ((idx = SimdScanners.IndexOfIgnoreCaseUnicode(rem, _lit)) >= 0)
            {
                count++;
                rem = rem.Slice(idx + nLen);
            }
            return count;
        }
        return base.CountMatches(text, startIndex);
    }
}

public sealed class MultiLiteralFastMatcher : SpecializedMatcher
{
    private readonly TeddyScanner _teddy;

    public MultiLiteralFastMatcher(string[] literals, bool ignoreCase, bool unicodeMode)
    {
        _teddy = new TeddyScanner(literals, ignoreCase, unicodeMode);
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, out int matchStart, out int matchEnd)
    {
        int tLen = text.Length;
        if (startIndex >= tLen) { matchStart = matchEnd = -1; return false; }

        if (sticky)
        {
            if (_teddy.TryMatchExactAt(text, startIndex, out int mLen))
            {
                matchStart = startIndex;
                matchEnd = startIndex + mLen;
                return true;
            }
            matchStart = matchEnd = -1;
            return false;
        }

        int idx = _teddy.IndexOfAny(text.Slice(startIndex), out int len);
        if (idx < 0) { matchStart = matchEnd = -1; return false; }
        matchStart = startIndex + idx;
        matchEnd = matchStart + len;
        return true;
    }

    public override int CountMatches(ReadOnlySpan<char> text, int startIndex)
    {
        int count = 0;
        ReadOnlySpan<char> rem = text.Slice(startIndex);
        int idx;
        while ((idx = _teddy.IndexOfAny(rem, out int mLen)) >= 0)
        {
            count++;
            rem = rem.Slice(idx + mLen);
        }
        return count;
    }
}

public sealed class WildcardFastMatcher : SpecializedMatcher
{
    private readonly SimdScanners.CompiledCharClass _cc;

    public WildcardFastMatcher(SimdScanners.CompiledCharClass cc)
    {
        _cc = cc;
    }

    public override bool IsMatchFast(ReadOnlySpan<char> text, int startIndex, bool sticky) =>
        (uint)startIndex <= (uint)text.Length;

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, out int matchStart, out int matchEnd)
    {
        if ((uint)startIndex > (uint)text.Length) { matchStart = matchEnd = -1; return false; }
        matchStart = startIndex;
        if (_cc.FastKind == SimdScanners.CharClassFastKind.Any)
        {
            matchEnd = text.Length;
            return true;
        }
        int runLen = _cc.CountMatchingPrefix(text.Slice(startIndex));
        matchEnd = startIndex + runLen;
        return true;
    }

    public override int CountMatches(ReadOnlySpan<char> text, int startIndex)
    {
        int len = text.Length;
        if ((uint)startIndex > (uint)len) return 0;

        if (_cc.FastKind == SimdScanners.CharClassFastKind.Any)
        {
            // `.* /s`: matches [startIndex..len], then if non-empty matches empty [len..len]!
            return startIndex < len ? 2 : 1;
        }

        int count = 0;
        int pos = startIndex;
        if (_cc.FastKind == SimdScanners.CharClassFastKind.NegatedSingleChar)
        {
            char stop = _cc.C0;
            while (pos <= len)
            {
                if (pos == len) { count++; break; }
                int idx = text.Slice(pos).IndexOf(stop);
                if (idx < 0) { count += 2; break; }
                if (idx == 0) { count++; pos++; }
                else { count += 2; pos += idx + 1; }
            }
            return count;
        }

        while (pos <= len)
        {
            if (pos == len) { count++; break; }
            int runLen = _cc.CountMatchingPrefix(text.Slice(pos));
            if (pos + runLen == len)
            {
                count += runLen == 0 ? 1 : 2;
                break;
            }
            if (runLen == 0) { count++; pos++; }
            else { count += 2; pos += runLen + 1; }
        }
        return count;
    }
}

public sealed class CharClassRunFastMatcher : SpecializedMatcher
{
    private readonly SimdScanners.CompiledCharClass _cc;
    private readonly int _min;
    private readonly int _max;
    private readonly QuantifierType _qType;
    private readonly bool _anchorStart;
    private readonly bool _anchorEnd;
    private readonly bool _wordBounded;

    public CharClassRunFastMatcher(
        SimdScanners.CompiledCharClass cc,
        int min,
        int max,
        QuantifierType qType,
        bool anchorStart,
        bool anchorEnd,
        bool wordBounded)
    {
        _cc = cc;
        _min = min;
        _max = max;
        _qType = qType;
        _anchorStart = anchorStart;
        _anchorEnd = anchorEnd;
        _wordBounded = wordBounded;
    }

    public override bool IsMatchFast(ReadOnlySpan<char> text, int startIndex, bool sticky)
    {
        if (!sticky && !_anchorStart && !_anchorEnd && !_wordBounded && _min == 1)
        {
            if ((uint)startIndex >= (uint)text.Length) return false;
            return _cc.IndexOfMatch(text.Slice(startIndex)) >= 0;
        }
        return TryFindMatch(text, startIndex, sticky, out _, out _);
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startIndex, bool sticky, out int matchStart, out int matchEnd)
    {
        int tLen = text.Length;
        if (startIndex + _min > tLen) { matchStart = matchEnd = -1; return false; }

        if (_anchorStart || sticky)
        {
            int pos = startIndex;
            if (_anchorStart && pos != 0) { matchStart = matchEnd = -1; return false; }
            if (_wordBounded && pos > 0 && UnicodeData.IsAsciiWordChar(text[pos - 1])) { matchStart = matchEnd = -1; return false; }

            if (_min == 1 && _max == 1 && !_cc.CanStepBmpFast)
            {
                char c = text[pos];
                int cp = c;
                int step = 1;
                if (_cc.UnicodeMode && char.IsHighSurrogate(c) && pos + 1 < tLen && char.IsLowSurrogate(text[pos + 1]))
                {
                    cp = 0x10000 + ((c - 0xD800) << 10) + (text[pos + 1] - 0xDC00);
                    step = 2;
                }
                else if (_cc.UnicodeMode && char.IsLowSurrogate(c) && pos > 0 && char.IsHighSurrogate(text[pos - 1]))
                {
                    matchStart = matchEnd = -1;
                    return false;
                }
                if (!_cc.MatchesCodePoint(cp) || (_anchorEnd && pos + step != tLen))
                {
                    matchStart = matchEnd = -1;
                    return false;
                }
                matchStart = pos;
                matchEnd = pos + step;
                return true;
            }

            int runLen = _cc.CountMatchingPrefix(text.Slice(pos));
            if (runLen < _min) { matchStart = matchEnd = -1; return false; }
            int take = _qType == QuantifierType.NonGreedy ? _min : Math.Min(runLen, _max);
            if (_anchorEnd)
            {
                if (pos + runLen != tLen || runLen > _max) { matchStart = matchEnd = -1; return false; }
                take = runLen;
            }
            matchStart = pos;
            matchEnd = pos + take;
            return true;
        }

        int cur = startIndex;

        // If \b\w+\b and we start inside a word, skip past the rest of the current word first!
        if (_wordBounded && cur > 0 && UnicodeData.IsAsciiWordChar(text[cur - 1]))
        {
            int skip = _cc.CountMatchingPrefix(text.Slice(cur));
            cur += skip;
        }

        if (_anchorEnd)
        {
            // Match must end at tLen! Walk backward from tLen over _cc
            int endRun = 0;
            int maxWalk = Math.Min(tLen - cur, _max);
            while (endRun < maxWalk && _cc.MatchesBmp(text[tLen - 1 - endRun])) endRun++;
            if (endRun < _min) { matchStart = matchEnd = -1; return false; }
            // Greedy takes earliest start (longest run ending at tLen), lazy still takes earliest start in ECMAScript!
            matchStart = tLen - endRun;
            matchEnd = tLen;
            return true;
        }

        while (cur + _min <= tLen)
        {
            int pos;
            // Fast short-string check: avoid SearchValues setup if text[cur] already matches!
            if (_cc.CanStepBmpFast && _cc.MatchesBmp(text[cur]))
            {
                pos = cur;
            }
            else
            {
                int idx = _cc.IndexOfMatch(text.Slice(cur));
                if (idx < 0) break;
                pos = cur + idx;
            }

            if (_min == 1 && _max == 1)
            {
                int step = 1;
                if (!_cc.CanStepBmpFast && _cc.UnicodeMode && pos + 1 < tLen
                    && char.IsHighSurrogate(text[pos]) && char.IsLowSurrogate(text[pos + 1]))
                {
                    step = 2;
                }
                matchStart = pos;
                matchEnd = pos + step;
                return true;
            }

            // Compute full matching run starting at pos
            int runLen = _cc.CanStepBmpFast
                ? 1 + _cc.CountMatchingPrefix(text.Slice(pos + 1))
                : _cc.CountMatchingPrefix(text.Slice(pos));
            if (runLen >= _min)
            {
                int take = _qType == QuantifierType.NonGreedy ? _min : Math.Min(runLen, _max);
                matchStart = pos;
                matchEnd = pos + take;
                return true;
            }
            cur = pos + Math.Max(1, runLen);
        }

        matchStart = matchEnd = -1;
        return false;
    }

    public override int CountMatches(ReadOnlySpan<char> text, int startIndex)
    {
        if (!_anchorStart && !_anchorEnd)
        {
            if (_min == 1 && _max == 1 && !_wordBounded)
            {
                return _cc.CountSingleCodePointMatches(text, startIndex);
            }

            int tLen = text.Length;
            int cur = startIndex;
            int count = 0;

            if (_wordBounded && cur > 0 && UnicodeData.IsAsciiWordChar(text[cur - 1]))
            {
                cur += _cc.CountMatchingPrefix(text.Slice(cur));
            }

            while (cur + _min <= tLen)
            {
                int idx = _cc.IndexOfMatch(text.Slice(cur));
                if (idx < 0) break;
                int pos = cur + idx;
                if (_min == 1 && _max == 1)
                {
                    count++;
                    cur = pos + 1;
                    continue;
                }
                int runLen = 1 + _cc.CountMatchingPrefix(text.Slice(pos + 1));
                if (runLen >= _min)
                {
                    int take = _qType == QuantifierType.NonGreedy ? _min : Math.Min(runLen, _max);
                    count++;
                    cur = pos + take;
                    if (_wordBounded && take < runLen)
                    {
                        cur = pos + runLen;
                    }
                }
                else
                {
                    cur = pos + runLen;
                }
            }
            return count;
        }
        return base.CountMatches(text, startIndex);
    }

    public override int FindMatches(ReadOnlySpan<char> text, int startIndex, Span<RegExpMatchSpan> destination)
    {
        if (!_anchorStart && !_anchorEnd && _cc.CanStepBmpFast && _min >= 1)
        {
            int tLen = text.Length;
            int cur = startIndex;
            int count = 0;
            int maxCount = destination.Length;
            ref char textRef = ref MemoryMarshal.GetReference(text);

            if (_wordBounded && cur > 0 && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref textRef, cur - 1)))
            {
                while (cur < tLen && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref textRef, cur))) cur++;
            }

            if (_cc.IsAsciiOnly
                && _min == 1
                && _max == int.MaxValue
                && _qType != QuantifierType.NonGreedy)
            {
                ref byte tblRef = ref Polyfill.GetArrayDataReference(_cc.GetAsciiLookupTable());
                while (count < maxCount && cur < tLen)
                {
                    int gapEnd = Math.Min(cur + 16, tLen);
                    while (cur < gapEnd)
                    {
                        uint ch = Unsafe.Add(ref textRef, cur);
                        if (ch < 128 && Unsafe.Add(ref tblRef, (nint)ch) != 0) break;
                        cur++;
                    }
                    if (cur == gapEnd && cur < tLen)
                    {
                        uint ch = Unsafe.Add(ref textRef, cur);
                        if (ch >= 128 || Unsafe.Add(ref tblRef, (nint)ch) == 0)
                        {
                            int idx = _cc.IndexOfMatch(text.Slice(cur));
                            if (idx < 0) break;
                            cur += idx;
                        }
                    }
                    if (cur >= tLen) break;

                    int start = cur;
                    cur++;
                    int runEnd = Math.Min(cur + 24, tLen);
                    while (cur < runEnd)
                    {
                        uint ch = Unsafe.Add(ref textRef, cur);
                        if (ch >= 128 || Unsafe.Add(ref tblRef, (nint)ch) == 0) break;
                        cur++;
                    }
                    if (cur == runEnd && cur < tLen)
                    {
                        uint ch = Unsafe.Add(ref textRef, cur);
                        if (ch < 128 && Unsafe.Add(ref tblRef, (nint)ch) != 0)
                        {
                            cur += _cc.CountMatchingPrefix(text.Slice(cur));
                        }
                    }

                    destination[count++] = new RegExpMatchSpan(start, cur - start);
                }
                return count;
            }

            while (count < maxCount && cur + _min <= tLen)
            {
                int pos;
                if (_cc.MatchesBmp(Unsafe.Add(ref textRef, cur)))
                {
                    pos = cur;
                }
                else
                {
                    int idx = _cc.IndexOfMatch(text.Slice(cur));
                    if (idx < 0) break;
                    pos = cur + idx;
                }

                if (_min == 1 && _max == 1)
                {
                    destination[count++] = new RegExpMatchSpan(pos, 1);
                    cur = pos + 1;
                    continue;
                }

                int runLen = 1 + _cc.CountMatchingPrefix(text.Slice(pos + 1));
                if (runLen >= _min)
                {
                    int take = _qType == QuantifierType.NonGreedy ? _min : Math.Min(runLen, _max);
                    destination[count++] = new RegExpMatchSpan(pos, take);
                    cur = _wordBounded && take < runLen ? pos + runLen : pos + take;
                }
                else
                {
                    cur = pos + runLen;
                }
            }
            return count;
        }
        return base.FindMatches(text, startIndex, destination);
    }
}
