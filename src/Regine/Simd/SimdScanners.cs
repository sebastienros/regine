using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if !NETSTANDARD2_0
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif
using Regine.Unicode;

namespace Regine.Simd;

/// <summary>
/// Hardware-accelerated SIMD (AVX2/Vector256/Vector128 + lazy SearchValues) scanning &amp; comparison primitives
/// tailored for ECMAScript UTF-16 matching on .NET 10 / .NET 11, with fast scalar/word fallbacks on netstandard2.0.
/// </summary>
public static class SimdScanners
{
#if !NETSTANDARD2_0
    public static readonly SearchValues<char> AsciiWordSearchValues =
        SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz");

    public static readonly SearchValues<char> LineTerminatorSearchValues =
        SearchValues.Create("\n\r\u2028\u2029");

    public static readonly SearchValues<char> AsciiWhiteSpaceSearchValues =
        SearchValues.Create("\t\n\v\f\r ");

    public static readonly SearchValues<char> FullWhiteSpaceSearchValues =
        SearchValues.Create("\t\n\v\f\r \u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF");
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfLineTerminator(ReadOnlySpan<char> span)
    {
#if !NETSTANDARD2_0
        return span.IndexOfAny(LineTerminatorSearchValues);
#else
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        for (int i = 0; i < len; i++)
        {
            char c = Unsafe.Add(ref r, i);
            if (c == '\n' || c == '\r' || c == '\u2028' || c == '\u2029') return i;
        }
        return -1;
#endif
    }

    public sealed class AsciiIgnoreCaseLiteral
    {
        public readonly string Original;
        public readonly char[] Lowered;
        public readonly char[] Mask;
        public readonly ushort FirstMask;
        public readonly ushort FirstLower;
        public readonly ushort LastMask;
        public readonly ushort LastLower;
        public readonly int Length;

        public AsciiIgnoreCaseLiteral(string text)
        {
            Original = text;
            Length = text.Length;
            Lowered = new char[text.Length];
            Mask = new char[text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((uint)((c | 0x20) - 'a') <= 25)
                {
                    Mask[i] = (char)0x0020;
                    Lowered[i] = (char)(c | 0x20);
                }
                else
                {
                    Mask[i] = (char)0x0000;
                    Lowered[i] = c;
                }
            }
            if (text.Length > 0)
            {
                FirstMask = Mask[0];
                FirstLower = Lowered[0];
                LastMask = Mask[^1];
                LastLower = Lowered[^1];
            }
        }
    }

    /// <summary>
    /// General BMP case-insensitive literal supporting BOTH /i and /ui (including 's'/'k' Unicode foldings
    /// and non-ASCII scripts like Cyrillic, Greek, Latin-Extended) via 2-anchor AVX2 SIMD!
    /// </summary>
    public sealed class UnicodeIgnoreCaseLiteral
    {
        public readonly string Original;
        public readonly int Length;
        public readonly bool UnicodeMode;
        public readonly AsciiIgnoreCaseLiteral? PureAscii;

        // Anchor A (always present if Length >= 1)
        public readonly int AnchorAOff;
        public readonly byte AnchorAKind; // 1 = exact char, 2 = bit-fold (v|mask)==low, 3 = 2-char (v==c0|v==c1), 4 = 3-char
        public readonly ushort AnchorAC0, AnchorAC1, AnchorAC2;

        // Anchor B (present if Length >= 2, distinct offset from AnchorAOff)
        public readonly int AnchorBOff;
        public readonly byte AnchorBKind;
        public readonly ushort AnchorBC0, AnchorBC1, AnchorBC2;

        public UnicodeIgnoreCaseLiteral(string text, bool unicodeMode)
        {
            Original = text;
            Length = text.Length;
            UnicodeMode = unicodeMode;

            if (CanUseAsciiIgnoreCase(text, unicodeMode))
            {
                PureAscii = new AsciiIgnoreCaseLiteral(text);
            }

            if (text.Length == 0) return;

            // Score every character position to pick the two best (rarest / fewest fold variants) AVX2 anchors!
            int bestA = 0;
            int bestAScore = int.MaxValue;
            int bestB = -1;
            int bestBScore = int.MaxValue;

            for (int i = 0; i < text.Length; i++)
            {
                int score = ScoreAnchorChar(text[i], unicodeMode);
                if (score < bestAScore)
                {
                    bestB = bestA;
                    bestBScore = bestAScore;
                    bestA = i;
                    bestAScore = score;
                }
                else if (i != bestA && score < bestBScore)
                {
                    bestB = i;
                    bestBScore = score;
                }
            }

            if (text.Length == 1) bestB = -1;
            else if (bestB < 0) bestB = bestA == 0 ? text.Length - 1 : 0;

            AnchorAOff = bestA;
            ClassifyAnchor(text[bestA], unicodeMode, out AnchorAKind, out AnchorAC0, out AnchorAC1, out AnchorAC2);

            if (bestB >= 0)
            {
                AnchorBOff = bestB;
                ClassifyAnchor(text[bestB], unicodeMode, out AnchorBKind, out AnchorBC0, out AnchorBC1, out AnchorBC2);
            }
        }

        private static int ScoreAnchorChar(char c, bool unicodeMode)
        {
            var eq = UnicodeData.GetCaseFoldEquivalents(c, unicodeMode);
            int count = eq.IsEmpty ? 1 : eq.Length;
            if (count > 3) return 10000 + count;
            if (count == 3) return 5000; // Avoid 's'/'k' under /ui whenever ANY other char exists!
            if (count == 1)
            {
                if (c == ' ') return 400; // Spaces are very common in English text
                return 50; // Punctuation / digits / CJK are super selective!
            }
            // 2-case letters: rank English vowels/common letters higher (worse) than rare consonants!
            char low = (char)(c | 0x20);
            int freq = low switch
            {
                'e' => 350, 't' => 320, 'a' => 310, 'o' => 300, 'i' => 290, 'n' => 280, 'r' => 270,
                'h' => 240, 'l' => 220, 'd' => 210, 'c' => 190, 'u' => 185, 'm' => 180, 'w' => 160,
                'f' => 155, 'g' => 150, 'y' => 145, 'p' => 140, 'b' => 130, 'v' => 110, 'x' => 90,
                'j' => 85, 'q' => 80, 'z' => 75,
                _ => 120 // Non-ASCII letters (Cyrillic, Greek, etc.)
            };
            // Prefer single-bit foldable letters slightly (2 instructions vs 3)
            ushort c0 = (ushort)eq[0];
            ushort c1 = (ushort)eq[1];
            ushort diff = (ushort)(c0 ^ c1);
            bool bitFold = diff != 0 && (diff & (diff - 1)) == 0 && (c0 & diff) == 0;
            return freq + (bitFold ? 0 : 15);
        }

        private static void ClassifyAnchor(char c, bool unicodeMode, out byte kind, out ushort c0, out ushort c1, out ushort c2)
        {
            var eq = UnicodeData.GetCaseFoldEquivalents(c, unicodeMode);
            if (eq.IsEmpty || eq.Length == 1)
            {
                kind = 1;
                c0 = c;
                c1 = c;
                c2 = c;
                return;
            }
            if (eq.Length == 2)
            {
                ushort a = (ushort)Math.Min(eq[0], eq[1]);
                ushort b = (ushort)Math.Max(eq[0], eq[1]);
                ushort diff = (ushort)(a ^ b);
                if (diff != 0 && (diff & (diff - 1)) == 0 && (a & diff) == 0)
                {
                    kind = 2; // (v | c0) == c1
                    c0 = diff;
                    c1 = b;
                    c2 = 0;
                    return;
                }
                kind = 3; // v == c0 || v == c1
                c0 = a;
                c1 = b;
                c2 = 0;
                return;
            }
            if (eq.Length == 3)
            {
                kind = 4;
                c0 = (ushort)eq[0];
                c1 = (ushort)eq[1];
                c2 = (ushort)eq[2];
                return;
            }
            // Fallback (>3 equivalents — ultra rare): signal unsupported fast anchor
            kind = 0;
            c0 = c1 = c2 = 0;
        }
    }

