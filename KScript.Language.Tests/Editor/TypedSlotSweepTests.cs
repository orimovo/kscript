using KScript.Language.Features;
using KScript.Metadata;
using KScript.Syntax;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// Kyle's report (7 December 2026): <c>$lights: Graph = [‸]</c> listed every variable, type and command, although a
    /// Graph is one record and no list can be one. Earlier sweeps asked for suggestions only at slots whose type the editor
    /// already handled, so a typed slot that fell through to the generic list was never caught.
    /// <para>
    /// This sweep checks every way a value of a declared type is written (<see cref="Forms"/>) for each kind of type
    /// (<see cref="Types"/>), as VS Code shows suggestions:
    /// <list type="bullet">
    /// <item>at every caret position along the value, both in the finished line and while the line is still being typed
    /// (the text after the caret not there yet, brackets auto-closed), with the trigger character VS Code sends;</item>
    /// <item>with each spacing around the separator (none, one, several, a tab);</item>
    /// <item>nothing that can't be the type is ever shown, and at the start of the value what fits is;</item>
    /// <item>a list where one value goes shows nothing inside it, and is an error, with a fix for a record.</item>
    /// </list>
    /// A new syntax form that declares a typed value (a catalog element with a type and a value) fails
    /// <see cref="EveryTypedSyntaxFormIsSwept"/> until it has a form here.
    /// </para>
    /// </summary>
    public class TypedSlotSweepTests : IClassFixture<EditorWarmUp>
    {
        private const string File = "lib/scratch.kscript";

        /// <summary>A value of every kind, so each slot can be checked for what it shows and what it hides.</summary>
        private const string Prelude = "import \"../types/graph.kscript\"\nimport \"../types/status.kscript\"\n\n$a_graph = Graph()\n$a_graphs = [Graph()]\n$a_number = 5\n$a_text = 'abc'\n$a_flag = true\n$a_list = [1, 2]\n$a_map = { a: 1 }\n";

        private const string Uses = "echo $a_graph\necho $a_graphs\necho $a_number\necho $a_text\necho $a_flag\necho $a_list\necho $a_map\n";

        /// <summary>What never fits any of the types below except where a type lists it as fitting.</summary>
        private static readonly string[] Everything =
        {
            "$a_graph", "$a_graphs", "$a_number", "$a_text", "$a_flag", "$a_list", "$a_map",
            "Graph", "Tag", "Link", "Status", "$args", "$config", "$env", "$os", "$script", "@char_of", "@decrypt", "@today", "echo", "if", "true", "false",
        };

        /// <summary>
        /// A declared type: a value of it written with what fits (walked caret by caret), what fits at its start, what a
        /// variable of it starts as, and whether a list can be one.
        /// </summary>
        public sealed record SlotType(string Type, string Value, string[] Fits, string Initial, bool ListFits, string[] ItemFits = null, string[] Allowed = null);

        public static readonly SlotType[] Types =
        {
            new("Graph", "$a_graph", new[] { "$a_graph", "Graph" }, "Graph()", false),
            new("Graph?", "$a_graph", new[] { "$a_graph", "Graph", "null" }, "null", false),
            new("int", "$a_number", new[] { "$a_number" }, "1", false),
            // @char_of gives text.
            new("string", "$a_text", new[] { "$a_text", "@char_of" }, "'a'", false),
            new("bool", "$a_flag", new[] { "$a_flag", "true", "false" }, "true", false),
            // Status itself may be offered too, to write Status.draft.
            new("Status", "draft", new[] { "draft", "published" }, "draft", false, Allowed: new[] { "Status" }),
            new("Graph[]", "[$a_graph, $a_graph]", new[] { "$a_graphs" }, "[]", true, new[] { "$a_graph", "Graph" }),
            new("int[]", "[$a_number, $a_number]", new[] { "$a_list" }, "[]", true, new[] { "$a_number" }),
        };

        /// <summary>
        /// A way to write a value of a declared type: <c>{T}</c> is the type, <c>{S}</c> the separator before the value,
        /// <c>{V}</c> the value, <c>{I}</c> a value the type starts as. <paramref name="Separator"/> is the separator as
        /// usually written, whose spacing is varied. <paramref name="Scoped"/> is false where the script's variables
        /// can't be seen (a type's field default), so only the type's own values fit there. <paramref name="Element"/>
        /// is the catalog element the form writes, for <see cref="EveryTypedSyntaxFormIsSwept"/>.
        /// </summary>
        public sealed record SlotForm(string Name, string Code, string Separator, bool Scoped, string Element);

        public static readonly SlotForm[] Forms =
        {
            new("let", "$x: {T}{S}{V}\necho $x\n", " = ", true, "let"),
            new("const", "const $x: {T}{S}{V}\necho $x\n", " = ", true, "const"),
            // Kyle's file: inside a function, indented.
            new("let-in-fn", "fn organise_lights() {\n  $x: {T}{S}{V}\n  echo $x\n}\n@organise_lights()\n", " = ", true, "let"),
            new("reassign", "$x: {T} = {I}\n$x{S}{V}\necho $x\n", " = ", true, "set"),
            new("param-default", "fn organise(x: {T}{S}{V}) {\n  echo $x\n}\n@organise()\n", " = ", true, "fn"),
            new("field-default", "type Box {\n  x: {T}{S}{V}\n}\n", " = ", false, "field"),
            new("named-argument", "fn take(x: {T}) {\n  echo $x\n}\n@take(x{S}{V})\n", ": ", true, null),
            new("positional-argument", "fn take(x: {T}) {\n  echo $x\n}\n@take({S}{V})\n", "", true, null),
        };

        public static IEnumerable<object[]> Rows() =>
            from form in Forms from type in Types select new object[] { form.Name, type.Type };

        private static IEnumerable<string> Spacings(SlotForm form) => form.Separator switch
        {
            " = " => new[] { " = ", " =", "  =  ", " =\t" },
            ": " => new[] { ": ", ":", ":  ", ":\t" },
            _ => new[] { "", " ", "  " },
        };

        private static string Write(SlotForm form, SlotType type, string separator, string value) =>
            Prelude + form.Code.Replace("{T}", type.Type).Replace("{S}", separator).Replace("{I}", type.Initial).Replace("{V}", value) + Uses;

        /// <summary>The characters VS Code asks again on (the extension's trigger characters); anything else is a word being typed.</summary>
        private static string TriggerBefore(string text, int caret) =>
            caret > 0 && "$@.>[,(: '\"".IndexOf(text[caret - 1]) >= 0 ? text[caret - 1].ToString() : caret > 0 && text[caret - 1] == '\t' ? " " : null;

        private static List<string> Shown(LanguageService service, Analysis.DocumentAnalysis analysis, string text, int caret, string trigger) =>
            Expect.ShownInEditor(text, caret, service.GetCompletions(analysis, caret, trigger));

        private static EditorContext Context(string text, int caret) =>
            new EditorContext(new EditorScenario("sweep", File, null, text.Insert(caret, "‸"), _ => null));

        [Theory]
        [MemberData(nameof(Rows))]
        public void OnlyWhatFitsIsShownAlongTheValue(string formName, string typeName)
        {
            SlotForm form = Forms.Single(f => f.Name == formName);
            SlotType type = Types.Single(t => t.Type == typeName);
            string[] fits = form.Scoped ? type.Fits : type.Fits.Where(f => !f.StartsWith('$')).ToArray();
            // A true/false parameter given in its place is a flag: @take(x) is true, so its name is what fits there.
            if (form.Name == "positional-argument" && type.Type == "bool") fits = new[] { "x" };
            // $x is never its own value while it is declared; given a new value, $x = $x + 1 is fine.
            string[] never = Everything.Except(type.Fits).Except(type.Allowed ?? Array.Empty<string>()).Concat(form.Name == "reassign" ? Array.Empty<string>() : new[] { "$x" }).ToArray();
            // Inside a typed list the slot is the list's item.
            string[] neverInList = Everything.Except(type.ItemFits ?? Array.Empty<string>()).Append("$x").ToArray();
            var problems = new List<string>();
            foreach (string separator in Spacings(form))
            {
                string text = Write(form, type, separator, "‸" + type.Value);
                int start = text.IndexOf('‸');
                text = text.Remove(start, 1);
                int end = start + type.Value.Length;

                // The finished line, the caret at every position along the value.
                EditorContext finished = Context(text, start);
                for (int caret = start; caret <= end; caret++)
                    Check(finished.Service, finished.Analysis, text, caret, start, $"'{separator}' finished");

                // The line as it is typed: up to the caret, with the brackets the editor closes, the rest of the file below.
                int lineEnd = text.IndexOf('\n', end);
                for (int caret = start; caret <= end; caret++)
                {
                    string typed = text.Substring(0, caret) + Closers(text.Substring(start, caret - start)) + RestOfLine(form, text, end, lineEnd) + text.Substring(lineEnd);
                    EditorContext typing = Context(typed, caret);
                    Check(typing.Service, typing.Analysis, typed, caret, start, $"'{separator}' typing");
                }

                // At the start of the value, what fits is shown: asked with Ctrl+Space, and after the separator's space.
                EditorContext empty = Context(Write(form, type, separator, string.Empty), start);
                List<string> shown = Shown(empty.Service, empty.Analysis, empty.Text, start, null);
                string[] missing = fits.Where(f => !shown.Contains(f)).ToArray();
                if (missing.Length > 0) problems.Add($"'{separator}' at the start: missing [{string.Join(", ", missing)}], shows [{string.Join(", ", shown.Take(12))}]");
            }
            Assert.True(problems.Count == 0, $"{formName} {typeName}: {problems.Count} problem(s)\n" + string.Join("\n", problems.Distinct().Take(30)));

            void Check(LanguageService service, Analysis.DocumentAnalysis analysis, string text, int caret, int valueStart, string how)
            {
                // Past the value's closing bracket the value is finished: what follows is an operator, not this slot.
                if (caret > valueStart && text[caret - 1] is ']' or ')') return;
                string trigger = TriggerBefore(text, caret);
                List<string> shown = Shown(service, analysis, text, caret, trigger);
                bool inList = Closers(text.Substring(valueStart, caret - valueStart)).Length > 0;
                string[] wrong = (inList ? neverInList : never).Where(shown.Contains).ToArray();
                if (wrong.Length > 0)
                    problems.Add($"{how}, caret at '{Line(text, caret)}' (trigger {trigger ?? "none"}): shows [{string.Join(", ", wrong)}], which can't be {typeName}");
            }
        }

        /// <summary>The bracket a form's call or parameter list still needs on the caret's line while it is typed.</summary>
        private static string RestOfLine(SlotForm form, string text, int end, int lineEnd) =>
            form.Name is "param-default" ? ") {" : form.Name.EndsWith("argument", StringComparison.Ordinal) ? ")" : string.Empty;

        private static string Closers(string typed)
        {
            var open = new Stack<char>();
            foreach (char c in typed)
            {
                if (c is '[' or '(') open.Push(c == '[' ? ']' : ')');
                else if (c is ']' or ')' && open.Count > 0) open.Pop();
            }
            return new string(open.ToArray());
        }

        private static string Line(string text, int caret)
        {
            int start = text.LastIndexOf('\n', Math.Max(0, caret - 1)) + 1;
            int end = text.IndexOf('\n', caret);
            string line = text.Substring(start, (end < 0 ? text.Length : end) - start);
            return (line.Substring(0, caret - start) + "‸" + line.Substring(caret - start)).Trim().Replace("\t", "\\t");
        }

        public static IEnumerable<object[]> ListRows() =>
            from form in Forms from type in Types where !type.ListFits select new object[] { form.Name, type.Type };

        /// <summary>The bracket written, then a space, several, a tab, a first item and a comma: a list where one value goes.</summary>
        private static readonly (string Value, string Trigger)[] InsideAList =
        {
            ("[‸]", "["), ("[‸]", null), ("[ ‸]", " "), ("[  ‸ ]", " "), ("[\t‸]", " "), ("[1, ‸]", " "), ("[1,‸]", ","), ("[a‸]", null), ("[$‸]", "$"), ("[@‸]", "@"), ("[[‸]]", "["),
        };

        [Theory]
        [MemberData(nameof(ListRows))]
        public void AListWhereOneValueGoesShowsNothingAndIsAnError(string formName, string typeName)
        {
            SlotForm form = Forms.Single(f => f.Name == formName);
            SlotType type = Types.Single(t => t.Type == typeName);
            var problems = new List<string>();
            foreach (string separator in Spacings(form))
            {
                foreach ((string value, string trigger) in InsideAList)
                {
                    EditorContext c = new EditorContext(new EditorScenario("list", File, null, Write(form, type, separator, value), _ => null));
                    List<string> shown = Expect.ShownInEditor(c, trigger);
                    if (shown.Count > 0)
                        problems.Add($"'{separator}' {value} (trigger {trigger ?? "none"}): shows [{string.Join(", ", shown.Take(10))}]");
                }
                // The empty list itself: an error on its line that says it is a list, as the run stops on it.
                EditorContext written = new EditorContext(new EditorScenario("list-error", File, null, Write(form, type, separator, "[‸]"), _ => null));
                if (Expect.ReportsError("list")(written) is string error) problems.Add($"'{separator}' []: {error}");
            }
            Assert.True(problems.Count == 0, $"{formName} {typeName}: {problems.Count} problem(s)\n" + string.Join("\n", problems.Distinct().Take(30)));
        }

        [Fact]
        public void KylesFileReportsTheListAndOffersARecord()
        {
            EditorContext c = new EditorContext(new EditorScenario("kyle", "main.kscript", null,
                "import \"types/graph.kscript\"\n\nfn organise_lights() {\n  $lights: Graph = [‸]\n  echo $lights\n}\n@organise_lights()\n", _ => null));
            Assert.Null(Expect.ShowsNothingAfterTyping("[")(c));
            Assert.Null(Expect.ShowsNothingAfterTyping(null)(c));
            Assert.Null(Expect.Reports("KS5012", DiagnosticSeverity.Error, "$lights is declared Graph, but this value is a list, not a Graph")(c));
            Assert.Null(Expect.FixWrites("Change to Graph()", "  $lights: Graph = Graph()")(c));
            // Once it is a Graph, nothing is reported on the line.
            EditorContext fixedUp = new EditorContext(new EditorScenario("kyle-fixed", "main.kscript", null,
                "import \"types/graph.kscript\"\n\nfn organise_lights() {\n  $lights: Graph = Graph()‸\n  echo $lights\n}\n@organise_lights()\n", _ => null));
            Assert.Null(Expect.ReportsNoErrors()(fixedUp));
        }

        /// <summary>
        /// The guard for new syntax: every statement the catalog lets declare a value of a type (an element with a type
        /// and a value or default) has a form in <see cref="Forms"/>, so a new one fails here until its slot is swept.
        /// </summary>
        [Fact]
        public void EveryTypedSyntaxFormIsSwept()
        {
            var swept = Forms.Select(f => f.Element).Where(e => e != null).ToHashSet(StringComparer.Ordinal);
            List<string> missing = new LanguageService().Catalog.Elements
                .Where(e => !e.Planned && e.Attributes.Any(a => a.Kind == AttributeKind.TypeName)
                    && e.Attributes.Any(a => a.Kind == AttributeKind.Expression && a.Name is "value" or "default"))
                .Select(e => e.Name).Where(name => !swept.Contains(name)).ToList();
            Assert.True(missing.Count == 0,
                $"These statements declare a typed value but have no form in TypedSlotSweepTests.Forms, so their suggestions aren't checked: {string.Join(", ", missing)}. Add one.");
        }
    }
}
