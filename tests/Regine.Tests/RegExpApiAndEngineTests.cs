using System.Diagnostics;
using Regine.Analysis;
using Xunit;

namespace Regine.Tests;

[Collection("RegExpCache")]
public class RegExpApiAndEngineTests
{
    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void GlobalAndStickyLastIndexSemantics(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);
        var reG = new RegExp("\\d+", "g", opts);
        var m1 = reG.Exec("a12b345c6");
        Assert.NotNull(m1);
        Assert.Equal("12", m1.Value);
        Assert.Equal(3, reG.LastIndex);

        var m2 = reG.Exec("a12b345c6");
        Assert.NotNull(m2);
        Assert.Equal("345", m2.Value);
        Assert.Equal(7, reG.LastIndex);

        var m3 = reG.Exec("a12b345c6");
        Assert.NotNull(m3);
        Assert.Equal("6", m3.Value);
        Assert.Equal(9, reG.LastIndex);

        Assert.Null(reG.Exec("a12b345c6"));
        Assert.Equal(0, reG.LastIndex);

        var reY = new RegExp("\\d+", "y", opts);
        Assert.False(reY.Test("a12"));
        Assert.Equal(0, reY.LastIndex);
        reY.LastIndex = 1;
        Assert.True(reY.Test("a12"));
        Assert.Equal(3, reY.LastIndex);
        Assert.False(reY.Test("a12"));
        Assert.Equal(0, reY.LastIndex);
    }

    [Fact]
    public void AutoTierUpCompilesToTier1AfterThreshold()
    {
        RegExpCache.Clear();
        var re = new RegExp("(\\d{4})-(\\d{2})-(\\d{2})");
        Assert.False(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);

        // First 2 runs use Tier-0 bytecode VM
        Assert.True(re.IsMatch("2026-12-13"));
        Assert.False(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);
        Assert.True(re.IsMatch("2026-12-13"));
        Assert.False(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);

        // 3rd run (> TierUpThreshold=2) promotes to Tier-1 MicroJit (or directly to IL if MicroJit unsupported)
        Assert.True(re.IsMatch("2026-12-13"));
        if (RegExp.IsMicroJitSupported)
        {
            Assert.True(re.IsMicroJitCompiled);
            Assert.False(re.IsTier1Compiled);

            // Verify Tier-1 MicroJit produces identical captures
            var m1 = re.Exec("Date: 2026-12-13!");
            Assert.NotNull(m1);
            Assert.Equal("2026", m1[1].Value);
            Assert.Equal("12", m1[2].Value);
            Assert.Equal("13", m1[3].Value);

            // Calls up to IlTierUpThreshold (32) stay on Tier-1 MicroJit
            for (int call = 5; call <= RegExpOptions.DefaultIlTierUpThreshold; call++)
                Assert.True(re.IsMatch("2026-12-13"));
            Assert.True(re.IsMicroJitCompiled);
            Assert.False(re.IsTier1Compiled);

            // Call 33 (> IlTierUpThreshold) promotes to Tier-2 DynamicMethod IL and releases Tier-1 MicroJit!
            Assert.True(re.IsMatch("2026-12-13"));
            Assert.True(re.IsTier1Compiled);
            Assert.False(re.IsMicroJitCompiled);
        }
        else
        {
            Assert.True(re.IsTier1Compiled);
        }

        // Verify Tier-2 IL produces identical captures
        var m2 = re.Exec("Date: 2026-12-13!");
        Assert.NotNull(m2);
        Assert.Equal("2026", m2[1].Value);
        Assert.Equal("12", m2[2].Value);
        Assert.Equal("13", m2[3].Value);

        // A MicroJit-ineligible pattern (/u) skips Tier-1 MicroJit and promotes directly to IL at call 3
        var reUnicode = new RegExp("(\\d{4})-(\\d{2})-(\\d{2})", "u");
        Assert.True(reUnicode.IsMatch("2026-12-13"));
        Assert.True(reUnicode.IsMatch("2026-12-13"));
        Assert.False(reUnicode.IsTier1Compiled);
        Assert.True(reUnicode.IsMatch("2026-12-13"));
        Assert.False(reUnicode.IsMicroJitCompiled);
        Assert.True(reUnicode.IsTier1Compiled);
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void RedosCatastrophicBacktrackingFallsBackToLinearEngine(string mode)
    {
        // Classic exponential ReDoS pattern (a+)+b against 40 'a's + 'c' (would take 2^40 steps in naive backtracker!)
        var re = new RegExp("(a+)+b", "", TestExecutionModes.GetOptions(mode));
        string evil = new string('a', 40) + "c";

        var sw = Stopwatch.StartNew();
        bool matched = re.IsMatch(evil);
        sw.Stop();

        Assert.False(matched);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"[{mode}] ReDoS fallback took too long: {sw.ElapsedMilliseconds}ms");

        // Also test matching case with captures!
        string good = new string('a', 40) + "b";
        var m = re.Exec(good);
        Assert.NotNull(m);
        Assert.Equal(good, m.Value);
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void ReplaceSplitCountAndZeroAllocEnumerateMatches(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);
        var re = new RegExp("(?<k>\\w+)=(?<v>\\d+)", "g", opts);
        string input = "a=1, b=22, c=333";

        Assert.Equal(3, re.Count(input));
        Assert.Equal("1:a, 22:b, 333:c", re.Replace(input, "$<v>:$<k>"));

        var spans = new List<string>();
        foreach (var ms in re.EnumerateMatches(input))
        {
            spans.Add(ms.GetSpan(input).ToString());
        }
        Assert.Equal(["a=1", "b=22", "c=333"], spans);

        var splitRe = new RegExp("\\s*(,)\\s*", "", opts);
        Assert.Equal(["a", ",", "b", ",", "c"], splitRe.Split("a , b,  c"));
    }

    [Fact]
    public void CompilationCacheReusesStructuresByDefaultAndSupportsStaticOneShots()
    {
        RegExpCache.Clear();
        var r1 = new RegExp(@"cache_reuse_(\d{4})-(\d{2})-(\d{2})");
        // Warm up r1 to Tier-1 MicroJit
        for (int i = 0; i < 4; i++) r1.IsMatch("cache_reuse_2026-12-13");
        if (RegExp.IsMicroJitSupported)
        {
            Assert.True(r1.IsMicroJitCompiled);
            Assert.False(r1.IsTier1Compiled);
            var rMjReuse = new RegExp(@"cache_reuse_(\d{4})-(\d{2})-(\d{2})");
            Assert.True(rMjReuse.IsMicroJitCompiled);
        }

        // Warm up past IlTierUpThreshold to Tier-2 DynamicMethod IL
        for (int i = 0; i <= RegExpOptions.DefaultIlTierUpThreshold; i++)
            r1.IsMatch("cache_reuse_2026-12-13");
        Assert.True(r1.IsTier1Compiled);
        Assert.False(r1.IsMicroJitCompiled);

        // Constructing same pattern via `new RegExp` automatically reuses cached Tier-2 IL delegate!
        var r2 = new RegExp(@"cache_reuse_(\d{4})-(\d{2})-(\d{2})");
        Assert.True(r2.IsTier1Compiled);
        Assert.True(r2.IsMatch("cache_reuse_2026-12-13"));

        // Opting out with UseCache = false creates an isolated private instance unaffected by cache eviction
        var isolated = new RegExp(@"cache_reuse_(\d{4})-(\d{2})-(\d{2})", "", new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, UseCache = false });
        Assert.True(isolated.IsTier1Compiled);
        RegExpCache.ClearIlCache();
        Assert.False(r2.IsTier1Compiled);
        Assert.True(isolated.IsTier1Compiled);

        // Static one-shot helpers reuse the cache cleanly
        Assert.True(RegExp.IsMatch("2026-12-13".AsSpan(), @"(\d{4})-(\d{2})-(\d{2})"));
        Assert.Equal("2026", RegExp.Exec("Date: 2026-12-13", @"(\d{4})-(\d{2})-(\d{2})")?[1].Value);
        Assert.Equal("13/12/2026", RegExp.Replace("2026-12-13", @"(\d{4})-(\d{2})-(\d{2})", "$3/$2/$1"));
        Assert.Equal(["a", "b", "c"], RegExp.Split("a , b,  c", @"\s*,\s*"));

        // Static one-shot IsMatch allocates 0 bytes on warm cache hit!
        for (int i = 0; i < RegExpOptions.DefaultIlTierUpThreshold + 4; i++)
            _ = RegExp.IsMatch("2026-12-13".AsSpan(), @"(\d{4})-(\d{2})-(\d{2})");