    public static bool CanUseUnicodeIgnoreCaseFast(string text, bool unicodeMode)
    {
        if (text.Length == 0) return false;
        int fastAnchors = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsSurrogate(c)) return false;
            var eq = UnicodeData.GetCaseFoldEquivalents(c, unicodeMode);
            for (int k = 0; k < eq.Length; k++)
                if (eq[k] > 0xFFFF) return false;
            if (eq.Length <= 3) fastAnchors++;
        }
        return text.Length == 1 ? fastAnchors == 1 : fastAnchors >= 2;
    }

    /// <summary>
    /// 2-anchor AVX2 case-sensitive literal search: avoids Span.IndexOf's single-first-char collision
    /// on common-prefix needles like "aei", "the", "ing" by checking both first and last char in 32-char AVX2!
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfLiteralFast(ReadOnlySpan<char> haystack, string needle)
    {
        int nLen = needle.Length;
        int hLen = haystack.Length;
        if (nLen == 0) return 0;
        if (nLen > hLen) return -1;
        if (nLen == 1) return haystack.IndexOf(needle[0]);

#if !NETSTANDARD2_0
        if (Avx2.IsSupported && hLen - nLen >= 32)
        {
            ref char hRef = ref MemoryMarshal.GetReference(haystack);
            int lastStart = hLen - nLen;
            int lastOff = nLen - 1;
            var vFirst = Vector256.Create((ushort)needle[0]);
            var vLast = Vector256.Create((ushort)needle[lastOff]);
            int i = 0;
            int vecLimit32 = lastStart - 31;

            while (i <= vecLimit32)
            {
                var eq0 = Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i))), vFirst)
                        & Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + lastOff))), vLast);
                var eq1 = Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16))), vFirst)
                        & Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16 + lastOff))), vLast);

                if ((uint)Avx2.MoveMask((eq0 | eq1).AsByte()) != 0)
                {
                    uint m0 = (uint)Avx2.MoveMask(eq0.AsByte());
                    while (m0 != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount(m0) >> 1;
                        int cand = i + lane;
                        if (nLen == 2 || EqualsLiteralAt(ref hRef, cand, needle))
                            return cand;
                        m0 &= ~(3u << (lane << 1));
                    }
                    uint m1 = (uint)Avx2.MoveMask(eq1.AsByte());
                    while (m1 != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount(m1) >> 1;
                        int cand = i + 16 + lane;
                        if (nLen == 2 || EqualsLiteralAt(ref hRef, cand, needle))
                            return cand;
                        m1 &= ~(3u << (lane << 1));
                    }
                }
                i += 32;
            }

            int rel = haystack.Slice(i).IndexOf(needle.AsSpan());
            return rel < 0 ? -1 : i + rel;
        }
#endif

        return haystack.IndexOf(needle.AsSpan());
    }

    public static int IndexOfIgnoreCaseUnicode(ReadOnlySpan<char> haystack, UnicodeIgnoreCaseLiteral needle)
    {
        if (needle.PureAscii is not null)
            return IndexOfIgnoreCaseAscii(haystack, needle.PureAscii);

        int nLen = needle.Length;
        int hLen = haystack.Length;
        if (nLen == 0) return 0;
        if (nLen > hLen) return -1;

        if (nLen == 1)
        {
            return needle.AnchorAKind switch
            {
                1 => haystack.IndexOf((char)needle.AnchorAC0),
                2 => haystack.IndexOfAny((char)(needle.AnchorAC1 ^ needle.AnchorAC0), (char)needle.AnchorAC1),
                3 => haystack.IndexOfAny((char)needle.AnchorAC0, (char)needle.AnchorAC1),
                4 => haystack.IndexOfAny((char)needle.AnchorAC0, (char)needle.AnchorAC1, (char)needle.AnchorAC2),
                _ => IndexOfIgnoreCaseScalar(haystack, needle),
            };
        }

        ref char hRef = ref MemoryMarshal.GetReference(haystack);
        int lastStart = hLen - nLen;
        int i = 0;

#if !NETSTANDARD2_0
        int offA = needle.AnchorAOff;
        int offB = needle.AnchorBOff;
        byte kindA = needle.AnchorAKind;
        byte kindB = needle.AnchorBKind;

        if (Avx2.IsSupported && kindA != 0 && kindB != 0 && lastStart >= 16)
        {
            var va0 = Vector256.Create(needle.AnchorAC0);
            var va1 = Vector256.Create(needle.AnchorAC1);
            var va2 = Vector256.Create(needle.AnchorAC2);
            var vb0 = Vector256.Create(needle.AnchorBC0);
            var vb1 = Vector256.Create(needle.AnchorBC1);
            var vb2 = Vector256.Create(needle.AnchorBC2);

            int vecLimit = lastStart - 15;
            while (i <= vecLimit)
            {
                var vA = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + offA)));
                var eqA = kindA switch
                {
                    1 => Vector256.Equals(vA, va0),
                    2 => Vector256.Equals(vA | va0, va1),
                    3 => Vector256.Equals(vA, va0) | Vector256.Equals(vA, va1),
                    _ => Vector256.Equals(vA, va0) | Vector256.Equals(vA, va1) | Vector256.Equals(vA, va2),
                };

                var vB = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + offB)));
                var eqB = kindB switch
                {
                    1 => Vector256.Equals(vB, vb0),
                    2 => Vector256.Equals(vB | vb0, vb1),
                    3 => Vector256.Equals(vB, vb0) | Vector256.Equals(vB, vb1),
                    _ => Vector256.Equals(vB, vb0) | Vector256.Equals(vB, vb1) | Vector256.Equals(vB, vb2),
                };

                uint bits = (uint)Avx2.MoveMask((eqA & eqB).AsByte());
                if (bits != 0)
                {
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(bits) >> 1;
                        int cand = i + lane;
                        if (EqualsUnicodeIgnoreCaseAt(ref hRef, hLen, cand, needle.Original, needle.UnicodeMode))
                            return cand;
                        bits &= ~(3u << (lane << 1));
                    } while (bits != 0);
                }
                i += 16;
            }
        }
#endif

        for (; i <= lastStart; i++)
        {
            if (EqualsUnicodeIgnoreCaseAt(ref hRef, hLen, i, needle.Original, needle.UnicodeMode))
                return i;
        }
        return -1;
    }

    private static int IndexOfIgnoreCaseScalar(ReadOnlySpan<char> haystack, UnicodeIgnoreCaseLiteral needle)
    {
        ref char hRef = ref MemoryMarshal.GetReference(haystack);
        int hLen = haystack.Length;
        int lastStart = hLen - needle.Length;
        for (int i = 0; i <= lastStart; i++)
        {
            if (EqualsUnicodeIgnoreCaseAt(ref hRef, hLen, i, needle.Original, needle.UnicodeMode))
                return i;
        }
        return -1;
    }

    public static bool CanUseAsciiIgnoreCase(string text, bool unicodeMode)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c > 0x7F) return false;
            if (unicodeMode)
            {
                char low = (char)(c | 0x20);
                if (low == 's' || low == 'k') return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsLiteralAt(ref char textStart, int pos, string literal)
    {
        int len = literal.Length;
        ref char src = ref Unsafe.Add(ref textStart, pos);
        ref char pat = ref MemoryMarshal.GetReference(literal.AsSpan());

        if (len == 1) return src == pat;
        if (len == 2) return Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref src)) == Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref pat));
        if (len == 4) return Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref src)) == Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref pat));
        if (len == 3)
        {
            return Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref src)) == Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref pat))
                && Unsafe.Add(ref src, 2) == Unsafe.Add(ref pat, 2);
        }
#if !NETSTANDARD2_0
        return MemoryMarshal.CreateReadOnlySpan(ref src, len).SequenceEqual(literal.AsSpan());
#else
        int i = 0;
        while (i + 4 <= len)
        {
            if (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref src, i))) !=
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref pat, i))))
                return false;
            i += 4;
        }
        while (i < len)
        {
            if (Unsafe.Add(ref src, i) != Unsafe.Add(ref pat, i)) return false;
            i++;
        }
        return true;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsAsciiIgnoreCaseAt(ref char textStart, int pos, AsciiIgnoreCaseLiteral lit)
    {
        int len = lit.Length;
        ref char src = ref Unsafe.Add(ref textStart, pos);
        ref char low = ref Polyfill.GetArrayDataReference(lit.Lowered);
        ref char mask = ref Polyfill.GetArrayDataReference(lit.Mask);

        int i = 0;
#if !NETSTANDARD2_0
        if (Vector256.IsHardwareAccelerated && len >= 16)
        {
            while (i + 16 <= len)
            {
                var vSrc = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                var vMask = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref mask, i)));
                var vLow = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref low, i)));
                if ((vSrc | vMask) != vLow) return false;
                i += 16;
            }
        }
        if (Vector128.IsHardwareAccelerated && i + 8 <= len)
        {
            var vSrc = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
            var vMask = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref mask, i)));
            var vLow = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref low, i)));
            if ((vSrc | vMask) != vLow) return false;
            i += 8;
        }
