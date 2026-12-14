using BenchmarkDotNet.Attributes;

namespace Regine.Benchmarks;

/// <summary>
/// Measures cold first-run compilation + first match (<c>UseCache = false</c>),
/// default cached <c>new RegExp(...)</c> reuse (<c>UseCache = true</c>),
/// and zero-allocation static one-shot <c>RegExp.IsMatch</c>.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Cold", "Cache")]
public class ColdCompilationBenchmarks
{
    private static readonly RegExpOptions Uncached = new() { UseCache = false };

    private string _corpus = null!;
    private string _corpusUnicode = null!;

    private const string PatLiteral = "Sherlock Holmes";
    private const string PatMultiLiteral = "Sherlock|Holmes|Watson|Moriarty|Lestrade";
    private const string PatIsoDate = @"(\d{4})-(\d{2})-(\d{2})";
    private const string PatEmail = @"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}";
    private const string PatIPv4 = @"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b";
    private const string PatHtmlTag = @"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>";
    private const string PatUnicodeSets = @"[[a-z]--[aeiou]]{5,}";

    [GlobalSetup]
    public void Setup()
    {
        _corpus = BenchmarkWorkloads.BuildCorpus(includeUnicode: false);
        _corpusUnicode = BenchmarkWorkloads.BuildCorpus(includeUnicode: true);

        // Pre-warm cache for the cached/static benchmarks
        RegExpCache.Clear();
        for (int i = 0; i < 4; i++)
        {
            _ = new RegExp(PatIsoDate).IsMatch("2026-12-13".AsSpan());
            _ = new RegExp(PatEmail).IsMatch("alice@example.com".AsSpan());
            _ = new RegExp(PatMultiLiteral).IsMatch("Dr. Watson arrived.".AsSpan());
        }
    }

    // ---- Cold Uncached (parse + analyze + compile + first match) ----

    [Benchmark, BenchmarkCategory("Cold")]
    public bool Cold_Literal() => new RegExp(PatLiteral, "", Uncached).IsMatch(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Cold")]
    public bool Cold_MultiLiteral() => new RegExp(PatMultiLiteral, "", Uncached).IsMatch(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Cold")]
    public bool Cold_IsoDate() => new RegExp(PatIsoDate, "", Uncached).IsMatch(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Cold")]
    public bool Cold_Email() => new RegExp(PatEmail, "", Uncached).IsMatch(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Cold")]
    public bool Cold_IPv4() => new RegExp(PatIPv4, "", Uncached).IsMatch(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Cold")]
    public bool Cold_HtmlTagBackref() => new RegExp(PatHtmlTag, "s", Uncached).IsMatch(_corpus.AsSpan());

    [Benchmark, BenchmarkCategory("Cold")]
    public bool Cold_UnicodeSetsV() => new RegExp(PatUnicodeSets, "v", Uncached).IsMatch(_corpusUnicode.AsSpan());

    // ---- Default Cached Construction & Static One-Shot ----

    [Benchmark, BenchmarkCategory("Cache")]
    public bool Cached_New_IsoDate() => new RegExp(PatIsoDate).IsMatch("Date: 2026-12-13".AsSpan());

    [Benchmark, BenchmarkCategory("Cache")]
    public bool Cached_New_Email() => new RegExp(PatEmail).IsMatch("alice.smith@example.com".AsSpan());

    [Benchmark, BenchmarkCategory("Cache")]
    public bool Static_IsMatch_IsoDate() => RegExp.IsMatch("Date: 2026-12-13".AsSpan(), PatIsoDate);

    [Benchmark, BenchmarkCategory("Cache")]
    public bool Static_IsMatch_Email() => RegExp.IsMatch("alice.smith@example.com".AsSpan(), PatEmail);

    [Benchmark, BenchmarkCategory("Cache")]
    public bool Static_IsMatch_MultiLiteral() => RegExp.IsMatch("Dr. Watson arrived.".AsSpan(), PatMultiLiteral);
}
