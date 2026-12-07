using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// <c>->merge(other, fn(mine, theirs, key?))</c> in every spacing: no error, the function's parameters suggested in
    /// its body, the signature naming the function, and a function that isn't one reported.
    /// </summary>
    public static class MapMergeScenarios
    {
        private const string File = "lib/scratch.kscript";

        private const string Values = "$monday = { apples: 3, pears: 1 }\n$tuesday = { apples: 2, plums: 4 }\n";

        private static readonly (string Name, string Comma, string Inside)[] Spacings =
        {
            ("tight", ",", string.Empty),
            ("spaced", ", ", string.Empty),
            ("inner", ", ", " "),
            ("wide", ",   ", "   "),
            ("tab", ",\t", "\t"),
        };

        private static EditorScenario Script(string id, string body, EditorCheck check) =>
            new EditorScenario(id, File, null, Values + (body.Contains('‸') ? body : body + "‸\n"), check);

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string spacing, string comma, string inside) in Spacings)
            {
                string id = "map-merge-" + spacing;
                string head = $"$week = $monday->merge({inside}$tuesday{comma}fn(mine, theirs)";
                yield return Script($"{id}-clean", $"{head} => $mine + $theirs{inside})\necho $week\n", ReportsNoErrors());
                yield return Script($"{id}-with-key", $"$week = $monday->merge({inside}$tuesday{comma}fn(mine, theirs, fruit) => \"{{$fruit}}\"{inside})\necho $week\n", ReportsNoErrors());
                yield return Script($"{id}-parameters-suggested", $"{head} => $‸", ShowsAfterTyping("$", "mine", "theirs"));
                yield return Script($"{id}-signature", $"$week = $monday->merge({inside}$tuesday{comma}‸{inside})", SignatureShows("fn(mine, theirs, key?)"));
                yield return Script($"{id}-not-a-function", $"$week = $monday->merge({inside}$tuesday{comma}12‸{inside})\necho $week\n", ReportsError());
            }
            yield return Script("map-merge-without-function", "echo $monday->merge($tuesday)\n", ReportsNothing());
        }
    }
}
