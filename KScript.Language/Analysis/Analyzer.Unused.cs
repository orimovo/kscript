using KScript.Metadata;
using System.Text.RegularExpressions;

using KScript.Language.Catalog;
using KScript.Projects;
using KScript.Syntax.Markup;
using KScript.Syntax;
using KScript.Syntax.Text;

namespace KScript.Language.Analysis
{
    // Unused code: functions nothing calls (KS6002), variables nothing reads (KS6003), parameters (KS6004) and
    // imports (KS6005). They are style rules, so kscript:recommended makes them warnings and a project can turn them
    // off. Editors show the code faded (DiagnosticCodes.IsUnnecessary). A name that starts with _ is never reported.
    public sealed partial class Analyzer
    {
        private readonly HashSet<string> usedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<MarkupElement, List<Symbol>> functionParameters = new Dictionary<MarkupElement, List<Symbol>>();
        private readonly List<List<Symbol>> lambdaParameters = new List<List<Symbol>>();
        /// <summary>Where each function written as a value (<c>fn(x) => ...</c>, <c>fn() { }</c>) is, in the source.</summary>
        private readonly List<TextSpan> lambdaSpans = new List<TextSpan>();

        // Variables a control or input is bound to (bind="draft"): written, but read too.
        private readonly HashSet<Symbol> boundVariables = new HashSet<Symbol>();

        // Variables that 'single-quoted text' names ('Hello $name'): KS2005 says the text isn't filled in, so the variable isn't unused too.
        private readonly HashSet<Symbol> mentionedInText = new HashSet<Symbol>();

        /// <summary>The functions a &lt;Resource&gt; route reaches by name without spelling them.</summary>
        internal static readonly string[] ResourceActions = { "index", "store", "show", "update", "destroy" };

        // Uses of each symbol (references that are not its declaration).
        private ILookup<Symbol, SymbolReference> uses;

        // Symbols by declaration: the same name can be declared more than once at one place (a region analysed twice).
        private ILookup<(string, TextSpan), Symbol> declarations;

        /// <summary><c>lib.slugify</c> through an import alias: a use of slugify from lib's file.</summary>
        private void NoteMemberUse(Symbol import, string member)
        {
            if (import.SourcePath != null && !string.IsNullOrEmpty(member))
            {
                result.ExternalUses.Add((import.SourcePath, member));
            }
        }

        /// <summary>
        /// <c>@accounts.show_login</c>: notes the use, and references the member where its name is written, so hover,
        /// go to definition and find references work on it. Returns the member, or null when the alias has no such name.
        /// </summary>
        private Symbol ReferenceMember(Symbol import, string member, TextSpan memberSpan)
        {
            NoteMemberUse(import, member);
            if (!string.IsNullOrEmpty(member) && import.Members.TryGetValue(member, out Symbol symbol))
            {
                result.References.Add(new SymbolReference(symbol, memberSpan, false, false));
                return symbol;
            }
            return null;
        }

        /// <summary>
        /// &lt;Resource path="/people" to="people" /&gt; (KScript.Http) routes to the index, store, show, update and
        /// destroy functions of the script imported as people (or only="..." of them, or all but except="...").
        /// </summary>
        private void NoteResourceUses(MarkupElement e, ElementInfo info, Scope scope)
        {
            if (info.Role != ElementRole.Resource || !(e.GetAttribute("to")?.Value is DecodedText to))
            {
                return;
            }
            TextSpan span = TrimmedSpan(to);
            if (!(scope.Lookup(to.Value.Trim(), span.Start) is Symbol alias) || alias.Kind != SymbolKind.Import)
            {
                return;
            }
            result.References.Add(new SymbolReference(alias, span, false, false));
            HashSet<string> only = ActionNames(e.GetAttributeValue("only"));
            HashSet<string> except = ActionNames(e.GetAttributeValue("except"));
            foreach (string action in ResourceActions.Where(a => (only.Count == 0 || only.Contains(a)) && !except.Contains(a)))
            {
                NoteMemberUse(alias, action);
            }
        }

        private static HashSet<string> ActionNames(string list) =>
            new HashSet<string>(NameList.Names(list), StringComparer.Ordinal);

        private void CheckUnused(bool projectWide)
        {
            uses = result.References.Where(r => !r.IsDeclaration).ToLookup(r => r.Symbol);
            declarations = result.Symbols.Where(s => s.DeclarationSpan.Length > 0).ToLookup(s => (s.Name, s.DeclarationSpan));
            foreach (SymbolReference r in result.References)
            {
                if (r.IsDeclaration || r.Symbol.Kind is not (SymbolKind.Function or SymbolKind.Constant)) continue;
                string path = r.Symbol.MethodLocation?.Path ?? r.Symbol.SourcePath;
                if (path != null && path != result.Path)
                {
                    result.ExternalUses.Add((path, r.Symbol.ProjectUseName));
                }
            }

            // A library added with kscript lib add is someone else's code: what it exports is for whoever uses it, so
            // its functions and constants aren't reported as unused in the project that installed it.
            projectWide &= !InInstalledLibrary();
            ProjectUses project = null;
            // While the file doesn't parse (a bracket not closed yet, a line half typed), its declarations aren't what
            // its writer means: a type's methods read as functions of the file, say. Reading every other file for their
            // uses would cost a project's worth of analysis on each keystroke, so each counts as used elsewhere until
            // it parses. A parameter its body never reads is still said, with the fixes only a look at the callers allows:
            // that asks about one function, not every one. A project's native type file shares only its types and
            // enums, so no other file can call its functions and that look is skipped.
            bool parses = !result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error && d.Code is DiagnosticCodes.MarkupSyntax
                or DiagnosticCodes.MismatchedEndTag or DiagnosticCodes.UnclosedElement or DiagnosticCodes.ExpressionSyntax or DiagnosticCodes.StatementSyntax);
            ProjectUses Callers() => project ??= ProjectUsage.Find(result.Path, source.Text, files, catalog);
            ProjectUses Project() => parses ? Callers() : ProjectUses.All;

