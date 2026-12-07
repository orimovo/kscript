using System;
using System.Collections.Generic;
using System.Linq;
using KScript.Metadata;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// A const named in a type argument's rule, <c>string(pattern: $slug_re)</c>: kept by <see cref="TypeRef.ParseArgs"/>
    /// until the type is used in a scope, where <see cref="RuleConstantValues.Resolve(IReadOnlyDictionary{string, object}, Scope, Module)"/> reads it.
    /// </summary>
    internal sealed class ConstArgument
    {
        internal ConstArgument(string alias, string name, string written)
        {
            Alias = alias;
            Name = name;
            Written = written;
        }

        internal string Alias { get; }
        internal string Name { get; }

        /// <summary>The text as written, which is what <c>alias.name</c> means when alias isn't an import.</summary>
        internal string Written { get; }

        public override string ToString() => Written;
    }

    /// <summary>
    /// Reads a type rule that names a const instead of a written value (see <see cref="RuleConstants"/>):
    /// <c>pattern: $name_line</c>, <c>min: $shortest</c>, <c>one_of: words.sizes</c>, <c>string(pattern: $slug_re)</c>.
    /// Types are declared before the script's statements run, so a top-level const a rule names is declared then too,
    /// ahead of its turn, and the statement itself is skipped when it comes (<see cref="Module.EarlyConsts"/>). A script
    /// imported without an alias is run first to read its exports, as an alias's is.
    /// </summary>
    internal static class RuleConstantValues
    {
        /// <summary>The value of rule <paramref name="rule"/> on a type element as written, or the const it names.</summary>
        internal static object Read(ElementRun run, string rule, string written)
        {
            if (!RuleConstants.TryRead(written, out string alias, out string name)) return written;
            try
            {
                return Resolve(run.Interpreter, run.Scope, run.Module, rule, alias, name, written);
            }
            catch (KScriptException ex) when (ex.Offset == null)
            {
                throw run.Error(ex.Message, rule, ex.Type);
            }
        }

        /// <summary>Type arguments with each <see cref="ConstArgument"/> read in <paramref name="scope"/>: the same dictionary when there are none.</summary>
        internal static IReadOnlyDictionary<string, object> Resolve(IReadOnlyDictionary<string, object> args, Scope scope, Module module)
        {
            if (args == null || !args.Values.Any(v => v is ConstArgument)) return args;
            var resolved = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> kv in args)
            {
                resolved[kv.Key] = kv.Value is not ConstArgument constant ? kv.Value
                    : module == null ? constant.Written
                    : Resolve(module.Interpreter, scope, module, kv.Key, constant.Alias, constant.Name, constant.Written);
            }
            return resolved;
        }

        /// <summary>The const <c>$name</c> or <c>alias.name</c> as seen from <paramref name="scope"/>. Errors have no place yet.</summary>
        internal static object Resolve(Interpreter interpreter, Scope scope, Module module, string rule, string alias, string name, string written)
        {
            if (alias != null)
            {
                // alias.name only names a const when alias is a script import; otherwise it is the text as written.
                if (!module.TryGetAlias(alias, out ImportNamespace import) || import.Module == null) return written;
                return Exported(interpreter, rule, import.Module, alias, name) is (true, object found)
                    ? found
                    : throw new KScriptException(RuleConstants.Unknown(rule, alias, name, Spelling.Closest(name, import.Module.Exports.Keys.Where(import.Module.Globals.IsConst))), ErrorTypes.Name);
            }
            if (scope != null && scope.TryGet(name, out object value)) return Checked(rule, scope, name, value);
            if (DeclareEarly(interpreter, module, rule, name) && module.Globals.TryGet(name, out value)) return Checked(rule, module.Globals, name, value);
            foreach (KeyValuePair<MarkupElement, Module> imported in module.ScriptImports)
            {
                if (imported.Key.GetAttribute("as") != null) continue;
                string names = imported.Key.GetAttributeValue("names");
                if (names != null && !NameList.Names(names).Select(n => n.TrimStart('@', '$')).Contains(name)) continue;
                if (Exported(interpreter, rule, imported.Value, null, name) is (true, object found)) return found;
            }
            IEnumerable<string> consts = module.Root?.ChildElements.Where(e => e.Name == "const").Select(e => e.GetAttributeValue("name")?.Trim().TrimStart('$')).Where(n => n != null)
                ?? Enumerable.Empty<string>();
            throw new KScriptException(RuleConstants.Unknown(rule, null, name, Spelling.Closest(name, consts)), ErrorTypes.Name);
        }

        private static object Checked(string rule, Scope scope, string name, object value) =>
            scope.IsConst(name) ? value : throw new KScriptException(RuleConstants.NotConst(rule, null, name), ErrorTypes.Value);

        private static (bool Found, object Value) Exported(Interpreter interpreter, string rule, Module module, string alias, string name)
        {
            interpreter.RunModule(module);
            if (!module.Exports.TryGetValue(name, out object value)) return (false, null);
            if (!module.Globals.IsConst(name)) throw new KScriptException(RuleConstants.NotConst(rule, alias, name), ErrorTypes.Value);
            return (true, value);
        }

        /// <summary>
        /// Declares the script's top-level <c>const $name</c> now, ahead of the statements, so a type declared before it
        /// runs can name it. A top-level variable of that name is the mistake the rule reports.
        /// </summary>
        private static bool DeclareEarly(Interpreter interpreter, Module module, string rule, string name)
        {
            if (module.Root == null || module.Globals == null) return false;
            MarkupElement declaration = module.Root.ChildElements.FirstOrDefault(e => e.Name is "const" or "let"
                && e.GetAttributeValue("name")?.Trim().TrimStart('$') == name);
            if ((declaration != null && declaration.Name == "let" && Values.ParseBool(declaration.GetAttributeValue("const")) != true)
                || (declaration == null && module.Root.ChildElements.Any(e => Assigns(e, name))))
                throw new KScriptException(RuleConstants.NotConst(rule, null, name), ErrorTypes.Value);
            if (declaration == null || (module.EarlyConsts?.Contains(declaration) ?? false)) return false;
            (module.EarlyConsts ??= new HashSet<MarkupElement>(ReferenceEqualityComparer.Instance)).Add(declaration);
            interpreter.ExecuteElement(declaration, module.Globals, module, null);
            return true;
        }

        /// <summary><c>$name = 1</c> written as a statement (a &lt;do&gt;): a variable, not a const.</summary>
        private static bool Assigns(MarkupElement e, string name) =>
            e.Name == "do" && e.Children.OfType<MarkupText>().FirstOrDefault()?.Content?.Value is string code
            && System.Text.RegularExpressions.Regex.IsMatch(code, @"^\s*\$" + name + @"\s*(:[^=]*)?=(?!=)");
    }
}
