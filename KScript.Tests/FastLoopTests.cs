using System.Globalization;

using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// A loop of numbers and lists has a second compiled copy that takes the types it finds as read, and hands back to
/// the first where one isn't so (see FastBlocks.Loops). Every program here must print the same, count the same
/// steps and stop with the same error at the same place however it is run.
/// </summary>
public class FastLoopTests
{
    private static (string Output, string Error) Run(string code, Compilation compile, long? maxSteps = null)
    {
        var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var options = new InterpreterOptions { Timeout = TimeSpan.FromSeconds(60), Compile = compile, MaxSteps = maxSteps };
        try
        {
            new Interpreter(KScriptHost.ForText(output, ""), options: options).RunText(code, Path.Combine(Path.GetTempPath(), "loops.kscript"));
            return (output.ToString(), null);
        }
        catch (KScriptException e)
        {
            return (output.ToString(), $"{e.Type}: {e.Message} @{e.Line}:{e.Column}");
        }
    }

    private static (string Output, string Error) Same(string code, long? maxSteps = null)
    {
        // The four ways share nothing, so they run side by side.
        var results = new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full }
            .AsParallel().AsOrdered().Select(compile => Run(code, compile, maxSteps)).ToArray();
        var interpreted = results[0];
        Assert.Equal(interpreted, results[1]);
        Assert.Equal(interpreted, results[2]);
        Assert.Equal(interpreted, results[3]);
        return interpreted;
    }

    [Theory]
    [InlineData(30)]
    [InlineData(97)]
    [InlineData(132)]
    [InlineData(138)]
    [InlineData(140)]
    [InlineData(145)]
    [InlineData(500)]
    public void CountingAndJoiningTextFromARangePreservesStepLimits(int maxSteps)
    {
        const string code = """
            $rows = []
            for i in 0..128 { $rows += ["{ $i }!{ $i }"] }
            echo $rows->count()
            $by = '|'
            echo $rows->join($by)->count()
            echo $rows->join()
            """;
        var expected = Run(code, Compilation.Scopes, maxSteps);
        Assert.Equal(expected, Run(code, Compilation.Regions, maxSteps));
        Assert.Equal(expected, Run(code, Compilation.Full, maxSteps));
    }

    [Fact]
    public void NumberedKeysRespectMapOrderAndOrdinaryStringEquality()
    {
        const string code = """
            $counts = { 'id01!': 88, 'id+1!': 77, 'id-0!': 66, 'id8!': null }
            $original = $counts
            for i in -60..140 {
              $key = "id{ $i % 13 }!"
              $counts[$key] = ($counts[$key] ?? 2) + 3
            }
            for i in 140..70 step -1 {
              $counts["id{ $i % 13 }!"] = ($counts["id{ $i % 13 }!"] ?? 4) * 2
            }
            $total = 0
            for i in 110..-60 step -2 {
              $total += $counts["id{ $i % 13 }!"]
            }
            echo $total
            echo $counts->keys()
            echo $original
            """;
        var result = Same(code);
        Assert.Null(result.Error);
        Assert.Contains("id01!, id+1!, id-0!, id8!,", result.Output);
    }

    [Fact]
    public void NumberedMapUpdatesResumeAtTheFirstDynamicValue()
    {
        const string code = """
            $scores = { 'key19': 'odd' }
            for i in 0..80 {
              $key = "key{ $i }"
              $scores[$key] = ($scores[$key] ?? 1) + 1
            }
            echo $scores['key18']
            echo $scores['key19']
            echo $scores['key79']
            $key = 'external'
            for i in 50..0 step -1 {
              $key = "key{ $i }"
              $scores[$key] = ($scores[$key] ?? 1) + 1
            }
            echo $key
            """;
        Same(code);
    }

    [Theory]
    [InlineData(34)]
    [InlineData(35)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(171)]
    [InlineData(500)]
    public void NumberedMapUpdatesAndTotalsKeepStatementLimits(int maxSteps)
    {
        const string code = """
            $counts = {}
            for i in 0..80 {
              $key = "id{ $i % 7 }!"
              $counts[$key] = ($counts[$key] ?? 0) + 1
            }
            $sum = 0
            for i in 0..80 {
              $sum += $counts["id{ $i % 7 }!"]
            }
            echo $sum
            """;
        var expected = Run(code, Compilation.Scopes, maxSteps);
        Assert.Equal(expected, Run(code, Compilation.Regions, maxSteps));
        Assert.Equal(expected, Run(code, Compilation.Full, maxSteps));
        if (maxSteps == 500) Assert.Equal("916\n", expected.Output);
        else Assert.NotNull(expected.Error);
    }

    [Theory]
    [InlineData(1023, "@4:5")]
    [InlineData(1024, "@4:5")]
    [InlineData(1025, "@4:5")]
    [InlineData(2060, "@8:5")]
    [InlineData(4000, null)]
    public void RepeatedListWritesKeepAliasesAndStatementLimits(int maxSteps, string location)
    {
        const string code = """
            $flags: bool[] = [true]
            $before = $flags
            for i in 0..2050 {
                $flags += [false]
            }
            $flags[2049] = true
            for i in 2048..0 step -2 {
                $flags[$i] = true
            }
            echo "{ $flags->count() } { $flags[2] } { $flags[3] } { $flags[2048] } { $before->count() }"
            """;
        // Compiled modes charge a statement once. The interpreter also charges for evaluating its expressions.
        var scalar = Run(code, Compilation.Scopes, maxSteps);
        Assert.Equal(scalar, Run(code, Compilation.Regions, maxSteps));
        Assert.Equal(scalar, Run(code, Compilation.Full, maxSteps));
        if (location == null) Assert.Equal(("2051 true false true 1\n", (string)null), scalar);
        else Assert.EndsWith(location, scalar.Error);
    }

    [Fact]
    public void AppendingTheRangeVariableKeepsItsStepAndType()
    {
        const string code = """
            $evens: int[] = [100]
            $before = $evens
            for i in 98..=0 step -2 {
                $evens += [$i]
            }
            $halves: number[] = []
            for i in 0.5..20 {
                $halves += [$i]
            }
            echo "{ $evens->count() } { $evens[25] } { $evens[50] } { $before->count() } { $halves[19] }"
            """;
        Assert.Equal(("51 50 0 1 19.5\n", (string)null), Same(code));
    }

    [Theory]
    [InlineData(2047)]
    [InlineData(2048)]
    [InlineData(2049)]
    [InlineData(5000)]
    public void FlagGuardsRespectChangesAndStepLimits(int maxSteps)
    {
        const string code = """
            $flags = []
            for i in 0..1200 {
                $flags += [true]
            }
            $flags[17] = false
            $visits = []
            for i in 0..1200 {
                if $flags[$i] => continue
                $visits += [$i]
                $flags[1100] = false
            }
            echo $visits
            """;
        var scalar = Run(code, Compilation.Scopes, maxSteps);
        Assert.Equal(scalar, Run(code, Compilation.Regions, maxSteps));
        Assert.Equal(scalar, Run(code, Compilation.Full, maxSteps));
        if (maxSteps == 5000) Assert.Equal(("17, 1100\n", (string)null), scalar);
        else Assert.StartsWith("Limit:", scalar.Error);
    }

    [Theory]
    [InlineData(267)]
    [InlineData(1034)]
    [InlineData(1348)]
    [InlineData(null)]
    public void RepeatedTextAndShadowedLengthReadsRespectLoopBoundaries(int? maxSteps)
    {
        const string script = """
            $piece = 'outside'
            $text = ''
            for i in 0..1300 {
              $text += "{ $i % 251 }|"
            }
            $pieces = $text->split('|')
            $total = 0
            for piece in $pieces {
              $total += $piece->count()
            }
            echo "{ $piece } { $total }"
            """;
        if (maxSteps == null) Assert.Equal(("outside 3295\n", (string)null), Same(script));
        else
        {
            var scalar = Run(script, Compilation.Scopes, maxSteps);
            Assert.StartsWith("Limit:", scalar.Error);
            Assert.Equal(scalar, Run(script, Compilation.Regions, maxSteps));
            Assert.Equal(scalar, Run(script, Compilation.Full, maxSteps));
        }
    }

    [Fact]
    public void ShadowedLengthReadsHonorMethodOverridesAndMixedLists()
    {
        var result = Same("""
            extend string {
              override fn count() => 21
            }
            $word = 'outside'
            $words = ['a', [1, 2, 3], 'b']
            $sum = 0
            for word in $words {
              $sum += $word->count()
            }
            echo "{ $word } { $sum }"
            """);
        Assert.Equal(("outside 45\n", (string)null), result);
    }

    [Fact]
    public void TotallingRowFieldsHonoursFieldAccessTypesAndLargeSums()
    {
        const string code = """
            type SecretRow {
                private score: int = 90
            }
            fn sum(rows, initial) {
                $result = $initial
                for row in $rows {
                    $result += $row.score
                }
                return $result
            }
            $rows = [{id: 1, score: 3}, {score: 4, id: 2}]
            echo @sum($rows, 10)
            echo @sum($rows, 9007199254740991)
            $rows += [SecretRow()]
            $total = 5
            try {
                for row in $rows {
                    $total += $row.score
                }
            } catch err {
                echo "{ $err.type } { $total }"
            }
            $fractions = [{score: 1.75}, {score: 2.5}]
            $count: int = 0
            for row in $fractions {
                $count += $row.score
            }
            echo $count
            """;
        Assert.Equal(("17\n9007199254740998\nContext 12\n3\n", (string)null), Same(code));
    }

    [Fact]
    public void RangeSumsKeepPrecisionAndSignedZero()
    {
        const string program = """
            $sum = 7
            for i in 400..0 {
                $sum += (($i + 3) * ($i - 80)) % 11 + $i % 5
            }
            echo $sum
            $exact = 9007199254740991
            for i in 0..270 {
                $exact += $i % 5
            }
            echo $exact
            $large = 0
            for i in 94906240..94906700 {
                $large += ($i * $i) % 7
            }
            echo $large
            $fraction = 0.5
            for i in 0.5..201 {
                $fraction += $i * 0.5
            }
            echo $fraction
            $negative = (0 - 1) * 0
            for i in 0..129 {
                $negative += (0 - 1) * 0
            }
            echo $negative ** (0 - 1)
            """;
        Assert.Equal(("1692\n9007199254741531\n923\n10100.75\n-Infinity\n", (string)null), Same(program));
    }

    [Theory]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(2500)]
    public void BatchedRangeSumsCountEveryStatement(int maxSteps)
    {
        const string program = """
            $total = 7
            for i in 0..2400 {
                $total += (($i + 3) * ($i - 1)) % 11
            }
            echo $total
            """;
        var scalar = Run(program, Compilation.Scopes, maxSteps);
        Assert.Equal(scalar, Run(program, Compilation.Regions, maxSteps));
        Assert.Equal(scalar, Run(program, Compilation.Full, maxSteps));
        if (maxSteps == 2500) Assert.Equal(("11994\n", (string)null), scalar);
        else Assert.EndsWith("@3:5", scalar.Error);
    }

    [Theory]
    // A table filled and read by nested loops.
    [InlineData("""
        fn run(n) {
            $best = []
            for i in 0..50 {
                $best[$i] = $i
            }
            $s = 0
            for a in 0..$n {
                for b in 0..50 {
                    $t = $best[$b] + $a
                    if $t > $s {
                        $s = $t
                    }
                }
            }
            return $s
        }
        echo @run(40)
        """, "88\n")]
    // Counting change, with a list a function call made and a variable that swaps lists.
    [InlineData("""
        fn run(target) {
            $items = [1, 2, 5]
            $ways = []
            for v in 0..=$target {
                $ways[$v] = 0
            }
            $ways[0] = 1
            for a in $items {
                for v in $a..=$target {
                    $s = $ways[$v] + $ways[$v - $a]
                    $ways[$v] = $s >= 1000 ? $s - 1000 : $s
                }
            }
            $cur = $ways->map(fn(x) => 0)
            $cur[0] = 1
            for a in $items {
                $next = []
                for v in 0..=$target {
                    $s = $cur[$v]
                    if $v >= $a {
                        $s = $s + $next[$v - $a]
                    }
                    $s = $s % 1000
                    $next[$v] = $s
                }
                $cur = $next
            }
            return "{ $ways[$target] } { $cur[$target] }"
        }
        echo @run(100)
        """, "541 541\n")]
    // Flags in a list, while, break and continue, elif and else.
    [InlineData("""
        fn run(n) {
            $has = []
            for i in 0..$n {
                $has[$i] = false
            }
            $count = 0
            for mask in 1..200 {
                $i = 0
                while $has[$i] {
                    $has[$i] = false
                    $i = $i + 1
                }
                $has[$i] = true
                for j in 0..$n {
                    if $has[$j] {
                        continue
                    } elif $j > 6 {
                        break
                    } else {
                        $count += $j
                    }
                }
            }
            return $count
        }
        echo @run(10)
        """, null)]
    // A return from inside the loops.
    [InlineData("""
        fn find(n) {
            for a in 1..$n {
                for b in $a..$n {
                    if $a * $a + $b * $b == 25 * 25 {
                        return "{ $a } { $b }"
                    }
                }
            }
            return 'none'
        }
        echo @find(30)
        """, "7 24\n")]
    // Steps that aren't whole, a range that counts down, and minus zero.
    [InlineData("""
        fn run() {
            $t = 0
            for x in 0..2 step 0.25 {
                $t = $t + $x
            }
            for y in 10..0 step -3 {
                $t = $t - $y
            }
            $z = 0
            for k in 0..3 {
                $z = $z * -1
            }
            echo $z
            return $t
        }
        echo @run()
        """, null)]
    // A text among the numbers.
    [InlineData("""
        fn run() {
            $list = [1, 2, 'three', 4]
            $t = 0
            for i in 0..4 {
                $t = $t + $list[$i]
            }
            return $t
        }
        echo @run()
        """, null)]
    // Dividing by nothing, at the same place.
    [InlineData("""
        fn run() {
            $list = [4, 2, 0, 1]
            $t = 0
            for i in 0..4 {
                $t = $t + 8 / $list[$i]
            }
            return $t
        }
        echo @run()
        """, null)]
    [InlineData("""
        fn run() {
            $t = 0
            for i in 0..6 {
                $t = $t + 10 % (3 - $i)
            }
            return $t
        }
        echo @run()
        """, null)]
    // Reading past the end, and from the end.
    [InlineData("""
        fn run() {
            $list = [1, 2, 3]
            $t = 0
            for i in 0..5 {
                $t = $t + $list[$i]
            }
            return $t
        }
        echo @run()
        """, null)]
    [InlineData("""
        fn run() {
            $list = [1, 2, 3]
            $t = 0
            for i in 1..4 {
                $t = $t * 10 + $list[0 - $i]
            }
            return $t
        }
        echo @run()
        """, "321\n")]
    // Setting further than one past the end.
    [InlineData("""
        fn run() {
            $list = []
            for i in 0..4 {
                $list[$i * 2] = $i
            }
            return $list
        }
        echo @run()
        """, null)]
    // An index that isn't whole.
    [InlineData("""
        fn run() {
            $list = [1, 2, 3]
            $t = 0
            for i in 0..3 {
                $t = $t + $list[$i / 2]
            }
            return $t
        }
        echo @run()
        """, null)]
    // Numbers too large to count exactly.
    [InlineData("""
        fn run() {
            $t = 1
            for i in 0..80 {
                $t = $t * 3
            }
            $u = 9007199254740990
            for i in 0..5 {
                $u = $u + 1
            }
            return "{ $t } { $u }"
        }
        echo @run()
        """, null)]
    // A variable that stops being a number part of the way through.
    [InlineData("""
        fn run() {
            $t = 0
            for i in 0..6 {
                if $i == 3 {
                    $t = "at { $t }"
                }
                $t = $t + $i
            }
            return $t
        }
        echo @run()
        """, null)]
    // A loop variable with the name of one outside, and a variable only the loop has.
    [InlineData("""
        fn run() {
            $i = 100
            $t = 0
            for i in 0..5 {
                $inner = $i * 2
                $t = $t + $inner
            }
            for j in 0..3 {
                for i in 0..3 {
                    $t = $t + $i * $j
                }
            }
            return "{ $t } { $i }"
        }
        echo @run()
        """, "29 100\n")]
    // Whole numbers that stop being whole: a range that starts on a fraction, a variable given one part of the way
    // through, minus zero from arithmetic, and an index past what an int holds.
    [InlineData("""
        fn run() {
            $list = [10, 20, 30, 40, 50]
            $t = 0
            for x in 0.5..4 {
                $t = $t + $list[$x - 0.5]
            }
            $v = 0
            for i in 0..6 {
                $v = $v + ($i == 3 ? 0.5 : 1)
                $t = $t + $v
            }
            $z = 0
            for i in 0..4 {
                $z = $i % 2 == 0 ? 0 * -1 : -4 % 2
                $z = $i == 3 ? 0 ~/ -3 : $z
                $t = $t + $list[$z]
            }
            $far = 0
            for i in 0..4 {
                if $list[3000000000 * ($i - 2)] == null {
                    $far = $far + 1
                }
            }
            return "{ $t } { $v } { $z } { $z ** (0 - 1) } { $far }"
        }
        echo @run()
        """, null)]
    // List numbers used as indexes that turn out to be fractions, and a list that grows while it is read.
    [InlineData("""
        fn run() {
            $next = [1, 2, 3, 0]
            $t = 0
            for i in 0..8 {
                $t = $t + $next[$next[$i % 4]]
                if $i == 4 {
                    $next[1] = 2.5
                }
            }
            $grow = [0]
            for i in 0..20 {
                $grow[$grow->count()] = $grow[$i] + $i
            }
            return "{ $t } { $grow }"
        }
        echo @run()
        """, null)]
    // The commands and powers the second copy works out itself, with fractions, NaN and minus zero among them.
    [InlineData("""
        import KScript.Math
        fn run() {
            $z = 0 * -1
            $nan = (0 - 1) ** 0.5
            $list = [3, -2.5, 0, 7, 9007199254740991, $z, 1.5]
            $t = ''
            for i in 0..7 {
                $x = $list[$i]
                $t = "{ $t } { @max($x, 1) } { @min($x, $i, 2) } { @abs($x) } { @floor($x / 2) } { @ceil($x / 2) }"
            }
            $u = 0
            $w = 0
            for i in 0..4 {
                $u = @max($u, $nan, $i) + @min($nan, $i)
                $w = $w + @max($i, $z) + @min($z, $i) + @max(0, $z) + @min($z, 0)
            }
            $n = 0
            for i in 0..9 {
                $n = $n + @abs($i - 4) * @max($i, 3, 5) - @min(7, $i) + @floor($i) + @ceil($i / 3) + @floor(0 - $i / 3)
            }
            return "{ $t } / { $u } { $w } { 1 / $w } { $n }"
        }
        echo @run()
        """, null)]
    [InlineData("""
        fn run() {
            $t = 0
            $p = 0
            for i in 0..64 {
                $p = 2 ** $i
                $t = $t + $p % 1000
            }
            $q = 0
            for i in 0..6 {
                $q = $q + 3 ** (2 - $i)
            }
            $r = 0
            for i in 0..4 {
                $r = $r + 2 ** 0.5 + (0 - 2) ** (0 - $i) + $i ** 0 + 0 ** $i
            }
            $big = 0
            for i in 0..2 {
                $big = 2 ** 1024 + $i
            }
            $odd = 0
            for i in 0..3 {
                $odd = (0 - 2) ** (0 - 2001 - $i)
            }
            return "{ $t } { $p } { $q } { $r } { $big } { $odd } { $odd ** (0 - 1) } { (0 - 8) ** (1 / 3) }"
        }
        echo @run()
        """, null)]
    // A function of a command's name is called instead of the command, wherever it is set.
    [InlineData("""
        fn max(a, b) => 100
        fn run() {
            $t = 0
            for i in 0..5 {
                $t = $t + @max($i, 2)
            }
            return $t
        }
        echo @run()
        """, "500\n")]
    [InlineData("""
        $min = fn(a, b) => 7
        fn run() {
            $t = 0
            for i in 0..5 {
                $t = $t + @min($i, 2)
            }
            return $t
        }
        echo @run()
        """, null)]
    [InlineData("""
        fn run(min) {
            $t = 0
            for i in 0..5 {
                $t = $t + $min($i, 2)
            }
            return $t
        }
        echo @run(fn(a, b) => 3)
        """, "15\n")]
    // ->count() on what isn't a list, on a list as it grows, and the same list read by two names.
    [InlineData("""
        fn run() {
            $text = 'abc'
            $map = { a: 1, b: 2 }
            $list = [1]
            $same = $list
            $t = 0
            for i in 0..6 {
                $t = $t + $text->count() + $map->count() + $list->count()
                $same[$same->count()] = $i
                $t = $t + $list[$list->count() - 1]
                $text = $i == 3 ? [1, 2] : $text
            }
            return "{ $t } { $list }"
        }
        echo @run()
        """, null)]
    [InlineData("""
        extend list {
            override fn count() => 42
        }
        fn run() {
            $l = [1, 2]
            $t = 0
            for i in 0..3 {
                $t = $t + $l->count()
            }
            return $t
        }
        echo @run()
        """, "126\n")]
    // A list a for-each goes over, added to as it goes: the loop goes over the items it had.
    [InlineData("""
        fn run() {
            $list = [1, 2, 3]
            $t = 0
            for x in $list {
                $list[$list->count()] = $x * 2
                for i in 0..$list->count() {
                    $t = $t + $list[$i]
                }
            }
            return "{ $t } { $list }"
        }
        echo @run()
        """, null)]
    // Lists walked while they change: set in place, added to, replaced and shortened; the loop walks the items
    // it started with.
    [InlineData("""
        fn run() {
            $list = [1, 2, 3, 4]
            $other = [10, 20]
            $t = 0
            for r in 0..3 {
                for x in $list {
                    $t = $t * 3 + $x
                    $list[0] = $list[0] + $x
                    $list[$list->count()] = $r
                    for y in $other {
                        $t = $t + $y * $x
                        $other[1] = $y + 1
                    }
                }
                $t = $t % 1000003
                $list = $r == 1 ? $other : $list
            }
            $short = [5, 6, 7, 8]
            for r in 0..2 {
                for x in $short {
                    $t = $t + $x + $short->count()
                }
                $short->pop()
            }
            return "{ $t } { $list->count() } { $other } { $short }"
        }
        echo @run()
        """, null)]
    // What a for-each walks that isn't a list, and lists of more than numbers.
    [InlineData("""
        fn run() {
            $range = 0..5
            $map = { a: 1, b: 2 }
            $text = 'xyz'
            $mixed = [1, 'two', null, 4.5, true, [6]]
            $t = 0
            $s = ''
            for k in 0..2 {
                for x in $range {
                    $t = $t + $x
                }
                for x in $map {
                    $s = "{ $s }{ $x }"
                }
                for x in $text {
                    $s = "{ $s }{ $x }"
                }
                for x in $mixed {
                    if $x == null {
                        $t = $t + 100
                    } elif $x == 4.5 {
                        $t = $t + $x
                    }
                }
                $range = $mixed
            }
            for x in $mixed {
                $t = $t + $x
            }
            return "{ $t } { $s }"
        }
        echo @run()
        """, null)]
    // %% takes the sign of its right side, so 1 %% y may be as large as y: as an index it is checked like any other.
    [InlineData("""
        fn run(y) {
            $list = [10, 20, 30]
            $t = 0
            $s = 0
            for i in 0..3 {
                if $list[1 %% $y] == null {
                    $t = $t + 1
                }
                $s = (1 %% $y) + (1 %% $y) + $i
            }
            return "{ $t } { $s }"
        }
        echo @run(-4294967297)
        echo @run(-9007199254740991)
        """, "3 -8589934590\n3 -18014398509481978\n")]
    // Ranges whose numbers aren't whole, or are past what an int holds, and near 2^53.
    [InlineData("""
        fn run() {
            $t = 0
            for x in 0.5..5 {
                $t = $t + $x
            }
            for x in 0..3 step 0.5 {
                $t = $t + $x * 2
            }
            for x in 1.5..=-2 {
                $t = $t + $x
            }
            for x in 0..10 step 3 {
                $t = $t + $x
            }
            for x in 2147483640..2147483650 {
                $t = $t + $x % 7
            }
            for x in -2147483650..-2147483640 {
                $t = $t + $x % 7
            }
            for x in 9007199254740980..9007199254740995 {
                $t = $t + $x % 7
            }
            $z = 0 * -1
            for x in $z..3 {
                $t = $t + 1 / ($x + 1)
            }
            return $t
        }
        echo @run()
        """, null)]
    // Whole numbers that later get a fraction or a text, and sums that cross 2^53 either way.
    [InlineData("""
        fn run() {
            $w = 0
            $out = 0
            for i in 0..10 {
                $w = $w + 1
                if $i == 5 {
                    $w = $w + 0.5
                }
                $out = $out + $w * 2
            }
            $v = 0
            for i in 0..10 {
                $v = $v + 1
                if $i == 7 {
                    $v = 'x'
                    break
                }
            }
            $a = 9007199254740990
            $t = 0
            for i in 0..5 {
                $a = $a + 1
                $t = $t + $a % 10
            }
            $b = 4503599627370496
            for i in 0..3 {
                $b = $b * 2
            }
            $c = 0 - 9007199254740990
            for i in 0..4 {
                $c = $c - 1
            }
            $d = 3
            for i in 0..40 {
                $d = $d * 3 - $i
            }
            return "{ $w } { $out } { $v } { $a } { $t } { $b } { $c } { $d }"
        }
        echo @run()
        """, null)]
    // Minus zero made in the loop, printed, and divided by.
    [InlineData("""
        fn run() {
            $q = 0
            $m = 0
            $n = 0
            $f = 0
            for i in 0..3 {
                $q = $i * -1
                $m = (0 - $i) % 3
                $n = -$i
                $f = (0 - $i) ~/ 5
            }
            $z = 0
            $t = 0
            for i in 0..3 {
                $z = 0 * -1
                $t = $t + $i / ($z - 1)
            }
            echo "{ 1 / $q } { $q } { $m } { 1 / $m } { $n } { 1 / $n } { $f } { $z } { $t }"
            for i in 0..3 {
                $t = $t + 1 / $z
            }
            return $t
        }
        echo @run()
        """, null)]
    // NaN and Infinity reaching an index.
    [InlineData("""
        fn run() {
            $list = [10, 20]
            $t = 0
            for i in 0..3 {
                $t = $t + $list[0 / 0]
            }
            return $t
        }
        echo @run()
        """, null)]
    [InlineData("""
        fn run() {
            $list = [10, 20]
            $t = 0
            $big = 0.5 * 10 ** 300
            for i in 0..3 {
                $t = $t + $list[$big * $big * $i]
            }
            return $t
        }
        echo @run()
        """, null)]
    [InlineData("""
        fn run() {
            $list = [10, 20]
            $t = 0
            $nan = (0 - 1) ** 0.5
            for i in 0..3 {
                if $list[$nan] == null {
                    $t = $t + 1
                }
            }
            return $t
        }
        echo @run()
        """, null)]
    // Powers: fractions, negative and zero powers, past 2^53 and past what a double holds.
    [InlineData("""
        fn run() {
            $t = 0
            for i in 0..3 {
                $t = $t + 2 ** 0.5 + 2 ** -1 + 0 ** 0 + (0 - 1) ** $i + 3 ** 33 % 1000
            }
            $p = 0
            for i in 0..3 {
                $p = 2 ** (1022 + $i)
            }
            $q = 0
            for i in 50..56 {
                $q = 2 ** $i + 1
            }
            $r = 0
            for i in 0..3 {
                $r = $r + 10 ** 15 + 3 ** 33 - 7 ** 18 + 0 ** $i
            }
            $s = 0
            for i in 0..3 {
                $s = $s + 0 ** (0 - $i)
            }
            return "{ $t } { $p } { $q } { $r } { $s }"
        }
        echo @run()
        """, null)]
    // A command's name set as a variable that isn't a function, and a function of its name set once the loop has run.
    [InlineData("""
        $max = 5
        fn run() {
            $t = 0
            for i in 0..5 {
                $t = $t + @max($i, 2)
            }
            return $t
        }
        echo @run()
        """, null)]
    [InlineData("""
        import KScript.Math
        fn run() {
            $t = 0
            for i in 0..5 {
                $t = $t + @floor($i / 2) + @abs(0 - $i) + @ceil($i / 4)
            }
            return $t
        }
        echo @run()
        $floor = fn(x) => 1000
        echo @run()
        $floor = 2
        echo @run()
        """, null)]
    [InlineData("""
        import KScript.Math
        fn run() {
            $t = 0
            $floor = fn(x) => 3
            for i in 0..5 {
                $t = $t + @floor($i) + $floor($i)
            }
            return $t
        }
        echo @run()
        """, "25\n")]
    [InlineData("""
        fn run() {
            $t = 0
            for i in 0..5 {
                $t = $t + @abs(0 - $i)
            }
            return $t
        }
        echo @run()
        """, null)]
    // ->count() on a number.
    [InlineData("""
        fn run() {
            $t = 0
            $n = [1, 2]
            for i in 0..3 {
                $t = $t + $n->count()
                $n = $i == 1 ? 5 : $n
            }
            return $t
        }
        echo @run()
        """, null)]
    public void EveryWayAgrees(string code, string expected)
    {
        var result = Same(code);
        if (expected != null) Assert.Equal((expected, (string)null), result);
        Assert.False(result.Error?.StartsWith("Syntax", StringComparison.Ordinal) == true, result.Error);
    }

    /// <summary>
    /// A loop at a script's top level is compiled as a region of its own, and its second copy keeps the script's
    /// variables it sets in locals, writing them back as it hands back. <c>+=</c> adds to a list or text in place
    /// while nothing else holds it. None of that may show: every way prints the same and stops with the same error.
    /// </summary>
    [Theory]
    // The script's variables, set in a loop and read after it.
    [InlineData("""
        $total = 0
        $count = 0
        for i in 0..1000 {
          $total += $i * 2
          if $i % 3 == 0 => $count += 1
        }
        echo "{ $total } { $count }"
        """, "999000 334\n", null)]
    // A function reads the script's variable while the loop sets it.
    [InlineData("""
        $seen = 0
        fn peek() => $seen
        $log = []
        for i in 0..5 {
          $seen += 1
          $log += [@peek()]
        }
        echo $log
        """, "1, 2, 3, 4, 5\n", null)]
    // A while loop at the top level, and a variable that stops being a number.
    [InlineData("""
        $n = 0
        $last = 0
        while $n < 10 {
          $n += 1
          $last = $n == 7 ? 'seven' : $last
        }
        echo "{ $n } { $last }"
        """, "10 seven\n", null)]
    // A typed variable keeps its type when a loop sets it.
    [InlineData("""
        $total: int = 0
        for i in 0..4 {
          $total += 1.5
        }
        echo $total
        """, null, null)]
    // A const can't be set from a loop.
    [InlineData("""
        const $limit = 3
        for i in 0..2 {
          $limit = 4
        }
        """, null, null)]
    // A list another variable holds is copied by +=, never changed under it, before, during or after a loop.
    [InlineData("""
        $a = [1]
        $b = $a
        for i in 0..3 {
          $a += [$i]
        }
        $c = $a
        $a += [9]
        $a += 10
        echo "{ $a } / { $b } / { $c }"
        """, "1, 0, 1, 2, 9, 10 / 1 / 1, 0, 1, 2\n", null)]
    // Text built with += in a loop, read on the way.
    [InlineData("""
        $t = 'x'
        $u = $t
        $lengths = []
        for i in 0..4 {
          $t += "{ $i }"
          $lengths += [$t->count()]
          $t += 5
        }
        echo "{ $t } { $u } { $lengths }"
        """, "x05152535 x 2, 4, 6, 8\n", null)]
    // A list read in the loop that adds to it.
    [InlineData("""
        $a = []
        $sizes = []
        $held = []
        for i in 0..4 {
          $a += [$i, $i]
          $sizes += [$a->count()]
          $held = $a
        }
        $held += ['more']
        echo "{ $sizes } { $a->count() } { $held->count() }"
        """, "2, 4, 6, 8 8 9\n", null)]
    // One-item appends preserve the old list and still convert a numeric string.
    [InlineData("""
        $numbers: int[] = [1]
        $snapshot = $numbers
        for i in 2..5 {
          $numbers += [$i]
        }
        $numbers += ['7']
        echo "{ $numbers } / { $snapshot } / { $numbers->sum() }"
        """, "1, 2, 3, 4, 7 / 1 / 17\n", null)]
    // Reading a list during a loop ends its exclusive ownership.
    [InlineData("""
        $lines: string[] = []
        $saved = []
        for i in 0..6 {
          $lines += ["row { $i }"]
          if $i == 2 => $saved = $lines
        }
        echo "{ $lines->count() } / { $saved } / { $lines[5] }"
        """, "6 / row 0, row 1, row 2 / row 5\n", null)]
    // A typed list converts what += adds, and stops on an item that isn't one.
    [InlineData("""
        $numbers: int[] = []
        for i in 0..3 {
          $numbers += [$i]
        }
        $numbers += '7'
        echo $numbers
        $numbers += ['x']
        """, null, null)]
    // Text, a map key filled in from a number, and ?? on a missing key.
    [InlineData("""
        $counts = {}
        for i in 0..7 {
          $key = "k{ $i % 3 }"
          $counts[$key] = ($counts[$key] ?? 0) + 1
        }
        echo "{ $counts['k0'] } { $counts['k1'] } { $counts['k2'] } { $counts['k9'] ?? 'none' }"
        """, "3 2 2 none\n", null)]
    // Functions with a return type, and lambdas given to list methods.
    [InlineData("""
        fn half(n: int): number => $n / 2
        fn label(x: int): string => "n{ $x }"
        fn whole(n: number): int => $n
        fn fib(n: int): int {
          if $n < 2 => return $n
          return @fib($n - 1) + @fib($n - 2)
        }
        $doubled = [1, 2, 3]->map(fn(n) => $n * 2)->filter(fn(n) => $n > 2)
        echo "{ @half(3) } { @label(4) } { @whole(2.7) } { @fib(15) } { $doubled }"
        """, "1.5 n4 2 610 4, 6\n", null)]
    // A return type the value doesn't fit.
    [InlineData("""
        fn wrong(n: int): string => $n
        echo @wrong(3)
        """, null, null)]
    public void TopLevelLoopsAndAppendsAgree(string code, string expected, string error)
    {
        var result = Same(code);
        if (expected != null) Assert.Equal(expected, result.Output);
        if (error != null) Assert.Equal(error, result.Error);
        Assert.False(result.Error?.StartsWith("Syntax", StringComparison.Ordinal) == true, result.Error);
    }

    /// <summary>
    /// Calls whose parameters are kept in a function body's own slots, with no scope made for the call, and returns
    /// that leave their value aside rather than making a signal: every way of running gives the same answers.
    /// </summary>
    [Theory]
    // A parameter that holds a function, under the name of another function: $twice is the parameter, @twice the function.
    [InlineData("""
        fn twice(n) => $n * 2
        fn apply(twice, n) {
          return $twice($n) + @twice($n)
        }
        echo @apply(fn(x) => $x + 1, 5)
        """, "16\n", null)]
    // Lambdas that read a parameter, made in a loop and kept.
    [InlineData("""
        fn adders(base: int) {
          $made = []
          for i in 0..3 {
            $made += [fn(x) => $x + $base + $i]
          }
          return $made
        }
        $all = @adders(10)
        $first = $all[0]
        $last = $all[2]
        echo "{ $first(1) } { $last(1) }"
        """, "11 13\n", null)]
    // A parameter set again in the body, and one set in a nested block.
    [InlineData("""
        fn clamp(n: int, top: int) {
          if $n > $top {
            $n = $top
          }
          $n += 1
          return $n
        }
        echo "{ @clamp(5, 3) } { @clamp(1, 3) }"
        """, "4 2\n", null)]
    // Returns from inside loops, nested loops and a while, and a function that ends without one.
    [InlineData("""
        fn find(items, wanted) {
          for i, item in $items {
            for j in 0..2 {
              if $item == $wanted and $j == 1 => return $i
            }
          }
          return -1
        }
        fn countdown(n) {
          while $n > 0 {
            if $n == 3 => return 'three'
            $n -= 1
          }
        }
        fn nothing(n) {
          $x = $n
        }
        echo "{ @find(['a', 'b', 'c'], 'c') } { @find(['a'], 'z') } { @countdown(5) } { @countdown(2) ?? 'none' } { @nothing(1) ?? 'none' }"
        """, "2 -1 three none none\n", null)]
    // Built-in functions and methods called from a body that has no scope of its own, and recursion through them.
    [InlineData("""
        fn total(items, depth) {
          if $depth == 0 => return $items->count()
          $inner = $items->map(fn(x) => $x * $depth)
          return @max(@total($inner, $depth - 1), $inner->sum())
        }
        echo @total([1, 2, 3], 3)
        """, "36\n", null)]
    // A top-level loop that returns nothing, and a return in a function a loop calls.
    [InlineData("""
        fn first_even(limit) {
          for i in 1..$limit {
            if $i % 2 == 0 => return $i
          }
          return 0
        }
        $sum = 0
        for k in 0..5 {
          $sum += @first_even($k)
        }
        echo $sum
        """, "4\n", null)]
    // An error in a function whose body has no scope: the error points at the line.
    [InlineData("""
        fn broken(n: int) {
          $x = $n + 1
          return $missing + $x
        }
        echo @broken(1)
        """, null, null)]
    public void SlottedCallsAgree(string code, string expected, string error)
    {
        var result = Same(code);
        if (expected != null) Assert.Equal(expected, result.Output);
        if (error != null) Assert.Equal(error, result.Error);
        Assert.False(result.Error?.StartsWith("Syntax", StringComparison.Ordinal) == true, result.Error);
    }

    /// <summary>
    /// <c>+=</c> on a list or text a function's variable keeps to itself adds in place, and every value read from
    /// it before stays as it was, as <c>$x = $x + ...</c> would leave it.
    /// </summary>
    [Theory]
    // A copy taken part way, and the list given to a function that keeps it.
    [InlineData("""
        $kept = []
        fn keep(items) {
          $kept += [$items]
        }
        fn build(n) {
          $list = []
          $early = []
          for i in 0..$n {
            $list += [$i]
            if $i == 1 {
              $early = $list
              @keep($list)
            }
          }
          $list += [99]
          return "{ $early } / { $list } / { $kept[0] }"
        }
        echo @build(4)
        """, "0, 1 / 0, 1, 2, 3, 99 / 0, 1\n", null)]
    // Items and the count read while the list grows, and a list added to itself.
    [InlineData("""
        fn sums(n) {
          $list = []
          $total = 0
          for i in 0..$n {
            $list += [$i * 2]
            $total += $list[$i] + $list->count()
          }
          $list += $list
          return "{ $total } { $list->count() } { $list[7] }"
        }
        echo @sums(5)
        """, "35 10 4\n", null)]
    // Text built up, read part way, and numbers added to it.
    [InlineData("""
        fn words(n) {
          $text = ''
          $first = ''
          for i in 0..$n {
            $text += 'w'
            $text += $i
            if $i == 0 => $first = $text
          }
          return "{ $first } { $text } { $text->count() }"
        }
        echo @words(3)
        """, "w0 w0w1w2 6\n", null)]
    // A list returned, then added to by the caller; the top-level list the same way.
    [InlineData("""
        fn make() {
          $list = [1]
          $list += [2]
          return $list
        }
        $a = @make()
        $b = $a
        $a += [3]
        $all = []
        for i in 0..3 {
          $all += [$i]
          $all[0] = $all->count()
        }
        echo "{ $a } { $b } { $all }"
        """, "1, 2, 3 1, 2 3, 1, 2\n", null)]
    public void AppendsInPlaceAgree(string code, string expected, string error)
    {
        var result = Same(code);
        if (expected != null) Assert.Equal(expected, result.Output);
        if (error != null) Assert.Equal(error, result.Error);
        Assert.False(result.Error?.StartsWith("Syntax", StringComparison.Ordinal) == true, result.Error);
    }

    /// <summary>
    /// A top-level loop with nothing in it that could look in on the script's variables keeps the ones it uses in its
    /// slots while it runs, and works out numbers without boxing them: what it leaves, how it ends and the errors it
    /// gives must be what the scope would give.
    /// </summary>
    [Theory]
    // An error part way: what was added before it stays.
    [InlineData("""
        $total = 0
        try {
          for i in 0..10 {
            $total += 10 / (3 - $i)
          }
        } catch {
          echo 'stopped'
        }
        echo $total
        """, "stopped\n18.3333333333333\n", false)]
    // A list declared bool[] still converts the items set in it.
    [InlineData("""
        $flags: bool[] = [false, false]
        for i in 0..2 {
          $flags[$i] = 'yes'
        }
        echo $flags
        """, "true, true\n", false)]
    [InlineData("""
        $flags: bool[] = [false, false]
        fn mark() {
          for i in 0..2 {
            $flags[$i] = 'yes'
          }
        }
        @mark()
        echo $flags
        """, "true, true\n", false)]
    [InlineData("""
        $flags: bool[] = [false, false, false]
        for i in 0..3 {
          $flags[$i] = $i > 0
        }
        echo $flags
        """, "false, true, true\n", false)]
    // A list declared int[] or string[] that the loop only adds to is borrowed: an item already of the type is
    // added in place, any other goes back to the scope to be converted.
    [InlineData("""
        $nums: int[] = []
        for i in 0..5 {
          $nums += [$i]
        }
        for i in 0..2 {
          $nums += ['8']
          $nums += [$i]
        }
        echo $nums
        echo $nums->sum()
        $words: string[] = ['a']
        for i in 0..3 {
          $words += [$i]
        }
        echo $words->join('|')
        """, "0, 1, 2, 3, 4, 8, 0, 8, 1\n27\na|0|1|2\n", false)]
    // A typed variable and a const, set in the loop, still check what they are given.
    [InlineData("""
        $count: int = 1
        for i in 0..3 {
          $count = 'abc'
        }
        echo $count
        """, null, true)]
    [InlineData("""
        const $limit = 3
        for i in 0..3 {
          $limit += 1
        }
        echo $limit
        """, null, true)]
    // Numbers past the safe limit become big whole numbers, as + always makes them.
    [InlineData("""
        $big = 9007199254740000
        $steps = 0
        while $steps < 3 {
          $big += 1000
          $steps += 1
        }
        echo $big
        echo $steps
        """, "9007199254743000\n3\n", false)]
    // A variable set in the loop and not before it is the loop's own; one set before it is the script's.
    [InlineData("""
        $seen = 0
        for i in 0..4 {
          $square = $i * $i
          $seen = $seen + $square % 3
        }
        echo $seen
        """, "2\n", false)]
    // break, continue, text and lists the loop adds to in place.
    [InlineData("""
        $text = ''
        $items = []
        $n = 0
        while true {
          $n += 1
          if $n % 2 == 0 => continue
          if $n > 9 => break
          $text += 'x'
          $items += [$n]
        }
        echo "{ $text } { $items } { $n }"
        """, "xxxxx 1, 3, 5, 7, 9 11\n", false)]
    public void BorrowedLoopsAgree(string code, string expected, bool fails)
    {
        var result = Same(code);
        Assert.Equal(fails, result.Error != null);
        if (expected != null) Assert.Equal(expected, result.Output);
        Assert.False(result.Error?.StartsWith("Syntax", StringComparison.Ordinal) == true, result.Error);
    }

    /// <summary>
    /// A loop among statements the interpreter runs itself (the script declares a function, so its statements aren't
    /// compiled together) runs compiled all the same: it must do what the interpreter's loop does.
    /// </summary>
    [Theory]
    [InlineData("""
        fn double(n) {
          return $n * 2
        }
        $total = 0
        for i in 0..1000 {
          $total += $i % 7
        }
        echo @double($total)
        """, "5994\n")]
    [InlineData("""
        fn first_over(limit) {
          $n = 0
          while true {
            $n += 3
            if $n > $limit => return $n
          }
        }
        $found = []
        for i in 0..3 {
          if $i == 1 => continue
          $found += [@first_over($i * 10)]
        }
        echo $found
        """, "3, 21\n")]
    [InlineData("""
        fn noop() {
          return 1
        }
        for i in 0..0 {
          echo 'never'
        } else {
          echo 'empty'
        }
        $words = ''
        for word in ['a', 'b'] {
          $words += $word
        }
        echo $words
        """, "empty\nab\n")]
    public void LoopsBesideFunctionsAgree(string code, string expected)
    {
        var result = Same(code);
        Assert.Null(result.Error);
        Assert.Equal(expected, result.Output);
    }

    /// <summary>
    /// A place that calls a method remembers the one it found for a plain value (see Interpreter.PlainMethod): a value
    /// of another kind, text that reads as a number, a list of typed items or an extension method must still find its own.
    /// </summary>
    [Theory]
    [InlineData("""
        $out = []
        for v in ['ab', '12', 3, true, [1, 2], { a: 1 }, 'xyz'] {
          $out += [$v->to_string()]
        }
        echo $out->join('|')
        """, "ab|12|3|true|1, 2|{\"a\":1}|xyz\n")]
    [InlineData("""
        $total = 0
        for v in ['12', '30', '7'] {
          $total += $v->to_int()
        }
        echo $total
        """, "49\n")]
    [InlineData("""
        extend string {
          fn shout() => $this->upper() + '!'
        }
        $out = []
        for v in ['ab', 'cd'] {
          $out += [$v->shout()]
        }
        echo $out->join(' ')
        """, "AB! CD!\n")]
    [InlineData("""
        $words = ['b', 'a', 'c']
        $lengths = $words->map(fn(w, i) => "{ $w }{ $i }")
        echo $lengths->join(',')
        echo [1, 2, 3, 4]->filter(fn(n) => $n % 2 == 0)->map(fn(n) => $n * 10)->join(',')
        """, "b0,a1,c2\n20,40\n")]
    [InlineData("""
        $items = [1, 3, '2', 4]
        echo $items->filter(fn(n) => $n % 2 == 0)->join(',')
        echo $items->reject(fn(n) => $n % 2 == 0)->join(',')
        echo [1, 2, 4503599627370496, 4]->map(fn(n) => $n * 2)->join(',')
        echo [1, 3]->filter(fn(n) => $n == 2)->type()
        """, "2,4\n1,3\n2,4,9007199254740992,8\nnumber[]\n")]
    public void MethodSitesAgree(string code, string expected)
    {
        var result = Same(code);
        Assert.Null(result.Error);
        Assert.Equal(expected, result.Output);
    }

    /// <summary>
    /// More steps than one stretch of the second copy may count (<see cref="Interpreter.StepBatch"/>). Only the
    /// compiled ways have second copies; the interpreter, which takes seconds over this many steps, is checked on the
    /// same loops by the cases above.
    /// </summary>
    [Fact]
    public void LoopsLongerThanAStretchAgree()
    {
        const string code = """
            fn run(n) {
                $t = 0
                for i in 0..$n {
                    $t = $t + $i % 7
                }
                $j = 0
                while $j < $n {
                    $j = $j + 1
                    $t = $t - 1
                }
                return $t
            }
            echo @run(700000)
            """;
        var results = new[] { Compilation.Regions, Compilation.Full }.AsParallel().AsOrdered().Select(compile => Run(code, compile)).ToArray();
        Assert.All(results, result => Assert.Equal(("1400000\n", (string)null), result));
    }

    [Theory]
    [InlineData("""
        $numbers: int[] = []
        for i in 0..128 {
          $numbers += [$i * 3]
        }
        echo $numbers->filter(fn(n) => $n % 2 == 0)->map(fn(n) => $n * 2)->sum()
        echo $numbers->reject(fn(n) => $n >= 0)->type()
        echo $numbers->filter(fn(n) => $n < 0)->map(fn(n) => $n * 2)->type()
        $copy = $numbers
        $numbers[0] = -5
        echo "{ $copy[0] } { $numbers[0] } { $copy->max() }"
        """, "24192\nnumber[]\nany[]\n0 -5 381\n")]
    [InlineData("""
        $large = []
        for i in 0..80 {
          $large += [4503599627370496]
        }
        echo $large->sum()
        echo $large->map(fn(n) => $n * 2)->first()
        $large += ['end']
        echo $large->last()
        """, "360287970189639680\n9007199254740992\nend\n")]
    [InlineData("""
        extend list {
          override fn count() => 42
        }
        $numbers = []
        for i in 0..128 {
          $numbers += [$i]
        }
        echo $numbers->filter(fn(n) => $n < 60)->count()
        """, "42\n")]
    public void NumericListOperationsAgree(string code, string expected)
    {
        Assert.Equal((expected, (string)null), Same(code));
    }

    [Theory]
    [InlineData(85, "", "@5:63")]
    [InlineData(87, "", "@5:11")]
    [InlineData(90, "1680\n", "@6:1")]
    [InlineData(100, "1680\n100\n", null)]
    public void NumericListCallsKeepExpressionStepLocations(int limit, string output, string errorAt)
    {
        const string code = """
            $xs: int[] = []
            for i in 0..80 {
              $xs += [$i]
            }
            echo $xs->filter(fn(x) => $x % 2 == 0)->map(fn(x) => $x + 3)->sum()
            $xs[0] = 100
            echo $xs->max()
            """;
        foreach (Compilation mode in new[] { Compilation.Regions, Compilation.Full })
        {
            var actual = Run(code, mode, limit);
            Assert.Equal(output, actual.Output);
            if (errorAt == null) Assert.Null(actual.Error);
            else Assert.EndsWith(errorAt, actual.Error);
        }
    }

    private static readonly object Switch = new object();

    // With the second copies and without.
    private static ((string Output, string Error) With, (string Output, string Error) Without) Both(string code, long maxSteps)
    {
        lock (Switch)
        {
            bool loops = FastBlocks.Loops;
            try
            {
                Assert.True(loops);
                var with = Run(code, Compilation.Full, maxSteps);
                FastBlocks.Loops = false;
                return (with, Run(code, Compilation.Full, maxSteps));
            }
            finally
            {
                FastBlocks.Loops = loops;
            }
        }
    }

    /// <summary>
    /// <see cref="Both"/> at each of <paramref name="limits"/>, in their order. Each run compiles the program afresh,
    /// which is most of its time, and runs share nothing but the switch: so every limit runs side by side with the
    /// second copies, then every limit without.
    /// </summary>
    private static List<(long Max, (string Output, string Error) With, (string Output, string Error) Without)> BothAt(string code, IEnumerable<long> limits)
    {
        long[] all = limits.ToArray();
        lock (Switch)
        {
            bool loops = FastBlocks.Loops;
            try
            {
                Assert.True(loops);
                var with = all.AsParallel().AsOrdered().Select(max => Run(code, Compilation.Full, max)).ToArray();
                FastBlocks.Loops = false;
                var without = all.AsParallel().AsOrdered().Select(max => Run(code, Compilation.Full, max)).ToArray();
                return all.Select((max, i) => (max, with[i], without[i])).ToList();
            }
            finally
            {
                FastBlocks.Loops = loops;
            }
        }
    }

    internal static IEnumerable<long> Limits(long from, long below, long step)
    {
        for (long max = from; max < below; max += step) yield return max;
    }

    private static (string Output, string Error) SameSteps(string code, long maxSteps)
    {
        var (with, without) = Both(code, maxSteps);
        Assert.True(without == with, $"at {maxSteps}: {without.Error} / {with.Error}");
        return with;
    }

    internal const string Counted = """
        fn run(n) {
            $t = 0
            for a in 0..$n {
                for b in 0..$n {
                    if $b > $a {
                        $t = $t + 1
                    } elif $b == $a {
                        $t = $t + 2
                    } else {
                        continue
                    }
                }
                $k = 0
                while $k < $a {
                    $k = $k + 1
                    if $k == 3 {
                        break
                    }
                }
            }
            return $t
        }
        echo @run(12)
        """;

    /// <summary>
    /// Limits to try a program at, a few at a time: each run compiles the program afresh, about 50ms, so each case
    /// takes a handful and the cases together cover every limit.
    /// </summary>
    private const int LimitsPerCase = 2;

    private static IEnumerable<object[]> Cases(IEnumerable<long> limits) =>
        Enumerable.Range(0, (limits.Count() + LimitsPerCase - 1) / LimitsPerCase).Select(n => new object[] { n });

    internal static long[] Case(IEnumerable<long> limits, int n) => limits.Skip(n * LimitsPerCase).Take(LimitsPerCase).ToArray();

    /// <summary>Each case's limits, with and without the second copies, stop at the same statement.</summary>
    internal static void SameAt(string code, long[] limits)
    {
        var differ = BothAt(code, limits).Where(r => r.With != r.Without)
            .Select(r => $"{r.Max}: {r.Without.Error?.Split('@')[1]} / {r.With.Error?.Split('@')[1]}").ToList();
        Assert.True(differ.Count == 0, differ.Count + ": " + string.Join("; ", differ));
    }

    internal static IEnumerable<long> CountedLimits => Limits(1, 1200, 5);

    public static IEnumerable<object[]> CountedCases => Cases(CountedLimits);

    /// <summary>The limits <see cref="FastLoopCountedStepTests.StepsAreCountedTheSame"/> tries land all through the program, and past its end.</summary>
    [Fact]
    public void StepsAreCountedTheSameThroughTheProgram()
    {
        Assert.Null(Same(Counted).Error);
        // Some 20 of the limits stop it, and fewer than 220 do.
        var ends = BothAt(Counted, new[] { CountedLimits.ElementAt(19), CountedLimits.ElementAt(220), 100000 });
        Assert.All(ends, end => Assert.Equal(end.Without, end.With));
        Assert.NotNull(ends[0].With.Error);
        Assert.Null(ends[1].With.Error);
        Assert.Null(ends[2].With.Error);
    }

    internal const string WithLists = """
        fn run(n) {
            $list = []
            for i in 0..$n {
                $list[$i] = $i
            }
            $t = 0
            for a in 0..$n {
                for b in 0..$n {
                    if $list[$b] > $a {
                        $t = $t + $list[$a]
                    }
                }
            }
            return $t
        }
        echo @run(12)
        """;

    public static IEnumerable<object[]> ListCases => Cases(Limits(1, 600, 3));

    internal const string WithCommands = """
        import KScript.Math
        fn run(n) {
            $list = []
            for i in 0..$n {
                $list[$list->count()] = @abs($i - 5) + 2 ** ($i % 4)
            }
            $t = 0
            for a in 0..$n {
                for b in 0..$list->count() {
                    if @max($list[$b], $a) > @min(6, $b) {
                        $t = $t + @floor($list[$a] / 3) + @ceil($b / 2)
                    }
                }
            }
            return $t
        }
        echo @run(12)
        """;
    internal const string Walked = """
        fn run(n) {
            $list = [3, 1, 4, 1, 5]
            $t = 0
            for a in 0..$n {
                for x in $list {
                    if $x > $a % 4 {
                        $t = $t + $x
                    } else {
                        $list[$list->count()] = $a
                        continue
                    }
                    for y in $list {
                        if $y == 4 {
                            break
                        }
                        $t = $t + 1
                    }
                }
            }
            return "{ $t } { $list->count() }"
        }
        echo @run(9)
        """;

    public static IEnumerable<object[]> CommandCases => Cases(Limits(1, 700, 3));

    public static IEnumerable<object[]> WalkedCases => Cases(Limits(1, 900, 2));

    [Fact]
    public void CommandsAndWalksRunTheSameEveryWay()
    {
        Assert.Null(Same(WithCommands).Error);
        Assert.Null(Same(Walked).Error);
    }

    internal const string WholeNumbersAndWalks = """
        import KScript.Math
        fn run(n) {
            $list = [3, 1, 4, 1, 5]
            $other = [2, 7, 1]
            $w = 0
            $t = 0
            for a in 0..$n {
                $w = $w + @max($a, 2) %% 7 - @min($a ~/ 2, 3)
                if $a == 4 {
                    $w = $w + 0.5
                }
                for x in $list {
                    if $x > 4 {
                        $t = $t + 2 ** ($x % 3) + @abs($x - $a)
                    } elif $x == 1 {
                        $list[$list->count()] = $a % 3
                        continue
                    } else {
                        $t = $t + @floor($w) + @ceil($x / 2)
                    }
                    if $t > 100000 {
                        return -1
                    }
                    $k = 0
                    while $k < $x {
                        $k = $k + 1
                        if $k * $k > $a {
                            break
                        }
                    }
                    $t = $t + $k
                }
                $list = $a % 4 == 3 ? $other : $list
            }
            for x in $list {
                if $x == 7 {
                    return "{ $t } { $w } { $list->count() }"
                }
            }
            return 'none'
        }
        echo @run(6)
        """;

    /// <summary>Every limit through the first turns, then every seventh, up to past the one it runs to the end under.</summary>
    internal static IEnumerable<long> WholeNumberLimits
    {
        get
        {
            for (long next = 1; next < 2000; next += next < 160 ? 1 : 7)
            {
                yield return next;
            }
        }
    }

    public static IEnumerable<object[]> WholeNumberCases => Cases(WholeNumberLimits.Where(limit => limit <= WholeNumbersEnd));

    // The first of the limits it runs to the end under; the cases stop there.
    internal const long WholeNumbersEnd = 454;

    /// <summary>The program gives its answer every way, and the limits stop it up to <see cref="WholeNumbersEnd"/> and no further.</summary>
    [Fact]
    public void WholeNumbersAndWalksEndWhereTheLimitsDo()
    {
        long before = WholeNumberLimits.Last(limit => limit < WholeNumbersEnd);
        var ends = BothAt(WholeNumbersAndWalks, new[] { before, WholeNumbersEnd });
        Assert.All(ends, end => Assert.Equal(end.Without, end.With));
        Assert.NotNull(ends[0].With.Error);
        Assert.Null(ends[1].With.Error);
    }

    [Fact]
    public void WholeNumbersAndWalksRunTheSameEveryWay() => Assert.Equal(("217 12.5 6\n", (string)null), Same(WholeNumbersAndWalks));

    /// <summary>A limit far into a long loop is kept to the step.</summary>
    [Fact]
    public void ALimitFarInIsExact()
    {
        const string code = """
            fn run(n) {
                $t = 0
                for i in 0..$n {
                    $t = $t + 1
                }
                return $t
            }
            echo @run(2000000)
            """;
        var at = SameSteps(code, 1500000);
        Assert.NotNull(at.Error);
        Assert.NotNull(SameSteps(code, 2000001).Error);
        Assert.Null(SameSteps(code, 5000000).Error);
    }
}

