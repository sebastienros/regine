using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Regine;

namespace Regine.Benchmarks;

public static class Program
{
    private static string ResolveNodePath()
    {
        string? envPath = Environment.GetEnvironmentVariable("REGINE_NODE_PATH");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
            return envPath;

        string exeName = OperatingSystem.IsWindows() ? "node.exe" : "node";
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVar))
        {
            foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
            if (Directory.Exists(localPrograms))
            {
                foreach (string found in Directory.EnumerateFiles(localPrograms, "node.exe", SearchOption.AllDirectories).OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase))
                    return found;
            }
        }

        return exeName;
    }

    private sealed class V8BenchOutput
    {
        public string? v8 { get; set; }
        public string? node { get; set; }
        public V8BenchItem[] results { get; set; } = [];
    }

    private sealed class V8BenchItem
    {
        public string Name { get; set; } = "";
        public double Ns { get; set; }
        public int Check { get; set; }
    }

    public static void Main(string[] args)
    {
        if (args.Contains("--bdn"))
        {
            BenchmarkRunner.Run<BdnMicroBenchmarks>();
            return;
        }

        string corpusAscii = BenchmarkWorkloads.BuildCorpus(includeUnicode: false);
        string corpusUnicode = BenchmarkWorkloads.BuildCorpus(includeUnicode: true);
        var workloads = BenchmarkWorkloads.GetWorkloads();

        Console.WriteLine($"===================================================================================================");
        Console.WriteLine($"  Regine Head-to-Head Benchmark  |  Runtime: .NET {Environment.Version} ({System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription})");
        Console.WriteLine($"  Corpus: {corpusAscii.Length:N0} chars (ASCII) / {corpusUnicode.Length:N0} chars (UTF-16 Unicode)");
        Console.WriteLine($"===================================================================================================\n");

        // 1. Cold Uncached First Run (parse + compile + first match, NO cache)
        RunSuite("A1. FIRST RUN — COLD UNCACHED (new RegExp + Exec, 45KB corpus)", "cold-uncached", corpusAscii, corpusUnicode, workloads);

        // 2. Cached Construction + First Match (V8 CompilationCacheRegExp vs RegExpCache)
        RunSuite("A2. FIRST RUN — CACHED REUSE (Compile/Cache hit + Exec, 45KB corpus)", "cold-cached", corpusAscii, corpusUnicode, workloads);

        // 3. Hot Repeated Search (reusing pre-compiled RegExp, 45KB corpus)
        RunSuite("B1. REPEATED RUN — HOT SEARCH (pre-compiled Exec/TryMatch, 45KB corpus)", "hot-search", corpusAscii, corpusUnicode, workloads);

        // 4. Hot Repeated Short-String Test (reusing pre-compiled RegExp, ~25 char string)
        RunSuite("B2. REPEATED RUN — HOT SHORT-STRING TEST (pre-compiled IsMatch/test)", "hot-test-short", corpusAscii, corpusUnicode, workloads);

        // 5. Hot Repeated Global Count / Match-All across entire 45KB corpus
        RunSuite("B3. REPEATED RUN — HOT GLOBAL MATCH-ALL COUNT (45KB corpus)", "hot-count-all", corpusAscii, corpusUnicode, workloads);
    }

    private static void RunSuite(string title, string mode, string corpusAscii, string corpusUnicode, Workload[] workloads)
    {
        var v8Out = RunV8Bench(mode, corpusAscii, corpusUnicode, workloads);
        var v8ByName = v8Out.results.ToDictionary(r => r.Name);

        Console.WriteLine($"### {title}  [vs V8 {v8Out.v8}]");
        Console.WriteLine($"| {"Workload",-17} | {"V8 14.6",12} | {"Regine",12} | {"Regine Span",13} | {".NET Compiled",13} | {"vs V8 (Exec)",12} | {"vs V8 (Span)",12} | {"Tier/Prefilter",-22} |");
        Console.WriteLine($"|-------------------|--------------|--------------|---------------|---------------|--------------|--------------|------------------------|");

        double geoSumExec = 0, geoSumSpan = 0;
        int geoCount = 0;

        foreach (var w in workloads)
        {
            if (!v8ByName.TryGetValue(w.Name, out var v8Res)) continue;
            if (v8Res.Ns < 0) continue;

            string text = w.Name == "UnicodeGreek" ? corpusUnicode : corpusAscii;
            string[] ring = MakeRing(text);
            string[] shortRing = MakeRing(w.ShortInput);

            double regineNs = 0;
            double regineSpanNs = 0;
            double dotnetCompiledNs = -1;
            int myCheck = -1;
            string tierInfo = "";

            if (mode == "cold-uncached")
            {
                string input = w.IsRedos ? w.ShortInput : text;
                // Warm up JIT for our engine classes once on a dummy pattern so we measure runtime cold regex compilation, not JITting our C# classes!
                _ = new RegExp("warmup_dummy_123").Exec("warmup_dummy_123");

                var uncachedOpts = new RegExpOptions { UseCache = false };
                var samplesExec = new List<double>(25);
                var samplesSpan = new List<double>(25);
                int runCount = w.IsRedos ? 3 : 25;
                for (int s = 0; s < runCount; s++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    var re = new RegExp(w.Pattern, w.Flags, uncachedOpts);
                    var m = re.Exec(input);
                    long t1 = Stopwatch.GetTimestamp();
                    samplesExec.Add(ToNs(t1 - t0));
                    myCheck = m is null ? -1 : m.Index;
                    tierInfo = $"{(re.IsTier1Compiled ? "T1" : "T0")}/{re.PrefilterKind}";

                    long t2 = Stopwatch.GetTimestamp();
                    var re2 = new RegExp(w.Pattern, w.Flags, uncachedOpts);
                    bool ok = re2.TryMatch(input.AsSpan(), out var ms);
                    long t3 = Stopwatch.GetTimestamp();
                    samplesSpan.Add(ToNs(t3 - t2));
                }
                samplesExec.Sort();
                samplesSpan.Sort();
                regineNs = samplesExec[samplesExec.Count / 2];
                regineSpanNs = samplesSpan[samplesSpan.Count / 2];

                if (TryBuildDotNetRegex(w, RegexOptions.Compiled, out var _) && !w.IsRedos)
                {
                    var samplesDn = new List<double>(11);
                    for (int s = 0; s < 11; s++)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        TryBuildDotNetRegex(w, RegexOptions.Compiled, out var dn);
                        _ = dn!.Match(input);
                        long t1 = Stopwatch.GetTimestamp();
                        samplesDn.Add(ToNs(t1 - t0));
                    }
                    samplesDn.Sort();
                    dotnetCompiledNs = samplesDn[samplesDn.Count / 2];
                }
            }
            else if (mode == "cold-cached")
            {
                RegExpCache.Clear();
                // Pre-warm cache just like V8's cache
                var seed = new RegExp(w.Pattern, w.Flags);
                for (int k = 0; k < 5; k++) seed.IsMatch(ring[0]);
                tierInfo = $"{(seed.IsTier1Compiled ? "T1" : "T0")}/{seed.PrefilterKind}";

                int idx = 0;
                regineNs = MeasureNs(() =>
                {
                    var re = new RegExp(w.Pattern, w.Flags);
                    var m = re.Exec(ring[idx++ & 7]);
                    myCheck = m is null ? -1 : m.Index;
                });

                idx = 0;
                regineSpanNs = MeasureNs(() =>
                {
                    var re = new RegExp(w.Pattern, w.Flags);
                    bool ok = re.TryMatch(ring[idx++ & 7].AsSpan(), out var ms);
                    myCheck = ok ? ms.Index : -1;
                });

                if (TryBuildDotNetRegex(w, RegexOptions.Compiled, out _))
                {
                    var opts = ToDotNetOptions(w.Flags) | RegexOptions.Compiled;
                    string dnPat = ToDotNetPattern(w);
                    idx = 0;
                    dotnetCompiledNs = MeasureNs(() =>
                    {
                        _ = Regex.Match(ring[idx++ & 7], dnPat, opts);
                    });
                }
            }
            else if (mode == "hot-search")
            {
                var re = new RegExp(w.Pattern, w.Flags);
                string target = w.IsRedos ? w.ShortInput : ring[0];
                // Warm up to trigger Tier-1 JIT (matching V8's tier-up!)
                for (int k = 0; k < 5; k++) _ = re.Exec(target);
                tierInfo = $"{(re.IsTier1Compiled ? "T1" : "T0")}/{re.PrefilterKind}";

                if (w.IsRedos)
                {
                    regineNs = MeasureNs(() =>
                    {
                        var m = re.Exec(w.ShortInput);
                        myCheck = m is null ? -1 : m.Index;
                    }, 80, 2);
                    regineSpanNs = MeasureNs(() =>
                    {
                        bool ok = re.TryMatch(w.ShortInput.AsSpan(), out var ms);
                        myCheck = ok ? ms.Index : -1;
                    }, 80, 2);
                }
                else
                {
                    int idx = 0;
                    regineNs = MeasureNs(() =>
                    {
                        var m = re.Exec(ring[idx++ & 7]);
                        myCheck = m is null ? -1 : m.Index;
                    });
                    idx = 0;
                    regineSpanNs = MeasureNs(() =>
                    {
                        bool ok = re.TryMatch(ring[idx++ & 7].AsSpan(), out var ms);
                        myCheck = ok ? ms.Index : -1;
                    });
                    if (TryBuildDotNetRegex(w, RegexOptions.Compiled, out var dn))
                    {
                        idx = 0;
                        dotnetCompiledNs = MeasureNs(() =>
                        {
                            _ = dn!.Match(ring[idx++ & 7]);
                        });
                    }
                }
            }
            else if (mode == "hot-test-short")
            {
                var re = new RegExp(w.Pattern, w.Flags);
                for (int k = 0; k < 10; k++) _ = re.Test(shortRing[0]);
                tierInfo = $"{(re.IsTier1Compiled ? "T1" : "T0")}/{re.PrefilterKind}";

                int idx = 0;
                regineNs = MeasureNs(() =>
                {
                    myCheck = re.Test(shortRing[idx++ & 7]) ? 1 : 0;
                });
                idx = 0;
                regineSpanNs = MeasureNs(() =>
                {
                    myCheck = re.IsMatch(shortRing[idx++ & 7].AsSpan()) ? 1 : 0;
                });
                if (TryBuildDotNetRegex(w, RegexOptions.Compiled, out var dn))
                {
                    idx = 0;
                    dotnetCompiledNs = MeasureNs(() =>
                    {
                        _ = dn!.IsMatch(shortRing[idx++ & 7]);
                    });
                }
            }
            else if (mode == "hot-count-all")
            {
                string gFlags = w.Flags.Contains('g') ? w.Flags : w.Flags + "g";
                var re = new RegExp(w.Pattern, gFlags);
                for (int k = 0; k < 5; k++) _ = re.Count(ring[0]);
                tierInfo = $"{(re.IsTier1Compiled ? "T1" : "T0")}/{re.PrefilterKind}";

                int idx = 0;
                regineNs = MeasureNs(() =>
                {
                    string s = ring[idx++ & 7];
                    re.LastIndex = 0;
                    int c = 0;
                    while (re.Exec(s) is not null) c++;
                    myCheck = c;
                });

                idx = 0;
                regineSpanNs = MeasureNs(() =>
                {
                    myCheck = re.Count(ring[idx++ & 7].AsSpan());
                });

                if (TryBuildDotNetRegex(w, RegexOptions.Compiled, out var dn))
                {
                    idx = 0;
                    dotnetCompiledNs = MeasureNs(() =>
                    {
                        _ = dn!.Count(ring[idx++ & 7].AsSpan());
                    });
                }
            }

            if (myCheck != v8Res.Check)
            {
                Console.WriteLine($"  [WARNING] Mismatch on {w.Name} ({mode}): V8={v8Res.Check}, Regine={myCheck}");
            }

            double ratioExec = v8Res.Ns / Math.Max(regineNs, 0.1);
            double ratioSpan = v8Res.Ns / Math.Max(regineSpanNs, 0.1);
            if (!w.IsRedos)
            {
                geoSumExec += Math.Log(ratioExec);
                geoSumSpan += Math.Log(ratioSpan);
                geoCount++;
            }

            string dnStr = dotnetCompiledNs >= 0 ? FormatNs(dotnetCompiledNs) : "N/A";
            Console.WriteLine($"| {w.Name,-17} | {FormatNs(v8Res.Ns),12} | {FormatNs(regineNs),12} | {FormatNs(regineSpanNs),13} | {dnStr,13} | {FormatRatio(ratioExec),12} | {FormatRatio(ratioSpan),12} | {tierInfo,-22} |");
        }

        if (geoCount > 0)
        {
            double gExec = Math.Exp(geoSumExec / geoCount);
            double gSpan = Math.Exp(geoSumSpan / geoCount);
            Console.WriteLine($"| {"GEOMEAN (non-ReDoS)",-17} | {"1.00x",12} | {FormatRatio(gExec),12} | {FormatRatio(gSpan),13} | {"",13} | {FormatRatio(gExec),12} | {FormatRatio(gSpan),12} | {"",22} |");
        }
        Console.WriteLine();
    }

    private static string[] MakeRing(string s)
    {
        var arr = new string[8];
        for (int i = 0; i < 8; i++) arr[i] = new string(s.AsSpan());
        return arr;
    }

    private static double ToNs(long ticks) => ticks * (1_000_000_000.0 / Stopwatch.Frequency);

    private static double MeasureNs(Action action, int minTimeMs = 150, int warmup = 10)
    {
        for (int i = 0; i < warmup; i++) action();

        int iters = 1;
        while (true)
        {
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < iters; i++) action();
            double dtNs = ToNs(Stopwatch.GetTimestamp() - t0);
            if (dtNs >= 15_000_000)
            {
                iters = (int)Math.Clamp(Math.Round(iters * minTimeMs * 1_000_000.0 / Math.Max(dtNs, 1)), 1, 5_000_000);
                break;
            }
            if (iters >= 1_000_000) break;
            iters *= 4;
        }

        double[] samples = new double[5];
        for (int b = 0; b < 5; b++)
        {
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < iters; i++) action();
            samples[b] = ToNs(Stopwatch.GetTimestamp() - t0) / iters;
        }
        Array.Sort(samples);
        return samples[2];
    }

    private static string FormatNs(double ns)
    {
        if (ns >= 1_000_000) return $"{ns / 1_000_000.0:F2} ms";
        if (ns >= 1_000) return $"{ns / 1_000.0:F2} us";
        return $"{ns:F1} ns";
    }

    private static string FormatRatio(double ratio) => ratio >= 1.0 ? $"{ratio:F2}x WIN" : $"{ratio:F2}x";

    private static RegexOptions ToDotNetOptions(string flags)
    {
        RegexOptions o = RegexOptions.CultureInvariant;
        if (flags.Contains('i')) o |= RegexOptions.IgnoreCase;
        if (flags.Contains('m')) o |= RegexOptions.Multiline;
        if (flags.Contains('s')) o |= RegexOptions.Singleline;
        return o;
    }

    private static string ToDotNetPattern(Workload w) => w.Name == "UnicodeGreek" ? "\\p{IsGreek}+" : w.Pattern;

    private static bool TryBuildDotNetRegex(Workload w, RegexOptions extra, out Regex? regex)
    {
        regex = null;
        if (w.Flags.Contains('v')) return false; // .NET Regex doesn't support JS v-flag!
        try
        {
            regex = new Regex(ToDotNetPattern(w), ToDotNetOptions(w.Flags) | extra);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static V8BenchOutput RunV8Bench(string mode, string corpusAscii, string corpusUnicode, Workload[] workloads)
    {
        string scriptPath = Path.Combine(AppContext.BaseDirectory, "v8_bench.mjs");
        if (!File.Exists(scriptPath))
        {
            scriptPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "v8_bench.mjs"));
        }

        var utf8NoBom = new UTF8Encoding(false);
        var psi = new ProcessStartInfo(ResolveNodePath())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = utf8NoBom,
            StandardOutputEncoding = utf8NoBom,
            StandardErrorEncoding = utf8NoBom,
        };
        if (mode == "cold-uncached")
        {
            psi.ArgumentList.Add("--expose-gc");
            psi.ArgumentList.Add("--no-compilation-cache");
        }
        psi.ArgumentList.Add("--no-regexp-results-cache");
        psi.ArgumentList.Add(scriptPath);

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        var payload = new { corpus = corpusAscii, corpusUnicode, workloads, mode };
        proc.StandardInput.Write(JsonSerializer.Serialize(payload));
        proc.StandardInput.Close();

        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Node V8 benchmark failed ({proc.ExitCode}): {stderr}");

        return JsonSerializer.Deserialize<V8BenchOutput>(stdout)!;
    }
}

