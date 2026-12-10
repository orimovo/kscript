using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// KScript.Search in the editor, in the search-app fixture project (Fixtures/search-app): a searchable model's
    /// options name its fields, <c>Book->search('dune')</c> is a search of Books whose steps are suggested and whose
    /// <c>->get()</c> gives Books, its <c>->where()</c> and <c>->order_by()</c> name Book's fields, and
    /// <c>@search('shelf')</c> is an index. Each is checked at the caret, in every spacing.
    /// </summary>
    public static class SearchScenarios
    {
        private const string Find = "../search-app/scripts/find.kscript";

        private const string Model = "../search-app/models/book.kscript";

        private const string Chain = "Book->search('dune')->where(genre: 'sf')->order_by(year: desc)->get()";

        private static readonly (string Name, string Comma, string Colon, string Inside)[] Spacings =
        {
            ("tight", ",", ":", string.Empty),
            ("spaced", ", ", ": ", string.Empty),
            ("inner", ", ", ": ", " "),
            ("wide", ",   ", ":   ", "   "),
            ("tab", ",\t", ":\t", "\t"),
        };

        private static EditorScenario Edit(string id, string find, string replace, EditorCheck check, string file = Find) =>
            new EditorScenario(id, file, find, replace.Contains('‸') ? replace : replace + "‸", check);

        public static IEnumerable<EditorScenario> All()
        {
            yield return new EditorScenario("search-find-clean", Find, null, null, ReportsNothing());
            yield return new EditorScenario("search-model-clean", Model, null, null, ReportsNothing());

            // A model's ->search() is a search of its records, with its own steps.
            yield return Edit("search-model-method", Chain, "Book->‸", ShowsAfterTyping("->", "search"));
            yield return Edit("search-model-method-typed", Chain, "Book->sea‸", ShowsAfterTyping(null, "search"));
            yield return Edit("search-steps", Chain, "Book->search('dune')->‸", ShowsAfterTyping("->", "where", "where_not", "order_by", "limit", "offset", "get", "first", "count", "paginate"));
            yield return Edit("search-steps-after-where", Chain, "Book->search('dune')->where(genre: 'sf')->‸", ShowsAfterTyping("->", "order_by", "get"));
            yield return Edit("search-hover", "$found = " + Chain, "$fou‸nd = " + Chain, Hovers("Book[]"));
            yield return Edit("search-hit-fields", "echo $found->first()?.title", "echo $found->first()?.‸", ShowsAfterTyping(".", "title", "author", "genre", "year"));
            yield return Edit("search-first-fields", "echo $found->first()?.title", "echo Book->search('dune')->first()?.‸", ShowsAfterTyping(".", "title", "author"));

            // An index from @search(), and its searches.
            yield return Edit("search-index-methods", "$shelf->add(", "$shelf->‸(", ShowsAfterTyping("->", "add", "remove", "clear", "import", "search", "count"));
            yield return Edit("search-index-fields", "$shelf->add(", "echo $shelf.‸\n$shelf->add(", ShowsAfterTyping(".", "name", "driver"));
            yield return Edit("search-index-search-steps", "echo $shelf->search('emma')->count()", "echo $shelf->search('emma')->‸", ShowsAfterTyping("->", "where", "get", "count"));

            foreach ((string spacing, string comma, string colon, string inside) in Spacings)
            {
                string id = "search-" + spacing;
                string where = $"->where({inside}genre{colon}'sf'{comma}year{colon}1965{inside})";
                string order = $"->order_by({inside}year{colon}desc{inside})";
                yield return Edit($"{id}-chain-clean", Chain, $"Book->search({inside}'dune'{inside}){where}{order}->get()", Expect.All(ReportsNothing()));

                // ->where() and ->order_by() name Book's fields, as a query's do.
                yield return Edit($"{id}-where-fields", Chain, $"Book->search('dune')->where({inside}‸", ShowsAfterTyping("(", "genre:", "year:"));
                yield return Edit($"{id}-where-second-field", Chain, $"Book->search('dune')->where({inside}genre{colon}'sf'{comma}‸",
                    CompletesAfterTyping(comma.TrimEnd(' ', '\t').Length == comma.Length ? "," : " ", "year:"));
                yield return Edit($"{id}-order-fields", Chain, $"Book->search('dune')->order_by({inside}‸", ShowsAfterTyping("(", "year"));
                yield return Edit($"{id}-where-unknown-field", Chain, $"Book->search('dune')->where({inside}gen‸re_x{colon}'sf'{inside})->get()",
                    Reports(DiagnosticCodes.UnknownColumn, message: "Did you mean genre?"));
                yield return Edit($"{id}-where-wrong-type", Chain, $"Book->search('dune')->where({inside}year{colon}'old'{inside})->get()‸",
                    Reports(DiagnosticCodes.InvalidTypedValue, message: "Book.year is int"));

                // The model's search options name its own fields.
                string options = $"searchable{colon}[{inside}title{comma}author{inside}]";
                yield return Edit($"{id}-option-clean", "searchable: [title, author]", options, ReportsNothing(), Model);
                yield return Edit($"{id}-option-fields", "searchable: [title, author]", $"searchable{colon}[{inside}title{comma}‸", ShowsAfterTyping(null, "author", "genre", "year"), Model);
                yield return Edit($"{id}-option-unknown-field", "searchable: [title, author]", $"searchable{colon}[{inside}title{comma}auth‸or_x{inside}]", ReportsError(), Model);
            }
        }
    }
}
