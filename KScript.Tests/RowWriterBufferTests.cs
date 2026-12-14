using System.Text;
using KScript.Pages;
using KScript.Runtime;

namespace KScript.Tests;

public class RowWriterBufferTests
{
    [Fact]
    public void FusedCopiesGrowForTheSuffixAndPreserveDynamicValues()
    {
        var suffix = new string('終', 4097);
        var row = new PageRenderer.Row(["[", new PageRenderer.RowField("a", true), suffix,
            new PageRenderer.RowField("b", false), "]"]);
        string[] names = ["a", "b"];
        object[] values = ["", "x", 4095d, 4096d, -42d, 1.25d, double.NaN, double.PositiveInfinity,
            null, true, new List<object> { "x<&", ">'\"", "🐱" }, new string('z', 65535),
            new string('&', 400) + "🚀" + new string('é', 5000) + "'<>\""];
        var actual = new StringBuilder();
        var expected = new StringBuilder();
        var writer = RowWriter.Take();
        try
        {
            foreach (object value in values)
            {
                writer.Row(row, ScriptMap.WithInlineRow(names, value, value));
                writer.FlushTo(actual);
                string text = Values.ToStr(value);
                expected.Append('[').Append(Values.HtmlEscape(text)).Append(suffix).Append(text).Append(']');
            }
        }
        finally { RowWriter.Give(writer); }
        Assert.Equal(expected.ToString(), actual.ToString());
    }

    [Fact]
    public void AdjacentFieldsKeepTheirEscapeModeWhenTheColumnOrderChanges()
    {
        using var site = new TempSite(("index.html", """<i @each($items, as: v)>{$v.x}{! $v.y }{$v.z}</i>"""));
        var items = new List<object>
        {
            ScriptMap.WithInlineRow(["x", "y"], "a&", "<"),
            ScriptMap.WithInlineRow(["y", "x"], ">", 3d),
            new ScriptMap { ["z"] = "<'" },
            ScriptMap.WithSharedNames(["z", "x", "y"], ["&", -1d, "'"])
        };
        string body = PageRenderer.RenderFile(new PageContext(site.Root), "index.html", null,
            new ScriptMap { ["items"] = items }).Body;
        Assert.Equal("<i>a&amp;<</i><i>3></i><i>&lt;&#39;</i><i>-1'&amp;</i>", body);
    }
}
