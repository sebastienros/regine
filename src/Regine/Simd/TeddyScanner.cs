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
/// Hardware-accelerated AVX2 2-character UTF-16 Slim Teddy multi-literal scanner!
/// Handles 2..64 BMP literals — case-sensitive OR case-insensitive (/i and /ui),
/// ASCII, Cyrillic, Greek, or CJK — processing 32 UTF-16 characters per AVX2 iteration
/// via low-byte PSHUFB nibble hashing with 8 verification buckets (with low-byte bucketed fallback on netstandard2.0).
/// </summary>
public sealed class TeddyScanner
{
    private readonly string[] _literals;
    private readonly bool _ignoreCase;
    private readonly bool _unicodeMode;
    private readonly int _minLen;
    private readonly int _fixedLen; // > 0 if all literals have identical UTF-16 length

    // 8 verification buckets: each holds original literal indices in ascending priority order
    private readonly int[][] _buckets;

#if !NETSTANDARD2_0
    // 2/3-byte Slim Teddy masks (each replicated across both 128-bit lanes of Vector256<byte>)
    private readonly Vector256<byte> _lo0;
    private readonly Vector256<byte> _hi0;
    private readonly Vector256<byte> _lo1;
    private readonly Vector256<byte> _hi1;
    private readonly Vector256<byte> _lo2;
    private readonly Vector256<byte> _hi2;
    private readonly byte _fpLen; // 1, 2, or 3
#endif

    // Fast scalar fallback bitmap on low byte of first char
    private readonly byte[] _firstLowByteBuckets;

    // Precomputed ASCII-fast verification helpers when eligible
    private readonly SimdScanners.AsciiIgnoreCaseLiteral?[]? _asciiIcLits;

#if !NETSTANDARD2_0
    // Precompiled R2R SearchValues<string> for small ASCII case-sensitive alternations (zero Tier-0 JIT penalty!)
    private readonly SearchValues<string>? _asciiOrdinalSv;
#endif

    public int MinLength => _minLen;
    public int FixedLength => _fixedLen;
    public string[] Literals => _literals;
    public bool IgnoreCase => _ignoreCase;
    public bool UnicodeMode => _unicodeMode;

    public TeddyScanner(string[] literals, bool ignoreCase, bool unicodeMode)
    {
        _literals = literals;
        _ignoreCase = ignoreCase;
        _unicodeMode = unicodeMode;

        int minLen = int.MaxValue;
        int fixedLen = literals[0].Length;
        for (int i = 0; i < literals.Length; i++)
        {
            int l = literals[i].Length;
            if (l < minLen) minLen = l;
            if (l != fixedLen) fixedLen = -1;
        }
        _minLen = minLen;
        _fixedLen = fixedLen;

#if !NETSTANDARD2_0
        _fpLen = minLen >= 3 ? (byte)3 : (minLen >= 2 ? (byte)2 : (byte)1);

        bool allAscii = !ignoreCase && literals.Length <= 8;
        if (allAscii)
        {
            for (int i = 0; i < literals.Length && allAscii; i++)
            {
                string s = literals[i];
                for (int j = 0; j < s.Length; j++)
                {
                    if (s[j] > 0x7F) { allAscii = false; break; }
                }
            }
        }
        if (allAscii)
        {
            _asciiOrdinalSv = SearchValues.Create(literals, StringComparison.Ordinal);
        }
#endif

        var bucketLists = new List<int>[8];
        for (int b = 0; b < 8; b++) bucketLists[b] = new List<int>(2);

        Span<byte> lo0 = stackalloc byte[16];
        Span<byte> hi0 = stackalloc byte[16];
        Span<byte> lo1 = stackalloc byte[16];
        Span<byte> hi1 = stackalloc byte[16];
        Span<byte> lo2 = stackalloc byte[16];
        Span<byte> hi2 = stackalloc byte[16];
        _firstLowByteBuckets = new byte[256];

        if (ignoreCase)
        {
            _asciiIcLits = new SimdScanners.AsciiIgnoreCaseLiteral?[literals.Length];
        }

        for (int i = 0; i < literals.Length; i++)
        {
            string lit = literals[i];
            int bucket = i & 7;
            byte bit = (byte)(1 << bucket);
            bucketLists[bucket].Add(i);

            if (ignoreCase && SimdScanners.CanUseAsciiIgnoreCase(lit, unicodeMode))
            {
                _asciiIcLits![i] = new SimdScanners.AsciiIgnoreCaseLiteral(lit);
            }

            AddCharToMask(lit[0], ignoreCase, unicodeMode, bit, lo0, hi0, _firstLowByteBuckets);
            if (minLen >= 2)
            {
                AddCharToMask(lit[1], ignoreCase, unicodeMode, bit, lo1, hi1, null);
            }
            if (minLen >= 3)
            {
                AddCharToMask(lit[2], ignoreCase, unicodeMode, bit, lo2, hi2, null);
            }
        }

        _buckets = new int[8][];
        for (int b = 0; b < 8; b++) _buckets[b] = bucketLists[b].ToArray();

#if !NETSTANDARD2_0
        var vLo0 = Vector128.Create(lo0);
        var vHi0 = Vector128.Create(hi0);
        _lo0 = Vector256.Create(vLo0, vLo0);
        _hi0 = Vector256.Create(vHi0, vHi0);

        if (_fpLen >= 2)
        {
            var vLo1 = Vector128.Create(lo1);
            var vHi1 = Vector128.Create(hi1);
            _lo1 = Vector256.Create(vLo1, vLo1);
            _hi1 = Vector256.Create(vHi1, vHi1);
        }
        if (_fpLen >= 3)
        {
            var vLo2 = Vector128.Create(lo2);
            var vHi2 = Vector128.Create(hi2);
            _lo2 = Vector256.Create(vLo2, vLo2);
            _hi2 = Vector256.Create(vHi2, vHi2);
        }
#endif
    }

