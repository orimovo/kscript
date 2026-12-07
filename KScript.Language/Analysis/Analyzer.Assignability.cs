using KScript.Metadata;
using KScript.Syntax.Markup;
using KScript.Syntax;
using KScript.Syntax.Text;

namespace KScript.Language.Analysis
{
    public sealed partial class Analyzer
    {
        /// <summary>
        /// Why a value of <paramref name="actual"/>'s shape can't go where <paramref name="expected"/> is declared (a
        /// parameter, a return type), or null when it fits or the editor can't tell. Only kinds the runtime never turns
        /// into one another are reported: a list, map, number or true/false for text, text or a number for a list, a list
        /// for a number. Anything of no known type is fine.
        /// </summary>
        internal static string AssignProblem(TypeShape actual, string expected)
        {
            if (actual == null || expected == null || actual.Type is KType.Any or null)
            {
                return null;
            }
            string type = TypeText.WithoutOptional(expected).Trim();
            if (actual.Type == KType.Null)
            {
                return null; // Null for a required type has its own check.
            }
            string kind = actual.Type switch
            {
                KType.List => "a list",
                KType.Map => actual.Instance == null && actual.Name == null ? "a map" : null,
                KType.String => actual.Enum == null && actual.Spelling == null ? "text" : null,
                KType.Number => "a number",
                KType.Bool => "true or false",
                _ => null,
            };
            if (kind == null)
            {
                return null;
            }
            if (TypeText.IsList(type))
            {
                return actual.Type is KType.String or KType.Number or KType.Bool or KType.Map ? $"this value is {kind}, not a list" : null;
            }
            // $site: email = [], $when: date = {}: a type read from one piece of text (or a date) is never a list or a map.
            if (actual.Type is KType.List or KType.Map && (type == KType.Date || NativeTypes.IsNative(type)))
                return $"this value is {kind}, not {Article(type)}";
            return type switch
            {
                "string" when actual.Type is KType.List or KType.Map or KType.Number or KType.Bool => $"this value is {kind}, not text",
                "int" or "float" or "number" when actual.Type is KType.List or KType.Map or KType.Bool => $"this value is {kind}, not a number",
                "bool" when actual.Type is KType.List or KType.Map => $"this value is {kind}, not true or false",
                _ => null,
            };
        }

        /// <summary>
        /// A record of one declared type where another is declared (<c>@show($comment)</c> for <c>post: Post</c>): the run
        /// checks the record against the type's fields and stops on the ones it lacks. Null when it fits, or when either
        /// side isn't a declared record type.
        /// </summary>
        private string RecordProblem(TypeShape actual, string expected, int offset)
        {
            if (NotARecordProblem(actual, expected) is string notRecord) return notRecord;
            if (actual?.Name == null || actual.Fields.Count == 0 || expected == null) return null;
            string type = TypeText.WithoutOptional(expected).Trim();
            if (TypeText.IsList(type) || TypeNamed(type, offset) is not { Name: string name } wanted || wanted.Fields.Count == 0 || name == actual.Name) return null;
            List<string> missing = wanted.Fields.Values.Where(f => f.Required && !actual.Fields.ContainsKey(f.Name)).Select(f => f.Name).ToList();
            if (missing.Count == 0) return null;
            return $"this value is a {actual.Name}, which has no {string.Join(", ", missing)} field{(missing.Count == 1 ? string.Empty : "s")}";
        }

