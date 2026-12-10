using KScript;

/// <summary>The map type behind every KScript map: order, lookups before and after the hash index, and the comparer.</summary>
public class ScriptMapTests
{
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
