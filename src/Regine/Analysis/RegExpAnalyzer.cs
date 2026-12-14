using Regine.Ast;
using Regine.Unicode;

namespace Regine.Analysis;

public sealed class AnalyzedRegExp
{
    public required ParsedRegExp Parsed { get; init; }
    public required RegExpNode OptimizedRoot { get; init; }
    public required int MinLength { get; init; }
    public required int MaxLength { get; init; }
    public required bool IsStartAnchored { get; init; }
    public required bool IsMultilineStartAnchored { get; init; }
    public required bool IsEndAnchored { get; init; }
    public required bool HasCaptures { get; init; }
    public required bool HasBackreferences { get; init; }
    public required bool HasLookaround { get; init; }
    public required bool HasLookbehind { get; init; }
    public required bool IsLinearEligible { get; init; }
    public required bool HasAmbiguousNestedQuantifier { get; init; }
    public required Prefilter Prefilter { get; init; }
}

/// <summary>
/// Optimizes and statically analyzes a parsed RegExp AST:
/// 1. Flattening, literal coalescing, single-char alternation -> CharClass collapse, prefix factoring
/// 2. Min/Max length computation &amp; capture ranges inside quantifiers/lookarounds
/// 3. Auto-atomicity (possessive promotion) via follow-set disjointness analysis
/// 4. Prefilter &amp; linear-engine eligibility analysis
/// </summary>
public static class RegExpAnalyzer
{
    public static AnalyzedRegExp Analyze(ParsedRegExp parsed)
    {
        List<int>? enclosingCaptures = parsed.CaptureCount > 0 ? new List<int>(4) : null;
        RegExpNode root = OptimizeNode(parsed.Root, enclosingCaptures);

        bool hasCaptures = parsed.CaptureCount > 0;
        bool hasBackrefs = false;
        bool hasLookaround = false;
        bool hasLookbehind = false;
        bool hasLoneSurrogate = false;
        bool hasAstral = false;
        bool hasUnicodeIgnoreCase = false;

        ComputeMetadata(root, ref hasBackrefs, ref hasLookaround, ref hasLookbehind, ref hasLoneSurrogate, ref hasAstral, ref hasUnicodeIgnoreCase);

        // Collapse zero-width quantifiers (e.g. `((?=x)|()|){4,5}?` -> `((?=x)|()|)`, `(()){0,5}` -> empty)
        // in one bottom-up pass to eliminate pathological zero-width backtracking explosions!
        bool simplified = false;
        root = SimplifyZeroWidthLoops(root, out _, ref simplified);
        if (simplified)
        {
            enclosingCaptures?.Clear();
            root = OptimizeNode(root, enclosingCaptures);
            hasBackrefs = false;
            hasLookaround = false;
            hasLookbehind = false;
            hasLoneSurrogate = false;
            hasAstral = false;
            hasUnicodeIgnoreCase = false;
            ComputeMetadata(root, ref hasBackrefs, ref hasLookaround, ref hasLookbehind, ref hasLoneSurrogate, ref hasAstral, ref hasUnicodeIgnoreCase);
        }

        // Auto-atomicity (possessive promotion): huge win over naive backtracking!
        ApplyAutoAtomicity(root, followSet: null, followAllowsEndOfInput: true, atEndOfMatch: true);

        bool isStartAnchored = IsAlwaysStartAnchored(root, multiline: false);
        bool isMultilineStartAnchored = !isStartAnchored && IsAlwaysStartAnchored(root, multiline: true);
        bool isEndAnchored = IsAlwaysEndAnchored(root);

        // Linear DFA/NFA engine eligibility: no backrefs, no lookarounds, BMP non-surrogate only (safe for BOTH non-u and /u!)
        bool unicodeMode = parsed.Flags.IsUnicodeMode();
        bool isLinearEligible = !hasBackrefs && !hasLookaround && !hasLoneSurrogate && !hasAstral
            && !hasUnicodeIgnoreCase && !(unicodeMode && (parsed.Flags & RegExpFlags.IgnoreCase) != 0);

        // Detect potentially catastrophic backtracking shapes (star-height >= 2 or ambiguous repeated alternation like (a|aa)+)
        bool hasAmbiguousNestedQuantifier = isLinearEligible && DetectAmbiguousNestedQuantifier(root, insideUnboundedLoop: false);

        var prefilter = PrefilterAnalyzer.Extract(root, parsed.Flags, isStartAnchored, isMultilineStartAnchored, hasBackrefs, hasLookbehind);

        return new AnalyzedRegExp
        {
            Parsed = parsed,
            OptimizedRoot = root,
            MinLength = root.MinLength,
            MaxLength = root.MaxLength,
            IsStartAnchored = isStartAnchored,
            IsMultilineStartAnchored = isMultilineStartAnchored,
            IsEndAnchored = isEndAnchored,
            HasCaptures = hasCaptures,
            HasBackreferences = hasBackrefs,
            HasLookaround = hasLookaround,
            HasLookbehind = hasLookbehind,
            IsLinearEligible = isLinearEligible,
            HasAmbiguousNestedQuantifier = hasAmbiguousNestedQuantifier,
            Prefilter = prefilter,
        };
    }

