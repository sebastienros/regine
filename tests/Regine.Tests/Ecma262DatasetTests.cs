using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Regine.Tests;

/// <summary>
/// Full ECMA-262 compliance test suite powered by corvus-dotnet/ecma262-regex-test-data
/// (100,000+ patterns, millions of text matches, 308K capture/replace/split checks, and 134K Test262 exec calls).
/// Automatically discovered via REGINE_TEST_DATA or &lt;repo-root&gt;/ecma262-regex-test-data/data.
/// </summary>
public class Ecma262DatasetTests
{
    private const string CapturesReplaceTemplate = "<$&|$1|$2|$10|$<a>|$$|$`|$'>";

    private static readonly Lazy<string?> s_dataDir = new(ResolveDataDir);
    private static readonly Lazy<Dictionary<SpecKey, bool>> s_specBoolOverrides = new(LoadSpecBoolOverrides);
    private static readonly Lazy<Dictionary<SpecKey, CaptureExpectation>> s_specCaptureOverrides = new(LoadSpecCaptureOverrides);

    private readonly record struct SpecKey(string File, int Line, string Grammar, int TestIndex);

    private static string? ResolveDataDir()
    {
        string? env = Environment.GetEnvironmentVariable("REGINE_TEST_DATA");
        if (!string.IsNullOrEmpty(env))
        {
            if (Directory.Exists(Path.Combine(env, "data"))) return Path.Combine(env, "data");
            if (Directory.Exists(env)) return env;
        }

        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "ecma262-regex-test-data", "data");
            if (Directory.Exists(candidate))
                return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    // ---- Exact UTF-16 JSON String Unescaper (preserves lone surrogates \ud800-\udfff verbatim!) ----

    private static string DecodeUtf8(ReadOnlySpan<byte> bytes)
    {
#if NETFRAMEWORK
        return bytes.Length == 0 ? string.Empty : Encoding.UTF8.GetString(bytes.ToArray());
#else
        return Encoding.UTF8.GetString(bytes);
#endif
    }

    private static string ReadRawJsonString(ref Utf8JsonReader reader)
    {
        ReadOnlySpan<byte> raw = reader.ValueSpan;
        int backslash = raw.IndexOf((byte)'\\');
        if (backslash < 0)
            return DecodeUtf8(raw);

        var sb = new StringBuilder(raw.Length);
        int i = 0;
        while (i < raw.Length)
        {
            byte b = raw[i];
            if (b != (byte)'\\')
            {
                int start = i;
                while (i < raw.Length && raw[i] != (byte)'\\') i++;
                sb.Append(DecodeUtf8(raw.Slice(start, i - start)));
                continue;
            }

            i++; // skip '\'
            byte esc = raw[i++];
            switch (esc)
            {
                case (byte)'"': sb.Append('"'); break;
                case (byte)'\\': sb.Append('\\'); break;
                case (byte)'/': sb.Append('/'); break;
                case (byte)'b': sb.Append('\b'); break;
                case (byte)'f': sb.Append('\f'); break;
                case (byte)'n': sb.Append('\n'); break;
                case (byte)'r': sb.Append('\r'); break;
                case (byte)'t': sb.Append('\t'); break;
                case (byte)'u':
                    int code = (HexVal(raw[i]) << 12)
                        | (HexVal(raw[i + 1]) << 8)
                        | (HexVal(raw[i + 2]) << 4)
                        | HexVal(raw[i + 3]);
                    i += 4;
                    sb.Append((char)code);
                    break;
                default:
                    sb.Append((char)esc);
                    break;
            }
        }
        return sb.ToString();
    }

    private static int HexVal(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => 0,
    };

