using BenchmarkDotNet.Attributes;

namespace Regine.Benchmarks;

/// <summary>
/// Global scan throughput across the ~45 KB corpus: <c>Count</c>, <c>EnumerateMatches</c>, <c>Replace</c>, and <c>Split</c>.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Hot", "Global")]
public class HotGlobalBenchmarks
{
    private string _corpus = null!;
    private string _corpusUnicode = null!;

    private RegExp _multiLiteral = null!;
    private RegExp _isoDate = null!;
    private RegExp _email = null!;
    private RegExp _url = null!;
    private RegExp _ipv4 = null!;
    private RegExp _wordRun = null!;
    private RegExp _jsonString = null!;
    private RegExp _htmlTag = null!;
    private RegExp _lookbehindPrice = null!;
    private RegExp _unicodeGreek = null!;
    private RegExp _splitWs = null!;

    [GlobalSetup]
    public void Setup()
    {
        _corpus = BenchmarkWorkloads.BuildCorpus(includeUnicode: false);
        _corpusUnicode = BenchmarkWorkloads.BuildCorpus(includeUnicode: true);

        var opts = new RegExpOptions { UseCache = false };
        _multiLiteral = Warm(new RegExp("Sherlock|Holmes|Watson|Moriarty|Lestrade", "g", opts), _corpus);
        _isoDate = Warm(new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "g", opts), _corpus);
        _email = Warm(new RegExp(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "g", opts), _corpus);
        _url = Warm(new RegExp(@"https?://[^\s/$.?#].[^\s]*", "g", opts), _corpus);
        _ipv4 = Warm(new RegExp(@"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", "g", opts), _corpus);
        _wordRun = Warm(new RegExp(@"\b\w+\b", "g", opts), _corpus);
        _jsonString = Warm(new RegExp("\"([^\"\\\\]|\\\\.)*\"", "g", opts), _corpus);
        _htmlTag = Warm(new RegExp(@"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>", "gs", opts), _corpus);
        _lookbehindPrice = Warm(new RegExp(@"(?<=\$)\d+(?:\.\d{2})?", "g", opts), _corpus);
        _unicodeGreek = Warm(new RegExp(@"\p{Script=Greek}+", "gu", opts), _corpusUnicode);
        _splitWs = Warm(new RegExp(@"\s+", "", opts), "a b c");
    }

    private static RegExp Warm(RegExp re, string text)
    {
        for (int i = 0; i < 6; i++)
            _ = re.Count(text.AsSpan());
        return re;
    }

    [Benchmark] public int Count_MultiLiteral() => _multiLiteral.Count(_corpus.AsSpan());
    [Benchmark] public int Count_IsoDate() => _isoDate.Count(_corpus.AsSpan());
    [Benchmark] public int Count_Email() => _email.Count(_corpus.AsSpan());
    [Benchmark] public int Count_Url() => _url.Count(_corpus.AsSpan());
    [Benchmark] public int Count_IPv4() => _ipv4.Count(_corpus.AsSpan());
    [Benchmark] public int Count_WordRun() => _wordRun.Count(_corpus.AsSpan());
    [Benchmark] public int Count_JsonString() => _jsonString.Count(_corpus.AsSpan());
    [Benchmark] public int Count_HtmlTagBackref() => _htmlTag.Count(_corpus.AsSpan());
    [Benchmark] public int Count_LookbehindPrice() => _lookbehindPrice.Count(_corpus.AsSpan());
    [Benchmark] public int Count_UnicodeGreek() => _unicodeGreek.Count(_corpusUnicode.AsSpan());

    [Benchmark]
    public int Enumerate_IsoDate()
    {
        int totalLen = 0;
        foreach (var m in _isoDate.EnumerateMatches(_corpus.AsSpan()))
            totalLen += m.Length;
        return totalLen;
    }

    [Benchmark]
    public string Replace_IsoDate() => _isoDate.Replace(_corpus, "$3/$2/$1");

    [Benchmark]
    public int Split_FirstLine() => _splitWs.Split("2026-12-13 10:15:42 INFO  [auth-svc] User alice.smith+prod@example-corp.co.uk logged in from 192.168.10.42 in 12ms").Length;
}
