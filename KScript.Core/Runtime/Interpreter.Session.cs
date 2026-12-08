using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// What one entry of a <see cref="ScriptSession"/> gave back: the value of an entry that is a single expression
    /// (<c>$price * 2</c>), and the exit code when the entry ran <c>exit</c>.
    /// </summary>
    public sealed class SessionResult
    {
        internal static readonly SessionResult Nothing = new SessionResult();

        /// <summary>True when the entry was one expression, so <see cref="Value"/> is its value (null included).</summary>
        public bool HasValue { get; init; }

        /// <summary>The expression's value.</summary>
        public object Value { get; init; }

        /// <summary>The code given to <c>exit</c>, when the entry ran it; null otherwise.</summary>
        public int? ExitCode { get; init; }
    }

    /// <summary>
    /// KScript typed in a piece at a time, as kscript shell runs it: each entry sees the variables, functions, types and
    /// imports of the ones before it. Each entry is checked together with the earlier ones (so a typed variable keeps its
    /// type, and a name that was never declared is an error before anything runs), then only the new entry runs.
    /// <code>
    /// var session = new ScriptSession(new Interpreter(host), "shell.kscript");
    /// session.Run("$price = 4");
    /// session.Run("$price * 2").Value; // 8
    /// </code>
    /// </summary>
    public sealed class ScriptSession
    {
        private readonly Interpreter interpreter;
        private readonly string path;
        private readonly System.Text.StringBuilder history = new System.Text.StringBuilder();
        private Scope globals;
        private Scope packaged;
        private readonly HashSet<KScriptPackage> sourced = new HashSet<KScriptPackage>();

        /// <param name="interpreter">The interpreter every entry runs in.</param>
        /// <param name="path">
        /// The file the entries count as being written in: it names them in errors and anchors relative paths, such as
        /// an import's. It should end in .kscript; it need not exist.
        /// </param>
        public ScriptSession(Interpreter interpreter, string path)
        {
            this.interpreter = interpreter ?? throw new ArgumentNullException(nameof(interpreter));
            this.path = Path.GetFullPath(path ?? throw new ArgumentNullException(nameof(path)));
        }

        /// <summary>The full path of the file the entries count as being written in.</summary>
        public string ScriptPath => path;

        /// <summary>The entries that were run so far, one after another, as one script.</summary>
        public string Source => history.ToString();

        /// <summary>The names declared so far (variables without their $, functions, types), for completion.</summary>
        public IEnumerable<string> Names => (globals?.OwnVariables.Select(v => v.Key) ?? Enumerable.Empty<string>())
            .Concat(globals?.OwnFunctions.Select(v => v.Key) ?? Enumerable.Empty<string>())
            .Concat(packaged?.OwnVariables.Select(v => v.Key) ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal);

        /// <summary>
        /// Checks and runs one entry. Throws a <see cref="KScriptException"/> for a mistake, with its line counted from the
        /// entry's first line. An entry with a mistake the check finds is forgotten; one that fails while it runs is kept,
        /// as what it did before the error stays done.
        /// </summary>
        public SessionResult Run(string code)
        {
            if (code == null) throw new ArgumentNullException(nameof(code));
            code = code.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
            if (code.Trim().Length == 0) return SessionResult.Nothing;

            string before = history.ToString();
            string separator = before.Length == 0 ? string.Empty : "\n";
            int start = before.Length + separator.Length;
            // The lines of the earlier entries, which an error's line leaves out.
            int linesBefore = before.Length == 0 ? 0 : before.Count(c => c == '\n') + 1;
            Module module;
            try
            {
                module = interpreter.LoadText(before + separator + code, path);
            }
            catch (Exception ex)
            {
                throw FromEntry(ex);
            }

            // It passed the check, so it is part of the session from now on, whatever happens while it runs.
            history.Append(separator).Append(code);

            try
            {
                return interpreter.OnRunThread(() => RunEntry(module, start));
            }
            catch (ExitSignal exit)
            {
                return new SessionResult { ExitCode = exit.Code };
            }
            catch (ControlSignal signal) when (signal is BreakSignal or ContinueSignal)
            {
                throw FromEntry(Interpreter.OutsideLoop(signal, module));
            }
            catch (ControlSignal)
            {
                throw new KScriptException("return goes inside a function: the shell has nothing to return to.", ErrorTypes.Syntax);
            }
            catch (Exception ex)
            {
                throw FromEntry(ex);
            }
            finally
            {
                interpreter.Host.FlushLogs();
            }

            KScriptException FromEntry(Exception ex) => Relocate(Interpreter.Wrap(ex), linesBefore);
        }

        /// <summary>Runs the nodes of the newest entry (those from <paramref name="start"/> on) in the session's scope.</summary>
        private SessionResult RunEntry(Module module, int start)
        {
            Prepare(module);
            List<MarkupNode> nodes = module.Root.Children.Where(n => n.Span.Start >= start).ToList();
            MarkupElement last = nodes.OfType<MarkupElement>().LastOrDefault();
            DecodedText expression = last != null ? Expression(module, last) : null;
            if (expression != null) nodes = nodes.TakeWhile(n => n != last).ToList();
            // Imports first, then what is declared (so a line may call a function the entry declares further down), then
            // each statement by itself: a statement that fails leaves what the ones before it did in the session.
            bool Import(MarkupNode n) => n is MarkupElement { Name: "import" };
            bool Declares(MarkupNode n) => n is MarkupElement d && (interpreter.IsFunctionDeclaration(module, d) || interpreter.IsTypeDeclaration(module, d) || Interpreter.IsExtension(module, d));
            List<MarkupNode> first = nodes.Where(Import).Concat(nodes.Where(n => !Import(n) && Declares(n))).ToList();
            if (first.Count > 0) interpreter.ExecuteNodes(first, globals, module);
            foreach (MarkupNode node in nodes.Where(n => n is MarkupElement && !first.Contains(n)))
                interpreter.ExecuteNodes(new[] { node }, globals, module);
            if (expression == null) return SessionResult.Nothing;
            try
            {
                return new SessionResult { HasValue = true, Value = interpreter.EvaluateText(expression, globals, module) };
            }
            catch (KScriptException ex)
            {
                throw Interpreter.WithLocation(ex, module);
            }
        }

        /// <summary>The text of a line that is one expression (not an assignment, nor a call that runs a statement), else null.</summary>
        private DecodedText Expression(Module module, MarkupElement e)
        {
            if (e.Name != "do" || module.DefinitionOf(e)?.Package is not CorePackage) return null;
            DecodedText text = interpreter.ContentOf(module, e);
            if (text == null || text.Value.Trim().Length == 0) return null;
            ParseResult parsed = interpreter.GetParse(module, text, Interpreter.ParseMode.Statements);
            if (parsed.Errors.Count > 0 || parsed.Nodes.Count != 1 || parsed.Nodes[0] is AssignmentNode) return null;
            return interpreter.StatementElement(parsed.Nodes[0], text, globals, module) == null ? text : null;
        }

        /// <summary>Gives the entry's module the session's scope, and the session the packages and values the entry brought in.</summary>
        private void Prepare(Module module)
        {
            if (globals == null)
            {
                ConfigValue.PrepareProject(interpreter.Host, module.Directory);
                module.ProjectExtensions = interpreter.ProjectExtensionsFor(module);
                packaged = new Scope(module.ProjectExtensions?.NativeScope);
                globals = new Scope(packaged);
            }
            else
            {
                module.ProjectExtensions = interpreter.ProjectExtensionsFor(module);
            }
            module.Globals = globals;
            module.HasRun = true;
            foreach (KScriptPackage package in module.Packages.ToList())
            {
                if (sourced.Add(package)) interpreter.DeclarePackageSources(module, package, packaged);
            }
            foreach (VariableDefinition v in module.Variables.Values)
            {
                if (!globals.HasOwn(v.Name)) globals.Declare(v.Name, v.Value(interpreter, module));
            }
        }

        /// <summary>The error with its line counted from the entry's first line, when it is in the session's own text.</summary>
        private KScriptException Relocate(KScriptException ex, int linesBefore)
        {
            if (ex.File != null && string.Equals(Path.GetFullPath(ex.File), path, StringComparison.Ordinal) && ex.Line > linesBefore)
                ex.Line -= linesBefore;
            return ex;
        }
    }
}
