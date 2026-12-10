using System.Globalization;
using KScript.Runtime;
using Xunit;

namespace KScript.Tests;

/// <summary>
/// The quicker ways text, maps, JSON, ->split() and ->join() take give what the usual ways give: each script runs
/// interpreted and in every compiled mode, and all four must agree.
/// </summary>
public class TextMapAndJsonSpeedTests
{
    private static (string Output, string Error) Run(string code, Compilation compile)
    {
        var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var options = new InterpreterOptions { Timeout = TimeSpan.FromSeconds(60), Compile = compile };
        try
        {
            new Interpreter(KScriptHost.ForText(output, ""), options: options).RunText(code, Path.Combine(Path.GetTempPath(), "speed.kscript"));
            return (output.ToString(), null);
        }
        catch (KScriptException e)
        {
            return (output.ToString(), $"{e.Type}: {e.Message} @{e.Line}:{e.Column}");
        }
    }

    private static void Expect(string code, string output, string error = null)
    {
        foreach (var mode in new[] { Compilation.Off, Compilation.Scopes, Compilation.Regions, Compilation.Full })
            Assert.Equal((output, error), Run(code, mode));
    }

    private static (string Output, string Error) Same(string code)
    {
        var interpreted = Run(code, Compilation.Off);
        foreach (var mode in new[] { Compilation.Scopes, Compilation.Regions, Compilation.Full })
            Assert.Equal(interpreted, Run(code, mode));
        return interpreted;
    }

    // $text += "..." in a loop adds to the text in place (see FastBlocks.TextAppendStep), and the text is filled in
    // on the stack (see FastBlocks.FilledText): numbers of every kind, and text too long for the buffer.
    [Fact]
    public void TextAddedInALoopIsWhatTheUsualWayMakes()
    {
        Expect("""
            $t = ''
            for i in 0..300 {
              $t += "w{ $i % 7 }-{ $i * 1.5 }/{ 0 - $i } "
            }
            echo $t->count()
            echo $t->slice(0, 40)
            $odd = ''
            for i in 0..3 {
              $odd += "{ $i * -0 }|{ 123456789012345 + $i }|{ 1000000000000000 + $i }|{ $i / 3 }|"
            }
            echo $odd
            $long = ''
            for i in 0..3 {
              $long += "{ $i }aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa{ $i }"
            }
            echo $long->count()
            $key = ''
            $seen = {}
            for i in 0..5 {
              $key = "k{ $i % 2 }"
              $seen[$key] = ($seen[$key] ?? 0) + 1
            }
            echo $seen
            """,
            "3715\nw0-0/0 w1-1.5/-1 w2-3/-2 w3-4.5/-3 w4-6/\n0|123456789012345|1000000000000000|0|0|123456789012346|1000000000000001|0.333333333333333|0|123456789012347|1000000000000002|0.666666666666667|\n210\n{\n  \"k0\": 3,\n  \"k1\": 2\n}\n");
    }

    // What isn't plain text added to text goes the usual way, with the usual answer or error.
    [Theory]
    [InlineData("""
        $n = 5
        for i in 0..3 {
          $n += "x{ $i }"
        }
        echo $n
        """)]
    [InlineData("""
        $t: string = 'a'
        for i in 0..3 {
          $t += "{ $i }"
        }
        echo $t
        """)]
    [InlineData("""
        $t = ['a']
        for i in 0..3 {
          $t += "{ $i }"
        }
        echo $t
        """)]
    [InlineData("""
        const $t = 'a'
        for i in 0..3 {
          $t += "{ $i }"
        }
        echo $t
        """)]
    public void TextAddedToSomethingElseGoesTheUsualWay(string code) => Same(code);

    // text->count() answers without binding (see Interpreter.CoreMethod), text that reads as a number included.
    [Fact]
    public void TextCountIsTheNumberOfCharacters()
    {
        Expect("""
            $c = 0
            for w in ['abc', '12', '', '1.5', 'héllo'] {
              $c += $w->count()
            }
            echo $c
            echo '42'->count()
            try { echo 'ab'->count(1) } catch err { echo $err.message }
            """,
            "13\n2\n->count() takes at most 0 arguments: ->count().\n");
    }

