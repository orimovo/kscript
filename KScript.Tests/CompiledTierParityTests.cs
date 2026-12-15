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

    /// <summary>The smallest step budget the script finishes in, found by halving.</summary>
    private static long StepsNeeded(string script, Compilation compile)
    {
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
        Assert.Equal(StepsNeeded(script, Compilation.Regions), StepsNeeded(script, Compilation.Full));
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

    /// <summary>A call site that keeps calling one record type's expression method: arguments and results are converted or refused, and the record's changes are seen.</summary>
    [Fact]
    public void ARecordMethodCalledInALoopConvertsAndRefusesAsTheInterpreterDoes()
    {
        SameInEveryTier("""
            type Point {
              x: int
              y: int
              fn dist(): int => .x * .x + .y * .y
              fn moved(by: int): int => .x + $by
              fn scaled(k) => .x * $k
              fn half(): int => .x / 2
              fn bigger(than: int): bool => .x > $than and .y > $than
              fn pick(first: bool) => $first ? .x : .y
              fn name(): string => .x
            }
            $p = Point({ x: 3, y: 4 })
            $t = 0
            for i in 0..8 {
              $t += $p->dist() + $p->moved($i) + $p->scaled(2)
            }
            echo $t
            for v in [1, '2', 3.0, 2.5, 'x', [1]] {
              try {
                echo $p->moved($v)
              } catch err {
                echo $err.type
              }
            }
            for q in [Point({ x: 4, y: 2 }), Point({ x: 5, y: 2 }), Point({ x: 6, y: 4 })] {
              try {
                echo $q->half()
              } catch err {
                echo $err.type
              }
              echo "{ $q->bigger(1) } { $q->pick(true) } { $q->pick(false) }"
              try {
                echo $q->name()
              } catch err {
                echo $err.type
              }
            }
            for i in 0..4 {
              $p.x = $i
              echo $p->dist()
            }
            for k in [2, 'a', [1], null, 2.5] {
              try {
                echo $p->scaled($k)
              } catch err {
                echo $err.type
              }
            }
            for i in 0..3 {
              try {
                echo $p->moved()
              } catch err {
                echo $err.type
              }
              try {
                echo $p->moved(1, 2)
              } catch err {
                echo $err.type
              }
            }
            """, "300\n4\n5\n6\n5\nType\nType\n2\ntrue 4 2\nType\n2\ntrue 5 2\nType\n3\ntrue 6 4\nType\n16\n17\n20\n25\n6\nType\nType\nType\n7.5\nArgument\nArgument\nArgument\nArgument\nArgument\nArgument\n");
    }

    /// <summary>The site remembers one type at a time and never lets a private method through.</summary>
    [Fact]
    public void OneCallSiteServesTwoRecordTypesAndKeepsPrivateMembersPrivate()
    {
        SameInEveryTier("""
            type Account {
              private secret: int = 7
              owner: string
              private fn hidden(): int => .secret * 2
              fn reveal(): int => .secret + 1
              fn twice(): int => .secret + .secret
            }
            type Other {
              owner: string
              fn reveal(): int => 100
              fn twice() => .owner
            }
            $a = Account({ owner: 'k' })
            $o = Other({ owner: 'z' })
            for r in [$a, $a, $o, $a, $o, $o, $a] {
              echo "{ $r->reveal() } { $r->twice() }"
            }
            for i in 0..3 {
              try {
                echo $a->hidden()
              } catch err {
                echo $err.type
              }
            }
            for v in [$a, null, $a] {
              echo $v?->reveal() ?? 'none'
            }
            """, "8 14\n8 14\n100 z\n8 14\n100 z\n100 z\n8 14\nContext\nContext\nContext\n8\nnone\n8\n");
    }

    /// <summary>Closures reading and loops writing the script's variables: typed and constant ones refuse, and one holding a function can be given another.</summary>
    [Fact]
    public void AnOuterVariableWrittenInALoopKeepsItsRules()
    {
        SameInEveryTier("""
            $base = 3
            $add = fn(x) => $x + $base
            $t = 0
            $n: int = 0
            const $fixed = 9
            $words = 'a'
            for i in 0..6 {
              $t = $add($t)
              $n = $add($i)
              $words = $words + $i
              if $i == 3 { $base = 10 }
            }
            echo "{ $t } { $n } { $words }"
            $id = fn(x) => $x
            $a = $id([1, 2])
            $b = $id(3)
            $c = $id('s')
            $d = $id(null)
            echo "{ $a->join(',') } { $b } { $c } { $d ?? 'none' }"
            for v in [1, [2], 'three', 4.5, { k: 1 }, 6] {
              $got = $id($v)
              echo $got->type()
            }
            for i in 0..3 {
              try {
                $fixed = $i
              } catch err {
                echo $err.type
              }
              try {
                $n = 'text'
              } catch err {
                echo $err.type
              }
            }
            echo "{ $fixed } { $n }"
            fn one() => 1
            fn two() => 2
            $f = @one
            for i in 0..4 {
              echo $f()
              $f = $i % 2 == 0 ? @two : @one
            }
            $f = 5
            try {
              echo $f(1)
            } catch err {
              echo $err.type
            }
            """, "32 15 a012345\n1,2 3 s none\nnumber\nnumber[]\nstring\nnumber\nmap\nnumber\nConst\nType\nConst\nType\nConst\nType\n9 15\n1\n2\n1\n2\nType\n");
    }

    /// <summary>Remainder tests against a literal, sums past the safe whole numbers, and a number variable that turns to text part-way.</summary>
    [Fact]
    public void AWhileIfChainOnRemaindersMatchesTheInterpreter()
    {
        SameInEveryTier("""
            $i = 0
            $t = 0
            while $i < 20 {
              if $i % 3 == 0 { $t += 1 } elif $i % 3 == 1 { $t += 2 } else { $t += 3 }
              if $i % 4 != 0 { $t += $i }
              $i += 1
            }
            echo $t
            $x = -7
            $out = []
            while $x < 8 {
              if $x % 3 == 0 { $out += ['z'] } elif $x % 3 == 1 { $out += ['p'] } elif $x % 3 == -1 { $out += ['m'] } else { $out += [$x] }
              $x += 2.5
            }
            echo $out->join(',')
            $big = 9007199254740000
            $k = 0
            while $k < 5 {
              if $k % 2 == 0 { $big += 500 } else { $big += $big }
              $k += 1
            }
            echo $big
            $v = 0
            $s = 0
            while $v < 9 {
              if $v % 2 == 0 { $s += $v } elif $v == 5 { $v = '7' } else { $s += 1 }
              $v += 1
            }
            echo "{ $v } { $s }"
            $w = 0
            $u = 'a'
            $q = 0
            while $q < 4 {
              if $q % 2 == 0 { $u += $q } else { $w += $q }
              $q += 1
            }
            echo "{ $w } { $u }"
            """, "189\nm,-4.5,-2,0.5,z,5.5\n36028797018963500\n71 8\n4 a02\n");
    }

    /// <summary>A method that fails after its call site has warmed up fails as it would have cold, and a loop item holding the field's name still wins over the record.</summary>
    [Fact]
    public void ARecordMethodFailsTheSameAfterItsSiteWarmsUp()
    {
        const string script = """
            type Counter {
              n: int
              fn deep(d: int): int => .n / $d
            }
            fn run(c, list) {
              $t = 0
              for d in $list {
                $t += $c->deep($d)
              }
              return $t
            }
            $c = Counter({ n: 6 })
            echo @run($c, [1, 2, 3])
            for item in [{ n: 100 }, { m: 1 }] {
              for d in [1, 2, 3] {
                echo $c->deep($d)
              }
            }
            """;
        SameInEveryTier(script, "11\n6\n3\n2\n6\n3\n2\n");
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run(script + "\necho @run($c, [1, 2, 3, 6, 0])", compile));
            Assert.Equal(ErrorTypes.Math, ex.Type);
        }
    }

    [Fact]
    public void ACallThatNeverReturnsStopsAtTheDepthLimitInEveryTier()
    {
        const string script = """
            type Node {
              n: int
              fn down(by: int): int => .n + $by
            }
            $node = Node({ n: 1 })
            $again = fn(x) => $again($node->down($x))
            echo $again(1)
            """;
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run(script, compile));
            Assert.Equal(ErrorTypes.Limit, ex.Type);
        }
    }

    [Theory]
    [InlineData("$i = 0\n$t = 0\nwhile $i < 300 {\n  if $i % 3 == 0 { $t += 1 } elif $i % 3 == 1 { $t += $i } else { $t = $t - 1 }\n  if $i % 7 != 0 { $t += 2 }\n  $i += 1\n}\necho $t")]
    [InlineData("type P {\n  x: int\n  fn sum(by: int): int => .x + $by\n}\n$p = P({ x: 2 })\n$t = 0\nfor i in 0..300 {\n  $t += $p->sum($i)\n}\necho $t")]
    [InlineData("$base = 2\n$add = fn(x) => $x + $base\n$t = 0\nfor i in 0..300 {\n  $t = $add($t)\n}\necho $t")]
    [InlineData("$base = 2\n$add = fn(x) => $x + $base\n$t = 0\n$i = 0\nwhile $i < 300 {\n  $t = $add($t) % 1003\n  if $add($i) % 2 == 0 { $t += 1 }\n  $i += 1\n}\necho $t")]
    [InlineData("fn run() {\n  $base = 2\n  $add = fn(x) => $x + $base\n  $t = 0\n  for i in 0..300 {\n    $t = $add($t) % 1003\n  }\n  return $t\n}\necho @run()")]
    [InlineData("fn run(f) {\n  $t = 0\n  $i = 0\n  while $i < 300 {\n    $t = $f($t) % 1003\n    if $f($i) % 2 == 0 { $t += 1 }\n    $i += 1\n  }\n  return $t\n}\n$base = 2\necho @run(fn(x) => $x + $base)")]
    public void FasterLoopsCountTheSameStepsInEveryTier(string script)
    {
        Assert.Equal(StepsNeeded(script, Compilation.Regions), StepsNeeded(script, Compilation.Full));
    }

    /// <summary>
    /// A top-level loop that calls a lambda a variable holds keeps its variables in slots only while the lambda can't
    /// tell: one that reads what the loop sets, a variable set to another lambda part-way, values that aren't numbers,
    /// typed and constant variables, and a lambda that fails all give what the interpreter gives.
    /// </summary>
    [Fact]
    public void ALoopCallingALambdaInAVariableMatchesTheInterpreter()
    {
        SameInEveryTier("""
            // lambda reads a variable the loop sets: must see each new value
            $t = 0
            $peek = fn(x) => $x + $t
            for i in 0..5 {
              $t = $peek($i)
            }
            echo $t
            // lambda reads the loop's own item name
            $i = 100
            $see = fn(x) => $x + $i
            $u = 0
            for i in 0..4 {
              $u = $u + $see(1)
            }
            echo "{ $u } { $i }"
            // variable called and set in the loop
            $f = fn(x) => $x + 1
            $g = fn(x) => $x * 2
            $v = 1
            for k in 0..6 {
              $v = $f($v)
              if $k == 2 { $f = $g }
            }
            echo $v
            // base changes between loops
            $base = 3
            $add = fn(x) => $x + $base
            $w = 0
            for r in 0..3 {
              $n = 0
              while $n < 4 {
                $w = $add($w)
                $n += 1
              }
            }
            echo $w
            $base = 10
            for r in 0..3 { $w = $add($w) }
            echo $w
            $base = 'px'
            $s = 0
            for r in 0..3 { $s = $add($s) }
            echo $s
            // two arguments, non-number values, missing and extra arguments
            $mix = fn(a, b) => $a * $b + $base
            $base = 0.5
            $m = 1
            for r in 1..5 { $m = $mix($m, $r) }
            echo $m
            $join = fn(a) => $a + 1
            $txt = '7'
            for r in 0..3 { $txt = $join($txt) }
            echo $txt
            $big = 9007199254740000
            $grow = fn(x) => $x + 500
            for r in 0..4 { $big = $grow($big) }
            echo $big
            for r in 0..2 {
              try {
                echo $mix(1)
              } catch err {
                echo $err.type
              }
            }
            // typed and const outer variables written in a loop that calls
            $typed: int = 0
            const $fixed = 4
            $inc = fn(x) => $x + $fixed
            for r in 0..3 { $typed = $inc($typed) }
            echo $typed
            // the called variable holds something else
            $notfn = 5
            $z = 0
            try {
              for r in 0..3 { $z = $notfn($z) }
            } catch err {
              echo "{ $err.type } { $z }"
            }
            // error inside the lambda part-way: what was set stays set
            $den = 2
            $div = fn(x) => 12 / ($den - $x)
            $q = 0
            try {
              for r in 0..5 { $q = $q + $div($r) }
            } catch err {
              echo "{ $err.type } { $q }"
            }
            // conditional, comparison and typed parameter bodies
            $pick = fn(x) => $x > 2 ? $x : 0 - $x
            $typedp = fn(x: int) => $x + 1
            $c = 0
            for r in 0..5 { $c = $c + $pick($r) + $typedp($r) }
            echo $c
            """, "10\n404 100\n32\n36\n66\n0pxpxpx\n44.5\n7111\n9007199254742000\nType\nType\n12\nType 0\nMath 18\n19\n");
    }

    [Fact]
    public void ALambdaThatFailsInALoopFailsTheSameInEveryTier()
    {
        const string script = """
            $den = 3
            $div = fn(x) => 12 / ($den - $x)
            fn run(n) {
              $q = 0
              for r in 0..$n { $q = $q + $div($r) }
              return $q
            }
            echo @run(2)
            """;
        SameInEveryTier(script, "10\n");
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run(script + "\n$q = 0\nfor r in 0..6 { $q = $q + $div($r) }", compile));
            Assert.Equal(ErrorTypes.Math, ex.Type);
        }
    }

    /// <summary>
    /// A loop in a function's body that calls a lambda a variable holds (one made there, passed in, returned by
    /// another function or the script's own) works the call out as numbers only while nothing the loop does can
    /// change what the lambda reads: a variable the loop sets, another call that sets one, a closure that differs
    /// from one call of the function to the next, values that aren't numbers and lambdas that fail all give what
    /// the interpreter gives.
    /// </summary>
    [Fact]
    public void AFunctionsLoopCallingALambdaMatchesTheInterpreter()
    {
        SameInEveryTier("""
            // A: param lambda reads a global the loop sets
            $g = 1
            fn a(f) {
              $t = 0
              for i in 0..6 {
                $g = $g + 1
                $t = $f($t)
              }
              return $t
            }
            echo @a(fn(x) => $x + $g)
            echo $g
            // B: another call in the loop changes what the lambda reads
            $base = 1
            $bump = fn(x) {
              $base = $base + $x
              return $x
            }
            fn b(add, bump) {
              $t = 0
              $u = 0
              for i in 0..6 {
                $t = $add($t)
                $u = $bump($i)
                $t = $add($t)
              }
              return $t
            }
            echo @b(fn(x) => $x + $base, $bump)
            echo $base
            // C: call inside text and list steps changes what the lambda reads
            $base = 1
            fn c(add, bump) {
              $t = 0
              $s = ''
              $xs = []
              for i in 0..6 {
                $t = $add($t)
                $s = "{ $s }{ $bump($i) }"
                $t = $add($t)
                $xs += [$bump(1)]
                $t = $add($t) + $xs[0]
              }
              return "{ $t } { $s } { $xs->count() }"
            }
            echo @c(fn(x) => $x + $base, $bump)
            // D: same call site, different lambdas and closures on each call of the function
            fn d(k, n) {
              $add = fn(x) => $x + $k
              $t = 0
              for i in 0..$n { $t = $add($t) }
              if $k > 0 { return $t + @d($k - 1, $n) }
              return $t
            }
            echo @d(4, 5)
            // E: closure value changes between calls of the function
            $base = 2
            $add = fn(x) => $x + $base
            fn e() {
              $t = 0
              for i in 0..4 { $t = $add($t) }
              return $t
            }
            echo @e()
            $base = 10
            echo @e()
            $base = 'px'
            echo @e()
            $base = null
            try { echo @e() } catch err { echo $err.type }
            $add = fn(x) => $x * 3 + 1
            echo @e()
            $add = 7
            try { echo @e() } catch err { echo $err.type }
            // F: variable set to another lambda part-way, in and out of the loop
            fn f() {
              $f = fn(x) => $x + 1
              $g = fn(x) => $x * 2
              $v = 1
              for k in 0..6 {
                $v = $f($v)
                if $k == 2 { $f = $g }
              }
              $h = $f
              for k in 0..3 { $v = $h($v) }
              $h = fn(x) => $x - 1
              for k in 0..3 { $v = $h($v) }
              return $v
            }
            echo @f()
            // G: non-number values, big numbers, wrong argument counts
            fn g() {
              $base = 0.5
              $mix = fn(a, b) => $a * $b + $base
              $m = 1
              for r in 1..5 { $m = $mix($m, $r) }
              echo $m
              $join = fn(a) => $a + 1
              $txt = '7'
              for r in 0..3 { $txt = $join($txt) }
              echo $txt
              $big = 9007199254740000
              $grow = fn(x) => $x + 500
              for r in 0..4 { $big = $grow($big) }
              echo $big
              for r in 0..2 {
                try {
                  echo $mix(1)
                } catch err {
                  echo $err.type
                }
              }
              $one = fn(a) => $a + 1
              $z = 0
              try {
                for r in 0..3 { $z = $one($z, 2) }
              } catch err {
                echo "{ $err.type } { $z }"
              }
              echo $z
              $str = fn(a) => 'n' + $a
              $o = 0
              for r in 0..3 { $o = $str($o) }
              echo $o
              $neg = fn(a) => 0 - $a
              $p = 0
              for r in 0..3 { $p = $neg($p) * 1 }
              echo $p
              $dz = fn(a) => $a % 0
              try {
                for r in 0..3 { $p = $dz($r) }
              } catch err {
                echo "{ $err.type } { $p }"
              }
            }
            @g()
            // H: typed and const variables
            fn h() {
              $typed: int = 0
              const $fixed = 4
              $inc = fn(x) => $x + $fixed
              for r in 0..3 { $typed = $inc($typed) }
              echo $typed
              $half = fn(x) => $x / 2
              try {
                for r in 0..3 { $typed = $half($typed + 1) }
              } catch err {
                echo "{ $err.type } { $typed }"
              }
              $tp = fn(x: int) => $x + 1
              $c = 0
              for r in 0..5 { $c = $c + $tp($r) }
              echo $c
              try {
                for r in 0..5 { $c = $c + $tp($r + 0.5) }
              } catch err {
                echo "{ $err.type } { $c }"
              }
            }
            @h()
            // I: error inside the lambda part-way
            fn i2() {
              $den = 2
              $div = fn(x) => 12 / ($den - $x)
              $q = 0
              try {
                for r in 0..5 { $q = $q + $div($r) }
              } catch err {
                echo "{ $err.type } { $q }"
              }
              $undef = fn(x) => $x + $nothere
              try {
                for r in 0..5 { $q = $q + $undef($r) }
              } catch err {
                echo "{ $err.type } { $q }"
              }
            }
            @i2()
            // J: lambda made in a loop that isn't typed, called in a typed one
            fn j() {
              $t = 0
              for k in [1, 2, 3] {
                $add = fn(x) => $x + $k
                for i in 0..4 { $t = $add($t) }
              }
              $n = 0
              while $n < 3 {
                $m = $n * 10
                $add2 = fn(x) => $x + $m
                for i in 0..4 { $t = $add2($t) }
                $n += 1
              }
              return $t
            }
            echo @j()
            // K: the loop's item name is one the lambda reads
            $i = 100
            $see = fn(x) => $x + $i
            fn k(see) {
              $u = 0
              for i in 0..4 { $u = $u + $see(1) }
              return $u
            }
            echo @k($see)
            fn k2() {
              $u = 0
              for i in 0..4 { $u = $u + $see(1) }
              return $u
            }
            echo @k2()
            // L: in tests, ranges and nested loops
            fn l(f) {
              $c = 0
              for a in 0..$f(4) {
                for b in $f(0)..$f($a) {
                  if $f($b) % 2 == 0 { $c += 1 } elif $f($a) > 3 { $c += 10 } else { $c += 100 }
                }
              }
              $w = 0
              while $f($w) < 9 { $w = $f($w) }
              return "{ $c } { $w }"
            }
            echo @l(fn(x) => $x + 1)
            // M: a function, a record's method and a named function held in the variable
            fn twice(x) => $x * 2
            fn m() {
              $f = twice
              $t = 1
              for r in 0..4 { $t = $f($t) }
              return $t
            }
            try { echo @m() } catch err { echo $err.type }
            // N: lambda that reads the variable the loop sets, made in the function
            fn n() {
              $t = 0
              $peek = fn(x) => $x + $t
              for i in 0..5 { $t = $peek($i) }
              return $t
            }
            echo @n()
            // O: nested lambda calls and a lambda calling a lambda
            fn o() {
              $inc = fn(x) => $x + 1
              $dbl = fn(x) => $inc($x) * 2
              $t = 0
              for i in 0..5 { $t = $inc($inc($t)) + $dbl($i) }
              return $t
            }
            echo @o()
            """, "27\n7\n67\n16\n165 012345 6\n50\n8\n40\n0pxpxpxpx\nType\n40\nType\n253\n44.5\n7111\n9007199254742000\nType\nType\nArgument 0\n0\nnnn0\n0\nMath 0\n12\n15\nMath 18\nName 18\n144\n404\n404\n136 8\nName\n10\n40\n");
    }

    [Fact]
    public void AFunctionsLoopCallingALambdaStopsAtTheSameDepthInEveryTier()
    {
        const string deep = """
            fn deep(f, n) {
              $t = 0
              for i in 0..3 { $t = $f($t) }
              if $n == 0 { return $t }
              return $t + @deep($f, $n - 1)
            }

            """;
        SameInEveryTier(deep + "echo @deep(fn(x) => $x + 1, 300)", "903\n");
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run(deep + "echo @deep(fn(x) => $x + 1, 2000)", compile));
            Assert.Equal(ErrorTypes.Limit, ex.Type);
        }
    }

    [Fact]
    public void ALambdaThatFailsInAFunctionsLoopFailsTheSameInEveryTier()
    {
        const string script = """
            fn run(f, n) {
              $q = 0
              for r in 0..$n {
                $q = $f($q)
              }
              return $q
            }
            echo @run(fn(x) => $x + 1, 3)
            """;
        SameInEveryTier(script, "3\n");
        foreach (Compilation compile in new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full })
        {
            var ex = Assert.Throws<KScriptException>(() => Run(script + "\necho @run(fn(x) => $x + $missing, 3)", compile));
            Assert.Equal(ErrorTypes.Name, ex.Type);
        }
    }
}
