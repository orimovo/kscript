using KScript.Metadata;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Analysis
{
    /// <summary>
    /// A type's factory, <c>factory(label) =&gt; try each $label |&gt; NumberEntry, MultiplierEntry</c>: each type it tries
    /// must be made from the type (the factory gives back a value of the type), and never the type itself, whose call
    /// would run the factory again. The words are the runtime's (<see cref="TypeFactory"/>). The list of variants it
    /// replaced is reported where it is written.
    /// </summary>
    public sealed partial class Analyzer
    {
        private void CheckFactory(MarkupElement e, TypeShape instance)
        {
            if (!IsKScriptElementName(e, "type")) return;
            if (e.GetAttribute(TypeFactory.RetiredRule) is { Value: not null } retired)
            {
                Report(OptionSpan(retired), DiagnosticSeverity.Error, DiagnosticCodes.InvalidAttributeValue, TypeFactory.VariantsRetired(retired.Value.Value));
            }
            if (instance?.RefinementBase != null) CheckBodilessMethods(e);
            if (instance?.RefinementBase == null || e.GetAttribute(TypeFactory.Rule) is not { Value: not null } factory) return;
            string owner = instance.Name;
            ExpressionRegion region = result.Regions.FirstOrDefault(r => r.Attribute == factory);
            if (region?.Parse?.Root == null) return;
            // factory: $value->upper() gives text, not a value of the type: known here when what it gives is a built-in's.
            ExprNode made = region.Parse.Root is LambdaNode { Body: ExprNode body } ? body : region.Parse.Root;
            TypeShape gives = Infer(made, region);
            if (!gives.IsVague && gives.Type is not (KType.Any or KType.Null) && gives.RefinementBase == null && gives.Name == null && made is not TryEachNode)
            {
                Report(region.Source.ToSource(made.Span), DiagnosticSeverity.Error, DiagnosticCodes.TypeMismatch, TypeFactory.NotItsType(owner, Article(gives.Display())));
            }
            foreach (TryEachNode tryEach in Descendants(region.Parse.Root).OfType<TryEachNode>())
            {
                foreach (ExprNode item in tryEach.Items)
                {
                    if (item is not IdentifierNode { } named) continue;
                    string name = named.Name;
                    TextSpan span = region.Source.ToSource(item.Span);
                    if (name == owner)
                    {
                        Report(span, DiagnosticSeverity.Error, DiagnosticCodes.InvalidAttributeValue, TypeFactory.CallsItself(owner));
                        continue;
                    }
                    MarkupElement child = TypeElementNamed(name);
                    if (child == null) continue;
                    List<string> chain = RefinementChain(child).Skip(1).Select(t => t.GetAttributeValue("name")?.Trim()).ToList();
                    if (!chain.Contains(owner))
                    {
                        List<string> bases = WithNames(child);
                        Report(span, DiagnosticSeverity.Error, DiagnosticCodes.InvalidAttributeValue,
                            TypeFactory.NotAChild(owner, name, bases.Count == 0 ? null : string.Join(", ", bases)));
                    }
                }
            }
        }

        /// <summary>
        /// Methods a type made from one other type declares without a body (<c>fn dest(): string[];</c>): only a type with a
        /// factory may, and each type the factory makes, with no factory of its own, writes every one its parents declare.
        /// The runtime says the same words when the types are declared.
        /// </summary>
        private void CheckBodilessMethods(MarkupElement e)
        {
            string name = e.GetAttributeValue("name")?.Trim();
            if (string.IsNullOrEmpty(name)) return;
            bool hasFactory = e.GetAttribute(TypeFactory.Rule) != null;
            if (!hasFactory)
            {
                foreach (MarkupElement signature in BodilessMethods(e))
                    Report(NameOf(signature), DiagnosticSeverity.Error, DiagnosticCodes.InvalidAttributeValue,
                        TypeFactory.SignatureNeedsFactory(name, KScript.Runtime.MethodSignature.From(signature).Display));
            }
            if (hasFactory) return;
            List<MarkupElement> chain = RefinementChain(e);
            foreach (MarkupElement parent in chain.Skip(1))
            {
                string owner = parent.GetAttributeValue("name")?.Trim();
                foreach (MarkupElement signature in BodilessMethods(parent))
                {
                    var wanted = KScript.Runtime.MethodSignature.From(signature);
                    // The nearest type, from this one up to the parent, that writes the method.
                    MarkupElement written = chain.TakeWhile(t => t != parent)
                        .Select(t => t.ChildElements.FirstOrDefault(c => IsKScriptElementName(c, "fn") && c.GetAttribute("signature") == null
                            && c.GetAttributeValue("name")?.Trim() == wanted.Name))
                        .FirstOrDefault(fn => fn != null);
                    if (wanted.Problem(written) is string problem)
                        Report(written != null ? NameOf(written) : NameOf(e), DiagnosticSeverity.Error, DiagnosticCodes.InvalidAttributeValue,
                            TypeFactory.MustImplement(name, problem, owner));
                }
            }
        }

        private static TextSpan NameOf(MarkupElement declaration) =>
            declaration.GetAttribute("name") is { Value: not null } named ? TrimmedSpan(named.Value) : declaration.NameSpan;

        private IEnumerable<MarkupElement> BodilessMethods(MarkupElement type) =>
            type.ChildElements.Where(c => IsKScriptElementName(c, "fn") && c.GetAttribute("signature") != null);

        /// <summary>
        /// The types made directly from <paramref name="parent"/> (<c>type X with [Parent]</c>) in this file, the files it
        /// imports and the project's native type files, in the order they are found: what a factory's <c>try each</c> offers.
        /// </summary>
        internal IEnumerable<string> FactoryCandidates(string parent)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (MarkupDocument doc in ImportedDocuments().Prepend(result.Markup))
            {
                foreach (MarkupElement type in doc.DescendantElements().Where(t => IsKScriptElementName(t, "type")))
                {
                    List<string> bases = WithNames(type);
                    string name = type.GetAttributeValue("name")?.Trim();
                    if (bases.Count == 1 && TypeInference.WithoutTypeArguments(bases[0]) == parent && !string.IsNullOrEmpty(name) && seen.Add(name))
                        yield return name;
                }
            }
        }

        /// <summary>
        /// <paramref name="type"/> and every type made from it, however far down (<c>type X with [Parent]</c> or
        /// <c>type X extends Parent</c>), in this file, its imports and the project's native type files: what
        /// <c>->type()</c> can give for a value of <paramref name="type"/>. Just the type when nothing is made from it.
        /// </summary>
        internal IEnumerable<string> TypeFamily(string type)
        {
            List<MarkupElement> types = ImportedDocuments().Prepend(result.Markup)
                .SelectMany(doc => doc.DescendantElements().Where(t => IsKScriptElementName(t, "type"))).ToList();
            var seen = new HashSet<string>(StringComparer.Ordinal) { type };
            var queue = new Queue<string>(seen);
            yield return type;
            while (queue.Count > 0)
            {
                string parent = queue.Dequeue();
                foreach (MarkupElement child in types)
                {
                    string name = child.GetAttributeValue("name")?.Trim();
                    if (string.IsNullOrEmpty(name) || seen.Contains(name)) continue;
                    List<string> bases = WithNames(child);
                    bool made = bases.Count == 1 && TypeInference.WithoutTypeArguments(bases[0]) == parent
                        || child.GetAttributeValue("extends")?.Trim() == parent;
                    if (!made) continue;
                    seen.Add(name);
                    queue.Enqueue(name);
                    yield return name;
                }
            }
        }
    }
}