#if !NETFRAMEWORK
        long before = GC.GetAllocatedBytesForCurrentThread();
#endif
        for (int i = 0; i < 100; i++)
            Assert.True(RegExp.IsMatch("2026-12-13".AsSpan(), @"(\d{4})-(\d{2})-(\d{2})"));
#if !NETFRAMEWORK
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
#endif
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void InnerLiteralPrefilterHandlesNonMatchingLongPrefixWithoutQuadraticBlowup(string mode)
    {
        var re = new RegExp("[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\\.[a-zA-Z]{2,}", "", TestExecutionModes.GetOptions(mode));
        _ = re.Exec("a@b.cd"); // Warm up JIT before timing!
        string text = new string('a', 50_000) + "@nope " + "user@domain.com";

        var sw = Stopwatch.StartNew();
        var m = re.Exec(text);
        sw.Stop();

        Assert.NotNull(m);
        Assert.Equal("user@domain.com", m.Value);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"[{mode}] Took {sw.ElapsedMilliseconds}ms");
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void ZeroHeapAllocationsOnHotSpanApis(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);
        var patterns = new[]
        {
            new RegExp("Sherlock Holmes", "", opts),
            new RegExp("sherlock holmes", "i", opts),
            new RegExp("Sherlock", "ui", opts),
            new RegExp("Sherlock|Holmes|Watson", "", opts),
            new RegExp("Sherlock|Holmes|Watson", "ui", opts),
            new RegExp("(\\d{4})-(\\d{2})-(\\d{2})", "", opts),
            new RegExp("[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\\.[a-zA-Z]{2,}", "", opts),
            new RegExp("\"([^\"\\\\]|\\\\.)*\"", "", opts),
            new RegExp("(?<=\\$)\\d+(?:\\.\\d{2})?", "", opts),
            new RegExp("\\b\\w+\\b", "", opts),
            new RegExp("\\p{L}", "gu", opts),
            new RegExp(".*", "gu", opts),
            new RegExp("[^\\n]*", "gu", opts),
            new RegExp("\\w+\\s+Holmes", "gu", opts),
            new RegExp("[a-zA-Z]+ing", "gu", opts),
        };

        string sample = "2026-12-13 Sherlock Holmes paid $149.95 to alice@example.com \"ORD-42\" walking";
        ReadOnlySpan<char> span = sample.AsSpan();

        // Warm up past both MicroJit and IL tier-up thresholds + lazy SearchValues + LazyDFA states
        int warmup = mode == "AutoTierUp" ? RegExpOptions.DefaultIlTierUpThreshold + 4 : 6;
        foreach (var re in patterns)
        {
            for (int i = 0; i < warmup; i++)
            {
                _ = re.IsMatch(span);
                _ = re.TryMatch(span, out _);
                _ = re.Count(span);
            }
        }

#if !NETFRAMEWORK
        long before = GC.GetAllocatedBytesForCurrentThread();
#endif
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
        Assert.True(checksum > 0);
