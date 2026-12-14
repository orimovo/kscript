using System.Text;

using KScript.Net;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class Utf8ResponseTests
{
    private const string Url = "https://example.test/data";

    private static async Task<ResponseValue> Reply(byte[] bytes, string charset = null)
    {
        using var response = new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new("application/json") { CharSet = charset };
        return await NetPackage.ReadResponse(new Uri(Url), response, default, 65536);
    }

    private static object Read(object source, string format = "json") =>
        Conversions.Convert(null, source, format, null, true, -1, -1, false);

    [Theory]
    [InlineData("null")]
    [InlineData("/*before*/ [true, null, 9007199254740993,] // after")]
    [InlineData("{\"café\":1,\"caf\\u00e9\":\"雪🌍\",}")]
    public async Task DirectReadMatchesTextAndKeepsBodyAndBytes(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        var response = await Reply(bytes, "UTF-8");
        Assert.True(response.TryReadJson(out object direct));
        string expected = Values.ToJson(Values.ParseJson(text));
        Assert.Equal(expected, Values.ToJson(direct));
        Assert.Equal(expected, Values.ToJson(Read(response)));
        Assert.Equal(bytes, response.BinaryBody);
        Assert.Equal(text, response.Body);
        Assert.Equal(expected, Values.ToJson(Read(response)));
    }

    [Theory]
    [InlineData("utf-8", true, null)]
    [InlineData("utf-16", true, null)]
    [InlineData("utf-16", false, "utf-16")]
    [InlineData("iso-8859-1", false, "iso-8859-1")]
    public async Task PreambleAndOtherEncodingsUseDecodedBody(string encoding, bool bom, string charset)
    {
        const string text = "\"café\"";
        Encoding codec = Encoding.GetEncoding(encoding);
        byte[] bytes = [.. (bom ? codec.GetPreamble() : Array.Empty<byte>()), .. codec.GetBytes(text)];
        var response = await Reply(bytes, charset);
        Assert.False(response.TryReadJson(out _));
        Assert.Equal("café", Read(response));
        Assert.Equal(text, response.Body);
        Assert.Equal(bytes, response.BinaryBody);
    }

    [Fact]
    public async Task MalformedUtf8UsesTheSameReplacementCharactersAsBody()
    {
        byte[] bytes = [34, 0xff, 34];
        var response = await Reply(bytes);
        Assert.False(response.TryReadJson(out _));
        Assert.Equal("\uFFFD", Read(response));
        Assert.Equal("\"\uFFFD\"", response.Body);
        Assert.Equal(bytes, response.BinaryBody);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null true")]
    [InlineData("\"\\ud800\"")]
    public async Task MalformedJsonKeepsDocumentErrorAndResponseContext(string text)
    {
        var response = await Reply(Encoding.UTF8.GetBytes(text));
        var original = Assert.Throws<KScriptException>(() => Values.ParseJson(text));
        var error = Assert.Throws<KScriptException>(() => Read(response));
        Assert.Equal(ErrorTypes.Json, error.Type);
        Assert.Equal($"The response from {Url} isn't JSON ({original.Message}).", error.Message);
    }

    [Fact]
    public async Task OtherFormatsAndExplicitTextStillReadTheBody()
    {
        var response = await Reply("name: Ann"u8.ToArray());
        Assert.Equal("Ann", Assert.IsType<ScriptMap>(Read(response, "yaml"))["name"]);
        var local = new ResponseValue(Url, 200, "OK", "true", new ScriptMap(), "false"u8.ToArray());
        Assert.Equal(true, Read(local));
    }

    [Fact]
    public void SuccessfulJsonNullDoesNotRequestTextOrDescription() =>
        Assert.Null(Read(new NullSource()));

    private sealed class NullSource : IJsonSource
    {
        public string Described => throw new InvalidOperationException();
        public string Text => throw new InvalidOperationException();

        public bool TryReadJson(out object value)
        {
            value = null;
            return true;
        }
    }
}
