using System.Numerics;
using System.Text;
using System.Text.Json;
using KScript.Runtime;
using Xunit.Abstractions;

namespace KScript.Tests;

/// <summary>
/// KScript's JSON against the standard. The parsing cases of JSONTestSuite (TestData/JSONTestSuite, MIT, from
/// https://github.com/nst/JSONTestSuite at 1ef36fa) must be read as the suite says: every y_ case accepted, every n_
/// case refused, and an i_ case either way without failing or hanging. Each case is also read inside a document long
/// enough for the fast reader (see PlainJsonReader), which must give exactly what the ordinary reader gives whenever it
/// takes a document on. And what KScript writes must be JSON that reads back as the value written.
/// </summary>
public class JsonConformanceTests(ITestOutputHelper output)
{
    private static readonly string Corpus = Path.Combine(Conventions.CliConventionTests.RepoRoot(), "KScript.Tests", "TestData", "JSONTestSuite");

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    // Padding the fast reader can take: printable ASCII, no backslash, rows of the same shape and short repeated arrays.
    private const string PadRow = """{"id":12,"name":"pad","tags":[1,2],"ok":true,"none":null,"x":-0.5e1}""";

    private static readonly string Pad = string.Join(',', Enumerable.Repeat(PadRow, 4096 / PadRow.Length + 1));

    // The fast reader splits rows between threads from 1 MB; the padded cases lower that to RowsFrom, so every case is
    // read through the split without reading a megabyte for each (which took most of ten seconds on a CI runner).
    private const int RowsFrom = 16 * 1024;

    // Long enough to be split at RowsFrom, and still far longer than the plain padding.
    private static readonly string ManyPadRows = string.Join(',', Enumerable.Repeat(PadRow, 4 * RowsFrom / PadRow.Length + 1));

    private sealed record Case(string Name, char Kind, byte[] Bytes);

