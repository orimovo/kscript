using KScript.Http;
using KScript.Pages;
using KScript.Projects;
using KScript.Runtime;

namespace KScript.Tests;

/// <summary>Errors are shown as KScript errors with their KScript calls, never as runtime exceptions, and a deleted working folder is survived.</summary>
public class ErrorReportTests
{
    private static string Written(Exception ex, string doing = null)
    {
        var w = new StringWriter();
        if (doing == null) ErrorReport.Write(w, ex);
        else ErrorReport.Write(w, doing, ex);
        return w.ToString();
    }

    [Fact]
    public void Dotnet_exceptions_become_KScript_error_types()
    {
        Assert.Equal("FileNotFound", ErrorReport.ToKScript(new FileNotFoundException("gone")).Type);
        Assert.Equal("Access", ErrorReport.ToKScript(new UnauthorizedAccessException("no")).Type);
        Assert.Equal("Cancelled", ErrorReport.ToKScript(new OperationCanceledException()).Type);
        Assert.Equal("Limit", ErrorReport.ToKScript(new InsufficientExecutionStackException()).Type);
        Assert.Equal("Limit", ErrorReport.ToKScript(new OutOfMemoryException()).Type);
        Assert.Equal("Context", ErrorReport.ToKScript(new BreakSignal()).Type);
        Assert.Equal(ErrorReport.InternalType, ErrorReport.ToKScript(new NullReferenceException()).Type);
        Assert.Equal("Config", ErrorReport.ToKScript(new ProjectConfigException("bad json")).Type);

        // Wrappers are unwrapped to the exception they carry.
        var inner = new IOException("disk");
        Assert.Equal("IO", ErrorReport.ToKScript(new AggregateException(new System.Reflection.TargetInvocationException(new TypeInitializationException("T", inner)))).Type);
        var kscript = new KScriptException("mine", "Value");
        Assert.Same(kscript, ErrorReport.ToKScript(new AggregateException(kscript)));
        Assert.Equal(ErrorReport.InternalType, ErrorReport.ToKScript(new AggregateException(new IOException("a"), new IOException("b"))).Type);
    }

    [Fact]
    public void Errors_print_in_the_cli_style_without_a_stack_trace()
    {
        string thrown;
        try { throw new InvalidOperationException("odd"); }
        catch (Exception ex) { thrown = Written(ex); }
        Assert.Equal("   ERROR  Error: odd\n", thrown.Replace("\r\n", "\n"));

        var located = new KScriptException("No variable $x.", "Name") { File = "/site/app.kscript", Line = 3, Column = 7 };
        Assert.Equal("   ERROR  app.kscript:3:7: Name: No variable $x.\n", Written(located).Replace("\r\n", "\n"));

        // A cause and what kscript was doing go on their own lines, under the message.
        var caused = new KScriptException("Saving failed.", "IO", new KScriptException("Disk full.", "IO"));
        Assert.Equal("   ERROR  Could not save.\n          IO: Saving failed.\n          Caused by IO: Disk full.\n", Written(caused, "Could not save.").Replace("\r\n", "\n"));

        // Something kscript didn't expect says so in a script's words, and where its crash report is.
        string bug = Written(new NullReferenceException("Object reference not set to an instance of an object."));
        Assert.Contains("ERROR  Internal: A value was missing (null) where one was needed.", bug);
        Assert.Contains("This is a problem in kscript, not in your script.", bug);
        Assert.Contains("crash report", bug);
        Assert.DoesNotContain("System.", bug);
        Assert.DoesNotContain("Object reference", bug);
    }