#if !NETFRAMEWORK
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
#endif
    }

    [Fact]
    public void RegExpOptionsDefaultStructSafety()
    {
        var defaultOpts = new RegExpOptions();
        Assert.True(defaultOpts.UseCache);
        Assert.Equal(RegExpOptions.DefaultTierUpThreshold, defaultOpts.TierUpThreshold);
        Assert.Equal(RegExpOptions.DefaultIlTierUpThreshold, defaultOpts.IlTierUpThreshold);
        Assert.False(defaultOpts.DisableIlCompilation);
        Assert.False(defaultOpts.DisableMicroJitCompilation);

        var opts = new RegExpOptions { UseCache = false };
        Assert.Equal(RegExpExecutionMode.AutoTierUp, opts.ExecutionMode);
        Assert.Equal(2, opts.TierUpThreshold);
        Assert.Equal(32, opts.IlTierUpThreshold);
        Assert.True(opts.BacktrackBudget > 0);
        Assert.False(opts.UseCache);

        // Even default(RegExpOptions) must normalize safely to AutoTierUp with TierUpThreshold=2, IlTierUpThreshold=32, and UseCache=true
        RegExpCache.Clear();
        var re = new RegExp(@"defstruct_(\d+)-(\d+)", "", default(RegExpOptions));
        Assert.False(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);
        Assert.True(re.IsMatch("defstruct_12-34"));
        Assert.False(re.IsMicroJitCompiled); // Call 1 stays on Tier-0!
        Assert.False(re.IsTier1Compiled);
        Assert.Equal(1, RegExpCache.Count);
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void UnicodeModePathologicalReDoSStaysLinear(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);
        var cases = new (string Pattern, string Input)[]
        {
            (@"^(a|aa)+$", new string('a', 30) + "b"),
            (@"^(a+)+$", new string('a', 30) + "b"),
            (@"^(?:a*)*b$", new string('a', 30)),
            (@"^(?:(?:(?:a*)*)*)*b$", new string('a', 24)),
            (@"^(x+x+)+y$", new string('x', 24)),
            (@"^(?:\d+|\w+)+!$", new string('1', 26)),
            (@"^(?:[a-z]+\d)+$", "abc1" + new string('a', 24)),
        };

        var sw = Stopwatch.StartNew();
        foreach (string flags in new[] { "", "u" })
        {
            foreach (var (pat, inp) in cases)
            {
                var re = new RegExp(pat, flags, opts);
                Assert.False(re.IsMatch(inp));
                Assert.Null(re.Exec(inp));
            }
        }
        Assert.True(sw.ElapsedMilliseconds < 2000, $"[{mode}] Pathological suite took {sw.ElapsedMilliseconds}ms");
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void UnicodeIgnoreCaseAndNonAsciiTeddySemantics(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);

        // /ui Kelvin sign U+212A ('K') and Long S U+017F ('s') must match accurately
        var shUi = new RegExp("Sherlock", "ui", opts);
        Assert.True(shUi.IsMatch("SHERLOCK"));
        Assert.True(shUi.IsMatch("\u017Fherloc\u212A"));
        Assert.Equal(2, shUi.Count("Sherlock and \u017Fherloc\u212A"));

        var altUi = new RegExp("Sherlock|Holmes|Watson|Irene|Adler|John|Baker", "gui", opts);
        Assert.Equal(3, altUi.Count("ba\u212Aer met \u017Fherlock and holme\u017F"));

        // Russian Cyrillic (including 4-fold Cyrillic 'т' U+0442 / U+0422 / U+1C84 / U+1C85)
        var ruAlt = new RegExp("Шерлок Холмс|Джон Уотсон|Ирен Адлер|инспектор Лестрейд|профессор Мориарти", "gui", opts);
        Assert.Equal(2, ruAlt.Count("шерлок холмс и ИНСПЕКТОР ЛЕСТРЕЙД"));

        // Chinese CJK multi-literal
        var zhAlt = new RegExp("夏洛克·福尔摩斯|约翰华生|阿德勒|雷斯垂德|莫里亚蒂教授", "gu", opts);
        Assert.Equal(2, zhAlt.Count("故事关于夏洛克·福尔摩斯和莫里亚蒂教授。"));
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void UnicodeBoundedInnerAnchorsWildcardsAndPropertiesMatchExactSemantics(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);

        // Surrogate-aware exact code-point walkback: [a-q][^u-z]{13}x with an astral emoji inside!
        var cp13 = new RegExp(@"[a-q][^u-z]{13}x", "gu", opts);
        string astralText = "a123456\U0001F600890123x"; // 'a' + 6 + 1(emoji=2 UTF-16) + 6 = 13 code points + 'x'!
        Assert.Equal(1, cp13.Count(astralText));
        Assert.True(cp13.TryMatch(astralText, out var mCp));
        Assert.Equal(0, mCp.Index);
        Assert.Equal(astralText.Length, mCp.Length);

        // Wildcard Count semantics matching ECMA-262
        Assert.Equal(7, new RegExp(@"[^\n]*", "gu", opts).Count("ab\ncd\n\nef"));
        Assert.Equal(2, new RegExp(@".*", "gus", opts).Count("abc\ndef"));
        Assert.Equal(1, new RegExp(@".*", "gus", opts).Count(""));
        Assert.Equal(5, new RegExp(@".*", "gu", opts).Count("ab\r\ncd"));

        // Single-codepoint Unicode properties with astral code points (U+1D434 = Mathematical Italic Capital A = \p{Lu} & \p{L})
        string mix = "Ab1\U0001D434+";
        Assert.Equal(3, new RegExp(@"\p{L}", "gu", opts).Count(mix));
        Assert.Equal(2, new RegExp(@"\p{Lu}", "gu", opts).Count(mix));
        Assert.Equal(1, new RegExp(@"\p{Ll}", "gu", opts).Count(mix));
        Assert.Equal(1, new RegExp(@"\p{Sm}", "gu", opts).Count(mix));

        // 2-stage inner literal, bounded inner multi-literal, trailing \b, and greedy LastIndexOf
        Assert.Equal(1, new RegExp(@"\w+\s+Holmes", "gu", opts).Count("Mr Sherlock   Holmes!"));
        Assert.Equal(2, new RegExp(@"[a-zA-Z]+ing", "gu", opts).Count("walking and runninging"));
        Assert.Equal(4, new RegExp(@"\b\w+n\b", "gu", opts).Count("a man in London ran"));
        Assert.Equal(2, new RegExp(@".{0,2}(Tom|Sawyer|Huckleberry|Finn)", "gu", opts).Count("xxTom and yyFinn"));
        Assert.Equal(2, new RegExp(@"([A-Za-z]awyer|[A-Za-z]inn)\s", "gu", opts).Count("Sawyer and Finn "));
        Assert.True(new RegExp(@"a.*a", "u", opts).TryMatch("xxa123a456a78", out var mA));
        Assert.Equal("a123a456a", "xxa123a456a78".Substring(mA.Index, mA.Length));

        // Boost anchored email (IL-ineligible -> LazyDfa IsMatch)
        var boostEmail = new RegExp(@"^([a-zA-Z0-9_\-\.]+)@((\[[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.)|(([a-zA-Z0-9\-]+\.)+))([a-zA-Z]{2,4}|[0-9]{1,3})(\]?)$", "u", opts);
        for (int i = 0; i < 6; i++)
        {
            Assert.True(boostEmail.IsMatch("john@johnmaddock.co.uk"));
            Assert.False(boostEmail.IsMatch("not-an-email"));
        }
    }

    [Fact]
    public void NoDynamicCodeFallbackPathMatchesV8AndNeverEmitsIl()
    {
        // 1. With dynamic code enabled, JSON string disjoint-alt loop must compile to Tier-1 IL (not falsely routed to PikeVM!)
        var jsonWithIl = new RegExp("\"([^\"\\\\]|\\\\.)*\"", "", RegExpOptions.Compiled);
        Assert.True(jsonWithIl.IsTier1Compiled);
        Assert.Equal("\"a\\\"b\"", jsonWithIl.Exec("x \"a\\\"b\" y")?.Value);

        // 2. Simulate NativeAOT (!RuntimeFeature.IsDynamicCodeSupported): neither AutoTierUp nor Compiled may emit IL,
        //    and eligible BMP patterns automatically accelerate via Tier-1 MicroJit!
        CompiledRegExpCore.DisableDynamicCodeForTesting = true;
        try
        {
            Assert.False(RegExp.IsDynamicCodeSupported);

            var noCacheAuto = new RegExpOptions { UseCache = false };
            var noCacheComp = new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, UseCache = false };
            var patterns = new (string Pat, string Flags, string Input, string Expected, int ExpectedCount)[]
            {
                ("\"([^\"\\\\]|\\\\.)*\"", "g", "x \"hello \\\"world\\\"\" and \"ok\"", "\"hello \\\"world\\\"\"", 2),
                (@"<([a-z][a-z0-9]*)\b[^>]*>(.*?)<\/\1>", "gis", "<div>hi</div><b>ok</b>", "<div>hi</div>", 2),
                (@"(?<=\$)\d+(?:\.\d{2})?", "g", "Cost $12.50 and $99", "12.50", 2),
                (@"a.*a", "u", "xxa123a456a78", "a123a456a", 1),
                (@"[\w]+://[^/\s?#]+[^\s?#]+(?:\?[^\s#]*)?(?:#[^\s]*)?", "gu", "see https://example.com/a?b=1#c end", "https://example.com/a?b=1#c", 1),
                (@"^([a-zA-Z0-9_\-\.]+)@((\[[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.)|(([a-zA-Z0-9\-]+\.)+))([a-zA-Z]{2,4}|[0-9]{1,3})(\]?)$", "u", "john@johnmaddock.co.uk", "john@johnmaddock.co.uk", 1),
                (@"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", "g", "host 192.168.10.42 and 10.0.0.1", "192.168.10.42", 2),
                (@"(\d{4})-(\d{2})-(\d{2})", "g", "2026-12-13 and 2027-01-01", "2026-12-13", 2),
                (@"id-(\d+)", "g", "a id-42 b id-9001", "id-42", 2),
            };

            foreach (var (pat, fl, inp, exp, expCount) in patterns)
            {
                var reAuto = new RegExp(pat, fl, noCacheAuto);
                var reComp = new RegExp(pat, fl, noCacheComp);
                for (int i = 0; i < 6; i++)
                {
                    Assert.True(reAuto.IsMatch(inp));
                    Assert.True(reComp.IsMatch(inp));
                }
                Assert.False(reAuto.IsTier1Compiled);
                Assert.False(reComp.IsTier1Compiled);
                Assert.Equal(exp, reAuto.Exec(inp)?.Value);
                Assert.Equal(expCount, reAuto.Count(inp));
                Assert.Equal(expCount, reComp.Count(inp));
            }

            // Empty JSON string must leave capture 1 undefined (-1) even on deterministic DisjointAltLoop!
            var jsonNoIl = new RegExp("\"([^\"\\\\]|\\\\.)*\"", "", noCacheAuto);
            Span<int> jsonRegs = stackalloc int[4];
            Assert.True(jsonNoIl.TryMatch("\"\" and \"a\"", jsonRegs));
            Assert.Equal(0, jsonRegs[0]);
            Assert.Equal(2, jsonRegs[1]);
            Assert.Equal(-1, jsonRegs[2]);
            Assert.Equal(-1, jsonRegs[3]);

            // Deterministic captures + sticky token matching + 0-byte hot Span allocations without IL
            var dateNoIl = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", noCacheAuto);
            var dm = dateNoIl.Exec("Date: 2026-12-13");
            Assert.NotNull(dm);
            Assert.Equal("2026", dm![1].Value);
            Assert.Equal("12", dm[2].Value);
            Assert.Equal("13", dm[3].Value);

            var stickyNoIl = new RegExp(@"\w+ ", "y", noCacheAuto);
            Assert.True(stickyNoIl.TryMatch("tok1 tok2 ".AsSpan(), out var sm1, 0));
            Assert.Equal(5, sm1.Length);
            Assert.True(stickyNoIl.TryMatch("tok1 tok2 ".AsSpan(), out var sm2, 5));
            Assert.Equal(5, sm2.Index);

            // Warm then verify MicroJit auto-acceleration + 0 heap allocations on No-IL hot Span APIs
            for (int i = 0; i < 6; i++)
            {
                dateNoIl.IsMatch("2026-12-13");
                dateNoIl.Count("2026-12-13 2027-01-01");
                stickyNoIl.TryMatch("tok1 tok2 ".AsSpan(), out _);
            }
            if (RegExp.IsMicroJitSupported)
                Assert.True(dateNoIl.IsMicroJitCompiled);
            Assert.False(dateNoIl.IsTier1Compiled);
#if !NETFRAMEWORK
            long before = GC.GetAllocatedBytesForCurrentThread();
#endif
            for (int i = 0; i < 50; i++)
            {
                _ = dateNoIl.IsMatch("Date: 2026-12-13".AsSpan());
                _ = dateNoIl.Count("2026-12-13 and 2027-01-01".AsSpan());
                _ = stickyNoIl.TryMatch("tok1 tok2 ".AsSpan(), out _);
            }
#if !NETFRAMEWORK
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
#endif
        }
        finally
        {
            CompiledRegExpCore.DisableDynamicCodeForTesting = false;
        }
    }

    [Fact]
    public void MatchTimeoutBoundsEvaluationAcrossAllEngines()
    {
        // 1. Validation of MatchTimeout
        Assert.Throws<ArgumentOutOfRangeException>(() => new RegExp("abc", "", TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RegExp("abc", "", TimeSpan.FromMilliseconds(-5)));
        var inf = new RegExp("abc", "", RegExp.InfiniteMatchTimeout);
        Assert.Equal(RegExp.InfiniteMatchTimeout, inf.MatchTimeout);
        Assert.True(inf.IsMatch("zzabczz"));

        // 2. Non-linear-eligible catastrophic backref ReDoS: `^(a+)+\1b$` on "aaa...c" (cannot use LinearEngine -> ONLY timeout stops it!)
        string evilInput = new string('a', 32) + "c";
        var timeout = TimeSpan.FromMilliseconds(20);

        foreach (var opts in new[]
        {
            new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, MatchTimeout = timeout, BacktrackBudget = 0 },
            new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, MatchTimeout = timeout, BacktrackBudget = 4096 },
            new RegExpOptions { ExecutionMode = RegExpExecutionMode.MicroJit, MatchTimeout = timeout, BacktrackBudget = 0 },
            new RegExpOptions { ExecutionMode = RegExpExecutionMode.MicroJit, MatchTimeout = timeout, BacktrackBudget = 4096 },
            new RegExpOptions { ExecutionMode = RegExpExecutionMode.Interpreted, MatchTimeout = timeout, BacktrackBudget = 0 },
            new RegExpOptions { ExecutionMode = RegExpExecutionMode.AutoTierUp, MatchTimeout = timeout, BacktrackBudget = 4096 },
            new RegExpOptions { DisableIlCompilation = true, MatchTimeout = timeout, BacktrackBudget = 4096 },
        })
        {
            var re = new RegExp(@"^(a+)+\1b$", "", opts);
            var sw = Stopwatch.StartNew();
            var ex = Assert.Throws<RegExpMatchTimeoutException>(() => re.IsMatch(evilInput));
            sw.Stop();
            Assert.Equal(@"^(a+)+\1b$", ex.Pattern);
            Assert.Equal(timeout, ex.MatchTimeout);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"Timeout took too long: {sw.ElapsedMilliseconds}ms");
        }

        // 3. Global operations (Count / Replace / MatchAll / Split / EnumerateMatches) share one total deadline across all modes
        foreach (string mode in TestExecutionModes.AllModeList)
        {
            var globalRe = new RegExp(@"^(a+)+\1b$", "g", TestExecutionModes.GetOptions(mode) with { MatchTimeout = TimeSpan.FromMilliseconds(15) });
            Assert.Throws<RegExpMatchTimeoutException>(() => globalRe.Count(evilInput));
            Assert.Throws<RegExpMatchTimeoutException>(() => globalRe.Replace(evilInput, "x"));
            Assert.Throws<RegExpMatchTimeoutException>(() => globalRe.MatchAll(evilInput));
            Assert.Throws<RegExpMatchTimeoutException>(() => globalRe.Split(evilInput));
            Assert.Throws<RegExpMatchTimeoutException>(() =>
            {
                foreach (var _ in globalRe.EnumerateMatches(evilInput)) { }
            });
        }

        // 4. LinearEngine (both PikeVM TryMatch and LazyDfa IsMatch) respects timeout on large inputs
        string hugeA = new string('a', 2_000_000);
        var linRe = new RegExp(@"^([a-h]|ab)+z", "", new RegExpOptions
        {
            ExecutionMode = RegExpExecutionMode.Linear,
            MatchTimeout = TimeSpan.FromTicks(1), // 100ns -> guaranteed to trigger inside PikeVM & LazyDfa loops
        });
        Assert.Throws<RegExpMatchTimeoutException>(() => linRe.TryMatch(hugeA.AsSpan(), out _));
        Assert.Throws<RegExpMatchTimeoutException>(() => linRe.IsMatch(hugeA.AsSpan()));

        // 5. Fast match with generous timeout succeeds cleanly across all modes
        foreach (string mode in TestExecutionModes.AllModeList)
        {
            var fastRe = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", TestExecutionModes.GetOptions(mode) with { MatchTimeout = TimeSpan.FromSeconds(2) });
            Assert.Equal(2, fastRe.Count("2026-12-13 and 2027-01-01"));
        }

        // 6. Different MatchTimeouts share the exact same cached CompiledRegExpCore
        RegExpCache.Clear();
        var c1 = new RegExp(@"timeout_share_(\d+)", "", TimeSpan.FromMilliseconds(50));
        var c2 = new RegExp(@"timeout_share_(\d+)", "", TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, RegExpCache.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(50), c1.MatchTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(500), c2.MatchTimeout);
        Assert.True(c1.IsMatch("timeout_share_42"));
        Assert.True(c2.IsMatch("timeout_share_99"));
        Assert.Throws<RegExpMatchTimeoutException>(() => RegExp.IsMatch(evilInput.AsSpan(), @"^(a+)+\1b$", "", TimeSpan.FromMilliseconds(15)));
    }

    [Fact]
    public void LockFreeXxHashBytecodeAndIlCachesBoundLiveDynamicMethods()
    {
        int origBcMax = RegExpCache.MaxSize;
        int origIlMax = RegExpCache.IlMaxSize;
        int origMjMax = RegExpCache.MicroJitMaxSize;
        try
        {
            RegExpCache.MaxSize = 64;
            RegExpCache.IlMaxSize = 4;
            RegExpCache.MicroJitMaxSize = 4;
            RegExpCache.Clear();

            // Compile 20 distinct Tier-1 IL-eligible patterns into the bounded caches
            var compiledList = new List<RegExp>(20);
            for (int i = 0; i < 20; i++)
            {
                string pat = $@"tok{i}_(\d{{2}})-(\d{{2}})";
                var re = new RegExp(pat, "", RegExpOptions.Compiled);
                Assert.True(re.IsMatch($"xx tok{i}_12-34 yy"));
                compiledList.Add(re);
            }

            // IL cache must strictly cap live cached Tier-1 DynamicMethods at IlMaxSize (4)!
            Assert.True(RegExpCache.IlCount <= 4, $"Expected IlCount <= 4, got {RegExpCache.IlCount}");
            int liveIlCount = compiledList.Count(r => r.IsTier1Compiled);
            Assert.True(liveIlCount <= 4, $"Expected at most 4 live Tier-1 compiled cores, got {liveIlCount}");
            Assert.True(liveIlCount >= 1);

            // Displaced cores seamlessly fall back to Bytecode VM with zero JIT-thrashing allocations!
            var inputs = new string[20];
            for (int i = 0; i < 20; i++)
            {
                inputs[i] = $"xx tok{i}_56-78 yy";
                var m = compiledList[i].Exec(inputs[i]);
                Assert.NotNull(m);
                Assert.Equal("56", m![1].Value);
                Assert.Equal("78", m[2].Value);
            }
#if !NETFRAMEWORK
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
#endif
            for (int iter = 0; iter < 50; iter++)
            {
                for (int i = 0; i < 20; i++)
                    Assert.True(compiledList[i].IsMatch(inputs[i].AsSpan()));
            }
#if !NETFRAMEWORK
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
#endif

            // MicroJit cache strictly caps live MicroJit native modules at MicroJitMaxSize (4)!
            if (RegExp.IsMicroJitSupported)
            {
                RegExpCache.Clear();
                var mjList = new List<RegExp>(20);
                for (int i = 0; i < 20; i++)
                {
                    var re = new RegExp($@"mjtok{i}_(\d{{2}})-(\d{{2}})", "", RegExpOptions.MicroJit);
                    Assert.True(re.IsMatch($"xx mjtok{i}_12-34 yy"));
                    mjList.Add(re);
                }
                Assert.True(RegExpCache.MicroJitCount <= 4, $"Expected MicroJitCount <= 4, got {RegExpCache.MicroJitCount}");
                int liveMjCount = mjList.Count(r => r.IsMicroJitCompiled);
                Assert.True(liveMjCount <= 4, $"Expected at most 4 live MicroJit cores, got {liveMjCount}");
                Assert.True(liveMjCount >= 1);
                for (int i = 0; i < 20; i++)
                    Assert.Equal("56", mjList[i].Exec($"xx mjtok{i}_56-78 yy")?[1].Value);
            }

            // IL cache survives Bytecode cache clear and reuses existing compiled IL artifact!
            RegExpCache.Clear();
            var reA = new RegExp(@"reuse_il_(\d+)", "", RegExpOptions.Compiled);
            Assert.True(reA.IsTier1Compiled);
            Assert.Equal(1, RegExpCache.IlCount);
            RegExpCache.ClearBytecodeCache();
            Assert.Equal(0, RegExpCache.Count);
            Assert.Equal(1, RegExpCache.IlCount);
            var reA2 = new RegExp(@"reuse_il_(\d+)", "", RegExpOptions.Compiled);
            Assert.True(reA2.IsTier1Compiled);
            Assert.Equal("reuse_il_42", reA2.Exec("reuse_il_42")?.Value);

            // ClearIlCache evicts live IL delegates while preserving Bytecode cache!
            RegExpCache.ClearIlCache();
            Assert.Equal(0, RegExpCache.IlCount);
            Assert.False(reA2.IsTier1Compiled);
            Assert.Equal(1, RegExpCache.Count);
            Assert.Equal("reuse_il_99", reA2.Exec("reuse_il_99")?.Value);

            // Concurrent multi-threaded stress test over tiny colliding direct-mapped caches (3-tier AutoTierUp!)
            RegExpCache.MaxSize = 16;
            RegExpCache.IlMaxSize = 8;
            RegExpCache.MicroJitMaxSize = 8;
            RegExpCache.Clear();
            Parallel.For(0, 8, t =>
            {
                for (int iter = 0; iter < 80; iter++)
                {
                    int k = (t * 31 + iter) % 30;
                    var re = new RegExp($@"p{k}_(\d+)", "", RegExpOptions.Default);
                    for (int r = 0; r < 4; r++)
                    {
                        Assert.True(re.IsMatch($"p{k}_1234"));
                        Assert.False(re.IsMatch($"q{k}_1234"));
                    }
                }
            });
            Assert.True(RegExpCache.Count <= 16);
            Assert.True(RegExpCache.IlCount <= 8);
            Assert.True(RegExpCache.MicroJitCount <= 8);
        }
        finally
        {
            RegExpCache.Clear();
            RegExpCache.MaxSize = origBcMax;
            RegExpCache.IlMaxSize = origIlMax;
            RegExpCache.MicroJitMaxSize = origMjMax;
        }
    }

    [Fact]
    public void ExpandedNodeBudgetPreventsExponentialIlAndBytecodeBlowup()
    {
        // 1. Adversarial nested fixed-count repeat: (?:(?:(?:(?:a|b){8}){8}){8}){8} = 8^4 = 4096 repetitions!
        var sw = Stopwatch.StartNew();
        var evilNested8 = new RegExp("(?:(?:(?:(?:a|b){8}){8}){8}){8}", "", RegExpOptions.Compiled);
        sw.Stop();
        Assert.False(evilNested8.IsTier1Compiled); // Rejected by MaxIlExpandedNodes (default 256) -> Bytecode VM!
        Assert.True(sw.ElapsedMilliseconds < 500, $"Compilation took {sw.ElapsedMilliseconds}ms");
        Assert.True(evilNested8.IsMatch(new string('a', 4096)));
        Assert.False(evilNested8.IsMatch(new string('a', 4095)));

        // 2. Nested {4} inside BytecodeCompiler must also stay bounded by _unrollBudget!
        sw.Restart();
        var evilNested4 = new RegExp("(?:(?:(?:(?:a|b){4}){4}){4}){4}", "", RegExpOptions.NoIl);
        sw.Stop();
        Assert.False(evilNested4.IsTier1Compiled);
        Assert.True(sw.ElapsedMilliseconds < 500);
        Assert.True(evilNested4.IsMatch(new string('b', 256)));
        Assert.False(evilNested4.IsMatch(new string('b', 255)));

        // 3. Custom MaxIlExpandedNodes threshold controls IL eligibility
        const string ipv4 = @"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b";
        var ipv4Tight = new RegExp(ipv4, "", new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, MaxIlExpandedNodes = 10 });
        var ipv4Default = new RegExp(ipv4, "", RegExpOptions.Compiled);
        Assert.False(ipv4Tight.IsTier1Compiled);
        Assert.True(ipv4Default.IsTier1Compiled);
        Assert.True(ipv4Tight.IsMatch("192.168.1.1"));
        Assert.True(ipv4Default.IsMatch("192.168.1.1"));
    }

    [Fact]
    public void DisableIlCompilationMaxPatternLengthAndUntrustedOptionsWork()
    {
        // 1. DisableIlCompilation prevents IL even when ExecutionMode = Compiled (and falls back to MicroJit if enabled!)
        var noIlComp = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", new RegExpOptions
        {
            ExecutionMode = RegExpExecutionMode.Compiled,
            DisableIlCompilation = true,
            UseCache = false,
        });
        Assert.True(noIlComp.DisableIlCompilation);
        Assert.False(noIlComp.DisableMicroJitCompilation);
        Assert.False(noIlComp.IsTier1Compiled);
        if (RegExp.IsMicroJitSupported)
            Assert.True(noIlComp.IsMicroJitCompiled);
        for (int i = 0; i < 6; i++) Assert.True(noIlComp.IsMatch("Date: 2026-12-13"));
        Assert.False(noIlComp.IsTier1Compiled);
        Assert.Equal(2, noIlComp.Count("2026-12-13 and 2027-01-01"));

        // 2. DisableMicroJitCompilation opts out of MicroJit even under ExecutionMode = MicroJit or AutoTierUp
        var noMj = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", new RegExpOptions
        {
            ExecutionMode = RegExpExecutionMode.MicroJit,
            DisableMicroJitCompilation = true,
            UseCache = false,
        });
        Assert.True(noMj.DisableMicroJitCompilation);
        Assert.False(noMj.IsMicroJitCompiled);
        Assert.False(noMj.IsTier1Compiled);
        Assert.Equal(2, noMj.Count("2026-12-13 and 2027-01-01"));

        // 3. RegExpOptions.NoIl preset: zero IL, auto-accelerates with MicroJit, zero heap allocation on hot Span APIs
        var noIlPreset = new RegExp(@"id-(\d+)", "g", RegExpOptions.NoIl with { UseCache = false });
        for (int i = 0; i < 6; i++) { noIlPreset.IsMatch("id-1"); noIlPreset.Count("id-1 id-2"); }
        Assert.False(noIlPreset.IsTier1Compiled);
        if (RegExp.IsMicroJitSupported)
            Assert.True(noIlPreset.IsMicroJitCompiled);