#endif
        while (i + 4 <= len)
        {
            ulong s = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref src, i)));
            ulong m = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref mask, i)));
            ulong l = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref low, i)));
            if ((s | m) != l) return false;
            i += 4;
        }
        if (i + 2 <= len)
        {
            uint s = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref src, i)));
            uint m = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref mask, i)));
            uint l = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref low, i)));
            if ((s | m) != l) return false;
            i += 2;
        }
        if (i < len)
        {
            if ((Unsafe.Add(ref src, i) | Unsafe.Add(ref mask, i)) != Unsafe.Add(ref low, i)) return false;
        }
        return true;
    }

    public static bool EqualsUnicodeIgnoreCaseAt(ref char textStart, int textLen, int pos, string literal, bool unicodeMode)
    {
        if (pos + literal.Length > textLen) return false;
        if (!unicodeMode)
        {
            for (int i = 0; i < literal.Length; i++)
            {
                char a = Unsafe.Add(ref textStart, pos + i);
                char b = literal[i];
                if (a != b && UnicodeData.CanonicalizeLegacy(a) != UnicodeData.CanonicalizeLegacy(b))
                    return false;
            }
            return true;
        }

        int ti = pos;
        int pi = 0;
        while (pi < literal.Length)
        {
            if (ti >= textLen) return false;
            int pcp = literal[pi++];
            if (char.IsHighSurrogate((char)pcp) && pi < literal.Length && char.IsLowSurrogate(literal[pi]))
            {
                pcp = 0x10000 + ((pcp - 0xD800) << 10) + (literal[pi++] - 0xDC00);
            }

            int tcp = Unsafe.Add(ref textStart, ti++);
            if (char.IsHighSurrogate((char)tcp) && ti < textLen && char.IsLowSurrogate(Unsafe.Add(ref textStart, ti)))
            {
                tcp = 0x10000 + ((tcp - 0xD800) << 10) + (Unsafe.Add(ref textStart, ti++) - 0xDC00);
            }

            if (pcp != tcp && UnicodeData.CanonicalizeUnicode(pcp) != UnicodeData.CanonicalizeUnicode(tcp))
                return false;
        }
        return true;
    }

    public static int IndexOfIgnoreCaseAscii(ReadOnlySpan<char> haystack, AsciiIgnoreCaseLiteral needle)
    {
        int nLen = needle.Length;
        int hLen = haystack.Length;
        if (nLen == 0) return 0;
        if (nLen > hLen) return -1;

        if (nLen == 1)
        {
            if (needle.FirstMask == 0)
                return haystack.IndexOf((char)needle.FirstLower);
            return haystack.IndexOfAny((char)(needle.FirstLower - 32), (char)needle.FirstLower);
        }

        ref char hRef = ref MemoryMarshal.GetReference(haystack);
        int lastStart = hLen - nLen;
        int lastOffset = nLen - 1;
        ushort fMask = needle.FirstMask;
        ushort fLow = needle.FirstLower;
        ushort lMask = needle.LastMask;
        ushort lLow = needle.LastLower;

        int i = 0;
#if !NETSTANDARD2_0
        if (Avx2.IsSupported && lastStart >= 32)
        {
            var vfMask = Vector256.Create(fMask);
            var vfLow = Vector256.Create(fLow);
            var vlMask = Vector256.Create(lMask);
            var vlLow = Vector256.Create(lLow);
            int vecLimit32 = lastStart - 31;

            while (i <= vecLimit32)
            {
                var eq0 = Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i))) | vfMask, vfLow)
                        & Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + lastOffset))) | vlMask, vlLow);
                var eq1 = Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16))) | vfMask, vfLow)
                        & Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16 + lastOffset))) | vlMask, vlLow);

                if ((uint)Avx2.MoveMask((eq0 | eq1).AsByte()) != 0)
                {
                    uint m0 = (uint)Avx2.MoveMask(eq0.AsByte());
                    while (m0 != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount(m0) >> 1;
                        int candidate = i + lane;
                        if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, candidate, needle))
                            return candidate;
                        m0 &= ~(3u << (lane << 1));
                    }
                    uint m1 = (uint)Avx2.MoveMask(eq1.AsByte());
                    while (m1 != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount(m1) >> 1;
                        int candidate = i + 16 + lane;
                        if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, candidate, needle))
                            return candidate;
                        m1 &= ~(3u << (lane << 1));
                    }
                }
                i += 32;
            }
        }
        if (Avx2.IsSupported && i <= lastStart - 15)
        {
            var vfMask = Vector256.Create(fMask);
            var vfLow = Vector256.Create(fLow);
            var vlMask = Vector256.Create(lMask);
            var vlLow = Vector256.Create(lLow);
            int vecLimit = lastStart - 15;

            while (i <= vecLimit)
            {
                var vFirst = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i)));
                var vLast = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + lastOffset)));
                var eq = Vector256.Equals(vFirst | vfMask, vfLow) & Vector256.Equals(vLast | vlMask, vlLow);
                uint bits = (uint)Avx2.MoveMask(eq.AsByte());
                if (bits != 0)
                {
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(bits) >> 1;
                        int candidate = i + lane;
                        if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, candidate, needle))
                            return candidate;
                        bits &= ~(3u << (lane << 1));
                    } while (bits != 0);
                }
                i += 16;
            }
        }
        else if (Vector128.IsHardwareAccelerated && lastStart >= 8)
        {
            var vfMask = Vector128.Create(fMask);
            var vfLow = Vector128.Create(fLow);
            var vlMask = Vector128.Create(lMask);
            var vlLow = Vector128.Create(lLow);
            int vecLimit = lastStart - 7;

            while (i <= vecLimit)
            {
                var vFirst = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i)));
                var vLast = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + lastOffset)));
                var eq = Vector128.Equals(vFirst | vfMask, vfLow) & Vector128.Equals(vLast | vlMask, vlLow);
                uint bits = eq.ExtractMostSignificantBits();
                if (bits != 0)
                {
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(bits);
                        int candidate = i + lane;
                        if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, candidate, needle))
                            return candidate;
                        bits &= bits - 1;
                    } while (bits != 0);
                }
                i += 8;
            }
        }
