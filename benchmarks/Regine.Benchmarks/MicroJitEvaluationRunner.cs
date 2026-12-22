using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
#if !NETFRAMEWORK
using MicroJit.Runtime;
#endif

namespace Regine.Benchmarks;

/// <summary>
/// Comprehensive performance &amp; memory evaluation comparing Regine's MicroJit compiled mode
/// against Interpreted, NoIl (AOT Tier-0 + Lazy DFA), Compiled (DynamicMethod IL), Linear, and .NET RegexOptions.Compiled.
/// Run with: <c>dotnet run -c Release --project benchmarks/Regine.Benchmarks -- --microjit</c>
/// </summary>
public static class MicroJitEvaluationRunner
{
    private readonly struct EvalCase
    {
        public readonly string Name;
        public readonly string Pattern;
        public readonly string Flags;
        public readonly string ShortInput;

        public EvalCase(string name, string pattern, string flags, string shortInput)
        {
            Name = name;
            Pattern = pattern;
            Flags = flags;
            ShortInput = shortInput;
        }
    }

    private static readonly EvalCase[] Cases =
    [
        new("IsoDate", @"(\d{4})-(\d{2})-(\d{2})", "", "Date: 2026-12-13"),
        new("Email", @"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "", "alice.smith@example.com"),
        new("Url", @"https?://[^\s/$.?#].[^\s]*", "", "https://api.example.com/v2/orders"),
        new("IPv4", @"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", "", "192.168.10.42"),
        new("JsonString", "\"([^\"\\\\]|\\\\.)*\"", "", "\"ORD-994821-XYZ\""),
        new("HtmlTagBackref", @"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>", "s", "<span>Hello World</span>"),
        new("LookbehindPrice", @"(?<=\$)\d+(?:\.\d{2})?", "", "Charged $149.95 today"),
        new("AsciiIC", @"info\s+\[([a-z-]+)\]", "i", "2026-12-13 INFO  [auth-svc]"),
        new("MultilineStart", @"^2026-\d{2}-\d{2}", "m", "foo\n2026-12-13 bar"),
    ];

    public static void Run()
    {
        string corpus = BenchmarkWorkloads.BuildCorpus(includeUnicode: false);
        Console.WriteLine($"Regine MicroJit Evaluation | .NET {Environment.Version} | {RuntimeInformation.OSArchitecture} | Corpus = {corpus.Length:N0} chars");
        Console.WriteLine($"IsDynamicCodeSupported={RegExp.IsDynamicCodeSupported} | IsMicroJitSupported={RegExp.IsMicroJitSupported}");
        Console.WriteLine();

        RunHotGlobalCountBenchmarks(corpus);
        Console.WriteLine();
        RunHotSearchBenchmarks(corpus);
        Console.WriteLine();
        RunShortStringBenchmarks();
        Console.WriteLine();
        RunColdCompileBenchmarks(corpus);
        Console.WriteLine();
        RunMemoryVerification(corpus);
    }

    private static double MeasureMedianUs(Action action, int warmupIters, int batchIters, int rounds = 7)
    {
        for (int i = 0; i < warmupIters; i++) action();
        var samples = new double[rounds];
        for (int r = 0; r < rounds; r++)
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < batchIters; i++) action();
            sw.Stop();
            samples[r] = (sw.Elapsed.TotalMilliseconds * 1000.0) / batchIters;
        }
        Array.Sort(samples);
        return samples[rounds / 2];
    }

    private static double MeasureMedianNs(Action action, int warmupIters, int batchIters, int rounds = 7)
        => MeasureMedianUs(action, warmupIters, batchIters, rounds) * 1000.0;

    private static void RunHotGlobalCountBenchmarks(string corpus)
    {
        Console.WriteLine("=== 1. Hot Global Count (45 KB Corpus, median us/call) ===");
        Console.WriteLine($"{"Workload",-16} | {"Matches",7} | {"Interp",9} | {"NoIl(AOT)",9} | {"MicroJit",9} | {"Tier1 IL",9} | {".NET Comp",9} | {"MJ/Interp",9} | {"MJ/IL",7}");
        Console.WriteLine(new string('-', 104));

        int sink = 0;
        foreach (var c in Cases)
        {
            string gFlags = c.Flags + "g";
            var reInterp = new RegExp(c.Pattern, gFlags, RegExpOptions.Interpreted with { UseCache = false });
            var reNoIl = new RegExp(c.Pattern, gFlags, RegExpOptions.NoIl with { UseCache = false });
            var reMj = new RegExp(c.Pattern, gFlags, RegExpOptions.MicroJit with { UseCache = false });
            var reIl = new RegExp(c.Pattern, gFlags, RegExpOptions.Compiled with { UseCache = false });
            var netOpts = RegexOptions.Compiled | (c.Flags.IndexOf('i') >= 0 ? RegexOptions.IgnoreCase : 0)
                | (c.Flags.IndexOf('s') >= 0 ? RegexOptions.Singleline : 0)
                | (c.Flags.IndexOf('m') >= 0 ? RegexOptions.Multiline : 0);
            var netRx = new Regex(c.Pattern, netOpts);

            int cnt = reMj.Count(corpus.AsSpan());
            if (cnt != reInterp.Count(corpus.AsSpan()) || cnt != reIl.Count(corpus.AsSpan()))
                throw new InvalidOperationException($"Count mismatch on {c.Name}");

            // Warm NoIl past TierUpThreshold
            for (int i = 0; i < 5; i++) _ = reNoIl.Count(corpus.AsSpan());

            int batch = c.Name is "IPv4" or "HtmlTagBackref" ? 40 : 120;
            double usInterp = MeasureMedianUs(() => sink ^= reInterp.Count(corpus.AsSpan()), 10, batch);
            double usNoIl = MeasureMedianUs(() => sink ^= reNoIl.Count(corpus.AsSpan()), 10, batch);
            double usMj = MeasureMedianUs(() => sink ^= reMj.Count(corpus.AsSpan()), 10, batch);
            double usIl = MeasureMedianUs(() => sink ^= reIl.Count(corpus.AsSpan()), 10, batch);
#if NETFRAMEWORK
            double usNet = MeasureMedianUs(() => sink ^= netRx.Matches(corpus).Count, 10, batch);
#else
            double usNet = MeasureMedianUs(() => sink ^= netRx.Count(corpus.AsSpan()), 10, batch);
#endif

            Console.WriteLine($"{c.Name,-16} | {cnt,7} | {usInterp,7:F1}us | {usNoIl,7:F1}us | {usMj,7:F1}us | {usIl,7:F1}us | {usNet,7:F1}us | {usInterp / usMj,8:F2}x | {usIl / usMj,6:F2}x");
        }
        GC.KeepAlive(sink);
    }

    private static void RunHotSearchBenchmarks(string corpus)
    {
        Console.WriteLine("=== 2. Hot Single-Match Search on 45 KB Corpus (TryMatch & IsMatch on tail-like / first match, median us/call) ===");
        Console.WriteLine($"{"Workload",-16} | {"Op",-8} | {"Interp",9} | {"NoIl(AOT)",9} | {"MicroJit",9} | {"Tier1 IL",9} | {"Linear",9} | {"MJ/Interp",9} | {"MJ/IL",7}");
        Console.WriteLine(new string('-', 104));

        // Build a no-match 45 KB haystack so single-match scans the ENTIRE 45 KB corpus!
        string noMatchCorpus = new string('x', 45_000);
        int sink = 0;

        foreach (var c in Cases)
        {
            var reInterp = new RegExp(c.Pattern, c.Flags, RegExpOptions.Interpreted with { UseCache = false });
            var reNoIl = new RegExp(c.Pattern, c.Flags, RegExpOptions.NoIl with { UseCache = false });
            var reMj = new RegExp(c.Pattern, c.Flags, RegExpOptions.MicroJit with { UseCache = false });
            var reIl = new RegExp(c.Pattern, c.Flags, RegExpOptions.Compiled with { UseCache = false });
            var reLin = new RegExp(c.Pattern, c.Flags, RegExpOptions.Linear with { UseCache = false });

            for (int i = 0; i < 6; i++)
            {
                _ = reNoIl.IsMatch(noMatchCorpus.AsSpan());
                _ = reLin.IsMatch(noMatchCorpus.AsSpan());
            }

            // Full-corpus scan (no match -> tests prefilter + candidate verification across all 45 KB)
            double usInterp = MeasureMedianUs(() => sink ^= reInterp.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);
            double usNoIl = MeasureMedianUs(() => sink ^= reNoIl.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);
            double usMj = MeasureMedianUs(() => sink ^= reMj.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);
            double usIl = MeasureMedianUs(() => sink ^= reIl.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);
            double usLin = MeasureMedianUs(() => sink ^= reLin.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);

            Console.WriteLine($"{c.Name,-16} | {"NoMatch",-8} | {usInterp,7:F2}us | {usNoIl,7:F2}us | {usMj,7:F2}us | {usIl,7:F2}us | {usLin,7:F2}us | {usInterp / usMj,8:F2}x | {usIl / usMj,6:F2}x");
        }

        // Also test Replace & EnumerateMatches on IsoDate / Email (exercises per-match Execute loop with captures!)
        Console.WriteLine();
        Console.WriteLine("=== 2b. Per-Match Execute Loops on 45 KB Corpus (EnumerateMatches / Replace, median us/call) ===");
        Console.WriteLine($"{"Operation",-24} | {"Interp",9} | {"NoIl(AOT)",9} | {"MicroJit",9} | {"Tier1 IL",9} | {"MJ/Interp",9} | {"MJ/IL",7}");
        Console.WriteLine(new string('-', 90));

        void BenchLoop(string label, string pat, string flags, Func<RegExp, int> op, int batch = 80)
        {
            var reInterp = new RegExp(pat, flags, RegExpOptions.Interpreted with { UseCache = false });
            var reNoIl = new RegExp(pat, flags, RegExpOptions.NoIl with { UseCache = false });
            var reMj = new RegExp(pat, flags, RegExpOptions.MicroJit with { UseCache = false });
            var reIl = new RegExp(pat, flags, RegExpOptions.Compiled with { UseCache = false });
            for (int i = 0; i < 6; i++) _ = op(reNoIl);

            double usInterp = MeasureMedianUs(() => sink ^= op(reInterp), 8, batch);
            double usNoIl = MeasureMedianUs(() => sink ^= op(reNoIl), 8, batch);
            double usMj = MeasureMedianUs(() => sink ^= op(reMj), 8, batch);
            double usIl = MeasureMedianUs(() => sink ^= op(reIl), 8, batch);
            Console.WriteLine($"{label,-24} | {usInterp,7:F1}us | {usNoIl,7:F1}us | {usMj,7:F1}us | {usIl,7:F1}us | {usInterp / usMj,8:F2}x | {usIl / usMj,6:F2}x");
        }

        BenchLoop("Enumerate_IsoDate", @"(\d{4})-(\d{2})-(\d{2})", "g", re =>
        {
            int t = 0;
            foreach (var m in re.EnumerateMatches(corpus.AsSpan())) t += m.Length;
            return t;
        });
        BenchLoop("Enumerate_Email", @"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "g", re =>
        {
            int t = 0;
            foreach (var m in re.EnumerateMatches(corpus.AsSpan())) t += m.Length;
            return t;
        });
        BenchLoop("Replace_IsoDate", @"(\d{4})-(\d{2})-(\d{2})", "g", re => re.Replace(corpus, "$3/$2/$1").Length, 40);
        GC.KeepAlive(sink);
    }

    private static void RunShortStringBenchmarks()
    {
        Console.WriteLine("=== 3. Short-String Validation & Capturing (~15-40 chars, median ns/call) ===");
        Console.WriteLine($"{"Workload",-20} | {"Op",-8} | {"Interp",9} | {"NoIl(AOT)",9} | {"MicroJit",9} | {"Tier1 IL",9} | {"MJ/Interp",9} | {"MJ/IL",7}");
        Console.WriteLine(new string('-', 98));

        int sink = 0;
        foreach (var c in Cases)
        {
            var reInterp = new RegExp(c.Pattern, c.Flags, RegExpOptions.Interpreted with { UseCache = false });
            var reNoIl = new RegExp(c.Pattern, c.Flags, RegExpOptions.NoIl with { UseCache = false });
            var reMj = new RegExp(c.Pattern, c.Flags, RegExpOptions.MicroJit with { UseCache = false });
            var reIl = new RegExp(c.Pattern, c.Flags, RegExpOptions.Compiled with { UseCache = false });

            for (int i = 0; i < 8; i++) _ = reNoIl.IsMatch(c.ShortInput.AsSpan());

            double nsInterp = MeasureMedianNs(() => sink ^= reInterp.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0, 500, 20_000);
            double nsNoIl = MeasureMedianNs(() => sink ^= reNoIl.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0, 500, 20_000);
            double nsMj = MeasureMedianNs(() => sink ^= reMj.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0, 500, 20_000);
            double nsIl = MeasureMedianNs(() => sink ^= reIl.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0, 500, 20_000);

            Console.WriteLine($"{c.Name,-20} | {"IsMatch",-8} | {nsInterp,7:F1}ns | {nsNoIl,7:F1}ns | {nsMj,7:F1}ns | {nsIl,7:F1}ns | {nsInterp / nsMj,8:F2}x | {nsIl / nsMj,6:F2}x");
        }

        // Sticky tokenizer benchmark
        const string tokens = "alpha beta gamma delta epsilon zeta";
        var sInterp = new RegExp(@"\w+\s?", "y", RegExpOptions.Interpreted with { UseCache = false });
        var sNoIl = new RegExp(@"\w+\s?", "y", RegExpOptions.NoIl with { UseCache = false });
        var sMj = new RegExp(@"\w+\s?", "y", RegExpOptions.MicroJit with { UseCache = false });
        var sIl = new RegExp(@"\w+\s?", "y", RegExpOptions.Compiled with { UseCache = false });
        for (int i = 0; i < 8; i++) _ = sNoIl.TryMatch(tokens.AsSpan(), out _);

        int Tokenize(RegExp re)
        {
            ReadOnlySpan<char> sp = tokens.AsSpan();
            int pos = 0, n = 0;
            while (pos < sp.Length && re.TryMatch(sp, out var m, pos)) { pos = m.Index + m.Length; n++; }
            return n;
        }

        double tInterp = MeasureMedianNs(() => sink ^= Tokenize(sInterp), 200, 5_000);
        double tNoIl = MeasureMedianNs(() => sink ^= Tokenize(sNoIl), 200, 5_000);
        double tMj = MeasureMedianNs(() => sink ^= Tokenize(sMj), 200, 5_000);
        double tIl = MeasureMedianNs(() => sink ^= Tokenize(sIl), 200, 5_000);
        Console.WriteLine($"{"StickyTokenize(6)",-20} | {"TryMatch",-8} | {tInterp,7:F1}ns | {tNoIl,7:F1}ns | {tMj,7:F1}ns | {tIl,7:F1}ns | {tInterp / tMj,8:F2}x | {tIl / tMj,6:F2}x");
        GC.KeepAlive(sink);
    }

    private static void RunColdCompileBenchmarks(string corpus)
    {
        Console.WriteLine("=== 4. Cold Compile + First Match Latency (UseCache = false, median us/pattern) ===");
        Console.WriteLine($"{"Workload",-16} | {"Interp",10} | {"MicroJit",10} | {"Tier1 IL",10} | {"IL/MJ Speedup",13} | {"MJ Overhead vs Interp",21}");
        Console.WriteLine(new string('-', 95));

        int sink = 0;
        foreach (var c in Cases)
        {
            double usInterp = MeasureMedianUs(() =>
            {
                var r = new RegExp(c.Pattern, c.Flags, RegExpOptions.Interpreted with { UseCache = false });
                sink ^= r.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0;
            }, 10, 40);

            double usMj = MeasureMedianUs(() =>
            {
                var r = new RegExp(c.Pattern, c.Flags, RegExpOptions.MicroJit with { UseCache = false });
                sink ^= r.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0;
            }, 10, 40);

            double usIl = MeasureMedianUs(() =>
            {
                var r = new RegExp(c.Pattern, c.Flags, RegExpOptions.Compiled with { UseCache = false });
                sink ^= r.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0;
            }, 5, 20);

            Console.WriteLine($"{c.Name,-16} | {usInterp,8:F1}us | {usMj,8:F1}us | {usIl,8:F1}us | {usIl / usMj,12:F1}x | {usMj - usInterp,+19:F1}us");
        }
        GC.KeepAlive(sink);
    }

    private static string[] BuildDistinctPatterns(int n)
    {
        var patterns = new string[n];
        for (int i = 0; i < n; i++)
        {
            patterns[i] = (i % 5) switch
            {
                0 => $@"p{i}_(\d{{4}})-(\d{{2}})-(\d{{2}})",
                1 => $@"p{i}_[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{{2,}}",
                2 => $@"p{i}_https?://[^\s/$.?#].[^\s]*",
                3 => $@"p{i}_""([^""\\]|\\.)*""",
                _ => $@"(?<=p{i}_\$)\d+(?:\.\d{{2}})?",
            };
        }
        return patterns;
    }

    private static readonly char[] s_spaceSep = [' '];
    private static readonly char[] s_newlineSep = ['\n'];

    private static long ReadProcessVmRssBytes()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && File.Exists("/proc/self/status"))
        {
            foreach (string line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                {
                    string[] parts = line.Split(s_spaceSep, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                        return kb * 1024L;
                }
            }
        }
        return Process.GetCurrentProcess().WorkingSet64;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (bool Compiled, long CodeBytes, long DataBytes) MeasureSinglePatternMicroJit(EvalCase c)
    {
#if !NETFRAMEWORK
        var before = JitCompiler.GetMemoryStats();
        var re = new RegExp(c.Pattern, c.Flags, RegExpOptions.MicroJit with { UseCache = false });
        _ = re.IsMatch(c.ShortInput.AsSpan());
        var after = JitCompiler.GetMemoryStats();
        bool compiled = re.IsMicroJitCompiled;
        GC.KeepAlive(re);
        return (compiled, after.LiveMachineCodeBytes - before.LiveMachineCodeBytes, after.UnmanagedDataBytes - before.UnmanagedDataBytes);
#else
        return (false, 0, 0);
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void AllocateAndMeasureInChild(
        string[] patterns,
        RegExpOptions opts,
        int warmCalls,
        out long managedDelta,
        out long rssDelta,
        out long codeBytes,
        out long dataBytes,
        out long mappedExecBytes,
        out int liveModules,
        out int activeSlabs)
    {
        RegExpCache.Clear();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long m0 = GC.GetTotalMemory(forceFullCollection: true);
        long rss0 = ReadProcessVmRssBytes();
#if !NETFRAMEWORK
        var j0 = JitCompiler.GetMemoryStats();
#endif

        var arr = new RegExp[patterns.Length];
        for (int i = 0; i < patterns.Length; i++)
        {
            arr[i] = new RegExp(patterns[i], "", opts);
            for (int w = 0; w < warmCalls; w++)
                _ = arr[i].IsMatch($"p{i}_2026-12-13 p{i}_a@b.co p{i}_https://a.b p{i}_\"hi\" p{i}_$12.34".AsSpan());
        }

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long m1 = GC.GetTotalMemory(forceFullCollection: true);
        long rss1 = ReadProcessVmRssBytes();
#if !NETFRAMEWORK
        var j1 = JitCompiler.GetMemoryStats();
        codeBytes = j1.LiveMachineCodeBytes - j0.LiveMachineCodeBytes;
        dataBytes = j1.UnmanagedDataBytes - j0.UnmanagedDataBytes;
        mappedExecBytes = j1.MappedExecutableBytes - j0.MappedExecutableBytes;
        liveModules = j1.LiveModules - j0.LiveModules;
        activeSlabs = j1.ActiveSlabs - j0.ActiveSlabs;
#else
        codeBytes = dataBytes = mappedExecBytes = 0;
        liveModules = activeSlabs = 0;
#endif
        managedDelta = Math.Max(0, m1 - m0);
        rssDelta = Math.Max(0, rss1 - rss0);
        GC.KeepAlive(arr);
    }

    public static void RunMemoryChild(string modeName, int count)
    {
        RegExpOptions opts = modeName switch
        {
            "Interpreted" => RegExpOptions.Interpreted with { UseCache = false },
            "NoIl" => RegExpOptions.NoIl with { UseCache = false },
            "MicroJit" => RegExpOptions.MicroJit with { UseCache = false },
            "Tier1IL" => RegExpOptions.Compiled with { UseCache = false },
            _ => throw new ArgumentException($"Unknown mode: {modeName}"),
        };
        int warmCalls = modeName == "NoIl" ? 4 : 1;

        // Prime static engine state (Unicode tables, MicroJit scan stubs, IL emitter metadata) once on 5 throwaway patterns
        var primePats = BuildDistinctPatterns(5);
        AllocateAndMeasureInChild(primePats, opts, warmCalls, out _, out _, out _, out _, out _, out _, out _);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();

        var pats = BuildDistinctPatterns(count);
        AllocateAndMeasureInChild(pats, opts, warmCalls,
            out long managedDelta, out long rssDelta, out long codeBytes, out long dataBytes,
            out long mappedExecBytes, out int liveModules, out int activeSlabs);

        // Verify GC reclamation after array goes out of scope
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
#if !NETFRAMEWORK
        var postGc = JitCompiler.GetMemoryStats();
        Console.WriteLine($"RESULT|{managedDelta}|{rssDelta}|{codeBytes}|{dataBytes}|{mappedExecBytes}|{liveModules}|{activeSlabs}|{postGc.LiveModules}|{postGc.LiveMachineCodeBytes}|{postGc.UnmanagedDataBytes}|{postGc.ActiveSlabs}|{postGc.MappedExecutableBytes}");
#else
        Console.WriteLine($"RESULT|{managedDelta}|{rssDelta}|0|0|0|0|0|0|0|0|0|0");
#endif
    }

    private static void RunMemoryVerification(string corpus)
    {
        Console.WriteLine("=== 5. Memory Usage Verification: Interpreted vs NoIl(LazyDFA) vs MicroJit vs Tier-1 IL ===");
        RegExpCache.Clear();

#if !NETFRAMEWORK
        // 5a. Per-pattern MicroJit native footprint breakdown
        Console.WriteLine();
        Console.WriteLine("--- 5a. Per-Pattern MicroJit Native Code & Constant Data Footprint ---");
        Console.WriteLine($"{"Workload",-16} | {"Compiled?",9} | {"Code Bytes",10} | {"Const Data B",12} | {"Total Native B",14}");
        Console.WriteLine(new string('-', 72));
        foreach (var c in Cases)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var (compiled, codeB, dataB) = MeasureSinglePatternMicroJit(c);
            Console.WriteLine($"{c.Name,-16} | {compiled,9} | {codeB,10:N0} | {dataB,12:N0} | {codeB + dataB,14:N0}");
        }

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var after5a = JitCompiler.GetMemoryStats();
        Console.WriteLine($"After 5a GC: LiveModules={after5a.LiveModules}, LiveCode={after5a.LiveMachineCodeBytes} B, UnmanagedData={after5a.UnmanagedDataBytes} B, ActiveSlabs={after5a.ActiveSlabs} (1 shared arena active slab)");

        // 5b. Isolated child-process memory verification (zero cross-mode heap contamination!)
        Console.WriteLine();
        Console.WriteLine("--- 5b. Isolated-Process Steady-State Memory for N = 200 Distinct Expressions (UseCache = false, warmed) ---");
        Console.WriteLine($"{"Mode",-16} | {"Managed/expr",13} | {"MJ Code/expr",13} | {"MJ Data/expr",13} | {"MJ Mapped",11} | {"VmRSS Delta",12} | {"VmRSS/expr",11} | {"Post-GC Live",12}");
        Console.WriteLine(new string('-', 122));

        const int N = 200;
        string dllPath = typeof(MicroJitEvaluationRunner).Assembly.Location;
        foreach (string mode in new[] { "Interpreted", "NoIl", "MicroJit", "Tier1IL" })
        {
            var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\" --microjit-mem {mode} {N}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd();
            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Child memory probe failed ({mode}): {err}");

            string? resLine = output.Split(s_newlineSep, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.StartsWith("RESULT|", StringComparison.Ordinal));
            if (resLine is null)
                throw new InvalidOperationException($"Missing RESULT line for {mode}: {output}");

            string[] p = resLine.Trim().Split('|');
            long managed = long.Parse(p[1]);
            long rss = long.Parse(p[2]);
            long codeB = long.Parse(p[3]);
            long dataB = long.Parse(p[4]);
            long mappedB = long.Parse(p[5]);
            int postLiveMods = int.Parse(p[8]);
            int postSlabs = int.Parse(p[11]);

            Console.WriteLine($"{mode,-16} | {(double)managed / N,11:N0} B | {(double)codeB / N,11:N0} B | {(double)dataB / N,11:N0} B | {mappedB / 1024.0,8:F1} KB | {rss / 1024.0,9:F1} KB | {(double)rss / N,9:N0} B | {postLiveMods} mod/{postSlabs} slb");
        }
#endif
    }
}
