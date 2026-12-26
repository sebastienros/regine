using System.Diagnostics;
using System.Text;
#if !NETFRAMEWORK
using MicroJit.Runtime;
#endif
using Xunit;

namespace Regine.Tests;

[Collection("RegExpCache")]
public class MicroJitModeTests
{
    private static string BuildCorpus()
    {
        var sb = new StringBuilder(16_000);
        string[] lines =
        [
            "2026-12-13 10:15:42 INFO  [auth-svc] User alice.smith+prod@example-corp.co.uk logged in from 192.168.10.42 in 12ms",
            "2026-12-13 10:15:43 WARN  [gateway] Slow request GET https://api.example.com/v2/orders?limit=50&sort=desc status=200",
            "2026-12-13 10:15:44 INFO  [billing] Charged $149.95 to order \"ORD-994821-XYZ\" for customer bob_jones@acme.org",
            "2026-12-13 10:15:45 DEBUG [parser] Payload: <div class=\"card\"><span>Hello World</span></div> latency=4ms",
            "2026-12-13 10:15:46 ERROR [worker] Retry failed for host 10.240.88.199 ref=https://status.internal.net/inc/404",
            "The quick brown fox jumps over the lazy dog while Inspector Lestrade reviews case notes in London.",
            "Configuration: max_connections = 256, timeout_ms = 5000, retry_policy = exponential, region = us-west-2.",
        ];
        for (int rep = 0; rep < 12; rep++)
        {
            foreach (var line in lines)
            {
                sb.Append(line);
                sb.Append('\n');
            }
        }
        sb.Append("2026-12-31 23:59:59 INFO [final] Sherlock Holmes solved the mystery at final.boss@bakerstreet.uk for $999.00!\n");
        return sb.ToString();
    }

