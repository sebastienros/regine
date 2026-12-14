using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Regine.Compiler;

namespace Regine;

/// <summary>
/// Lock-free, fixed-size, direct-mapped compilation caches using inline XxHash64 (<c>slot = hash % size</c>):
/// <list type="bullet">
///   <item><b>Bytecode cache</b> (<see cref="MaxSize"/>, default 1024): caches parsed AST, prefilters, specialized SIMD matchers, and Tier-0 bytecode.</item>
///   <item><b>IL cache</b> (<see cref="IlMaxSize"/>, default 256): bounds the number of live cached Tier-1 <c>DynamicMethod</c> artifacts so native JIT code-heap memory stays strictly capped even when the bytecode cache is much larger.</item>
/// </list>
/// Hash collisions directly overwrite the target slot without locking, providing O(1) zero-allocation hits and bounded memory.
/// </summary>
public static class RegExpCache
{
    public const int DefaultMaxSize = 1024;
    public const int DefaultIlMaxSize = 256;

    private sealed class BytecodeCacheEntry
    {
        public readonly ulong Hash;
        public readonly string Pattern;
        public readonly RegExpFlags Flags;
        public readonly RegExpExecutionMode Mode;
        public readonly bool DisableIl;
        public readonly int MaxIlExpandedNodes;
        public readonly int BacktrackBudget;
        public readonly int TierUpThreshold;
        public readonly CompiledRegExpCore Core;

        public BytecodeCacheEntry(ulong hash, string pattern, RegExpFlags flags, RegExpOptions options, CompiledRegExpCore core)
        {
            Hash = hash;
            Pattern = pattern;
            Flags = flags;
            Mode = options.ExecutionMode;
            DisableIl = options.DisableIlCompilation;
            MaxIlExpandedNodes = options.MaxIlExpandedNodes;
            BacktrackBudget = options.BacktrackBudget;
            TierUpThreshold = options.TierUpThreshold;
            Core = core;
        }
    }

    private sealed class IlCacheEntry
    {
        public readonly ulong Hash;
        public readonly string Pattern;
        public readonly RegExpFlags Flags;
        public readonly int MaxIlExpandedNodes;
        public readonly CompiledIlArtifact Artifact;
        public readonly CompiledRegExpCore? Owner;

        public IlCacheEntry(
            ulong hash,
            string pattern,
            RegExpFlags flags,
            int maxIlExpandedNodes,
            CompiledIlArtifact artifact,
            CompiledRegExpCore? owner)
        {
            Hash = hash;
            Pattern = pattern;
            Flags = flags;
            MaxIlExpandedNodes = maxIlExpandedNodes;
            Artifact = artifact;
            Owner = owner;
        }
    }

    private const int IlAssociativity = 4;

    private static volatile BytecodeCacheEntry?[] s_bytecodeTable = new BytecodeCacheEntry?[DefaultMaxSize];
    private static volatile IlCacheEntry?[] s_ilTable = new IlCacheEntry?[DefaultIlMaxSize];
    private static int s_ilEvictClock;

    /// <summary>
    /// Number of direct-mapped slots in the Bytecode / Core cache (default 1024). Setting to 0 disables caching.
    /// </summary>
    public static int MaxSize
    {
        get => s_bytecodeTable.Length;
        set
        {
            int newSize = Math.Max(0, value);
            if (newSize == s_bytecodeTable.Length) return;
            s_bytecodeTable = newSize > 0 ? new BytecodeCacheEntry?[newSize] : [];
        }
    }

    /// <summary>
    /// Number of direct-mapped slots in the Tier-1 IL cache (default 256).
    /// Bounds the number of live cached <c>DynamicMethod</c> delegates; slot collisions evict the previous owner's IL artifact
    /// so it drops back to the Bytecode VM and releases native JIT memory for GC. Setting to 0 disables IL caching.
    /// </summary>
    public static int IlMaxSize
    {
        get => s_ilTable.Length;
        set
        {
            int newSize = Math.Max(0, value);
            var old = Interlocked.Exchange(ref s_ilTable, newSize > 0 ? new IlCacheEntry?[newSize] : []);
            EvictAllIlEntries(old);
        }
    }

    /// <summary>Approximate number of currently occupied slots in the Bytecode cache.</summary>
    public static int Count
    {
        get
        {
            var table = s_bytecodeTable;
            int count = 0;
            for (int i = 0; i < table.Length; i++)
                if (Volatile.Read(ref table[i]) is not null) count++;
            return count;
        }
    }

    /// <summary>Approximate number of currently occupied slots in the Tier-1 IL cache.</summary>
    public static int IlCount
    {
        get
        {
            var table = s_ilTable;
            int count = 0;
            for (int i = 0; i < table.Length; i++)
                if (Volatile.Read(ref table[i]) is not null) count++;
            return count;
        }
    }

