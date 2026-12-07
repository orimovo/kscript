using KScript.Syntax;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// <c>@read()</c> and <c>@write()</c> as VS Code shows them: the commands after <c>@</c>, the formats and types
    /// <c>as:</c> takes, its flags, what a read gives, and the retired <c>@read_json</c> family, at caret positions and in
    /// every spacing.
    /// </summary>
    public static class ReadWriteScenarios
    {
        private const string File = "lib/scratch.kscript";
        private const string Io = "import KScript.IO\n\n";
        private const string Person = "type Person {\n  name: string\n}\n\n";

        /// <summary>The ways the space after a colon and inside a call's brackets is written.</summary>
        private static readonly (string Name, string Colon, string Open, string Close)[] Spacings =
        {
            ("tight", ":", "(", ")"),
            ("spaced", ": ", "( ", " )"),
            ("wide", ":   ", "(   ", "   )"),
            ("tab", ":\t", "(\t", "\t)"),
        };

        private static EditorScenario Script(string id, string body, EditorCheck check) => new EditorScenario(id, File, null, Io + body + "\n", check);

        /// <summary>Each caret position in <paramref name="text"/> marked with |, as a separate case.</summary>
        private static IEnumerable<(int Index, string Text)> Carets(string text)
        {
            string[] parts = text.Split('|');
            for (int i = 1; i < parts.Length; i++)
                yield return (i, string.Concat(parts.Take(i)) + "‸" + string.Concat(parts.Skip(i)));
        }

        public static IEnumerable<EditorScenario> All()
        {
            yield return Script("read-command-after-at", "echo @rea‸", Expect.ShowsAfterTyping("a", "read"));
            yield return Script("write-command-after-at", "@wri‸", Expect.ShowsAfterTyping("i", "write"));
            yield return Script("read-old-names-not-offered", "echo @read‸", Expect.CompletesNone("read_text", "read_json", "read_lines", "read_csv"));
            yield return Script("write-old-names-not-offered", "@write‸", Expect.CompletesNone("write_text", "write_json", "append_text", "write_atomic"));
            yield return Script("read-signature", "echo @read(‸)", Expect.SignatureShows("as?: text|lines|'json'|yaml|'csv'|env|bytes|type"));
            foreach ((string spacing, string colon, string open, string close) in Spacings)
            {
                // as: on a read offers the formats and the script's types.
                yield return Script($"read-as-offers-formats-{spacing}", $"{Person}$people = @read{open}'people.txt', as{colon}‸{close}\necho $people",
                    Expect.Completes("text", "lines", "json", "yaml", "csv", "env", "bytes", "Person"));
                yield return Script($"write-as-offers-formats-{spacing}", $"@write{open}'out.txt', ['a'], as{colon}‸{close}",
                    Expect.Completes("text", "lines", "json", "yaml", "csv", "bytes"));
                yield return Script($"read-named-after-path-{spacing}", $"$rows = @read{open}'rows.csv', ‸{close}\necho $rows", Expect.Completes("as:", "header"));
                yield return Script($"write-flags-{spacing}", $"@write{open}'log.txt', 'a', ‸{close}", Expect.Completes("as:", "headers:", "append", "atomic"));
                // A format word, a type and the flags are all clean.
                yield return Script($"read-as-word-clean-{spacing}", $"$lines = @read{open}'todo.txt', as{colon}lines{close}\necho $lines‸", Expect.ReportsNothing());
                yield return Script($"read-as-type-clean-{spacing}", $"{Person}$people = @read{open}'people.json', as{colon}Person[]{close}\necho $people‸", Expect.ReportsNothing());
                yield return Script($"read-not-header-clean-{spacing}", $"$rows = @read{open}'rows.csv', not header{close}\necho $rows‸", Expect.ReportsNothing());
                yield return Script($"write-append-clean-{spacing}", $"@write{open}'log.txt', 'a', append{close}‸", Expect.ReportsNothing());
                yield return Script($"write-atomic-clean-{spacing}", $"@write{open}'data.json', {{ a: 1 }}, atomic{close}‸", Expect.ReportsNothing());
                // A word that is neither a format nor a type is an error.
                foreach ((int at, string text) in Carets($"$x = @read{open}'a.txt', as{colon}|lin|ez|{close}\necho $x"))
                    yield return Script($"read-as-unknown-{spacing}-{at}", text, Expect.Reports("KS3006", DiagnosticSeverity.Error, "Unknown type 'linez'."));
                // A flag given true by name is written as the flag.
                yield return Script($"write-append-flag-{spacing}", $"@write{open}'log.txt', 'a', append{colon}true‸{close}",
                    Expect.Reports("KS6024", DiagnosticSeverity.Warning, "write it as a flag: append."));
            }
            // @link(to, at:) makes a link; at: is named, and the link is a file value.
            yield return Script("link-command-after-at", "@lin‸", Expect.ShowsAfterTyping("n", "link"));
            foreach ((string spacing, string colon, string open, string close) in Spacings)
            {
                yield return Script($"link-at-offered-{spacing}", $"@link{open}'0.62.0', ‸{close}", Expect.Completes("at:"));
                yield return Script($"link-clean-{spacing}", $"$latest = @link{open}'0.62.0', at{colon}'releases/latest'{close}\necho $latest.name‸", Expect.ReportsNothing());
            }
            // What a read gives, from the extension or as:.
            yield return Script("read-lines-is-a-list", "$lines = @read('todo.txt', as: lines)\necho $lines->firs‸", Expect.ShowsFirst("s", "first"));
            // A csv read as a type is a list of that type, so list methods are offered. With a path only known at run time, Person[] says it is a list.
            yield return Script("read-csv-as-type-is-a-list", $"{Person}$people = @read('people.csv', as: Person)\necho $people->firs‸", Expect.ShowsFirst("s", "first"));
            yield return Script("read-csv-as-type-first-clean", $"{Person}$people = @read('people.csv', as: Person)\necho $people->first().name‸", Expect.ReportsNothing());
            yield return Script("read-unknown-path-as-type-list-clean", $"{Person}fn names(path: string) => @read($path, as: Person[])->first().name\necho @names('people.csv')‸", Expect.ReportsNothing());
            yield return Script("read-text-is-text", "$text = @read('notes.txt')\necho $text->upp‸", Expect.ShowsFirst("p", "upper"));
            // The old commands stop with what to write instead, wherever the caret is.
            foreach ((string old, string message) in new[]
            {
                ("read_text", "@read_text was removed in KScript 2. Use @read(path)"),
                ("read_json", "@read_json was removed in KScript 2. Use @read(path): a .json file is read as JSON."),
                ("read_lines", "@read_lines was removed in KScript 2. Use @read(path, as: lines)."),
                ("write_text", "@write_text was removed in KScript 2. Use @write(path, text)."),
                ("append_text", "@append_text was removed in KScript 2. Use @write(path, text, append)."),
                ("write_atomic", "@write_atomic was removed in KScript 2. Use @write(path, value, atomic)."),
            })
            {
                foreach ((int at, string text) in Carets($"@|{old.Substring(0, 3)}|{old.Substring(3)}|('a.txt', 'b')"))
                    yield return Script($"retired-{old}-{at}", text, Expect.Reports("KS5002", DiagnosticSeverity.Error, message));
            }
            yield return Script("retired-file-read-text", "echo @file('a.txt')->read_t‸ext()", Expect.Reports("KS5003", DiagnosticSeverity.Error, "Use ->read()"));
        }
    }
}
