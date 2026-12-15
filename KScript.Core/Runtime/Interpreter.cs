using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using KScript.Metadata;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// Loads and runs KScript 2 scripts. Loading parses the script, resolves its imports and checks every element,
    /// attribute and expression, so mistakes are reported before anything runs. Running executes the elements.
    /// <code>
    /// var interpreter = new Interpreter(KScriptHost.Console());
    /// int exitCode = interpreter.Run(interpreter.Load("hello.ks.xml"));
    /// </code>
    /// </summary>
    public sealed partial class Interpreter
    {
        private readonly Dictionary<string, Module> modulesByPath = new Dictionary<string, Module>(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly HashSet<string> loading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Thread> spawned = new List<Thread>();

        /// <summary>Whether a function was ever spawned in this run, which may then read the script's variables at any time.</summary>
        internal bool HasSpawned
        {
            get { lock (spawned) return spawned.Count > 0; }
        }

        /// <summary>
        /// How many calls compiled code has made of what a variable holds (see FastBlocks.CompileValueCall): typed code
        /// that kept what a lambda's closure held looks again when this has moved. Only ever compared for being the same.
        /// </summary>
        internal int ValueCalls;
        // How deep calls are on each thread. The box this thread last used is kept at hand (see Depth).
        private readonly ThreadLocal<CallDepth> callDepth = new ThreadLocal<CallDepth>(() => new CallDepth());
        private static int interpreters;
        private readonly int id = Interlocked.Increment(ref interpreters);
        [ThreadStatic] private static int depthOwner;
        [ThreadStatic] private static CallDepth depthBox;
        // The call stack kscript debug shows. Kept only on the thread that runs the script, and only with a debugger.
        // Made when first used (only with a debugger): every request a server answers makes an interpreter.
        private ThreadLocal<Debugging.DebugStack> debugStackLocal;
        private ThreadLocal<Debugging.DebugStack> debugStack => LazyInitializer.EnsureInitialized(ref debugStackLocal);
        private DateTime started = DateTime.UtcNow;
        // Counted by compiled code too (FastBlocks.Trees), which checks stepStop itself and calls StepCheck.
        internal long steps;
        // The step the next check is due at: every 1024th, and the first one past Options.MaxSteps.
        internal long stepStop;

        /// <summary>For tests: number functions stay typed, without the native tier (see FastBlocks.Native).</summary>
        internal bool NoNative;

        // The step the next look at the clock and at cancellation is due at.
        private long stepDue = 1024;
        // The last step Options.MaxSteps allows, as StepCheck last read it.
        internal long stepLimit = long.MaxValue;

        public Interpreter(KScriptHost host = null, PackageRegistry packages = null, InterpreterOptions options = null)
        {
            Host = host ?? KScriptHost.Console();
            Packages = packages ?? PackageRegistry.Default;
            Options = options ?? new InterpreterOptions();
        }

        public KScriptHost Host { get; }
        public PackageRegistry Packages { get; }
        public InterpreterOptions Options { get; }

        #region Loading

        /// <summary>Loads and checks a script file. Throws <see cref="KScriptException"/> (with a line and column) for any mistake.</summary>
        /// <summary>Every script loaded so far, imports included, such as what kscript compile embeds.</summary>
        public IEnumerable<Module> LoadedModules => modulesByPath.Values;

        /// <summary>
        /// The first script this interpreter made: the one that was run, before any it imports. Without a kscript.json,
        /// its folder is the project folder for every file it imports too.
        /// </summary>
        public Module EntryModule { get; internal set; }

        public Module Load(string path)
        {
            string full = System.IO.Path.GetFullPath(path);
            if (!File.Exists(full)) throw new KScriptException($"There is no script at {path}.", ErrorTypes.FileNotFound) { File = full };
            Timing.TimingFrame reading = Timing.Timings.Phase("read", full);
            string text;
            try
            {
                text = File.ReadAllText(full);
            }
            finally
            {
                reading?.Leave();
            }
            if (Options.Scripts?.Get(full, text) is Dependencies.ScriptCache.Entry parsed) return LoadParsed(parsed.Source, parsed.Document, full, parsed);
            Module module = LoadText(text, full);
            Options.Scripts?.Add(full, text, module);
            return module;
        }

        /// <summary>Loads and checks a script from text. <paramref name="path"/> names it in errors and anchors relative paths.</summary>
        public Module LoadText(string text, string path = null)
        {
            var source = new SourceText(text);
            Timing.TimingFrame parsing = Timing.Timings.Phase("parse", path);
            MarkupDocument document;
            try
            {
                document = MarkupParser.Parse(source, DocumentKind.Script, path);
            }
            finally
            {
                parsing?.Leave();
            }
            return LoadParsed(source, document, path, null);
        }

        /// <summary>Makes, checks and keeps a module from a parsed script; <paramref name="shared"/> gives the caches of an earlier parse of it.</summary>
        private Module LoadParsed(SourceText source, MarkupDocument document, string path, Dependencies.ScriptCache.Entry shared)
        {
            var module = new Module(this, path, source, document);
            if (shared != null)
            {
                module.ParseCache = shared.ParseCache;
                module.TemplateCache = shared.TemplateCache;
                module.OldSpellingCache = shared.OldSpellingCache;
                module.ContentCache = shared.ContentCache;
            }
            Dependencies.DependencyTrace.Loaded(module);
            if (module.Path != null) loading.Add(module.Path);
            try
            {
                Diagnostic syntax = document.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
                if (syntax != null) throw Located(new KScriptException(syntax.Message, ErrorTypes.Syntax), module, syntax.Span.Start);

                List<MarkupElement> roots = document.RootElements.ToList();
                if (roots.Count == 0)
                    throw Located(new KScriptException($"The script is empty. A script starts with <kscript> and ends with </kscript>.", ErrorTypes.Syntax), module, 0);
                if (roots.Count > 1)
                    throw Located(new KScriptException($"A script has one root element, but this one has <{roots[0].Name}> and then <{roots[1].Name}>. Put everything inside <kscript>.", ErrorTypes.Syntax), module, roots[1].Span.Start);

                MarkupElement root = roots[0];
                module.Root = root;
                if (root.Name.StartsWith("KScript.", StringComparison.Ordinal))
                {
                    module.IsPackageRoot = true;
                    module.MainElement = root;
                }
                else if (root.ChildElements.Where(e => char.IsUpper(e.Name[0])).Take(2).ToList() is { Count: 1 } things)
                {
                    module.MainElement = things[0];
                }
                else if (root.Name != "kscript")
                {
                    throw Located(new KScriptException($"A script starts with <kscript>, not <{root.Name}>.", ErrorTypes.Syntax), module, root.Span.Start);
                }

                Timing.TimingFrame timing = Timing.Timings.Phase("imports", path);
                try
                {
                    ResolveImports(module);
                }
                finally
                {
                    timing?.Leave();
                }
                timing = Timing.Timings.Phase("check", path);
                try
                {
                    if (shared is not { Checked: true }) CheckElement(module, root, isRoot: true);
                    CheckStrict(module);
                    if (shared != null) shared.Checked = true;
                }
                finally
                {
                    timing?.Leave();
                }
                if (module.Path != null) modulesByPath[module.Path] = module;
                return module;
            }
            finally
            {
                if (module.Path != null) loading.Remove(module.Path);
            }
        }

        /// <summary>
        /// <c>strict</c> goes at the top of the script, before anything but imports. A strict script (it says so, or its
        /// project does) doesn't run with a type error: it stops here, at the first one, before any of it runs.
        /// </summary>
        private static void CheckStrict(Module module)
        {
            foreach (MarkupElement e in module.Document.DescendantElements().Where(e => e.Name == StrictTypes.Element))
            {
                bool topLevel = e.Parent == module.Root;
                bool first = topLevel && module.Root.ChildElements.TakeWhile(c => c != e).All(c => c.Name is "import" or StrictTypes.Element);
                if (first) continue;
                string message = module.IsCode
                    ? "strict goes at the top of the file, before anything but imports."
                    : "<strict /> goes at the top of <kscript>, before anything but <import>.";
                throw Located(new KScriptException(message, ErrorTypes.Syntax), module, e.Span.Start);
            }
            IReadOnlyList<StrictProblem> problems = StrictTypes.Problems(module);
            if (problems.Count > 0)
                throw Located(new KScriptException(StrictTypes.Describe(problems), ErrorTypes.Type), module, problems[0].Offset);
        }

        /// <summary>Gives a module a package (and the packages it needs). With an alias, its commands are reached as <c>@alias.name</c>.</summary>
        private KeyValuePair<string, string>[] processEnvironment;

        /// <summary>
        /// The process's environment variables, for $env. Each module has its own $env, and a request makes a module
        /// for every page, layout and component: a short-lived interpreter reads the environment once for them all.
        /// </summary>
        internal IReadOnlyList<KeyValuePair<string, string>> ProcessEnvironment()
        {
            if (processEnvironment != null) return processEnvironment;
            var all = new List<KeyValuePair<string, string>>();
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) all.Add(new((string)e.Key, (string)e.Value));
            var read = all.ToArray();
            if (Options.ShortLived) processEnvironment = read;
            return read;
        }

        private void AddPackage(Module module, KScriptPackage package, string alias)
        {
            if (alias != null)
            {
                module.Aliases[alias] = new ImportNamespace(alias, package);
            }
            if (Options.DeferCoreBindings && module.packages.Count == 0 && alias == null && package is CorePackage core && core.ScriptRequirements.Count == 0)
            {
                module.packages.Add(core);
                module.UnqualifiedCommandPackages.Add(core);
                module.Tables = core.ScriptTables;
                if (module.HasRun && module.Globals?.Parent is Scope ready) DeclarePackageSources(module, core, ready);
                return;
            }
            if (!module.packages.Contains(package))
            {
                module.Tables.PrepareForImport();
                module.packages.Add(package);
                foreach (string required in package.Requires)
                {
                    KScriptPackage dependency = Packages.Get(required) ?? throw new KScriptException($"{package.Name} needs {required}, which isn't installed.", ErrorTypes.Import);
                    AddPackage(module, dependency, null);
                }
                module.Tables = module.Tables.With(package, commands: false);
                // A module made for a page is already running: the package's scripts go in at once, below its globals.
                if (module.HasRun && module.Globals?.Parent is Scope packaged) DeclarePackageSources(module, package, packaged);
            }
            if ((alias == null || package == Packages.Core) && module.UnqualifiedCommandPackages.Add(package))
            {
                module.Tables = module.Tables.With(package, commands: true);
            }
        }

        private void ResolveImports(Module module)
        {
            void Add(KScriptPackage package, string alias) => AddPackage(module, package, alias);

            Add(Packages.Core, null);
            // A package's own scripts import what they use. The project's packages would make them import each
            // other: KScript.Data's Timestamps loading KScript.Auth's User, which extends Timestamps.
            foreach (string name in PackageSource.IsSource(module.Path) ? Enumerable.Empty<string>() : Options.DefaultPackages)
            {
                Add(GetPackage(name, module, null), null);
            }

            // In an XML file, <KScript.Window> (as the root or anywhere) brings in the package that defines Window. A
            // .kscript file never has one: its packages are named only by import.
            foreach (MarkupElement e in module.Document.DescendantElements().Where(e => e.Name.StartsWith("KScript.", StringComparison.Ordinal)))
            {
                string bare = e.Name.Substring(8);
                KScriptPackage owner = Packages.LoadAll().FirstOrDefault(p => p.Elements.ContainsKey(bare));
                if (owner == null)
                {
                    throw Located(new KScriptException(Wording.Of($"No KScript package has an element called <{bare}>, so <{e.Name}> can't be used.") + SuggestElement(bare, Packages.LoadAll().SelectMany(p => p.Elements.Keys)), ErrorTypes.Import), module, e.NameSpan.Start);
                }
                Add(owner, null);
            }

            foreach (MarkupElement import in module.Root.ChildElements.Where(e => e.Name == "import"))
            {
                string packageName = import.GetAttributeValue("package");
                string alias = import.GetAttributeValue("as");
                if (alias != null && (alias.Length == 0 || !Lexer.IsIdentStart(alias[0]) || !alias.All(Lexer.IsIdentChar)))
                {
                    throw Located(new KScriptException($"as=\"{alias}\" isn't a name. Use letters, digits and _, such as as=\"math\".", ErrorTypes.Import), module, import.GetAttribute("as").Span.Start);
                }
                if (packageName != null)
                {
                    Add(GetPackage(packageName, module, import), alias);
                    continue;
                }
                string src = import.GetAttributeValue("path");
                if (src == null) continue; // reported by the attribute check
                Module imported = LoadImport(src, module, import);
                module.ScriptImports[import] = imported;
                if (alias != null) module.Aliases[alias] = new ImportNamespace(alias, imported);
            }

            // <import> only works at the top of a script, where it is resolved before anything runs.
            foreach (MarkupElement misplaced in module.Document.DescendantElements().Where(e => e.Name == "import" && e.Parent != module.Root))
            {
                string message = module.Document.Syntax == SourceSyntax.Code
                    ? "import goes at the top level of the file, not inside a block, before anything that uses it."
                    : "<import> must be a direct child of <kscript>, before anything that uses it.";
                throw Located(new KScriptException(message, ErrorTypes.Import), module, misplaced.Span.Start);
            }
        }

        /// <summary>
        /// Creates a module for a document that isn't a script, such as a web page. It has KScript.Core and the
        /// default packages; <see cref="ImportPackage"/> and <see cref="ImportScript"/> add more. Its expressions
        /// are evaluated with <see cref="EvaluateText"/>, <see cref="ExecuteStatements"/> and <see cref="Interpolate"/>.
        /// </summary>
        public Module CreateModule(string path, IEnumerable<string> packages = null)
        {
            var source = new SourceText(string.Empty);
            var module = new Module(this, path, source, MarkupParser.Parse(source, DocumentKind.Page)) { HasRun = true };
            ConfigValue.PrepareProject(Host, module.Directory);
            module.ProjectExtensions = ProjectExtensionsFor(module);
            module.Globals = new Scope(new Scope(module.ProjectExtensions?.NativeScope));
            AddPackage(module, Packages.Core, null);
            foreach (string name in Options.DefaultPackages.Concat(packages ?? Enumerable.Empty<string>()))
            {
                AddPackage(module, GetPackage(name, module, null), null);
            }
            return module;
        }

        /// <summary>Adds a package to a module, as <c>&lt;import package="..." as="..." /&gt;</c> does.</summary>
        public void ImportPackage(Module module, string packageName, string alias = null)
        {
            CheckAlias(alias);
            AddPackage(module, GetPackage(packageName, module, null), alias);
        }

        /// <summary>
        /// Loads and runs a script (once) and gives a module its exports, as <c>&lt;import path="..." /&gt;</c> does:
        /// all of them, the comma separated <paramref name="names"/>, or under <paramref name="alias"/>.
        /// </summary>
        public void ImportScript(Module module, string path, Scope scope, string alias = null, string names = null)
        {
            CheckAlias(alias);
            string full = System.IO.Path.GetFullPath(path);
            if (!modulesByPath.TryGetValue(full, out Module imported))
            {
                if (!File.Exists(full)) throw new KScriptException($"There is no script at {path}.", ErrorTypes.FileNotFound) { File = full };
                imported = Load(full);
            }
            RunModule(imported);
            Extensions.Import(module, imported);
            if (alias != null)
            {
                module.Aliases[alias] = new ImportNamespace(alias, imported);
                return;
            }
            DeclareExports(imported, names, scope);
        }

        private static void CheckAlias(string alias)
        {
            if (alias != null && (alias.Length == 0 || !Lexer.IsIdentStart(alias[0]) || !alias.All(Lexer.IsIdentChar)))
                throw new KScriptException($"as=\"{alias}\" isn't a name. Use letters, digits and _, such as as=\"math\".", ErrorTypes.Import);
        }

        private KScriptPackage GetPackage(string name, Module module, MarkupElement import)
        {
            KScriptPackage package = Packages.Get(name);
            if (package != null) return package;
            int at = import?.GetAttribute("package")?.Value?.SourceSpan.Start ?? 0;
            if (Packages.IsKnown(name))
            {
                throw Located(new KScriptException($"{PackageRegistry.Normalise(name)} isn't installed in this copy of kscript.", ErrorTypes.Import), module, at);
            }
            string close = Spelling.Closest(PackageRegistry.Normalise(name), Packages.Names);
            throw Located(new KScriptException($"There is no package called {name}." + (close != null ? $" Did you mean {close}?" : string.Empty)
                + $" Packages: {string.Join(", ", Packages.Names.Where(n => n != "KScript.Core"))}.", ErrorTypes.Import), module, at);
        }

        private Module LoadImport(string src, Module from, MarkupElement import)
        {
            string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(from.Directory, src));
            int at = import.GetAttribute("path").Value?.SourceSpan.Start ?? import.Span.Start;
            if (loading.Contains(full))
                throw Located(new KScriptException($"{src} imports this script back (directly or through other scripts). Imports can't go round in a circle.", ErrorTypes.Import), from, at);
            if (modulesByPath.TryGetValue(full, out Module cached)) return cached;
            if (!File.Exists(full))
                throw Located(new KScriptException($"There is no script at {src} (looked for {full}).", ErrorTypes.FileNotFound), from, at);
            if (!full.EndsWith(".kscript", StringComparison.OrdinalIgnoreCase) && !full.EndsWith(".ks.xml", StringComparison.OrdinalIgnoreCase))
                throw Located(new KScriptException($"{src} isn't a script, so it can't be imported. A script is a .kscript or .ks.xml file.", ErrorTypes.Import), from, at);
            return Load(full);
        }

        #endregion

        #region Checking

        private static Wording SuggestElement(string name, IEnumerable<string> names)
        {
            string close = Spelling.Closest(name, names);
            return close != null ? Wording.Of($" Did you mean <{close}>?") : null;
        }

        /// <summary>Finds an element's definition, or explains why it can't be used here.</summary>
        internal ElementDefinition ResolveElement(Module module, MarkupElement e)
        {
            if (module.Resolved.TryGetValue(e, out ElementDefinition known)) return known;

            string name = e.Name.StartsWith("KScript.", StringComparison.Ordinal) ? e.Name.Substring(8) : e.Name;
            if (module.Elements.TryGetValue(name, out ElementDefinition def))
            {
                module.Resolved[e] = def;
                return def;
            }

            if (Retired.RenamedElement(name) is RetiredInfo renamed)
                throw Located(new KScriptException(Wording.Prose(renamed.Message(module.ElementHint(name))), ErrorTypes.Retired), module, e.NameSpan.Start);
            if (Retired.Elements.TryGetValue(name, out RetiredInfo retired))
                throw Located(new KScriptException(Wording.Prose(retired.Message($"<{name}>")), ErrorTypes.Retired), module, e.NameSpan.Start);

            KScriptPackage owner = Packages.FindElement(name, module.Packages).FirstOrDefault();
            if (owner != null)
                throw Located(new KScriptException($"{module.ElementHint(name)} is part of {owner.Name}. Add {module.ImportHint(owner.Name)} at the top of the script.", ErrorTypes.Import), module, e.NameSpan.Start);

            // NoteCard(note: $note): a component drawn as an element. Whether the name is one is known when it runs.
            if (ComponentElements.MayBeComponent(module, name))
                return module.Resolved[e] = componentElement ??= new ElementDefinition(ComponentElements.Info, ComponentElements.Run, Packages.Get("KScript.Core"));

            throw Located(new KScriptException(UnknownElement(module, name), ErrorTypes.Syntax), module, e.NameSpan.Start);
        }

        private ElementDefinition componentElement;

        internal Wording UnknownElement(Module module, string name) =>
            Wording.Of($"Unknown element <{name}>.") + SuggestElement(name, module.Elements.Keys);

        /// <summary>Checks an element, its attributes, its expressions and (for statement blocks) its children.</summary>
        private void CheckElement(Module module, MarkupElement e, bool isRoot = false)
        {
            if (isRoot && !module.IsPackageRoot)
            {
                foreach (MarkupAttribute a in e.Attributes)
                {
                    if (Retired.Attributes.TryGetValue(a.Name, out RetiredInfo r))
                        throw Located(new KScriptException(Wording.Prose(r.Message($"{a.Name}=\"...\"")), ErrorTypes.Retired), module, a.NameSpan.Start);
                    throw Located(new KScriptException($"<kscript> has no attributes, but this one has {a.Name}=\"...\".", ErrorTypes.Syntax), module, a.NameSpan.Start);
                }
                CheckStatements(module, e);
                return;
            }

            ElementDefinition def = ResolveElement(module, e);
            ElementInfo info = def.Info;

            if ((info.Context & ElementContext.Script) == 0 && def.Handler == null)
                throw Located(new KScriptException($"<{info.Name}> only works in web pages served by kscript serve, not in scripts.", ErrorTypes.Syntax), module, e.NameSpan.Start);

            NormaliseArguments(module, e, info);
            CheckAttributes(module, e, info);

            CheckElementParent(module, e, info);

            if (def.OwnsContent) return;

            CheckElementContent(module, e, info);
        }

        private void CheckElementParent(Module module, MarkupElement e, ElementInfo info)
        {
            if (info.MustBeInside != null && info.MustBeInside.Count > 0 && !(info.Name == "catch"
                ? e.Parent != null && info.MustBeInside.Contains(BareName(e.Parent.Name))
                : e.Ancestors().Any(a => info.MustBeInside.Contains(BareName(a.Name))
                    || (info.Name == "return" && a.Name == "catch" && a.Parent?.Name is "type" or "model")
                    || (info.MustBeInside.Contains("fn") && module.Elements.TryGetValue(BareName(a.Name), out ElementDefinition outer) && outer.Info.IsFunctionBody))))
                throw Located(new KScriptException(ContentRules.MustBeInside(info.Name, info.MustBeInside.ToList()), ErrorTypes.Syntax), module, e.NameSpan.Start);
        }

        private void CheckElementContent(Module module, MarkupElement e, ElementInfo info)
        {
            DecodedText content = ContentOf(module, e);
            switch (info.Content)
            {
                case ContentKind.Statements:
                    CheckStatements(module, e);
                    break;

                case ContentKind.Markup:
                    // Output markup (for example a window's controls): only the KScript elements in it are checked.
                    foreach (MarkupElement child in e.ChildElements)
                    {
                        if (module.Elements.ContainsKey(BareName(child.Name))) CheckElement(module, child);
                    }
                    break;

                case ContentKind.Empty:
                    if (e.ChildElements.Any() || (content != null && content.Value.Trim().Length > 0))
                        throw Located(new KScriptException(ContentRules.NoContent(info.Name), ErrorTypes.Syntax), module,
                            module.IsCode ? ContentRules.OpeningBrace(module.Source?.Text, e) ?? e.ContentSpan.Start : e.ContentSpan.Start);
                    break;

                default:
                    MarkupElement inner = e.ChildElements.FirstOrDefault();
                    if (inner != null)
                        throw Located(new KScriptException($"<{info.Name}> can only hold text, not <{inner.Name}>.", ErrorTypes.Syntax), module, inner.Span.Start);
                    if (content == null) break;
                    if (info.Content == ContentKind.Template)
                    {
                        // <echo format="json">{ "a": 1 }</echo> is JSON written out, used as it is.
                        bool literalJson = e.GetAttributeValue("format")?.Trim() == "json" && JsonText.IsValid(content.Value);
                        if (!literalJson) GetTemplate(module, content, bareReferences: true, check: true, info.LiteralText,
                            quoted: e.ContentSpan.Start < module.Source.Length && module.Source.Text[e.ContentSpan.Start] == '"');
                    }
                    else if (info.Content == ContentKind.AssignmentStatements
                        || (info.Content == ContentKind.Expression && e.GetAttribute("name") == null && info.GetAttribute("name") != null))
                    {
                        GetParse(module, content, ParseMode.Statements, check: true);
                    }
                    else if (info.Content == ContentKind.Expression && content.Value.Trim().Length > 0)
                    {
                        GetParse(module, content, ParseMode.Expression, check: true);
                    }
                    break;
            }
        }

        /// <summary>Reads .kscript arguments by the one rule (see <see cref="CodeArguments"/>): quotes are strings, the rest is code.</summary>
        internal void NormaliseArguments(Module module, MarkupElement e, ElementInfo info)
        {
            if (e.Attributes.Count == 0) return;
            CodeArguments.Normalise(e, info);
            foreach (MarkupAttribute a in e.Attributes)
            {
                if (a.FormError != null) throw Located(new KScriptException(a.FormError, ErrorTypes.Syntax), module, a.Span.Start);
            }
        }

        private static string BareName(string name) => name.StartsWith("KScript.", StringComparison.Ordinal) ? name.Substring(8) : name;

        private void CheckStatements(Module module, MarkupElement parent)
        {
            ElementInfo holder = ContentRules.StepsHolder(parent, name => module.Elements.TryGetValue(name, out ElementDefinition held) ? held.Info : null);
            foreach (MarkupNode node in parent.Children)
            {
                if (node is MarkupElement child)
                {
                    CheckElement(module, child);
                    if (!ContentRules.Fits(holder, module.Elements.TryGetValue(BareName(child.Name), out ElementDefinition step) ? step.Info : null))
                        throw Located(new KScriptException(ContentRules.OnlySteps(holder, module.Elements.Values.Select(d => d.Info)), ErrorTypes.Syntax), module, child.Span.Start);
                }
                else if (node is MarkupText text && !text.IsWhitespace)
                {
                    string shown = text.Value.Trim();
                    if (shown.Length > 40) shown = shown.Substring(0, 40) + "…";
                    throw Located(new KScriptException($"Text can't go directly inside <{parent.Name}>: '{shown}'. To print it, put it in <echo>.", ErrorTypes.Syntax), module, text.Content.SourceSpan.Start);
                }
            }
        }

        private void CheckAttributes(Module module, MarkupElement e, ElementInfo info)
        {
            if (module.IsCode && BareName(info.Name) == "model" && OldSpellings.ModelOptionLines(e, module.Source.Text, info.GetAttribute) is { Lines.Count: > 0 } lines)
                throw Located(new KScriptException(OldSpellings.ModelOptionsInBrackets(e.GetAttributeValue("name")?.Trim(), lines.Options), ErrorTypes.Syntax), module, lines.Lines[0].NameSpan.Start);

            if (module.IsCode && OldSpellings.InParameters(e).FirstOrDefault() is OldSpelling parameter)
                throw Located(new KScriptException(parameter.Message, ErrorTypes.Syntax), module, parameter.Span.Start);

            foreach (MarkupAttribute a in e.Attributes)
            {
                AttributeInfo spec = info.GetAttribute(a.Name);
                if (module.IsCode && spec != null && OldSpellings.InArgument(e, a, spec, module.Source.Text).FirstOrDefault() is OldSpelling old)
                    throw Located(new KScriptException(old.Message, ErrorTypes.Syntax), module, old.Span.Start);
                if (spec == null)
                {
                    CheckExtraAttribute(module, info, a);
                    continue;
                }

                if (a.Value == null) continue;
                CheckAttributeValue(module, e, spec, a);
            }

            foreach (AttributeInfo required in info.Attributes.Where(x => x.Required))
            {
                if (e.GetAttribute(required.Name) != null) continue;
                if (required.SatisfiedByContent && ContentOf(module, e) is DecodedText t && t.Value.Trim().Length > 0) continue;
                throw Located(new KScriptException(Wording.Of($"<{info.Name}> needs a {required.Name} attribute: {Wording.Prose(required.Description)}") + (info.Example != null ? Wording.Of($" For example: {Wording.Snippet(info.Example.Split('\n')[0])}") : null), ErrorTypes.Syntax), module, e.NameSpan.Start);
            }
        }

        private void CheckExtraAttribute(Module module, ElementInfo info, MarkupAttribute a)
        {
            if (Retired.RenamedAttribute(info, a.Name) is RetiredInfo renamed)
                throw Located(new KScriptException(Wording.Prose(renamed.Message($"{module.ElementHint(info.Name)}: '{a.Name}'")), ErrorTypes.Retired), module, a.NameSpan.Start);
            if (info.AllowsExtraAttributes || a.Name.StartsWith("on-", StringComparison.Ordinal) && info.Content == ContentKind.Markup) return;
            if (Retired.Attributes.TryGetValue(a.Name, out RetiredInfo r))
                throw Located(new KScriptException(Wording.Prose(r.Message($"{a.Name}=\"...\"")), ErrorTypes.Retired), module, a.NameSpan.Start);
            string close = Spelling.Closest(a.Name, info.Attributes.Select(x => x.Name));
            Wording list = info.Attributes.Count == 0 ? Wording.Of($"<{info.Name}> has no attributes.") : Wording.Of($"Its attributes are: {string.Join(", ", info.Attributes.Select(x => x.Name))}.");
            throw Located(new KScriptException(Wording.Of($"<{info.Name}> has no attribute '{a.Name}'.") + (close != null ? $" Did you mean {close}?" : string.Empty) + " " + list, ErrorTypes.Syntax), module, a.NameSpan.Start);
        }

        private void CheckAttributeValue(Module module, MarkupElement e, AttributeInfo spec, MarkupAttribute a)
        {
            switch (spec.Kind)
            {
                case AttributeKind.Expression:
                    // A typed value may be raw text for its type (size="1920x1080"), read when it runs.
                    if ((a.Name == "value" || a.Name == "default") && e.GetAttribute("type") != null) break;
                    GetParse(module, a.Value, ParseMode.Expression, check: true);
                    break;
                case AttributeKind.ExpressionList:
                    GetParse(module, a.Value, ParseMode.List, check: true);
                    break;
                case AttributeKind.Template:
                    GetTemplate(module, a.Value, bareReferences: true, check: true, quoted: a.Quote == '"');
                    break;
                case AttributeKind.Enum:
                    if (spec.Options.Count > 0 && !spec.Options.Contains(a.Value.Value.Trim()) && !a.Value.Value.Contains('{'))
                        throw Located(new KScriptException($"{a.Name}=\"{a.Value.Value}\" isn't one of: {string.Join(", ", spec.Options)}.", ErrorTypes.Syntax), module, a.Value.SourceSpan.Start);
                    break;
                case AttributeKind.Bool:
                    if (Values.ParseBool(a.Value.Value) == null && !a.Value.Value.Contains('{'))
                        throw Located(new KScriptException($"{a.Name}=\"{a.Value.Value}\" should be true or false.", ErrorTypes.Syntax), module, a.Value.SourceSpan.Start);
                    break;
            }
        }

        #endregion

        #region Parsing helpers

        internal enum ParseMode { Expression, List, Statements }

        internal ParseResult GetParse(Module module, DecodedText text, ParseMode mode, bool check = false)
        {
            ParseResult result;
            lock (module.ParseCache)
            {
                if (!module.ParseCache.TryGetValue(text, out result))
                {
                    result = mode switch
                    {
                        ParseMode.List => ExpressionParser.ParseExpressionList(text.Value),
                        ParseMode.Statements => ExpressionParser.ParseStatements(text.Value),
                        _ => ExpressionParser.ParseExpression(text.Value),
                    };
                    module.ParseCache[text] = result;
                    if (module.IsCode && result.Success && OldSpellings.InExpression(result.Nodes, text.Value, codeFile: true).FirstOrDefault() is OldSpelling found)
                        module.OldSpellingCache[text] = found;
                }
            }
            RefuseOldSpelling(module, text);
            if (!result.Success)
            {
                SyntaxError error = result.Errors[0];
                throw Located(new KScriptException(error.Words, ErrorTypes.Syntax), module, text.ToSource(error.Span.Start));
            }
            return result;
        }

        /// <summary>
        /// A .kscript file written with an old spelling doesn't run: the error is the one kscript check gives, and
        /// kscript check --fix rewrites it.
        /// </summary>
        private void RefuseOldSpelling(Module module, DecodedText text)
        {
            if (!module.IsCode || module.OldSpellingCache.Count == 0) return;
            OldSpelling found;
            lock (module.ParseCache)
            {
                if (!module.OldSpellingCache.TryGetValue(text, out found)) return;
            }
            throw Located(new KScriptException(found.Message, ErrorTypes.Syntax), module, text.ToSource(found.Span.Start));
        }

        internal Template GetTemplate(Module module, DecodedText text, bool bareReferences, bool check = false, TextLiterals literals = TextLiterals.None, bool quoted = false)
        {
            Template template;
            lock (module.TemplateCache)
            {
                if (!module.TemplateCache.TryGetValue(text, out template))
                {
                    template = TemplateParser.Parse(text.Value, bareReferences, literals);
                    module.TemplateCache[text] = template;
                    if (module.IsCode && !template.Errors.Any() && OldSpellings.InExpression(template.Expressions.Select(s => s.Node), text.Value, codeFile: true).FirstOrDefault() is OldSpelling found)
                        module.OldSpellingCache[text] = found;
                }
            }
            if (module.IsCode && quoted && OldSpellings.InQuotedTemplate(template, text.Value).FirstOrDefault() is OldSpelling bare)
                throw Located(new KScriptException(bare.Message, ErrorTypes.Syntax), module, text.ToSource(bare.Span.Start));
            RefuseOldSpelling(module, text);
            SyntaxError error = template.FirstError;
            if (error != null)
            {
                throw Located(new KScriptException(error.Words, ErrorTypes.Syntax), module, text.ToSource(error.Span.Start));
            }
            return template;
        }

        /// <summary>The text inside an element (comments skipped), with positions mapped back to the document.</summary>
        private static readonly object NoContent = new object();

        internal DecodedText ContentOf(Module module, MarkupElement e)
        {
            // Read on every run of the element, so the element keeps its own copy and a loop body never takes the lock.
            if (e.ContentMemo is object memo) return memo as DecodedText;
            DecodedText content = ContentOfShared(module, e);
            e.ContentMemo = content ?? NoContent;
            return content;
        }

        private DecodedText ContentOfShared(Module module, MarkupElement e)
        {
            lock (module.ContentCache)
            {
                if (module.ContentCache.TryGetValue(e, out DecodedText cached)) return cached;
                List<MarkupText> texts = e.Children.OfType<MarkupText>().ToList();
                DecodedText result = null;
                if (texts.Count == 1)
                {
                    result = texts[0].Content;
                }
                else if (texts.Count > 1)
                {
                    var value = new System.Text.StringBuilder();
                    var map = new List<int>();
                    foreach (MarkupText t in texts)
                    {
                        for (int i = 0; i < t.Value.Length; i++) map.Add(t.Content.ToSource(i));
                        value.Append(t.Value);
                    }
                    map.Add(texts[^1].Content.ToSource(texts[^1].Value.Length));
                    result = new DecodedText(value.ToString(), map.ToArray());
                }
                module.ContentCache[e] = result;
                return result;
            }
        }

        #endregion

        #region Errors

        /// <summary>Fills in an error's file, line and column from a document offset (if it has none yet).</summary>
        /// <summary>Fills in an error's file, line and column from where it happened, if it doesn't have them yet.</summary>
        public static KScriptException WithLocation(KScriptException ex, Module module) => Located(ex, module, null);

        internal static KScriptException Located(KScriptException ex, Module module, int? offset)
        {
            ex.InFile(ex.OffsetModule ?? module);
            if (ex.HasLocation) return ex;
            // The error's own position (in the module it came from), or else this one.
            (Module owner, int? at) = ex.Offset != null ? (ex.OffsetModule ?? module, ex.Offset) : (module, offset);
            if (owner != null && at != null)
            {
                (int line, int column) = owner.PositionOf(at.Value);
                ex.Line = line;
                ex.Column = column;
                ex.File = owner.Path ?? owner.DisplayName;
            }
            return ex;
        }

        /// <summary>The path in the runtime's "Could not find a part of the path '...'".</summary>
        [GeneratedRegex(@"'(.+)'")]
        private static partial Regex MissingFolderPath { get; }

        /// <summary>Turns .NET exceptions from file, network and conversion code into KScript errors with a type a script can catch.</summary>
        internal static KScriptException Wrap(Exception ex) => ex switch
        {
            KScriptException k => k,
            // Sorting wraps a comparison's error ("Passwords can't be compared ..."): the error itself is the one to show.
            InvalidOperationException { InnerException: KScriptException inner } => inner,
            FileNotFoundException f => new KScriptException(f.FileName is { Length: > 0 } file ? $"There is no file at '{file}'." : f.Message, ErrorTypes.FileNotFound, f),
            DirectoryNotFoundException d => new KScriptException(MissingFolderPath.Match(d.Message) is { Success: true } part ? $"There is no file at '{part.Groups[1].Value}': a folder in that path doesn't exist." : d.Message, ErrorTypes.FileNotFound, d),
            UnauthorizedAccessException u => new KScriptException(u.Message, ErrorTypes.Access, u),
            IOException io => new KScriptException(io.Message, ErrorTypes.IO, io),
            HttpRequestException h => new KScriptException(h.Message, ErrorTypes.Network, h),
            TaskCanceledException t => new KScriptException("The request timed out.", ErrorTypes.Timeout, t),
            FormatException fe => new KScriptException(InternalErrors.Words(fe.Message), ErrorTypes.Format, fe),
            OverflowException o => new KScriptException(InternalErrors.Words(o.Message), ErrorTypes.Type, o),
            ArgumentException a => new KScriptException(InternalErrors.Words(a.Message), ErrorTypes.Argument, a),
            InvalidOperationException i => new KScriptException(InternalErrors.Words(i.Message), ErrorTypes.Root, i),
            PlatformNotSupportedException p => new KScriptException(InternalErrors.Words(p.Message), ErrorTypes.Platform, p),
            NotSupportedException n => new KScriptException(InternalErrors.Words(n.Message), ErrorTypes.Platform, n),
            // Not errors: they stop the run, and whoever started it takes them.
            ControlSignal or OperationCanceledException or ThreadInterruptedException => null,
            // kscript's own exceptions (a page's, a prompt's, a live block's) go on to the code that expects them.
            _ when ex.GetType().Namespace?.StartsWith("System", StringComparison.Ordinal) != true => null,
            _ => InternalErrors.From(ex),
        };

        #endregion

        #region Running

        /// <summary>Runs a loaded script and returns its exit code (0, or the code given to &lt;exit&gt;).</summary>
        public int Run(Module module)
        {
            Timing.TimingFrame timing = Timing.Timings.Phase("run", module.Path);
            try
            {
                return RunOnItsThread(module);
            }
            finally
            {
                timing?.Leave();
            }
        }

        private int RunOnItsThread(Module module) => OnRunThread(() => RunHere(module));

        /// <summary>
        /// Does <paramref name="work"/> on a script thread: one with a large stack, while this thread runs any work it hands
        /// back with <see cref="InvokeOnStartingThread"/>. Already on one, it is done here.
        /// </summary>
        internal T OnRunThread<T>(Func<T> work)
        {
            if (onRunThread) return work();

            // Scripts run on a thread with a large stack, so recursion reaches MaxCallDepth on every platform
            // (secondary threads get only 512 KB on macOS).
            T result = default;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo failure = null;
            // The thread that called Run waits for the script, running any work the script hands it with
            // InvokeOnStartingThread (desktop windows must live on the process's first thread on macOS).
            var queue = new System.Collections.Concurrent.BlockingCollection<Action>();
            var thread = new Thread(() =>
            {
                onRunThread = true;
                startingThread = queue;
                try { result = work(); }
                catch (Exception ex) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
                finally
                {
                    onRunThread = false;
                    startingThread = null;
                    queue.CompleteAdding();
                }
            }, RunStackSize);
            thread.Start();
            foreach (Action handed in queue.GetConsumingEnumerable()) handed();
            thread.Join();
            failure?.Throw();
            return result;
        }

        [ThreadStatic]
        private static System.Collections.Concurrent.BlockingCollection<Action> startingThread;

        /// <summary>
        /// Runs <paramref name="work"/> on the thread that called <see cref="Run"/> (in the kscript command, the
        /// process's main thread) and waits for it. Packages use it for work the operating system ties to that thread,
        /// such as desktop windows on macOS. Outside a run, or on that thread already, the work runs here.
        /// </summary>
        public void InvokeOnStartingThread(Action work)
        {
            var queue = startingThread;
            if (queue == null || queue.IsAddingCompleted)
            {
                work();
                return;
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo failure = null;
            using var done = new ManualResetEventSlim();
            queue.Add(() =>
            {
                try { work(); }
                catch (Exception ex) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
                finally { done.Set(); }
            });
            done.Wait();
            failure?.Throw();
        }

        private const int RunStackSize = 256 * 1024 * 1024;

        [ThreadStatic]
        private static bool onRunThread;

        private int RunHere(Module module)
        {
            bool debugging = Options.Debugger != null && debugStack.Value == null;
            if (debugging) debugStack.Value = new Debugging.DebugStack(module);
            try
            {
                RunModule(module);
                int code = RunEntryFunction(module);
                WaitForSpawned();
                return code;
            }
            catch (ExitSignal exit)
            {
                return exit.Code;
            }
            catch (ControlSignal signal) when (signal is BreakSignal or ContinueSignal)
            {
                throw OutsideLoop(signal, module);
            }
            finally
            {
                if (debugging) debugStack.Value = null;
                Host.FlushLogs();
            }
        }

        /// <summary>
        /// Calls the script's entry function (<c>fn main</c>, or <c>app.main_function</c> in kscript.json) once its
        /// top-level code has run. Only a function the script itself declares at its top level counts, and only for the
        /// script being run: an imported script's main never runs by itself. A <c>main(args)</c> with a parameter gets
        /// <c>$args</c>, and a whole number it returns is the exit code.
        /// </summary>
        private int RunEntryFunction(Module module)
        {
            string name = KScript.Projects.EntryScript.FunctionName(module.Directory);
            if (module.Globals == null || !module.Globals.HasOwnFunction(name) || !module.Globals.TryGetFunction(name, out object value, includeMethods: false)
                || value is not UserFunction fn || fn.Module != module || fn.Element.Parent != module.Root) return 0;
            if (fn.Parameters.Count(p => !p.HasDefault) > 1)
                throw Located(new KScriptException(KScript.Projects.EntryScript.TooManyParameters(name), ErrorTypes.Argument), module,
                    fn.Element.GetAttribute("name")?.Value?.SourceSpan.Start ?? fn.Element.Span.Start);
            object[] args = fn.Parameters.Count == 0 ? Array.Empty<object>() : new object[] { Host.Arguments.Cast<object>().ToList() };
            object result = Call(fn, args, null, module.Globals, module);
            return result is not bool && WholeNumbers.TryWhole(result, out System.Numerics.BigInteger code) && code >= int.MinValue && code <= int.MaxValue ? (int)code : 0;
        }

        /// <summary>The error for a break or continue that no loop took: a loop's body ends at the function it is in.</summary>
        internal static KScriptException OutsideLoop(ControlSignal signal, Module module)
        {
            string word = signal is BreakSignal ? "break" : "continue";
            return Located(new KScriptException(ContentRules.OutsideLoop(word), ErrorTypes.Syntax), signal.Module ?? module, signal.Offset);
        }

        /// <summary>Loads and runs a script file.</summary>
        public int RunFile(string path) => Run(Load(path));

        /// <summary>Loads and runs a script from text.</summary>
        public int RunText(string text, string path = null) => Run(LoadText(text, path));

        /// <summary>Runs a script once (imports run their script once, however many scripts import it).</summary>
        internal void RunModule(Module module)
        {
            if (module.HasRun || module.Running) return;
            module.Running = true;
            Timing.TimingFrame timing = Timing.Timings.Recorder?.Enter(Timing.TimingKind.Script, module.DisplayName, module.Path);
            try
            {
                ConfigValue.PrepareProject(Host, module.Directory);
                module.ProjectExtensions = ProjectExtensionsFor(module);
                // What the imported packages' own scripts declare sits between the natives and the script's
                // globals, so a script's own declaration of the same name wins.
                Scope packaged = new Scope(module.ProjectExtensions?.NativeScope);
                module.Globals = new Scope(packaged);
                foreach (KScriptPackage package in module.packages.ToList())
                {
                    DeclarePackageSources(module, package, packaged);
                }
                // Package variables ($env, $os, $config, $request) are made when the script first reads one (see
                // PackageVariable): making them all for every module was most of a small server request's time.

                if (module.IsPackageRoot)
                {
                    ExecuteElement(module.Root, module.Globals, module, null);
                }
                else
                {
                    ExecuteNodes(module.Root.Children, module.Globals, module);
                }
                CollectExports(module);
            }
            finally
            {
                timing?.Leave();
                module.Running = false;
                module.HasRun = true;
                ranModules.Add(module);
            }
        }

        /// <summary>The modules this interpreter has run, in the order each finished: a script after those it imports.</summary>
        private readonly List<Module> ranModules = new List<Module>();

        /// <summary>
        /// What a warm server worker runs again before each request (Kyle's rule: only <c>const</c> values are kept
        /// between requests). Each script's top-level statements run again in its globals, in the order the scripts
        /// first ran, so every <c>$name</c> is made fresh for the request. Imports, functions, constants, types and
        /// the like, and blocks such as <c>Routes</c>, were made once and stay.
        /// </summary>
        internal void RunPerRequestStatements()
        {
            foreach (Module module in ranModules)
            {
                List<MarkupNode> statements = module.PerRequestStatements ??= PerRequestStatements(module);
                if (statements.Count == 0) continue;
                try
                {
                    ExecuteNodes(statements, module.Globals, module);
                }
                catch (KScriptException ex)
                {
                    throw WithLocation(ex, module);
                }
            }
        }

        private static List<MarkupNode> PerRequestStatements(Module module)
        {
            var statements = new List<MarkupNode>();
            if (module.IsPackageRoot || module.PackageOrigin != null || module.Root == null) return statements;
            foreach (MarkupElement e in module.Root.ChildElements)
            {
                if (e.Name.Length == 0 || char.IsUpper(e.Name[0]) || e.Name is "import" or "extend" || Declarations.Contains(e.Name)) continue;
                if (e.Name == "let" && Values.ParseBool(e.GetAttributeValue("const")) == true) continue;
                statements.Add(e);
            }
            return statements;
        }

        /// <summary>
        /// Runs the scripts a package ships (once per interpreter) and declares what they export in
        /// <paramref name="scope"/>. A package's own script sees only the scripts listed before it that a project
        /// can't replace (Host extends Provider, which comes first), or it would import itself; a replaceable one is
        /// found in the project, where its copy may be.
        /// </summary>
        internal void DeclarePackageSources(Module module, KScriptPackage package, Scope scope)
        {
            IReadOnlyList<PackageSource> sources = Options.DeferCoreBindings ? package.ScriptSources : package.Sources;
            if (sources.Count == 0) return;
            List<string> modelFiles = ProjectModelFiles(module.Directory);
            // The project's own copy of a package script (kscript publish) is one of the package's scripts too.
            string self = module.Path != null ? System.IO.Path.GetFullPath(module.Path) : null;
            int own = sources.ToList().FindIndex(s => s.Path == module.Path || (self != null && s.ProjectCopy(modelFiles) == self));
            if (own < 0 && PackageSource.IsSource(module.Path) && module.Path.StartsWith(System.IO.Path.Combine(PackageSource.Root, package.Name), StringComparison.Ordinal)) return;
            foreach (PackageSource source in own < 0 ? sources : sources.Take(own).Where(s => !s.Replaceable))
            {
                string copy = source.ProjectCopy(modelFiles);
                if (!modulesByPath.TryGetValue(copy ?? source.Path, out Module imported))
                {
                    imported = copy != null ? Load(copy) : LoadText(source.Text, source.Path);
                }
                imported.PackageOrigin = source;
                RunModule(imported);
                foreach (string handle in source.Handles)
                {
                    if (imported.Exports.TryGetValue(handle, out object type) && type is RecordType record) record.IsHandle = true;
                }
                foreach (KeyValuePair<string, object> export in imported.Exports)
                {
                    if (export.Value is UserFunction)
                    {
                        if (!scope.TryGetFunction(export.Key, out object known, includeMethods: false) || !ReferenceEquals(known, export.Value))
                            scope.DeclareFunction(export.Key, export.Value);
                    }
                    else if (!scope.TryGet(export.Key, out object existing) || !ReferenceEquals(existing, export.Value))
                        scope.Declare(export.Key, export.Value);
                }
            }
        }

        /// <summary>The model files of the project a folder is in, read once per folder. Empty outside a project.</summary>
        private List<string> ProjectModelFiles(string directory)
        {
            if (directory == null) return new List<string>();
            lock (projectModelFiles)
            {
                if (projectModelFiles.TryGetValue(directory, out List<string> known)) return known;
            }
            List<string> files;
            try
            {
                files = KScript.Projects.ProjectConfig.FindAndLoad(directory)?.ModelFiles() ?? new List<string>();
            }
            catch (KScript.Projects.ProjectConfigException)
            {
                // A broken kscript.json is reported where the setting is read; it has no copies to find.
                files = new List<string>();
            }
            lock (projectModelFiles) projectModelFiles[directory] = files;
            return files;
        }

        private readonly Dictionary<string, List<string>> projectModelFiles = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        /// <summary>
        /// The kinds of thing a script declares by name at its top level, which scripts that import it see:
        /// functions, constants, enums and types. kscript make has a generator for each one.
        /// </summary>
        public static readonly IReadOnlyList<string> Declarations = new[] { "fn", "const", "enum", "type", "error", "model", "job", "event" };

        private void CollectExports(Module module)
        {
            if (module.IsPackageRoot) return;
            foreach (MarkupElement e in module.Root.ChildElements)
            {
                string name = e.GetAttributeValue("name")?.Trim().TrimStart('$');
                if (name == null) continue;
                bool export = Declarations.Contains(e.Name) || (e.Name == "let" && Values.ParseBool(e.GetAttributeValue("const")) == true);
                if (!export) continue;
                // fn run() is exported as a function; a const of the same name can't be exported beside it.
                if (e.Name == "fn" ? module.Globals.TryGetFunction(name, out object value, includeMethods: false) : module.Globals.TryGet(name, out value))
                    module.Exports[name] = value;
            }
        }

        internal void ImportScript(MarkupElement import, Scope scope, Module module)
        {
            if (!module.ScriptImports.TryGetValue(import, out Module imported)) return;
            RunModule(imported);
            Extensions.Import(module, imported);
            if (import.GetAttribute("as") != null) return;
            DeclareExports(imported, import.GetAttributeValue("names"), scope);
        }

        private static void DeclareExports(Module imported, string names, Scope scope)
        {
            IEnumerable<string> wanted = names == null ? imported.Exports.Keys : NameList.Names(names).Select(n => n.TrimStart('@', '$')).Where(n => n.Length > 0);
            foreach (string name in wanted)
            {
                if (!imported.Exports.TryGetValue(name, out object value))
                {
                    string close = Spelling.Closest(name, imported.Exports.Keys);
                    throw new KScriptException(Wording.Of($"{imported.DisplayName} doesn't export '{name}'.") + (close != null ? $" Did you mean {close}?" : string.Empty)
                        + Wording.Of($" Scripts export their top-level <fn> functions, <const> values, <enum>s, <type>s, <error>s, <model>s and <job>s."), ErrorTypes.Import);
                }
                // The same script imported twice (import "a" and import x from "a") gives the same things once.
                if (value is UserFunction)
                {
                    if (scope.TryGetFunction(name, out object known, includeMethods: false) && ReferenceEquals(known, value)) continue;
                    scope.DeclareFunction(name, value);
                    continue;
                }
                if (scope.TryGet(name, out object existing) && ReferenceEquals(existing, value)) continue;
                scope.Declare(name, value, isConst: value is not (ICallable or IDeclaredType) && imported.Globals.IsConst(name));
            }
        }

        /// <summary>Runs the elements inside an element, in a new child scope.</summary>
        public void ExecuteChildren(MarkupElement parent, Scope scope, Module module) => ExecuteNodes(parent.Children, scope, module);

        /// <summary>
        /// Runs a list of nodes. &lt;fn&gt; declarations are hoisted (so a function can be called before it is
        /// written), and &lt;if&gt;/&lt;elif&gt;/&lt;else&gt; chains are followed.
        /// </summary>
        public void ExecuteNodes(IReadOnlyList<MarkupNode> nodes, Scope scope, Module module)
        {
            if (ExecuteNodesSignalled(nodes, scope, module) is ControlSignal signal) throw signal;
        }

        /// <summary>
        /// A return, break or continue that has happened and not yet been taken. Throwing one costs far more than the
        /// statement does, so the statements that leave (and the if, loop and function bodies around them) hand it back
        /// this way; anything else that runs elements gets it thrown, as it always did (see <see cref="ExecuteElement"/>).
        /// </summary>
        [ThreadStatic]
        internal static ControlSignal Pending;

        /// <summary>
        /// A function's body: <see cref="ExecuteNodesSignalled"/> with a scratch scope, except that a return from a
        /// compiled body may come back as its value in <paramref name="returned"/>, with null for the signal.
        /// <paramref name="parameters"/> are the function's parameters' names when a call can declare them together (see
        /// <see cref="FastBlocks.GetFunction"/>).
        /// </summary>
        internal ControlSignal ExecuteBody(IReadOnlyList<MarkupNode> nodes, Scope scope, Module module, ref FastBlocks.Compiled compiled, out object returned,
            string[] parameters = null)
        {
            // When there are imports, ExecuteNodesSignalled compiles only a body that starts with an element other than an import.
            Compilation mode = Options.Compile;
            if ((module.ScriptImports.Count == 0 || nodes.Count > 0 && nodes[0] is MarkupElement { Name: not "import" })
                && mode != Compilation.Off && Options.Debugger == null && ReferenceEquals(module.Interpreter, this))
            {
                FastBlocks fast = module.Fast ??= new FastBlocks(this, module);
                // What Get gives for the nodes never changes for one FastBlocks and mode, so the body keeps it.
                FastBlocks.Compiled known = compiled;
                if (known is null || !ReferenceEquals(known.Fast, fast) || known.Mode != mode)
                    compiled = known = new FastBlocks.Compiled(fast, mode, fast.GetFunction(nodes, parameters));
                if (known.Block != null) return known.Block.RunFunction(scope, out returned);
            }
            returned = null;
            return ExecuteNodesSignalled(nodes, scope, module, scratch: true);
        }

        /// <summary>
        /// A lambda's <c>=&gt; value</c> body compiled (see <see cref="FastBlocks.Lambda"/>), under the conditions
        /// <see cref="ExecuteBody"/> compiles a function's body in; null when it runs in the interpreter.
        /// </summary>
        internal FastBlocks.LambdaBody CompiledLambda(LambdaNode node, EvalContext ctx)
        {
            Module module = ctx.Module;
            if (module == null || Options.Compile == Compilation.Off || Options.Debugger != null || !ReferenceEquals(module.Interpreter, this)) return null;
            return (module.Fast ??= new FastBlocks(this, module)).Lambda(node, ctx);
        }

        /// <summary>
        /// A function's <c>=&gt; value</c> compiled to run in the call's scope, under the conditions
        /// <see cref="CompiledLambda"/> compiles a lambda's in; null when it runs in the interpreter. The caller keeps
        /// <paramref name="known"/> and <paramref name="by"/> between calls, so the value is compiled once.
        /// </summary>
        internal FastBlocks.LambdaBody CompiledValue(ExprNode node, EvalContext ctx, ref FastBlocks.LambdaBody known, ref FastBlocks by)
        {
            Module module = ctx.Module;
            if (module == null || Options.Compile == Compilation.Off || Options.Debugger != null || !ReferenceEquals(module.Interpreter, this)) return null;
            FastBlocks fast = module.Fast ??= new FastBlocks(this, module);
            if (known != null && ReferenceEquals(by, fast) && ReferenceEquals(known.Origin, ctx.Origin)) return known;
            FastBlocks.LambdaBody made = fast.Value(node, ctx);
            known = made;
            by = fast;
            return made;
        }

        /// <summary>
        /// A method's <c>=&gt; value</c> compiled to run with no scope of its own (see <see cref="FastBlocks.MethodValue"/>),
        /// under the conditions <see cref="CompiledValue"/> compiles a function's in; null when it can't be.
        /// </summary>
        internal FastBlocks.LambdaBody CompiledMethodValue(ExprNode node, EvalContext ctx, string[] names)
        {
            Module module = ctx.Module;
            if (module == null || Options.Compile == Compilation.Off || Options.Debugger != null || !ReferenceEquals(module.Interpreter, this)) return null;
            return (module.Fast ??= new FastBlocks(this, module)).MethodValue(node, names, ctx);
        }

        /// <summary>
        /// The block <see cref="ExecuteBody"/> would run for a body whose <paramref name="compiled"/> it already made,
        /// with nothing to make now; null when it would do anything else.
        /// </summary>
        internal FastBlocks.Block CompiledBody(IReadOnlyList<MarkupNode> nodes, Module module, FastBlocks.Compiled compiled)
        {
            Compilation mode = Options.Compile;
            if (compiled is null || compiled.Block == null || compiled.Mode != mode || mode == Compilation.Off || Options.Debugger != null
                || !ReferenceEquals(module.Interpreter, this) || module.Fast is not FastBlocks fast || !ReferenceEquals(compiled.Fast, fast)
                || module.ScriptImports.Count != 0 && !(nodes.Count > 0 && nodes[0] is MarkupElement { Name: not "import" }))
                return null;
            return compiled.Block;
        }

        /// <summary>
        /// <see cref="ExecuteNodes"/>, but a return, break or continue among the nodes stops them and is given back
        /// rather than thrown: the caller takes it (a loop, a function) or passes it on.
        /// </summary>
        internal ControlSignal ExecuteNodesSignalled(IReadOnlyList<MarkupNode> nodes, Scope scope, Module module, bool scratch = false)
        {
            // Imports come first: a library can supply the base of a type declared below its import, and a function
            // the script declares itself wins over an imported one of the same name.
            int firstStatement = 0;
            if (module.ScriptImports.Count > 0)
            {
                for (; firstStatement < nodes.Count; firstStatement++)
                {
                    if (nodes[firstStatement] is not MarkupElement import) continue;
                    if (import.Name != "import") break;
                    ExecuteElement(import, scope, module, null);
                }
            }

            // Compiled the first time it runs (see FastBlocks), unless a debugger is stepping through it.
            if (firstStatement == 0 && Options.Compile != Compilation.Off && Options.Debugger == null && ReferenceEquals(module.Interpreter, this)
                && (module.Fast ??= new FastBlocks(this, module)).Get(nodes, scratch) is FastBlocks.Block block)
                return block.Run(scope);

            // A body with no declarations in it (most loop and function bodies) skips straight to its statements.
            bool declares = module.DeclaringBodies.GetValue(nodes, list => new StrongBox<bool>(list.Any(n => n is MarkupElement d
                && (IsFunctionDeclaration(module, d) || IsTypeDeclaration(module, d) || IsExtension(module, d))))).Value;
            if (declares) ExecuteDeclarations(nodes, scope, module);

            return ExecuteStatementsSignalled(nodes, scope, module, declares, firstStatement);
        }

        private void ExecuteDeclarations(IReadOnlyList<MarkupNode> nodes, Scope scope, Module module)
        {
            HashSet<string> functions = null;
            foreach (MarkupNode node in nodes)
            {
                if (node is MarkupElement fn && IsFunctionDeclaration(module, fn))
                {
                    // Timed as the fn statement, as a type declaration is (it runs through ExecuteElement), so its
                    // budget (benchmarks/budgets.json) still measures declaring a function.
                    Timing.TimingFrame timing = Timing.Timings.Recorder?.EnterCall(Timing.TimingKind.Element, module.DefinitionOf(fn), Timing.TimingNames.Element);
                    try
                    {
                        string name = DeclareFunction(fn, scope, module).Name;
                        if (!(functions ??= new HashSet<string>(StringComparer.Ordinal)).Add(name))
                        {
                            // fn greet() a second time: the name is the mistake.
                            int? at = fn.GetAttribute("name")?.Value?.SourceSpan.Start;
                            throw new KScriptException($"A function named '{name}' is already declared.", ErrorTypes.Syntax) { Offset = at, OffsetModule = at == null ? null : module };
                        }
                    }
                    catch (KScriptException ex)
                    {
                        throw Located(ex, module, fn.Span.Start);
                    }
                    finally
                    {
                        timing?.Leave();
                    }
                }
            }

            // Type declarations run in source order so a refinement can use an earlier enum or type as its base.
            foreach (MarkupNode node in nodes)
            {
                if (node is MarkupElement type && IsTypeDeclaration(module, type) && !IsExtension(module, type)) ExecuteElement(type, scope, module, null);
            }

            // extend blocks come after the types, since they can add methods to one.
            foreach (MarkupNode node in nodes)
            {
                if (node is MarkupElement extend && IsExtension(module, extend)) ExecuteElement(extend, scope, module, null);
            }
        }

        private ControlSignal ExecuteStatementsSignalled(IReadOnlyList<MarkupNode> nodes, Scope scope, Module module, bool declares,
            int firstStatement)
        {
            bool? chain = null;
            // A loop among these statements runs compiled when it can, as it would among compiled statements (see
            // FastBlocks.LoopRegion), unless an <else> after it reads whether it looped.
            FastBlocks loops = Options.Compile is Compilation.Full or Compilation.Regions && Options.Debugger == null && ReferenceEquals(module.Interpreter, this)
                ? module.Fast ??= new FastBlocks(this, module) : null;
            for (int i = firstStatement; i < nodes.Count; i++)
            {
                if (nodes[i] is MarkupElement e)
                {
                    if (declares && (IsFunctionDeclaration(module, e) || IsTypeDeclaration(module, e) || (module.EarlyConsts?.Contains(e) ?? false)))
                    {
                        chain = null;
                        continue;
                    }
                    if (loops != null && e.Name is "for" or "while" && !ChainedAfter(nodes, i) && loops.TryRunLoop(e, scope))
                    {
                        chain = null;
                        if (Pending is ControlSignal looped)
                        {
                            Pending = null;
                            return looped;
                        }
                        continue;
                    }
                    chain = ExecuteElement(e, scope, module, chain, signalled: true);
                    if (Pending is ControlSignal signal)
                    {
                        Pending = null;
                        return signal;
                    }
                }
            }
            return null;
        }

        // Whether the next element after nodes[i] is an <elif> or <else>, which reads the result of the one at i.
        private static bool ChainedAfter(IReadOnlyList<MarkupNode> nodes, int i)
        {
            for (int j = i + 1; j < nodes.Count; j++)
            {
                if (nodes[j] is MarkupElement next) return next.Name is "else" or "elif";
            }
            return false;
        }

        internal bool IsFunctionDeclaration(Module module, MarkupElement e) =>
            e.Name == "fn" && module.DefinitionOf(e)?.Package is CorePackage;

        internal static bool IsExtension(Module module, MarkupElement e) =>
            e.Name == "extend" && module.DefinitionOf(e)?.Package is CorePackage;

        internal bool IsTypeDeclaration(Module module, MarkupElement e) =>
            (e.Name is "type" or "enum" or "error" or "extend" && module.DefinitionOf(e)?.Package is CorePackage)
            || module.DefinitionOf(e)?.Hoisted == true
            || (e.Name is "job" or "event" && module.DefinitionOf(e)?.Package?.Name == "KScript.Queue");

        /// <summary>Runs one element. <paramref name="chain"/> is the result of the element before it, for &lt;elif&gt; and &lt;else&gt;.</summary>
        public bool? ExecuteElement(MarkupElement e, Scope scope, Module module, bool? chain) => ExecuteElement(e, scope, module, chain, signalled: false);

        /// <summary>With <paramref name="signalled"/>, a return, break or continue the element gives is left in <see cref="Pending"/> for the caller.</summary>
        internal bool? ExecuteElement(MarkupElement e, Scope scope, Module module, bool? chain, bool signalled)
        {
            Step();
            if (Options.Debugger != null) DebugStatement(e, scope, module, chain);
            ElementDefinition def = ResolveElement(module, e);
            if (def.Handler == null)
                throw Located(new KScriptException($"<{def.Name}> only works in web pages served by kscript serve.", ErrorTypes.Syntax), module, e.Span.Start);
            NormaliseArguments(module, e, def.Info);
            try
            {
                bool? result;
                Timing.TimingFrame timing = Timing.Timings.Recorder?.EnterCall(Timing.TimingKind.Element, def, Timing.TimingNames.Element);
                try
                {
                    result = def.Handler(new ElementRun(this, module, e, def, scope, chain));
                }
                finally
                {
                    timing?.Leave();
                }
                if (!signalled && Pending is ControlSignal signal)
                {
                    Pending = null;
                    throw signal;
                }
                return result;
            }
            catch (KScriptException ex) when (!Settled(ex))
            {
                Pending = null;
                throw DebugThrown(Located(ex, module, e.Span.Start));
            }
            catch (ControlSignal)
            {
                throw;
            }
            catch (OperationCanceledException) when (Options.Cancellation.IsCancellationRequested)
            {
                Pending = null;
                throw Located(new KScriptException("The script was stopped.", ErrorTypes.Cancelled), module, e.Span.Start);
            }
            catch (Exception ex) when (ex is not KScriptException && Wrap(ex) is KScriptException wrapped)
            {
                Pending = null;
                throw DebugThrown(Located(wrapped, module, e.Span.Start));
            }
        }

        /// <summary>
        /// Tells the debugger a statement is about to run. Declarations aren't statements to stop at, and nor is an
        /// &lt;else&gt; or &lt;elif&gt; whose chain has already run a branch.
        /// </summary>
        private void DebugStatement(MarkupElement e, Scope scope, Module module, bool? chain)
        {
            if (debugStackLocal?.Value is not Debugging.DebugStack stack) return;
            if (e.Name is "import" or "else" || (e.Name == "elif" && chain == true) || IsTypeDeclaration(module, e) || IsExtension(module, e)) return;
            if (e.Parent is MarkupElement owner && (IsTypeDeclaration(module, owner) || IsExtension(module, owner))) return;
            stack.Top.At(module, e, scope);
            Options.Debugger.Statement(this, stack);
        }

        /// <summary>
        /// True when an error coming through a statement is already placed, cleared and told to the debugger, so catching
        /// it there would change nothing. Statements let such an error pass instead of catching and throwing it again:
        /// each throw costs about as much as the stack is deep, so a throw at every call of a deep recursion added up to
        /// seconds.
        /// </summary>
        internal bool Settled(KScriptException error) =>
            error.HasLocation && error.KnowsItsFile && Pending == null
            && (Options.Debugger == null || debugStack.Value is not Debugging.DebugStack stack || ReferenceEquals(stack.LastThrown, error));

        /// <summary>Tells the debugger about an error where it was thrown, before the calls it came through end.</summary>
        internal KScriptException DebugThrown(KScriptException error)
        {
            if (Options.Debugger != null && debugStack.Value is Debugging.DebugStack stack && !ReferenceEquals(stack.LastThrown, error))
            {
                stack.LastThrown = error;
                Options.Debugger.Thrown(this, stack, error);
            }
            return error;
        }

        internal UserFunction DeclareFunction(MarkupElement e, Scope scope, Module module,
            IReadOnlyList<TypeCatch> typeCatches = null, object receiver = null)
        {
            string name = e.GetAttributeValue("name")?.Trim().TrimStart('@');
            if (string.IsNullOrEmpty(name)) throw new KScriptException($"<fn> needs a name, such as <fn name=\"greet\" params=\"who\">.", ErrorTypes.Syntax);
            IReadOnlyList<string> generics = Generics.Names(e.GetAttributeValue("generics"), out string genericsError);
            if (genericsError != null) throw new KScriptException(genericsError, ErrorTypes.Syntax) { Offset = e.GetAttribute("generics")?.Value?.SourceSpan.Start };
            List<Parameter> parameters = Parameter.ParseList(e.GetAttributeValue("params"), out string error, generics);
            if (error != null) throw new KScriptException(error, ErrorTypes.Syntax) { Offset = e.GetAttribute("params")?.Value?.SourceSpan.Start };

            ExprNode value = null;
            EvalContext valueContext = default;
            if (e.GetAttribute("value")?.Value is DecodedText v)
            {
                value = GetParse(module, v, ParseMode.Expression).Root;
                valueContext = new EvalContext(module, v);
            }
            var fn = new UserFunction(name, parameters, e, value, valueContext, scope, module, e.Documentation)
            {
                TypeCatches = typeCatches,
                Receiver = receiver,
            };
            scope.DeclareFunction(name, fn);
            return fn;
        }

        /// <summary>Starts a function on another thread (&lt;spawn&gt;). The run waits for spawned functions before it ends.</summary>
        internal void Spawn(ICallable fn, IReadOnlyList<object> args, Module module)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    Call(fn, args, null, null, module);
                }
                catch (ControlSignal)
                {
                }
                catch (Exception ex)
                {
                    // A spawned function's error can't reach the script, so it is printed (as a KScript error).
                    ErrorReport.Write(Host.Error, ex);
                }
            }, 16 * 1024 * 1024) { IsBackground = true, Name = "kscript spawn " + fn.Name };
            lock (spawned) spawned.Add(thread);
            thread.Start();
        }

        private void WaitForSpawned()
        {
            while (true)
            {
                Thread next;
                lock (spawned)
                {
                    next = spawned.FirstOrDefault(t => t.IsAlive);
                }
                if (next == null) return;
                next.Join();
            }
        }

        /// <summary>
        /// Starts the count of steps, the clock and the cancellation again, for a server's warm worker that answers one
        /// request after another with the same interpreter: each request gets the limits a new interpreter would.
        /// </summary>
        internal void BeginRequest(CancellationToken cancellation)
        {
            Options.Cancellation = cancellation;
            // Read at the first step check that needs it: most servers set no Timeout, and a clock read is a system call's cost.
            started = default;
            steps = 0;
            stepStop = 0;
            stepDue = 1024;
            stepLimit = long.MaxValue;
            memoryFrom = memoryLookAt = 0;
        }

        internal void Step()
        {
            // Not atomic: the count is a guard against endless loops, and background functions sharing it may lose a
            // few steps between them, which costs nothing; an atomic add on every statement costs a lot.
            if (++steps >= stepStop) StepCheck();
        }

        /// <summary><see cref="Step"/> <paramref name="count"/> times, with one check.</summary>
        internal void Step(int count)
        {
            steps += count;
            if (steps >= stepStop) StepCheck();
        }

        /// <summary>
        /// <see cref="Step"/> when no check is due, which is nearly always; false, with nothing counted, when one is, so the
        /// caller takes <see cref="Step"/> where it can place what the check throws.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool StepQuick()
        {
            long next = steps + 1;
            if (next >= stepStop) return false;
            steps = next;
            return true;
        }

        /// <summary>The most steps a compiled loop counts by itself before it brings the count here.</summary>
        internal const long StepBatch = 1 << 20;

        /// <summary>The checks a step needs now and then; it also works out the step the next ones are due at.</summary>
        internal void StepCheck()
        {
            long n = steps;
            long? max = Options.MaxSteps;
            stepLimit = max ?? long.MaxValue;
            if (max != null && n > max.Value)
            {
                stepStop = n + 1;
                throw new KScriptException($"The script took more than {max.Value:N0} steps. Is there an endless loop?", ErrorTypes.Limit);
            }
            // Every 1024th step; compiled loops count many steps at once, so the count may have gone past one.
            bool due = n >= stepDue;
            if (due) stepDue = (n | 1023) + 1;
            stepStop = max != null && max.Value + 1 < stepDue ? max.Value + 1 : stepDue;
            if (due) CheckResources();
        }

        internal void CheckResources()
        {
            Options.Cancellation.ThrowIfCancellationRequested();
            if (Options.Timeout is TimeSpan limit && (started == default ? (started = DateTime.UtcNow) : DateTime.UtcNow) - started > limit)
                throw new KScriptException($"The script ran for more than {limit.TotalSeconds:0.#} seconds.", ErrorTypes.Limit);
            if (Options.ShortLived) WatchMemory();
        }

        // What this thread had allocated when the request's first look at memory came, and when the next look is due.
        private long memoryFrom, memoryLookAt;

        /// <summary>
        /// All interpreters answering one HTTP request share its allocation budget. Embedded
        /// short-lived interpreters outside the HTTP pipeline still check for pressure.
        /// </summary>
        private void WatchMemory()
        {
            if (RequestDeadline.Current is { } request)
            {
                request.CheckAllocation(0);
                return;
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            if (allocated < memoryLookAt) return;
            if (memoryLookAt == 0 || allocated < memoryFrom)
            {
                // The request's first look (or it moved to another thread): count from here.
                memoryFrom = allocated;
                memoryLookAt = allocated + MemoryGuard.Every;
                return;
            }
            memoryLookAt = allocated + MemoryGuard.Every;
            if (MemoryGuard.Low()) throw MemoryGuard.Stopped(allocated - memoryFrom);
        }

        /// <summary>
        /// <see cref="Call(ICallable, IReadOnlyList{object}, IReadOnlyDictionary{string, object}, Scope, Module)"/> for a
        /// function and arguments <see cref="UserFunction.TakesPlain"/> allowed, with no debugger: the same depth limit,
        /// without the context the call doesn't need.
        /// </summary>
        internal object CallPlain(UserFunction fn, object[] args)
        {
            StrongBox<int> box = Depth();
            int depth = box.Value + 1;
            if (depth > Options.MaxCallDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new KScriptException($"Too much recursion: more than {Math.Min(depth - 1, Options.MaxCallDepth)} function calls inside each other.", ErrorTypes.Limit);
            box.Value = depth;
            try
            {
                return fn.CallPlain(this, args);
            }
            finally
            {
                box.Value = depth - 1;
            }
        }

        /// <summary>As <see cref="CallPlain"/>, for a call a site made straight into a function's body (see UserFunction.Direct).</summary>
        internal object CallDirect(UserFunction.DirectCall direct, FastBlocks.Cell[] frame)
        {
            StrongBox<int> box = Depth();
            int depth = box.Value + 1;
            if (depth > Options.MaxCallDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new KScriptException($"Too much recursion: more than {Math.Min(depth - 1, Options.MaxCallDepth)} function calls inside each other.", ErrorTypes.Limit);
            box.Value = depth;
            try
            {
                return direct.Function.RunDirect(direct, frame);
            }
            finally
            {
                box.Value = depth - 1;
            }
        }

        // A plain call from compiled code asks how much of the stack is left on every eighth level, as a typed call
        // does (see FastBlocks.StackCheckInterval): each takes little of it, and asking costs about as much as the
        // call. The levels between still stop at MaxCallDepth, and any call made the usual way asks every time.
        private const int PlainStackCheck = 7;

        /// <summary>
        /// A lambda called from compiled code with one or two values in their places (<c>$f(1, 2)</c>), counted in the
        /// call depth as <see cref="Call"/> counts it. False, with nothing run, when the lambda can't be called plainly,
        /// a debugger is watching or the call is too deep: <see cref="Call"/> then runs it, or says why not.
        /// </summary>
        internal bool TryCallLambdaPlain(Lambda lambda, object first, object second, int count, out object result)
        {
            result = null;
            if (Options.Debugger != null) return false;
            CallDepth box = Depth();
            int depth = box.Value + 1;
            if (depth > Options.MaxCallDepth || (depth & PlainStackCheck) == 0 && !RuntimeHelpers.TryEnsureSufficientExecutionStack()) return false;
            box.Value = depth;
            try
            {
                return lambda.TryCallPlain(this, first, second, count, out result);
            }
            finally
            {
                box.Value = depth - 1;
            }
        }

        /// <summary>As the other overload, for more values, in an array the call may keep.</summary>
        internal bool TryCallLambdaPlain(Lambda lambda, object[] args, out object result)
        {
            result = null;
            if (Options.Debugger != null) return false;
            CallDepth box = Depth();
            int depth = box.Value + 1;
            if (depth > Options.MaxCallDepth || (depth & PlainStackCheck) == 0 && !RuntimeHelpers.TryEnsureSufficientExecutionStack()) return false;
            box.Value = depth;
            try
            {
                return lambda.TryCallPlain(this, args, out result);
            }
            finally
            {
                box.Value = depth - 1;
            }
        }

        /// <summary>
        /// A type's method called from compiled code straight into its value (see UserFunction.DirectValue), counted in
        /// the call depth as <see cref="Call"/> counts it. False, with nothing run, when the call is too deep:
        /// <see cref="Call"/> then says so.
        /// </summary>
        internal bool TryCallMethodValue(UserFunction declared, UserFunction.ValueCall way, Scope closure, Record record, FastBlocks.Cell[] frame, int count, out object result)
        {
            result = null;
            CallDepth box = Depth();
            int depth = box.Value + 1;
            if (depth > Options.MaxCallDepth || (depth & PlainStackCheck) == 0 && !RuntimeHelpers.TryEnsureSufficientExecutionStack()) return false;
            box.Value = depth;
            try
            {
                result = declared.RunValue(way, closure, record, frame, count);
                return true;
            }
            finally
            {
                box.Value = depth - 1;
            }
        }

        /// <summary>
        /// As <see cref="CallDirect"/> for a body that only works out a number (see FastBlocks.NumberBody): false, with
        /// no error, when it gives the call back, too deep in calls included, so the usual way runs it and says why.
        /// </summary>
        internal bool CallNumber(UserFunction.DirectCall direct, FastBlocks.NumberCode body, ReadOnlySpan<double> values, out double value)
        {
            CallDepth box = Depth();
            int depth = box.Value + 1;
            value = 0;
            if (depth > Options.MaxCallDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack()) return false;
            UserFunction function = direct.Function;
            Dependencies.DependencyTrace.Reached(function.Module, function.Element.Span.Start);
            // Calls inside the typed tier count their depth themselves (see FastBlocks.NumberEnv).
            box.Value = depth;
            try
            {
                if (FastBlocks.Native.On && !NoNative && FastBlocks.Native.TryRun(this, direct, body, values, depth, out value)) return function.ReturnsNumber(value);
                return body.Run(function.Closure, values, depth, out value) && function.ReturnsNumber(value);
            }
            finally
            {
                box.Value = depth - 1;
            }
        }

        /// <summary>A thread's call depth.</summary>
        internal sealed class CallDepth : StrongBox<int>
        {
        }

        /// <summary>How deep in calls this thread is now.</summary>
        internal int CurrentDepth => Depth().Value;

        /// <summary>This thread's call depth for this interpreter.</summary>
        private CallDepth Depth()
        {
            if (requestDepth?.Value is CallDepth current) return current;
            if (depthOwner == id) return depthBox;
            CallDepth box = callDepth.Value;
            depthBox = box;
            depthOwner = id;
            return box;
        }

        /// <summary>
        /// As <see cref="CallResolved"/> with positional arguments: a function that takes them as they are is called
        /// straight, anything else the usual way.
        /// </summary>
        internal object CallResolvedPlain(object target, string name, List<object> args, Scope scope, EvalContext ctx, ExprNode node, CallSite site)
        {
            if (target is UserFunction fn && Options.Debugger == null && fn.TakesPlain(args)) return CallPlain(fn, args.ToArray());
            return CallResolved(target, name, args, null, scope, ctx, node, site);
        }

        /// <summary>As the other overload, with the values in an array that the call may keep.</summary>
        internal object CallResolvedPlain(object target, string name, object[] args, Scope scope, EvalContext ctx, ExprNode node, CallSite site)
        {
            if (target is UserFunction fn && Options.Debugger == null && fn.TakesPlain(args)) return CallPlain(fn, args);
            return CallResolved(target, name, new List<object>(args), null, scope, ctx, node, site);
        }

        /// <summary>Calls a function value.</summary>
        public object Call(ICallable fn, IReadOnlyList<object> args, IReadOnlyDictionary<string, object> named = null, Scope scope = null, Module module = null)
        {
            StrongBox<int> box = Depth();
            int depth = box.Value + 1;
            if (depth > Options.MaxCallDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new KScriptException($"Too much recursion: more than {Math.Min(depth - 1, Options.MaxCallDepth)} function calls inside each other.", ErrorTypes.Limit);
            box.Value = depth;
            Debugging.DebugStack stack = Options.Debugger != null ? debugStack.Value : null;
            Debugging.DebugFrame frame = stack?.Enter(fn);
            try
            {
                return fn.Call(new CallContext(this, fn.Name, args, named, scope, module));
            }
            finally
            {
                box.Value = depth - 1;
                if (frame != null) stack.Leave(frame);
            }
        }

        #endregion
    }
}
