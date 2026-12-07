using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// What most of these tests run, run once before them when they are timed: a script with functions, loops, typed
/// parameters, a caught error and a step limit, in each way a script can be compiled; and the built-in docs, which
/// a process builds once.
/// </summary>
public sealed class RuntimeWarmUp : ITestWarmUp
{
    private const string Script = """
        fn add(a: number, b: number) { return $a + $b }
        fn fib(n) {
            if $n < 2 { return $n }
            return @fib($n - 1) + @fib($n - 2)
        }
        fn run() {
            $t = 0
            $list = []
            for i in 0..200 {
                $t += @add($i, 1) % 7
                $list[$i] = "item {$i}"
            }
            while $t > 10 { $t = $t - 3 }
            return $t + @fib(12) + $list->count()
        }
        echo @run()
        echo @add('x', 1)
        """;

    public void Run()
    {
        KScript.Docs.DocsSite.Build();
        foreach (Compilation mode in new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full })
        {
            foreach (long? steps in new long?[] { null, 500 })
            {
                var options = new InterpreterOptions { Timeout = TimeSpan.FromSeconds(30), Compile = mode, MaxSteps = steps };
                try
                {
                    new Interpreter(KScriptHost.ForText(new StringWriter(), ""), options: options).RunText(Script, Path.Combine(Path.GetTempPath(), "warm-up.kscript"));
                }
                catch (KScriptException)
                {
                    // The type error and the step limit end the script, as they should.
                }
            }
        }
    }
}
