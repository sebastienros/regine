namespace Regine;

/// <summary>
/// Compilation &amp; execution options for <see cref="RegExp"/>.
/// </summary>
public readonly struct RegExpOptions
{
    public const int DefaultTierUpThreshold = 2;
    public const int DefaultBacktrackBudget = 4_096;
    public const int DefaultMaxIlExpandedNodes = 256;

    /// <summary>
    /// Sentinel value indicating no evaluation timeout (<see cref="Timeout.InfiniteTimeSpan"/>).
    /// </summary>
    public static readonly TimeSpan InfiniteMatchTimeout = Timeout.InfiniteTimeSpan;

    private readonly bool _initialized;

    /// <summary>
    /// Initializes options with standard defaults (AutoTierUp, TierUpThreshold = 2, BacktrackBudget = 4096,
    /// UseCache = true, MaxIlExpandedNodes = 256, MatchTimeout = InfiniteMatchTimeout, DisableIlCompilation = false).
    /// </summary>
    public RegExpOptions()
    {
        _initialized = true;
        ExecutionMode = RegExpExecutionMode.AutoTierUp;
        TierUpThreshold = DefaultTierUpThreshold;
        BacktrackBudget = DefaultBacktrackBudget;
        UseCache = true;
        DisableIlCompilation = false;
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
        if (opts.BacktrackBudget < 0)
            throw new ArgumentOutOfRangeException(nameof(BacktrackBudget), opts.BacktrackBudget, "BacktrackBudget cannot be negative.");
        if (opts.MaxIlExpandedNodes < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxIlExpandedNodes), opts.MaxIlExpandedNodes, "MaxIlExpandedNodes cannot be negative.");
        if (opts.MaxPatternLength < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxPatternLength), opts.MaxPatternLength, "MaxPatternLength cannot be negative.");
        return opts;
    }

    /// <summary>
    /// Default options: automatic tier-up (Tier-0 fast paths / bytecode interpreter -> Tier-1 DynamicMethod IL JIT
    /// when <see cref="RegExp.IsDynamicCodeSupported"/> is true), linear-time ReDoS fallback enabled, infinite timeout.
    /// </summary>
    public static RegExpOptions Default => new();

    /// <summary>
    /// Eagerly compiles directly to Tier-1 DynamicMethod IL on construction (when supported and not disabled).
    /// </summary>
    public static RegExpOptions Compiled => new()
    {
        ExecutionMode = RegExpExecutionMode.Compiled,
        TierUpThreshold = 0,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = false,
    };

    /// <summary>
    /// Runs strictly on the Tier-0 bytecode interpreter and specialized SIMD fast paths (no IL emission, no Lazy DFA promotion).
    /// </summary>
    public static RegExpOptions Interpreted => new()
    {
        ExecutionMode = RegExpExecutionMode.Interpreted,
        TierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = true,
    };

    /// <summary>
    /// Disables Tier-1 DynamicMethod IL generation while keeping Specialized SIMD fast paths,
    /// the optimized deterministic/superinstruction Bytecode VM, Lazy DFA IsMatch promotion, and ReDoS linear fallback.
    /// Ideal for zero-JIT-heap usage or parity with NativeAOT.
    /// </summary>
    public static RegExpOptions NoIl => new()
    {
        ExecutionMode = RegExpExecutionMode.AutoTierUp,
        TierUpThreshold = DefaultTierUpThreshold,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = true,
    };

    /// <summary>
    /// Forces the non-backtracking linear-time engine (Lazy DFA / PikeVM) when eligible.
    /// </summary>
    public static RegExpOptions Linear => new()
    {
        ExecutionMode = RegExpExecutionMode.Linear,
        TierUpThreshold = int.MaxValue,
        BacktrackBudget = 0,
        UseCache = true,
        DisableIlCompilation = true,
    };

    /// <summary>
    /// Hardened preset for untrusted / user-supplied patterns: disables dynamic IL emission, enforces a 1-second
    /// evaluation timeout, caps pattern length at 10,000 characters, enables linear ReDoS fallback, and uses bounded caching.
    /// </summary>
    public static RegExpOptions Untrusted => new()
    {
        ExecutionMode = RegExpExecutionMode.AutoTierUp,
        TierUpThreshold = DefaultTierUpThreshold,
        BacktrackBudget = DefaultBacktrackBudget,
        UseCache = true,
        DisableIlCompilation = true,
        MatchTimeout = TimeSpan.FromSeconds(1),
        MaxIlExpandedNodes = 128,
        MaxPatternLength = 10_000,
    };

    /// <summary>Execution tier strategy.</summary>
    public RegExpExecutionMode ExecutionMode { get; init; }

    /// <summary>Executions before automatic Tier-1 IL or Lazy DFA promotion in <see cref="RegExpExecutionMode.AutoTierUp"/>.</summary>
    public int TierUpThreshold { get; init; }

    /// <summary>Backtrack step budget before automatic O(n) Linear Engine fallback (0 = unlimited).</summary>
    public int BacktrackBudget { get; init; }

    /// <summary>
    /// Whether construction reuses compiled entries from the bounded lock-free <see cref="RegExpCache"/> (default <c>true</c>).
    /// Set to <c>false</c> to create an isolated private instance unaffected by cache eviction.
    /// </summary>
    public bool UseCache { get; init; }

    /// <summary>
    /// When true, disables Tier-1 <c>DynamicMethod</c> IL generation for this expression (equivalent to running on
    /// a runtime where <see cref="System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported"/> is false).
    /// Specialized SIMD fast paths, optimized Bytecode VM, and Lazy DFA IsMatch promotion remain active.
    /// </summary>
    public bool DisableIlCompilation { get; init; }

    /// <summary>
    /// Optional CPU timeout bounding a single match/search/count/replace/split evaluation.
    /// Throws <see cref="RegExpMatchTimeoutException"/> if exceeded. Defaults to <see cref="InfiniteMatchTimeout"/>.
    /// </summary>
    public TimeSpan MatchTimeout { get; init; }

    /// <summary>
    /// Maximum cumulative expanded AST node budget allowed for Tier-1 IL generation (default 256).
    /// Prevents exponential IL/JIT blowup on nested fixed-count repeats (e.g. <c>(?:(?:a|b){8}){8}</c>);
    /// patterns exceeding this budget fall back cleanly to the Bytecode VM. Setting 0 disables IL emission.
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
    /// Starts with zero-compile fast paths or Tier-0 bytecode interpreter, automatically tiers up to Tier-1 IL JIT
    /// (or Lazy DFA IsMatch when IL is unavailable/disabled) after <see cref="RegExpOptions.TierUpThreshold"/> executions.
    /// </summary>
    AutoTierUp = 0,

    /// <summary>
    /// Tier-0 bytecode interpreter / specialized fast paths only.
    /// </summary>
    Interpreted = 1,

    /// <summary>
    /// Compiles eagerly to Tier-1 DynamicMethod IL (still uses specialized fast paths when strictly faster,
    /// and falls back gracefully if IL is disabled or unsupported).
    /// </summary>
    Compiled = 2,

    /// <summary>
    /// Uses non-backtracking linear-time Lazy DFA / PikeVM when pattern is eligible, otherwise falls back to AutoTierUp.
    /// </summary>
    Linear = 3,
}
