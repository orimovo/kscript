using System.Runtime.CompilerServices;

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

        /// <summary>The steps of a loop or if body, or null when it holds an elif or else, whose chains the typed tier doesn't keep.</summary>
        private LoopStep[] LoopSteps(MarkupElement block, Lex lex)
        {
            List<MarkupElement> children = block.Children.OfType<MarkupElement>().ToList();
            if (children.Any(c => c.Name is "elif" or "else")) return null;
            var steps = new LoopStep[children.Count];
            for (int i = 0; i < children.Count; i++)
            {
                MarkupElement child = children[i];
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
                steps[i] = typed ?? new FirstTierStep(first);
            }
            return steps;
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
                case "do":
                    return TypedAssignment(e, lex, first);
                default:
                    return null;
            }
        }

        private sealed class LeaveStep(Interpreter interpreter, Module module, MarkupElement element, int code) : LoopStep
        {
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

            internal override int Fast(ref NumberEnv env)
            {
                bool ok = test.Eval(ref env);
                Step(interpreter, module, element);
                if (!ok) return Go;
                if (own.Length != 0) Reset(env.Slots, own);
                return RunSteps(body, ref env);
            }
        }

        private static int RunSteps(LoopStep[] steps, ref NumberEnv env)
        {
            for (int i = 0; i < steps.Length; i++)
            {
                int done = steps[i].Run(ref env);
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
                ItemValue item = TypedItemValue(single.Items[0], ctx, lex);
                int typed = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(node.Name, out int lent) ? lent : -1;
                return item == null ? null : new AppendStep(first, it, module, e, lists, typed, item);
            }
            // $text += "word{ $i } ": the piece added to the text the variable keeps to itself (see ScopeVariables.OwnedText).
            if (node.Operator == "+=" && TypedText(node.Value, ctx, lex) is TextNode piece && lex.Candidates(node.Name) is { Length: > 0 } texts)
            {
                int lentAt = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(node.Name, out int lent) ? lent : -1;
                return new TextAppendStep(first, it, module, e, texts, piece, lentAt);
            }
            // $key = "k{ $i }": a declaration of the block's own, as AssignOutside makes it, or a variable of the region.
            int declares = module.IsCode && node.Operator == "=" && lex.Slots.TryGetValue(node.Name, out int mine) ? mine : -1;
            if (node.Operator == "=" && TypedText(node.Value, ctx, lex) is TextNode text)
            {
                int[] holders = lex.Candidates(node.Name);
                // A variable the loop borrowed with a declared type goes back to its scope the usual way (see RegionAssignment).
                int typedFact = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(node.Name, out int at) ? at : -1;
                return holders.Length > 0 ? new TextSetStep(first, it, module, e, holders, declares, string.Intern(node.Name), text, typedFact) : null;
            }
            // As the first tier: =, and the two-letter operators that work out a number (+=, -=, *=, /=, %=).
            string op = node.Operator;
            int code = op == "=" ? 0 : op.Length == 2 && op[1] == '=' ? NumberOperator(op[..1]) : 0;
            if (code == 0 && op != "=") return null;
            int[] candidates = lex.Candidates(node.Name);
            if (candidates.Length == 0) return null;
            NumberNode value = TypedNumber(node.Value, ctx, lex, InLoop);
            int declared = module.IsCode && op == "=" && lex.Slots.TryGetValue(node.Name, out int own) ? own : -1;
            return value == null ? null : new NumberSetStep(first, it, module, e, candidates, code, value, declared, string.Intern(node.Name));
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

            internal override int Fast(ref NumberEnv env)
            {
                double by = value.Eval(ref env);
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

        private sealed class ItemOrMapSetStep(Statement fallback, TypedStep item, TypedStep map, int slot) : TypedStep(fallback)
        {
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
        private sealed record ItemValue(object Constant, NumberNode Number, TextNode Text = null)
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object Eval(ref NumberEnv env) => Constant ?? (Text != null ? Text.Eval(ref env) : Boxes.Of(Number.Eval(ref env)));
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
            _ => TypedNumber(node, ctx, lex, InLoop) is NumberNode number ? new ItemValue(null, number) : null,
        };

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
                list.EnsureCapacity((int)Math.Min((long)list.Count + (total - start), Interpreter.MaxJoinedItems));
                int i = start;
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
                if (list != null) list.EnsureCapacity((int)Math.Min((long)list.Count + more, Interpreter.MaxJoinedItems));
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
                Span<object> items = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);
                ref Cell cell = ref slots[loopSlot];
                if (cell.O != Number) cell.O = Number;
                for (int t = 0; t < total; t++)
                {
                    double x = first + t * every;
                    int i = (int)x;
                    if (i != x || (uint)i >= (uint)items.Length) return t;
                    cell.D = x;
                    Step(interpreter, module, element);
                    // An item that holds the value already is left alone: a write costs the collector's barrier, and
                    // a page written while it marks is one it looks at again.
                    items[i] = v;
                }
                return total;
            }
        }

        private sealed class TextSetStep(Statement fallback, Interpreter interpreter, Module module, MarkupElement element, int[] slots, int declares,
            string name, TextNode value, int fact) : TypedStep(fallback)
        {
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
            TextNode piece, int fact) : TypedStep(fallback)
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
            public override string Eval(ref NumberEnv env)
            {
                // Written into a buffer on the stack and made into one string: a whole number is written as Values.FormatNumber
                // writes it, without a string of its own first ("k{ $i % 50000 }" in a loop made two strings each turn).
                Span<char> buffer = stackalloc char[64];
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
                            if (!whole.TryFormat(buffer[n..], out int wrote, default, System.Globalization.CultureInfo.InvariantCulture)) return Parts(ref env);
                            n += wrote;
                            continue;
                        }
                        part = Values.FormatNumber(d);
                    }
                    if (part.Length > buffer.Length - n) return Parts(ref env);
                    part.CopyTo(buffer[n..]);
                    n += part.Length;
                }
                return new string(buffer[..n]);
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
            public override double Eval(ref NumberEnv env) => ReadMap(item, ref env) is double d ? d : Bail();
        }

        private sealed class MapNumberOr(TypedEntry item, NumberNode otherwise) : NumberNode
        {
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
            return new TypedForStep(first, it, module, e, range, ctx, from, to, by, loopSlot, own, body);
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
                for (int i = 0; i < total; i++)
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
            EvalContext ctx, NumberNode from, NumberNode to, NumberNode by, int loopSlot, int[] own, LoopStep[] body) : TypedStep(fallback)
        {
            // The loop's machine code (see FastBlocks.Native), once made, and whether making it was tried.
            private NativeLoop nativeLoop;
            private bool nativeTried;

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
                double start = from.Eval(ref env), end = to.Eval(ref env);
                object step = by == null ? null : Boxes.Of(by.Eval(ref env));
                NumberRange numbers;
                try
                {
                    numbers = interpreter.LoopRange(range, Boxes.Of(start), Boxes.Of(end), step, ctx) as NumberRange;
                }
                catch (Exception)
                {
                    // The first tier works it out again and says what is wrong.
                    numbers = null;
                }
                turns = 0;
                if (numbers == null) return (int)Bail();
                double first = numbers.Start, every = numbers.Step;
                int total = numbers.Count;
                turns = total;
                Cell[] slots = env.Slots;
                LoopStep only = body.Length == 1 ? body[0] : null;
                // Run is sealed on a typed statement: called through the type, it is a straight call, not a virtual one.
                TypedStep typed = only as TypedStep;
                int i = 0;
                // A sum kept in a number, the commonest loop of all: as machine code, which hands back the turn it
                // stopped at when the numbers can't answer.
                if (own.Length == 0 && typed is NumberSetStep set && Native.On && !interpreter.NoNative && total > 1)
                    i = Native.RunLoop(ref nativeLoop, ref nativeTried, set, slots, loopSlot, first, every, total);
                else if (own.Length == 0 && typed is ItemSetStep item && total > 1) i = item.Turns(slots, loopSlot, first, every, total);
                // A loop of appends: room for them all once the first has made the list the variable's own.
                AppendStep append = typed as AppendStep;
                if (total < 16) append = null;
                for (; i < total; i++)
                {
                    if (own.Length != 0) Reset(slots, own);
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
        }

        #endregion
    }
}
