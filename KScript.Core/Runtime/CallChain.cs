using System.Text;
using KScript.Syntax;

namespace KScript.Runtime
{
    /// <summary>
    /// One call an error came up through: the function it left and where that function was called from, such as
    /// <c>in @total(), called at day7.kscript:12:9</c>.
    /// </summary>
    public sealed class CallFrame
    {
        internal CallFrame(string function, string name)
        {
            Function = function;
            Name = name;
        }

        /// <summary>The function's own name (total), to tell a call by name from a built-in calling it back.</summary>
        internal string Name { get; }

        /// <summary>The function the error left, as a script writes it: <c>total()</c>, <c>Order->total()</c> or <c>fn(item)</c>.</summary>
        public string Function { get; }

        /// <summary>The built-in that called the function when it wasn't called by name (<c>->map()</c> for its callback), else null.</summary>
        public string By { get; internal set; }

        /// <summary>The file of the call, or null when the call site isn't known.</summary>
        public string File { get; internal set; }

        /// <summary>The 1-based line and column of the call, or 0.</summary>
        public int Line { get; internal set; }

        public int Column { get; internal set; }

        internal bool HasSite => File != null || Line > 0;

        /// <summary>Where the call was made, as <c>day7.kscript:12:9</c>, or null.</summary>
        public string Location => !HasSite ? null
            : $"{(File != null ? System.IO.Path.GetFileName(File) : "script")}{(Line > 0 ? $":{Line}" : string.Empty)}{(Column > 0 ? $":{Column}" : string.Empty)}";

        public override string ToString()
        {
            string by = By != null ? $" by {By}" : string.Empty;
            return Location != null ? $"in {Function}, called{by} at {Location}" : By != null ? $"in {Function}, called{by}" : $"in {Function}";
        }

        internal bool SameAs(CallFrame other) =>
            other != null && Function == other.Function && By == other.By && File == other.File && Line == other.Line && Column == other.Column;
    }

    /// <summary>
    /// Builds the KScript call chain of an error as it leaves functions, so an error inside a function says which calls
    /// led to it. Both hooks are exception filters that always answer false: they note the call and let the error go
    /// on, and cost nothing while nothing fails.
    /// </summary>
    internal static class CallChain
    {
        /// <summary>The most calls an error lists before it says how many more there were (all of them with --stack-trace).</summary>
        internal const int Shown = 8;

        /// <summary>Notes that the error is leaving <paramref name="function"/>. Always false.</summary>
        internal static bool Leaving(Exception ex, UserFunction function)
        {
            if (ex is KScriptException error) error.AddFrame(new CallFrame(NameOf(function), function.Name));
            return false;
        }

        /// <summary>Notes that the error is leaving a function value (<c>fn(item) =&gt; ...</c>). Always false.</summary>
        internal static bool Leaving(Exception ex, Lambda lambda)
        {
            if (ex is KScriptException error) error.AddFrame(new CallFrame($"fn({string.Join(", ", lambda.Parameters)})", null));
            return false;
        }

        /// <summary>
        /// Notes, when <paramref name="node"/> is a call, that it is where the function the error last left was called
        /// from. Always false. A call passed twice (compiled code and the interpreter both watch it) notes it once.
        /// </summary>
        internal static bool Passing(Exception ex, ExprNode node, EvalContext ctx)
        {
            if (ex is not KScriptException { LastFrame: { HasSite: false } frame }) return false;
            (string called, string by, int at) = node switch
            {
                MethodCallNode method => (method.Name, "->" + method.Name + "()", method.NameSpan.Length > 0 ? method.NameSpan.Start : node.Span.Start),
                CommandCallNode command => (command.Name, "@" + command.Name + "()", node.Span.Start),
                CallNode or PipeNode => (null, null, node.Span.Start),
                _ => (null, null, -1),
            };
            if (at < 0) return false;
            // Called by its name, the function says it all; a built-in that calls a callback (->map() calling
            // fn(item)) is named.
            frame.By = called == null || called == frame.Name ? null : by;
            if (ctx.ToSource(at) is int offset && ctx.Module != null)
            {
                (int line, int column) = ctx.Module.PositionOf(offset);
                frame.Line = line;
                frame.Column = column;
                frame.File = ctx.Module.Path ?? ctx.Module.DisplayName;
            }
            else
            {
                frame.File = ctx.Module?.Path ?? ctx.Module?.DisplayName ?? "script";
            }
            return false;
        }

        private static string NameOf(UserFunction function)
        {
            string type = function.Receiver is IKObject o ? o.TypeName : null;
            return type != null ? $"{type}->{function.Name}()" : "@" + function.Name + "()";
        }

        /// <summary>
        /// The calls as lines under the error, innermost first. The same call repeated (recursion) is one line with how
        /// many times; past <see cref="Shown"/> lines the rest are counted unless <paramref name="all"/>.
        /// </summary>
        internal static IEnumerable<string> Lines(KScriptException error, bool all)
        {
            IReadOnlyList<CallFrame> frames = error.CallChain;
            int written = 0;
            for (int i = 0; i < frames.Count;)
            {
                int repeats = 1;
                while (i + repeats < frames.Count && frames[i + repeats].SameAs(frames[i])) repeats++;
                if (!all && written == Shown)
                {
                    int left = frames.Count - i;
                    yield return $"... and {left} more call{(left == 1 ? string.Empty : "s")} (--stack-trace shows them all)";
                    yield break;
                }
                yield return repeats == 1 ? frames[i].ToString() : $"{frames[i]} ({repeats} times)";
                written++;
                i += repeats;
            }
        }

        /// <summary>The call chain as text under an error, or empty when the error didn't come up through a call.</summary>
        internal static string Text(KScriptException error, bool all)
        {
            var text = new StringBuilder();
            foreach (string line in Lines(error, all)) text.Append('\n').Append(line);
            return text.ToString();
        }
    }
}
