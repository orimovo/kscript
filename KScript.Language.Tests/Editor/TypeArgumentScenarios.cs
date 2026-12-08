using KScript.Metadata;
using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// The brackets after a type, as VS Code shows them: <c>$routes: graph(dir‸) = []</c>, <c>name: string(‸)</c>,
    /// <c>password(upper, not ‸)</c>. Every built-in type that takes arguments (<see cref="TypeArguments"/>), set, graph,
    /// a list's brackets and a type of the script's own are swept in each place a type is written (a variable, a
    /// parameter, a field, a with list) and each spacing: the arguments not written yet are offered and nothing else,
    /// each hovers with what it does, and signature help shows the type's arguments with the one being written active.
    /// A new type that takes arguments is swept without being listed here.
    /// </summary>
    public static class TypeArgumentScenarios
    {
        private const string File = "../factory/type-arguments.kscript";

        private static EditorScenario Script(string id, string text, EditorCheck check) => new EditorScenario(id, File, null, text, check);

        /// <summary>Every type written with arguments: each built-in that takes some, set, graph and a list's.</summary>
        public static IEnumerable<string> Types() =>
            KType.Declarable.Where(t => TypeArguments.For(t) != null).Concat(new[] { KType.Set, KType.Graph, "string[]" }).Distinct();

        /// <summary>The places a type is written, with {T} where the type and its brackets go.</summary>
        private static readonly (string Name, string Text)[] Places =
        {
            ("variable", "$value: {T} = null\necho $value\n"),
            ("parameter", "fn check(value: {T}) => $value\necho @check(null)\n"),
            ("field", "type Holder {\n  value: {T}\n}\n"),
        };

        /// <summary>How the brackets are spaced around the caret.</summary>
        private static readonly (string Name, string Open, string Close)[] Spacings =
        {
            ("tight", "(", ")"),
            ("spaced", "( ", " )"),
            ("wide", "(   ", "  )"),
            ("tab", "(\t", ")"),
        };

        private static string In(string place, string type) => place.Replace("{T}", type, StringComparison.Ordinal);

        public static IEnumerable<EditorScenario> All()
        {
            foreach (string type in Types())
            {
                List<TypeArgument> arguments = TypeArguments.For(type).ToList();
                string[] names = arguments.Select(a => a.Name).ToArray();
                string id = type.Replace("[]", "-list", StringComparison.Ordinal);
                TypeArgument first = arguments[0];
                string firstWritten = first.Flag ? first.Name : first.Name + ": " + (first.TakesType ? "string" : first.Values?[0] ?? "1");
                foreach ((string place, string text) in Places)
                {
                    foreach ((string spacing, string open, string close) in Spacings)
                    {
                        // Nothing written: every argument, and nothing else.
                        yield return Script($"type-args-{id}-{place}-{spacing}-empty", In(text, type + open + "‸" + close),
                            Expect.All(ShowsOnly(null, names), CompletesNone("$value", "echo", "string")));
                        // After one argument and a comma: the rest.
                        yield return Script($"type-args-{id}-{place}-{spacing}-next", In(text, type + open + firstWritten + ", ‸" + close),
                            Expect.All(ShowsOnly(" ", names.Skip(1).ToArray()), SignatureShows(type + "(")));
                        yield return Script($"type-args-{id}-{place}-{spacing}-comma", In(text, type + open + firstWritten + ",‸" + close),
                            ShowsOnly(",", names.Skip(1).ToArray()));
                    }
                    // Each argument: typed in part it is offered, Enter writes it, it hovers and it is active in signature help.
                    foreach (TypeArgument argument in arguments)
                    {
                        string part = argument.Name.Substring(0, Math.Min(2, argument.Name.Length));
                        yield return Script($"type-args-{id}-{place}-{argument.Name}-typed", In(text, type + "(" + part + "‸)"),
                            Expect.All(ShowsAfterTyping(null, argument.Name), EnterWrites(null, argument.Name, argument.Flag ? argument.Name : argument.Name + ": "),
                                SignatureHighlights(argument.Name)));
                        string written = argument.Flag ? argument.Name : argument.Name + ": " + (argument.TakesType ? "string" : argument.Values?[0] ?? "1");
                        yield return Script($"type-args-{id}-{place}-{argument.Name}-hover", In(text, type + "(" + argument.Name.Substring(0, 1) + "‸" + written.Substring(1) + ")"),
                            Hovers(argument.Name));
                    }
                }
            }

            // Kyle's graph: dir offers directed, not offers only the flags, of: and edge: offer types.
            yield return Script("type-args-graph-dir", "$routes: graph(dir‸) = []\necho $routes\n",
                Expect.All(ShowsOnly(null, "directed"), EnterWrites(null, "directed", "directed"), SignatureHighlights("directed")));
            yield return Script("type-args-graph-hover-directed", "$routes: graph(dir‸ected) = []\necho $routes\n", Hovers("Edges go one way"));
            yield return Script("type-args-graph-not", "$routes: graph(of: string, not ‸) = []\necho $routes\n", ShowsOnly(" ", "directed"));
            foreach ((string spacing, string colon) in new[] { ("tight", "of:‸"), ("spaced", "of: ‸"), ("wide", "of:   ‸") })
                yield return Script($"type-args-graph-of-{spacing}", "type City {\n  name: string\n}\n$routes: graph(" + colon + ") = []\necho $routes\n",
                    Expect.All(ShowsAfterTyping(colon.EndsWith(' ') ? " " : null, "string", "City"), CompletesNone("$routes", "directed", "edge")));
            yield return Script("type-args-graph-edge-after-directed", "$routes: graph(directed, edge: ‸) = []\necho $routes\n", ShowsAfterTyping(" ", "int"));
            // A space after a whole name leaves Enter free.
            yield return Script("type-args-graph-space-after-flag", "$routes: graph(directed ‸) = []\necho $routes\n", ShowsNothingAfterTyping(" "));
            // The values an option takes when only some fit.
            yield return Script("type-args-ip-version", "$office: ip(version: ‸) = 10.0.0.1\necho $office\n", ShowsOnly(" ", "4", "6", "any"));
            yield return Script("type-args-uuid-v", "$id: uuid(v: ‸)? = null\necho $id\n", ShowsOnly(" ", "4", "7", "8", "any"));
            yield return Script("type-args-password-algorithm", "$pin: password(algorithm:‸) = 'x'\necho $pin->reveal()\n",
                Expect.All(ShowsOnly(null, "argon2id", "bcrypt"), EnterWrites(null, "bcrypt", " bcrypt")));
            yield return Script("type-args-password-not", "$pin: password(upper, not ‸) = 'x'\necho $pin->reveal()\n", ShowsOnly(" ", "lower", "digit", "symbol", "common"));
            // A value that is anything (a number) offers nothing.
            yield return Script("type-args-min-value", "$name: string(min: ‸) = 'Joan'\necho $name\n", ShowsNothingAfterTyping(" "));
            // A type of the script's own made from one other type takes the rules.
            yield return Script("type-args-own-refinement", "type Slug with [string] {\n  pattern: /^[a-z-]+$/\n}\n$slug: Slug(‸) = 'a'\necho $slug\n",
                ShowsOnly(null, "min", "max", "pattern", "one_of", "not"));
            yield return Script("type-args-with-list", "type Short with [string(‸)] {\n  min: 1\n}\n", ShowsOnly(null, "min", "max", "pattern", "one_of", "not"));
            // A record's brackets are a call that makes one: no rules there.
            yield return Script("type-args-record-call", "type City {\n  name: string\n}\n$city: City = City(‸)\necho $city\n", CompletesNone("min", "pattern"));

            // Flags are bare words, as in calls; anything else in a set's brackets is an error.
            yield return Script("type-args-flags-clean", "$pin: password(min: 4, upper, not common) = 'Abcd'\necho $pin->reveal()\n$routes: graph(of: string, not directed) = []\necho $routes\n", ReportsNothing());
            yield return Script("type-args-set-not-of", "$tags: set(o‸) = []\necho $tags\n",
                Reports("KS3006", DiagnosticSeverity.Error, "A set type takes of: (the type of each item), such as set(of: string), not o."));
            yield return Script("type-args-not-plain", "$pin: password(upper,‸) = 'A'\necho $pin->reveal()\n",
                Reports("KS3006", DiagnosticSeverity.Error, "The arguments of password(upper,) must be written name: value, or a bare word for a flag"));
        }
    }
}