#if !NETFRAMEWORK
        long before = GC.GetAllocatedBytesForCurrentThread();
#endif
        for (int i = 0; i < 50; i++)
        {
            _ = noIlPreset.IsMatch("prefix id-12345".AsSpan());
            _ = noIlPreset.Count("id-1 id-2 id-3".AsSpan());
        }
#if !NETFRAMEWORK
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
#endif

        // 4. MaxPatternLength rejects oversized patterns before parsing
        var capOpts = new RegExpOptions { MaxPatternLength = 16 };
        Assert.Throws<RegExpSyntaxException>(() => new RegExp(new string('a', 17), "", capOpts));
        var okRe = new RegExp(new string('a', 16), "", capOpts);
        Assert.True(okRe.IsMatch(new string('a', 16)));

        // 5. RegExpOptions.Untrusted preset disables BOTH IL and MicroJit compilation
        var untrusted = new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "", RegExpOptions.Untrusted);
        Assert.True(untrusted.DisableIlCompilation);
        Assert.True(untrusted.DisableMicroJitCompilation);
        Assert.Equal(TimeSpan.FromSeconds(1), untrusted.MatchTimeout);
        for (int i = 0; i < 6; i++) Assert.True(untrusted.IsMatch("2026-12-13"));
        Assert.False(untrusted.IsTier1Compiled);
        Assert.False(untrusted.IsMicroJitCompiled);
        Assert.Throws<RegExpSyntaxException>(() => new RegExp(new string('a', 10_001), "", RegExpOptions.Untrusted));
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void RegExpEscapeMatchesEs2025(string mode)
    {
        string escaped = RegExp.Escape("a.b+c*(d)[e]?$^\\/|");
        var re = new RegExp(escaped, "u", TestExecutionModes.GetOptions(mode));
        Assert.True(re.IsMatch("a.b+c*(d)[e]?$^\\/|"));
        Assert.False(re.IsMatch("axb+c"));
        Assert.StartsWith("\\x61", escaped);
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void EscapedAndRawLoneSurrogatesRemainSeparateInUnicodeModes(string mode)
    {
        const string frog = "\U0001F438"; // \uD83D\uDC38
        const string xFrog = "x\U0001F438";
        var opts = TestExecutionModes.GetOptions(mode);

        // Mixed escaped+raw, raw+escaped, and \u{...} lone surrogates MUST NOT pair in /u or /v modes
        string[] nonPairingPatterns =
        [
            "\\uD83D\uDC38",
            "\\uD83D\uDC38|zz",
            "\uD83D\\uDC38",
            "\uD83D\\u{DC38}",
            "\\u{D83D}\uDC38",
            "\\u{D83D}\\u{DC38}",
            "\\u{D83D}\\uDC38",
            "\\uD83D\\u{DC38}",
        ];

        foreach (string flag in new[] { "u", "v" })
        {
            foreach (string pat in nonPairingPatterns)
            {
                var re = new RegExp(pat, flag, opts);
                Assert.Null(re.Exec(frog));
                Assert.False(re.IsMatch(frog));
            }

            // Preceded by plain literal 'x'
            var xRe = new RegExp("x\\uD83D\uDC38", flag, opts);
            Assert.Null(xRe.Exec(xFrog));
            Assert.False(xRe.IsMatch(xFrog));

            // Alternation still matches second branch
            var altRe = new RegExp("\\uD83D\uDC38|zz", flag, opts);
            Assert.Equal("zz", altRe.Exec("zz")?.Value);

            // Raw surrogate pair and double \uXXXX escape DO form a surrogate pair matching frog
            Assert.Equal(frog, new RegExp("\uD83D\uDC38", flag, opts).Exec(frog)?.Value);
            Assert.Equal(frog, new RegExp("\\uD83D\\uDC38", flag, opts).Exec(frog)?.Value);

            // Quantified mixed lone surrogates
            var q1 = new RegExp("\\uD83D\uDC38?", flag, opts);
            Assert.Null(q1.Exec(frog));
            Assert.Equal("\uD83D", q1.Exec("\uD83D")?.Value);
            Assert.Equal("\uD83D", q1.Exec("\uD83Dx")?.Value);

            var q2 = new RegExp("\uD83D\\uDC38?", flag, opts);
            Assert.Null(q2.Exec(frog));
            Assert.Equal("\uD83D", q2.Exec("\uD83D")?.Value);

            // Quantified combined \uXXXX\uYYYY pair quantifies the entire astral code point
            var qPair = new RegExp("\\uD83D\\uDC38?", flag, opts);
            Assert.Equal(frog, qPair.Exec(frog)?.Value);
            Assert.Equal("", qPair.Exec("\uD83D")?.Value);
        }

        // /v \q{...} string set with mixed lone surrogates must not match frog, while double \uXXXX does
        Assert.Null(new RegExp("[\\q{\\uD83D\uDC38}]", "v", opts).Exec(frog));
        Assert.Equal(frog, new RegExp("[\\q{\\uD83D\\uDC38}]", "v", opts).Exec(frog)?.Value);
        Assert.Throws<RegExpSyntaxException>(() => new RegExp("[^\\q{\\uD83D\uDC38}]", "v", opts));

        // Non-unicode mode: code-unit semantics match frog in all forms
        Assert.Equal(frog, new RegExp("\\uD83D\uDC38", "", opts).Exec(frog)?.Value);
        Assert.Equal(xFrog, new RegExp("x\\uD83D\uDC38", "", opts).Exec(xFrog)?.Value);
        Assert.Equal(frog, new RegExp("\uD83D\\uDC38", "", opts).Exec(frog)?.Value);
        Assert.Equal(frog, new RegExp("\uD83D\uDC38", "", opts).Exec(frog)?.Value);
        Assert.Equal(frog, new RegExp("\\uD83D\\uDC38", "", opts).Exec(frog)?.Value);
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void DeferredTimeoutStillBoundsCatastrophicLookaroundsAndMultiMatchSpecialized(string mode)
    {
        var baseOpts = TestExecutionModes.GetOptions(mode);
        string evilA = new string('a', 32) + "b";
        string evilNoB = new string('a', 32) + "c";

        foreach (var timeout in new[] { TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(50) })
        {
            foreach (string pat in new[] { @"^((?=a)a+)+b$", @"^(?:(?=a)a|a)*b" })
            {
                var re = new RegExp(pat, "", baseOpts with { MatchTimeout = timeout });
                var sw = Stopwatch.StartNew();
                Assert.Throws<RegExpMatchTimeoutException>(() => re.IsMatch(evilNoB));
                sw.Stop();
                Assert.True(sw.ElapsedMilliseconds < 2000, $"[{mode}] Pattern {pat} with timeout {timeout} took {sw.ElapsedMilliseconds}ms");
            }
        }

        // Valid match on same lookaround pattern with generous timeout succeeds
        Assert.True(new RegExp(@"^((?=a)a+)+b$", "", baseOpts with { MatchTimeout = TimeSpan.FromSeconds(2) }).IsMatch(evilA));

        // Specialized matcher multi-match APIs still enforce tight timeouts on large inputs
        string manyAs = new string('a', 200_000);
        var specTiny = new RegExp("a", "g", baseOpts with { MatchTimeout = TimeSpan.FromTicks(1) });
        Assert.Throws<RegExpMatchTimeoutException>(() => specTiny.Count(manyAs));
        Assert.Throws<RegExpMatchTimeoutException>(() => specTiny.Replace(manyAs, "b"));
        Assert.Throws<RegExpMatchTimeoutException>(() => specTiny.Split(manyAs));
        Assert.Throws<RegExpMatchTimeoutException>(() => specTiny.MatchAll(manyAs));
        Assert.Throws<RegExpMatchTimeoutException>(() =>
        {
            foreach (var _ in specTiny.EnumerateMatches(manyAs)) { }
        });

        // Short calls with finite timeout (e.g. 10s) stay zero-allocation on hot Span APIs
        var email10s = new RegExp(@"^[a-zA-Z0-9\-\._]+@[a-zA-Z0-9\-_]+(\.?[a-zA-Z0-9\-_]*)\.[a-zA-Z]{2,3}$", "", baseOpts with { MatchTimeout = TimeSpan.FromSeconds(10) });
        var lit10s = new RegExp(@"mac\.com", "", baseOpts with { MatchTimeout = TimeSpan.FromSeconds(10) });
        int warmup = mode == "AutoTierUp" ? RegExpOptions.DefaultIlTierUpThreshold + 4 : 6;
        for (int i = 0; i < warmup; i++)
        {
            _ = email10s.IsMatch("alice@mac.com".AsSpan());
            _ = email10s.IsMatch("alice(at)mac.com".AsSpan());
            _ = lit10s.IsMatch("alice@mac.com".AsSpan());
            _ = lit10s.TryMatch("alice@mac.com".AsSpan(), out _);
        }
#if !NETFRAMEWORK
        long before = GC.GetAllocatedBytesForCurrentThread();
#endif
        for (int i = 0; i < 200; i++)
        {
            Assert.True(email10s.IsMatch("alice@mac.com".AsSpan()));
            Assert.False(email10s.IsMatch("alice(at)mac.com".AsSpan()));
            Assert.True(lit10s.IsMatch("alice@mac.com".AsSpan()));
            Assert.True(lit10s.TryMatch("alice@mac.com".AsSpan(), out _));
        }
#if !NETFRAMEWORK
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
#endif
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void PrefilterRankingOptimizesDnaAndTagCloudPatterns(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);

        // 1. SunSpider regexp-dna: 2-char leading prefixes upgrade to 5-char BoundedInnerMultiLiteral
        var dna1 = new RegExp("ag[act]gtaaa|tttac[agt]ct", "ig", opts);
        var dna2 = new RegExp("agggt[cgt]aa|tt[acg]accct", "ig", opts);
        Assert.Equal(PrefilterKind.BoundedInnerMultiLiteral, dna1.PrefilterKind);
        Assert.Equal(PrefilterKind.BoundedInnerMultiLiteral, dna2.PrefilterKind);
        if (mode == "Compiled")
        {
            Assert.True(dna1.IsTier1Compiled);
            Assert.True(dna2.IsTier1Compiled);
        }

        string dnaSample = "xxAGAGTAAAyyTTTACACTzzAGGGTCAAwwTTAACCCTqq";
        Assert.Equal(2, dna1.Count(dnaSample));
        Assert.Equal(2, dna2.Count(dnaSample));
        Assert.Equal(
            new RegExp("ag[act]gtaaa|tttac[agt]ct", "ig", RegExpOptions.Interpreted).Count(dnaSample),
            dna1.Count(dnaSample));
        Assert.Equal(
            new RegExp("agggt[cgt]aa|tt[acg]accct", "ig", RegExpOptions.Interpreted).Count(dnaSample),
            dna2.Count(dnaSample));

        // 2. SunSpider string-tagcloud bracket pattern: extracts InnerLiteralWithPrefixClass('[')
        var bracketRe = new RegExp(@"(?:^|:|,)(?:\s*\[)+", "g", opts);
        var bracketInterp = new RegExp(@"(?:^|:|,)(?:\s*\[)+", "g", RegExpOptions.Interpreted with { UseCache = false });
        Assert.Equal(PrefilterKind.InnerLiteralWithPrefixClass, bracketRe.PrefilterKind);
        if (mode == "Compiled")
            Assert.True(bracketRe.IsTier1Compiled);

        string[] bracketInputs =
        [
            "[1, 2]",
            "   [1, 2]",
            "{\"a\":  [1, 2], \"b\": [ [3]]}",
            "a:,[1]",
            "a::  [1]",
            "abc[1]",
            "abc   [1]",
            "  : [ ,  [ [x]",
            "{\"tag\": \"hello\", \"popularity\": 42}",
        ];
        foreach (string inp in bracketInputs)
        {
            Assert.Equal(bracketInterp.Replace(inp, ""), bracketRe.Replace(inp, ""));
            Assert.Equal(bracketInterp.Count(inp), bracketRe.Count(inp));
        }

        // 3. Non-multiline ^ inside alternation without inner literal: AllowPositionZero avoids pulling \s into LeadingCharClass
        var altAnchorRe = new RegExp(@"(?:^|:|,)\s*\w+", "g", opts);
        var altAnchorInterp = new RegExp(@"(?:^|:|,)\s*\w+", "g", RegExpOptions.Interpreted with { UseCache = false });
        Assert.Equal(PrefilterKind.LeadingCharClass, altAnchorRe.PrefilterKind);
        foreach (string inp in new[] { "foo, bar: baz", "  foo, bar", "x  foo", "!!!foo, bar", "   " })
        {
            var expected = altAnchorInterp.MatchAll(inp).Select(m => m.Value).ToArray();
            var actual = altAnchorRe.MatchAll(inp).Select(m => m.Value).ToArray();
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void Tier1IlSupportsOptionalCapturesAndDeterministicQuantifiedSequences(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);

        // 1. SunSpider string-tagcloud JSON tokenizer
        const string jsonTokPat = @"""[^""\\\n\r]*""|true|false|null|-?\d+(?:\.\d*)?(:?[eE][+\-]?\d+)?";
        var tokRe = new RegExp(jsonTokPat, "g", opts);
        var tokInterp = new RegExp(jsonTokPat, "g", RegExpOptions.Interpreted with { UseCache = false });
        if (mode == "Compiled")
            Assert.True(tokRe.IsTier1Compiled);

        string jsonSample = "[{\"tag\": \"hello\", \"n\": -12.34e+5, \"k\": 42, \"bad\": 12e, \"b\": true, \"f\": false, \"z\": null}]";
        Assert.Equal(tokInterp.Replace(jsonSample, "]"), tokRe.Replace(jsonSample, "]"));
        tokRe.LastIndex = 0;
        var mExp = tokRe.Exec("val: 1.5e-3");
        Assert.NotNull(mExp);
        Assert.Equal("1.5e-3", mExp!.Value);
        Assert.Equal("e-3", mExp[1].Value);
        tokRe.LastIndex = 0;
        var mNoExp = tokRe.Exec("val: 123e");
        Assert.NotNull(mNoExp);
        Assert.Equal("123", mNoExp!.Value);
        Assert.False(mNoExp[1].Success); // Partial exponent failure must undo capture 1!

        // 2. Exact ECMAScript capture-undo & backtrack semantics across optional captures and quantified sequences
        var cases = new (string Pattern, string Input)[]
        {
            (@"(\d+)?\d", "1"),
            (@"(\d+)?\d", "12"),
            (@"((a)|b)?a", "a"),
            (@"((a)|a)?a", "a"),
            (@"((a)|a)?a", "aa"),
            (@"(a)??a", "a"),
            (@"(a)??b", "ab"),
            (@"(a)?\1", "a"),
            (@"(a)?\1", "aa"),
            (@"(a)?\1", ""),
            (@"(?:(a)?){2}", "ab"),
            (@"(?:(a)?){2}", "aa"),
            (@"(?:\s*\[)+", "[ [ ["),
            (@"(?:\s*\[)+\[", " [["),
            (@"(?:ab)+ab", "abab"),
            (@"(?:ab)+ab", "ab"),
            (@"(?:ab)*ab", "ab"),
            (@"(?:ab){2,3}ab", "ababab"),
            (@"(?:ab){2,3}ab", "abab"),
            (@"(?:[a-z0-9-]+\.)+com", "a.b.com"),
            (@"((?:\s*\[)+){2}", "[ ["),
        };

        foreach (var (pat, inp) in cases)
        {
            var reMode = new RegExp(pat, "", opts);
            var reVm = new RegExp(pat, "", RegExpOptions.Interpreted with { UseCache = false });
            if (mode == "Compiled")
                Assert.True(reMode.IsTier1Compiled, $"Expected Tier-1 IL compilation for /{pat}/");

            var mMode = reMode.Exec(inp);
            var mVm = reVm.Exec(inp);
            if (mVm is null)
            {
                Assert.Null(mMode);
            }
            else
            {
                Assert.NotNull(mMode);
                Assert.Equal(mVm.Index, mMode!.Index);
                Assert.Equal(mVm.Value, mMode.Value);
                Assert.Equal(mVm.GroupCount, mMode.GroupCount);
                for (int g = 0; g < mVm.GroupCount; g++)
                {
                    Assert.Equal(mVm[g].Success, mMode[g].Success);
                    Assert.Equal(mVm[g].Value, mMode[g].Value);
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void FindMatchesBatchesSpecializedAndGeneralPatterns(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);
        Span<RegExpMatchSpan> buf = stackalloc RegExpMatchSpan[4];

        // 1. Single-char literal
        var rChar = new RegExp("a", "g", opts);
        int n = rChar.FindMatches("abacadaea".AsSpan(), buf, 0);
        Assert.Equal(4, n);
        Assert.Equal(new RegExpMatchSpan(0, 1), buf[0]);
        Assert.Equal(new RegExpMatchSpan(2, 1), buf[1]);
        Assert.Equal(new RegExpMatchSpan(4, 1), buf[2]);
        Assert.Equal(new RegExpMatchSpan(6, 1), buf[3]);
        n = rChar.FindMatches("abacadaea".AsSpan(), buf, 7);
        Assert.Equal(1, n);
        Assert.Equal(new RegExpMatchSpan(8, 1), buf[0]);

        // 2. Multi-char literal
        var rLit = new RegExp("ab", "g", opts);
        n = rLit.FindMatches("xxab_ab_ab".AsSpan(), buf, 0);
        Assert.Equal(3, n);
        Assert.Equal(new RegExpMatchSpan(2, 2), buf[0]);
        Assert.Equal(new RegExpMatchSpan(5, 2), buf[1]);
        Assert.Equal(new RegExpMatchSpan(8, 2), buf[2]);

        // 3. \b\w+\b with short gaps, long gaps (>16), long runs (>24), and mid-word startIndex
        var rWord = new RegExp(@"\b\w+\b", "g", opts);
        string longGap = new string(' ', 25);
        string longWord = new string('z', 30);
        string text = $"a=bc+def{longGap}{longWord}!";
        n = rWord.FindMatches(text.AsSpan(), buf, 0);
        Assert.Equal(4, n);
        Assert.Equal("a", text.Substring(buf[0].Index, buf[0].Length));
        Assert.Equal("bc", text.Substring(buf[1].Index, buf[1].Length));
        Assert.Equal("def", text.Substring(buf[2].Index, buf[2].Length));
        Assert.Equal(longWord, text.Substring(buf[3].Index, buf[3].Length));
        // Mid-word startIndex=3 inside "bc" must skip "c" and match "def"
        n = rWord.FindMatches(text.AsSpan(), buf, 3);
        Assert.Equal(2, n);
        Assert.Equal("def", text.Substring(buf[0].Index, buf[0].Length));
        Assert.Equal(longWord, text.Substring(buf[1].Index, buf[1].Length));

        // 4. Stops immediately after an empty match
        var rEmpty = new RegExp("a*", "g", opts);
        n = rEmpty.FindMatches("baaa".AsSpan(), buf, 0);
        Assert.Equal(1, n);
        Assert.Equal(new RegExpMatchSpan(0, 0), buf[0]);
        n = rEmpty.FindMatches("baaa".AsSpan(), buf, 1);
        Assert.Equal(2, n);
        Assert.Equal(new RegExpMatchSpan(1, 3), buf[0]);
        Assert.Equal(new RegExpMatchSpan(4, 0), buf[1]);

        // 5. General (non-specialized) pattern with capture group
        var rGen = new RegExp(@"id=(\d+)", "g", opts);
        n = rGen.FindMatches("id=1 id=22 id=333".AsSpan(), buf, 0);
        Assert.Equal(3, n);
        Assert.Equal(new RegExpMatchSpan(0, 4), buf[0]);
        Assert.Equal(new RegExpMatchSpan(5, 5), buf[1]);
        Assert.Equal(new RegExpMatchSpan(11, 6), buf[2]);
    }
}
