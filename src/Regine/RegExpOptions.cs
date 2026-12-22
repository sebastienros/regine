namespace Regine;

/// <summary>
/// Compilation &amp; execution options for <see cref="RegExp"/>.
/// </summary>
public readonly struct RegExpOptions
{
    public const int DefaultTierUpThreshold = 2;
    public const int DefaultIlTierUpThreshold = 32;
    public const int DefaultBacktrackBudget = 4_096;
    public const int DefaultMaxIlExpandedNodes = 256;

    /// <summary>
    /// Sentinel value indicating no evaluation timeout (<see cref="Timeout.InfiniteTimeSpan"/>).
    /// </summary>
    public static readonly TimeSpan InfiniteMatchTimeout = Timeout.InfiniteTimeSpan;

    private readonly bool _initialized;

    /// <summary>
    /// Initializes options with standard defaults (AutoTierUp, TierUpThreshold = 2, IlTierUpThreshold = 32,
    /// BacktrackBudget = 4096, UseCache = true, MaxIlExpandedNodes = 256, MatchTimeout = InfiniteMatchTimeout,
    /// DisableIlCompilation = false, DisableMicroJitCompilation = false).
    /// </summary>
    public RegExpOptions()
    {
        _initialized = true;
        ExecutionMode = RegExpExecutionMode.AutoTierUp;
        TierUpThreshold = DefaultTierUpThreshold;
        IlTierUpThreshold = DefaultIlTierUpThreshold;
        BacktrackBudget = DefaultBacktrackBudget;
        UseCache = true;
        DisableIlCompilation = false;
        DisableMicroJitCompilation = false;
        MatchTimeout = InfiniteMatchTimeout;
        MaxIlExpandedNodes = DefaultMaxIlExpandedNodes;
        MaxPatternLength = 0;
    }

    internal bool IsDefaultUninitialized => !_initialized;

    internal RegExpOptions NormalizeAndValidate()
    {
        var opts = _initialized ? this : Default;
        if (opts.MatchTimeout != InfiniteMatchTimeout && opts.MatchTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(MatchTimeout), opts.MatchTimeout, "MatchTimeout must be greater than TimeSpan.Zero or Timeout.InfiniteTimeSpan.");
        if (opts.TierUpThreshold < 0)
            throw new ArgumentOutOfRangeException(nameof(TierUpThreshold), opts.TierUpThreshold, "TierUpThreshold cannot be negative.");
        if (opts.IlTierUpThreshold < 0)
            throw new ArgumentOutOfRangeException(nameof(IlTierUpThreshold), opts.IlTierUpThreshold, "IlTierUpThreshold cannot be negative.");
        if (opts.BacktrackBudget < 0)
            throw new ArgumentOutOfRangeException(nameof(BacktrackBudget), opts.BacktrackBudget, "BacktrackBudget cannot be negative.");
        if (opts.MaxIlExpandedNodes < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxIlExpandedNodes), opts.MaxIlExpandedNodes, "MaxIlExpandedNodes cannot be negative.");
        if (opts.MaxPatternLength < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxPatternLength), opts.MaxPatternLength, "MaxPatternLength cannot be negative.");
        return opts;
    }

    /// <summary>
    /// Default options: 3-tier automatic tier-up (Tier-0 fast paths / bytecode interpreter -> Tier-1 MicroJit native
    /// baseline JIT at <see cref="DefaultTierUpThreshold"/> -> Tier-2 DynamicMethod IL optimizing JIT at
    /// <see cref="DefaultIlTierUpThreshold"/> when <see cref="RegExp.IsDynamicCodeSupported"/> is true),
    /// linear-time ReDoS fallback enabled, infinite timeout.
    /// </summary>
    public static RegExpOptions Default => new();

    /// <summary>
    /// Eagerly compiles directly to DynamicMethod IL on construction (falling back to MicroJit when dynamic IL
    /// is unsupported, e.g. NativeAOT, unless disabled).
    /// </summary>
    public static RegExpOptions Compiled => new()
    {
        ExecutionMode = RegExpExecutionMode.Compiled,
        TierUpThreshold = 0,
        IlTierUpThreshold = 0,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = false,
        DisableMicroJitCompilation = false,
    };

    /// <summary>
    /// Eagerly compiles directly to native x86-64 / ARM64 machine code via MicroJit on construction
    /// (zero Reflection.Emit, 100% NativeAOT-compatible; falls back cleanly to Tier-0 Bytecode VM if unsupported).
    /// </summary>
    public static RegExpOptions MicroJit => new()
    {
        ExecutionMode = RegExpExecutionMode.MicroJit,
        TierUpThreshold = 0,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = false,
    };

    /// <summary>
    /// Runs strictly on the Tier-0 bytecode interpreter and specialized SIMD fast paths
    /// (no IL emission, no MicroJit emission, no Lazy DFA promotion).
    /// </summary>
    public static RegExpOptions Interpreted => new()
    {
        ExecutionMode = RegExpExecutionMode.Interpreted,
        TierUpThreshold = int.MaxValue,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = true,
    };

    /// <summary>
    /// Disables DynamicMethod IL generation while keeping Specialized SIMD fast paths, the Bytecode VM,
    /// automatic Tier-1 MicroJit native tier-up (NativeAOT-compatible), Lazy DFA IsMatch promotion,
    /// and ReDoS linear fallback. Ideal for zero-Reflection.Emit usage or parity with NativeAOT.
    /// </summary>
    public static RegExpOptions NoIl => new()
    {
        ExecutionMode = RegExpExecutionMode.AutoTierUp,
        TierUpThreshold = DefaultTierUpThreshold,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = false,
    };

    /// <summary>
    /// Forces the non-backtracking linear-time engine (Lazy DFA / PikeVM) when eligible.
    /// </summary>
    public static RegExpOptions Linear => new()
    {
        ExecutionMode = RegExpExecutionMode.Linear,
        TierUpThreshold = int.MaxValue,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = 0,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = true,
    };

    /// <summary>
    /// Hardened preset for untrusted / user-supplied patterns: disables dynamic IL and MicroJit executable-code emission,
    /// enforces a 1-second evaluation timeout, caps pattern length at 10,000 characters, enables linear ReDoS fallback,
    /// and uses bounded caching.
    /// </summary>
    public static RegExpOptions Untrusted => new()
    {
        ExecutionMode = RegExpExecutionMode.AutoTierUp,
        TierUpThreshold = DefaultTierUpThreshold,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = true,
        MatchTimeout = TimeSpan.FromSeconds(1),
        MaxIlExpandedNodes = 128,
        MaxPatternLength = 10_000,
    };

    /// <summary>Execution tier strategy.</summary>
    public RegExpExecutionMode ExecutionMode { get; init; }

    /// <summary>
    /// Executions before automatic Tier-1 promotion (MicroJit native baseline JIT, or directly to DynamicMethod IL / Lazy DFA
    /// when MicroJit is unavailable, ineligible, or disabled) in <see cref="RegExpExecutionMode.AutoTierUp"/>.
    /// </summary>
    public int TierUpThreshold { get; init; }

    /// <summary>
    /// Executions before automatic Tier-2 DynamicMethod IL promotion when Tier-1 MicroJit is active in
    /// <see cref="RegExpExecutionMode.AutoTierUp"/> (default 32). Ignored when IL is disabled or unsupported.
    /// </summary>
    public int IlTierUpThreshold { get; init; }

    /// <summary>Backtrack step budget before automatic O(n) Linear Engine fallback (0 = unlimited).</summary>
    public int BacktrackBudget { get; init; }

    /// <summary>
    /// Whether construction reuses compiled entries from the bounded lock-free <see cref="RegExpCache"/> (default <c>true</c>).
    /// Set to <c>false</c> to create an isolated private instance unaffected by cache eviction.
    /// </summary>
    public bool UseCache { get; init; }

    /// <summary>
    /// When true, disables <c>DynamicMethod</c> IL generation for this expression (equivalent to running on
    /// a runtime where <c>RuntimeFeature.IsDynamicCodeSupported</c> is false).
    /// Specialized SIMD fast paths, Bytecode VM, MicroJit native tier-up (unless disabled), and Lazy DFA IsMatch promotion remain active.
    /// </summary>
    public bool DisableIlCompilation { get; init; }

    /// <summary>
    /// When true, disables MicroJit native executable code generation for this expression.
    /// Useful for hardened / untrusted-pattern or strict W^X sandbox environments where mapping executable memory is disallowed.
    /// </summary>
    public bool DisableMicroJitCompilation { get; init; }

    /// <summary>
    /// Optional CPU timeout bounding a single match/search/count/replace/split evaluation.
    /// Throws <see cref="RegExpMatchTimeoutException"/> if exceeded. Defaults to <see cref="InfiniteMatchTimeout"/>.
    /// </summary>
    public TimeSpan MatchTimeout { get; init; }

    /// <summary>
    /// Maximum cumulative expanded AST node budget allowed for DynamicMethod IL generation (default 256).
    /// Prevents exponential IL/JIT blowup on nested fixed-count repeats (e.g. <c>(?:(?:a|b){8}){8}</c>);
    /// patterns exceeding this budget fall back cleanly to MicroJit / Bytecode VM. Setting 0 disables IL emission.
    /// </summary>
    public int MaxIlExpandedNodes { get; init; }

    /// <summary>
    /// Optional maximum allowed pattern length in UTF-16 code units (0 = unlimited).
    /// Patterns exceeding this limit throw <see cref="RegExpSyntaxException"/> before parsing.
    /// </summary>
    public int MaxPatternLength { get; init; }
}

