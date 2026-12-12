using KScript.Language.Analysis;
using KScript.Metadata;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Features
{
    /// <summary>
    /// The brackets after a built-in type where it is written, <c>$routes: graph(of: City, dir‸) = []</c>,
    /// <c>name: string(min: 3, ‸)</c>, <c>password(upper, ‸)</c>: suggestions, hovers and signature help for the
    /// arguments the type takes (<see cref="TypeArguments"/>), one reader for all three.
    /// </summary>
    public sealed partial class LanguageService
    {
        /// <summary>
        /// Where the caret is in a type's brackets: the type written before them, its arguments, those already written,
        /// the option whose value the caret is in (null on a name), the word at the caret and which argument is active.
        /// </summary>
        private sealed record TypeArgumentSpot(string Head, int Open, IReadOnlyList<TypeArgument> Arguments, HashSet<string> Written,
            string ValueOf, TextSpan Word, bool AfterNot, TypeArgument Active);

        private static TypeArgumentSpot TypeArgumentAt(DocumentAnalysis analysis, int offset)
        {
            if (analysis.Markup.Syntax != SourceSyntax.Code || offset <= 0 || offset > analysis.Source.Text.Length) return null;
            string text = analysis.Source.Text;
            int lineStart = text.LastIndexOf('\n', offset - 1) + 1;
            int lineEnd = text.IndexOf('\n', offset) is int nl and >= 0 ? nl : text.Length;

            // The ( the caret is inside, on the caret's line.
            int open = FindTypeArgumentOpen(offset, text, lineStart);
            if (open <= lineStart) return null;

            // The type before it: a name, with [] for a list's (string[](max: 5)).
            string head = TypeArgumentHead(text, lineStart, open);
            if (head == null) return null;
            // A built-in type's arguments, or the rules a type of the script's own made from one other type takes (Slug(max: 40)).
            IReadOnlyList<TypeArgument> arguments = TypeArguments.For(head)
                ?? (analysis.ScopeAt(open).Lookup(head, open)?.Shape is { Type: KType.Type, Instance.RefinementBase: not null } ? TypeArguments.RuleArguments : null);
            if (arguments == null) return null;

            int close = FindTypeArgumentClose(text, lineEnd, open);
            string inside = text.Substring(open + 1, close - open - 1);
            int caret = offset - open - 1;

            // The part the caret is in, between commas.
            string part = ActiveTypeArgument(inside, caret);
            int colon = TopLevel.Split(part, ':').Count > 1 ? part.IndexOf(':') : -1;
            string valueOf = colon >= 0 ? part.Substring(0, colon).Trim() : null;
            string typed = part.TrimStart();
            bool afterNot = valueOf == null && typed.StartsWith("not ", StringComparison.Ordinal);

            int wordStart = WordStart(text, offset);
            int wordEnd = offset;
            while (wordEnd < text.Length && Lexer.IsIdentChar(text[wordEnd])) wordEnd++;

            // The names written in the other parts, flags and not flags included.
            HashSet<string> written = WrittenTypeArguments(inside, caret);

            string current = valueOf ?? text.Substring(wordStart, wordEnd - wordStart);
            TypeArgument active = arguments.FirstOrDefault(a => a.Name == current)
                ?? (valueOf == null ? arguments.FirstOrDefault(a => !written.Contains(a.Name) && a.Name.StartsWith(current, StringComparison.Ordinal)) : null);
            return new TypeArgumentSpot(head, open, arguments, written, valueOf, TextSpan.FromBounds(wordStart, wordEnd), afterNot, active);
        }

        private static int FindTypeArgumentOpen(int offset, string text, int lineStart)
        {
            int open = -1, depth = 0;
            for (int i = offset - 1; i >= lineStart; i--)
            {
                char c = text[i];
                if (c is ')' or ']' or '}') depth++;
                else if (c is '[' or '{') { if (depth == 0) return -1; depth--; }
                else if (c == '(')
                {
                    if (depth == 0) { open = i; break; }
                    depth--;
                }
            }
            return open;
        }

        private static string TypeArgumentHead(string text, int lineStart, int open)
        {
            int headEnd = open;
            while (headEnd > lineStart && text[headEnd - 1] is ' ' or '\t') headEnd--;
            int headStart = headEnd;
            while (headStart >= lineStart + 2 && text[headStart - 1] == ']' && text[headStart - 2] == '[') headStart -= 2;
            int nameEnd = headStart;
            while (headStart > lineStart && Lexer.IsIdentChar(text[headStart - 1])) headStart--;
            if (headStart == nameEnd) return null;
            string head = text.Substring(headStart, headEnd - headStart);
            // Only where a type goes: after a name's colon ($x: graph(, name: string(, fn f(a: int(), after as, or after | in a union.
            int before = headStart;
            while (before > lineStart && text[before - 1] is ' ' or '\t') before--;
            bool typePlace = before > lineStart && text[before - 1] is ':' or '|'
                || before >= lineStart + 2 && text.Substring(before - 2, 2) == "as" && (before - 2 == lineStart || !Lexer.IsIdentChar(text[before - 3]))
                // type Slug with [string(max: 40)]
                || before > lineStart && text[before - 1] is '[' or ',' && text.Substring(lineStart, before - lineStart).Contains("with [", StringComparison.Ordinal);
            if (!typePlace || head.StartsWith('$')) return null;
            return head;
        }

        private static int FindTypeArgumentClose(string text, int lineEnd, int open)
        {
            int close = open + 1;
            for (int depth = 0; close < lineEnd; close++)
            {
                char c = text[close];
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') { if (depth == 0) break; depth--; }
            }
            return close;
        }

        private static string ActiveTypeArgument(string inside, int caret)
        {
            int partStart = 0;
            int depth = 0;
            for (int i = 0; i < caret; i++)
            {
                char c = inside[i];
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') depth--;
                else if (c == ',' && depth == 0) partStart = i + 1;
            }
            string part = inside.Substring(partStart, caret - partStart);
            return part;
        }

        private static HashSet<string> WrittenTypeArguments(string inside, int caret)
        {
            var written = new HashSet<string>(StringComparer.Ordinal);
            int at = 0;
            foreach (string piece in TopLevel.Split(inside, ','))
            {
                int pieceStart = at;
                at += piece.Length + 1;
                if (pieceStart <= caret && caret <= pieceStart + piece.Length) continue;
                string s = piece.Trim();
                if (s.StartsWith("not ", StringComparison.Ordinal)) s = s.Substring(4).Trim();
                int c = s.IndexOf(':');
                string name = (c >= 0 ? s.Substring(0, c) : s).Trim();
                if (name.Length > 0) written.Add(name);
            }
            return written;
        }

        /// <summary>
        /// Suggestions in a type's brackets: the arguments not written yet (flags as bare words, the others with their
        /// colon), only flags after not, and after an argument's colon the types (of:, edge:) or values (ip's version:)
        /// it takes. Null where its value is anything (pattern: and its consts), so other suggestions run there.
        /// </summary>
        private List<CompletionItem> TypeArgumentCompletions(DocumentAnalysis analysis, int offset, string trigger)
        {
            if (trigger is not (null or " " or "(" or "," or ":")) return null;
            if (TypeArgumentAt(analysis, offset) is not { } spot) return null;
            string text = analysis.Source.Text;
            bool straightAfter(char c) => spot.Word.Start == offset && offset > 0 && text[offset - 1] == c;
            if (spot.ValueOf != null)
            {
                TypeArgument option = spot.Arguments.FirstOrDefault(a => a.Name == spot.ValueOf);
                if (option == null) return new List<CompletionItem>();
                string lead = straightAfter(':') ? " " : string.Empty;
                if (option.TakesType)
                    return TypeCompletions(analysis, spot.Word).Select(i => lead.Length == 0 ? i : i.Inserting(lead + (i.InsertText ?? i.Label))).ToList();
                if (option.Values != null)
                    return option.Values.Select((v, n) => new CompletionItem
                    {
                        Label = v, Kind = CompletionKind.Value, Detail = $"{spot.Head}({option.Name}:)", Documentation = Describe(option),
                        InsertText = lead + v, FilterText = v, ReplaceSpan = spot.Word, SortText = n.ToString("D2", System.Globalization.CultureInfo.InvariantCulture),
                    }).ToList();
                // pattern: $name_line names a const, which the rule-constant suggestions offer.
                return option.Name == "pattern" ? null : new List<CompletionItem>();
            }
            // A space typed after ( or a comma asks; one typed after a name (graph(directed ‸) doesn't.
            if (trigger == " " && spot.Word.Start == offset && !spot.AfterNot
                && !(SeparatorBeforeSpaces(text, offset) is '(' or ',')) return new List<CompletionItem>();
            string space = straightAfter(',') ? " " : string.Empty;
            return spot.Arguments.Where(a => !spot.Written.Contains(a.Name) && (!spot.AfterNot || a.Flag)).Select((a, n) => new CompletionItem
            {
                Label = a.Name,
                Kind = CompletionKind.Parameter,
                Detail = a.Label,
                Documentation = Describe(a),
                InsertText = space + (a.Flag ? a.Name : a.Name + ": "),
                FilterText = a.Name,
                ReplaceSpan = spot.Word,
                SuggestAgain = !a.Flag && (a.TakesType || a.Values != null),
                SortText = n.ToString("D2", System.Globalization.CultureInfo.InvariantCulture),
            }).ToList();
        }

        /// <summary>What an argument does: its own description, or for a rule (min, max...) the field attribute's in the catalog.</summary>
        private string Describe(TypeArgument argument) =>
            argument.Description ?? Catalog.GetElement("field")?.GetAttribute(argument.Name)?.Description ?? $"A rule for the value.";

        /// <summary>The argument named at the caret in a type's brackets, described.</summary>
        private HoverResult TypeArgumentHover(DocumentAnalysis analysis, int offset)
        {
            string text = analysis.Source.Text;
            if (offset >= text.Length || !Lexer.IsIdentChar(text[offset]) && !(offset > 0 && Lexer.IsIdentChar(text[offset - 1]))) return null;
            int end = offset;
            while (end < text.Length && Lexer.IsIdentChar(text[end])) end++;
            if (TypeArgumentAt(analysis, end) is not { ValueOf: null } spot) return null;
            string word = text.Substring(spot.Word.Start, spot.Word.End - spot.Word.Start);
            if (spot.Arguments.FirstOrDefault(a => a.Name == word) is not { } argument) return null;
            return new HoverResult($"```kscript-code\n{spot.Head}({argument.Label})\n```\n{Describe(argument)}", spot.Word);
        }

        /// <summary><c>graph(of: City, ‸)</c>: the type's arguments, the one at the caret (or the next to write) active.</summary>
        private SignatureHelpResult TypeArgumentSignatureHelp(DocumentAnalysis analysis, int offset)
        {
            if (TypeArgumentAt(analysis, offset) is not { } spot) return null;
            var result = new SignatureHelpResult();
            result.Signatures.Add(new SignatureInfo
            {
                Label = spot.Head + "(" + string.Join(", ", spot.Arguments.Select(a => a.Label)) + ")",
                Documentation = $"The arguments {spot.Head} takes where it is written.",
                Parameters = spot.Arguments.Select(a => (a.Label, Describe(a))).ToList(),
            });
            TypeArgument active = spot.Active ?? spot.Arguments.FirstOrDefault(a => !spot.Written.Contains(a.Name));
            result.ActiveParameter = active == null ? -1 : spot.Arguments.ToList().IndexOf(active);
            return result;
        }
    }
}
