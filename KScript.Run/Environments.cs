using System.Runtime.CompilerServices;

using KScript.Projects;
using KScript.Runtime;
using KScript.Syntax.Markup;

namespace KScript.Running
{
    /// <summary>One environment a script declared: its element, the scope and module it was declared in, and its build.</summary>
    internal sealed class EnvironmentDeclaration
    {
        public EnvironmentDeclaration(string name, MarkupElement element, Module module, Scope scope)
        {
            Name = name;
            Element = element;
            Module = module;
            Scope = scope;
        }

        public string Name { get; }
        public MarkupElement Element { get; }
        public Module Module { get; }
        public Scope Scope { get; }
        public UserFunction Build { get; set; }
        public string Extends => Element.GetAttributeValue("extends")?.Trim();

        public string Where => $"{Module.DisplayName} line {Module.PositionOf(Element.Span.Start).Line}";
    }

    /// <summary>An environment built: the interpreter it was built in and the Setup record its build filled in.</summary>
    public sealed class BuiltEnvironment
    {
        internal BuiltEnvironment(Interpreter interpreter, Module module, Record setup, string root, string reason)
        {
            Interpreter = interpreter;
            Module = module;
            Setup = setup;
            Root = root;
            Reason = reason;
        }

        public Interpreter Interpreter { get; }
        internal Module Module { get; }

        /// <summary>The Setup record, after the environment's build and every provider's provide.</summary>
        public Record Setup { get; }

        /// <summary>The project folder.</summary>
        public string Root { get; }

        /// <summary>Why this environment was picked, for the first line of output.</summary>
        public string Reason { get; }

        public string Name => Values.ToStr(Setup["name"]);

        /// <summary>A field of the setup.</summary>
        public object this[string field] => Setup.TryGetValue(field, out object value) ? value : null;

        /// <summary>What the project runs in: null for Host (this machine), else the runtime provider.</summary>
        public Record RunsIn => this["runs_in"] is Record r && r.Type.Name != "Host" ? r : null;

        /// <summary>Where kscript deploy puts the environment (->deploy(to:)), or null.</summary>
        public Record DeploysTo => this["deploys_to"] as Record;

        /// <summary>The providers, each a record of its provider type.</summary>
        public IReadOnlyList<Record> Providers => (this["providers"] as List<object> ?? new List<object>()).OfType<Record>().ToList();

        /// <summary>The providers (and the runtime) that have a method, such as deploy.</summary>
        public IEnumerable<Record> With(string method) =>
            (RunsIn == null ? Providers : Providers.Prepend(RunsIn)).Distinct().Where(p => Environments.HasMethod(p, method));

        /// <summary>Calls one of a provider's methods with the setup first.</summary>
        public object Call(Record provider, string method, params object[] more) =>
            Environments.CallMethod(Interpreter, provider, method, new object[] { Setup }.Concat(more).ToList(), Module);
    }

    /// <summary>
    /// Environments: the &lt;environment&gt; element (declared as scripts run), and building one, which runs its build
    /// (and the builds of the environments it extends) on a fresh Setup, then lets each provider add what it brings.
    /// </summary>
    public static class Environments
    {
        private sealed class Registry
        {
            public Dictionary<string, EnvironmentDeclaration> ByName { get; } = new Dictionary<string, EnvironmentDeclaration>(StringComparer.Ordinal);
        }

        private static readonly ConditionalWeakTable<Interpreter, Registry> Registries = new ConditionalWeakTable<Interpreter, Registry>();

