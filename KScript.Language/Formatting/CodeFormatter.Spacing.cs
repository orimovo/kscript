using System.Text;

using KScript.Language.Rules;
using KScript.Syntax;
using KScript.Syntax.Grammar;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Formatting
{
    public static partial class CodeFormatter
    {
        #region Spacing

        /// <summary>
        /// Spaces: after a comma, after the colon of <c>name: value</c> (attributes, named arguments, map keys,
        /// parameter types and type fields), around a statement's assignment and a named attribute's <c>=</c>, before a
        /// block's <c>{</c> and a trailing <c>//</c> comment, and after a block's <c>}</c>.
        /// </summary>
        private static string Space(string text)
        {
            Scan s = Read(text);
            Edits edits = new Edits();
            HashSet<int> annotationColons = new HashSet<int>();
            SpaceDeclarations(s, edits, annotationColons);
            SpaceStatements(s, edits, annotationColons);
            return edits.Apply(text);
        }

        private static void SpaceDeclarations(Scan s, Edits edits, HashSet<int> annotationColons)
        {
            string text = s.Text;
            foreach (MarkupElement declaration in CodeParser.Parse(text).DescendantElements())
            {
                if (declaration.Name is "model" or "type" or "error" or "job" or "event" or "fn"
                    && declaration.GetAttribute("name") is MarkupAttribute name)
                {
                    int nameEnd = declaration.GetAttribute("optional")?.Span.End ?? name.Span.End;
                    JoinOptions(s, edits, nameEnd, declaration.StartTagSpan.End);
                }

                MarkupAttribute annotation = declaration.Name switch
                {
                    "field" or "let" or "set" => declaration.GetAttribute("type"),
                    "fn" => declaration.GetAttribute("returns"),
                    _ => null,
                };
                if (declaration.GetAttribute("params")?.Value is DecodedText parameters) SpaceUnions(s, edits, parameters.SourceSpan, groups: true);
                if (annotation?.Value is not DecodedText value) continue;
                TextSpan span = value.SourceSpan;
                SpaceAfterAnnotationColon(s, edits, annotationColons, span.Start);
                SpaceUnions(s, edits, span, groups: false);
                for (int end = span.Start; end < span.End; end++)
                {
                    if (!Lexer.IsIdentChar(text[end]) && text[end] != ']') continue;
                    int open = JoinOptions(s, edits, end + 1, span.End);
                    if (open >= 0 && s.Match[open] > open) end = s.Match[open];
                }
            }
        }

        // A field's, a variable's or a return's type is written one space after its colon: y: int, $count: int = 0,
        // fn total(): int. Wherever the field sits in its block, so `y:int` on a type's second line is spaced too.
        private static void SpaceAfterAnnotationColon(Scan s, Edits edits, HashSet<int> annotationColons, int typeStart)
        {
            string text = s.Text;
            int colon = typeStart - 1;
            while (colon >= 0 && text[colon] is ' ' or '\t') colon--;
            if (colon < 0 || text[colon] != ':' || Peek(text, colon - 1) == ':' || !Editable(s, colon)) return;
            if (!annotationColons.Add(colon)) return;
            if (typeStart - colon - 1 != 1 || text[colon + 1] != ' ') edits.Replace(colon + 1, typeStart - colon - 1, " ");
        }

        private static int JoinOptions(Scan s, Edits edits, int nameEnd, int limit)
        {
            string text = s.Text;
            int open = nameEnd;
            while (Peek(text, open) is ' ' or '\t') open++;
            if (open >= limit || text[open] != '(' || !Editable(s, open)) return -1;
            if (open > nameEnd) edits.Replace(nameEnd, open - nameEnd, string.Empty);
            return open;
        }

        // A union's | is written tight (int|uuid), and so is the | between a group's names (id|slug: int).
        // In a parameter list, a | after a member's type and before the next member's name: separates the
        // members of a one-of group, with a space either side: (as: draft|live | template: Template).
        private static void SpaceUnions(Scan s, Edits edits, TextSpan span, bool groups)
        {
            string text = s.Text;
            bool typed = false, inDefault = false;
            for (int i = span.Start; i < span.End && i < text.Length; i++)
            {
                if (!Editable(s, i)) continue;
                char c = text[i];
                if (UpdateUnionContext(text, ref typed, ref inDefault, i, c)) continue;
                if (c != '|' || inDefault || Peek(text, i + 1) is '>' or '|' || Peek(text, i - 1) == '|') continue;
                bool member = groups && typed && StartsMember(text, i + 1);
                if (member) typed = false;
                SpaceUnionBar(text, edits, span, i, member ? " " : string.Empty);
            }
        }

        private static bool UpdateUnionContext(string text, ref bool typed, ref bool inDefault, int i, char c)
        {
            if (c is ',' or '(') { typed = false; inDefault = false; return true; }
            if (c == ')') { inDefault = false; return true; }
            if (c == ':' && Peek(text, i + 1) != ':' && Peek(text, i - 1) != ':') { typed = true; return true; }
            if (c == '=' && Peek(text, i + 1) is not ('>' or '=') && Peek(text, i - 1) is not ('!' or '<' or '>' or '=')) { inDefault = true; return true; }
            return false;
        }

        private static void SpaceUnionBar(string text, Edits edits, TextSpan span, int i, string side)
        {
            int before = i;
            while (before > span.Start && text[before - 1] is ' ' or '\t') before--;
            if (before > 0 && text[before - 1] != '\n' && !text.AsSpan(before, i - before).SequenceEqual(side)) edits.Replace(before, i - before, side);
            int after = i + 1;
            while (after < span.End && text[after] is ' ' or '\t') after++;
            if (after < text.Length && text[after] is not ('\n' or '\r') && !text.AsSpan(i + 1, after - i - 1).SequenceEqual(side)) edits.Replace(i + 1, after - i - 1, side);
        }

        // The text after a | is a member's name and its colon, template: or to?:, as ParameterList reads it.
        private static bool StartsMember(string text, int at)
        {
            int k = SkipSpaces(text, at);
            if (!Lexer.IsIdentStart(Peek(text, k))) return false;
            while (Lexer.IsIdentChar(Peek(text, k))) k++;
            k = SkipSpaces(text, k);
            if (Peek(text, k) == '?') k++;
            k = SkipSpaces(text, k);
            return Peek(text, k) == ':' && Peek(text, k + 1) != ':';
        }

        private static void SpaceStatements(Scan s, Edits edits, HashSet<int> annotationColons)
        {
            string text = s.Text;
            int statementStart = 0;
            bool assignedInStatement = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (s.States[i] == State.LineComment) SpaceTrailingComment(s, edits, i);
                if (!Editable(s, i)) continue;
                if (SpaceStatementBoundary(s, edits, i))
                {
                    statementStart = i + 1;
                    assignedInStatement = false;
                    continue;
                }
                if (c == '=' && Peek(text, i + 1) == '>' && Peek(text, i - 1) is not ('=' or '>' or '<' or '!'))
                {
                    SpaceArrow(s, edits, i);
                    if (s.ArmArrow[i])
                    {
                        // The arm's statement starts here: 1 => total += 1.
                        statementStart = i + 2;
                        assignedInStatement = false;
                    }
                    i++;
                    continue;
                }
                if (SpacePunctuation(s, edits, annotationColons, i)) continue;
                if (IsAssignment(text, i, out int length))
                {
                    SpaceAssignment(s, edits, i, length, statementStart, assignedInStatement);
                    if (!s.InExpression[i]) assignedInStatement = true;
                    i += length - 1;
                }
            }
        }

        private static void SpaceTrailingComment(Scan s, Edits edits, int i)
        {
            if ((i > 0 && s.States[i - 1] == State.LineComment) || s.Verbatim[i]) return;
            if (Peek(s.Text, i - 1) is not ('\0' or ' ' or '\t' or '\n')) edits.Insert(i, " ");
        }

        // A newline outside an expression or a block brace starts a fresh assignment context.
        private static bool SpaceStatementBoundary(Scan s, Edits edits, int i)
        {
            string text = s.Text;
            char c = text[i];
            if (c == '\n') return !s.InExpression[i] && !EndsWithContinuation(s, i) && !StartsWithContinuation(text, i + 1);
            if (!s.IsBlock[i]) return false;
            if (c == '{')
            {
                if (Peek(text, i - 1) is not (' ' or '\t' or '\n')) edits.Insert(i, " ");
            }
            else if (c == '}')
            {
                if (Lexer.IsIdentStart(Peek(text, i + 1))) edits.Insert(i + 1, " ");
            }
            else return false;
            return true;
        }

        private static void SpaceArrow(Scan s, Edits edits, int i)
        {
            string text = s.Text;
            // fn f(x) => expr, lambdas and match arms: one space either side of =>.
            char before = Peek(text, i - 1);
            if (before != ' ' && before != '\t' && before != '\n' && before != '\0') edits.Insert(i, " ");
            char after = Peek(text, i + 2);
            // (A block's { straight after => gets its space from the block rule above.)
            if (after != ' ' && after != '\t' && after != '\n' && after != '\0' && !(after == '{' && s.IsBlock[i + 2])) edits.Insert(i + 2, " ");
        }

        private static bool SpacePunctuation(Scan s, Edits edits, HashSet<int> annotationColons, int i)
        {
            string text = s.Text;
            switch (text[i])
            {
                case '(' when i > 0 && text[i - 1] is ' ' or '\t' && FnKeywordBefore(text, i) is int fnEnd:
                    // A lambda's parameters sit straight after fn: fn(item) => ..., never fn (item).
                    edits.Replace(fnEnd, i - fnEnd, string.Empty);
                    return true;
                case '{' when !s.IsBlock[i] && s.Match[i] > i:
                    SpaceMap(s, edits, i);
                    return true;
                case ',':
                    SpaceComma(text, edits, i);
                    return true;
                case ':' when annotationColons.Contains(i):
                    return true;
                case ':' when Peek(text, i + 1) != ':' && Peek(text, i - 1) != ':' && AfterKey(s, i):
                    if (Peek(text, i + 1) is not (' ' or '\t' or '\n' or '\r' or '\0' or '/')) edits.Insert(i + 1, " ");
                    return true;
                default:
                    return false;
            }
        }

        private static void SpaceMap(Scan s, Edits edits, int i)
        {
            string text = s.Text;
            if (s.ThrowPayload[i] && i > 0 && !char.IsWhiteSpace(text[i - 1])) edits.Insert(i, " ");
            // Map literals: { a: 1 } with a space inside the braces, when they open and close on one line.
            int close = s.Match[i];
            char next = Peek(text, i + 1);
            if (close != i + 1 && text.IndexOf('\n', i, close - i) < 0 && Editable(s, close))
            {
                if (next != ' ' && next != '\t') edits.Insert(i + 1, " ");
                char last = Peek(text, close - 1);
                if (last != ' ' && last != '\t') edits.Insert(close, " ");
            }
        }

        private static void SpaceComma(string text, Edits edits, int i)
        {
            int prev = i - 1;
            while (prev >= 0 && text[prev] is ' ' or '\t') prev--;
            if (prev < i - 1 && prev >= 0 && text[prev] is not ('\n' or ',' or '(' or '['))
                edits.Replace(prev + 1, i - prev - 1, string.Empty);
            if (Peek(text, i + 1) is not (' ' or '\t' or '\n' or '\r' or ')' or ']' or '}' or ',' or '\0'))
                edits.Insert(i + 1, " ");
        }

        private static void SpaceAssignment(Scan s, Edits edits, int i, int length, int statementStart, bool assignedInStatement)
        {
            string text = s.Text;
            bool statementLevel = !s.InExpression[i] && !assignedInStatement && LooksLikeTarget(s, statementStart, i);
            bool named = s.InExpression[i] && length == 1 && AfterKey(s, i);
            if (statementLevel || named)
            {
                char before = Peek(text, i - 1);
                if (before != ' ' && before != '\t') edits.Insert(i, " ");
                char after = Peek(text, i + length);
                if (after != ' ' && after != '\t' && after != '\n' && after != '\0') edits.Insert(i + length, " ");
            }
        }

        /// <summary>
        /// True when the formatter writes one space after the <c>:</c> at <paramref name="colon"/>: the colon after a
        /// name (a field, parameter, variable or named argument), a <c>?</c> (<c>y?: int</c>), a return's <c>)</c>
        /// or a quoted map key, in code (not a string or a comment). Completion asks this so a value picked straight after
        /// <c>y:</c> lands as <c>y: int</c>, as Format Document would leave it. The text after the colon may be unfinished.
        /// </summary>
        public static bool SpacesAfterColon(string text, int colon)
        {
            if (colon <= 0 || colon >= text.Length || text[colon] != ':' || Peek(text, colon - 1) == ':' || Peek(text, colon + 1) == ':') return false;
            Scan s = Read(text);
            if (!Editable(s, colon)) return false;
            int p = colon - 1;
            while (p >= 0 && text[p] is ' ' or '\t') p--;
            if (p < 0) return false;
            if (text[p] is '\'' or '"') return AfterKey(s, colon);
            return Lexer.IsIdentChar(text[p]) || text[p] is '?' or ')';
        }

        /// <summary>
        /// True where an assignment the lexer reads starts (<c>= += ~/= **= ??=</c> and the rest of
        /// <see cref="OperatorTable.Assignments"/>), not at the = of ==, =&gt;, &lt;= or inside a longer operator.
        /// </summary>
        private static bool IsAssignment(string text, int i, out int length)
        {
            length = 0;
            // Inside an operator that starts earlier: the = of +=, the / of ~/=.
            for (int j = Math.Max(0, i - 2); j < i; j++)
            {
                if (SymbolAt(text, j) is string earlier && j + earlier.Length > i) return false;
            }
            if (SymbolAt(text, i) is not string op || !OperatorTable.Assignments.Contains(op)) return false;
            length = op.Length;
            return true;
        }

        /// <summary>The longest operator the lexer reads at <paramref name="i"/>, or null.</summary>
        private static string SymbolAt(string text, int i) =>
            OperatorTable.Symbols.FirstOrDefault(symbol => i + symbol.Length <= text.Length && string.CompareOrdinal(text, i, symbol, 0, symbol.Length) == 0);

        /// <summary>The statement so far is an assignment target: a name with optional .field, [index] or : type, maybe after const.</summary>
        private static bool LooksLikeTarget(Scan s, int start, int op)
        {
            string head = s.Text.Substring(start, op - start).Trim();
            if (head.StartsWith("const ", StringComparison.Ordinal)) head = head.Substring(6).TrimStart();
            if (head.Length == 0 || !(Lexer.IsIdentStart(head[0]) || head[0] == '$')) return false;
            string first = WordAt(head, head[0] == '$' ? 1 : 0);
            if (first is "if" or "elif" or "while" or "for" or "match" or "case" or "when" or "return" or "echo" or "throw" or "fn" or "import" or "type" or "enum" or "exit" or "extend" or "policy" or "listener" or "event" or "override")
            {
                return false;
            }
            return true;
        }

        /// <summary>
        /// The end of a lone <c>fn</c> keyword before the <c>(</c> at <paramref name="open"/>, with only spaces or tabs
        /// between them (<c>fn (item)</c>), or null. Not a name that ends in fn ($fn, @fn, .fn, myfn).
        /// </summary>
        private static int? FnKeywordBefore(string text, int open)
        {
            int end = open;
            while (end > 0 && text[end - 1] is ' ' or '\t') end--;
            if (end < 2 || text[end - 1] != 'n' || text[end - 2] != 'f') return null;
            char before = Peek(text, end - 3);
            if (Lexer.IsIdentChar(before) || before is '$' or '@' or '.' or '-' or '>') return null;
            return end;
        }

        /// <summary>The <c>]</c> at <paramref name="close"/> ends a computed map key: its <c>[</c> starts an entry, after <c>{</c>, <c>,</c> or a new line.</summary>
        private static bool ComputedKeyBefore(string text, int close)
        {
            int depth = 0;
            for (int p = close; p >= 0; p--)
            {
                if (text[p] == ']') depth++;
                else if (text[p] == '[' && --depth == 0)
                {
                    int q = p - 1;
                    while (q >= 0 && text[q] is ' ' or '\t') q--;
                    return q >= 0 && text[q] is '{' or ',' or '\n';
                }
                else if (text[p] == '\n' && depth == 0) return false;
            }
            return false;
        }

        /// <summary>The character follows a name that follows '(', ',' or '{': an attribute, named argument, map key or field name.</summary>
        private static bool AfterKey(Scan s, int at)
        {
            string text = s.Text;
            int p = at - 1;
            while (p >= 0 && (text[p] == ' ' || text[p] == '\t')) p--;
            if (s.InExpression[at] && text[at] == ':' && p >= 0 && text[p] is '\'' or '"' && ClosesString(s, p)) return true;
            if (s.InExpression[at] && text[at] == ':' && p >= 0 && text[p] == ']' && ComputedKeyBefore(text, p)) return true;
            return AfterIdentifierKey(at, s, text, p);
        }

        private static bool FollowsMapDelimiter(int at, Scan s, string text, int p)
        {
            while (p >= 0 && text[p] is ' ' or '\t') p--;
            // A new line separates braced map entries, so there needn't be a comma before this key.
            if (s.InExpression[at] && text[at] == ':' && p >= 0 && text[p] == '\n') return true;
            while (p >= 0 && char.IsWhiteSpace(text[p])) p--;
            if (p < 0) return false;
            char c = text[p];
            if (!s.IsCode(p)) return false;
            if (c == '(' || c == ',') return s.InExpression[at];
            if (c == '{') return true;
            return false;
        }

        private static bool AfterIdentifierKey(int at, Scan s, string text, int p)
        {
            if (p < 0 || !(Lexer.IsIdentChar(text[p]) || text[p] == '?')) return false;
            if (text[p] == '?') p--;
            int end = p;
            while (p >= 0 && (Lexer.IsIdentChar(text[p]) || text[p] == '-')) p--;
            if (p == end) return false;
            if (p >= 0 && (text[p] == '$' || text[p] == '@' || text[p] == '.')) return false;
            return FollowsMapDelimiter(at, s, text, p);
        }

        #endregion
    }
}