        /// <summary>
        /// A list, text, number or true/false where a record type is declared (<c>$lights: Graph = []</c>): a record is made
        /// from its fields, so the run stops on it. Null when the type isn't a plain record declared in the script or an
        /// import, or when it can be read from text (it has a pattern, a parse function or variants).
        /// </summary>
        private string NotARecordProblem(TypeShape actual, string expected)
        {
            if (actual?.Type is not (KType.List or KType.String or KType.Number or KType.Bool or KType.Map) || expected == null) return null;
            if (actual.Type == KType.String && (actual.Enum != null || actual.Spelling != null)) return null;
            if (EnumWordsOf(expected) is { } words && actual.Type is not KType.String && (actual.Type != KType.Map || actual.Name == null && actual.Instance == null))
            {
                // $mode: Status = []: an enum is one of its words.
                string enumName = TypeInference.WithoutTypeArguments(TypeText.WithoutOptional(expected).Trim());
                string what = actual.Type switch { KType.List => "a list", KType.Map => "a map", KType.Number => "a number", _ => "true or false" };
                return $"this value is {what}, not {Article(enumName)}: {Article(enumName)} is one of {string.Join(", ", words)}";
            }
            if (actual.Type == KType.Map) return null;
            string name = RecordTypeName(expected);
            if (name == null || actual.Type == KType.String && !RecordTakesNoText(name)) return null;
            string kind = actual.Type switch
            {
                KType.List => "a list",
                KType.String => "text",
                KType.Number => "a number",
                _ => "true or false",
            };
            return $"this value is {kind}, not {Article(name)}: {Article(name)} is a record, made from its fields ({name}(...) or {{ ... }})";
        }

        /// <summary>
        /// The name of <paramref name="type"/> when it is a record type declared with <c>type</c> (in this file or an
        /// import), with no base it refines; else null.
        /// </summary>
        private string RecordTypeName(string type)
        {
            string t = TypeText.WithoutOptional(type ?? string.Empty).Trim();
            if (t.Length == 0 || TypeText.IsList(t) || TypeText.IsUnion(t)) return null;
            string name = TypeInference.WithoutTypeArguments(t);
            if (IsBuiltInTypeName(name) || TypeElementNamed(name) is not { Name: "type" } element || RefinedRoot(element) != null) return null;
            return RefinementChain(element).Any(e => e.GetAttribute("variants") != null) ? null : name;
        }

        /// <summary>The words of <paramref name="type"/> when it is an enum declared in the script or an import; else null.</summary>
        private IReadOnlyList<string> EnumWordsOf(string type)
        {
            string t = TypeText.WithoutOptional(type ?? string.Empty).Trim();
            if (t.Length == 0 || TypeText.IsList(t) || TypeText.IsUnion(t)) return null;
            return result.RootScope.Lookup(TypeInference.WithoutTypeArguments(t), int.MaxValue)?.EnumValues;
        }

        /// <summary>
        /// The kind of a value written out (<c>[]</c>, <c>{ }</c>, <c>'a'</c>, <c>5</c>, <c>true</c>) where a type is declared
        /// and nothing else is known: a default (<c>fn f(x: Graph = [])</c>, <c>x: string = []</c> in a type). Null when it
        /// fits, or isn't written out.
        /// </summary>
        private string WrittenValueProblem(ExprNode value, string type)
        {
            TypeShape shape = value switch
            {
                ListNode => new TypeShape(KType.List),
                MapNode => new TypeShape(KType.Map),
                LiteralNode { Kind: LiteralKind.Bool } => new TypeShape(KType.Bool),
                _ => null,
            };
            if (shape == null || type == null) return null;
            bool listWanted = TypeText.IsList(TypeText.WithoutOptional(type).Trim());
            return (shape.Type is KType.List or KType.Map || listWanted ? AssignProblem(shape, type) : null) ?? NotARecordProblem(shape, type);
        }

        /// <summary>A record type that can't be read from text: none of its levels has a pattern or a parse function.</summary>
        private bool RecordTakesNoText(string name) =>
            TypeElementNamed(name) is MarkupElement element
            && !RefinementChain(element).Any(e => e.GetAttribute("pattern") != null || e.GetAttribute("parse") != null);