    [Fact]
    public void CoreWorkloadsCompileAndMatchIdenticallyAcrossAllModes()
    {
#if !NETFRAMEWORK
        Assert.True(RegExp.IsMicroJitSupported);
#endif
        string corpus = BuildCorpus();

        (string Name, string Pattern, string Flags, bool ExpectMicroJit)[] cases =
        [
            ("IsoDate", @"(\d{4})-(\d{2})-(\d{2})", "g", true),
            ("Email", @"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "g", true),
            ("Url", @"https?://[^\s/$.?#].[^\s]*", "g", true),
            ("IPv4", @"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", "g", true),
            ("WordRun", @"\b\w+\b", "g", false), // Handled directly by SpecializedMatcher SIMD fast path
            ("JsonString", "\"([^\"\\\\]|\\\\.)*\"", "g", true),
            ("HtmlTagBackref", @"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>", "gs", true),
            ("LookbehindPrice", @"(?<=\$)\d+(?:\.\d{2})?", "g", true),
            ("AsciiIC", @"info\s+\[([a-z-]+)\]", "gi", true),
            ("MultilineStart", @"^2026-\d{2}-\d{2}", "gm", false), // Defers MultilineStartAnchor to AVX2 SearchValues
            ("LazyBounded", @"\[([^\]]+?)\]", "g", true),
            ("CaptureResetLoop", @"(?:(a)|(b))+", "g", true),
            ("UnicodeFallback", @"\p{Script=Greek}+", "gu", false),
        ];

        foreach (var (name, pattern, flags, expectMicroJit) in cases)
        {
            var reInterp = new RegExp(pattern, flags, RegExpOptions.Interpreted with { UseCache = false });
            var reIl = new RegExp(pattern, flags, RegExpOptions.Compiled with { UseCache = false });
            var reMj = new RegExp(pattern, flags, RegExpOptions.MicroJit with { UseCache = false });

#if !NETFRAMEWORK
            Assert.True(
                reMj.IsMicroJitCompiled == expectMicroJit,
                $"Workload {name}: expected IsMicroJitCompiled={expectMicroJit}, got {reMj.IsMicroJitCompiled}");
#endif

            // 1. IsMatch parity
            Assert.Equal(reInterp.IsMatch(corpus), reMj.IsMatch(corpus));
            Assert.Equal(reIl.IsMatch(corpus), reMj.IsMatch(corpus));

            // 2. Count parity (exercises whole-corpus native CountMatches!)
            int cInterp = reInterp.Count(corpus);
            int cIl = reIl.Count(corpus);
            int cMj = reMj.Count(corpus);
            Assert.True(cInterp == cMj && cIl == cMj,
                $"Workload {name}: Count mismatch Interp={cInterp}, IL={cIl}, MicroJit={cMj}");

            // 3. MatchAll + exact capture groups parity
            var allInterp = reInterp.MatchAll(corpus);
            var allMj = reMj.MatchAll(corpus);
            Assert.Equal(allInterp.Count, allMj.Count);
            for (int m = 0; m < allInterp.Count; m++)
            {
                Assert.Equal(allInterp[m].Index, allMj[m].Index);
                Assert.Equal(allInterp[m].Value, allMj[m].Value);
                Assert.Equal(allInterp[m].GroupCount, allMj[m].GroupCount);
                for (int g = 0; g < allInterp[m].GroupCount; g++)
                {
                    Assert.Equal(allInterp[m].GetGroupValue(g), allMj[m].GetGroupValue(g));
                }
            }
        }
    }

    [Fact]
    public void BacktrackingCaptureUndoAndStickyAndZeroLengthParity()
    {
        (string Pattern, string Flags, string Input)[] edgeCases =
        [
            (@"(a|ab)c", "", "abc"),
            (@"(?:(a)|(b))+", "", "ab"),
            (@"(?:(a)|(b))+", "", "ba"),
            (@"(a*)+", "", ""),
            (@"(a?)*", "", ""),
            (@"(a?)+", "", ""),
            (@"(a?){2,5}", "", "a"),
            (@"^(a??)+?$", "", "a"),
            (@"(.*?)b", "", "aaabbb"),
            (@"(.*)b", "", "aaabbb"),
            (@"a*b", "", "aaab"),
            (@"a*?b", "", "aaab"),
            (@"(\w+)=\1", "", "foo=foo bar=baz"),
            (@"(?<=foo)\d+", "", "bar123 foo456"),
            (@"(?<!foo)\d+", "", "foo123 bar456"),
            (@"\d+(?=ms)", "", "12s 34ms 56ms"),
            (@"\d+(?!ms)", "", "12ms 34s"),
            (@"^hello$", "m", "nope\nhello\nworld"),
            (@"^$", "gm", "a\n\nb"),
            (@"a*", "g", "bab"),
            (@"(\d{4})-(\d{2})-(\d{2})", "y", "2026-12-13"),
            (@"(\d{4})-(\d{2})-(\d{2})", "y", "x2026-12-13"),
            (@"(?<k>\w+)=(?<v>\d+)", "gd", "a=1, b=22, c=333"),
        ];

        foreach (var (pattern, flags, input) in edgeCases)
        {
            var reInterp = new RegExp(pattern, flags, RegExpOptions.Interpreted with { UseCache = false });
            var reMj = new RegExp(pattern, flags, RegExpOptions.MicroJit with { UseCache = false });

            var mInterp = reInterp.Exec(input);
            var mMj = reMj.Exec(input);

            Assert.Equal(mInterp is not null, mMj is not null);
            if (mInterp is not null && mMj is not null)
            {
                Assert.Equal(mInterp.Index, mMj.Index);
                Assert.Equal(mInterp.Value, mMj.Value);
                Assert.Equal(mInterp.GroupCount, mMj.GroupCount);
                for (int g = 0; g < mInterp.GroupCount; g++)
                    Assert.Equal(mInterp.GetGroupValue(g), mMj.GetGroupValue(g));
            }

            if (flags.IndexOf('g') >= 0)
            {
                Assert.Equal(reInterp.Count(input), reMj.Count(input));
            }
        }
    }

    [Fact]
    public void MicroJitRedosFallsBackToLinearEngine()
    {
        var re = new RegExp("(a+)+b", "", RegExpOptions.MicroJit with { UseCache = false });
        string evil = new string('a', 40) + "c";

        var sw = Stopwatch.StartNew();
        bool matched = re.IsMatch(evil);
        sw.Stop();

        Assert.False(matched);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"MicroJit ReDoS fallback took too long: {sw.ElapsedMilliseconds}ms");

        string good = new string('a', 40) + "b";
        var m = re.Exec(good);
        Assert.NotNull(m);
        Assert.Equal(good, m.Value);
    }

