using KScript.Pages;

namespace KScript.Tests;

public class CompactRowTests
{
    [Fact]
    public void MutatedRowSlotsAreNeverTreatedAsStorageOrComparer()
    {
        string[] names = ["id", "name"];
        var row = ScriptMap.WithInlineRow(names, 1d, "a");
        var array = new object[] { 123 };
        row["id"] = array;
        row["name"] = StringComparer.OrdinalIgnoreCase;
        var copy = row.CopySharingNames();
        Assert.False(copy.ContainsKey("ID"));
        Assert.Same(array, copy["id"]);
        Assert.Same(StringComparer.OrdinalIgnoreCase, copy["name"]);
        row["third"] = false;
        Assert.Same(array, row["id"]);
        Assert.Same(StringComparer.OrdinalIgnoreCase, row["name"]);
        copy.Clear();
        copy["id"] = null;
        Assert.False(copy.ContainsKey("ID"));
        Assert.Null(copy["id"]);
        Assert.Equal(3, row.Count);
    }

    [Fact]
    public void CustomComparerSurvivesIndexShrinkAndClear()
    {
        var map = new ScriptMap(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 40; i++) map["key" + i] = i;
        for (int i = 0; i < 40; i++) Assert.Equal(i, map["KEY" + i]);
        for (int i = 0; i < 30; i++) Assert.True(map.Remove("KEY" + i));
        Assert.Same(StringComparer.OrdinalIgnoreCase, map.Comparer);
        Assert.Equal(30, map["KEY30"]);
        for (int i = 0; i < 30; i++) map["key" + i] = i;
        map.Clear();
        map["new"] = true;
        Assert.Equal(true, map["NEW"]);
    }

    [Fact]
    public void InlineAndPromotedRowsRenderTheCurrentValues()
    {
        string[] names = ["name", "id"];
        var row = ScriptMap.WithInlineRow(names, "é<&🌱", 1d);
        var copy = row.CopySharingNames();
        copy.Remove("name");
        copy["id"] = 2d;
        using var site = new TempSite(("index.html", """<li @each($rows, as: r)>{$r.id}: {$r.name}</li>"""));
        var variables = new ScriptMap { ["rows"] = new List<object> { row, copy, row } };
        Assert.Equal("<li>1: é&lt;&amp;🌱</li><li>2: </li><li>1: é&lt;&amp;🌱</li>",
            PageRenderer.RenderFile(new PageContext(site.Root), "index.html", null, variables).Body);
    }
}
