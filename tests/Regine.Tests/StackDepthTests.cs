using Xunit;

namespace Regine.Tests;

/// <summary>
/// Deep-nesting and stack-safety stress tests executed on both standard threads (at Test262 depth 200)
/// and constrained 256 KB stack threads (matching hostile / untrusted-pattern probe conditions)
/// to verify Regine never triggers an uncatchable StackOverflowException across parser, analyzer,
/// bytecode VM, IL JIT, or linear engines.
/// </summary>
public class StackDepthTests
{
    private const int SmallStackBytes = 256 * 1024;

    private static void RunOnSmallStack(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, SmallStackBytes);

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Small-stack worker thread timed out.");
        if (failure is not null)
            throw new AggregateException("Small-stack test failed.", failure);
    }

    private static string Repeat(string s, int count)
    {
        var sb = new System.Text.StringBuilder(s.Length * count);
        for (int i = 0; i < count; i++) sb.Append(s);
        return sb.ToString();
    }

    // ---- 1. Full Test262 Nesting Depth (200) on Standard Stack ----

    [Theory]
    [InlineData(200, "")]
    [InlineData(200, "u")]
    [InlineData(200, "v")]
    public void DeepCapturingGroups_AtTest262Limit_Succeeds(int depth, string flags)
    {
        string pattern = Repeat("(", depth) + "a" + Repeat(")", depth);
        foreach (string mode in TestExecutionModes.AllModeList)
        {
            var re = new RegExp(pattern, flags, TestExecutionModes.GetOptions(mode));
            Assert.True(re.IsMatch("a"));
            Assert.False(re.IsMatch("b"));
            var m = re.Exec("a");
            Assert.NotNull(m);
            Assert.Equal("a", m![depth].Value);
        }
    }

    [Theory]
    [InlineData(200, "")]
    [InlineData(200, "u")]
    [InlineData(200, "v")]
    public void DeepNonCapturingGroups_AtTest262Limit_Succeeds(int depth, string flags)
    {
        string pattern = Repeat("(?:", depth) + "abc" + Repeat(")", depth);
        foreach (string mode in TestExecutionModes.AllModeList)
        {
            var re = new RegExp(pattern, flags, TestExecutionModes.GetOptions(mode));
            Assert.True(re.IsMatch("xxabcyy"));
            Assert.False(re.IsMatch("xxabdyy"));
        }
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void DeepModifierGroups_AtDepth200_Succeeds(string mode)
    {
        const int depth = 200;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < depth; i++)
            sb.Append((i & 1) == 0 ? "(?i:" : "(?-i:");
        sb.Append("abc");
        for (int i = 0; i < depth; i++)
            sb.Append(')');
        string pattern = sb.ToString();

        var re = new RegExp(pattern, "u", TestExecutionModes.GetOptions(mode));
        // Innermost modifier at i=199 is (?-i:), so case-sensitive!
        Assert.True(re.IsMatch("abc"));
        Assert.False(re.IsMatch("ABC"));
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void DeepLookaheadsAndLookbehinds_AtDepth200_Succeeds(string mode)
    {
        var opts = TestExecutionModes.GetOptions(mode);
        string lookahead = Repeat("(?=", 200) + "abc" + Repeat(")", 200) + "abc";
        string lookbehind = "abc" + Repeat("(?<=", 200) + "abc" + Repeat(")", 200);

        var reLa = new RegExp(lookahead, "u", opts);
        Assert.True(reLa.IsMatch("abc"));
        Assert.False(reLa.IsMatch("abd"));

        var reLb = new RegExp(lookbehind, "u", opts);
        Assert.True(reLb.IsMatch("abc"));
        Assert.False(reLb.IsMatch("abd"));
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void DeepUnicodeSetClasses_AtDepth200_Succeeds(string mode)
    {
        const int depth = 200;
        string pattern = Repeat("[", depth) + "a-z" + Repeat("]", depth);
        var re = new RegExp(pattern, "v", TestExecutionModes.GetOptions(mode));
        Assert.True(re.IsMatch("m"));
        Assert.False(re.IsMatch("5"));
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void DeepQuantifiedGroups_AtDepth200_Succeeds(string mode)
    {
        string pattern = Repeat("(?:", 200) + "a" + Repeat(")+", 200);
        var opts = TestExecutionModes.GetOptions(mode) with { MatchTimeout = TimeSpan.FromSeconds(2) };
        var re = new RegExp(pattern, "", opts);
        Assert.True(re.IsMatch("a"));
        Assert.False(re.IsMatch("b"));
    }

    // ---- 2. Constrained 256 KB Stack Thread Probes (No StackOverflowException!) ----

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void ModerateNesting_AtDepth32_SucceedsAcrossAllConstructsOn256KbStack(string mode)
    {
        const int d = 32;
        string cap = Repeat("(", d) + "a" + Repeat(")", d);
        string nonCap = Repeat("(?:", d) + "abc" + Repeat(")", d);
        string la = Repeat("(?=", d) + "abc" + Repeat(")", d) + "abc";
        string lb = "abc" + Repeat("(?<=", d) + "abc" + Repeat(")", d);
        string vSet = Repeat("[", d) + "a-z" + Repeat("]", d);
        string quant = Repeat("(?:", d) + "a" + Repeat(")+", d);
        var opts = TestExecutionModes.GetOptions(mode);

        RunOnSmallStack(() =>
        {
            Assert.True(new RegExp(cap, "u", opts).IsMatch("a"));
            Assert.True(new RegExp(nonCap, "u", opts).IsMatch("abc"));
            Assert.True(new RegExp(la, "u", opts).IsMatch("abc"));
            Assert.True(new RegExp(lb, "u", opts).IsMatch("abc"));
            Assert.True(new RegExp(vSet, "v", opts).IsMatch("m"));
            Assert.True(new RegExp(quant, "", opts).IsMatch("a"));
        });
    }

    [Theory]
    [InlineData(100, "(", ")", "u")]
    [InlineData(200, "(", ")", "u")]
    [InlineData(100, "(?=", ")", "u")]
    [InlineData(200, "(?<=", ")", "u")]
    [InlineData(150, "[", "]", "v")]
    public void DeepNestingOn256KbStack_EitherMatchesCleanlyOrThrowsSyntaxException(
        int depth, string open, string close, string flags)
    {
        string body = open == "[" ? "a-z" : "a";
        string pattern = Repeat(open, depth) + body + Repeat(close, depth);
        RunOnSmallStack(() =>
        {
            foreach (string mode in TestExecutionModes.AllModeList)
            {
                try
                {
                    var re = new RegExp(pattern, flags, TestExecutionModes.GetOptions(mode));
                    Assert.True(re.IsMatch("a"));
                }
                catch (RegExpSyntaxException)
                {
                    // Expected when RuntimeHelpers.TryEnsureSufficientExecutionStack guards a tiny 256 KB stack during parsing
                }
                catch (InsufficientExecutionStackException)
                {
                    // Expected if a deeply nested lookaround parses on a small stack and hits the VM execution stack guard
                }
            }
        });
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void PrecompiledDeepLookaround_On256KbStack_NeverOverflowsStack(string mode)
    {
        // Compile on standard stack at depth 200, then execute on a constrained 256 KB stack thread
        string lookahead = Repeat("(?=", 200) + "abc" + Repeat(")", 200) + "abc";
        var re = new RegExp(lookahead, "u", TestExecutionModes.GetOptions(mode));

        RunOnSmallStack(() =>
        {
            try
            {
                Assert.True(re.IsMatch("abc"));
            }
            catch (InsufficientExecutionStackException)
            {
                // Clean guard instead of uncatchable process-killing StackOverflowException
            }
        });
    }

    [Theory]
    [InlineData(500, "(", ")", "")]
    [InlineData(2000, "(", ")", "u")]
    [InlineData(10000, "(", ")", "v")]
    [InlineData(20000, "(", ")", "u")]
    [InlineData(500, "(?:", ")", "")]
    [InlineData(2000, "(?:", ")", "u")]
    [InlineData(20000, "(?:", ")", "u")]
    [InlineData(500, "(?=", ")", "u")]
    [InlineData(500, "(?<=", ")", "u")]
    [InlineData(500, "(?i:", ")", "u")]
    [InlineData(500, "[", "]", "v")]
    [InlineData(5000, "[", "]", "v")]
    public void HostileExcessiveNesting_ThrowsCatchableSyntaxException_On256KbStack(
        int depth, string open, string close, string flags)
    {
        string pattern = Repeat(open, depth) + "a" + Repeat(close, depth);
        RunOnSmallStack(() =>
        {
            Assert.Throws<RegExpSyntaxException>(() =>
                new RegExp(pattern, flags, new RegExpOptions { UseCache = false }));
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("u")]
    [InlineData("v")]
    public void DeeplyNestedFiniteQuantifiers_AtDepth300_Succeeds(string flags)
    {
        // Jint RegExpCaptureTests.UnicodePatternsSupportDeeplyNestedFiniteQuantifiers
        string pattern = Repeat("(?:", 300) + "a" + Repeat("){1}", 300);
        foreach (string mode in TestExecutionModes.AllModeList)
        {
            var re = new RegExp(pattern, flags, TestExecutionModes.GetOptions(mode));
            Assert.True(re.IsMatch("a"));
            Assert.False(re.IsMatch("b"));
            Assert.Equal("a", re.Exec("xxayy")?.Value);
        }
    }

    [Theory]
    [InlineData(20000, "(", ")", "u")]
    [InlineData(20000, "(?:", ")", "u")]
    [InlineData(20000, "[", "]", "v")]
    public void HostileExcessiveNesting_ThrowsCatchableSyntaxException_OnStandardStack(
        int depth, string open, string close, string flags)
    {
        string pattern = Repeat(open, depth) + "a" + Repeat(close, depth);
        Assert.Throws<RegExpSyntaxException>(() =>
            new RegExp(pattern, flags, new RegExpOptions { UseCache = false }));
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void WidePatterns_AlternationsGroupsAndLongLiterals_SucceedOn256KbStack(string mode)
    {
        string wideAlt = "^(?:" + string.Join("|", Enumerable.Range(0, 5000).Select(i => $"w{i}")) + ")$";
        string wideGroups = Repeat("(a)", 2000);
        string longLiteral = new string('x', 20000);
        var opts = TestExecutionModes.GetOptions(mode);

        RunOnSmallStack(() =>
        {
            var reAlt = new RegExp(wideAlt, "u", opts);
            Assert.True(reAlt.IsMatch("w4999"));
            Assert.False(reAlt.IsMatch("w5000"));

            var reGroups = new RegExp(wideGroups, "u", opts);
            string twoThousandAs = new string('a', 2000);
            Assert.True(reGroups.IsMatch(twoThousandAs));
            Assert.False(reGroups.IsMatch(new string('a', 1999)));

            var reLit = new RegExp(longLiteral, "u", opts);
            Assert.True(reLit.IsMatch(longLiteral));
            Assert.False(reLit.IsMatch(new string('x', 19999)));
        });
    }
}