        /// <summary>Runs an &lt;environment&gt;: checks it and keeps it, with its build function, for <see cref="Build"/>.</summary>
        internal static void Declare(ElementRun run)
        {
            Module module = run.Module;
            bool code = module.IsCode;
            string name = run.Raw("name")?.Trim();
            if (string.IsNullOrEmpty(name))
                throw run.Error(code ? "Write the environment's name: environment local { }." : "<environment> needs a name, such as <environment name=\"local\">.", "name", ErrorTypes.Syntax);
            if (name == RunEnvironments.None)
                throw run.Error("none means no environment (kscript --env none), so it can't be an environment's name.", "name", ErrorTypes.Syntax);
            if (run.Element.Parent != module.Root && !module.IsPackageRoot)
                throw run.Error(code ? "An environment goes at the top level of a file, not inside a block." : "<environment> must be a direct child of <kscript>.", null, ErrorTypes.Syntax);

            Registry registry = Registries.GetOrCreateValue(run.Interpreter);
            if (registry.ByName.TryGetValue(name, out EnvironmentDeclaration existing) && existing.Element != run.Element)
                throw run.Error($"There are two environments called {name}: at {existing.Where} and here. Keep one.", "name", ErrorTypes.Syntax);

            var declaration = new EnvironmentDeclaration(name, run.Element, module, run.Scope);
            foreach (MarkupNode node in run.Element.Children)
            {
                if (node is not MarkupElement e) continue;
                if (e.Name != "fn" || e.GetAttributeValue("name")?.Trim() != "build")
                    throw Located(e, code ? $"environment {name} {{ }} holds only its fn build(setup: Setup), not {(e.Name == "fn" ? "fn " + e.GetAttributeValue("name") : e.Name)}."
                        : $"<environment> holds only <fn name=\"build\">, not <{e.Name}>.");
                if (declaration.Build != null) throw Located(e, $"The {name} environment has two build functions. Keep one.");
                UserFunction fn = run.Interpreter.DeclareFunction(e, run.Scope.Child(), module);
                if (fn.Parameters.Count != 1) throw Located(e, $"{name}'s build takes the setup and nothing else: fn build(setup: Setup).");
                declaration.Build = fn;
            }
            if (declaration.Build == null)
                throw run.Error($"The {name} environment needs its build function: environment {name} {{ fn build(setup: Setup) => $setup->run(as: site) }}.", null, ErrorTypes.Syntax);
            registry.ByName[name] = declaration;
        }

        private static KScriptException Located(MarkupElement e, string message) =>
            new KScriptException(message, ErrorTypes.Syntax) { Offset = e.NameSpan.Start };

