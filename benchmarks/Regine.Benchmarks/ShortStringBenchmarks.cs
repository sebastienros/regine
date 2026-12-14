using BenchmarkDotNet.Attributes;

namespace Regine.Benchmarks;

/// <summary>
/// Short-string validation and sticky lexing (~20-40 char inputs) where per-call dispatch overhead dominates.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Hot", "ShortString")]
public class ShortStringBenchmarks
{
    private const string InputDate = "Date: 2026-12-13";
    private const string InputEmail = "alice.smith@example.com";
    private const string InputIPv4 = "192.168.10.42";
    private const string InputUrl = "https://api.example.com/v2/orders";
    private const string InputJson = "\"ORD-994821-XYZ\"";
    private const string InputTokens = "alpha beta gamma delta epsilon zeta";
    private const string InputUnicode = "Greek: \u0395\u03BB\u03BB\u03B7\u03BD\u03B9\u03BA\u03AC";

    private RegExp _isoDate = null!;
    private RegExp _email = null!;
    private RegExp _ipv4 = null!;
    private RegExp _url = null!;
    private RegExp _jsonString = null!;
    private RegExp _stickyWord = null!;
    private RegExp _unicodeGreek = null!;

    [GlobalSetup]
    public void Setup()
    {
        var opts = new RegExpOptions { UseCache = false };
        _isoDate = Warm(new RegExp(@"(\d{4})-(\d{2})-(\d{2})", "", opts), InputDate);
        _email = Warm(new RegExp(@"^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$", "", opts), InputEmail);
        _ipv4 = Warm(new RegExp(@"^(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)$", "", opts), InputIPv4);
        _url = Warm(new RegExp(@"https?://[^\s/$.?#].[^\s]*", "", opts), InputUrl);
        _jsonString = Warm(new RegExp("\"([^\"\\\\]|\\\\.)*\"", "", opts), InputJson);
        _stickyWord = Warm(new RegExp(@"\w+\s?", "y", opts), InputTokens);
        _unicodeGreek = Warm(new RegExp(@"\p{Script=Greek}+", "u", opts), InputUnicode);
    }

    private static RegExp Warm(RegExp re, string text)
    {
        for (int i = 0; i < 8; i++)
            _ = re.IsMatch(text.AsSpan());
        return re;
    }

    [Benchmark] public bool Short_IsMatch_IsoDate() => _isoDate.IsMatch(InputDate.AsSpan());
    [Benchmark] public bool Short_IsMatch_Email() => _email.IsMatch(InputEmail.AsSpan());
    [Benchmark] public bool Short_IsMatch_IPv4() => _ipv4.IsMatch(InputIPv4.AsSpan());
    [Benchmark] public bool Short_IsMatch_Url() => _url.IsMatch(InputUrl.AsSpan());
    [Benchmark] public bool Short_IsMatch_JsonString() => _jsonString.IsMatch(InputJson.AsSpan());
    [Benchmark] public bool Short_IsMatch_UnicodeGreek() => _unicodeGreek.IsMatch(InputUnicode.AsSpan());
    [Benchmark] public RegExpMatch? Short_Exec_IsoDate() => _isoDate.Exec(InputDate);

    [Benchmark]
    public int Short_Sticky_Tokenize()
    {
        ReadOnlySpan<char> span = InputTokens.AsSpan();
        int pos = 0;
        int tokens = 0;
        while (pos < span.Length && _stickyWord.TryMatch(span, out var m, pos))
        {
            pos = m.Index + m.Length;
            tokens++;
        }
        return tokens;
    }
}