    private static void AddCharToMask(
        char c,
        bool ignoreCase,
        bool unicodeMode,
        byte bit,
        Span<byte> loMask,
        Span<byte> hiMask,
        byte[]? lowByteMap)
    {
        if (!ignoreCase)
        {
            byte b = (byte)(c & 0xFF);
            loMask[b & 0x0F] |= bit;
            hiMask[b >> 4] |= bit;
            if (lowByteMap is not null) lowByteMap[b] |= bit;
            return;
        }

        var eq = UnicodeData.GetCaseFoldEquivalents(c, unicodeMode);
        if (eq.IsEmpty)
        {
            byte b = (byte)(c & 0xFF);
            loMask[b & 0x0F] |= bit;
            hiMask[b >> 4] |= bit;
            if (lowByteMap is not null) lowByteMap[b] |= bit;
        }
        else
        {
            for (int k = 0; k < eq.Length; k++)
            {
                int cp = eq[k];
                if (cp <= 0xFFFF)
                {
                    byte b = (byte)(cp & 0xFF);
                    loMask[b & 0x0F] |= bit;
                    hiMask[b >> 4] |= bit;
                    if (lowByteMap is not null) lowByteMap[b] |= bit;
                }
            }
        }
    }

    /// <summary>
    /// Finds the leftmost match among all literals in <paramref name="haystack"/> (respecting ECMAScript left-to-right branch priority!).
    /// Returns the index in <paramref name="haystack"/> and outputs <paramref name="matchLength"/>, or -1 if no match.
    /// </summary>
    public int IndexOfAny(ReadOnlySpan<char> haystack, out int matchLength)
    {
        int hLen = haystack.Length;
        int minLen = _minLen;
        if (minLen == 0) { matchLength = 0; return 0; }
        if (hLen < minLen) { matchLength = 0; return -1; }

        ref char hRef = ref MemoryMarshal.GetReference(haystack);

#if !NETSTANDARD2_0
        if (_asciiOrdinalSv is not null)
        {
            int idx = haystack.IndexOfAny(_asciiOrdinalSv);
            if (idx < 0) { matchLength = 0; return -1; }
            if (_fixedLen > 0) { matchLength = _fixedLen; return idx; }
            int rem = hLen - idx;
            char firstChar = Unsafe.Add(ref hRef, idx);
            for (int k = 0; k < _literals.Length; k++)
            {
                string lit = _literals[k];
                if (lit.Length <= rem && lit[0] == firstChar && SimdScanners.EqualsLiteralAt(ref hRef, idx, lit))
                {
                    matchLength = lit.Length;
                    return idx;
                }
            }
            matchLength = 0;
            return -1;
        }
#endif

        int lastStart = hLen - minLen;
        int i = 0;

#if !NETSTANDARD2_0
        if (Avx2.IsSupported && _fpLen == 3 && hLen >= 35)
        {
            var vLo0 = _lo0;
            var vHi0 = _hi0;
            var vLo1 = _lo1;
            var vHi1 = _hi1;
            var vLo2 = _lo2;
            var vHi2 = _hi2;
            var vLowByte = Vector256.Create((ushort)0x00FF);
            var vNibble = Vector256.Create((byte)0x0F);
            var vZero = Vector256<byte>.Zero;

            // Safe upper bound so LoadUnsafe at i + 18 + 15 = i + 33 < hLen (and i <= lastStart)
            int vecLimit = Math.Min(lastStart, hLen - 34);

            while (i <= vecLimit)
            {
                var u0a = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i))), vLowByte);
                var u0b = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16))), vLowByte);
                var b0 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(u0a.AsInt16(), u0b.AsInt16()).AsUInt64(), 0xD8).AsByte();

                var u1a = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 1))), vLowByte);
                var u1b = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 17))), vLowByte);
                var b1 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(u1a.AsInt16(), u1b.AsInt16()).AsUInt64(), 0xD8).AsByte();

                var u2a = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 2))), vLowByte);
                var u2b = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 18))), vLowByte);
                var b2 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(u2a.AsInt16(), u2b.AsInt16()).AsUInt64(), 0xD8).AsByte();

                var m0 = Avx2.And(
                    Avx2.Shuffle(vLo0, Avx2.And(b0, vNibble)),
                    Avx2.Shuffle(vHi0, Avx2.And(Avx2.ShiftRightLogical(b0.AsUInt16(), 4).AsByte(), vNibble)));
                var m1 = Avx2.And(
                    Avx2.Shuffle(vLo1, Avx2.And(b1, vNibble)),
                    Avx2.Shuffle(vHi1, Avx2.And(Avx2.ShiftRightLogical(b1.AsUInt16(), 4).AsByte(), vNibble)));
                var m2 = Avx2.And(
                    Avx2.Shuffle(vLo2, Avx2.And(b2, vNibble)),
                    Avx2.Shuffle(vHi2, Avx2.And(Avx2.ShiftRightLogical(b2.AsUInt16(), 4).AsByte(), vNibble)));

                var res = Avx2.And(Avx2.And(m0, m1), m2);
                uint nonZero = ~(uint)Avx2.MoveMask(Avx2.CompareEqual(res, vZero));

                if (nonZero != 0)
                {
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(nonZero);
                        nonZero &= nonZero - 1;
                        int cand = i + lane;
                        if (cand > lastStart) break;
                        byte bucketMask = res.GetElement(lane);
                        if (TryVerifyAt(ref hRef, hLen, cand, bucketMask, out matchLength))
                            return cand;
                    } while (nonZero != 0);
                }

                i += 32;
            }
        }
        else if (Avx2.IsSupported && _fpLen == 2 && hLen >= 34)
        {
            var vLo0 = _lo0;
            var vHi0 = _hi0;
            var vLo1 = _lo1;
            var vHi1 = _hi1;
            var vLowByte = Vector256.Create((ushort)0x00FF);
            var vNibble = Vector256.Create((byte)0x0F);
            var vZero = Vector256<byte>.Zero;

            // Safe upper bound so LoadUnsafe at i + 17 + 15 = i + 32 < hLen (and i <= lastStart)
            int vecLimit = Math.Min(lastStart, hLen - 33);

            while (i <= vecLimit)
            {
                // Pack low bytes of 32 consecutive UTF-16 chars starting at i
                var u0a = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i))), vLowByte);
                var u0b = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16))), vLowByte);
                var b0 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(u0a.AsInt16(), u0b.AsInt16()).AsUInt64(), 0xD8).AsByte();

                // Pack low bytes of 32 consecutive UTF-16 chars starting at i + 1
                var u1a = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 1))), vLowByte);
                var u1b = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 17))), vLowByte);
                var b1 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(u1a.AsInt16(), u1b.AsInt16()).AsUInt64(), 0xD8).AsByte();

                var m0 = Avx2.And(
                    Avx2.Shuffle(vLo0, Avx2.And(b0, vNibble)),
                    Avx2.Shuffle(vHi0, Avx2.And(Avx2.ShiftRightLogical(b0.AsUInt16(), 4).AsByte(), vNibble)));
                var m1 = Avx2.And(
                    Avx2.Shuffle(vLo1, Avx2.And(b1, vNibble)),
                    Avx2.Shuffle(vHi1, Avx2.And(Avx2.ShiftRightLogical(b1.AsUInt16(), 4).AsByte(), vNibble)));

                var res = Avx2.And(m0, m1);
                uint nonZero = ~(uint)Avx2.MoveMask(Avx2.CompareEqual(res, vZero));

                if (nonZero != 0)
                {
                    // Verify candidate lanes in ascending order (strict leftmost match!)
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(nonZero);
                        nonZero &= nonZero - 1;
                        int cand = i + lane;
                        if (cand > lastStart) break;
                        byte bucketMask = res.GetElement(lane);
                        if (TryVerifyAt(ref hRef, hLen, cand, bucketMask, out matchLength))
                            return cand;
                    } while (nonZero != 0);
                }

                i += 32;
            }
        }
        else if (Avx2.IsSupported && _fpLen == 1 && hLen >= 32)
        {
            var vLo0 = _lo0;
            var vHi0 = _hi0;
            var vLowByte = Vector256.Create((ushort)0x00FF);
            var vNibble = Vector256.Create((byte)0x0F);
            var vZero = Vector256<byte>.Zero;
            int vecLimit = hLen - 32;

            while (i <= vecLimit)
            {
                var u0a = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i))), vLowByte);
                var u0b = Avx2.And(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16))), vLowByte);
                var b0 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(u0a.AsInt16(), u0b.AsInt16()).AsUInt64(), 0xD8).AsByte();

                var res = Avx2.And(
                    Avx2.Shuffle(vLo0, Avx2.And(b0, vNibble)),
                    Avx2.Shuffle(vHi0, Avx2.And(Avx2.ShiftRightLogical(b0.AsUInt16(), 4).AsByte(), vNibble)));

                uint nonZero = ~(uint)Avx2.MoveMask(Avx2.CompareEqual(res, vZero));
                if (nonZero != 0)
                {
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(nonZero);
                        nonZero &= nonZero - 1;
                        int cand = i + lane;
                        byte bucketMask = res.GetElement(lane);
                        if (TryVerifyAt(ref hRef, hLen, cand, bucketMask, out matchLength))
                            return cand;
                    } while (nonZero != 0);
                }

                i += 32;
            }
        }
