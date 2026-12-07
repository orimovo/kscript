using System.Text.RegularExpressions;

namespace KScript.Metadata
{
    /// <summary>
    /// A const named in a type rule instead of a written value: <c>pattern: $name_line</c>, <c>min: $shortest</c>,
    /// <c>one_of: $sizes</c>, or one another script exports, <c>pattern: words.name_line</c> after
    /// <c>import "words.kscript" as words</c>, as any code reads it. The rule takes the const's value as
    /// if it were written there, so a regex keeps its flags and named groups. Only a const will do: a rule is part of the
    /// type, so it can't change while the script runs. The runtime and the editor read the name and word the problems the
    /// same way through this class.
    /// </summary>
    public static class RuleConstants
    {
        private static readonly Regex Reference = new Regex(@"^\s*(?:(?<alias>[A-Za-z_][A-Za-z0-9_]*)\.)?(?<dollar>\$)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*$", RegexOptions.CultureInvariant);

        /// <summary>
        /// The const a rule's written value names: <c>$name</c> (Alias null) or <c>alias.name</c>.
        /// A bare word without $ or an alias isn't one (<c>pattern: abc</c> is the pattern abc). An <c>alias.name</c> is a
        /// const only where alias is an import; the caller checks that and otherwise reads the text as written.
        /// </summary>
        public static bool TryRead(string written, out string alias, out string name)
        {
            alias = null;
            name = null;
            if (written == null) return false;
            Match m = Reference.Match(written);
            if (!m.Success) return false;
            bool dollar = m.Groups["dollar"].Success;
            alias = m.Groups["alias"].Success ? m.Groups["alias"].Value : null;
            if ((alias == null) != dollar) return false;
            name = m.Groups["name"].Value;
            return true;
        }

        /// <summary>Where the name starts in the written text, after any alias and dot, or the $ (for the reference's span).</summary>
        public static int NameOffset(string written)
        {
            Match m = Reference.Match(written ?? string.Empty);
            return m.Success ? m.Groups["name"].Index : 0;
        }

        /// <summary>How a reference reads in a message: <c>$name</c> or <c>alias.name</c>.</summary>
        public static string Show(string alias, string name) => alias == null ? "$" + name : alias + "." + name;

        /// <summary>A rule naming a variable rather than a const.</summary>
        public static string NotConst(string rule, string alias, string name) =>
            $"{rule}: takes a written value or a const, and {Show(alias, name)} is a variable that can change. Declare it with const ${name} = ... so the rule stays the same.";

        /// <summary>A rule naming something that isn't declared.</summary>
        public static string Unknown(string rule, string alias, string name, string close = null) => (alias == null
            ? $"{rule}: names ${name}, which isn't declared."
            : $"{rule}: names {Show(alias, name)}, but {alias} has no const called {name}.")
            + (close != null ? $" Did you mean {Show(alias, close)}?" : alias == null ? $" Declare it with const ${name} = ..., or import the file that does." : string.Empty);

        /// <summary>A pattern const that holds something other than a regex or text.</summary>
        public static string NotPattern(string alias, string name, string kind) =>
            $"pattern: needs a regular expression, and {Show(alias, name)} is {kind}. Declare it as const ${name} = /^[a-z]+$/.";
    }
}
