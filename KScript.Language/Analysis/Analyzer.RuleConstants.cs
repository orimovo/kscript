using KScript.Metadata;
using KScript.Runtime;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Analysis
{
    /// <summary>
    /// Type rules that name a const instead of a written value (see <see cref="RuleConstants"/>): <c>pattern: $name_line</c>,
    /// <c>min: $shortest</c>, <c>one_of: words.sizes</c>, <c>string(pattern: $slug_re)</c>. The const's written value is
    /// read here, before the script runs, so a pattern's named groups, a min or a one_of list are checked and offered as if
    /// written in place. A const whose value isn't written plainly (one made by a call) leaves the rule unchecked.
    /// </summary>
    public sealed partial class Analyzer
    {
        /// <summary>
        /// Rule <paramref name="rule"/> of <paramref name="type"/>: its written text, or the plain value of the const it
        /// names (a <see cref="RegexValue"/>, number, text or list), or null when it isn't written or can't be known.
        /// </summary>
        private object RuleValue(MarkupElement type, string rule)
        {
            string written = type.GetAttribute(rule)?.ValueText;
            if (written == null) return null;
            if (!RuleConstants.TryRead(written, out string alias, out string name)) return written;
            if (alias != null && !IsImportAlias(type, alias)) return written;
            return ConstValue(type, alias, name, 0);
        }

        /// <summary>Type arguments with each const they name read as its plain value; one that can't be known is left out.</summary>
        private IReadOnlyDictionary<string, object> KnownArguments(IReadOnlyDictionary<string, object> args)
        {
            if (args == null || !args.Values.Any(v => v is ConstArgument)) return args;
            var known = new ScriptMap(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> kv in args)
            {
                if (kv.Value is not ConstArgument constant) known[kv.Key] = kv.Value;
                else if (constant.Alias != null && !IsImportAlias(null, constant.Alias)) known[kv.Key] = constant.Written;
                else if (ConstValue(null, constant.Alias, constant.Name, 0) is object value) known[kv.Key] = value;
            }
            return known;
        }

        private bool IsImportAlias(MarkupElement owner, string alias) =>
            InThisDocument(owner) && result.RootScope?.Lookup(alias, int.MaxValue) is { Kind: SymbolKind.Import };

        /// <summary>
        /// The plain value of the const <c>$name</c> (or <c>alias.name</c>) seen from <paramref name="owner"/>: a top-level
        /// const of the owner's own file, or one this file imports. Null when there's none or its value isn't plain.
        /// </summary>
        private object ConstValue(MarkupElement owner, string alias, string name, int depth)
        {
            if (depth > 8) return null;
            string text = null;
            MarkupElement root = owner == null ? result.Markup.RootElements.FirstOrDefault() : DocumentRoot(owner);
            if (alias == null && TopLevelConst(root, name) is MarkupElement declaration)
            {
                text = declaration.GetAttributeValue("value");
            }
            else if (InThisDocument(owner))
            {
                Symbol symbol = alias == null
                    ? result.RootScope?.Lookup(name, int.MaxValue)
                    : result.RootScope?.Lookup(alias, int.MaxValue) is { Kind: SymbolKind.Import } import && import.Members.TryGetValue(name, out Symbol member) ? member : null;
                if (symbol is { Kind: SymbolKind.Constant, SourcePath: not null }) text = symbol.ConstantText;
            }
            if (string.IsNullOrWhiteSpace(text)) return null;
            ParseResult parsed = ExpressionParser.ParseExpression(text.Trim());
            if (!parsed.Success) return null;
            // const $b = $a: the value of $a, from the same file.
            if (parsed.Root is VariableNode { Name: { Length: > 0 } other } && alias == null) return ConstValue(owner, null, other, depth + 1);
            object value = TypeRules.PlainValue(parsed.Root);
            return value is TypeRules.Unplain ? null : value;
        }

        private static MarkupElement TopLevelConst(MarkupElement root, string name) =>
            root?.ChildElements.FirstOrDefault(e => (e.Name == "const" || (e.Name == "let" && IsYes(e.GetAttributeValue("const"))))
                && e.GetAttributeValue("name")?.Trim().TrimStart('$') == name);

        private static MarkupElement DocumentRoot(MarkupElement e)
        {
            while (e.Parent != null) e = e.Parent;
            return e;
        }

        private bool InThisDocument(MarkupElement e) => e == null || result.Markup.RootElements.Contains(DocumentRoot(e));

        /// <summary>
        /// After the walk: each rule of this file's types that names a const is a use of it (hover, go to definition,
        /// rename, and it isn't unused), and naming a variable or nothing at all is an error, as the run says.
        /// </summary>
        private void ReferenceRuleConstants()
        {
            foreach (MarkupElement type in result.Markup.DescendantElements().Where(IsTypeElement).ToList())
            {
                foreach (string rule in TypeRules.Attributes)
                {
                    MarkupAttribute attr = type.GetAttribute(rule);
                    if (attr?.Value == null) continue;
                    string written = attr.ValueText;
                    if (!RuleConstants.TryRead(written, out string alias, out string name)) continue;
                    int start = attr.Value.ToSource(RuleConstants.NameOffset(written));
                    ReferenceRuleConstant(rule, alias, name, new TextSpan(start, name.Length), alias == null ? start : attr.Value.ToSource(written.IndexOf(alias, StringComparison.Ordinal)));
                }
            }
        }

        /// <summary>The consts a type's arguments name, <c>string(pattern: $slug_re)</c>, as uses of them.</summary>
        private void ReferenceArgumentConstants(string type, IReadOnlyDictionary<string, object> args, TextSpan span)
        {
            foreach (KeyValuePair<string, object> kv in args)
            {
                if (kv.Value is not ConstArgument constant) continue;
                int at = type.IndexOf(constant.Written, StringComparison.Ordinal);
                if (at < 0) continue;
                int nameAt = span.Start + at + RuleConstants.NameOffset(constant.Written);
                ReferenceRuleConstant(kv.Key, constant.Alias, constant.Name, new TextSpan(nameAt, constant.Name.Length), span.Start + at);
            }
        }

        private void ReferenceRuleConstant(string rule, string alias, string name, TextSpan span, int aliasStart)
        {
            // A mistake is marked on the whole name as written, $ or alias included, where the run reports it.
            TextSpan written = TextSpan.FromBounds(alias == null ? span.Start - 1 : aliasStart, span.End);
            if (alias != null)
            {
                ReferenceImportedRule(rule, alias, name, span, aliasStart, written);
                return;
            }
            // The file's own top-level statements are walked in a scope below the root, so they're found by what declares them.
            MarkupElement root = result.Markup.RootElements.FirstOrDefault();
            Symbol symbol = result.Symbols.FirstOrDefault(s => s.Name == name && s.Kind is SymbolKind.Constant or SymbolKind.Variable && s.SourcePath == null
                && s.DeclaringElement?.Parent == root && s.DeclaringElement?.Name is "const" or "let" or "do");
            if (symbol != null) result.References.Add(new SymbolReference(symbol, span, false, false));
            else if (result.RootScope.LookupVariable(name, int.MaxValue) != null) symbol = ReferenceVariable(name, span, result.RootScope, isWrite: false, mustBeMutable: false, int.MaxValue);
            else
            {
                // Not declared: say so as for any $name, with the file's own consts as the names it might mean.
                IEnumerable<string> consts = result.Symbols.Where(s => s.IsConst && !s.IsTypeDeclaration && s.SourcePath == null && s.DeclaringElement?.Parent == root).Select(s => s.Name)
                    .Concat(result.RootScope.VisibleAt(int.MaxValue).Where(s => s.IsConst && !s.IsTypeDeclaration).Select(s => s.Name));
                string close = Spelling.Closest(name, consts);
                IReadOnlyList<QuickFix> imports = ImportConstantFixes(name, span);
                Report(written, DiagnosticSeverity.Error, DiagnosticCodes.UndefinedVariable,
                    imports.Count > 0 ? $"{rule}: names ${name}, which isn't declared here." + ConstantDeclaredElsewhere(name) : RuleConstants.Unknown(rule, null, name, close), imports.Count > 0 ? imports : null);
                return;
            }
            CheckRuleConstant(rule, name, written, symbol);
        }

        private void ReferenceImportedRule(string rule, string alias, string name, TextSpan span, int aliasStart, TextSpan written)
        {
            if (result.RootScope.Lookup(alias, int.MaxValue) is not { Kind: SymbolKind.Import } import) return;
            result.References.Add(new SymbolReference(import, new TextSpan(aliasStart, alias.Length), false, false));
            if (import.Members.TryGetValue(name, out Symbol member) && member.Kind == SymbolKind.Constant)
                result.References.Add(new SymbolReference(member, span, false, false));
            else if (member == null)
                Report(written, DiagnosticSeverity.Error, DiagnosticCodes.UndefinedVariable,
                    RuleConstants.Unknown(rule, alias, name, Spelling.Closest(name, import.Members.Values.Where(m => m.Kind == SymbolKind.Constant && !m.IsTypeDeclaration).Select(m => m.Name))));
        }

        private void CheckRuleConstant(string rule, string name, TextSpan written, Symbol symbol)
        {
            if (symbol != null && !symbol.IsConst && symbol.Kind != SymbolKind.Constant)
                Report(written, DiagnosticSeverity.Error, DiagnosticCodes.InvalidAttributeValue, RuleConstants.NotConst(rule, null, name));
            else if (symbol != null && rule == "pattern" && ConstValue(null, null, name, 0) is object value && value is not (string or RegexValue))
                Report(written, DiagnosticSeverity.Error, DiagnosticCodes.InvalidAttributeValue, RuleConstants.NotPattern(null, name, "a " + Values.TypeOf(value)));
        }
    }
}