            CheckEntryFunction();
            HashSet<Symbol> unusedFunctions = projectWide ? CheckUnusedFunctions(Project) : new HashSet<Symbol>();
            CheckUnusedVariables(projectWide, Project);
            CheckUnusedParameters(unusedFunctions, !projectWide ? null : IsProjectNativeFile() ? () => ProjectUses.None : Callers);
            CheckUnusedImports();
            CheckLostChanges();
        }

        /// <summary>True when this file is one of its project's native type files (the natives folder, or kscript.json's "natives").</summary>
        private bool IsProjectNativeFile() =>
            result.Path != null && ProjectNativeFiles().Contains(System.IO.Path.GetFullPath(result.Path), StringComparer.Ordinal);

        /// <summary>
        /// KS2007: a function's last use of a parameter or local is a change through it (<c>$state.count += 1</c>,
        /// <c>$items[0] = 1</c>). Every variable holds its own copy of a list, map, record or graph, so a change nothing
        /// reads afterwards is lost: the caller's value never had it. Returning the value is the fix.
        /// </summary>
        private void CheckLostChanges()
        {
            foreach (Symbol s in result.Symbols)
            {
                if (s.Kind is not (SymbolKind.Variable or SymbolKind.Parameter) || s.SourcePath != null || s.DeclaringElement == null
                    || s.DeclarationSpan.Length == 0 || Ignored(s) || s.Name == "this")
                {
                    continue;
                }
                MarkupElement fn = s.DeclaringElement.Name == "fn" ? s.DeclaringElement : s.DeclaringElement.Ancestors().FirstOrDefault(a => a.Name == "fn");
                if (fn == null || boundVariables.Contains(s) || mentionedInText.Contains(s))
                {
                    continue;
                }
                bool parameter = s.Kind == SymbolKind.Parameter;
                if (parameter ? !(functionParameters.TryGetValue(fn, out List<Symbol> own) && own.Contains(s)) : !IsRead(s))
                {
                    continue;
                }
                List<SymbolReference> refs = SameDeclaration(s).SelectMany(x => uses[x]).Where(r => !r.InDocComment).OrderBy(r => r.Span.Start).ToList();
                // The value of $a.b = $a.b + 1 is read before the change, so the change is the statement's last use.
                int lastIndex = refs.FindLastIndex(r => r.IsWrite && ChangesThrough(r));
                if (lastIndex < 0 || refs.Skip(lastIndex + 1).Any(r => r.IsWrite || !SameStatement(refs[lastIndex], r)))
                {
                    continue;
                }
                // A function inside this one (fn clear() { }, or fn() { } kept in a variable) shares its variables:
                // what it changes stays, and any call to it or to another one can read it later, whatever the order of the text.
                if (refs.Any(r => InNestedFunction(r.Span.Start, fn, s.DeclarationSpan.Start)))
                {
                    continue;
                }
                SymbolReference last = refs[lastIndex];
                if (ReadOnNextIteration(fn, refs, last)) continue;
                string message = parameter
                    ? $"This change to ${s.Name} is lost: nothing reads ${s.Name} after it, and ${s.Name} is this function's own copy of what the caller passed. Return ${s.Name} to keep the change."
                    : $"This change to ${s.Name} is lost: nothing reads ${s.Name} after it, and changing ${s.Name} doesn't change the value it was copied from.";
                Report(last.Span, DiagnosticSeverity.Warning, DiagnosticCodes.LostChange, message);
            }
        }