[MemoryDiagnoser]
public class BdnMicroBenchmarks
{
    private string _corpus = null!;
    private RegExp _reEmail = null!;
    private RegExp _reDate = null!;
    private RegExp _reUrl = null!;
    private RegExp _reIp = null!;
    private RegExp _reLitIc = null!;
    private Regex _dnEmail = null!;
    private Regex _dnDate = null!;

    [GlobalSetup]
    public void Setup()
    {
        _corpus = BenchmarkWorkloads.BuildCorpus(false);
        _reEmail = new RegExp("[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\\.[a-zA-Z]{2,}");
        _reDate = new RegExp("(\\d{4})-(\\d{2})-(\\d{2})");
        _reUrl = new RegExp("https?://[^\\s/$.?#].[^\\s]*");
        _reIp = new RegExp("\\b(?:(?:25[0-5]|2[0-4]\\d|[01]?\\d\\d?)\\.){3}(?:25[0-5]|2[0-4]\\d|[01]?\\d\\d?)\\b");
        _reLitIc = new RegExp("sherlock holmes", "i");
        // Trigger tier-up
        for (int i = 0; i < 5; i++)
        {
            _reEmail.Count(_corpus);
            _reDate.Count(_corpus);
            _reUrl.Count(_corpus);
            _reIp.Count(_corpus);
            _reLitIc.IsMatch(_corpus);
        }
        _dnEmail = new Regex("[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\\.[a-zA-Z]{2,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        _dnDate = new Regex("(\\d{4})-(\\d{2})-(\\d{2})", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }

    [Benchmark] public int Regine_Count_Email() => _reEmail.Count(_corpus);
    [Benchmark] public int DotNet_Count_Email() => _dnEmail.Count(_corpus);
    [Benchmark] public int Regine_Count_IsoDate() => _reDate.Count(_corpus);
    [Benchmark] public int DotNet_Count_IsoDate() => _dnDate.Count(_corpus);
    [Benchmark] public int Regine_Count_Url() => _reUrl.Count(_corpus);
    [Benchmark] public int Regine_Count_IPv4() => _reIp.Count(_corpus);
    [Benchmark] public bool Regine_Search_LiteralIC() => _reLitIc.IsMatch(_corpus);
}
