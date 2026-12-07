using KScript.Compile;
using KScript.Projects;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Tests;

/// <summary>Run environments change process-wide variables (KSCRIPT_ENV and the environment's settings), so they run alone.</summary>
[CollectionDefinition("Run environments", DisableParallelization = true)]
public sealed class RunEnvironmentCollection
{
}

/// <summary>
/// KScript.Run's environments: <c>environment local(default) { fn build(setup: Setup) => ... }</c> in the project's
/// environments folder, picking one, building it (extends, providers, settings, variables) and kscript, kscript run,
/// kscript &lt;file&gt;, kscript env and kscript run --plan running the project through it.
/// </summary>
[Collection("Run environments")]
public sealed class RunEnvironmentTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("kscript-environments").FullName;
    private readonly TextWriter stdout = Console.Out;
    private readonly TextWriter stderr = Console.Error;
    private readonly Dictionary<string, string> saved = new[] { "KSCRIPT_ENV", RunEnvironments.ConfigVariable, RunEnvironments.InsideVariable, "APP_KEY", "DB_PASSWORD" }
        .ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public RunEnvironmentTests()
    {
        foreach (string name in saved.Keys) Environment.SetEnvironmentVariable(name, null);
    }

    public void Dispose()
    {
        Console.SetOut(stdout);
        Console.SetError(stderr);
        foreach (var v in saved) Environment.SetEnvironmentVariable(v.Key, v.Value);
        Directory.Delete(dir, true);
    }

    private string Write(string name, string text)
    {
        string path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private (int Code, string Out, string Err) Kscript(params string[] args)
    {
        var o = new StringWriter { NewLine = "\n" };
        var e = new StringWriter { NewLine = "\n" };
        string previous = Directory.GetCurrentDirectory();
        Console.SetOut(o);
        Console.SetError(e);
        try
        {
            Directory.SetCurrentDirectory(dir);
            int code = new CommandLine().Run(args);
            return (code, o.ToString(), e.ToString());
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            // Each run starts from the machine's own variables, as a new kscript would.
            foreach (string name in saved.Keys) Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>A shop project: local (default, a script), production (a service with MySql) and stage extends production.</summary>
    private void Shop()
    {
        Write("kscript.json", """{ "name": "shop" }""");
        Write("main.kscript", "echo \"main key={@env('APP_KEY')} env={@env('KSCRIPT_ENV')}\"\n");
        Write("tools/report.kscript", "echo \"report {$args->join(' ')} debug={$config.app.debug} name={$config.app.name ?? 'shop'}\"\n");
        Write("providers/my-sql.kscript", """
            import KScript.Run

            /// MySQL, beside the project.
            type MySql extends Provider {
              version: string = '8.0'

              fn provide(setup: Setup) {
                $setup->service(name: 'mysql', image: "mysql:{.version}", ports: [3306])
                $setup->config({ database: { default: 'mysql' } })
              }
            }
            """);
        Write("environments/local.kscript", """
            import KScript.Run

            /// Everyday development.
            environment local(default) {
              fn build(setup: Setup) => $setup->env(set: { APP_KEY: 'dev-key' })
            }
            """);
        Write("environments/production.kscript", """
            import KScript.Run

            /// The live shop.
            environment production {
              fn build(setup: Setup) => $setup
                ->run(as: service, name: 'shop', restart: always)
                ->provide([MySql(version: '8.4')])
                ->env(require: ['DB_PASSWORD'])
                ->config({ app: { debug: false } })
                ->steps(before: ['echo migrating'])
            }
            """);
        Write("environments/stage.kscript", """
            import KScript.Run

            /// Production's twin, for trying things first.
            environment stage extends production {
              fn build(setup: Setup) => $setup
                ->run(entry: 'tools/report.kscript', args: ['--short'])
                ->config({ app: { name: 'Shop (stage)' } })
            }
            """);
    }

    [Fact]
    public void The_environment_keyword_reads_its_name_options_and_extends_and_converts_both_ways()
    {
        const string code = """
            /// Production's twin.
            environment stage(default) extends production {
              fn build(setup: Setup) => $setup->run(as: site)
            }
            """;
        MarkupDocument doc = MarkupParser.Parse(new SourceText(code), DocumentKind.Script, "stage.kscript");
        Assert.Empty(doc.Diagnostics);
        MarkupElement e = Assert.Single(doc.RootElements.SelectMany(r => r.Name == "kscript" ? r.ChildElements : new[] { r }));
        Assert.Equal("environment", e.Name);
        Assert.Equal("stage", e.GetAttributeValue("name"));
        Assert.Equal("production", e.GetAttributeValue("extends"));
        Assert.NotNull(e.GetAttribute("default"));

        string xml = ScriptConverter.ToXml(doc).Text;
        Assert.Contains("<environment name=\"stage\"", xml);
        string back = ScriptConverter.ToCode(MarkupParser.Parse(new SourceText(xml), DocumentKind.Script, "stage.ks.xml")).Text;
        Assert.Contains("environment stage(default) extends production {", back);
        Assert.Contains("fn build(setup: Setup) => $setup->run(as: site)", back);

        // Without a block it says what goes in one.
        MarkupDocument bare = MarkupParser.Parse(new SourceText("environment local\n"), DocumentKind.Script, "local.kscript");
        Assert.Contains(bare.Diagnostics, d => d.Message.Contains("build function", StringComparison.Ordinal));
    }

    [Fact]
    public void Pick_follows_the_rules_in_order()
    {
        Shop();
        Assert.Equal(("local", "marked default"), Picked(null));
        Assert.Equal(("stage", "asked for with --env or KSCRIPT_ENV"), Picked("stage"));
        Assert.Null(RunEnvironments.Pick(dir, "none").Name);

        // The one .env.<name> file there picks its environment; test is never picked from a file.
        Write(".env.test", "A=1");
        Write(".env.stage", "DB_PASSWORD=x");
        Assert.Equal(("stage", "only .env.stage is here"), Picked(null));

        // Two files: the one marked default, else an error that says how to choose.
        Write(".env.production", "DB_PASSWORD=y");
        var error = Assert.Throws<RunEnvironmentException>(() => RunEnvironments.Pick(dir, null));
        Assert.Contains(".env.production and .env.stage are all here, and no environment is marked default", error.Message);
        Write(".env.local", "A=1");
        Assert.Equal("local", RunEnvironments.Pick(dir, null).Name);

        // KSCRIPT_ENV in .env comes before the files.
        Write(".env", "KSCRIPT_ENV=production");
        Assert.Equal(("production", "KSCRIPT_ENV in .env"), Picked(null));
        Write(".env", "KSCRIPT_ENV=none");
        Assert.Null(RunEnvironments.Pick(dir, null).Name);

        // A name no file declares is a config-only environment (kscript.qa.json alone).
        PickedEnvironment qa = RunEnvironments.Pick(dir, "qa");
        Assert.Equal("qa", qa.Name);
        Assert.Null(qa.Declared);

        (string, string) Picked(string asked)
        {
            PickedEnvironment p = RunEnvironments.Pick(dir, asked);
            return (p.Name, p.Reason);
        }
    }

    [Fact]
    public void Kscript_runs_the_entry_script_in_the_default_environment_with_its_variables()
    {
        Shop();
        var (code, output, error) = Kscript();
        Assert.True(code == 0, error);
        Assert.Contains("ENV  local · marked default", error);
        Assert.Contains("main key=dev-key env=local", output);

        // kscript run is the same; --env none runs it as before, with no environment.
        Assert.Contains("main key=dev-key", Kscript("run").Out);
        var none = Kscript("--env", "none", "run");
        Assert.DoesNotContain("ENV", none.Err);
        Assert.Contains("main key= env=", none.Out);
    }

    [Fact]
    public void Stage_builds_on_production_needs_its_variables_and_gives_its_settings_to_config()
    {
        Shop();
        var missing = Kscript("--env", "stage");
        Assert.Equal(2, missing.Code);
        Assert.Contains("stage needs a variable that isn't set: DB_PASSWORD. Add it to .env.stage or this machine's environment.", missing.Err);

        Write(".env.stage", "DB_PASSWORD=secret");
        var (code, output, error) = Kscript();
        Assert.True(code == 0, error);
        Assert.Contains("ENV  stage · only .env.stage is here", error);
        // production's before step, then stage's entry with its arguments, reading production's and stage's settings.
        Assert.Contains("migrating\nreport --short debug=false name=Shop (stage)", output);

        // A script named on the command line is a one-off: the environment's settings, not its steps.
        var once = Kscript("tools/report.kscript", "now");
        Assert.True(once.Code == 0, once.Err);
        Assert.DoesNotContain("migrating", once.Out);
        Assert.Contains("report now debug=false", once.Out);
    }

    [Fact]
    public void Kscript_env_lists_the_environments_and_run_plan_says_what_would_happen()
    {
        Shop();
        Write(".env.stage", "DB_PASSWORD=secret");
        var list = Kscript("env");
        Assert.Equal(0, list.Code);
        Assert.Contains("● stage", list.Out);
        Assert.Contains("environments/production.kscript", list.Out);
        Assert.Contains("extends production, .env.stage", list.Out);
        Assert.Contains("kscript run uses stage: only .env.stage is here.", list.Out);

        var plan = Kscript("run", "--plan");
        Assert.Equal(0, plan.Code);
        Assert.Contains("Check      variables DB_PASSWORD", plan.Out);
        Assert.Contains("Provider   MySql", plan.Out);
        Assert.Contains("Service    mysql (mysql:8.4) · port 3306", plan.Out);
        Assert.Contains("Before     echo migrating", plan.Out);
        Assert.Contains("Settings   app, database (laid over kscript.stage.json)", plan.Out);
        Assert.DoesNotContain("migrating\n", plan.Out.Replace("echo migrating", string.Empty));
    }

    [Fact]
    public void Mistakes_in_an_environment_say_where_and_what_to_write()
    {
        Shop();
        Write("environments/loop.kscript", "import KScript.Run\n\nenvironment loop extends loop {\n  fn build(setup: Setup) => $setup\n}\n");
        Assert.Contains("loop extends loop: environments can't extend each other in a circle.", Kscript("--env", "loop").Err);

        Write("environments/loop.kscript", "import KScript.Run\n\nenvironment loop extends missing {\n  fn build(setup: Setup) => $setup\n}\n");
        Assert.Contains("loop extends missing, but there is no environment missing in environments/.", Kscript("--env", "loop").Err);

        Write("environments/loop.kscript", "import KScript.Run\n\nenvironment loop {\n  fn build(setup: Setup) => 5\n}\n");
        Assert.Contains("loop's build returned", Kscript("--env", "loop").Err);

        Write("environments/loop.kscript", "import KScript.Run\n\nenvironment loop {\n  fn build(setup: Setup) => $setup->provide(['apache'])\n}\n");
        Assert.Contains("->provide() takes providers, such as MySql or MySql(version: '8.4')", Kscript("--env", "loop").Err);

        Write("environments/loop.kscript", "import KScript.Run\n\nenvironment loop {\n  fn build(setup: Setup) => $setup\n  fn other() => 1\n}\n");
        Assert.Contains("holds only its fn build(setup: Setup), not fn other", Kscript("--env", "loop").Err);
    }

    [Fact]
    public void Kscript_check_knows_the_settings_environments_and_providers_give()
    {
        Shop();
        var (code, output, error) = Kscript("check", "--all");
        Assert.True(code == 0, output + error);
        Assert.DoesNotContain("KS5010", output);
    }
}
