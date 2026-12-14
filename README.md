# Regine — High-Performance ECMAScript Regular Expression Engine for .NET

**Regine** (*Reg*Ex + Eng*ine*) is a ground-up, clean-room ECMAScript regular expression engine for .NET (`netstandard2.0`, `net10.0`, and `net11.0`, including `.NET Framework 4.8.1`) inspired by V8's tiered architecture — no source generation required — targeting full modern ECMAScript (ES2025 + ES2024 `v` flag + Annex B) semantics while beating V8 14.6 on both cold first runs and hot repeated runs.

## Target Frameworks

| Project | Target Frameworks |
| :--- | :--- |
| `src/Regine` | `netstandard2.0`, `net10.0`, `net11.0` |
| `tests/Regine.Tests` | `net10.0`, `net11.0`, `net481` (Windows) |
| `benchmarks/Regine.Benchmarks` | `net10.0`, `net11.0`, `net481` (Windows) |

## ECMAScript / V8 Feature Coverage

- **All Flags**: `g` (global), `i` (ignoreCase), `m` (multiline), `s` (dotAll), `u` (unicode), `v` (unicodeSets), `y` (sticky), `d` (hasIndices)
- **ES2025**: Pattern modifiers `(?ims-ims:...)`, duplicate named capturing groups across alternatives (including `\k<name>`), `RegExp.Escape(...)`
- **ES2024 `v` (`unicodeSets`)**: Nested character classes, `--` subtraction, `&&` intersection, `\q{...}` string disjunctions (longest-first matching), Unicode properties of strings (`\p{Basic_Emoji}`, `\p{RGI_Emoji_Flag_Sequence}`, `\p{Emoji_Keycap_Sequence}`, `\p{RGI_Emoji}`, etc.), exact fold-before-negate `/vi` semantics
- **Lookarounds**: Positive & negative lookahead and variable-length reverse-direction lookbehind (`(?<=...)`, `(?<!...)`), including captures, backreferences, and nested lookarounds
- **Unicode**: Embedded 157 KB Unicode 17.0 / V8 14.6-verified Unicode table (General Categories, Binary Properties, 175 Scripts & Script_Extensions, complete official Properties of Strings including all 1,614 RGI ZWJ sequences, legacy `Canonicalize` and Unicode Simple Case Folding equivalence classes including `/ui` `ſ`/`K` rules, lazy-loaded with zero startup cost for ASCII patterns)
- **Annex B**: Legacy octal escapes, `\8`/`\9`, quantifiable lookaheads, lone `{`/`}`/`]`, `[\d-a]`, `\c` / `[\c0]`, `\k` without named captures, lone surrogates

## Multi-Tier Architecture

1. **Zero-Compile Specialized SIMD Fast Paths (`FastPaths/SpecializedMatchers.cs`)**:
   - Pure literals (exact, AVX2 ASCII ignore-case, and `/ui` Unicode), multi-literal alternations (`SearchValues<string>` & AVX2 Teddy scanner), wildcards (`.*`, `[^\n]*`), quantified character classes (`\d+`, `\w+`, `\b\w+\b`, `\p{Script=Greek}+`, `[[a-z]--[aeiou]]{5,}`), and single Unicode properties (`\p{L}`, `\p{Sm}`) execute immediately with zero compilation latency.
2. **AST Optimizer & Auto-Atomicity (`Analysis/RegExpAnalyzer.cs`)**:
   - Flattening, literal coalescing, single-char alternation collapse (`a|e|i|o|u` -> `[aeiou]`), prefix factoring, follow-set disjointness analysis promoting greedy loops to possessive (zero-backtrack) loops, and static ReDoS detection.
3. **Multi-Strategy SIMD Prefilter (`Analysis/PrefilterAnalyzer.cs`)**:
   - Start/multiline anchors, leading literals & multi-literals, `LookbehindLiteral` (`(?<=\$)\d+` -> AVX2 `IndexOf('$') + 1`), fixed-distance & bounded inner anchors, and `InnerLiteralWithPrefixClass` (e.g., Email `'@'` and IPv4 `'.'` AVX2 scan + backward walk with skip-past-on-fail to prevent quadratic blowup).
