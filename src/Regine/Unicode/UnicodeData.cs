using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Regine.Unicode;

/// <summary>
/// Lazy-loaded, V8 14.6-verified ECMAScript Unicode data:
/// - Legacy (non-u) and Unicode (u/v) case-folding equivalence classes
/// - General_Category, Binary properties, Script, Script_Extensions
/// - Properties of Strings (v-flag)
/// - Standard ECMAScript character classes (\d, \w, \s, line terminators)
/// </summary>
public static class UnicodeData
{
    // Standard ECMAScript built-in character class ranges (immutable, zero startup cost)
    public static readonly CodePointRange[] Digits = [new('0', '9')];
    public static readonly CodePointRange[] NonDigitsBmp = [new(0, '0' - 1), new('9' + 1, 0xFFFF)];
    public static readonly CodePointRange[] NonDigitsUnicode = [new(0, '0' - 1), new('9' + 1, 0x10FFFF)];

    public static readonly CodePointRange[] AsciiWord =
    [
        new('0', '9'), new('A', 'Z'), new('_', '_'), new('a', 'z')
    ];

    // In Unicode + IgnoreCase mode, \w also includes U+017F (ſ) and U+212A (K) because they case-fold to 's' and 'k'!
    public static readonly CodePointRange[] UnicodeIgnoreCaseWord =
    [
        new('0', '9'), new('A', 'Z'), new('_', '_'), new('a', 'z'),
        new(0x017F, 0x017F), new(0x212A, 0x212A)
    ];

    // ECMA-262 WhiteSpace + LineTerminator:
    // \t(0x09), \n(0x0A), \v(0x0B), \f(0x0C), \r(0x0D), ' '(0x20),
    // \u00A0, \u1680, \u2000-\u200A, \u2028-\u2029, \u202F, \u205F, \u3000, \uFEFF
    public static readonly CodePointRange[] WhiteSpace =
    [
        new(0x0009, 0x000D),
        new(0x0020, 0x0020),
        new(0x00A0, 0x00A0),
        new(0x1680, 0x1680),
        new(0x2000, 0x200A),
        new(0x2028, 0x2029),
        new(0x202F, 0x202F),
        new(0x205F, 0x205F),
        new(0x3000, 0x3000),
        new(0xFEFF, 0xFEFF),
    ];

    // ECMA-262 LineTerminator: \n(0x0A), \r(0x0D), \u2028, \u2029
    public static readonly CodePointRange[] LineTerminators =
    [
        new(0x000A, 0x000A),
        new(0x000D, 0x000D),
        new(0x2028, 0x2029),
    ];

