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

    [Fact]
    public void IdentifierCaseKeepsAcronymsAndTrailingDigitsTogether()
    {
        Expect("""
            echo 'HTMLParser42OrderID'->case(snake)
            echo 'order_total'->case(camel)
            echo '!!!'->case(kebab)->count()
            """, "html_parser42_order_id\norderTotal\n0\n");
    }

    [Fact]
    public void WordsKeepInternalPunctuationAndCombiningMarks()
    {
        Expect("""
            echo ''->words()->count()
            echo '... 👋 !'->words()->count()
            echo "well-known, don't, c’est! 東京 á 42"->words()->join('|')
            """, "0\n0\nwell-known|don't|c’est|東京|á|42\n");
    }

    [Fact]
    public void AppendingCollectionsPreservesTheirItemsAndAliases()
    {
        Expect("""
            fn field(n) {
              echo "build { $n }"
              return $n
            }
            $tags = ['original']
            $rows = []
            $lists = []
            for n in 0..3 {
              $rows += [{ id: @field($n), tags: $tags, pair: [$n, $n + 1] }]
              $lists += [[$n, $n + 1]]
            }
            $old = $rows
            $rows[0].tags[0] = 'changed'
            $rows[0].pair[1] = 9
            $lists[0][1] = 7
            echo "{ $old[0].tags[0] } { $rows[1].tags[0] } { $tags[0] } { $rows[0].tags[0] }"
            echo "{ $old[0].pair[1] } { $rows[0].pair[1] } { $lists[0][1] } { $lists[1][1] }"
            """, "build 0\nbuild 1\nbuild 2\noriginal original original changed\n1 9 7 2\n");
    }

    [Fact]
    public void RowsBuiltFromLoopValuesKeepTheirFieldTypesAndSeparateLists()
    {
        Expect("""
            $rows = []
            for i in 0..80 {
              $rows += [{ id: $i, name: "row { $i }", tags: ['base'], score: 3 * $i }]
            }
            $saved = $rows
            $rows[0].tags[0] = 'new'
            echo "{ $rows[0].tags[0] } { $saved[0].tags[0] } { $rows[1].tags[0] }"
            echo "{ $rows[70].id } { $rows[70].name } { $rows[70].score }"
            $mixed = []
            for item in [1, 'two', false] {
              $mixed += [{ value: $item, tags: [1, null] }]
            }
            echo $mixed->convert(to: json)
            """, "new base base\n70 row 70 210\n[{\"value\":1,\"tags\":[1,null]},{\"value\":\"two\",\"tags\":[1,null]},{\"value\":false,\"tags\":[1,null]}]\n");
    }

    [Fact]
    public void TypedRowAppendEvaluatesItsFieldsBeforeLookingUpTheList()
    {
        Expect("""
            type Row { id: int }
            $rows: Row[] = []
            fn replace(n) {
              echo "build { $n }"
              $rows = [Row(id: 100)]
              return $n
            }
            for n in 0..3 {
              $rows += [{ id: @replace($n) }]
            }
            echo "{ $rows->count() } { $rows[0].id } { $rows[1].id }"
            """, "build 0\nbuild 1\nbuild 2\n2 100 2\n");
    }

    [Fact]
    public void JoinedRangeTextListsKeepEscapedValuesAndVariableSeparators()
    {
        var (output, error) = Same("""
            $items: string[] = []
            for n in 33..-43 {
              $items += ["α{ $n }/{ $n }!"]
            }
            $sep = '|'
            echo $items->count()
            echo $items->join($sep)->slice(0, 17)
            $sep = ' '
            echo $items->join($sep)->slice(0, 17)
            $old = $items
            $items[0] = 'changed'
            $items += ['extra']
            echo "{ $old[0] } { $old[-1] } { $old->count() } { $items[0] } { $items[-1] }"
            $edge = []
            for n in -2147483648..-2147483570 {
              $edge += ["{ $n }"]
            }
            fn separator() { $edge = ['new']; return '/' }
            echo $edge->join(@separator())->slice(0, 23)
            echo $edge
            """);
        Assert.Null(error);
        Assert.Contains("α33/33!", output);
        Assert.Contains("-2147483648/-2147483647", output);
        Assert.Contains("changed extra", output);
    }

    [Fact]
    public void EscapingAnInterpolatedListStillChecksTheTypeOfEachAppend()
    {
        var (output, error) = Same("""
            $labels: string[] = []
            for i in 0..130 { $labels += ["r{ $i }"] }
            $snapshot = $labels
            $labels += ['last']
            echo "{ $snapshot->count() } { $snapshot[-1] } { $labels->count() } { $labels[-1] }"
            $after = $snapshot
            $after[0] = 'first'
            echo "{ $snapshot[0] } { $after[0] }"
            """);
        Assert.Null(error);
        Assert.Equal("130 r129 131 last\nr0 first\n", output);
    }

    [Fact]
    public void RepeatedRangeValuesInAListKeepTheirSignsAndText()
    {
        Expect("""
            $lines: string[] = ['kept']
            for n in 3..-4 {
              $lines += ["{ $n } / { $n }!"]
            }
            echo $lines->join('|')
            """, "kept|3 / 3!|2 / 2!|1 / 1!|0 / 0!|-1 / -1!|-2 / -2!|-3 / -3!\n");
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

    [Fact]
    public void InterpolatedMapKeysWorkAcrossTheBufferAndHashIndexSizes()
    {
        Expect("""
            $map = {}
            for i in 0..100 {
              $map["κ{ $i }"] = $i
              $map["a long prefix that fills the interpolation buffer before the number { $i }"] = $i
            }
            $total = 0
            for i in 0..101 {
              $total += ($map["κ{ $i }"] ?? -1)
              $total += ($map["a long prefix that fills the interpolation buffer before the number { $i }"] ?? -1)
            }
            echo $total
            """, "9898\n");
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

    [Fact]
    public void ReadingOneSplitFieldKeepsEmptyAndMissingFieldsDistinct()
    {
        Expect("""
            for text in ['::one::::', '123', ''] {
              echo [$text->split('::')[0], $text->split('::')[1], $text->split('::')[2], $text->split('::')[3]]->convert(to: json)
              echo [$text->split('')[0], $text->split('')[1]]->convert(to: json)
            }
            """,
            "[\"\",\"one\",\"\",\"\"]\n[\"::one::::\",null]\n[\"123\",null,null,null]\n[\"123\",null]\n[\"\",null,null,null]\n[\"\",null]\n");
        Assert.NotNull(Same("echo null->split(',')[0]").Error);
    }

    [Theory]
    [InlineData("abc", "ABC", "abc")]
    [InlineData("abc", "abc", "ABC")]
    [InlineData("éΣςſİ", "ΣΣ", "é")]
    [InlineData("Kx🙂", "K", "k")]
    [InlineData("xyz", "", "missing")]
    public void ChainedCaseSearchMatchesInvariantCasing(string suffix, string upperNeedle, string lowerNeedle)
    {
        string source = new string('q', 300) + suffix;
        bool upper = source.ToUpperInvariant().Contains(upperNeedle, StringComparison.Ordinal);
        bool lower = source.ToLowerInvariant().Contains(lowerNeedle, StringComparison.Ordinal);
        Expect($$"""
            $source = '{{source}}'
            echo $source->upper()->contains('{{upperNeedle}}')
            echo $source->lower()->contains('{{lowerNeedle}}')
            """, $"{(upper ? "true" : "false")}\n{(lower ? "true" : "false")}\n");
    }

    [Fact]
    public void TrimmedSplitsKeepEmptyFieldsAndOwnTheirList()
    {
        string repeated = string.Concat(Enumerable.Repeat("é||🙂||||", 100));
        Expect($$"""
            $source = '  {{repeated}} '
            $empty = ' '->repeat(300)
            $words = $source->trim()->split('||')
            $saved = $words
            $words[0] = 'changed'
            echo "{ $words->count() }:{ $saved[0] }:{ $words[0] }:{ $words[1] }:{ $words[2] }"
            echo $source->trim()->split('')->count()
            echo $empty->trim()->split('|')->count()
            """, "301:é:changed:🙂:\n1\n1\n");
    }

    [Fact]
    public void StringChainsHonorMethodOverridesOnEitherReceiver()
    {
        Expect("""
            extend string {
              override fn trim() => 'a|b'
              override fn contains(needle) => false
            }
            $source = 'xyz'->repeat(150)
            echo $source->trim()->split('|')->join(',')
            echo $source->upper()->contains('XYZ')
            """, "a,b\nfalse\n");
    }

    [Fact]
    public void IndexedSplitHonorsCustomMethodsAndRecordOwnership()
    {
        Expect("""
            type Counter {
              n: int
              fn split(separator) {
                .n += 1
                return [.n]
              }
            }
            fn read() {
              $counter = Counter(n: 4)
              $alias = $counter
              for i in 0..2 {
                $next = $counter->split(',')[0]
              }
              return [$counter.n, $alias.n]
            }
            echo @read()
            """, "6, 4\n");
        Expect("""
            extend string {
              override fn split(separator) => ['custom']
            }
            echo 'a,b'->split(',')[0]
            """, "custom\n");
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
    public void RepeatedAndNearlyRepeatedSplitsPreserveEveryPart()
    {
        var random = new Random(17);
        string[] words = ["", "ä", "😊", "two words", "é", "e\u0301", "z"];
        var pieces = Enumerable.Range(0, 70).Select(i => words[random.Next(words.Length)]).ToArray();
        var input = new List<string>();
        for (int turn = 0; turn < 60; turn++)
        {
            input.AddRange(pieces);
            if (turn % 7 == 0) input.Add(turn.ToString(CultureInfo.InvariantCulture));
        }
        input.Add("");
        string text = string.Join('|', input);
        Assert.Equal(input.ToArray(), CorePackage.SplitItems(text, "|").Cast<string>().ToArray());
        string unique = string.Join('|', Enumerable.Range(0, 900));
        Assert.Equal(unique.Split('|'), CorePackage.SplitItems(unique, "|").Cast<string>().ToArray());
    }

    [Fact]
    public void WholeRangesAppendRepeatedTextWithoutChangingOtherValues()
    {
        var result = Same("""
            $text = 'prefix'
            $saved = $text
            for i in 0..1900 {
              $text += "{ $i % 6 }🙂{ $i % 6 }|"
            }
            for n in -1200..2 {
              $text += "{ $n % 7 }"
            }
            $words = $text->split('|')
            $sum = 9007199254740950
            for word in $words {
              $sum += $word->count()
            }
            echo $saved
            echo $sum
            echo $text
            """);
        Assert.Null(result.Error);
        Assert.StartsWith("prefix\n", result.Output);
    }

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
