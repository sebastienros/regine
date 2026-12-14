using BenchmarkDotNet.Attributes;

namespace Regine.Benchmarks;

/// <summary>
/// Repeated single-match search over the ~45 KB corpus using pre-warmed Tier-1 / Specialized SIMD engines.
/// Exercises every prefilter strategy (literal, ASCII IC, Teddy multi-literal, inner-literal, lookbehind, Unicode).
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Hot", "Search")]
public class HotSearchBenchmarks
{
    private string _corpus = null!;
    private string _corpusUnicode = null!;

    private RegExp _literal = null!;
    private RegExp _literalIc = null!;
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
    private RegExp _unicodeSetsV = null!;

    [GlobalSetup]
    public void Setup()
    {
        _corpus = BenchmarkWorkloads.BuildCorpus(includeUnicode: false);
        _corpusUnicode = BenchmarkWorkloads.BuildCorpus(includeUnicode: true);

        var opts = new RegExpOptions { UseCache = false };
        _literal = Warm(new RegExp("Sherlock Holmes", "", opts), _corpus);
        _literalIc = Warm(new RegExp("sherlock holmes", "i", opts), _corpus);
        _multiLiteral = Warm(new RegExp("Sherlock|Holmes|Watson|Moriarty|Lestrade", "", opts), _corpus);
        _isoDate = Warm(new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "", opts), _corpus);
        _email = Warm(new RegExp(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", "", opts), _corpus);
        _url = Warm(new RegExp(@"https?://[^\s/$.?#].[^\s]*", "", opts), _corpus);
        _ipv4 = Warm(new RegExp(@"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", "", opts), _corpus);
        _wordRun = Warm(new RegExp(@"\b\w+\b", "", opts), _corpus);
        _jsonString = Warm(new RegExp("\"([^\"\\\\]|\\\\.)*\"", "", opts), _corpus);
        _htmlTag = Warm(new RegExp(@"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>", "s", opts), _corpus);
        _lookbehindPrice = Warm(new RegExp(@"(?<=\$)\d+(?:\.\d{2})?", "", opts), _corpus);
        _unicodeGreek = Warm(new RegExp(@"\p{Script=Greek}+", "u", opts), _corpusUnicode);
        _unicodeSetsV = Warm(new RegExp(@"[[a-z]--[aeiou]]{5,}", "v", opts), _corpus);
    }

    private static RegExp Warm(RegExp re, string text)
    {
        for (int i = 0; i < 6; i++)
            _ = re.TryMatch(text.AsSpan(), out _);
        return re;
    }

    [Benchmark] public bool Search_Literal() => _literal.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_LiteralIC() => _literalIc.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_MultiLiteral() => _multiLiteral.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_IsoDate() => _isoDate.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_Email() => _email.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_Url() => _url.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_IPv4() => _ipv4.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_WordRun() => _wordRun.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_JsonString() => _jsonString.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_HtmlTagBackref() => _htmlTag.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_LookbehindPrice() => _lookbehindPrice.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public bool Search_UnicodeGreek() => _unicodeGreek.TryMatch(_corpusUnicode.AsSpan(), out _);
    [Benchmark] public bool Search_UnicodeSetsV() => _unicodeSetsV.TryMatch(_corpus.AsSpan(), out _);
    [Benchmark] public RegExpMatch? Exec_IsoDate() => _isoDate.Exec(_corpus);
}
