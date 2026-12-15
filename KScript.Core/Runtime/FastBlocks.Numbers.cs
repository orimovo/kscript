using System.Runtime.CompilerServices;

using KScript.Syntax;
using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    /// <summary>
    /// The typed tier for function bodies that only work out a number (<c>if $n &lt; 2 => return $n</c>,
    /// <c>return @fib($n - 1) + @fib($n - 2)</c>). The body is compiled once into a tree of small typed nodes, each
    /// a sealed class with one method that gives a <see cref="double"/>, so nothing is boxed, no delegate is called and
    /// no statement signals: the parameters are read from a span of numbers on the stack, and a call of another such
    /// function goes straight into that function's nodes with a new span.
    /// <para>
    /// Anything the numbers can't answer (a value that isn't a number, a sum past the safe whole numbers, a function
    /// that can't be called straight, calls nested too deep) throws <see cref="NumberBail"/>, which the outermost call
    /// catches: it gives the call back to the usual way, which runs it again from the start. These bodies set nothing,
    /// so running them part way changes nothing.
    /// </para>
    /// </summary>
    internal sealed partial class FastBlocks
    {
        // After this many give-backs a body runs the usual way only: each one costs the work done so far.
        private const int NumberMissesAllowed = 16;

        // Values a number-only call works out on the stack.
        private const int MaxNumberArguments = 8;
        private const int StackCheckInterval = 8;

        /// <summary>Where a typed body runs: its parameters, the scope it was made in, and how deep in calls it is.</summary>
        internal ref struct NumberEnv
        {
            public ReadOnlySpan<double> Args;
            // In a typed loop (see FastBlocks.TypedLoops): the region's variables. Null in a function body.
            public Cell[] Slots;
            public Scope Scope;
            public int Depth;
            public RepeatedCalls Repeats;
            // One run of typed code, from where it starts to where it gives control back (see Run): nothing in it can
            // define a function or change what a call finds, so a call checked once in it needs no second check.
            public int Run;
        }

        private static int typedRuns;

        /// <summary>A new run of typed code (see NumberEnv.Run).</summary>
        internal static int NewRun()
        {
            // Taken a block at a time for each thread: a typed lambda starts a run on every call (->filter(fn(n) =>
            // $n % 2 == 0) a million times over), and a shared count each time cost more than the lambda's maths. Runs
            // are only ever compared for being the same one, so a block's numbers need only be no other thread's.
            if (runNext == runEnd)
            {
                runEnd = Interlocked.Add(ref typedRuns, RunBlock);
                runNext = runEnd - RunBlock;
            }
            return ++runNext;
        }

        private const int RunBlock = 1024;
        [ThreadStatic] private static int runNext, runEnd;

        /// <summary>Thrown inside a typed body when the numbers can't answer: the outermost call gives the call back.</summary>
        internal sealed class NumberBail : Exception
        {
            public static readonly NumberBail Instance = new NumberBail();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static double Bail() => throw NumberBail.Instance;

        // Confined to one run of a numeric function whose only calls are to itself. A hit replays only
        // completed pure arithmetic, with the same logical steps and without skipping any runtime check.
        internal sealed class RepeatedCalls
        {
            private readonly Entry[] entries = new Entry[64];
            private int deepest, misses;
            internal bool Inactive => misses >= entries.Length;
            private struct Entry
            {
                internal long Argument;
                internal double Value;
                internal int Steps, ExtraDepth;
            }

            public double Eval(Interpreter interpreter, NumberCode body, ref NumberEnv env)
            {
                double number = env.Args[0];
                long argument = BitConverter.DoubleToInt64Bits(number);
                // Whole numbers that fit in the table have distinct slots. Other keys keep their hash.
                int index = (int)number;
                if ((uint)index >= (uint)entries.Length || index != number) index = HashCode.Combine(argument);
                ref Entry e = ref entries[index & (entries.Length - 1)];
                int depth = env.Depth;
                long before = interpreter.steps;
                // Normal calls check the physical stack every eight levels. Run the body when its calls
                // would cross that boundary, the configured depth limit, or the next statement check.
                if (e.Steps > 0 && e.Argument == argument && depth % StackCheckInterval + e.ExtraDepth < StackCheckInterval
                    && e.ExtraDepth <= interpreter.Options.MaxCallDepth - depth && before + e.Steps < interpreter.stepStop)
                {
                    misses = 0;
                    interpreter.steps = before + e.Steps;
                    deepest = Math.Max(deepest, depth + e.ExtraDepth);
                    return e.Value;
                }

                misses++;
                int previous = deepest;
                deepest = depth;
                double value = body.Eval(ref env);
                int extraDepth = deepest - depth;
                deepest = Math.Max(previous, deepest);
                long steps = interpreter.steps - before;
                if (!Inactive && extraDepth < StackCheckInterval && steps is > 0 and < 1024)
                    e = new Entry { Argument = argument, Value = value, Steps = (int)steps, ExtraDepth = extraDepth };
                return value;
            }
        }

        /// <summary>A number worked out by a typed body.</summary>
        internal abstract class NumberNode
        {
            public abstract double Eval(ref NumberEnv env);
        }

        /// <summary>A condition worked out by a typed body.</summary>
        internal abstract class TestNode
        {
            public abstract bool Eval(ref NumberEnv env);
        }

        /// <summary>A statement of a typed body: true when it returned <paramref name="value"/>.</summary>
        internal abstract class StepNode
        {
            public abstract bool Run(ref NumberEnv env, out double value);
        }

        /// <summary>A function body compiled to the typed tier (see the class notes).</summary>
        internal sealed class NumberCode
        {
            private readonly StepNode[] steps;
            // if <test> => return <a>, then return <b>: the commonest body of all (fib's), run in one method with its
            // comparison and its two values read in place, as the steps would run it.
            private readonly bool ifReturn;
            private readonly Comparison test;
            private readonly Operand then, otherwise;
            private readonly Interpreter interpreter;
            private readonly Module module;
            private readonly MarkupElement ifElement, thenElement, otherwiseElement;

            /// <summary>The body's statements, as the native tier (see FastBlocks.Native) reads them.</summary>
            internal StepNode[] Steps => steps;

            // The body's machine code (see FastBlocks.Native), once made, and how often making or using it has failed.
            internal NativeCode Native;
            internal int NativeMisses;

            public NumberCode(StepNode[] steps, int parameters)
            {
                this.steps = steps;
                if (parameters == 1 && FastBlocks.Native.Calls(this) is { Count: >= 2 } calls
                    && calls.All(c => c.Name == calls[0].Name && c.Args.Length == 1))
                {
                    // Mark the sites, then check their actual callee and closure when the name is resolved.
                    foreach (CallNumber call in calls) call.RecursiveBody = this;
                }
                if (steps.Length == 2 && steps[0] is SingleIfStep { Body: ReturnStep first } single && steps[1] is ReturnStep second)
                {
                    ifReturn = true;
                    test = new Comparison(single.Test);
                    then = new Operand(first.Value);
                    otherwise = new Operand(second.Value);
                    interpreter = single.Interpreter;
                    module = single.Module;
                    ifElement = single.Element;
                    thenElement = first.Element;
                    otherwiseElement = second.Element;
                }
            }

            /// <summary>The body's number; throws <see cref="NumberBail"/> when it gives the call back.</summary>
            public double Eval(ref NumberEnv env)
            {
                if (ifReturn)
                {
                    Step(interpreter, module, ifElement);
                    bool chooseFirst = test.Eval(ref env);
                    Step(interpreter, module, chooseFirst ? thenElement : otherwiseElement);
                    ref readonly Operand result = ref (chooseFirst ? ref then : ref otherwise);
                    return result.Eval(ref env);
                }
                StepNode[] all = steps;
                double value;
                if (all.Length == 2)
                {
                    if (all[0].Run(ref env, out value) || all[1].Run(ref env, out value)) return value;
                    return Bail();
                }
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Run(ref env, out value)) return value;
                }
                // Ran off the end: the usual way gives back null.
                return Bail();
            }

            /// <summary>The body run for a call from outside the typed tier: false when it gives the call back.</summary>
            public bool Run(Scope closure, ReadOnlySpan<double> values, int depth, out double value)
            {
                var env = new NumberEnv { Args = values, Scope = closure, Depth = depth, Run = NewRun() };
                try
                {
                    value = Eval(ref env);
                    return true;
                }
                catch (NumberBail)
                {
                    value = 0;
                    return false;
                }
            }
        }

        /// <summary>The typed way to run a function body, or null when the body does anything else.</summary>
        private NumberCode NumberBody(IReadOnlyList<MarkupNode> nodes, Lex lex, int parameters)
        {
            StepNode[] steps = NumberSteps(nodes.OfType<MarkupElement>().ToList(), lex, parameters);
            return steps == null ? null : new NumberCode(steps, parameters);
        }

        private StepNode[] NumberSteps(List<MarkupElement> elements, Lex lex, int parameters)
        {
            var steps = new List<StepNode>();
            for (int i = 0; i < elements.Count; i++)
            {
                MarkupElement e = elements[i];
                if (!CoreStatement(e)) return null;
                switch (e.Name)
                {
                    case "return":
                    {
                        StepNode step = NumberReturn(e, lex, parameters);
                        if (step == null) return null;
                        steps.Add(step);
                        break;
                    }
                    case "if":
                    {
                        // The if and the elif and else after it, which the usual way runs as statements of their own.
                        var chain = new List<MarkupElement> { e };
                        while (i + 1 < elements.Count && elements[i + 1].Name is "elif" or "else" && chain[^1].Name != "else") chain.Add(elements[++i]);
                        StepNode step = NumberIf(chain, lex, parameters);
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

        private StepNode NumberReturn(MarkupElement e, Lex lex, int parameters)
        {
            if (!PlainReturn(e)) return null;
            (ExprNode node, EvalContext ctx) = NumberAttribute(e, "value");
            NumberNode value = node == null ? null : TypedNumber(node, ctx, lex, parameters);
            return value == null ? null : new ReturnStep(it, module, e, value);
        }

        private sealed class ReturnStep : StepNode
        {
            private readonly Interpreter interpreter;
            private readonly Module module;
            private readonly MarkupElement element;
            private readonly NumberNode value;

            public MarkupElement Element => element;

            public NumberNode Value => value;

            internal Module Module => module;

            public ReturnStep(Interpreter interpreter, Module module, MarkupElement element, NumberNode value)
            {
                this.interpreter = interpreter;
                this.module = module;
                this.element = element;
                this.value = value;
            }

            public override bool Run(ref NumberEnv env, out double result)
            {
                Step(interpreter, module, element);
                result = value.Eval(ref env);
                return true;
            }
        }

        private StepNode NumberIf(List<MarkupElement> chain, Lex lex, int parameters)
        {
            var tests = new TestNode[chain.Count];
            var bodies = new StepNode[chain.Count][];
            for (int i = 0; i < chain.Count; i++)
            {
                MarkupElement e = chain[i];
                if (!CoreStatement(e)) return null;
                if (e.Name != "else")
                {
                    (ExprNode node, EvalContext ctx) = NumberAttribute(e, "test");
                    tests[i] = node == null ? null : TypedTest(node, ctx, lex, parameters);
                    if (tests[i] == null) return null;
                }
                // A block that declares nothing, so it has no slots of its own to clear.
                Lex inner = lex.Child(e);
                if (inner == null || inner.Slots.Count != 0) return null;
                bodies[i] = NumberSteps(e.Children.OfType<MarkupElement>().ToList(), inner, parameters);
                if (bodies[i] == null) return null;
            }
            // if $n < 2 => return $n: the commonest chain, kept to one test and one statement.
            if (chain.Count == 1 && tests[0] != null && bodies[0].Length == 1) return new SingleIfStep(it, module, chain[0], tests[0], bodies[0][0]);
            return new IfStep(it, module, chain.ToArray(), tests, bodies);
        }

        private sealed class SingleIfStep(Interpreter interpreter, Module module, MarkupElement element, TestNode test, StepNode body) : StepNode
        {
            public Interpreter Interpreter => interpreter;

            public Module Module => module;

            public MarkupElement Element => element;

            public TestNode Test => test;

            public StepNode Body => body;

            public override bool Run(ref NumberEnv env, out double value)
            {
                Step(interpreter, module, element);
                if (test.Eval(ref env)) return body.Run(ref env, out value);
                value = 0;
                return false;
            }
        }

        private sealed class IfStep : StepNode
        {
            private readonly Interpreter interpreter;
            private readonly Module module;
            private readonly MarkupElement[] chain;
            private readonly TestNode[] tests;
            private readonly StepNode[][] bodies;

            public IfStep(Interpreter interpreter, Module module, MarkupElement[] chain, TestNode[] tests, StepNode[][] bodies)
            {
                this.interpreter = interpreter;
                this.module = module;
                this.chain = chain;
                this.tests = tests;
                this.bodies = bodies;
            }

            internal Interpreter Interpreter => interpreter;

            internal Module Module => module;

            internal MarkupElement[] Chain => chain;

            internal TestNode[] Tests => tests;

            internal StepNode[][] Bodies => bodies;

            public override bool Run(ref NumberEnv env, out double value)
            {
                value = 0;
                for (int i = 0; i < chain.Length; i++)
                {
                    Step(interpreter, module, chain[i]);
                    if (tests[i] is TestNode test && !test.Eval(ref env)) continue;
                    foreach (StepNode step in bodies[i])
                    {
                        if (step.Run(ref env, out value)) return true;
                    }
                    // Every statement of the chain counts a step, as the usual way's do, run or passed over.
                    for (int j = i + 1; j < chain.Length; j++) Step(interpreter, module, chain[j]);
                    return false;
                }
                return false;
            }
        }

        /// <summary>A statement's step, with a limit or a stop placed at the statement as <see cref="Guarded"/> places them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

        #region Conditions

        /// <summary>A condition of numbers: a comparison, or comparisons joined with and, or.</summary>
        private TestNode TypedTest(ExprNode node, EvalContext ctx, Lex lex, int parameters)
        {
            switch (node)
            {
                case BinaryNode { Operator: "and" or "or" } logic:
                {
                    TestNode l = TypedTest(logic.Left, ctx, lex, parameters), r = TypedTest(logic.Right, ctx, lex, parameters);
                    if (l == null || r == null) return null;
                    return logic.Operator == "and" ? new AndTest(l, r) : new OrTest(l, r);
                }
                case UnaryNode { Operator: "not" } not when parameters == InLoop:
                {
                    TestNode inner = TypedTest(not.Operand, ctx, lex, parameters);
                    return inner == null ? null : new NotTest(inner);
                }
                case IndexNode index when parameters == InLoop:
                    return ItemOf(index, ctx, lex) is TypedItem item ? new ItemTest(item) : null;
                case BinaryNode { Operator: "<" or "<=" or ">" or ">=" or "==" or "!=" } compare when !Interpreter.MayBeCompound(compare):
                {
                    NumberNode l = TypedNumber(compare.Left, ctx, lex, parameters), r = TypedNumber(compare.Right, ctx, lex, parameters);
                    if (l == null || r == null) return null;
                    // As PlainBinary compares two numbers: CompareTo puts NaN below every number.
                    return compare.Operator switch
                    {
                        "<" => new LessTest(l, r),
                        "<=" => new LessOrSameTest(l, r),
                        ">" => new LessTest(r, l),
                        ">=" => new LessOrSameTest(r, l),
                        "==" => new SameTest(l, r, true),
                        _ => new SameTest(l, r, false),
                    };
                }
                default:
                    return null;
            }
        }

        private sealed class AndTest(TestNode l, TestNode r) : TestNode
        {
            internal TestNode Left => l;

            internal TestNode Right => r;

            public override bool Eval(ref NumberEnv env) => l.Eval(ref env) && r.Eval(ref env);
        }

        private sealed class OrTest(TestNode l, TestNode r) : TestNode
        {
            internal TestNode Left => l;

            internal TestNode Right => r;

            public override bool Eval(ref NumberEnv env) => l.Eval(ref env) || r.Eval(ref env);
        }

        private sealed class LessTest(NumberNode l, NumberNode r) : TestNode
        {
            internal readonly Operand left = new(l), right = new(r);

            public override bool Eval(ref NumberEnv env) => left.Eval(ref env).CompareTo(right.Eval(ref env)) < 0;
        }

        private sealed class LessOrSameTest(NumberNode l, NumberNode r) : TestNode
        {
            internal readonly Operand left = new(l), right = new(r);

            public override bool Eval(ref NumberEnv env) => left.Eval(ref env).CompareTo(right.Eval(ref env)) <= 0;
        }

        private sealed class SameTest(NumberNode l, NumberNode r, bool same) : TestNode
        {
            internal readonly Operand left = new(l), right = new(r);

            internal bool Same => same;

            public override bool Eval(ref NumberEnv env) => (left.Eval(ref env) == right.Eval(ref env)) == same;
        }

        /// <summary>
        /// A test worked out in place: a comparison of two numbers reads both sides as <see cref="Operand"/> does, with
        /// no call; anything else is the test's.
        /// </summary>
        private readonly struct Comparison
        {
            private readonly TestNode general;
            private readonly Operand left, right;
            // The common guard "$parameter < literal" reads both values without dispatching two operands.
            private readonly int parameter;
            private readonly double literal;
            private readonly byte kind; // 0 the test's, 1 <, 2 <=, 3 ==, 4 !=
            // "$cell % whole == literal" (or !=), an if chain's usual test, reads the cell and takes the remainder here,
            // as RemainderByNumber does for a whole number; any other number is the operands' to work out.
            private readonly int cell;
            private readonly long by;

            public Comparison(TestNode test)
            {
                cell = -1;
                switch (test)
                {
                    case LessTest less: kind = 1; left = less.left; right = less.right; break;
                    case LessOrSameTest most: kind = 2; left = most.left; right = most.right; break;
                    case SameTest same: kind = same.Same ? (byte)3 : (byte)4; left = same.left; right = same.right; break;
                    default: general = test; break;
                }
                if (left.Node is ParameterNumber p && right.Node is ConstantNumber c)
                {
                    parameter = p.Index;
                    literal = c.Value;
                }
                else parameter = -1;
                if (kind is 3 or 4 && left.Node is RemainderByNumber { left.Node: SlotNumber read } rest && right.Node is ConstantNumber than)
                {
                    cell = read.Slot;
                    by = rest.By;
                    literal = than.Value;
                }
            }

            /// <summary>
            /// Whether the test only reads cells, parameters and numbers written in the script: it calls nothing, so
            /// it counts no step and looks at no count while it works out its answer.
            /// </summary>
            public bool ReadsOnly => kind != 0 && (cell >= 0 || Read(left.Node) && Read(right.Node));

            private static bool Read(NumberNode node) => node is SlotNumber or ParameterNumber or ConstantNumber;

            // A zero's sign (see RemainderByNumber) makes no difference to == or !=.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private bool WholeRemainder(ref NumberEnv env, out double rest)
            {
                ref Cell held = ref env.Slots[cell];
                double x = held.D;
                long whole = (long)x;
                if (held.O == Number && whole == x)
                {
                    rest = whole % by;
                    return true;
                }
                rest = 0;
                return false;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Eval(ref NumberEnv env)
            {
                if (kind == 0) return general.Eval(ref env);
                double a, b;
                if (parameter >= 0)
                {
                    a = env.Args[parameter];
                    b = literal;
                }
                else if (cell >= 0 && WholeRemainder(ref env, out a)) b = literal;
                else
                {
                    a = left.Eval(ref env);
                    b = right.Eval(ref env);
                }
                // As the tests: CompareTo puts NaN below every number.
                return kind switch
                {
                    1 => a.CompareTo(b) < 0,
                    2 => a.CompareTo(b) <= 0,
                    3 => a == b,
                    _ => a != b,
                };
            }
        }

        #endregion

        #region Numbers

        /// <summary>
        /// A number from the body's parameters, number literals, the operators of <see cref="NumberOperator"/> and calls
        /// of functions whose bodies are numbers too. Null for anything else.
        /// </summary>
        private NumberNode TypedNumber(ExprNode node, EvalContext ctx, Lex lex, int parameters)
        {
            switch (node)
            {
                case LiteralNode { Kind: LiteralKind.Number, FenceTag: null } lit:
                {
                    object n = lit.Memo ??= WholeNumbers.ParseLiteral(lit.Value);
                    return n is double d ? new ConstantNumber(d) : null;
                }
                case VariableNode v:
                {
                    int[] candidates = lex.Candidates(v.Name);
                    // In a loop, a variable of the region that holds a number: the innermost block's that is set.
                    if (parameters == InLoop && candidates.Length > 1)
                        return loopNames.Contains(candidates[0]) ? new SlotNumber(candidates[0]) : new SlotsNumber(candidates);
                    if (candidates.Length != 1) return null;
                    if (parameters == InLoop) return new SlotNumber(candidates[0]);
                    // Only the body's own parameters, which sit in the first slots: the body declares nothing.
                    return candidates[0] < parameters ? new ParameterNumber(candidates[0]) : null;
                }
                case IndexNode index when parameters == InLoop:
                {
                    // $x[$key] may be a list's item or a map's value: whichever x holds when the loop runs.
                    TypedItem item = ItemOf(index, ctx, lex);
                    TypedEntry found = MapItemOf(index, ctx, lex);
                    if (item != null && found != null) return new ItemOrMapNumber(item, found);
                    return item != null ? new ItemNumber(item) : found != null ? new MapNumber(found) : null;
                }
                case BinaryNode { Operator: "??", Left: IndexNode index } orElse when parameters == InLoop:
                {
                    // $counts[$key] ?? 0: a map's value, or the number when the key isn't there.
                    TypedEntry entry = MapItemOf(index, ctx, lex);
                    NumberNode otherwise = entry == null ? null : TypedNumber(orElse.Right, ctx, lex, parameters);
                    return otherwise == null ? null : new MapNumberOr(entry, otherwise);
                }
                case CommandCallNode { ArgumentList: not null } command:
                    return TypedCall(command, ctx, lex, parameters);
                // $add($t) of a variable the loop borrowed: it was vetted as the loop started (see Borrowing.CallsReachNothing).
                case CallNode { Callee: VariableNode callee } call when parameters == InLoop && lex.Region.Borrowed?.Contains(callee.Name) == true
                    && lex.Candidates(callee.Name) is { Length: 1 } held:
                    return TypedLambdaCall(call, held[0], ctx, lex);
                // $add($t) in any other typed loop, a function's among them: only in a loop that can reach nothing but
                // what its own code names (see LoopSets), of a variable it never sets.
                case CallNode { Callee: VariableNode callee } call when parameters == InLoop && lex.Region.Borrowed == null
                    && LoopSets() is { } sets && !sets.Contains(callee.Name) && lex.Candidates(callee.Name) is { Length: <= 1 } holds:
                    return TypedLambdaCall(call, holds.Length == 1 ? holds[0] : -1, ctx, lex, string.Intern(callee.Name), sets);
                case MethodCallNode { Name: "count", NullSafe: false, ArgumentList: not null, Arguments.Count: 0, Target: VariableNode counted }
                    when parameters == InLoop && lex.Candidates(counted.Name) is { Length: > 0 } holders:
                    return new CountNumber(it, module, holders);
                case BinaryNode bin when NumberOperator(bin.Operator) is int code && code != 0 && !Interpreter.MayBeCompound(bin):
                {
                    NumberNode l = TypedNumber(bin.Left, ctx, lex, parameters), r = TypedNumber(bin.Right, ctx, lex, parameters);
                    if (l == null || r == null) return null;
                    return OperatorOf(code, l, r);
                }
                default:
                    return null;
            }
        }

        private static NumberNode OperatorOf(int code, NumberNode l, NumberNode r) => code switch
        {
            1 => new AddNumber(l, r),
            2 => new SubtractNumber(l, r),
            3 => new MultiplyNumber(l, r),
            5 => r is ConstantNumber { Value: double by } && Math.Abs(by) >= 2 && Math.Abs(by) < WholeNumbers.SafeLimit && Math.Truncate(by) == by
                ? new RemainderByNumber(l, (long)by) : new RemainderNumber(l, r),
            _ => new OperatorNumber(code, l, r),
        };

        /// <summary>
        /// A value of a sum or a test: a variable's cell, a parameter or a number written in the script are read in
        /// place, with no call; anything else is the node's.
        /// </summary>
        private readonly struct Operand
        {
            private readonly NumberNode node;
            private readonly double constant;
            private readonly int at;
            private readonly byte kind; // 0 the node, 1 a cell, 2 a parameter, 3 a number

            internal NumberNode Node => node;

            public Operand(NumberNode node)
            {
                this.node = node;
                switch (node)
                {
                    case SlotNumber slot: kind = 1; at = slot.Slot; break;
                    case ParameterNumber parameter: kind = 2; at = parameter.Index; break;
                    case ConstantNumber number: kind = 3; constant = number.Value; break;
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public double Eval(ref NumberEnv env)
            {
                switch (kind)
                {
                    case 1:
                        ref Cell cell = ref env.Slots[at];
                        if (cell.O == Number) return cell.D;
                        break;
                    case 2:
                        return env.Args[at];
                    case 3:
                        return constant;
                }
                return node.Eval(ref env);
            }
        }

        private sealed class ConstantNumber(double value) : NumberNode
        {
            public double Value => value;

            public override double Eval(ref NumberEnv env) => value;
        }

        private sealed class ParameterNumber(int index) : NumberNode
        {
            public int Index => index;

            public override double Eval(ref NumberEnv env) => env.Args[index];
        }

        // Sums past the safe whole numbers become big whole numbers the usual way.
        private sealed class AddNumber(NumberNode l, NumberNode r) : NumberNode
        {
            internal readonly Operand left = new(l), right = new(r);

            public override double Eval(ref NumberEnv env)
            {
                double value = left.Eval(ref env) + right.Eval(ref env);
                return Math.Abs(value) < WholeNumbers.SafeLimit ? value : Bail();
            }
        }

        private sealed class SubtractNumber(NumberNode l, NumberNode r) : NumberNode
        {
            internal readonly Operand left = new(l), right = new(r);

            public override double Eval(ref NumberEnv env)
            {
                double value = left.Eval(ref env) - right.Eval(ref env);
                return Math.Abs(value) < WholeNumbers.SafeLimit ? value : Bail();
            }
        }

        private sealed class MultiplyNumber(NumberNode l, NumberNode r) : NumberNode
        {
            internal readonly Operand left = new(l), right = new(r);

            public override double Eval(ref NumberEnv env)
            {
                double value = left.Eval(ref env) * right.Eval(ref env);
                return Math.Abs(value) < WholeNumbers.SafeLimit ? value : Bail();
            }
        }

        /// <summary>x % y, as <see cref="NumberOp"/> gives it, with whole numbers worked out as whole numbers.</summary>
        private sealed class RemainderNumber(NumberNode l, NumberNode r) : NumberNode
        {
            internal readonly Operand left = new(l), right = new(r);

            public override double Eval(ref NumberEnv env)
            {
                double x = left.Eval(ref env), y = right.Eval(ref env);
                long a = (long)x, b = (long)y;
                // Whole numbers a long holds give the same remainder as the floating-point one, which is exact for them;
                // -1 is left out, as long.MinValue % -1 overflows. A zero keeps x's sign.
                if (a == x && b == y && b != 0 && b != -1)
                {
                    long rest = a % b;
                    return rest == 0 && double.IsNegative(x) ? -0.0 : rest;
                }
                return NumberOp(5, x, y, out double value) ? value : Bail();
            }
        }

        /// <summary>x % 7: as <see cref="RemainderNumber"/>, by a whole number written in the script (not 0, 1 or -1).</summary>
        private sealed class RemainderByNumber(NumberNode l, long b) : NumberNode
        {
            internal readonly Operand left = new(l);

            internal long By => b;

            public override double Eval(ref NumberEnv env)
            {
                double x = left.Eval(ref env);
                long a = (long)x;
                if (a == x)
                {
                    long rest = a % b;
                    return rest == 0 && double.IsNegative(x) ? -0.0 : rest;
                }
                return NumberOp(5, x, b, out double value) ? value : Bail();
            }
        }

        private sealed class OperatorNumber(int code, NumberNode l, NumberNode r) : NumberNode
        {
            internal int Code => code;

            internal NumberNode Left => l;

            internal NumberNode Right => r;

            public override double Eval(ref NumberEnv env)
            {
                double x = l.Eval(ref env), y = r.Eval(ref env);
                return NumberOp(code, x, y, out double value) ? value : Bail();
            }
        }

        #endregion

        #region Calls

        /// <summary>
        /// <c>$add($t)</c> in a loop that keeps <c>$add</c> in a slot (see Borrowing): while it holds a lambda whose value
        /// is numbers, the value is worked out here from the numbers given, with no call made.
        /// </summary>
        private NumberNode TypedLambdaCall(CallNode call, int slot, EvalContext ctx, Lex lex, string name = null, HashSet<string> sets = null)
        {
            int count = call.Arguments.Count;
            if (count is 0 or > 2) return null;
            var args = new NumberNode[count];
            for (int i = 0; i < count; i++)
            {
                ArgumentNode a = call.Arguments[i];
                if (a.Name != null || a.Flag || a.Value == null) return null;
                args[i] = TypedNumber(a.Value, ctx, lex, InLoop);
                if (args[i] == null) return null;
            }
            return new LambdaCallNumber(it, slot, args, name, sets);
        }

        // The outermost loop being built typed, and the names it sets when its code is sealed (see LoopSets).
        private MarkupElement typedRoot;
        private HashSet<string> typedRootSets;
        private bool typedRootAsked;

        /// <summary>
        /// The names the typed loop being built sets, its items included, when all of it is code that can reach only
        /// the variables it names (see <see cref="Sealed"/>): its only calls are then of what a variable holds. Null
        /// for any other loop. One run of typed code never goes past that loop (see NumberEnv.Run).
        /// </summary>
        private HashSet<string> LoopSets()
        {
            if (typedRoot == null) return null;
            if (typedRootAsked) return typedRootSets;
            typedRootAsked = true;
            typedRootSets = null;
            if (it.Options.Scripts != null) return null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            var sets = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                if (Sealed(typedRoot, names, sets, sets, sets, new Dictionary<string, int>(StringComparer.Ordinal), sets)) typedRootSets = sets;
            }
            catch (Exception)
            {
                // Not vetted: its calls are made the usual way.
            }
            return typedRootSets;
        }

        /// <summary>
        /// A call of a lambda a variable holds, worked out as numbers. <paramref name="sets"/> is null in a loop that
        /// borrows, whose calls were vetted as it started (see Borrowing.CallsReachNothing). In any other loop it is
        /// the names the loop sets (see <see cref="LoopSets"/>), and the lambda is vetted here, each time a run of
        /// typed code first meets it: it must read none of those names. A call the loop makes the usual way may set
        /// anything, so what was found is found again after one (see Interpreter.ValueCalls).
        /// </summary>
        private sealed class LambdaCallNumber(Interpreter interpreter, int slot, NumberNode[] args, string name, HashSet<string> sets) : NumberNode
        {
            // The last lambda found here, as written: its value as numbers (null when it isn't one) and the variables
            // of its closure the value reads.
            private LambdaNode written;
            private NumberNode body;
            private string[] outer;
            // What a run found (see NumberEnv.Run): the lambda, and its closure's variables as they are for the whole
            // run, as nothing in a loop that borrows can set them.
            private int run;
            private int calls;
            private Lambda found;
            private Cell[] values;
            // Whether the lambda as written reads a name the loop sets.
            private bool reaches;

            private struct Pair
            {
                public double A, B;
            }

            public override double Eval(ref NumberEnv env)
            {
                bool same = run == env.Run && calls == interpreter.ValueCalls;
                // A variable no block of the region has set is the scope's (a function's parameter, called by the
                // interpreter): the loop never sets it, so it holds what it held when the run first looked.
                object held = slot >= 0 ? env.Slots[slot].O : Unset;
                Lambda lambda = held != Unset ? held as Lambda
                    : name == null ? null
                    : same && found != null ? found
                    : env.Scope.TryGet(name, out object outside) ? outside as Lambda : null;
                if (lambda == null) return Bail();
                if (!same || !ReferenceEquals(found, lambda)) Look(lambda, env.Run);
                int depth = env.Depth + 1;
                if (depth > interpreter.Options.MaxCallDepth || depth % StackCheckInterval == 0 && !RuntimeHelpers.TryEnsureSufficientExecutionStack()) return Bail();
                Pair pair = default;
                pair.A = args[0].Eval(ref env);
                if (args.Length > 1) pair.B = args[1].Eval(ref env);
                var inner = new NumberEnv
                {
                    Args = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref pair.A, args.Length),
                    Slots = values,
                    Scope = lambda.Closure,
                    Depth = depth,
                    Run = env.Run,
                };
                return body.Eval(ref inner);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private void Look(Lambda lambda, int now)
            {
                found = null;
                if (!ReferenceEquals(written, lambda.Node))
                {
                    written = lambda.Node;
                    var reads = new List<string>();
                    body = Prepare(lambda.Node, reads);
                    outer = reads.ToArray();
                    reaches = sets != null && reads.Exists(sets.Contains);
                }
                // A call that is timed is the usual way's to make.
                if (body == null || Timing.Timings.Recorder != null) throw NumberBail.Instance;
                // Not vetted as the loop started: nothing else may look in or set a variable while the run goes on.
                if (sets != null && (reaches || interpreter.HasSpawned || interpreter.Options.Debugger != null)) throw NumberBail.Instance;
                Cell[] read = values is { } kept && kept.Length == outer.Length ? kept : new Cell[outer.Length];
                for (int i = 0; i < outer.Length; i++)
                {
                    if (!lambda.Closure.TryGet(outer[i], out object value) || value is not double) throw NumberBail.Instance;
                    read[i].O = value;
                }
                values = read;
                run = now;
                calls = interpreter.ValueCalls;
                found = lambda;
            }

            private NumberNode Prepare(LambdaNode node, List<string> reads)
            {
                if (node.DotName != null || node.Parameters.Count != args.Length || node.Body is FunctionBlockNode) return null;
                var own = new string[args.Length];
                for (int i = 0; i < own.Length; i++)
                {
                    if (node.Parameters[i].Type != null || Array.IndexOf(own, node.Parameters[i].Name) >= 0) return null;
                    own[i] = node.Parameters[i].Name;
                }
                return Numbers(node.Body, own, reads);
            }

            // The value as numbers: a parameter is one of the numbers given, any other variable one the closure holds.
            private static NumberNode Numbers(ExprNode node, string[] own, List<string> reads)
            {
                switch (node)
                {
                    case LiteralNode { Kind: LiteralKind.Number, FenceTag: null } lit:
                        return (lit.Memo ??= WholeNumbers.ParseLiteral(lit.Value)) is double d ? new ConstantNumber(d) : null;
                    case VariableNode v:
                    {
                        int at = Array.IndexOf(own, v.Name);
                        if (at >= 0) return new ParameterNumber(at);
                        at = reads.IndexOf(v.Name);
                        if (at < 0)
                        {
                            at = reads.Count;
                            reads.Add(v.Name);
                        }
                        return new SlotNumber(at);
                    }
                    case BinaryNode bin when NumberOperator(bin.Operator) is int code && code != 0 && !Interpreter.MayBeCompound(bin):
                    {
                        NumberNode l = Numbers(bin.Left, own, reads), r = Numbers(bin.Right, own, reads);
                        return l == null || r == null ? null : OperatorOf(code, l, r);
                    }
                    default:
                        return null;
                }
            }
        }

        /// <summary>
        /// <c>@f(...)</c> of a script function whose body is numbers too, run straight into its typed body: the checks the
        /// call site makes (the name still finds it, it can still be called straight, each value is one its parameter
        /// takes as it is).
        /// </summary>
        private NumberNode TypedCall(CommandCallNode command, EvalContext ctx, Lex lex, int parameters)
        {
            string name = command.Name;
            int count = command.Arguments.Count;
            if (name.Contains('.') || lex.Region.Names.Contains(name) || count > MaxNumberArguments) return null;
            var args = new NumberNode[count];
            for (int i = 0; i < count; i++)
            {
                ArgumentNode a = command.Arguments[i];
                if (a.Name != null || a.Flag || a.Value == null || Interpreter.TextAsWritten(a.Value, name) != null) return null;
                args[i] = TypedNumber(a.Value, ctx, lex, parameters);
                if (args[i] == null) return null;
            }
            return new CallNumber(it, name, args, ctx, command);
        }

        internal sealed class CallNumber : NumberNode
        {
            private readonly Interpreter interpreter;
            private readonly string name;
            private readonly NumberNode[] args;
            private readonly NumberNode first, second;
            private readonly EvalContext ctx;
            private readonly CommandCallNode command;
            private Scope.FunctionSeen seen;
            // What the last call found, kept while the name still finds the same function and it can still be called straight.
            private UserFunction directFor;
            private UserFunction.DirectCall direct;
            private NumberCode body;

            public CallNumber(Interpreter interpreter, string name, NumberNode[] args, EvalContext ctx, CommandCallNode command)
            {
                this.interpreter = interpreter;
                this.name = name;
                this.args = args;
                first = args.Length > 0 ? Argument(args[0]) : null;
                second = args.Length > 1 ? Argument(args[1]) : null;
                this.ctx = ctx;
                this.command = command;
            }

            // Read an adjusted parameter without walking its addition or subtraction's two operands.
            // The original tree remains available to the native compiler.
            private static NumberNode Argument(NumberNode node) => node switch
            {
                AddNumber { left.Node: ParameterNumber p, right.Node: ConstantNumber c } => new OffsetArgument(p.Index, c.Value),
                SubtractNumber { left.Node: ParameterNumber p, right.Node: ConstantNumber c } => new OffsetArgument(p.Index, -c.Value),
                _ => node,
            };

            private sealed class OffsetArgument(int index, double offset) : NumberNode
            {
                public override double Eval(ref NumberEnv env)
                {
                    double value = env.Args[index] + offset;
                    return Math.Abs(value) < WholeNumbers.SafeLimit ? value : Bail();
                }
            }

            internal NumberCode RecursiveBody;

            internal NumberNode[] Args => args;

            internal string Name => name;

            /// <summary>
            /// What the name finds from <paramref name="scope"/>, as <see cref="Look"/> works it out, for the native tier:
            /// false when it isn't a function whose body is numbers too that can be called straight.
            /// </summary>
            internal bool Bind(Scope scope, out Scope.FunctionSeen at, out UserFunction function, out UserFunction.DirectCall way, out NumberCode code)
            {
                at = null;
                function = null;
                way = null;
                code = null;
                object target;
                try
                {
                    target = interpreter.ResolveUndotted(name, scope, ctx, command);
                }
                catch (Exception)
                {
                    return false;
                }
                if (target is not UserFunction found || scope.SeeFunction(name) is not { } seenAt || !ReferenceEquals(seenAt.Function, found)) return false;
                UserFunction.DirectCall direct = found.Direct(interpreter, args.Length);
                if (direct == null || !found.StillDirect(direct) || direct.Compiled.Block is not RegionBlock { NumberBody: { } body }) return false;
                at = seenAt;
                function = found;
                way = direct;
                code = body;
                return true;
            }

            // Up to two values kept side by side on the stack, so a call of one or two needs no stackalloc.
            private struct Pair
            {
                public double A, B;
            }

            // The function this call found in a run, and the scope it looked in (see NumberEnv.Run).
            private sealed record Checked_(int Run, Scope Scope, UserFunction Function, UserFunction.DirectCall Way, NumberCode Body, bool Recursive)
            {
                // Per run. A few calls to the same site need no table.
                private int visits;

                internal RepeatedCalls Start(Interpreter interpreter)
                {
                    if (visits < 0 || ++visits < 8) return null;
                    if (!interpreter.HasSpawned) return new RepeatedCalls();
                    visits = -1;
                    return null;
                }
            }

            private Checked_ last;

            public override double Eval(ref NumberEnv env)
            {
                Checked_ known = last;
                if (known is null || known.Run != env.Run || !ReferenceEquals(known.Scope, env.Scope)) known = Look(ref env);
                UserFunction function = known.Function;
                UserFunction.DirectCall way = known.Way;
                NumberCode body = known.Body;
                int depth = env.Depth + 1;
                // Too deep: the usual way says so. The stack is checked now and then: each typed call takes little of it.
                if (depth > interpreter.Options.MaxCallDepth || depth % StackCheckInterval == 0 && !RuntimeHelpers.TryEnsureSufficientExecutionStack()) return Bail();
                PlainKind[] kinds = way.Kinds;
                // Worked out before the callee's body runs: a value can call a function itself.
                double value;
                if (args.Length <= 2)
                {
                    Pair pair = default;
                    if (first != null) pair.A = Checked(first.Eval(ref env), kinds[0]);
                    if (second != null) pair.B = Checked(second.Eval(ref env), kinds[1]);
                    var inner = new NumberEnv
                    {
                        Args = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref pair.A, args.Length),
                        Scope = function.Closure,
                        Depth = depth,
                        Run = env.Run,
                    };
                    if (known.Recursive) inner.Repeats = env.Repeats ??= known.Start(interpreter);
                    value = inner.Repeats is { Inactive: false } reuse ? reuse.Eval(interpreter, body, ref inner) : body.Eval(ref inner);
                }
                else value = EvalMany(ref env, function, body, kinds, depth);
                PlainKind result = way.Result;
                return result is PlainKind.Any or PlainKind.Number || result == PlainKind.Int && IsWhole(value) ? value : Bail();
            }

            // Kept apart, so the usual call of one or two values doesn't pay for the stackalloc's guard.
            [MethodImpl(MethodImplOptions.NoInlining)]
            private double EvalMany(ref NumberEnv env, UserFunction function, NumberCode body, PlainKind[] kinds, int depth)
            {
                Span<double> values = stackalloc double[args.Length];
                for (int i = 0; i < values.Length; i++) values[i] = Checked(args[i].Eval(ref env), kinds[i]);
                var inner = new NumberEnv { Args = values, Scope = function.Closure, Depth = depth, Run = env.Run };
                return body.Eval(ref inner);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static double Checked(double x, PlainKind kind) =>
                kind is PlainKind.Number or PlainKind.Any || kind == PlainKind.Int && IsWhole(x) ? x : Bail();

            /// <summary>The checks of a call the first time it is made in a run: what the name finds, and whether it can be called straight.</summary>
            [MethodImpl(MethodImplOptions.NoInlining)]
            private Checked_ Look(ref NumberEnv env)
            {
                Scope scope = env.Scope;
                UserFunction function = seen is { } was ? scope.SeenFunction(name, was) : null;
                if (function == null) function = Find(scope);
                UserFunction.DirectCall way = direct;
                if (!ReferenceEquals(directFor, function) || !function.StillDirect(way)) way = Prepare(function);
                // Reaching it once in a run is enough: the trace keeps a set.
                Dependencies.DependencyTrace.Reached(function.Module, function.Element.Span.Start);
                bool repeats = ReferenceEquals(RecursiveBody, body) && ReferenceEquals(scope, function.Closure);
                return last = new Checked_(env.Run, scope, function, way, body, repeats);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private UserFunction.DirectCall Prepare(UserFunction function)
            {
                directFor = null;
                UserFunction.DirectCall way = function.Direct(interpreter, args.Length);
                if (way == null || !function.StillDirect(way) || way.Compiled.Block is not RegionBlock { NumberBody: { } code }) throw NumberBail.Instance;
                directFor = function;
                direct = way;
                body = code;
                return way;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private UserFunction Find(Scope scope)
            {
                object target;
                try
                {
                    target = interpreter.ResolveUndotted(name, scope, ctx, command);
                }
                catch (Exception)
                {
                    throw NumberBail.Instance;
                }
                if (target is not UserFunction found || scope.SeeFunction(name) is not { } at || !ReferenceEquals(at.Function, found)) throw NumberBail.Instance;
                seen = at;
                return found;
            }
        }

        /// <summary>Whether a number is one an <c>int</c> parameter takes as it is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsWhole(double x) => Math.Truncate(x) == x;

        #endregion
    }
}
