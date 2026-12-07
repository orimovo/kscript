using KScript.Syntax;

namespace KScript.Syntax.Text
{
    /// <summary>
    /// The one reader of a <c>```graph</c> block, for the run and the editor alike. Each line is an edge,
    /// <c>London -- Oxford (distance: 57, lit)</c>, or a node on its own, <c>Bath</c>. <c>--</c> joins two nodes both
    /// ways and <c>-&gt;</c> one way; a block uses one or the other, which makes the graph two-way or one-way. The
    /// brackets hold what the edge carries, written as a call's arguments: a plain value (<c>(57)</c>), or named
    /// values and bare flags (<c>(distance: 57, lit)</c>). A node is a word, a number or quoted text, and <c>//</c>
    /// starts a comment.
    /// </summary>
    public static class GraphText
    {
        public const string TwoWay = "--";

        public const string OneWay = "->";

        /// <summary>One line of a block: an edge from <see cref="From"/> to <see cref="To"/>, or <see cref="From"/> alone.</summary>
        public sealed class Line
        {
            /// <summary>The line's number in the block, from 0.</summary>
            public int Number { get; init; }

            public Node From { get; init; }

            /// <summary>The node at the far end, or null for a node on its own.</summary>
            public Node To { get; init; }

            /// <summary><see cref="TwoWay"/> or <see cref="OneWay"/>, or null for a node on its own.</summary>
            public string Operator { get; init; }

            /// <summary>Where the operator is, from the start of the block.</summary>
            public int OperatorStart { get; init; }

            /// <summary>What is between the brackets, or null when there are none.</summary>
            public string Arguments { get; init; }

            /// <summary>Where the text between the brackets starts, from the start of the block.</summary>
            public int ArgumentsStart { get; init; }

            /// <summary>The brackets' contents read as a call's arguments, or null when there are none.</summary>
            public IReadOnlyList<ArgumentNode> Parsed { get; init; }
        }

        /// <summary>A node as written: its text, whether it was quoted, and where it is from the start of the block.</summary>
        public sealed record Node(string Text, bool Quoted, int Start, int Length)
        {
            /// <summary>True for an unquoted number, which a graph keeps as a number: <c>1 -- 2</c>.</summary>
            public bool IsNumber => !Quoted && double.TryParse(Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
        }

        /// <summary>A block read: its lines, whether it is one-way, and the first problem, if any, with where it is.</summary>
        public sealed class Sheet
        {
            public List<Line> Lines { get; } = new List<Line>();

            /// <summary>True when the edges use <c>-&gt;</c>.</summary>
            public bool Directed { get; internal set; }

            /// <summary>Why the block isn't a graph, in words that follow "This ```graph block isn't a graph: ", or null.</summary>
            public string Problem { get; internal set; }

            /// <summary>The line the problem is on, from 0.</summary>
            public int ProblemLine { get; internal set; }

            /// <summary>Where the problem is, from the start of the block, and how long it is.</summary>
            public int ProblemStart { get; internal set; }

            public int ProblemLength { get; internal set; }
        }

        /// <summary>Reads a block. A problem stops it at the first line that doesn't read.</summary>
        public static Sheet Read(string text)
        {
            var sheet = new Sheet();
            text ??= string.Empty;
            string firstOperator = null;
            int firstOperatorLine = 0;
            int lineStart = 0;
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int number = 0; number < lines.Length; number++)
            {
                string raw = lines[number];
                int at = lineStart;
                lineStart += raw.Length + 1;
                int comment = CommentStart(raw);
                string written = comment >= 0 ? raw.Substring(0, comment) : raw;
                if (written.Trim().Length == 0) continue;

                bool Fail(string why, int start, int length)
                {
                    sheet.Problem = $"line {number + 1} {why.TrimEnd('.')}";
                    sheet.ProblemLine = number;
                    sheet.ProblemStart = at + start;
                    sheet.ProblemLength = Math.Max(1, length);
                    return false;
                }

                int i = 0;
                Skip(written, ref i);
                if (!ReadNode(written, ref i, at, out Node from, out string nodeProblem)) { Fail(nodeProblem, i, written.Length - i); return sheet; }
                Skip(written, ref i);
                if (i >= written.Length)
                {
                    sheet.Lines.Add(new Line { Number = number, From = from });
                    continue;
                }
                string op = Starts(written, i, TwoWay) ? TwoWay : Starts(written, i, OneWay) ? OneWay : null;
                if (op == null)
                {
                    Fail($"needs {TwoWay} (both ways) or {OneWay} (one way) after {from.Text}, such as {from.Text} -- {Example(from.Text)}", i, written.Length - i);
                    return sheet;
                }
                int opAt = i;
                if (firstOperator == null)
                {
                    firstOperator = op;
                    firstOperatorLine = number;
                }
                else if (op != firstOperator)
                {
                    Fail($"uses {op}, but line {firstOperatorLine + 1} uses {firstOperator}. A block's edges all go both ways (--) or all one way (->): make it one-way with ->, and write both edges where a road goes both ways", opAt, op.Length);
                    return sheet;
                }
                i += op.Length;
                Skip(written, ref i);
                if (i >= written.Length) { Fail($"needs a node after {op}, such as {from.Text} {op} {Example(from.Text)}", opAt, op.Length); return sheet; }
                if (!ReadNode(written, ref i, at, out Node to, out nodeProblem)) { Fail(nodeProblem, i, written.Length - i); return sheet; }
                Skip(written, ref i);
                string arguments = null;
                int argumentsAt = 0;
                IReadOnlyList<ArgumentNode> parsed = null;
                if (i < written.Length)
                {
                    if (written[i] != '(')
                    {
                        Fail($"has {written.Substring(i).Trim()} after {to.Text}. What an edge carries goes in brackets: {from.Text} {op} {to.Text} (57)", i, written.TrimEnd().Length - i);
                        return sheet;
                    }
                    int close = written.TrimEnd().Length - 1;
                    if (close <= i || written[close] != ')')
                    {
                        Fail("opens a bracket and doesn't close it at the end of the line", i, written.TrimEnd().Length - i);
                        return sheet;
                    }
                    arguments = written.Substring(i + 1, close - i - 1);
                    argumentsAt = at + i + 1;
                    if (arguments.Trim().Length == 0)
                    {
                        Fail("has empty brackets. Leave them out for an edge that carries nothing", i, close - i + 1);
                        return sheet;
                    }
                    parsed = ParseArguments(arguments, out string argumentProblem);
                    if (parsed == null)
                    {
                        Fail(argumentProblem, i + 1, arguments.Length);
                        return sheet;
                    }
                }
                sheet.Lines.Add(new Line
                {
                    Number = number, From = from, To = to, Operator = op, OperatorStart = at + opAt,
                    Arguments = arguments, ArgumentsStart = argumentsAt, Parsed = parsed,
                });
            }
            sheet.Directed = firstOperator == OneWay;
            return sheet;
        }