4. **Tier-0 Irregexp Bytecode VM (`Bytecode/BytecodeInterpreter.cs`)**:
   - NativeAOT-ready (`!RuntimeFeature.IsDynamicCodeSupported` / `RegExpOptions.NoIl`) VM with `[SkipLocalsInit]`, zero-stackalloc deterministic fast path (`IsDeterministic`), SIMD superinstructions (`DisjointAltLoop`, `GreedyLoopUntilChar`, `LazyLoopUntilChar`, `AtomicLoopUnicodeNegated`, inline lookarounds), small fixed-repeat unrolling with cumulative unroll budget, and buffer-reusing `CountMatches`.
5. **Tier-1 `DynamicMethod` IL JIT Compiler (`Compiler/IlCompiler.cs`)**:
   - Emits native x64 machine code using raw pinned `char*`/`int*` pointers so Tier-1 IL JIT runs identically on `.NET 10`, `.NET 11`, and `.NET Framework 4.8.1` (`netstandard2.0`). Gated behind `RuntimeFeature.IsDynamicCodeSupported` (and optional `RegExpOptions.DisableIlCompilation`), with automatic tick-based tier-up and a cumulative `MaxIlExpandedNodes` budget (default `256`) preventing exponential IL blowup on nested fixed-count repeats.
6. **Non-Backtracking Linear-Time Engine (`Linear/LinearEngine.cs`)**:
   - Minterm-compressed Lazy DFA + Thompson NFA PikeVM for guaranteed $O(m \cdot n)$ ReDoS fallback and fast No-IL `IsMatch` promotion.
7. **Lock-Free `XxHash64` Fixed-Size Caches (`RegExpCache.cs`)**:
   - Separate lock-free fixed-size tables for **Bytecode** (direct-mapped, `MaxSize`, default `1024`) and **Tier-1 IL** (4-way set-associative, `IlMaxSize`, default `256`), strictly bounding live cached `DynamicMethod` delegates.
8. **Optional CPU Evaluation Timeout (`RegExpOptions.MatchTimeout`)**:
   - Zero overhead when infinite (`RegExp.InfiniteMatchTimeout`); periodically checked across all 4 engines and shared across global `Count` / `MatchAll` / `Replace` / `Split` / `EnumerateMatches` calls, throwing `RegExpMatchTimeoutException`.

## Quick Start

```csharp
using Regine;

// Default: automatically reuses the bounded lock-free XxHash64 Bytecode + IL caches,
// with auto tier-up (SIMD -> Bytecode -> Tier-1 IL on JIT, or Lazy DFA/Bytecode on NativeAOT)
var dateRe = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g");
int count = dateRe.Count("2026-12-13 and 2027-01-01".AsSpan()); // zero-allocation Span API!

// Static one-shot helpers (zero-allocation Span IsMatch, backed by RegExpCache)
bool hasDate = RegExp.IsMatch("2026-12-13".AsSpan(), @"(\d{4})-(\d{2})-(\d{2})");
string formatted = RegExp.Replace("2026-12-13", @"(\d{4})-(\d{2})-(\d{2})", "$3/$2/$1");

// Hardened preset for untrusted user patterns (no IL emit, 1s timeout, max 10k pattern length, ReDoS fallback)
var safe = new RegExp(userPattern, "u", RegExpOptions.Untrusted);

// Explicit timeout, zero-IL, or isolated uncached instance (`UseCache = false`)
var custom = new RegExp(pattern, "g", new RegExpOptions
{
    UseCache = false,
    DisableIlCompilation = true,
    MatchTimeout = TimeSpan.FromMilliseconds(100),
    MaxPatternLength = 4096,
});
```

## Benchmark Summary (vs V8 14.6 / Node v26.14.0 on `.NET 11.0`)

Geometric mean latency across equivalent ECMAScript `RegExp` operations (`exec`/`test` vs `Exec`/`Test`; 13 non-ReDoS workloads, 9 for global match-all):

