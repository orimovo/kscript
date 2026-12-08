using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A graph's <c>-&gt;add()</c>, <c>-&gt;connect()</c>, <c>-&gt;disconnect()</c> and <c>-&gt;remove()</c> change the graph,
    /// so a line of its own is no dropped result (KS2003). With <c>new</c> it gives a copy, and a line that drops that
    /// copy is. Each is written in every spacing, and <c>new</c> is offered as a flag.
    /// </summary>
    public static class GraphChangeScenarios
    {
        private const string File = "lib/scratch.kscript";

        private const string Values = "$roads: graph = []\n";

        private static readonly (string Name, string Comma)[] Spacings =
        {
            ("tight", ","),
            ("spaced", ", "),
            ("wide", ",   "),
            ("tab", ",\t"),
        };

        /// <summary>Each changing method, with the arguments it takes before new.</summary>
        private static readonly (string Method, string[] Arguments)[] Changes =
        {
            ("add", new[] { "'Bath'" }),
            ("connect", new[] { "'Bath'", "'York'" }),
            ("disconnect", new[] { "'Bath'", "'York'" }),
            ("remove", new[] { "'Bath'" }),
        };

        private static EditorScenario Script(string id, string body, EditorCheck check) =>
            new EditorScenario(id, File, null, Values + (body.Contains('‸') ? body : body + "‸\n"), check);

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string method, string[] arguments) in Changes)
            {
                foreach ((string spacing, string comma) in Spacings)
                {
                    string id = $"graph-change-{method}-{spacing}";
                    string given = string.Join(comma, arguments);
                    yield return Script($"{id}-changes", $"$roads->{method}({given})\necho $roads->count()\n", ReportsNothing());
                    yield return Script($"{id}-copy-kept", $"$copy = $roads->{method}({given}{comma}new)\necho $copy->count()\n", ReportsNothing());
                    yield return Script($"{id}-copy-dropped", $"$roads->{method}({given}{comma}new)‸\n", Reports("KS2003", DiagnosticSeverity.Warning, "Leave out new to change $roads"));
                    yield return Script($"{id}-new-offered", $"$copy = $roads->{method}({given}{comma}n‸)\n", ShowsAfterTyping("n", "new"));
                    yield return Script($"{id}-new-not-a-flag", $"$copy = $roads->{method}({given}{comma}new: [1]‸)\necho $copy\n", ReportsError());
                }
            }
        }
    }
}
