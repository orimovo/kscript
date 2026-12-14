using KScript;
using KScript.Http;
using KScript.Pages;
using Microsoft.AspNetCore.Http;

/// <summary>The map type behind every KScript map: order, lookups before and after the hash index, and the comparer.</summary>
public class ScriptMapTests
{
    [Fact]
    public async Task DeferredRequestMapsPreserveSnapshotsAndShallowCopies()
    {
        var source = new DefaultHttpContext().Request;
        string[] parts = ["one", "two"];
        source.Headers["X-Test"] = parts;
        var request = await PageServer.BuildRequestAsync(source);
        parts[0] = "changed";
        source.Headers.Clear();
        source.Headers["Other"] = "later";

        var pending = Assert.IsAssignableFrom<ScriptMap.DeferredMap>(request.MemberReceiver("headers"));
        Assert.Equal("one,two", pending.ReadField("x-test"));
        Assert.Null(pending.ReadField("X-Test"));
        Assert.Null(pending.ReadField("missing"));
        Assert.Same(pending, request.MemberReceiver("headers"));
        Assert.Contains("query", request.Keys);
        Assert.Null(request.ReadUnlessEmptyMap("query"));
        var copy = new ScriptMap(request);
        var headers = Assert.IsType<ScriptMap>(copy["headers"]);
        Assert.Equal("one,two", headers["x-test"]);
        Assert.Single(headers);
        headers["extra"] = true;
        Assert.Same(headers, request["headers"]);
        Assert.Same(headers, request.MemberReceiver("headers"));
        var query = Assert.IsType<ScriptMap>(request["query"]);
        query["id"] = 1;
        Assert.Same(query, copy["query"]);
        Assert.Empty(Assert.IsType<ScriptMap>(request["form"]));
        Assert.Empty(Assert.IsType<ScriptMap>((await PageServer.BuildRequestAsync(source))["query"]));
    }

    [Fact]
    public void DeferredRouteInfoSurvivesJsonEnumerationAndReplacement()
    {
        var route = new Route { Methods = new[] { "GET" }, Pattern = new RoutePattern("/people/{id}") };
        var template = RouteCatalog.RequestTemplate(route);
        var request = new ScriptMap();
        request.SetDeferred("route_info", template);
        string original = KScript.Runtime.Values.ToJson(request);
        Assert.Contains("HEAD", original);
        var info = Assert.IsType<ScriptMap>(Assert.Single(request).Value);
        Assert.Same(info, request["route_info"]);
        Assert.IsType<List<object>>(info["methods"]).Clear();
        Assert.DoesNotContain("HEAD", KScript.Runtime.Values.ToJson(request));
        request.SetDeferred("route_info", template);
        Assert.Equal(original, KScript.Runtime.Values.ToJson(request));
        request.SetDeferred("route_info", template);
        request["route_info"] = "replacement";
        Assert.Equal("replacement", Assert.Single(request.Values));
    }

    [Fact]
    public void JsonRowPrefixesNeverCaptureValuesOrChangedNames()
    {
        string[] names = ["id", "name"];
        List<object> Rows(string text) => Enumerable.Range(0, 10)
            .Select(i => (object)ScriptMap.WithInlineRow(names, (double)i, text)).ToList();
        var rows = Rows("one");
        var other = Rows("two");
        string original = KScript.Runtime.Values.ToJson(rows);
        Assert.Contains("two", KScript.Runtime.Values.ToJson(other));
        var changed = (ScriptMap)other[5];
        changed.Remove("name");
        changed["new"] = "three";
        Assert.Contains("\"new\":\"three\"", KScript.Runtime.Values.ToJson(other));
        Assert.Equal(original, KScript.Runtime.Values.ToJson(rows));
    }

    [Fact]
    public void ClearingASharedMapLeavesTheLayoutAndOtherValuesIntact()
    {
        string[] names = ["first", "last"];
        var first = ScriptMap.WithSharedNames(names, [1, 2]);
        var second = ScriptMap.WithSharedNames(names, [3, 4]);
        first.Clear();
        Assert.Empty(first);
        first["replacement"] = 5;
        Assert.Equal(5, first["replacement"]);
        Assert.False(first.ContainsKey("first"));
        Assert.Equal(new[] { "first", "last" }, second.Keys);
        Assert.Equal(3, second["first"]);
        Assert.Equal(4, second["last"]);
        first.Clear();
        Assert.Empty(first);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(20)]
    public void NamesStayInTheOrderTheyWereAdded(int size)
    {
        var map = new ScriptMap();
        for (int i = 0; i < size; i++) map["key" + i] = i;
        Assert.Equal(Enumerable.Range(0, size).Select(i => "key" + i), map.Keys);
        Assert.Equal(Enumerable.Range(0, size).Select(i => (object)i), map.Values);
        for (int i = 0; i < size; i++) Assert.Equal(i, map["key" + i]);
        Assert.False(map.ContainsKey("key" + size));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(30)]
    public void RemovingANameKeepsTheRestInOrderAndANewNameGoesLast(int size)
    {
        var map = new ScriptMap();
        for (int i = 0; i < size; i++) map["key" + i] = i;
        Assert.True(map.Remove("key1", out object removed));
        Assert.Equal(1, removed);
        Assert.False(map.Remove("key1"));
        map["added"] = -1;
        var expected = Enumerable.Range(0, size).Where(i => i != 1).Select(i => "key" + i).Append("added").ToList();
        Assert.Equal(expected, map.Keys);
        // Every name is still found where it now is, with or without the index.
        for (int i = 0; i < expected.Count; i++) Assert.Equal(expected[i], map.KeyAt(i));
        foreach (string name in expected) Assert.True(map.TryGetValue(name, out _));
    }