| Scenario | V8 14.6 | Regine | Delta |
|---|---:|---:|---:|
| **Single-time usage (no-cache, cold run)** (`new RegExp` + `Exec`, 52K-char text) | 74.43 µs | 17.50 µs | **4.25x** |
| **Cached construction + match** (`new RegExp` cache hit + `Exec`, 52K-char text) | 755.5 ns | 271.0 ns | **2.79x** |
| **Repeated search** (reused `RegExp.Exec`, 52K-char text) | 539.4 ns | 166.2 ns | **3.25x** |
| **Repeated short-string test** (reused `RegExp.Test`, ~25 chars) | 44.4 ns | 41.0 ns | **1.08x** |
| **Repeated global match-all** (reused `/g` `RegExp.Exec` loop, 52K-char text) | 73.71 µs | 19.03 µs | **3.87x** |

*(Higher `Delta` = faster than V8. On catastrophic ReDoS `(a+)+b` against 27 chars `"a".repeat(26) + "c"`, Regine's linear fallback runs in `22.6 µs` cold / `7.1 µs` hot vs `~9.8 s` in V8 — >439,000x faster.)*

### Benchmark Protocol

Implemented in [`V8ComparisonRunner.cs`](benchmarks/Regine.Benchmarks/V8ComparisonRunner.cs), [`v8_bench.mjs`](benchmarks/Regine.Benchmarks/v8_bench.mjs), and [`BenchmarkWorkloads.cs`](benchmarks/Regine.Benchmarks/BenchmarkWorkloads.cs) (reproducible via `dotnet run --project benchmarks/Regine.Benchmarks/Regine.Benchmarks.csproj -f net11.0 -c Release -- --v8`):

- **Environment**: Same machine (Windows x64, AMD EPYC 7763), `.NET 11.0.0` (`Release`) vs `Node v26.14.0` (`V8 14.6.202.34-node.58`), run sequentially per suite with identical UTF-16 corpus and workloads; every workload asserts identical match indices or match counts between both engines.
- **Inputs**:
  - *52K-char corpus* (`51,950` chars ASCII / `52,348` chars Unicode): 8 synthetic log, URL, JSON, HTML, and prose lines repeated 60 times (480 lines) plus a final epilogue line containing a rare literal needle (`Sherlock Holmes`) so single-match literal searches traverse the full text while `/g` sweeps match across all 481 lines.
  - *Short inputs*: 15–35 char strings (e.g. `"alice.smith@example.com"`, `"192.168.10.42"`) isolating per-call dispatch and match latency.
- **Workloads**: 13 non-ReDoS patterns — exact literal, ignore-case literal, 5-way multi-literal alternation, ISO date with captures, email, URL, strict IPv4, word run (`\b\w+\b`), JSON string, HTML tag with backreference, lookbehind price (`(?<=\$)\d+(?:\.\d{2})?`), Unicode script (`\p{Script=Greek}+` `/u`), and ES2024 unicodeSets subtraction (`[[a-z]--[aeiou]]{5,}` `/v`) — plus 1 ReDoS probe (`(a+)+b` against 27 chars, reported separately so it does not skew the geometric mean). Global match-all runs the 9 workloads that occur repeatedly throughout the corpus.
- **Anti-shortcut controls**:
  - Node is launched with `--no-regexp-results-cache`, and both engines cycle through an **8-string ring buffer** of distinct string allocations with identical content so neither engine can memoize repeated identical string references.
- **Per-scenario methodology**:
  - **Single-time usage (no-cache, cold run)**: measures steady-state per-pattern compile + first match (not OS process startup). Node runs with `--expose-gc --no-compilation-cache --no-regexp-results-cache` and invokes `global.gc()` 3x before each of 15 samples with a freshly sliced pattern string (`new RegExp(pat, flags).exec(input)`). Regine uses `UseCache = false` (bypassing both Bytecode and Tier-1 IL caches) across 25 samples (`new RegExp(pat, flags, uncachedOpts).Exec(input)`). Both report the median sample.
  - **Cached construction + match**: warms each engine's built-in compilation cache (`CompilationCacheRegExp` in V8, `RegExpCache` in Regine), then times `new RegExp(pat, flags).exec(ring[i & 7])` / `.Exec(...)` over 5 calibrated batches (~120–150 ms each, taking the median batch).
  - **Repeated search / short-string test / global match-all**: compiles one `RegExp` instance outside the timed loop (allowing both V8 Irregexp and Regine Tier-1 IL to tier up during warmup), then times `re.exec(...)`, `re.test(...)`, or `while (re.exec(s) !== null) count++` vs the identical `RegExp` API in Regine across 5 calibrated batches (~120–150 ms each, taking the median).
- **Aggregation**: Each table cell is the geometric mean latency across the suite's non-ReDoS workloads; because $\text{geomean}(a_i) / \text{geomean}(b_i) = \text{geomean}(a_i / b_i)$, `Delta` is both the ratio of the two columns and the geometric mean of per-workload speedups.

## Safety & Mitigations

Regine is designed to stay resilient against untrusted patterns and hostile inputs without sacrificing throughput on safe patterns:

- **Catastrophic Backtracking (ReDoS) Defense**:
  - *Compile-time detection & simplification*: `RegExpAnalyzer` promotes unambiguous greedy loops to zero-backtrack possessive loops (auto-atomicity), collapses pathological zero-width quantifier chains (e.g. `((?=x)|()|){4,5}?`), and statically detects exponential-backtracking shapes (such as `(a+)+` or `(a|aa)+`) to route eligible patterns directly to the non-backtracking engine on first run.
  - *Automatic $O(m \cdot n)$ linear fallback*: If Tier-0 bytecode or Tier-1 IL exceeds `BacktrackBudget` (default `4,096` steps), Regine automatically falls back to the **Linear Engine** (minterm-compressed Lazy DFA for `IsMatch` + Thompson NFA PikeVM for captures), guaranteeing linear-time completion on eligible patterns.
  - *State-explosion caps*: `LinearEngine` caps NFA construction at `2,048` instructions and `LazyDfa` caps alphabet split points at `256` and cached DFA states at `2,048` (falling back cleanly to PikeVM if exceeded).
  - *Non-linear features*: Patterns using backreferences, lookarounds, or astral/`/ui` case-folding cannot run on the NFA/DFA linear engine and should always be paired with `MatchTimeout` when handling untrusted input.
- **Hard CPU Evaluation Timeouts (`RegExpOptions.MatchTimeout`)**:
  - Enforced periodically across all four engines (SIMD fast paths, Bytecode VM, Tier-1 IL, and Linear DFA/PikeVM) with zero overhead when infinite (`RegExp.InfiniteMatchTimeout`).
  - A single deadline is shared across the full call for global operations (`Count`, `MatchAll`, `EnumerateMatches`, `Replace`, `Split`), throwing `RegExpMatchTimeoutException` if exceeded.
- **Bounded Memory & Dynamic IL / Code-Heap Limits**:
  - *Fixed-size caches (`RegExpCache`)*: Unique-pattern floods cannot cause unbounded heap or JIT code-heap growth. The Bytecode cache is a fixed direct-mapped table (`MaxSize`, default `1,024`) and the Tier-1 IL cache is a separate 4-way set-associative table (`IlMaxSize`, default `256`). Evicted IL artifacts are demoted cleanly back to Tier-0 Bytecode (without re-compile thrashing) so native JIT memory is freed for GC.
  - *Zero dynamic IL option*: Set `DisableIlCompilation = true` (or use `RegExpOptions.NoIl` / `RegExpOptions.Untrusted`) to eliminate `DynamicMethod` emission entirely — matching NativeAOT (`!RuntimeFeature.IsDynamicCodeSupported`) behavior while keeping SIMD fast paths, the Bytecode VM, and Lazy DFA acceleration.
  - *Expansion budgets*: `MaxIlExpandedNodes` (default `256`, `128` in `Untrusted`) and the Bytecode compiler's cumulative unroll budget (`128` nodes) prevent exponential compile-time and code-size blowup on nested fixed-count repeats like `(?:(?:a|b){8}){8}`; patterns exceeding the IL budget fall back cleanly to the Bytecode VM.
- **Stack-Overflow & Input-Size Protections**:
  - *Parser depth & stack probe*: `RegExpParser` caps nesting depth at `512` (across groups and nested `/v` character classes) and checks `RuntimeHelpers.TryEnsureSufficientExecutionStack()` on each recursive descent step, throwing a catchable `RegExpSyntaxException` instead of an uncatchable `StackOverflowException` (tested on constrained 256 KB stack threads).
  - *Iterative execution*: Matching runs iteratively across all engines using a small stack-allocated backtrack buffer that spills to `ArrayPool<int>` on deep backtracking — matching never recurses on the native thread stack.
  - *Pattern length cap*: `MaxPatternLength` rejects oversized patterns with `RegExpSyntaxException` before parsing begins.

### Untrusted Pattern Preset (`RegExpOptions.Untrusted`)

When compiling or evaluating user-supplied patterns, pass `RegExpOptions.Untrusted` (or a stricter custom `RegExpOptions`) and catch `RegExpSyntaxException` and `RegExpMatchTimeoutException`:

| Control | `RegExpOptions.Default` | `RegExpOptions.Untrusted` |
|---|---|---|
| `DisableIlCompilation` | `false` | `true` (zero dynamic IL / JIT heap) |
| `MatchTimeout` | `InfiniteMatchTimeout` | `1 second` |
| `MaxPatternLength` | `0` (unlimited) | `10,000` chars |
| `BacktrackBudget` (linear fallback) | `4,096` steps | `4,096` steps |
| `MaxIlExpandedNodes` | `256` | `128` |
| `UseCache` | `true` (bounded `1,024` / `256`) | `true` (bounded `1,024` / `256`) |

## Usage & Commands

```powershell
# Build & test across all TFMs (netstandard2.0 library, net10.0, net11.0, plus net481 on Windows; CPM + native MTP v2 + xUnit v3)
dotnet test -c Release

# List all reusable BenchmarkDotNet regression suites (Cold, Cache, Hot/Search, Hot/Global, ShortString, Tiers, Comparison)
dotnet run --project benchmarks/Regine.Benchmarks/Regine.Benchmarks.csproj -f net11.0 -c Release -- --list flat

# Run a targeted BenchmarkDotNet suite (with MemoryDiagnoser)
dotnet run --project benchmarks/Regine.Benchmarks/Regine.Benchmarks.csproj -f net11.0 -c Release -- --filter *HotGlobalBenchmarks* --job short

# Compare a PR branch against main locally (regression check)
git checkout main
dotnet run --project benchmarks/Regine.Benchmarks/Regine.Benchmarks.csproj -f net11.0 -c Release -- --filter *HotGlobalBenchmarks* --job short --exporters json --artifacts BenchmarkDotNet.Artifacts.base
git checkout my-pr-branch
dotnet run --project benchmarks/Regine.Benchmarks/Regine.Benchmarks.csproj -f net11.0 -c Release -- --filter *HotGlobalBenchmarks* --job short --exporters json --artifacts BenchmarkDotNet.Artifacts.pr
node tools/compare_benchmarks.mjs BenchmarkDotNet.Artifacts.base BenchmarkDotNet.Artifacts.pr --threshold 10

# Run head-to-head benchmark suite vs V8 14.6 and .NET Regex
dotnet run --project benchmarks/Regine.Benchmarks/Regine.Benchmarks.csproj -f net11.0 -c Release -- --v8
```

In GitHub Actions, apply the `run-benchmarks` label to a PR (or trigger the **Benchmarks** workflow manually via `workflow_dispatch`) to run base-vs-PR BenchmarkDotNet comparisons on the same runner VM and generate a Markdown regression report.

## License

Regine is licensed under the [MIT License](LICENSE). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for Unicode Character Database (`Unicode-3.0`) data notices.
