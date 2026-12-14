using KScript.Pages;
using KScript.Runtime;

using static KScript.Tests.ScriptRunner;

namespace KScript.Tests;

/// <summary>@if and @each on a tag, and short functions (.field, ->method()).</summary>
public class TagDirectiveTests
{
    [Fact]
    public void IfAndEachOnATagRenderLikeTheWrappingTags()
    {
        using var site = new TempSite(("index.html", """
            <let name="tasks" value="[{ title: 'Write', done: true }, { title: 'Ship', done: false }]" />
            <let name="note" value="''" />
            <ul><li @each($tasks, as: task, at: i)>{$i}:{$task.title}</li></ul>
            <ol><li @each($tasks, as: task) @if(not $task.done)>{$task.title}</li></ol>
            <p @if($note)>Note</p><p @if(not $note)>No note</p>
            """));
        string body = site.Render("index.html").Body;
        Assert.Contains("<ul><li>0:Write</li><li>1:Ship</li></ul>", body);
        Assert.Contains("<ol><li>Ship</li></ol>", body);
        Assert.DoesNotContain(">Note<", body);
        Assert.Contains("<p>No note</p>", body);
        Assert.DoesNotContain("@if", body);
        Assert.DoesNotContain("@each", body);
    }

    [Fact]
    public void ALoopRowThatReadsOnlyItsItemIsFilledTheSameAsAnyOther()
    {
        // A row reading only the item and its fields is filled straight from each map item; anything else (a list
        // item, a missing field, text to escape, raw text) comes out as it would through the full evaluator.
        using var site = new TempSite(("index.html", """
            <let name="rows" value="[{ id: 1, name: '<b>Ada</b>' }, { id: 2.5 }, { id: -3, name: 'Bo' }]" />
            <ul><li @each($rows, as: row) class="row">{$row.id}|{$row.name}|{! $row.name }</li></ul>
            <ol><li @each([{ id: 1 }, 'plain'], as: row)>{$row}</li></ol>
            """));
        string body = site.Render("index.html").Body;
        Assert.Contains("<ul><li class=\"row\">1|&lt;b&gt;Ada&lt;/b&gt;|<b>Ada</b></li><li class=\"row\">2.5||</li><li class=\"row\">-3|Bo|Bo</li></ul>", body);
        Assert.Contains("<ol><li>{&quot;id&quot;:1}</li><li>plain</li></ol>", body);
    }

    [Fact]
    public void LoopRowsKeepTheirOrderAndTextWhateverTheirLengthOrNumbers()
    {
        // Rows are written into a buffer and then into the page: an item of another kind in between keeps its place,
        // and texts longer than a few characters, numbers past the remembered ones and more rows than the buffer
        // first holds all come out as the full evaluator writes them.
        using var site = new TempSite(("index.html", """
            <let name="rows" value="[{ id: 4096, name: 'a long name that is well past sixteen <b>' }, { id: 123456789 }, { id: -12345.25 }]" />
            <p><span @each($rows, as: row)>{$row.id}={$row.name};</span></p>
            <ol><li @each([{ id: 1 }, 'plain', { id: 2 }], as: row)>{$row}</li></ol>
            <let name="many" value="(1..=600)->map(fn(n) => { id: $n, name: 'Name number' })" />
            <ul><li @each($many, as: row)>{$row.id}: {$row.name}</li></ul>
            """));
        string body = site.Render("index.html").Body;
        Assert.Contains("<p><span>4096=a long name that is well past sixteen &lt;b&gt;;</span><span>123456789=;</span><span>-12345.25=;</span></p>", body);
        Assert.Contains("<ol><li>{&quot;id&quot;:1}</li><li>plain</li><li>{&quot;id&quot;:2}</li></ol>", body);
        Assert.Contains("<ul><li>1: Name number</li><li>2: Name number</li>", body);
        Assert.Contains("<li>600: Name number</li></ul>", body);
    }

    [Fact]
    public void ARowEscapesEachOfTheFiveCharactersAsHtmlEscapeDoes()
    {
        var row = new KScript.Pages.PageRenderer.Row(new List<object> { "<i>", new KScript.Pages.PageRenderer.RowField("name", true), "|", new KScript.Pages.PageRenderer.RowField("name", false), "</i>" });
        string name = "a<b>c&d\"e'f" + new string('x', 5000);
        var sb = new System.Text.StringBuilder();
        KScript.Pages.RowWriter rows = KScript.Pages.RowWriter.Take();
        rows.Row(row, new ScriptMap { ["name"] = name });
        rows.FlushTo(sb);
        KScript.Pages.RowWriter.Give(rows);
        Assert.Equal("<i>" + KScript.Runtime.Values.HtmlEscape(name) + "|" + name + "</i>", sb.ToString());
    }