        private bool ReadOnNextIteration(MarkupElement fn, List<SymbolReference> refs, SymbolReference last)
        {
            // In a loop, the next turn may read what this one changed.
            MarkupElement at = result.Markup.FindElementAt(last.Span.Start);
            bool inLoop = at == null ? false : new[] { at }.Concat(at.Ancestors()).TakeWhile(a => a != fn).Any(a => catalog.GetElement(a.Name)?.IsLoop == true
                && refs.Any(r => r != last && a.Span.Contains(r.Span.Start)));
            if (inLoop)
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// True when <paramref name="at"/> is inside a function declared within <paramref name="fn"/> (a nested fn or a
        /// function value) that doesn't also hold the variable's declaration at <paramref name="declaredAt"/>.
        /// </summary>
        private bool InNestedFunction(int at, MarkupElement fn, int declaredAt)
        {
            MarkupElement element = result.Markup.FindElementAt(at);
            if (element != null && new[] { element }.Concat(element.Ancestors()).TakeWhile(a => a != fn)
                .Any(a => a.Name == "fn" && !a.Span.Contains(declaredAt)))
            {
                return true;
            }
            return lambdaSpans.Any(l => fn.Span.Contains(l.Start) && l.Contains(at) && !l.Contains(declaredAt));
        }

        /// <summary>True when nothing between the two references ends a statement (a line break or a ;).</summary>
        private bool SameStatement(SymbolReference first, SymbolReference later) =>
            source.Text.AsSpan(first.Span.End, Math.Max(0, later.Span.Start - first.Span.End)).IndexOfAny('\n', ';') < 0;

        /// <summary>True for a write that changes a field or item of the variable (<c>$a.b = 1</c>, <c>$a[0] += 1</c>), not the variable itself.</summary>
        private bool ChangesThrough(SymbolReference r)
        {
            int end = r.Span.End;
            return end < source.Text.Length && source.Text[end] is '.' or '[';
        }

        /// <summary>
        /// True for a script inside a folder kscript lib add installed (it holds a .kscript-lib.json receipt), up to the
        /// project's kscript.json.
        /// </summary>
        private bool InInstalledLibrary()
        {
            if (result.Path == null) return false;
            for (string dir = Path.GetDirectoryName(Path.GetFullPath(result.Path)); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                if (files.FileExists(Path.Combine(dir, LibraryDependency.ReceiptFileName))) return true;
                if (files.FileExists(Path.Combine(dir, "kscript.json"))) return false;
            }
            return false;
        }

        /// <summary>True if anything reads the symbol (or a symbol declared at the same place). A function calling itself doesn't count.</summary>
        private bool IsRead(Symbol symbol) =>
            SameDeclaration(symbol).Any(s => boundVariables.Contains(s) || mentionedInText.Contains(s) || uses[s].Any(r => !r.IsWrite && !(s.Kind == SymbolKind.Function && s.DeclaringElement.Span.Contains(r.Span.Start))));

        private IEnumerable<Symbol> SameDeclaration(Symbol symbol) =>
            symbol.DeclarationSpan.Length > 0 ? declarations[(symbol.Name, symbol.DeclarationSpan)] : new[] { symbol };

        private static bool Ignored(Symbol symbol) => symbol.Name.StartsWith("_", StringComparison.Ordinal);

        #region Functions

        /// <summary>
        /// True for a method of a type made from another (<c>type MultiplierEntry with [MicrowaveButton]</c>) that replaces
        /// a method of a type below it which something calls, or which another file declares (and may call).
        /// </summary>
        private bool ReplacesCalledMethod(Symbol fn)
        {
            if (fn.DeclaringElement?.Parent is not MarkupElement owner || !IsKScriptElementName(owner, "type")) return false;
            foreach (MarkupElement below in RefinementChain(owner).Skip(1))
            {
                MarkupElement replaced = below.ChildElements.FirstOrDefault(c => IsKScriptElementName(c, "fn") && c.GetAttributeValue("name")?.Trim() == fn.Name);
                if (replaced == null) continue;
                Symbol declared = result.Symbols.FirstOrDefault(s => s.Kind == SymbolKind.Function && s.DeclaringElement == replaced);
                return declared == null || IsRead(declared) || ReplacesCalledMethod(declared);
            }
            return false;
        }

        /// <summary>
        /// True for a method a contract asks for (<c>fn provide</c> in a type that extends Provider), and for the methods
        /// KScript.Run calls on a provider (start, deploy...): whatever uses the contract calls them.
        /// </summary>
        private bool ImplementsContract(Symbol s) => ImplementsContract(s.DeclaringElement, s.Name);

        private bool ImplementsContract(MarkupElement fn, string name)
        {
            if (fn?.Parent is not { Name: "type" } type || name == null) return false;
            // type AtLine with [Line]: its point() is the one Line's callers reach, whatever it reads of what they pass.
            if (WithNames(type) is [string parent] && result.RootScope.Lookup(TypeInference.WithoutTypeArguments(parent), type.Span.Start)?.Shape is TypeShape made
                && (made.Instance ?? made) is TypeShape parentShape && (parentShape.Methods.ContainsKey(name) || result.DeclaredMethod(parentShape, name) != null))
                return true;
            if (type.GetAttributeValue("extends")?.Trim() is not string contract) return false;
            // A provider is a library other providers and environments call into ($docker->build_image() from a deploy
            // provider), and a project adds it whole: none of its methods is dead because this project doesn't call it.
            if (contract == KScript.Projects.RunEnvironments.ProviderContract) return true;
            return result.RootScope.Lookup(contract, type.Span.Start)?.Shape.Instance?.Signatures.ContainsKey(name) == true;
        }

        private HashSet<Symbol> CheckUnusedFunctions(Func<ProjectUses> project)
        {
            HashSet<Symbol> unused = new HashSet<Symbol>();
            if (Kind != DocumentKind.Script)
            {
                return unused;
            }

            List<Symbol> candidates = UnusedFunctionCandidates();
            if (candidates.Count == 0)
            {
                return unused;
            }

            // A variant's method that replaces its parent's is called wherever the parent's is: on a value of the variant.
            candidates.RemoveAll(ReplacesCalledMethod);

            // Middleware named in kscript.json (http.middleware) is called by the server.
            HashSet<string> mentioned = ConfigMentions();
            candidates.RemoveAll(s => mentioned.Contains(s.Name));
            if (result.Path != null && candidates.Any(s => s.Name == "configure" && s.DeclaringElement.Parent?.Name == "kscript")
                && IsProjectConfigScript(result.Path))
            {
                candidates.RemoveAll(s => s.Name == "configure" && s.DeclaringElement.Parent?.Name == "kscript");
            }
            string component = result.Path == null ? null : Path.ChangeExtension(result.Path, ".html");
            if (component != null && global::KScript.Pages.TemplateContract.CompanionPath(component) == result.Path
                && (files.FileExists(component) || files.FileExists(Path.ChangeExtension(component, ".md"))))
            {
                candidates.RemoveAll(s => s.Name == "load" && s.DeclaringElement.Parent?.Name == "kscript");
            }
            foreach (Symbol fn in candidates)
            {
                ProjectUses uses = project();
                if (uses.Uses(fn.ProjectUseName, function: true))
                {
                    continue;
                }
                unused.Add(fn);
                if (fn.DeclaringElement.Parent?.Parent == null && IsRouteHandler(fn.DeclaringElement))
                {
                    // A controller action no route reaches yet, or middleware no route uses yet: it is waiting
                    // for its route, not dead code to delete.
                    Report(fn.DeclarationSpan, DiagnosticSeverity.Warning, DiagnosticCodes.UnusedFunction,
                        IsMiddleware(fn.DeclaringElement)
                            ? $"No route uses the middleware {fn.Name} yet. Import it in a route file and add Middleware(use: {fn.Name}), or remove it if it isn't needed."
                            : $"No route reaches {fn.Name} yet. Add a route to it, or remove it if it isn't needed.");
                    continue;
                }
                string message = $"The function {fn.Name} is never called."
                    + (uses.Importers.Count > 0 ? $" {ImporterText(uses)} this script but {(uses.Importers.Count == 1 ? "doesn't" : "don't")} call it." : string.Empty);
                Report(fn.DeclarationSpan, DiagnosticSeverity.Warning, DiagnosticCodes.UnusedFunction, message,
                    new[] { RemoveElementFix(fn.DeclaringElement, $"Remove the function {fn.Name}"), PrefixFix(fn) });
            }
            return unused;
        }

        private List<Symbol> UnusedFunctionCandidates()
        {
            List<Symbol> candidates = result.Symbols
                .Where(s => s.Kind == SymbolKind.Function && s.SourcePath == null && s.DeclaringElement?.Name == "fn" && s.DeclaringElement.Parent?.Name != "extend"
                    // A component's render and style are called by whatever draws it.
                    && !(KScript.Runtime.MethodSignature.Component.Any(m => m.Name == s.Name) && ComponentScript.IsComponentType(s.DeclaringElement.Parent))
                    // The entry function (fn main) runs by itself when the script runs.
                    && !IsEntryFunction(s)
                    // fn area(): int; has no body to run: the types that write it are what a call runs.
                    && s.DeclaringElement.GetAttribute("signature") == null
                    // operator +(other) runs wherever $a + $b has one of the type's records on the left.
                    && s.DeclaringElement.GetAttribute("operator") == null
                    // An environment's build runs when kscript picks it; a provider's methods when an environment uses it.
                    && s.DeclaringElement.Parent?.Name != "environment" && !ImplementsContract(s)
                    && !Ignored(s) && s.Doc?.IsPublic != true && !IsRead(s))
                .ToList();
            return candidates;
        }

        private string ImporterText(ProjectUses uses)
        {
            string first = directory != null ? System.IO.Path.GetRelativePath(directory, uses.Importers[0]).Replace('\\', '/') : uses.Importers[0];
            return uses.Importers.Count == 1 ? first + " imports" : $"{first} and {uses.Importers.Count - 1} other file{(uses.Importers.Count == 2 ? string.Empty : "s")} import";
        }

        private bool IsProjectConfigScript(string path)
        {
            for (string dir = directory; dir != null; dir = System.IO.Path.GetDirectoryName(dir))
            {
                string manifest = System.IO.Path.Combine(dir, ProjectConfig.FileName);
                if (files.ReadText(manifest) is not string json) continue;
                try
                {
                    var project = ParseProject(json, manifest, files.FileExists, files.ReadText);
                    return KScript.Runtime.ConfigLoader.IsConfiguredScript(project.ConfigOptions(), System.IO.Path.GetFullPath(path));
                }
                catch (ProjectConfigException)
                {
                    return false;
                }
            }
            return false;
        }

        /// <summary>Every string in the nearest kscript.json, and the part of each before a ':' (throttle:30).</summary>
        private HashSet<string> ConfigMentions()
        {
            HashSet<string> found = new HashSet<string>(StringComparer.Ordinal);
            for (string dir = directory; dir != null; dir = System.IO.Path.GetDirectoryName(dir))
            {
                string file = System.IO.Path.Combine(dir, ProjectConfig.FileName);
                if (!files.FileExists(file))
                {
                    continue;
                }
                foreach (Match m in Regex.Matches(files.ReadText(file) ?? string.Empty, "\"((?:[^\"\\\\]|\\\\.)*)\""))
                {
                    string value = m.Groups[1].Value.Trim();
                    found.Add(value);
                    found.Add(value.Split(':')[0].Trim());
                }
                break;
            }
            return found;
        }

        #endregion

        #region Variables

        private void CheckUnusedVariables(bool projectWide, Func<ProjectUses> project)
        {
            MarkupElement root = result.Markup.RootElements.FirstOrDefault();
            List<Symbol> exported = new List<Symbol>();
            foreach (Symbol s in result.Symbols)
            {
                if (SkipUnusedVariable(s)) continue;
                // A script's top-level constants are exported, like its functions.
                if (Kind == DocumentKind.Script && s.IsConst && s.DeclaringElement.Parent == root)
                {
                    exported.Add(s);
                    continue;
                }
                ReportUnusedVariable(s, null);
            }

            if (!projectWide)
            {
                return;
            }
            foreach (Symbol s in exported)
            {
                ProjectUses uses = project();
                if (!uses.Uses(s.Name))
                {
                    ReportUnusedVariable(s, uses);
                }
            }
        }

        private bool SkipUnusedVariable(Symbol s)
        {
            if ((s.Kind != SymbolKind.Variable && s.Kind != SymbolKind.Constant && s.Kind != SymbolKind.LoopVariable)
                || s.SourcePath != null || s.DeclaringElement == null || s.DeclarationSpan.Length == 0 || Ignored(s))
            {
                return true;
            }
            // Types and enums are used by name in params and type attributes, which aren't references.
            if (s.EnumValues != null || s.Shape.Type == KType.Type || s.DeclaringElement.Name == "type" || s.DeclaringElement.Name == "enum" || s.DeclaringElement.Name == "error" || s.DeclaringElement.Name == "job" || s.DeclaringElement.Name == "event")
            {
                return true;
            }
            // A page's variables can be read by its layout and components, so only a function's locals are checked there.
            if (Kind != DocumentKind.Script && s.DeclaringElement.Name != "fn" && !s.DeclaringElement.Ancestors().Any(a => a.Name == "fn"))
            {
                return true;
            }
            if (IsRead(s))
            {
                return true;
            }
            return false;
        }

        private void ReportUnusedVariable(Symbol s, ProjectUses project)
        {
            bool written = SameDeclaration(s).Any(x => uses[x].Any(r => r.IsWrite));
            string what = s.IsConst ? "The constant" : s.Kind == SymbolKind.LoopVariable ? "The loop variable" : "The variable";
            string message = written ? $"{what} ${s.Name} is set but its value is never read." : $"{what} ${s.Name} is never used.";
            if (project?.Importers.Count > 0)
            {
                message += $" {ImporterText(project)} this script but {(project.Importers.Count == 1 ? "doesn't" : "don't")} use it.";
            }

            List<QuickFix> fixes = new List<QuickFix>();
            if (!written && IsRemovableDeclaration(s))
            {
                // A value that does work (a call) may be there for what it does: the call stays, or there is no fix.
                MarkupElement e = s.DeclaringElement;
                ExprNode value = null;
                int valueStart = -1;
                foreach (ExpressionRegion region in result.Regions.Where(r => r.Element == e && r.Parse != null))
                {
                    if (region.Kind == RegionKind.Statements
                        && region.Parse.Nodes.OfType<AssignmentNode>().FirstOrDefault(n => region.Source.ToSource(n.Span).Contains(s.DeclarationSpan.Start)) is AssignmentNode assigned)
                    {
                        value = assigned.Value;
                    }
                    else if (region.Kind == RegionKind.Expression && region.Attribute?.Name == "value")
                    {
                        value = region.Parse.Root;
                    }
                    if (value != null)
                    {
                        valueStart = region.Source.ToSource(value.Span).Start;
                        break;
                    }
                }
                bool doesWork = value == null
                    ? source.Text.AsSpan(e.Span.Start, e.Span.Length).IndexOfAny('@', '(') >= 0
                    : value.DescendantsAndSelf().Any(n => n is CommandCallNode or MethodCallNode or CallNode or PipeNode);
                if (!doesWork)
                {
                    fixes.Add(RemoveElementFix(e, $"Remove ${s.Name}"));
                }
                else if (IsCode && value is CommandCallNode or MethodCallNode or CallNode && valueStart > e.Span.Start
                    && source.Text[valueStart] is '@' or '$' && result.Regions.Count(r => r.Element == e) == 1)
                {
                    fixes.Add(new QuickFix($"Remove ${s.Name} and keep the call", new TextChange(TextSpan.FromBounds(e.Span.Start, valueStart), string.Empty)));
                }
            }
            fixes.Add(PrefixFix(s));
            Report(s.DeclarationSpan, DiagnosticSeverity.Warning, DiagnosticCodes.UnusedVariable, message, fixes);
        }

        /// <summary>A &lt;let&gt; or &lt;const&gt; (or a .kscript assignment) that declares only this name can be deleted.</summary>
        private bool IsRemovableDeclaration(Symbol s)
        {
            MarkupElement e = s.DeclaringElement;
            bool removable = e.Name == "let" || e.Name == "const" || (e.Name == "do" && result.Markup.Syntax == SourceSyntax.Code);
            return removable && result.Symbols.Where(x => x.DeclaringElement == e && x.Kind != SymbolKind.Parameter).Select(x => x.DeclarationSpan).Distinct().Count() == 1;
        }

        #endregion

        #region Parameters

        private void CheckUnusedParameters(HashSet<Symbol> unusedFunctions, Func<ProjectUses> project)
        {
            foreach ((MarkupElement fn, List<Symbol> parameters) in functionParameters)
            {
                // An unused function is reported once, not once more for each of its parameters.
                // A policy's abilities are always handed the user and the record, whichever of them one reads.
                // A contract's method (fn provide(setup: Setup)) and an environment's build take what their caller passes.
                if (fn.GetAttribute("signature") != null || fn.Parent?.Name is "policy" or "listener" or "environment" || unusedFunctions.Any(f => f.DeclaringElement == fn)
                    || ImplementsContract(fn, fn.GetAttributeValue("name")?.Trim()))
                {
                    continue;
                }
                for (int i = 0; i < parameters.Count; i++)
                {
                    Symbol p = parameters[i];
                    if (Ignored(p) || IsRead(p) || uses[p].Any(r => r.IsWrite && ChangesThrough(r)))
                    {
                        continue;
                    }
                    // A fix must leave every call working. Calls in this file say what they pass; a method's calls
                    // and the calls other files make aren't known here, so those get no fix that changes the signature.
                    (int, string) key = (fn.Span.Start, p.Name);
                    bool nested = fn.Parent?.Name == "fn";
                    bool callsKnown = nested || ((fn.Parent == null || fn.Parent.Name == "kscript")
                        && project != null && !project().Uses(fn.GetAttributeValue("name")?.Trim(), function: true));
                    List<QuickFix> fixes = new List<QuickFix>();
                    if (callsKnown && i == parameters.Count - 1 && !callArguments.ContainsKey(key))
                    {
                        fixes.Add(RemoveParameterFix(fn, p, first: i == 0));
                    }
                    if (callsKnown)
                    {
                        namedArgumentUses.TryGetValue(key, out List<TextSpan> named);
                        fixes.Add(PrefixFix(p, named));
                    }
                    Report(p.DeclarationSpan, DiagnosticSeverity.Warning, DiagnosticCodes.UnusedParameter, $"The parameter ${p.Name} is never used.", fixes);
                }
            }

            // A lambda's caller decides what it is passed, so only the parameters after the last one it reads are reported.
            foreach (List<Symbol> parameters in lambdaParameters)
            {
                int lastRead = parameters.FindLastIndex(IsRead);
                foreach (Symbol p in parameters.Skip(lastRead + 1).Where(p => !Ignored(p)))
                {
                    Report(p.DeclarationSpan, DiagnosticSeverity.Warning, DiagnosticCodes.UnusedParameter, $"The lambda parameter ${p.Name} is never used.", new[] { PrefixFix(p) });
                }
            }
        }

        /// <summary>Removes the last parameter of a function, with the comma before it (or the whole params="..." when it is the only one).</summary>
        private QuickFix RemoveParameterFix(MarkupElement fn, Symbol p, bool first)
        {
            string title = $"Remove the parameter ${p.Name}";
            MarkupAttribute attr = fn.GetAttribute("params");
            TextSpan value = TrimmedSpan(attr.Value);
            if (!first)
            {
                int comma = source.Text.LastIndexOf(',', p.DeclarationSpan.Start - 1, p.DeclarationSpan.Start - value.Start);
                return new QuickFix(title, new TextChange(TextSpan.FromBounds(comma, value.End), string.Empty));
            }
            if (result.Markup.Syntax == SourceSyntax.Code)
            {
                return new QuickFix(title, new TextChange(value, string.Empty));
            }
            int start = attr.Span.Start;
            while (start > 0 && (source.Text[start - 1] == ' ' || source.Text[start - 1] == '\t'))
            {
                start--;
            }
            return new QuickFix(title, new TextChange(TextSpan.FromBounds(start, attr.Span.End), string.Empty));
        }

        #endregion

        #region Imports

        private void CheckUnusedImports()
        {
            HashSet<string> documented = TypesNamedInDocs();
            bool Used(Symbol s) => IsRead(s) || documented.Contains(s.Name);
            HashSet<string> packages = new HashSet<string>(StringComparer.Ordinal);
            foreach (MarkupElement e in result.Markup.DescendantElements().Where(x => IsKScriptElementName(x, "import")).ToList())
            {
                if (e.GetAttribute("package")?.Value is DecodedText package)
                {
                    CheckPackageUse(packages, e, package);
                    continue;
                }

                Symbol alias = result.Symbols.FirstOrDefault(s => s.Kind == SymbolKind.Import && s.DeclaringElement == e);
                List<Symbol> brought = result.Symbols.Where(s => s.DeclaringElement == e && s.SourcePath != null && s.Kind != SymbolKind.Import).ToList();
                // names="a, b" declares each name where it is written; a bare import brings every export in at src.
                List<Symbol> named = brought.Where(s => result.References.Any(r => r.IsDeclaration && r.Symbol == s)).ToList();
                List<Symbol> all = brought.Except(named).ToList();
                string src = e.GetAttributeValue("path")?.Trim();

                bool aliasUnused = alias != null && alias.Shape.Fields.Count > 0 && !uses[alias].Any();
                List<Symbol> unusedNames = named.Where(s => !Used(s) && !result.Diagnostics.Any(d => d.Span.Equals(s.DeclarationSpan) && d.Code == DiagnosticCodes.UndefinedFunction)).ToList();
                bool nothingUsed = (alias == null || aliasUnused) && unusedNames.Count == named.Count;

                ReportUnusedImportNames(e, alias, aliasUnused, unusedNames, nothingUsed);
                if (alias == null && named.Count == 0 && all.Count > 0 && !all.Any(Used) && e.GetAttribute("path")?.Value is DecodedText srcValue)
                {
                    Report(TrimmedSpan(srcValue), DiagnosticSeverity.Warning, DiagnosticCodes.UnusedImport, $"Nothing from {src} is used.", new[] { RemoveElementFix(e, "Remove the import") });
                }
            }
        }

        private void CheckPackageUse(HashSet<string> packages, MarkupElement e, DecodedText package)
        {
            // import KScript.IO twice: the second brings nothing the first didn't.
            string name = package.Value.Trim();
            if (e.GetAttribute("as") == null && !packages.Add(name))
            {
                Report(TrimmedSpan(package), DiagnosticSeverity.Warning, DiagnosticCodes.UnusedImport,
                    $"{name} is already imported above, so this import brings nothing new.", new[] { RemoveElementFix(e, "Remove the import") });
                return;
            }
            CheckPackageImport(e, package);
        }

        private void ReportUnusedImportNames(MarkupElement e, Symbol alias, bool aliasUnused, List<Symbol> unusedNames, bool nothingUsed)
        {
            if (aliasUnused)
            {
                Report(alias.DeclarationSpan, DiagnosticSeverity.Warning, DiagnosticCodes.UnusedImport, $"Nothing imported as {alias.Name} is used.",
                    new[] { nothingUsed ? RemoveElementFix(e, "Remove the import") : RemoveAttributeFix(e.GetAttribute("as"), IsCode ? $"Remove as {alias.Name}" : $"Remove as=\"{alias.Name}\"") });
            }
            foreach (Symbol s in unusedNames)
            {
                QuickFix fix = nothingUsed && unusedNames.Count == 1 ? null : RemoveFromListFix(s.DeclarationSpan, $"Remove {s.Name} from the import");
                fix ??= nothingUsed ? RemoveElementFix(e, "Remove the import") : RemoveAttributeFix(e.GetAttribute("names"), $"Remove names=\"{s.Name}\"");
                Report(s.DeclarationSpan, DiagnosticSeverity.Warning, DiagnosticCodes.UnusedImport, $"{s.Name} is imported but never used.", new[] { fix });
            }
        }

        /// <summary>
        /// The type names functions' docs give as what they return (<c>@returns Person[]</c>), so a type imported only
        /// for the docs (and the OpenAPI document made from them) counts as used.
        /// </summary>
        private HashSet<string> TypesNamedInDocs()
        {
            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
            foreach (MarkupElement fn in result.Markup.DescendantElements().Where(x => x.Name == "fn" && x.Documentation != null))
            {
                string returns = DocComment.Parse(fn.Documentation)?.Returns;
                if (string.IsNullOrWhiteSpace(returns))
                {
                    continue;
                }
                string word = new string(returns.TrimStart().TakeWhile(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
                if (word.Length > 0)
                {
                    names.Add(word);
                }
            }
            return names;
        }

        /// <summary>
        /// ->convert(from: markdown, to: html) is written by KScript.Markdown or KScript.Document, so either import is in use.
        /// </summary>
        private void NoteConversionPackages(MethodCallNode m, TypeShape receiver)
        {
            if (m.Name != "convert") return;
            string Word(string name) => m.Arguments.FirstOrDefault(a => a.Name == name)?.Value is IdentifierNode id ? id.Name : null;
            bool markdown = Word("from") == "markdown" || receiver.Type == KType.Markdown;
            if (markdown && Word("to") == "html")
            {
                usedPackages.Add("KScript.Markdown");
                usedPackages.Add("KScript.Document");
            }
        }

        private void CheckPackageImport(MarkupElement e, DecodedText value)
        {
            string package = catalog.FindPackage(value.Value.Trim());
            if (!ChecksImports || package == null || package == "KScript.Core")
            {
                return;
            }
            Symbol alias = result.Symbols.FirstOrDefault(s => s.Kind == SymbolKind.Import && s.DeclaringElement == e);
            if ((alias != null && uses[alias].Any()) || PackageUsed(package) || PackageSourceUsed(package)
                || (package == "KScript.Web" && result.Markup.DescendantElements()
                    .Any(type => type.Name == "type" && type.GetAttributeValue("extends") == ComponentScript.Contract)))
            {
                return;
            }
            // In a route file, importing KScript.Auth turns on the CSRF check for its web routes.
            if (package == "KScript.Auth" && result.Markup.RootElements.Any(r => r.Name == "KScript.Routes" || r.ChildElements.Any(c => c.Name == "Routes")))
            {
                return;
            }
            Report(TrimmedSpan(value), DiagnosticSeverity.Warning, DiagnosticCodes.UnusedImport, $"Nothing from {package} is used.", new[] { RemoveElementFix(e, "Remove the import") });
        }

        /// <summary>True if the script uses something one of the package's own scripts declares: <c>extends Ownable</c>, or a call.</summary>
        private bool PackageSourceUsed(string package)
        {
            var declared = result.Symbols.Where(s => s.SourcePath != null && packageScripts.GetValueOrDefault(s.SourcePath) == package).ToList();
            if (declared.Count == 0) return false;
            var names = new HashSet<string>(declared.Select(s => s.Name), StringComparer.Ordinal);
            return declared.Any(s => uses[s].Any())
                || result.Markup.DescendantElements().Any(x => WithNames(x).Any(n => names.Contains(TypeInference.WithoutTypeArguments(n))));
        }

        /// <summary>True if the script uses an element, command, method or variable of the package, or of a package that needs it.</summary>
        private bool PackageUsed(string package)
        {
            HashSet<string> used = new HashSet<string>(usedPackages, StringComparer.OrdinalIgnoreCase);
            foreach (SymbolReference r in result.References.Where(r => r.Symbol.Kind == SymbolKind.BuiltIn))
            {
                if (catalog.PackageOfVariable(r.Symbol.Name) is string p)
                {
                    used.Add(p);
                }
            }
            return used.Any(u => catalog.WithRequired(u).Contains(package, StringComparer.OrdinalIgnoreCase));
        }

        #endregion

        #region Fixes

        /// <summary>Renames the symbol (its declaration and every write) to _name, which marks it as unused on purpose.</summary>
        private QuickFix PrefixFix(Symbol symbol, IEnumerable<TextSpan> namedArguments = null)
        {
            List<TextSpan> spans = new List<TextSpan> { symbol.DeclarationSpan };
            spans.AddRange(namedArguments ?? Enumerable.Empty<TextSpan>());
            foreach (Symbol s in SameDeclaration(symbol))
            {
                spans.AddRange(uses[s].Select(r => r.Span));
            }
            TextChange[] changes = spans.Distinct().OrderBy(s => s.Start).Select(s => new TextChange(new TextSpan(s.Start, 0), "_")).ToArray();
            return new QuickFix($"Rename to _{symbol.Name} (unused on purpose)", changes);
        }

        /// <summary>Deletes an element, with its doc comment, and the lines it was on when nothing else is on them.</summary>
        private QuickFix RemoveElementFix(MarkupElement e, string title)
        {
            int start = e.Span.Start;
            List<MarkupNode> siblings = e.Parent?.Children ?? result.Markup.Children;
            for (int i = siblings.IndexOf(e) - 1; i >= 0; i--)
            {
                if (siblings[i] is MarkupText t && t.IsWhitespace)
                {
                    continue;
                }
                if (siblings[i] is MarkupComment c && c.IsDoc)
                {
                    start = c.Span.Start;
                }
                break;
            }
            if (result.Markup.Syntax == SourceSyntax.Code)
            {
                // /// doc lines above a .kscript declaration.
                for (int line = source.GetPosition(start).Line - 1; line >= 0; line--)
                {
                    int lineStart = source.GetOffset(line, 0);
                    int lineEnd = source.Text.IndexOf('\n', lineStart);
                    if (!source.Text.Substring(lineStart, lineEnd - lineStart).TrimStart().StartsWith("///", StringComparison.Ordinal))
                    {
                        break;
                    }
                    start = lineStart;
                }
            }
            return new QuickFix(title, new TextChange(WholeLines(TextSpan.FromBounds(start, e.Span.End)), string.Empty));
        }

        /// <summary>Deletes an attribute and the space before it.</summary>
        private QuickFix RemoveAttributeFix(MarkupAttribute attr, string title)
        {
            int start = attr.Span.Start;
            while (start > 0 && char.IsWhiteSpace(source.Text[start - 1]))
            {
                start--;
            }
            return new QuickFix(title, new TextChange(TextSpan.FromBounds(start, attr.Span.End), string.Empty));
        }

        /// <summary>Deletes a name from a comma-separated list (names="a, b"), with the comma that goes with it; null if it is the only name.</summary>
        private QuickFix RemoveFromListFix(TextSpan name, string title)
        {
            string t = source.Text;
            int after = name.End;
            while (after < t.Length && (t[after] == ' ' || t[after] == '\t'))
            {
                after++;
            }
            if (after < t.Length && t[after] == ',')
            {
                after++;
                while (after < t.Length && (t[after] == ' ' || t[after] == '\t'))
                {
                    after++;
                }
                return new QuickFix(title, new TextChange(TextSpan.FromBounds(name.Start, after), string.Empty));
            }
            int before = name.Start;
            while (before > 0 && (t[before - 1] == ' ' || t[before - 1] == '\t'))
            {
                before--;
            }
            return before > 0 && t[before - 1] == ','
                ? new QuickFix(title, new TextChange(TextSpan.FromBounds(before - 1, name.End), string.Empty))
                : null;
        }

        /// <summary>The span grown to whole lines (with the line break) when only spaces share its lines.</summary>
        private TextSpan WholeLines(TextSpan span)
        {
            string t = source.Text;
            int start = span.Start;
            int end = span.End;
            while (start > 0 && (t[start - 1] == ' ' || t[start - 1] == '\t'))
            {
                start--;
            }
            while (end < t.Length && (t[end] == ' ' || t[end] == '\t' || t[end] == '\r'))
            {
                end++;
            }
            if ((start > 0 && t[start - 1] != '\n') || (end < t.Length && t[end] != '\n'))
            {
                return span;
            }
            return TextSpan.FromBounds(start, end < t.Length ? end + 1 : end);
        }

        #endregion
    }
}
