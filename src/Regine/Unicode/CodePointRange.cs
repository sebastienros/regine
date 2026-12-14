using System.Runtime.CompilerServices;

namespace Regine.Unicode;

/// <summary>
/// Inclusive Unicode code point (or UTF-16 code unit) range [Start, End].
/// </summary>
public readonly record struct CodePointRange(int Start, int End) : IComparable<CodePointRange>
{
    public int Length => End - Start + 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int cp) => (uint)(cp - Start) <= (uint)(End - Start);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareTo(CodePointRange other) => Start.CompareTo(other.Start);

    public override string ToString() => Start == End ? $"U+{Start:X4}" : $"U+{Start:X4}-U+{End:X4}";
}

/// <summary>
/// Fast, canonicalized sorted-disjoint range algebra (Union, Intersect, Subtract, Complement, CaseFold).
/// </summary>
public static class CodePointRangeOps
{
    public const int MaxBmp = 0xFFFF;
    public const int MaxUnicode = 0x10FFFF;

    public static CodePointRange[] Normalize(List<CodePointRange> input)
    {
        int count = input.Count;
        if (count == 0) return [];
        if (count == 1) return [input[0]];

        input.Sort();
        var result = new List<CodePointRange>(count);
        int curStart = input[0].Start;
        int curEnd = input[0].End;

        for (int i = 1; i < count; i++)
        {
            var r = input[i];
            if (r.Start <= curEnd + 1)
            {
                if (r.End > curEnd) curEnd = r.End;
            }
            else
            {
                result.Add(new CodePointRange(curStart, curEnd));
                curStart = r.Start;
                curEnd = r.End;
            }
        }
        result.Add(new CodePointRange(curStart, curEnd));
        return result.ToArray();
    }

    public static CodePointRange[] Union(ReadOnlySpan<CodePointRange> a, ReadOnlySpan<CodePointRange> b)
    {
        if (a.IsEmpty) return b.ToArray();
        if (b.IsEmpty) return a.ToArray();

        var list = new List<CodePointRange>(a.Length + b.Length);
        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            if (a[ia].Start <= b[ib].Start) AppendMerged(list, a[ia++]);
            else AppendMerged(list, b[ib++]);
        }
        while (ia < a.Length) AppendMerged(list, a[ia++]);
        while (ib < b.Length) AppendMerged(list, b[ib++]);
        return list.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendMerged(List<CodePointRange> list, CodePointRange r)
    {
        int last = list.Count - 1;
        if (last >= 0 && r.Start <= list[last].End + 1)
        {
            if (r.End > list[last].End)
                list[last] = new CodePointRange(list[last].Start, r.End);
        }
        else
        {
            list.Add(r);
        }
    }