// The step-limit sweeps of FastLoopTests, each a class of its own. Together they take about 100 seconds, and a test
// class runs whole on one machine, so as one class they set the length of whichever CI machine ran them (CI splits the
// suite across machines by class: TestShards in TimeLimitFramework.cs).

public class FastLoopCountedStepTests
{
    /// <summary>The limit on steps stops a loop at the same statement with its second copy and without, wherever that is.</summary>
    [Theory]
    [MemberData(nameof(FastLoopTests.CountedCases), MemberType = typeof(FastLoopTests))]
    public void StepsAreCountedTheSame(int part) => FastLoopTests.SameAt(FastLoopTests.Counted, FastLoopTests.Case(FastLoopTests.CountedLimits, part));

    /// <summary>Reading and setting lists as well.</summary>
    [Theory]
    [MemberData(nameof(FastLoopTests.ListCases), MemberType = typeof(FastLoopTests))]
    public void StepsAreCountedTheSameWithLists(int part) => FastLoopTests.SameAt(FastLoopTests.WithLists, FastLoopTests.Case(FastLoopTests.Limits(1, 600, 3), part));
}

public class FastLoopCommandStepTests
{
    /// <summary>With the commands, powers and counts the second copy works out itself.</summary>
    [Theory]
    [MemberData(nameof(FastLoopTests.CommandCases), MemberType = typeof(FastLoopTests))]
    public void StepsAreCountedTheSameWithCommands(int part) => FastLoopTests.SameAt(FastLoopTests.WithCommands, FastLoopTests.Case(FastLoopTests.Limits(1, 700, 3), part));
}

public class FastLoopWalkStepTests
{
    /// <summary>With a list that grows while it is walked, and a break and continue inside the walks.</summary>
    [Theory]
    [MemberData(nameof(FastLoopTests.WalkedCases), MemberType = typeof(FastLoopTests))]
    public void StepsAreCountedTheSameInWalks(int part) => FastLoopTests.SameAt(FastLoopTests.Walked, FastLoopTests.Case(FastLoopTests.Limits(1, 900, 2), part));
}

public class FastLoopWholeNumberStepTests
{
    /// <summary>
    /// With whole numbers that turn into fractions part way, a for-each over a list that grows and is replaced, and
    /// returns from inside the loops: wherever the limit lands, it stops at the same statement.
    /// </summary>
    [Theory]
    [MemberData(nameof(FastLoopTests.WholeNumberCases), MemberType = typeof(FastLoopTests))]
    public void StepsAreCountedTheSameWithWholeNumbersAndWalks(int part) =>
        FastLoopTests.SameAt(FastLoopTests.WholeNumbersAndWalks, FastLoopTests.Case(FastLoopTests.WholeNumberLimits.Where(limit => limit <= FastLoopTests.WholeNumbersEnd), part));
}
