using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A type's own operators, <c>operator +(other: Point): Point =&gt; ...</c>: declared and used in every spacing
    /// without an error, <c>$a + $b</c> typed as what the operator returns, hovered with its doc, and the mistakes
    /// (the wrong kind of value, the record on the right, an operator the type hasn't got) reported at the caret.
    /// </summary>
    public static class TypeOperatorScenarios
    {
        private const string File = "lib/scratch.kscript";

        private static string Point(string space) =>
            "type Point {\n  x: number\n  y: number\n"
            + $"  /// The two points added together.\n  operator{space}+(other: Point): Point => Point(x: .x + $other.x, y: .y + $other.y)\n"
            + $"  /// The point scaled.\n  operator{space}*(times: number): Point => Point(x: .x * $times, y: .y * $times)\n"
            + $"  /// The point turned round.\n  operator{space}-(): Point => Point(x: -.x, y: -.y)\n"
            + "}\n$a = Point(x: 1, y: 2)\n$b = Point(x: 3, y: 4)\n";

        private static readonly (string Name, string Space)[] Spacings =
        {
            ("tight", string.Empty),
            ("spaced", " "),
            ("wide", "   "),
            ("tab", "\t"),
        };

        private static EditorScenario Script(string id, string space, string body, EditorCheck check) =>
            new EditorScenario(id, File, null, Point(space) + (body.Contains('‸') ? body : body + "‸\n"), check);

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string spacing, string space) in Spacings)
            {
                string id = "type-operator-" + spacing;
                string plus = $"$a{space}+{space}$b";
                yield return Script($"{id}-clean", " ", $"$c = {plus}\necho $c.x\necho -$a\necho $a{space}*{space}2\n", ReportsNothing());
                yield return Script($"{id}-declared", space, "echo $a + $b\n", ReportsNothing());
                yield return Script($"{id}-fields-after", " ", $"echo ({plus}).‸\n", Completes("x", "y"));
                yield return Script($"{id}-typed", " ", $"echo ({plus}).z‸\n", Reports("KS5010", DiagnosticSeverity.Error, "Point has no field 'z'"));
                yield return Script($"{id}-hover", " ", $"echo $a{space}‸+{space}$b\n", Hovers("The two points added together"));
                yield return Script($"{id}-wrong-value", " ", $"echo $a{space}+{space}1‸\n", ReportsError("Point's operator + takes a Point, but this is a number"));
                yield return Script($"{id}-record-on-right", " ", $"echo 2{space}*{space}$a‸\n", ReportsError("runs when the Point is on the left"));
                yield return Script($"{id}-no-operator", " ", $"echo $a{space}/{space}2‸\n", ReportsError("Point has no operator /: it has +, *, -()"));
                yield return Script($"{id}-no-operator-on-right", " ", $"echo 2{space}/{space}$a‸\n", ReportsError("Point has no operator /"));
                yield return Script($"{id}-negated-typed", " ", $"echo ({space}-$a{space}).z‸\n", Reports("KS5010", DiagnosticSeverity.Error, "Point has no field 'z'"));
            }
            yield return Script("type-operator-offered", " ", "type Line {\n  length: number\n  ‸\n}\n", Completes("operator"));
            yield return Script("type-operator-unknown", " ", "type Line {\n  length: number\n  operator ^‸(other: Line): Line => $other\n}\n", ReportsError("Write the operator after operator"));
            yield return new EditorScenario("type-operator-both-minuses", File, null,
                "type Step {\n  by: number\n  operator -(other: Step): Step => Step(by: .by - $other.by)\n  operator -(): Step => Step(by: -.by)\n}\n"
                + "$one = Step(by: 1)\necho -$one\necho $one - $one‸\n", ReportsNothing());
            yield return Script("type-operator-not-unused", " ", "echo $a\n", DoesNotReport("KS6002"));
        }
    }
}
