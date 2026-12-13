using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using KScript.Docs;
using KScript.Language.Catalog;
using KScript.Metadata;
using KScript.Runtime;
using KScript.Runtime.Timing;

namespace KScript.Tests;

/// <summary>
/// Kyle (7 December 2026): every built-in has a performance budget, a new one can't merge without one, and going over
/// it fails CI. benchmarks/budgets.json holds, for every built-in method, command and statement, what one call cost when
/// it was recorded: its own time (on the reference machine, see <see cref="MachineSpeed"/>) and the memory it allocated
/// itself. These tests time the same calls again from the code that already has to run for every built-in (the method
/// guides' examples, the docs' runnable examples and the samples' tests) under the --timings recorder, and fail when
/// <list type="bullet">
/// <item>a call allocates more than <see cref="ByteSlack"/> times its recorded bytes (plus <see cref="ByteFloor"/>):
/// memory is the same on every machine, so this is close to exact;</item>
/// <item>a call takes more than <see cref="TimeSlack"/> times its recorded time on this machine (plus
/// <see cref="TimeFloorMicroseconds"/>) at every one of up to <see cref="Rechecks"/> more looks, with the machine's speed measured
/// again each time and the garbage collector's pauses left out: time is noisy on
/// shared runners, so only a real slowdown gets past that;</item>
/// <item>a built-in in the catalog has no budget (it must be recorded), or a budget names one that no longer exists.</item>
/// </list>
/// Record the budgets (after adding a built-in, or making one faster or slower on purpose) with
/// <c>KSCRIPT_RECORD_BUDGETS=1 dotnet test -c Release --filter BuiltInBudgetTests</c>, and commit the file: the diff
/// shows every budget that moved. A built-in no example calls yet is listed in <see cref="Unmeasured"/>, which may
/// only shrink.
/// </summary>
[Collection("KScript.UI")]
public class BuiltInBudgetTests
{
    /// <summary>How many times its recorded bytes a call may allocate.</summary>
    public const double ByteSlack = 1.25;

    /// <summary>
    /// Bytes a call may allocate over its budget whatever the budget: a few calls (@move, set-&gt;any) allocate about 2 KB
    /// more in some runs than others, from file system and cache work that differs from process to process.
    /// </summary>
    public const long ByteFloor = 2048;

    /// <summary>How many times its recorded time (scaled to this machine) a call may take: the 3x Kyle chose.</summary>
    public const double TimeSlack = 3;

    /// <summary>Microseconds a call may take over its scaled budget whatever the budget, below what the timer can tell apart.</summary>
    public const double TimeFloorMicroseconds = 10;

    /// <summary>How many more times the calls over their time budget are measured before the test fails.</summary>
    public const int Rechecks = 4;

    /// <summary>
    /// The environment variable that turns the timing check on. It runs in a test process of its own:
    /// <c>KSCRIPT_CHECK_BUDGETS=1 dotnet test KScript.Tests -c Release --filter BuiltInBudgetTests</c>.
    /// </summary>
    public const string CheckVariable = "KSCRIPT_CHECK_BUDGETS";

    /// <summary>The environment variable that makes the tests write benchmarks/budgets.json instead of checking it.</summary>
    public const string RecordVariable = "KSCRIPT_RECORD_BUDGETS";

    private static string FilePath => Path.Combine(Conventions.CliConventionTests.RepoRoot(), "benchmarks", "budgets.json");