    // With an extension method in the module, ->count() of text takes the usual way, with the same answer.
    [Fact]
    public void TextCountWithExtensionsAboutIsTheSame()
    {
        Expect("""
            extend string {
              fn shout() => $this->upper() + '!'
            }
            $c = 0
            for w in ['abc', '12'] {
              $c += $w->count()
            }
            echo $c
            echo 'a'->shout()
            """,
            "5\nA!\n");
    }

    // A long value is measured and written straight into its string (see Values.PlainJson); it reads back the same.
    [Fact]
    public void LongJsonIsWrittenAsShortJsonIs()
    {
        Expect("""
            $people = []
            for i in 0..3000 {
              $people += [{ id: $i, name: "person { $i }", tags: ['a', 'b'], score: $i * -3, ok: $i % 2 == 0, none: null }]
            }
            $text = $people->convert(to: json)
            echo $text->count()
            echo $text->slice(0, 120)
            $back = $text->convert(from: json)
            echo $back->count()
            echo $back[2999]
            echo $back->convert(to: json) == $text
            $odd = [{ name: 'tab	here' }]
            for i in 0..3000 {
              $odd += [{ id: $i }]
            }
            echo $odd->convert(to: json)->slice(0, 40)
            """,
            "256908\n[{\"id\":0,\"name\":\"person 0\",\"tags\":[\"a\",\"b\"],\"score\":0,\"ok\":true,\"none\":null},{\"id\":1,\"name\":\"person 1\",\"tags\":[\"a\",\"b\"],\n3000\n{\n  \"id\": 2999,\n  \"name\": \"person 2999\",\n  \"tags\": [\"a\", \"b\"],\n  \"score\": -8997,\n  \"ok\": false,\n  \"none\": null\n}\ntrue\n[{\"name\":\"tab\\there\"},{\"id\":0},{\"id\":1},\n");
    }

    // Records read one after another share their names while each has the last one's in the same order; any other
    // order, a missing or extra name, or a name given twice reads as it always did, and each map changes on its own.
    [Fact]
    public void JsonRecordsReadTheSameWhateverTheirNames()
    {
        Expect("""
            $back = '[{"a":1,"b":2},{"a":3,"b":4},{"b":5,"a":6},{"a":7},{"a":8,"b":9,"c":10},{"a":11,"a":12},{"a":13,"b":14},{"x":{"a":1,"b":2},"y":[{"a":1,"b":2},{"a":3,"b":4}]}]'->convert(from: json)
            for item in $back {
              echo "{ $item->keys() } = { $item->values() }"
            }
            $first = $back[0]
            $first.a = 100
            $first.z = 1
            $back[1].b = 200
            echo $back[0]
            echo $back[1]
            echo $back[6]
            echo $back[7].y[1]
            """,
            "a, b = 1, 2\na, b = 3, 4\nb, a = 5, 6\na = 7\na, b, c = 8, 9, 10\na = 12\na, b = 13, 14\nx, y = {\"a\":1,\"b\":2}, {\"a\":1,\"b\":2}, {\"a\":3,\"b\":4}\n{\n  \"a\": 1,\n  \"b\": 2\n}\n{\n  \"a\": 3,\n  \"b\": 200\n}\n{\n  \"a\": 13,\n  \"b\": 14\n}\n{\n  \"a\": 3,\n  \"b\": 4\n}\n");
    }

    [Fact]
    public void SplitAndJoinGiveTheirParts()
    {
        Expect("""
            echo 'a,b,,c,'->split(',')->convert(to: json)
            echo ',a'->split(',')->convert(to: json)
            echo 'abc'->split(',')->convert(to: json)
            echo 'a--b--c'->split('--')->convert(to: json)
            echo 'abc'->split('')->convert(to: json)
            echo ''->split(',')->convert(to: json)
            $total = 0
            for line in ['1,x', '22,y', '333,z'] {
              $total += $line->split(',')[0]->to_int()
            }
            echo $total
            echo [1, 'b', 2.5, true, null]->join('|')
            echo []->join('|')->count()
            echo ['a', 'b']->join()
            """,
            "[\"a\",\"b\",\"\",\"c\",\"\"]\n[\"\",\"a\"]\n[\"abc\"]\n[\"a\",\"b\",\"c\"]\n[\"abc\"]\n[\"\"]\n356\n1|b|2.5|true|\n0\na, b\n");
    }