    [Fact]
    public void AMapShrinkingBackUnderTheIndexSizeStillFindsItsNames()
    {
        var map = new ScriptMap();
        for (int i = 0; i < ScriptMap.IndexFrom + 3; i++) map["key" + i] = i;
        for (int i = 0; i < 6; i++) map.Remove("key" + i);
        Assert.Equal(ScriptMap.IndexFrom - 3, map.Count);
        for (int i = 6; i < ScriptMap.IndexFrom + 3; i++) Assert.Equal(i, map["key" + i]);
        map["key0"] = 0;
        Assert.Equal("key0", map.Keys.Last());
    }

    [Fact]
    public void AddingANameTwiceIsAnErrorButSettingItReplacesTheValue()
    {
        var map = new ScriptMap { ["a"] = 1 };
        Assert.Throws<ArgumentException>(() => map.Add("a", 2));
        Assert.False(map.TryAdd("a", 2));
        map["a"] = 3;
        Assert.Equal(3, map["a"]);
        Assert.Single(map);
        Assert.Throws<KeyNotFoundException>(() => map["b"]);
        Assert.Throws<ArgumentNullException>(() => map[null!]);
    }

    [Fact]
    public void ACaseInsensitiveMapFindsANameHoweverItIsWritten()
    {
        var map = new ScriptMap(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "text/html" };
        Assert.Equal("text/html", map["content-type"]);
        for (int i = 0; i < 20; i++) map["X-Header-" + i] = i;
        Assert.Equal(7, map["x-header-7"]);
        Assert.Same(StringComparer.OrdinalIgnoreCase, map.Comparer);
        var copy = new ScriptMap(map, map.Comparer);
        Assert.Equal(7, copy["X-HEADER-7"]);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(100)]
    public void BufferedKeysUseTheMapsComparer(int size)
    {
        var custom = EqualityComparer<string>.Create(StringComparer.OrdinalIgnoreCase.Equals, StringComparer.OrdinalIgnoreCase.GetHashCode);
        foreach (var comparer in new IEqualityComparer<string>[] { StringComparer.Ordinal, StringComparer.OrdinalIgnoreCase, custom })
        {
            var map = new ScriptMap(comparer);
            for (int i = 0; i < size; i++) map["key" + i] = i;
            Assert.Equal(2, map.ReadKey("!key2!".AsSpan(1, 4)));
            Assert.Equal(comparer.Equals("key2", "KEY2") ? (object)2 : null, map.ReadKey("KEY2"));
            Assert.Null(map.ReadKey("absent"));
            map.Remove("key0");
            Assert.Equal(2, map.ReadKey("key2"));
        }
    }

    [Fact]
    public void ChangingTheNamesWhileWalkingTheMapIsAnErrorButChangingAValueIsNot()
    {
        var map = new ScriptMap { ["a"] = 1, ["b"] = 2 };
        foreach (var entry in map) map[entry.Key] = 0;
        Assert.All(map.Values, value => Assert.Equal(0, value));
        Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (var entry in map) map["c"] = 3;
        });
    }

    [Fact]
    public void ACopyIsItsOwnMap()
    {
        var map = new ScriptMap();
        for (int i = 0; i < 12; i++) map["key" + i] = i;
        var copy = new ScriptMap(map);
        copy.Remove("key3");
        copy["new"] = 1;
        Assert.Equal(12, map.Count);
        Assert.True(map.ContainsKey("key3"));
        Assert.False(map.ContainsKey("new"));
        Assert.Equal(map.Keys.Where(k => k != "key3").Append("new"), copy.Keys);
        Assert.Equal(new[] { "key0", "key1" }, map.Where(kv => (int)kv.Value < 2).ToScriptMap(kv => kv.Key, kv => kv.Value).Keys);
    }

    [Fact]
    public void EachMapOwnsItsLiteralListAndShallowCopiesShareIt()
    {
        string[] names = { "items" };
        var literal = new ScriptMap.ListLiteral(new List<object> { "first" });
        ScriptMap Row() => ScriptMap.WithSharedNames(names, new object[] { literal }, listLiterals: true);
        foreach (Func<ScriptMap, object> read in new Func<ScriptMap, object>[]
        {
            row => row["items"],
            row => row.TryGetValue("items", out object value) ? value : null,
            row => row.First().Value,
            row => row.Values.ToArray()[0],
            row =>
            {
                var lists = new List<object>[1];
                row.Values.CopyTo(lists, 0);
                return lists[0];
            },
            row => new ScriptMap(row)["items"],
            row => row.CopySharingNames()["items"],
        })
        {
            var row = Row();
            var list = Assert.IsType<List<object>>(read(row));
            list.Add("second");
            Assert.Same(list, row["items"]);
            Assert.Single(Assert.IsType<List<object>>(Row()["items"]));
        }
    }
}
