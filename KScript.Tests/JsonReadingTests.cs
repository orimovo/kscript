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
    [InlineData("[1e400, -1e400]")]
    public void ReadsAsTheDocumentDoes(string text)
    {
        object expected = ByDocument(text);
        object actual = Values.ParseJson(text);
        Assert.Equal(Values.ToJson(expected), Values.ToJson(actual));
        Assert.Equal(expected?.GetType(), actual?.GetType());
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
}
