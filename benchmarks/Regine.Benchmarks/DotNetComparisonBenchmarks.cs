using System.Text.RegularExpressions;
using BenchmarkDotNet.Attributes;

namespace Regine.Benchmarks;

/// <summary>
/// Side-by-side comparison of Regine against <see cref="Regex"/> (<see cref="RegexOptions.Compiled"/>)
/// on representative corpus workloads.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Comparison")]
public class DotNetComparisonBenchmarks
{
    private string _corpus = null!;

    private RegExp _regineEmail = null!;
    private RegExp _regineDate = null!;
    private RegExp _regineUrl = null!;
    private RegExp _regineIp = null!;
    private RegExp _regineMultiLit = null!;
    private RegExp _regineJson = null!;
    private RegExp _regineHtml = null!;
    private RegExp _regineLookbehind = null!;

    private Regex _dnEmail = null!;
    private Regex _dnDate = null!;
    private Regex _dnUrl = null!;
    private Regex _dnIp = null!;
    private Regex _dnMultiLit = null!;
    private Regex _dnJson = null!;
    private Regex _dnHtml = null!;
    private Regex _dnLookbehind = null!;

    [GlobalSetup]
    public void Setup()
    {
        _corpus = BenchmarkWorkloads.BuildCorpus(includeUnicode: false);

        const string email = @"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}";
        const string date = @"(\d{4})-(\d{2})-(\d{2})";
        const string url = @"https?://[^\s/$.?#].[^\s]*";
        const string ip = @"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b";
        const string multiLit = "Sherlock|Holmes|Watson|Moriarty|Lestrade";
        const string json = "\"([^\"\\\\]|\\\\.)*\"";
        const string html = @"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>";
        const string lb = @"(?<=\$)\d+(?:\.\d{2})?";

        var opts = new RegExpOptions { ExecutionMode = RegExpExecutionMode.Compiled, UseCache = false };
        _regineEmail = Warm(new RegExp(email, "g", opts), _corpus);
        _regineDate = Warm(new RegExp(date, "g", opts), _corpus);
        _regineUrl = Warm(new RegExp(url, "g", opts), _corpus);
        _regineIp = Warm(new RegExp(ip, "g", opts), _corpus);
        _regineMultiLit = Warm(new RegExp(multiLit, "g", opts), _corpus);
        _regineJson = Warm(new RegExp(json, "g", opts), _corpus);
        _regineHtml = Warm(new RegExp(html, "gs", opts), _corpus);
        _regineLookbehind = Warm(new RegExp(lb, "g", opts), _corpus);

        const RegexOptions dnOpts = RegexOptions.Compiled | RegexOptions.CultureInvariant;
        _dnEmail = new Regex(email, dnOpts);
        _dnDate = new Regex(date, dnOpts);
        _dnUrl = new Regex(url, dnOpts);
        _dnIp = new Regex(ip, dnOpts);
        _dnMultiLit = new Regex(multiLit, dnOpts);
        _dnJson = new Regex(json, dnOpts);
        _dnHtml = new Regex(html, dnOpts | RegexOptions.Singleline);
        _dnLookbehind = new Regex(lb, dnOpts);
    }

    private static RegExp Warm(RegExp re, string text)
    {
        for (int i = 0; i < 4; i++) _ = re.Count(text.AsSpan());
        return re;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int DotNetCount(Regex rx, string text)
    {
#if NETFRAMEWORK
        return rx.Matches(text).Count;
#else
        return rx.Count(text.AsSpan());
#endif
    }

    [Benchmark] public int Regine_Count_Email() => _regineEmail.Count(_corpus.AsSpan());
    [Benchmark] public int DotNet_Count_Email() => DotNetCount(_dnEmail, _corpus);

    [Benchmark] public int Regine_Count_IsoDate() => _regineDate.Count(_corpus.AsSpan());
    [Benchmark] public int DotNet_Count_IsoDate() => DotNetCount(_dnDate, _corpus);

    [Benchmark] public int Regine_Count_Url() => _regineUrl.Count(_corpus.AsSpan());
    [Benchmark] public int DotNet_Count_Url() => DotNetCount(_dnUrl, _corpus);

    [Benchmark] public int Regine_Count_IPv4() => _regineIp.Count(_corpus.AsSpan());
    [Benchmark] public int DotNet_Count_IPv4() => DotNetCount(_dnIp, _corpus);

    [Benchmark] public int Regine_Count_MultiLiteral() => _regineMultiLit.Count(_corpus.AsSpan());
    [Benchmark] public int DotNet_Count_MultiLiteral() => DotNetCount(_dnMultiLit, _corpus);

    [Benchmark] public int Regine_Count_JsonString() => _regineJson.Count(_corpus.AsSpan());
    [Benchmark] public int DotNet_Count_JsonString() => DotNetCount(_dnJson, _corpus);

    [Benchmark] public int Regine_Count_HtmlTag() => _regineHtml.Count(_corpus.AsSpan());
    [Benchmark] public int DotNet_Count_HtmlTag() => DotNetCount(_dnHtml, _corpus);

    [Benchmark] public int Regine_Count_Lookbehind() => _regineLookbehind.Count(_corpus.AsSpan());
    [Benchmark] public int DotNet_Count_Lookbehind() => DotNetCount(_dnLookbehind, _corpus);
}