        /// <summary>The first line's problem, as the run reports it: <c>This ```graph block isn't a graph: line 2 ...</c>.</summary>
        public static string Problem(string text, out int line)
        {
            Sheet sheet = Read(text);
            line = sheet.ProblemLine;
            return sheet.Problem;
        }

        /// <summary>
        /// The text between an edge's brackets as a call's arguments: one plain value, or named values and bare flags.
        /// Null, with why, when they don't read so.
        /// </summary>
        public static IReadOnlyList<ArgumentNode> ParseArguments(string text, out string problem)
        {
            problem = null;
            ParseResult parsed = ExpressionParser.ParseExpression("edge(" + text + ")");
            if (!parsed.Success || parsed.Root is not CallNode call)
            {
                problem = $"has ({text.Trim()}), which doesn't read as what an edge carries. Write a value, (57), or named values and flags, (distance: 57, lit).";
                return null;
            }
            IReadOnlyList<ArgumentNode> args = call.Arguments;
            int plain = args.Count(a => a.Name == null && !IsFlag(a.Value));
            if (plain > 1 || (plain == 1 && args.Count > 1))
            {
                problem = $"has ({text.Trim()}): an edge carries one value, (57), or named values and flags, (distance: 57, lit), not several values without names.";
                return null;
            }
            return args;
        }

        /// <summary>A bare word (<c>lit</c>) or <c>not lit</c> among an edge's values: a flag, true or false.</summary>
        public static bool IsFlag(ExprNode value) => value is IdentifierNode || value is UnaryNode { Operator: "not", Operand: IdentifierNode };

        /// <summary>A node's text written so a block reads it back: bare when it can be, quoted otherwise.</summary>
        public static string Write(string node)
        {
            if (node.Length > 0 && node.All(c => !char.IsWhiteSpace(c) && c != '(' && c != ')' && c != '\'' && c != '"' && c != '/')
                && !node.Contains(TwoWay, StringComparison.Ordinal) && !node.Contains(OneWay, StringComparison.Ordinal))
                return node;
            return "'" + node.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
        }

        private static string Example(string from) => from == "Oxford" ? "London" : "Oxford";

        private static bool Starts(string text, int at, string word) => string.CompareOrdinal(text, at, word, 0, word.Length) == 0;

        private static void Skip(string text, ref int i)
        {
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t')) i++;
        }

        /// <summary>Where a <c>//</c> comment starts on a line, outside quotes, or -1.</summary>
        private static int CommentStart(string line)
        {
            char quote = '\0';
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quote != '\0')
                {
                    if (c == '\\') i++;
                    else if (c == quote) quote = '\0';
                    continue;
                }
                if (c == '\'' || c == '"') quote = c;
                else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') return i;
            }
            return -1;
        }

        private static bool ReadNode(string line, ref int i, int lineAt, out Node node, out string problem)
        {
            node = null;
            problem = null;
            int start = i;
            if (line[i] == '\'' || line[i] == '"')
            {
                char quote = line[i++];
                var text = new System.Text.StringBuilder();
                while (i < line.Length && line[i] != quote)
                {
                    if (line[i] == '\\' && i + 1 < line.Length) i++;
                    text.Append(line[i++]);
                }
                if (i >= line.Length)
                {
                    problem = "opens a quote and doesn't close it.";
                    i = start;
                    return false;
                }
                i++;
                node = new Node(text.ToString(), true, lineAt + start, i - start);
                return true;
            }
            while (i < line.Length && line[i] != ' ' && line[i] != '\t' && line[i] != '(' && line[i] != ')'
                && !Starts(line, i, TwoWay) && !Starts(line, i, OneWay))
                i++;
            if (i == start)
            {
                problem = $"needs a node where it has {line.Substring(start).Trim()}. A node is a word, a number or quoted text.";
                return false;
            }
            node = new Node(line.Substring(start, i - start), false, lineAt + start, i - start);
            return true;
        }
    }
}
