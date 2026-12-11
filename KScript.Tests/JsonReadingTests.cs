using System.Text.Json;
using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// JSON text is read straight into lists and maps (see Values.ParseJson): what it gives, and the errors it raises,
/// must be what reading it into a document first gave.
/// </summary>
public class JsonReadingTests
{
    private static readonly JsonDocumentOptions Options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // The way it was read before: a document, then its values.
    private static object ByDocument(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, Options);
            return Values.FromJson(doc.RootElement);
        }
        catch (JsonException ex)
        {
            throw new KScriptException($"Not valid JSON: {ex.Message}", ErrorTypes.Json);
        }
    }

    [Theory]
    [InlineData("{\"a\": 1, \"b\": [true, false, null, \"x\\u00e9\"], \"c\": {\"d\": -2.5e3}}")]
    [InlineData("[1, 2, 3,]")]
    [InlineData("{\"a\": 1,}")]
    [InlineData("/* a note */ {\"a\": // and another\n 1} // after")]
    [InlineData("{\"id\": 12345678901234567890, \"small\": 1234567890123456, \"neg\": -98765432109876543210}")]
    [InlineData("{\"a\": 1, \"a\": 2}")]
    [InlineData("\"\\ud83d\\ude00 and \\\"quotes\\\"\"")]
    [InlineData("  42  ")]
    [InlineData("[[[], {}], [{\"deep\": [1.5, 0.1]}]]")]
    [InlineData("[[1,2],[3,4],[],[5],[6,7,8,9,10],[11,[12,13]]]")]
    [InlineData("[1e400, -1e400]")]
    public void ReadsAsTheDocumentDoes(string text)
    {
        object expected = ByDocument(text);
        object actual = Values.ParseJson(text);
        Assert.Equal(Values.ToJson(expected), Values.ToJson(actual));
        Assert.Equal(expected?.GetType(), actual?.GetType());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("999999999")]
    [InlineData("1000000000")]
    [InlineData("0.125")]
    [InlineData("1e-3")]
    public void NumbersKeepTheirFloatingPointRepresentation(string token)
    {
        double expected = (double)ByDocument(token);
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits((double)Values.ParseJson(token)));
    }

    [Theory]
    [InlineData("""{"n":-0,"name":"plain","other":1e-7}""")]
    [InlineData("""{"before":2,"n":12345678901234567890,"before":3}""")]
    [InlineData("""{"quote":"a\"b","accent":"héllo","line":[false,null,true]}""")]
    [InlineData("""{"n":-0.1,"n":7,}""")]
    [InlineData("""[4,5,6]""")]
    public void LargeMixedArraysReadAsTheDocumentDoes(string extra)
    {
        const string row = """{"n":23,"name":"same","flags":[true,false]}""";
        string source = "[" + string.Join(',', Enumerable.Repeat(row, 256)) + "," + extra + "]";
        Assert.Equal(Values.ToJson(ByDocument(source)), Values.ToJson(Values.ParseJson(source)));
    }

    [Theory]
    [InlineData("""{"a":01}""")]
    [InlineData("""{"a":1e+}""")]
    [InlineData("""{"a":1234567890123456.7oops}""")]
    [InlineData("""{"a":[1,2}}""")]
    public void InvalidTailInALargeArrayKeepsTheDocumentError(string tail)
    {
        string source = "[" + string.Join(',', Enumerable.Repeat("""{"good":"value"}""", 300)) + "," + tail + "]";
        var expected = Assert.Throws<KScriptException>(() => ByDocument(source));
        var actual = Assert.Throws<KScriptException>(() => Values.ParseJson(source));
        Assert.Equal(expected.Type, actual.Type);
        Assert.Equal(expected.Message, actual.Message);
    }

    [Fact]
    public void LargeRowsWithTheSameShortArraysCanBeEditedIndependently()
    {
        const string row = """{"tags":["a","b"],"nested":[[1],[2]],"boundary":"},{"}""";
        string source = "[" + string.Join(',', Enumerable.Repeat(row, 24_000)) + "]";
        Assert.True(Values.TryReadStrictJson(source, out object result));
        var rows = (List<object>)result;
        Assert.Equal(24_000, rows.Count);
        var first = (ScriptMap)rows[0];
        var last = (ScriptMap)rows[^1];
        ((List<object>)first["tags"])[0] = "changed";
        ((List<object>)((List<object>)first["nested"])[0])[0] = 3d;
        Assert.Equal("""{"tags":["a","b"],"nested":[[1],[2]],"boundary":"},{"}""", Values.ToJson(last));
        string invalid = source.Insert(source.Length - 1, """,{"missing":}""");
        Assert.False(Values.TryReadStrictJson(invalid, out _));
        Assert.Equal(Assert.Throws<KScriptException>(() => ByDocument(invalid)).Message,
            Assert.Throws<KScriptException>(() => Values.ParseJson(invalid)).Message);
    }

    [Fact]
    public void RepeatedScalarFieldsStayIndependentWhenRowKeysChange()
    {
        const string row = """{"tags":[1,2],"id":1}""";
        string source = "[" + string.Join(',', Enumerable.Repeat(row, 300))
            + """,{"tags":[1,2]},{"tags":[1,2],"tags":[3],"id":5},{"tags":[1,2],"added":true}]""";
        var rows = (List<object>)Values.ParseJson(source);
        List<object> Tags(int i) => Assert.IsType<List<object>>(((ScriptMap)rows[i])["tags"]);
        Tags(0)[0] = 9d;
        Assert.Equal(1d, Tags(1)[0]);
        Tags(1)[0] = 7d;
        Assert.Equal(1d, Tags(299)[0]);
        Assert.Same(Tags(299), Tags(299));
        Assert.Equal(1d, Tags(300)[0]); // Partial shape.
        Assert.Equal(new object[] { 3d }, Tags(301)); // Duplicate key.
        Assert.Equal(1d, Tags(302)[0]); // Different shape.
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[1 2]")]
    [InlineData("{\"a\": 1} x")]
    [InlineData("nul")]
    [InlineData("{a: 1}")]
    [InlineData("\uFEFF{\"a\": 1}")]
    public void RefusesAsTheDocumentDoes(string text)
    {
        Exception expected = Xunit.Record.Exception(() => ByDocument(text));
        Exception actual = Xunit.Record.Exception(() => Values.ParseJson(text));
        Assert.NotNull(expected);
        Assert.Equal(expected.GetType(), actual?.GetType());
        Assert.Equal(expected.Message, actual.Message);
    }

    [Theory]
    [InlineData("[\"\\ud800\"]")]
    [InlineData("{\"\\udc00\": 1}")]
    [InlineData("[\"\\ud800\\u0041\", 1,]")]
    public void RefusesLoneSurrogateEscapesAsJsonErrors(string text)
    {
        var error = Assert.Throws<KScriptException>(() => Values.ParseJson(text));
        Assert.Equal(ErrorTypes.Json, error.Type);
        Assert.False(Values.TryReadStrictJson(text, out _));
    }
}