    private static IEnumerable<Case> Cases(char kind) =>
        Directory.GetFiles(Corpus, kind + "_*.json")
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => new Case(Path.GetFileName(f), kind, File.ReadAllBytes(f)));

    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>The case as text, or null when its bytes are not UTF-8.</summary>
    private static string Text(Case c)
    {
        try
        {
            return StrictUtf8.GetString(c.Bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>What the strict reader made of the text: accepted or not, with any exception that was not a refusal.</summary>
    private sealed record Reading(bool Accepted, object Value, Exception Crash, bool FastPath);

    private static Reading ReadStrict(string text)
    {
        var run = Task.Run(() =>
        {
            bool fast = false;
            try
            {
                fast = Values.TryReadPlainJson(text, out object plain, RowsFrom);
                if (fast)
                {
                    // The fast reader took it on: the ordinary reader must agree, value for value.
                    bool ordinary = Values.TryReadOrdinaryStrictJson(text, out object ordinaryValue);
                    if (!ordinary) return new Reading(true, plain, new InvalidOperationException("The fast reader accepted what the ordinary reader refuses."), true);
                    if (!Same(plain, ordinaryValue, out string where))
                        return new Reading(true, plain, new InvalidOperationException("The fast reader differs from the ordinary reader at " + where), true);
                }
                bool accepted = Values.TryReadStrictJson(text, out object value);
                return new Reading(accepted, value, null, fast);
            }
            catch (Exception ex)
            {
                return new Reading(false, null, ex, fast);
            }
        });
        if (!run.Wait(Patience)) return new Reading(false, null, new TimeoutException(), false);
        return run.Result;
    }

    /// <summary>KScript's own reading (comments and trailing commas allowed), which may refuse only with its own error.</summary>
    private static Exception ReadLoosely(string text, out object value)
    {
        object read = null;
        var run = Task.Run(() => Xunit.Record.Exception(() => read = Values.ParseJson(text)));
        if (!run.Wait(Patience))
        {
            value = null;
            return new TimeoutException();
        }
        value = read;
        return run.Result;
    }

    private static bool Eligible(string text) =>
        text.Length >= 4096 && text[0] is '[' or '{' && !text.Contains('\\') && !text.AsSpan().ContainsAnyExceptInRange(' ', '~');

    /// <summary>The case inside longer documents, each still valid exactly when the case is.</summary>
    private static IEnumerable<(string Name, string Text)> Padded(string text)
    {
        yield return ("first", "[" + text + "," + Pad + "]");
        yield return ("last", "[" + Pad + "," + text + "]");
        yield return ("field", "{\"pad\":[" + Pad + "],\"case\":" + text + "}");
        yield return ("rows", "[" + ManyPadRows + "," + text + "]");
    }

    private sealed class Tally
    {
        public int Cases, NotUtf8, Padded, Eligible, FastPath;
        public readonly List<string> Failures = new List<string>();
        // Plain enough for the fast reader, yet left to the ordinary reader.
        public readonly List<string> Declined = new List<string>();
    }

    private static Tally Run(char kind)
    {
        var tally = new Tally();
        foreach (Case c in Cases(kind))
        {
            tally.Cases++;
            string text = Text(c);
            if (text == null)
            {
                tally.NotUtf8++;
                if (kind == 'y') tally.Failures.Add(c.Name + ": not UTF-8");
                // Read as a file is read, each bad byte becoming U+FFFD: still never JSON the suite accepts.
                text = Encoding.UTF8.GetString(c.Bytes);
            }
            Check(c.Name, kind, text, tally);
            Exception loose = ReadLoosely(text, out object looseValue);
            if (loose is not (null or KScriptException)) tally.Failures.Add(c.Name + ": loose reading failed with " + loose.GetType().Name);
            if (kind == 'y')
            {
                if (loose != null) tally.Failures.Add(c.Name + ": loose reading refused it");
                else if (Values.TryReadStrictJson(text, out object strict) && !Same(strict, looseValue, out string where))
                    tally.Failures.Add(c.Name + ": loose reading differs at " + where);
            }
            foreach (var (how, padded) in Padded(text))
            {
                tally.Padded++;
                bool eligible = Eligible(padded);
                if (eligible) tally.Eligible++;
                if (!Check(c.Name + " (" + how + ")", kind, padded, tally) && eligible) tally.Declined.Add(c.Name + " (" + how + ")");
            }
        }
        return tally;
    }

    private void Report(char kind, Tally tally)
    {
        output.WriteLine($"{kind}_: {tally.Cases} cases ({tally.NotUtf8} not UTF-8), {tally.Padded} padded, {tally.Eligible} plain enough for the fast reader, {tally.FastPath} read by it");
        if (kind != 'n' && tally.Declined.Count > 0) output.WriteLine("Left to the ordinary reader: " + string.Join(", ", tally.Declined));
    }

    /// <summary>Checks one text, giving whether the fast reader read it.</summary>
    private static bool Check(string name, char kind, string text, Tally tally)
    {
        Reading reading = ReadStrict(text);
        if (reading.FastPath) tally.FastPath++;
        if (reading.Crash != null)
        {
            tally.Failures.Add(name + ": " + reading.Crash.GetType().Name + " " + reading.Crash.Message);
            return reading.FastPath;
        }
        if (kind == 'y' && !reading.Accepted) tally.Failures.Add(name + ": refused");
        if (kind == 'n' && reading.Accepted) tally.Failures.Add(name + ": accepted");
        // Writing what was read must give JSON that reads back as the same value.
        if (reading.Accepted)
        {
            string written = Values.ToJson(reading.Value);
            if (!IsJson(written)) tally.Failures.Add(name + ": wrote invalid JSON");
            else if (!Values.TryReadStrictJson(written, out object again) || !Same(reading.Value, again, out _, writtenBack: true))
                tally.Failures.Add(name + ": written JSON reads back differently");
        }
        return reading.FastPath;
    }

    [Fact]
    public void AcceptsEveryCaseTheSuiteAccepts()
    {
        Tally tally = Run('y');
        Report('y', tally);
        Assert.True(tally.Failures.Count == 0, string.Join("\n", tally.Failures));
        Assert.Equal(Directory.GetFiles(Corpus, "y_*.json").Length, tally.Cases);
        Assert.Equal(0, tally.NotUtf8);
        // Every padded case the fast reader may take, it takes: a valid document never falls through to the ordinary reader.
        Assert.True(tally.Eligible > tally.Cases, $"{tally.Eligible} padded cases were plain");
        Assert.Equal(tally.Eligible, tally.FastPath);
    }

    [Fact]
    public void RefusesEveryCaseTheSuiteRefuses()
    {
        Tally tally = Run('n');
        Report('n', tally);
        Assert.True(tally.Failures.Count == 0, string.Join("\n", tally.Failures));
        Assert.True(tally.Eligible > tally.Cases / 2, $"{tally.Eligible} padded cases were plain");
    }

    [Fact]
    public void ReadsOrRefusesTheOpenCasesWithoutFailing()
    {
        Tally tally = Run('i');
        Report('i', tally);
        Assert.True(tally.Failures.Count == 0, string.Join("\n", tally.Failures));
    }

    [Theory]
    [InlineData("[1.0]")]
    [InlineData("[-0]")]
    [InlineData("[-0.0]")]
    [InlineData("[0e0, 0E+0, 0e-0, 1E400, -1e-400, 123.456e-789]")]
    [InlineData("[1e15, 1e16, 9007199254740991, 9007199254740992, 9007199254740993, -9007199254740993]")]
    [InlineData("[123456789012345, 1234567890123456, 12345678901234567890123]")]
    [InlineData("[{\"a\":1,\"a\":2}, {\"a\":3,\"b\":4,\"a\":5}]")]
    [InlineData("[{\"id\":1,\"name\":\"a\"},{\"id\":2,\"name\":\"b\"},{\"name\":\"c\",\"id\":3},{\"id\":4}]")]
    [InlineData("[[1,2],[1,2],[1,2,3],[1,2]]")]
    [InlineData("{\"tags\":[1,2],\"more\":[1,2],\"x\":{\"tags\":[1,2]}}")]
    [InlineData("[\"},{\", \"],[\", \"\", \" \", \"~\"]")]
    [InlineData("[true , false , null ,{ } ,[ ] ]")]
    public void TheFastReaderReadsAsTheOrdinaryReaderDoes(string text)
    {
        foreach (var (how, padded) in Padded(text))
        {
            Reading reading = ReadStrict(padded);
            Assert.True(reading.Crash == null, how + ": " + reading.Crash?.Message);
            Assert.True(reading.Accepted, how);
            Assert.True(reading.FastPath, how);
        }
    }

    [Theory]
    [InlineData("[01]")]
    [InlineData("[-]")]
    [InlineData("[1.]")]
    [InlineData("[.5]")]
    [InlineData("[1e]")]
    [InlineData("[+1]")]
    [InlineData("[1,]")]
    [InlineData("{\"a\":1,}")]
    [InlineData("{\"a\" 1}")]
    [InlineData("{\"a\":1 \"b\":2}")]
    [InlineData("[nulll]")]
    [InlineData("[tru]")]
    [InlineData("[\"open]")]
    [InlineData("{\"id\":1,\"name\":}")]
    [InlineData("[1] [2]")]
    public void TheFastReaderRefusesWhatTheOrdinaryReaderRefuses(string text)
    {
        foreach (var (how, padded) in Padded(text))
        {
            Reading reading = ReadStrict(padded);
            Assert.True(reading.Crash == null, how + ": " + reading.Crash?.Message);
            Assert.False(reading.Accepted, how);
            Assert.False(Values.TryReadOrdinaryStrictJson(padded, out _), how);
        }
    }

    [Fact]
    public void FastAndOrdinaryReadersAgreeNestedToTheLimit()
    {
        foreach (int depth in new[] { 62, 63, 64, 65, 100 })
        {
            string nested = new string('[', depth) + "1" + new string(']', depth);
            string text = nested + new string(' ', 4096);
            bool fast = Values.TryReadPlainJson(text, out object plain);
            bool ordinary = Values.TryReadOrdinaryStrictJson(text, out object ordinaryValue);
            if (fast)
            {
                Assert.True(ordinary, $"depth {depth}");
                Assert.True(Same(plain, ordinaryValue, out string where), where);
            }
            Assert.Equal(ordinary, Values.TryReadStrictJson(text, out _));
        }
    }

    // A spread of values KScript can hold, each of which must be written as JSON that reads back as itself.
    public static IEnumerable<object[]> Written()
    {
        string control = new string(Enumerable.Range(0, 32).Select(i => (char)i).ToArray()) + "\u007f";
        string astral = "\U0001F600 \U0001D11E \U00010000 \U0010FFFF";
        string longText = string.Concat(Enumerable.Repeat("plain text, quotes \" and slashes \\ / ", 200));
        string longPlain = new string('a', 5000);
        var values = new (string Name, object Value)[]
        {
            ("null", null),
            ("true", true),
            ("empty text", ""),
            ("empty list", new List<object>()),
            ("empty map", new ScriptMap()),
            ("nested empties", List(new List<object>(), new ScriptMap(), List(List(List())))),
            ("quotes and backslashes", "\"quoted\" \\back\\slash\\ /solidus/ \\u0041"),
            ("control characters", control),
            ("line and paragraph separators", "a\u2028b\u2029c"),
            ("accents and scripts", "héllo wörld ñ 日本語 العربية Ελληνικά"),
            ("astral characters", astral),
            ("byte order mark and non-characters", "\uFEFF\uFFFE\uFFFF"),
            ("long text that needs escaping", longText),
            ("long plain text", longPlain),
            ("long astral text", string.Concat(Enumerable.Repeat(astral, 600))),
            ("numbers", List(0d, 1d, -1d, 0.5, -0.25, 0.1, 1.0 / 3, 123456.789, -98765.4321e-10)),
            ("small numbers", List(double.Epsilon, -double.Epsilon, 1e-300, 2.2250738585072014e-308)),
            ("large numbers", List(1e15, 1e16, 1e21, 1e300, double.MaxValue, -double.MaxValue, 9007199254740991d, 9007199254740992d, 18014398509481984d)),
            ("whole numbers past 2 to the 53", List(BigInteger.Parse("9007199254740993"), BigInteger.Parse("-123456789012345678901234567890"), BigInteger.Pow(10, 400))),
            ("map with awkward keys", Map(("", 1d), ("a\"b", 2d), ("\\", 3d), ("\n\t", 4d), ("\U0001F600", 5d), ("\u0000", 6d))),
            ("nested", Map(("list", List(1d, List(2d, Map(("deep", List(Map(("x", "y")))))))), ("map", Map(("a", Map(("b", Map(("c", null))))))))),
            ("rows", Enumerable.Range(0, 300).Select(i => (object)Map(("id", (double)i), ("name", "row " + i), ("tags", List("a", "b")), ("score", i / 7d))).ToList()),
            ("rows with escapes", Enumerable.Range(0, 300).Select(i => (object)Map(("id", (double)i), ("text", "line\n\"" + i + "\""))).ToList()),
            ("deep", Enumerable.Range(0, 60).Aggregate((object)1d, (inner, _) => List(inner))),
        };
        return values.Select(v => new object[] { v.Name, v.Value });
    }

    [Theory]
    [MemberData(nameof(Written))]
    public void WritesJsonThatReadsBackAsTheValue(string name, object value)
    {
        foreach (string json in new[] { Values.ToJson(value), Values.ToJson(value, indented: true), JsonText.Pretty(value) })
        {
            Assert.True(IsJson(json), name);
            Assert.True(Values.TryReadStrictJson(json, out object read), name);
            Assert.True(Same(value, read, out string where, writtenBack: true), name + " at " + where + " in " + json[..Math.Min(json.Length, 300)]);
            Assert.True(Same(value, Values.ParseJson(json), out where, writtenBack: true), name + " at " + where);
            // The fast and ordinary readers agree on it too.
            if (Values.TryReadPlainJson(json, out object plain))
                Assert.True(Same(read, plain, out where), name + " at " + where);
        }
    }

    [Theory]
    [InlineData("D800")]
    [InlineData("DFFF")]
    [InlineData("0061 DC00 D800 0062")]
    public void WritesJsonForTextWithLoneSurrogates(string codeUnits)
    {
        string text = new string(codeUnits.Split(' ').Select(u => (char)Convert.ToInt32(u, 16)).ToArray());
        // A string holding half a surrogate pair is not Unicode text, but writing it must still give valid JSON (or refuse it).
        Exception error = Xunit.Record.Exception(() =>
        {
            string json = Values.ToJson(text);
            Assert.True(IsJson(json));
            Assert.True(IsJson(Values.ToJson(List(text, Map((text, text))))));
        });
        Assert.True(error is null or KScriptException or ArgumentException, error?.GetType().Name);
    }

    private static bool IsJson(string text)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static List<object> List(params object[] items) => items.ToList();

    private static ScriptMap Map(params (string Key, object Value)[] pairs)
    {
        var map = new ScriptMap();
        foreach (var (key, value) in pairs) map[key] = value;
        return map;
    }

    /// <summary>
    /// The same value: same shape, keys in the same order, numbers to the bit. A value written and read back may lose
    /// the sign of a whole zero (-0 is written 0), an infinity (written null), and whether a whole number past 2 to the
    /// 53 is a double or a big whole number; nothing else.
    /// </summary>
    private static bool Same(object a, object b, out string where, bool writtenBack = false, string at = "$")
    {
        where = at;
        switch (a)
        {
            case null: return b == null;
            // JSON has no infinity: an overflowing number is read as one and written as null.
            case double x when writtenBack && double.IsInfinity(x): return b == null;
            case double x when b is double y:
                return BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y) || (writtenBack && x == 0 && y == 0);
            // A whole double past 2 to the 53 is written digit for digit, and those digits read as a big whole number.
            case double x when writtenBack && b is BigInteger y: return Math.Abs(x) >= WholeNumbers.SafeLimit && new BigInteger(x) == y;
            case BigInteger x when b is BigInteger y: return x == y;
            case string x when b is string y: return string.Equals(x, y, StringComparison.Ordinal);
            case bool x when b is bool y: return x == y;
            case List<object> x when b is List<object> y:
                if (x.Count != y.Count) return false;
                for (int i = 0; i < x.Count; i++)
                    if (!Same(x[i], y[i], out where, writtenBack, at + "[" + i + "]")) return false;
                return true;
            case ScriptMap x when b is ScriptMap y:
            {
                if (x.Count != y.Count) return false;
                var left = x.ToList();
                var right = y.ToList();
                for (int i = 0; i < left.Count; i++)
                {
                    if (!string.Equals(left[i].Key, right[i].Key, StringComparison.Ordinal))
                    {
                        where = at + " key " + i;
                        return false;
                    }
                    if (!Same(left[i].Value, right[i].Value, out where, writtenBack, at + "." + left[i].Key)) return false;
                }
                return true;
            }
            default: return false;
        }
    }
}
