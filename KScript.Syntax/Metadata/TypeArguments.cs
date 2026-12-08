using KScript.Syntax.Text;

namespace KScript.Metadata
{
    /// <summary>
    /// One argument a built-in type takes where it is used, as in <c>string(min: 3)</c>, <c>graph(of: City, directed)</c>
    /// or <c>password(upper, not common)</c>. A flag is a bool option written as a bare word. <see cref="TakesType"/> is
    /// true when its value is a type (graph's of: and edge:). <see cref="Values"/> lists the values it takes when only some fit.
    /// </summary>
    public sealed record TypeArgument(string Name, string Description, bool Flag = false, bool TakesType = false, IReadOnlyList<string> Values = null)
    {
        /// <summary>How the option is shown in a signature: <c>min?: number</c>, <c>directed?</c>.</summary>
        public string Label => Flag ? Name + "?" : Name + "?: " + (TakesType ? "type" : Values != null ? string.Join(" | ", Values) : "value");
    }

    /// <summary>
    /// The arguments each built-in type takes, read by the editor's suggestions, hovers and signature help. The runtime
    /// checks the same ones: the rules every type has (<see cref="KScript.Syntax.Grammar.Lexicon.TypeRuleAttributes"/>),
    /// a native type's own options, and the type options of set and graph (<see cref="TypeText.GraphInside"/>).
    /// </summary>
    public static class TypeArguments
    {
        /// <summary>
        /// The rules every type takes where it is written (min, max, pattern, one_of, not), a type of the script's own
        /// made from one other type included: <c>Slug(max: 40)</c>. Their descriptions are the field attributes' in the catalog.
        /// </summary>
        public static IReadOnlyList<TypeArgument> RuleArguments { get; } =
            KScript.Syntax.Grammar.Lexicon.TypeRuleAttributes.Select(r => new TypeArgument(r, null)).ToArray();

        private static readonly TypeArgument[] SetArguments =
        {
            new TypeArgument("of", "The type of each item: every item is converted to it.", TakesType: true),
        };

        private static readonly TypeArgument[] GraphArguments =
        {
            new TypeArgument("of", "The type of each node: every node is converted to it.", TakesType: true),
            new TypeArgument("edge", "What each edge carries, such as a distance: every edge's value is converted to it.", TakesType: true),
            new TypeArgument("directed", "Edges go one way, from the first node to the second.", Flag: true),
        };

        private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> OptionValues = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["ip.version"] = new[] { "4", "6", "any" },
            ["uuid.v"] = new[] { "4", "7", "8", "any" },
            ["password.algorithm"] = new[] { "argon2id", "bcrypt" },
        };

        private static readonly HashSet<string> PasswordFlags = new HashSet<string>(StringComparer.Ordinal) { "upper", "lower", "digit", "symbol", "common" };

        /// <summary>
        /// The arguments the type written as <paramref name="head"/> takes (<c>graph</c>, <c>set</c>, <c>string</c>,
        /// <c>email</c>, <c>string[]</c> for a list's), or null when it takes none (a bool) or isn't a built-in type.
        /// </summary>
        public static IReadOnlyList<TypeArgument> For(string head)
        {
            if (string.IsNullOrEmpty(head)) return null;
            if (head.EndsWith("[]", StringComparison.Ordinal))
                return new[] { new TypeArgument("min", "The fewest items the list can have."), new TypeArgument("max", "The most items the list can have.") };
            if (head == KType.Set) return SetArguments;
            if (head == KType.Graph) return GraphArguments;
            // fn(int): string is a function's type, not rules; a bool or any has nothing for them to limit.
            if (!KType.IsBuiltInName(head) || head is KType.Bool or KType.Fn or KType.Any or KType.Null or KType.Type) return null;
            string name = NativeTypes.IsNative(head) ? head : head.ToLowerInvariant();
            NativeTypeInfo native = NativeTypes.Get(name);
            IEnumerable<TypeArgument> rules = RuleArguments;
            IEnumerable<TypeArgument> own = (native?.Options ?? Array.Empty<string>()).Select(option => new TypeArgument(option,
                native.OptionDescriptions.TryGetValue(option, out string description) ? description : $"An option of {name}.",
                Flag: name == "password" && PasswordFlags.Contains(option),
                Values: OptionValues.TryGetValue(name + "." + option, out IReadOnlyList<string> values) ? values : null));
            return rules.Concat(own).ToList();
        }

        /// <summary>A set's brackets that aren't <c>of: type</c>.</summary>
        public static string SetTakesOf(string inside) =>
            $"A set type takes of: (the type of each item), such as set(of: string), not {inside}.";

        /// <summary>Type arguments that aren't plain values, flags or consts.</summary>
        public static string NotPlain(string type) =>
            $"The arguments of {type} must be written name: value, or a bare word for a flag, such as password(min: 12, upper, not common).";
    }
}
