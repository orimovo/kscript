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

        /// <summary>An environment whose runtime is a provider type declared beside it, built with <paramref name="provider"/>.</summary>
        private static string Flagged(string provider, string s = " ") =>
            "import KScript.Run\n\n/// Runs the project in a container.\ntype Docker extends Provider {\n  base: string = 'debian:bookworm-slim'\n  mount: bool = false\n\n  fn provide(setup: Setup) {\n  }\n}\n\n"
            + $"/// Everyday development.\nenvironment local(default) {{\n  fn build(setup:{s}Setup){s}=>{s}$setup->run(in: {provider})\n}}\n";

        public static IEnumerable<EditorScenario> All()
        {
            yield return Script("environment-keyword-offered", "import KScript.Run\n\nenviron‸\n", Completes("environment"));
            yield return Script("environment-reports-nothing", Environment("$setup->run(in: Host, as: site, port: 8080, reload)->env(require: ['APP_KEY'])‸"), ReportsNothing());
            yield return Script("environment-build-not-unused", Environment("$setup‸"), DoesNotReport(DiagnosticCodes.UnusedFunction));

            foreach ((string spacing, string s) in Spacings)
            {
                // After $setup-> come the setup's methods, and only those.
                yield return Script($"environment-setup-methods-{spacing}", Environment("$setup->‸", s),
                    Expect.All(Completes("run", "provide", "without", "env", "config", "steps", "check", "service", "deploy"), CompletesNone("name_of", "merged")));

                // Arguments that take words offer them.
                yield return Script($"environment-run-as-words-{spacing}", Environment($"$setup->run(as:{s}‸)", s), Completes("script", "site", "service"));
                yield return Script($"environment-run-restart-words-{spacing}", Environment($"$setup->run(restart:{s}‸)", s), Completes("no", "on_failure", "always", "unless_stopped"));
                yield return Script($"environment-service-arguments-{spacing}", Environment($"$setup->service(name: 'mysql',{s}‸)", s), Completes("image:", "ports:", "variables:", "data:", "ready:", "memory:", "read_only", "networks:"));
                yield return Script($"environment-service-limits-{spacing}",
                    Environment($"$setup->service(name: 'nginx', image: 'nginx', memory:{s}'128m',{s}read_only, networks:{s}['edge']‸)", s), ReportsNothing());
                yield return Script($"environment-service-data-ready-{spacing}",
                    Environment($"$setup->service(name: 'mysql', image: 'mysql:8.4', data:{s}'/var/lib/mysql', ready:{s}'mysqladmin ping'‸)", s), ReportsNothing());
                yield return Script($"environment-run-arguments-{spacing}", Environment($"$setup->run({s}‸)", s), Completes("in:", "as:", "port:", "name:", "restart:", "entry:", "args:", "reload:"));

                // ->deploy(to:) names the deploy provider kscript deploy uses.
                yield return Script($"environment-deploy-argument-{spacing}", Environment($"$setup->deploy({s}‸)", s), Completes("to:"));
                yield return Script($"environment-deploy-provider-{spacing}", Flagged($"Docker(mount))->deploy(to:{s}Docker‸", s), ReportsNothing());

                // A word that isn't one of them is an error.
                yield return Script($"environment-run-as-wrong-word-{spacing}", Environment($"$setup->run(as:{s}website‸)", s), ReportsError());

                // A provider's true/false field is set by its bare name, as a flag is: Docker(mount), Docker(not mount).
                yield return Script($"environment-provider-flag-{spacing}", Flagged($"Docker(base: 'debian',{s}mount‸)", s), ReportsNothing());
                yield return Script($"environment-provider-not-flag-{spacing}", Flagged($"Docker({s}not{(s == "" ? " " : s)}mount‸)", s), ReportsNothing());
                yield return Script($"environment-provider-flag-offered-{spacing}", Flagged($"Docker({s}‸)", s), Completes("mount", "base:"));
                yield return Script($"environment-provider-flag-after-not-{spacing}", Flagged($"Docker(not{(s == "" ? " " : s)}‸)", s), Completes("mount"));
                // A provider the project hasn't installed says how to install it, and its flag isn't a stray word too.
                yield return Script($"environment-provider-not-installed-{spacing}", Environment($"$setup->run(in:{s}Docker(mount)‸)", s),
                    Expect.All(Reports(DiagnosticCodes.UnknownCommand, message: "This project has no provider called Docker. Install it with kscript provider add docker"),
                        DoesNotReport(DiagnosticCodes.BareIdentifier)));
                yield return Script($"environment-provider-flag-unknown-{spacing}", Flagged($"Docker({s}mounted‸)", s), ReportsError());

                // A provider's provide is called by KScript.Run, so it isn't unused.
                yield return Script($"environment-provider-provide-not-unused-{spacing}",
                    $"import KScript.Run\n\n/// Redis, for the cache.\ntype Redis extends Provider {{\n  fn provide‸(setup:{s}Setup){s}{{\n    $setup->service(name: 'redis', image: 'redis:7')\n  }}\n}}\n",
                    DoesNotReport(DiagnosticCodes.UnusedFunction), Provider);

                // A provider's own methods are for other providers to call ($docker->build_image() from a deploy provider).
                yield return Script($"environment-provider-method-not-unused-{spacing}",
                    $"import KScript.Run\n\n/// Redis, for the cache.\ntype Redis extends Provider {{\n  fn provide(setup:{s}Setup){s}{{\n    $setup->service(name: 'redis', image: 'redis:7')\n  }}\n\n  /// The port Redis listens on.\n  fn port‸(setup:{s}Setup):{s}int {{\n    return 6379\n  }}\n}}\n",
                    DoesNotReport(DiagnosticCodes.UnusedFunction), Provider);
            }
        }
    }
}