    public static CodePointRange[] Intersect(ReadOnlySpan<CodePointRange> a, ReadOnlySpan<CodePointRange> b)
    {
        if (a.IsEmpty || b.IsEmpty) return [];

        var list = new List<CodePointRange>(Math.Min(a.Length, b.Length));
        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            int s = Math.Max(a[ia].Start, b[ib].Start);
            int e = Math.Min(a[ia].End, b[ib].End);
            if (s <= e) list.Add(new CodePointRange(s, e));
            if (a[ia].End < b[ib].End) ia++;
            else ib++;
        }
        return list.ToArray();
    }

    public static CodePointRange[] Subtract(ReadOnlySpan<CodePointRange> a, ReadOnlySpan<CodePointRange> b)
    {
        if (a.IsEmpty) return [];
        if (b.IsEmpty) return a.ToArray();

        var list = new List<CodePointRange>(a.Length);
        int ib = 0;
        for (int ia = 0; ia < a.Length; ia++)
        {
            int curStart = a[ia].Start;
            int curEnd = a[ia].End;

            while (ib < b.Length && b[ib].End < curStart) ib++;

            int j = ib;
            while (j < b.Length && b[j].Start <= curEnd)
            {
                if (b[j].Start > curStart)
                {
                    list.Add(new CodePointRange(curStart, b[j].Start - 1));
                }
                if (b[j].End >= curEnd)
                {
                    curStart = curEnd + 1;
                    break;
                }
                curStart = b[j].End + 1;
                j++;
            }
            if (curStart <= curEnd)
            {
                list.Add(new CodePointRange(curStart, curEnd));
            }
        }
        return list.ToArray();
    }

    public static CodePointRange[] Complement(ReadOnlySpan<CodePointRange> ranges, int maxCodePoint)
    {
        if (ranges.IsEmpty) return [new CodePointRange(0, maxCodePoint)];

        var list = new List<CodePointRange>(ranges.Length + 1);
        int cur = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            int s = ranges[i].Start;
            int e = ranges[i].End;
            if (s > cur) list.Add(new CodePointRange(cur, s - 1));
            cur = e + 1;
            if (cur > maxCodePoint) break;
        }
        if (cur <= maxCodePoint) list.Add(new CodePointRange(cur, maxCodePoint));
        return list.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Contains(ReadOnlySpan<CodePointRange> ranges, int cp)
    {
        int len = ranges.Length;
        if (len == 0) return false;
        if (len <= 4)
        {
            for (int i = 0; i < len; i++)
            {
                if ((uint)(cp - ranges[i].Start) <= (uint)(ranges[i].End - ranges[i].Start))
                    return true;
            }
            return false;
        }

        int lo = 0, hi = len - 1;
        while (lo <= hi)
        {
            int mid = (int)((uint)(lo + hi) >> 1);
            var r = ranges[mid];
            if (cp < r.Start) hi = mid - 1;
            else if (cp > r.End) lo = mid + 1;
            else return true;
        }
        return false;
    }

    public static bool IsAsciiOnly(ReadOnlySpan<CodePointRange> ranges)
    {
        return ranges.Length == 0 || ranges[^1].End <= 0x7F;
    }

    public static bool IsBmpOnly(ReadOnlySpan<CodePointRange> ranges)
    {
        return ranges.Length == 0 || ranges[^1].End <= 0xFFFF;
    }

    public static bool HasAstral(ReadOnlySpan<CodePointRange> ranges)
    {
        return ranges.Length > 0 && ranges[^1].End > 0xFFFF;
    }

    public static int TotalCount(ReadOnlySpan<CodePointRange> ranges)
    {
        int total = 0;
        for (int i = 0; i < ranges.Length; i++) total += ranges[i].Length;
        return total;
    }

    public static void BuildAsciiBitmap(ReadOnlySpan<CodePointRange> ranges, out ulong lo, out ulong hi)
    {
        lo = 0;
        hi = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            int s = ranges[i].Start;
            if (s > 127) break;
            int e = Math.Min(ranges[i].End, 127);
            for (int c = s; c <= e; c++)
            {
                if (c < 64) lo |= 1UL << c;
                else hi |= 1UL << (c - 64);
            }
        }
    }

    /// <summary>
    /// Extracts up to <paramref name="maxChars"/> distinct BMP characters if the ranges represent a small BMP set.
    /// </summary>
    public static bool TryExtractSmallBmpChars(ReadOnlySpan<CodePointRange> ranges, int maxChars, out char[] chars)
    {
        if (!IsBmpOnly(ranges))
        {
            chars = [];
            return false;
        }
        int total = TotalCount(ranges);
        if (total > maxChars)
        {
            chars = [];
            return false;
        }
        chars = new char[total];
        int idx = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            for (int c = ranges[i].Start; c <= ranges[i].End; c++)
                chars[idx++] = (char)c;
        }
        return true;
    }

    public static bool AreDisjoint(ReadOnlySpan<CodePointRange> a, ReadOnlySpan<CodePointRange> b)
    {
        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            if (a[ia].End < b[ib].Start) ia++;
            else if (b[ib].End < a[ia].Start) ib++;
            else return false;
        }
        return true;
    }

    public static bool SequenceEqual(ReadOnlySpan<CodePointRange> a, ReadOnlySpan<CodePointRange> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }
}