    [Fact]
    public void ARowReadsEachFieldFromMapsThatShareNamesAndMapsThatDoNot()
    {
        // Maps a literal made share its names, so a row finds each field's place once: maps with other names, with
        // fewer of them filled, or that gave theirs up must still read their own.
        var row = new KScript.Pages.PageRenderer.Row(new List<object> { new KScript.Pages.PageRenderer.RowField("id", false), ":", new KScript.Pages.PageRenderer.RowField("name", false), ";" });
        string[] names = { "id", "name" }, otherOrder = { "name", "id" };
        ScriptMap removed = ScriptMap.WithSharedNames(names, new object[] { 5d, "e" });
        removed.Remove("id");
        var items = new[]
        {
            ScriptMap.WithSharedNames(names, new object[] { 1d, "a" }),
            ScriptMap.WithSharedNames(names, new object[] { 2d, null }, 1),
            new ScriptMap { ["name"] = "c", ["id"] = 3d },
            ScriptMap.WithSharedNames(otherOrder, new object[] { "d", 4d }),
            ScriptMap.WithSharedNames(names, new object[] { 6d, "f" }),
            removed,
        };
        var sb = new System.Text.StringBuilder();
        KScript.Pages.RowWriter rows = KScript.Pages.RowWriter.Take();
        foreach (ScriptMap item in items) rows.Row(row, item);
        rows.FlushTo(sb);
        KScript.Pages.RowWriter.Give(rows);
        Assert.Equal("1:a;2:;3:c;4:d;6:f;:e;", sb.ToString());
    }

    [Fact]
    public void SharedRowSlotsUseFreshEscapedValuesOnEveryRender()
    {
        var row = new PageRenderer.Row(new List<object>
        {
            "<li>", new PageRenderer.RowField("id", true), ": ", new PageRenderer.RowField("name", true),
            new PageRenderer.RowField("missing", true), "</li>"
        });
        string[] names = ["name", "id"];
        var items = Enumerable.Range(1, 100)
            .Select(id => ScriptMap.WithSharedNames(names, ["<A & B>", (double)id])).ToArray();

        string Render()
        {
            var writer = RowWriter.Take();
            try
            {
                var sb = new System.Text.StringBuilder();
                var slots = row.Slots;
                foreach (var item in items) writer.Row(row, item, ref slots);
                writer.FlushTo(sb);
                return sb.ToString();
            }
            finally { RowWriter.Give(writer); }
        }

        string Expected(string last) => string.Concat(Enumerable.Range(1, 100)
            .Select(id => $"<li>{id}: {(id == 100 ? last : "&lt;A &amp; B&gt;")}</li>"));
        Assert.Equal(Expected("&lt;A &amp; B&gt;"), Render());
        items[^1]["name"] = "\"new\" & 'live'";
        Assert.Equal(Expected("&quot;new&quot; &amp; &#39;live&#39;"), Render());
    }

    [Fact]
    public void ARowCopiesTextsOfEveryLengthWhole()
    {
        var sb = new System.Text.StringBuilder();
        var expected = new System.Text.StringBuilder();
        KScript.Pages.RowWriter rows = KScript.Pages.RowWriter.Take();
        for (int length = 0; length <= 40; length++)
        {
            string text = string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + (i + length) % 26)));
            var row = new KScript.Pages.PageRenderer.Row(new List<object> { text, new KScript.Pages.PageRenderer.RowField("v", false), text });
            rows.Row(row, new ScriptMap { ["v"] = text });
            expected.Append(text).Append(text).Append(text);
        }
        rows.FlushTo(sb);
        KScript.Pages.RowWriter.Give(rows);
        Assert.Equal(expected.ToString(), sb.ToString());
    }

    [Fact]
    public void TagsInsidePreLoopAndKeepTheirSpacing()
    {
        // A <pre>'s spacing is output as written, but its tags are still read, so @each and <for> repeat.
        using var site = new TempSite(("index.html", """
            <let name="parts" value="['<b>one</b>', '<i>two</i>']" />
            <pre><code><span @each($parts, as: part) class="part">{! $part }</span></code></pre>
            <pre>
              kept   as written
            <for each="part" in="$parts">{$part}
            </for></pre>
            """));
        // Line endings follow the checkout (CRLF on Windows), so compare with \n.
        string body = site.Render("index.html").Body.Replace("\r\n", "\n");
        Assert.Contains("<pre><code><span class=\"part\"><b>one</b></span><span class=\"part\"><i>two</i></span></code></pre>", body);
        Assert.Contains("  kept   as written\n&lt;b&gt;one&lt;/b&gt;\n&lt;i&gt;two&lt;/i&gt;\n</pre>", body);
    }

    [Theory]
    [InlineData("<li @each(as: task)>x</li>", "@each")]
    [InlineData("<li @each($tasks)>x</li>", "@each needs as: with a name for each item")]
    [InlineData("<li @each($tasks, as: task, by: 2)>x</li>", "@each takes the list, then as: for each item's name and at: for its position")]
    [InlineData("<li @each($tasks, as: task, as: other)>x</li>", "twice")]
    public void AnEachThatIsMissingAPartSaysWhatToWrite(string tag, string message)
    {
        using var site = new TempSite(("index.html", "<let name=\"tasks\" value=\"[1]\" />" + tag));
        var error = Assert.Throws<PageException>(() => site.Render("index.html"));
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData("[{ n: 2 }, { n: 1 }]->sort(by: .n)->map(.n)->join(',')", "1,2")]
    [InlineData("[' b', 'a ']->map(->trim())->join(',')", "b,a")]
    [InlineData("[' b ', 'a']->map(->trim()->upper())->join(',')", "B,A")]
    [InlineData("[{ o: { n: 'x' } }]->map(.o.n)->join(',')", "x")]
    [InlineData("[{ paid: true, n: 1 }, { paid: false, n: 2 }]->filter(.paid)->map(.n)->join(',')", "1")]
    public void AShortFunctionStandsForTheItem(string expression, string expected)
    {
        Assert.Equal(expected, Eval(expression));
    }
}
