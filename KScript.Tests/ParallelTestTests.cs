using System.Text.RegularExpressions;
using System.Xml.Linq;

using KScript.Testing;

namespace KScript.Tests;

/// <summary>
/// kscript test --parallel: test files run in worker processes (this build's kscript), their results come back in
/// order, and the test graph, JUnit report and test.database config work as they do in one process.
/// </summary>
public sealed class ParallelTestTests : IDisposable
{
    private readonly Func<(string Program, string[] Arguments)> command = TestWorkers.Command;

    public ParallelTestTests()
    {
        // The workers are the kscript this suite built, beside the suite's own files.
        string kscript = Path.Combine(AppContext.BaseDirectory, "KScript" + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));
        TestWorkers.Command = () => (kscript, Array.Empty<string>());
    }

    public void Dispose() => TestWorkers.Command = command;

    private static (int Code, string Out, string Err) Test(string cwd, params string[] args)
    {
        var o = new StringWriter { NewLine = "\n" };
        var e = new StringWriter { NewLine = "\n" };
        int code = TestCommand.Run(args, o, e, default, false, cwd);
        return (code, o.ToString(), e.ToString());
    }

    /// <summary>The output without the lines that differ from run to run: how long it took and how many workers ran.</summary>
    private static string Steady(string output) =>
        Regex.Replace(string.Join("\n", output.Split('\n').Where(l => !l.Contains("Duration:") && !l.Contains("Parallel:") && !l.Contains("JUnit"))), @" \(\d+ ms\)", string.Empty);

    private static TempSite Project(string settings = "") => new TempSite(
        ("kscript.json", "{ \"name\": \"shop\"" + settings + " }"),
        ("lib/prices.kscript", "fn total(prices) => $prices->sum()\n"),
        ("tests/a.test.kscript", "import \"../lib/prices.kscript\"\n\ntest(name: 'adds up') {\n  expect(total([1, 2]), equals: 3)\n}\n"),
        ("tests/b.test.kscript", "test(name: 'multiplies') {\n  expect(2 * 3, equals: 6)\n}\n\ntest(name: 'divides') {\n  expect(6 / 4, equals: 2)\n}\n"),
        ("tests/c.test.kscript", "test(name: 'knows its worker') {\n  expect(@env('KSCRIPT_TEST_WORKER'), equals: 'none')\n}\n"),
        ("tests/d.test.kscript", "test(name: 'subtracts') {\n  expect(5 - 2, equals: 3)\n}\n"));

    [Fact]
    public void A_parallel_run_shows_what_a_run_in_one_process_shows()
    {
        using var site = Project();
        string junit = Path.Combine(site.Root, "results.xml");

        var one = Test(site.Root, "--all");
        var parallel = Test(site.Root, "--all", "--parallel", "2", "--junit", junit);

        Assert.Equal(1, one.Code);
        Assert.Equal(1, parallel.Code);
        Assert.Contains("Parallel: 2 workers", parallel.Out);
        Assert.DoesNotContain("Parallel:", one.Out);
        // The same files in the same order, with the same results, whichever worker ran each one.
        Assert.Equal(Steady(one.Out).Replace("equal 'none', but it was null", "?"), Regex.Replace(Steady(parallel.Out), @"equal 'none', but it was '[12]'", "?"));
        Assert.Contains("2 failed, 3 passed, 5 total", parallel.Out);

        // Each worker has its number in KSCRIPT_TEST_WORKER; one process has none.
        Assert.Matches(@"but it was '[12]'", parallel.Out);

        // The JUnit report has every file, from every worker.
        XDocument report = XDocument.Load(junit);
        Assert.Equal("5", report.Root!.Attribute("tests")!.Value);
        Assert.Equal(4, report.Root.Elements("testsuite").Count());
    }

    [Fact]
    public void Kscript_json_turns_it_on_and_no_parallel_turns_it_off()
    {
        using var site = Project(", \"test\": { \"parallel\": 2 }");

        Assert.Contains("Parallel: 2 workers", Test(site.Root, "--all").Out);
        Assert.DoesNotContain("Parallel:", Test(site.Root, "--all", "--no-parallel").Out);
        // One file to run needs no workers.
        Assert.DoesNotContain("Parallel:", Test(site.Root, Path.Combine(site.Root, "tests", "d.test.kscript")).Out);

        var (code, _, error) = Test(site.Root, "--parallel", "0");
        Assert.Equal(KScript.ExitCodes.Usage, code);
        Assert.Contains("--parallel takes a number of workers of 1 or more", error);

        site.Write("kscript.json", "{ \"name\": \"shop\", \"test\": { \"parallel\": \"lots\" } }");
        Assert.Contains("test.parallel should be true", string.Join("\n", KScript.Projects.ProjectConfig.FindAndLoad(site.Root)!.Warnings));
        site.Write("kscript.json", "{ \"name\": \"shop\", \"test\": { \"parallel\": true } }");
        var config = KScript.Projects.ProjectConfig.FindAndLoad(site.Root)!;
        Assert.True(config.Test.Parallel);
        Assert.Null(config.Test.Workers);
    }

    [Fact]
    public void Workers_record_what_each_test_reached_for_the_next_run()
    {
        string ci = Environment.GetEnvironmentVariable("CI");
        Environment.SetEnvironmentVariable("CI", null);
        try
        {
            using var site = Project();
            Test(site.Root, "--parallel", "2");

            // Nothing changed: only the two failing tests run again.
            var again = Test(site.Root, "--parallel", "2");
            Assert.Contains("2 failed, 3 unchanged since the last run", again.Out);

            // A change to total() reruns the test that called it, which a worker recorded.
            site.Write("lib/prices.kscript", "fn total(prices) => $prices->sum() + 0\n");
            var changed = Test(site.Root, "--parallel", "2");
            Assert.Contains("✓ adds up", changed.Out);
            Assert.Contains("2 failed, 1 passed, 2 unchanged since the last run", changed.Out);

            Assert.Contains("2 failed, 3 not run (passed last time)", Test(site.Root, "--failed", "--parallel", "2").Out);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CI", ci);
        }
    }

    [Fact]
    public void Each_worker_gets_its_own_copy_of_the_configured_database()
    {
        string product = "import KScript.Data\nimport \"../models/product.kscript\"\n\ntest(name: 'starts empty and saves') {\n  expect(Product->count(), equals: 0)\n  Product->create(sku: 'TEA', name: 'Tea', price: 5)\n  expect(Product->count(), equals: 1)\n}\n";
        using var site = new TempSite(
            ("kscript.json", "{ \"name\": \"shop\", \"test\": { \"database\": \"config\" }, \"config\": { \"database\": { \"connections\": { \"main\": { \"url\": \"sqlite:data/shop.sqlite\" } } } } }"),
            ("models/product.kscript", "import KScript.Data\n\nmodel Product(unique: [sku]) {\n  sku: string(max: 20)\n  name: string(max: 120)\n  price: number(min: 0)\n}\n"),
            ("tests/a.test.kscript", product),
            ("tests/b.test.kscript", product),
            ("tests/c.test.kscript", product));

        var (code, output, _) = Test(site.Root, "--all", "--parallel", "2");

        Assert.True(code == 0, output);
        // Made fresh from the models in each worker, beside the configured file, which the run never touched.
        Assert.True(File.Exists(Path.Combine(site.Root, "data", "shop_test_1.sqlite")));
        Assert.True(File.Exists(Path.Combine(site.Root, "data", "shop_test_2.sqlite")));
        Assert.False(File.Exists(Path.Combine(site.Root, "data", "shop.sqlite")));
    }

    [Fact]
    public void A_worker_that_cannot_start_fails_its_files()
    {
        using var site = Project();
        TestWorkers.Command = () => (Path.Combine(site.Root, "no-such-kscript"), Array.Empty<string>());

        var (code, output, _) = Test(site.Root, "--all", "--parallel", "2");

        Assert.Equal(1, code);
        Assert.Contains("FAIL  tests/a.test.kscript", output);
        Assert.Contains("didn't start", output);
    }
}
