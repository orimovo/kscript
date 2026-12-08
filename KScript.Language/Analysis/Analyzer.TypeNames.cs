using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Analysis
{
    /// <summary>
    /// <c>$line->type() == OffsetLine</c> and <c>match $line->type() { OffsetLine => ... }</c>: when the value's type is
    /// known, <c>->type()</c> can only give that type or one made from it, so naming any other type never holds.
    /// Completion offers the same types (see LanguageService.TypeNameSlotCompletions).
    /// </summary>
    public sealed partial class Analyzer
    {
        private static bool IsTypeCall(ExprNode node) => node is MethodCallNode { Name: "type", Target: not null } call && call.Arguments.Count == 0;

        private void CheckComparedTypeName(BinaryNode compare, ExpressionRegion region)
        {
            (ExprNode call, ExprNode named) = IsTypeCall(compare.Left) ? (compare.Left, compare.Right)
                : IsTypeCall(compare.Right) ? (compare.Right, compare.Left) : (null, null);
            if (call == null) return;
            CheckTypeNamed((MethodCallNode)call, region, named, region, $"this is always {(compare.Operator is "==" or "===" ? "false" : "true")}");
        }

        private void CheckMatchedTypeNames(MatchNode match, ExpressionRegion region)
        {
            if (!IsTypeCall(match.Subject)) return;
            foreach (ExprNode pattern in match.Arms.SelectMany(a => a.Patterns))
                CheckTypeNamed((MethodCallNode)match.Subject, region, pattern, region, "this arm never matches");
        }

        /// <summary>The same check for a match statement, whose arms are its &lt;case is="..."&gt; elements.</summary>
        private void CheckMatchStatementTypeNames(MarkupElement match)
        {
            MarkupAttribute value = match.GetAttribute("value");
            ExpressionRegion subjectRegion = value == null ? null : result.Regions.FirstOrDefault(r => r.Attribute == value);
            if (subjectRegion?.Parse?.Root is not MethodCallNode call || !IsTypeCall(call)) return;
            foreach (MarkupElement arm in match.ChildElements.Where(c => c.Name == "case"))
            {
                MarkupAttribute patterns = arm.GetAttribute("is");
                ExpressionRegion armRegion = patterns == null ? null : result.Regions.FirstOrDefault(r => r.Attribute == patterns);
                foreach (ExprNode pattern in armRegion?.Nodes ?? Enumerable.Empty<ExprNode>())
                    CheckTypeNamed(call, subjectRegion, pattern, armRegion, "this arm never matches");
            }
        }

        /// <summary>Reports <paramref name="named"/> (a type's name, bare or quoted) when <paramref name="call"/>'s value can never be of that type.</summary>
        private void CheckTypeNamed(MethodCallNode call, ExpressionRegion callRegion, ExprNode named, ExpressionRegion region, string consequence)
        {
            string name = named switch
            {
                IdentifierNode id when TypeElementNamed(id.Name) != null => id.Name,
                LiteralNode { Kind: LiteralKind.String, Template: null } text => text.Value,
                _ => null,
            };
            if (string.IsNullOrEmpty(name) || Infer(call.Target, callRegion) is not { Name: string own } || TypeElementNamed(own) == null) return;
            List<string> family = TypeFamily(own).ToList();
            if (family.Contains(name)) return;
            string written = callRegion.Source.Value.Substring(call.Target.Span.Start, call.Target.Span.Length).Trim();
            TextSpan span = region.Source.ToSource(named.Span);
            string close = Spelling.Closest(name, family);
            string replacement = named is LiteralNode ? $"'{close}'" : close;
            Report(span, DiagnosticSeverity.Warning, DiagnosticCodes.TypeMismatch,
                $"{written} is {Article(own)}, so {written}->type() is never {name} and {consequence}. It can be {string.Join(", ", family)}."
                + (close != null ? $" Did you mean {close}?" : string.Empty),
                close == null ? null : new[] { new QuickFix($"Change to {close}", new TextChange(span, replacement)) });
        }
    }
}
