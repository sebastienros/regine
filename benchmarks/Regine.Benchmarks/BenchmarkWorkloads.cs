using System.Text;

namespace Regine.Benchmarks;

public readonly struct Workload(
    string Name,
    string Pattern,
    string Flags,
    string ShortInput,
    bool GlobalCount,
    bool IsRedos = false)
{
    public string Name { get; } = Name;
    public string Pattern { get; } = Pattern;
    public string Flags { get; } = Flags;
    public string ShortInput { get; } = ShortInput;
    public bool GlobalCount { get; } = GlobalCount;
    public bool IsRedos { get; } = IsRedos;
}

public static class BenchmarkWorkloads
{
    public static string BuildCorpus(bool includeUnicode = false)
    {
        var sb = new StringBuilder(60_000);
        string[] lines =
        [
            "2026-12-13 10:15:42 INFO  [auth-svc] User alice.smith+prod@example-corp.co.uk logged in from 192.168.10.42 in 12ms",
            "2026-12-13 10:15:43 WARN  [gateway] Slow request GET https://api.example.com/v2/orders?limit=50&sort=desc status=200",
            "2026-12-13 10:15:44 INFO  [billing] Charged $149.95 to order \"ORD-994821-XYZ\" for customer bob_jones@acme.org",
            "2026-12-13 10:15:45 DEBUG [parser] Payload: <div class=\"card\"><span>Hello World</span></div> latency=4ms",
            "2026-12-13 10:15:46 ERROR [worker] Retry failed for host 10.240.88.199 ref=https://status.internal.net/inc/404",
            "The quick brown fox jumps over the lazy dog while Inspector Lestrade reviews case notes in London.",
            "Configuration: max_connections = 256, timeout_ms = 5000, retry_policy = exponential, region = us-west-2.",
            "In the shadows of Baker Street, Dr. Watson observed a peculiar telegram sent to Moriarty at midnight.",
        ];

        // ~45 KB corpus (repeat 60 times), put rare needle near the end for single-match search!
        for (int rep = 0; rep < 60; rep++)
        {
            for (int i = 0; i < lines.Length; i++)
            {
                sb.Append(lines[i]);
                if (includeUnicode && i == 5) sb.Append(" \u0391\u03B2\u03B3\u03B4\u03B5");
                sb.Append('\n');
            }
        }
        sb.Append("2026-12-31 23:59:59 INFO [final] Sherlock Holmes solved the mystery at final.boss@bakerstreet.uk for $999.00!\n");
        if (includeUnicode)
        {
            sb.Append("Greek epilogue: \u0395\u03BB\u03BB\u03B7\u03BD\u03B9\u03BA\u03AC \u03BA\u03B5\u03AF\u03BC\u03B5\u03BD\u03B1 end.\n");
        }
        return sb.ToString();
    }

    public static Workload[] GetWorkloads() =>
    [
        new("Literal", "Sherlock Holmes", "", "Hello Sherlock Holmes!", false),
        new("LiteralIC", "sherlock holmes", "i", "Hello SHERLOCK HOLMES!", false),
        new("MultiLiteral", "Sherlock|Holmes|Watson|Moriarty|Lestrade", "", "Dr. Watson arrived.", true),
        new("IsoDate", "(\\d{4})-(\\d{2})-(\\d{2})", "", "Date: 2026-12-13", true),
        new("Email", "[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\\.[a-zA-Z]{2,}", "", "alice.smith@example.com", true),
        new("Url", "https?://[^\\s/$.?#].[^\\s]*", "", "https://api.example.com/v2/orders", true),
        new("IPv4", "\\b(?:(?:25[0-5]|2[0-4]\\d|[01]?\\d\\d?)\\.){3}(?:25[0-5]|2[0-4]\\d|[01]?\\d\\d?)\\b", "", "192.168.10.42", true),
        new("WordRun", "\\b\\w+\\b", "", "benchmark_token_42", true),
        new("JsonString", "\"([^\"\\\\]|\\\\.)*\"", "", "\"ORD-994821-XYZ\"", true),
        new("HtmlTagBackref", "<([a-zA-Z][a-zA-Z0-9]*)\\b[^>]*>(.*?)</\\1>", "s", "<span>Hello World</span>", true),
        new("LookbehindPrice", "(?<=\\$)\\d+(?:\\.\\d{2})?", "", "Charged $149.95 today", true),
        new("UnicodeGreek", "\\p{Script=Greek}+", "u", "Greek: \u0395\u03BB\u03BB\u03B7\u03BD\u03B9\u03BA\u03AC", false),
        new("UnicodeSetsV", "[[a-z]--[aeiou]]{5,}", "v", "rhythm crypts", false),
        new("ReDoS_Evil", "(a+)+b", "", new string('a', 26) + "c", false, IsRedos: true),
    ];
}
