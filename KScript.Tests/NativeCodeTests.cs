using System.Globalization;

using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// Number functions that call functions like them (fib's kind) run as machine code on x64 Linux (see
/// FastBlocks.Native). Each program here must print the same thing, or stop with the same error at the same place,
/// with the machine code as without it in each compiled mode, and the same as the interpreter where the step limit
/// doesn't come into it.
/// </summary>
public class NativeCodeTests
{
    private static (string Output, string Error) Run(string code, Compilation compile, bool native, long? maxSteps = null, int? depth = null)
    {
        var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var options = new InterpreterOptions { Timeout = TimeSpan.FromSeconds(20), Compile = compile, MaxSteps = maxSteps };
        if (depth is int most) options.MaxCallDepth = most;
        try
        {
            var interpreter = new Interpreter(KScriptHost.ForText(output, ""), options: options) { NoNative = !native };
            interpreter.RunText(code, Path.Combine(Path.GetTempPath(), "native.kscript"));
            return (output.ToString(), null);
        }
        catch (KScriptException e)
        {
            return (output.ToString(), $"{e.Type}: {e.Message} @{e.Line}:{e.Column}");
        }
    }

    private static readonly Compilation[] Compiled = [Compilation.Scopes, Compilation.Regions, Compilation.Full];

    /// <summary>The same with machine code as without it in each mode, and the same as the interpreter.</summary>
    private static void Same(string code, string output = null, string error = null, int? depth = null)
    {
        var interpreted = Run(code, Compilation.Off, native: false, depth: depth);
        if (output != null) Assert.Equal((output, error), interpreted);
        foreach (Compilation mode in Compiled)
        {
            Assert.Equal(interpreted, Run(code, mode, native: false, depth: depth));
            Assert.Equal(interpreted, Run(code, mode, native: true, depth: depth));
        }
    }

    [Fact]
    public void RecursiveNumberFunctionsGiveWhatTheInterpreterGives()
    {
        Same("""
            fn fib(n: int): int {
                if $n < 2 => return $n
                return @fib($n - 1) + @fib($n - 2)
            }
            fn isEven(n: int) {
                if $n == 0 => return 1
                return @isOdd($n - 1)
            }
            fn isOdd(n: int) {
                if $n == 0 => return 0
                return @isEven($n - 1)
            }
            fn gcd(a: int, b: int): int {
                if $b == 0 => return $a
                return @gcd($b, $a % $b)
            }
            fn ack(m: int, n: int): int {
                if $m == 0 => return $n + 1
                if $n == 0 => return @ack($m - 1, 1)
                return @ack($m - 1, @ack($m, $n - 1))
            }
            fn halves(x: number) {
                if $x < 1 => return $x
                return @halves($x / 2)
            }
            echo @fib(20)
            echo [@isEven(10), @isEven(7), @isOdd(7)]
            echo [@gcd(1071, 462), @gcd(-48, 18), @gcd(17, -5)]
            echo @ack(2, 3)
            echo @halves(1000)
            """, "6765\n1, 0, 1\n21, 6, -1\n9\n0.9765625\n");
    }

    [Fact]
    public void ChainsAndConditionsGiveWhatTheInterpreterGives()
    {
        Same("""
            fn collatz(n: int, steps: int): int {
                if $n == 1 {
                    return $steps
                } elif $n % 2 == 0 {
                    return @collatz($n / 2, $steps + 1)
                } else {
                    return @collatz($n * 3 + 1, $steps + 1)
                }
            }
            fn between(n: number, low: number, high: number): int {
                if $n < $low or $n > $high => return 0
                if $n >= $low and $n <= $high and $n != 5 => return 1 + @between($n + 100, $low, $high)
                return 2
            }
            fn many(a: int, b: int, c: int, d: int, e: int, f: int, g: int, h: int): int {
                if $a <= 0 => return $b + $c + $d + $e + $f + $g + $h
                return @many($a - 1, $b, $c * 2, $d, $e - 1, $f, $g, $h + 1)
            }
            fn last(n: int) {
                if $n > 3 { return @last($n - 1) }
                if $n == 3 { return 30 }
            }
            echo @collatz(27, 0)
            echo [@between(3, 0, 10), @between(5, 0, 10), @between(-1, 0, 10)]
            echo @many(5, 1, 1, 1, 1, 1, 1, 1)
            echo @last(10)
            echo @last(2)
            """);
    }