    [Fact]
    public void MicroJitEnforcesMatchTimeout()
    {
        // Backreference prevents linear fallback, ensuring timeout triggers cleanly under MicroJit
        var re = new RegExp(@"^(a+)+\1b$", "", RegExpOptions.MicroJit with
        {
            UseCache = false,
            BacktrackBudget = 0,
            MatchTimeout = TimeSpan.FromMilliseconds(25),
        });
        string evil = new string('a', 28) + "c";
        Assert.Throws<RegExpMatchTimeoutException>(() => re.IsMatch(evil));
    }

    [Fact]
    public void MicroJitZeroHeapAllocationsOnHotSpanApis()
    {
        var patterns = new[]
        {
            new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "", RegExpOptions.MicroJit with { UseCache = false }),
            new RegExp(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "", RegExpOptions.MicroJit with { UseCache = false }),
            new RegExp("\"([^\"\\\\]|\\\\.)*\"", "", RegExpOptions.MicroJit with { UseCache = false }),
            new RegExp(@"(?<=\$)\d+(?:\.\d{2})?", "", RegExpOptions.MicroJit with { UseCache = false }),
            new RegExp(@"https?://[^\s/$.?#].[^\s]*", "", RegExpOptions.MicroJit with { UseCache = false }),
            new RegExp(@"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", "", RegExpOptions.MicroJit with { UseCache = false }),
        };

        string sample = "2026-12-13 Sherlock Holmes paid $149.95 to alice@example.com \"ORD-42\" https://example.com/ok 192.168.1.1";
        ReadOnlySpan<char> span = sample.AsSpan();