    [Fact]
    public void Internal_details_go_to_a_crash_report_never_on_screen()
    {
        string folder = Directory.CreateTempSubdirectory("kscript-crash").FullName;
        string before = CrashReports.Folder;
        try
        {
            CrashReports.Folder = folder;
            Exception thrown;
            try { throw new IndexOutOfRangeException(); }
            catch (Exception ex) { thrown = ex; }
            foreach (bool all in new[] { false, true })
            {
                string text = ErrorReport.Format(thrown, stackTrace: all);
                Assert.StartsWith("Internal: An index was past the end of a list.", text);
                Assert.DoesNotContain("System.", text);
                Assert.DoesNotContain(nameof(Internal_details_go_to_a_crash_report_never_on_screen), text);
            }
            // Printed twice (a log and the screen), it is saved once, with what a maintainer needs.
            string report = Assert.Single(Directory.GetFiles(folder, "crash-*.txt"));
            Assert.Contains(report, ErrorReport.Format(thrown));
            string saved = File.ReadAllText(report);
            Assert.Contains("Internal: An index was past the end of a list.", saved);
            Assert.Contains("System.IndexOutOfRangeException", saved);
            Assert.Contains(nameof(Internal_details_go_to_a_crash_report_never_on_screen), saved);

            // Only the newest are kept.
            for (int i = 0; i < CrashReports.Kept + 3; i++) ErrorReport.Format(new NullReferenceException());
            Assert.Equal(CrashReports.Kept, Directory.GetFiles(folder, "crash-*.txt").Length);

            // With nowhere to write, the message still asks for a report.
            CrashReports.Folder = null;
            Assert.EndsWith(GitHubProject.Url + "/issues.", ErrorReport.Format(new NullReferenceException()));
        }
        finally
        {
            CrashReports.Folder = before;
            Directory.Delete(folder, recursive: true);
        }

        Assert.True(ErrorReport.IsOn("1"));
        Assert.True(ErrorReport.IsOn("yes"));
        Assert.False(ErrorReport.IsOn("0"));
        Assert.False(ErrorReport.IsOn("false"));
        Assert.False(ErrorReport.IsOn(" "));
        Assert.False(ErrorReport.IsOn(null));
    }

    [Fact]
    public void Runtime_messages_are_said_in_a_scripts_words()
    {
        Assert.Equal("A value was out of range.", ErrorReport.ToKScript(new ArgumentOutOfRangeException("index")).Message);
        Assert.Equal("Argument", ErrorReport.ToKScript(new ArgumentNullException("value")).Type);
        Assert.Equal("A value was missing (null) where one was needed.", ErrorReport.ToKScript(new ArgumentNullException("value")).Message);
        Assert.Equal("There is no key 'id'.", ErrorReport.ToKScript(new KeyNotFoundException("The given key 'id' was not present in the dictionary.")).Message);
        Assert.Equal("Expected a string but got a number.", ErrorReport.ToKScript(new InvalidCastException("Unable to cast object of type 'System.Double' to type 'System.String'.")).Message);
        Assert.Equal("Expected a list but got a map.", ErrorReport.ToKScript(new InvalidCastException("Unable to cast object of type 'KScript.Runtime.ScriptMap' to type 'System.Collections.Generic.List`1[System.Object]'.")).Message);
        Assert.Equal("The list is empty.", ErrorReport.ToKScript(new InvalidOperationException("Sequence contains no elements")).Message);
        Assert.Equal("Math", ErrorReport.ToKScript(new DivideByZeroException()).Type);
        // A message kscript wrote itself is kept as it is.
        Assert.Equal("Ages can't be negative.", ErrorReport.ToKScript(new ArgumentException("Ages can't be negative.")).Message);
        Assert.Equal("Ages can't be negative.", ErrorReport.ToKScript(new ArgumentException("Ages can't be negative.", "age")).Message);
    }

