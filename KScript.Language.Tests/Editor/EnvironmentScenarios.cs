using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// Run environments (KScript.Run) in the editor: <c>environment local(default) { fn build(setup: Setup) => ... }</c>
    /// in environments/, and providers (<c>type Redis extends Provider</c>). The setup's methods and the words its
    /// arguments take are offered at the caret, build and provide are never faded as unused, and an environment that
    /// holds something other than its build is an error. Each case runs with every spacing a person might type.
    /// </summary>
    public static class EnvironmentScenarios
    {
        private const string File = "environments/local.kscript";
        private const string Provider = "providers/redis.kscript";

        private static EditorScenario Script(string id, string text, EditorCheck check, string file = File) => new EditorScenario(id, file, null, text, check);

        /// <summary>No space, one space, several spaces and a tab, written where <c>{s}</c> is.</summary>
        private static readonly (string Name, string Text)[] Spacings = { ("none", ""), ("one", " "), ("many", "   "), ("tab", "\t") };

        private static string Environment(string build, string s = " ") =>
            $"import KScript.Run\n\n/// Everyday development.\nenvironment local(default) {{\n  fn build(setup:{s}Setup){s}=>{s}{build}\n}}\n";

        public static IEnumerable<EditorScenario> All()
        {
            yield return Script("environment-keyword-offered", "import KScript.Run\n\nenviron‸\n", Completes("environment"));
            yield return Script("environment-reports-nothing", Environment("$setup->run(in: Host, as: site, port: 8080, reload)->env(require: ['APP_KEY'])‸"), ReportsNothing());
            yield return Script("environment-build-not-unused", Environment("$setup‸"), DoesNotReport(DiagnosticCodes.UnusedFunction));

            foreach ((string spacing, string s) in Spacings)
            {
                // After $setup-> come the setup's methods, and only those.
                yield return Script($"environment-setup-methods-{spacing}", Environment("$setup->‸", s),
                    Expect.All(Completes("run", "provide", "without", "env", "config", "steps", "check", "service"), CompletesNone("name_of", "merged")));

                // Arguments that take words offer them.
                yield return Script($"environment-run-as-words-{spacing}", Environment($"$setup->run(as:{s}‸)", s), Completes("script", "site", "service"));
                yield return Script($"environment-run-restart-words-{spacing}", Environment($"$setup->run(restart:{s}‸)", s), Completes("no", "on_failure", "always", "unless_stopped"));
                yield return Script($"environment-run-arguments-{spacing}", Environment($"$setup->run({s}‸)", s), Completes("in:", "as:", "port:", "name:", "restart:", "entry:", "args:", "reload:"));

                // A word that isn't one of them is an error.
                yield return Script($"environment-run-as-wrong-word-{spacing}", Environment($"$setup->run(as:{s}website‸)", s), ReportsError());

                // A provider's provide is called by KScript.Run, so it isn't unused.
                yield return Script($"environment-provider-provide-not-unused-{spacing}",
                    $"import KScript.Run\n\n/// Redis, for the cache.\ntype Redis extends Provider {{\n  fn provide‸(setup:{s}Setup){s}{{\n    $setup->service(name: 'redis', image: 'redis:7')\n  }}\n}}\n",
                    DoesNotReport(DiagnosticCodes.UnusedFunction), Provider);
            }
        }
    }
}
