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

        // Calls 4..6: Still on Tier-1 MicroJit (exercises both short-string guardrail and long-string MicroJit!)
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
}
