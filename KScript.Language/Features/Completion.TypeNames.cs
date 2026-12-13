using System.Text.RegularExpressions;
using KScript.Language.Analysis;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Features
{
    public sealed partial class LanguageService
    {
        private static readonly string[] EqualityOperators = { "===", "!==", "==", "!=" };

        private static readonly Regex ExtendTargetLine = new(@"^[ \t]*extend[ \t]+(\w*)$", RegexOptions.CultureInvariant);

        /// <summary>
        /// <c>extend ‸</c>: the types methods can be added to. The built-in and package types, then the types and models
        /// this file sees, then those the project keeps in other files, each with its import. Null anywhere else.
        /// </summary>
        private List<CompletionItem> ExtendTargetCompletions(DocumentAnalysis analysis, int offset)
        {
            if (analysis.Markup.Syntax != SourceSyntax.Code || offset <= 0 || offset > analysis.Source.Text.Length) return null;
            string text = analysis.Source.Text;
            int lineStart = text.LastIndexOf('\n', offset - 1) + 1;
            Match header = ExtendTargetLine.Match(text.Substring(lineStart, offset - lineStart));
            if (!header.Success) return null;
            int end = offset;
            while (end < text.Length && Lexer.IsIdentChar(text[end])) end++;
            TextSpan replace = TextSpan.FromBounds(offset - header.Groups[1].Length, end);

            IEnumerable<string> builtIn = Analyzer.ExtendableTypes.Concat(Catalog.MethodReceivers).Where(n => n != KType.Any).Distinct(StringComparer.Ordinal);
            IEnumerable<string> declared = analysis.Symbols
                .Where(s => s.Alias == null && s.Shape.Type == KType.Type && s.Shape.Instance?.Type == KType.Map)
                .Select(s => s.Name);
            var items = declared.Distinct(StringComparer.Ordinal).Select(n => ExtendTargetItem(n, "type", "0", replace))
                .Concat(builtIn.Select(n => ExtendTargetItem(n, "built-in type", "1", replace)))
                .ToList();
            // Only a type or a model holds methods of its own: an enum's or an error's name can't be extended.
            items.AddRange(ProjectTypeCompletions(analysis, replace, "type", "model"));
            return items;
        }

        private static CompletionItem ExtendTargetItem(string name, string detail, string group, TextSpan replace) => new CompletionItem
        {
            Label = name,
            Kind = CompletionKind.Value,
            Detail = detail,
            ReplaceSpan = replace,
            SortText = group + name,
        };

        /// <summary>
        /// Where a value's <c>->type()</c> is compared with a type: after <c>$line->type() == ‸</c> (or !=, ===, !==) and at
        /// the start of an arm in <c>match $line->type() { ‸ }</c>. Only types fit there, never variables or commands: the
        /// type of the value and each type made from it when that is known (<c>Line</c>, <c>AtLine</c>...), else every
        /// type the file can see. A match leaves out the types its other arms already name, and an arm's type is written
        /// with its <c>=&gt;</c>. Null anywhere else.
        /// </summary>
        private List<CompletionItem> TypeNameSlotCompletions(DocumentAnalysis analysis, int offset, string trigger)
        {
            if (analysis.Markup.Syntax != SourceSyntax.Code || offset <= 0 || offset > analysis.Source.Text.Length) return null;
            if (trigger is not (null or " " or ",")) return null;
            string text = analysis.Source.Text;
            int wordStart = WordStart(text, offset);
            if (wordStart > 0 && text[wordStart - 1] is '$' or '@' or '.' or '\'' or '"' or '`' or '>') return null;
            int end = offset;
            while (end < text.Length && Lexer.IsIdentChar(text[end])) end++;
            int before = wordStart;
            while (before > 0 && char.IsWhiteSpace(text[before - 1])) before--;

            ExpressionRegion region;
            MethodCallNode typeCall;
            var used = new HashSet<string>(StringComparer.Ordinal);
            bool arm = false;
            string op = EqualityOperators.FirstOrDefault(s => before >= s.Length && string.CompareOrdinal(text, before - s.Length, s, 0, s.Length) == 0);
            if (op != null)
            {
                // $line->type() == ‸: the call just before the operator.
                typeCall = ComparedTypeCall(analysis, before, out region, op);
            }
            else
            {
                // match $line->type() { ‸ }: a new arm's type, at the start of its line or after a { or a comma.
                int lineStart = text.LastIndexOf('\n', Math.Max(0, wordStart - 1)) + 1;
                bool lineOpens = lineStart > 0 && string.IsNullOrWhiteSpace(text.Substring(lineStart, wordStart - lineStart));
                if (!lineOpens && !(before > 0 && text[before - 1] is '{' or ',')) return null;
                arm = true;
                // A space typed to indent the line or after the { leaves Enter free for a new line; after a comma it asks for the next type.
                bool quiet = trigger == " " && wordStart == offset && !(before > 0 && text[before - 1] == ',');
                if (MatchExpressionArmAt(analysis, wordStart, used) is (ExpressionRegion expressionRegion, MethodCallNode subject))
                    (region, typeCall) = (expressionRegion, subject);
                else if (MatchStatementArmAt(analysis, wordStart, used) is (ExpressionRegion statementRegion, MethodCallNode statementSubject))
                    (region, typeCall) = (statementRegion, statementSubject);
                else return null;
                if (quiet) return new List<CompletionItem>();
            }
            if (typeCall == null) return null;

            List<string> names = TypesFor(analysis, InferAt(analysis, region, typeCall.Target)).Where(n => !used.Contains(n)).ToList();
            // An arm ends its type with =>, unless the line goes on (AtLine, ‸ =>).
            return InsertTypeNames(text, wordStart, end, before, arm, names);
        }

        private MethodCallNode ComparedTypeCall(DocumentAnalysis analysis, int before, out ExpressionRegion region, string op)
        {
            int opStart = before - op.Length;
            region = analysis.InnermostRegion(r => r.SourceSpan.Start <= opStart && opStart < r.SourceSpan.End, opStart);
            if (region == null) return null;
            int opIndex = region.Source.FromSource(opStart);
            if (opIndex < 0 || !IsOperatorToken(region, opIndex, op)) return null;
            string value = region.Source.Value;
            return region.Nodes.SelectMany(n => n.DescendantsAndSelf()).OfType<MethodCallNode>()
                .Where(m => IsTypeCall(m) && m.Span.End <= opIndex && string.IsNullOrWhiteSpace(value.Substring(m.Span.End, opIndex - m.Span.End)))
                .OrderByDescending(m => m.Span.Length).FirstOrDefault();
        }

        private List<CompletionItem> InsertTypeNames(string text, int wordStart, int end, int before, bool arm, List<string> names)
        {
            string rest = text.Substring(end, (text.IndexOf('\n', end) is int nl and >= 0 ? nl : text.Length) - end);
            string after = arm && string.IsNullOrWhiteSpace(rest) ? " => " : string.Empty;
            // Straight after the operator or comma, the pick goes after a space, as the formatter writes it.
            string lead = wordStart == before && before > 0 && text[before - 1] is '=' or ',' ? " " : string.Empty;
            return names.Select((name, i) => new CompletionItem
            {
                Label = name,
                Kind = CompletionKind.Constant,
                Detail = "type",
                Documentation = $"What `->type()` gives for a value of {name}.",
                InsertText = lead + name + after,
                FilterText = name,
                ReplaceSpan = TextSpan.FromBounds(wordStart, end),
                SortText = "0" + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
            }).ToList();
        }

        /// <summary><c>$kind = match $line->type() { ‸ }</c>: the match's region and its ->type() call, the types its other arms name added to <paramref name="used"/>.</summary>
        private static (ExpressionRegion, MethodCallNode)? MatchExpressionArmAt(DocumentAnalysis analysis, int wordStart, HashSet<string> used)
        {
            if (analysis.RegionAt(wordStart) is not ExpressionRegion region) return null;
            int index = region.Source.FromSource(wordStart);
            if (index < 0) return null;
            string value = region.Source.Value;
            MatchNode match = region.Nodes.SelectMany(n => n.DescendantsAndSelf()).OfType<MatchNode>()
                .Where(m => m.Subject != null && m.Subject.Span.End < index && m.Span.Start < index && (index < m.Span.End || m.Span.End == value.Length))
                .OrderBy(m => m.Span.Length).FirstOrDefault();
            if (match?.Subject is not MethodCallNode subject || !IsTypeCall(subject)) return null;
            // Not inside an arm's result or its when test, where any value goes.
            if (match.Arms.Any(a => new[] { a.Result, a.Guard }.Any(part => part != null && part.Span.Start < index && index <= part.Span.End))) return null;
            foreach (IdentifierNode named in match.Arms.SelectMany(a => a.Patterns).OfType<IdentifierNode>())
                if (!(named.Span.Start <= index && index <= named.Span.End)) used.Add(named.Name);
            return (region, subject);
        }

        /// <summary>
        /// <c>match $line->type() { ‸ }</c> as a statement, whose arms are its &lt;case&gt; elements: the region of the
        /// match's value and its ->type() call, the types its other arms name added to <paramref name="used"/>. Null in an
        /// arm's result.
        /// </summary>
        private static (ExpressionRegion, MethodCallNode)? MatchStatementArmAt(DocumentAnalysis analysis, int wordStart, HashSet<string> used)
        {
            string text = analysis.Source.Text;
            MarkupElement match = analysis.Markup.DescendantElements()
                .Where(m => m.Name == "match" && m.ContentSpan.Start <= wordStart && wordStart <= m.ContentSpan.End)
                .OrderBy(m => m.ContentSpan.Length).FirstOrDefault();
            if (match == null) return null;
            // In a statement inside an arm's { } block: that statement's own suggestions.
            if (analysis.Markup.FindElementAt(wordStart) is { } inner && inner != match && !(inner.Name is "case" or "default" && inner.Parent == match)) return null;
            MarkupAttribute subjectAttribute = match.GetAttribute("value");
            ExpressionRegion region = subjectAttribute == null ? null : analysis.Regions.FirstOrDefault(r => r.Attribute == subjectAttribute);
            if (region?.Nodes.FirstOrDefault() is not MethodCallNode subject || !IsTypeCall(subject)) return null;
            foreach (MarkupElement arm in match.ChildElements.Where(c => c.Name is "case" or "default"))
            {
                bool holds = arm.Span.Start <= wordStart && wordStart <= arm.Span.End;
                // In an arm's result, after its =>, any value or statement goes.
                if (holds && text.AsSpan(arm.Span.Start, wordStart - arm.Span.Start).IndexOf("=>", StringComparison.Ordinal) >= 0) return null;
                MarkupAttribute patterns = arm.GetAttribute("is");
                ExpressionRegion armRegion = patterns == null ? null : analysis.Regions.FirstOrDefault(r => r.Attribute == patterns);
                foreach (IdentifierNode named in armRegion?.Nodes.SelectMany(n => n.DescendantsAndSelf()).OfType<IdentifierNode>() ?? Enumerable.Empty<IdentifierNode>())
                {
                    TextSpan at = armRegion.Source.ToSource(named.Span);
                    // The name being typed over isn't used yet.
                    if (!(holds && at.Start <= wordStart && wordStart <= at.End)) used.Add(named.Name);
                }
            }
            return (region, subject);
        }

        private static bool IsTypeCall(MethodCallNode call) => call.Name == "type" && call.Target != null && call.Arguments.Count == 0;

        /// <summary>
        /// The types <c>->type()</c> can name for a value of <paramref name="receiver"/>: its own declared type and every type
        /// made from it; every declared type when the value's type isn't known; none for a built-in value such as text.
        /// </summary>
        private static IEnumerable<string> TypesFor(DocumentAnalysis analysis, TypeShape receiver)
        {
            List<string> declared = analysis.Symbols.Where(s => s.EnumValues == null && s.Shape.Type == KType.Type).Select(s => s.Name).Distinct().ToList();
            if (receiver?.Name is string own && declared.Contains(own)) return analysis.TypeFamily(own);
            if (receiver == null || receiver.IsVague || receiver.Type is KType.Any or null) return declared;
            return Enumerable.Empty<string>();
        }
    }
}
