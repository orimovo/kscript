using KScript.Syntax;
using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    /// <summary>
    /// Function bodies that only work out a number (<c>if $n &lt; 2 => return $n</c>, <c>return @fib($n - 1) + @fib($n - 2)</c>),
    /// run with every value an unboxed number: no statement signals, no boxes, and a call of another such function goes
    /// straight into its body. Anything the numbers can't answer (a value that isn't a number, a sum past the safe
    /// whole numbers, a function that can't be called straight) gives the call back to the usual way, which runs it
    /// again from the start: these bodies set nothing, so running them part way changes nothing.
    /// </summary>
    internal sealed partial class FastBlocks
    {
        /// <summary>A function body's number, or false when it gives the call back (see the class notes).</summary>
        internal delegate bool NumberRun(Env env, out double value);

        // One statement: 1 when it returned the value, 0 to carry on, -1 when it gives the call back.
        private delegate int NumberStep(Env env, out double value);

        private delegate bool Check(Env env, out bool value);

        // After this many give-backs a body runs the usual way only: each one costs the work done so far.
        private const int NumberMissesAllowed = 16;

        /// <summary>The number-only way to run a function body, or null when the body does anything else.</summary>
        private NumberRun NumberBody(IReadOnlyList<MarkupNode> nodes, Lex lex)
        {
            NumberStep[] steps = NumberSteps(nodes.OfType<MarkupElement>().ToList(), lex);
            if (steps == null) return null;
            return (Env env, out double value) =>
            {
                for (int i = 0; i < steps.Length; i++)
                {
                    int done = steps[i](env, out value);
                    if (done != 0) return done > 0;
                }
                // Ran off the end: the usual way gives back null.
                value = 0;
                return false;
            };
        }

        private NumberStep[] NumberSteps(List<MarkupElement> elements, Lex lex)
        {
            var steps = new List<NumberStep>();
            for (int i = 0; i < elements.Count; i++)
            {
                MarkupElement e = elements[i];
                if (!CoreStatement(e)) return null;
                switch (e.Name)
                {
                    case "return":
                    {
                        NumberStep step = NumberReturn(e, lex);
                        if (step == null) return null;
                        steps.Add(step);
                        break;
                    }
                    case "if":
                    {
                        // The if and the elif and else after it, which the usual way runs as statements of their own.
                        var chain = new List<MarkupElement> { e };
                        while (i + 1 < elements.Count && elements[i + 1].Name is "elif" or "else" && chain[^1].Name != "else") chain.Add(elements[++i]);
                        NumberStep step = NumberIf(chain, lex);
                        if (step == null) return null;
                        steps.Add(step);
                        break;
                    }
                    default:
                        return null;
                }
            }
            return steps.ToArray();
        }

        private bool CoreStatement(MarkupElement e)
        {
            ElementDefinition def = it.ResolveElement(module, e);
            return def.Handler != null && def.Package is CorePackage;
        }

        private (ExprNode Node, EvalContext Context) NumberAttribute(MarkupElement e, string name)
        {
            DecodedText text = e.GetAttribute(name)?.Value;
            if (text == null) return (null, default);
            return (it.GetParse(module, text, Interpreter.ParseMode.Expression).Root, new EvalContext(module, text));
        }

        private NumberStep NumberReturn(MarkupElement e, Lex lex)
        {
            if (!PlainReturn(e)) return null;
            (ExprNode node, EvalContext ctx) = NumberAttribute(e, "value");
            Num value = node == null ? null : PureNumber(node, ctx, lex);
            if (value == null) return null;
            Interpreter interpreter = it;
            Module m = module;
            return (Env env, out double result) =>
            {
                Step(interpreter, m, e);
                return value(env, out result) ? 1 : -1;
            };
        }

        private NumberStep NumberIf(List<MarkupElement> chain, Lex lex)
        {
            var tests = new Check[chain.Count];
            var bodies = new NumberStep[chain.Count][];
            for (int i = 0; i < chain.Count; i++)
            {
                MarkupElement e = chain[i];
                if (!CoreStatement(e)) return null;
                if (e.Name != "else")
                {
                    (ExprNode node, EvalContext ctx) = NumberAttribute(e, "test");
                    tests[i] = node == null ? null : PureTest(node, ctx, lex);
                    if (tests[i] == null) return null;
                }
                // A block that declares nothing, so it has no slots of its own to clear.
                Lex inner = lex.Child(e);
                if (inner == null || inner.Slots.Count != 0) return null;
                bodies[i] = NumberSteps(e.Children.OfType<MarkupElement>().ToList(), inner);
                if (bodies[i] == null) return null;
            }
            Interpreter interpreter = it;
            Module m = module;
            return (Env env, out double value) =>
            {
                value = 0;
                bool taken = false;
                for (int i = 0; i < chain.Count; i++)
                {
                    // Every statement of the chain counts a step, as the usual way's do, run or passed over.
                    Step(interpreter, m, chain[i]);
                    if (taken) continue;
                    if (tests[i] is Check test)
                    {
                        if (!test(env, out bool ok)) return -1;
                        if (!ok) continue;
                    }
                    taken = true;
                    foreach (NumberStep step in bodies[i])
                    {
                        int done = step(env, out value);
                        if (done != 0) return done;
                    }
                }
                return 0;
            };
        }

        /// <summary>A statement's step, with a limit or a stop placed at the statement as <see cref="Guarded"/> places them.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static void Step(Interpreter interpreter, Module m, MarkupElement e)
        {
            if (!interpreter.StepQuick()) StepChecked(interpreter, m, e);
        }

        private static void StepChecked(Interpreter interpreter, Module m, MarkupElement e)
        {
            try
            {
                interpreter.Step();
            }
            catch (KScriptException ex) when (!interpreter.Settled(ex))
            {
                Interpreter.Pending = null;
                throw interpreter.DebugThrown(Interpreter.Located(ex, m, e.Span.Start));
            }
            catch (OperationCanceledException) when (interpreter.Options.Cancellation.IsCancellationRequested)
            {
                Interpreter.Pending = null;
                throw Interpreter.Located(new KScriptException("The script was stopped.", ErrorTypes.Cancelled), m, e.Span.Start);
            }
        }

        /// <summary>A condition of numbers: a comparison, or comparisons joined with and, or.</summary>
        private Check PureTest(ExprNode node, EvalContext ctx, Lex lex)
        {
            switch (node)
            {
                case BinaryNode { Operator: "and" or "or" } logic:
                {
                    Check l = PureTest(logic.Left, ctx, lex), r = PureTest(logic.Right, ctx, lex);
                    if (l == null || r == null) return null;
                    bool and = logic.Operator == "and";
                    return (Env env, out bool value) =>
                    {
                        value = false;
                        if (!l(env, out bool first)) return false;
                        if (first != and)
                        {
                            value = first;
                            return true;
                        }
                        return r(env, out value);
                    };
                }
                case BinaryNode { Operator: "<" or "<=" or ">" or ">=" or "==" or "!=" } compare when !Interpreter.MayBeCompound(compare):
                {
                    Num l = PureNumber(compare.Left, ctx, lex), r = PureNumber(compare.Right, ctx, lex);
                    if (l == null || r == null) return null;
                    // As PlainBinary compares two numbers.
                    Func<double, double, bool> holds = compare.Operator switch
                    {
                        "<" => static (x, y) => x.CompareTo(y) < 0,
                        "<=" => static (x, y) => x.CompareTo(y) <= 0,
                        ">" => static (x, y) => x.CompareTo(y) > 0,
                        ">=" => static (x, y) => x.CompareTo(y) >= 0,
                        "==" => static (x, y) => x == y,
                        _ => static (x, y) => x != y,
                    };
                    return (Env env, out bool value) =>
                    {
                        if (l(env, out double x) && r(env, out double y))
                        {
                            value = holds(x, y);
                            return true;
                        }
                        value = false;
                        return false;
                    };
                }
                default:
                    return null;
            }
        }

        /// <summary>As <see cref="CompileNumber"/>, and calls of functions whose bodies are numbers too.</summary>
        private Num PureNumber(ExprNode node, EvalContext ctx, Lex lex)
        {
            switch (node)
            {
                case CommandCallNode { ArgumentList: not null } command:
                    return NumberCall(command, ctx, lex);
                case BinaryNode bin when NumberOperator(bin.Operator) is int code && code != 0 && !Interpreter.MayBeCompound(bin):
                {
                    Num l = PureNumber(bin.Left, ctx, lex), r = PureNumber(bin.Right, ctx, lex);
                    return l == null || r == null ? null : NumberBinary(code, l, r);
                }
                default:
                    return CompileNumber(node, lex);
            }
        }

        /// <summary>
        /// <c>@f(...)</c> of a script function whose body is numbers too, run straight: the checks the call site makes
        /// (the name still finds it, it can still be called straight, each value is one its parameter takes as it is).
        /// </summary>
        private Num NumberCall(CommandCallNode command, EvalContext ctx, Lex lex)
        {
            string name = command.Name;
            int count = command.Arguments.Count;
            if (name.Contains('.') || lex.Region.Names.Contains(name) || count > MaxNumberArguments) return null;
            var args = new Num[count];
            for (int i = 0; i < count; i++)
            {
                ArgumentNode a = command.Arguments[i];
                if (a.Name != null || a.Flag || a.Value == null || Interpreter.TextAsWritten(a.Value, name) != null) return null;
                args[i] = PureNumber(a.Value, ctx, lex);
                if (args[i] == null) return null;
            }
            Interpreter interpreter = it;
            var cache = new CallCache();
            return (Env env, out double value) =>
            {
                value = 0;
                Scope scope = env.Scope;
                UserFunction function = cache.Seen is { } seen ? scope.SeenFunction(name, seen) : null;
                if (function == null)
                {
                    object target;
                    try
                    {
                        target = interpreter.ResolveUndotted(name, scope, ctx, command);
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                    if (target is not UserFunction found || scope.SeeFunction(name) is not { } at || !ReferenceEquals(at.Function, found)) return false;
                    cache.Seen = at;
                    function = found;
                }
                UserFunction.DirectCall way = cache.Direct;
                if (way == null || !ReferenceEquals(cache.DirectFor, function))
                {
                    way = function.Direct(interpreter, count);
                    cache.DirectFor = function;
                    cache.Direct = way;
                    if (way == null) return false;
                }
                if (!function.StillDirect(way) || way.Compiled.Block is not RegionBlock { NumberBody: { } body } region) return false;
                // Worked out before the callee's frame is taken: a value can call a function itself.
                Span<double> values = stackalloc double[count];
                PlainKind[] kinds = way.Kinds;
                for (int i = 0; i < count; i++)
                {
                    if (!args[i](env, out double x)) return false;
                    PlainKind kind = kinds[i];
                    if (kind == PlainKind.Int ? !(Math.Abs(x) < 4503599627370496.0 ? (double)(long)x == x : !double.IsNaN(x))
                        : kind is not (PlainKind.Number or PlainKind.Any)) return false;
                    values[i] = x;
                }
                if (interpreter.CallNumber(way, body, values, out value)) return true;
                region.Missed();
                return false;
            };
        }

        // Values a number-only call works out on the stack.
        private const int MaxNumberArguments = 8;

        /// <summary>
        /// The frame a number-only body runs in at <paramref name="depth"/>, kept for the next call at that depth: such a
        /// body reads only its parameters and keeps nothing, so its frame is free again once it returns. Other slots may
        /// hold what a call before left, which the body never reads.
        /// </summary>
        internal static Cell[] NumberFrame(ref Cell[][] frames, int depth, int slots, ReadOnlySpan<double> values)
        {
            if (frames == null || depth >= frames.Length) Array.Resize(ref frames, Math.Max(64, depth * 2));
            Cell[] frame = frames[depth];
            if (frame == null || frame.Length != slots)
            {
                // The last slot stays null: a call's scope that hasn't been made yet, as RunFrame leaves it.
                frame = new Cell[slots];
                for (int i = values.Length; i < slots - 1; i++) frame[i].O = Unset;
                frames[depth] = frame;
            }
            for (int i = 0; i < values.Length; i++)
            {
                ref Cell cell = ref frame[i];
                // Only where it isn't one already: every write of a reference pays for the collector's barrier.
                if (cell.O != Number) cell.O = Number;
                cell.D = values[i];
            }
            return frame;
        }

        /// <summary>Runs a body made by <see cref="NumberBody"/> with the call's frame.</summary>
        internal static bool RunNumber(NumberRun body, Scope closure, Cell[] frame, out double value) => body(new Env(closure, frame), out value);
    }
}