    /// <summary>
    /// Built-ins no example calls, so nothing can measure them yet, as their budget names. Nothing may be added: a new
    /// built-in comes with an example that calls it. A name that gets measured comes out (the test says so).
    /// </summary>
    public static readonly HashSet<string> Unmeasured = new(StringComparer.Ordinal)
    {
        // UNMEASURED-START
        "@adjust_lightness",
        "@alpha",
        "@app_folders",
        "@app_name",
        "@asset_url",
        "@attempt",
        "@authorize",
        "@between",
        "@can",
        "@cannot",
        "@close_window",
        "@contrast_color",
        "@css_var",
        "@css_vars",
        "@darken",
        "@dispatch_event",
        "@document_templates",
        "@down",
        "@download",
        "@etag",
        "@fail",
        "@file_users",
        "@fluid",
        "@inject",
        "@intended",
        "@is_confirmed",
        "@latex_escape",
        "@lighten",
        "@live_download",
        "@live_redirect",
        "@locale_path",
        "@login",
        "@logout",
        "@mix",
        "@oidc_abort",
        "@oidc_account_deleted",
        "@oidc_connections",
        "@oidc_consent",
        "@oidc_data_exports",
        "@oidc_disconnect",
        "@oidc_interaction",
        "@oidc_subscriptions",
        "@openid_finish",
        "@openid_logout_url",
        "@openid_notice",
        "@openid_question",
        "@openid_start",
        "@passkey",
        "@query_string",
        "@rate_limited",
        "@redirect_back",
        "@release_job",
        "@reset_password",
        "@reset_token",
        "@revoke_passkey",
        "@revoke_token",
        "@route",
        "@route_is",
        "@route_match",
        "@routes",
        "@run",
        "@signed_url",
        "@sitemap",
        "@skip_render",
        "@stream",
        "@stylesheet",
        "@up",
        "@verification_token",
        "@verify_email",
        "@without_overlapping",
        "model->decrement",
        "model->delete",
        "model->distinct",
        "model->exists",
        "model->first_or_fail",
        "model->force_delete",
        "model->get",
        "model->increment",
        "model->limit",
        "model->lock_for_update",
        "model->or_where",
        "model->restore",
        "model->skip_locked",
        "model->sole",
        "model->sql",
        "model->update",
        "model->value",
        "query->with_count",
        "statement Abstract",
        "statement Any",
        "statement Author",
        "statement Bibliography",
        "statement Box",
        "statement Button",
        "statement CheckBox",
        "statement Code",
        "statement Column",
        "statement Contents",
        "statement Delete",
        "statement Document",
        "statement Down",
        "statement DropIndex",
        "statement DropTable",
        "statement Figure",
        "statement Grid",
        "statement Invoice",
        "statement Item",
        "statement Key",
        "statement Latex",
        "statement Letter",
        "statement List",
        "statement Markdown",
        "statement Math",
        "statement Middleware",
        "statement Options",
        "statement PageBreak",
        "statement Paragraph",
        "statement Patch",
        "statement Put",
        "statement Quote",
        "statement RenameField",
        "statement RenameTable",
        "statement Resource",
        "statement Route",
        "statement Row",
        "statement Rule",
        "statement Run",
        "statement Schedule",
        "statement Section",
        "statement Select",
        "statement Slider",
        "statement Source",
        "statement Spacer",
        "statement Sql",
        "statement Table",
        "statement Task",
        "statement TextBox",
        "statement Timer",
        "statement Tr",
        "statement VSpace",
        "statement break",
        "statement case",
        "statement catch",
        "statement construct",
        "statement continue",
        "statement default",
        "statement elif",
        "statement else",
        "statement environment",
        "statement event",
        "statement field",
        "statement finally",
        "statement item",
        "statement kscript",
        "statement listener",
        "statement llm",
        "statement normalize",
        "statement picker",
        "statement policy",
        "statement set",
        "statement translations",
        "statement validate",
        "statement value",
        // UNMEASURED-END
    };

    /// <summary>
    /// One built-in's cost per call: its own time in microseconds (on the reference machine) and bytes. Measured over
    /// several rounds, <see cref="Bytes"/> is the fewest a round saw and <see cref="MostBytes"/> the most: a check uses
    /// the fewest and a recording keeps the most, since a call now and then pays for something that lasts (a cache, a
    /// longer path), and the budget shouldn't fail on the round that happened to pay it.
    /// </summary>
    public sealed record Cost(double Microseconds, long Bytes, long MostBytes = 0);

    /// <summary>The name a budget goes under: <c>list-&gt;map</c>, <c>-&gt;type</c>, <c>@read_file</c>, <c>statement each</c>.</summary>
    internal static string Name(TimingKind kind, string name) => kind switch
    {
        TimingKind.Method => name,
        TimingKind.Command => name,
        TimingKind.Element => "statement " + name,
        _ => null,
    };

