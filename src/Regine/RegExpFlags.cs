namespace Regine;

/// <summary>
/// ECMAScript / V8 RegExp flags (ES2025).
/// </summary>
[Flags]
public enum RegExpFlags : byte
{
    None = 0,
    Global = 1 << 0,      // g
    IgnoreCase = 1 << 1,  // i
    Multiline = 1 << 2,   // m
    Sticky = 1 << 3,      // y
    Unicode = 1 << 4,     // u
    DotAll = 1 << 5,      // s
    HasIndices = 1 << 6,  // d
    UnicodeSets = 1 << 7, // v
}

public static class RegExpFlagsExtensions
{
    public static RegExpFlags Parse(ReadOnlySpan<char> flags)
    {
        RegExpFlags result = RegExpFlags.None;
        for (int i = 0; i < flags.Length; i++)
        {
            RegExpFlags bit = flags[i] switch
            {
                'd' => RegExpFlags.HasIndices,
                'g' => RegExpFlags.Global,
                'i' => RegExpFlags.IgnoreCase,
                'm' => RegExpFlags.Multiline,
                's' => RegExpFlags.DotAll,
                'u' => RegExpFlags.Unicode,
                'v' => RegExpFlags.UnicodeSets,
                'y' => RegExpFlags.Sticky,
                _ => throw new RegExpSyntaxException($"Invalid regular expression flag '{flags[i]}'.")
            };

            if ((result & bit) != 0)
            {
                throw new RegExpSyntaxException($"Duplicate regular expression flag '{flags[i]}'.");
            }

            result |= bit;
        }

        if ((result & (RegExpFlags.Unicode | RegExpFlags.UnicodeSets)) == (RegExpFlags.Unicode | RegExpFlags.UnicodeSets))
        {
            throw new RegExpSyntaxException("Flags 'u' and 'v' cannot be used together.");
        }

        return result;
    }

    public static string ToCanonicalString(this RegExpFlags flags)
    {
        Span<char> buf = stackalloc char[8];
        int len = 0;
        // Canonical alphabetical order per ECMA-262: d, g, i, m, s, u, v, y
        if ((flags & RegExpFlags.HasIndices) != 0) buf[len++] = 'd';
        if ((flags & RegExpFlags.Global) != 0) buf[len++] = 'g';
        if ((flags & RegExpFlags.IgnoreCase) != 0) buf[len++] = 'i';
        if ((flags & RegExpFlags.Multiline) != 0) buf[len++] = 'm';
        if ((flags & RegExpFlags.DotAll) != 0) buf[len++] = 's';
        if ((flags & RegExpFlags.Unicode) != 0) buf[len++] = 'u';
        if ((flags & RegExpFlags.UnicodeSets) != 0) buf[len++] = 'v';
        if ((flags & RegExpFlags.Sticky) != 0) buf[len++] = 'y';
        return buf.Slice(0, len).ToString();
    }

    public static bool IsUnicodeMode(this RegExpFlags flags) =>
        (flags & (RegExpFlags.Unicode | RegExpFlags.UnicodeSets)) != 0;
}