        foreach (var re in patterns)
        {
#if !NETFRAMEWORK
            Assert.True(re.IsMicroJitCompiled);
#endif
            for (int i = 0; i < 4; i++)
            {
                _ = re.IsMatch(span);
                _ = re.TryMatch(span, out _);
                _ = re.Count(span);
            }
        }

#if !NETFRAMEWORK
        long before = GC.GetAllocatedBytesForCurrentThread();
        int checksum = 0;
        for (int iter = 0; iter < 500; iter++)
        {
            for (int i = 0; i < patterns.Length; i++)
            {
                if (patterns[i].IsMatch(span)) checksum++;
                if (patterns[i].TryMatch(span, out var ms)) checksum += ms.Length;
                checksum += patterns[i].Count(span);
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(checksum > 0);
        Assert.Equal(0, allocated);
#endif
    }

    [Fact]
    public void MicroJitCacheEvictionAndClearReclaimNativeModules()
    {
#if !NETFRAMEWORK
        RegExpCache.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baseline = JitCompiler.GetMemoryStats();

        var r1 = new RegExp(@"mj_cache_(\d{4})-(\d{2})-(\d{2})", "", RegExpOptions.MicroJit);
        Assert.True(r1.IsMicroJitCompiled);
        Assert.Equal(1, RegExpCache.MicroJitCount);

        var afterOne = JitCompiler.GetMemoryStats();
        Assert.Equal(baseline.LiveModules + 1, afterOne.LiveModules);
        Assert.True(afterOne.LiveMachineCodeBytes > baseline.LiveMachineCodeBytes);

        // Cache hit reuses the same compiled core/module without compiling another native module
        var r2 = new RegExp(@"mj_cache_(\d{4})-(\d{2})-(\d{2})", "", RegExpOptions.MicroJit);
        Assert.True(r2.IsMicroJitCompiled);
        Assert.Equal(afterOne.TotalModulesCompiled, JitCompiler.GetMemoryStats().TotalModulesCompiled);

        // Clearing MicroJit cache deterministically disposes cached modules and demotes cores to Bytecode VM
        RegExpCache.ClearMicroJitCache();
        Assert.Equal(0, RegExpCache.MicroJitCount);
        Assert.False(r1.IsMicroJitCompiled);
        Assert.False(r2.IsMicroJitCompiled);

        var afterClear = JitCompiler.GetMemoryStats();
        Assert.Equal(baseline.LiveModules, afterClear.LiveModules);
        Assert.Equal(baseline.LiveMachineCodeBytes, afterClear.LiveMachineCodeBytes);

        // Demoted instances still work identically via Tier-0 Bytecode VM fallback!
        var m = r1.Exec("mj_cache_2026-12-19");
        Assert.NotNull(m);
        Assert.Equal("2026", m[1].Value);
        Assert.Equal("12", m[2].Value);
        Assert.Equal("19", m[3].Value);
#endif
    }

    [Fact]
    public void UncachedMicroJitReleasesNativeMemoryOnGc()
    {
#if !NETFRAMEWORK
        RegExpCache.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baseline = JitCompiler.GetMemoryStats();

        static int CompileAndRunTransient()
        {
            int sum = 0;
            for (int i = 0; i < 16; i++)
            {
                var re = new RegExp($@"t{i}_(\d{{4}})-(\d{{2}})", "", RegExpOptions.MicroJit with { UseCache = false });
                if (re.IsMatch($"t{i}_2026-12")) sum++;
            }
            return sum;
        }

        Assert.Equal(16, CompileAndRunTransient());

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var afterGc = JitCompiler.GetMemoryStats();
        Assert.Equal(baseline.LiveModules, afterGc.LiveModules);
        Assert.Equal(baseline.LiveMachineCodeBytes, afterGc.LiveMachineCodeBytes);
#endif
    }

    [Fact]
    public void AutoTierUpPromotionToIlReleasesMicroJitNativeModuleDeterministically()
    {
#if !NETFRAMEWORK
        RegExpCache.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baseline = JitCompiler.GetMemoryStats();

        var opts = new RegExpOptions
        {
            ExecutionMode = RegExpExecutionMode.AutoTierUp,
            TierUpThreshold = 2,
            IlTierUpThreshold = 6,
            UseCache = false,
        };
        var re = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", opts);

        // Calls 1..2: Tier-0 Bytecode VM
        Assert.True(re.IsMatch("2026-12-19"));
        Assert.True(re.IsMatch("2026-12-19"));
        Assert.False(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);
        Assert.Equal(baseline.LiveModules, JitCompiler.GetMemoryStats().LiveModules);

        // Call 3: Tier-1 MicroJit compiled
        Assert.True(re.IsMatch("2026-12-19"));
        Assert.True(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);
        Assert.Equal(baseline.LiveModules + 1, JitCompiler.GetMemoryStats().LiveModules);

        // Calls 4..6: Still on Tier-1 MicroJit (exercises both short and long strings on MicroJit!)
        Assert.True(re.IsMatch("2026-12-19"));
        Assert.True(re.IsMatch(new string('x', 80) + "2026-12-19"));
        Assert.Equal(2, re.Count("2026-12-19 and 2027-01-01"));
        Assert.True(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);

        // Call 7 (> IlTierUpThreshold=6): Promotes to Tier-2 IL and IMMEDIATELY disposes Tier-1 MicroJit native memory!
        Assert.True(re.IsMatch("2026-12-19"));
        Assert.True(re.IsTier1Compiled);
        Assert.False(re.IsMicroJitCompiled);

        var afterPromote = JitCompiler.GetMemoryStats();
        Assert.Equal(baseline.LiveModules, afterPromote.LiveModules);
        Assert.Equal(baseline.LiveMachineCodeBytes, afterPromote.LiveMachineCodeBytes);
#endif
    }

    [Fact]
    public void FindMatchesMicroJitSessionReusesNativeSessionWithZeroAllocations()
    {
        string corpus = BuildCorpus();
        var reInterp = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", RegExpOptions.Interpreted with { UseCache = false });
        var reMj = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", RegExpOptions.MicroJit with { UseCache = false });
        var reNoIl = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", RegExpOptions.NoIl with { UseCache = false });

        // Warm NoIl past TierUpThreshold so it promotes to MicroJit
        for (int i = 0; i < 4; i++)
            _ = reNoIl.IsMatch(corpus);

#if !NETFRAMEWORK
        Assert.True(reMj.IsMicroJitCompiled);
        Assert.True(reNoIl.IsMicroJitCompiled);
        Assert.False(reNoIl.IsTier1Compiled);
#endif

        Span<RegExpMatchSpan> bufInterp = stackalloc RegExpMatchSpan[128];
        Span<RegExpMatchSpan> bufMj = stackalloc RegExpMatchSpan[128];
        Span<RegExpMatchSpan> bufNoIl = stackalloc RegExpMatchSpan[128];

        int nInterp = reInterp.FindMatches(corpus.AsSpan(), bufInterp);
        int nMj = reMj.FindMatches(corpus.AsSpan(), bufMj);
        int nNoIl = reNoIl.FindMatches(corpus.AsSpan(), bufNoIl);

        Assert.True(nInterp > 50);
        Assert.Equal(nInterp, nMj);
        Assert.Equal(nInterp, nNoIl);
        for (int i = 0; i < nInterp; i++)
        {
            Assert.Equal(bufInterp[i], bufMj[i]);
            Assert.Equal(bufInterp[i], bufNoIl[i]);
        }

#if !NETFRAMEWORK
        long before = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int iter = 0; iter < 50; iter++)
        {
            total += reMj.FindMatches(corpus.AsSpan(), bufMj);
            total += reNoIl.FindMatches(corpus.AsSpan(), bufNoIl);
        }
        Assert.True(total > 0);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
#endif
    }

