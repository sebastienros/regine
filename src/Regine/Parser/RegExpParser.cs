using System.Runtime.CompilerServices;
using System.Text;
using Regine.Ast;
using Regine.Unicode;

namespace Regine.Parser;

/// <summary>
/// Full ECMAScript (ES2025 + Annex B) / V8-compatible regular expression parser.
/// Stack-allocated ref struct parser with zero-overhead scanning over ReadOnlySpan&lt;char&gt;.
/// </summary>
public ref struct RegExpParser
{
    private readonly ReadOnlySpan<char> _pattern;
    private readonly RegExpFlags _rootFlags;
    private RegExpFlags _flags;
    private int _pos;

    private int _captureCount;
    private int _totalCapturesCache; // -1 if not yet scanned
    private int _hasNamedCapturesCache; // -1 unknown, 0 false, 1 true

    private Dictionary<string, List<int>>? _namedCaptures;
    private List<string>? _namedCaptureOrder;
    private List<string?>? _captureNamesByIndex;
    private List<BackReferenceNode>? _unresolvedNamedBackRefs;
    private HashSet<string>? _activeScopeNames;
    private int _nestingDepth;
    private const int MaxNestingDepth = 512;

    private bool IsUnicode => (_flags & RegExpFlags.Unicode) != 0;
    private bool IsUnicodeSets => (_flags & RegExpFlags.UnicodeSets) != 0;
    private bool IsUnicodeMode => (_flags & (RegExpFlags.Unicode | RegExpFlags.UnicodeSets)) != 0;
    private bool IsIgnoreCase => (_flags & RegExpFlags.IgnoreCase) != 0;
    private bool IsMultiline => (_flags & RegExpFlags.Multiline) != 0;
    private bool IsDotAll => (_flags & RegExpFlags.DotAll) != 0;

    private RegExpParser(ReadOnlySpan<char> pattern, RegExpFlags flags)
    {
        _pattern = pattern;
        _rootFlags = flags;
        _flags = flags;
        _pos = 0;
        _captureCount = 0;
        _totalCapturesCache = -1;
        _hasNamedCapturesCache = -1;
        _namedCaptures = null;
        _namedCaptureOrder = null;
        _captureNamesByIndex = null;
        _unresolvedNamedBackRefs = null;
        _activeScopeNames = null;
        _nestingDepth = 0;
    }

    public static ParsedRegExp Parse(ReadOnlySpan<char> pattern, RegExpFlags flags)
    {
        var parser = new RegExpParser(pattern, flags);
        return parser.ParsePattern();
    }

    private ParsedRegExp ParsePattern()
    {
        RegExpNode root = ParseDisjunction(isRoot: true);
        if (_pos != _pattern.Length)
        {
            throw new RegExpSyntaxException($"Unexpected character '{_pattern[_pos]}'.", _pos);
        }

        // Resolve named backreferences (forward references & ES2025 duplicate named groups)
        if (_unresolvedNamedBackRefs is not null)
        {
            for (int i = 0; i < _unresolvedNamedBackRefs.Count; i++)
            {
                var br = _unresolvedNamedBackRefs[i];
                if (_namedCaptures is null || !_namedCaptures.TryGetValue(br.Name!, out var indices))
                {
                    throw new RegExpSyntaxException($"Invalid named capture referenced: '\\k<{br.Name}>'.");
                }
                br.CaptureIndices = indices.ToArray();
            }
        }

        Dictionary<string, int[]>? namedMap = null;
        if (_namedCaptures is not null)
        {
            namedMap = new Dictionary<string, int[]>(_namedCaptures.Count, StringComparer.Ordinal);
            foreach (var kvp in _namedCaptures)
            {
                namedMap[kvp.Key] = kvp.Value.ToArray();
            }
        }

        string?[]? namesByIndex = null;
        if (_captureNamesByIndex is not null)
        {
            namesByIndex = _captureNamesByIndex.ToArray();
        }

        return new ParsedRegExp
        {
            Root = root,
            Flags = _rootFlags,
            CaptureCount = _captureCount,
            NamedCaptures = namedMap,
            CaptureGroupNames = _namedCaptureOrder?.ToArray(),
            CaptureNamesByIndex = namesByIndex,
        };
    }

    private RegExpNode ParseDisjunction(bool isRoot)
    {
        if (++_nestingDepth > MaxNestingDepth || !Polyfill.TryEnsureSufficientExecutionStack())
            throw new RegExpSyntaxException("Maximum regular expression nesting depth exceeded.", _pos);
        try
        {
            // Copy parentActive before parsing branch 1 so branch 1 mutations cannot pollute sibling branches!
            HashSet<string>? parentActive = _activeScopeNames is not null
                ? new HashSet<string>(_activeScopeNames, StringComparer.Ordinal)
                : null;
            HashSet<string>? unionAfterDisjunction = null;

            RegExpNode first = ParseAlternative(isRoot);

            if (_pos >= _pattern.Length || _pattern[_pos] != '|')
            {
                return first;
            }

            if (_activeScopeNames is not null)
            {
                unionAfterDisjunction = new HashSet<string>(_activeScopeNames, StringComparer.Ordinal);
            }
            else if (parentActive is not null)
            {
                unionAfterDisjunction = new HashSet<string>(parentActive, StringComparer.Ordinal);
            }

            var branches = new List<RegExpNode>(4) { first };

            while (_pos < _pattern.Length && _pattern[_pos] == '|')
            {
                _pos++; // consume '|'
                _activeScopeNames = parentActive is not null
                    ? new HashSet<string>(parentActive, StringComparer.Ordinal)
                    : null;

                branches.Add(ParseAlternative(isRoot));

                if (_activeScopeNames is not null)
                {
                    unionAfterDisjunction ??= new HashSet<string>(StringComparer.Ordinal);
                    unionAfterDisjunction.UnionWith(_activeScopeNames);
                }
            }

            _activeScopeNames = unionAfterDisjunction;
            return new AlternativeNode(branches.ToArray());
        }
        finally
        {
            _nestingDepth--;
        }
    }

    private RegExpNode ParseAlternative(bool isRoot)
    {
        List<RegExpNode>? items = null;
        RegExpNode? single = null;
        StringBuilder? pendingChars = null;
        bool pendingIgnoreCase = false;

        while (_pos < _pattern.Length)
        {
            char c = _pattern[_pos];
            if (c == '|') break;
            if (c == ')')
            {
                if (isRoot) throw new RegExpSyntaxException("Unmatched ')'.", _pos);
                break;
            }

            // Fast path: plain literal character (not a syntax char)
            if (!IsSyntaxChar(c))
            {
                int cpStart = _pos;
                int cp = ReadPatternCodePoint();
                // Check if followed by a quantifier
                if (_pos < _pattern.Length && IsQuantifierStart(_pattern[_pos]))
                {
                    if (TryPeekQuantifier())
                    {
                        FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                        var atom = CreateAtomFromCodePoint(cp);
                        var quantified = ParseQuantifier(atom);
                        AppendItem(ref single, ref items, quantified);
                        continue;
                    }
                }

                // In Unicode mode (/u, /v), lone surrogates must never coalesce into pendingChars
                // where adjacent lone lead + lone trail surrogates (e.g. `\uD83D` + raw `\uDC38`) would fuse into a surrogate pair!
                if (IsUnicodeMode && (uint)(cp - 0xD800) <= 0x7FF)
                {
                    FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                    AppendItem(ref single, ref items, CreateAtomFromCodePoint(cp));
                    continue;
                }

                // Append directly to pending literal buffer
                if (pendingChars is not null && pendingIgnoreCase != IsIgnoreCase)
                {
                    FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                }
                pendingChars ??= new StringBuilder(16);
                pendingIgnoreCase = IsIgnoreCase;
                AppendCodePoint(pendingChars, cp);
                continue;
            }

            // Syntax characters
            RegExpNode term;
            bool quantifiable = true;

            switch (c)
            {
                case '^':
                    _pos++;
                    term = new AssertionNode(IsMultiline ? AssertionKind.StartOfLine : AssertionKind.StartOfInput);
                    quantifiable = false;
                    break;

                case '$':
                    _pos++;
                    term = new AssertionNode(IsMultiline ? AssertionKind.EndOfLine : AssertionKind.EndOfInput);
                    quantifiable = false;
                    break;

                case '.':
                    _pos++;
                    term = CreateDotNode();
                    break;

                case '[':
                    term = IsUnicodeSets ? ParseUnicodeSetCharClass() : ParseStandardCharClass();
                    break;

                case '(':
                    term = ParseGroup(out bool isLookahead, out bool isLookbehind);
                    if (isLookbehind)
                    {
                        quantifiable = false;
                    }
                    else if (isLookahead)
                    {
                        // Annex B allows quantifying lookaheads in non-Unicode mode ONLY!
                        quantifiable = !IsUnicodeMode;
                    }
                    break;

                case '\\':
                    term = ParseEscapeTerm(out quantifiable, out int singleLiteralCp);
                    if (singleLiteralCp >= 0)
                    {
                        // Check if quantified; if not, coalesce directly into pendingChars!
                        if (_pos < _pattern.Length && IsQuantifierStart(_pattern[_pos]) && TryPeekQuantifier())
                        {
                            FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                            var atom = CreateAtomFromCodePoint(singleLiteralCp);
                            AppendItem(ref single, ref items, ParseQuantifier(atom));
                            continue;
                        }
                        if (IsUnicodeMode && (uint)(singleLiteralCp - 0xD800) <= 0x7FF)
                        {
                            FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                            AppendItem(ref single, ref items, CreateAtomFromCodePoint(singleLiteralCp));
                            continue;
                        }
                        if (pendingChars is not null && pendingIgnoreCase != IsIgnoreCase)
                        {
                            FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                        }
                        pendingChars ??= new StringBuilder(16);
                        pendingIgnoreCase = IsIgnoreCase;
                        AppendCodePoint(pendingChars, singleLiteralCp);
                        continue;
                    }
                    break;

                case '*':
                case '+':
                case '?':
                    throw new RegExpSyntaxException($"Nothing to repeat before '{c}'.", _pos);

                case '{':
                    if (TryParseBraceQuantifier(out _, out _))
                    {
                        throw new RegExpSyntaxException("Nothing to repeat before '{'.", _pos);
                    }
                    if (IsUnicodeMode)
                    {
                        throw new RegExpSyntaxException("Lone quantifier bracket '{' is invalid in Unicode mode.", _pos);
                    }
                    // Annex B: literal '{'
                    _pos++;
                    if (_pos < _pattern.Length && IsQuantifierStart(_pattern[_pos]) && TryPeekQuantifier())
                    {
                        FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                        AppendItem(ref single, ref items, ParseQuantifier(CreateAtomFromCodePoint('{')));
                        continue;
                    }
                    if (pendingChars is not null && pendingIgnoreCase != IsIgnoreCase)
                        FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                    pendingChars ??= new StringBuilder(16);
                    pendingIgnoreCase = IsIgnoreCase;
                    pendingChars.Append('{');
                    continue;

                case '}':
                case ']':
                    if (IsUnicodeMode)
                    {
                        throw new RegExpSyntaxException($"Lone syntax character '{c}' is invalid in Unicode mode.", _pos);
                    }
                    _pos++;
                    if (_pos < _pattern.Length && IsQuantifierStart(_pattern[_pos]) && TryPeekQuantifier())
                    {
                        FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                        AppendItem(ref single, ref items, ParseQuantifier(CreateAtomFromCodePoint(c)));
                        continue;
                    }
                    if (pendingChars is not null && pendingIgnoreCase != IsIgnoreCase)
                        FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);
                    pendingChars ??= new StringBuilder(16);
                    pendingIgnoreCase = IsIgnoreCase;
                    pendingChars.Append(c);
                    continue;

                default:
                    throw new RegExpSyntaxException($"Unexpected character '{c}'.", _pos);
            }

            FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);

            // Check for quantifier following this term
            if (_pos < _pattern.Length && IsQuantifierStart(_pattern[_pos]))
            {
                if (TryPeekQuantifier())
                {
                    if (!quantifiable)
                    {
                        throw new RegExpSyntaxException("Nothing to repeat (assertions cannot be quantified).", _pos);
                    }
                    term = ParseQuantifier(term);
                }
            }

            AppendItem(ref single, ref items, term);
        }

        FlushPendingChars(ref pendingChars, ref single, ref items, pendingIgnoreCase);

        if (items is not null) return new SequenceNode(items.ToArray());
        return single ?? EmptyNode.Instance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSyntaxChar(char c) => c switch
    {
        '^' or '$' or '\\' or '.' or '*' or '+' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '|' => true,
        _ => false
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsQuantifierStart(char c) => c is '*' or '+' or '?' or '{';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FlushPendingChars(ref StringBuilder? sb, ref RegExpNode? single, ref List<RegExpNode>? items, bool ignoreCase)
    {
        if (sb is null || sb.Length == 0) return;
        var atom = new AtomNode(sb.ToString(), ignoreCase, IsUnicodeMode);
        sb.Clear();
        AppendItem(ref single, ref items, atom);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendItem(ref RegExpNode? single, ref List<RegExpNode>? items, RegExpNode node)
    {
        if (node.Kind == RegExpNodeKind.Empty) return;
        if (items is not null)
        {
            items.Add(node);
        }
        else if (single is null)
        {
            single = node;
        }
        else
        {
            items = new List<RegExpNode>(4) { single, node };
            single = null;
        }
    }

    private AtomNode CreateAtomFromCodePoint(int cp)
    {
        if (cp <= 0xFFFF)
        {
            return new AtomNode(((char)cp).ToString(), IsIgnoreCase, IsUnicodeMode);
        }
        Span<char> pair = stackalloc char[2];
        int v = cp - 0x10000;
        pair[0] = (char)(0xD800 | (v >> 10));
        pair[1] = (char)(0xDC00 | (v & 0x3FF));
        return new AtomNode(pair.ToString(), IsIgnoreCase, IsUnicodeMode);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendCodePoint(StringBuilder sb, int cp)
    {
        if (cp <= 0xFFFF)
        {
            sb.Append((char)cp);
        }
        else
        {
            int v = cp - 0x10000;
            sb.Append((char)(0xD800 | (v >> 10)));
            sb.Append((char)(0xDC00 | (v & 0x3FF)));
        }
    }

    private CharClassNode CreateDotNode()
    {
        CodePointRange[] ranges = IsDotAll
            ? (IsUnicodeMode ? UnicodeData.AnyUnicode : UnicodeData.AnyBmp)
            : (IsUnicodeMode ? UnicodeData.DotUnicode : UnicodeData.DotBmp);
        return new CharClassNode(ranges, IsUnicodeMode);
    }

    // ---- Quantifiers ----

    private bool TryPeekQuantifier()
    {
        if (_pos >= _pattern.Length) return false;
        char c = _pattern[_pos];
        if (c is '*' or '+' or '?') return true;
        if (c != '{') return false;

        int saved = _pos;
        bool ok = TryParseBraceQuantifier(out _, out _);
        _pos = saved;
        return ok;
    }

    private bool TryParseBraceQuantifier(out int min, out int max)
    {
        min = 0;
        max = 0;
        int p = _pos;
        if (p >= _pattern.Length || _pattern[p] != '{') return false;
        p++;

        if (p >= _pattern.Length || !IsAsciiDigit(_pattern[p])) return false;

        long minVal = 0;
        while (p < _pattern.Length && IsAsciiDigit(_pattern[p]))
        {
            if (minVal < int.MaxValue) minVal = minVal * 10 + (_pattern[p] - '0');
            p++;
        }

        long maxVal;
        if (p < _pattern.Length && _pattern[p] == ',')
        {
            p++;
            if (p < _pattern.Length && _pattern[p] == '}')
            {
                maxVal = int.MaxValue;
            }
            else if (p < _pattern.Length && IsAsciiDigit(_pattern[p]))
            {
                maxVal = 0;
                while (p < _pattern.Length && IsAsciiDigit(_pattern[p]))
                {
                    if (maxVal < int.MaxValue) maxVal = maxVal * 10 + (_pattern[p] - '0');
                    p++;
                }
                if (p >= _pattern.Length || _pattern[p] != '}') return false;
            }
            else
            {
                return false;
            }
        }
        else if (p < _pattern.Length && _pattern[p] == '}')
        {
            maxVal = minVal;
        }
        else
        {
            return false;
        }

        // Consume '}'
        p++;
        _pos = p;
        min = (int)Math.Min(minVal, int.MaxValue - 1);
        max = maxVal >= int.MaxValue ? int.MaxValue : (int)maxVal;
        return true;
    }

    private RegExpNode ParseQuantifier(RegExpNode body)
    {
        int startPos = _pos;
        int min, max;
        char c = _pattern[_pos];
        if (c == '*') { _pos++; min = 0; max = int.MaxValue; }
        else if (c == '+') { _pos++; min = 1; max = int.MaxValue; }
        else if (c == '?') { _pos++; min = 0; max = 1; }
        else if (TryParseBraceQuantifier(out min, out max))
        {
            if (min > max)
            {
                throw new RegExpSyntaxException("Numbers out of order in {} quantifier.", startPos);
            }
        }
        else
        {
            return body;
        }

        QuantifierType qType = QuantifierType.Greedy;
        if (_pos < _pattern.Length && _pattern[_pos] == '?')
        {
            _pos++;
            qType = QuantifierType.NonGreedy;
        }

        // Check for illegal chained quantifier (e.g., a**, a+?, a{1}{2})
        if (_pos < _pattern.Length && IsQuantifierStart(_pattern[_pos]) && TryPeekQuantifier())
        {
            throw new RegExpSyntaxException("Nothing to repeat (chained quantifier).", _pos);
        }

        return new QuantifierNode(body, min, max, qType);
    }

    // ---- Groups, Lookarounds, Modifier Groups ----

    private RegExpNode ParseGroup(out bool isLookahead, out bool isLookbehind)
    {
        isLookahead = false;
        isLookbehind = false;
        int openPos = _pos;
        _pos++; // consume '('

        if (_pos < _pattern.Length && _pattern[_pos] == '?')
        {
            _pos++; // consume '?'
            if (_pos >= _pattern.Length)
                throw new RegExpSyntaxException("Invalid group.", openPos);

            char next = _pattern[_pos];
            if (next == ':')
            {
                // Non-capturing group (?:...)
                _pos++;
                RegExpNode body = ParseDisjunction(isRoot: false);
                ExpectChar(')');
                return body;
            }
            if (next == '=' || next == '!')
            {
                // Positive/negative lookahead (?=...) / (?!...)
                _pos++;
                isLookahead = true;
                int capStart = _captureCount + 1;
                RegExpNode body = ParseDisjunction(isRoot: false);
                ExpectChar(')');
                var la = new LookaroundNode(body, isPositive: next == '=', isLookbehind: false);
                if (_captureCount >= capStart)
                {
                    la.CaptureStart = capStart;
                    la.CaptureEnd = _captureCount;
                }
                return la;
            }
            if (next == '<')
            {
                _pos++;
                if (_pos >= _pattern.Length)
                    throw new RegExpSyntaxException("Invalid group.", openPos);

                char afterLt = _pattern[_pos];
                if (afterLt == '=' || afterLt == '!')
                {
                    // Positive/negative lookbehind (?<=...) / (?<!...)
                    _pos++;
                    isLookbehind = true;
                    int capStart = _captureCount + 1;
                    RegExpNode body = ParseDisjunction(isRoot: false);
                    ExpectChar(')');
                    var lb = new LookaroundNode(body, isPositive: afterLt == '=', isLookbehind: true);
                    if (_captureCount >= capStart)
                    {
                        lb.CaptureStart = capStart;
                        lb.CaptureEnd = _captureCount;
                    }
                    return lb;
                }

                // Named capturing group (?<name>...)
                string name = ParseGroupName();
                ExpectChar('>');
                return ParseCaptureGroupBody(name);
            }

            // ES2025 Pattern Modifiers: (?ims-ims:...)
            if (next is 'i' or 'm' or 's' or '-')
            {
                return ParseModifierGroup(openPos);
            }

            throw new RegExpSyntaxException($"Invalid group syntax '(?{next}'.", openPos);
        }

        // Standard unnamed capturing group (...)
        return ParseCaptureGroupBody(name: null);
    }

    private RegExpNode ParseModifierGroup(int openPos)
    {
        RegExpFlags addFlags = RegExpFlags.None;
        RegExpFlags removeFlags = RegExpFlags.None;

        while (_pos < _pattern.Length && _pattern[_pos] is 'i' or 'm' or 's')
        {
            RegExpFlags bit = ModifierCharToFlag(_pattern[_pos++]);
            if ((addFlags & bit) != 0)
                throw new RegExpSyntaxException("Duplicate flag in modifier group.", _pos - 1);
            addFlags |= bit;
        }

        if (_pos < _pattern.Length && _pattern[_pos] == '-')
        {
            _pos++; // consume '-'
            while (_pos < _pattern.Length && _pattern[_pos] is 'i' or 'm' or 's')
            {
                RegExpFlags bit = ModifierCharToFlag(_pattern[_pos++]);
                if ((removeFlags & bit) != 0)
                    throw new RegExpSyntaxException("Duplicate flag in modifier group.", _pos - 1);
                if ((addFlags & bit) != 0)
                    throw new RegExpSyntaxException("Flag cannot be both enabled and disabled in modifier group.", _pos - 1);
                removeFlags |= bit;
            }
        }

        if ((addFlags | removeFlags) == RegExpFlags.None)
            throw new RegExpSyntaxException("Empty modifier group.", openPos);

        if (_pos >= _pattern.Length || _pattern[_pos] != ':')
            throw new RegExpSyntaxException("Expected ':' in modifier group.", _pos);
        _pos++; // consume ':'

        RegExpFlags savedFlags = _flags;
        _flags = (_flags | addFlags) & ~removeFlags;
        RegExpNode body = ParseDisjunction(isRoot: false);
        _flags = savedFlags;
        ExpectChar(')');
        return body;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static RegExpFlags ModifierCharToFlag(char c) => c switch
    {
        'i' => RegExpFlags.IgnoreCase,
        'm' => RegExpFlags.Multiline,
        's' => RegExpFlags.DotAll,
        _ => RegExpFlags.None
    };

    private RegExpNode ParseCaptureGroupBody(string? name)
    {
        int index = ++_captureCount;
        if (name is not null)
        {
            // ES2025 Duplicate Named Capturing Groups check within same alternative scope
            _activeScopeNames ??= new HashSet<string>(StringComparer.Ordinal);
            if (!_activeScopeNames.Add(name))
            {
                throw new RegExpSyntaxException($"Duplicate capture group name '{name}' in the same alternative.", _pos);
            }

            _namedCaptures ??= new Dictionary<string, List<int>>(StringComparer.Ordinal);
            if (!_namedCaptures.TryGetValue(name, out var list))
            {
                list = new List<int>(1);
                _namedCaptures[name] = list;
                _namedCaptureOrder ??= new List<string>(4);
                _namedCaptureOrder.Add(name);
            }
            list.Add(index);

            _captureNamesByIndex ??= new List<string?>(8) { null };
            while (_captureNamesByIndex.Count <= index) _captureNamesByIndex.Add(null);
            _captureNamesByIndex[index] = name;
        }
        else if (_captureNamesByIndex is not null)
        {
            while (_captureNamesByIndex.Count <= index) _captureNamesByIndex.Add(null);
        }

        RegExpNode body = ParseDisjunction(isRoot: false);
        ExpectChar(')');
        return new CaptureNode(body, index, name);
    }

    private string ParseGroupName()
    {
        var sb = new StringBuilder(16);
        bool first = true;
        while (_pos < _pattern.Length && _pattern[_pos] != '>')
        {
            int cp;
            if (_pattern[_pos] == '\\')
            {
                _pos++;
                if (_pos >= _pattern.Length || _pattern[_pos] != 'u')
                    throw new RegExpSyntaxException("Invalid escape in capture group name.", _pos);
                _pos++;
                cp = ParseUnicodeEscapeInGroupName();
            }
            else
            {
                cp = ReadScalarCodePoint();
            }

            if (first)
            {
                if (!UnicodeData.IsIdentifierStart(cp))
                    throw new RegExpSyntaxException("Invalid start character in capture group name.", _pos);
                first = false;
            }
            else
            {
                if (!UnicodeData.IsIdentifierPart(cp))
                    throw new RegExpSyntaxException("Invalid character in capture group name.", _pos);
            }
            AppendCodePoint(sb, cp);
        }

        if (sb.Length == 0)
            throw new RegExpSyntaxException("Empty capture group name.", _pos);

        return sb.ToString();
    }

    private int ParseUnicodeEscapeInGroupName()
    {
        if (_pos < _pattern.Length && _pattern[_pos] == '{')
        {
            return ParseBracedCodePointEscape();
        }
        if (!TryParseHexDigits(4, out int hi))
            throw new RegExpSyntaxException("Invalid \\u escape in capture group name.", _pos);
        // Combine UTF-16 surrogate pair in group name
        if (hi is >= 0xD800 and <= 0xDBFF && _pos + 5 < _pattern.Length && _pattern[_pos] == '\\' && _pattern[_pos + 1] == 'u')
        {
            int saved = _pos;
            _pos += 2;
            if (TryParseHexDigits(4, out int lo) && lo is >= 0xDC00 and <= 0xDFFF)
            {
                return 0x10000 + ((hi - 0xD800) << 10) + (lo - 0xDC00);
            }
            _pos = saved;
        }
        return hi;
    }

    // ---- Escapes outside character classes ----

    private RegExpNode ParseEscapeTerm(out bool quantifiable, out int singleLiteralCp)
    {
        quantifiable = true;
        singleLiteralCp = -1;
        int escPos = _pos;
        _pos++; // consume '\'
        if (_pos >= _pattern.Length)
            throw new RegExpSyntaxException("\\ at end of pattern.", escPos);

        char c = _pattern[_pos];
        switch (c)
        {
            case 'b':
                _pos++;
                quantifiable = false;
                return new AssertionNode(AssertionKind.WordBoundary, IsUnicodeMode && IsIgnoreCase);

            case 'B':
                _pos++;
                quantifiable = false;
                return new AssertionNode(AssertionKind.NonWordBoundary, IsUnicodeMode && IsIgnoreCase);

            case 'd':
                _pos++;
                return new CharClassNode(UnicodeData.Digits, IsUnicodeMode);

            case 'D':
                _pos++;
                return new CharClassNode(IsUnicodeMode ? UnicodeData.NonDigitsUnicode : UnicodeData.NonDigitsBmp, IsUnicodeMode);

            case 'w':
                _pos++;
                return new CharClassNode(IsUnicodeMode && IsIgnoreCase ? UnicodeData.UnicodeIgnoreCaseWord : UnicodeData.AsciiWord, IsUnicodeMode);

            case 'W':
                _pos++;
                return CreateNegatedBuiltinClass(IsUnicodeMode && IsIgnoreCase ? UnicodeData.UnicodeIgnoreCaseWord : UnicodeData.AsciiWord);

            case 's':
                _pos++;
                return new CharClassNode(UnicodeData.WhiteSpace, IsUnicodeMode);

            case 'S':
                _pos++;
                return CreateNegatedBuiltinClass(UnicodeData.WhiteSpace);

            case 'p':
            case 'P':
                if (IsUnicodeMode)
                {
                    bool negated = c == 'P';
                    _pos++;
                    return ParseUnicodePropertyTerm(negated);
                }
                // Annex B: identity escape 'p' or 'P'
                _pos++;
                singleLiteralCp = c;
                return EmptyNode.Instance;

            case 'k':
                _pos++;
                if (IsUnicodeMode || HasAnyNamedCaptures())
                {
                    if (_pos >= _pattern.Length || _pattern[_pos] != '<')
                        throw new RegExpSyntaxException("Invalid named backreference '\\k'.", escPos);
                    _pos++; // consume '<'
                    string name = ParseGroupName();
                    ExpectChar('>');
                    var br = new BackReferenceNode([], name, IsIgnoreCase, IsUnicodeMode);
                    _unresolvedNamedBackRefs ??= new List<BackReferenceNode>(2);
                    _unresolvedNamedBackRefs.Add(br);
                    return br;
                }
                // Annex B with no named captures: identity escape 'k'
                singleLiteralCp = 'k';
                return EmptyNode.Instance;

            case '0':
                _pos++;
                if (_pos < _pattern.Length && IsAsciiDigit(_pattern[_pos]))
                {
                    if (IsUnicodeMode)
                        throw new RegExpSyntaxException("Invalid decimal escape '\\0' followed by digit in Unicode mode.", escPos);
                    // Legacy octal escape starting with 0
                    singleLiteralCp = ParseLegacyOctal(0);
                    return EmptyNode.Instance;
                }
                singleLiteralCp = 0;
                return EmptyNode.Instance;

            case '1':
            case '2':
            case '3':
            case '4':
            case '5':
            case '6':
            case '7':
            case '8':
            case '9':
                {
                    int numStart = _pos;
                    int val = ParseDecimalInteger();
                    if (val <= _captureCount || val <= GetTotalCaptures())
                    {
                        return new BackReferenceNode([val], null, IsIgnoreCase, IsUnicodeMode);
                    }
                    if (IsUnicodeMode)
                    {
                        throw new RegExpSyntaxException($"Invalid backreference '\\{val}'.", escPos);
                    }
                    // Annex B: rewind and parse as legacy octal escape (or identity escape for \8, \9)
                    _pos = numStart;
                    if (_pattern[_pos] is '8' or '9')
                    {
                        singleLiteralCp = _pattern[_pos++];
                        return EmptyNode.Instance;
                    }
                    int firstDigit = _pattern[_pos++] - '0';
                    singleLiteralCp = ParseLegacyOctal(firstDigit);
                    return EmptyNode.Instance;
                }

            case 'f': _pos++; singleLiteralCp = '\f'; return EmptyNode.Instance;
            case 'n': _pos++; singleLiteralCp = '\n'; return EmptyNode.Instance;
            case 'r': _pos++; singleLiteralCp = '\r'; return EmptyNode.Instance;
            case 't': _pos++; singleLiteralCp = '\t'; return EmptyNode.Instance;
            case 'v': _pos++; singleLiteralCp = '\v'; return EmptyNode.Instance;

            case 'c':
                _pos++;
                if (_pos < _pattern.Length && IsAsciiLetter(_pattern[_pos]))
                {
                    singleLiteralCp = _pattern[_pos++] % 32;
                    return EmptyNode.Instance;
                }
                if (IsUnicodeMode)
                    throw new RegExpSyntaxException("Invalid control escape '\\c'.", escPos);
                // Annex B outside char class: \c with invalid char matches literal '\' followed by 'c'!
                _pos = escPos + 1; // back up to 'c' so 'c' is parsed next, return literal '\' now!
                singleLiteralCp = '\\';
                return EmptyNode.Instance;

            case 'x':
                _pos++;
                if (TryParseHexDigits(2, out int hex2))
                {
                    singleLiteralCp = hex2;
                    return EmptyNode.Instance;
                }
                if (IsUnicodeMode)
                    throw new RegExpSyntaxException("Invalid hexadecimal escape '\\x'.", escPos);
                singleLiteralCp = 'x';
                return EmptyNode.Instance;

            case 'u':
                _pos++;
                if (IsUnicodeMode && _pos < _pattern.Length && _pattern[_pos] == '{')
                {
                    singleLiteralCp = ParseBracedCodePointEscape();
                    return EmptyNode.Instance;
                }
                if (TryParseHexDigits(4, out int u4))
                {
                    // In u/v mode, combine surrogate pair \uD800..\uDBFF followed by \uDC00..\uDFFF
                    if (IsUnicodeMode && u4 is >= 0xD800 and <= 0xDBFF && _pos + 5 < _pattern.Length && _pattern[_pos] == '\\' && _pattern[_pos + 1] == 'u')
                    {
                        int saved = _pos;
                        _pos += 2;
                        if (TryParseHexDigits(4, out int lo) && lo is >= 0xDC00 and <= 0xDFFF)
                        {
                            singleLiteralCp = 0x10000 + ((u4 - 0xD800) << 10) + (lo - 0xDC00);
                            return EmptyNode.Instance;
                        }
                        _pos = saved;
                    }
                    singleLiteralCp = u4;
                    return EmptyNode.Instance;
                }
                if (IsUnicodeMode)
                    throw new RegExpSyntaxException("Invalid Unicode escape '\\u'.", escPos);
                singleLiteralCp = 'u';
                return EmptyNode.Instance;

            default:
                if (IsUnicodeMode)
                {
                    if (!IsSyntaxChar(c) && c != '/')
                        throw new RegExpSyntaxException($"Invalid escape '\\{c}' in Unicode mode.", escPos);
                }
                singleLiteralCp = ReadPatternCodePoint();
                return EmptyNode.Instance;
        }
    }

    private CharClassNode CreateNegatedBuiltinClass(CodePointRange[] positive)
    {
        int maxCp = IsUnicodeMode ? CodePointRangeOps.MaxUnicode : CodePointRangeOps.MaxBmp;
        return new CharClassNode(CodePointRangeOps.Complement(positive, maxCp), IsUnicodeMode);
    }

    private RegExpNode ParseUnicodePropertyTerm(bool negated)
    {
        ExpectChar('{');
        int start = _pos;
        int eqPos = -1;
        while (_pos < _pattern.Length && _pattern[_pos] != '}')
        {
            char ch = _pattern[_pos];
            if (ch == '=' && eqPos < 0) eqPos = _pos;
            _pos++;
        }
        if (_pos >= _pattern.Length || _pattern[_pos] != '}')
            throw new RegExpSyntaxException("Unterminated Unicode property escape.", start);

        string? propName = null;
        string valName;
        if (eqPos >= 0)
        {
            propName = _pattern[start..eqPos].ToString();
            valName = _pattern[(eqPos + 1).._pos].ToString();
        }
        else
        {
            valName = _pattern[start.._pos].ToString();
        }
        _pos++; // consume '}'

        if (!UnicodeData.TryLookupProperty(propName, valName, IsUnicodeSets, out var ranges, out var strProp))
        {
            throw new RegExpSyntaxException($"Invalid Unicode property name '{(propName is null ? valName : propName + "=" + valName)}'.", start);
        }

        if (strProp is not null)
        {
            if (negated)
                throw new RegExpSyntaxException($"Cannot negate Unicode property of strings '\\P{{{valName}}}'.", start);

            return BuildStringSetNode(strProp.SingleCodePointRanges, strProp.MultiCharStrings, IsIgnoreCase);
        }

        var resultRanges = ranges!;
        if (IsUnicodeSets && IsIgnoreCase)
        {
            // v + i mode: fold BEFORE negation!
            resultRanges = UnicodeData.ExpandCaseFold(resultRanges, unicodeMode: true);
            if (negated) resultRanges = CodePointRangeOps.Complement(resultRanges, CodePointRangeOps.MaxUnicode);
        }
        else
        {
            // u mode: negate first, then fold!
            if (negated) resultRanges = CodePointRangeOps.Complement(resultRanges, CodePointRangeOps.MaxUnicode);
            if (IsIgnoreCase) resultRanges = UnicodeData.ExpandCaseFold(resultRanges, unicodeMode: true);
        }
        return new CharClassNode(resultRanges, unicodeMode: true);
    }

    // ---- Standard & u-mode Character Classes [...] ----

    private RegExpNode ParseStandardCharClass()
    {
        int startPos = _pos;
        _pos++; // consume '['
        bool negated = false;
        if (_pos < _pattern.Length && _pattern[_pos] == '^')
        {
            negated = true;
            _pos++;
        }

        var rawRanges = new List<CodePointRange>(8);

        while (_pos < _pattern.Length && _pattern[_pos] != ']')
        {
            bool firstIsSingle = ParseClassAtom(out int firstCp, out CodePointRange[]? firstRanges);

            // Check for range '-'
            if (_pos + 1 < _pattern.Length && _pattern[_pos] == '-' && _pattern[_pos + 1] != ']')
            {
                int dashPos = _pos;
                _pos++; // consume '-'
                bool secondIsSingle = ParseClassAtom(out int secondCp, out CodePointRange[]? secondRanges);

                if (firstIsSingle && secondIsSingle)
                {
                    if (firstCp > secondCp)
                        throw new RegExpSyntaxException("Range out of order in character class.", dashPos);
                    rawRanges.Add(new CodePointRange(firstCp, secondCp));
                }
                else
                {
                    if (IsUnicodeMode)
                        throw new RegExpSyntaxException("Invalid character class range involving a class escape.", dashPos);
                    // Annex B: treat '-' as literal character
                    AddAtomRanges(rawRanges, firstIsSingle, firstCp, firstRanges);
                    rawRanges.Add(new CodePointRange('-', '-'));
                    AddAtomRanges(rawRanges, secondIsSingle, secondCp, secondRanges);
                }
            }
            else
            {
                AddAtomRanges(rawRanges, firstIsSingle, firstCp, firstRanges);
            }
        }

        if (_pos >= _pattern.Length || _pattern[_pos] != ']')
            throw new RegExpSyntaxException("Unterminated character class.", startPos);
        _pos++; // consume ']'

        CodePointRange[] normalized = CodePointRangeOps.Normalize(rawRanges);
        int maxCp = IsUnicodeMode ? CodePointRangeOps.MaxUnicode : CodePointRangeOps.MaxBmp;

        // Per ECMA-262 CharacterSetMatcher: ch matches [^S] with /i iff Canonicalize(ch) ∉ Canonicalize(S),
        // which is equivalent to ExpandCaseFold BEFORE Complement! (Note: \P{...} inside S was already complemented before union.)
        if (IsIgnoreCase)
        {
            normalized = UnicodeData.ExpandCaseFold(normalized, IsUnicodeMode);
        }
        if (negated)
        {
            normalized = CodePointRangeOps.Complement(normalized, maxCp);
        }

        return new CharClassNode(normalized, IsUnicodeMode);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddAtomRanges(List<CodePointRange> target, bool isSingle, int cp, CodePointRange[]? ranges)
    {
        if (isSingle) target.Add(new CodePointRange(cp, cp));
        else if (ranges is not null) target.AddRange(ranges);
    }

    private bool ParseClassAtom(out int singleCp, out CodePointRange[]? multiRanges)
    {
        singleCp = -1;
        multiRanges = null;

        if (_pattern[_pos] != '\\')
        {
            singleCp = ReadPatternCodePoint();
            return true;
        }

        int escPos = _pos;
        _pos++; // consume '\'
        if (_pos >= _pattern.Length)
            throw new RegExpSyntaxException("\\ at end of character class.", escPos);

        char c = _pattern[_pos];
        switch (c)
        {
            case 'd': _pos++; multiRanges = UnicodeData.Digits; return false;
            case 'D': _pos++; multiRanges = IsUnicodeMode ? UnicodeData.NonDigitsUnicode : UnicodeData.NonDigitsBmp; return false;
            case 'w': _pos++; multiRanges = IsUnicodeMode && IsIgnoreCase ? UnicodeData.UnicodeIgnoreCaseWord : UnicodeData.AsciiWord; return false;
            case 'W':
                _pos++;
                multiRanges = CodePointRangeOps.Complement(
                    IsUnicodeMode && IsIgnoreCase ? UnicodeData.UnicodeIgnoreCaseWord : UnicodeData.AsciiWord,
                    IsUnicodeMode ? CodePointRangeOps.MaxUnicode : CodePointRangeOps.MaxBmp);
                return false;
            case 's': _pos++; multiRanges = UnicodeData.WhiteSpace; return false;
            case 'S':
                _pos++;
                multiRanges = CodePointRangeOps.Complement(
                    UnicodeData.WhiteSpace,
                    IsUnicodeMode ? CodePointRangeOps.MaxUnicode : CodePointRangeOps.MaxBmp);
                return false;
            case 'p':
            case 'P':
                if (IsUnicodeMode)
                {
                    bool neg = c == 'P';
                    _pos++;
                    multiRanges = ParseUnicodePropertyRangesOnly(neg);
                    return false;
                }
                _pos++;
                singleCp = c;
                return true;

            case 'b': _pos++; singleCp = '\b'; return true; // Backspace 0x08 inside [...]!
            case 'f': _pos++; singleCp = '\f'; return true;
            case 'n': _pos++; singleCp = '\n'; return true;
            case 'r': _pos++; singleCp = '\r'; return true;
            case 't': _pos++; singleCp = '\t'; return true;
            case 'v': _pos++; singleCp = '\v'; return true;
            case '-': _pos++; singleCp = '-'; return true;

            case '0':
                _pos++;
                if (_pos < _pattern.Length && IsAsciiDigit(_pattern[_pos]))
                {
                    if (IsUnicodeMode)
                        throw new RegExpSyntaxException("Invalid escape '\\0' followed by digit in character class.", escPos);
                    singleCp = ParseLegacyOctal(0);
                    return true;
                }
                singleCp = 0;
                return true;

            case '1':
            case '2':
            case '3':
            case '4':
            case '5':
            case '6':
            case '7':
                if (IsUnicodeMode)
                    throw new RegExpSyntaxException($"Invalid decimal escape '\\{c}' in character class.", escPos);
                _pos++;
                singleCp = ParseLegacyOctal(c - '0');
                return true;

            case '8':
            case '9':
                if (IsUnicodeMode)
                    throw new RegExpSyntaxException($"Invalid decimal escape '\\{c}' in character class.", escPos);
                _pos++;
                singleCp = c;
                return true;

            case 'c':
                _pos++;
                if (_pos < _pattern.Length && (IsAsciiLetter(_pattern[_pos]) || (!IsUnicodeMode && (IsAsciiDigit(_pattern[_pos]) || _pattern[_pos] == '_'))))
                {
                    singleCp = _pattern[_pos++] % 32;
                    return true;
                }
                if (IsUnicodeMode)
                    throw new RegExpSyntaxException("Invalid control escape '\\c' in character class.", escPos);
                // Annex B inside char class: \c with invalid char is literal '\' followed by 'c'
                _pos = escPos + 1;
                singleCp = '\\';
                return true;

            case 'x':
                _pos++;
                if (TryParseHexDigits(2, out int h2))
                {
                    singleCp = h2;
                    return true;
                }
                if (IsUnicodeMode)
                    throw new RegExpSyntaxException("Invalid \\x escape in character class.", escPos);
                singleCp = 'x';
                return true;

            case 'u':
                _pos++;
                if (IsUnicodeMode && _pos < _pattern.Length && _pattern[_pos] == '{')
                {
                    singleCp = ParseBracedCodePointEscape();
                    return true;
                }
                if (TryParseHexDigits(4, out int u4))
                {
                    if (IsUnicodeMode && u4 is >= 0xD800 and <= 0xDBFF && _pos + 5 < _pattern.Length && _pattern[_pos] == '\\' && _pattern[_pos + 1] == 'u')
                    {
                        int saved = _pos;
                        _pos += 2;
                        if (TryParseHexDigits(4, out int lo) && lo is >= 0xDC00 and <= 0xDFFF)
                        {
                            singleCp = 0x10000 + ((u4 - 0xD800) << 10) + (lo - 0xDC00);
                            return true;
                        }
                        _pos = saved;
                    }
                    singleCp = u4;
                    return true;
                }
                if (IsUnicodeMode)
                    throw new RegExpSyntaxException("Invalid \\u escape in character class.", escPos);
                singleCp = 'u';
                return true;

            default:
                if (IsUnicodeMode)
                {
                    if (!IsSyntaxChar(c) && c != '/' && c != '-')
                        throw new RegExpSyntaxException($"Invalid escape '\\{c}' in Unicode character class.", escPos);
                }
                singleCp = ReadPatternCodePoint();
                return true;
        }
    }

    private CodePointRange[] ParseUnicodePropertyRangesOnly(bool negated)
    {
        ExpectChar('{');
        int start = _pos;
        int eqPos = -1;
        while (_pos < _pattern.Length && _pattern[_pos] != '}')
        {
            if (_pattern[_pos] == '=' && eqPos < 0) eqPos = _pos;
            _pos++;
        }
        if (_pos >= _pattern.Length || _pattern[_pos] != '}')
            throw new RegExpSyntaxException("Unterminated Unicode property escape.", start);

        string? propName = eqPos >= 0 ? _pattern[start..eqPos].ToString() : null;
        string valName = eqPos >= 0 ? _pattern[(eqPos + 1).._pos].ToString() : _pattern[start.._pos].ToString();
        _pos++;

        if (!UnicodeData.TryLookupProperty(propName, valName, false, out var ranges, out _) || ranges is null)
            throw new RegExpSyntaxException($"Invalid Unicode property '{(propName is null ? valName : propName + "=" + valName)}'.", start);

        return negated ? CodePointRangeOps.Complement(ranges, CodePointRangeOps.MaxUnicode) : ranges;
    }

    // ---- v-flag (UnicodeSets) Character Class Set Algebra ----

    private struct ClassSetValue
    {
        public CodePointRange[] Ranges;
        public HashSet<string>? MultiStrings; // strings of length != 1 code point (i.e. empty "" or 2+ code points)
        public bool MayContainStrings; // ECMA-262 22.2.1.1 Static Semantics: MayContainStrings
    }

    private RegExpNode ParseUnicodeSetCharClass()
    {
        var set = ParseClassSetExpression();
        if (set.MultiStrings is { Count: > 0 })
        {
            return BuildStringSetNode(set.Ranges, set.MultiStrings, IsIgnoreCase);
        }
        return new CharClassNode(set.Ranges, unicodeMode: true);
    }

    private ClassSetValue ParseClassSetExpression()
    {
        if (++_nestingDepth > MaxNestingDepth || !Polyfill.TryEnsureSufficientExecutionStack())
            throw new RegExpSyntaxException("Maximum character class nesting depth exceeded.", _pos);
        try
        {
            return ParseClassSetExpressionCore();
        }
        finally
        {
            _nestingDepth--;
        }
    }

    private ClassSetValue ParseClassSetExpressionCore()
    {
        int startPos = _pos;
        ExpectChar('[');
        bool negated = false;
        if (_pos < _pattern.Length && _pattern[_pos] == '^')
        {
            negated = true;
            _pos++;
        }

        // Empty class [] or [^]
        if (_pos < _pattern.Length && _pattern[_pos] == ']')
        {
            _pos++;
            return new ClassSetValue
            {
                Ranges = negated ? UnicodeData.AnyUnicode : [],
                MultiStrings = null
            };
        }

        // Mode: 0 = undecided, 1 = union, 2 = intersection (&&), 3 = subtraction (--)
        int opMode = 0;
        ClassSetValue acc = ParseClassSetOperandOrRange(allowRange: true, out bool consumedRange);
        if (consumedRange) opMode = 1; // A range a-z can only appear in a ClassUnion!

        while (_pos < _pattern.Length && _pattern[_pos] != ']')
        {
            if (_pos + 1 < _pattern.Length && _pattern[_pos] == '&' && _pattern[_pos + 1] == '&')
            {
                if (opMode == 1 || opMode == 3)
                    throw new RegExpSyntaxException("Cannot mix '&&' with union or '--' in v-mode character class.", _pos);
                opMode = 2;
                _pos += 2;
                if (_pos >= _pattern.Length || _pattern[_pos] == ']' || _pattern[_pos] == '&')
                    throw new RegExpSyntaxException("Expected operand after '&&' in character class.", _pos);

                var rhs = ParseClassSetOperandOrRange(allowRange: false, out _);
                acc = IntersectClassSets(acc, rhs);
            }
            else if (_pos + 1 < _pattern.Length && _pattern[_pos] == '-' && _pattern[_pos + 1] == '-')
            {
                if (opMode == 1 || opMode == 2)
                    throw new RegExpSyntaxException("Cannot mix '--' with union or '&&' in v-mode character class.", _pos);
                opMode = 3;
                _pos += 2;
                if (_pos >= _pattern.Length || _pattern[_pos] == ']' || _pattern[_pos] == '-')
                    throw new RegExpSyntaxException("Expected operand after '--' in character class.", _pos);

                var rhs = ParseClassSetOperandOrRange(allowRange: false, out _);
                acc = SubtractClassSets(acc, rhs);
            }
            else
            {
                if (opMode == 2 || opMode == 3)
                    throw new RegExpSyntaxException("Cannot mix union with '&&' or '--' in v-mode character class.", _pos);
                opMode = 1;

                var rhs = ParseClassSetOperandOrRange(allowRange: true, out _);
                acc = UnionClassSets(acc, rhs);
            }
        }

        if (_pos >= _pattern.Length || _pattern[_pos] != ']')
            throw new RegExpSyntaxException("Unterminated v-mode character class.", startPos);
        _pos++; // consume ']'

        if (negated)
        {
            if (acc.MayContainStrings || acc.MultiStrings is { Count: > 0 })
            {
                throw new RegExpSyntaxException("Negated v-mode character class cannot contain strings.", startPos);
            }
            acc.Ranges = CodePointRangeOps.Complement(acc.Ranges, CodePointRangeOps.MaxUnicode);
            acc.MayContainStrings = false;
        }

        return acc;
    }

    private ClassSetValue ParseClassSetOperandOrRange(bool allowRange, out bool wasRange)
    {
        wasRange = false;
        if (_pos >= _pattern.Length)
            throw new RegExpSyntaxException("Unexpected end of character class.", _pos);

        if (_pattern[_pos] == '[')
        {
            return ParseClassSetExpression();
        }

        // Check for \q{...} or \p{...} or built-in class escapes (\d, \w, \s)
        if (_pattern[_pos] == '\\')
        {
            if (_pos + 1 < _pattern.Length)
            {
                char esc = _pattern[_pos + 1];
                if (esc == 'q')
                {
                    _pos += 2;
                    return ParseClassStringDisjunction();
                }
                if (esc is 'p' or 'P')
                {
                    bool neg = esc == 'P';
                    _pos += 2;
                    return ParseVModeUnicodeProperty(neg);
                }
                if (esc is 'd' or 'D' or 'w' or 'W' or 's' or 'S')
                {
                    _pos += 2;
                    CodePointRange[] r = esc switch
                    {
                        'd' => UnicodeData.Digits,
                        'D' => UnicodeData.NonDigitsUnicode,
                        'w' => IsIgnoreCase ? UnicodeData.UnicodeIgnoreCaseWord : UnicodeData.AsciiWord,
                        'W' => CodePointRangeOps.Complement(IsIgnoreCase ? UnicodeData.UnicodeIgnoreCaseWord : UnicodeData.AsciiWord, CodePointRangeOps.MaxUnicode),
                        's' => UnicodeData.WhiteSpace,
                        'S' => CodePointRangeOps.Complement(UnicodeData.WhiteSpace, CodePointRangeOps.MaxUnicode),
                        _ => []
                    };
                    return new ClassSetValue { Ranges = r, MultiStrings = null };
                }
            }
        }

        int firstCp = ParseVModeClassSetChar();

        // Check for range a-z (NOT '--'!)
        if (_pos < _pattern.Length && _pattern[_pos] == '-' && (_pos + 1 >= _pattern.Length || _pattern[_pos + 1] != '-'))
        {
            if (!allowRange)
                throw new RegExpSyntaxException("Character range not allowed directly as operand of '&&' or '--'.", _pos);
            int dashPos = _pos;
            _pos++; // consume '-'
            if (_pos >= _pattern.Length || _pattern[_pos] == ']')
                throw new RegExpSyntaxException("Unescaped '-' in v-mode character class.", dashPos);

            int secondCp = ParseVModeClassSetChar();
            if (firstCp > secondCp)
                throw new RegExpSyntaxException("Range out of order in character class.", dashPos);
            wasRange = true;
            CodePointRange[] rangeArr = [new CodePointRange(firstCp, secondCp)];
            if (IsIgnoreCase) rangeArr = UnicodeData.ExpandCaseFold(rangeArr, unicodeMode: true);
            return new ClassSetValue { Ranges = rangeArr, MultiStrings = null };
        }

        CodePointRange[] singleArr = [new CodePointRange(firstCp, firstCp)];
        if (IsIgnoreCase) singleArr = UnicodeData.ExpandCaseFold(singleArr, unicodeMode: true);
        return new ClassSetValue { Ranges = singleArr, MultiStrings = null };
    }

    private int ParseVModeClassSetChar()
    {
        if (_pos >= _pattern.Length)
            throw new RegExpSyntaxException("Unexpected end of character class.", _pos);

        char c = _pattern[_pos];
        if (c == '\\')
        {
            int escPos = _pos;
            _pos++;
            if (_pos >= _pattern.Length)
                throw new RegExpSyntaxException("\\ at end of character class.", escPos);

            char e = _pattern[_pos];
            switch (e)
            {
                case 'b': _pos++; return '\b';
                case 'f': _pos++; return '\f';
                case 'n': _pos++; return '\n';
                case 'r': _pos++; return '\r';
                case 't': _pos++; return '\t';
                case 'v': _pos++; return '\v';
                case '0':
                    _pos++;
                    if (_pos < _pattern.Length && IsAsciiDigit(_pattern[_pos]))
                        throw new RegExpSyntaxException("Invalid \\0 escape followed by digit.", escPos);
                    return 0;
                case 'c':
                    _pos++;
                    if (_pos < _pattern.Length && IsAsciiLetter(_pattern[_pos]))
                        return _pattern[_pos++] % 32;
                    throw new RegExpSyntaxException("Invalid \\c escape.", escPos);
                case 'x':
                    _pos++;
                    if (TryParseHexDigits(2, out int h2)) return h2;
                    throw new RegExpSyntaxException("Invalid \\x escape.", escPos);
                case 'u':
                    _pos++;
                    if (_pos < _pattern.Length && _pattern[_pos] == '{') return ParseBracedCodePointEscape();
                    if (TryParseHexDigits(4, out int u4))
                    {
                        if (u4 is >= 0xD800 and <= 0xDBFF && _pos + 5 < _pattern.Length && _pattern[_pos] == '\\' && _pattern[_pos + 1] == 'u')
                        {
                            int saved = _pos;
                            _pos += 2;
                            if (TryParseHexDigits(4, out int lo) && lo is >= 0xDC00 and <= 0xDFFF)
                                return 0x10000 + ((u4 - 0xD800) << 10) + (lo - 0xDC00);
                            _pos = saved;
                        }
                        return u4;
                    }
                    throw new RegExpSyntaxException("Invalid \\u escape.", escPos);
                default:
                    if (IsSyntaxChar(e) || e == '/' || e == '-' || IsVModeReservedPunctuator(e))
                    {
                        _pos++;
                        return e;
                    }
                    throw new RegExpSyntaxException($"Invalid escape '\\{e}' in v-mode character class.", escPos);
            }
        }

        // Check forbidden single ClassSetSyntaxCharacters
        if (c is '(' or ')' or '[' or ']' or '{' or '}' or '/' or '-' or '|')
        {
            throw new RegExpSyntaxException($"Unescaped '{c}' is invalid in v-mode character class.", _pos);
        }

        // Check forbidden ClassSetReservedDoublePunctuator
        if (_pos + 1 < _pattern.Length && _pattern[_pos + 1] == c && IsVModeReservedPunctuator(c))
        {
            throw new RegExpSyntaxException($"Reserved double punctuator '{c}{c}' is invalid in v-mode character class.", _pos);
        }

        return ReadScalarCodePoint();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsVModeReservedPunctuator(char c) => c is '&' or '!' or '#' or '$' or '%' or '*' or '+' or ',' or '.' or ':' or ';' or '<' or '=' or '>' or '?' or '@' or '^' or '`' or '~';

    private ClassSetValue ParseClassStringDisjunction()
    {
        ExpectChar('{');
        var singleCps = new List<CodePointRange>(4);
        HashSet<string>? multiStrings = null;
        bool anyMultiString = false;
        var sb = new StringBuilder(8);

        while (true)
        {
            sb.Clear();
            int cpCount = 0;
            int lastCp = -1;
            bool hasUnmatchableSurrogatePair = false;

            while (_pos < _pattern.Length && _pattern[_pos] != '|' && _pattern[_pos] != '}')
            {
                int cp = ParseVModeClassSetChar();
                if (lastCp is >= 0xD800 and <= 0xDBFF && cp is >= 0xDC00 and <= 0xDFFF)
                    hasUnmatchableSurrogatePair = true;
                lastCp = cp;
                cpCount++;
                AppendCodePoint(sb, cp);
            }

            if (cpCount == 1)
            {
                singleCps.Add(new CodePointRange(lastCp, lastCp));
            }
            else
            {
                anyMultiString = true;
                if (!hasUnmatchableSurrogatePair)
                {
                    multiStrings ??= new HashSet<string>(StringComparer.Ordinal);
                    string s = sb.ToString();
                    if (IsIgnoreCase) s = CanonicalizeStringForVSet(s);
                    multiStrings.Add(s);
                }
            }

            if (_pos < _pattern.Length && _pattern[_pos] == '|')
            {
                _pos++;
                continue;
            }
            break;
        }

        ExpectChar('}');

        CodePointRange[] ranges = CodePointRangeOps.Normalize(singleCps);
        if (IsIgnoreCase && ranges.Length > 0)
            ranges = UnicodeData.ExpandCaseFold(ranges, unicodeMode: true);

        return new ClassSetValue
        {
            Ranges = ranges,
            MultiStrings = multiStrings,
            MayContainStrings = anyMultiString
        };
    }

    private ClassSetValue ParseVModeUnicodeProperty(bool negated)
    {
        ExpectChar('{');
        int start = _pos;
        int eqPos = -1;
        while (_pos < _pattern.Length && _pattern[_pos] != '}')
        {
            if (_pattern[_pos] == '=' && eqPos < 0) eqPos = _pos;
            _pos++;
        }
        if (_pos >= _pattern.Length || _pattern[_pos] != '}')
            throw new RegExpSyntaxException("Unterminated Unicode property escape.", start);

        string? propName = eqPos >= 0 ? _pattern[start..eqPos].ToString() : null;
        string valName = eqPos >= 0 ? _pattern[(eqPos + 1).._pos].ToString() : _pattern[start.._pos].ToString();
        _pos++;

        if (!UnicodeData.TryLookupProperty(propName, valName, unicodeSets: true, out var ranges, out var strProp))
            throw new RegExpSyntaxException($"Invalid Unicode property '{(propName is null ? valName : propName + "=" + valName)}'.", start);

        if (strProp is not null)
        {
            if (negated)
                throw new RegExpSyntaxException($"Cannot negate Unicode property of strings '\\P{{{valName}}}'.", start);

            var sRanges = strProp.SingleCodePointRanges;
            if (IsIgnoreCase && sRanges.Length > 0)
                sRanges = UnicodeData.ExpandCaseFold(sRanges, unicodeMode: true);

            HashSet<string>? mStrings = null;
            if (strProp.MultiCharStrings.Length > 0)
            {
#if NETSTANDARD2_0
                mStrings = new HashSet<string>(StringComparer.Ordinal);
#else
                mStrings = new HashSet<string>(strProp.MultiCharStrings.Length, StringComparer.Ordinal);
#endif
                for (int i = 0; i < strProp.MultiCharStrings.Length; i++)
                {
                    string s = strProp.MultiCharStrings[i];
                    if (IsIgnoreCase) s = CanonicalizeStringForVSet(s);
                    mStrings.Add(s);
                }
            }
            return new ClassSetValue { Ranges = sRanges, MultiStrings = mStrings, MayContainStrings = true };
        }

        var r = ranges!;
        if (IsIgnoreCase)
            r = UnicodeData.ExpandCaseFold(r, unicodeMode: true);
        if (negated)
            r = CodePointRangeOps.Complement(r, CodePointRangeOps.MaxUnicode);
        return new ClassSetValue { Ranges = r, MultiStrings = null };
    }

    private static string CanonicalizeStringForVSet(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            int cp = char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])
                ? char.ConvertToUtf32(s[i], s[++i])
                : s[i];
            AppendCodePoint(sb, UnicodeData.CanonicalizeUnicode(cp));
        }
        return sb.ToString();
    }

    private static ClassSetValue UnionClassSets(ClassSetValue a, ClassSetValue b)
    {
        HashSet<string>? strs = a.MultiStrings;
        if (b.MultiStrings is { Count: > 0 })
        {
            strs ??= new HashSet<string>(StringComparer.Ordinal);
            strs.UnionWith(b.MultiStrings);
        }
        return new ClassSetValue
        {
            Ranges = CodePointRangeOps.Union(a.Ranges, b.Ranges),
            MultiStrings = strs,
            MayContainStrings = a.MayContainStrings || b.MayContainStrings
        };
    }

    private static ClassSetValue IntersectClassSets(ClassSetValue a, ClassSetValue b)
    {
        HashSet<string>? strs = null;
        if (a.MultiStrings is { Count: > 0 } && b.MultiStrings is { Count: > 0 })
        {
            strs = new HashSet<string>(a.MultiStrings, StringComparer.Ordinal);
            strs.IntersectWith(b.MultiStrings);
            if (strs.Count == 0) strs = null;
        }
        return new ClassSetValue
        {
            Ranges = CodePointRangeOps.Intersect(a.Ranges, b.Ranges),
            MultiStrings = strs,
            MayContainStrings = a.MayContainStrings && b.MayContainStrings
        };
    }

    private static ClassSetValue SubtractClassSets(ClassSetValue a, ClassSetValue b)
    {
        HashSet<string>? strs = a.MultiStrings;
        if (strs is { Count: > 0 } && b.MultiStrings is { Count: > 0 })
        {
            strs = new HashSet<string>(strs, StringComparer.Ordinal);
            strs.ExceptWith(b.MultiStrings);
            if (strs.Count == 0) strs = null;
        }
        return new ClassSetValue
        {
            Ranges = CodePointRangeOps.Subtract(a.Ranges, b.Ranges),
            MultiStrings = strs,
            MayContainStrings = a.MayContainStrings
        };
    }

    /// <summary>
    /// Desugars a v-flag string set into ECMAScript longest-first AlternativeNode:
    /// multi-code-point strings (sorted longest-first) -> single code point CharClassNode -> empty string (if present).
    /// </summary>
    private static RegExpNode BuildStringSetNode(CodePointRange[] singleRanges, IEnumerable<string> multiStrings, bool ignoreCase)
    {
        var nonEmpty = new List<string>();
        bool hasEmpty = false;
        foreach (string s in multiStrings)
        {
            if (s.Length == 0) hasEmpty = true;
            else nonEmpty.Add(s);
        }

        // Longest strings first per ECMA-262 22.2.2.9!
        nonEmpty.Sort((a, b) =>
        {
            int cmp = b.Length.CompareTo(a.Length);
            return cmp != 0 ? cmp : string.CompareOrdinal(a, b);
        });

        var branches = new List<RegExpNode>(nonEmpty.Count + 2);
        for (int i = 0; i < nonEmpty.Count; i++)
        {
            branches.Add(new AtomNode(nonEmpty[i], ignoreCase, unicodeMode: true));
        }
        if (singleRanges.Length > 0)
        {
            branches.Add(new CharClassNode(singleRanges, unicodeMode: true));
        }
        if (hasEmpty)
        {
            branches.Add(EmptyNode.Instance);
        }

        if (branches.Count == 0) return new CharClassNode([], unicodeMode: true);
        if (branches.Count == 1) return branches[0];
        return new AlternativeNode(branches.ToArray());
    }

    // ---- Low-level Helpers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadPatternCodePoint()
    {
        char c = _pattern[_pos++];
        if (IsUnicodeMode && char.IsHighSurrogate(c) && _pos < _pattern.Length && char.IsLowSurrogate(_pattern[_pos]))
        {
            char lo = _pattern[_pos++];
            return 0x10000 + ((c - 0xD800) << 10) + (lo - 0xDC00);
        }
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadScalarCodePoint()
    {
        char c = _pattern[_pos++];
        if (char.IsHighSurrogate(c) && _pos < _pattern.Length && char.IsLowSurrogate(_pattern[_pos]))
        {
            char lo = _pattern[_pos++];
            return 0x10000 + ((c - 0xD800) << 10) + (lo - 0xDC00);
        }
        return c;
    }

    private int ParseBracedCodePointEscape()
    {
        int start = _pos;
        ExpectChar('{');
        if (_pos >= _pattern.Length || !TryHexVal(_pattern[_pos], out _))
            throw new RegExpSyntaxException("Invalid \\u{...} escape.", start);

        int value = 0;
        while (_pos < _pattern.Length && _pattern[_pos] != '}')
        {
            if (!TryHexVal(_pattern[_pos], out int digit))
                throw new RegExpSyntaxException("Invalid hex digit in \\u{...} escape.", _pos);
            value = (value << 4) | digit;
            if (value > CodePointRangeOps.MaxUnicode)
                throw new RegExpSyntaxException("Unicode escape value out of range (> 0x10FFFF).", _pos);
            _pos++;
        }
        ExpectChar('}');
        return value;
    }

    private bool TryParseHexDigits(int count, out int value)
    {
        value = 0;
        if (_pos + count > _pattern.Length) return false;
        for (int i = 0; i < count; i++)
        {
            if (!TryHexVal(_pattern[_pos + i], out int d)) return false;
            value = (value << 4) | d;
        }
        _pos += count;
        return true;
    }

    private int ParseDecimalInteger()
    {
        long val = 0;
        while (_pos < _pattern.Length && IsAsciiDigit(_pattern[_pos]))
        {
            if (val < int.MaxValue) val = val * 10 + (_pattern[_pos] - '0');
            _pos++;
        }
        return (int)Math.Min(val, int.MaxValue);
    }

    private int ParseLegacyOctal(int value)
    {
        // Legacy octal escape matches up to 3 octal digits, value <= 0xFF (255)
        for (int i = 0; i < 2 && _pos < _pattern.Length; i++)
        {
            char ch = _pattern[_pos];
            if (ch < '0' || ch > '7') break;
            int next = (value << 3) | (ch - '0');
            if (next > 0xFF) break;
            value = next;
            _pos++;
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExpectChar(char expected)
    {
        if (_pos >= _pattern.Length || _pattern[_pos] != expected)
            throw new RegExpSyntaxException($"Expected '{expected}'.", _pos);
        _pos++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiDigit(char c) => (uint)(c - '0') <= 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiLetter(char c) => (uint)((c | 0x20) - 'a') <= 25;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryHexVal(char c, out int val)
    {
        if ((uint)(c - '0') <= 9) { val = c - '0'; return true; }
        uint lower = (uint)((c | 0x20) - 'a');
        if (lower <= 5) { val = (int)lower + 10; return true; }
        val = 0;
        return false;
    }

    // ---- Lazy pre-scans for forward backreferences & Annex B \k ----

    private int GetTotalCaptures()
    {
        if (_totalCapturesCache >= 0) return _totalCapturesCache;
        ScanCapturesMeta();
        return _totalCapturesCache;
    }

    private bool HasAnyNamedCaptures()
    {
        if (_hasNamedCapturesCache >= 0) return _hasNamedCapturesCache == 1;
        ScanCapturesMeta();
        return _hasNamedCapturesCache == 1;
    }

    private void ScanCapturesMeta()
    {
        int count = 0;
        bool hasNamed = false;
        int classDepth = 0;
        bool vMode = (_rootFlags & RegExpFlags.UnicodeSets) != 0;

        for (int i = 0; i < _pattern.Length; i++)
        {
            char c = _pattern[i];
            if (c == '\\')
            {
                i++; // skip escaped char
                continue;
            }
            if (classDepth > 0)
            {
                if (c == ']') classDepth--;
                else if (vMode && c == '[') classDepth++;
                continue;
            }
            if (c == '[')
            {
                classDepth = 1;
                continue;
            }
            if (c == '(')
            {
                if (i + 1 < _pattern.Length && _pattern[i + 1] == '?')
                {
                    if (i + 2 < _pattern.Length && _pattern[i + 2] == '<')
                    {
                        if (i + 3 < _pattern.Length && _pattern[i + 3] is not '=' and not '!')
                        {
                            count++;
                            hasNamed = true;
                        }
                    }
                }
                else
                {
                    count++;
                }
            }
        }

        _totalCapturesCache = count;
        _hasNamedCapturesCache = hasNamed ? 1 : 0;
    }
}
