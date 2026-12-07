using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// Piped callbacks, <c>$words->map(|&gt; trim() |&gt; upper())</c>: a callback that pipes each item through its steps,
    /// the pipe form of <c>->trim()->upper()</c>. In every spacing around the <c>|&gt;</c>, the editor must report nothing,
    /// suggest what can be piped, type the result, and turn the near misses (<c>$item |&gt; trim()</c>, <c>.trim</c>) into
    /// one error or warning with a fix, at the caret, as VS Code shows it.
    /// </summary>
    public static class PipedCallbackScenarios
    {
        private const string File = "lib/scratch.kscript";
        private const string Words = "$words = ['  ada ', ' bob']\n";

        /// <summary>The ways a pipe step is written: a name, then the text from |&gt; to the step's name.</summary>
        public static readonly (string Name, string Pipe)[] Pipes =
        {
            ("tight", "|>"),
            ("spaced", "|> "),
            ("wide", "|>    "),
            ("tab", "|>\t"),
        };

        private static EditorScenario Script(string id, string body, EditorCheck check) => new EditorScenario(id, File, null, Words + body + "\n", check);

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string spacing, string pipe) in Pipes)
            {
                string id = "piped-callback-" + spacing;
                yield return Script($"{id}-clean", $"echo $words->map({pipe}trim()‸)", ReportsNothing());
                yield return Script($"{id}-two-steps", $"echo $words->map({pipe}trim() {pipe}upper()‸)", ReportsNothing());
                yield return Script($"{id}-filter", $"echo $words->filter({pipe}trim() {pipe}starts_with('a')‸)", ReportsNothing());
                yield return Script($"{id}-sort-by", $"echo $words->sort(by: {pipe}trim()‸)", ReportsNothing());
                yield return Script($"{id}-after-short-function", $"echo $words->map(.trim() {pipe}upper()‸)", ReportsNothing());
                yield return Script($"{id}-dot-step", $"echo $words->map({pipe}.trim()‸)", ReportsNothing());
                yield return Script($"{id}-value-dot-step", $"echo $words->first() {pipe}.trim()‸", ReportsNothing());
                yield return Script($"{id}-suggests-steps", $"echo $words->map({pipe}‸)", Completes("trim", "upper"));
                yield return Script($"{id}-suggests-while-typing", $"echo $words->map({pipe}tr‸)", Completes("trim"));
                yield return Script($"{id}-result-typed", $"cle‸an = $words->map({pipe}trim())", Hints(": string[]"));
                yield return Script($"{id}-named-item",
                    $"echo $words->map($it‸em {pipe}trim())",
                    Expect.All(Reports("KS4001", DiagnosticSeverity.Error, "$item is not defined: a name with $ is read, not declared. To pipe each item, start the callback with |>"),
                        ReportsCount(1), FixWrites($"Change to {pipe}trim()", $"echo $words->map({pipe}trim())")));
            }

            yield return Script("piped-callback-hover-step", "echo $words->map(|> tr‸im())", Hovers("trim"));
            yield return Script("piped-callback-named-item-defined-reads-it", "$item = 'x'\necho $words->map($it‸em |> trim())", Reports("KS5005", DiagnosticSeverity.Error));
            yield return Script("piped-callback-dot-name-without-brackets", "echo $words->map(.tr‸im)",
                Expect.All(Reports("KS5010", DiagnosticSeverity.Warning, "Text has no fields, so .trim stops the script. To call the method, write .trim()."),
                    FixWrites("Change to .trim()", "echo $words->map(.trim())")));
            yield return Script("piped-callback-colours-dont-overlap", "echo $words->map(|> trim() |> upper()‸)", TokensDoNotOverlap());
            yield return Script("piped-callback-signature-inside", "echo $words->map(|> pad(‸))", SignatureShows("pad("));
        }
    }
}
