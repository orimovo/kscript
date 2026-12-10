using KScript.Lean;
using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// The lean kscript a release installs: which commands it runs itself, which it hands to kscript-full, and that a script
/// it runs behaves as kscript-full's would.
/// </summary>
[Collection(nameof(StrictTypeTests))]
public sealed class LeanRunnerTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("kscript-lean").FullName;
    private readonly TextWriter stdout = Console.Out;
    private readonly TextWriter stderr = Console.Error;

    public void Dispose()
    {
        Console.SetOut(stdout);
        Console.SetError(stderr);
        Directory.Delete(dir, true);
    }

    private string Write(string name, string text)
    {
        string path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, text);
        return path;
    }

    private string Self => Path.Combine(dir, "bin", "kscript");

    private string Pick(string[] args, Dictionary<string, string> variables = null, string workingFolder = null) =>
        LeanRun.Script(args, name => variables != null && variables.TryGetValue(name, out string value) ? value : null,
            workingFolder ?? dir, Self, out _);

    [Fact]
    public void A_plain_script_runs_in_the_lean_kscript()
    {
        string path = Write("tidy.kscript", "echo 'hi'\n");

        Assert.Equal(path, Pick(["tidy.kscript", "a", "b"]));
    }

    [Theory]
    [InlineData]
    [InlineData("--version")]
    [InlineData("check", "tidy.kscript")]
    [InlineData("missing.kscript")]
    [InlineData("notes.txt")]
    [InlineData("tidy.test.kscript")]
    public void Every_other_command_is_handed_over(params string[] args)
    {
        Write("tidy.kscript", "echo 'hi'\n");
        Write("notes.txt", "hi\n");
        Write("tidy.test.kscript", "test(name: 'x') { }\n");

        Assert.Null(Pick(args));
    }

    [Fact]
    public void Says_its_own_version_only_when_kscript_full_is_missing()
    {
        // kscript update before 0.65.4 starts a downloaded kscript on its own to check it, with no kscript-full beside it.
        Assert.True(Launcher.AnswersVersion(["--version"], Self));
        Assert.False(Launcher.AnswersVersion(["--version", "x"], Self));
        Assert.False(Launcher.AnswersVersion(["--help"], Self));
        Assert.False(Launcher.AnswersVersion(["--version"], null));
        Assert.Matches(@"^\d+\.\d+\.\d+", Launcher.Version());

        // Beside kscript-full, which may switch to a version chosen with kscript version use, it hands over.
        Write(Path.Combine("bin", "kscript-full" + (OperatingSystem.IsWindows() ? ".exe" : "")), "");
        Assert.False(Launcher.AnswersVersion(["--version"], Self));
    }

    [Fact]
    public void A_script_in_a_project_is_handed_over()
    {
        Write("app/kscript.json", "{}");
        Write("app/scripts/tidy.kscript", "echo 'hi'\n");
        Write("plain.kscript", "echo 'hi'\n");

        Assert.Null(Pick(["app/scripts/tidy.kscript"]));
        // Run from inside a project, even a script outside it may use the project's settings.
        Assert.Null(Pick([Path.Combine(dir, "plain.kscript")], workingFolder: Path.Combine(dir, "app")));
    }

    [Theory]
    [InlineData("import KScript.Data\n\necho 'hi'\n")]
    [InlineData("import KScript.Http\n")]
    [InlineData("<KScript.Window title=\"Hi\" />\n")]
    [InlineData("strict\n\necho 'hi'\n")]
    [InlineData("// A tidy script\nstrict // checked\n")]
    public void A_script_that_needs_the_full_kscript_is_handed_over_before_it_loads(string text)
    {
        Write("heavy.kscript", text);

        Assert.True(LeanRun.NeedsFull(text));
        Assert.Null(Pick(["heavy.kscript"]));
    }

    [Theory]
    [InlineData("import KScript.Math\nimport KScript.IO\n\necho 'hi'\n")]
    [InlineData("import KScript.Terminal\nimport KScript.Net\n")]
    [InlineData("echo 'strict mode is off'\n$strict = true\n")]
    [InlineData("echo 'MyKScript.Data is just a word'\n")]
    public void A_script_with_only_the_packages_it_holds_runs_here(string text)
    {
        Write("light.kscript", text);

        Assert.False(LeanRun.NeedsFull(text));
        Assert.NotNull(Pick(["light.kscript"]));
    }

    [Fact]
    public void Another_version_or_the_jit_runtime_is_handed_over()
    {
        Write("tidy.kscript", "echo 'hi'\n");

        Assert.Null(Pick(["tidy.kscript"], new() { [EnvironmentVariables.Use] = "0.70.0" }));
        Assert.Null(Pick(["tidy.kscript"], new() { [EnvironmentVariables.Jit] = "1" }));
        Assert.Null(Pick(["tidy.kscript"], new() { [EnvironmentVariables.Jit] = "true" }));
        // Already switched: this kscript is the version asked for.
        Assert.NotNull(Pick(["tidy.kscript"], new() { [EnvironmentVariables.Use] = "0.70.0", [EnvironmentVariables.Switched] = "1" }));

        Write("versions/default", "0.70.0");
        Assert.Null(Pick(["tidy.kscript"]));
    }

    [Fact]
    public void The_default_version_is_found_where_the_full_kscript_keeps_it()
    {
        // Installed in a bin folder: versions sits beside bin.
        Write("home/versions/default", "0.70.0");
        Assert.True(LeanRun.HasDefaultVersion(Path.Combine(dir, "home", "bin", "kscript")));
        // Itself one of the kept versions.
        Assert.True(LeanRun.HasDefaultVersion(Path.Combine(dir, "home", "versions", "0.70.0", "kscript")));
        // Anywhere else: versions sits beside the binary.
        Write("tools/versions/default", "0.70.0");
        Assert.True(LeanRun.HasDefaultVersion(Path.Combine(dir, "tools", "kscript")));

        Assert.False(LeanRun.HasDefaultVersion(Path.Combine(dir, "other", "bin", "kscript")));
        Assert.False(LeanRun.HasDefaultVersion(null));
    }

    [Fact]
    public void A_plain_script_runs_with_its_arguments()
    {
        string path = Write("greet.kscript", "echo \"hello {$args[0]}\"\n");
        var output = new StringWriter();
        Console.SetOut(output);

        Assert.Equal(0, LeanRun.Run(path, ["ada"]));
        Assert.Contains("hello ada", output.ToString());
    }

    [Fact]
    public void A_script_that_throws_reports_as_the_full_kscript_does()
    {
        string path = Write("fails.kscript", "throw Validation \"nope\"\n");
        var error = new StringWriter();
        Console.SetOut(new StringWriter());
        Console.SetError(error);

        Assert.Equal(ExitCodes.ScriptError, LeanRun.Run(path, []));
        Assert.Contains("fails.kscript:1:1: Validation: nope", error.ToString());
    }

    [Fact]
    public void A_strict_script_or_a_left_out_package_is_handed_over_before_it_runs()
    {
        var output = new StringWriter();
        Console.SetOut(output);
        Console.SetError(new StringWriter());

        Assert.Null(LeanRun.Run(Write("strict.kscript", "strict\n\necho 'ran'\n"), []));
        Assert.Null(LeanRun.Run(Write("data.kscript", "import KScript.Nowhere\n\necho 'ran'\n"), []));
        Assert.DoesNotContain("ran", output.ToString());
    }
}