    /// <summary>Clears both the Bytecode cache and the Tier-1 IL cache (evicting live IL artifacts for GC).</summary>
    public static void Clear()
    {
        ClearBytecodeCache();
        ClearIlCache();
    }

    /// <summary>Clears only the Bytecode / Core cache.</summary>
    public static void ClearBytecodeCache()
    {
        var table = s_bytecodeTable;
        for (int i = 0; i < table.Length; i++)
            Volatile.Write(ref table[i], null);
    }

    /// <summary>Clears only the Tier-1 IL cache and releases all cached IL delegates from their owning cores.</summary>
    public static void ClearIlCache()
    {
        EvictAllIlEntries(s_ilTable);
    }

    private static void EvictAllIlEntries(IlCacheEntry?[] table)
    {
        for (int i = 0; i < table.Length; i++)
        {
            var prev = Interlocked.Exchange(ref table[i], null);
            if (prev is not null)
                prev.Owner?.EvictIl(prev.Artifact);
        }
    }

    internal static CompiledRegExpCore GetOrCompile(string pattern, RegExpFlags flags, RegExpOptions options)
    {
        var table = s_bytecodeTable;
        int len = table.Length;
        if (len == 0)
            return CompiledRegExpCore.Create(pattern, flags, options, isCached: false);

        ulong hash = HashBytecodeKey(pattern, flags, options);
        int slot = GetSlot(hash, len);

        var entry = Volatile.Read(ref table[slot]);
        if (entry is not null
            && entry.Hash == hash
            && entry.Flags == flags
            && entry.Mode == options.ExecutionMode
            && entry.DisableIl == options.DisableIlCompilation
            && entry.MaxIlExpandedNodes == options.MaxIlExpandedNodes
            && entry.BacktrackBudget == options.BacktrackBudget
            && entry.TierUpThreshold == options.TierUpThreshold
            && string.Equals(entry.Pattern, pattern, StringComparison.Ordinal))
        {
            return entry.Core;
        }

        var core = CompiledRegExpCore.Create(pattern, flags, options, isCached: true);
        Volatile.Write(ref table[slot], new BytecodeCacheEntry(hash, pattern, flags, options, core));
        return core;
    }

    internal static CompiledIlArtifact? TryGetCachedIl(
        string pattern,
        RegExpFlags flags,
        int maxIlExpandedNodes,
        CompiledRegExpCore requester)
    {
        var table = s_ilTable;
        int len = table.Length;
        if (len == 0) return null;

        ulong hash = HashIlKey(pattern, flags, maxIlExpandedNodes);
        GetIlSetRange(hash, len, out int setBase, out int ways);

        for (int w = 0; w < ways; w++)
        {
            int slot = setBase + w;
            var entry = Volatile.Read(ref table[slot]);
            if (entry is not null
                && entry.Hash == hash
                && entry.Flags == flags
                && entry.MaxIlExpandedNodes == maxIlExpandedNodes
                && string.Equals(entry.Pattern, pattern, StringComparison.Ordinal))
            {
                if (!ReferenceEquals(entry.Owner, requester))
                {
                    // Update slot owner to the active CompiledRegExpCore reusing the same immutable DynamicMethod artifact
                    Volatile.Write(ref table[slot], new IlCacheEntry(hash, pattern, flags, maxIlExpandedNodes, entry.Artifact, requester));
                }
                return entry.Artifact;
            }
        }
        return null;
    }

