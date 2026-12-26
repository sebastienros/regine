using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
#if !NETSTANDARD2_0
using MicroJit.Ir;
using MicroJit.Runtime;
#endif
using Regine.Analysis;
using Regine.Bytecode;
using Regine.Compiler;
using Regine.FastPaths;
using Regine.Linear;
using Regine.Parser;

namespace Regine;

/// <summary>
/// Immutable, thread-safe compiled RegExp core (shared across Regine instances &amp; cached by RegExpCache).
/// Orchestrates all execution engines:
///   1. Zero-Compile Specialized SIMD Fast Paths (Literal, MultiLiteral SearchValues, CharClassRun)
///   2. Tier-0 Irregexp Bytecode VM (instant cold first run!)
///   3. Tier-1 DynamicMethod IL JIT (automatic tier-up on repeated runs, works on net481, net10.0, net11.0!)
///   4. MicroJit Native x64/ARM64 Backend (100% NativeAOT-compatible, zero Reflection.Emit!)
///   5. Non-Backtracking Linear-Time Engine (Lazy DFA / PikeVM ReDoS fallback!)
/// </summary>
internal sealed class CompiledRegExpCore
{
    [ThreadStatic]
    private static int[]? t_ilBtStack;

#if !NETSTANDARD2_0
    private static readonly ExecutionOptions s_microJitInfiniteFuel = new() { Fuel = long.MaxValue / 2, MaxRecursionDepth = 64 };
    private static readonly ExecutionOptions s_microJitTimeoutChunkFuel = new() { Fuel = 50_000, MaxRecursionDepth = 64 };
    private static readonly ExecutionOptions s_microJitFastInfiniteFuel = new() { Fuel = long.MaxValue / 2, MaxRecursionDepth = 64, SuppressGcTransition = true };
    private static readonly ExecutionOptions s_microJitFastTimeoutChunkFuel = new() { Fuel = 50_000, MaxRecursionDepth = 64, SuppressGcTransition = true };
#endif

    public readonly string Source;
    public readonly RegExpFlags Flags;
    public readonly AnalyzedRegExp Analyzed;
    public readonly SpecializedMatcher? Specialized;
    public readonly BytecodeProgram? Bytecode;
    public readonly int CaptureCount;
    public readonly int BacktrackBudget;
    public readonly RegExpExecutionMode Mode;
    public readonly int TierUpThreshold;
    public readonly int IlTierUpThreshold;
    public readonly bool DisableIlCompilation;
    public readonly bool DisableMicroJitCompilation;
    public readonly int MaxIlExpandedNodes;
    public readonly bool IsCached;

    // Tier-2 Optimizing JIT state (DynamicMethod IL; atomically swapped/evicted via single reference)
    private volatile CompiledIlArtifact? _jitArtifact;
    // Tier-1 Baseline Native JIT state (MicroJit x64/ARM64; atomically swapped/evicted via single reference)
    private volatile CompiledMicroJitArtifact? _microJitArtifact;
    private int _ticks;
    // 0 = Tier-0 initial, 1 = Tier-1 MicroJit compiling, 2 = Tier-1 MicroJit active (eligible for Tier-2 IL),
    // 3 = Tier-2 IL compiling, 4 = terminal (Tier-2 IL active or all applicable tiers exhausted/evicted)
    private int _tierUpState;

    // Optional test/benchmark override to exercise the !IsDynamicCodeSupported (NativeAOT) code path on JIT runtimes.
    internal static bool DisableDynamicCodeForTesting;

    // Linear engine (lazily populated on ReDoS fallback, ambiguous nested quantifiers, IL/MicroJit-ineligible IsMatch, or Linear mode)
    private volatile LinearEngine? _linearEngine;
    private volatile bool _preferLinear;
    private volatile bool _useLinearForIsMatch;
    private bool _linearAttempted;

    private CompiledRegExpCore(
        string source,
        RegExpFlags flags,
        AnalyzedRegExp analyzed,
        SpecializedMatcher? specialized,
        BytecodeProgram? bytecode,
        RegExpOptions options,
        bool isCached)
    {
        Source = source;
        Flags = flags;
        Analyzed = analyzed;
        Specialized = specialized;
        Bytecode = bytecode;
        CaptureCount = analyzed.Parsed.CaptureCount;
        BacktrackBudget = options.BacktrackBudget;
        Mode = options.ExecutionMode;
        TierUpThreshold = options.TierUpThreshold;
        IlTierUpThreshold = options.IlTierUpThreshold;
        DisableIlCompilation = options.DisableIlCompilation;
        DisableMicroJitCompilation = options.DisableMicroJitCompilation;
        MaxIlExpandedNodes = options.MaxIlExpandedNodes;
        IsCached = isCached;

        if (specialized is null)
        {
            if (options.ExecutionMode == RegExpExecutionMode.Compiled)
            {
                TryCompileEagerIlOrFallback();
            }
            else if (options.ExecutionMode == RegExpExecutionMode.MicroJit)
            {
                TryCompileEagerMicroJit();
            }
            else if (options.ExecutionMode == RegExpExecutionMode.Linear
                || (options.ExecutionMode == RegExpExecutionMode.AutoTierUp && analyzed.HasAmbiguousNestedQuantifier))
            {
                _linearEngine = LinearEngine.TryCompile(analyzed);
                _linearAttempted = true;
                if (_linearEngine is not null)
                    _preferLinear = true;
            }
        }
    }

    public static CompiledRegExpCore Create(string pattern, RegExpFlags flags, RegExpOptions options, bool isCached = false)
    {
        options = options.NormalizeAndValidate();

        var parsed = RegExpParser.Parse(pattern.AsSpan(), flags);
        var analyzed = RegExpAnalyzer.Analyze(parsed);

        SpecializedMatcher? specialized = null;
        BytecodeProgram? bytecode = null;

        if (options.ExecutionMode != RegExpExecutionMode.Linear)
        {
            specialized = SpecializedMatcher.TryCreate(analyzed);
        }

        if (specialized is null)
        {
            // Bytecode compilation is ultra-fast (~2-10us) and serves both Tier-0 and fallback for IL/MicroJit-ineligible patterns
            bytecode = BytecodeCompiler.Compile(analyzed);
        }

        return new CompiledRegExpCore(pattern, flags, analyzed, specialized, bytecode, options, isCached);
    }

    public bool IsTier1Compiled => _jitArtifact is not null;
    public bool IsMicroJitCompiled => _microJitArtifact is { IsDisposed: false };
    internal int MicroJitMachineCodeBytes => _microJitArtifact?.MachineCodeBytes ?? 0;
    internal CompiledMicroJitArtifact? ActiveMicroJit => _microJitArtifact;
    internal bool PreferLinear => _preferLinear;

    private bool CanUseIl =>
        !DisableIlCompilation && MaxIlExpandedNodes > 0
        && (!IsCached || RegExpCache.IlMaxSize > 0)
        && Polyfill.IsDynamicCodeSupported && !DisableDynamicCodeForTesting;

    private bool CanUseMicroJit =>
        !DisableMicroJitCompilation && MicroJitCompiler.IsSupported && Bytecode is not null
        && (!IsCached || RegExpCache.MicroJitMaxSize > 0);

