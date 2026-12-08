using System.Globalization;
using System.Text.RegularExpressions;

using KScript.Metadata;
using KScript.Syntax;
using KScript.Syntax.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// <c>.group()</c>: a part of a pattern type's value that its <c>pattern</c> captured, read inside the type's own
    /// methods instead of slicing the text:
    /// <code>type DivisionEntry with [string] {
    ///   pattern: /^\[\/0*([1-9][0-9]*)\]$/
    ///   fn apply_to(display: int): int => ($display / .group(1)->to_int())->floor()
    /// }</code>
    /// Group 0 is the whole match, 1 up count the groups in the order they open in the pattern (named ones included, as
    /// <c>->match()</c>'s captures do), and a name reads a named group: <c>.group('divisor')</c>. The <c>raw</c> flag
    /// reads the text as it was given, before <c>normalize</c> changed it. The one place the runtime and the editor read
    /// these rules and their wording from.
    /// </summary>
    public static class PatternGroups
    {
        public const string Method = "group";

        public const string Parameters = "which: int|string, raw?: bool";

        public const string Description = "A part of the value its pattern captured: ->group(1) for the first group, ->group('divisor') for a named one, "
            + "->group(0) for the whole match. raw reads the text as it was given, before normalize changed it. Null when the group took no part in the match.";

        /// <summary>How the call reads in the editor's hover and signature help.</summary>
        public static readonly CallableInfo Info = new CallableInfo(CallableKind.Method, Method, Description, new[] { Signature.Parse(Parameters) })
        {
            ReceiverType = KType.Any,
            ReturnType = KType.String,
        };

        /// <summary>The groups a pattern has, in the order they open: "1", "2", or a named group's name.</summary>
        public static IReadOnlyList<string> Keys(RegexValue pattern) => KeysOf.GetValue(pattern.Regex, regex => RegexValue.GroupOrder(regex));

        /// <summary>
        /// Each pattern's groups, read from its text once: <c>.group()</c> runs in a type's methods, often many times a
        /// value, and reading the pattern again each time cost more than the match.
        /// </summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Regex, IReadOnlyList<string>> KeysOf = new();

        /// <summary>
        /// What is wrong with asking <paramref name="type"/>'s pattern for <paramref name="which"/> (a number or a name), or
        /// null when the pattern has that group.
        /// </summary>
        public static string Problem(RegexValue pattern, string type, object which)
        {
            IReadOnlyList<string> keys = Keys(pattern);
            List<string> names = keys.Where(k => !IsNumber(k)).ToList();
            // Only words for a problem: a group that is there is the usual case, and needs none.
            string Has() => keys.Count == 0
                ? $"{type}'s pattern {pattern.Text} has no groups, so only .group(0), the whole match, can be read. Add ( ) around the part to read."
                : $"{type}'s pattern {pattern.Text} has {Count(keys.Count)}: .group(0) is the whole match, {(keys.Count > 1 ? $".group(1) to .group({keys.Count}) the groups" : ".group(1) the group")}"
                    + (names.Count > 0 ? $", and {string.Join(", ", names.Select(n => $".group('{n}')"))} by name." : ".");
            switch (which)
            {
                case double number when number != Math.Floor(number) || number < 0:
                    return $".group({Values.ToStr(number)}) needs a whole number from 0 up. " + Has();
                case double number when number > keys.Count:
                    return $".group({Values.ToStr(number)}) is past the last group. " + Has();
                case double:
                    return null;
                case string name when IsNumber(name):
                    return Problem(pattern, type, double.Parse(name, CultureInfo.InvariantCulture));
                case string name when names.Contains(name, StringComparer.Ordinal):
                    return null;
                case string name:
                    string close = Closest(pattern, name);
                    return $"There is no group named '{name}'." + (close != null ? $" Did you mean '{close}'?" : string.Empty) + " " + Has();
                default:
                    return $".group() takes a group's number or name, not {Values.Describe(which)}. " + Has();
            }
        }

        /// <summary>The named group closest to a misspelt <paramref name="name"/>, for a quick fix, or null.</summary>
        public static string Closest(RegexValue pattern, string name) =>
            Spelling.Closest(name, Keys(pattern).Where(k => !IsNumber(k)));

        /// <summary>The text of the group <paramref name="which"/> in <paramref name="text"/>'s match, or null when it took no part or the text doesn't match.</summary>
        public static string Read(RegexValue pattern, string text, object which) => Read(pattern, Match(pattern, text), which);

        private static Match Match(RegexValue pattern, string text)
        {
            try
            {
                return pattern.Regex.Match(text ?? string.Empty);
            }
            catch (RegexMatchTimeoutException)
            {
                throw new KScriptException($"Matching {pattern.Text} took longer than a second, so its groups can't be read.", ErrorTypes.Timeout);
            }
        }

        private static string Read(RegexValue pattern, Match match, object which)
        {
            if (!match.Success) return null;
            Group group = which switch
            {
                double number when number == 0 => match.Groups[0],
                double number => match.Groups[Keys(pattern)[(int)number - 1]],
                string name when IsNumber(name) => Number(name) == 0 ? match.Groups[0] : match.Groups[Keys(pattern)[Number(name) - 1]],
                string name => match.Groups[name],
                _ => null,
            };
            return group is { Success: true } ? group.Value : null;
        }

        /// <summary>The pattern a value of <paramref name="type"/> was checked with: its own, else the nearest type it is made from.</summary>
        internal static RegexValue PatternOf(RefinedType type)
        {
            for (RefinedType t = type; t != null; t = t.BaseRefinement)
            {
                if (t.Rules.Pattern != null) return t.Rules.Pattern;
            }
            return null;
        }

        /// <summary>
        /// The nearest pattern from <paramref name="type"/> up that names the group <paramref name="which"/>, or null. A
        /// parent's method reads a group by its name from the parent's own pattern (<c>fn address() => .group('address')</c>
        /// on a factory's parent) even when the type the factory made has a pattern of its own without that name, as the
        /// parent's rules were checked against the same text.
        /// </summary>
        internal static RegexValue Naming(RefinedType type, object which)
        {
            if (which is not string name || IsNumber(name)) return null;
            for (RefinedType t = type; t != null; t = t.BaseRefinement)
            {
                if (t.Rules.Pattern is RegexValue pattern && Keys(pattern).Contains(name, StringComparer.Ordinal)) return pattern;
            }
            return null;
        }

        /// <summary>Runs <c>.group(which, raw)</c> on a value of a type with a pattern.</summary>
        internal static object Call(RefinedValue value, RegexValue pattern, CallContext call)
        {
            CallContext bound = ArgumentBinder.Bind(Info, call);
            object which = Values.Unwrap(bound.Arg(0));
            pattern = Naming(value.Type, which) ?? pattern;
            if (Problem(pattern, value.Type.Name, which) is string problem) throw new KScriptException(problem, ErrorTypes.Value);
            bool raw = bound.Args.Count > 1 && Values.Truthy(bound.Arg(1));
            string text = raw ? value.Raw : TypeRules.TextOf(value.Checked);
            // A value's methods read several of its groups (.group('left'), .group('op')...): match it once, not each time.
            Match match = value.LastMatch is { } last && last.Regex == pattern.Regex && last.Text == text ? last.Match : null;
            if (match == null)
            {
                match = Match(pattern, text);
                value.LastMatch = new PatternMatch(pattern.Regex, text, match);
            }
            return Read(pattern, match, which);
        }

        private static bool IsNumber(string key) => key.Length > 0 && key.All(char.IsAsciiDigit);

        private static int Number(string key) => int.Parse(key, CultureInfo.InvariantCulture);

        private static string Count(int groups) => groups == 1 ? "1 group" : $"{groups} groups";
    }
}
