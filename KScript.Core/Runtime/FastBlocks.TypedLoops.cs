using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using KScript.Syntax;
using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    /// <summary>
    /// The typed tier for loops: a <c>for</c> over a range of numbers in a region, whose statements are compiled into
    /// typed nodes (see FastBlocks.Numbers) that read and write the region's cells straight: numbers stay unboxed,
    /// <c>$list[$i]</c> reads and writes the list in place, and nothing is called through a delegate or wrapped in a
    /// try for each statement.
    /// <para>
    /// Each statement keeps the first tier's compiled statement beside it. Everything a typed statement can fail on (a
    /// value that isn't a number, a sum past the safe whole numbers, a list the variable doesn't own yet, an index out of
    /// range) is found while it works out its values, before it changes anything, so it can hand that one statement to
    /// the first tier, which runs it as it always has, errors and their places included. A statement the typed tier
    /// doesn't know is always handed over. The loop itself, its counting and its scopes stay typed.
    /// </para>
    /// </summary>
    internal sealed partial class FastBlocks
    {
        /// <summary>For <see cref="TypedNumber"/>: the expression is in a loop, where variables are the region's cells.</summary>
        private const int InLoop = -1;

        /// <summary>KSCRIPT_NO_TYPED_LOOPS=1 keeps loops in the first tier, to compare the two.</summary>
        internal static readonly bool TypedLoops = Environment.GetEnvironmentVariable(EnvironmentVariables.NoTypedLoops) != "1";

        // Set while a statement is compiled for the first tier only (see LoopSteps).
        private bool firstTierOnly;

        // What a step tells the loop around it.
        private const int Go = 0, Break = 1, Continue = 2, Stop = 3;

        /// <summary>A statement in a typed loop: <see cref="Go"/>, <see cref="Break"/>, <see cref="Continue"/> or <see cref="Stop"/> (a signal is pending).</summary>
        internal abstract class LoopStep
        {
            public abstract int Run(ref NumberEnv env);
        }

        /// <summary>A statement the first tier runs, its signals turned into what the loop does next.</summary>
        private sealed class FirstTierStep(Statement statement) : LoopStep
        {
            public override int Run(ref NumberEnv env) => RunFirstTier(statement, ref env);
        }

        private static int RunFirstTier(Statement statement, ref NumberEnv env)
        {
            // A statement run the usual way may define a function or change what a call finds: a new run of typed code starts after it.
            env.Run = NewRun();
            try
            {
                statement(new Env(env.Scope, env.Slots), null);
            }
            catch (BreakSignal)
            {
                return Break;
            }
            catch (ContinueSignal)
            {
                return Continue;
            }
            if (Interpreter.Pending is not ControlSignal signal) return Go;
            if (signal is BreakSignal)
            {
                Interpreter.Pending = null;
                return Break;
            }
            if (signal is ContinueSignal)
            {
                Interpreter.Pending = null;
                return Continue;
            }
            return Stop;
        }

        /// <summary>A typed statement, and the first tier's for when it can't answer (see the class notes).</summary>
        private abstract class TypedStep(Statement fallback) : LoopStep
        {
            public sealed override int Run(ref NumberEnv env)
            {
                // A statement that keeps missing stays with the first tier: each miss costs a thrown exception.
                if (misses > NumberMissesAllowed) return RunFirstTier(fallback, ref env);
                try
                {
                    return Fast(ref env);
                }
                catch (NumberBail)
                {
                    misses++;
                    return RunFirstTier(fallback, ref env);
                }
            }

            /// <summary>The statement run typed: throws <see cref="NumberBail"/> only before it has changed anything.</summary>
            internal abstract int Fast(ref NumberEnv env);

            private int misses;
        }

        /// <summary>The steps of a loop or if body, an if with its elifs and else as one step (see IfChain); null when an elif or else has no if before it.</summary>
        private LoopStep[] LoopSteps(MarkupElement block, Lex lex)
        {
            List<MarkupElement> children = block.Children.OfType<MarkupElement>().ToList();
            // An elif or else with no if before it is the interpreter's to report.
            for (int i = 0; i < children.Count; i++)
                if (children[i].Name is "elif" or "else" && (i == 0 || children[i - 1].Name is not ("if" or "elif"))) return null;
            var steps = new List<LoopStep>(children.Count);
            for (int i = 0; i < children.Count; i++)
            {
                MarkupElement child = children[i];
                int after = i + 1;
                while (after < children.Count && children[after].Name is "elif" or "else") after++;
                if (child.Name == "if" && after > i + 1)
                {
                    // if, its elifs and its else are one step: what each found is handed to the next.
                    steps.Add(IfChain(children.GetRange(i, after - i), lex));
                    i = after - 1;
                    continue;
                }
                // The first tier's own, with no typed loop inside: its loops are typed here already.
                bool was = firstTierOnly;
                firstTierOnly = true;
                Statement first;
                try
                {
                    first = CompileStatement(child, lex);
                }
                finally
                {
                    firstTierOnly = was;
                }
                LoopStep typed = null;
                try
                {
                    typed = TypedStatement(child, lex, first);
                }
                catch (Exception)
                {
                    typed = null;
                }
                steps.Add(typed ?? new FirstTierStep(first));
            }
            return steps.ToArray();
        }

        /// <summary>
        /// <c>if</c> with its <c>elif</c>s and <c>else</c> as one step of a typed loop: typed when every test is, else
        /// the first tier's statements run in turn, each told what the one before found.
        /// </summary>
        private LoopStep IfChain(List<MarkupElement> chain, Lex lex)
        {
            var firsts = new Statement[chain.Count];
            bool was = firstTierOnly;
            firstTierOnly = true;
            try
            {
                for (int i = 0; i < firsts.Length; i++) firsts[i] = CompileStatement(chain[i], lex);
            }
            finally
            {
                firstTierOnly = was;
            }
            // The statements from one of them on, as RunStatements runs them: before it, no test was true.
            var rest = new Statement[firsts.Length];
            for (int from = 0; from < rest.Length; from++)
            {
                int start = from;
                rest[from] = (env, _) =>
                {
                    bool? found = start == 0 ? null : false;
                    for (int i = start; i < firsts.Length && Interpreter.Pending == null; i++) found = firsts[i](env, found);
                    return null;
                };
            }
            try
            {
                var tests = new TestNode[chain.Count];
                var bodies = new LoopStep[chain.Count][];
                var own = new int[chain.Count][];
                for (int i = 0; i < chain.Count; i++)
                {
                    MarkupElement e = chain[i];
                    ElementDefinition def = it.ResolveElement(module, e);
                    if (def.Handler == null || def.Package is not CorePackage) return new FirstTierStep(rest[0]);
                    if (e.Name != "else")
                    {
                        (ExprNode node, EvalContext ctx) = NumberAttribute(e, "test");
                        tests[i] = node == null ? null : TypedTest(node, ctx, lex, InLoop);
                        if (tests[i] == null) return new FirstTierStep(rest[0]);
                    }
                    else if (i != chain.Count - 1) return new FirstTierStep(rest[0]);
                    Lex inner = lex.Child(e);
                    bodies[i] = inner == null ? null : LoopSteps(e, inner);
                    if (bodies[i] == null) return new FirstTierStep(rest[0]);
                    own[i] = inner.Own;
                }
                return new IfChainStep(it, module, chain.ToArray(), tests, bodies, own, rest);
            }
            catch (Exception)
            {
                return new FirstTierStep(rest[0]);
            }
        }

        /// <summary>
        /// A typed if/elif/else chain. Each test is asked in turn and counts its statement's step, as the first tier
        /// counts it; a test that can't answer typed hands the chain to the first tier from that statement on, the
        /// ones before it having found nothing. The statements after the one that ran count their steps too.
        /// </summary>
        private sealed class IfChainStep(Interpreter interpreter, Module module, MarkupElement[] elements, TestNode[] tests,
            LoopStep[][] bodies, int[][] own, Statement[] rest) : LoopStep
        {
            private int misses;
            // Each test read in place where it is a comparison of numbers (see Comparison); a null test is the else.
            private readonly Comparison[] quick = Array.ConvertAll(tests, test => test == null ? default : new Comparison(test));
            // Whether no test calls anything (see Comparison.ReadsOnly), so the chain's steps can be counted together.
            private readonly bool readsOnly = Array.TrueForAll(tests, test => test == null || new Comparison(test).ReadsOnly);
            // For each statement, its body when that is the one sum NumberSetStep.TryAdd works out.
            private readonly NumberSetStep[] sums = Array.ConvertAll(bodies, body => body is [NumberSetStep sum] ? sum : null);

            public override int Run(ref NumberEnv env)
            {
                int at = 0;
                if (misses <= NumberMissesAllowed)
                {
                    int count = elements.Length;
                    if (readsOnly && interpreter.steps + count + 1 < interpreter.stepStop)
                    {
                        // No check falls due in the chain, nor at a sum that is all the body of the statement that
                        // runs, and no test looks at the count: the steps are counted together, as many as one by one.
                        try
                        {
                            for (; at < tests.Length; at++)
                                if (tests[at] == null || quick[at].Eval(ref env)) break;
                        }
                        catch (NumberBail)
                        {
                            interpreter.steps += at;
                            misses++;
                            return RunFirstTier(rest[at], ref env);
                        }
                        if (at == tests.Length)
                        {
                            interpreter.steps += count;
                            return Go;
                        }
                        if (own[at].Length == 0 && sums[at] is { } sum && sum.TryAdd(ref env, counted: false))
                        {
                            interpreter.steps += count + 1;
                            return Go;
                        }
                        interpreter.steps += at + 1;
                    }
                    else
                    {
                        try
                        {
                            for (; at < tests.Length; at++)
                            {
                                // A null test is the else. The test first: when it can't answer, nothing of this statement has happened.
                                bool ok = tests[at] == null || quick[at].Eval(ref env);
                                Step(interpreter, module, elements[at]);
                                if (ok) break;
                            }
                        }
                        catch (NumberBail)
                        {
                            misses++;
                            return RunFirstTier(rest[at], ref env);
                        }
                        if (at == tests.Length) return Go;
                    }
                    if (own[at].Length != 0) Reset(env.Slots, own[at]);
                    int done = RunSteps(bodies[at], ref env);
                    if (done != Go) return done;
                    // The statements after the one that ran, counted together when no check falls due among them.
                    int after = elements.Length - at - 1;
                    if (after > 0)
                    {
                        if (interpreter.steps + after < interpreter.stepStop) interpreter.steps += after;
                        else for (int i = at + 1; i < elements.Length; i++) Step(interpreter, module, elements[i]);
                    }
                    return Go;
                }
                return RunFirstTier(rest[0], ref env);
            }
        }

        private LoopStep TypedStatement(MarkupElement e, Lex lex, Statement first)
        {
            ElementDefinition def = it.ResolveElement(module, e);
            if (def.Handler == null || def.Package is not CorePackage) return null;
            switch (e.Name)
            {
                case "break":
                    return new LeaveStep(it, module, e, Break);
                case "continue":
                    return new LeaveStep(it, module, e, Continue);
                case "if":
                {
                    (ExprNode node, EvalContext ctx) = NumberAttribute(e, "test");
                    TestNode test = node == null ? null : TypedTest(node, ctx, lex, InLoop);
                    Lex inner = lex.Child(e);
                    if (test == null || inner == null) return null;
                    LoopStep[] body = LoopSteps(e, inner);
                    return body == null ? null : new IfLoopStep(first, it, module, e, test, body, inner.Own);
                }
                case "for":
                    return TypedFor(e, def, lex, first);
                case "while":
                    return TypedWhile(e, lex, first);
                case "do":
                    return TypedAssignment(e, lex, first);
                default:
                    return null;
            }
        }

        private sealed class LeaveStep(Interpreter interpreter, Module module, MarkupElement element, int code) : LoopStep
        {
            public int Code => code;

            public override int Run(ref NumberEnv env)
            {
                Step(interpreter, module, element);
                return code;
            }
        }

        private sealed class IfLoopStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, TestNode test,
            LoopStep[] body, int[] own) : TypedStep(fallback)
        {
            internal LoopStep[] Body => body;

            internal int FlagList(int loopSlot)
            {
                if (own.Length != 0 || body is not [LeaveStep { Code: Continue }] || test is not ItemTest flag) return -1;
                TypedItem item = flag.Item;
                return item.Index is SlotNumber index && index.Slot == loopSlot && item.Slot != loopSlot ? item.Slot : -1;
            }

            private readonly Comparison quick = new(test);

            internal override int Fast(ref NumberEnv env)
            {
                bool ok = quick.Eval(ref env);
                Step(interpreter, module, element);
                if (!ok) return Go;
                if (own.Length != 0) Reset(env.Slots, own);
                return RunSteps(body, ref env);
            }
        }

        /// <summary>
        /// <c>while test</c> whose test is worked out typed (a comparison of numbers, a list's flag), with its body's
        /// statements typed where they can be: null for any other loop, which stays with the first tier.
        /// </summary>
        private TypedWhileStep TypedWhile(MarkupElement e, Lex lex, Statement first)
        {
            if (!TypedLoops) return null;
            (ExprNode node, EvalContext ctx) = NumberAttribute(e, "test");
            TestNode test = node == null ? null : TypedTest(node, ctx, lex, InLoop);
            Lex inner = lex.Child(e);
            if (test == null || inner == null) return null;
            LoopStep[] body = LoopSteps(e, inner);
            return body == null ? null : new TypedWhileStep(first, it, module, e, test, body, inner.Own);
        }

        /// <summary>
        /// A typed <c>while</c>. The loop keeps nothing of its own between turns, so when the test can't be answered
        /// typed (it throws before anything changes) the first tier's loop takes over from that turn as if it had
        /// run every turn before it.
        /// </summary>
        private sealed class TypedWhileStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, TestNode test,
            LoopStep[] body, int[] own) : TypedStep(fallback)
        {
            private int misses;
            private readonly Comparison quick = new(test);

            /// <summary>The loop as a statement of the first tier, which has counted the statement's step (see Guarded).</summary>
            public bool? RunStatement(Env env, Statement first, bool? chain)
            {
                if (misses > NumberMissesAllowed) return first(env, chain);
                var typed = new NumberEnv { Slots = env.Slots, Scope = env.Scope, Depth = interpreter.CurrentDepth, Run = NewRun() };
                try
                {
                    Turns(ref typed);
                    return null;
                }
                catch (NumberBail)
                {
                    misses++;
                    return first(env, chain);
                }
            }

            internal override int Fast(ref NumberEnv env)
            {
                // As a statement of a typed loop it counts its own step; as a statement of the first tier, Guarded counts it.
                return Turns(ref env, countStatement: true);
            }

            private int Turns(ref NumberEnv env, bool countStatement = false)
            {
                Cell[] slots = env.Slots;
                while (true)
                {
                    // The test first: when it can't answer, the first tier's turn counts this step and asks again.
                    bool ok = quick.Eval(ref env);
                    if (countStatement)
                    {
                        // Counted once the first test has answered: a loop handed back before then has counted nothing.
                        Step(interpreter, module, element);
                        countStatement = false;
                    }
                    Step(interpreter, module, element);
                    if (!ok) return Go;
                    if (own.Length != 0) Reset(slots, own);
                    int done = RunSteps(body, ref env);
                    if (done == Go || done == Continue) continue;
                    return done == Break ? Go : Stop;
                }
            }
        }

        private static int RunSteps(LoopStep[] steps, ref NumberEnv env)
        {
            for (int i = 0; i < steps.Length; i++)
            {
                LoopStep step = steps[i];
                // $total += n on numbers, the commonest step of all, with no call (see NumberSetStep.TryAdd).
                if (step is NumberSetStep sum && sum.TryAdd(ref env)) continue;
                int done = step.Run(ref env);
                if (done != Go) return done;
            }
            return Go;
        }

        #region Assignments

        /// <summary><c>$x = n</c>, <c>$x += n</c> and the like on a number, and <c>$list[$i] = v</c>; null for anything else.</summary>
        private LoopStep TypedAssignment(MarkupElement e, Lex lex, Statement first)
        {
            DecodedText content = it.ContentOf(module, e);
            if (content == null) return null;
            ParseResult parsed = it.GetParse(module, content, Interpreter.ParseMode.Statements);
            if (parsed.Nodes.Count != 1 || parsed.Nodes[0] is not AssignmentNode node) return null;
            var ctx = new EvalContext(module, content);
            if (node.Target is IndexNode index && node.Operator == "=")
            {
                // $x[$key] = v sets a list's item or a map's value: whichever x holds when the loop runs.
                TypedStep item = TypedItemSet(e, node, index, ctx, lex, first), map = TypedMapSet(e, node, index, ctx, lex, first);
                return item != null && map != null ? new ItemOrMapSetStep(first, item, map, ((ItemSetStep)item).Slot) : item ?? map;
            }
            if (node.Target is not VariableNode) return null;
            if (node.Operator == "+=" && node.Value is ListNode { Items.Count: 1 } single && lex.Candidates(node.Name) is { Length: > 0 } lists)
            {
                // $list += [item]: the item added in place, as RegionAssignment adds it.
                ExprNode source = single.Items[0];
                ItemValue item = source is MapNode literal ? TypedRow(literal, ctx, lex) : TypedItemValue(source, ctx, lex);
                int typed = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(node.Name, out int lent) ? lent : -1;
                return item == null ? null : new AppendStep(first, it, module, e, lists, typed, item);
            }
            // $text += "word{ $i } ": the piece added to the text the variable keeps to itself (see ScopeVariables.OwnedText).
            if (node.Operator == "+=" && TypedText(node.Value, ctx, lex) is TextNode piece && lex.Candidates(node.Name) is { Length: > 0 } texts)
            {
                int lentAt = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(node.Name, out int lent) ? lent : -1;
                bool pure = node.Value.DescendantsAndSelf().All(n => n is LiteralNode or VariableNode or BinaryNode);
                var append = new TextAppendStep(first, it, module, e, texts, piece, lentAt, pure);
                // $total += $i reads as a piece of text too: which it is depends on what the variable holds.
                return TypedNumberAssignment(e, node, ctx, lex, first) is NumberSetStep sum ? new NumberOrTextStep(first, sum, append, texts) : append;
            }
            // $key = "k{ $i }": a declaration of the block's own, as AssignOutside makes it, or a variable of the region.
            return TypedValueAssignment(e, node, ctx, lex, first);
            // As the first tier: =, and the two-letter operators that work out a number (+=, -=, *=, /=, %=).
        }

        private LoopStep TypedNumberAssignment(MarkupElement e, AssignmentNode node, EvalContext ctx, Lex lex, Statement first)
        {
            string op = node.Operator;
            int code = op == "=" ? 0 : op.Length == 2 && op[1] == '=' ? NumberOperator(op[..1]) : 0;
            if (code == 0 && op != "=") return null;
            int[] candidates = lex.Candidates(node.Name);
            if (op == "+=" && SplitColumn(node.Value, ctx) is { } column && column.Variable != node.Name
                && lex.Slots.TryGetValue(column.Variable, out int lineSlot))
                return new FieldTotalStep(first, it, module, e, string.Intern(node.Name), candidates, lineSlot, null, column);
            if (op == "+=" && node.Value is MemberNode { Target: VariableNode row, Name: not null } field
                && row.Name != node.Name && lex.Slots.TryGetValue(row.Name, out int rowSlot))
                return new FieldTotalStep(first, it, module, e, string.Intern(node.Name), candidates, rowSlot, string.Intern(field.Name));
            if (candidates.Length == 0) return null;
            NumberNode value = TypedNumber(node.Value, ctx, lex, InLoop);
            int declared = module.IsCode && op == "=" && lex.Slots.TryGetValue(node.Name, out int own) ? own : -1;
            return value == null ? null : new NumberSetStep(first, it, module, e, candidates, code, value, declared, string.Intern(node.Name));
        }

        private LoopStep TypedValueAssignment(MarkupElement e, AssignmentNode node, EvalContext ctx, Lex lex, Statement first)
        {
            int declares = module.IsCode && node.Operator == "=" && lex.Slots.TryGetValue(node.Name, out int mine) ? mine : -1;
            if (node.Operator == "=" && TypedText(node.Value, ctx, lex) is TextNode text)
            {
                int[] holders = lex.Candidates(node.Name);
                // A variable the loop borrowed with a declared type goes back to its scope the usual way (see RegionAssignment).
                int typedFact = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(node.Name, out int at) ? at : -1;
                return holders.Length > 0 ? new TextSetStep(first, it, module, e, holders, declares, string.Intern(node.Name), text, typedFact) : null;
            }
            return TypedNumberAssignment(e, node, ctx, lex, first);
        }

        /// <summary>As the first tier's number assignment (see RegionAssignment).</summary>
        private sealed class NumberSetStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, int[] slots, int code,
            NumberNode value, int declares, string name) : TypedStep(fallback)
        {
            private readonly int only = slots.Length == 1 ? slots[0] : -1;

            // What the native tier reads (see FastBlocks.Native): the one cell set, = (0) or += (1), and the value.
            internal int Only => only;

            internal int Code => code;

            internal NumberNode Value => value;

            internal Interpreter Interpreter => interpreter;

            internal Module Module => module;

            internal MarkupElement Element => element;

            // For a core string ->count(), accumulate lengths until a different type or a large
            // integer requires regular dispatch. Leave the exact prefix committed for the next step check.
            internal int AddStringLengths(IReadOnlyList<object> items, int loopSlot, ref NumberEnv env)
            {
                if (code != 1 || only < 0 || only == loopSlot || value is not CountNumber count || !count.CountsStrings(loopSlot)) return 0;
                Cell[] cells = env.Slots;
                ref Cell sumCell = ref cells[only];
                if (sumCell.O != Number && sumCell.O is not double) return 0;
                double sum = sumCell.O == Number ? sumCell.D : (double)sumCell.O;
                int i = 0;
                while (i < items.Count)
                {
                    long available = interpreter.stepStop - interpreter.steps - 1;
                    bool check = available <= 0;
                    int end = i + (int)Math.Min(check ? 1 : available, items.Count - i);
                    int before = i;
                    while (i < end && items[i] is string text)
                    {
                        double next = sum + text.Length;
                        if (!(Math.Abs(next) < WholeNumbers.SafeLimit)) break;
                        if (check)
                        {
                            cells[loopSlot].O = text;
                            Step(interpreter, module, element);
                        }
                        sum = next;
                        i++;
                    }
                    if (i == before) break;
                    if (!check) interpreter.steps += i - before;
                    cells[loopSlot].O = items[i - 1];
                    sumCell.O = Number;
                    sumCell.D = sum;
                    if (i < end) break;
                }
                return i;
            }

            // The value read in place where it is a cell or a number written in the script (see Operand).
            private readonly Operand operand = new(value);
            // For TryAdd: 1 when the value is a number written in the script, 2 when it is a cell, 0 for any other.
            private readonly byte adds = slots.Length != 1 || code != 1 ? (byte)0 : value is ConstantNumber ? (byte)1 : value is SlotNumber ? (byte)2 : (byte)0;
            private readonly double constant = value is ConstantNumber number ? number.Value : 0;
            private readonly int from = value is SlotNumber read ? read.Slot : -1;

            /// <summary>
            /// <c>$total += n</c> where the variable's cell holds a number and n is a number written in the script or
            /// another such cell: what <see cref="Fast"/> does then, worked out here. False, with nothing changed or
            /// counted, for anything else (a sum past the safe whole numbers and a step that falls due for a check
            /// included), which <see cref="TypedStep.Run"/> then takes.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool TryAdd(ref NumberEnv env, bool counted = true)
            {
                if (adds == 0) return false;
                Cell[] cells = env.Slots;
                ref Cell sum = ref cells[only];
                if (sum.O != Number) return false;
                double by = constant;
                if (adds == 2)
                {
                    ref Cell other = ref cells[from];
                    if (other.O != Number) return false;
                    by = other.D;
                }
                double added = sum.D + by;
                // Not counted for a caller that counts the step itself, having seen that no check falls due at it.
                if (!(Math.Abs(added) < WholeNumbers.SafeLimit) || counted && !interpreter.StepQuick()) return false;
                sum.D = added;
                return true;
            }

            internal override int Fast(ref NumberEnv env)
            {
                double by = operand.Eval(ref env);
                if (code == 1 && only >= 0)
                {
                    // $total += n on a number already: the commonest step of all.
                    ref Cell sum = ref env.Slots[only];
                    if (sum.O == Number)
                    {
                        double added = sum.D + by;
                        if (!(Math.Abs(added) < WholeNumbers.SafeLimit)) Bail();
                        Step(interpreter, module, element);
                        sum.D = added;
                        return Go;
                    }
                }
                int slot = only >= 0 ? only : Holder(slots, env.Slots);
                ref Cell cell = ref env.Slots[slot];
                object held = cell.O;
                // Not set yet: a new variable of this block, unless the scope has one of the name (see AssignOutside).
                if (held == Unset && (code != 0 || declares != slot || env.Scope.Has(name))) return (int)Bail();
                double result;
                if (code == 0) result = by;
                else
                {
                    double x = held == Number ? cell.D : held is double d ? d : Bail();
                    if (code == 1)
                    {
                        result = x + by;
                        if (!(Math.Abs(result) < WholeNumbers.SafeLimit)) Bail();
                    }
                    else if (!NumberOp(code, x, by, out result)) Bail();
                }
                Step(interpreter, module, element);
                // The mark is written only when it isn't there already: every write of a reference pays for the
                // collector's barrier.
                if (held != Number) cell.O = Number;
                cell.D = result;
                return Go;
            }
        }

        /// <summary><c>$x += $y</c>, a sum when x holds a number and text added to text when it doesn't.</summary>
        private sealed class NumberOrTextStep(Statement fallback, TypedStep number, TypedStep text, int[] slots) : TypedStep(fallback)
        {
            internal override int Fast(ref NumberEnv env)
            {
                Cell[] cells = env.Slots;
                foreach (int slot in slots)
                {
                    object held = cells[slot].O;
                    if (held == Unset) continue;
                    return held == Number || held is double ? number.Fast(ref env) : text.Fast(ref env);
                }
                return text.Fast(ref env);
            }
        }

        private sealed class ItemOrMapSetStep(Statement fallback, TypedStep item, TypedStep map, int slot) : TypedStep(fallback)
        {
            internal TypedStep MapStep => map;

            internal override int Fast(ref NumberEnv env) =>
                env.Slots[slot].O is ScriptMap ? map.Fast(ref env) : item.Fast(ref env);
        }

        /// <summary><c>$list[$i] = v</c> on a list of the region that its variable owns (see Ownership), at an index it has.</summary>
        private TypedStep TypedItemSet(MarkupElement e, AssignmentNode node, IndexNode index, EvalContext ctx, Lex lex, Statement first)
        {
            if (index.Target is not VariableNode list || node.Value == null) return null;
            int[] candidates = lex.Candidates(list.Name);
            if (candidates.Length != 1) return null;
            // A variable the loop borrowed may be const or typed: what its Lent says. Any other that isn't the region's own is the scope's.
            int fact = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(list.Name, out int at) ? at : -1;
            bool local = lex.Region.Borrowed?.Contains(list.Name) != true;
            if (!local && fact < 0) return null;
            NumberNode key = TypedNumber(index.Index, ctx, lex, InLoop);
            if (key == null) return null;
            ItemValue value = TypedItemValue(node.Value, ctx, lex);
            if (value == null) return null;
            return new ItemSetStep(first, it, module, e, candidates[0], fact, key, value);
        }

        /// <summary>A value an item is set to: one worked out before (true, false), or a number.</summary>
        private sealed record ItemValue(object Constant, NumberNode Number, TextNode Text = null, bool PlainArithmetic = false, RowFields Row = null)
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Eval(ref NumberEnv env)
            {
                if (Constant != null) return Constant;
                if (Number != null) return Boxes.Of(Number.Eval(ref env));
                return Text != null ? Text.Eval(ref env) : Row.Make(ref env);
            }
        }

        private ItemValue TypedItemValue(ExprNode node, EvalContext ctx, Lex lex) => node switch
        {
            LiteralNode { Kind: LiteralKind.Bool } flag => new ItemValue(flag.Value == "true" ? Boxes.True : Boxes.False, null),
            // "{ $i },line { $i }": text written in the script, filled in with numbers.
            LiteralNode { Kind: LiteralKind.String, FenceTag: null } text => TypedText(text, ctx, lex) switch
            {
                ConstantText constant => new ItemValue(constant.Text, null),
                TextNode filled => new ItemValue(null, null, filled),
                null => null,
            },
            _ => TypedNumber(node, ctx, lex, InLoop) switch
            {
                ConstantNumber c => new ItemValue(Boxes.Of(c.Value), null),
                NumberNode number => new ItemValue(null, number, PlainArithmetic: node.DescendantsAndSelf().All(n => n is BinaryNode or VariableNode or LiteralNode)),
                _ => null,
            },
        };

        private sealed class RowFields(string[] names, ItemValue[] fields, bool listLiterals)
        {
            public ScriptMap Make(ref NumberEnv env)
            {
                var values = new object[fields.Length];
                for (int i = 0; i < fields.Length; i++) values[i] = fields[i].Eval(ref env);
                return ScriptMap.WithSharedNames(names, values, listLiterals);
            }
        }

        // A row of scalars can be built directly from the loop's cells. A field that could run user code
        // stays on the usual path, where falling back after a later field never repeats its effects.
        private ItemValue TypedRow(MapNode map, EvalContext ctx, Lex lex)
        {
            if (map.Entries.Count == 0) return null;
            var names = new string[map.Entries.Count];
            var fields = new ItemValue[names.Length];
            bool listLiterals = false;
            for (int i = 0; i < fields.Length; i++)
            {
                MapEntryNode field = map.Entries[i];
                if (field.Key == null || field.KeyExpr != null) return null;
                names[i] = string.Intern(field.Key);
                if (LiteralListField(field.Value, ctx, lex) is { } list)
                {
                    fields[i] = new ItemValue(list, null);
                    listLiterals = true;
                    continue;
                }
                if (!field.Value.DescendantsAndSelf().All(n => n is LiteralNode or VariableNode or BinaryNode or UnaryNode)) return null;
                fields[i] = TypedItemValue(field.Value, ctx, lex);
                if (fields[i] == null) return null;
            }
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) return null;
            return new ItemValue(null, null, Row: new RowFields(names, fields, listLiterals));
        }

        // A loop consisting of a single write can count its steps together up to (but excluding) the next check.
        // The caller has set the loop variable for the first write, in case that statement reaches a limit.
        private static int CountTurns(Interpreter interpreter, Module module, MarkupElement element, int remaining)
        {
            Step(interpreter, module, element);
            int more = (int)Math.Clamp(interpreter.stepStop - interpreter.steps - 1, 0L, remaining - 1L);
            interpreter.steps += more;
            return 1 + more;
        }

        private sealed class AppendStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, int[] slots, int fact,
            ItemValue value) : TypedStep(fallback)
        {
            internal override int Fast(ref NumberEnv env)
            {
                object x = value.Eval(ref env);
                Cell[] cells = env.Slots;
                int slot = Holder(slots, cells);
                object held = cells[slot].O;
                // As RegionAssignment: a borrowed typed list takes only what it holds already.
                if (fact >= 0 && (cells[fact].O is not Lent lent || lent.Const || lent.Type is string type && !fits.Fits(type, x, module)))
                    return (int)Bail();
                List<object> list = held switch
                {
                    ScopeVariables.OwnedList { Shared: false } owned => owned.List,
                    WritableList own when ReferenceEquals(own.Owner, Ownership.Variable) => own,
                    _ => null,
                };
                if (list != null)
                {
                    if (list.Count >= Interpreter.MaxJoinedItems) return (int)Bail();
                    Step(interpreter, module, element);
                    list.Add(x);
                    return Go;
                }
                // The first += on a list the variable shares: a copy it then owns, as + would make.
                if (held is not (ScopeVariables.OwnedList or List<object>)) return (int)Bail();
                List<object> current = held as List<object> ?? ((ScopeVariables.OwnedList)held).List;
                if (!Ownership.IsPlainList(current) || current.Count >= Interpreter.MaxJoinedItems) return (int)Bail();
                Step(interpreter, module, element);
                cells[slot].O = ScopeVariables.Appended(held, new List<object>(1) { x });
                return Go;
            }

            private readonly ListItemCheck fits = new();

            /// <summary>
            /// The turns of a loop whose body is this statement alone, from <paramref name="start"/>, once the list is the
            /// variable's own: what Fast checks of the variable, checked once, then each turn's value, step and item. The
            /// turn it stopped at; the loop goes on from there the usual way.
            /// </summary>
            internal int Turns(ref NumberEnv env, int loopSlot, double first, double every, int start, int total)
            {
                Cell[] cells = env.Slots;
                int slot;
                try
                {
                    slot = Holder(slots, cells);
                }
                catch (NumberBail)
                {
                    return start;
                }
                object held = cells[slot].O;
                ScopeVariables.OwnedList owned = held as ScopeVariables.OwnedList;
                List<object> list = held switch
                {
                    ScopeVariables.OwnedList { Shared: false } => owned.List,
                    WritableList own when ReferenceEquals(own.Owner, Ownership.Variable) => own,
                    _ => null,
                };
                if (list == null || slot == loopSlot) return start;
                object lent = null;
                string type = null;
                if (fact >= 0)
                {
                    if (cells[fact].O is not Lent { Const: false } borrowed) return start;
                    lent = borrowed;
                    type = borrowed.Type;
                }
                int capacity = (int)Math.Min((long)list.Count + total - start, Interpreter.MaxJoinedItems);
                var target = new AppendTarget(slot, held, owned, list, capacity, type);
                object repeated = value.Constant;
                // Within these bounds each range value is an exact whole number. Checking an int[] once per batch
                // therefore covers every append, including ranges running backwards.
                double last = first + (total - 1) * every;
                bool wholeRange = value.Number is SlotNumber number && number.Slot == loopSlot
                    && first == (int)first && every == (int)every && last == (int)last;
                var range = new AppendRange(loopSlot, first, every, last, start, total);
                if (TryPackNumbers(ref env, cells, target, range, repeated, wholeRange) is int done) return done;
                if (value.Text is FilledText filled && filled.OnlyUses(loopSlot) && first == (int)first && every == (int)every
                    && last == (int)last && (type == null || type == "string[]" && TypeDefaults.NoneNow(module)))
                {
                    return FilledTurns(cells, target, range, filled);
                }
                if (capacity > list.Capacity) MemoryGuard.Before((long)capacity * IntPtr.Size);
                list.EnsureCapacity(capacity);
                if (repeated != null || wholeRange)
                {
                    return RepeatedTurns(cells, target, range, repeated, wholeRange);
                }
                return EvaluatedTurns(ref env, cells, target, range, lent);
            }

            private readonly record struct AppendTarget(int Slot, object Held, ScopeVariables.OwnedList Owned,
                List<object> List, int Capacity, string Type);

            private readonly record struct AppendRange(int LoopSlot, double First, double Every, double Last, int Start, int Total);

            private int? TryPackNumbers(ref NumberEnv env, Cell[] cells, in AppendTarget target, in AppendRange range, object repeated, bool wholeRange)
            {
                var (slot, _, owned, list, capacity, type) = target;
                var (loopSlot, first, every, _, start, total) = range;
                // The first scalar append made a private holder. Build the remaining numeric values in a fresh
                // buffer, so even a reference handed out before this loop can never see its writes.
                if (owned != null && total - start >= 64 && list.Count <= 1 && (list.Count == 0 || list[0] is double)
                    && (repeated is double || value.PlainArithmetic))
                {
                    MemoryGuard.Before((long)capacity * sizeof(double));
                    var numbers = new NumericList(capacity);
                    if (list.Count == 1) numbers.Add((double)list[0]);
                    cells[slot].O = new ScopeVariables.OwnedList(numbers);
                    return NumberTurns(ref env, numbers, loopSlot, first, every, start, total, wholeRange, type);
                }
                return null;
            }

            private int FilledTurns(Cell[] cells, in AppendTarget target, in AppendRange range, FilledText filled)
            {
                var (slot, held, owned, list, capacity, type) = target;
                var (loopSlot, first, every, last, start, total) = range;
                int i = start;
                ref Cell index = ref cells[loopSlot];
                bool compact = total - start >= 64 && owned != null && list.Count <= 1 && (list.Count == 0 || list[0] is string)
                    && !interpreter.HasSpawned && interpreter.Options.Debugger == null;
                if (!compact)
                {
                    if (capacity > list.Capacity) MemoryGuard.Before((long)capacity * IntPtr.Size);
                    list.EnsureCapacity(capacity);
                }
                Span<char> buffer = stackalloc char[128];
                index.O = Number;
                try
                {
                    for (; i < total;)
                    {
                        int used = list.Count + (compact ? i - start : 0);
                        int remaining = Math.Min(total - i, Interpreter.MaxJoinedItems - used);
                        if (remaining == 0 || owned is { Shared: true } || held is WritableList w && !ReferenceEquals(w.Owner, Ownership.Variable)
                            || type != null && !TypeDefaults.NoneNow(module)) return i;
                        index.D = first + i * every;
                        int count = CountTurns(interpreter, module, element, remaining);
                        if (!compact)
                            for (int j = 0; j < count; j++) list.Add(filled.Format((int)(first + (i + j) * every), buffer));
                        i += count;
                    }
                    index.D = last;
                    return i;
                }
                finally
                {
                    // An interrupted range still publishes exactly the iterations that completed.
                    if (compact && i > start)
                        cells[slot].O = new ScopeVariables.OwnedList(filled.Range(list.Count == 0 ? null : (string)list[0],
                            (int)(first + start * every), (int)every, i - start));
                }
            }

            private int RepeatedTurns(Cell[] cells, in AppendTarget target, in AppendRange range, object repeated, bool wholeRange)
            {
                var (_, held, owned, list, _, type) = target;
                var (loopSlot, first, every, _, i, total) = range;
                ref Cell cell = ref cells[loopSlot];
                cell.O = Number;
                object sample = repeated ?? Boxes.Of(first);
                while (i < total)
                {
                    int remaining = Math.Min(total - i, Interpreter.MaxJoinedItems - list.Count);
                    if (remaining == 0 || owned is { Shared: true } || held is WritableList w && !ReferenceEquals(w.Owner, Ownership.Variable)
                        || type != null && (!TypeDefaults.NoneNow(module) || !Scope.AlreadyItem(type, sample))) return i;
                    cell.D = first + i * every;
                    int count = CountTurns(interpreter, module, element, remaining);
                    int oldCount = list.Count;
                    CollectionsMarshal.SetCount(list, oldCount + count);
                    Span<object> added = CollectionsMarshal.AsSpan(list).Slice(oldCount, count);
                    if (wholeRange)
                    {
                        for (int j = 0; j < count; j++) added[j] = Boxes.Of(first + (i + j) * every);
                    }
                    else added.Fill(repeated);
                    i += count;
                }
                cell.D = first + (i - 1) * every;
                return i;
            }

            private int EvaluatedTurns(ref NumberEnv env, Cell[] cells, in AppendTarget target, in AppendRange range, object lent)
            {
                var (slot, held, owned, list, _, type) = target;
                var (loopSlot, first, every, _, i, total) = range;
                try
                {
                    for (; i < total; i++)
                    {
                        ref Cell cell = ref cells[loopSlot];
                        if (cell.O != Number) cell.O = Number;
                        cell.D = first + i * every;
                        object x = value.Eval(ref env);
                        // A value that calls a function may have changed what the variables hold: the usual way then.
                        if (!ReferenceEquals(cells[slot].O, held) || owned is { Shared: true } || lent != null && !ReferenceEquals(cells[fact].O, lent))
                            return i;
                        if (type != null && !fits.Fits(type, x, module) || list.Count >= Interpreter.MaxJoinedItems) return i;
                        Step(interpreter, module, element);
                        list.Add(x);
                    }
                }
                catch (NumberBail)
                {
                    // Thrown before the turn changed anything: the usual way runs it again.
                    return i;
                }
                return total;
            }

            private int NumberTurns(ref NumberEnv env, NumericList numbers, int loopSlot, double first, double every,
                int start, int total, bool wholeRange, string type)
            {
                ref Cell cell = ref env.Slots[loopSlot];
                cell.O = Number;
                int i = start;
                try
                {
                    while (i < total && numbers.Remaining > 0)
                    {
                        cell.D = first + i * every;
                        if (!wholeRange && value.Constant == null)
                        {
                            // Arithmetic may overflow or give a number the list's declared type won't take.
                            // The ordinary statement runs that item again, after the completed prefix.
                            double item = value.Number.Eval(ref env);
                            if (type != null && !fits.Fits(type, Boxes.Of(item), module)) return i;
                            Step(interpreter, module, element);
                            numbers.Add(item);
                            i++;
                            continue;
                        }
                        if (type != null && (!TypeDefaults.NoneNow(module) ||
                            !Scope.AlreadyItem(type, value.Constant ?? Boxes.Of(cell.D)))) return i;
                        int count = CountTurns(interpreter, module, element, Math.Min(total - i, numbers.Remaining));
                        if (wholeRange) numbers.AddRange(first, every, i, count);
                        else numbers.Repeat((double)value.Constant, count);
                        i += count;
                        cell.D = first + (i - 1) * every;
                    }
                }
                catch (NumberBail)
                {
                    // No write or step for the item that needs the interpreter.
                }
                return i;
            }

            /// <summary>Room for <paramref name="more"/> items in a list the variable owns, before a loop that adds that many.</summary>
            internal void Expect(Cell[] cells, int more)
            {
                int at;
                try
                {
                    at = Holder(slots, cells);
                }
                catch (NumberBail)
                {
                    return;
                }
                List<object> list = cells[at].O switch
                {
                    ScopeVariables.OwnedList { Shared: false } owned => owned.List,
                    WritableList own when ReferenceEquals(own.Owner, Ownership.Variable) => own,
                    _ => null,
                };
                if (list != null)
                {
                    int size = (int)Math.Min((long)list.Count + more, Interpreter.MaxJoinedItems);
                    if (size > list.Capacity) MemoryGuard.Before((long)size * IntPtr.Size);
                    list.EnsureCapacity(size);
                }
            }
        }

        /// <summary>
        /// Whether a typed list (int[], bool[], ...) takes a value as it is, as Scope.AlreadyItem says, with the usual
        /// list types tested straight: a loop that writes its items asks for every one.
        /// </summary>
        private sealed class ListItemCheck
        {
            // The list type last asked about, and what Scope.AlreadyItem says of it: 1 int[], 2 number[], 3 bool[], 4 string[], 0 anything else.
            private string seen;
            private int kind;
            private int trusted;
            private const int TrustFor = 1024;

            public bool Fits(string type, object x, Module module)
            {
                if (!ReferenceEquals(type, seen))
                {
                    kind = type switch { "int[]" => 1, "number[]" => 2, "bool[]" => 3, "string[]" => 4, _ => 0 };
                    seen = type;
                }
                // Asked again every so many items, not for each: it reads the clock, which cost a loop of writes more
                // than the writes. A default added to kscript.json reaches a script within a quarter of a second anyway.
                if (trusted > 0) trusted--;
                else
                {
                    if (!TypeDefaults.NoneNow(module)) return false;
                    trusted = TrustFor;
                }
                return kind switch
                {
                    // (long)w == w is Math.Truncate(w) == w below the limit, without the call: AOT code doesn't inline it.
                    1 => x is double w && Math.Abs(w) < WholeNumbers.SafeLimit && (long)w == w,
                    2 => x is double d && double.IsFinite(d),
                    3 => x is bool,
                    4 => x is string,
                    _ => Scope.AlreadyItem(type, x),
                };
            }
        }

        private sealed class ItemSetStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, int slot, int fact,
            NumberNode key, ItemValue value) : TypedStep(fallback)
        {
            public int Slot => slot;

            internal override int Fast(ref NumberEnv env)
            {
                double at = key.Eval(ref env);
                object v = value.Eval(ref env);
                Cell[] slots = env.Slots;
                // A list another place holds too is copied into the variable first, which the first tier does.
                if (slots[slot].O is not WritableList list || !ReferenceEquals(list.Owner, Ownership.Variable)) return (int)Bail();
                int i = (int)at;
                if (i != at || (uint)i >= (uint)list.Count) return (int)Bail();
                if (fact >= 0)
                {
                    // As AssignThrough: a const goes the usual way, and a typed list takes only what it holds already.
                    if (slots[fact].O is not Lent lent || lent.Const) return (int)Bail();
                    if (lent.Type is string type && !fits.Fits(type, v, module)) return (int)Bail();
                }
                Step(interpreter, module, element);
                list[i] = v;
                return Go;
            }

            private readonly ListItemCheck fits = new();

            /// <summary>
            /// The turns of a loop whose body is this statement alone, setting a list's item at the loop's number to a
            /// value written in the script (<c>$seen[$j] = true</c>): what Fast checks, checked once, then each turn's
            /// step and item. The turns it ran; the loop goes on from there the usual way.
            /// </summary>
            internal int Turns(Cell[] slots, int loopSlot, double first, double every, int total)
            {
                object v = value.Constant;
                if (v == null || key is not SlotNumber { Slot: var at } || at != loopSlot) return 0;
                if (slots[slot].O is not WritableList list || !ReferenceEquals(list.Owner, Ownership.Variable)) return 0;
                if (fact >= 0 && (slots[fact].O is not Lent lent || lent.Const || lent.Type is string type && !fits.Fits(type, v, module))) return 0;
                // Nothing in the turns can change the list's length: each sets one item in place.
                Span<object> items = CollectionsMarshal.AsSpan(list);
                ref Cell cell = ref slots[loopSlot];
                if (cell.O != Number) cell.O = Number;
                double last = first + (total - 1) * every;
                if (first == (int)first && every == (int)every && (uint)(int)first < (uint)items.Length && last >= 0 && last < items.Length)
                {
                    int index = (int)first, stride = (int)every;
                    for (int done = 0; done < total;)
                    {
                        cell.D = index;
                        int count = CountTurns(interpreter, module, element, total - done);
                        // An item that holds the value already is left alone: the same reference written again changes
                        // nothing, and each write of a reference pays for the collector's barrier (most of a sieve's time).
                        for (int j = 0; j < count; j++, index += stride)
                            if (!ReferenceEquals(items[index], v)) items[index] = v;
                        done += count;
                    }
                    cell.D = last;
                    return total;
                }
                for (int t = 0; t < total; t++)
                {
                    double x = first + t * every;
                    int i = (int)x;
                    if (i != x || (uint)i >= (uint)items.Length) return t;
                    cell.D = x;
                    Step(interpreter, module, element);
                    items[i] = v;
                }
                return total;
            }
        }

        private sealed class TextSetStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, int[] slots, int declares,
            string name, TextNode value, int fact) : TypedStep(fallback)
        {
            internal FilledText Template => value as FilledText;
            internal MarkupElement Site => element;
            internal int Local => declares == slots[0] ? declares : -1;
            internal bool IsLocal(ref NumberEnv env)
            {
                if (fact >= 0 && env.Slots[fact].O is Lent) return false;
                for (int i = 1; i < slots.Length; i++) if (env.Slots[slots[i]].O != Unset) return false;
                return !env.Scope.Has(name);
            }

            internal override int Fast(ref NumberEnv env)
            {
                string text = value.Eval(ref env);
                if (fact >= 0 && env.Slots[fact].O is Lent { Type: not null }) return (int)Bail();
                int slot = Holder(slots, env.Slots);
                ref Cell cell = ref env.Slots[slot];
                if (cell.O == Unset && (declares != slot || env.Scope.Has(name))) return (int)Bail();
                Step(interpreter, module, element);
                cell.O = text;
                return Go;
            }
        }

        /// <summary>As RegionAssignment adds text to text: in place, as ScopeVariables.AppendedText does.</summary>
        private sealed class TextAppendStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, int[] slots,
            TextNode piece, int fact, bool pure) : TypedStep(fallback)
        {
            internal override int Fast(ref NumberEnv env)
            {
                string more = piece.Eval(ref env);
                Cell[] cells = env.Slots;
                // A borrowed variable with a declared type or a const goes the usual way.
                if (fact >= 0 && (cells[fact].O is not Lent lent || lent.Const || lent.Type != null)) return (int)Bail();
                int slot = Holder(slots, cells);
                object held = cells[slot].O;
                // Text only: anything else (a number, a list, a variable not set yet) is the usual way's, as is text past the limit.
                long length = held is ScopeVariables.OwnedText built ? built.LengthRoughly : held is string start ? start.Length : -1;
                if (length < 0 || length + more.Length > Interpreter.MaxRepeatedLength) return (int)Bail();
                Step(interpreter, module, element);
                cells[slot].O = ScopeVariables.AppendedText(held, more);
                return Go;
            }

            internal int Turns(ref NumberEnv env, int loopSlot, double first, double every, int i, int total)
            {
                Cell[] cells = env.Slots;
                if (!pure || slots.Length != 1 || slots[0] == loopSlot || cells[slots[0]].O is not ScopeVariables.OwnedText text
                    || fact >= 0 && cells[fact].O is not Lent { Const: false, Type: null }) return i;
                ref Cell cell = ref cells[loopSlot];
                Span<char> buffer = stackalloc char[128];
                try
                {
                    int period = piece is FilledText filled ? filled.Period(loopSlot, first, every, total) : piece is ConstantText ? 1 : 0;
                    string cycle = null;
                    int origin = i;
                    if (period > 0 && total - origin >= 4 * period)
                    {
                        var sample = new StringBuilder();
                        for (int k = 0; k < period; k++)
                        {
                            cell.D = first + (origin + k) * every;
                            sample.Append(piece.Eval(ref env));
                            if (sample.Length > 8192) break;
                        }
                        if (sample.Length <= 8192) cycle = sample.ToString();
                    }
                    while (i < total)
                    {
                        int count = (int)Math.Min(total - i, interpreter.stepStop - interpreter.steps - 1);
                        if (count <= 0)
                        {
                            cell.D = first + i * every;
                            Fast(ref env);
                            i++;
                            continue;
                        }
                        // End on a cycle boundary when possible so the next batch can reuse a whole cycle.
                        int chunk = cycle == null ? 256 : 256 - (256 + (i - origin) % period) % period;
                        int end = i + Math.Min(count, chunk), start = i;
                        StringBuilder builder = text.BeginBatch();
                        try
                        {
                            while (i < end)
                            {
                                if (cycle != null && end - i >= period && (i - origin) % period == 0
                                    && cycle.Length <= Interpreter.MaxRepeatedLength - builder.Length)
                                {
                                    builder.Append(cycle);
                                    i += period;
                                    cell.D = first + (i - 1) * every;
                                    continue;
                                }
                                cell.D = first + i * every;
                                if (!piece.Append(builder, buffer, ref env)) return i;
                                i++;
                            }
                        }
                        finally
                        {
                            interpreter.steps += i - start;
                            text.EndBatch();
                        }
                    }
                }
                catch (NumberBail) { }
                return i;
            }
        }

        /// <summary><c>$map[key] = n</c> on a plain map of the region that its variable owns (see Ownership).</summary>
        private TypedStep TypedMapSet(MarkupElement e, AssignmentNode node, IndexNode index, EvalContext ctx, Lex lex, Statement first)
        {
            if (index.Target is not VariableNode map || node.Value == null) return null;
            int[] candidates = lex.Candidates(map.Name);
            if (candidates.Length != 1) return null;
            int fact = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(map.Name, out int at) ? at : -1;
            bool local = lex.Region.Borrowed?.Contains(map.Name) != true;
            if (!local && fact < 0) return null;
            TextNode key = TypedText(index.Index, ctx, lex);
            NumberNode value = key == null ? null : TypedNumber(node.Value, ctx, lex, InLoop);
            return value == null ? null : new MapSetStep(first, it, module, e, candidates[0], fact, key, value);
        }

        private sealed class MapSetStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, int slot, int fact,
            TextNode key, NumberNode value) : TypedStep(fallback)
        {
            internal NumberNode Value => value;
            internal int Slot => slot;
            internal TextNode Key => key;
            internal MarkupElement Site => element;
            internal bool CanWrite(Cell[] cells) => fact < 0 || cells[fact].O is Lent { Const: false, Type: null };

            internal override int Fast(ref NumberEnv env)
            {
                string k = key.Eval(ref env);
                double v = value.Eval(ref env);
                Cell[] slots = env.Slots;
                if (slots[slot].O is not WritableMap map || !ReferenceEquals(map.Owner, Ownership.Variable)) return (int)Bail();
                // A const or typed variable goes the usual way (see AssignThrough).
                if (fact >= 0 && (slots[fact].O is not Lent lent || lent.Const || lent.Type != null)) return (int)Bail();
                Step(interpreter, module, element);
                map[k] = Boxes.Of(v);
                return Go;
            }
        }

        #endregion

        #region Text and maps

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string BailText() => throw NumberBail.Instance;

        /// <summary>Text worked out by a typed loop.</summary>
        internal abstract class TextNode
        {
            public abstract string Eval(ref NumberEnv env);

            public virtual bool Append(StringBuilder builder, scoped Span<char> buffer, ref NumberEnv env)
            {
                string part = Eval(ref env);
                if (part.Length > Interpreter.MaxRepeatedLength - builder.Length) return false;
                builder.Append(part);
                return true;
            }
        }

        /// <summary>Text: a literal, a variable of the region that holds text, or "...{ n }..." filled in with numbers and such text.</summary>
        private TextNode TypedText(ExprNode node, EvalContext ctx, Lex lex)
        {
            switch (node)
            {
                case LiteralNode { Kind: LiteralKind.String, FenceTag: null, Template: null } lit:
                    return new ConstantText(lit.Value);
                case LiteralNode { Kind: LiteralKind.String, FenceTag: null, Template: Template template }:
                {
                    var parts = new List<(string Text, NumberNode Number, TextNode Inner)>();
                    foreach (TemplateSegment segment in template.Segments)
                    {
                        if (segment.Kind == TemplateSegmentKind.Text)
                        {
                            parts.Add((segment.Text, null, null));
                            continue;
                        }
                        if (segment.Kind != TemplateSegmentKind.Interpolation || segment.Node == null) return null;
                        if (segment.Node is VariableNode v && lex.Candidates(v.Name) is { Length: > 0 } held && TypedNumber(v, ctx, lex, InLoop) is { } either)
                        {
                            // A variable may hold a number or text: the one it holds when the loop runs.
                            parts.Add((null, either, new SlotText(held)));
                            continue;
                        }
                        NumberNode number = TypedNumber(segment.Node, ctx, lex, InLoop);
                        if (number == null) return null;
                        parts.Add((null, number, null));
                    }
                    return new FilledText(parts.Select(p => p.Text).ToArray(), parts.Select(p => p.Number).ToArray(), parts.Select(p => p.Inner).ToArray());
                }
                case VariableNode v when lex.Candidates(v.Name) is { Length: > 0 } held:
                    return new SlotText(held);
                default:
                    return null;
            }
        }

        private sealed class ConstantText(string text) : TextNode
        {
            public string Text => text;

            public override string Eval(ref NumberEnv env) => text;
        }

        private sealed class SlotText(int[] slots) : TextNode
        {
            internal int First => slots[0];

            /// <summary>The text the variable holds, else null.</summary>
            public string Held(ref NumberEnv env) => env.Slots[Holder(slots, env.Slots)].O as string;

            public override string Eval(ref NumberEnv env) => Held(ref env) ?? BailText();
        }

        /// <summary>
        /// The cell of the innermost block that has the variable set (see RegionAssignment), else the innermost one's,
        /// which holds Unset.
        /// </summary>
        private static int Holder(int[] slots, Cell[] cells)
        {
            int first = slots[0];
            if (slots.Length == 1 || cells[first].O != Unset) return first;
            for (int i = 1; i < slots.Length; i++)
            {
                if (cells[slots[i]].O != Unset) return slots[i];
            }
            return first;
        }

        /// <summary>"k{ $i % 50 }": each part as FillIn writes it (see Values.ToStr).</summary>
        private sealed class FilledText(string[] texts, NumberNode[] numbers, TextNode[] inner) : TextNode
        {
            internal NumberedKey NumberKey(int loopSlot)
            {
                int hole = Array.FindIndex(numbers, n => n != null);
                if (hole < 0 || numbers.Count(n => n != null) != 1) return null;
                int modulo = 0;
                NumberNode source = numbers[hole];
                if (source is RemainderByNumber reduced && Math.Abs(reduced.By) <= int.MaxValue)
                {
                    modulo = (int)reduced.By;
                    source = reduced.left.Node;
                }
                return source is SlotNumber slot && slot.Slot == loopSlot
                    ? new NumberedKey(string.Concat(texts.Take(hole)), string.Concat(texts.Skip(hole + 1)), modulo) : null;
            }

            public override string Eval(ref NumberEnv env)
            {
                Span<char> buffer = stackalloc char[64];
                int n = Fill(buffer, ref env);
                return n >= 0 ? new string(buffer[..n]) : Parts(ref env);
            }

            // The parts of a single interpolation always alternate: optional literal, expression, optional literal.
            private readonly int single = texts.Length <= 3 && numbers.Count(n => n != null) == 1
                ? Array.FindIndex(numbers, n => n != null) : -1;

            // A whole-number range on one side of zero repeats every divisor turns for a remainder.
            // Confirm every interpolation has the same period before reusing a rendered cycle.
            public int Period(int loopSlot, double first, double every, int total)
            {
                double last = first + (total - 1) * every;
                if (first != (int)first || last != (int)last || every != (int)every || (first < 0) != (last < 0)) return 0;
                int period = 1;
                foreach (NumberNode number in numbers)
                {
                    if (number is null or ConstantNumber) continue;
                    if (number is not RemainderByNumber { left.Node: SlotNumber slot, By: >= -256 and <= 256 } mod || slot.Slot != loopSlot) return 0;
                    int by = (int)Math.Abs(mod.By);
                    if (period != 1 && period != by) return 0;
                    period = by;
                }
                return period;
            }

            public override bool Append(StringBuilder builder, scoped Span<char> buffer, ref NumberEnv env)
            {
                if (single is 0 or 1 && texts.Length - single <= 2)
                {
                    string part = inner[single] is SlotText held ? held.Held(ref env) : null;
                    part ??= Values.FormatNumber(numbers[single].Eval(ref env));
                    string prefix = single == 0 ? string.Empty : texts[0];
                    string suffix = single == texts.Length - 1 ? string.Empty : texts[^1];
                    if ((long)prefix.Length + part.Length + suffix.Length > Interpreter.MaxRepeatedLength - builder.Length) return false;
                    builder.Append(prefix).Append(part).Append(suffix);
                    return true;
                }
                int n = Fill(buffer, ref env);
                if (n < 0) return base.Append(builder, buffer, ref env);
                if (n > Interpreter.MaxRepeatedLength - builder.Length) return false;
                builder.Append(buffer[..n]);
                return true;
            }

            internal bool OnlyUses(int slot)
            {
                int width = 0;
                for (int i = 0; i < texts.Length; i++)
                {
                    if (texts[i] == null && !(numbers[i] is SlotNumber number && number.Slot == slot)) return false;
                    width += texts[i]?.Length ?? 11;
                    if (width > 128) return false;
                }
                return true;
            }

            internal RangeStrings Range(string prefix, int first, int step, int count) => new(texts, prefix, first, step, count);

            internal string Format(int index, Span<char> buffer) => new string(buffer[..RangeStrings.Format(texts, index, buffer)]);

            public object ReadKey(ScriptMap map, ref NumberEnv env)
            {
                Span<char> buffer = stackalloc char[64];
                int n = Fill(buffer, ref env);
                if (n >= 0) return map.ReadKey(buffer[..n]);
                return map.TryGetValue(Parts(ref env), out object value) ? value : null;
            }

            // A whole number is written as Values.FormatNumber writes it, without making a string for that part.
            private int Fill(scoped Span<char> buffer, ref NumberEnv env)
            {
                int n = 0;
                for (int i = 0; i < texts.Length; i++)
                {
                    string part = texts[i];
                    if (part == null && !(inner[i] is SlotText held && (part = held.Held(ref env) as string) != null))
                    {
                        double d = numbers[i].Eval(ref env);
                        long whole = (long)d;
                        if (whole == d && Math.Abs(d) < 1e15)
                        {
                            if (!whole.TryFormat(buffer[n..], out int wrote, default, System.Globalization.CultureInfo.InvariantCulture)) return -1;
                            n += wrote;
                            continue;
                        }
                        part = Values.FormatNumber(d);
                    }
                    if (part.Length > buffer.Length - n) return -1;
                    part.CopyTo(buffer[n..]);
                    n += part.Length;
                }
                return n;
            }

            // Too long for the buffer: each part made on its own and joined. Every part is worked out again, which
            // changes nothing: they only read numbers and text.
            private string Parts(ref NumberEnv env)
            {
                if (texts.Length == 2) return Values.Join(Part(0, ref env), Part(1, ref env));
                var parts = new string[texts.Length];
                for (int i = 0; i < parts.Length; i++) parts[i] = Part(i, ref env);
                return string.Concat(parts);
            }

            private string Part(int i, ref NumberEnv env)
            {
                if (texts[i] != null) return texts[i];
                // Text the variable holds as it is; anything else must be a number.
                if (inner[i] is SlotText held && held.Held(ref env) is string text) return text;
                return Values.FormatNumber(numbers[i].Eval(ref env));
            }
        }

        /// <summary><c>$map[key]</c>: a plain map in a cell of the region, at a key worked out as text.</summary>
        private sealed record TypedEntry(int Slot, TextNode Key);

        private TypedEntry MapItemOf(IndexNode index, EvalContext ctx, Lex lex)
        {
            if (index.Target is not VariableNode map) return null;
            int[] candidates = lex.Candidates(map.Name);
            if (candidates.Length != 1) return null;
            TextNode key = TypedText(index.Index, ctx, lex);
            return key == null ? null : new TypedEntry(candidates[0], key);
        }

        /// <summary>The value, as GetIndex reads a plain map's (a key that isn't there gives null); throws NumberBail for anything else.</summary>
        private static object ReadMap(TypedEntry item, ref NumberEnv env)
        {
            if (item.Key is FilledText filled && env.Slots[item.Slot].O is ScriptMap keyed) return filled.ReadKey(keyed, ref env);
            string key = item.Key.Eval(ref env);
            if (key == null || env.Slots[item.Slot].O is not ScriptMap map) return Bail();
            return map.TryGetValue(key, out object value) ? value : null;
        }

        private sealed class ItemOrMapNumber(TypedItem item, TypedEntry entry) : NumberNode
        {
            public override double Eval(ref NumberEnv env) =>
                (env.Slots[entry.Slot].O is ScriptMap ? ReadMap(entry, ref env) : ReadItem(item, ref env)) is double d ? d : Bail();
        }

        private sealed class MapNumber(TypedEntry item) : NumberNode
        {
            internal TypedEntry Entry => item;

            public override double Eval(ref NumberEnv env) => ReadMap(item, ref env) is double d ? d : Bail();
        }

        private sealed record Column(string Variable, string Separator, int Index, int MethodCount)
        {
            private readonly byte[] ascii = System.Text.Ascii.IsValid(Separator) ? System.Text.Encoding.ASCII.GetBytes(Separator) : null;

            private ReadOnlySpan<T> Field<T>(ReadOnlySpan<T> text, ReadOnlySpan<T> by) where T : IEquatable<T>
            {
                if (by.IsEmpty) return Index == 0 ? text : default;
                for (int i = 0; i < Index; i++)
                {
                    int next = text.IndexOf(by);
                    if (next < 0) return default;
                    text = text[(next + by.Length)..];
                }
                int end = text.IndexOf(by);
                return end < 0 ? text : text[..end];
            }

            public bool Number(ReadOnlySpan<char> text, out double number) =>
                WholeNumbers.TryParseSmall(Field<char>(text, Separator), out number);

            public bool Number(ReadOnlySpan<byte> text, out double number)
            {
                ReadOnlySpan<byte> field = Field<byte>(text, ascii);
                number = 0;
                if (field.IsEmpty || field.Length > 16) return false;
                Span<char> digits = stackalloc char[16];
                System.Text.Ascii.ToUtf16(field, digits, out int length);
                return WholeNumbers.TryParseSmall(digits[..length], out number);
            }
        }

        private Column SplitColumn(ExprNode expression, EvalContext ctx)
        {
            if (expression is not MethodCallNode { Name: "to_int", NullSafe: false, Arguments.Count: 0, Target: IndexNode index }
                || !SplitAt(index, ctx, out MethodCallNode split, out string separator, out int field) || split.Target is not VariableNode text)
                return null;
            MethodDefinition convert = it.PlainMethod("1", "to_int", ctx.Module);
            return convert?.Package is CorePackage && convert.Receiver == "string"
                ? new Column(text.Name, separator, field, ctx.Module.Methods.Count) : null;
        }

        // A loop consisting of one addition can keep the running total for numeric fields. The ordinary
        // statement resumes at the first value that needs coercion, dynamic dispatch or an error.
        private sealed class FieldTotalStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element,
            string name, int[] totals, int rowSlot, string field, Column column = null) : LoopStep
        {
            public override int Run(ref NumberEnv env) => RunFirstTier(fallback, ref env);

            internal int AddRows(IReadOnlyList<object> rows, int loopSlot, ref NumberEnv env)
            {
                if (column != null && (Timing.Timings.Recorder != null || Interpreter.HasExtensions(module) || module.Methods.Count != column.MethodCount)) return 0;
                if (rowSlot != loopSlot || rows.Count == 0 || interpreter.HasSpawned || interpreter.Options.Debugger != null) return 0;
                int slot = totals.Length == 0 ? -1 : Holder(totals, env.Slots);
                Scope owner = null;
                object current;
                if (slot < 0 || env.Slots[slot].O == Unset)
                {
                    if (interpreter.Options.Scripts != null) return 0;
                    owner = env.Scope.TryBorrow(name, true, false, out current, out _, out _);
                    if (owner == null) return 0;
                }
                else
                {
                    ref Cell target = ref env.Slots[slot];
                    current = target.O == Number ? Boxes.Of(target.D) : target.O;
                }
                if (current is not double sum) return 0;
                return AccumulateRows(rows, loopSlot, ref env, sum, owner, slot);
            }

            private int AccumulateRows(IReadOnlyList<object> rows, int loopSlot, ref NumberEnv env, double sum, Scope owner, int slot)
            {
                string[] known = null;
                int at = -1, i = 0, start = 0, last = 0;
                try
                {
                    for (; i < rows.Count; i++)
                    {
                        if (column != null)
                        {
                            double by;
                            if (rows is AsciiLines lines)
                            {
                                last = start;
                                if (!column.Number(lines.Next(ref start), out by)) break;
                            }
                            else if (rows[i] is not string text || !column.Number(text, out by)) break;
                            if (!Interpreter.PlainNumber("+", sum, by, out double added)) break;
                            Step(interpreter, module, element);
                            sum = added;
                            continue;
                        }
                        object row = rows[i];
                        if (!Ownership.IsPlainMap(row)) break;
                        var map = (ScriptMap)row;
                        object value;
                        if (map.SharedNames is { Length: <= 32 } names)
                        {
                            if (known != names)
                            {
                                known = names;
                                at = Array.IndexOf(names, field);
                            }
                            value = map.SharedValue(at);
                        }
                        else map.TryGetValue(field, out value);
                        if (value is not double n || !Interpreter.PlainNumber("+", sum, n, out double next)) break;
                        env.Slots[rowSlot].O = row;
                        Step(interpreter, module, element);
                        sum = next;
                    }
                    return i;
                }
                finally
                {
                    if (i != 0)
                    {
                        if (column != null) env.Slots[loopSlot].O = rows is AsciiLines lines ? lines.AtOffset(last) : rows[i - 1];
                        if (owner != null) owner.GiveBack(name, Boxes.Of(sum));
                        else
                        {
                            env.Slots[slot].O = Number;
                            env.Slots[slot].D = sum;
                        }
                    }
                }
            }
        }

        private sealed class MapNumberOr(TypedEntry item, NumberNode otherwise) : NumberNode
        {
            internal TypedEntry Entry => item;
            internal NumberNode Default => otherwise;

            public override double Eval(ref NumberEnv env) => ReadMap(item, ref env) switch
            {
                double d => d,
                null => otherwise.Eval(ref env),
                _ => Bail(),
            };
        }

        #endregion

        #region List items

        /// <summary><c>$list[$i]</c>: a list in a cell of the region, at an index worked out as a number.</summary>
        private sealed record TypedItem(int Slot, NumberNode Index);

        private TypedItem ItemOf(IndexNode index, EvalContext ctx, Lex lex)
        {
            if (index.Target is not VariableNode list) return null;
            int[] candidates = lex.Candidates(list.Name);
            if (candidates.Length != 1) return null;
            NumberNode at = TypedNumber(index.Index, ctx, lex, InLoop);
            return at == null ? null : new TypedItem(candidates[0], at);
        }

        /// <summary>The item, as the first tier reads it (a negative index counts from the end, past the end is null).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object ReadItem(TypedItem item, ref NumberEnv env)
        {
            double at = item.Index.Eval(ref env);
            object held = env.Slots[item.Slot].O;
            List<object> list = held as List<object> ?? (held as ScopeVariables.OwnedList)?.List;
            if (list == null) return Bail();
            int i = (int)at;
            if (i != at) return Bail();
            if (i < 0) i += list.Count;
            return (uint)i < (uint)list.Count ? list[i] : null;
        }

        /// <summary>$word->count() of text or a list a variable of the region holds, as the first tier's core method gives it.</summary>
        private sealed class CountNumber(Interpreter interpreter, Module module, int[] holders) : NumberNode
        {
            // foreach assigns its slot before every body, so it wins over any outer candidate.
            internal bool CountsStrings(int slot) => holders[0] == slot && interpreter.CoreMethod("x", 1, null, module) is double;

            public override double Eval(ref NumberEnv env)
            {
                object held = env.Slots[Holder(holders, env.Slots)].O;
                if (held is ScopeVariables.OwnedList owned) held = owned.List;
                else if (held == Number || held == Unset || held is ScopeVariables.OwnedText or ScopeVariables.OwnedNumber) return Bail();
                return interpreter.CoreMethod(held, 1, null, module) is double count ? count : Bail();
            }
        }

        private sealed class ItemNumber(TypedItem item) : NumberNode
        {
            public override double Eval(ref NumberEnv env) => ReadItem(item, ref env) is double d ? d : Bail();
        }

        private sealed class ItemTest(TypedItem item) : TestNode
        {
            public TypedItem Item => item;

            public override bool Eval(ref NumberEnv env)
            {
                object x = ReadItem(item, ref env);
                // The shared boxes first: nearly every true and false a list holds is one of them.
                if (ReferenceEquals(x, Boxes.True)) return true;
                if (ReferenceEquals(x, Boxes.False)) return false;
                return x is bool b ? b : Bail() != 0;
            }
        }

        private sealed class NotTest(TestNode inner) : TestNode
        {
            public override bool Eval(ref NumberEnv env) => !inner.Eval(ref env);
        }

        private sealed class SlotNumber(int slot) : NumberNode
        {
            public int Slot => slot;

            public override double Eval(ref NumberEnv env)
            {
                ref Cell cell = ref env.Slots[slot];
                object o = cell.O;
                if (o == Number) return cell.D;
                return o is double d ? d : Bail();
            }
        }

        /// <summary>As <see cref="SlotNumber"/>, for a name more than one block of the region may hold.</summary>
        private sealed class SlotsNumber(int[] candidates) : NumberNode
        {
            private readonly int first = candidates[0], second = candidates[1];

            public override double Eval(ref NumberEnv env)
            {
                Cell[] slots = env.Slots;
                // The innermost first: nearly always the one that is set.
                ref Cell cell = ref slots[first];
                object held = cell.O;
                if (held == Number) return cell.D;
                if (held != Unset) return held is double near ? near : Bail();
                if (candidates.Length == 2)
                {
                    cell = ref slots[second];
                    held = cell.O;
                    if (held == Number) return cell.D;
                    return held is double far ? far : Bail();
                }
                foreach (int c in candidates)
                {
                    object o = slots[c].O;
                    if (o == Unset) continue;
                    if (o == Number) return slots[c].D;
                    return o is double d ? d : Bail();
                }
                return Bail();
            }
        }

        #endregion

        #region For

        /// <summary>
        /// <c>for x in a..b</c> (and <c>step</c>) whose range is worked out as numbers, with the loop's one name and no
        /// <c>at</c>, <c>$loop</c> or leading-dot item: null for any other loop.
        /// </summary>
        // The cells of the loops whose bodies are being built (see TypedFor), which hold a number all through the body.
        private readonly HashSet<int> loopNames = new HashSet<int>();

        private TypedStep TypedFor(MarkupElement e, ElementDefinition def, Lex lex, Statement first)
        {
            if (!TypedLoops || e.GetAttribute("each") == null || e.GetAttribute("in") == null || e.GetAttribute("at") != null) return null;
            try
            {
                CorePackage.ForNames(new ElementRun(it, module, e, def, null, null));
            }
            catch (KScriptException)
            {
                return null;
            }
            MarkupAttribute source = e.GetAttribute("in");
            ExprNode walked = source.Value == null ? null : it.GetParse(module, source.Value, Interpreter.ParseMode.Expression).Root;
            Lex inner = lex.Child(e);
            if (inner == null || inner.Slots.ContainsKey("loop") || inner.Slots.ContainsKey(DotMembers.LoopItemVariable)) return null;
            string[] names = e.GetAttribute("each").ValueText.Split(',').Select(n => n.Trim().TrimStart('$')).Where(n => n.Length > 0).ToArray();
            if (names.Length != 1 || !inner.Slots.TryGetValue(names[0], out int loopSlot)) return null;
            // for word in $words: the items of a list a variable of the region holds.
            // for word in $words: the items of the list a variable holds, read as the first tier reads it.
            if (walked is VariableNode)
            {
                Expr read = Compile(walked, new EvalContext(module, source.Value), lex);
                LoopStep[] steps = LoopSteps(e, inner);
                if (steps == null) return null;
                int[] mine = inner.Own.Where(s => s != loopSlot).ToArray();
                return new TypedForEachStep(first, it, module, e, read, loopSlot, mine, steps, !LeavesListsAlone(steps));
            }
            if (walked is not RangeNode { Start: not null, End: not null } range) return null;
            var ctx = new EvalContext(module, source.Value);
            NumberNode from = TypedNumber(range.Start, ctx, lex, InLoop), to = TypedNumber(range.End, ctx, lex, InLoop);
            NumberNode by = range.Step == null ? null : TypedNumber(range.Step, ctx, lex, InLoop);
            if (from == null || to == null || range.Step != null && by == null) return null;
            // In the body the loop's name is always set: a read of it needs no look at the blocks around it.
            loopNames.Add(loopSlot);
            LoopStep[] body;
            try
            {
                body = LoopSteps(e, inner);
            }
            finally
            {
                loopNames.Remove(loopSlot);
            }
            if (body == null) return null;
            // Its own cells are emptied each turn, as a new scope would be; the loop's name is set straight after.
            int[] own = inner.Own.Where(s => s != loopSlot).ToArray();
            return new TypedForStep(first, it, module, e, range, from, to, by, loopSlot, own, body);
        }

        /// <summary>Whether no statement of a loop's body can change a list: they only set numbers and text, or leave.</summary>
        private static bool LeavesListsAlone(LoopStep[] steps) => steps.All(s => s switch
        {
            NumberSetStep or TextSetStep or TextAppendStep or LeaveStep => true,
            IfLoopStep branch => LeavesListsAlone(branch.Body),
            _ => false,
        });

        /// <summary>
        /// <c>for word in $words</c> over the items of a list a variable holds, typed: the list is walked as it was when
        /// the loop began, as the first tier walks its copy, which it needs only when the body could change a list.
        /// </summary>
        private sealed class TypedForEachStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, Expr read,
            int loopSlot, int[] own, LoopStep[] body, bool copy) : TypedStep(fallback)
        {
            public bool? RunStatement(Env env, Statement first, bool? chain)
            {
                var typed = new NumberEnv { Slots = env.Slots, Scope = env.Scope, Depth = interpreter.CurrentDepth, Run = NewRun() };
                try
                {
                    Turns(ref typed, out int turns);
                    return turns > 0;
                }
                catch (NumberBail)
                {
                    return first(env, chain);
                }
            }

            internal override int Fast(ref NumberEnv env)
            {
                // Bails before anything changes, so the first tier can run the whole loop instead.
                IReadOnlyList<object> items = Items(ref env);
                Step(interpreter, module, element);
                return Walk(items, ref env, out _) == Stop ? Stop : Go;
            }

            // Reading a variable changes nothing, so the first tier can read it again when this gives the loop back.
            private IReadOnlyList<object> Items(ref NumberEnv env)
            {
                object walked;
                try
                {
                    walked = read(new Env(env.Scope, env.Slots));
                }
                catch (Exception)
                {
                    throw NumberBail.Instance;
                }
                if (!Ownership.IsPlainList(walked)) throw NumberBail.Instance;
                var list = (List<object>)walked;
                return copy ? list.ToArray() : list;
            }

            private int Turns(ref NumberEnv env, out int turns) => Walk(Items(ref env), ref env, out turns);

            private int Walk(IReadOnlyList<object> items, ref NumberEnv env, out int turns)
            {
                Cell[] slots = env.Slots;
                int total = items.Count;
                turns = total;
                LoopStep only = body.Length == 1 ? body[0] : null;
                TypedStep typed = only as TypedStep;
                int start = own.Length == 0 && only is FieldTotalStep fields && items is object[] rows ? fields.AddRows(rows, loopSlot, ref env) : 0;
                if (own.Length == 0 && typed is NumberSetStep add) start = add.AddStringLengths(items, loopSlot, ref env);
                for (int i = start; i < total; i++)
                {
                    if (own.Length != 0) Reset(slots, own);
                    slots[loopSlot].O = items[i];
                    int done = typed != null ? typed.Run(ref env) : only != null ? only.Run(ref env) : RunSteps(body, ref env);
                    if (done == Go || done == Continue) continue;
                    if (done == Break) break;
                    return Stop;
                }
                return Go;
            }
        }

        private sealed class TypedForStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, RangeNode range,
            NumberNode from, NumberNode to, NumberNode by, int loopSlot, int[] own, LoopStep[] body) : TypedStep(fallback)
        {
            // The loop's machine code (see FastBlocks.Native), once made, and whether making it was tried.
            private readonly NumberedMapLoop mapLoop = NumberedMapLoop.Create(body, own, loopSlot);
            private NativeLoop nativeLoop;
            private bool nativeTried;
            private readonly int flagList = body.Length > 0 && body[0] is IfLoopStep guard ? guard.FlagList(loopSlot) : -1;

            // "if flags[i] => continue" runs just those two statements for each set flag. Stop before the next
            // interpreter check, so limits and cancellation still occur at the precise statement that triggered them.
            private int SkipFlags(Cell[] slots, int index, int remaining)
            {
                object held = slots[flagList].O;
                List<object> flags = held as List<object> ?? (held as ScopeVariables.OwnedList)?.List;
                if (flags == null || (uint)index >= (uint)flags.Count) return 0;
                int available = Math.Min(remaining, flags.Count - index);
                int limit = (int)Math.Min(available, (interpreter.stepStop - interpreter.steps - 1) / 2);
                int skipped = 0;
                while (skipped < limit && ReferenceEquals(flags[index + skipped], Boxes.True)) skipped++;
                interpreter.steps += 2 * skipped;
                return skipped;
            }

            /// <summary>The loop as a statement of the first tier: false when it didn't run (the first tier ran it instead), as its else reads it.</summary>
            public bool? RunStatement(Env env, Statement first, bool? chain)
            {
                var typed = new NumberEnv { Slots = env.Slots, Scope = env.Scope, Depth = interpreter.CurrentDepth, Run = NewRun() };
                try
                {
                    Turns(ref typed, out int turns);
                    return turns > 0;
                }
                catch (NumberBail)
                {
                    return first(env, chain);
                }
            }

            internal override int Fast(ref NumberEnv env)
            {
                // As a statement of a typed loop it counts its own step; as a statement of the first tier, Guarded counts it.
                Step(interpreter, module, element);
                return Turns(ref env, out _) == Stop ? Stop : Go;
            }

            private int Turns(ref NumberEnv env, out int turns)
            {
                turns = 0;
                if (NativeTypeRegistry.HasNumberRange) return (int)Bail();
                double first = from.Eval(ref env), end = to.Eval(ref env);
                double every = by == null ? (end >= first ? 1 : -1) : by.Eval(ref env);
                int total = NumberRange.LoopCount(first, end, every, range.Inclusive);
                if (total < 0) return (int)Bail();
                turns = total;
                Cell[] slots = env.Slots;
                LoopStep only = body.Length == 1 ? body[0] : null;
                // Run is sealed on a typed statement: called through the type, it is a straight call, not a virtual one.
                TypedStep typed = only as TypedStep;
                int i = StartRange(typed, slots, first, every, total);
                // A loop of appends: room for them all once the first has made the list the variable's own.
                AppendStep append = typed as AppendStep;
                if (total < 16) append = null;
                bool scanFlags = flagList >= 0 && every == 1 && first >= 0 && first == (int)first && first + total <= int.MaxValue;
                return RunRange(ref env, slots, only, typed, append, scanFlags, first, every, i, total);
            }

            private int StartRange(TypedStep typed, Cell[] slots, double first, double every, int total)
            {
                int i = 0;
                // A sum kept in a number, the commonest loop of all: as machine code, which hands back the turn it
                // stopped at when the numbers can't answer.
                if (own.Length == 0 && typed is NumberSetStep set && total > 1)
                {
                    if (Native.On && !interpreter.NoNative)
                        i = Native.RunLoop(ref nativeLoop, ref nativeTried, set, slots, loopSlot, first, every, total);
                    if (i == 0) i = SumRange(set, slots, loopSlot, first, every, total);
                }
                else if (own.Length == 0 && typed is ItemSetStep item && total > 1) i = item.Turns(slots, loopSlot, first, every, total);
                return i;
            }

            private int RunRange(ref NumberEnv env, Cell[] slots, LoopStep only, TypedStep typed, AppendStep append, bool scanFlags,
                double first, double every, int i, int total)
            {
                for (; i < total; i++)
                {
                    if (i == 1 && CanBatchMap(total))
                    {
                        i = mapLoop.Turns(interpreter, module, ref env, loopSlot, first, every, total);
                        if (i == total) break;
                    }
                    if (own.Length != 0) Reset(slots, own);
                    if (scanFlags)
                    {
                        int skipped = SkipFlags(slots, (int)first + i, total - i);
                        if (skipped != 0)
                        {
                            i += skipped - 1;
                            slots[loopSlot].O = Number;
                            slots[loopSlot].D = first + i;
                            continue;
                        }
                    }
                    if (i == 1 && total >= 16 && own.Length == 0 && typed is TextAppendStep text &&
                        (i = text.Turns(ref env, loopSlot, first, every, i, total)) == total) break;
                    if (i == 1 && append != null)
                    {
                        // The first turn made the list the variable's own: the rest added in one go where they can be.
                        if (own.Length == 0 && (i = append.Turns(ref env, loopSlot, first, every, 1, total)) == total) break;
                        append.Expect(slots, total - i);
                    }
                    ref Cell cell = ref slots[loopSlot];
                    if (cell.O != Number) cell.O = Number;
                    cell.D = first + i * every;
                    int done = typed != null ? typed.Run(ref env) : only != null ? only.Run(ref env) : RunSteps(body, ref env);
                    if (done == Go || done == Continue) continue;
                    if (done == Break) break;
                    return Stop;
                }
                return Go;
            }

            private bool CanBatchMap(int total)
            {
                return mapLoop != null && total >= 32 && !interpreter.HasSpawned && interpreter.Options.Debugger == null;
            }
        }

        #endregion
    }
}
