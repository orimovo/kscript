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
        #region Layout

        /// <summary>What laying out a file carries from one line to the next.</summary>
        private sealed class LayoutState
        {
            public LayoutState(string text, FormatOptions options)
            {
                Text = text;
                Options = options;
                S = Read(text);
                LineColumns = new int[S.LineStarts.Count];
                ChainBases = new int[S.LineStarts.Count];
                StatementLines = new int[S.LineStarts.Count];
                CarriedInBrackets = new bool[S.LineStarts.Count];
            }

            public string Text;
            public FormatOptions Options;
            public Scan S;
            public StringBuilder Sb = new StringBuilder();
            public List<(int Opener, int Line)> Stack = new List<(int, int)>();
            public int FindOpener(int opener)
            {
                for (int i = Stack.Count - 1; i >= 0; i--)
                    if (Stack[i].Opener == opener) return i;
                return -1;
            }

            public int BlankRun;
            public bool WroteLine;
            public bool PreviousOpened;
            public int CommentDelta;
            public int LastCodeLine = -1;
            public int LastColumns;
            /// <summary>The ``` block whose lines are being copied, moved by <see cref="BlockDelta"/> columns.</summary>
            public StringBlock Block;
            public int BlockColumns;
            // The columns each line was written at, and the receiver indent a chain line (->, |>) on it or after it
            // steps in from: a line's own indent, or for a chain line, the indent of the line its chain started on.
            public int[] LineColumns;
            public int[] ChainBases;
            public int ChainBase;
            // The line each code line's statement started on: a line carried on from the one before (after =>, an
            // operator or a chain) belongs to the same statement as it.
            public int[] StatementLines;
            // Lines inside brackets that carry on the line before (key: cond\n  ? one\n  : other).
            public bool[] CarriedInBrackets;
            // The last line inside each bracket that carried on with an operator, by the bracket's opener.
            public Dictionary<int, int> CarriedIn = new Dictionary<int, int>();
            // The columns of the ? lines of the conditionals the statement has open, innermost last: a ? line right
            // after another ? or : line starts a conditional inside it, one level in, and a : line lines up with its ?.
            public List<int> QuestionColumns = new List<int>();
        }

        /// <summary>How one code line sits among the brackets open at its start.</summary>
        private struct LineIndent
        {
            /// <summary>The innermost bracket still open after the leading closers, or (-1, -1) at top level.</summary>
            public (int Opener, int Line) Parent;
            public bool InBlock;
            public bool Closes;
            public int OpenerLine;
            public readonly bool ClosesKnown => OpenerLine >= 0;
            public int Indent;
            public bool Chain;
        }

        /// <summary>
        /// Re-indents every line by nesting, trims trailing spaces, collapses blank lines and ends the file with one
        /// new line. Lines inside strings and ignored regions are copied; a /* */ comment's lines move with its first.
        /// </summary>
        private static string Layout(string text, FormatOptions options)
        {
            LayoutState st = new LayoutState(text, options);
            for (int line = 0; line < st.S.LineStarts.Count; line++)
            {
                int start = st.S.LineStarts[line];
                int end = st.S.LineEnd(line);
                LayoutLine(st, line, start, end);
                TrackBrackets(st, line, start, end);
            }
            return EndLayout(st);
        }

        private static void LayoutLine(LayoutState st, int line, int start, int end)
        {
            Scan s = st.S;
            string text = st.Text;
            FormatOptions options = st.Options;
            string raw = text.Substring(start, end - start);
            bool startsInString = StartsInsideString(start, s, text);
            bool startsInComment = start > 0 && start < text.Length && s.States[start - 1] == State.BlockComment && s.States[start] == State.BlockComment && !IsCommentOpen(s, start);
            bool verbatim = start < text.Length && s.Verbatim[start];
            // After a \ that joins two lines of a string, the next line's indentation isn't part of the string.
            bool joined = startsInString && !verbatim && s.Joined[start - 1] && options.Indent;
            if (st.Block != null && start >= st.Block.End) st.Block = null;

            // Closers at the start of the line.
            int first = start;
            while (first < end && (text[first] == ' ' || text[first] == '\t')) first++;
            bool blank = first >= end;

            if (joined) WriteJoinedLine(st, line, start, end, raw);
            else if (verbatim || startsInString) WriteCopiedLine(st, line, start, raw, verbatim);
            else if (blank && !startsInComment)
            {
                if (st.WroteLine) st.BlankRun++;
            }
            else WriteCodeLine(st, line, start, end, raw, first, startsInComment);
        }

        private static bool StartsInsideString(int start, Scan s, string text)
        {
            return start < text.Length && start > 0 && (s.States[start - 1] == State.Single || s.States[start - 1] == State.Double) && (s.States[start] == State.Single || s.States[start] == State.Double);
        }

        /// <summary>A line that carries on a string after a \: one level in from the line before.</summary>
        private static void WriteJoinedLine(LayoutState st, int line, int start, int end, string raw)
        {
            Scan s = st.S;
            FlushBlanks(st.Sb, ref st.BlankRun, st.Options);
            string content = raw.TrimStart(' ', '\t');
            bool endsInString = end > start && (s.States[end - 1] == State.Single || s.States[end - 1] == State.Double) && !ClosesString(s, end - 1);
            if (st.Options.TrimTrailingWhitespace && !endsInString) content = content.TrimEnd();
            st.Sb.Append(Indent(st.LastColumns + st.Options.IndentSize, st.Options)).Append(content).Append('\n');
            st.LineColumns[line] = st.LastColumns + st.Options.IndentSize;
            st.ChainBases[line] = st.ChainBase;
            st.WroteLine = true;
            st.PreviousOpened = false;
        }

        /// <summary>A line inside a string or a verbatim region: copied, moved with its ``` block if it is in one.</summary>
        private static void WriteCopiedLine(LayoutState st, int line, int start, string raw, bool verbatim)
        {
            FlushBlanks(st.Sb, ref st.BlankRun, st.Options);
            string copied = st.Block != null && !verbatim && start > st.Block.Start ? Shift(raw, st.BlockColumns, st.Options) : raw;
            st.Sb.Append(copied).Append('\n');
            st.LineColumns[line] = Columns(copied, st.Options);
            st.ChainBases[line] = st.ChainBase;
            st.WroteLine = true;
            st.PreviousOpened = false;
        }

        private static void WriteCodeLine(LayoutState st, int line, int start, int end, string raw, int first, bool startsInComment)
        {
            Scan s = st.S;
            string text = st.Text;
            FormatOptions options = st.Options;
            int columns = startsInComment
                ? Math.Max(0, Columns(raw, options) + st.CommentDelta)
                : IndentCodeLine(st, line, start, end, raw, first);

            if (st.PreviousOpened && options.CollapseBlankLines) st.BlankRun = 0;
            if (options.CollapseBlankLines && !startsInComment && first < end && s.States[first] == State.Code && (text[first] == '}' || text[first] == ')' || text[first] == ']')) st.BlankRun = 0;
            FlushBlanks(st.Sb, ref st.BlankRun, options);

            AppendCodeLine(st, start, end, raw, first, s, options, columns);
            st.LineColumns[line] = columns;
            st.ChainBases[line] = st.ChainBase;
            st.WroteLine = true;
            if (!startsInComment) st.LastColumns = columns;
            // A ``` block opened on this line moves with it: the closing fence sets the block's indentation.
            st.Block = OpeningBlock(s, start, end);
            st.BlockColumns = st.Block != null ? BlockDelta(text, st.Block, columns - Columns(raw, options)) : 0;

            if (HasCode(s, start, end)) st.LastCodeLine = line;
            st.PreviousOpened = LastCodeChar(s, start, end) is int last && (text[last] == '{' || text[last] == '(' || text[last] == '[');
        }

        private static void AppendCodeLine(LayoutState st, int start, int end, string raw, int first, Scan s, FormatOptions options, int columns)
        {
            string content = raw.Substring(first - start);
            bool endsInString = end > start && (s.States[end - 1] == State.Single || s.States[end - 1] == State.Double) && !(end - 1 >= 0 && ClosesString(s, end - 1));
            if (options.TrimTrailingWhitespace && !endsInString) content = content.TrimEnd();
            st.Sb.Append(Indent(columns, options)).Append(content).Append('\n');
        }

        private static StringBlock OpeningBlock(Scan s, int start, int end)
        {
            foreach (var block in s.Blocks)
            {
                if (block.Start >= end) break;
                if (block.Start >= start && block.End > end) return block;
            }
            return null;
        }

        /// <summary>The column a code line (not in a comment) is written at, and what the lines after it need to know about it.</summary>
        private static int IndentCodeLine(LayoutState st, int line, int start, int end, string raw, int first)
        {
            Scan s = st.S;
            FormatOptions options = st.Options;
            LineIndent li = MeasureIndent(st, first, end);
            ApplyCarriedIndent(st, ref li, line, first);
            ApplyTernaryIndent(st, ref li, first, end);
            int columns = options.Indent ? li.Indent : Columns(raw, options);
            st.StatementLines[line] = li.ClosesKnown ? st.StatementLines[li.OpenerLine]
                : st.LastCodeLine >= 0 && li.Indent > (li.Parent.Line < 0 ? 0 : st.LineColumns[li.Parent.Line] + (li.InBlock ? options.IndentSize : 0))
                    ? st.StatementLines[st.LastCodeLine] : line;
            if (HasCode(s, start, end))
            {
                st.ChainBase = li.Chain ? st.ChainBase : li.ClosesKnown ? st.ChainBases[li.OpenerLine] : columns;
            }
            if (IsCommentOpenLine(s, first, end))
            {
                st.CommentDelta = columns - Columns(raw, options);
            }
            return columns;
        }

        /// <summary>The brackets open at the start of the line, and its indent from them before any carrying on.</summary>
        private static LineIndent MeasureIndent(LayoutState st, int first, int end)
        {
            Scan s = st.S;
            string text = st.Text;
            // Walk back over the leading closers without changing the stack that TrackBrackets will use.
            int depth = st.Stack.Count;
            int p = first;
            while (p < end && s.States[p] == State.Code && (text[p] == '}' || text[p] == ')' || text[p] == ']'))
            {
                if (s.Match[p] >= 0 && depth > 0 && st.Stack[depth - 1].Opener == s.Match[p]) depth--;
                p++;
                while (p < end && (text[p] == ' ' || text[p] == '\t')) p++;
            }
            (int Opener, int Line) parent = depth == 0 ? (-1, -1) : st.Stack[depth - 1];
            bool inBlock = depth == 0 || s.IsBlock[parent.Opener];
            bool closes = p > first;
            // Inside brackets, one level past the line the innermost bracket was opened on; a line that
            // starts by closing brackets lines up with the line that opened the first of them.
            int at = closes && s.Match[first] >= 0 ? st.FindOpener(s.Match[first]) : -1;
            int openerLine = at >= 0 ? st.Stack[at].Line : -1;
            int indent = openerLine >= 0 ? st.LineColumns[openerLine]
                : depth == 0 ? 0
                : st.LineColumns[parent.Line] + st.Options.IndentSize;
            bool chain = !closes && st.LastCodeLine >= 0 && s.States[first] == State.Code && StartsWithChain(text, first);
            return new LineIndent
            {
                Parent = parent, InBlock = inBlock, Closes = closes, OpenerLine = openerLine,
                Indent = indent, Chain = chain,
            };
        }

        /// <summary>A line that carries on the one before (a chain, a continuation, a body after =>, an operator) goes one level in.</summary>
        private static void ApplyCarriedIndent(LayoutState st, ref LineIndent li, int line, int first)
        {
            Scan s = st.S;
            string text = st.Text;
            int lastCodeLine = st.LastCodeLine;
            if (li.Chain)
            {
                // A chained call goes one level past the line its receiver started on.
                li.Indent = st.ChainBase + st.Options.IndentSize;
            }
            else if (li.InBlock && !li.Closes && lastCodeLine >= 0 && IsContinuation(s, lastCodeLine, first))
            {
                li.Indent += st.Options.IndentSize;
            }
            else if (!li.InBlock && !li.Closes && lastCodeLine > li.Parent.Line && EndsWithArrow(s, lastCodeLine))
            {
                // Inside brackets, a callback's body broken after its => goes one level past the fn line:
                // ->filter(\n  fn(item) =>\n    body\n).
                li.Indent = st.LineColumns[lastCodeLine] + st.Options.IndentSize;
            }
            else if (!li.InBlock && !li.Closes && lastCodeLine > li.Parent.Line
                && s.States[first] == State.Code && StartsWithContinuation(text, first) && !EndsWithComma(s, lastCodeLine))
            {
                // Inside brackets, a line starting with an operator (a ternary's ? and : lines) goes one
                // level past the line it carries on, and the lines after it stay there.
                // A line carried on after a chain that hangs off an earlier carried line lines up with
                // that line, not one level past the chain: `and (0..9)\n  ->count() == 9\nand ...`.
                int opener = li.Parent.Opener;
                li.Indent = st.CarriedInBrackets[lastCodeLine] ? st.LineColumns[lastCodeLine]
                    : st.CarriedIn.TryGetValue(opener, out int carried) && carried > li.Parent.Line
                        && StartsWithChain(text, FirstCode(s, lastCodeLine)) ? st.LineColumns[carried]
                    : st.LineColumns[lastCodeLine] + st.Options.IndentSize;
                st.CarriedInBrackets[line] = true;
                st.CarriedIn[opener] = line;
            }
        }

        /// <summary>A ? line lines up one level in from a ? or : line before it; a : line lines up with its ?.</summary>
        private static void ApplyTernaryIndent(LayoutState st, ref LineIndent li, int first, int end)
        {
            Scan s = st.S;
            if (li.Closes || st.LastCodeLine < 0 || TernaryLine(s, first, end) is not char branch) return;
            if (branch == '?')
            {
                if (TernaryLine(s, FirstCode(s, st.LastCodeLine), s.LineEnd(st.LastCodeLine)) != null) li.Indent = st.LineColumns[st.LastCodeLine] + st.Options.IndentSize;
                else st.QuestionColumns.Clear();
                st.QuestionColumns.Add(li.Indent);
            }
            else if (st.QuestionColumns.Count > 0)
            {
                li.Indent = st.QuestionColumns[st.QuestionColumns.Count - 1];
                st.QuestionColumns.RemoveAt(st.QuestionColumns.Count - 1);
            }
        }

        /// <summary>Brackets opened and closed on this line, for the lines after it.</summary>
        private static void TrackBrackets(LayoutState st, int line, int start, int end)
        {
            Scan s = st.S;
            string text = st.Text;
            for (int i = start; i < end; i++)
            {
                if (s.States[i] != State.Code) continue;
                char c = text[i];
                if (c == '(' || c == '[' || c == '{')
                {
                    // for x in $list->sort(by: fn(a) =>\n  body) {: the loop's block lines up with the for, not with
                    // the line its { ended up on.
                    st.Stack.Add((i, c == '{' && s.IsBlock[i] && OpensHeaderBlock(s, st.StatementLines[line], i) ? st.StatementLines[line] : line));
                }
                else if ((c == ')' || c == ']' || c == '}') && s.Match[i] >= 0)
                {
                    int at = st.FindOpener(s.Match[i]);
                    if (at >= 0) st.Stack.RemoveRange(at, st.Stack.Count - at);
                }
            }
        }

        /// <summary>The laid-out text, ended the way the options say.</summary>
        private static string EndLayout(LayoutState st)
        {
            string text = st.Text;
            FormatOptions options = st.Options;
            string result = st.Sb.ToString();
            // The scan treats the text after the last '\n' as a line, so every line got a '\n': trim the end.
            int trimmed = result.Length;
            while (trimmed > 0 && (result[trimmed - 1] == '\n' || (options.TrimTrailingWhitespace && (result[trimmed - 1] == ' ' || result[trimmed - 1] == '\t')))) trimmed--;
            result = result.Substring(0, trimmed);
            if (result.Length == 0) return string.Empty;
            if (options.FinalNewline)
            {
                return result + "\n";
            }
            // Keep the file's own ending.
            int newlines = 0;
            for (int i = text.Length - 1; i >= 0 && char.IsWhiteSpace(text[i]); i--)
            {
                if (text[i] == '\n') newlines++;
            }
            return result + new string('\n', Math.Min(newlines, options.CollapseBlankLines ? options.MaxBlankLines + 1 : newlines));
        }

        /// <summary>
        /// How far a ``` block's lines can move with its first line: by <paramref name="delta"/> columns when its
        /// lines are indented with spaces deeply enough, else not at all.
        /// </summary>
        private static int BlockDelta(string text, StringBlock block, int delta)
        {
            if (delta == 0 || block.Error != null || block.ContentEnd >= text.Length) return 0;
            int fence = block.ContentEnd;
            while (fence < text.Length && text[fence] == ' ') fence++;
            if (text[fence] != '`' || (delta < 0 && fence - block.ContentEnd < -delta)) return 0;
            for (int i = block.ContentStart; i < block.ContentEnd;)
            {
                int lineEnd = text.IndexOf('\n', i);
                if (lineEnd < 0 || lineEnd > block.ContentEnd) lineEnd = block.ContentEnd;
                int spaces = 0;
                while (i + spaces < lineEnd && text[i + spaces] == ' ') spaces++;
                bool blank = string.IsNullOrWhiteSpace(text.Substring(i, lineEnd - i));
                if (!blank && (text[i + spaces] == '\t' || (delta < 0 && spaces < -delta))) return 0;
                i = lineEnd + 1;
            }
            return delta;
        }

        private static string Shift(string line, int delta, FormatOptions options)
        {
            if (delta == 0 || string.IsNullOrWhiteSpace(line)) return delta == 0 ? line : string.Empty;
            return delta > 0 ? new string(' ', delta) + line : line.Substring(-delta);
        }

        private static bool ClosesString(Scan s, int i) => i + 1 >= s.Text.Length || s.States[i + 1] == State.Code || s.States[i + 1] == State.LineComment || s.States[i + 1] == State.BlockComment;

        /// <summary>True when a value can start at the / at <paramref name="i"/>: after (, [, {, a comma, : or =, or at the start of a line.</summary>
        private static bool PathCanStart(string text, int i)
        {
            int p = i - 1;
            while (p >= 0 && text[p] is ' ' or '\t') p--;
            return p < 0 || text[p] is '(' or '[' or '{' or ',' or ':' or '=' or '\n';
        }

        private static bool IsCommentOpen(Scan s, int i) => s.Text[i] == '/' && Peek(s.Text, i + 1) == '*' && (i == 0 || s.States[i - 1] != State.BlockComment || (i >= 2 && s.Text[i - 2] == '*' && s.Text[i - 1] == '/'));

        /// <summary>True when a /* comment that runs onto later lines starts on this line.</summary>
        private static bool IsCommentOpenLine(Scan s, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (s.States[i] == State.BlockComment && s.Text[i] == '/' && Peek(s.Text, i + 1) == '*' && (i == 0 || s.States[i - 1] != State.BlockComment))
                {
                    int close = s.Text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (close < 0 || close > end) return true;
                }
            }
            return false;
        }

        private static bool HasCode(Scan s, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (!char.IsWhiteSpace(s.Text[i]) && s.States[i] != State.LineComment && s.States[i] != State.BlockComment) return true;
            }
            return false;
        }

        private static int? LastCodeChar(Scan s, int start, int end)
        {
            for (int i = end - 1; i >= start; i--)
            {
                if (char.IsWhiteSpace(s.Text[i]) || s.States[i] == State.LineComment || s.States[i] == State.BlockComment) continue;
                return s.States[i] == State.Code ? i : null;
            }
            return null;
        }

        /// <summary>The line continues the statement on <paramref name="previousLine"/>: that line ends with an operator, or this one starts with one.</summary>
        /// <summary>Where a line's first code is, or the line's end when it has none.</summary>
        private static int FirstCode(Scan s, int line)
        {
            int start = s.LineStarts[line], end = s.LineEnd(line);
            while (start < end && s.Text[start] is ' ' or '\t') start++;
            return start;
        }

        /// <summary>'?' or ':' when the line from <paramref name="first"/> starts with a conditional's ? or : (followed by a space), else null.</summary>
        private static char? TernaryLine(Scan s, int first, int end) =>
            first + 1 < end && s.States[first] == State.Code && s.Text[first] is '?' or ':' && s.Text[first + 1] == ' ' ? s.Text[first] : null;

        private static bool IsContinuation(Scan s, int previousLine, int first)
        {
            int? last = LastCodeChar(s, s.LineStarts[previousLine], s.LineEnd(previousLine));
            if (last is int l && EndsWithContinuation(s, l + 1)) return true;
            return s.States[first] == State.Code && StartsWithContinuation(s.Text, first);
        }

        private static readonly string[] HeaderWords = { "for", "if", "elif", "while", "match" };

        /// <summary>
        /// The <c>{</c> at <paramref name="brace"/> is the block of a <c>for</c>, <c>if</c>, <c>elif</c>, <c>while</c> or
        /// <c>match</c> whose header starts on <paramref name="statementLine"/>, and is the last code on its line.
        /// </summary>
        private static bool OpensHeaderBlock(Scan s, int statementLine, int brace)
        {
            int lineEnd = s.Text.IndexOf('\n', brace);
            if (LastCodeChar(s, brace, lineEnd < 0 ? s.Text.Length : lineEnd) != brace) return false;
            int p = s.LineStarts[statementLine];
            while (p < s.Text.Length && s.Text[p] is ' ' or '\t') p++;
            return HeaderWords.Any(w => string.CompareOrdinal(s.Text, p, w, 0, w.Length) == 0
                && p + w.Length < s.Text.Length && s.Text[p + w.Length] is ' ' or '\t' or '(');
        }

        /// <summary>The code on <paramref name="line"/> ends with a comma, so the next line starts a new item (not flag).</summary>
        private static bool EndsWithComma(Scan s, int line) =>
            LastCodeChar(s, s.LineStarts[line], s.LineEnd(line)) is int l && s.Text[l] == ',';

        /// <summary>The code on <paramref name="line"/> ends with a function's <c>=&gt;</c>, its body on the next line.</summary>
        private static bool EndsWithArrow(Scan s, int line)
        {
            int? last = LastCodeChar(s, s.LineStarts[line], s.LineEnd(line));
            return last is int l && l > 0 && s.Text[l] == '>' && s.Text[l - 1] == '=' && s.States[l - 1] == State.Code;
        }

        /// <summary>The code before <paramref name="end"/> (a line's end) finishes with an operator that carries the statement on.</summary>
        private static bool EndsWithContinuation(Scan s, int end)
        {
            int p = end - 1;
            while (p >= 0 && (char.IsWhiteSpace(s.Text[p]) && s.Text[p] != '\n' || s.States[p] == State.LineComment || s.States[p] == State.BlockComment)) p--;
            if (p < 0 || s.Text[p] == '\n' || s.States[p] != State.Code) return false;
            int lineStart = s.Text.LastIndexOf('\n', p) + 1;
            return StatementLines.EndsWithContinuation(s.Text.Substring(lineStart, p + 1 - lineStart));
        }

        private static readonly string[] ChainOperators = { "->", "?->", "|>", "?.", "." };

        /// <summary>
        /// The line starts with a chained call or pipe: <c>->name()</c>, <c>|> step()</c> or <c>?.field</c> (not <c>..</c>).
        /// <c>.items = []</c> and <c>.save()</c> start statements of their own, as the parser reads them: the record's member.
        /// </summary>
        private static bool StartsWithChain(string text, int p)
        {
            while (p < text.Length && (text[p] == ' ' || text[p] == '\t')) p++;
            if (string.CompareOrdinal(text, p, "..", 0, 2) == 0) return false;
            if (p + 1 < text.Length && text[p] == '.' && KScript.Syntax.Lexer.IsIdentStart(text[p + 1])) return false;
            return ChainOperators.Any(op => string.CompareOrdinal(text, p, op, 0, op.Length) == 0);
        }

        private static bool StartsWithContinuation(string text, int p) => StatementLines.StartsWithContinuation(text, p);

        private static void FlushBlanks(StringBuilder sb, ref int blankRun, FormatOptions options)
        {
            int n = options.CollapseBlankLines ? Math.Min(blankRun, options.MaxBlankLines) : blankRun;
            for (int i = 0; i < n; i++) sb.Append('\n');
            blankRun = 0;
        }

        private static int Columns(string line, FormatOptions options)
        {
            int columns = 0;
            foreach (char c in line)
            {
                if (c == ' ') columns++;
                else if (c == '\t') columns += options.IndentSize - (columns % options.IndentSize);
                else break;
            }
            return columns;
        }

        private static string Indent(int columns, FormatOptions options)
        {
            if (columns <= 0) return string.Empty;
            if (!options.UseTabs) return new string(' ', columns);
            return new string('\t', columns / options.IndentSize) + new string(' ', columns % options.IndentSize);
        }

        #endregion
    }
}
