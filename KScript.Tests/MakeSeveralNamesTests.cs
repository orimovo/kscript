using KScript.Scaffolding;

namespace KScript.Tests;

/// <summary>kscript make with several names: kscript make type Line,Row,Column makes one file each, all or none.</summary>
public sealed class MakeSeveralNamesTests : IDisposable
{
    private readonly string userTemplates = Path.Combine(Path.GetTempPath(), "kscript-user-templates-" + Guid.NewGuid().ToString("N"));
    private readonly string previousUserTemplates = Environment.GetEnvironmentVariable("KSCRIPT_TEMPLATES");
    private readonly TempSite parent = new TempSite();

    public MakeSeveralNamesTests() => Environment.SetEnvironmentVariable("KSCRIPT_TEMPLATES", userTemplates);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("KSCRIPT_TEMPLATES", previousUserTemplates);
        parent.Dispose();
    }

    private static (int Code, string Out, string Err) Make(string dir, params string[] args)
    {
        var o = new StringWriter { NewLine = "\n" };
        var e = new StringWriter { NewLine = "\n" };
        int code = MakeCommand.Run(args.Concat(new[] { "--dir", dir }).ToArray(), o, e);
        return (code, o.ToString(), e.ToString());
    }

    /// <summary>A new bare project with a website and an API.</summary>
    private string Project()
    {
        var e = new StringWriter();
        int code = MakeCommand.Run(new[] { "project", "app", "--bare", "--web", "--api", "--dir", parent.Root }, new StringWriter(), e);
        Assert.True(code == 0, e.ToString());
        return Path.Combine(parent.Root, "app");
    }

    private static string Read(string dir, string file) => File.ReadAllText(Path.Combine(dir, file)).Replace("\r\n", "\n");

    [Fact]
    public void Several_comma_separated_names_make_one_file_each()
    {
        string dir = Project();
        var (code, output, error) = Make(dir, "type", "Line,Row, Column", "--no-ansi");
        Assert.True(code == 0, error);
        foreach (string name in new[] { "line", "row", "column" })
        {
            Assert.Contains($"Created types/{name}.kscript", output);
            Assert.True(File.Exists(Path.Combine(dir, "types", name + ".kscript")));
        }
        Assert.Contains("type Column", Read(dir, "types/column.kscript"));
    }

    [Fact]
    public void Several_names_make_nothing_when_any_file_is_already_there()
    {
        string dir = Project();
        Assert.Equal(0, Make(dir, "type", "Row").Code);
        var (code, _, error) = Make(dir, "type", "Grid,Row,Cell", "--no-ansi");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("types/row.kscript already exists. Use --force to replace it", error);
        Assert.Contains("Nothing was made", error);
        Assert.False(File.Exists(Path.Combine(dir, "types", "grid.kscript")));
        Assert.False(File.Exists(Path.Combine(dir, "types", "cell.kscript")));

        // --force replaces the one that is there and makes the rest.
        var forced = Make(dir, "type", "Grid,Row,Cell", "--force", "--no-ansi");
        Assert.True(forced.Code == 0, forced.Err);
        Assert.Contains("Replaced types/row.kscript", forced.Out);
        Assert.Contains("Created types/cell.kscript", forced.Out);
    }

    [Theory]
    [InlineData("Line,,Row", "has an empty name")]
    [InlineData("Line,", "has an empty name")]
    [InlineData("Grid,grid", "'Grid' is given twice")]
    public void Several_names_must_each_be_given_once(string names, string message)
    {
        string dir = Project();
        var (code, _, error) = Make(dir, "type", names, "--no-ansi");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains(message, error);
        Assert.False(Directory.Exists(Path.Combine(dir, "types")) && Directory.EnumerateFiles(Path.Combine(dir, "types")).Any());
    }

    [Fact]
    public void Several_routes_are_added_together_or_not_at_all()
    {
        string dir = Project();
        var (code, output, error) = Make(dir, "route", "users,posts", "--no-ansi");
        Assert.True(code == 0, error);
        Assert.Contains("controllers/users.kscript", output);
        Assert.Contains("controllers/posts.kscript", output);

        string routes = Read(dir, "routes/web.kscript");
        var again = Make(dir, "route", "people,users", "--no-ansi");
        Assert.Equal(ExitCodes.Usage, again.Code);
        Assert.Contains("already has that route", again.Err);
        Assert.Equal(routes, Read(dir, "routes/web.kscript"));
        Assert.False(File.Exists(Path.Combine(dir, "controllers", "people.kscript")));
    }

    [Fact]
    public void Several_names_dry_run_shows_every_file_and_writes_none()
    {
        string dir = Project();
        var (code, output, error) = Make(dir, "enum", "Color,Size", "--dry-run", "--no-ansi");
        Assert.True(code == 0, error);
        Assert.Contains("Would create", output);
        Assert.Contains("Color", output);
        Assert.Contains("Size", output);
        Assert.False(Directory.Exists(Path.Combine(dir, "types")) && Directory.EnumerateFiles(Path.Combine(dir, "types")).Any());
    }
}