        /// <summary>
        /// The fixes for a number or true/false where text is declared (<c>@count_trees(1)</c> for <c>input: string</c>):
        /// a value written right here goes in quotes (<c>'1'</c>), anything else is passed through <c>->to_string()</c>.
        /// </summary>
        internal static QuickFix[] TextFixes(ExprNode value, TypeShape actual, string expected, ExpressionRegion region)
        {
            if (value == null || actual?.Type is not (KType.Number or KType.Bool) || expected == null
                || TypeText.WithoutOptional(expected).Trim() != KType.String)
            {
                return null;
            }
            TextSpan span = region.Source.ToSource(value.Span);
            string written = region.Source.Value.Substring(value.Span.Start, value.Span.Length).Trim();
            if ((value is LiteralNode { Kind: LiteralKind.Number or LiteralKind.Bool } or UnaryNode { Operator: "-" or "+", Operand: LiteralNode { Kind: LiteralKind.Number } }) && !written.Contains('\'') && !written.Contains('\n'))
            {
                return new[] { new QuickFix($"Write '{written}'", new TextChange(span, $"'{written}'")) };
            }
            string target = value is BinaryNode or UnaryNode or ConditionalNode or PipeNode ? $"({written})" : written;
            return new[] { new QuickFix("Add ->to_string()", new TextChange(span, target + "->to_string()")) };
        }

        /// <summary>
        /// <c>$post.status == 'drat'</c>: text compared with a value that can only be some words (an enum, a word
        /// union) is one of them, or the comparison never holds. The quotes are where completion offers the words.
        /// </summary>
        private void CheckComparedChoice(BinaryNode compare, ExpressionRegion region)
        {
            // .color == .red: the other side says what .red is.
            if (ClaimDot(compare.Right, Infer(compare.Left, region), region) || ClaimDot(compare.Left, Infer(compare.Right, region), region)) return;
            (ExprNode other, LiteralNode text) = compare.Right is LiteralNode { Kind: LiteralKind.String, Template: null } right ? (compare.Left, right)
                : compare.Left is LiteralNode { Kind: LiteralKind.String, Template: null } left ? (compare.Right, left) : (null, null);
            if (other == null || other is LiteralNode || Infer(other, region) is not { ValueChoices: { Count: > 0 } choices } shape) return;
            TextSpan span = region.Source.ToSource(text.Span);
            result.ExpectedTypes.Add(new ExpectedType(span, shape.Display(), choices, shape));
            if (text.Value.Length == 0 || choices.Contains(text.Value, StringComparer.Ordinal)) return;
            string written = region.Source.Value.Substring(other.Span.Start, other.Span.Length).Trim();
            string close = Spelling.Closest(text.Value, choices);
            Report(span, DiagnosticSeverity.Error, DiagnosticCodes.InvalidTypedValue,
                $"'{text.Value}' isn't one of {written}'s values, so this is always {(compare.Operator is "==" or "===" ? "false" : "true")}. Use one of: {string.Join(", ", choices)}."
                + (close != null ? $" Did you mean {close}?" : string.Empty),
                close == null ? null : new[] { new QuickFix($"Change to {close}", new TextChange(span, $"'{close}'")) });
        }

        /// <summary>
        /// <c>$post.rank == '2'</c>: a number compared with quoted text. Numeric text still compares equal, so it is a
        /// warning that says to write the number; other text never equals a number, so the comparison is always the same.
        /// Only a value declared as a number is checked: '3' == 3 and 1 !== '1' are deliberate.
        /// </summary>
        private void CheckEqualityKinds(BinaryNode compare, ExpressionRegion region)
        {
            CheckComparedChoice(compare, region);
            CheckComparedTypeName(compare, region);
            if (compare.Operator is not ("==" or "!=")) return;
            (ExprNode number, LiteralNode text) = compare.Right is LiteralNode { Kind: LiteralKind.String, Template: null } right ? (compare.Left, right)
                : compare.Left is LiteralNode { Kind: LiteralKind.String, Template: null } left ? (compare.Right, left) : (null, null);
            if (number == null || number is LiteralNode || Infer(number, region) is not { Type: KType.Number, Declared: true } shape || shape.ValueChoices != null)
            {
                return;
            }
            string written = region.Source.Value.Substring(number.Span.Start, number.Span.Length).Trim();
            bool numeric = double.TryParse(text.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
            bool equal = compare.Operator == "==";
            Report(region.Source.ToSource(text.Span), DiagnosticSeverity.Warning, DiagnosticCodes.TypeMismatch, numeric
                ? $"{written} is a number, so compare it with {text.Value.Trim()}, not the text '{text.Value}'."
                : $"{written} is a number and '{text.Value}' is text, so this is always {(equal ? "false" : "true")}.");
        }
    }
}