    internal static void StoreCachedIl(
        string pattern,
        RegExpFlags flags,
        int maxIlExpandedNodes,
        CompiledIlArtifact artifact,
        CompiledRegExpCore owner)
    {
        var table = s_ilTable;
        int len = table.Length;
        if (len == 0) return;

        ulong hash = HashIlKey(pattern, flags, maxIlExpandedNodes);
        GetIlSetRange(hash, len, out int setBase, out int ways);
        var newEntry = new IlCacheEntry(hash, pattern, flags, maxIlExpandedNodes, artifact, owner);

        // 1. Reuse existing slot for the same key or claim an empty way in the 4-way set (avoids unnecessary evictions)
        for (int w = 0; w < ways; w++)
        {
            int slot = setBase + w;
            var existing = Volatile.Read(ref table[slot]);
            if (existing is null)
            {
                if (Interlocked.CompareExchange(ref table[slot], newEntry, null) is null)
                    return;
            }
            else if (existing.Hash == hash
                && existing.Flags == flags
                && existing.MaxIlExpandedNodes == maxIlExpandedNodes
                && string.Equals(existing.Pattern, pattern, StringComparison.Ordinal))
            {
                var prevSame = Interlocked.Exchange(ref table[slot], newEntry);
                if (prevSame is not null
                    && !ReferenceEquals(prevSame.Artifact, artifact)
                    && !ReferenceEquals(prevSame.Owner, owner))
                {
                    prevSame.Owner?.EvictIl(prevSame.Artifact);
                }
                return;
            }
        }

        // 2. All ways in this set are occupied: rotate victim slot and evict displaced owner's IL delegate
        int victimSlot = setBase + (int)((uint)Interlocked.Increment(ref s_ilEvictClock) % (uint)ways);
        var prev = Interlocked.Exchange(ref table[victimSlot], newEntry);
        if (prev is not null
            && !ReferenceEquals(prev.Artifact, artifact)
            && !ReferenceEquals(prev.Owner, owner))
        {
            // Evict displaced core's IL delegate so at most IlMaxSize cached DynamicMethods stay rooted!
            prev.Owner?.EvictIl(prev.Artifact);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetIlSetRange(ulong hash, int tableLength, out int setBase, out int ways)
    {
        if (tableLength <= IlAssociativity)
        {
            setBase = 0;
            ways = tableLength;
            return;
        }
        int setCount = tableLength / IlAssociativity;
        setBase = GetSlot(hash, setCount) * IlAssociativity;
        ways = IlAssociativity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetSlot(ulong hash, int tableLength) =>
        (tableLength & (tableLength - 1)) == 0
            ? (int)(hash & (ulong)(tableLength - 1))
            : (int)(hash % (uint)tableLength);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashBytecodeKey(string pattern, RegExpFlags flags, RegExpOptions options)
    {
        ulong seed = ((ulong)(uint)flags)
            | ((ulong)(byte)options.ExecutionMode << 16)
            | ((options.DisableIlCompilation ? 1UL : 0UL) << 24)
            | ((ulong)(uint)options.MaxIlExpandedNodes << 32);
        seed ^= ((ulong)(uint)options.BacktrackBudget * 0x9E3779B97F4A7C15UL)
            ^ BitOperations.RotateLeft((ulong)(uint)options.TierUpThreshold, 19);
        return XxHash64(MemoryMarshal.AsBytes(pattern.AsSpan()), seed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashIlKey(string pattern, RegExpFlags flags, int maxIlExpandedNodes)
    {
        ulong seed = ((ulong)(uint)flags) | ((ulong)(uint)maxIlExpandedNodes << 32);
        return XxHash64(MemoryMarshal.AsBytes(pattern.AsSpan()), seed);
    }

    /// <summary>
    /// Fast inline zero-allocation XxHash64 implementation (spec-accurate XXH64 constants &amp; avalanche).
    /// </summary>
    internal static ulong XxHash64(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        const ulong Prime1 = 11400714785074694791UL;
        const ulong Prime2 = 14029467366897019727UL;
        const ulong Prime3 = 1609587929392839161UL;
        const ulong Prime4 = 9650029242287828579UL;
        const ulong Prime5 = 2870177450012600261UL;

        int len = data.Length;
        ref byte src = ref MemoryMarshal.GetReference(data);
        int offset = 0;
        ulong hash;

        if (len >= 32)
        {
            ulong v1 = seed + Prime1 + Prime2;
            ulong v2 = seed + Prime2;
            ulong v3 = seed;
            ulong v4 = seed - Prime1;

            int limit = len - 32;
            do
            {
                v1 = Round(v1, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset)));
                v2 = Round(v2, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset + 8)));
                v3 = Round(v3, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset + 16)));
                v4 = Round(v4, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset + 24)));
                offset += 32;
            }
            while (offset <= limit);

            hash = BitOperations.RotateLeft(v1, 1)
                + BitOperations.RotateLeft(v2, 7)
                + BitOperations.RotateLeft(v3, 12)
                + BitOperations.RotateLeft(v4, 18);

            hash = MergeRound(hash, v1);
            hash = MergeRound(hash, v2);
            hash = MergeRound(hash, v3);
            hash = MergeRound(hash, v4);
        }
        else
        {
            hash = seed + Prime5;
        }

        hash += (ulong)len;

        while (offset + 8 <= len)
        {
            ulong k1 = Round(0, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset)));
            hash ^= k1;
            hash = BitOperations.RotateLeft(hash, 27) * Prime1 + Prime4;
            offset += 8;
        }

        if (offset + 4 <= len)
        {
            hash ^= Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, offset)) * Prime1;
            hash = BitOperations.RotateLeft(hash, 23) * Prime2 + Prime3;
            offset += 4;
        }

        while (offset < len)
        {
            hash ^= Unsafe.Add(ref src, offset) * Prime5;
            hash = BitOperations.RotateLeft(hash, 11) * Prime1;
            offset++;
        }

        // Avalanche
        hash ^= hash >> 33;
        hash *= Prime2;
        hash ^= hash >> 29;
        hash *= Prime3;
        hash ^= hash >> 32;
        return hash;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Round(ulong acc, ulong input)
        {
            acc += input * Prime2;
            acc = BitOperations.RotateLeft(acc, 31);
            return acc * Prime1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong MergeRound(ulong acc, ulong val)
        {
            val = Round(0, val);
            acc ^= val;
            return acc * Prime1 + Prime4;
        }
    }
}
