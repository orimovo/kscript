using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A list's item type carried down a chain, from type to type, in the chain-items fixture project (Fixtures/chain-items,
    /// an Advent of Code solver): <c>($data as Line[])->group_by(...)</c> is a map of Line[], its <c>->values()</c>
    /// a list of them, <c>->flat_map(fn(placed) => $placed->skip(1)->map(fn(line) => $line->sum(@find)))</c> a list of
    /// Sum (what Line's own ->sum() gives), and <c>->find()</c> and <c>->map()</c>'s callbacks get a Sum. A bare
    /// <c>list</c> written on the variable keeps those items. Each step is checked at the caret, in every spacing: no
    /// error, Sum's own methods and parameters suggested, its own mistakes reported with its own parameters, and a value
    /// of no known type never held to a built-in's parameters (a url's ->without()) or renames.
    /// </summary>
    public static class ChainItemScenarios
    {
        private const string Solver = "../chain-items/scripts/day7-solver.kscript";

        private const string TiesLine = "$ties = $ties->map(fn(other) => $other->without($share, tie: $tie))";

        private static readonly (string Name, string Comma, string Colon, string Inside)[] Spacings =
        {
            ("tight", ",", ":", string.Empty),
            ("spaced", ", ", ": ", string.Empty),
            ("inner", ", ", ": ", " "),
            ("wide", ",   ", ":   ", "   "),
            ("tab", ",\t", ":\t", "\t"),
        };

        private const string Tallies = "../chain-items/scripts/tallies.kscript";

        private static EditorScenario Edit(string id, string find, string replace, EditorCheck check, string file = Solver) =>
            new EditorScenario(id, file, find, replace.Contains('‸') ? replace : replace + "‸", check);

        /// <summary>The ->without() call on a tie, spaced: <c>$other->without($share, tie: $tie)</c>.</summary>
        private static string Without(string comma, string colon, string inside, string receiver = "$other", string tie = "tie") =>
            $"{receiver}->without({inside}$share{comma}{tie}{colon}$tie{inside})";

        public static IEnumerable<EditorScenario> All()
        {
            // The solver as written, with $ties typed as a bare list, as Sum[], or not at all.
            yield return new EditorScenario("chain-items-solver-clean", Solver, null, null, Expect.All(ReportsNoErrors(), DoesNotReport(DiagnosticCodes.UnknownParameter)));
            foreach ((string name, string written) in new[] { ("bare-list", "$ties: list ="), ("typed", "$ties: Sum[] ="), ("untyped", "$ties =") })
            {
                yield return Edit($"chain-items-ties-{name}-clean", "$ties: list =", written, Expect.All(ReportsNoErrors(), DoesNotReport(DiagnosticCodes.UnknownParameter)));
                yield return Edit($"chain-items-ties-{name}-hover", "$ties: list =", written.Replace("$ties", "$ti‸es"), Hovers("Sum[]"));
                yield return Edit($"chain-items-ties-{name}-reassigned-hover", TiesLine, "$ti‸es" + TiesLine.Substring(5), Hovers("Sum[]"));
            }

            // The chain on one line, as first written.
            const string Chain = "$ties: list = $lines->values()->flat_map(fn(placed) =>\n    $placed\n      ->skip(1)\n      ->map(\n        fn(line) => $line->sum(@find)->plus(@find($line->source()), times: -1)\n      )\n  )";
            const string OneLine = "$ti‸es: list = $lines->values()->flat_map(fn(placed) => $placed->skip(1)->map(fn(line) => $line->sum(@find)->plus(@find($line->source()), times: -1)))";
            yield return Edit("chain-items-one-line-hover", Chain, OneLine, Hovers("Sum[]"));
            yield return Edit("chain-items-one-line-clean", Chain, OneLine, Expect.All(ReportsNoErrors(), DoesNotReport(DiagnosticCodes.UnknownParameter)));

            // Each step of the chain has its own item type.
            yield return Edit("chain-items-lines-values", "$lines->values()->flat_map", "$lines->values()->‸", ShowsAfterTyping("->", "flat_map", "map", "skip"));
            yield return Edit("chain-items-placed-hover", "$placed\n      ->skip(1)", "$pla‸ced\n      ->skip(1)", Hovers("Line[]"));
            yield return Edit("chain-items-placed-methods", "->skip(1)\n      ->map(", "->skip(1)\n      ->‸(", ShowsAfterTyping("->", "map", "first"));
            yield return Edit("chain-items-line-hover", "=> $line->sum(@find)->plus", "=> $li‸ne->sum(@find)->plus", Hovers("Line"));
            yield return Edit("chain-items-line-methods", "=> $line->sum(@find)->plus", "=> $line->‸", ShowsAfterTyping("->", "sum", "source"));
            yield return Edit("chain-items-sum-methods", "$line->sum(@find)->plus(", "$line->sum(@find)->‸(", ShowsAfterTyping("->", "plus", "without", "moved", "halfway"));
            yield return Edit("chain-items-tie-hover", "if $tie == null", "if $ti‸e == null", Hovers("Sum"));
            yield return Edit("chain-items-tie-fields", "$tie == null", "$tie.‸ == null", ShowsAfterTyping(".", "shares", "x", "y"));
            yield return Edit("chain-items-found-tie-fields", "fn(tie) => $tie.shares->has($share)", "fn(tie) => $tie.‸", ShowsAfterTyping(".", "shares", "x", "y"));
            yield return Edit("chain-items-other-hover", "$other->without", "$oth‸er->without", Hovers("Sum"));
            yield return Edit("chain-items-other-methods", "$other->without($share, tie: $tie)", "$other->‸", ShowsAfterTyping("->", "without", "plus", "moved", "halfway"));

            // ->reduce(fn, Tally()) is a Tally, so its methods count as used; ->to_map(fn) keeps Cell as its values.
            yield return new EditorScenario("chain-items-tallies-clean", Tallies, null, null, ReportsNothing());
            yield return Edit("chain-items-tally-hover", "echo $tally->average()", "echo $tal‸ly->average()", Hovers("Tally"), Tallies);
            yield return Edit("chain-items-tally-methods", "echo $tally->average()", "echo $tally->‸", ShowsAfterTyping("->", "average"), Tallies);
            yield return Edit("chain-items-loop-cell-fields", "row { $cell.row }", "row { $cell.‸ }", ShowsAfterTyping(".", "row", "column"), Tallies);
            yield return Edit("chain-items-loop-cell-hover", "row { $cell.row }", "row { $ce‸ll.row }", Hovers("Cell"), Tallies);
            yield return Edit("chain-items-map-values-methods", "->first()->address()", "->first()->‸", ShowsAfterTyping("->", "address"), Tallies);

            foreach ((string spacing, string comma, string colon, string inside) in Spacings)
            {
                string id = "chain-items-" + spacing;
                // Sum's own ->without(name, tie), as written and as a bare list keeps it.
                yield return Edit($"{id}-without-clean", Without(", ", ": ", string.Empty), Without(comma, colon, inside),
                    Expect.All(ReportsNoErrors(), DoesNotReport(DiagnosticCodes.UnknownParameter)));
                yield return Edit($"{id}-without-signature", Without(", ", ": ", string.Empty), $"$other->without({inside}$share{comma}‸{inside})", SignatureShows("tie: Sum"));
                yield return Edit($"{id}-without-highlights-tie", Without(", ", ": ", string.Empty), $"$other->without({inside}$share{comma}ti‸{inside})", SignatureHighlights("tie"));
                yield return Edit($"{id}-without-names-suggested", Without(", ", ": ", string.Empty), $"$other->without({inside}$share{comma}‸{inside})",
                    Expect.All(CompletesAfterTyping(comma.TrimEnd(' ', '\t').Length == comma.Length ? "," : " ", "tie:"), CompletesNone("query:", "fragment:", "cookie:", "headers:")));
                // A misspelt name is reported against Sum's parameters, not a url's.
                yield return Edit($"{id}-without-misspelt", Without(", ", ": ", string.Empty), Without(comma, colon, inside, tie: "t‸ye"),
                    Expect.All(Reports(DiagnosticCodes.UnknownParameter, DiagnosticSeverity.Error, "Did you mean 'tie'?"), Reports(DiagnosticCodes.UnknownParameter, message: "Its parameters are: name, tie.")));
                // ->plus() is Sum's own method here, not a retired one.
                yield return Edit($"{id}-plus-not-retired", "->plus(@find($line->source()), times: -1)", $"->pl‸us({inside}@find($line->source()){comma}times{colon}-1{inside})",
                    Expect.All(DoesNotReport(DiagnosticCodes.UnknownMethod), ReportsNoErrors()));

                // A value of no known type: which ->without() runs isn't known, so no built-in's parameters are held to it.
                string unknown = $"\nfn strip(items) => $items->map(fn(item) => $item->without({inside}$share{comma}tie{colon}1{inside})‸)\n";
                yield return Edit($"{id}-unknown-receiver", "  return Point(", unknown.Replace("$share", "'a'") + "  return Point(",
                    Expect.All(DoesNotReport(DiagnosticCodes.UnknownParameter), ReportsNoErrors()));
                yield return Edit($"{id}-unknown-receiver-plus", "  return Point(", $"\nfn grow(items) => $items->map(fn(item) => $item->pl‸us({inside}1{comma}times{colon}2{inside}))\n  return Point(",
                    Expect.All(DoesNotReport(DiagnosticCodes.UnknownMethod), ReportsNoErrors()));
            }
        }
    }
}
