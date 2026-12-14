using KScript.Pages;
using KScript.Runtime;

namespace KScript.Tests;

public class PageRowAssemblyTests
{
    private const string Loop = """<li @each($rows, as: row)>{$row.id}: {$row.name}|{! $row.name }</li>""";

    private static ScriptMap Variables(int count) => new()
    {
        ["rows"] = Enumerable.Range(1, count)
            .Select(i => (object)new ScriptMap { ["id"] = (double)i, ["name"] = "🦊é<&>\"'" })
            .ToList()
    };

    private static string Expected(int count) => string.Concat(Enumerable.Range(1, count)
        .Select(i => $"<li>{i}: 🦊é&lt;&amp;&gt;&quot;&#39;|🦊é<&>\"'</li>"));

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(1000)]
    public void BufferedRowsKeepUnicodeEscapingAndOrderAcrossLoops(int count)
    {
        using var site = new TempSite(("index.html", $"α<ul>{Loop}</ul>🌱<ol>{Loop}</ol>ω"));
        string body = PageRenderer.RenderFile(new PageContext(site.Root), "index.html", null, Variables(count)).Body;
        string rows = Expected(count);
        Assert.Equal($"α<ul>{rows}</ul>🌱<ol>{rows}</ol>ω", body);
    }

    [Fact]
    public void IncludeIndentationReadsRowsBeforeTheSuffix()
    {
        using var site = new TempSite(("index.html", Loop + """  <include path="part.html" />"""),
            ("part.html", "first\nsecond"));
        string body = PageRenderer.RenderFile(new PageContext(site.Root), "index.html", null, Variables(10)).Body;
        Assert.Equal(Expected(10) + "  first\nsecond", body);
    }

    [Fact]
    public void ExhaustingTheBudgetAfterBufferedRowsLeavesTheNextRenderClean()
    {
        using var site = new TempSite(("index.html", Loop + Loop));
        var limited = new PageContext(site.Root) { MaxSteps = 900 };
        var error = Assert.Throws<PageException>(() => PageRenderer.RenderFile(limited, "index.html", null, Variables(100)));
        Assert.Contains("endless loop", error.Message);
        string body = PageRenderer.RenderFile(new PageContext(site.Root), "index.html", null, Variables(10)).Body;
        Assert.Equal(Expected(10) + Expected(10), body);
    }
}
