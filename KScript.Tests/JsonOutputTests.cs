using KScript.Runtime;

using static KScript.Tests.ScriptRunner;

namespace KScript.Tests;

/// <summary>Printing JSON for people: maps and nested lists are indented, and coloured in a terminal.</summary>
public class JsonOutputTests
{
    private const string Person = "<let name=\"p\" value=\"{ name: 'Joan', age: 82, tags: ['a', 'b'], address: { city: 'Leeds' }, ok: true, x: null }\" />";

    private const string Indented = "{\n  \"name\": \"Joan\",\n  \"age\": 82,\n  \"tags\": [\"a\", \"b\"],\n  \"address\": {\n    \"city\": \"Leeds\"\n  },\n  \"ok\": true,\n  \"x\": null\n}\n";

    [Theory]
    [InlineData("<echo>$p</echo>")]
    [InlineData("<echo>{ $p }</echo>")]
    [InlineData("<echo>\n    $p\n  </echo>")]
    [InlineData("<echo value=\"$p\" />")]
    [InlineData("<echo value=\"$p\" format=\"json\" />")]
    public void AMapOnItsOwnPrintsAsIndentedJson(string echo)
    {
        Assert.Equal(Indented, RunBody(Person + echo));
    }

    [Fact]
    public void ValuesInsideTextStayOnOneLine()
    {
        Assert.Equal("Person: {\"name\":\"Joan\"}\n", RunBody("<let name=\"p\" value=\"{ name: 'Joan' }\" /><echo>Person: $p</echo>"));
        Assert.Equal("1, 2\n", RunBody("<echo>{ [1, 2] }</echo>"));
        Assert.Equal("{\"a\":1}\n", RunBody("<echo>{ { a: 1 }->convert(to: json) }</echo>"));
    }

    [Fact]
    public void ListsOfMapsAreIndented()
    {
        Assert.Equal("[\n  {\n    \"n\": 1\n  },\n  {\n    \"n\": 2\n  }\n]\n", RunBody("<echo>{ [{ n: 1 }, { n: 2 }] }</echo>"));
    }

    [Fact]
    public void JsonTextIsReformatted()
    {
        Assert.Equal("{\n  \"a\": 1,\n  \"b\": [1, 2],\n  \"c\": {}\n}\n", RunBody("<echo format=\"json\">{\"a\":1,\"b\":[1,2],\"c\":{}}</echo>"));
    }

    [Fact]
    public void LongListsGetOneValuePerLine()
    {
        string output = RunBody("<echo>{ { xs: (0..40)->map(fn(i) => 'item' + $i) } }</echo>");
        Assert.StartsWith("{\n  \"xs\": [\n    \"item0\",\n", output);
    }

    [Fact]
    public void ColoursChangeNothingButTheColours()
    {
        string json = JsonText.Pretty(Values.ParseJson("{\"name\":\"Jo \\\"J\\\"\",\"n\":-1.5e3,\"ok\":false,\"x\":null,\"l\":[true]}"));
        string coloured = JsonText.Colourize(json);
        Assert.Contains("\u001b[1;34m\"name\"\u001b[0m", coloured, StringComparison.Ordinal);
        Assert.Contains("\u001b[32m\"Jo \\\"J\\\"\"\u001b[0m", coloured, StringComparison.Ordinal);
        Assert.Contains("\u001b[36m-1500\u001b[0m", coloured, StringComparison.Ordinal);
        Assert.Contains("\u001b[33mfalse\u001b[0m", coloured, StringComparison.Ordinal);
        Assert.Contains("\u001b[90mnull\u001b[0m", coloured, StringComparison.Ordinal);
        Assert.Equal(json, System.Text.RegularExpressions.Regex.Replace(coloured, "\u001b\\[[0-9;]*m", string.Empty));
    }

    [Fact]
    public void NoColoursWhenNotATerminal()
    {
        Assert.False(RunBody(Person + "<echo>$p</echo>").Contains('\u001b'));
    }

    [Fact]
    public void RepeatedRowsKeepTheirOwnKeysAndEscaping()
    {
        string[] fields = { "id", "name" };
        var rows = new List<object>();
        for (int i = 0; i < 2500; i++)
            rows.Add(ScriptMap.WithSharedNames(fields, new object[] { (double)i, "a long enough name for two passes" }));
        rows[8] = ScriptMap.WithSharedNames(fields, new object[] { 8d, null }, 1);
        var changed = (ScriptMap)rows[20];
        changed.Remove("id");
        changed.Add("extra", "value");

        void AssertMatchesFullWriter()
        {
            using var stream = new MemoryStream();
            Values.WriteJson(stream, rows);
            Assert.Equal(System.Text.Encoding.UTF8.GetString(stream.ToArray()), Values.ToJson(rows));
        }
        AssertMatchesFullWriter();
        changed.Add("a quoted \"key\"", "a newline\n");
        AssertMatchesFullWriter();
    }

    [Theory]
    [InlineData("plain", 0)]
    [InlineData("quoted \"text\" and\nlines", 0)]
    [InlineData("plain", 63)]
    public void CompactListsInRowsMatchMaterializedJson(string text, int nesting)
    {
        string[] names = { "values" };
        var literal = new ScriptMap.ListLiteral(new List<object> { text, 1d, true, null });
        var rows = Enumerable.Range(0, 3000)
            .Select(_ => (object)ScriptMap.WithSharedNames(names, new object[] { literal }, listLiterals: true)).ToList();
        var changed = Assert.IsType<List<object>>(((ScriptMap)rows[10])["values"]);
        changed[0] = "changed";
        object data = rows;
        for (int i = 0; i < nesting; i++) data = new List<object> { data };
        string json = Values.ToJson(data);
        using var stream = new MemoryStream();
        Values.WriteJson(stream, data);
        Assert.Equal(System.Text.Encoding.UTF8.GetString(stream.ToArray()), json);
    }

    /// <summary>Compact JSON comes from a quick writer for the usual values; it must match the full writer exactly.</summary>
    [Fact]
    public void CompactJsonIsTheSameFromBothWriters()
    {
        static string Full(object value)
        {
            using var stream = new MemoryStream();
            Values.WriteJson(stream, value);
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }

        var every = new System.Text.StringBuilder();
        for (char c = ' '; c <= '~'; c++) every.Append(c);
        object[] values =
        {
            null, true, false, 0d, -3d, 42d, 1e15, 9007199254740991d, 9007199254740993d, 0.5, -1.25, 1e-7, double.NaN,
            "", "plain", every.ToString(), "tab\there", "new\nline", "é", "😀", "<b>&'</b>",
            new List<object> { 1d, "two", new List<object>(), new ScriptMap() },
            new ScriptMap { ["id"] = 42d, ["name"] = "User 42", ["roles"] = new List<object> { "admin", "editor" }, ["active"] = true, ["none"] = null },
            new ScriptMap { ["quote\"key"] = 1d },
            new ScriptMap { ["nested"] = new ScriptMap { ["deeper"] = new List<object> { new ScriptMap { ["x"] = "y" } } } },
            new DateTime(2026, 12, 9),
        };
        foreach (object value in values) Assert.Equal(Full(value), Values.ToJson(value));
    }
}