    public static readonly CodePointRange[] DotBmp = CodePointRangeOps.Complement(LineTerminators, CodePointRangeOps.MaxBmp);
    public static readonly CodePointRange[] DotUnicode = CodePointRangeOps.Complement(LineTerminators, CodePointRangeOps.MaxUnicode);
    public static readonly CodePointRange[] AnyBmp = [new(0, CodePointRangeOps.MaxBmp)];
    public static readonly CodePointRange[] AnyUnicode = [new(0, CodePointRangeOps.MaxUnicode)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsLineTerminator(int cp) =>
        cp == '\n' || cp == '\r' || cp == 0x2028 || cp == 0x2029;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAsciiWordChar(int c) =>
        (uint)((c | 0x20) - 'a') <= ('z' - 'a') || (uint)(c - '0') <= 9 || c == '_';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWordChar(int cp, bool unicodeIgnoreCase) =>
        IsAsciiWordChar(cp) || (unicodeIgnoreCase && (cp == 0x017F || cp == 0x212A));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWhiteSpace(int cp)
    {
        if (cp <= 0x20) return cp == ' ' || (uint)(cp - 0x09) <= 4;
        if (cp < 0xA0) return false;
        return cp == 0x00A0 || cp == 0x1680 || (uint)(cp - 0x2000) <= 10
            || cp == 0x2028 || cp == 0x2029 || cp == 0x202F || cp == 0x205F
            || cp == 0x3000 || cp == 0xFEFF;
    }

    // ---- Lazy Binary Table Storage ----
    private static readonly Lazy<TableStore> s_store = new(LoadTableStore, LazyThreadSafetyMode.ExecutionAndPublication);

    public sealed record StringPropertyData(CodePointRange[] SingleCodePointRanges, string[] MultiCharStrings);

    private sealed class PropertyEntry
    {
        public byte Kind; // 0=GC, 1=Binary, 2=Script, 3=ScriptExt
        public int PayloadOffset;
        public int PayloadLength;
        public CodePointRange[]? CachedRanges;
    }

    private sealed class TableStore
    {
        public byte[] RawBytes = [];
        public int PayloadSectionStart;

        // Case-folding: map cp -> equivalence group array (sorted)
        public int[][] LegacyGroups = [];
        public Dictionary<int, int[]> LegacyMap = new();
        public int[] LegacyCanonicalBmp = new int[65536];

        public int[][] UnicodeGroups = [];
        public Dictionary<int, int[]> UnicodeMap = new();
        public Dictionary<int, int> UnicodeCanonicalNonAscii = new();

        // Property indices keyed by lookup string
        // For General_Category: "gc=<name>" and "<name>"
        // For Binary: "<name>"
        // For Script: "sc=<name>"
        // For Script_Extensions: "scx=<name>"
        public Dictionary<string, PropertyEntry> GeneralCategories = new(StringComparer.Ordinal);
        public Dictionary<string, PropertyEntry> BinaryProperties = new(StringComparer.Ordinal);
        public Dictionary<string, PropertyEntry> Scripts = new(StringComparer.Ordinal);
        public Dictionary<string, PropertyEntry> ScriptExtensions = new(StringComparer.Ordinal);
        public Dictionary<string, StringPropertyData> StringProperties = new(StringComparer.Ordinal);
    }

    private static TableStore LoadTableStore()
    {
        var asm = typeof(UnicodeData).Assembly;
        using var stream = asm.GetManifestResourceStream("Regine.Unicode.UnicodeTables.bin")
            ?? throw new InvalidOperationException("Embedded resource Regine.Unicode.UnicodeTables.bin not found.");
        byte[] bytes = new byte[stream.Length];
#if NETSTANDARD2_0
        int readTotal = 0;
        while (readTotal < bytes.Length)
        {
            int n = stream.Read(bytes, readTotal, bytes.Length - readTotal);
            if (n == 0) throw new EndOfStreamException("Unexpected end of UnicodeTables.bin stream.");
            readTotal += n;
        }
#else
        stream.ReadExactly(bytes);
#endif

        int pos = 0;
        if (bytes[0] != 0x56 || bytes[1] != 0x38 || bytes[2] != 0x55 || bytes[3] != 0x54)
            throw new InvalidOperationException("Invalid UnicodeTables.bin magic.");
        pos = 8; // skip magic + version

        var store = new TableStore { RawBytes = bytes };

        // 1. Legacy case-fold groups
        int legacyCount = ReadVarInt(bytes, ref pos);
        store.LegacyGroups = new int[legacyCount][];
        for (int i = 0; i < 65536; i++) store.LegacyCanonicalBmp[i] = i;
        for (int i = 0; i < legacyCount; i++)
        {
            int len = ReadVarInt(bytes, ref pos);
            int[] grp = new int[len];
            for (int j = 0; j < len; j++) grp[j] = ReadVarInt(bytes, ref pos);
            store.LegacyGroups[i] = grp;
            int canon = grp[0];
            for (int j = 0; j < len; j++)
            {
                store.LegacyMap[grp[j]] = grp;
                store.LegacyCanonicalBmp[grp[j]] = canon;
            }
        }

        // 2. Unicode case-fold groups
        int uniCount = ReadVarInt(bytes, ref pos);
        store.UnicodeGroups = new int[uniCount][];
        for (int i = 0; i < uniCount; i++)
        {
            int len = ReadVarInt(bytes, ref pos);
            int[] grp = new int[len];
            for (int j = 0; j < len; j++) grp[j] = ReadVarInt(bytes, ref pos);
            store.UnicodeGroups[i] = grp;
            int canon = grp[0];
            for (int j = 0; j < len; j++)
            {
                store.UnicodeMap[grp[j]] = grp;
                if (grp[j] != canon) store.UnicodeCanonicalNonAscii[grp[j]] = canon;
            }
        }

        // 3. Property index
        int propCount = ReadVarInt(bytes, ref pos);
        for (int i = 0; i < propCount; i++)
        {
            byte kind = bytes[pos++];
            string canon = ReadString(bytes, ref pos);
            int aliasCount = ReadVarInt(bytes, ref pos);
            string[] aliases = aliasCount == 0 ? [] : new string[aliasCount];
            for (int j = 0; j < aliasCount; j++) aliases[j] = ReadString(bytes, ref pos);
            int payloadOffset = ReadVarInt(bytes, ref pos);
            int payloadLen = ReadVarInt(bytes, ref pos);

            var entry = new PropertyEntry
            {
                Kind = kind,
                PayloadOffset = payloadOffset,
                PayloadLength = payloadLen,
            };

            var dict = kind switch
            {
                0 => store.GeneralCategories,
                1 => store.BinaryProperties,
                2 => store.Scripts,
                3 => store.ScriptExtensions,
                _ => throw new InvalidOperationException($"Unknown property kind {kind}")
            };

            dict[canon] = entry;
            for (int j = 0; j < aliases.Length; j++) dict[aliases[j]] = entry;
        }

        int payloadTotalLen = ReadVarInt(bytes, ref pos);
        store.PayloadSectionStart = pos;
        pos += payloadTotalLen;

        // 4. v-flag String properties
        int strPropCount = ReadVarInt(bytes, ref pos);
        for (int i = 0; i < strPropCount; i++)
        {
            string canon = ReadString(bytes, ref pos);
            var singleRanges = ReadRanges(bytes, ref pos);
            int strCount = ReadVarInt(bytes, ref pos);
            string[] strings = strCount == 0 ? [] : new string[strCount];
            for (int j = 0; j < strCount; j++) strings[j] = ReadString(bytes, ref pos);
            store.StringProperties[canon] = new StringPropertyData(singleRanges, strings);
        }

        return store;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadVarInt(byte[] data, ref int pos)
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            byte b = data[pos++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return (int)result;
            shift += 7;
        }
    }

    private static string ReadString(byte[] data, ref int pos)
    {
        int len = ReadVarInt(data, ref pos);
        string s = Encoding.UTF8.GetString(data, pos, len);
        pos += len;
        return s;
    }

    private static CodePointRange[] ReadRanges(byte[] data, ref int pos)
    {
        int count = ReadVarInt(data, ref pos);
        if (count == 0) return [];
        var ranges = new CodePointRange[count];
        int prevEnd = 0;
        for (int i = 0; i < count; i++)
        {
            int delta = ReadVarInt(data, ref pos);
            int lenMinusOne = ReadVarInt(data, ref pos);
            int start = i == 0 ? delta : prevEnd + 1 + delta;
            int end = start + lenMinusOne;
            ranges[i] = new CodePointRange(start, end);
            prevEnd = end;
        }
        return ranges;
    }

    private static CodePointRange[] DecodeEntry(TableStore store, PropertyEntry entry)
    {
        var cached = entry.CachedRanges;
        if (cached is not null) return cached;
        int p = store.PayloadSectionStart + entry.PayloadOffset;
        var decoded = ReadRanges(store.RawBytes, ref p);
        entry.CachedRanges = decoded;
        return decoded;
    }

    // ---- Public Case-Folding API ----

    /// <summary>
    /// Fast canonicalization for a single BMP code unit in legacy (non-u) mode.
    /// Zero table load if ASCII!
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CanonicalizeLegacy(int c)
    {
        if (c < 0x80)
            return (uint)(c - 'a') <= ('z' - 'a') ? c - 32 : c;
        return s_store.Value.LegacyCanonicalBmp[c & 0xFFFF];
    }

    /// <summary>
    /// Fast canonicalization for a single code point in Unicode (u/v) mode.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CanonicalizeUnicode(int cp)
    {
        if (cp < 0x80)
            return (uint)(cp - 'a') <= ('z' - 'a') ? cp - 32 : cp;
        var store = s_store.Value;
        return store.UnicodeCanonicalNonAscii.TryGetValue(cp, out int canon) ? canon : cp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsIgnoreCase(int a, int b, bool unicodeMode)
    {
        if (a == b) return true;
        if (unicodeMode) return CanonicalizeUnicode(a) == CanonicalizeUnicode(b);
        return CanonicalizeLegacy(a) == CanonicalizeLegacy(b);
    }

    /// <summary>
    /// Returns all code points in the same case-folding equivalence class as <paramref name="cp"/> (or null if singleton).
    /// </summary>
    public static ReadOnlySpan<int> GetCaseFoldEquivalents(int cp, bool unicodeMode)
    {
        if (!unicodeMode && cp < 0x80)
        {
            if ((uint)(cp - 'A') <= 25) return GetAsciiPair(cp);
            if ((uint)(cp - 'a') <= 25) return GetAsciiPair(cp - 32);
            return default;
        }

        var store = s_store.Value;
        var map = unicodeMode ? store.UnicodeMap : store.LegacyMap;
        return map.TryGetValue(cp, out int[]? grp) ? grp : default;
    }

    private static readonly int[][] s_asciiPairs = CreateAsciiPairs();
    private static int[][] CreateAsciiPairs()
    {
        var arr = new int[26][];
        for (int i = 0; i < 26; i++) arr[i] = ['A' + i, 'a' + i];
        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<int> GetAsciiPair(int upper) => s_asciiPairs[upper - 'A'];

    /// <summary>
    /// Expands a set of sorted disjoint ranges to its case-folding closure per ECMAScript spec.
    /// Fast ASCII-only path avoids loading UnicodeTables.bin when not needed!
    /// </summary>
    public static CodePointRange[] ExpandCaseFold(ReadOnlySpan<CodePointRange> ranges, bool unicodeMode)
    {
        if (ranges.IsEmpty) return [];

        // Ultra-fast path for legacy ASCII-only ranges: zero table load!
        if (!unicodeMode && CodePointRangeOps.IsAsciiOnly(ranges))
        {
            var list = new List<CodePointRange>(ranges.Length * 2);
            for (int i = 0; i < ranges.Length; i++)
            {
                var r = ranges[i];
                list.Add(r);
                // Intersect with A-Z -> add lowercase
                int uStart = Math.Max(r.Start, 'A');
                int uEnd = Math.Min(r.End, 'Z');
                if (uStart <= uEnd) list.Add(new CodePointRange(uStart + 32, uEnd + 32));
                // Intersect with a-z -> add uppercase
                int lStart = Math.Max(r.Start, 'a');
                int lEnd = Math.Min(r.End, 'z');
                if (lStart <= lEnd) list.Add(new CodePointRange(lStart - 32, lEnd - 32));
            }
            return CodePointRangeOps.Normalize(list);
        }

        var store = s_store.Value;
        var groups = unicodeMode ? store.UnicodeGroups : store.LegacyGroups;
        var expanded = new List<CodePointRange>(ranges.Length + 16);
        for (int i = 0; i < ranges.Length; i++) expanded.Add(ranges[i]);

        // Only 1144 (legacy) or 1482 (unicode) equivalence groups total -> super fast linear check against ranges!
        // For small ranges, probe directly via map instead of scanning all groups!
        int totalCps = CodePointRangeOps.TotalCount(ranges);
        if (totalCps <= 256)
        {
            var map = unicodeMode ? store.UnicodeMap : store.LegacyMap;
            for (int i = 0; i < ranges.Length; i++)
            {
                for (int cp = ranges[i].Start; cp <= ranges[i].End; cp++)
                {
                    if (map.TryGetValue(cp, out int[]? grp))
                    {
                        for (int j = 0; j < grp.Length; j++)
                            expanded.Add(new CodePointRange(grp[j], grp[j]));
                    }
                }
            }
        }
        else
        {
            for (int i = 0; i < groups.Length; i++)
            {
                var grp = groups[i];
                bool any = false;
                for (int j = 0; j < grp.Length; j++)
                {
                    if (CodePointRangeOps.Contains(ranges, grp[j]))
                    {
                        any = true;
                        break;
                    }
                }
                if (any)
                {
                    for (int j = 0; j < grp.Length; j++)
                        expanded.Add(new CodePointRange(grp[j], grp[j]));
                }
            }
        }

        return CodePointRangeOps.Normalize(expanded);
    }

    // ---- Public Property Lookup API ----

    /// <summary>
    /// Resolves an ECMAScript Unicode property expression inside \p{...} or \P{...}.
    /// Returns either code-point ranges or (when unicodeSets=true and property is a property of strings) string property data.
    /// </summary>
    public static bool TryLookupProperty(
        string? propertyName,
        string valueName,
        bool unicodeSets,
        out CodePointRange[]? ranges,
        out StringPropertyData? stringProp)
    {
        var store = s_store.Value;
        ranges = null;
        stringProp = null;

        if (propertyName is null)
        {
            // Lone property name: Binary property, General_Category value, or (in v-mode) Property of Strings
            if (store.BinaryProperties.TryGetValue(valueName, out var binEntry))
            {
                ranges = DecodeEntry(store, binEntry);
                return true;
            }
            if (store.GeneralCategories.TryGetValue(valueName, out var gcEntry))
            {
                ranges = DecodeEntry(store, gcEntry);
                return true;
            }
            if (unicodeSets && store.StringProperties.TryGetValue(valueName, out var sp))
            {
                stringProp = sp;
                return true;
            }
            return false;
        }

        // Name=Value syntax per ECMA-262 Table 65:
        // General_Category / gc, Script / sc, Script_Extensions / scx
        if (propertyName is "General_Category" or "gc")
        {
            if (store.GeneralCategories.TryGetValue(valueName, out var entry))
            {
                ranges = DecodeEntry(store, entry);
                return true;
            }
            return false;
        }
        if (propertyName is "Script" or "sc")
        {
            if (store.Scripts.TryGetValue(valueName, out var entry))
            {
                ranges = DecodeEntry(store, entry);
                return true;
            }
            return false;
        }
        if (propertyName is "Script_Extensions" or "scx")
        {
            if (store.ScriptExtensions.TryGetValue(valueName, out var entry))
            {
                ranges = DecodeEntry(store, entry);
                return true;
            }
            return false;
        }

        return false;
    }

    /// <summary>
    /// Returns true if the given character can start an ECMAScript RegExpIdentifierName (ID_Start, $, _).
    /// </summary>
    public static bool IsIdentifierStart(int cp)
    {
        if (cp == '$' || cp == '_' || (uint)(cp - 'A') <= 25 || (uint)(cp - 'a') <= 25) return true;
        if (cp < 0x80) return false;
        if (TryLookupProperty(null, "ID_Start", false, out var ranges, out _) && ranges is not null)
            return CodePointRangeOps.Contains(ranges, cp);
        return false;
    }

    /// <summary>
    /// Returns true if the given character can continue an ECMAScript RegExpIdentifierName (ID_Continue, $, _, ZWNJ, ZWJ).
    /// </summary>
    public static bool IsIdentifierPart(int cp)
    {
        if (cp == '$' || cp == '_' || (uint)(cp - '0') <= 9 || (uint)(cp - 'A') <= 25 || (uint)(cp - 'a') <= 25) return true;
        if (cp < 0x80) return false;
        if (cp == 0x200C || cp == 0x200D) return true;
        if (TryLookupProperty(null, "ID_Continue", false, out var ranges, out _) && ranges is not null)
            return CodePointRangeOps.Contains(ranges, cp);
        return false;
    }
}