    /// <summary>
    /// Detects classic exponential-backtracking (ReDoS) shapes at compile time so linear-eligible patterns
    /// can route directly to the O(n) Lazy DFA / PikeVM instead of waiting for backtrack budget exhaustion:
    /// - Nested unbounded non-possessive quantifiers: `(a+)+`, `(a*)*`, `(x+x+)+`, `([a-z]+\d)+`
    /// - Unbounded quantifier over multi-branch alternation: `(a|aa)+`, `(\d+|\w+)+`
    /// </summary>
    private static bool DetectAmbiguousNestedQuantifier(RegExpNode node, bool insideUnboundedLoop)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    bool isUnbounded = q.Max == int.MaxValue || (q.Max - q.Min) >= 4;
                    if (isUnbounded && q.QuantifierType != QuantifierType.Possessive)
                    {
                        if (insideUnboundedLoop) return true;
                        // Check if body has an overlapping alternation or nested quantifier
                        if (HasMultiBranchAlternative(q.Body)) return true;
                        return DetectAmbiguousNestedQuantifier(q.Body, insideUnboundedLoop: true);
                    }
                    return DetectAmbiguousNestedQuantifier(q.Body, insideUnboundedLoop);
                }
            case RegExpNodeKind.Capture:
                return DetectAmbiguousNestedQuantifier(((CaptureNode)node).Body, insideUnboundedLoop);
            case RegExpNodeKind.Sequence:
                {
                    var items = ((SequenceNode)node).Items;
                    for (int i = 0; i < items.Length; i++)
                        if (DetectAmbiguousNestedQuantifier(items[i], insideUnboundedLoop)) return true;
                    return false;
                }
            case RegExpNodeKind.Alternative:
                {
                    var branches = ((AlternativeNode)node).Branches;
                    for (int i = 0; i < branches.Length; i++)
                        if (DetectAmbiguousNestedQuantifier(branches[i], insideUnboundedLoop)) return true;
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool HasMultiBranchAlternative(RegExpNode node)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Alternative:
                {
                    var alt = (AlternativeNode)node;
                    if (alt.Branches.Length < 2) return false;
                    // Disjoint non-empty branches (e.g. JSON string `[^"\\]|\\.`) cannot cause ambiguous backtracking!
                    if (AreAllBranchesPairwiseDisjoint(alt.Branches)) return false;
                    return true;
                }
            case RegExpNodeKind.Capture:
                return HasMultiBranchAlternative(((CaptureNode)node).Body);
            case RegExpNodeKind.Sequence:
                {
                    var items = ((SequenceNode)node).Items;
                    for (int i = 0; i < items.Length; i++)
                        if (HasMultiBranchAlternative(items[i])) return true;
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool AreAllBranchesPairwiseDisjoint(RegExpNode[] branches)
    {
        var firstSets = new CodePointRange[branches.Length][];
        for (int i = 0; i < branches.Length; i++)
        {
            if (branches[i].MinLength == 0) return false;
            var set = ExtractBranchLeadingChars(branches[i]);
            if (set is null) return false;
            firstSets[i] = set;
        }
        for (int i = 0; i < firstSets.Length; i++)
        {
            for (int j = i + 1; j < firstSets.Length; j++)
            {
                if (!CodePointRangeOps.AreDisjoint(firstSets[i], firstSets[j]))
                    return false;
            }
        }
        return true;
    }

    private static CodePointRange[]? ExtractBranchLeadingChars(RegExpNode node)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.CharClass:
                return ((CharClassNode)node).Ranges;
            case RegExpNodeKind.Atom:
                {
                    var a = (AtomNode)node;
                    if (a.Text.Length == 0 || a.HasLoneSurrogate) return null;
                    int cp = a.UnicodeMode && a.Text.Length >= 2 && char.IsSurrogatePair(a.Text[0], a.Text[1])
                        ? char.ConvertToUtf32(a.Text[0], a.Text[1])
                        : a.Text[0];
                    CodePointRange[] r = [new CodePointRange(cp, cp)];
                    if (a.IgnoreCase) r = UnicodeData.ExpandCaseFold(r, a.UnicodeMode);
                    return r;
                }
            case RegExpNodeKind.Capture:
                return ExtractBranchLeadingChars(((CaptureNode)node).Body);
            case RegExpNodeKind.Sequence:
                {
                    var items = ((SequenceNode)node).Items;
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (items[i].Kind is RegExpNodeKind.Assertion or RegExpNodeKind.Lookaround) continue;
                        return ExtractBranchLeadingChars(items[i]);
                    }
                    return null;
                }
            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    return q.Min >= 1 ? ExtractBranchLeadingChars(q.Body) : null;
                }
            default:
                return null;
        }
    }

    // ---- Pass 1: Tree Simplification, Coalescing & Prefix Factoring ----

    private static RegExpNode OptimizeNode(RegExpNode node, List<int>? enclosingCaptures = null)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
            case RegExpNodeKind.Atom:
            case RegExpNodeKind.Assertion:
                return node;

            case RegExpNodeKind.BackReference:
                {
                    // ECMA-262: A single-target backreference `\k` inside its own enclosing capture group `k`
                    // always reads `undefined` (every enclosing quantifier resets `k` before each iteration),
                    // so it unconditionally matches the empty string!
                    var br = (BackReferenceNode)node;
                    if (br.CaptureIndices.Length == 1 && enclosingCaptures is not null && enclosingCaptures.Contains(br.CaptureIndices[0]))
                        return EmptyNode.Instance;
                    return node;
                }

            case RegExpNodeKind.CharClass:
                {
                    var cc = (CharClassNode)node;
                    // Single BMP non-surrogate char class -> 1-char AtomNode (faster coalescing & literal matching!)
                    if (!cc.HasAstral && cc.Ranges.Length == 1 && cc.Ranges[0].Start == cc.Ranges[0].End)
                    {
                        int cp = cc.Ranges[0].Start;
                        if (!cc.UnicodeMode || cp < 0xD800 || cp > 0xDFFF)
                        {
                            return new AtomNode(((char)cp).ToString(), ignoreCase: false, unicodeMode: cc.UnicodeMode);
                        }
                    }
                    return cc;
                }

            case RegExpNodeKind.Capture:
                {
                    var cap = (CaptureNode)node;
                    enclosingCaptures?.Add(cap.Index);
                    cap.Body = OptimizeNode(cap.Body, enclosingCaptures);
                    if (enclosingCaptures is not null) enclosingCaptures.RemoveAt(enclosingCaptures.Count - 1);
                    return cap;
                }

            case RegExpNodeKind.Lookaround:
                {
                    var la = (LookaroundNode)node;
                    la.Body = OptimizeNode(la.Body, enclosingCaptures);
                    return la;
                }

            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    q.Body = OptimizeNode(q.Body, enclosingCaptures);
                    if (q.Min == 1 && q.Max == 1) return q.Body;
                    if (q.Min == 0 && q.Max == 0) return EmptyNode.Instance;
                    if (q.Body.Kind == RegExpNodeKind.Empty) return EmptyNode.Instance;
                    return q;
                }

            case RegExpNodeKind.Sequence:
                return OptimizeSequence((SequenceNode)node, enclosingCaptures);

            case RegExpNodeKind.Alternative:
                return OptimizeAlternative((AlternativeNode)node, enclosingCaptures);

            default:
                return node;
        }
    }

    private static RegExpNode OptimizeSequence(SequenceNode seq, List<int>? enclosingCaptures)
    {
        var flat = new List<RegExpNode>(seq.Items.Length);
        for (int i = 0; i < seq.Items.Length; i++)
        {
            var opt = OptimizeNode(seq.Items[i], enclosingCaptures);
            AppendFlattened(flat, opt);
        }

        if (flat.Count == 0) return EmptyNode.Instance;
        if (flat.Count == 1) return flat[0];

        // Coalesce adjacent compatible AtomNodes
        var merged = new List<RegExpNode>(flat.Count);
        for (int i = 0; i < flat.Count; i++)
        {
            var cur = flat[i];
            if (cur is AtomNode a2 && merged.Count > 0 && merged[^1] is AtomNode a1
                && a1.IgnoreCase == a2.IgnoreCase && a1.UnicodeMode == a2.UnicodeMode
                && !a1.HasLoneSurrogate && !a2.HasLoneSurrogate)
            {
                merged[^1] = new AtomNode(a1.Text + a2.Text, a1.IgnoreCase, a1.UnicodeMode);
            }
            else
            {
                merged.Add(cur);
            }
        }

        if (merged.Count == 1) return merged[0];
        return new SequenceNode(merged.ToArray());
    }

    private static void AppendFlattened(List<RegExpNode> list, RegExpNode node)
    {
        if (node.Kind == RegExpNodeKind.Empty) return;
        if (node is SequenceNode s)
        {
            for (int i = 0; i < s.Items.Length; i++) AppendFlattened(list, s.Items[i]);
        }
        else
        {
            list.Add(node);
        }
    }

    private static RegExpNode OptimizeAlternative(AlternativeNode alt, List<int>? enclosingCaptures)
    {
        var branches = new List<RegExpNode>(alt.Branches.Length);
        bool seenEmpty = false;
        for (int i = 0; i < alt.Branches.Length; i++)
        {
            var opt = OptimizeNode(alt.Branches[i], enclosingCaptures);
            if (opt is AlternativeNode nested)
            {
                for (int j = 0; j < nested.Branches.Length; j++)
                {
                    var b = nested.Branches[j];
                    if (b.Kind == RegExpNodeKind.Empty)
                    {
                        if (seenEmpty) continue;
                        seenEmpty = true;
                    }
                    branches.Add(b);
                }
            }
            else
            {
                if (opt.Kind == RegExpNodeKind.Empty)
                {
                    if (seenEmpty) continue;
                    seenEmpty = true;
                }
                branches.Add(opt);
            }
        }

        if (branches.Count == 0) return EmptyNode.Instance;
        if (branches.Count == 1) return branches[0];

        // Collapse contiguous runs of single-code-point atoms / char-classes into one CharClassNode!
        // E.g. a|e|i|o|u -> [aeiou] (exact same semantics because each branch matches exactly 1 code point!)
        var collapsed = new List<RegExpNode>(branches.Count);
        int idx = 0;
        while (idx < branches.Count)
        {
            if (TryGetSingleCharRanges(branches[idx], out var firstRanges, out bool uMode))
            {
                int runEnd = idx + 1;
                while (runEnd < branches.Count && TryGetSingleCharRanges(branches[runEnd], out _, out bool uMode2) && uMode2 == uMode)
                {
                    runEnd++;
                }

                if (runEnd - idx >= 2)
                {
                    var combined = new List<CodePointRange>(runEnd - idx);
                    for (int k = idx; k < runEnd; k++)
                    {
                        TryGetSingleCharRanges(branches[k], out var rs, out _);
                        combined.AddRange(rs);
                    }
                    collapsed.Add(new CharClassNode(CodePointRangeOps.Normalize(combined), uMode));
                    idx = runEnd;
                    continue;
                }
            }
            collapsed.Add(branches[idx]);
            idx++;
        }

        if (collapsed.Count == 1) return collapsed[0];

        // Factor common literal prefix across ALL branches if all share same flags & non-empty prefix
        // (Preserves exact ECMAScript branch priority order!)
        if (TryFactorCommonPrefix(collapsed, out RegExpNode? factored))
        {
            return factored!;
        }

        return new AlternativeNode(collapsed.ToArray());
    }

    private static bool TryGetSingleCharRanges(RegExpNode node, out CodePointRange[] ranges, out bool unicodeMode)
    {
        if (node is CharClassNode cc)
        {
            ranges = cc.Ranges;
            unicodeMode = cc.UnicodeMode;
            return true;
        }
        if (node is AtomNode atom && !atom.HasLoneSurrogate)
        {
            if (atom.Text.Length == 1)
            {
                int cp = atom.Text[0];
                ranges = [new CodePointRange(cp, cp)];
                if (atom.IgnoreCase) ranges = UnicodeData.ExpandCaseFold(ranges, atom.UnicodeMode);
                unicodeMode = atom.UnicodeMode;
                return true;
            }
            if (atom.UnicodeMode && atom.Text.Length == 2 && char.IsSurrogatePair(atom.Text[0], atom.Text[1]))
            {
                int cp = char.ConvertToUtf32(atom.Text[0], atom.Text[1]);
                ranges = [new CodePointRange(cp, cp)];
                if (atom.IgnoreCase) ranges = UnicodeData.ExpandCaseFold(ranges, true);
                unicodeMode = true;
                return true;
            }
        }
        ranges = [];
        unicodeMode = false;
        return false;
    }

    private static bool TryFactorCommonPrefix(List<RegExpNode> branches, out RegExpNode? result)
    {
        result = null;
        if (branches.Count < 2) return false;

        // Every branch must start with a compatible AtomNode
        AtomNode? firstAtom = GetLeadingAtom(branches[0]);
        if (firstAtom is null || firstAtom.Text.Length == 0 || firstAtom.HasLoneSurrogate) return false;

        int commonLen = firstAtom.Text.Length;
        for (int i = 1; i < branches.Count; i++)
        {
            AtomNode? atom = GetLeadingAtom(branches[i]);
            if (atom is null || atom.IgnoreCase != firstAtom.IgnoreCase || atom.UnicodeMode != firstAtom.UnicodeMode || atom.HasLoneSurrogate)
                return false;

            int max = Math.Min(commonLen, atom.Text.Length);
            int j = 0;
            while (j < max && firstAtom.Text[j] == atom.Text[j]) j++;
            // Don't split a surrogate pair in Unicode mode!
            if (firstAtom.UnicodeMode && j > 0 && char.IsHighSurrogate(firstAtom.Text[j - 1]))
                j--;
            commonLen = j;
            if (commonLen == 0) return false;
        }

        // Preserve pure multi-literal alternations (e.g. `Sherlock|Street`) when the shared prefix is only 1 char,
        // so 3-byte AVX2 Teddy can scan all branches at 32 chars/iter instead of degrading to a 1-char prefilter!
        if (commonLen == 1)
        {
            bool allPlainLitsGe3 = true;
            for (int i = 0; i < branches.Count; i++)
            {
                if (branches[i] is not AtomNode a || a.Text.Length < 3) { allPlainLitsGe3 = false; break; }
            }
            if (allPlainLitsGe3) return false;
        }

        string prefix = firstAtom.Text[..commonLen];
        var newBranches = new RegExpNode[branches.Count];
        for (int i = 0; i < branches.Count; i++)
        {
            newBranches[i] = StripLeadingAtomChars(branches[i], commonLen);
        }

        var prefixNode = new AtomNode(prefix, firstAtom.IgnoreCase, firstAtom.UnicodeMode);
        var tailAlt = OptimizeNode(new AlternativeNode(newBranches));
        result = OptimizeNode(new SequenceNode([prefixNode, tailAlt]));
        return true;
    }

    private static AtomNode? GetLeadingAtom(RegExpNode node) => node switch
    {
        AtomNode a => a,
        SequenceNode s when s.Items.Length > 0 => s.Items[0] as AtomNode,
        _ => null
    };

    private static RegExpNode StripLeadingAtomChars(RegExpNode node, int count)
    {
        if (node is AtomNode a)
        {
            return count == a.Text.Length
                ? EmptyNode.Instance
                : new AtomNode(a.Text.Substring(count), a.IgnoreCase, a.UnicodeMode);
        }
        if (node is SequenceNode s && s.Items[0] is AtomNode first)
        {
            if (count == first.Text.Length)
            {
                if (s.Items.Length == 2) return s.Items[1];
                return new SequenceNode(s.Items.AsSpan(1).ToArray());
            }
            var copy = (RegExpNode[])s.Items.Clone();
            copy[0] = new AtomNode(first.Text.Substring(count), first.IgnoreCase, first.UnicodeMode);
            return new SequenceNode(copy);
        }
        return node;
    }

    // ---- Pass 2: Metadata, Length Bounds & Capture Ranges ----

    private static (int capMin, int capMax) ComputeMetadata(
        RegExpNode node,
        ref bool hasBackrefs,
        ref bool hasLookaround,
        ref bool hasLookbehind,
        ref bool hasLoneSurrogate,
        ref bool hasAstral,
        ref bool hasUnicodeIgnoreCase)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
                node.MinLength = 0;
                node.MaxLength = 0;
                return (0, 0);

            case RegExpNodeKind.Assertion:
                if (((AssertionNode)node).UnicodeIgnoreCase) hasUnicodeIgnoreCase = true;
                node.MinLength = 0;
                node.MaxLength = 0;
                return (0, 0);

            case RegExpNodeKind.Atom:
                {
                    var a = (AtomNode)node;
                    node.MinLength = a.Text.Length;
                    node.MaxLength = a.Text.Length;
                    if (a.HasLoneSurrogate) hasLoneSurrogate = true;
                    if (a.IgnoreCase && a.UnicodeMode) hasUnicodeIgnoreCase = true;
                    if (a.UnicodeMode)
                    {
                        for (int i = 0; i < a.Text.Length; i++)
                        {
                            if (char.IsSurrogate(a.Text[i])) { hasAstral = true; break; }
                        }
                    }
                    return (0, 0);
                }

            case RegExpNodeKind.CharClass:
                {
                    var cc = (CharClassNode)node;
                    if (cc.HasAstral) hasAstral = true;
                    if (cc.MatchesSurrogates) hasLoneSurrogate = true;
                    return (0, 0);
                }

            case RegExpNodeKind.BackReference:
                hasBackrefs = true;
                node.MinLength = 0;
                node.MaxLength = int.MaxValue;
                return (0, 0);

            case RegExpNodeKind.Capture:
                {
                    var c = (CaptureNode)node;
                    var (cMin, cMax) = ComputeMetadata(c.Body, ref hasBackrefs, ref hasLookaround, ref hasLookbehind, ref hasLoneSurrogate, ref hasAstral, ref hasUnicodeIgnoreCase);
                    node.MinLength = c.Body.MinLength;
                    node.MaxLength = c.Body.MaxLength;
                    int lo = cMin == 0 ? c.Index : Math.Min(c.Index, cMin);
                    int hi = cMax == 0 ? c.Index : Math.Max(c.Index, cMax);
                    return (lo, hi);
                }

            case RegExpNodeKind.Lookaround:
                {
                    var la = (LookaroundNode)node;
                    hasLookaround = true;
                    if (la.IsLookbehind) hasLookbehind = true;
                    var (cMin, cMax) = ComputeMetadata(la.Body, ref hasBackrefs, ref hasLookaround, ref hasLookbehind, ref hasLoneSurrogate, ref hasAstral, ref hasUnicodeIgnoreCase);
                    la.CaptureStart = cMin;
                    la.CaptureEnd = cMax;
                    node.MinLength = 0;
                    node.MaxLength = 0;
                    return (cMin, cMax);
                }

            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    var (cMin, cMax) = ComputeMetadata(q.Body, ref hasBackrefs, ref hasLookaround, ref hasLookbehind, ref hasLoneSurrogate, ref hasAstral, ref hasUnicodeIgnoreCase);
                    q.CaptureStart = cMin;
                    q.CaptureEnd = cMax;
                    long minL = (long)q.Min * q.Body.MinLength;
                    node.MinLength = (int)Math.Min(minL, int.MaxValue);
                    if (q.Max == int.MaxValue || q.Body.MaxLength == int.MaxValue)
                        node.MaxLength = q.Body.MaxLength == 0 ? 0 : int.MaxValue;
                    else
                        node.MaxLength = (int)Math.Min((long)q.Max * q.Body.MaxLength, int.MaxValue);
                    return (cMin, cMax);
                }

            case RegExpNodeKind.Sequence:
                {
                    var s = (SequenceNode)node;
                    long minL = 0;
                    long maxL = 0;
                    int lo = 0, hi = 0;
                    for (int i = 0; i < s.Items.Length; i++)
                    {
                        var (cMin, cMax) = ComputeMetadata(s.Items[i], ref hasBackrefs, ref hasLookaround, ref hasLookbehind, ref hasLoneSurrogate, ref hasAstral, ref hasUnicodeIgnoreCase);
                        MergeCapRange(ref lo, ref hi, cMin, cMax);
                        minL += s.Items[i].MinLength;
                        if (maxL == int.MaxValue || s.Items[i].MaxLength == int.MaxValue) maxL = int.MaxValue;
                        else maxL += s.Items[i].MaxLength;
                    }
                    node.MinLength = (int)Math.Min(minL, int.MaxValue);
                    node.MaxLength = (int)Math.Min(maxL, int.MaxValue);
                    return (lo, hi);
                }

            case RegExpNodeKind.Alternative:
                {
                    var alt = (AlternativeNode)node;
                    int minL = int.MaxValue;
                    int maxL = 0;
                    int lo = 0, hi = 0;
                    for (int i = 0; i < alt.Branches.Length; i++)
                    {
                        var (cMin, cMax) = ComputeMetadata(alt.Branches[i], ref hasBackrefs, ref hasLookaround, ref hasLookbehind, ref hasLoneSurrogate, ref hasAstral, ref hasUnicodeIgnoreCase);
                        MergeCapRange(ref lo, ref hi, cMin, cMax);
                        if (alt.Branches[i].MinLength < minL) minL = alt.Branches[i].MinLength;
                        if (alt.Branches[i].MaxLength > maxL) maxL = alt.Branches[i].MaxLength;
                    }
                    node.MinLength = minL == int.MaxValue ? 0 : minL;
                    node.MaxLength = maxL;
                    return (lo, hi);
                }

            default:
                return (0, 0);
        }
    }

    private static void MergeCapRange(ref int lo, ref int hi, int cMin, int cMax)
    {
        if (cMin == 0) return;
        lo = lo == 0 ? cMin : Math.Min(lo, cMin);
        hi = hi == 0 ? cMax : Math.Max(hi, cMax);
    }

    private static RegExpNode SimplifyZeroWidthLoops(RegExpNode node, out bool maxLenZero, ref bool changed)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
            case RegExpNodeKind.Assertion:
                maxLenZero = true;
                return node;

            case RegExpNodeKind.Atom:
                maxLenZero = ((AtomNode)node).Text.Length == 0;
                return node;

            case RegExpNodeKind.CharClass:
                maxLenZero = ((CharClassNode)node).IsEmpty;
                return node;

            case RegExpNodeKind.BackReference:
                maxLenZero = false;
                return node;

            case RegExpNodeKind.Capture:
                {
                    var cap = (CaptureNode)node;
                    cap.Body = SimplifyZeroWidthLoops(cap.Body, out maxLenZero, ref changed);
                    return cap;
                }

            case RegExpNodeKind.Lookaround:
                {
                    var la = (LookaroundNode)node;
                    la.Body = SimplifyZeroWidthLoops(la.Body, out _, ref changed);
                    maxLenZero = true;
                    return la;
                }

            case RegExpNodeKind.Sequence:
                {
                    var seq = (SequenceNode)node;
                    bool allZero = true;
                    for (int i = 0; i < seq.Items.Length; i++)
                    {
                        seq.Items[i] = SimplifyZeroWidthLoops(seq.Items[i], out bool itemZero, ref changed);
                        if (!itemZero) allZero = false;
                    }
                    maxLenZero = allZero;
                    return seq;
                }

            case RegExpNodeKind.Alternative:
                {
                    var alt = (AlternativeNode)node;
                    bool allZero = true;
                    for (int i = 0; i < alt.Branches.Length; i++)
                    {
                        alt.Branches[i] = SimplifyZeroWidthLoops(alt.Branches[i], out bool bZero, ref changed);
                        if (!bZero) allZero = false;
                    }
                    maxLenZero = allZero;
                    return alt;
                }

            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    q.Body = SimplifyZeroWidthLoops(q.Body, out bool bodyZero, ref changed);
                    if (bodyZero)
                    {
                        // Body can never advance position (`MaxLength == 0`).
                        // Per ECMA-262 RepeatMatcher:
                        // - If min == 0, every iteration >= 1 fails the empty-match check -> always matches 0 times (Empty)!
                        // - If min >= 1, every mandatory iteration starts at identical (pos, reset captures), and every optional
                        //   iteration fails the empty-match check -> collapses identically to running Body once!
                        changed = true;
                        maxLenZero = true;
                        return q.Min == 0 ? EmptyNode.Instance : q.Body;
                    }
                    maxLenZero = false;
                    return q;
                }

            default:
                maxLenZero = false;
                return node;
        }
    }

    // ---- Pass 3: Auto-Atomicity (Possessive Promotion) ----

    private static void ApplyAutoAtomicity(RegExpNode node, CodePointRange[]? followSet, bool followAllowsEndOfInput, bool atEndOfMatch)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Capture:
                ApplyAutoAtomicity(((CaptureNode)node).Body, followSet, followAllowsEndOfInput, atEndOfMatch);
                break;

            case RegExpNodeKind.Lookaround:
                {
                    // Inside a lookaround, the lookaround finishes on first match of its body!
                    // (For lookahead only; leave lookbehind conservative)
                    var la = (LookaroundNode)node;
                    if (!la.IsLookbehind)
                    {
                        ApplyAutoAtomicity(la.Body, null, followAllowsEndOfInput: true, atEndOfMatch: true);
                    }
                    break;
                }

            case RegExpNodeKind.Alternative:
                {
                    var alt = (AlternativeNode)node;
                    for (int i = 0; i < alt.Branches.Length; i++)
                    {
                        ApplyAutoAtomicity(alt.Branches[i], followSet, followAllowsEndOfInput, atEndOfMatch);
                    }
                    break;
                }

            case RegExpNodeKind.Sequence:
                {
                    var seq = (SequenceNode)node;
                    for (int i = 0; i < seq.Items.Length; i++)
                    {
                        bool isLast = i == seq.Items.Length - 1;
                        if (isLast)
                        {
                            ApplyAutoAtomicity(seq.Items[i], followSet, followAllowsEndOfInput, atEndOfMatch);
                        }
                        else
                        {
                            // Compute follow-set of suffix seq.Items[(i+1)..]
                            bool suffixKnown = TryComputeSequenceFirstSet(seq.Items, i + 1, out var suffixSet, out bool suffixCanMatchEmpty, out bool suffixRequiresEoi);
                            if (suffixKnown)
                            {
                                if (suffixCanMatchEmpty)
                                {
                                    // Must union with outer followSet (if outer followSet is known, otherwise unknown!)
                                    if (followSet is not null)
                                    {
                                        var combined = CodePointRangeOps.Union(suffixSet, followSet);
                                        ApplyAutoAtomicity(seq.Items[i], combined, followAllowsEndOfInput, atEndOfMatch: false);
                                    }
                                    else if (atEndOfMatch)
                                    {
                                        // At end of match AND suffix can match empty (e.g. `\d+(?:-\d+)?$`) -> NOT possessive unless disjoint from suffixSet!
                                        // Wait: if body is disjoint from suffixSet AND outer is end-of-match, taking max body STILL can't hurt matching empty suffix!
                                        ApplyAutoAtomicity(seq.Items[i], suffixSet, followAllowsEndOfInput: true, atEndOfMatch: false);
                                    }
                                    else
                                    {
                                        ApplyAutoAtomicity(seq.Items[i], null, false, false);
                                    }
                                }
                                else
                                {
                                    ApplyAutoAtomicity(seq.Items[i], suffixSet, suffixRequiresEoi, atEndOfMatch: false);
                                }
                            }
                            else
                            {
                                ApplyAutoAtomicity(seq.Items[i], null, false, false);
                            }
                        }
                    }
                    break;
                }

            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    if (q.QuantifierType == QuantifierType.Greedy && q.CaptureStart == 0 && TryGetSingleCharRanges(q.Body, out var bodySet, out _))
                    {
                        if (atEndOfMatch)
                        {
                            // Greedy single-char quantifier at the very tail of the match: never needs to backtrack!
                            q.QuantifierType = QuantifierType.Possessive;
                        }
                        else if (followSet is not null && CodePointRangeOps.AreDisjoint(bodySet, followSet))
                        {
                            // Next token's first char is strictly disjoint from bodySet -> NEVER needs to backtrack!
                            q.QuantifierType = QuantifierType.Possessive;
                        }
                    }
                    // Recurse into body conservatively
                    ApplyAutoAtomicity(q.Body, null, false, false);
                    break;
                }
        }
    }

    /// <summary>
    /// Computes the set of possible first code points that can start seq[startIdx..].
    /// Returns false if conservative/unknown (e.g. backreference, lookbehind, word boundary \b).
    /// </summary>
    private static bool TryComputeSequenceFirstSet(RegExpNode[] items, int startIdx, out CodePointRange[] firstSet, out bool canMatchEmpty, out bool requiresEoi)
    {
        firstSet = [];
        canMatchEmpty = true;
        requiresEoi = false;
        var acc = new List<CodePointRange>(4);

        for (int i = startIdx; i < items.Length && canMatchEmpty; i++)
        {
            if (!TryComputeNodeFirstSet(items[i], out var nodeSet, out bool nodeCanEmpty, out bool nodeReqEoi))
                return false;

            if (nodeReqEoi)
            {
                // $ non-multiline: requires end of input -> no characters can follow!
                requiresEoi = true;
                canMatchEmpty = false;
                break;
            }

            acc.AddRange(nodeSet);
            if (!nodeCanEmpty)
            {
                canMatchEmpty = false;
            }
        }

        firstSet = CodePointRangeOps.Normalize(acc);
        return true;
    }

    private static bool TryComputeNodeFirstSet(RegExpNode node, out CodePointRange[] firstSet, out bool canMatchEmpty, out bool requiresEoi)
    {
        firstSet = [];
        canMatchEmpty = false;
        requiresEoi = false;

        switch (node.Kind)
        {
            case RegExpNodeKind.Empty:
                canMatchEmpty = true;
                return true;

            case RegExpNodeKind.Assertion:
                {
                    var a = (AssertionNode)node;
                    if (a.AssertionKind == AssertionKind.EndOfInput)
                    {
                        requiresEoi = true;
                        return true;
                    }
                    if (a.AssertionKind == AssertionKind.EndOfLine)
                    {
                        firstSet = UnicodeData.LineTerminators;
                        // Can also match EOI, which is disjoint from any char!
                        return true;
                    }
                    // \b, \B, ^ depend on preceding char -> cannot safely promote preceding quantifier to possessive!
                    return false;
                }

            case RegExpNodeKind.Atom:
                {
                    var atom = (AtomNode)node;
                    if (atom.Text.Length == 0) { canMatchEmpty = true; return true; }
                    if (atom.HasLoneSurrogate) return false;
                    int cp = atom.UnicodeMode && atom.Text.Length >= 2 && char.IsSurrogatePair(atom.Text[0], atom.Text[1])
                        ? char.ConvertToUtf32(atom.Text[0], atom.Text[1])
                        : atom.Text[0];
                    CodePointRange[] r = [new CodePointRange(cp, cp)];
                    if (atom.IgnoreCase) r = UnicodeData.ExpandCaseFold(r, atom.UnicodeMode);
                    firstSet = r;
                    return true;
                }

            case RegExpNodeKind.CharClass:
                {
                    var cc = (CharClassNode)node;
                    firstSet = cc.Ranges;
                    return true;
                }

            case RegExpNodeKind.Capture:
                return TryComputeNodeFirstSet(((CaptureNode)node).Body, out firstSet, out canMatchEmpty, out requiresEoi);

            case RegExpNodeKind.Quantifier:
                {
                    var q = (QuantifierNode)node;
                    if (!TryComputeNodeFirstSet(q.Body, out firstSet, out bool bodyEmpty, out requiresEoi))
                        return false;
                    canMatchEmpty = q.Min == 0 || bodyEmpty;
                    if (q.Min == 0) requiresEoi = false;
                    return true;
                }

            case RegExpNodeKind.Sequence:
                return TryComputeSequenceFirstSet(((SequenceNode)node).Items, 0, out firstSet, out canMatchEmpty, out requiresEoi);

            case RegExpNodeKind.Alternative:
                {
                    var alt = (AlternativeNode)node;
                    var acc = new List<CodePointRange>(alt.Branches.Length);
                    bool anyEmpty = false;
                    bool allReqEoi = true;
                    for (int i = 0; i < alt.Branches.Length; i++)
                    {
                        if (!TryComputeNodeFirstSet(alt.Branches[i], out var bSet, out bool bEmpty, out bool bEoi))
                            return false;
                        acc.AddRange(bSet);
                        if (bEmpty) anyEmpty = true;
                        if (!bEoi) allReqEoi = false;
                    }
                    firstSet = CodePointRangeOps.Normalize(acc);
                    canMatchEmpty = anyEmpty;
                    requiresEoi = allReqEoi;
                    return true;
                }

            default:
                return false;
        }
    }

    // ---- Anchor Detection ----

    private static bool IsAlwaysStartAnchored(RegExpNode node, bool multiline)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Assertion:
                {
                    var kind = ((AssertionNode)node).AssertionKind;
                    return multiline ? kind == AssertionKind.StartOfLine : kind == AssertionKind.StartOfInput;
                }
            case RegExpNodeKind.Sequence:
                {
                    var items = ((SequenceNode)node).Items;
                    return items.Length > 0 && IsAlwaysStartAnchored(items[0], multiline);
                }
            case RegExpNodeKind.Alternative:
                {
                    var branches = ((AlternativeNode)node).Branches;
                    if (branches.Length == 0) return false;
                    for (int i = 0; i < branches.Length; i++)
                        if (!IsAlwaysStartAnchored(branches[i], multiline)) return false;
                    return true;
                }
            case RegExpNodeKind.Capture:
                return IsAlwaysStartAnchored(((CaptureNode)node).Body, multiline);
            default:
                return false;
        }
    }

    private static bool IsAlwaysEndAnchored(RegExpNode node)
    {
        switch (node.Kind)
        {
            case RegExpNodeKind.Assertion:
                return ((AssertionNode)node).AssertionKind == AssertionKind.EndOfInput;
            case RegExpNodeKind.Sequence:
                {
                    var items = ((SequenceNode)node).Items;
                    return items.Length > 0 && IsAlwaysEndAnchored(items[^1]);
                }
            case RegExpNodeKind.Alternative:
                {
                    var branches = ((AlternativeNode)node).Branches;
                    if (branches.Length == 0) return false;
                    for (int i = 0; i < branches.Length; i++)
                        if (!IsAlwaysEndAnchored(branches[i])) return false;
                    return true;
                }
            case RegExpNodeKind.Capture:
                return IsAlwaysEndAnchored(((CaptureNode)node).Body);
            default:
                return false;
        }
    }
}