    private static Dictionary<SpecKey, bool> LoadSpecBoolOverrides()
    {
        var map = new Dictionary<SpecKey, bool>();
        string? dataDir = s_dataDir.Value;
        if (dataDir is null) return map;
        string path = Path.Combine(dataDir, "spec", "answers.jsonl");
        if (!File.Exists(path)) return map;

        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(line));
            string? file = null, grammar = null;
            int lineNo = 0, testIdx = 0;
            bool? boolAns = null;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                string prop = reader.GetString()!;
                reader.Read();
                switch (prop)
                {
                    case "file": file = reader.GetString(); break;
                    case "line": lineNo = reader.GetInt32(); break;
                    case "grammar": grammar = reader.GetString(); break;
                    case "test": testIdx = reader.GetInt32(); break;
                    case "answer":
                        if (reader.TokenType == JsonTokenType.True) boolAns = true;
                        else if (reader.TokenType == JsonTokenType.False) boolAns = false;
                        else reader.Skip();
                        break;
                    default: reader.Skip(); break;
                }
            }
            if (file is not null && grammar is not null && boolAns.HasValue)
                map[new SpecKey(file, lineNo, grammar, testIdx)] = boolAns.Value;
        }
        return map;
    }

    private static Dictionary<SpecKey, CaptureExpectation> LoadSpecCaptureOverrides()
    {
        var map = new Dictionary<SpecKey, CaptureExpectation>();
        string? dataDir = s_dataDir.Value;
        if (dataDir is null) return map;
        string path = Path.Combine(dataDir, "spec", "answers.jsonl");
        if (!File.Exists(path)) return map;

        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line) || line.IndexOf("\"captures.jsonl\"", StringComparison.Ordinal) < 0) continue;
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(line));
            string? file = null, grammar = null;
            int lineNo = 0, testIdx = 0;
            CaptureExpectation? capAns = null;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                string prop = reader.GetString()!;
                reader.Read();
                switch (prop)
                {
                    case "file": file = reader.GetString(); break;
                    case "line": lineNo = reader.GetInt32(); break;
                    case "grammar": grammar = reader.GetString(); break;
                    case "test": testIdx = reader.GetInt32(); break;
                    case "answer":
                        if (reader.TokenType == JsonTokenType.StartObject) capAns = ReadCaptureExpectation(ref reader);
                        else reader.Skip();
                        break;
                    default: reader.Skip(); break;
                }
            }
            if (file is not null && grammar is not null && capAns is not null)
                map[new SpecKey(file, lineNo, grammar, testIdx)] = capAns;
        }
        return map;
    }

    // ---- 1. All 17 Pattern Validity & Match Suites ----

    [Theory]
    [InlineData("hand-written.jsonl")]
    [InlineData("flags.jsonl")]
    [InlineData("generated.jsonl")]
    [InlineData("anchored-lists.jsonl")]
    [InlineData("empty-loops.jsonl")]
    [InlineData("line-terminators.jsonl")]
    [InlineData("word-boundaries.jsonl")]
    [InlineData("backreferences.jsonl")]
    [InlineData("lookarounds.jsonl")]
    [InlineData("case-folding.jsonl")]
    [InlineData("code-units.jsonl")]
    [InlineData("lone-surrogates.jsonl")]
    [InlineData("engine-faults.jsonl")]
    [InlineData("unicode-sets.jsonl")]
    [InlineData("start-searches.jsonl")]
    [InlineData("test262.jsonl")]
    [InlineData("test262-lone-surrogates.jsonl")]
    public void PatternAndMatchSuiteMatchesEcma262(string fileName)
    {
        string? dataDir = s_dataDir.Value;
        Assert.SkipUnless(dataDir is not null, "ecma262-regex-test-data not found (set REGINE_TEST_DATA or clone into repo root).");

        string fullPath = Path.Combine(dataDir, fileName);
        Assert.True(File.Exists(fullPath), $"Missing dataset file: {fullPath}");

        var specOverrides = s_specBoolOverrides.Value;
        string[] lines = File.ReadAllLines(fullPath);

        long totalValidChecks = 0;
        long totalMatchChecks = 0;
        long validityFailures = 0;
        long matchFailures = 0;
        long exceptionFailures = 0;
        var sampleFailures = new ConcurrentQueue<string>();

        void RecordFailure(ref long counter, string msg)
        {
            long c = Interlocked.Increment(ref counter);
            if (sampleFailures.Count < 40)
                sampleFailures.Enqueue(msg);
        }

        var defaultOpts = new RegExpOptions { MatchTimeout = TimeSpan.FromSeconds(5), UseCache = false };
        var noIlOpts = new RegExpOptions { DisableIlCompilation = true, MatchTimeout = TimeSpan.FromSeconds(5), UseCache = false };
        var microJitOpts = new RegExpOptions { ExecutionMode = RegExpExecutionMode.MicroJit, MatchTimeout = TimeSpan.FromSeconds(5), UseCache = false };
        bool alsoCheckAltModes = fileName is "hand-written.jsonl" or "start-searches.jsonl" or "anchored-lists.jsonl" or "backreferences.jsonl" or "lookarounds.jsonl";

        Parallel.For(0, lines.Length, idx =>
        {
            string line = lines[idx];
            if (string.IsNullOrWhiteSpace(line)) return;

            int lineNo = idx + 1;
            var rec = ParseMatchRecord(Encoding.UTF8.GetBytes(line));

            CheckGrammar("unicode", rec.Flags + "u", rec.ValidUnicode);
            CheckGrammar("legacy", rec.Flags, rec.ValidLegacy);
            if (rec.ValidUnicodeSets.HasValue)
                CheckGrammar("unicode_sets", rec.Flags + "v", rec.ValidUnicodeSets.Value);

            void CheckGrammar(string grammar, string flags, bool expectedValid)
            {
                Interlocked.Increment(ref totalValidChecks);
                RegExp? re = null;
                RegExp? reNoIl = null;
                RegExp? reMicroJit = null;
                try
                {
                    re = new RegExp(rec.Pattern, flags, defaultOpts);
                    if (alsoCheckAltModes)
                    {
                        reNoIl = new RegExp(rec.Pattern, flags, noIlOpts);
                        reMicroJit = new RegExp(rec.Pattern, flags, microJitOpts);
                    }
                }
                catch (RegExpSyntaxException)
                {
                    if (expectedValid)
                        RecordFailure(ref validityFailures, $"[{fileName}:{lineNo}] ({grammar}) REFUSED valid /{EscapeForLog(rec.Pattern)}/{flags}");
                    return;
                }
                catch (Exception ex)
                {
                    RecordFailure(ref exceptionFailures, $"[{fileName}:{lineNo}] ({grammar}) COMPILE THREW {ex.GetType().Name} on /{EscapeForLog(rec.Pattern)}/{flags}: {ex.Message}");
                    return;
                }

                if (!expectedValid)
                {
                    RecordFailure(ref validityFailures, $"[{fileName}:{lineNo}] ({grammar}) ACCEPTED invalid /{EscapeForLog(rec.Pattern)}/{flags}");
                    return;
                }

                if (rec.Tests is null || rec.Tests.Count == 0)
                    return;

                // Skip unstable V8 records without tests
                if (rec.Deviation == "unstable")
                    return;

                for (int t = 0; t < rec.Tests.Count; t++)
                {
                    var test = rec.Tests[t];
                    bool? expected = grammar switch
                    {
                        "unicode" => test.Unicode,
                        "legacy" => test.Legacy,
                        "unicode_sets" => test.UnicodeSets,
                        _ => null,
                    };
                    if (!expected.HasValue) continue;

                    if (rec.IsV8Deviation)
                    {
                        if (specOverrides.TryGetValue(new SpecKey(fileName, lineNo, grammar, t), out bool specAns))
                            expected = specAns;
                        else if (rec.Deviation is "ascii-case-folding" or "single-character-string-case")
                            continue; // Held on tc39/ecma262#4006 (lone GC property in /iv set op; omitted from spec/answers.jsonl)
                    }

                    Interlocked.Increment(ref totalMatchChecks);
                    try
                    {
                        bool actual = re.IsMatch(test.Text.AsSpan());
                        if (actual != expected.Value)
                        {
                            RecordFailure(ref matchFailures, $"[{fileName}:{lineNo}] ({grammar} t={t}) /{EscapeForLog(rec.Pattern)}/{flags} on \"{EscapeForLog(test.Text)}\": expected {expected.Value}, got {actual}");
                            break; // 1 failure sample per (pattern, grammar) keeps output readable
                        }

                        if (reNoIl is not null)
                        {
                            bool actualNoIl = reNoIl.IsMatch(test.Text.AsSpan());
                            if (actualNoIl != expected.Value)
                            {
                                RecordFailure(ref matchFailures, $"[{fileName}:{lineNo}] ({grammar} NoIl t={t}) /{EscapeForLog(rec.Pattern)}/{flags} on \"{EscapeForLog(test.Text)}\": expected {expected.Value}, got {actualNoIl}");
                                break;
                            }
                        }

                        if (reMicroJit is not null)
                        {
                            bool actualMj = reMicroJit.IsMatch(test.Text.AsSpan());
                            if (actualMj != expected.Value)
                            {
                                RecordFailure(ref matchFailures, $"[{fileName}:{lineNo}] ({grammar} MicroJit t={t}) /{EscapeForLog(rec.Pattern)}/{flags} on \"{EscapeForLog(test.Text)}\": expected {expected.Value}, got {actualMj}");
                                break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordFailure(ref exceptionFailures, $"[{fileName}:{lineNo}] ({grammar} t={t}) MATCH THREW {ex.GetType().Name} on /{EscapeForLog(rec.Pattern)}/{flags}: {ex.Message}");
                        break;
                    }
                }
            }
        });

        long totalFailures = validityFailures + matchFailures + exceptionFailures;
        if (totalFailures > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{fileName}: {totalFailures:N0} failure(s) (validity={validityFailures:N0}, match={matchFailures:N0}, exceptions={exceptionFailures:N0}) out of {totalValidChecks:N0} validity + {totalMatchChecks:N0} match checks:");
            foreach (string f in sampleFailures)
                sb.AppendLine("  " + f);
            Assert.Fail(sb.ToString());
        }
    }

    // ---- 2. Captures, Global MatchAll, Sticky, Replace, Split (308K tests) ----

    [Fact]
    public void CapturesReplaceSplitAndStickyMatchEcma262()
    {
        string? dataDir = s_dataDir.Value;
        Assert.SkipUnless(dataDir is not null, "ecma262-regex-test-data not found.");

        string fullPath = Path.Combine(dataDir, "captures.jsonl");
        Assert.True(File.Exists(fullPath), $"Missing dataset file: {fullPath}");

        var specOverrides = s_specCaptureOverrides.Value;
        string[] lines = File.ReadAllLines(fullPath);

        long totalChecks = 0;
        long totalFailures = 0;
        var sampleFailures = new ConcurrentQueue<string>();

        void Fail(string msg)
        {
            Interlocked.Increment(ref totalFailures);
            if (sampleFailures.Count < 40)
                sampleFailures.Enqueue(msg);
        }

        var opts = new RegExpOptions { MatchTimeout = TimeSpan.FromSeconds(5), UseCache = false };

        Parallel.For(0, lines.Length, idx =>
        {
            string line = lines[idx];
            if (string.IsNullOrWhiteSpace(line)) return;

            int lineNo = idx + 1;
            var rec = ParseCaptureRecord(Encoding.UTF8.GetBytes(line));

            if (rec.ValidUnicode) RunGrammar("unicode", rec.Flags + "u");
            if (rec.ValidLegacy) RunGrammar("legacy", rec.Flags);
            if (rec.ValidUnicodeSets == true) RunGrammar("unicode_sets", rec.Flags + "v");

            void RunGrammar(string grammar, string baseFlags)
            {
                RegExp reBase, reGlobal, reSticky;
                try
                {
                    reBase = new RegExp(rec.Pattern, baseFlags, opts);
                    reGlobal = new RegExp(rec.Pattern, baseFlags + "g", opts);
                    reSticky = new RegExp(rec.Pattern, baseFlags + "y", opts);
                }
                catch (Exception ex)
                {
                    Fail($"[captures:{lineNo}] ({grammar}) COMPILE FAILED /{EscapeForLog(rec.Pattern)}/{baseFlags}: {ex.Message}");
                    return;
                }

                for (int t = 0; t < rec.Tests.Count; t++)
                {
                    var test = rec.Tests[t];
                    if (test.Deviation == "unstable") continue;

                    CaptureExpectation? exp = grammar switch
                    {
                        "unicode" => test.Unicode,
                        "legacy" => test.Legacy,
                        "unicode_sets" => test.UnicodeSets,
                        _ => null,
                    };
                    if (exp is null) continue;

                    if (test.IsV8Deviation)
                    {
                        if (specOverrides.TryGetValue(new SpecKey("captures.jsonl", lineNo, grammar, t), out var specExp))
                            exp = specExp;
                        else if (test.Deviation is "ascii-case-folding" or "single-character-string-case")
                            continue; // Held on tc39/ecma262#4006
                    }

                    Interlocked.Increment(ref totalChecks);
                    try
                    {
                        // 1. exec (lastIndex=0)
                        var m = reBase.Exec(test.Text);
                        if (!MatchEquals(m, exp.Exec))
                        {
                            Fail($"[captures:{lineNo}] ({grammar} t={t} exec) /{EscapeForLog(rec.Pattern)}/{baseFlags} on \"{EscapeForLog(test.Text)}\": expected {FormatCaps(exp.Exec)}, got {FormatMatch(m)}");
                            return;
                        }

                        // 2. global matchAll (up to 20 matches)
                        var all = new List<RegExpMatch>();
                        reGlobal.LastIndex = 0;
                        int pos = 0;
                        bool uMode = reGlobal.Unicode || reGlobal.UnicodeSets;
                        while (all.Count < 20)
                        {
                            reGlobal.LastIndex = pos;
                            var gm = reGlobal.Exec(test.Text);
                            if (gm is null) break;
                            all.Add(gm);
                            if (gm.Length == 0)
                            {
                                int next = gm.End + 1;
                                if (uMode && gm.End + 1 < test.Text.Length && char.IsHighSurrogate(test.Text[gm.End]) && char.IsLowSurrogate(test.Text[gm.End + 1]))
                                    next = gm.End + 2;
                                pos = next;
                            }
                            else
                            {
                                pos = gm.End;
                            }
                        }
                        if (all.Count != exp.All.Count || !AllMatchesEqual(all, exp.All))
                        {
                            Fail($"[captures:{lineNo}] ({grammar} t={t} all) /{EscapeForLog(rec.Pattern)}/{baseFlags} on \"{EscapeForLog(test.Text)}\": expected {exp.All.Count} matches, got {all.Count}");
                            return;
                        }

                        // 3. sticky (lastIndex = 1 when text non-empty)
                        if (test.Text.Length > 0)
                        {
                            reSticky.LastIndex = 1;
                            var sm = reSticky.Exec(test.Text);
                            if (!MatchEquals(sm, exp.Sticky))
                            {
                                Fail($"[captures:{lineNo}] ({grammar} t={t} sticky@1) /{EscapeForLog(rec.Pattern)}/{baseFlags} on \"{EscapeForLog(test.Text)}\": expected {FormatCaps(exp.Sticky)}, got {FormatMatch(sm)}");
                                return;
                            }
                        }

                        // 4. replace (non-global) & replaceAll (global)
                        string rep = reBase.Replace(test.Text, CapturesReplaceTemplate);
                        if (rep != exp.Replace)
                        {
                            Fail($"[captures:{lineNo}] ({grammar} t={t} replace) /{EscapeForLog(rec.Pattern)}/{baseFlags} on \"{EscapeForLog(test.Text)}\": expected \"{EscapeForLog(exp.Replace)}\", got \"{EscapeForLog(rep)}\"");
                            return;
                        }
                        string repAll = reGlobal.Replace(test.Text, CapturesReplaceTemplate);
                        if (repAll != exp.ReplaceAll)
                        {
                            Fail($"[captures:{lineNo}] ({grammar} t={t} replaceAll) /{EscapeForLog(rec.Pattern)}/{baseFlags} on \"{EscapeForLog(test.Text)}\": expected \"{EscapeForLog(exp.ReplaceAll)}\", got \"{EscapeForLog(repAll)}\"");
                            return;
                        }

                        // 5. split & split(limit=3)
                        string[] sp = reBase.Split(test.Text);
                        if (!SplitEquals(sp, exp.Split))
                        {
                            Fail($"[captures:{lineNo}] ({grammar} t={t} split) /{EscapeForLog(rec.Pattern)}/{baseFlags} on \"{EscapeForLog(test.Text)}\": expected [{FormatSplit(exp.Split)}], got [{FormatSplit(sp)}]");
                            return;
                        }
                        string[] sp3 = reBase.Split(test.Text, 3);
                        if (!SplitEquals(sp3, exp.Split3))
                        {
                            Fail($"[captures:{lineNo}] ({grammar} t={t} split3) /{EscapeForLog(rec.Pattern)}/{baseFlags} on \"{EscapeForLog(test.Text)}\": expected [{FormatSplit(exp.Split3)}], got [{FormatSplit(sp3)}]");
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        Fail($"[captures:{lineNo}] ({grammar} t={t}) THREW {ex.GetType().Name} on /{EscapeForLog(rec.Pattern)}/{baseFlags}: {ex.Message}");
                        return;
                    }
                }
            }
        });

        if (totalFailures > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"captures.jsonl: {totalFailures:N0} failure(s) out of {totalChecks:N0} capture/replace/split checks:");
            foreach (string f in sampleFailures)
                sb.AppendLine("  " + f);
            Assert.Fail(sb.ToString());
        }
    }

    // ---- 3. Official TC39 Test262 exec() Calls (134,304 calls with lastIndex, g/y/d, named groups) ----

    [Fact]
    public void Test262ExecCallsMatchEcma262()
    {
        string? dataDir = s_dataDir.Value;
        Assert.SkipUnless(dataDir is not null, "ecma262-regex-test-data not found.");

        string fullPath = Path.Combine(dataDir, "exec", "test262.jsonl");
        Assert.True(File.Exists(fullPath), $"Missing dataset file: {fullPath}");

        string[] lines = File.ReadAllLines(fullPath);
        long totalCalls = 0;
        long totalFailures = 0;
        var sampleFailures = new ConcurrentQueue<string>();

        void Fail(string msg)
        {
            Interlocked.Increment(ref totalFailures);
            if (sampleFailures.Count < 40)
                sampleFailures.Enqueue(msg);
        }

        var opts = new RegExpOptions { MatchTimeout = TimeSpan.FromSeconds(5), UseCache = false };

        Parallel.For(0, lines.Length, idx =>
        {
            string line = lines[idx];
            if (string.IsNullOrWhiteSpace(line)) return;

            int lineNo = idx + 1;
            var rec = ParseExecRecord(Encoding.UTF8.GetBytes(line));

            RegExp re;
            try
            {
                re = new RegExp(rec.Pattern, rec.Flags, opts);
            }
            catch (Exception ex)
            {
                Fail($"[exec/test262:{lineNo}] COMPILE FAILED /{EscapeForLog(rec.Pattern)}/{rec.Flags}: {ex.Message}");
                return;
            }

            bool stateful = re.Global || re.Sticky;
            for (int t = 0; t < rec.Tests.Count; t++)
            {
                var call = rec.Tests[t];
                Interlocked.Increment(ref totalCalls);

                int clampedLi = call.LastIndex > int.MaxValue ? int.MaxValue : (int)call.LastIndex;
                re.LastIndex = clampedLi;

                RegExpMatch? m;
                try
                {
                    m = re.Exec(call.Text);
                }
                catch (Exception ex)
                {
                    Fail($"[exec/test262:{lineNo}] (t={t}) THREW {ex.GetType().Name} /{EscapeForLog(rec.Pattern)}/{rec.Flags}: {ex.Message}");
                    return;
                }

                if (call.Answer is null)
                {
                    if (m is not null)
                    {
                        Fail($"[exec/test262:{lineNo}] (t={t}) /{EscapeForLog(rec.Pattern)}/{rec.Flags} li={clampedLi} on \"{EscapeForLog(call.Text)}\": expected null, got {FormatMatch(m)}");
                        return;
                    }
                    if (stateful && re.LastIndex != 0)
                    {
                        Fail($"[exec/test262:{lineNo}] (t={t}) /{EscapeForLog(rec.Pattern)}/{rec.Flags}: expected lastIndex=0 after miss, got {re.LastIndex}");
                        return;
                    }
                    continue;
                }

                if (!MatchEquals(m, call.Answer.Captures))
                {
                    Fail($"[exec/test262:{lineNo}] (t={t}) /{EscapeForLog(rec.Pattern)}/{rec.Flags} li={clampedLi} on \"{EscapeForLog(call.Text)}\": expected {FormatCaps(call.Answer.Captures)}, got {FormatMatch(m)}");
                    return;
                }

                if (stateful && call.Answer.LastIndex.HasValue && re.LastIndex != call.Answer.LastIndex.Value)
                {
                    Fail($"[exec/test262:{lineNo}] (t={t}) /{EscapeForLog(rec.Pattern)}/{rec.Flags}: expected lastIndex={call.Answer.LastIndex.Value}, got {re.LastIndex}");
                    return;
                }

                if (call.Answer.Groups is not null)
                {
                    var actualGroups = m!.Groups;
                    if (actualGroups is null)
                    {
                        Fail($"[exec/test262:{lineNo}] (t={t}) /{EscapeForLog(rec.Pattern)}/{rec.Flags}: expected named groups, got null");
                        return;
                    }
                    foreach (var kvp in call.Answer.Groups)
                    {
                        if (!actualGroups.TryGetValue(kvp.Key, out string? actualVal))
                        {
                            Fail($"[exec/test262:{lineNo}] (t={t}) /{EscapeForLog(rec.Pattern)}/{rec.Flags}: missing named group '{kvp.Key}'");
                            return;
                        }
                        string? expectedVal = kvp.Value is { } span ? call.Text.Substring(span.Start, span.End - span.Start) : null;
                        if (actualVal != expectedVal)
                        {
                            Fail($"[exec/test262:{lineNo}] (t={t}) /{EscapeForLog(rec.Pattern)}/{rec.Flags}: named group '{kvp.Key}' expected '{expectedVal ?? "<null>"}', got '{actualVal ?? "<null>"}'");
                            return;
                        }
                    }
                }
            }
        });

        if (totalFailures > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"exec/test262.jsonl: {totalFailures:N0} failure(s) out of {totalCalls:N0} exec() calls:");
            foreach (string f in sampleFailures)
                sb.AppendLine("  " + f);
            Assert.Fail(sb.ToString());
        }
    }

    // ---- Lightweight Record Models & Zero-DOM Stream Parsers ----

    private readonly record struct IntPair(int Start, int End);

    private sealed class MatchRecord
    {
        public string Pattern = "";
        public string Flags = "";
        public bool ValidUnicode;
        public bool ValidLegacy;
        public bool? ValidUnicodeSets;
        public bool IsV8Deviation;
        public string? Deviation;
        public List<MatchTestItem>? Tests;
    }

    private sealed class MatchTestItem
    {
        public string Text = "";
        public bool? Unicode;
        public bool? Legacy;
        public bool? UnicodeSets;
    }

    private sealed class CaptureRecord
    {
        public string Pattern = "";
        public string Flags = "";
        public bool ValidUnicode;
        public bool ValidLegacy;
        public bool? ValidUnicodeSets;
        public List<CaptureTestItem> Tests = [];
    }

    private sealed class CaptureTestItem
    {
        public string Text = "";
        public bool IsV8Deviation;
        public string? Deviation;
        public CaptureExpectation? Unicode;
        public CaptureExpectation? Legacy;
        public CaptureExpectation? UnicodeSets;
    }

    private sealed class CaptureExpectation
    {
        public IntPair?[]? Exec;
        public List<IntPair?[]> All = [];
        public IntPair?[]? Sticky;
        public string Replace = "";
        public string ReplaceAll = "";
        public string?[] Split = [];
        public string?[] Split3 = [];
    }

    private sealed class ExecRecord
    {
        public string Pattern = "";
        public string Flags = "";
        public List<ExecTestItem> Tests = [];
    }

    private sealed class ExecTestItem
    {
        public string Text = "";
        public double LastIndex;
        public ExecAnswer? Answer;
    }

    private sealed class ExecAnswer
    {
        public IntPair?[] Captures = [];
        public Dictionary<string, IntPair?>? Groups;
        public int? LastIndex;
    }

    private static MatchRecord ParseMatchRecord(ReadOnlySpan<byte> utf8)
    {
        var rec = new MatchRecord();
        var r = new Utf8JsonReader(utf8);
        r.Read(); // StartObject
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            string prop = r.GetString()!;
            r.Read();
            switch (prop)
            {
                case "pattern": rec.Pattern = ReadRawJsonString(ref r); break;
                case "flags": rec.Flags = r.GetString()!; break;
                case "v8_deviation": rec.IsV8Deviation = r.GetBoolean(); break;
                case "deviation": rec.Deviation = r.GetString(); break;
                case "valid":
                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                    {
                        string g = r.GetString()!;
                        r.Read();
                        bool v = r.GetBoolean();
                        if (g == "unicode") rec.ValidUnicode = v;
                        else if (g == "legacy") rec.ValidLegacy = v;
                        else if (g == "unicode_sets") rec.ValidUnicodeSets = v;
                    }
                    break;
                case "tests":
                    rec.Tests = new List<MatchTestItem>();
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                    {
                        var item = new MatchTestItem();
                        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                        {
                            string tp = r.GetString()!;
                            r.Read();
                            switch (tp)
                            {
                                case "text": item.Text = ReadRawJsonString(ref r); break;
                                case "unicode": item.Unicode = r.GetBoolean(); break;
                                case "legacy": item.Legacy = r.GetBoolean(); break;
                                case "unicode_sets": item.UnicodeSets = r.GetBoolean(); break;
                                default: r.Skip(); break;
                            }
                        }
                        rec.Tests.Add(item);
                    }
                    break;
                default:
                    r.Skip();
                    break;
            }
        }
        return rec;
    }

    private static CaptureRecord ParseCaptureRecord(ReadOnlySpan<byte> utf8)
    {
        var rec = new CaptureRecord();
        var r = new Utf8JsonReader(utf8);
        r.Read(); // StartObject
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            string prop = r.GetString()!;
            r.Read();
            switch (prop)
            {
                case "pattern": rec.Pattern = ReadRawJsonString(ref r); break;
                case "flags": rec.Flags = r.GetString()!; break;
                case "valid":
                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                    {
                        string g = r.GetString()!;
                        r.Read();
                        bool v = r.GetBoolean();
                        if (g == "unicode") rec.ValidUnicode = v;
                        else if (g == "legacy") rec.ValidLegacy = v;
                        else if (g == "unicode_sets") rec.ValidUnicodeSets = v;
                    }
                    break;
                case "tests":
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                    {
                        var item = new CaptureTestItem();
                        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                        {
                            string tp = r.GetString()!;
                            r.Read();
                            switch (tp)
                            {
                                case "text": item.Text = ReadRawJsonString(ref r); break;
                                case "v8_deviation": item.IsV8Deviation = r.GetBoolean(); break;
                                case "deviation": item.Deviation = r.GetString(); break;
                                case "unicode": item.Unicode = r.TokenType == JsonTokenType.StartObject ? ReadCaptureExpectation(ref r) : null; break;
                                case "legacy": item.Legacy = r.TokenType == JsonTokenType.StartObject ? ReadCaptureExpectation(ref r) : null; break;
                                case "unicode_sets": item.UnicodeSets = r.TokenType == JsonTokenType.StartObject ? ReadCaptureExpectation(ref r) : null; break;
                                default: r.Skip(); break;
                            }
                        }
                        rec.Tests.Add(item);
                    }
                    break;
                default:
                    r.Skip();
                    break;
            }
        }
        return rec;
    }

    private static CaptureExpectation ReadCaptureExpectation(ref Utf8JsonReader r)
    {
        var exp = new CaptureExpectation();
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            string prop = r.GetString()!;
            r.Read();
            switch (prop)
            {
                case "exec": exp.Exec = ReadCaptureArrayOrNull(ref r); break;
                case "sticky": exp.Sticky = ReadCaptureArrayOrNull(ref r); break;
                case "all":
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                    {
                        var arr = ReadCaptureArrayOrNull(ref r);
                        if (arr is not null) exp.All.Add(arr);
                    }
                    break;
                case "replace": exp.Replace = ReadRawJsonString(ref r); break;
                case "replaceAll": exp.ReplaceAll = ReadRawJsonString(ref r); break;
                case "split": exp.Split = ReadStringArray(ref r); break;
                case "split3": exp.Split3 = ReadStringArray(ref r); break;
                default: r.Skip(); break;
            }
        }
        return exp;
    }

    private static ExecRecord ParseExecRecord(ReadOnlySpan<byte> utf8)
    {
        var rec = new ExecRecord();
        var r = new Utf8JsonReader(utf8);
        r.Read(); // StartObject
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            string prop = r.GetString()!;
            r.Read();
            switch (prop)
            {
                case "pattern": rec.Pattern = ReadRawJsonString(ref r); break;
                case "flags": rec.Flags = r.GetString()!; break;
                case "tests":
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                    {
                        var item = new ExecTestItem();
                        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                        {
                            string tp = r.GetString()!;
                            r.Read();
                            switch (tp)
                            {
                                case "text": item.Text = ReadRawJsonString(ref r); break;
                                case "lastIndex": item.LastIndex = r.GetDouble(); break;
                                case "answer":
                                    if (r.TokenType == JsonTokenType.Null) { item.Answer = null; break; }
                                    var ans = new ExecAnswer();
                                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                                    {
                                        string ap = r.GetString()!;
                                        r.Read();
                                        switch (ap)
                                        {
                                            case "captures": ans.Captures = ReadCaptureArrayOrNull(ref r) ?? []; break;
                                            case "lastIndex": ans.LastIndex = r.GetInt32(); break;
                                            case "groups":
                                                if (r.TokenType == JsonTokenType.StartObject)
                                                {
                                                    ans.Groups = new Dictionary<string, IntPair?>(StringComparer.Ordinal);
                                                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                                                    {
                                                        string gk = ReadRawJsonString(ref r);
                                                        r.Read();
                                                        ans.Groups[gk] = ReadIntPairOrNull(ref r);
                                                    }
                                                }
                                                break;
                                            default: r.Skip(); break;
                                        }
                                    }
                                    item.Answer = ans;
                                    break;
                                default: r.Skip(); break;
                            }
                        }
                        rec.Tests.Add(item);
                    }
                    break;
                default:
                    r.Skip();
                    break;
            }
        }
        return rec;
    }

    private static IntPair?[]? ReadCaptureArrayOrNull(ref Utf8JsonReader r)
    {
        if (r.TokenType == JsonTokenType.Null) return null;
        var list = new List<IntPair?>();
        while (r.Read() && r.TokenType != JsonTokenType.EndArray)
            list.Add(ReadIntPairOrNull(ref r));
        return list.ToArray();
    }

    private static IntPair? ReadIntPairOrNull(ref Utf8JsonReader r)
    {
        if (r.TokenType == JsonTokenType.Null) return null;
        r.Read(); int s = r.GetInt32();
        r.Read(); int e = r.GetInt32();
        r.Read(); // EndArray
        return new IntPair(s, e);
    }

    private static string?[] ReadStringArray(ref Utf8JsonReader r)
    {
        var list = new List<string?>();
        while (r.Read() && r.TokenType != JsonTokenType.EndArray)
            list.Add(r.TokenType == JsonTokenType.Null ? null : ReadRawJsonString(ref r));
        return list.ToArray();
    }

    // ---- Comparison & Formatting Helpers ----

    private static bool MatchEquals(RegExpMatch? actual, IntPair?[]? expected)
    {
        if (expected is null) return actual is null;
        if (actual is null || actual.GroupCount != expected.Length) return false;
        for (int g = 0; g < expected.Length; g++)
        {
            var grp = actual[g];
            if (expected[g] is { } p)
            {
                if (!grp.Success || grp.Index != p.Start || grp.End != p.End) return false;
            }
            else
            {
                if (grp.Success) return false;
            }
        }
        return true;
    }

    private static bool AllMatchesEqual(List<RegExpMatch> actual, List<IntPair?[]> expected)
    {
        for (int i = 0; i < actual.Count; i++)
            if (!MatchEquals(actual[i], expected[i])) return false;
        return true;
    }

    private static bool SplitEquals(string?[] actual, string?[] expected)
    {
        if (actual.Length != expected.Length) return false;
        for (int i = 0; i < actual.Length; i++)
            if (actual[i] != expected[i]) return false;
        return true;
    }

    private static string FormatCaps(IntPair?[]? caps) =>
        caps is null ? "null" : "[" + string.Join(", ", caps.Select(c => c is { } p ? $"[{p.Start},{p.End}]" : "null")) + "]";

    private static string FormatMatch(RegExpMatch? m)
    {
        if (m is null) return "null";
        var parts = new string[m.GroupCount];
        for (int i = 0; i < m.GroupCount; i++)
        {
            var g = m[i];
            parts[i] = g.Success ? $"[{g.Index},{g.End}]" : "null";
        }
        return "[" + string.Join(", ", parts) + "]";
    }

    private static string FormatSplit(string?[] arr) =>
        string.Join(", ", arr.Select(s => s is null ? "null" : "\"" + EscapeForLog(s) + "\""));

    private static string EscapeForLog(string s)
    {
        var sb = new StringBuilder(s.Length);
        int limit = Math.Min(s.Length, 80);
        for (int i = 0; i < limit; i++)
        {
            char c = s[i];
            if (c >= 0x20 && c < 0x7F && c != '\\' && c != '"') sb.Append(c);
            else sb.Append($"\\u{(int)c:x4}");
        }
        if (s.Length > limit) sb.Append("...");
        return sb.ToString();
    }
}
