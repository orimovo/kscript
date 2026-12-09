using KScript.Http;
using KScript.Pages;
using KScript.Runtime;
using KScript.Tests;

/// <summary>The per-request work kscript serve keeps small: route info, text joins and the production request log.</summary>
public class ServeSetupTests
{
    [Fact]
    public void EachRequestGetsItsOwnCopyOfTheRouteInfo()
    {
        var route = new Route { Methods = new[] { "GET" }, Pattern = new RoutePattern("/people/{id}"), Name = "people.show" };

        Dictionary<string, object> first = RouteCatalog.RequestInfo(route);
        // A script that changes its request's route info...
        first["name"] = "changed";
        ((List<object>)first["methods"]).Clear();
        ((List<object>)first["parameters"]).Add("extra");

        // ...leaves the next request's as the route says.
        Dictionary<string, object> second = RouteCatalog.RequestInfo(route);
        Assert.Equal("people.show", second["name"]);
        Assert.Equal(new object[] { "GET", "HEAD" }, (List<object>)second["methods"]);
        Assert.Equal(new object[] { "id" }, (List<object>)second["parameters"]);
        Assert.Equal(RouteCatalog.HttpInfo(route, null).Keys, second.Keys);
    }

    [Theory]
    [InlineData(42d)]
    [InlineData(-7d)]
    [InlineData(0d)]
    [InlineData(2.5d)]
    [InlineData(1e20)]
    [InlineData(9007199254740991d)]
    public void TextJoinedToANumberReadsAsTheNumbersOwnText(double number)
    {
        Assert.Equal("Item " + Values.ToStr(number), Values.JoinText("Item ", number, textFirst: true));
        Assert.Equal(Values.ToStr(number) + " items", Values.JoinText(" items", number, textFirst: false));
    }

    [Fact]
    public void TextJoinedToAnythingElseReadsAsBefore()
    {
        Assert.Equal("Hello Ada", Values.JoinText("Hello ", "Ada", textFirst: true));
        Assert.Equal("true!", Values.JoinText("!", true, textFirst: false));
        Assert.Equal("nothing: " + Values.ToStr(null), Values.JoinText("nothing: ", null, textFirst: true));
    }

    [Fact]
    public void TheProductionRequestLogWritesEveryLineInOrder()
    {
        var target = new StringWriter();
        using (var log = new BatchedLog(target))
        {
            for (int i = 0; i < 5000; i++) log.WriteLine($"GET /page {i}");
        }
        // Disposing writes what is still queued.
        string[] lines = target.ToString().Split(target.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5000, lines.Length);
        for (int i = 0; i < lines.Length; i++) Assert.Equal($"GET /page {i}", lines[i]);
    }

    [Fact]
    public void AnInterpolatedNumberInAScriptReadsTheSameWhenCompiled()
    {
        using var site = new TempSite(("main.kscript", """
            fn label(n) => "Item {$n}"
            fn suffix(n) => "{$n} left"
            echo (1..=3)->map(fn(n) => label($n))->join(', ')
            echo [1.5, -2, 1000000]->map(fn(n) => suffix($n))->join(', ')
            """));
        var output = new StringWriter { NewLine = "\n" };
        var interpreter = new Interpreter(new KScriptHost(output, output));
        interpreter.Run(interpreter.Load(Path.Combine(site.Root, "main.kscript")));
        Assert.Equal("Item 1, Item 2, Item 3\n1.5 left, -2 left, 1000000 left\n", output.ToString());
    }
}