    internal void EvictIl(CompiledIlArtifact expected)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _jitArtifact, null, expected), expected))
        {
            // Demote cleanly to Tier-0 Bytecode VM (+ Lazy DFA IsMatch when eligible) rather than
            // resetting _tierUpState = 0, preventing infinite JIT-compile/evict ping-pong under slot contention.
            Interlocked.Exchange(ref _tierUpState, 4);
            if (Bytecode is not { IsDeterministic: true }
                && Analyzed.IsLinearEligible && GetOrBuildLinearEngine() is { SupportsLazyDfa: true })
            {
                _useLinearForIsMatch = true;
            }
        }
    }

    internal void EvictMicroJit(CompiledMicroJitArtifact expected)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _microJitArtifact, null, expected), expected))
        {
            Interlocked.Exchange(ref _tierUpState, 4);
            expected.ReleaseOwner();
        }
    }

    private bool TryInstallMicroJit()
    {
        if (!CanUseMicroJit)
            return false;

        CompiledMicroJitArtifact? compiled = IsCached
            ? RegExpCache.TryGetCachedMicroJit(Source, Flags)
            : null;

        bool fromCache = compiled is not null;
        compiled ??= MicroJitCompiler.TryCompile(Bytecode!);
        if (compiled is null)
            return false;

        _microJitArtifact = compiled;
        if (IsCached && !fromCache)
            RegExpCache.StoreCachedMicroJit(Source, Flags, compiled, this);
        return true;
    }

    private bool TryInstallIl()
    {
        if (!CanUseIl)
            return false;

        CompiledIlArtifact? compiled = IsCached
            ? RegExpCache.TryGetCachedIl(Source, Flags, MaxIlExpandedNodes, this)
            : null;

        bool fromIlCache = compiled is not null;
        compiled ??= IlCompiler.TryCompile(Analyzed, MaxIlExpandedNodes);
        if (compiled is null)
            return false;

        _jitArtifact = compiled;
        if (IsCached && !fromIlCache)
            RegExpCache.StoreCachedIl(Source, Flags, MaxIlExpandedNodes, compiled, this);
        return true;
    }

    private void TryPromoteLazyDfaForIsMatch()
    {
        if (Bytecode is not { IsDeterministic: true }
            && Analyzed.IsLinearEligible && GetOrBuildLinearEngine() is { SupportsLazyDfa: true })
        {
            _useLinearForIsMatch = true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryCompileEagerMicroJit()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 1, 0) != 0)
            return;

        TryInstallMicroJit();
        Volatile.Write(ref _tierUpState, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryCompileEagerIlOrFallback()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 3, 0) != 0)
            return;

        if (TryInstallIl())
        {
            Volatile.Write(ref _tierUpState, 4);
            return;
        }

        // On NativeAOT (!IsDynamicCodeSupported) or when IL is disabled/exceeds MaxIlExpandedNodes,
        // fall back cleanly to MicroJit (unless disabled) before Lazy DFA / Bytecode VM.
        if (!TryInstallMicroJit())
            TryPromoteLazyDfaForIsMatch();

        Volatile.Write(ref _tierUpState, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryTierUpFromTier0()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 1, 0) != 0)
            return;

        bool canLaterPromoteToIl = CanUseIl;

        // Tier-1: MicroJit baseline native JIT (unless IL is already scheduled immediately at or before TierUpThreshold)
        if ((!canLaterPromoteToIl || IlTierUpThreshold > TierUpThreshold) && TryInstallMicroJit())
        {
            Volatile.Write(ref _tierUpState, canLaterPromoteToIl ? 2 : 4);
            return;
        }

        // MicroJit unavailable, disabled, or pattern ineligible (e.g. Unicode /u, MultilineStartAnchor):
        // try Tier-2 DynamicMethod IL directly, otherwise promote Lazy DFA IsMatch when eligible.
        if (!TryInstallIl())
            TryPromoteLazyDfaForIsMatch();

        Volatile.Write(ref _tierUpState, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryTierUpFromMicroJitToIl()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 3, 2) != 2)
            return;

        if (TryInstallIl())
        {
            // Release Tier-1 MicroJit artifact so we never hold both MicroJit and IL native code per core.
            var oldMj = Interlocked.Exchange(ref _microJitArtifact, null);
            oldMj?.ReleaseOwner();
        }

        Volatile.Write(ref _tierUpState, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private LinearEngine? GetOrBuildLinearEngine()
    {
        if (_linearEngine is not null) return _linearEngine;
        if (_linearAttempted) return null;
        _linearAttempted = true;
        var engine = LinearEngine.TryCompile(Analyzed);
        _linearEngine = engine;
        return engine;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void ThrowTimeout(TimeSpan timeout) =>
        throw new RegExpMatchTimeoutException(Source, timeout);

    /// <summary>
    /// Checks a deadline encoded as: 0 = infinite, &lt; 0 = deferred duration (-timeoutTicks), &gt; 0 = materialized timestamp.
    /// Materializes a deferred deadline lazily on the first periodic stride check, avoiding Stopwatch.GetTimestamp() on short calls.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CheckDeadline(ref long deadlineTicks)
    {
        long d = deadlineTicks;
        if (d == 0) return false;
        long now = Stopwatch.GetTimestamp();
        if (d < 0)
        {
            long duration = -d;
            long mat = (long.MaxValue - now <= duration) ? long.MaxValue : now + duration;
            deadlineTicks = mat == 0 ? 1 : mat;
            return false;
        }
        return now >= d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private unsafe MatchStatus RunIl(
        CompiledIlArtifact jit,
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        Span<int> captureRegisters,
        long deadlineTicks)
    {
        var res = jit.Resources;
        if (!res.NeedsBacktrack)
        {
            int[]? unused = null;
            fixed (char* pText = &MemoryMarshal.GetReference(text))
            fixed (int* pCaps = &MemoryMarshal.GetReference(captureRegisters))
            {
                return jit.Delegate(pText, startIndex, sticky, pCaps, res, BacktrackBudget, ref unused, deadlineTicks, text.Length);
            }
        }
        return RunIlWithThreadStaticStack(jit, text, startIndex, sticky, captureRegisters, deadlineTicks);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private unsafe MatchStatus RunIlWithThreadStaticStack(
        CompiledIlArtifact jit,
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        Span<int> captureRegisters,
        long deadlineTicks)
    {
        var res = jit.Resources;
        int[]? localBt = t_ilBtStack;
        t_ilBtStack = null;
        try
        {
            fixed (char* pText = &MemoryMarshal.GetReference(text))
            fixed (int* pCaps = &MemoryMarshal.GetReference(captureRegisters))
            {
                return jit.Delegate(pText, startIndex, sticky, pCaps, res, BacktrackBudget, ref localBt, deadlineTicks, text.Length);
            }
        }
        finally
        {
            if (localBt is not null && localBt.Length <= 16_384)
                t_ilBtStack = localBt;
        }
    }

#if !NETSTANDARD2_0
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ExecutionOptions GetMicroJitExecutionOptions(CompiledMicroJitArtifact mj, int textLength, long deadlineTicks)
    {
        // Suppress GC transition only for helper-free bounded single-match invocations (<= 64K chars = 128 KB,
        // matching MicroJit's acyclic scan cap, and either non-backtracking or strictly bounded BacktrackBudget).
        bool suppressGc = textLength <= 65_536 && (!mj.NeedsBacktrack || (BacktrackBudget > 0 && BacktrackBudget <= 8_192));
        if (deadlineTicks == 0)
            return suppressGc ? s_microJitFastInfiniteFuel : s_microJitInfiniteFuel;
        return suppressGc ? s_microJitFastTimeoutChunkFuel : s_microJitTimeoutChunkFuel;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private MatchStatus RunMicroJitMatch(
        CompiledMicroJitArtifact mj,
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        Span<int> captureRegisters,
        bool writeCaps,
        long deadlineTicks)
    {
        if (deadlineTicks != 0 && CheckDeadline(ref deadlineTicks))
            return MatchStatus.TimedOut;

        int mode = sticky ? CompiledMicroJitArtifact.ModeMatchSticky : CompiledMicroJitArtifact.ModeMatchOnce;
        bool needCaps = writeCaps && mj.CaptureCount > 0;
        var execOpts = GetMicroJitExecutionOptions(mj, text.Length, deadlineTicks);

        try
        {
            long res;
            if (!mj.NeedsScratchBufferForMatch(needCaps))
            {
                res = mj.ExecFn.InvokeWithReadOnlyChars(text, startIndex, mode, BacktrackBudget, 0, options: execOpts);
            }
            else if (needCaps && !mj.NeedsBacktrack && mj.LoopRegCount == 0)
            {
                // Deterministic capturing pattern (e.g. IsoDate): write captures directly into caller's span!
                res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                    text,
                    MemoryMarshal.Cast<int, char>(captureRegisters),
                    startIndex, mode, BacktrackBudget, 1, options: execOpts);
            }
            else
            {
                int capRegInts = (needCaps || mj.NeedsCapsForExecution) && mj.CaptureCount > 0
                    ? (mj.CaptureCount + 1) * 2
                    : 0;
                int minInts = capRegInts + mj.LoopRegCount + 96;
                if (minInts <= 256)
                {
                    Span<int> scratch = stackalloc int[256];
                    res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                        text,
                        MemoryMarshal.Cast<int, char>(scratch),
                        startIndex, mode, BacktrackBudget, needCaps ? 1 : 0, options: execOpts);

                    if (res >= 0)
                    {
                        if (needCaps)
                            scratch.Slice(2, capRegInts - 2).CopyTo(captureRegisters.Slice(2, capRegInts - 2));
                        if (captureRegisters.Length >= 2)
                        {
                            captureRegisters[0] = (int)((ulong)res >> 32);
                            captureRegisters[1] = (int)(uint)res;
                        }
                        return MatchStatus.Matched;
                    }
                    if (res == CompiledMicroJitArtifact.ResultStackOverflow)
                        return RunMicroJitMatchPooled(mj, text, startIndex, mode, captureRegisters, needCaps, capRegInts, deadlineTicks, execOpts);
                }
                else
                {
                    return RunMicroJitMatchPooled(mj, text, startIndex, mode, captureRegisters, needCaps, capRegInts, deadlineTicks, execOpts);
                }
            }

            if (res >= 0)
            {
                if (captureRegisters.Length >= 2)
                {
                    captureRegisters[0] = (int)((ulong)res >> 32);
                    captureRegisters[1] = (int)(uint)res;
                }
                return MatchStatus.Matched;
            }
            if (res == CompiledMicroJitArtifact.ResultNoMatch)
                return MatchStatus.NoMatch;
            if (res == CompiledMicroJitArtifact.ResultBacktrackLimitExceeded)
                return MatchStatus.BacktrackLimitExceeded;
        }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.FuelExhausted)
        {
            if (deadlineTicks != 0 && CheckDeadline(ref deadlineTicks))
                return MatchStatus.TimedOut;
        }
        catch (ObjectDisposedException)
        {
            // Concurrent cache eviction race: fall back cleanly to Tier-0 Bytecode VM
        }

        return FallbackMicroJitToBytecode(text, startIndex, sticky, captureRegisters, deadlineTicks);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private MatchStatus FallbackMicroJitToBytecode(
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        Span<int> captureRegisters,
        long deadlineTicks)
    {
        int reqLen = (CaptureCount + 1) * 2;
        if (captureRegisters.Length >= reqLen)
            return BytecodeInterpreter.Execute(Bytecode!, text, startIndex, sticky, captureRegisters, BacktrackBudget, deadlineTicks);

        Span<int> fbRegs = reqLen <= 64 ? stackalloc int[reqLen] : new int[reqLen];
        return BytecodeInterpreter.Execute(Bytecode!, text, startIndex, sticky, fbRegs, BacktrackBudget, deadlineTicks);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private MatchStatus RunMicroJitMatchPooled(
        CompiledMicroJitArtifact mj,
        ReadOnlySpan<char> text,
        int startIndex,
        int mode,
        Span<int> captureRegisters,
        bool needCaps,
        int capRegInts,
        long deadlineTicks,
        ExecutionOptions execOpts)
    {
        int[] rented = ArrayPool<int>.Shared.Rent(Math.Max(16_384, capRegInts + mj.LoopRegCount + 1024));
        try
        {
            long res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                text,
                MemoryMarshal.Cast<int, char>(rented.AsSpan()),
                startIndex, mode, BacktrackBudget, needCaps ? 1 : 0, options: execOpts);

            if (res >= 0)
            {
                if (needCaps)
                    rented.AsSpan(2, capRegInts - 2).CopyTo(captureRegisters.Slice(2, capRegInts - 2));
                if (captureRegisters.Length >= 2)
                {
                    captureRegisters[0] = (int)((ulong)res >> 32);
                    captureRegisters[1] = (int)(uint)res;
                }
                return MatchStatus.Matched;
            }
            if (res == CompiledMicroJitArtifact.ResultNoMatch)
                return MatchStatus.NoMatch;
            if (res == CompiledMicroJitArtifact.ResultBacktrackLimitExceeded)
                return MatchStatus.BacktrackLimitExceeded;
        }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.FuelExhausted)
        {
            if (deadlineTicks != 0 && CheckDeadline(ref deadlineTicks))
                return MatchStatus.TimedOut;
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }

        return FallbackMicroJitToBytecode(text, startIndex, mode == CompiledMicroJitArtifact.ModeMatchSticky, captureRegisters, deadlineTicks);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int RunMicroJitCount(
        CompiledMicroJitArtifact mj,
        ReadOnlySpan<char> text,
        int startIndex)
    {
        try
        {
            long res;
            if (!mj.NeedsScratchBufferForCount)
            {
                res = mj.ExecFn.InvokeWithReadOnlyChars(
                    text,
                    startIndex,
                    CompiledMicroJitArtifact.ModeCountMatches,
                    BacktrackBudget,
                    0,
                    options: s_microJitInfiniteFuel);
            }
            else
            {
                Span<int> scratch = stackalloc int[256];
                res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                    text,
                    MemoryMarshal.Cast<int, char>(scratch),
                    startIndex,
                    CompiledMicroJitArtifact.ModeCountMatches,
                    BacktrackBudget,
                    0,
                    options: s_microJitInfiniteFuel);

                if (res == CompiledMicroJitArtifact.ResultStackOverflow)
                {
                    int[] rented = ArrayPool<int>.Shared.Rent(16_384);
                    try
                    {
                        res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                            text,
                            MemoryMarshal.Cast<int, char>(rented.AsSpan()),
                            startIndex,
                            CompiledMicroJitArtifact.ModeCountMatches,
                            BacktrackBudget,
                            0,
                            options: s_microJitInfiniteFuel);
                    }
                    finally
                    {
                        ArrayPool<int>.Shared.Return(rented);
                    }
                }
            }

            if (res >= 0)
                return (int)res;
        }
        catch (JitTrapException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        return -1;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int FindMatchesMicroJit(
        CompiledMicroJitArtifact mj,
        ReadOnlySpan<char> input,
        int startIndex,
        Span<RegExpMatchSpan> destination,
        long deadlineTicks,
        TimeSpan matchTimeout)
    {
        var execOpts = GetMicroJitExecutionOptions(mj, input.Length, deadlineTicks);
        bool needScratch = mj.NeedsScratchBufferForCount;
        Span<int> scratch = needScratch ? stackalloc int[256] : default;
        Span<char> scratchChars = needScratch ? MemoryMarshal.Cast<int, char>(scratch) : default;
        int count = 0;
        int pos = startIndex;
        int len = input.Length;

        try
        {
            using var session = mj.ExecFn.CreateSession(execOpts);
            while (count < destination.Length && pos <= len)
            {
                if (count > 0 && deadlineTicks != 0 && (count & 63) == 0 && CheckDeadline(ref deadlineTicks))
                    ThrowTimeout(matchTimeout);

                long res = needScratch
                    ? session.InvokeWithCharsReadAndWrite(input, scratchChars, pos, CompiledMicroJitArtifact.ModeMatchOnce, BacktrackBudget, 0)
                    : session.InvokeWithReadOnlyChars(input, pos, CompiledMicroJitArtifact.ModeMatchOnce, BacktrackBudget, 0);

                if (res >= 0)
                {
                    int s = (int)((ulong)res >> 32);
                    int e = (int)(uint)res;
                    int mLen = e - s;
                    destination[count++] = new RegExpMatchSpan(s, mLen);
                    if (mLen == 0)
                        break;
                    pos = e;
                    continue;
                }

                if (res == CompiledMicroJitArtifact.ResultNoMatch)
                    break;

                // Stack overflow, backtrack budget exceeded, or trap: fall back to general Execute for remaining matches
                return FinishFindMatchesFallback(input, pos, destination, count, deadlineTicks, matchTimeout);
            }
            return count;
        }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.FuelExhausted)
        {
            if (deadlineTicks != 0 && CheckDeadline(ref deadlineTicks))
                ThrowTimeout(matchTimeout);
        }
        catch (ObjectDisposedException)
        {
        }

        return FinishFindMatchesFallback(input, pos, destination, count, deadlineTicks, matchTimeout);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int FinishFindMatchesFallback(
        ReadOnlySpan<char> input,
        int pos,
        Span<RegExpMatchSpan> destination,
        int count,
        long deadlineTicks,
        TimeSpan matchTimeout)
    {
        int regLen = (CaptureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
        int len = input.Length;
        while (count < destination.Length && pos <= len)
        {
            if (count > 0 && deadlineTicks != 0 && (count & 63) == 0 && CheckDeadline(ref deadlineTicks))
                ThrowTimeout(matchTimeout);

            if (!Execute(input, pos, sticky: false, regs, deadlineTicks, matchTimeout, writeCaps: false))
                break;

            int s = regs[0];
            int e = regs[1];
            int mLen = e - s;
            destination[count++] = new RegExpMatchSpan(s, mLen);
            if (mLen == 0)
                break;

            pos = e;
        }
        return count;
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TickAutoTierUp()
    {
        int state = Volatile.Read(ref _tierUpState);
        if (state == 0)
        {
            if (Interlocked.Increment(ref _ticks) > TierUpThreshold)
                TryTierUpFromTier0();
        }
        else if (state == 2)
        {
            if (Interlocked.Increment(ref _ticks) > IlTierUpThreshold)
                TryTierUpFromMicroJitToIl();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Execute(
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        Span<int> captureRegisters,
        long deadlineTicks = 0,
        TimeSpan matchTimeout = default,
        bool writeCaps = true)
    {
        // ECMA-262 / V8 (tc39/ecma262#128, #2511): In Unicode mode (/u or /v), if startIndex points
        // to the trailing low surrogate of a surrogate pair, snap back to the start of that code point.
        if (startIndex > 0 && startIndex < text.Length && Flags.IsUnicodeMode()
            && char.IsLowSurrogate(text[startIndex]) && char.IsHighSurrogate(text[startIndex - 1]))
        {
            startIndex--;
        }

        // Engine 1: Zero-compile specialized SIMD fast paths (O(n) non-backtracking; instant first run & peak repeated speed!)
        if (Specialized is not null)
        {
            if (Specialized.TryFindMatch(text, startIndex, sticky, out int s, out int e))
            {
                captureRegisters[0] = s;
                captureRegisters[1] = e;
                return true;
            }
            return false;
        }

        // Engine 5 (Linear Mode or promoted ReDoS-safe pattern): Lazy DFA / PikeVM
        if (_preferLinear && _linearEngine is not null)
        {
            var linStatus = _linearEngine.TryMatch(text, startIndex, sticky, captureRegisters, deadlineTicks);
            if (linStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
            return linStatus == MatchStatus.Matched;
        }

        // Engine 3: Tier-2 DynamicMethod IL Optimizing JIT (if already promoted!)
        var jit = _jitArtifact;
        if (jit is not null)
        {
            var status = RunIl(jit, text, startIndex, sticky, captureRegisters, deadlineTicks);
            if (status == MatchStatus.Matched) return true;
            if (status == MatchStatus.NoMatch) return false;
            if (status == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
            return ExecuteLinearFallback(text, startIndex, sticky, captureRegisters, deadlineTicks, matchTimeout);
        }

        // 3-Tier Auto Tier-Up tick counter (Tier-0 Bytecode -> Tier-1 MicroJit -> Tier-2 DynamicMethod IL)
        if (Mode == RegExpExecutionMode.AutoTierUp)
        {
            TickAutoTierUp();
            jit = _jitArtifact;
            if (jit is not null)
            {
                var status = RunIl(jit, text, startIndex, sticky, captureRegisters, deadlineTicks);
                if (status == MatchStatus.Matched) return true;
                if (status == MatchStatus.NoMatch) return false;
                if (status == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
                return ExecuteLinearFallback(text, startIndex, sticky, captureRegisters, deadlineTicks, matchTimeout);
            }
        }

#if !NETSTANDARD2_0
        // Engine 4: Tier-1 MicroJit Native x64/ARM64 Baseline JIT (100% NativeAOT-compatible!)
        var mj = _microJitArtifact;
        if (mj is not null)
        {
            var mjStatus = RunMicroJitMatch(mj, text, startIndex, sticky, captureRegisters, writeCaps, deadlineTicks);
            if (mjStatus == MatchStatus.Matched) return true;
            if (mjStatus == MatchStatus.NoMatch) return false;
            if (mjStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
            return ExecuteLinearFallback(text, startIndex, sticky, captureRegisters, deadlineTicks, matchTimeout);
        }
#endif

        // Engine 2: Tier-0 Irregexp Bytecode VM
        var vmStatus = BytecodeInterpreter.Execute(Bytecode!, text, startIndex, sticky, captureRegisters, BacktrackBudget, deadlineTicks);
        if (vmStatus == MatchStatus.Matched) return true;
        if (vmStatus == MatchStatus.NoMatch) return false;
        if (vmStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
        return ExecuteLinearFallback(text, startIndex, sticky, captureRegisters, deadlineTicks, matchTimeout);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatchFast(
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        long deadlineTicks = 0,
        TimeSpan matchTimeout = default)
    {
        if (startIndex > 0 && startIndex < text.Length && Flags.IsUnicodeMode()
            && char.IsLowSurrogate(text[startIndex]) && char.IsHighSurrogate(text[startIndex - 1]))
        {
            startIndex--;
        }

        if (Specialized is not null)
        {
            return Specialized.IsMatchFast(text, startIndex, sticky);
        }

        if ((_preferLinear || _useLinearForIsMatch) && _linearEngine is not null)
        {
            var linStatus = _linearEngine.IsMatch(text, startIndex, sticky, deadlineTicks);
            if (linStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
            return linStatus == MatchStatus.Matched;
        }

        if (Mode == RegExpExecutionMode.AutoTierUp)
            TickAutoTierUp();

        var jit = _jitArtifact;
        if (jit is not null)
        {
            int regLenIl = (CaptureCount + 1) * 2;
            Span<int> regsIl = regLenIl <= 64 ? stackalloc int[regLenIl] : new int[regLenIl];
            var ilStatus = RunIl(jit, text, startIndex, sticky, regsIl, deadlineTicks);
            if (ilStatus == MatchStatus.Matched) return true;
            if (ilStatus == MatchStatus.NoMatch) return false;
            if (ilStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
            return ExecuteLinearFallback(text, startIndex, sticky, regsIl, deadlineTicks, matchTimeout);
        }

#if !NETSTANDARD2_0
        var mj = _microJitArtifact;
        if (mj is not null)
        {
            var mjStatus = RunMicroJitMatch(mj, text, startIndex, sticky, default, writeCaps: false, deadlineTicks);
            if (mjStatus == MatchStatus.Matched) return true;
            if (mjStatus == MatchStatus.NoMatch) return false;
            if (mjStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
            int regLenFb = (CaptureCount + 1) * 2;
            Span<int> regsFb = regLenFb <= 64 ? stackalloc int[regLenFb] : new int[regLenFb];
            return ExecuteLinearFallback(text, startIndex, sticky, regsFb, deadlineTicks, matchTimeout);
        }
#endif

        if (Bytecode is { IsDeterministic: true })
        {
            var detStatus = BytecodeInterpreter.IsMatchDeterministic(Bytecode, text, startIndex, sticky, deadlineTicks);
            if (detStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
            return detStatus == MatchStatus.Matched;
        }

        int regLen = (CaptureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
        var vmStatus = BytecodeInterpreter.Execute(Bytecode!, text, startIndex, sticky, regs, BacktrackBudget, deadlineTicks);
        if (vmStatus == MatchStatus.Matched) return true;
        if (vmStatus == MatchStatus.NoMatch) return false;
        if (vmStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
        return ExecuteLinearFallback(text, startIndex, sticky, regs, deadlineTicks, matchTimeout);
    }

    public int CountMatchesFast(
        ReadOnlySpan<char> text,
        int startIndex,
        long deadlineTicks = 0,
        TimeSpan matchTimeout = default)
    {
        if (Specialized is not null)
        {
            if (deadlineTicks == 0)
                return Specialized.CountMatches(text, startIndex);

            int specCount = 0;
            int spPos = startIndex;
            int spLen = text.Length;
            bool spUni = Flags.IsUnicodeMode();
            while (spPos <= spLen)
            {
                if (specCount > 0 && (specCount & 255) == 0 && CheckDeadline(ref deadlineTicks))
                    ThrowTimeout(matchTimeout);
                if (!Specialized.TryFindMatch(text, spPos, sticky: false, out int s, out int e))
                    break;
                specCount++;
                spPos = e == s ? AdvanceStringIndex(text, e, spUni) : e;
            }
            return specCount;
        }

        if (Mode == RegExpExecutionMode.AutoTierUp)
            TickAutoTierUp();

#if !NETSTANDARD2_0
        // Whole-corpus native MicroJit count loop (single managed->native transition for the entire haystack!)
        var mj = _microJitArtifact;
        if (!_preferLinear && _jitArtifact is null && mj is not null && deadlineTicks == 0)
        {
            int mjCount = RunMicroJitCount(mj, text, startIndex);
            if (mjCount >= 0) return mjCount;
        }
#endif

        // When neither IL nor MicroJit is active, run BytecodeInterpreter.CountMatches directly
        // to reuse stack buffers across the entire haystack!
        if (!_preferLinear && _jitArtifact is null && _microJitArtifact is null)
        {
            int bcCount = BytecodeInterpreter.CountMatches(Bytecode!, text, startIndex, BacktrackBudget, deadlineTicks);
            if (bcCount >= 0) return bcCount;
            if (bcCount == -2) ThrowTimeout(matchTimeout);
        }

        int regLen = (CaptureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
        int count = 0;
        int pos = startIndex;
        int len = text.Length;
        bool unicodeMode = Flags.IsUnicodeMode();

        while (pos <= len)
        {
            if (deadlineTicks != 0 && count > 0 && (count & 255) == 0 && CheckDeadline(ref deadlineTicks))
                ThrowTimeout(matchTimeout);
            if (!Execute(text, pos, sticky: false, regs, deadlineTicks, matchTimeout, writeCaps: false))
                break;
            count++;
            int s = regs[0];
            int e = regs[1];
            pos = e == s ? AdvanceStringIndex(text, e, unicodeMode) : e;
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ExecuteLinearFallback(
        ReadOnlySpan<char> text,
        int startIndex,
        bool sticky,
        Span<int> captureRegisters,
        long deadlineTicks,
        TimeSpan matchTimeout)
    {
        if (deadlineTicks != 0 && CheckDeadline(ref deadlineTicks))
            ThrowTimeout(matchTimeout);

        // Backtrack limit exceeded -> seamlessly switch to O(m*n) Linear Engine (like V8's ReDoS fallback!)
        var linear = GetOrBuildLinearEngine();
        if (linear is not null)
        {
            _preferLinear = true;
            var linStatus = linear.TryMatch(text, startIndex, sticky, captureRegisters, deadlineTicks);
            if (linStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
            return linStatus == MatchStatus.Matched;
        }

        // If pattern has backreferences/lookarounds (not linear-eligible), re-run without backtrack cap (still bounded by deadlineTicks!)
        var vmStatus = BytecodeInterpreter.Execute(Bytecode!, text, startIndex, sticky, captureRegisters, backtrackBudget: 0, deadlineTicks);
        if (vmStatus == MatchStatus.TimedOut) ThrowTimeout(matchTimeout);
        return vmStatus == MatchStatus.Matched;
    }

    /// <summary>
    /// ECMA-262 22.2.7.1 AdvanceStringIndex(S, index, unicode).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AdvanceStringIndex(ReadOnlySpan<char> text, int index, bool unicode)
    {
        if (!unicode || index + 1 >= text.Length) return index + 1;
        if (char.IsHighSurrogate(text[index]) && char.IsLowSurrogate(text[index + 1]))
            return index + 2;
        return index + 1;
    }
}

/// <summary>
/// Full ECMAScript (ES2025 + Annex B) / V8-compatible Regular Expression Engine for .NET (netstandard2.0, net10.0, net11.0).
/// Combines zero-compile SIMD fast paths, Tier-0 Irregexp Bytecode VM, Tier-1 DynamicMethod IL JIT,
/// MicroJit native x64/ARM64 compilation, and a non-backtracking linear-time Lazy DFA / PikeVM fallback.
/// </summary>
public sealed class RegExp
{
    /// <summary>Sentinel value indicating no evaluation timeout (<see cref="Timeout.InfiniteTimeSpan"/>).</summary>
    public static readonly TimeSpan InfiniteMatchTimeout = Timeout.InfiniteTimeSpan;

    private readonly CompiledRegExpCore _core;
    private readonly SpecializedMatcher? _specialized;
    private readonly bool _global;
    private readonly bool _sticky;
    private readonly TimeSpan _matchTimeout;
    private readonly long _deferredDeadlineTicks; // 0 when infinite, < 0 (-timeoutTicks) when finite (deferred!)

    /// <summary>
    /// ECMAScript `lastIndex` state for global (`g`) and sticky (`y`) flags.
    /// </summary>
    public int LastIndex { get; set; }

    public string Source => _core.Source;
    public RegExpFlags Flags => _core.Flags;
    public string FlagsString => _core.Flags.ToCanonicalString();
    public bool Global => _global;
    public bool IgnoreCase => (_core.Flags & RegExpFlags.IgnoreCase) != 0;
    public bool Multiline => (_core.Flags & RegExpFlags.Multiline) != 0;
    public bool Sticky => _sticky;
    public bool Unicode => (_core.Flags & RegExpFlags.Unicode) != 0;
    public bool DotAll => (_core.Flags & RegExpFlags.DotAll) != 0;
    public bool HasIndices => (_core.Flags & RegExpFlags.HasIndices) != 0;
    public bool UnicodeSets => (_core.Flags & RegExpFlags.UnicodeSets) != 0;
    public int CaptureCount => _core.CaptureCount;
    public TimeSpan MatchTimeout => _matchTimeout;
    public bool DisableIlCompilation => _core.DisableIlCompilation;
    public bool DisableMicroJitCompilation => _core.DisableMicroJitCompilation;
    /// <summary>
    /// Returns true if the current runtime supports dynamic IL emission.
    /// When false (e.g. NativeAOT), Regine automatically runs on Specialized SIMD + Bytecode VM + MicroJit + Lazy DFA.
    /// </summary>
    public static bool IsDynamicCodeSupported => Polyfill.IsDynamicCodeSupported && !CompiledRegExpCore.DisableDynamicCodeForTesting;

    /// <summary>
    /// Returns true if the current OS and CPU support MicroJit native x86-64 / ARM64 machine-code generation.
    /// </summary>
    public static bool IsMicroJitSupported => MicroJitCompiler.IsSupported;

    public bool IsTier1Compiled => _core.IsTier1Compiled;
    public bool IsMicroJitCompiled => _core.IsMicroJitCompiled;
    public PrefilterKind PrefilterKind => _core.Analyzed.Prefilter.Kind;

    public RegExp(string pattern, string flags = "")
        : this(pattern, RegExpFlagsExtensions.Parse(flags.AsSpan()), RegExpOptions.Default)
    {
    }

    public RegExp(string pattern, RegExpFlags flags)
        : this(pattern, flags, RegExpOptions.Default)
    {
    }

    public RegExp(string pattern, string flags, TimeSpan matchTimeout)
        : this(pattern, RegExpFlagsExtensions.Parse(flags.AsSpan()), new RegExpOptions { MatchTimeout = matchTimeout })
    {
    }

    public RegExp(string pattern, RegExpFlags flags, TimeSpan matchTimeout)
        : this(pattern, flags, new RegExpOptions { MatchTimeout = matchTimeout })
    {
    }

    public RegExp(string pattern, string flags, RegExpOptions options)
        : this(pattern, RegExpFlagsExtensions.Parse(flags.AsSpan()), options)
    {
    }

    public RegExp(string pattern, RegExpFlags flags, RegExpOptions options)
    {
        Polyfill.ThrowIfNull(pattern, nameof(pattern));
        options = options.NormalizeAndValidate();
        ValidatePatternAndFlags(pattern, flags, options);

        _core = options.UseCache
            ? RegExpCache.GetOrCompile(pattern, flags, options)
            : CompiledRegExpCore.Create(pattern, flags, options, isCached: false);
        _specialized = _core.Specialized;
        _global = (flags & RegExpFlags.Global) != 0;
        _sticky = (flags & RegExpFlags.Sticky) != 0;
        _matchTimeout = options.MatchTimeout;
        _deferredDeadlineTicks = -ToStopwatchTicks(options.MatchTimeout);
    }

    private static void ValidatePatternAndFlags(string pattern, RegExpFlags flags, RegExpOptions options)
    {
        if ((flags & (RegExpFlags.Unicode | RegExpFlags.UnicodeSets)) == (RegExpFlags.Unicode | RegExpFlags.UnicodeSets))
            throw new RegExpSyntaxException("Flags 'u' and 'v' cannot be used together.");
        if (options.MaxPatternLength > 0 && pattern.Length > options.MaxPatternLength)
            throw new RegExpSyntaxException($"Pattern length {pattern.Length} exceeds configured MaxPatternLength ({options.MaxPatternLength}).");
    }

    private static long ToStopwatchTicks(TimeSpan timeout)
    {
        if (timeout == InfiniteMatchTimeout) return 0;
        double ticks = timeout.TotalSeconds * Stopwatch.Frequency;
        if (ticks >= long.MaxValue / 2) return long.MaxValue / 2;
        return Math.Max(1L, (long)ticks);
    }

    // ---- Static One-Shot APIs (automatically backed by RegExpCache) ----

    private static CompiledRegExpCore GetOrCreateCore(string pattern, RegExpFlags flags, ref RegExpOptions options)
    {
        Polyfill.ThrowIfNull(pattern, nameof(pattern));
        options = options.NormalizeAndValidate();
        ValidatePatternAndFlags(pattern, flags, options);
        return options.UseCache
            ? RegExpCache.GetOrCompile(pattern, flags, options)
            : CompiledRegExpCore.Create(pattern, flags, options, isCached: false);
    }

    /// <summary>
    /// Zero-allocation one-shot boolean match test backed by <see cref="RegExpCache"/>.
    /// </summary>
    public static bool IsMatch(ReadOnlySpan<char> input, string pattern, string flags = "") =>
        IsMatch(input, pattern, RegExpFlagsExtensions.Parse(flags.AsSpan()), RegExpOptions.Default);

    public static bool IsMatch(ReadOnlySpan<char> input, string pattern, RegExpFlags flags) =>
        IsMatch(input, pattern, flags, RegExpOptions.Default);

    public static bool IsMatch(ReadOnlySpan<char> input, string pattern, string flags, TimeSpan matchTimeout) =>
        IsMatch(input, pattern, RegExpFlagsExtensions.Parse(flags.AsSpan()), new RegExpOptions { MatchTimeout = matchTimeout });

    public static bool IsMatch(ReadOnlySpan<char> input, string pattern, RegExpFlags flags, RegExpOptions options)
    {
        var core = GetOrCreateCore(pattern, flags, ref options);
        long deferredDeadline = -ToStopwatchTicks(options.MatchTimeout);
        return core.IsMatchFast(input, 0, (flags & RegExpFlags.Sticky) != 0, deferredDeadline, options.MatchTimeout);
    }

    /// <summary>
    /// One-shot ECMAScript <c>exec</c> backed by <see cref="RegExpCache"/>.
    /// </summary>
    public static RegExpMatch? Exec(string input, string pattern, string flags = "") =>
        new RegExp(pattern, flags).Exec(input);

    public static RegExpMatch? Exec(string input, string pattern, RegExpFlags flags, RegExpOptions options) =>
        new RegExp(pattern, flags, options).Exec(input);

    /// <summary>
    /// One-shot ECMAScript <c>replace</c> backed by <see cref="RegExpCache"/>.
    /// </summary>
    public static string Replace(string input, string pattern, string replacement, string flags = "") =>
        new RegExp(pattern, flags).Replace(input, replacement);

    public static string Replace(string input, string pattern, string replacement, RegExpFlags flags, RegExpOptions options) =>
        new RegExp(pattern, flags, options).Replace(input, replacement);

    /// <summary>
    /// One-shot ECMAScript <c>split</c> backed by <see cref="RegExpCache"/>.
    /// </summary>
    public static string[] Split(string input, string pattern, string flags = "", int limit = int.MaxValue) =>
        new RegExp(pattern, flags).Split(input, limit);

    public static string[] Split(string input, string pattern, RegExpFlags flags, RegExpOptions options, int limit = int.MaxValue) =>
        new RegExp(pattern, flags, options).Split(input, limit);

    // ---- Zero-Allocation Stateless Span APIs (Modern .NET!) ----

    /// <summary>
    /// Stateless zero-allocation boolean match test over a <see cref="ReadOnlySpan{T}"/>.
    /// Does not read or modify <see cref="LastIndex"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(ReadOnlySpan<char> input, int startIndex = 0)
    {
        if (_specialized is not null)
        {
            if (startIndex > 0 && startIndex < input.Length && _core.Flags.IsUnicodeMode()
                && char.IsLowSurrogate(input[startIndex]) && char.IsHighSurrogate(input[startIndex - 1]))
            {
                startIndex--;
            }
            return _specialized.IsMatchFast(input, startIndex, _sticky);
        }
        return _core.IsMatchFast(input, startIndex, _sticky, _deferredDeadlineTicks, _matchTimeout);
    }

    /// <summary>
    /// Stateless zero-allocation span match returning start index and length.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMatch(ReadOnlySpan<char> input, out RegExpMatchSpan match, int startIndex = 0)
    {
        if (_specialized is not null)
        {
            if (startIndex > 0 && startIndex < input.Length && _core.Flags.IsUnicodeMode()
                && char.IsLowSurrogate(input[startIndex]) && char.IsHighSurrogate(input[startIndex - 1]))
            {
                startIndex--;
            }
            if (_specialized.TryFindMatch(input, startIndex, _sticky, out int s, out int e))
            {
                match = new RegExpMatchSpan(s, e - s);
                return true;
            }
            match = default;
            return false;
        }
        int regLen = (_core.CaptureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
        if (_core.Execute(input, startIndex, _sticky, regs, _deferredDeadlineTicks, _matchTimeout, writeCaps: false))
        {
            match = new RegExpMatchSpan(regs[0], regs[1] - regs[0]);
            return true;
        }
        match = default;
        return false;
    }

    /// <summary>
    /// Stateless zero-allocation span match that also fills caller-provided capture registers [start0, end0, start1, end1, ...].
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMatch(ReadOnlySpan<char> input, Span<int> captureRegisters, int startIndex = 0)
    {
        return _core.Execute(input, startIndex, Sticky, captureRegisters, _deferredDeadlineTicks, _matchTimeout);
    }

    /// <summary>
    /// Counts all non-overlapping matches in <paramref name="input"/> without allocating any match objects.
    /// </summary>
    public int Count(ReadOnlySpan<char> input, int startIndex = 0) =>
        _core.CountMatchesFast(input, startIndex, _deferredDeadlineTicks, _matchTimeout);

    /// <summary>
    /// Zero-allocation ref-struct enumerator over all non-overlapping matches in <paramref name="input"/>.
    /// </summary>
    public ValueMatchEnumerator EnumerateMatches(ReadOnlySpan<char> input, int startIndex = 0) =>
        new(_core, input, startIndex, _deferredDeadlineTicks, _matchTimeout);

    /// <summary>
    /// Batch forward non-sticky match scan filling up to <paramref name="destination"/>.Length consecutive
    /// non-overlapping matches. Stops after an empty match (leaving advancement to the caller) or when
    /// <paramref name="destination"/> is full.
    /// </summary>
    public int FindMatches(ReadOnlySpan<char> input, Span<RegExpMatchSpan> destination, int startIndex = 0)
    {
        if ((uint)startIndex > (uint)input.Length || destination.IsEmpty)
            return 0;

        if (_specialized is not null)
        {
            if (startIndex > 0 && startIndex < input.Length && _core.Flags.IsUnicodeMode()
                && char.IsLowSurrogate(input[startIndex]) && char.IsHighSurrogate(input[startIndex - 1]))
            {
                startIndex--;
            }
            return _specialized.FindMatches(input, startIndex, destination);
        }

#if !NETSTANDARD2_0
        if (_core.Mode == RegExpExecutionMode.AutoTierUp && !_core.PreferLinear && !_core.IsTier1Compiled)
            _core.TickAutoTierUp();

        if (!_core.PreferLinear && !_core.IsTier1Compiled && _core.ActiveMicroJit is { } mj)
        {
            return _core.FindMatchesMicroJit(mj, input, startIndex, destination, _deferredDeadlineTicks, _matchTimeout);
        }
#endif

        int regLen = (_core.CaptureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
        long deadline = _deferredDeadlineTicks;
        int count = 0;
        int pos = startIndex;
        int len = input.Length;
        while (count < destination.Length && pos <= len)
        {
            if (count > 0 && deadline != 0 && (count & 63) == 0 && CompiledRegExpCore.CheckDeadline(ref deadline))
                _core.ThrowTimeout(_matchTimeout);

            if (!_core.Execute(input, pos, sticky: false, regs, deadline, _matchTimeout, writeCaps: false))
                break;

            int s = regs[0];
            int e = regs[1];
            int mLen = e - s;
            destination[count++] = new RegExpMatchSpan(s, mLen);
            if (mLen == 0)
                break;

            pos = e;
        }
        return count;
    }

    // ---- Standard ECMAScript RegExp.prototype APIs ----

    /// <summary>
    /// ECMAScript RegExp.prototype.test(str) — respects and updates <see cref="LastIndex"/> when `g` or `y` is set.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Test(string input)
    {
        Polyfill.ThrowIfNull(input, nameof(input));
        if (!_global && !_sticky)
        {
            if (_specialized is not null)
                return _specialized.IsMatchFast(input.AsSpan(), 0, sticky: false);
            return _core.IsMatchFast(input.AsSpan(), 0, sticky: false, _deferredDeadlineTicks, _matchTimeout);
        }
        return TestStateful(input.AsSpan());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Test(ReadOnlySpan<char> input)
    {
        if (!_global && !_sticky)
        {
            if (_specialized is not null)
                return _specialized.IsMatchFast(input, 0, sticky: false);
            return _core.IsMatchFast(input, 0, sticky: false, _deferredDeadlineTicks, _matchTimeout);
        }
        return TestStateful(input);
    }

    private bool TestStateful(ReadOnlySpan<char> input)
    {
        int startIndex = Math.Max(0, LastIndex);
        if (startIndex > input.Length)
        {
            LastIndex = 0;
            return false;
        }

        int regLen = (_core.CaptureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
        if (_core.Execute(input, startIndex, _sticky, regs, _deferredDeadlineTicks, _matchTimeout, writeCaps: false))
        {
            LastIndex = regs[1];
            return true;
        }

        LastIndex = 0;
        return false;
    }

    /// <summary>
    /// ECMAScript RegExp.prototype.exec(str) — respects and updates <see cref="LastIndex"/> when `g` or `y` is set.
    /// </summary>
    public RegExpMatch? Exec(string input)
    {
        Polyfill.ThrowIfNull(input, nameof(input));
        bool global = Global;
        bool sticky = Sticky;
        int startIndex = (global || sticky) ? Math.Max(0, LastIndex) : 0;

        if (startIndex > input.Length)
        {
            if (global || sticky) LastIndex = 0;
            return null;
        }

        long deadlineTicks = _deferredDeadlineTicks;
        if (_core.CaptureCount == 0)
        {
            Span<int> regs2 = stackalloc int[2];
            if (_core.Execute(input.AsSpan(), startIndex, sticky, regs2, deadlineTicks, _matchTimeout))
            {
                if (global || sticky) LastIndex = regs2[1];
                return new RegExpMatch(input, regs2[0], regs2[1], HasIndices);
            }
            if (global || sticky) LastIndex = 0;
            return null;
        }

        int[] regs = new int[(_core.CaptureCount + 1) * 2];
        if (_core.Execute(input.AsSpan(), startIndex, sticky, regs, deadlineTicks, _matchTimeout))
        {
            if (global || sticky) LastIndex = regs[1];
            return new RegExpMatch(
                input,
                regs,
                _core.Analyzed.Parsed.NamedCaptures,
                _core.Analyzed.Parsed.CaptureNamesByIndex,
                HasIndices);
        }

        if (global || sticky) LastIndex = 0;
        return null;
    }

    /// <summary>
    /// ES2025 RegExp.escape(S) — escapes a string so it can be safely used as a literal pattern in any RegExp (including /u, /v, and character classes).
    /// </summary>
    public static string Escape(string input)
    {
        Polyfill.ThrowIfNull(input, nameof(input));
        if (input.Length == 0) return string.Empty;

        var sb = new StringBuilder(input.Length + 8);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (i == 0 && ((uint)(c - '0') <= 9 || (uint)((c | 0x20) - 'a') <= 25))
            {
                sb.Append($"\\x{(int)c:x2}");
                continue;
            }

            switch (c)
            {
                case '^': case '$': case '\\': case '.': case '*': case '+': case '?':
                case '(': case ')': case '[': case ']': case '{': case '}': case '|': case '/':
                    sb.Append('\\');
                    sb.Append(c);
                    break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\v': sb.Append("\\v"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                case ',': case '-': case '=': case '<': case '>': case '#': case '&':
                case '!': case '%': case ':': case ';': case '@': case '~': case '\'':
                case '`': case '"': case ' ':
                    sb.Append($"\\x{(int)c:x2}");
                    break;
                default:
                    if (char.IsSurrogate(c) || global::Regine.Unicode.UnicodeData.IsWhiteSpace(c))
                    {
                        if (c < 0x100) sb.Append($"\\x{(int)c:x2}");
                        else sb.Append($"\\u{(int)c:x4}");
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Finds all non-overlapping matches (equivalent to JS String.prototype.matchAll).
    /// </summary>
    public List<RegExpMatch> MatchAll(string input)
    {
        Polyfill.ThrowIfNull(input, nameof(input));
        var results = new List<RegExpMatch>();
        int pos = 0;
        int len = input.Length;
        bool unicodeMode = _core.Flags.IsUnicodeMode();
        int regLen = (_core.CaptureCount + 1) * 2;
        long deadlineTicks = _deferredDeadlineTicks;

        while (pos <= len)
        {
            if (deadlineTicks != 0 && results.Count > 0 && (results.Count & 63) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                _core.ThrowTimeout(_matchTimeout);

            int[] regs = new int[regLen];
            if (!_core.Execute(input.AsSpan(), pos, Sticky, regs, deadlineTicks, _matchTimeout))
                break;

            results.Add(new RegExpMatch(
                input,
                regs,
                _core.Analyzed.Parsed.NamedCaptures,
                _core.Analyzed.Parsed.CaptureNamesByIndex,
                HasIndices));

            int s = regs[0];
            int e = regs[1];
            pos = e == s ? CompiledRegExpCore.AdvanceStringIndex(input.AsSpan(), e, unicodeMode) : e;
        }
        return results;
    }

    /// <summary>
    /// ECMAScript String.prototype.search(regexp) — returns index of first match or -1.
    /// </summary>
    public int Search(ReadOnlySpan<char> input)
    {
        return TryMatch(input, out var m, 0) ? m.Index : -1;
    }

    /// <summary>
    /// ECMAScript String.prototype.replace(regexp, replacement) supporting $$, $&amp;, $`, $', $n, $&lt;name&gt;.
    /// </summary>
    public string Replace(string input, string replacement)
    {
        Polyfill.ThrowIfNull(input, nameof(input));
        Polyfill.ThrowIfNull(replacement, nameof(replacement));

        bool global = Global;
        bool hasDollar = replacement.IndexOf('$') >= 0;
        bool needCaps = hasDollar && _core.CaptureCount > 0 && ReplacementNeedsCaptures(replacement);
        int pos = 0;
        int lastCopy = 0;
        int len = input.Length;
        bool unicodeMode = _core.Flags.IsUnicodeMode();
        int regLen = (_core.CaptureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];

        StringBuilder? sb = null;
        long deadlineTicks = _deferredDeadlineTicks;
        int matchCount = 0;

#if !NETSTANDARD2_0
        if (global && !Sticky && _specialized is null && !_core.PreferLinear && !_core.IsTier1Compiled)
        {
            if (_core.Mode == RegExpExecutionMode.AutoTierUp)
                _core.TickAutoTierUp();

            if (!_core.PreferLinear && !_core.IsTier1Compiled && _core.ActiveMicroJit is { } mj
                && TryReplaceGlobalMicroJit(mj, input, replacement, hasDollar, needCaps, unicodeMode, regs, ref pos, ref lastCopy, ref matchCount, ref sb, ref deadlineTicks))
            {
                if (sb is null) return input;
                sb.Append(input, lastCopy, len - lastCopy);
                return sb.ToString();
            }
        }
#endif

        while (pos <= len)
        {
            if (deadlineTicks != 0 && matchCount > 0 && (matchCount & 63) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                _core.ThrowTimeout(_matchTimeout);
            if (!_core.Execute(input.AsSpan(), pos, Sticky, regs, deadlineTicks, _matchTimeout, writeCaps: needCaps))
                break;
            matchCount++;
            sb ??= new StringBuilder(input.Length);
            int s = regs[0];
            int e = regs[1];
            sb.Append(input, lastCopy, s - lastCopy);

            if (!hasDollar)
            {
                sb.Append(replacement);
            }
            else
            {
                AppendExpandedReplacement(sb, input, replacement, regs);
            }

            lastCopy = e;
            if (!global) break;
            pos = e == s ? CompiledRegExpCore.AdvanceStringIndex(input.AsSpan(), e, unicodeMode) : e;
        }

        if (sb is null) return input;
        sb.Append(input, lastCopy, len - lastCopy);
        return sb.ToString();
    }

    private static bool ReplacementNeedsCaptures(string replacement)
    {
        int rLen = replacement.Length;
        for (int i = 0; i < rLen - 1; i++)
        {
            if (replacement[i] != '$')
                continue;
            char next = replacement[i + 1];
            if (next == '$')
            {
                i++;
                continue;
            }
            if (next == '<' || (next is >= '0' and <= '9'))
                return true;
        }
        return false;
    }

#if !NETSTANDARD2_0
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryReplaceGlobalMicroJit(
        CompiledMicroJitArtifact mj,
        string input,
        string replacement,
        bool hasDollar,
        bool needCaps,
        bool unicodeMode,
        Span<int> regs,
        ref int pos,
        ref int lastCopy,
        ref int matchCount,
        ref StringBuilder? sb,
        ref long deadlineTicks)
    {
        bool noScratch = !mj.NeedsScratchBufferForMatch(needCaps);
        bool directCaps = !noScratch && needCaps && !mj.NeedsBacktrack && mj.LoopRegCount == 0;
        int capRegInts = 0;
        if (!noScratch && !directCaps)
        {
            capRegInts = (needCaps || mj.NeedsCapsForExecution) && mj.CaptureCount > 0
                ? (mj.CaptureCount + 1) * 2
                : 0;
            if (capRegInts + mj.LoopRegCount + 96 > 256)
                return false;
        }

        ReadOnlySpan<char> inputSpan = input.AsSpan();
        int len = inputSpan.Length;
        var execOpts = _core.GetMicroJitExecutionOptions(mj, len, deadlineTicks);
        Span<int> scratch = (!noScratch && !directCaps) ? stackalloc int[256] : default;
        Span<char> writeChars = directCaps
            ? MemoryMarshal.Cast<int, char>(regs)
            : (!noScratch ? MemoryMarshal.Cast<int, char>(scratch) : default);
        int writeCapsFlag = needCaps ? 1 : 0;

        try
        {
            using var session = mj.ExecFn.CreateSession(execOpts);
            while (pos <= len)
            {
                if (deadlineTicks != 0 && matchCount > 0 && (matchCount & 63) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                    _core.ThrowTimeout(_matchTimeout);

                if (pos > 0 && pos < len && unicodeMode
                    && char.IsLowSurrogate(inputSpan[pos]) && char.IsHighSurrogate(inputSpan[pos - 1]))
                {
                    pos--;
                }

                long res = noScratch
                    ? session.InvokeWithReadOnlyChars(inputSpan, pos, CompiledMicroJitArtifact.ModeMatchOnce, _core.BacktrackBudget, 0)
                    : session.InvokeWithCharsReadAndWrite(inputSpan, writeChars, pos, CompiledMicroJitArtifact.ModeMatchOnce, _core.BacktrackBudget, writeCapsFlag);

                if (res >= 0)
                {
                    int s = (int)((ulong)res >> 32);
                    int e = (int)(uint)res;
                    matchCount++;
                    sb ??= new StringBuilder(input.Length);
                    sb.Append(input, lastCopy, s - lastCopy);

                    if (!hasDollar)
                    {
                        sb.Append(replacement);
                    }
                    else
                    {
                        regs[0] = s;
                        regs[1] = e;
                        if (needCaps && !directCaps)
                            scratch.Slice(2, capRegInts - 2).CopyTo(regs.Slice(2, capRegInts - 2));
                        AppendExpandedReplacement(sb, input, replacement, regs);
                    }

                    lastCopy = e;
                    pos = e == s ? CompiledRegExpCore.AdvanceStringIndex(inputSpan, e, unicodeMode) : e;
                    continue;
                }

                if (res == CompiledMicroJitArtifact.ResultNoMatch)
                    return true;

                // Stack overflow or backtrack budget exceeded: resume seamlessly in standard Replace loop
                return false;
            }
            return true;
        }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.FuelExhausted)
        {
            if (deadlineTicks != 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                _core.ThrowTimeout(_matchTimeout);
        }
        catch (ObjectDisposedException)
        {
        }

        return false;
    }
#endif

    private void AppendExpandedReplacement(StringBuilder sb, string input, string replacement, ReadOnlySpan<int> regs)
    {
        int rLen = replacement.Length;
        int capCount = _core.CaptureCount;
        for (int i = 0; i < rLen; i++)
        {
            char c = replacement[i];
            if (c != '$' || i + 1 >= rLen)
            {
                sb.Append(c);
                continue;
            }
            char next = replacement[i + 1];
            switch (next)
            {
                case '$': sb.Append('$'); i++; break;
                case '&': sb.Append(input, regs[0], regs[1] - regs[0]); i++; break;
                case '`': sb.Append(input, 0, regs[0]); i++; break;
                case '\'': sb.Append(input, regs[1], input.Length - regs[1]); i++; break;
                case '<':
                    {
                        var named = _core.Analyzed.Parsed.NamedCaptures;
                        if (named is not null)
                        {
                            int gt = replacement.IndexOf('>', i + 2);
                            if (gt > i + 2)
                            {
                                string name = replacement.Substring(i + 2, gt - (i + 2));
                                if (named.TryGetValue(name, out int[]? indices))
                                {
                                    for (int k = 0; k < indices.Length; k++)
                                    {
                                        int cs = regs[indices[k] * 2];
                                        if (cs >= 0)
                                        {
                                            sb.Append(input, cs, regs[indices[k] * 2 + 1] - cs);
                                            break;
                                        }
                                    }
                                }
                                i = gt;
                                break;
                            }
                        }
                        sb.Append('$');
                        break;
                    }
                default:
                    if (next is >= '0' and <= '9')
                    {
                        int n1 = next - '0';
                        int n = n1;
                        int consumed = 1;
                        if (i + 2 < rLen && replacement[i + 2] is >= '0' and <= '9')
                        {
                            int n2 = n1 * 10 + (replacement[i + 2] - '0');
                            if (n2 >= 1 && n2 <= capCount) { n = n2; consumed = 2; }
                        }
                        if (n >= 1 && n <= capCount)
                        {
                            int cs = regs[n * 2];
                            if (cs >= 0) sb.Append(input, cs, regs[n * 2 + 1] - cs);
                            i += consumed;
                            break;
                        }
                    }
                    sb.Append('$');
                    break;
            }
        }
    }

    /// <summary>
    /// ECMAScript String.prototype.split(regexp, limit).
    /// </summary>
    public string[] Split(string input, int limit = int.MaxValue)
    {
        Polyfill.ThrowIfNull(input, nameof(input));
        if (limit <= 0) return [];

        var list = new List<string>();
        int len = input.Length;
        int regLen = (_core.CaptureCount + 1) * 2;
        Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
        bool unicodeMode = _core.Flags.IsUnicodeMode();

        long deadlineTicks = _deferredDeadlineTicks;
        if (len == 0)
        {
            if (_core.Execute(input.AsSpan(), 0, sticky: false, regs, deadlineTicks, _matchTimeout)) return [];
            return [""];
        }

        int p = 0;
        int q = 0;
        int splitChecks = 0;
        while (q < len)
        {
            if (deadlineTicks != 0 && (++splitChecks & 63) == 0 && CompiledRegExpCore.CheckDeadline(ref deadlineTicks))
                _core.ThrowTimeout(_matchTimeout);
            if (!_core.Execute(input.AsSpan(), q, sticky: false, regs, deadlineTicks, _matchTimeout))
                break;

            int s = regs[0];
            int e = regs[1];
            if (s == len)
                break; // ECMA-262 22.2.7.2: @@split stops once q == size (never splits at end of input)
            if (e == p)
            {
                q = CompiledRegExpCore.AdvanceStringIndex(input.AsSpan(), q, unicodeMode);
                continue;
            }

            list.Add(input.Substring(p, s - p));
            if (list.Count == limit) return list.ToArray();

            for (int c = 1; c <= _core.CaptureCount; c++)
            {
                int cs = regs[c * 2];
                list.Add(cs >= 0 ? input.Substring(cs, regs[c * 2 + 1] - cs) : null!);
                if (list.Count == limit) return list.ToArray();
            }

            p = e;
            q = e;
        }

        list.Add(input.Substring(p));
        return list.ToArray();
    }

    /// <summary>
    /// Zero-allocation value-type enumerator for <see cref="EnumerateMatches"/>.
    /// </summary>
    public ref struct ValueMatchEnumerator
    {
        private readonly CompiledRegExpCore _core;
        private readonly ReadOnlySpan<char> _input;
        private int _pos;
        private RegExpMatchSpan _current;
        private readonly bool _unicodeMode;
        private long _deadlineTicks;
        private readonly TimeSpan _matchTimeout;
        private int _yieldCount;

        internal ValueMatchEnumerator(CompiledRegExpCore core, ReadOnlySpan<char> input, int startIndex, long deadlineTicks, TimeSpan matchTimeout)
        {
            _core = core;
            _input = input;
            _pos = startIndex;
            _current = default;
            _unicodeMode = core.Flags.IsUnicodeMode();
            _deadlineTicks = deadlineTicks;
            _matchTimeout = matchTimeout;
            _yieldCount = 0;
        }

        public readonly RegExpMatchSpan Current => _current;
        public readonly ValueMatchEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (_pos > _input.Length) return false;
            if (_deadlineTicks != 0 && (++_yieldCount & 63) == 0 && CompiledRegExpCore.CheckDeadline(ref _deadlineTicks))
                _core.ThrowTimeout(_matchTimeout);

            if (_core.Specialized is not null)
            {
                if (_core.Specialized.TryFindMatch(_input, _pos, sticky: false, out int s, out int e))
                {
                    _current = new RegExpMatchSpan(s, e - s);
                    _pos = e == s ? CompiledRegExpCore.AdvanceStringIndex(_input, e, _unicodeMode) : e;
                    return true;
                }
                _pos = _input.Length + 1;
                return false;
            }

            int regLen = (_core.CaptureCount + 1) * 2;
            Span<int> regs = regLen <= 64 ? stackalloc int[regLen] : new int[regLen];
            if (_core.Execute(_input, _pos, sticky: false, regs, _deadlineTicks, _matchTimeout, writeCaps: false))
            {
                int s = regs[0];
                int e = regs[1];
                _current = new RegExpMatchSpan(s, e - s);
                _pos = e == s ? CompiledRegExpCore.AdvanceStringIndex(_input, e, _unicodeMode) : e;
                return true;
            }
            _pos = _input.Length + 1;
            return false;
        }
    }
}