#endif

        // Scalar tail (or non-AVX2 platforms)
        byte[] firstMap = _firstLowByteBuckets;
        for (; i <= lastStart; i++)
        {
            byte bucketMask = firstMap[Unsafe.Add(ref hRef, i) & 0xFF];
            if (bucketMask != 0 && TryVerifyAt(ref hRef, hLen, i, bucketMask, out matchLength))
                return i;
        }

        matchLength = 0;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMatchExactAt(ReadOnlySpan<char> haystack, int pos, out int matchLength)
    {
        if (pos + _minLen > haystack.Length) { matchLength = 0; return false; }
        ref char hRef = ref MemoryMarshal.GetReference(haystack);
        byte bucketMask = _firstLowByteBuckets[Unsafe.Add(ref hRef, pos) & 0xFF];
        if (bucketMask == 0) { matchLength = 0; return false; }
        return TryVerifyAt(ref hRef, haystack.Length, pos, bucketMask, out matchLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryVerifyAt(ref char hRef, int hLen, int pos, byte bucketMask, out int matchLength)
    {
        int rem = hLen - pos;

        // Fast path: single bucket hit (most common!) — patterns in bucket are already in ascending priority order
        if ((bucketMask & (bucketMask - 1)) == 0)
        {
            int bucket = Polyfill.TrailingZeroCount((uint)bucketMask);
            int[] indices = _buckets[bucket];
            for (int k = 0; k < indices.Length; k++)
            {
                int idx = indices[k];
                string lit = _literals[idx];
                if (lit.Length <= rem && MatchesLiteralAt(ref hRef, hLen, pos, idx, lit))
                {
                    matchLength = lit.Length;
                    return true;
                }
            }
            matchLength = 0;
            return false;
        }

        // Multi-bucket hit: preserve strict ECMAScript left-to-right branch priority!
        for (int idx = 0; idx < _literals.Length; idx++)
        {
            if ((bucketMask & (1 << (idx & 7))) == 0) continue;
            string lit = _literals[idx];
            if (lit.Length <= rem && MatchesLiteralAt(ref hRef, hLen, pos, idx, lit))
            {
                matchLength = lit.Length;
                return true;
            }
        }

        matchLength = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesLiteralAt(ref char hRef, int hLen, int pos, int idx, string lit)
    {
        if (!_ignoreCase)
        {
            return SimdScanners.EqualsLiteralAt(ref hRef, pos, lit);
        }

        var asciiLit = _asciiIcLits![idx];
        if (asciiLit is not null)
        {
            return SimdScanners.EqualsAsciiIgnoreCaseAt(ref hRef, pos, asciiLit);
        }

        return SimdScanners.EqualsUnicodeIgnoreCaseAt(ref hRef, hLen, pos, lit, _unicodeMode);
    }
}