public enum RegExpExecutionMode : byte
{
    /// <summary>
    /// 3-tier automatic tier-up: starts on zero-compile fast paths or Tier-0 bytecode interpreter, promotes to
    /// Tier-1 MicroJit native baseline JIT after <see cref="RegExpOptions.TierUpThreshold"/> executions (works on NativeAOT),
    /// and promotes hot patterns to Tier-2 DynamicMethod IL JIT after <see cref="RegExpOptions.IlTierUpThreshold"/> executions
    /// when dynamic IL is supported and enabled.
    /// </summary>
    AutoTierUp = 0,

    /// <summary>
    /// Tier-0 bytecode interpreter / specialized fast paths only.
    /// </summary>
    Interpreted = 1,

    /// <summary>
    /// Compiles eagerly to DynamicMethod IL (still uses specialized fast paths when strictly faster,
    /// and falls back gracefully to MicroJit or Tier-0 Bytecode VM if IL is disabled or unsupported).
    /// </summary>
    Compiled = 2,

    /// <summary>
    /// Uses non-backtracking linear-time Lazy DFA / PikeVM when pattern is eligible, otherwise falls back to AutoTierUp.
    /// </summary>
    Linear = 3,

    /// <summary>
    /// Compiles eagerly to native x86-64 / ARM64 machine code using MicroJit (NativeAOT-compatible, zero Reflection.Emit;
    /// still uses specialized fast paths when strictly faster, and falls back cleanly to Tier-0 Bytecode VM if unsupported).
    /// </summary>
    MicroJit = 4,
}
