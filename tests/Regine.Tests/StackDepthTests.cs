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
        var reDefault = new RegExp(pattern, flags, new RegExpOptions { UseCache = false });
        Assert.True(reDefault.IsMatch("a"));
        Assert.False(reDefault.IsMatch("b"));
        var m = reDefault.Exec("a");
        Assert.NotNull(m);
        Assert.Equal("a", m![depth].Value);

        var reNoIl = new RegExp(pattern, flags, new RegExpOptions { DisableIlCompilation = true, UseCache = false });
        Assert.True(reNoIl.IsMatch("a"));
    }

    [Theory]
    [InlineData(200, "")]
    [InlineData(200, "u")]
    [InlineData(200, "v")]
    public void DeepNonCapturingGroups_AtTest262Limit_Succeeds(int depth, string flags)
    {
        string pattern = Repeat("(?:", depth) + "abc" + Repeat(")", depth);
        var re = new RegExp(pattern, flags, new RegExpOptions { UseCache = false });
        Assert.True(re.IsMatch("xxabcyy"));
        Assert.False(re.IsMatch("xxabdyy"));
    }

    [Fact]
    public void DeepModifierGroups_AtDepth200_Succeeds()
    {
        const int depth = 200;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < depth; i++)
            sb.Append((i & 1) == 0 ? "(?i:" : "(?-i:");
        sb.Append("abc");
        for (int i = 0; i < depth; i++)
            sb.Append(')');
        string pattern = sb.ToString();

        var re = new RegExp(pattern, "u", new RegExpOptions { UseCache = false });
        // Innermost modifier at i=199 is (?-i:), so case-sensitive!
        Assert.True(re.IsMatch("abc"));
        Assert.False(re.IsMatch("ABC"));
    }

    [Fact]
    public void DeepLookaheadsAndLookbehinds_AtDepth200_Succeeds()
    {
        string lookahead = Repeat("(?=", 200) + "abc" + Repeat(")", 200) + "abc";
        string lookbehind = "abc" + Repeat("(?<=", 200) + "abc" + Repeat(")", 200);

        var reLa = new RegExp(lookahead, "u", new RegExpOptions { UseCache = false });
        Assert.True(reLa.IsMatch("abc"));
        Assert.False(reLa.IsMatch("abd"));

        var reLb = new RegExp(lookbehind, "u", new RegExpOptions { UseCache = false });
        Assert.True(reLb.IsMatch("abc"));
        Assert.False(reLb.IsMatch("abd"));
    }

    [Fact]
    public void DeepUnicodeSetClasses_AtDepth200_Succeeds()
    {
        const int depth = 200;
        string pattern = Repeat("[", depth) + "a-z" + Repeat("]", depth);
        var re = new RegExp(pattern, "v", new RegExpOptions { UseCache = false });
        Assert.True(re.IsMatch("m"));
        Assert.False(re.IsMatch("5"));
    }

    [Fact]
    public void DeepQuantifiedGroups_AtDepth200_Succeeds()
    {
        string pattern = Repeat("(?:", 200) + "a" + Repeat(")+", 200);
        var re = new RegExp(pattern, "", new RegExpOptions { MatchTimeout = TimeSpan.FromSeconds(2), UseCache = false });
        Assert.True(re.IsMatch("a"));
        Assert.False(re.IsMatch("b"));
    }

    // ---- 2. Constrained 256 KB Stack Thread Probes (No StackOverflowException!) ----

    [Fact]
    public void ModerateNesting_AtDepth32_SucceedsAcrossAllConstructsOn256KbStack()
    {
        const int d = 32;
        string cap = Repeat("(", d) + "a" + Repeat(")", d);
        string nonCap = Repeat("(?:", d) + "abc" + Repeat(")", d);
        string la = Repeat("(?=", d) + "abc" + Repeat(")", d) + "abc";
        string lb = "abc" + Repeat("(?<=", d) + "abc" + Repeat(")", d);
        string vSet = Repeat("[", d) + "a-z" + Repeat("]", d);
        string quant = Repeat("(?:", d) + "a" + Repeat(")+", d);

        RunOnSmallStack(() =>
        {
            Assert.True(new RegExp(cap, "u", new RegExpOptions { UseCache = false }).IsMatch("a"));
            Assert.True(new RegExp(nonCap, "u", new RegExpOptions { UseCache = false }).IsMatch("abc"));
            Assert.True(new RegExp(la, "u", new RegExpOptions { UseCache = false }).IsMatch("abc"));
            Assert.True(new RegExp(lb, "u", new RegExpOptions { UseCache = false }).IsMatch("abc"));
            Assert.True(new RegExp(vSet, "v", new RegExpOptions { UseCache = false }).IsMatch("m"));
            Assert.True(new RegExp(quant, "", new RegExpOptions { UseCache = false }).IsMatch("a"));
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
            try
            {
                var re = new RegExp(pattern, flags, new RegExpOptions { UseCache = false });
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
        });
    }

    [Fact]
    public void PrecompiledDeepLookaround_On256KbStack_NeverOverflowsStack()
    {
        // Compile on standard stack at depth 200, then execute on a constrained 256 KB stack thread
        string lookahead = Repeat("(?=", 200) + "abc" + Repeat(")", 200) + "abc";
        var re = new RegExp(lookahead, "u", new RegExpOptions { UseCache = false });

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
        var re = new RegExp(pattern, flags, new RegExpOptions { UseCache = false });
        Assert.True(re.IsMatch("a"));
        Assert.False(re.IsMatch("b"));
        Assert.Equal("a", re.Exec("xxayy")?.Value);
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

    [Fact]
    public void WidePatterns_AlternationsGroupsAndLongLiterals_SucceedOn256KbStack()
    {
        string wideAlt = "^(?:" + string.Join("|", Enumerable.Range(0, 5000).Select(i => $"w{i}")) + ")$";
        string wideGroups = Repeat("(a)", 2000);
        string longLiteral = new string('x', 20000);

        RunOnSmallStack(() =>
        {
            var reAlt = new RegExp(wideAlt, "u", new RegExpOptions { UseCache = false });
            Assert.True(reAlt.IsMatch("w4999"));
            Assert.False(reAlt.IsMatch("w5000"));

            var reGroups = new RegExp(wideGroups, "u", new RegExpOptions { UseCache = false });
            string twoThousandAs = new string('a', 2000);
            Assert.True(reGroups.IsMatch(twoThousandAs));
            Assert.False(reGroups.IsMatch(new string('a', 1999)));

            var reLit = new RegExp(longLiteral, "u", new RegExpOptions { UseCache = false });
            Assert.True(reLit.IsMatch(longLiteral));
            Assert.False(reLit.IsMatch(new string('x', 19999)));
        });
    }
}
