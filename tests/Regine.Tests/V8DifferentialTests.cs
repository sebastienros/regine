using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Regine.Tests;

/// <summary>
/// Differential conformance test suite that compares Regine (all execution tiers:
/// AutoTierUp, Interpreted, Tier-1 Compiled IL, and Linear) directly against real V8 14.6 (Node.js)!
/// </summary>
[Collection("RegExpCache")]
public class V8DifferentialTests
{
    private static readonly Lazy<string?> s_nodePath = new(ResolveNodePath);

    private static string? ResolveNodePath()
    {
        string? envPath = Environment.GetEnvironmentVariable("REGINE_NODE_PATH");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
            return envPath;

        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string exeName = isWindows ? "node.exe" : "node";
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVar))
        {
            foreach (string dir in pathVar.Split([Path.PathSeparator], StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        if (isWindows)
        {
            string localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
            if (Directory.Exists(localPrograms))
            {
                foreach (string found in Directory.EnumerateFiles(localPrograms, "node.exe", SearchOption.AllDirectories).OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase))
                    return found;
            }
        }

        return null;
    }

    public readonly record struct TestCase(string Pattern, string Flags, string Input);

    private sealed class V8OracleResult
    {
        public bool SyntaxError { get; set; }
        public bool Matched { get; set; }
        public int Index { get; set; }
        public string?[]? GroupsArray { get; set; }
        public Dictionary<string, string?>? NamedGroups { get; set; }
        public int[][]? Indices { get; set; }
    }

    private static readonly TestCase[] ConformanceCases =
    [
        // ---- Literals & Case Folding ----
        new("hello", "", "say hello world"),
        new("hello", "", "say HELLO world"),
        new("hello", "i", "say HELLO world"),
        new("HTTP/1.1", "i", "get / http/1.1 ok"),
        new("^hello", "", "hello world"),
        new("^hello", "", "say hello"),
        new("^hello", "m", "say\nhello"),
        new("hello$", "", "say hello"),
        new("hello$", "m", "say hello\nworld"),
        new("^hello$", "", "hello"),
        new("^hello$", "", "hello!"),
        new("", "", "abc"),
        new("", "", ""),
        new("a\\u0000b", "", "xa\0by"),

        // ---- Legacy /i vs Unicode /ui case folding subtleties (ſ U+017F, K U+212A) ----
        new("s", "i", "\u017F"),        // Legacy /i: MUST NOT match ſ!
        new("s", "ui", "\u017F"),       // Unicode /ui: MUST match ſ!
        new("k", "i", "\u212A"),        // Legacy /i: MUST NOT match K!
        new("k", "ui", "\u212A"),       // Unicode /ui: MUST match K!
        new("\\w", "i", "\u017F"),      // Legacy /i: \w does NOT match ſ
        new("\\w", "ui", "\u017F"),     // Unicode /ui: \w MATCHES ſ!
        new("\\w", "ui", "\u212A"),     // Unicode /ui: \w MATCHES K!
        new("\\b\\w+\\b", "ui", "a\u017Fb"),
        new("[a-z]", "ui", "\u017F"),
        new("[a-z]", "i", "\u017F"),
        new("\u03A3", "ui", "\u03C2"),  // Greek Sigma Σ / ς / σ
        new("\u03C3", "ui", "\u03C2"),
        new("caf\u00E9", "i", "CAF\u00C9"),

        // ---- Alternations & Priority (leftmost-first!) ----
        new("cat|dog|mouse", "", "I have a dog and a cat"),
        new("ab|abc", "", "abc"),       // ECMAScript: "ab" wins!
        new("abc|ab", "", "abc"),       // "abc" wins!
        new("a|ab", "", "bab"),         // leftmost at index 1 ("ab" vs "a" -> "a" wins!)
        new("b|ab", "", "ab"),          // leftmost at index 0 -> "ab" wins!
        new("ca|cat|car", "", "car"),   // Prefix factoring must preserve priority!
        new("cat|ca|car", "", "car"),
        new("a|e|i|o|u", "", "rhythm and blues"),
        new("foo||bar", "", "xyz"),

        // ---- Character Classes & Ranges ----
        new("[0-9]+", "", "order 12345 confirmed"),
        new("[a-fA-F0-9]+", "", "color: #DeadBeef;"),
        new("[^\"\\\\]+", "", "\"hello world\""),
        new("[]", "", "abc"),           // Empty class never matches!
        new("[^]", "", "abc"),          // Negated empty class matches any char!
        new("[^]", "", "\n"),
        new(".", "", "\nabc"),
        new(".", "s", "\nabc"),         // dotAll
        new(".", "", "\u2028a"),        // Line separator not matched by .
        new(".", "s", "\u2028a"),
        new("[\\b]", "", "a\bb"),       // Backspace inside [...]
        new("\\d{4}-\\d{2}-\\d{2}", "", "Date: 2026-12-13 today"),
        new("\\s+", "", "foo\t\u00A0\u2003bar"),
        new("\\S+", "", "   hello  "),
        new("\\D+", "", "123abc456"),
        new("\\W+", "", "abc---def"),

        // ---- Quantifiers: Greedy, Lazy, Bounded, Empty-Match Protection, Capture Reset ----
        new("a+", "", "baaaac"),
        new("a+?", "", "baaaac"),
        new("a{2,4}", "", "baaaaac"),
        new("a{2,4}?", "", "baaaaac"),
        new("a{3}", "", "baaaac"),
        new("a{3}", "", "baac"),
        new("(a*)+", "", ""),           // Empty match protection: group 1 = ""!
        new("(a?)*", "", ""),           // Empty match protection: group 1 = undefined!
        new("(a?)+", "", ""),           // min=1: group 1 = ""!
        new("(a?){2,5}", "", "a"),      // Iteration 2 matches empty, overwrites group 1 to ""!
        new("^(a??)+?$", "", "a"),      // Lazy empty loop forces non-empty progress!
        new("(?:(a)|(b))+", "", "ab"),  // Capture reset on iteration: group 1 reset to undefined, group 2 = "b"!
        new("(?:(a)|(b))+", "", "ba"),  // group 1 = "a", group 2 reset to undefined!
        new("(.*?)b", "", "aaabbb"),
        new("(.*)b", "", "aaabbb"),
        new("a*b", "", "aaab"),
        new("a*?b", "", "aaab"),

        // ---- Capturing Groups, Named Groups, Indices (d), ES2025 Duplicate Named Groups ----
        new("(\\d{4})-(\\d{2})-(\\d{2})", "", "2026-12-13"),
        new("(?<year>\\d{4})-(?<month>\\d{2})-(?<day>\\d{2})", "d", "Date: 2026-12-13!"),
        new("ECMAScript(?<ver>\\d{4})|ES(?<ver>\\d{2})", "d", "ES25"),
        new("ECMAScript(?<ver>\\d{4})|ES(?<ver>\\d{2})", "d", "ECMAScript2025"),
        new("(?:(?<x>a)|(?<x>b))\\k<x>", "", "aa"),
        new("(?:(?<x>a)|(?<x>b))\\k<x>", "", "bb"),
        new("(?:(?<x>a)|(?<x>b))\\k<x>", "", "ab"),
        new("(?<x>a)(?<x>b)", "", "ab"),                       // SyntaxError: duplicate in same alternative!
        new("((?<x>a)|(?<x>b))(?<x>c)", "", "ac"),             // SyntaxError!

        // ---- Backreferences (numeric, forward, named, case-insensitive) ----
        new("(\\w+)\\s+\\1", "", "the the quick"),
        new("(\\w+)\\s+\\1", "i", "The the quick"),
        new("(\\2a|b)+", "", "ba"),                            // Forward backreference!
        new("(?<w>\\w+)-\\k<w>", "", "foo-foo"),
        new("(a)?\\1", "", "b"),                               // Unmatched capture matches empty!
        new("(a)?\\1", "", "aa"),

        // ---- Lookahead & Lookbehind (positive, negative, variable-length, captures, nested) ----
        new("foo(?=bar)", "", "foobar"),
        new("foo(?=bar)", "", "foobaz"),
        new("foo(?!bar)", "", "foobaz"),
        new("foo(?!bar)", "", "foobar"),
        new("(?<=\\$)\\d+", "", "Price: $42"),
        new("(?<!\\$)\\d+", "", "Price: $42 or 99"),
        new("(?<=a+)b", "", "aaab"),                           // Variable-length lookbehind!
        new("(?<=(\\d+))([a-z]+)", "", "123abc"),              // Capture inside lookbehind!
        new("(?<=(a|ab))c", "", "abc"),                        // Lookbehind alternative priority!
        new("(?<=\\1(a))b", "", "aab"),                        // Backref inside lookbehind (reverse order!)
        new("(?<=(a)\\1)b", "", "ab"),                         // Reverse order: \1 runs before (a) -> empty!
        new("(?=(a+))\\1b", "", "aaab"),                       // Lookahead capture used in backref!
        new("(?!([a-z]))[a-z0-9]", "", "5"),                   // Negative lookahead capture does NOT persist!
        new("(?<=(?=a)a)b", "", "ab"),                         // Lookahead nested inside lookbehind!
        new("(?=(?<=a)b)", "", "ab"),                          // Lookbehind nested inside lookahead!

        // ---- ES2025 Pattern Modifiers (?ims-ims:...) ----
        new("(?i:abc)def", "", "ABCdef"),
        new("(?i:abc)def", "", "ABCDEF"),
        new("(?-i:abc)def", "i", "abcDEF"),
        new("(?-i:abc)def", "i", "ABCdef"),
        new("(?m:^foo)", "", "bar\nfoo"),
        new("(?-m:^foo)", "m", "bar\nfoo"),
        new("(?s:a.b)", "", "a\nb"),
        new("(?-s:a.b)", "s", "a\nb"),
        new("(?i-m:^abc)", "m", "x\nABC"),
        new("(?i-m:^abc)", "m", "ABC"),
        new("(?-:a)", "", "a"),                                // SyntaxError: empty modifier!
        new("(?ii:a)", "", "a"),                               // SyntaxError: duplicate modifier!
        new("(?i-i:a)", "", "a"),                              // SyntaxError: both add and remove!

        // ---- Unicode Mode (u) & Astral Surrogate Pairs & Unicode Properties ----
        new(".", "u", "\uD83D\uDE00"),                         // Single code point match (length 2)!
        new("^.$", "u", "\uD83D\uDE00"),
        new("^.$", "", "\uD83D\uDE00"),                        // Non-u: 2 code units -> does NOT match!
        new("\\u{1F600}", "u", "hi \uD83D\uDE00!"),
        new("[\uD83D\uDE00-\uD83D\uDE05]", "u", "\uD83D\uDE03"),
        new("\\uD83D", "u", "\uD83D\uDE00"),                   // Lone surrogate MUST NOT match half of pair!
        new("\\uD83D", "u", "\uD83Dabc"),                      // Lone surrogate matches lone surrogate!
        new("\\p{Letter}+", "u", "123\u00C9cole\u4E16\u754C!"),
        new("\\p{Script=Greek}+", "u", "abc \u0391\u03B2\u03B3 123"),
        new("\\p{scx=Han}+", "u", "\u4E2D\u6587"),
        new("\\P{ASCII}+", "u", "hello \u00E9\u00F1 world"),
        new("\\p{Emoji}", "u", "hi \uD83D\uDE80!"),
        new("[^\\p{Lowercase_Letter}]", "ui", "A"),            // u+i: bracket negation folds first -> does NOT match 'A'!
        new("[\\P{Lowercase_Letter}]", "ui", "A"),             // u+i: \P negates then folds -> MATCHES 'A' and 'a'!
        new("[\\P{Lowercase_Letter}]", "ui", "a"),
        new("\\P{Lowercase_Letter}", "ui", "a"),
        new("[^a]", "i", "A"),                                 // legacy i: [^a] does NOT match 'A'!
        new("[^s]", "i", "\u017F"),                            // legacy i: [^s] MATCHES ſ!
        new("[^s]", "ui", "\u017F"),                           // u+i: [^s] does NOT match ſ!

        // ---- ES2024 UnicodeSets (v) Flag ----
        new("[^\\p{Lowercase_Letter}]", "vi", "A"),            // v+i: does NOT match 'A'!
        new("[\\P{Lowercase_Letter}]", "vi", "A"),             // v+i: \P folds BEFORE negating -> does NOT match 'A' or 'a'!
        new("[\\P{Lowercase_Letter}]", "vi", "a"),
        new("\\P{Lowercase_Letter}", "vi", "a"),
        new("[a-z--[aeiou]]+", "v", "rhythm"),                 // SyntaxError in v-mode: range needs brackets!
        new("[[a-z]--[aeiou]]+", "v", "rhythm"),
        new("[[a-z]--[aeiou]]+", "v", "apple"),
        new("[\\p{ASCII}&&\\p{Decimal_Number}]+", "v", "abc123\u0661\u0662"),
        new("[\\q{abc|ab|a}]", "v", "abc"),                    // v-flag longest-first! Matches "abc"!
        new("[\\q{a|ab|abc}]", "v", "abc"),                    // Even reversed in \q{}, longest "abc" wins!
        new("[\\q{ab|cd}--\\q{ab}]", "v", "ab cd"),            // Set subtraction on strings!
        new("[\\q{ab|cd}&&\\q{cd|ef}]", "v", "ab cd ef"),      // Set intersection on strings!
        new("\\p{RGI_Emoji_Flag_Sequence}", "v", "hi \uD83C\uDDFA\uD83C\uDDF8!"),
        new("\\p{Emoji_Keycap_Sequence}", "v", "num 1\uFE0F\u20E3!"),
        new("[^\\q{ab}]", "v", "x"),                           // SyntaxError: negated class containing multi-char string!
        new("[a&&b--c]", "v", "a"),                            // SyntaxError: mixed operators!
        new("[a--]", "v", "a"),                                // SyntaxError!
        new("[a++b]", "v", "a"),                               // SyntaxError: reserved double punctuator!
        new("a", "uv", "a"),                                   // SyntaxError: u and v together!

        // ---- Annex B Web-Compat Semantics vs Strict Unicode Mode ----
        new("(?=a)+", "", "a"),                                // Annex B allows quantifying lookahead!
        new("(?=a)+", "u", "a"),                               // u-mode forbids quantifying lookahead!
        new("(?<=a)+", "", "a"),                               // Lookbehind NEVER quantifiable!
        new("{1,2", "", "{1,2"),                               // Annex B literal '{'
        new("{1,2", "u", "{1,2"),                              // u-mode SyntaxError!
        new("a}", "", "a}"),                                   // Annex B literal '}'
        new("a}", "u", "a}"),                                  // u-mode SyntaxError!
        new("a]", "", "a]"),                                   // Annex B literal ']'
        new("a]", "u", "a]"),                                  // u-mode SyntaxError!
        new("[\\d-a]", "", "-"),                               // Annex B literal '-' in class range with escape!
        new("[\\d-a]", "u", "-"),                              // u-mode SyntaxError!
        new("\\8", "", "8"),                                   // Annex B identity '8'
        new("\\8", "u", "8"),                                  // u-mode SyntaxError!
        new("\\012", "", "\n"),                                // Annex B octal 012 = 10 = '\n'
        new("\\012", "u", "\n"),                               // u-mode SyntaxError!
        new("\\k<foo>", "", "k<foo>"),                         // Annex B \k without any named captures!
        new("\\k<foo>", "u", "k<foo>"),                        // u-mode SyntaxError!
        new("\\c", "", "\\c"),                                 // Annex B lone \c matches literal "\c"!
        new("[\\c0]", "", "\u0010"),                           // Annex B \c0 inside char class = '0' % 32 = 16!
        new("a{5,2}", "", "aaa"),                              // Always SyntaxError!
        new("[z-a]", "", "m"),                                 // Always SyntaxError!

        // ---- Real-World Patterns (Emails, URLs, IPv4, Dates, Logs, JSON, HTML) ----
        new("[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\\.[a-zA-Z]{2,}", "", "Contact us at support.team+1@example-corp.co.uk today."),
        new("https?://[^\\s/$.?#].[^\\s]*", "", "Visit https://example.com/path?a=1&b=2 now"),
        new("\\b(?:(?:25[0-5]|2[0-4]\\d|[01]?\\d\\d?)\\.){3}(?:25[0-5]|2[0-4]\\d|[01]?\\d\\d?)\\b", "", "Server 192.168.1.42 responded"),
        new("\"([^\"\\\\]|\\\\.)*\"", "", "key: \"hello \\\"world\\\"!\" end"),
        new("<([a-zA-Z][a-zA-Z0-9]*)\\b[^>]*>(.*?)</\\1>", "s", "<div><span>hi\nthere</span></div>"),
        new("^\\s*([A-Za-z0-9_-]+)\\s*=\\s*(.+?)\\s*$", "m", "  # comment\n  max_threads = 16  \n"),
    ];

    private static V8OracleResult[] RunV8Oracle(string nodePath, TestCase[] cases)
    {
        string script = @"
const input = JSON.parse(require('fs').readFileSync(0, 'utf8').replace(/^\uFEFF/, ''));
const fromUnits = arr => String.fromCharCode(...arr);
const toUnits = s => { const a = new Array(s.length); for (let i = 0; i < s.length; i++) a[i] = s.charCodeAt(i); return a; };
const out = input.map(tc => {
  const pat = fromUnits(tc.PatternUnits);
  const flg = tc.Flags;
  const str = fromUnits(tc.InputUnits);
  let re;
  try {
    re = new RegExp(pat, flg);
  } catch (e) {
    return { SyntaxError: true, Matched: false, Index: -1 };
  }
  const m = re.exec(str);
  if (!m) return { SyntaxError: false, Matched: false, Index: -1 };
  const groupsArray = [];
  for (let i = 0; i < m.length; i++) groupsArray.push(m[i] === undefined ? null : toUnits(m[i]));
  let namedGroups = null;
  if (m.groups) {
    namedGroups = {};
    for (const [k, v] of Object.entries(m.groups)) namedGroups[k] = v === undefined ? null : toUnits(v);
  }
  let indices = null;
  if (m.indices) {
    indices = m.indices.map(p => p ? [p[0], p[1]] : [-1, -1]);
  }
  return { SyntaxError: false, Matched: true, Index: m.index, GroupsUnits: groupsArray, NamedGroupsUnits: namedGroups, Indices: indices };
});
process.stdout.write(JSON.stringify(out));
";
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo(nodePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
#if !NETFRAMEWORK
            StandardInputEncoding = utf8NoBom,
#endif
            StandardOutputEncoding = utf8NoBom,
            StandardErrorEncoding = utf8NoBom,
        };
#if NETFRAMEWORK
        string scriptFile = Path.Combine(Path.GetTempPath(), $"regine-v8-oracle-{Guid.NewGuid():N}.js");
        File.WriteAllText(scriptFile, script, utf8NoBom);
        psi.Arguments = $"\"{scriptFile}\"";
        try
        {
#else
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
#endif

        using var proc = Process.Start(psi)!;
        var payload = cases.Select(c => new
        {
            PatternUnits = c.Pattern.Select(ch => (int)ch).ToArray(),
            Flags = c.Flags,
            InputUnits = c.Input.Select(ch => (int)ch).ToArray(),
        }).ToArray();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        string payloadJson = JsonSerializer.Serialize(payload);
#if NETFRAMEWORK
        byte[] payloadBytes = utf8NoBom.GetBytes(payloadJson);
        proc.StandardInput.BaseStream.Write(payloadBytes, 0, payloadBytes.Length);
        proc.StandardInput.BaseStream.Flush();
        proc.StandardInput.Close();
#else
        proc.StandardInput.Write(payloadJson);
        proc.StandardInput.Close();
#endif

        string jsonOut = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();
        proc.WaitForExit();

        Assert.True(proc.ExitCode == 0, $"Node oracle failed (exit {proc.ExitCode}): {stderr}");
        var raw = JsonSerializer.Deserialize<RawOracleResult[]>(jsonOut)!;
        return raw.Select(r => new V8OracleResult
        {
            SyntaxError = r.SyntaxError,
            Matched = r.Matched,
            Index = r.Index,
            GroupsArray = r.GroupsUnits?.Select(u => u is null ? null : new string(u.Select(x => (char)x).ToArray())).ToArray(),
            NamedGroups = r.NamedGroupsUnits?.ToDictionary(
                kv => kv.Key,
                kv => kv.Value is null ? null : new string(kv.Value.Select(x => (char)x).ToArray())),
            Indices = r.Indices,
        }).ToArray();
#if NETFRAMEWORK
        }
        finally
        {
            try { File.Delete(scriptFile); } catch { }
        }
#endif
    }

    private sealed class RawOracleResult
    {
        public bool SyntaxError { get; set; }
        public bool Matched { get; set; }
        public int Index { get; set; }
        public int[]?[]? GroupsUnits { get; set; }
        public Dictionary<string, int[]?>? NamedGroupsUnits { get; set; }
        public int[][]? Indices { get; set; }
    }

    [Fact]
    public void AllExecutionTiersMatchRealV8_14_6()
    {
        string? nodePath = s_nodePath.Value;
        Assert.SkipUnless(nodePath is not null, "Node.js binary not found on PATH or REGINE_NODE_PATH.");
        var expected = RunV8Oracle(nodePath, ConformanceCases);
        Assert.Equal(ConformanceCases.Length, expected.Length);

        var modes = new[]
        {
            ("Default", RegExpOptions.Default),
            ("Interpreted", RegExpOptions.Interpreted),
            ("NoIl", RegExpOptions.NoIl),
            ("MicroJit", RegExpOptions.MicroJit),
            ("CompiledTier1", RegExpOptions.Compiled),
            ("Linear", RegExpOptions.Linear),
        };

        var failures = new List<string>();

        for (int i = 0; i < ConformanceCases.Length; i++)
        {
            var tc = ConformanceCases[i];
            var exp = expected[i];

            foreach (var (modeName, opts) in modes)
            {
                if (exp.SyntaxError)
                {
                    try
                    {
                        _ = new RegExp(tc.Pattern, tc.Flags, opts);
                        failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: Expected SyntaxError (per V8), but succeeded!");
                    }
                    catch (RegExpSyntaxException)
                    {
                        // Pass!
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: Expected RegExpSyntaxException, got {ex.GetType().Name}: {ex.Message}");
                    }
                    continue;
                }

                RegExp re;
                try
                {
                    re = new RegExp(tc.Pattern, tc.Flags, opts);
                }
                catch (Exception ex)
                {
                    failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: Unexpected parse/compile error: {ex.GetType().Name}: {ex.Message}");
                    continue;
                }

                // Run repeatedly in Default/NoIl modes to exercise Tier-0 -> Tier-1 MicroJit -> Tier-2 IL tier-up!
                RegExpMatch? m = null;
                try
                {
                    m = re.Exec(tc.Input);
                    if (modeName is "Default" or "NoIl")
                    {
                        int warmRuns = modeName == "Default" ? RegExpOptions.DefaultIlTierUpThreshold + 2 : RegExpOptions.DefaultTierUpThreshold + 2;
                        for (int w = 0; w < warmRuns; w++)
                        {
                            re.LastIndex = 0;
                            m = re.Exec(tc.Input);
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags} on '{tc.Input}': Execution threw {ex.GetType().Name}: {ex.Message}");
                    continue;
                }

                if (!exp.Matched)
                {
                    if (m is not null)
                        failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags} on '{tc.Input}': Expected NO MATCH (per V8), got '{m.Value}' at {m.Index}");
                    continue;
                }

                if (m is null)
                {
                    failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags} on '{tc.Input}': Expected MATCH '{exp.GroupsArray![0]}' at {exp.Index}, got NULL");
                    continue;
                }

                if (m.Index != exp.Index)
                {
                    failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: Index mismatch. Expected {exp.Index}, got {m.Index}");
                }

                if (m.GroupCount != exp.GroupsArray!.Length)
                {
                    failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: GroupCount mismatch. Expected {exp.GroupsArray.Length}, got {m.GroupCount}");
                }
                else
                {
                    for (int g = 0; g < m.GroupCount; g++)
                    {
                        string? actualVal = m.GetGroupValue(g);
                        if (actualVal != exp.GroupsArray[g])
                        {
                            failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: Group[{g}] mismatch. Expected '{exp.GroupsArray[g] ?? "<null>"}', got '{actualVal ?? "<null>"}'");
                        }
                    }
                }

                if (exp.NamedGroups is not null)
                {
                    if (m.Groups is null)
                    {
                        failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: Expected NamedGroups, got null");
                    }
                    else
                    {
                        foreach (var kvp in exp.NamedGroups)
                        {
                            if (!m.Groups.TryGetValue(kvp.Key, out var actual) || actual != kvp.Value)
                                failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: NamedGroup '{kvp.Key}' mismatch. Expected '{kvp.Value ?? "<null>"}', got '{actual ?? "<null>"}'");
                        }
                    }
                }

                if (exp.Indices is not null)
                {
                    var ind = m.Indices;
                    if (ind is null || ind.Length != exp.Indices.Length)
                    {
                        failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: Indices length mismatch");
                    }
                    else
                    {
                        for (int k = 0; k < ind.Length; k++)
                        {
                            if (ind[k].Start != exp.Indices[k][0] || ind[k].End != exp.Indices[k][1])
                                failures.Add($"[{i}] ({modeName}) /{tc.Pattern}/{tc.Flags}: Indices[{k}] mismatch. Expected [{exp.Indices[k][0]},{exp.Indices[k][1]}], got [{ind[k].Start},{ind[k].End}]");
                        }
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} V8 differential mismatch(es):\n" + string.Join("\n", failures.Take(30)));
    }

    [Theory]
    [MemberData(nameof(TestExecutionModes.AllModes), MemberType = typeof(TestExecutionModes))]
    public void AllExecutionModesMatchInterpretedAcrossAllConformanceCases(string mode)
    {
        if (mode == "Interpreted")
            return;

        var modeOpts = TestExecutionModes.GetOptions(mode, useCache: false);
        var interpOpts = RegExpOptions.Interpreted with { UseCache = false };
        var failures = new List<string>();

        for (int i = 0; i < ConformanceCases.Length; i++)
        {
            var tc = ConformanceCases[i];

            RegExp? reInterp = null;
            bool interpSyntaxError = false;
            try { reInterp = new RegExp(tc.Pattern, tc.Flags, interpOpts); }
            catch (RegExpSyntaxException) { interpSyntaxError = true; }

            RegExp? reMode = null;
            bool modeSyntaxError = false;
            try { reMode = new RegExp(tc.Pattern, tc.Flags, modeOpts); }
            catch (RegExpSyntaxException) { modeSyntaxError = true; }

            if (interpSyntaxError != modeSyntaxError)
            {
                failures.Add($"[{i}] ({mode}) /{tc.Pattern}/{tc.Flags}: SyntaxError mismatch (Interp={interpSyntaxError}, {mode}={modeSyntaxError})");
                continue;
            }
            if (interpSyntaxError)
                continue;

            var exp = reInterp!.Exec(tc.Input);
            RegExpMatch? act = reMode!.Exec(tc.Input);

            // In AutoTierUp / NoIl, exercise Tier-1 MicroJit and Tier-2 IL transitions too
            if (mode == "AutoTierUp")
            {
                for (int w = 0; w < RegExpOptions.DefaultTierUpThreshold + 1; w++) { reMode.LastIndex = 0; act = reMode.Exec(tc.Input); }
                CompareMatch(failures, i, $"{mode}@Tier1", tc, exp, act);
                for (int w = 0; w < RegExpOptions.DefaultIlTierUpThreshold + 1; w++) { reMode.LastIndex = 0; act = reMode.Exec(tc.Input); }
            }
            else if (mode == "NoIl")
            {
                for (int w = 0; w < RegExpOptions.DefaultTierUpThreshold + 1; w++) { reMode.LastIndex = 0; act = reMode.Exec(tc.Input); }
            }

            CompareMatch(failures, i, mode, tc, exp, act);

            // Also verify IsMatch and Count parity
            if (reInterp.IsMatch(tc.Input) != reMode.IsMatch(tc.Input))
                failures.Add($"[{i}] ({mode}) /{tc.Pattern}/{tc.Flags}: IsMatch mismatch");
            if (reInterp.Count(tc.Input) != reMode.Count(tc.Input))
                failures.Add($"[{i}] ({mode}) /{tc.Pattern}/{tc.Flags}: Count mismatch (Interp={reInterp.Count(tc.Input)}, {mode}={reMode.Count(tc.Input)})");
        }

        Assert.True(failures.Count == 0, $"{failures.Count} cross-mode parity mismatch(es) for {mode}:\n" + string.Join("\n", failures.Take(30)));
    }

    private static void CompareMatch(List<string> failures, int idx, string mode, TestCase tc, RegExpMatch? exp, RegExpMatch? act)
    {
        if (exp is null && act is null) return;
        if (exp is null)
        {
            failures.Add($"[{idx}] ({mode}) /{tc.Pattern}/{tc.Flags}: Expected null, got '{act!.Value}' at {act.Index}");
            return;
        }
        if (act is null)
        {
            failures.Add($"[{idx}] ({mode}) /{tc.Pattern}/{tc.Flags}: Expected '{exp.Value}' at {exp.Index}, got null");
            return;
        }
        if (exp.Index != act.Index || exp.Value != act.Value || exp.GroupCount != act.GroupCount)
        {
            failures.Add($"[{idx}] ({mode}) /{tc.Pattern}/{tc.Flags}: Match mismatch. Expected '{exp.Value}'@{exp.Index} ({exp.GroupCount}g), got '{act.Value}'@{act.Index} ({act.GroupCount}g)");
            return;
        }
        for (int g = 0; g < exp.GroupCount; g++)
        {
            if (exp.GetGroupValue(g) != act.GetGroupValue(g))
                failures.Add($"[{idx}] ({mode}) /{tc.Pattern}/{tc.Flags}: Group[{g}] mismatch. Expected '{exp.GetGroupValue(g) ?? "<null>"}', got '{act.GetGroupValue(g) ?? "<null>"}'");
        }
        if (exp.Indices is not null && act.Indices is not null)
        {
            for (int k = 0; k < exp.Indices.Length; k++)
            {
                if (exp.Indices[k] != act.Indices[k])
                    failures.Add($"[{idx}] ({mode}) /{tc.Pattern}/{tc.Flags}: Indices[{k}] mismatch.");
            }
        }
    }
}