    [Fact]
    public void BranchlessSelectHoistingAndBoundaryEdgeCasesMatchInterpreter()
    {
        (string Pattern, string Flags, string Input)[] cases =
        [
            // StartAnchor: match, fail, sticky, empty match + global count
            (@"^foo\d+", "g", "foo123 bar foo456"),
            (@"^foo\d+", "g", "bar foo123"),
            (@"^foo\d+", "y", "foo123"),
            (@"^foo\d+", "y", "xfoo123"),
            (@"^", "g", ""),
            (@"^", "g", "abc"),
            (@"^$", "g", ""),
            (@"^$", "g", "a"),

            // LookbehindLiteral (1-char and multi-char, startIndex near 0 and mid-string)
            (@"(?<=\$)\d+(?:\.\d{2})?", "g", "$10 x $25.50 y $"),
            (@"(?<=USD )\d+(?:\.\d{2})?", "g", "USD 100, EUR 50, USD 42.99"),
            (@"(?<=USD )\d+", "g", "US 100"),

            // BoundedInnerLiteral (Select max(hit - maxBack, sp)) & InnerLiteralWithPrefixClass with bounded pMax
            (@"[a-q][^u-z]{3,6}x", "g", "aaabbbx zzz cccdddeeefffx"),
            (@"[a-z]{1,4}@example\.com", "g", "a@example.com toolongname@example.com bob@example.com"),
            (@"\b[a-z]{1,5}ing\b", "g", "running sing ring bringing walking"),

            // GreedyLoopUntilChar / LazyLoopUntilChar (Select min(maxEnd, textLen - 1), shared loop temps)
            (@"[^\n]*:(\d+)", "g", "a:1\nb:22\nno_colon\nc:333"),
            (@"[a-z]{1,4}x", "g", "abx aaaaax x"),
            (@"[a-z]*?x", "g", "abxcdx"),

            // NegatedSingleRange (LeU) and non-ASCII negated classes
            (@"[^0-9]+", "g", "abc123def456_é"),
            (@"[^a-z]+", "g", "123abc456XYZ789"),
            (@"[^\u0100-\u01FF]+", "g", "abc\u0150def\u0200ghi"),

            // Branchless ASCII word boundary (\b / \B) across letters, digits, '_', punctuation, non-ASCII
            (@"\b[a-zA-Z0-9_]+\b", "g", "foo bar_1 42 _x é_1 a-b"),
            (@"\B\d+\B", "g", "a12b 34 c56 78d _90_"),

            // Capturing + backtracking + loop registers (dynamicCapRegion vs constant btBase/loopBase)
            (@"(?:(a|aa){2,4})b", "g", "aab aaab aaaab b"),
            (@"(?:a|ab){2,3}c", "g", "ababc aac abababc"),
            (@"(\w+)-\1-\w+", "g", "aa-aa-bb cc-dd-ee x-x-y"),
            (@"(\d{2})-", "g", ""), // Empty input / insufficient minLen under ModeCountMatches & MatchOnce
        ];

        foreach (var (pattern, flags, input) in cases)
        {
            var reInterp = new RegExp(pattern, flags, RegExpOptions.Interpreted with { UseCache = false });
            var reMj = new RegExp(pattern, flags, RegExpOptions.MicroJit with { UseCache = false });

            Assert.Equal(reInterp.IsMatch(input), reMj.IsMatch(input));
            Assert.Equal(reInterp.Count(input), reMj.Count(input));

            var allInterp = reInterp.MatchAll(input);
            var allMj = reMj.MatchAll(input);
            Assert.Equal(allInterp.Count, allMj.Count);
            for (int m = 0; m < allInterp.Count; m++)
            {
                Assert.Equal(allInterp[m].Index, allMj[m].Index);
                Assert.Equal(allInterp[m].Value, allMj[m].Value);
                Assert.Equal(allInterp[m].GroupCount, allMj[m].GroupCount);
                for (int g = 0; g < allInterp[m].GroupCount; g++)
                    Assert.Equal(allInterp[m].GetGroupValue(g), allMj[m].GetGroupValue(g));
            }

            // Also test mid-string startIndex (including startIndex == input.Length)
            if (input.Length > 0)
            {
                int mid = input.Length / 2;
                Assert.Equal(reInterp.TryMatch(input.AsSpan(), out var mi, mid), reMj.TryMatch(input.AsSpan(), out var mm, mid));
                Assert.Equal(mi, mm);
                Assert.Equal(reInterp.Count(input.AsSpan(), mid), reMj.Count(input.AsSpan(), mid));
            }
            Assert.Equal(reInterp.Count(input.AsSpan(), input.Length), reMj.Count(input.AsSpan(), input.Length));
        }
    }