    [Fact]
    public void WhatTheNumbersCantAnswerGoesTheUsualWay()
    {
        // Past the safe whole numbers, a value an int parameter doesn't take, remainders of negatives and fractions.
        Same("""
            fn grow(n: int): int {
                if $n < 1 => return 1
                return @grow($n - 1) * 3
            }
            fn down(n: int) {
                if $n < 1 => return 0
                return @down($n - 0.5)
            }
            fn rest(n: number, by: number) {
                if $n < 0 => return $n % $by
                return @rest($n - 10, $by) + $n % 7
            }
            fn part(n: number): int {
                if $n < 1 => return $n
                return @part($n - 1)
            }
            echo @grow(10)
            echo @grow(40)
            echo @rest(35, 4)
            echo @rest(35.5, 2.5)
            echo @part(5)
            echo @part(5.5)
            echo @down(3)
            """);
    }

    // The first branch visits repeated arguments from shallower calls before the second branch reaches them.
    private const string RepeatedBranches = """
        fn branches(n: int): int {
            if $n <= 1 => return 1
            return @branches($n - 2) + @branches($n - 1)
        }
        echo @branches(12)
        echo @branches(22)
        """;

    [Theory]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(16017)]
    public void RepeatedNumericCallsChargeEveryStatement(int limit)
    {
        var expected = Run(RepeatedBranches, Compilation.Scopes, native: false, maxSteps: limit);
        Assert.NotNull(expected.Error);
        foreach (Compilation mode in Compiled)
            Assert.Equal(expected, Run(RepeatedBranches, mode, native: false, maxSteps: limit));
    }

    [Fact]
    public void RepeatedNumericCallsStillReachTheDepthLimit()
    {
        var expected = Run(RepeatedBranches, Compilation.Scopes, native: false, depth: 19);
        Assert.NotNull(expected.Error);
        Assert.Equal("233\n", expected.Output);
        foreach (Compilation mode in Compiled)
            Assert.Equal(expected, Run(RepeatedBranches, mode, native: false, depth: 19));
    }

    [Fact]
    public void RepeatedNumericCallsKeepBothSignsOfZero()
    {
        const string code = """
            import KScript.Math
            fn signs(n: number): number {
                if $n == 0 => return $n
                if $n == 1 => return @signs(0) * -1 + @signs(-0)
                return @signs($n - 1) + @signs($n - 1)
            }
            echo @degrees(@atan2(@signs(11), -1))
            """;
        Assert.Equal(("-180\n", (string)null), Run(code, Compilation.Regions, native: false));
    }

    [Fact]
    public void AColdRecursiveTableKeepsCountingWhileCallsUnwind()
    {
        const string code = """
            fn parts(n: int): int {
                if $n >= 256 => return 1
                if $n == 1 => return @parts(2) + @parts(2)
                return @parts($n * 2) + @parts($n * 2 + 1)
            }
            echo @parts(1)
            """;
        foreach (int? limit in new int?[] { 200, 1200, null })
        {
            var expected = Run(code, Compilation.Scopes, native: false, maxSteps: limit);
            foreach (Compilation mode in Compiled)
                Assert.Equal(expected, Run(code, mode, native: false, maxSteps: limit));
        }
    }

    [Fact]
    public void TooDeepStopsWhereItDoesWithoutTheMachineCode()
    {
        Same("""
            fn deep(n: int): int {
                if $n < 1 => return 0
                return @deep($n - 1) + 1
            }
            echo @deep(50)
            echo @deep(500)
            """, depth: 100);
    }

    [Fact]
    public void TheStepLimitStopsWhereItDoesWithoutTheMachineCode()
    {
        const string code = """
            fn fib(n: int): int {
                if $n < 2 => return $n
                return @fib($n - 1) + @fib($n - 2)
            }
            echo @fib(10)
            echo @fib(25)
            """;
        foreach (Compilation mode in Compiled)
        {
            var typed = Run(code, mode, native: false, maxSteps: 50_000);
            Assert.NotNull(typed.Error);
            Assert.Equal(typed, Run(code, mode, native: true, maxSteps: 50_000));
        }
    }

    [Fact]
    public void NumberLoopsGiveWhatTheInterpreterGives()
    {
        // Sums kept in a number, remainders of negatives, sums that pass the safe whole numbers part way (the loop
        // goes on typed from that turn), fractions a remainder can't take, and a set that isn't a sum.
        Same("""
            $total = 0
            for i in 0..20000 {
                $total += ($i * $i) % 7
            }
            echo $total
            $neg = 0
            for i in -50..50 {
                $neg += ($i * 3) % 4
            }
            echo $neg
            $big = 1
            $by = 1
            for i in 0..70 {
                $big += $big * $by
            }
            echo $big
            $x = 0.5
            for i in 0..10 {
                $x += $i / 4
            }
            echo $x
            $m = 0
            for i in 1..30 {
                $m += 1000000007 % $i
            }
            echo $m
            $r = 0
            for i in 0..20 {
                $r += ($i - 10.5) % 3
            }
            echo $r
            $last = 0
            for i in 0..10 step 3 {
                $last = $i * 2 - $last
            }
            echo $last
            $zero = 0
            for i in 0..5 {
                $zero = (0 - $i * 4) % 4
            }
            echo $zero
            echo 1 / $zero
            """);
    }

    [Fact]
    public void ListWritesAndAppendsInLoopsGiveWhatTheInterpreterGives()
    {
        // A loop that only sets list items at its number (the sieve's), with steps past the end, fractions, a typed
        // list given a value it doesn't take, and a loop of appends that makes its list its own first.
        Same("""
            $limit = 200
            $composite: bool[] = []
            for _i in 0..$limit + 1 {
                $composite += [false]
            }
            $count = 0
            for i in 2..$limit + 1 {
                if $composite[$i] => continue
                $count += 1
                for j in $i * $i..$limit + 1 step $i {
                    $composite[$j] = true
                }
            }
            echo $count
            $l = [0, 0, 0, 0, 0]
            for j in 0..9 step 2 {
                $l[$j] = 7
            }
            echo $l
            for j in 0..2 step 0.5 {
                $l[$j] = 'x'
            }
            echo $l
            $n: int[] = [1, 2, 3]
            for j in 0..3 {
                $n[$j] = 2.5
            }
            echo $n
            """);
    }

    [Fact]
    public void TheStepLimitStopsALoopWhereItDoesWithoutTheMachineCode()
    {
        const string code = """
            $total = 0
            for i in 0..100000 {
                $total += $i % 3
            }
            echo $total
            """;
        foreach (Compilation mode in Compiled)
        {
            var typed = Run(code, mode, native: false, maxSteps: 30_000);
            Assert.NotNull(typed.Error);
            Assert.Equal(typed, Run(code, mode, native: true, maxSteps: 30_000));
        }
    }

    [Fact]
    public void FibRunsAsMachineCode()
    {
        if (!FastBlocks.Native.On) return;
        long before = Interlocked.Read(ref FastBlocks.Native.Runs);
        // Where the JIT is there, Full compiles to expression trees instead: Regions keeps the typed tier.
        var result = Run("""
            fn fib(n: int): int {
                if $n < 2 => return $n
                return @fib($n - 1) + @fib($n - 2)
            }
            echo @fib(25)
            """, Compilation.Regions, native: true);
        Assert.Equal(("75025\n", null), result);
        Assert.True(Interlocked.Read(ref FastBlocks.Native.Runs) > before);
    }

    [Fact]
    public void ASumLoopRunsAsMachineCode()
    {
        if (!FastBlocks.Native.On) return;
        long before = Interlocked.Read(ref FastBlocks.Native.Runs);
        var result = Run("""
            $total = 0
            for i in 0..1000 {
                $total += ($i * $i) % 7
            }
            echo $total
            """, Compilation.Regions, native: true);
        Assert.Equal(("2001\n", null), result);
        Assert.True(Interlocked.Read(ref FastBlocks.Native.Runs) > before);
    }
}
