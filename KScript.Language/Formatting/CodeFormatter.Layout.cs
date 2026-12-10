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

        /// <summary>
        /// Re-indents every line by nesting, trims trailing spaces, collapses blank lines and ends the file with one
        /// new line. Lines inside strings and ignored regions are copied; a /* */ comment's lines move with its first.
        /// </summary>
        private static string Layout(string text, FormatOptions options)
        {
            Scan s = Read(text);
            StringBuilder sb = new StringBuilder();
            List<(int Opener, int Line)> stack = new List<(int, int)>();
            int blankRun = 0;
            bool wroteLine = false;
            bool previousOpened = false;
            int commentDelta = 0;
            int lastCodeLine = -1;
            int lastColumns = 0;
            StringBlock block = null; // the ``` block whose lines are being copied, moved by blockDelta columns
            int blockDelta = 0;
            // The columns each line was written at, and the receiver indent a chain line (->, |>) on it or after it
            // steps in from: a line's own indent, or for a chain line, the indent of the line its chain started on.
            int[] lineColumns = new int[s.LineStarts.Count];
            int[] chainBases = new int[s.LineStarts.Count];
            int chainBase = 0;
            // The line each code line's statement started on: a line carried on from the one before (after =>, an
            // operator or a chain) belongs to the same statement as it.
            int[] statementLines = new int[s.LineStarts.Count];
            // Lines inside brackets that carry on the line before (key: cond\n  ? one\n  : other).
            bool[] carriedInBrackets = new bool[s.LineStarts.Count];
            // The last line inside each bracket that carried on with an operator, by the bracket's opener.
            var carriedIn = new Dictionary<int, int>();
            // The columns of the ? lines of the conditionals the statement has open, innermost last: a ? line right
            // after another ? or : line starts a conditional inside it, one level in, and a : line lines up with its ?.
            var questionColumns = new List<int>();

            for (int line = 0; line < s.LineStarts.Count; line++)
            {
                int start = s.LineStarts[line];
                int end = s.LineEnd(line);
                string raw = text.Substring(start, end - start);
                bool startsInString = start < text.Length && start > 0 && (s.States[start - 1] == State.Single || s.States[start - 1] == State.Double) && (s.States[start] == State.Single || s.States[start] == State.Double);
                bool startsInComment = start > 0 && start < text.Length && s.States[start - 1] == State.BlockComment && s.States[start] == State.BlockComment && !IsCommentOpen(s, start);
                bool verbatim = start < text.Length && s.Verbatim[start];
                // After a \ that joins two lines of a string, the next line's indentation isn't part of the string.
                bool joined = startsInString && !verbatim && s.Joined[start - 1] && options.Indent;
                if (block != null && start >= block.End) block = null;

                // Closers at the start of the line.
                int first = start;
                while (first < end && (text[first] == ' ' || text[first] == '\t')) first++;
                bool blank = first >= end;

                if (joined)
                {
                    FlushBlanks(sb, ref blankRun, options);
                    string content = raw.TrimStart(' ', '\t');
                    bool endsInString = end > start && (s.States[end - 1] == State.Single || s.States[end - 1] == State.Double) && !ClosesString(s, end - 1);
                    if (options.TrimTrailingWhitespace && !endsInString) content = content.TrimEnd();
                    sb.Append(Indent(lastColumns + options.IndentSize, options)).Append(content).Append('\n');
                    lineColumns[line] = lastColumns + options.IndentSize;
                    chainBases[line] = chainBase;
                    wroteLine = true;
                    previousOpened = false;
                }
                else if (verbatim || startsInString)
                {
                    FlushBlanks(sb, ref blankRun, options);
                    string copied = block != null && !verbatim && start > block.Start ? Shift(raw, blockDelta, options) : raw;
                    sb.Append(copied).Append('\n');
                    lineColumns[line] = Columns(copied, options);
                    chainBases[line] = chainBase;
                    wroteLine = true;
                    previousOpened = false;
                }
                else if (blank && !startsInComment)
                {
                    if (wroteLine) blankRun++;
                }
                else
                {
                    int columns;
                    if (startsInComment)
                    {
                        columns = Math.Max(0, Columns(raw, options) + commentDelta);
                    }
                    else
                    {
                        List<(int Opener, int Line)> effective = new List<(int, int)>(stack);
                        int p = first;
                        while (p < end && s.States[p] == State.Code && (text[p] == '}' || text[p] == ')' || text[p] == ']'))
                        {
                            if (s.Match[p] >= 0 && effective.Count > 0 && effective[effective.Count - 1].Opener == s.Match[p]) effective.RemoveAt(effective.Count - 1);
                            p++;
                            while (p < end && (text[p] == ' ' || text[p] == '\t')) p++;
                        }
                        bool inBlock = effective.Count == 0 || s.IsBlock[effective[effective.Count - 1].Opener];
                        bool closes = p > first;
                        // Inside brackets, one level past the line the innermost bracket was opened on; a line that
                        // starts by closing brackets lines up with the line that opened the first of them.
                        int openerLine = closes && s.Match[first] >= 0 ? stack.FindLast(e => e.Opener == s.Match[first]).Line : -1;
                        bool closesKnown = closes && s.Match[first] >= 0 && stack.Any(e => e.Opener == s.Match[first]);
                        int indent = closesKnown ? lineColumns[openerLine]
                            : effective.Count == 0 ? 0
                            : lineColumns[effective[effective.Count - 1].Line] + options.IndentSize;
                        bool chain = !closes && lastCodeLine >= 0 && s.States[first] == State.Code && StartsWithChain(text, first);
                        if (chain)
                        {
                            // A chained call goes one level past the line its receiver started on.
                            indent = chainBase + options.IndentSize;
                        }
                        else if (inBlock && !closes && lastCodeLine >= 0 && IsContinuation(s, lastCodeLine, first))
                        {
                            indent += options.IndentSize;
                        }
                        else if (!inBlock && !closes && lastCodeLine > effective[effective.Count - 1].Line && EndsWithArrow(s, lastCodeLine))
                        {
                            // Inside brackets, a callback's body broken after its => goes one level past the fn line:
                            // ->filter(\n  fn(item) =>\n    body\n).
                            indent = lineColumns[lastCodeLine] + options.IndentSize;
                        }
                        else if (!inBlock && !closes && lastCodeLine > effective[effective.Count - 1].Line
                            && s.States[first] == State.Code && StartsWithContinuation(text, first) && !EndsWithComma(s, lastCodeLine))
                        {
                            // Inside brackets, a line starting with an operator (a ternary's ? and : lines) goes one
                            // level past the line it carries on, and the lines after it stay there.
                            // A line carried on after a chain that hangs off an earlier carried line lines up with
                            // that line, not one level past the chain: `and (0..9)\n  ->count() == 9\nand ...`.
                            int opener = effective[effective.Count - 1].Opener;
                            indent = carriedInBrackets[lastCodeLine] ? lineColumns[lastCodeLine]
                                : carriedIn.TryGetValue(opener, out int carried) && carried > effective[effective.Count - 1].Line
                                    && StartsWithChain(text, FirstCode(s, lastCodeLine)) ? lineColumns[carried]
                                : lineColumns[lastCodeLine] + options.IndentSize;
                            carriedInBrackets[line] = true;
                            carriedIn[opener] = line;
                        }
                        if (!closes && lastCodeLine >= 0 && TernaryLine(s, first, end) is char branch)
                        {
                            if (branch == '?')
                            {
                                if (TernaryLine(s, FirstCode(s, lastCodeLine), s.LineEnd(lastCodeLine)) != null) indent = lineColumns[lastCodeLine] + options.IndentSize;
                                else questionColumns.Clear();
                                questionColumns.Add(indent);
                            }
                            else if (questionColumns.Count > 0)
                            {
                                indent = questionColumns[questionColumns.Count - 1];
                                questionColumns.RemoveAt(questionColumns.Count - 1);
                            }
                        }
                        columns = options.Indent ? indent : Columns(raw, options);
                        statementLines[line] = closesKnown ? statementLines[openerLine]
                            : lastCodeLine >= 0 && indent > (effective.Count == 0 ? 0 : lineColumns[effective[effective.Count - 1].Line] + (inBlock ? options.IndentSize : 0))
                                ? statementLines[lastCodeLine] : line;
                        if (HasCode(s, start, end))
                        {
                            chainBase = chain ? chainBase : closesKnown ? chainBases[openerLine] : columns;
                        }
                        if (IsCommentOpenLine(s, first, end))
                        {
                            commentDelta = columns - Columns(raw, options);
                        }
                    }

                    if (previousOpened && options.CollapseBlankLines) blankRun = 0;
                    if (options.CollapseBlankLines && !startsInComment && first < end && s.States[first] == State.Code && (text[first] == '}' || text[first] == ')' || text[first] == ']')) blankRun = 0;
                    FlushBlanks(sb, ref blankRun, options);

                    string content = raw.Substring(first - start);
                    bool endsInString = end > start && (s.States[end - 1] == State.Single || s.States[end - 1] == State.Double) && !(end - 1 >= 0 && ClosesString(s, end - 1));
                    if (options.TrimTrailingWhitespace && !endsInString) content = content.TrimEnd();
                    sb.Append(Indent(columns, options)).Append(content).Append('\n');
                    lineColumns[line] = columns;
                    chainBases[line] = chainBase;
                    wroteLine = true;
                    if (!startsInComment) lastColumns = columns;
                    // A ``` block opened on this line moves with it: the closing fence sets the block's indentation.
                    block = s.Blocks.FirstOrDefault(b => b.Start >= start && b.Start < end && b.End > end);
                    blockDelta = block != null ? BlockDelta(text, block, columns - Columns(raw, options)) : 0;

                    if (!startsInComment || HasCode(s, start, end)) lastCodeLine = HasCode(s, start, end) ? line : lastCodeLine;
                    previousOpened = LastCodeChar(s, start, end) is int last && (text[last] == '{' || text[last] == '(' || text[last] == '[');
                }

                // Brackets opened and closed on this line, for the lines after it.
                for (int i = start; i < end; i++)
                {
                    if (s.States[i] != State.Code) continue;
                    char c = text[i];
                    if (c == '(' || c == '[' || c == '{')
                    {
                        // for x in $list->sort(by: fn(a) =>\n  body) {: the loop's block lines up with the for, not with
                        // the line its { ended up on.
                        stack.Add((i, c == '{' && s.IsBlock[i] && OpensHeaderBlock(s, statementLines[line], i) ? statementLines[line] : line));
                    }
                    else if ((c == ')' || c == ']' || c == '}') && s.Match[i] >= 0)
                    {
                        int at = stack.FindLastIndex(e => e.Opener == s.Match[i]);
                        if (at >= 0) stack.RemoveRange(at, stack.Count - at);
                    }
                }
            }

            string result = sb.ToString();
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
