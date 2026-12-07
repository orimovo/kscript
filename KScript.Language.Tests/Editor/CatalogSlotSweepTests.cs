using KScript.Language.Features;
using KScript.Metadata;
using KScript.Syntax;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// The guard for new methods, commands, statements and types (Kyle, 7 December 2026: "force every new syntax and
    /// method to fail on wrong suggestions"). Nothing here is listed by hand: every row comes from the catalog, so a
    /// method, command, statement argument or native type added tomorrow is swept the day it is registered.
    /// <list type="bullet">
    /// <item>Every typed parameter of every method and command, and every true/false argument of every statement: at
    /// <c>name: ‸</c> (Ctrl+Space, after the space, no space, several spaces, a tab, a letter typed), VS Code shows the
    /// variables that fit and none that don't.</item>
    /// <item>Every native type: a variable of it shows no list, map, record or true/false variable, and a list where one
    /// goes shows nothing inside and is an error.</item>
    /// </list>
    /// A parameter whose type the editor can't judge from here (a choice of types, Self, a function) is skipped; the
    /// test fails if that ever becomes most of them, which would mean the sweep has stopped sweeping.
    /// </summary>
    public class CatalogSlotSweepTests : IClassFixture<EditorWarmUp>
    {
        private const string File = "lib/scratch.kscript";

        /// <summary>One variable of each kind, each named for what it holds.</summary>
        private static readonly (string Name, string Value, string Kind)[] Values =
        {
            ("a_number", "5", "number"), ("a_text", "'abc'", "text"), ("a_flag", "true", "bool"), ("a_list", "[1, 2]", "list"),
            ("a_map", "{ a: 1 }", "map"), ("a_graph", "Graph()", "record"),
        };

        private static readonly string Prelude = "import \"../types/graph.kscript\"\n\n" + string.Join(string.Empty, Values.Select(v => $"${v.Name} = {v.Value}\n"));
        private static readonly string Uses = string.Join(string.Empty, Values.Select(v => $"echo ${v.Name}\n"));

        private static readonly LanguageService Service = new LanguageService();

        /// <summary>
        /// The kinds of variable a parameter of this type takes, or null when that can't be told from its type alone. A
        /// kind ending in ? may be shown but isn't required.
        /// </summary>
        private static HashSet<string> KindsFor(string type)
        {
            if (string.IsNullOrWhiteSpace(type)) return null;
            string t = type.Trim().TrimEnd('?');
            if (t.Contains('|') || t.Contains("Self", StringComparison.Ordinal) || t.Contains('(') || t.Contains('<') || t.Length == 1) return null;
            if (t.EndsWith("[]", StringComparison.Ordinal)) return t == "number[]" || t == "int[]" || t == "any[]" ? new HashSet<string> { "list" } : new HashSet<string>();
            return t switch
            {
                "number" or "int" or "float" => new HashSet<string> { "number" },
                "string" => new HashSet<string> { "text" },
                "bool" => new HashSet<string> { "bool" },
                // A record is a map with named fields.
                "map" => new HashSet<string> { "map", "record" },
                "list" => new HashSet<string> { "list" },
                // A type read from text takes a text variable; one that takes numbers (duration, port) a number, and text may be shown.
                _ when NativeTypes.IsNative(t) => KScript.Runtime.NativeTypeRegistry.Get(t)?.TakesNumbers == true ? new HashSet<string> { "number", "text?" } : new HashSet<string> { "text" },
                "date" => new HashSet<string> { "text" },
                _ => null,
            };
        }

        /// <summary>A value to call a method on, for the receiver types the sweep can write one for.</summary>
        private static string Receiver(string type) => type switch
        {
            KType.String => "$a_text",
            KType.Number => "$a_number",
            KType.List => "$a_list",
            KType.Map => "$a_map",
            KType.Bool => "$a_flag",
            KType.Date => "@today()",
            _ => null,
        };

        /// <summary>Each typed parameter: (what is called, the call written up to the parameter, the parameter, its type).</summary>
        private static IEnumerable<(string Key, string Head, string Package, ParameterInfo Parameter)> Parameters()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (CallableInfo callable in Service.Catalog.Methods.Concat(Service.Catalog.Commands).Where(c => c.Deprecated == null))
            {
                string head = callable.Kind == CallableKind.Method
                    ? Receiver(callable.ReceiverType) is string receiver ? $"{receiver}->{callable.Name}(" : null
                    : $"@{callable.Name}(";
                if (head == null) continue;
                foreach (ParameterInfo p in callable.Signatures.SelectMany(s => s.Parameters))
                {
                    string key = $"{(callable.Kind == CallableKind.Method ? callable.ReceiverType + "->" : "@")}{callable.Name}({p.Name}: {p.Type})";
                    if (p.Values.Count == 0 && seen.Add(key)) yield return (key, head, callable.Package, p);
                }
            }
            // A statement's true/false argument: echo(newline: ‸).
            foreach (ElementInfo element in Service.Catalog.Elements.Where(e => !e.Planned && e.Deprecated == null && e.Package != null && e.Name != "fn"))
                foreach (AttributeInfo a in element.Attributes.Where(a => a.Kind == AttributeKind.Bool))
                {
                    string key = $"{element.Name}({a.Name}: bool)";
                    if (seen.Add(key)) yield return (key, element.Name + "(", element.Package, new ParameterInfo(a.Name, type: KType.Bool));
                }
        }

        public static IEnumerable<object[]> Rows() =>
            Parameters().Where(p => KindsFor(p.Parameter.Type) != null).Select(p => new object[] { p.Key }).OrderBy(r => (string)r[0], StringComparer.Ordinal);

        [Fact]
        public void TheSweepCoversMostTypedParameters()
        {
            var all = Parameters().Where(p => p.Parameter.Type != null).ToList();
            int swept = all.Count(p => KindsFor(p.Parameter.Type) != null);
            Assert.True(swept * 2 > all.Count, $"Only {swept} of {all.Count} typed parameters are swept: teach KindsFor the types it skips.");
        }

        /// <summary>The value written after <c>name</c>, with the caret, and the trigger VS Code sends there.</summary>
        private static readonly (string Value, string Trigger)[] Spellings =
        {
            (": ‸", null), (": ‸", " "), (":‸", ":"), (":  ‸", " "), (":\t‸", " "), (": a‸", null), (": $‸", "$"),
        };

        [Theory]
        [MemberData(nameof(Rows))]
        public void OnlyWhatFitsIsShownForTheArgument(string key)
        {
            var (_, head, package, parameter) = Parameters().First(p => p.Key == key);
            HashSet<string> fits = KindsFor(parameter.Type);
            string imports = package is null or "KScript" or "KScript.Core" ? string.Empty : $"import {package}\n";
            var problems = new List<string>();
            foreach ((string value, string trigger) in Spellings)
            {
                // A method or command gives a value; a statement stands on its own line.
                string call = head + parameter.Name + value + ")";
                string code = imports + Prelude + (head.StartsWith('$') || head.StartsWith('@') ? "$out = " + call + "\necho $out\n" : call + "\n") + Uses;
                EditorContext c = new EditorContext(new EditorScenario(key, File, null, code, _ => null));
                List<string> shown = Expect.ShownInEditor(c, trigger);
                string sigil = value.Contains('$', StringComparison.Ordinal) ? string.Empty : "$";
                string[] wrong = Values.Where(v => !fits.Contains(v.Kind) && !fits.Contains(v.Kind + "?") && shown.Contains(sigil + v.Name)).Select(v => "$" + v.Name).ToArray();
                if (wrong.Length > 0)
                    problems.Add($"{parameter.Name}{value.Replace("\t", "\\t")} (trigger {trigger ?? "none"}): shows [{string.Join(", ", wrong)}], which can't be {parameter.Type}");
                if (value == ": ‸" && trigger == null && parameter.Type != KType.Bool)
                {
                    string[] missing = Values.Where(v => fits.Contains(v.Kind) && !shown.Contains("$" + v.Name)).Select(v => "$" + v.Name).ToArray();
                    if (missing.Length > 0) problems.Add($"{parameter.Name}: ‸ is missing [{string.Join(", ", missing)}], which fit {parameter.Type}; shows [{string.Join(", ", shown.Take(10))}]");
                }
            }
            Assert.True(problems.Count == 0, $"{key}: {problems.Count} problem(s)\n" + string.Join("\n", problems));
        }

        public static IEnumerable<object[]> NativeTypeNames() => NativeTypes.Names.Append(KType.Date).Select(n => new object[] { n });

        [Theory]
        [MemberData(nameof(NativeTypeNames))]
        public void AVariableOfANativeTypeShowsOnlyWhatFits(string type)
        {
            HashSet<string> fits = KindsFor(type);
            var problems = new List<string>();
            foreach ((string value, string trigger) in new[] { (" = ‸", (string)null), (" = ‸", " "), (" = a‸", null), (" = $‸", "$") })
            {
                EditorContext c = new EditorContext(new EditorScenario(type, File, null, Prelude + $"$x: {type}{value}\necho $x\n" + Uses, _ => null));
                List<string> shown = Expect.ShownInEditor(c, trigger);
                string sigil = value.Contains('$', StringComparison.Ordinal) ? string.Empty : "$";
                string[] wrong = Values.Where(v => !fits.Contains(v.Kind) && !fits.Contains(v.Kind + "?") && shown.Contains(sigil + v.Name)).Select(v => "$" + v.Name)
                    .Concat(new[] { "Graph", "$args", "$config" }.Where(shown.Contains)).ToArray();
                if (wrong.Length > 0) problems.Add($"$x: {type}{value} (trigger {trigger ?? "none"}): shows [{string.Join(", ", wrong)}]");
            }
            foreach ((string value, string trigger) in new[] { ("[‸]", "["), ("[‸]", (string)null), ("[ ‸]", " "), ("[$a_text, ‸]", " ") })
            {
                EditorContext c = new EditorContext(new EditorScenario(type, File, null, Prelude + $"$x: {type} = {value}\necho $x\n" + Uses, _ => null));
                List<string> shown = Expect.ShownInEditor(c, trigger);
                if (shown.Count > 0) problems.Add($"$x: {type} = {value} (trigger {trigger ?? "none"}): shows [{string.Join(", ", shown.Take(10))}] inside a list, which can't be {type}");
            }
            EditorContext list = new EditorContext(new EditorScenario(type, File, null, Prelude + $"$x: {type} = []‸\necho $x\n" + Uses, _ => null));
            if (Expect.ReportsError("list")(list) is string error) problems.Add($"$x: {type} = []: {error}");
            Assert.True(problems.Count == 0, $"{type}: {problems.Count} problem(s)\n" + string.Join("\n", problems));
        }
    }
}