    [Fact]
    public void MicroJitGlobalReplaceSessionMatchesInterpreterAcrossModesAndFallbacks()
    {
        string corpus = BuildCorpus();

        (string Pattern, string Flags, string Input, string Replacement)[] cases =
        [
            (@"(\d{4})-(\d{2})-(\d{2})", "g", corpus, "$3/$2/$1"),
            (@"(\d{4})-(\d{2})-(\d{2})", "g", corpus, "[$&]"),
            (@"(\d{4})-(\d{2})-(\d{2})", "g", corpus, "$$1"),
            (@"(\d{4})-(\d{2})-(\d{2})", "g", corpus, "DATE"),
            (@"(\d{4})-(\d{2})-(\d{2})", "", corpus, "$3/$2/$1"),
            (@"(\d{4})-(\d{2})-(\d{2})", "g", "no dates here at all", "$1"),
            (@"(?<k>\w+)=(?<v>\d+)", "g", "a=1, b=22, c=333", "$<v>:$<k>"),
            (@"(foo)|(bar)", "g", "foo and bar and foo", "[$1|$2]"),
            (@"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>", "gs", corpus, "[$1:$2]"),
            (@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "g", corpus, "<redacted>"),
            (@"a*", "g", "bab", "X"),
            (@"(\d{4})-(\d{2})-(\d{2})", "y", "2026-12-13 2027-01-01", "$1"),
        ];

        foreach (var (pattern, flags, input, replacement) in cases)
        {
            var reInterp = new RegExp(pattern, flags, RegExpOptions.Interpreted with { UseCache = false });
            var reMj = new RegExp(pattern, flags, RegExpOptions.MicroJit with { UseCache = false });
            var reNoIl = new RegExp(pattern, flags, RegExpOptions.NoIl with { UseCache = false });

            for (int i = 0; i < 4; i++)
                _ = reNoIl.IsMatch(input);

            string expected = reInterp.Replace(input, replacement);
            string actualMj = reMj.Replace(input, replacement);
            string actualNoIl = reNoIl.Replace(input, replacement);

            Assert.Equal(expected, actualMj);
            Assert.Equal(expected, actualNoIl);

            if (ReferenceEquals(expected, input))
            {
                Assert.Same(input, actualMj);
                Assert.Same(input, actualNoIl);
            }
        }

        // Global Replace ReDoS fallback: first match succeeds in MicroJit session, second triggers linear fallback!
        var reRedos = new RegExp("(a+)+b", "g", RegExpOptions.MicroJit with { UseCache = false });
        string redosInput = "ab " + new string('a', 35) + "c ab";
        var sw = Stopwatch.StartNew();
        string redosActual = reRedos.Replace(redosInput, "OK");
        sw.Stop();
        Assert.Equal("OK " + new string('a', 35) + "c OK", redosActual);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"MicroJit Replace ReDoS fallback took too long: {sw.ElapsedMilliseconds}ms");