        /// <summary>
        /// Builds the environment <paramref name="picked"/> names in the project at <paramref name="root"/>: runs its file
        /// (and the files of the environments it extends), runs each build on one Setup, oldest first, then each
        /// provider's provide. Throws <see cref="KScriptException"/> with the file and line when something is wrong.
        /// </summary>
        public static BuiltEnvironment Build(KScriptHost host, string root, PickedEnvironment picked)
        {
            if (picked?.Declared == null) throw new ArgumentException("Only a declared environment can be built.", nameof(picked));
            IReadOnlyList<DeclaredEnvironment> all = RunEnvironments.Declared(root);
            var interpreter = new Interpreter(host, options: new InterpreterOptions { ProjectExtensions = true });
            Registry registry = Registries.GetOrCreateValue(interpreter);

            // The chain: this environment, then the one it extends, and so on; built from the far end.
            var chain = new List<DeclaredEnvironment>();
            for (DeclaredEnvironment at = picked.Declared; at != null;)
            {
                if (chain.Any(c => c.Name == at.Name))
                    throw new KScriptException($"{string.Join(" extends ", chain.Select(c => c.Name).Append(at.Name))}: environments can't extend each other in a circle.", ErrorTypes.Syntax) { File = at.Path };
                chain.Add(at);
                if (at.Extends == null) break;
                at = all.FirstOrDefault(d => d.Name == at.Extends)
                    ?? throw new KScriptException($"{chain[^1].Name} extends {chain[^1].Extends}, but there is no environment {chain[^1].Extends} in {RunEnvironments.Folder}/. "
                        + $"Declared: {string.Join(", ", all.Select(d => d.Name))}.", ErrorTypes.Name) { File = chain[^1].Path };
            }
            chain.Reverse();

            Module last = null;
            foreach (DeclaredEnvironment declared in chain)
            {
                if (registry.ByName.ContainsKey(declared.Name)) continue;
                Module module = interpreter.Load(declared.Path);
                if (interpreter.Run(module) != 0)
                    throw new KScriptException($"{Path.GetFileName(declared.Path)} stopped with an error, so the {declared.Name} environment couldn't be read.", ErrorTypes.Syntax) { File = declared.Path };
                last = module;
            }

            EnvironmentDeclaration first = registry.ByName.GetValueOrDefault(chain[^1].Name)
                ?? throw new KScriptException($"{Path.GetFileName(chain[^1].Path)} doesn't declare environment {chain[^1].Name}.", ErrorTypes.Name) { File = chain[^1].Path };
            if (!first.Scope.TryGet("Setup", out object setupType) || setupType is not RecordType setupRecord)
                throw new KScriptException($"{Path.GetFileName(chain[^1].Path)} needs import KScript.Run at the top, so Setup is there for its build.", ErrorTypes.Name) { File = chain[^1].Path };

            // The builds and providers fill in this one setup, wherever it is passed.
            setupRecord.IsHandle = true;
            var setup = (Record)setupRecord.Construct(interpreter, Array.Empty<object>(), new Dictionary<string, object>
            {
                ["name"] = picked.Name,
                ["root"] = root,
            });
            foreach (DeclaredEnvironment declared in chain)
            {
                EnvironmentDeclaration declaration = registry.ByName[declared.Name];
                object returned = Values.Unwrap(interpreter.Call(declaration.Build, new List<object> { setup }, null, declaration.Scope, declaration.Module));
                if (returned != null && !ReferenceEquals(returned, setup))
                    throw new KScriptException($"{declared.Name}'s build returned {Values.Describe(returned)}. Return the setup it was given, or nothing.", ErrorTypes.Type) { File = declared.Path };
            }

            // Providers named by their type (MySql) get their defaults; then each adds what it brings.
            var providers = setup["providers"] as List<object> ?? new List<object>();
            for (int i = 0; i < providers.Count; i++)
            {
                providers[i] = Instance(interpreter, providers[i], "->provide()");
            }
            if (setup["runs_in"] != null) setup["runs_in"] = Instance(interpreter, setup["runs_in"], "->run(in:)");
            if (setup["deploys_to"] != null) setup["deploys_to"] = Instance(interpreter, setup["deploys_to"], "->deploy(to:)");
            foreach (Record provider in providers.Cast<Record>().ToList().Prepend(setup["runs_in"] as Record).Append(setup["deploys_to"] as Record).Where(p => p != null).Distinct())
            {
                CallMethod(interpreter, provider, "provide", new List<object> { setup }, first.Module);
            }
            return new BuiltEnvironment(interpreter, first.Module, setup, root, picked.Reason);
        }

        /// <summary>A provider as a record: MySql (the type) becomes MySql() with its defaults.</summary>
        private static Record Instance(Interpreter interpreter, object value, string where)
        {
            value = Values.Unwrap(value);
            if (value is RecordType type) value = type.Construct(interpreter, Array.Empty<object>(), new Dictionary<string, object>());
            if (value is Record record && HasMethod(record, "provide")) return record;
            throw new KScriptException($"{where} takes providers, such as MySql or MySql(version: '8.4'): a type that extends Provider. {Values.Describe(value)} isn't one.", ErrorTypes.Type);
        }

        /// <summary>True when the record's type has the method, its own or from a type it builds on.</summary>
        internal static bool HasMethod(Record record, string name) => record.Type.OwnMethods.ContainsKey(name);

        /// <summary>Calls a record's own method from C#, as <c>$record-&gt;name(args)</c> would.</summary>
        internal static object CallMethod(Interpreter interpreter, Record record, string name, IReadOnlyList<object> args, Module module)
        {
            if (!record.Type.OwnMethods.TryGetValue(name, out MarkupElement element))
                throw new KScriptException($"{record.Type.Name} has no method {name}().", ErrorTypes.Name);
            RecordType owner = record.Type.MethodOwner(name, element);
            Scope scope = CatchClauses.BindReceiver(owner.Closure, record, recordFields: true);
            UserFunction fn = interpreter.DeclareFunction(element, scope, owner.Module, record.Type.Catches, record);
            return Values.Unwrap(interpreter.Call(fn, args.Take(fn.Parameters.Count).ToList(), null, scope, module ?? owner.Module));
        }
    }
}
