using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// What the compiled tiers run without the interpreter (typed <c>while</c> loops, if/elif/else chains in typed
/// loops, <c>$f(...)</c> and <c>Type(...)</c> calls, records made from data that fits, searches over picks, sorts of
/// numbers, a loop's assignments to its script's variables) gives what the interpreter gives.
/// </summary>
public class CompiledTierParityTests
{
    private static string Run(string script, Compilation compile)
    {
        var output = new StringWriter { NewLine = "\n" };
        var interpreter = new Interpreter(KScriptHost.ForText(output, ""), options: new InterpreterOptions { Compile = compile });
        interpreter.RunText(script, Path.Combine(Path.GetTempPath(), "tiers.kscript"));
        return output.ToString();
    }

    private static void SameInEveryTier(string script, string expected)
    {
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full })
            Assert.Equal(expected, Run(script, compile));
    }

    [Fact]
    public void WhileLeavesAndSkipsThroughAnIfChain()
    {
        SameInEveryTier("""
            $i = 0
            $log = []
            while $i < 9 {
              $i += 1
              $seen = $i * 2
              if $i == 2 { continue } elif $i == 7 { break } else { $log += [$seen] }
            }
            echo $log->join(',')
            """, "2,6,8,10,12\n");
    }

    [Fact]
    public void WhileGoesOnWhenItsTestStopsBeingANumber()
    {
        SameInEveryTier("""
            $x = 0
            $turns = 0
            while $x < 5 {
              $x += 1
              $turns += 1
              if $x == 3 { $x = '10' }
            }
            echo $x
            echo $turns
            """, "10\n3\n");
    }

    [Fact]
    public void NestedWhileKeepsEachLoopsVariables()
    {
        SameInEveryTier("""
            $n = 0
            $outer = 0
            while $n < 4 {
              $m = 0
              while $m < $n {
                $m += 1
                if $m == 2 { continue }
                $outer += $m
              }
              $n += 1
            }
            echo $outer
            """, "6\n");
    }

    [Fact]
    public void AnIfChainTakesItsFirstTrueTestWhateverEachTestReads()
    {
        // The second test reads text and the third meets text where it had a number: both leave the typed tier mid-chain.
        SameInEveryTier("""
            $name = 'b'
            $v = 1
            $out = []
            for n in 0..8 {
              if $n % 4 == 0 { $out += ['four'] } elif $name == 'b' and $n == 3 { $out += ['name'] } elif $v > 2 { $out += ['v'] } else { $out += [$n] }
              if $n == 5 { $v = '7' }
              if $n == 6 { $v = 'word' }
            }
            echo $out->join(',')
            """, "four,1,2,name,four,5,v,7\n");
    }

    [Fact]
    public void AnIfChainCountsTheSameStepsInEveryTier()
    {
        const string script = """
            $t = 0
            for i in 0..200 {
              if $i % 3 == 0 { $t += 1 } elif $i % 3 == 1 { $t += 2 } else { $t += 3 }
            }
            $j = 0
            while $j < 200 {
              $j += 1
            }
            echo $t
            """;
        long? StepsNeeded(Compilation compile)
        {
            // The smallest budget the script finishes in, found by halving.
            long low = 1, high = 100_000;
            while (low < high)
            {
                long middle = (low + high) / 2;
                var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter(), ""), options: new InterpreterOptions { Compile = compile, MaxSteps = middle });
                try
                {
                    interpreter.RunText(script, Path.Combine(Path.GetTempPath(), "steps.kscript"));
                    high = middle;
                }
                catch (KScriptException ex) when (ex.Type == ErrorTypes.Limit)
                {
                    low = middle + 1;
                }
            }
            return low;
        }
        Assert.Equal(StepsNeeded(Compilation.Regions), StepsNeeded(Compilation.Full));
    }

    [Fact]
    public void AFunctionInAVariableIsCalledWithItsValues()
    {
        SameInEveryTier("""
            fn adder(n) => fn(x) => $x + $n
            fn twice(n) => $n * 2
            $add = @adder(3)
            $pair = fn(a, b) => "{ $a }:{ $b }"
            $three = fn(a, b, c) => [$a, $b, $c]->join('-')
            $named = @twice
            $t = 0
            for i in 0..5 {
              $t = $add($t)
            }
            echo $t
            echo $pair('k', 2)
            echo $pair('only')
            echo $three(1, 'two', 3)
            echo $named(21)
            echo $pair(['a', 'b']->join('+'), $add(1))
            """, "15\nk:2\nonly:\n1-two-3\n42\na+b:4\n");
    }

    [Fact]
    public void ACallThatCannotBeMadeFailsTheSameWayInEveryTier()
    {
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Full })
        {
            var tooMany = Assert.Throws<KScriptException>(() => Run("$add = fn(a) => $a + 1\necho $add(1, 2)", compile));
            Assert.Equal(ErrorTypes.Argument, tooMany.Type);
            var notAFunction = Assert.Throws<KScriptException>(() => Run("$n = 5\necho $n(1)", compile));
            Assert.Equal(ErrorTypes.Type, notAFunction.Type);
        }
    }

    [Fact]
    public void AFunctionThatCallsItselfThroughAVariableStopsAtTheDepthLimit()
    {
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run("""
                $state = { f: null }
                $state.f = fn(n) => $state.f($n + 1)
                $go = $state.f
                echo $go(0)
                """, compile));
            Assert.Equal(ErrorTypes.Limit, ex.Type);
        }
    }

    [Theory]
    [InlineData("['ann', 'bob', 'cy', 'dee']->combinations(2)->find(fn(a, b) => $a + $b == 'bobdee')->join(' ')", "bob dee")]
    [InlineData("['ann', 'bob', 'cy', 'dee']->permutations(3)->find(fn(a, b, c) => $c == 'ann' and $a == 'dee')->join(' ')", "dee bob ann")]
    [InlineData("[1, 'two', 3, 4]->combinations(2)->find(fn(a, b) => $a + $b == 7)->join(' ')", "3 4")]
    [InlineData("[9007199254740000, 9007199254740900, 5, 7]->combinations(2)->find(fn(a, b) => $a + $b == 12)->join(' ')", "5 7")]
    [InlineData("(1..6)->combinations(2)->any(fn(a, b) => $a * $b == 20)", "true")]
    [InlineData("(1..6)->combinations(2)->find(fn(a, b) => $a * $b == 99) ?? 'none'", "none")]
    [InlineData("(1..6)->lazy()->combinations(2)->filter(fn(a, b) => $a + $b == 7)->to_list()->map(fn(p) => $p->join('+'))->join(' ')", "2+5 3+4")]
    [InlineData("(1..5)->permutations(2)->find(fn(a, b) => $a - $b == 3)->join(' ')", "4 1")]
    [InlineData("(1..5)->lazy()->map(fn(n) => $n * 2)->combinations(2)->find(fn(a, b) => $a + $b == 14)->join(' ')", "6 8")]
    [InlineData("(1..5)->combinations(2)->find(fn(p) => $p[0] + $p[1] == 7)->join(' ')", "3 4")]
    public void ASearchOverPicksGivesEachPickToTheFunctionsParameters(string expression, string expected)
    {
        SameInEveryTier("echo " + expression, expected + "\n");
    }

    [Fact]
    public void ASearchOverPicksKeepsTheListItWasGiven()
    {
        // The pick found is a list of its own, and the search leaves the items as they were.
        SameInEveryTier("""
            $items = [3, 1, 2]
            $found = $items->permutations(2)->find(fn(a, b) => $a < $b)
            $found += [9]
            echo $found->join(',')
            echo $items->join(',')
            """, "1,3,9\n3,1,2\n");
    }

    private const string Types = """
        type Point {
          x: int
          y: int
          fn dist(): int => .x * .x + .y * .y
          fn moved(by: int): int => .x + $by
          fn label(): string => "({ .x }, { .y })"
        }
        type Named {
          name: string
          score: float = 1.5
          tag?: string
          ok: bool
        }
        type Renamed {
          stars: int from stargazers_count
          name: string
        }
        type Checked {
          low: int
          high: int
          validate: $low <= $high, 'low must not be above high'
        }
        fn show(make) {
          try {
            echo $make()->convert(to: json)
          } catch err {
            echo $err.type
          }
        }

        """;

    [Fact]
    public void ARecordMadeFromDataThatFitsIsTheRecordTheChecksMake()
    {
        SameInEveryTier(Types + """
            @show(fn() => Point({ x: 1, y: 2 }))
            @show(fn() => Point({ y: 2, x: 1 }))
            @show(fn() => Point(x: 5, y: 6))
            @show(fn() => Named({ name: 'a', score: 2, tag: 't', ok: true }))
            @show(fn() => Renamed({ stargazers_count: 4, name: 'k' }))
            @show(fn() => Checked({ low: 1, high: 2 }))
            $p = Point({ x: 3, y: 4 })
            echo $p->type()
            $copy = $p
            $copy.x = 30
            echo $p.x
            echo $copy.x
            """, "{\"x\":1,\"y\":2}\n{\"x\":1,\"y\":2}\n{\"x\":5,\"y\":6}\n{\"name\":\"a\",\"score\":2,\"tag\":\"t\",\"ok\":true}\n"
                + "{\"stars\":4,\"name\":\"k\"}\n{\"low\":1,\"high\":2}\nPoint\n3\n30\n");
    }

    [Fact]
    public void DataThatDoesNotFitAsItIsStillTakesTheChecks()
    {
        // Extra and missing keys, values to convert, a default, a null, a key in another case, a rule on the record.
        SameInEveryTier(Types + """
            @show(fn() => Point({ x: 1, y: 2, z: 3 }))
            @show(fn() => Point({ x: 1 }))
            @show(fn() => Point({ x: '1', y: 2 }))
            @show(fn() => Point({ x: 1.5, y: 2 }))
            @show(fn() => Point({ x: null, y: 2 }))
            @show(fn() => Point({ X: 1, y: 2 }))
            @show(fn() => Named({ name: 'a', ok: false }))
            @show(fn() => Named({ name: 5, score: 2, tag: 't', ok: true }))
            @show(fn() => Named({ name: 'a', score: 2, tag: null, ok: true }))
            @show(fn() => Renamed({ stars: 4, name: 'k' }))
            @show(fn() => Checked({ low: 3, high: 2 }))
            """, "{\"x\":1,\"y\":2}\nShape\n{\"x\":1,\"y\":2}\nShape\nShape\n{\"x\":1,\"y\":2}\n"
                + "{\"name\":\"a\",\"score\":1.5,\"tag\":null,\"ok\":false}\n{\"name\":\"5\",\"score\":2,\"tag\":\"t\",\"ok\":true}\n"
                + "{\"name\":\"a\",\"score\":2,\"tag\":null,\"ok\":true}\nShape\nShape\n");
    }

    [Fact]
    public void AMethodReadsItsRecordsFieldsInEveryTier()
    {
        SameInEveryTier(Types + """
            $p = Point({ x: 3, y: 4 })
            echo $p->dist()
            echo $p->moved(10)
            echo $p->label()
            $points = [Point({ x: 1, y: 1 }), Point({ x: 2, y: 0 })]
            $t = 0
            for q in $points {
              $t += .x + $q->dist()
            }
            echo $t
            echo $points->sort(by: .y)->map(fn(q) => $q->label())->join(' ')
            """, "25\n13\n(3, 4)\n9\n(2, 0) (1, 1)\n");
    }

    [Fact]
    public void APrivateFieldStaysPrivateToItsTypesMethods()
    {
        const string script = """
            type Account {
              private secret: int = 7
              owner: string
              fn reveal(): int => .secret + 1
            }
            $a = Account({ owner: 'k' })
            echo $a->reveal()
            for acct in [$a] {
              echo .owner
            }
            fn peek(list) {
              for acct in $list {
                return .secret + 0
              }
            }
            echo @peek([$a])
            """;
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Full })
        {
            var output = new StringWriter { NewLine = "\n" };
            var interpreter = new Interpreter(KScriptHost.ForText(output, ""), options: new InterpreterOptions { Compile = compile });
            var ex = Assert.Throws<KScriptException>(() => interpreter.RunText(script, Path.Combine(Path.GetTempPath(), "private.kscript")));
            Assert.Equal(ErrorTypes.Context, ex.Type);
            Assert.Equal("8\nk\n", output.ToString());
        }
    }

    [Fact]
    public void ANameCalledWithValuesFindsItsFunctionOrType()
    {
        SameInEveryTier("""
            type Pair {
              low: int
              high: int
            }
            fn double(n) => $n * 2
            fn greet(name, mark) => "hi { $name }{ $mark }"
            $t = 0
            for i in 0..4 {
              $c = Pair({ low: $i, high: $i + 1 })
              $t += double($c.high) + double($i)
            }
            echo $t
            echo greet('k', '!')
            $make = fn(n) => Pair({ low: $n, high: $n })
            echo $make(4).low
            """, "32\nhi k!\n4\n");
    }

    [Theory]
    [InlineData("[3, 1, 2, 1, 0, 2.5, -7]->sort()->join(' ')", "-7 0 1 1 2 2.5 3")]
    [InlineData("[3, 1, 2, 1, 0, 2.5, -7]->sort(order: desc)->join(' ')", "3 2.5 2 1 1 0 -7")]
    [InlineData("[3, 'b', 1, 'a']->sort()->join(' ')", "1 3 a b")]
    [InlineData("[9007199254740993, 2, 9007199254740992]->sort()->join(' ')", "2 9007199254740992 9007199254740993")]
    [InlineData("[]->sort()->count()", "0")]
    [InlineData("[5]->sort()->join(' ')", "5")]
    [InlineData("(0..10)->lazy()->map(fn(n) => (7 * $n) % 5)->sort()->to_list()->join(' ')", "0 0 1 1 2 2 3 3 4 4")]
    public void NumbersSortAsTheGeneralSortOrdersThem(string expression, string expected)
    {
        SameInEveryTier("echo " + expression, expected + "\n");
    }

    [Theory]
    // Items with equal keys keep the order they came in, smallest first or largest first.
    [InlineData("->sort(by: .k)", "bdace")]
    [InlineData("->sort(by: .k, order: desc)", "eacbd")]
    [InlineData("->sort(by: fn(r) => 0 - $r.k)", "eacbd")]
    [InlineData("->sort(by: fn(r: map) => $r.k)", "bdace")]
    [InlineData("->sort(by: fn(r) => $r.n)", "abcde")]
    [InlineData("->sort(by: fn(r) => [$r.k, $r.n])", "bdace")]
    [InlineData("->sort(fn(a, b) => $b.k - $a.k)", "eacbd")]
    public void ASortByANumberKeyKeepsEqualKeysInOrder(string sort, string expected)
    {
        SameInEveryTier($$"""
            $rows = [{ n: 'a', k: 2 }, { n: 'b', k: 1 }, { n: 'c', k: 2 }, { n: 'd', k: 1 }, { n: 'e', k: 3 }]
            echo $rows{{sort}}->map(.n)->join('')
            """, expected + "\n");
    }

    [Fact]
    public void ASortThatCannotOrderItsItemsStillSaysSo()
    {
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run("echo [1, null, 2]->sort()->join(' ')", compile));
            Assert.Equal(ErrorTypes.Type, ex.Type);
        }
    }

    [Fact]
    public void ALoopSetsItsScriptsVariablesAndKeepsItsOwn()
    {
        SameInEveryTier("""
            $t = 0
            $n: int = 0
            $words = ['a']
            fn bump() {
              for i in 0..3 {
                $local = $i * 2
                $seen = $local
              }
              return $seen ?? 'gone'
            }
            for i in 0..4 {
              $t = $t + $i
              $n = $i
              $fresh = $i
              $words = $words + ['b']
            }
            echo "{ $t } { $n } { $words->count() }"
            echo @bump()
            $f = fn(x) => $x + $t
            for i in 0..3 {
              $t = $f($i)
            }
            echo $t
            """, "6 3 5\ngone\n9\n");
    }

    [Theory]
    [InlineData("$n: int = 0\nfor i in 0..3 {\n  $n = 'text'\n}\necho $n", "Type")]
    [InlineData("for i in 0..3 {\n  $fresh = $i\n}\necho $fresh", "Name")]
    public void ALoopThatCannotSetAVariableFailsTheSameWayInEveryTier(string script, string type)
    {
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run(script, compile));
            Assert.Equal(type, ex.Type.ToString());
        }
    }

    [Fact]
    public void AddingToAVariableIsASumOrTextByWhatItHolds()
    {
        // $m starts as a number and becomes text part of the way through: the same statement then adds text.
        SameInEveryTier("""
            fn run() {
              $t = 0
              $s = 'a'
              $m = 0
              for i in 0..6 {
                $t += $i
                $s += $i
                $m += $i
                if $i == 3 { $m = 'now text ' }
              }
              return "{ $t } { $s } { $m }"
            }
            echo @run()
            $t = 0
            $s = 'a'
            $i = 0
            while $i < 5 {
              $t += $i
              $s += $i
              $i += 1
            }
            echo "{ $t } { $s }"
            $big = 9007199254740000
            for i in 0..4 {
              $big += $big
            }
            echo $big
            """, "15 a012345 now text 45\n10 a01234\n144115188075840000\n");
    }

    [Theory]
    [InlineData("[1, 2, 3]->reduce(fn(total, n) => $total + $n, 10)", "16")]
    [InlineData("[1, 2, 3]->reduce(fn(total, n) => $total + $n)", "6")]
    [InlineData("[]->reduce(fn(total, n) => $total + $n) ?? 'none'", "none")]
    [InlineData("[5]->reduce(fn(total, n) => $total + $n)", "5")]
    [InlineData("['a', 'b']->reduce(fn(total, n) => \"{ $total }{ $n }\", '>')", ">ab")]
    [InlineData("[[1], [2]]->reduce(fn(total, n) => $total + $n, [])->count()", "2")]
    [InlineData("[1, 2, 3]->reduce(fn(total: int, n: int) => $total + $n, 0)", "6")]
    public void ReduceGivesItsFunctionTheTotalAndTheItem(string expression, string expected)
    {
        SameInEveryTier("echo " + expression, expected + "\n");
    }

    [Theory]
    [InlineData("echo [1, 2, 3]->reduce(fn(total) => $total * 2, 1)", "Type")]
    [InlineData("echo [1, 2]->reduce(fn(total, n) => $total->nothing(), 0)", "Name")]
    public void AReduceThatCannotRunFailsTheSameWayInEveryTier(string script, string type)
    {
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run(script, compile));
            Assert.Equal(type, ex.Type.ToString());
        }
    }
}
