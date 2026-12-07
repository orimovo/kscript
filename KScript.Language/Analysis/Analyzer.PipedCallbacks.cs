using System.Collections.Generic;
using KScript.Syntax;
using KScript.Syntax.Text;

namespace KScript.Language.Analysis
{
    public sealed partial class Analyzer
    {
        /// <summary><c>$item</c> in <c>->map($item |&gt; trim())</c>, already reported: the walk doesn't report it again.</summary>
        private readonly HashSet<VariableNode> pipedItemNames = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// <c>->map($item |&gt; trim())</c>: a callback that pipes a name that isn't defined. A name with $ is always read,
        /// so this pipes a variable that doesn't exist; the piped callback is <c>|&gt; trim()</c>, which pipes each item.
        /// </summary>
        private void ReportPipedItemName(ExprNode value, ExpressionRegion region, Scope scope)
        {
            if (PipedItemName(value, region, scope) is not VariableNode v || !pipedItemNames.Add(v)) return;
            string text = region.Source.Value;
            int after = PipeAfter(v, text);
            TextSpan remove = TextSpan.FromBounds(region.Source.ToSource(v.Span.Start), region.Source.ToSource(after));
            string rest = text.Substring(after, System.Math.Min(value.Span.End, text.Length) - after);
            Report(VariableNameSpan(v, region), DiagnosticSeverity.Error, DiagnosticCodes.UndefinedVariable,
                $"${v.Name} is not defined: a name with $ is read, not declared. To pipe each item, start the callback with |>: {rest}.",
                new[] { new QuickFix($"Change to {rest}", new TextChange(remove, string.Empty)) });
        }

        /// <summary>The undefined <c>$item</c> that <paramref name="value"/> starts by piping, or null.</summary>
        private VariableNode PipedItemName(ExprNode value, ExpressionRegion region, Scope scope)
        {
            ExprNode node = value;
            while (true)
            {
                ExprNode inner = node switch
                {
                    PipeNode p => p.Left,
                    MethodCallNode c => c.Target,
                    MemberNode m => m.Target,
                    IndexNode i => i.Target,
                    CallNode c => c.Callee,
                    _ => null,
                };
                if (inner == null) break;
                node = inner;
            }
            if (node is not VariableNode v || ReferenceEquals(v, value) || PipeAfter(v, region.Source.Value) < 0) return null;
            if (pipedItemNames.Contains(v)) return v;
            return scope?.LookupVariable(v.Name, VariableNameSpan(v, region).Start) == null ? v : null;
        }

        /// <summary>Where the |&gt; after <paramref name="v"/> starts, or -1 when none follows it.</summary>
        private static int PipeAfter(VariableNode v, string text)
        {
            int after = v.Span.End;
            while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
            return after + 1 < text.Length && text[after] == '|' && text[after + 1] == '>' ? after : -1;
        }
    }
}