    /// <summary>Every built-in the catalog has, by the name its budget goes under.</summary>
    internal static SortedSet<string> CatalogNames()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        LanguageCatalog catalog = LanguageCatalog.Default;
        foreach (CallableInfo m in catalog.Methods.Where(m => !m.Planned && m.Deprecated == null))
            names.Add((m.ReceiverType == KType.Any || string.IsNullOrEmpty(m.ReceiverType) ? string.Empty : m.ReceiverType) + "->" + m.Name);
        foreach (CallableInfo c in catalog.Commands.Where(c => !c.Planned && c.Deprecated == null))
            names.Add("@" + c.Name);
        // budget(...) is left out: what it costs is its body's, which its own within: and allocates: judge.
        foreach (ElementInfo e in catalog.Elements.Where(e => !e.Planned && e.Context != ElementContext.Page && e.Name != "budget"))
            names.Add("statement " + (e.Name == "do" ? "statements" : e.Name));
        return names;
    }

    /// <summary>
    /// Runs every example once to warm up, then <paramref name="rounds"/> more times, each under a fresh recorder, and
    /// keeps each built-in's quickest time per call and fewest bytes per call, both scaled for this machine's speed.
    /// </summary>
    internal static Dictionary<string, Cost> Measure(int rounds = 2, bool warmUp = true)
    {
        var examples = Examples().ToList();
        if (warmUp) RunAll(examples);
        var best = new Dictionary<string, Cost>(StringComparer.Ordinal);
        for (int round = 0; round < rounds; round++)
        {
            // Start each round with the heap swept, so a collection the last round left owing doesn't land on one call.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            double slowdown = MachineSpeed.Remeasure();
            TimingRecorder recorder = new TimingRecorder(eventLimit: 0);
            TimingRecorder saved = Timings.Recorder;
            Timings.Recorder = recorder;
            try
            {
                RunAll(examples);
            }
            finally
            {
                Timings.Recorder = saved;
            }
            foreach (IGrouping<string, TimingTotal> group in recorder.Totals().GroupBy(t => Name(t.Kind, t.Name)).Where(g => g.Key != null))
            {
                long calls = group.Sum(t => t.Count);
                // A garbage collection pauses whichever call is running: that is the heap's cost, not the call's.
                double micros = Math.Max(0, group.Sum(t => (t.Self - t.SelfPause).TotalMicroseconds)) / calls / slowdown;
                long bytes = group.Sum(t => t.SelfBytes) / calls;
                best[group.Key] = best.TryGetValue(group.Key, out Cost seen)
                    ? new Cost(Math.Min(seen.Microseconds, micros), Math.Min(seen.Bytes, bytes), Math.Max(seen.MostBytes, bytes))
                    : new Cost(micros, bytes, bytes);
            }
        }
        return best;
    }

    /// <summary>The code every built-in already has to run: the method guides' examples and the docs' runnable ones.</summary>
    private static IEnumerable<Action> Examples()
    {
        // Desktop statements need a window session, but no display or event loop.
        yield return () =>
        {
            var previous = UI.UIPackage.Host;
            UI.UIPackage.Host = _ => { };
            try { ScriptRunner.Run(UIDesktopCoverageTests.MenuExample, path: "notes.kscript"); }
            finally { UI.UIPackage.Host = previous; }
        };
        foreach (var example in MethodGuideTests.RunnableExamples())
            yield return () => MethodGuideTests.RunExample(example.Code, example.Files);
        foreach (var (_, format, code, input) in DocsTests.Examples().Where(e => e.Format == "kscript"))
            yield return () => Playground.Run(code, format, input);
        string root = Conventions.CliConventionTests.RepoRoot();
        foreach (string file in KScript.Testing.TestRunner.Discover(SampleFolders.Select(f => Path.Combine(root, f))))
            yield return () => KScript.Testing.TestRunner.RunFile(file, new KScript.Testing.TestRunSettings { BaseDirectory = root });
    }

    /// <summary>The samples whose tests CI runs (.github/scripts/check-samples.sh), so their calls are timed too.</summary>
    private static readonly string[] SampleFolders =
    {
        "samples/scripts", "samples/xml", "samples/life-lab", "samples/auth-app", "samples/queue-app", "samples/data", "samples/task-board", "samples/chat",
    };

    private static void RunAll(List<Action> examples)
    {
        Action<TimeSpan, CancellationToken> pause = Playground.Pause;
        // A wait in an example would only spend the time.
        Playground.Pause = (_, _) => { };
        try
        {
            foreach (Action example in examples)
            {
                try
                {
                    example();
                }
                catch (KScriptException)
                {
                    // An example that fails is MethodGuideTests' or DocsTests' to report; what it called still counts.
                }
            }
        }
        finally
        {
            Playground.Pause = pause;
        }
    }

    #region The budgets file

    /// <summary>The budgets in benchmarks/budgets.json, by name.</summary>
    internal static SortedDictionary<string, Cost> Load()
    {
        var budgets = new SortedDictionary<string, Cost>(StringComparer.Ordinal);
        if (!File.Exists(FilePath)) return budgets;
        JsonObject file = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        foreach ((string name, JsonNode value) in file["built_ins"]!.AsObject())
            budgets[name] = new Cost(value!["microseconds"]!.GetValue<double>(), value["bytes"]!.GetValue<long>());
        return budgets;
    }

    private static void Save(IEnumerable<KeyValuePair<string, Cost>> costs)
    {
        var builtIns = new JsonObject();
        foreach ((string name, Cost cost) in costs.OrderBy(c => c.Key, StringComparer.Ordinal))
            builtIns[name] = new JsonObject
            {
                // A tenth of a microsecond is below what one call can be timed to.
                ["microseconds"] = Math.Max(0.1, Math.Round(cost.Microseconds, 1)),
                ["bytes"] = cost.MostBytes,
            };
        var file = new JsonObject
        {
            ["about"] = "What one call of each built-in cost when it was recorded: its own time in microseconds on the reference machine, and the bytes it allocated itself. "
                + "BuiltInBudgetTests fails CI when a call takes over 3 times its time (scaled to the machine) or 1.25 times its bytes. "
                + "Record again with: KSCRIPT_RECORD_BUDGETS=1 dotnet test KScript.Tests -c Release --filter BuiltInBudgetTests",
            ["built_ins"] = builtIns,
        };
        File.WriteAllText(FilePath, file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n");
    }

    /// <summary>Writes the names nothing measures into <see cref="Unmeasured"/> in this file.</summary>
    private static void SaveUnmeasured(IEnumerable<string> names)
    {
        string path = Path.Combine(Conventions.CliConventionTests.RepoRoot(), "KScript.Tests", "BuiltInBudgetTests.cs");
        string source = File.ReadAllText(path);
        int start = source.IndexOf("// UNMEASURED-START", StringComparison.Ordinal);
        int end = source.IndexOf("        // UNMEASURED-END", StringComparison.Ordinal);
        string lines = string.Concat(names.Select(n => $"        \"{n}\",\n"));
        File.WriteAllText(path, source[..(start + "// UNMEASURED-START\n".Length)] + lines + source[end..]);
    }

    #endregion

    [Fact]
    public void Every_built_in_has_a_budget()
    {
        SortedSet<string> catalog = CatalogNames();
        SortedDictionary<string, Cost> budgets = Load();
        if (Environment.GetEnvironmentVariable(RecordVariable) == "1") return;
        var missing = catalog.Where(n => !budgets.ContainsKey(n) && !Unmeasured.Contains(n)).ToList();
        Assert.True(missing.Count == 0,
            $"These built-ins have no performance budget in benchmarks/budgets.json. Give each an example that calls it (its guide section, a docs example or a sample test), "
            + $"then record: {RecordVariable}=1 dotnet test KScript.Tests -c Release --filter BuiltInBudgetTests\n" + string.Join("\n", missing));
        var gone = budgets.Keys.Concat(Unmeasured).Where(n => !catalog.Contains(n)).ToList();
        Assert.True(gone.Count == 0, "benchmarks/budgets.json or BuiltInBudgetTests.Unmeasured names built-ins that no longer exist: " + string.Join(", ", gone));
        var both = budgets.Keys.Where(Unmeasured.Contains).ToList();
        Assert.True(both.Count == 0, "These have a budget now, so they come out of BuiltInBudgetTests.Unmeasured: " + string.Join(", ", both));
    }

    [Fact]
    public void Every_built_in_stays_within_its_budget()
    {
        // The calls are timed in a test process of their own, as they were recorded: beside the other tests, the
        // caches, databases and files those leave behind change what a call costs (a check that hits a warm cache
        // allocates 2 KB; a cold one 700 KB). CI's "Budgets (linux)" job sets the variable. The budgets were
        // recorded on Linux, and the memory a call allocates differs a little from one operating system to the next.
        if (Environment.GetEnvironmentVariable(CheckVariable) != "1" && Environment.GetEnvironmentVariable(RecordVariable) != "1") return;
        Assert.True(OperatingSystem.IsLinux(), "The budgets were recorded on Linux; check them there.");
        SortedSet<string> catalog = CatalogNames();
        bool record = Environment.GetEnvironmentVariable(RecordVariable) == "1";
        Dictionary<string, Cost> measured = Measure(record ? 4 : 3);
        if (record)
        {
            Save(measured.Where(m => catalog.Contains(m.Key)));
            SaveUnmeasured(catalog.Where(n => !measured.ContainsKey(n)));
            return;
        }

        SortedDictionary<string, Cost> budgets = Load();
        var problems = new List<string>();
        var slow = new List<string>();
        foreach ((string name, Cost budget) in budgets)
        {
            if (!measured.TryGetValue(name, out Cost cost))
            {
                problems.Add($"{name}: nothing called it, so its budget can't be checked. Its example may have gone: give it one that calls it.");
                continue;
            }
            if (cost.Bytes > budget.Bytes * ByteSlack + ByteFloor)
                problems.Add($"{name}: one call allocated {cost.Bytes:N0} bytes, over its budget of {budget.Bytes:N0} (it may take {ByteSlack}x plus {ByteFloor}).");
            if (OverTime(cost, budget)) slow.Add(name);
        }
        // More looks at the slow ones before failing: CI runners have busy moments, and a call that reads a file or
        // hashes a password is timed over only a few calls, so one slow moment can put it over. A call fails only when
        // every look finds it slow; the quickest look is the one that counts.
        for (int look = 0; look < Rechecks && slow.Count > 0; look++)
        {
            Dictionary<string, Cost> again = Measure(1, warmUp: false);
            slow = slow.Where(name =>
            {
                if (again.TryGetValue(name, out Cost next) && next.Microseconds < measured[name].Microseconds)
                    measured[name] = next with { Bytes = measured[name].Bytes };
                return OverTime(measured[name], budgets[name]);
            }).ToList();
        }
        foreach (string name in slow)
            problems.Add($"{name}: one call took {measured[name].Microseconds:0.0} µs on the reference machine's scale at best over {Rechecks + 3} looks, over {TimeSlack}x its budget of {budgets[name].Microseconds:0.0} µs. kscript --timings on its example shows where the time goes.");
        var measurable = Unmeasured.Where(measured.ContainsKey).ToList();
        if (measurable.Count > 0) problems.Add("Something calls these now, so record their budgets and take them out of Unmeasured: " + string.Join(", ", measurable));
        Assert.True(problems.Count == 0,
            $"{problems.Count} built-ins are over their performance budgets. If one is slower or bigger on purpose, record the budgets again "
            + $"({RecordVariable}=1 dotnet test KScript.Tests -c Release --filter BuiltInBudgetTests) and say why in the pull request.\n" + string.Join("\n", problems));
    }

    private static bool OverTime(Cost cost, Cost budget) =>
        MachineSpeed.TimeChecked && cost.Microseconds > budget.Microseconds * TimeSlack + TimeFloorMicroseconds;
}
