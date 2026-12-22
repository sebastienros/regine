using BenchmarkDotNet.Attributes;

namespace Regine.Benchmarks;

/// <summary>
/// Regression guard across all 4 execution engines (Tier-1 IL, Zero-IL / NativeAOT Bytecode+LazyDFA,
/// pure Interpreted, Linear Engine), ReDoS linear fallback, and <c>MatchTimeout</c> overhead.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Tiers")]
public class ExecutionTierBenchmarks
{
    private string _corpus = null!;
    private string _redosInput = null!;

    private RegExp _emailIl = null!;
    private RegExp _emailMicroJit = null!;
    private RegExp _emailNoIl = null!;
    private RegExp _emailInterpreted = null!;
    private RegExp _emailLinear = null!;
    private RegExp _emailWithTimeout = null!;

    private RegExp _jsonIl = null!;
    private RegExp _jsonMicroJit = null!;
    private RegExp _jsonNoIl = null!;

    private RegExp _dateIl = null!;
    private RegExp _dateMicroJit = null!;
    private RegExp _dateNoIl = null!;

    private RegExp _redosAuto = null!;

    [GlobalSetup]
    public void Setup()
    {
        _corpus = BenchmarkWorkloads.BuildCorpus(includeUnicode: false);
        _redosInput = new string('a', 26) + "c";

        const string emailPat = @"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}";
        const string jsonPat = "\"([^\"\\\\]|\\\\.)*\"";
        const string datePat = @"(\d{4})-(\d{2})-(\d{2})";

        _emailIl = WarmCount(new RegExp(emailPat, "g", new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, UseCache = false }), _corpus);
        _emailMicroJit = WarmCount(new RegExp(emailPat, "g", RegExpOptions.MicroJit with { UseCache = false }), _corpus);
        _emailNoIl = WarmCount(new RegExp(emailPat, "g", RegExpOptions.NoIl with { UseCache = false }), _corpus);
        _emailInterpreted = WarmCount(new RegExp(emailPat, "g", RegExpOptions.Interpreted with { UseCache = false }), _corpus);
        _emailLinear = WarmMatch(new RegExp(emailPat, "", RegExpOptions.Linear with { UseCache = false }), _corpus);
        _emailWithTimeout = WarmCount(new RegExp(emailPat, "g", new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, MatchTimeout = TimeSpan.FromSeconds(5), UseCache = false }), _corpus);

        _jsonIl = WarmCount(new RegExp(jsonPat, "g", new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, UseCache = false }), _corpus);
        _jsonMicroJit = WarmCount(new RegExp(jsonPat, "g", RegExpOptions.MicroJit with { UseCache = false }), _corpus);
        _jsonNoIl = WarmCount(new RegExp(jsonPat, "g", RegExpOptions.NoIl with { UseCache = false }), _corpus);

        _dateIl = WarmCount(new RegExp(datePat, "g", new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, UseCache = false }), _corpus);
        _dateMicroJit = WarmCount(new RegExp(datePat, "g", RegExpOptions.MicroJit with { UseCache = false }), _corpus);
        _dateNoIl = WarmCount(new RegExp(datePat, "g", RegExpOptions.NoIl with { UseCache = false }), _corpus);

        _redosAuto = WarmMatch(new RegExp(@"(a+)+b", "", new RegExpOptions { UseCache = false }), _redosInput);
    }

    private static RegExp WarmCount(RegExp re, string text)
    {
        for (int i = 0; i < 6; i++) _ = re.Count(text.AsSpan());
        return re;
    }

    private static RegExp WarmMatch(RegExp re, string text)
    {
        for (int i = 0; i < 6; i++) _ = re.IsMatch(text.AsSpan());
        return re;
    }

    [Benchmark, BenchmarkCategory("IL")]
    public int Email_Count_Tier1IL() => _emailIl.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("MicroJit")]
    public int Email_Count_MicroJit() => _emailMicroJit.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("NoIl")]
    public int Email_Count_NoIl() => _emailNoIl.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Interpreted")]
    public int Email_Count_Interpreted() => _emailInterpreted.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Timeout")]
    public int Email_Count_WithTimeout() => _emailWithTimeout.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Linear")]
    public bool Email_IsMatch_LinearDfa() => _emailLinear.IsMatch(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("IL")]
    public int JsonString_Count_Tier1IL() => _jsonIl.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("MicroJit")]
    public int JsonString_Count_MicroJit() => _jsonMicroJit.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("NoIl")]
    public int JsonString_Count_NoIl() => _jsonNoIl.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("IL")]
    public int IsoDate_Count_Tier1IL() => _dateIl.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("MicroJit")]
    public int IsoDate_Count_MicroJit() => _dateMicroJit.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("NoIl")]
    public int IsoDate_Count_NoIl() => _dateNoIl.Count(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("ReDoS")]
    public bool ReDoS_LinearFallback() => _redosAuto.IsMatch(_redosInput.AsSpan());
}