        // Global Replace timeout enforcement when BacktrackBudget = 0 (no GC transition suppression)
        var reTimeout = new RegExp(@"^(a+)+\1b$", "g", RegExpOptions.MicroJit with
        {
            UseCache = false,
            BacktrackBudget = 0,
            MatchTimeout = TimeSpan.FromMilliseconds(25),
        });
        Assert.Throws<RegExpMatchTimeoutException>(() => reTimeout.Replace(new string('a', 28) + "c", "X"));
    }

    [Fact]
    public void MicroJitEnumerateMatchesAndStatefulTestMatchInterpreterWithZeroAllocations()
    {
        string corpus = BuildCorpus();

        (string Pattern, string Flags)[] cases =
        [
            (@"(\d{4})-(\d{2})-(\d{2})", "g"),
            (@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "g"),
            (@"info\s+\[([a-z-]+)\]", "gi"),
            (@"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>", "gs"),
        ];

        var mjRegexes = new List<RegExp>();
        foreach (var (pattern, flags) in cases)
        {
            var reInterp = new RegExp(pattern, flags, RegExpOptions.Interpreted with { UseCache = false });
            var reMj = new RegExp(pattern, flags, RegExpOptions.MicroJit with { UseCache = false });
#if !NETFRAMEWORK
            Assert.True(reMj.IsMicroJitCompiled);
#endif
            mjRegexes.Add(reMj);

            // 1. EnumerateMatches exact span parity
            var expected = new List<RegExpMatchSpan>();
            foreach (var m in reInterp.EnumerateMatches(corpus.AsSpan()))
                expected.Add(m);

            var actual = new List<RegExpMatchSpan>();
            foreach (var m in reMj.EnumerateMatches(corpus.AsSpan()))
                actual.Add(m);

            Assert.Equal(expected, actual);

            // 2. Stateful Test (g) LastIndex progression parity
            reInterp.LastIndex = 0;
            reMj.LastIndex = 0;
            while (true)
            {
                bool ei = reInterp.Test(corpus.AsSpan());
                bool em = reMj.Test(corpus.AsSpan());
                Assert.Equal(ei, em);
                Assert.Equal(reInterp.LastIndex, reMj.LastIndex);
                if (!ei) break;
            }
        }

        // Sticky tokenization parity
        const string tokens = "alpha beta gamma delta epsilon zeta";
        var sInterp = new RegExp(@"(\w+)\s?", "y", RegExpOptions.Interpreted with { UseCache = false });
        var sMj = new RegExp(@"(\w+)\s?", "y", RegExpOptions.MicroJit with { UseCache = false });
        while (true)
        {
            bool ei = sInterp.Test(tokens.AsSpan());
            bool em = sMj.Test(tokens.AsSpan());
            Assert.Equal(ei, em);
            Assert.Equal(sInterp.LastIndex, sMj.LastIndex);
            if (!ei) break;
        }

#if !NETFRAMEWORK
        // Warmup + verify zero allocations for EnumerateMatches and stateful Test under MicroJit
        ReadOnlySpan<char> corpusSpan = corpus.AsSpan();
        ReadOnlySpan<char> tokenSpan = tokens.AsSpan();
        foreach (var re in mjRegexes)
        {
            foreach (var _ in re.EnumerateMatches(corpusSpan)) { }
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        int checksum = 0;
        for (int iter = 0; iter < 5; iter++)
        {
            for (int i = 0; i < mjRegexes.Count; i++)
            {
                foreach (var m in mjRegexes[i].EnumerateMatches(corpusSpan))
                    checksum += m.Length;
            }

            sMj.LastIndex = 0;
            while (sMj.Test(tokenSpan))
                checksum += sMj.LastIndex;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(checksum > 0);
        Assert.Equal(0, allocated);
#endif
    }
}
