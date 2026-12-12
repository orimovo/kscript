using KScript.Metadata;
using KScript.Language.Analysis;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Features
{
    public sealed partial class LanguageService
    {
        /// <summary>
        /// After a leading dot (<c>@paint(color: .‸)</c>, <c>status: Status = .‸</c>, <c>.‸</c> in a method): what the
        /// checker reads the dot as decides what fits, so the suggestions and the errors agree. An enum's values in a
        /// typed slot, the record's fields and methods in its own method, each item's fields in a function slot, and
        /// nothing where the dot has no type. Null when the dot follows a value (<c>$post.‸</c>), which reads its field.
        /// </summary>
        private List<CompletionItem> LeadingDotCompletions(DocumentAnalysis analysis, int offset)
        {
            string text = analysis.Source.Text;
            if (offset > text.Length || analysis.Markup.Syntax != SourceSyntax.Code) return null;
            int wordStart = offset;
            while (wordStart > 0 && Lexer.IsIdentChar(text[wordStart - 1])) wordStart--;
            if (wordStart == 0 || text[wordStart - 1] != '.') return null;
            int dot = wordStart - 1;
            // @read(.‸, as: lines) or (..‸): the start of a file path, which the slot's own values complete.
            if (wordStart == offset && RawValueStart(text, offset) is int rawStart && text.Substring(rawStart, offset - rawStart) is "." or ".."
                && ExpectedSlotAt(analysis, rawStart) is { } fileSlot && SplitType(fileSlot.Type).Name == "file_path") return null;
            if (FollowsDotReceiver(text, dot)) return null;
            int wordEnd = offset;
            while (wordEnd < text.Length && Lexer.IsIdentChar(text[wordEnd])) wordEnd++;
            TextSpan replace = TextSpan.FromBounds(wordStart, wordEnd);

            // A dot in text (a mask's ```text rows, 'a.b') is a character, not a member.
            if (InStringToken(analysis, dot)) return null;
            DotSlot slot = SlotOfDot(analysis, dot, wordStart == wordEnd, out DocumentAnalysis read);
            TypeShape self = read.ScopeAt(dot)?.Lookup("this", dot)?.Shape ?? analysis.ScopeAt(dot)?.Lookup("this", dot)?.Shape;
            slot = ResolveDotOwner(dot, slot, read, self);
            if (slot == null) return null;
            if (CompleteDotWords(offset, text, wordStart, replace, ref slot, self, out List<CompletionItem> items)) return items;
            if (slot.Owner == null) return items;
            return CompleteDotOwners(analysis, text, wordEnd, replace, slot, self, items);
        }

        private bool FollowsDotReceiver(string text, int dot)
        {
            int before = dot;
            while (before > 0 && text[before - 1] is ' ' or '\t') before--;
            char previous = before > 0 ? text[before - 1] : '\n';
            // $post.title, @f().x, [1].y, 'a'.b, 1..5: a dot after a value reads from that value. After a word and a
            // space (echo .id, return .name, in .tags) it starts its own value.
            if (Lexer.IsIdentChar(previous) && (before == dot || !AfterKeyword(text, before))
                || previous is ')' or ']' or '}' or '\'' or '"' or '`' or '.' or '$' or '@'
                // $user?.‸ reads from the value; a ternary's ? .‸ with a space starts a value of its own.
                || previous == '?' && before == dot) return true;
            return false;
        }

        private DotSlot ResolveDotOwner(int dot, DotSlot slot, DocumentAnalysis read, TypeShape self)
        {
            // Nothing says yet what the dot reads (.‸ = 1, .‸[$at], an item function of no known type): in a method or
            // a loop, a name the record or the loop's item has is theirs, as it runs.
            if (slot == null || slot.Words == null && slot.Owner == null || slot.Item && slot.Others == null && IsUnknown(slot.Owner))
            {
                List<TypeShape> around = OwnersAround(read, dot, self);
                if (around.Count > 0) slot = new DotSlot(null, null, around[0], Others: around.Skip(1).ToList());
            }
            return slot;
        }

        private bool CompleteDotWords(int offset, string text, int wordStart, TextSpan replace, ref DotSlot slot, TypeShape self, out List<CompletionItem> items)
        {
            items = new List<CompletionItem>();
            if (slot.Words != null)
            {
                Symbol sourceEnum = slot.Enum;
                items.AddRange(slot.Words.Select((w, n) => new CompletionItem
                {
                    Label = w,
                    Kind = CompletionKind.Value,
                    Detail = sourceEnum != null ? $"{sourceEnum.Name}.{w}" : null,
                    ReplaceSpan = replace,
                    SortText = n.ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
                }));
                // The slot's words win (@mark(s: .‸) offers Status's). Once what is typed starts none of them, the name
                // is the record's own (fn current(): NoteColor => .co‸ reads .color), so its members are offered.
                string typed = text.Substring(wordStart, offset - wordStart);
                if (self == null || slot.Enum == null || typed.Length == 0
                    || slot.Words.Any(w => w.StartsWith(typed, StringComparison.OrdinalIgnoreCase))) return true;
                slot = new DotSlot(null, null, self);
            }
            return false;
        }

        private void AddBuiltInDotMethods(DocumentAnalysis analysis, TextSpan replace, List<CompletionItem> items, bool existingArguments, int rank, TypeShape owner)
        {
            if (owner.Type != KType.Any || owner.Kind != null || owner.Declared)
            {
                foreach (CompletionItem method in MethodItems(analysis, owner, replace, existingArguments))
                {
                    if (method.Kind != CompletionKind.Method || items.Any(i => i.Label == method.Label)) continue;
                    items.Add(new CompletionItem
                    {
                        Label = method.Label,
                        Kind = method.Kind,
                        Detail = method.Detail,
                        Documentation = method.Documentation,
                        InsertText = method.InsertText,
                        IsSnippet = method.IsSnippet,
                        ReplaceSpan = method.ReplaceSpan,
                        Deprecated = method.Deprecated,
                        SortText = $"{rank}2{method.Label}",
                    });
                }
            }
        }

        private List<CompletionItem> CompleteDotOwners(DocumentAnalysis analysis, string text, int wordEnd, TextSpan replace, DotSlot slot, TypeShape self, List<CompletionItem> items)
        {
            // In a loop: the item's members first, then the outer loops' and the record's that it hasn't (what .name
            // would read). An item function where a value fits too (->index_of(.facing)) also takes the record's.
            IEnumerable<TypeShape> owners = new[] { slot.Owner }.Concat(slot.Others ?? (IEnumerable<TypeShape>)Array.Empty<TypeShape>())
                .Where(o => !IsUnknown(o)).Distinct();
            int after = wordEnd;
            while (after < text.Length && text[after] is ' ' or '\t') after++;
            bool existingArguments = after < text.Length && text[after] == '(';
            int rank = items.Count > 0 ? 1 : 0;
            foreach (TypeShape owner in owners)
            {
                foreach (FieldInfo field in owner.Fields.Values)
                {
                    if (items.Any(i => i.Label == field.Name) || !Analyzer.OffersField(field, self)) continue;
                    items.Add(new CompletionItem { Label = field.Name, Kind = CompletionKind.Field, Detail = field.DeclaredType ?? field.Shape?.Display(), Documentation = Analyzer.IsNeighbour(field) ? field.Description : null, ReplaceSpan = replace, SortText = $"{rank}0{field.Name}" });
                }
                // Then its methods: .upper() calls the item's method as ->upper() does, so a loop over text, numbers or
                // dates offers theirs, and a record's own methods come with the built-in ones.
                IEnumerable<Symbol> own = slot.Item && ReferenceEquals(owner, slot.Owner) ? Enumerable.Empty<Symbol>() : owner.Methods.Values.Concat(analysis.ExtensionMethodsFor(owner));
                foreach (Symbol method in own.GroupBy(m => m.Name, StringComparer.Ordinal).Select(g => g.First()))
                {
                    // operator +(other) is called by writing +, never .+().
                    if (method.Name.Length == 0 || !Lexer.IsIdentStart(method.Name[0]) || items.Any(i => i.Label == method.Name)) continue;
                    items.Add(new CompletionItem { Label = method.Name, Kind = CompletionKind.Method, Detail = "method", InsertText = method.Name + "()", ReplaceSpan = replace, SortText = $"{rank}1{method.Name}" });
                }
                AddBuiltInDotMethods(analysis, replace, items, existingArguments, rank, owner);
                rank++;
            }
            return items;
        }

        private static bool IsUnknown(TypeShape shape) =>
            shape == null || ReferenceEquals(shape, TypeShape.Unknown) || shape.Type == KType.Any && shape.Fields.Count == 0 && shape.Methods.Count == 0 && shape.Kind == null && !shape.Declared;

        /// <summary>What a <c>.name</c> at <paramref name="dot"/> can read when no slot says: the items of the loops around it, innermost first, then the record.</summary>
        private static List<TypeShape> OwnersAround(DocumentAnalysis analysis, int dot, TypeShape self)
        {
            var owners = analysis.LoopItems
                .Where(l => l.Body.Start <= dot && dot <= l.Body.End).OrderBy(l => l.Body.Length)
                .Select(l => l.Item.Shape).Where(s => !IsUnknown(s) && (s.Fields.Count > 0 || s.Methods.Count > 0)).ToList();
            if (!IsUnknown(self)) owners.Add(self);
            return owners;
        }

        /// <summary>True when the word ending at <paramref name="end"/> is a keyword (echo, return, in, and), not a value's name.</summary>
        private static bool AfterKeyword(string text, int end)
        {
            int start = end;
            while (start > 0 && Lexer.IsIdentChar(text[start - 1])) start--;
            if (start > 0 && text[start - 1] is '$' or '@' or '.') return false;
            return text.Substring(start, end - start) is "echo" or "return" or "in" or "and" or "or" or "not" or "if" or "elif" or "while"
                or "log" or "throw" or "match" or "yield" or "print" or "else" or "guard";
        }

        /// <summary>True when <paramref name="offset"/> is inside a quoted string or a text block of an expression.</summary>
        private static bool InStringToken(DocumentAnalysis analysis, int offset)
        {
            if (analysis.RegionAt(offset) is not ExpressionRegion region || region.Source.FromSource(offset) < 0) return false;
            int local = region.Source.FromSource(offset);
            var lexer = new Lexer(region.Source.Value, 0, region.Source.Value.Length);
            for (Token t = lexer.Next(); t.Kind != TokenKind.EndOfInput && t.Span.Start < local; t = lexer.Next())
            {
                if (t.Kind == TokenKind.String && local < t.Span.End) return true;
            }
            return false;
        }

        /// <summary>What the checker read the dot at <paramref name="dot"/> as. With no name after it yet, the dot reads as a placeholder name would.</summary>
        private DotSlot SlotOfDot(DocumentAnalysis analysis, int dot, bool empty, out DocumentAnalysis read)
        {
            read = analysis;
            if (Slot(analysis, dot) is DotSlot slot) return slot;
            if (!empty) return null;
            const string placeholder = "dot_member_placeholder";
            string text = analysis.Source.Text.Insert(dot + 1, placeholder);
            read = Analyzer.Analyze(text, analysis.Path, Files, Catalog, null, projectWide: false);
            return Slot(read, dot);
        }

        /// <summary>
        /// The slot the checker kept for the dot. A dot in brackets, ( .name ), is kept where its brackets open, as
        /// a bracketed expression's span takes in its brackets.
        /// </summary>
        private static DotSlot Slot(DocumentAnalysis analysis, int dot)
        {
            if (analysis.DotSlots.TryGetValue(dot, out DotSlot slot)) return slot;
            string text = analysis.Source.Text;
            for (int at = dot; at > 0 && text[at - 1] is ' ' or '\t' or '(';)
            {
                at--;
                if (text[at] == '(' && analysis.DotSlots.TryGetValue(at, out slot)) return slot;
            }
            return null;
        }
    }
}