    // A loop of appends adds the rest of its items in one go once the first has made the list the variable's own (see
    // FastBlocks.AppendStep.Turns), and hands the loop back at the turn whose item a typed list doesn't take, or whose
    // value changed what the variable holds.
    [Fact]
    public void AppendsInALoopStopWhereTheUsualWayWould()
    {
        Same("""
            $a: int[] = []
            for i in 0..40 {
              $a += [$i / 2]
            }
            echo $a->count() $a[3]
            """);
        Same("""
            $b: int[] = []
            for i in 0..40 {
              $b += [$i % 7 == 6 ? 0.5 : $i]
            }
            echo $b
            """);
        Same("""
            $words: string[] = []
            for i in 0..30 {
              $words += [$i == 25 ? $i : "w{ $i }"]
            }
            echo $words->count() $words[24] $words[25]
            """);
        Same("""
            $c = []
            $d = $c
            for i in 0..50 {
              $c += [$i * 2]
            }
            echo $c->count() $d->count() $c->sum()
            """);
        Same("""
            $e = [1]
            for i in 0..20 {
              $e += [$i]
              if $i == 10 {
                $e = []
              }
            }
            echo $e
            """);
    }

    // ->split() of a long text makes its list once at its size, and a text that ends in a space is still read as text,
    // not a number, when a method of it is found.
    [Fact]
    public void LongTextsSplitAndAskedForMethodsGiveTheirParts()
    {
        Same("""
            $text = ''
            for i in 0..2000 {
              $text += "w{ $i % 10 } "
            }
            $parts = $text->split(' ')
            echo $parts->count() $parts[0] $parts[1999] $parts[2000]->count()
            echo $text->split('w1 ')->count() $text->split('3')->count()
            echo ' 12 '->to_int() '7 '->upper() $text->trim()->count()
            """);
    }

    // $lines += ["{ $i },line { $i }"] in a loop adds the filled-in text in place (see FastBlocks.AppendStep), and
    // ->join() of texts writes them straight into one text; a typed list that doesn't take text goes the usual way.
    [Fact]
    public void TextItemsAddedInALoopAndJoinedAreWhatTheUsualWayMakes()
    {
        Same("""
            $lines: string[] = []
            for i in 0..50 {
              $lines += ["{ $i },line { $i * 0.5 }"]
            }
            echo $lines->count()
            echo $lines->slice(0, 3)->join('|')
            echo $lines->join('')->count()
            $plain = []
            for i in 0..3 {
              $plain += ['same']
            }
            echo $plain->join(', ')
            $mixed = ['a', 1, true]
            for i in 0..2 {
              $mixed += ["{ $i }"]
            }
            echo $mixed->join('-')
            $nums: int[] = []
            for i in 0..3 {
              $nums += ["{ $i }"]
            }
            echo $nums
            """);
    }

    // for word in $words walks a list typed (see FastBlocks.TypedForEachStep), with ->count() of each item read as the
    // core method gives it: texts, numbers, lists, maps and nulls among the items, a body that changes the list it
    // walks, break and continue, and things that aren't lists, which go the usual way.
    [Fact]
    public void ListsWalkedInALoopGiveWhatTheUsualWayGives()
    {
        Same("""
            $words = 'one two three four'->split(' ')
            $letters = 0
            for word in $words {
              $letters += $word->count()
            }
            echo $letters
            $mixed = ['ab', [1, 2, 3], { a: 1 }, 'xyz']
            $n = 0
            for item in $mixed {
              if $n > 100 => break
              $n += $item->count()
            }
            echo $n
            $sum = 0
            for x in [1, 2.5, 3, 4] {
              if $x == 3 => continue
              $sum += $x * 2
            }
            echo $sum
            $grow = [1, 2, 3]
            for x in $grow {
              $grow += [$x * 10]
            }
            echo $grow
            $t = ''
            for w in $words {
              $t += "{ $w }-"
            }
            echo $t
            $m = { a: 1, b: 2 }
            $keys = 0
            for k in $m {
              $keys += 1
            }
            echo $keys
            $none = 0
            for c in 'abc' {
              $none += 1
            }
            echo $none
            $bad = 0
            for x in [1, 'a'] {
              $bad += $x->count()
            }
            echo $bad
            """);
    }
}
