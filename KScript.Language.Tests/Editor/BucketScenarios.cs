using KScript.Syntax;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// <c>@bucket()</c> and a bucket's methods as VS Code shows them: the command after <c>@</c>, its <c>create</c> flag,
    /// the methods and fields after <c>-&gt;</c> and <c>.</c>, each method's named arguments and flags, and the errors for a
    /// flag written with true or an app folder's <c>append</c>, at caret positions and in every spacing.
    /// </summary>
    public static class BucketScenarios
    {
        private const string File = "lib/scratch.kscript";
        private const string Storage = "import KScript.Storage\n\n";
        private const string Files = "$files = @bucket()\n";

        /// <summary>The ways the space after a colon and inside a call's brackets is written.</summary>
        private static readonly (string Name, string Colon, string Open, string Close)[] Spacings =
        {
            ("tight", ":", "(", ")"),
            ("spaced", ": ", "( ", " )"),
            ("wide", ":   ", "(   ", "   )"),
            ("tab", ":\t", "(\t", "\t)"),
        };

        private static EditorScenario Script(string id, string body, EditorCheck check) => new EditorScenario(id, File, null, Storage + body + "\n", check);

        /// <summary>Each caret position in <paramref name="text"/> marked with |, as a separate case.</summary>
        private static IEnumerable<(int Index, string Text)> Carets(string text)
        {
            string[] parts = text.Split('|');
            for (int i = 1; i < parts.Length; i++)
                yield return (i, string.Concat(parts.Take(i)) + "‸" + string.Concat(parts.Skip(i)));
        }

        public static IEnumerable<EditorScenario> All()
        {
            yield return Script("bucket-command-after-at", "$files = @buc‸", Expect.ShowsAfterTyping("c", "bucket"));
            yield return Script("bucket-signature", "$files = @bucket(‸)", Expect.SignatureShows("create?: bool"));
            yield return Script("bucket-methods-after-arrow", Files + "$files->‸", Expect.Completes("read", "write", "list", "url", "exists", "delete", "copy", "move", "folder", "clear"));
            // A bucket has no path on this machine, so the app folder's path methods aren't offered.
            yield return Script("bucket-no-folder-only-methods", Files + "$files->‸", Expect.CompletesNone("path_of", "file"));
            yield return Script("bucket-write-after-typing", Files + "$files->wri‸", Expect.ShowsFirst("i", "write"));
            yield return Script("bucket-url-after-typing", Files + "echo $files->ur‸", Expect.ShowsFirst("r", "url"));
            yield return Script("bucket-fields-after-dot", Files + "echo $files.‸", Expect.Completes("name", "prefix", "endpoint", "region"));
            yield return Script("bucket-folder-is-a-bucket", "$avatars = @bucket()->folder('avatars')\n$avatars->ur‸", Expect.ShowsFirst("r", "url"));
            yield return Script("bucket-url-is-text", Files + "echo $files->url('a.pdf')->sta‸", Expect.ShowsFirst("a", "starts_with"));
            foreach ((string spacing, string colon, string open, string close) in Spacings)
            {
                yield return Script($"bucket-create-offered-{spacing}", $"$files = @bucket{open}'photos', ‸{close}", Expect.Completes("create"));
                yield return Script($"bucket-create-clean-{spacing}", $"$files = @bucket{open}'photos', create{close}\necho $files‸", Expect.ReportsNothing());
                yield return Script($"bucket-name-only-clean-{spacing}", $"$files = @bucket{open}'photos'{close}\necho $files.name‸", Expect.ReportsNothing());
                yield return Script($"bucket-write-flags-{spacing}", $"{Files}$files->write{open}'a.txt', 'x', ‸{close}", Expect.All(Expect.Completes("as:", "headers:"), Expect.CompletesNone("append")));
                yield return Script($"bucket-url-expires-offered-{spacing}", $"{Files}echo $files->url{open}'a.pdf', ‸{close}", Expect.Completes("expires:"));
                yield return Script($"bucket-url-expires-clean-{spacing}", $"{Files}echo $files->url{open}'a.pdf', expires{colon}1h{close}‸", Expect.ReportsNothing());
                yield return Script($"bucket-list-recursive-offered-{spacing}", $"{Files}echo $files->list{open}'*.pdf', ‸{close}", Expect.Completes("recursive"));
                yield return Script($"bucket-list-recursive-clean-{spacing}", $"{Files}echo $files->list{open}'*.pdf', recursive{close}‸", Expect.ReportsNothing());
                yield return Script($"bucket-copy-overwrite-clean-{spacing}", $"{Files}$files->copy{open}'a.txt', 'b.txt', overwrite{close}‸", Expect.ReportsNothing());
                yield return Script($"bucket-read-as-offers-formats-{spacing}", $"{Files}echo $files->read{open}'a.txt', as{colon}‸{close}", Expect.Completes("text", "json", "bytes"));
                // A flag given true by name is written as the flag.
                yield return Script($"bucket-create-true-{spacing}", $"$files = @bucket{open}'photos', create{colon}true‸{close}\necho $files",
                    Expect.Reports("KS6024", DiagnosticSeverity.Warning, "write it as a flag: create."));
                // An object can't be added to, so append is an error wherever the caret is.
                foreach ((int at, string text) in Carets($"{Files}$files->write{open}'log.txt', 'a', |app|end|{close}"))
                    yield return Script($"bucket-write-append-{spacing}-{at}", text, Expect.ReportsError("append"));
            }
        }
    }

    /// <summary>Runs <see cref="BucketScenarios"/> as <see cref="EditorScenarioTests"/> runs the others.</summary>
    public class BucketScenarioTests
    {
        public static IEnumerable<object[]> Ids() => BucketScenarios.All().Select(s => new object[] { s.Id });

        [Fact]
        public void IdsAreUniqueAcrossAllScenarios() =>
            Assert.Empty(BucketScenarios.All().Select(s => s.Id).Intersect(EditorScenarios.All.Select(s => s.Id))
                .Concat(BucketScenarios.All().GroupBy(s => s.Id).Where(g => g.Count() > 1).Select(g => g.Key)));

        [Theory]
        [MemberData(nameof(Ids))]
        public void Scenario(string id)
        {
            EditorScenario scenario = BucketScenarios.All().Single(s => s.Id == id);
            string failure = scenario.Check(new EditorContext(scenario));
            Assert.True(failure == null, $"{id} ({scenario.File}): {failure}");
        }
    }
}