    [Fact]
    public void An_error_in_a_function_lists_the_calls_that_led_there()
    {
        const string code = """
            fn total(items) {
              $sum = 0
              for item in $items {
                $sum = $sum + $item->length()
              }
              return $sum
            }

            fn report() => [1, 2]->map(fn(row) => total([$row]))

            fn deep(n) {
              if $n == 0 {
                return report()
              }
              return deep($n - 1)
            }

            echo deep(12)
            """;
        var error = Assert.Throws<KScriptException>(() => ScriptRunner.Run(code, path: Path.Combine(Path.GetTempPath(), "calls.kscript")));
        Assert.Equal("calls.kscript:4:26: Name: Numbers have no method ->length().", error.ToString());
        Assert.Equal(new[]
        {
            "in @total(), called at calls.kscript:9:39",
            "in fn(row), called by ->map() at calls.kscript:9:24",
            "in @report(), called at calls.kscript:13:12",
            "in @deep(), called at calls.kscript:15:10 (12 times)",
            "in @deep(), called at calls.kscript:18:6",
        }, ErrorReport.CallChainText(error, all: false).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(16, error.CallChain.Count);

        // Past eight lines the rest are counted, unless every call is asked for.
        const string chain = """
            fn a(n) => b($n)
            fn b(n) => c($n)
            fn c(n) => d($n)
            fn d(n) => e($n)
            fn e(n) => f($n)
            fn f(n) => g($n)
            fn g(n) => h($n)
            fn h(n) => i($n)
            fn i(n) => j($n)
            fn j(n) => $n->length()
            echo a(1)
            """;
        var deep = Assert.Throws<KScriptException>(() => ScriptRunner.Run(chain, path: Path.Combine(Path.GetTempPath(), "chain.kscript")));
        string[] shown = ErrorReport.CallChainText(deep, all: false).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(9, shown.Length);
        Assert.Equal("in @j(), called at chain.kscript:9:12", shown[0]);
        Assert.Equal("... and 2 more calls (--stack-trace shows them all)", shown[8]);
        string[] all = ErrorReport.CallChainText(deep, all: true).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(10, all.Length);
        Assert.Equal("in @a(), called at chain.kscript:11:6", all[^1]);

        // Printed, the calls go under the message; an error outside any function has none.
        string printed = Written(deep).Replace("\r\n", "\n");
        Assert.Contains("ERROR  chain.kscript:10:16: Name: Numbers have no method ->length().\n          in @j(), called at", printed);
        var top = Assert.Throws<KScriptException>(() => ScriptRunner.Run("echo 1->length()", path: Path.Combine(Path.GetTempPath(), "top.kscript")));
        Assert.Empty(top.CallChain);
        Assert.Equal(string.Empty, ErrorReport.CallChainText(top));
    }

    [Fact]
    public void The_stack_trace_option_is_taken_before_the_script_or_anywhere_for_a_command()
    {
        try
        {
            var serve = CommandLine.TakeGlobalOptions(new[] { "serve", "--stack-trace", "site" });
            Assert.Equal(new[] { "serve", "site" }, serve.Rest);
            Assert.True(serve.StackTrace);
            var script = CommandLine.TakeGlobalOptions(new[] { "--stack-trace", "app.kscript", "--stack-trace" });
            Assert.Equal(new[] { "app.kscript", "--stack-trace" }, script.Rest);
            Assert.True(script.StackTrace);
            var own = CommandLine.TakeGlobalOptions(new[] { "./app", "--stack-trace" });
            Assert.Equal(new[] { "./app", "--stack-trace" }, own.Rest);
            Assert.False(own.StackTrace);
        }
        finally
        {
            ErrorReport.StackTrace = false;
        }
    }

    [Fact]
    public void The_debug_option_runs_a_script_in_the_debugger_and_is_refused_for_other_commands()
    {
        var script = CommandLine.TakeGlobalOptions(new[] { "--debug", "--break", "12", "--break=lib/cart.kscript:4", "app.kscript", "--debug" });
        Assert.Equal(new[] { "app.kscript", "--debug" }, script.Rest);
        Assert.True(script.Debug);
        Assert.Equal(new[] { "12", "lib/cart.kscript:4" }, script.Breaks);
        Assert.False(script.StackTrace);

        // --break on its own turns the debugger on; kscript run --debug with no script debugs the entry script.
        Assert.True(CommandLine.TakeGlobalOptions(new[] { "run", "--break", "3", "app.kscript" }).Debug);
        Assert.True(CommandLine.TakeGlobalOptions(new[] { "run", "--debug" }).Debug);

        // The old --debug (stack traces) on a command says what it was renamed to.
        var renamed = Assert.Throws<ArgumentException>(() => CommandLine.TakeGlobalOptions(new[] { "serve", "--debug", "site" }));
        Assert.Contains("renamed to --stack-trace", renamed.Message);
        Assert.Throws<ArgumentException>(() => CommandLine.TakeGlobalOptions(new[] { "--break" }));
    }

    [Fact]
    public void Any_failure_in_a_command_prints_a_KScript_error()
    {
        // kscript.json that isn't JSON fails the check command with a Config error, not a .NET exception.
        string dir = Path.Combine(Path.GetTempPath(), "kscript-err-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "kscript.json"), "{ nope");
            File.WriteAllText(Path.Combine(dir, "app.kscript"), "echo 'hi'");
            var e = new StringWriter();
            new CommandLine { Out = new StringWriter(), Error = e }.Run(new[] { "serve", dir, "--port", "0" });
            Assert.StartsWith("   ERROR  Config: ", e.ToString());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Compiled_programs_and_crashed_threads_report_KScript_errors()
    {
        var e = new StringWriter();
        Assert.Equal(70, new CommandLine { Out = new StringWriter(), Error = e }.RunCompiledSafely(Path.Combine(Path.GetTempPath(), "no-such-manifest-" + Guid.NewGuid().ToString("N")), Array.Empty<string>()));
        Assert.StartsWith("   ERROR  ", e.ToString());

        TextWriter before = Console.Error;
        var console = new StringWriter();
        Console.SetError(console);
        string noColour = Environment.GetEnvironmentVariable("NO_COLOR");
        Environment.SetEnvironmentVariable("NO_COLOR", "1");
        try
        {
            Program.ReportUnhandled(null, new UnhandledExceptionEventArgs(new InvalidOperationException("boom"), true));
            Program.ReportUnhandled(null, new UnhandledExceptionEventArgs("not an exception", true));
        }
        finally
        {
            Console.SetError(before);
            Environment.SetEnvironmentVariable("NO_COLOR", noColour);
        }
        Assert.Equal("   ERROR  Error: boom\n", console.ToString().Replace("\r\n", "\n"));
    }

    /// <summary>Runs <paramref name="test"/> in a folder that it may delete. Linux and macOS only: Windows can't delete a process's folder.</summary>
    private static void InDeletableFolder(Action<string> test)
    {
        if (OperatingSystem.IsWindows()) return;
        string before = Directory.GetCurrentDirectory();
        string dir = Path.Combine(Path.GetTempPath(), "kscript-cwd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Directory.SetCurrentDirectory(dir);
            WorkingFolder.Remember();
            test(Directory.GetCurrentDirectory());
        }
        finally
        {
            Directory.SetCurrentDirectory(before);
            WorkingFolder.Remember();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_deleted_working_folder_is_a_clear_error()
    {
        InDeletableFolder(dir =>
        {
            Directory.Delete(dir);
            var error = Assert.Throws<KScriptException>(() => WorkingFolder.Current);
            Assert.Equal("FileNotFound", error.Type);
            Assert.Contains($"({dir}) no longer exists", error.Message);
            Assert.Throws<KScriptException>(WorkingFolder.Check);
            // The check kscript serve makes before requests trusts a look for a moment, then looks again, and keeps
            // looking while the folder is gone.
            Thread.Sleep(WorkingFolder.CheckEvery + 50);
            Assert.Throws<KScriptException>(WorkingFolder.CheckNowAndThen);
            Assert.Throws<KScriptException>(WorkingFolder.CheckNowAndThen);

            // Started in a folder that is already gone: the shell's PWD is what kscript remembers.
            string pwd = Environment.GetEnvironmentVariable("PWD");
            try
            {
                Environment.SetEnvironmentVariable("PWD", "/nowhere/at/all");
                WorkingFolder.Remember();
                Assert.Contains("(/nowhere/at/all)", Assert.Throws<KScriptException>(() => WorkingFolder.Current).Message);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PWD", pwd);
            }

            // The runtime's own exception for it says what happened too.
            Exception raw = Assert.ThrowsAny<IOException>(() => Directory.GetCurrentDirectory());
            Assert.Contains("no longer exists", ErrorReport.Format(raw));

            // A host made now doesn't fail until it needs the folder.
            var host = new KScriptHost(new StringWriter()) { WorkingDirectory = "/tmp" };
            Assert.Equal("/tmp", host.WorkingDirectory);
            Assert.Throws<KScriptException>(() => new KScriptHost(new StringWriter()).WorkingDirectory);

            // The CLI says so instead of crashing.
            var e = new StringWriter();
            Assert.Equal(1, new CommandLine { Out = new StringWriter(), Error = e }.Run(new[] { "fmt" }));
            Assert.Contains("ERROR  FileNotFound: The folder kscript was started in", e.ToString());
        });
    }

    [Fact]
    public void A_replaced_working_folder_is_gone_back_to()
    {
        InDeletableFolder(dir =>
        {
            Directory.Delete(dir);
            Directory.CreateDirectory(dir);
            Assert.Equal(dir, WorkingFolder.Current);
            Assert.Equal(dir, Directory.GetCurrentDirectory());
        });
    }

    [Fact]
    public void The_server_keeps_answering_after_its_folder_is_recreated()
    {
        // What happened in the bug report: kscript serve's folder was recreated, and each request then failed in getcwd.
        InDeletableFolder(dir =>
        {
            using var site = new TempSite(("routes.ks.xml", """
                <KScript.Routes>
                  <let name="hello" value="fn(request) => 'Hello ' + $request.path" />
                  <Get path="/hi" to="hello" />
                </KScript.Routes>
                """));
            var app = new HttpApp(site.Root, null);
            Directory.Delete(dir);
            PageResult answer = app.Handle(new ScriptMap { ["method"] = "GET", ["path"] = "/hi" });
            Assert.Equal(200, answer.Status);
            Assert.Equal("Hello /hi", answer.Body);
        });
    }
}