#endif

        for (; i <= lastStart; i++)
        {
            if ((Unsafe.Add(ref hRef, i) | fMask) == fLow &&
                (Unsafe.Add(ref hRef, i + lastOffset) | lMask) == lLow)
            {
                if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, i, needle))
                    return i;
            }
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfAsciiLetter(ReadOnlySpan<char> span)
    {
        int len = span.Length;
        ref char src = ref MemoryMarshal.GetReference(span);
        int i = 0;

#if !NETSTANDARD2_0
        if (Avx2.IsSupported && len >= 16)
        {
            var vOr = Vector256.Create((ushort)0x0020);
            var vSub = Vector256.Create((ushort)'a');
            var vMax = Vector256.Create((ushort)25);
            int vecLimit = len - 16;
            while (i <= vecLimit)
            {
                var v = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                var shifted = (v | vOr) - vSub;
                var match = Vector256.LessThanOrEqual(shifted, vMax);
                uint bits = (uint)Avx2.MoveMask(match.AsByte());
                if (bits != 0) return i + (BitOperations.TrailingZeroCount(bits) >> 1);
                i += 16;
            }
        }
#endif

        for (; i < len; i++)
        {
            if ((uint)((Unsafe.Add(ref src, i) | 0x20) - 'a') <= 25) return i;
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptAsciiLetter(ReadOnlySpan<char> span)
    {
        int len = span.Length;
        ref char src = ref MemoryMarshal.GetReference(span);
        int i = 0;

        int shortEnd = Math.Min(len, 8);
        for (; i < shortEnd; i++)
        {
            if ((uint)((Unsafe.Add(ref src, i) | 0x20) - 'a') > 25) return i;
        }

#if !NETSTANDARD2_0
        if (Avx2.IsSupported && len - i >= 16)
        {
            var vOr = Vector256.Create((ushort)0x0020);
            var vSub = Vector256.Create((ushort)'a');
            var vMax = Vector256.Create((ushort)25);
            int vecLimit = len - 16;
            while (i <= vecLimit)
            {
                var v = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                var shifted = (v | vOr) - vSub;
                var nonMatch = Vector256.GreaterThan(shifted, vMax);
                uint bits = (uint)Avx2.MoveMask(nonMatch.AsByte());
                if (bits != 0) return i + (BitOperations.TrailingZeroCount(bits) >> 1);
                i += 16;
            }
        }
#endif

        for (; i < len; i++)
        {
            if ((uint)((Unsafe.Add(ref src, i) | 0x20) - 'a') > 25) return i;
        }
        return -1;
    }

    /// <summary>
    /// AVX2 SIMD fast-skip for BMP non-ASCII character classes (e.g., \p{Script=Greek}, \p{Script=Han}, \P{ASCII}):
    /// blasts past all chars &lt; minChar at 16 UTF-16 chars per cycle!
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfCharGreaterOrEqual(ReadOnlySpan<char> span, ushort minChar)
    {
        int len = span.Length;
        ref char src = ref MemoryMarshal.GetReference(span);
        int i = 0;

#if !NETSTANDARD2_0
        if (Avx2.IsSupported && len >= 16)
        {
            var vMin = Vector256.Create(minChar);
            int vecLimit = len - 16;
            while (i <= vecLimit)
            {
                var v = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                uint bits = (uint)Avx2.MoveMask(Vector256.GreaterThanOrEqual(v, vMin).AsByte());
                if (bits != 0) return i + (BitOperations.TrailingZeroCount(bits) >> 1);
                i += 16;
            }
        }
        else if (Vector128.IsHardwareAccelerated && len >= 8)
        {
            var vMin = Vector128.Create(minChar);
            int vecLimit = len - 8;
            while (i <= vecLimit)
            {
                var v = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                uint bits = Vector128.GreaterThanOrEqual(v, vMin).ExtractMostSignificantBits();
                if (bits != 0) return i + BitOperations.TrailingZeroCount(bits);
                i += 8;
            }
        }
#endif

        for (; i < len; i++)
        {
            if (Unsafe.Add(ref src, i) >= minChar) return i;
        }
        return -1;
    }

    /// <summary>
    /// Ultra-fast AVX2 scan for ECMAScript whitespace (\s): treats any char in [0x21..0x9F] as instant non-whitespace!
    /// For [^\s]* loops in URLs/tokens, checks 16 chars/cycle via `(v &gt; 0x20) &amp; (v &lt; 0xA0)`!
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountNonWhiteSpacePrefix(ReadOnlySpan<char> span)
    {
        int len = span.Length;
        ref char src = ref MemoryMarshal.GetReference(span);
        int i = 0;

        // Fast scalar prefix (handles 1..15 char tokens with zero SIMD setup overhead!)
        int scalarEnd = Math.Min(len, 16);
        for (; i < scalarEnd; i++)
        {
            char c = Unsafe.Add(ref src, i);
            if ((uint)(c - 0x21) <= (0x9F - 0x21)) continue; // Fast non-whitespace ASCII!
            if (UnicodeData.IsWhiteSpace(c)) return i;
        }
        if (i == len) return len;

#if !NETSTANDARD2_0
        if (Vector256.IsHardwareAccelerated && len - i >= 16)
        {
            var vSub = Vector256.Create((ushort)0x21);
            var vRange = Vector256.Create((ushort)(0x9F - 0x21));
            int vecLimit = len - 16;
            while (i <= vecLimit)
            {
                var v = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                // Safe fast printable ASCII/Latin1 non-ws: (ushort)(v - 0x21) <= 0x7E
                var nonSafe = Vector256.GreaterThan(v - vSub, vRange);
                uint bits = nonSafe.ExtractMostSignificantBits();
                if (bits != 0)
                {
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(bits);
                        if (UnicodeData.IsWhiteSpace(Unsafe.Add(ref src, i + lane)))
                            return i + lane;
                        bits &= bits - 1;
                    } while (bits != 0);
                }
                i += 16;
            }
        }
#endif

        for (; i < len; i++)
        {
            char c = Unsafe.Add(ref src, i);
            if ((uint)(c - 0x21) <= (0x9F - 0x21)) continue;
            if (UnicodeData.IsWhiteSpace(c)) return i;
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptChar(ReadOnlySpan<char> span, char c)
    {
#if !NETSTANDARD2_0
        return span.IndexOfAnyExcept(c);
#else
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        for (int i = 0; i < len; i++)
            if (Unsafe.Add(ref r, i) != c) return i;
        return -1;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptTwoChars(ReadOnlySpan<char> span, char c0, char c1)
    {
#if !NETSTANDARD2_0
        return span.IndexOfAnyExcept(c0, c1);
#else
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        for (int i = 0; i < len; i++)
        {
            char ch = Unsafe.Add(ref r, i);
            if (ch != c0 && ch != c1) return i;
        }
        return -1;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptThreeChars(ReadOnlySpan<char> span, char c0, char c1, char c2)
    {
#if !NETSTANDARD2_0
        return span.IndexOfAnyExcept(c0, c1, c2);
#else
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        for (int i = 0; i < len; i++)
        {
            char ch = Unsafe.Add(ref r, i);
            if (ch != c0 && ch != c1 && ch != c2) return i;
        }
        return -1;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfRangeScalar(ReadOnlySpan<char> span, char lo, char hi)
    {
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        uint range = (uint)(hi - lo);
        for (int i = 0; i < len; i++)
            if ((uint)(Unsafe.Add(ref r, i) - lo) <= range) return i;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptRangeScalar(ReadOnlySpan<char> span, char lo, char hi)
    {
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        uint range = (uint)(hi - lo);
        for (int i = 0; i < len; i++)
            if ((uint)(Unsafe.Add(ref r, i) - lo) > range) return i;
        return -1;
    }

    public sealed class CompiledCharClass
    {
        public readonly CodePointRange[] Ranges;
        public readonly CodePointRange[]? ComplementRanges;
        public readonly bool UnicodeMode;
        public readonly bool IsAsciiOnly;
        public readonly bool HasAstral;
        public readonly bool MatchesSurrogates;
        public readonly bool CanStepBmpFast; // True if matching NEVER consumes 2 UTF-16 code units!
        public readonly ulong AsciiLo;
        public readonly ulong AsciiHi;
        public readonly ushort MinBmpChar;
        public readonly ushort MaxBmpChar;

        public readonly CharClassFastKind FastKind;
        public readonly char C0, C1, C2;

        // Fast 256-codepoint bitmap starting at MinBmpChar for multi-range non-ASCII scripts (Greek, Cyrillic, Arabic, Hebrew, etc.)!
        private readonly ulong _blockBit0, _blockBit1, _blockBit2, _blockBit3;
        private readonly bool _hasBlockBitmap;

        // Branchless 128-byte ASCII lookup table (eliminates c < 64 branch mispredictions on mixed alphanumeric classes like Email/Url!)
        private byte[]? _asciiTable;
        public byte[] GetAsciiLookupTable() => _asciiTable ?? BuildAsciiLookupTable();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private byte[] BuildAsciiLookupTable()
        {
            var tbl = new byte[128];
            ulong lo = AsciiLo, hi = AsciiHi;
            for (int c = 0; c < 64; c++)
                if ((lo & (1UL << c)) != 0) tbl[c] = 1;
            for (int c = 64; c < 128; c++)
                if ((hi & (1UL << (c - 64))) != 0) tbl[c] = 1;
            _asciiTable = tbl;
            return tbl;
        }

#if !NETSTANDARD2_0
        // Lazy SearchValues: zero cold-compile allocation overhead unless actually scanning long strings!
        private SearchValues<char>? _searchValuesInclude;
        private SearchValues<char>? _searchValuesExclude;

        // Precomputed 16-byte AVX2 PSHUFB nibble lookup table for the 128-bit ASCII bitmap!
        private Vector256<byte> _asciiNibbleLut;
        private bool _hasAsciiNibbleLut;

        private static readonly Vector256<byte> s_nibbleBitMask = Vector256.Create(
            (byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0,
            1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector256<byte> GetAsciiNibbleLut()
        {
            if (_hasAsciiNibbleLut) return _asciiNibbleLut;
            return BuildAsciiNibbleLut();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private Vector256<byte> BuildAsciiNibbleLut()
        {
            Span<byte> lut = stackalloc byte[16];
            ulong lo = AsciiLo, hi = AsciiHi;
            for (int c = 0; c < 128; c++)
            {
                bool match = c < 64 ? ((lo & (1UL << c)) != 0) : ((hi & (1UL << (c - 64))) != 0);
                if (match) lut[c & 0x0F] |= (byte)(1 << (c >> 4));
            }
            var v128 = Vector128.Create(lut);
            _asciiNibbleLut = Vector256.Create(v128, v128);
            _hasAsciiNibbleLut = true;
            return _asciiNibbleLut;
        }
#else
        private readonly bool _isLineTerminatorNegated;
#endif

        private static bool IsBmpNonSurrogate(CodePointRange[] ranges)
        {
            for (int i = 0; i < ranges.Length; i++)
            {
                if (ranges[i].End > 0xFFFF) return false;
                if (ranges[i].Start <= 0xDFFF && ranges[i].End >= 0xD800) return false;
            }
            return true;
        }

        public CompiledCharClass(CodePointRange[] ranges, bool unicodeMode, CodePointRange[]? complementRanges = null)
        {
            Ranges = ranges;
            ComplementRanges = complementRanges;
            UnicodeMode = unicodeMode;
            IsAsciiOnly = CodePointRangeOps.IsAsciiOnly(ranges);
            HasAstral = unicodeMode && CodePointRangeOps.HasAstral(ranges);
            CodePointRangeOps.BuildAsciiBitmap(ranges, out AsciiLo, out AsciiHi);

            bool surr = false;
            if (unicodeMode)
            {
                for (int i = 0; i < ranges.Length; i++)
                {
                    if (ranges[i].Start <= 0xDFFF && ranges[i].End >= 0xD800) { surr = true; break; }
                }
            }
            MatchesSurrogates = surr;
            CanStepBmpFast = !unicodeMode || (!HasAstral && !surr);

            if (ranges.Length > 0 && ranges[0].Start <= 0xFFFF)
            {
                MinBmpChar = (ushort)ranges[0].Start;
                MaxBmpChar = (ushort)Math.Min(ranges[^1].End, 0xFFFF);

                if (MinBmpChar >= 0x80 && ranges.Length > 3)
                {
                    _hasBlockBitmap = true;
                    int bStart = MinBmpChar;
                    int bEnd = bStart + 255;
                    for (int i = 0; i < ranges.Length; i++)
                    {
                        int s = ranges[i].Start;
                        if (s > bEnd) break;
                        int e = Math.Min(ranges[i].End, bEnd);
                        for (int cp = s; cp <= e; cp++)
                        {
                            int off = cp - bStart;
                            switch (off >> 6)
                            {
                                case 0: _blockBit0 |= 1UL << (off & 63); break;
                                case 1: _blockBit1 |= 1UL << (off & 63); break;
                                case 2: _blockBit2 |= 1UL << (off & 63); break;
                                case 3: _blockBit3 |= 1UL << (off & 63); break;
                            }
                        }
                    }
                }
            }
            else
            {
                MinBmpChar = 0xFFFF;
                MaxBmpChar = 0;
            }

            int maxCp = unicodeMode ? CodePointRangeOps.MaxUnicode : CodePointRangeOps.MaxBmp;

            // Auto-recover compact complement ranges for any negated class (e.g. `[^/\s?#]`, `[^\n]`, `[^u-z]`, `.` in /u mode!)
            if (complementRanges is null && ranges.Length >= 2 && ranges[0].Start == 0 && ranges[^1].End == maxCp && ranges.Length <= 48)
            {
                complementRanges = CodePointRangeOps.Complement(ranges, maxCp);
                ComplementRanges = complementRanges;
            }

            if (ranges.Length == 0)
            {
                FastKind = CharClassFastKind.Empty;
            }
            else if (ranges.Length == 1 && ranges[0].Start == 0 && ranges[0].End == maxCp)
            {
                FastKind = CharClassFastKind.Any;
            }
            else if (CanStepBmpFast && ranges.Length == 1 && ranges[0].Start == ranges[0].End)
            {
                FastKind = CharClassFastKind.SingleChar;
                C0 = (char)ranges[0].Start;
            }
            else if (CanStepBmpFast && ranges.Length == 1)
            {
                FastKind = CharClassFastKind.SingleRange;
                C0 = (char)ranges[0].Start;
                C1 = (char)ranges[0].End;
            }
            else if (IsAsciiOnly && ranges.Length == 2 && ranges[0] == new CodePointRange('A', 'Z') && ranges[1] == new CodePointRange('a', 'z'))
            {
                FastKind = CharClassFastKind.AsciiLetter;
            }
            else if (IsAsciiOnly && CodePointRangeOps.SequenceEqual(ranges, UnicodeData.AsciiWord))
            {
                FastKind = CharClassFastKind.AsciiWord;
#if !NETSTANDARD2_0
                _searchValuesInclude = AsciiWordSearchValues;
#endif
            }
            else if (CanStepBmpFast && CodePointRangeOps.TryExtractSmallBmpChars(ranges, 3, out var small3))
            {
                if (small3.Length == 2) { FastKind = CharClassFastKind.TwoChars; C0 = small3[0]; C1 = small3[1]; }
                else if (small3.Length == 3) { FastKind = CharClassFastKind.ThreeChars; C0 = small3[0]; C1 = small3[1]; C2 = small3[2]; }
                else { FastKind = CharClassFastKind.SingleChar; C0 = small3[0]; }
            }
            else if (complementRanges is not null && IsBmpNonSurrogate(complementRanges))
            {
                if (complementRanges.Length == 1 && complementRanges[0].Start == complementRanges[0].End)
                {
                    FastKind = CharClassFastKind.NegatedSingleChar;
                    C0 = (char)complementRanges[0].Start;
                }
                else if (complementRanges.Length == 1)
                {
                    FastKind = CharClassFastKind.NegatedSingleRange;
                    C0 = (char)complementRanges[0].Start;
                    C1 = (char)complementRanges[0].End;
                }
                else if (CodePointRangeOps.TryExtractSmallBmpChars(complementRanges, 3, out var neg3))
                {
                    if (neg3.Length == 2) { FastKind = CharClassFastKind.NegatedTwoChars; C0 = neg3[0]; C1 = neg3[1]; }
                    else { FastKind = CharClassFastKind.NegatedThreeChars; C0 = neg3[0]; C1 = neg3[1]; C2 = neg3[2]; }
                }
                else if (CodePointRangeOps.SequenceEqual(complementRanges, UnicodeData.WhiteSpace))
                {
                    FastKind = CharClassFastKind.NegatedWhiteSpace;
#if !NETSTANDARD2_0
                    _searchValuesExclude = FullWhiteSpaceSearchValues;
#endif
                }
                else if (CodePointRangeOps.SequenceEqual(complementRanges, UnicodeData.LineTerminators))
                {
                    FastKind = CharClassFastKind.NegatedSearchValues;
#if !NETSTANDARD2_0
                    _searchValuesExclude = LineTerminatorSearchValues;
#else
                    _isLineTerminatorNegated = true;
#endif
                }
                else if (CodePointRangeOps.TotalCount(complementRanges) <= 128)
                {
                    FastKind = CharClassFastKind.NegatedSearchValues;
                    // Lazy _searchValuesExclude!
                }
                else
                {
                    FastKind = CharClassFastKind.General;
                }
            }
            else if (IsAsciiOnly)
            {
                FastKind = CharClassFastKind.AsciiSearchValues;
                // Lazy _searchValuesInclude!
            }
            else if (CanStepBmpFast && CodePointRangeOps.SequenceEqual(ranges, UnicodeData.WhiteSpace))
            {
                FastKind = CharClassFastKind.BmpSearchValues;
#if !NETSTANDARD2_0
                _searchValuesInclude = FullWhiteSpaceSearchValues;
#endif
            }
            else if (CanStepBmpFast && MinBmpChar >= 0x80)
            {
                FastKind = CharClassFastKind.HighBmpNonAscii;
            }
            else if (CanStepBmpFast && CodePointRangeOps.TotalCount(ranges) <= 256)
            {
                FastKind = CharClassFastKind.BmpSearchValues;
                // Lazy _searchValuesInclude!
            }
            else
            {
                FastKind = CharClassFastKind.General;
            }
        }

#if !NETSTANDARD2_0
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private SearchValues<char> GetIncludeSearchValues()
        {
            return _searchValuesInclude ?? BuildIncludeSearchValues();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private SearchValues<char> BuildIncludeSearchValues()
        {
            int total = CodePointRangeOps.TotalCount(Ranges);
            Span<char> chars = total <= 256 ? stackalloc char[total] : new char[total];
            int k = 0;
            for (int i = 0; i < Ranges.Length; i++)
                for (int c = Ranges[i].Start; c <= Ranges[i].End; c++)
                    chars[k++] = (char)c;
            var sv = SearchValues.Create(chars);
            _searchValuesInclude = sv;
            return sv;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private SearchValues<char> GetExcludeSearchValues()
        {
            return _searchValuesExclude ?? BuildExcludeSearchValues();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private SearchValues<char> BuildExcludeSearchValues()
        {
            var comp = ComplementRanges!;
            int total = CodePointRangeOps.TotalCount(comp);
            Span<char> chars = total <= 256 ? stackalloc char[total] : new char[total];
            int k = 0;
            for (int i = 0; i < comp.Length; i++)
                for (int c = comp[i].Start; c <= comp[i].End; c++)
                    chars[k++] = (char)c;
            var sv = SearchValues.Create(chars);
            _searchValuesExclude = sv;
            return sv;
        }
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MatchesBmp(char c)
        {
            switch (FastKind)
            {
                case CharClassFastKind.SingleChar: return c == C0;
                case CharClassFastKind.SingleRange: return (uint)(c - C0) <= (uint)(C1 - C0);
                case CharClassFastKind.AsciiLetter: return (uint)((c | 0x20) - 'a') <= 25;
                case CharClassFastKind.AsciiWord: return UnicodeData.IsAsciiWordChar(c);
                case CharClassFastKind.TwoChars: return c == C0 || c == C1;
                case CharClassFastKind.ThreeChars: return c == C0 || c == C1 || c == C2;
                case CharClassFastKind.NegatedSingleChar: return c != C0;
                case CharClassFastKind.NegatedSingleRange: return (uint)(c - C0) > (uint)(C1 - C0);
                case CharClassFastKind.NegatedTwoChars: return c != C0 && c != C1;
                case CharClassFastKind.NegatedThreeChars: return c != C0 && c != C1 && c != C2;
                case CharClassFastKind.NegatedWhiteSpace: return !UnicodeData.IsWhiteSpace(c);
                case CharClassFastKind.AsciiSearchValues:
                    if (c >= 128) return false;
                    return c < 64 ? ((AsciiLo & (1UL << c)) != 0) : ((AsciiHi & (1UL << (c - 64))) != 0);
                case CharClassFastKind.HighBmpNonAscii:
                    if (c < MinBmpChar || c > MaxBmpChar) return false;
                    return CodePointRangeOps.Contains(Ranges, c);
                case CharClassFastKind.Any: return true;
                case CharClassFastKind.Empty: return false;
                default:
                    if (c < 128)
                        return c < 64 ? ((AsciiLo & (1UL << c)) != 0) : ((AsciiHi & (1UL << (c - 64))) != 0);
                    return CodePointRangeOps.Contains(Ranges, c);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool MatchesNonAsciiFast(int cp)
        {
            if (_hasBlockBitmap)
            {
                uint off = (uint)(cp - MinBmpChar);
                if (off < 256)
                {
                    ulong word = (off >> 6) switch
                    {
                        0 => _blockBit0,
                        1 => _blockBit1,
                        2 => _blockBit2,
                        _ => _blockBit3
                    };
                    return (word & (1UL << (int)(off & 63))) != 0;
                }
            }
            return CodePointRangeOps.Contains(Ranges, cp);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MatchesCodePoint(int cp)
        {
            if (cp < 128)
                return cp < 64 ? ((AsciiLo & (1UL << cp)) != 0) : ((AsciiHi & (1UL << (cp - 64))) != 0);
            if (IsAsciiOnly) return false;
            return MatchesNonAsciiFast(cp);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int IndexOfMatch(ReadOnlySpan<char> span)
        {
            switch (FastKind)
            {
                case CharClassFastKind.SingleChar: return span.IndexOf(C0);
                case CharClassFastKind.SingleRange:
#if !NETSTANDARD2_0
                    return span.IndexOfAnyInRange(C0, C1);
#else
                    return IndexOfRangeScalar(span, C0, C1);
#endif
                case CharClassFastKind.AsciiLetter: return IndexOfAsciiLetter(span);
                case CharClassFastKind.AsciiWord:
#if !NETSTANDARD2_0
                    return span.IndexOfAny(AsciiWordSearchValues);
#else
                    return IndexOfAsciiBitmapScalar(span);
#endif
                case CharClassFastKind.TwoChars: return span.IndexOfAny(C0, C1);
                case CharClassFastKind.ThreeChars: return span.IndexOfAny(C0, C1, C2);
                case CharClassFastKind.AsciiSearchValues:
#if !NETSTANDARD2_0
                    if (span.Length < 32 && _searchValuesInclude is null) return IndexOfAsciiBitmapScalar(span);
                    return span.IndexOfAny(GetIncludeSearchValues());
#else
                    return IndexOfAsciiBitmapScalar(span);
#endif
                case CharClassFastKind.BmpSearchValues:
#if !NETSTANDARD2_0
                    return span.IndexOfAny(GetIncludeSearchValues());
#else
                    return IndexOfMatchGeneral(span);
#endif
                case CharClassFastKind.HighBmpNonAscii:
                    return IndexOfHighBmpNonAscii(span);
                case CharClassFastKind.NegatedSingleChar: return IndexOfExceptChar(span, C0);
                case CharClassFastKind.NegatedSingleRange:
#if !NETSTANDARD2_0
                    return span.IndexOfAnyExceptInRange(C0, C1);
#else
                    return IndexOfExceptRangeScalar(span, C0, C1);
#endif
                case CharClassFastKind.NegatedTwoChars: return IndexOfExceptTwoChars(span, C0, C1);
                case CharClassFastKind.NegatedThreeChars: return IndexOfExceptThreeChars(span, C0, C1, C2);
                case CharClassFastKind.NegatedWhiteSpace:
#if !NETSTANDARD2_0
                    return span.IndexOfAnyExcept(FullWhiteSpaceSearchValues);
#else
                    {
                        ref char r = ref MemoryMarshal.GetReference(span);
                        int slen = span.Length;
                        for (int j = 0; j < slen; j++)
                            if (!UnicodeData.IsWhiteSpace(Unsafe.Add(ref r, j))) return j;
                        return -1;
                    }
#endif
                case CharClassFastKind.NegatedSearchValues:
#if !NETSTANDARD2_0
                    return span.IndexOfAnyExcept(GetExcludeSearchValues());
#else
                    return IndexOfMatchGeneral(span);
#endif
                case CharClassFastKind.Any: return span.IsEmpty ? -1 : 0;
                case CharClassFastKind.Empty: return -1;
                default:
                    return IndexOfMatchGeneral(span);
            }
        }

        private int IndexOfAsciiBitmapScalar(ReadOnlySpan<char> span)
        {
            ulong lo = AsciiLo, hi = AsciiHi;
            ref char r = ref MemoryMarshal.GetReference(span);
            for (int i = 0; i < span.Length; i++)
            {
                char c = Unsafe.Add(ref r, i);
                if (c < 128 && (c < 64 ? (lo & (1UL << c)) != 0 : (hi & (1UL << (c - 64))) != 0))
                    return i;
            }
            return -1;
        }

        private int IndexOfHighBmpNonAscii(ReadOnlySpan<char> span)
        {
            int pos = 0;
            int len = span.Length;
            ushort minC = MinBmpChar;
            ushort maxC = MaxBmpChar;
            while (pos < len)
            {
                int rel = IndexOfCharGreaterOrEqual(span.Slice(pos), minC);
                if (rel < 0) return -1;
                pos += rel;
                char c = span[pos];
                if (c <= maxC && CodePointRangeOps.Contains(Ranges, c)) return pos;
                pos++;
            }
            return -1;
        }

        private int IndexOfMatchGeneral(ReadOnlySpan<char> span)
        {
            if (!UnicodeMode)
            {
                for (int j = 0; j < span.Length; j++)
                    if (MatchesBmp(span[j])) return j;
                return -1;
            }

            // AVX2 32-char PSHUFB ASCII+Unicode scanner!
            // Checks all 32 chars for ASCII-bitmap match OR non-ASCII (>= 0x80) in ~9 CPU cycles!
            int len = span.Length;
            ref char sRef = ref MemoryMarshal.GetReference(span);
            int i = 0;

            // If class has ZERO ASCII chars (minC >= 0x80), use simple >= minC vector skip
            ushort minC = MinBmpChar <= 0xD800 ? MinBmpChar : (ushort)0xD800;
            if (minC >= 0x80)
            {
                int pos = 0;
                while (pos < len)
                {
                    int rel = IndexOfCharGreaterOrEqual(span.Slice(pos), minC);
                    if (rel < 0) return -1;
                    pos += rel;
                    char c = Unsafe.Add(ref sRef, pos);
                    int cp = c;
                    int step = 1;
                    if (char.IsHighSurrogate(c) && pos + 1 < len && char.IsLowSurrogate(Unsafe.Add(ref sRef, pos + 1)))
                    {
                        cp = 0x10000 + ((c - 0xD800) << 10) + (Unsafe.Add(ref sRef, pos + 1) - 0xDC00);
                        step = 2;
                    }
                    else if (char.IsLowSurrogate(c) && pos > 0 && char.IsHighSurrogate(Unsafe.Add(ref sRef, pos - 1)))
                    {
                        pos++;
                        continue;
                    }
                    if (MatchesCodePoint(cp)) return pos;
                    pos += step;
                }
                return -1;
            }

#if !NETSTANDARD2_0
            if (Avx2.IsSupported && len >= 32)
            {
                var vLut = GetAsciiNibbleLut();
                var vBit = s_nibbleBitMask;
                var vCap = Vector256.Create((ushort)0x0080);
                var v0F = Vector256.Create((byte)0x0F);
                var v07 = Vector256.Create((byte)0x07);
                var vZero = Vector256<byte>.Zero;
                int vecLimit = len - 32;

                while (i <= vecLimit)
                {
                    var uA = Avx2.Min(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref sRef, i))), vCap);
                    var uB = Avx2.Min(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref sRef, i + 16))), vCap);
                    var packed = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(uA.AsInt16(), uB.AsInt16()).AsUInt64(), 0xD8).AsByte();

                    uint nonAscii = (uint)Avx2.MoveMask(packed);
                    var lo = Avx2.And(packed, v0F);
                    var hi = Avx2.And(Avx2.ShiftRightLogical(packed.AsUInt16(), 4).AsByte(), v07);
                    var hits = Avx2.And(Avx2.Shuffle(vLut, lo), Avx2.Shuffle(vBit, hi));
                    uint asciiHits = ~(uint)Avx2.MoveMask(Avx2.CompareEqual(hits, vZero));

                    uint cand = (asciiHits & ~nonAscii) | nonAscii;
                    if (cand != 0)
                    {
                        do
                        {
                            int lane = BitOperations.TrailingZeroCount(cand);
                            int pos = i + lane;
                            if ((nonAscii & (1u << lane)) == 0)
                            {
                                // Confirmed ASCII match!
                                return pos;
                            }
                            // Verify non-ASCII code point
                            char c = Unsafe.Add(ref sRef, pos);
                            int cp = c;
                            if (char.IsHighSurrogate(c) && pos + 1 < len && char.IsLowSurrogate(Unsafe.Add(ref sRef, pos + 1)))
                            {
                                cp = 0x10000 + ((c - 0xD800) << 10) + (Unsafe.Add(ref sRef, pos + 1) - 0xDC00);
                                if (MatchesCodePoint(cp)) return pos;
                                // Clear both lanes if low surrogate is within this 32-char block
                                cand &= ~(1u << lane);
                                if (lane + 1 < 32) cand &= ~(1u << (lane + 1));
                                continue;
                            }
                            else if (char.IsLowSurrogate(c) && pos > 0 && char.IsHighSurrogate(Unsafe.Add(ref sRef, pos - 1)))
                            {
                                cand &= ~(1u << lane);
                                continue;
                            }
                            if (MatchesCodePoint(cp)) return pos;
                            cand &= ~(1u << lane);
                        } while (cand != 0);
                    }
                    i += 32;
                }
            }
#endif

            for (; i < len; i++)
            {
                char c = Unsafe.Add(ref sRef, i);
                int cp = c;
                int step = 1;
                if (char.IsHighSurrogate(c) && i + 1 < len && char.IsLowSurrogate(Unsafe.Add(ref sRef, i + 1)))
                {
                    cp = 0x10000 + ((c - 0xD800) << 10) + (Unsafe.Add(ref sRef, i + 1) - 0xDC00);
                    step = 2;
                }
                else if (char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(Unsafe.Add(ref sRef, i - 1)))
                {
                    continue;
                }
                if (MatchesCodePoint(cp)) return i;
                if (step == 2) i++;
            }
            return -1;
        }

        /// <summary>
        /// Ultra-fast AVX2 32-char PopCount counter for single-code-point character class matches
        /// (e.g. `\p{L}`, `\p{Lu}`, `\p{Ll}`, `\p{Sm}`, `\d`, `[a-z]`).
        /// Counts 32 ASCII chars in ~7 CPU cycles, seamlessly handling non-ASCII/surrogates when present!
        /// </summary>
        public int CountSingleCodePointMatches(ReadOnlySpan<char> text, int startIndex)
        {
            ReadOnlySpan<char> span = text.Slice(startIndex);
            int len = span.Length;
            if (len == 0) return 0;

            ref char sRef = ref MemoryMarshal.GetReference(span);
            int count = 0;
            int i = 0;

#if !NETSTANDARD2_0
            if (Avx2.IsSupported && len >= 32)
            {
                var vLut = GetAsciiNibbleLut();
                var vBit = s_nibbleBitMask;
                var vCap = Vector256.Create((ushort)0x0080);
                var v0F = Vector256.Create((byte)0x0F);
                var v07 = Vector256.Create((byte)0x07);
                var vZero = Vector256<byte>.Zero;
                int vecLimit = len - 32;

                while (i <= vecLimit)
                {
                    var uA = Avx2.Min(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref sRef, i))), vCap);
                    var uB = Avx2.Min(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref sRef, i + 16))), vCap);
                    var packed = Avx2.PackUnsignedSaturate(uA.AsInt16(), uB.AsInt16());

                    uint nonAscii = (uint)Avx2.MoveMask(packed);
                    if (nonAscii == 0)
                    {
                        var lo = Avx2.And(packed, v0F);
                        var hi = Avx2.And(Avx2.ShiftRightLogical(packed.AsUInt16(), 4).AsByte(), v07);
                        var hits = Avx2.And(Avx2.Shuffle(vLut, lo), Avx2.Shuffle(vBit, hi));
                        uint matchBits = ~(uint)Avx2.MoveMask(Avx2.CompareEqual(hits, vZero));
                        count += BitOperations.PopCount(matchBits);
                        i += 32;
                    }
                    else
                    {
                        // Block has at least one non-ASCII char: step exact code points across this 32-char window!
                        int blockEnd = i + 32;
                        while (i < blockEnd)
                        {
                            char c = Unsafe.Add(ref sRef, i);
                            if (c < 128)
                            {
                                if (c < 64 ? ((AsciiLo & (1UL << c)) != 0) : ((AsciiHi & (1UL << (c - 64))) != 0))
                                    count++;
                                i++;
                            }
                            else if (UnicodeMode && char.IsHighSurrogate(c) && i + 1 < len && char.IsLowSurrogate(Unsafe.Add(ref sRef, i + 1)))
                            {
                                int cp = 0x10000 + ((c - 0xD800) << 10) + (Unsafe.Add(ref sRef, i + 1) - 0xDC00);
                                if (MatchesCodePoint(cp)) count++;
                                i += 2;
                            }
                            else
                            {
                                if (MatchesCodePoint(c)) count++;
                                i++;
                            }
                        }
                    }
                }
            }
#endif

            // Scalar tail
            while (i < len)
            {
                char c = Unsafe.Add(ref sRef, i);
                if (c < 128)
                {
                    if (c < 64 ? ((AsciiLo & (1UL << c)) != 0) : ((AsciiHi & (1UL << (c - 64))) != 0))
                        count++;
                    i++;
                }
                else if (UnicodeMode && char.IsHighSurrogate(c) && i + 1 < len && char.IsLowSurrogate(Unsafe.Add(ref sRef, i + 1)))
                {
                    int cp = 0x10000 + ((c - 0xD800) << 10) + (Unsafe.Add(ref sRef, i + 1) - 0xDC00);
                    if (MatchesCodePoint(cp)) count++;
                    i += 2;
                }
                else
                {
                    if (MatchesCodePoint(c)) count++;
                    i++;
                }
            }
            return count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CountMatchingPrefix(ReadOnlySpan<char> span)
        {
            int len = span.Length;
            if (len == 0) return 0;

            if (CanStepBmpFast)
            {
                ref char r = ref MemoryMarshal.GetReference(span);
                int idx;
                switch (FastKind)
                {
                    case CharClassFastKind.SingleChar:
                        {
                            int n = 0;
                            int limit = Math.Min(len, 8);
                            while (n < limit && Unsafe.Add(ref r, n) == C0) n++;
                            if (n < 8 || n == len) return n;
                            idx = IndexOfExceptChar(span.Slice(n), C0);
                            return idx < 0 ? len : n + idx;
                        }
                    case CharClassFastKind.SingleRange:
                        {
                            int n = 0;
                            int limit = Math.Min(len, 8);
                            uint rangeLen = (uint)(C1 - C0);
                            while (n < limit && (uint)(Unsafe.Add(ref r, n) - C0) <= rangeLen) n++;
                            if (n < 8 || n == len) return n;
#if !NETSTANDARD2_0
                            idx = span.Slice(n).IndexOfAnyExceptInRange(C0, C1);
#else
                            idx = IndexOfExceptRangeScalar(span.Slice(n), C0, C1);
#endif
                            return idx < 0 ? len : n + idx;
                        }
                    case CharClassFastKind.AsciiLetter:
                        idx = IndexOfExceptAsciiLetter(span);
                        return idx < 0 ? len : idx;
                    case CharClassFastKind.AsciiWord:
                        {
                            int n = 0;
                            int limit = Math.Min(len, 24);
                            while (n < limit && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref r, n))) n++;
                            if (n < 24 || n == len) return n;
#if !NETSTANDARD2_0
                            idx = span.Slice(n).IndexOfAnyExcept(AsciiWordSearchValues);
                            return idx < 0 ? len : n + idx;
#else
                            while (n < len && UnicodeData.IsAsciiWordChar(Unsafe.Add(ref r, n))) n++;
                            return n;
#endif
                        }
                    case CharClassFastKind.TwoChars:
                        idx = IndexOfExceptTwoChars(span, C0, C1);
                        return idx < 0 ? len : idx;
                    case CharClassFastKind.ThreeChars:
                        idx = IndexOfExceptThreeChars(span, C0, C1, C2);
                        return idx < 0 ? len : idx;
                    case CharClassFastKind.AsciiSearchValues:
                        {
                            ulong lo = AsciiLo, hi = AsciiHi;
                            int n = 0;
#if !NETSTANDARD2_0
                            int limit = _searchValuesInclude is null ? Math.Min(len, 24) : Math.Min(len, 12);
#else
                            int limit = len;
#endif
                            while (n < limit)
                            {
                                char c = Unsafe.Add(ref r, n);
                                if (c >= 128 || (c < 64 ? (lo & (1UL << c)) == 0 : (hi & (1UL << (c - 64))) == 0)) return n;
                                n++;
                            }
                            if (n == len) return len;
#if !NETSTANDARD2_0
                            idx = span.Slice(n).IndexOfAnyExcept(GetIncludeSearchValues());
                            return idx < 0 ? len : n + idx;
#else
                            return len;
#endif
                        }
                    case CharClassFastKind.BmpSearchValues:
#if !NETSTANDARD2_0
                        idx = span.IndexOfAnyExcept(GetIncludeSearchValues());
                        return idx < 0 ? len : idx;
#else
                        {
                            for (int i = 0; i < len; i++)
                                if (!MatchesBmp(Unsafe.Add(ref r, i))) return i;
                            return len;
                        }
#endif
                    case CharClassFastKind.HighBmpNonAscii:
                        {
                            ushort minC = MinBmpChar, maxC = MaxBmpChar;
                            for (int i = 0; i < len; i++)
                            {
                                char c = Unsafe.Add(ref r, i);
                                if (c < minC || c > maxC || !CodePointRangeOps.Contains(Ranges, c)) return i;
                            }
                            return len;
                        }
                    case CharClassFastKind.NegatedSingleChar:
                        {
                            int n = 0;
                            int limit = Math.Min(len, 8);
                            while (n < limit && Unsafe.Add(ref r, n) != C0) n++;
                            if (n < 8 || n == len) return n;
                            idx = span.Slice(n).IndexOf(C0);
                            return idx < 0 ? len : n + idx;
                        }
                    case CharClassFastKind.NegatedSingleRange:
#if !NETSTANDARD2_0
                        idx = span.IndexOfAnyInRange(C0, C1);
#else
                        idx = IndexOfRangeScalar(span, C0, C1);
#endif
                        return idx < 0 ? len : idx;
                    case CharClassFastKind.NegatedTwoChars:
                        {
                            int n = 0;
                            int limit = Math.Min(len, 8);
                            while (n < limit)
                            {
                                char c = Unsafe.Add(ref r, n);
                                if (c == C0 || c == C1) return n;
                                n++;
                            }
                            if (n == len) return len;
                            idx = span.Slice(n).IndexOfAny(C0, C1);
                            return idx < 0 ? len : n + idx;
                        }
                    case CharClassFastKind.NegatedThreeChars:
                        idx = span.IndexOfAny(C0, C1, C2);
                        return idx < 0 ? len : idx;
                    case CharClassFastKind.NegatedWhiteSpace:
                        return CountNonWhiteSpacePrefix(span);
                    case CharClassFastKind.NegatedSearchValues:
                        {
#if !NETSTANDARD2_0
                            if (ReferenceEquals(_searchValuesExclude, LineTerminatorSearchValues))
                            {
                                idx = span.IndexOfAny(LineTerminatorSearchValues);
                                return idx < 0 ? len : idx;
                            }
#else
                            if (_isLineTerminatorNegated)
                            {
                                idx = IndexOfLineTerminator(span);
                                return idx < 0 ? len : idx;
                            }
#endif
                            ulong lo = AsciiLo, hi = AsciiHi;
                            int n = 0;
#if !NETSTANDARD2_0
                            int limit = Math.Min(len, 32);
#else
                            int limit = len;
#endif
                            while (n < limit)
                            {
                                char c = Unsafe.Add(ref r, n);
                                if (c < 128)
                                {
                                    if (c < 64 ? (lo & (1UL << c)) == 0 : (hi & (1UL << (c - 64))) == 0) return n;
                                }
                                else if (!MatchesBmp(c)) return n;
                                n++;
                            }
                            if (n == len) return len;
#if !NETSTANDARD2_0
                            idx = span.Slice(n).IndexOfAny(GetExcludeSearchValues());
                            return idx < 0 ? len : n + idx;
#else
                            return len;
#endif
                        }
                    case CharClassFastKind.Any:
                        return len;
                    case CharClassFastKind.Empty:
                        return 0;
                }
            }

            if (!UnicodeMode)
            {
                for (int i = 0; i < len; i++)
                    if (!MatchesBmp(span[i])) return i;
                return len;
            }

            // Fast AVX2 negated-class prefix counting even in /u mode (since complement has NO surrogates,
            // every surrogate pair automatically matches and stops strictly at the first complement char!)
            switch (FastKind)
            {
                case CharClassFastKind.NegatedSingleChar:
                    {
                        int n = 0;
                        int limit = Math.Min(len, 8);
                        ref char nr = ref MemoryMarshal.GetReference(span);
                        while (n < limit && Unsafe.Add(ref nr, n) != C0) n++;
                        if (n < 8 || n == len) return n;
                        int idx = span.Slice(n).IndexOf(C0);
                        return idx < 0 ? len : n + idx;
                    }
                case CharClassFastKind.NegatedSingleRange:
                    {
#if !NETSTANDARD2_0
                        int idx = span.IndexOfAnyInRange(C0, C1);
#else
                        int idx = IndexOfRangeScalar(span, C0, C1);
#endif
                        return idx < 0 ? len : idx;
                    }
                case CharClassFastKind.NegatedTwoChars:
                    {
                        int idx = span.IndexOfAny(C0, C1);
                        return idx < 0 ? len : idx;
                    }
                case CharClassFastKind.NegatedThreeChars:
                    {
                        int idx = span.IndexOfAny(C0, C1, C2);
                        return idx < 0 ? len : idx;
                    }
                case CharClassFastKind.NegatedWhiteSpace:
                    return CountNonWhiteSpacePrefix(span);
                case CharClassFastKind.NegatedSearchValues:
                    {
#if !NETSTANDARD2_0
                        if (ReferenceEquals(_searchValuesExclude, LineTerminatorSearchValues))
                        {
                            int idxLt = span.IndexOfAny(LineTerminatorSearchValues);
                            return idxLt < 0 ? len : idxLt;
                        }
#else
                        if (_isLineTerminatorNegated)
                        {
                            int idxLt = IndexOfLineTerminator(span);
                            return idxLt < 0 ? len : idxLt;
                        }
#endif
                        ulong lo = AsciiLo, hi = AsciiHi;
                        ref char nr = ref MemoryMarshal.GetReference(span);
                        int n = 0;
#if !NETSTANDARD2_0
                        int limit = Math.Min(len, 32);
#else
                        int limit = len;
#endif
                        while (n < limit)
                        {
                            char c = Unsafe.Add(ref nr, n);
                            if (c < 128)
                            {
                                if (c < 64 ? (lo & (1UL << c)) == 0 : (hi & (1UL << (c - 64))) == 0) return n;
                            }
                            else if (!MatchesCodePoint(c))
                            {
                                return n;
                            }
                            n++;
                        }
                        if (n == len) return len;
#if !NETSTANDARD2_0
                        int idx = span.Slice(n).IndexOfAny(GetExcludeSearchValues());
                        return idx < 0 ? len : n + idx;
#else
                        return len;
#endif
                    }
                case CharClassFastKind.Any:
                    return len;
            }

            ref char uRef = ref MemoryMarshal.GetReference(span);
            int pos = 0;
            ushort uMinC = MinBmpChar;
            while (pos < len)
            {
                char c = Unsafe.Add(ref uRef, pos);
                if (c < 0xD800)
                {
                    if (c < uMinC || !MatchesCodePoint(c)) return pos;
                    pos++;
                    continue;
                }
                int cp = c;
                int step = 1;
                if (char.IsHighSurrogate(c) && pos + 1 < len)
                {
                    char lo = Unsafe.Add(ref uRef, pos + 1);
                    if (char.IsLowSurrogate(lo))
                    {
                        cp = 0x10000 + ((c - 0xD800) << 10) + (lo - 0xDC00);
                        step = 2;
                    }
                }
                if (!MatchesCodePoint(cp)) return pos;
                pos += step;
            }
            return pos;
        }
    }

    public enum CharClassFastKind : byte
    {
        General = 0,
        Empty,
        Any,
        SingleChar,
        SingleRange,
        AsciiLetter,
        AsciiWord,
        TwoChars,
        ThreeChars,
        AsciiSearchValues,
        BmpSearchValues,
        HighBmpNonAscii,
        NegatedSingleChar,
        NegatedSingleRange,
        NegatedTwoChars,
        NegatedThreeChars,
        NegatedWhiteSpace,
        NegatedSearchValues,
    }
}
