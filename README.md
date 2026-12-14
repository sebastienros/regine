# Regine — High-Performance ECMAScript Regular Expression Engine for .NET 10 & .NET 11

**Regine** (*Reg*Ex + Eng*ine*) is a ground-up, clean-room ECMAScript regular expression engine in modern .NET (`net10.0` and `net11.0`) inspired by V8's tiered architecture — no source generation required — targeting full modern ECMAScript (ES2025 + ES2024 `v` flag + Annex B) semantics while beating V8 14.6 on both cold first runs and hot repeated runs.

## ECMAScript / V8 Feature Coverage

- **All Flags**: `g` (global), `i` (ignoreCase), `m` (multiline), `s` (dotAll), `u` (unicode), `v` (unicodeSets), `y` (sticky), `d` (hasIndices)
- **ES2025**: Pattern modifiers `(?ims-ims:...)`, duplicate named capturing groups across alternatives (including `\k<name>`), `RegExp.Escape(...)`
- **ES2024 `v` (`unicodeSets`)**: Nested character classes, `--` subtraction, `&&` intersection, `\q{...}` string disjunctions (longest-first matching), Unicode properties of strings (`\p{Basic_Emoji}`, `\p{RGI_Emoji_Flag_Sequence}`, `\p{Emoji_Keycap_Sequence}`, `\p{RGI_Emoji}`, etc.), exact fold-before-negate `/vi` semantics
- **Lookarounds**: Positive & negative lookahead and variable-length reverse-direction lookbehind (`(?<=...)`, `(?<!...)`), including captures, backreferences, and nested lookarounds
- **Unicode**: Embedded 157 KB Unicode 17.0 / V8 14.6-verified Unicode table (General Categories, Binary Properties, 175 Scripts & Script_Extensions, complete official Properties of Strings including all 1,614 RGI ZWJ sequences, legacy `Canonicalize` and Unicode Simple Case Folding equivalence classes including `/ui` `ſ`/`K` rules, lazy-loaded with zero startup cost for ASCII patterns)
- **Annex B**: Legacy octal escapes, `\8`/`\9`, quantifiable lookaheads, lone `{`/`}`/`]`, `[\d-a]`, `\c` / `[\c0]`, `\k` without named captures, lone surrogates

## Multi-Tier Architecture & Hardening

1. **Zero-Compile Specialized SIMD Fast Paths (`FastPaths/SpecializedMatchers.cs`)**:
   - Pure literals (exact, AVX2 ASCII ignore-case, and `/ui` Unicode), multi-literal alternations (`SearchValues<string>` & AVX2 Teddy scanner), wildcards (`.*`, `[^\n]*`), quantified character classes (`\d+`, `\w+`, `\b\w+\b`, `\p{Script=Greek}+`, `[[a-z]--[aeiou]]{5,}`), and single Unicode properties (`\p{L}`, `\p{Sm}`) execute immediately with zero compilation latency.
2. **AST Optimizer & Auto-Atomicity (`Analysis/RegExpAnalyzer.cs`)**:
   - Flattening, literal coalescing, single-char alternation collapse (`a|e|i|o|u` -> `[aeiou]`), prefix factoring, follow-set disjointness analysis promoting greedy loops to possessive (zero-backtrack) loops, and static ReDoS detection.
3. **Multi-Strategy SIMD Prefilter (`Analysis/PrefilterAnalyzer.cs`)**:
   - Start/multiline anchors, leading literals & multi-literals, `LookbehindLiteral` (`(?<=\$)\d+` -> AVX2 `IndexOf('$') + 1`), fixed-distance & bounded inner anchors, and `InnerLiteralWithPrefixClass` (e.g., Email `'@'` and IPv4 `'.'` AVX2 scan + backward walk with skip-past-on-fail to prevent quadratic blowup).
4. **Tier-0 Irregexp Bytecode VM (`Bytecode/BytecodeInterpreter.cs`)**:
   - NativeAOT-ready (`!RuntimeFeature.IsDynamicCodeSupported` / `RegExpOptions.NoIl`) VM with `[SkipLocalsInit]`, zero-stackalloc deterministic fast path (`IsDeterministic`), SIMD superinstructions (`DisjointAltLoop`, `GreedyLoopUntilChar`, `LazyLoopUntilChar`, `AtomicLoopUnicodeNegated`, inline lookarounds), small fixed-repeat unrolling with cumulative unroll budget, and buffer-reusing `CountMatches`.
5. **Tier-1 `DynamicMethod` IL JIT Compiler (`Compiler/IlCompiler.cs`)**:
   - Gated behind `RuntimeFeature.IsDynamicCodeSupported` (and optional `RegExpOptions.DisableIlCompilation`), with automatic tick-based tier-up and a cumulative `MaxIlExpandedNodes` budget (default `256`) preventing exponential IL blowup on nested fixed-count repeats.
6. **Non-Backtracking Linear-Time Engine (`Linear/LinearEngine.cs`)**:
   - Minterm-compressed Lazy DFA + Thompson NFA PikeVM for guaranteed $O(m \cdot n)$ ReDoS fallback and fast No-IL `IsMatch` promotion.
7. **Lock-Free `XxHash64` Fixed-Size Caches (`RegExpCache.cs`)**:
   - Separate direct-mapped lock-free arrays for **Bytecode** (`MaxSize`, default `1024`) and **Tier-1 IL** (`IlMaxSize`, default `256`), strictly bounding live cached `DynamicMethod` delegates.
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
| **Single-time usage (no-cache, cold run)** (`new RegExp` + `Exec`, 52 KB) | 74.43 µs | 17.50 µs | **4.25x** |
| **Cached construction + match** (`new RegExp` cache hit + `Exec`, 52 KB) | 755.5 ns | 271.0 ns | **2.79x** |
| **Repeated search** (reused `RegExp.Exec`, 52 KB) | 539.4 ns | 166.2 ns | **3.25x** |
| **Repeated short-string test** (reused `RegExp.Test`, ~25 chars) | 44.4 ns | 41.0 ns | **1.08x** |
| **Repeated global match-all** (reused `/g` `RegExp.Exec` loop, 52 KB) | 73.71 µs | 19.03 µs | **3.87x** |

*(Higher `Delta` = faster than V8. On catastrophic ReDoS `(a+)+b` against 28 chars, Regine's linear fallback runs in `22.6 µs` cold / `7.1 µs` hot vs `~9.8 s` in V8 — >439,000x faster.)*

## Usage & Commands

```powershell
# Build & test across both net10.0 and net11.0 (CPM + native MTP v2 + xUnit v3, including V8 14.6 differential tests)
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
