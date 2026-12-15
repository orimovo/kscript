using System.Runtime.CompilerServices;

using KScript.Syntax;
using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    /// <summary>
    /// Compiles a block of statements into .NET delegates the first time it runs, so a loop or function body stops
    /// paying for reading its elements and walking its expression trees on every turn. Only the statements and
    /// expressions whose meaning is plain are compiled (variables, numbers, lists, maps, if, while, for, return);
    /// anything else runs through the interpreter as it always did, so a compiled block behaves exactly like an
    /// interpreted one, errors and their positions included. Not used under a debugger.
    /// <para>
    /// A block whose scope is thrown away when it ends (a function or loop body) and which holds nothing that could
    /// look its variables up by name (a lambda, an element the compiler doesn't know) is a <em>region</em>: the
    /// variables it declares live in an array, found by position, instead of in scopes found by name. The scopes the
    /// interpreter would make for its inner blocks are modelled by which slots each block owns: a block's slots are
    /// emptied when it starts, as a new scope would be, and a name is looked for from the innermost block outwards
    /// and then in the scope the region started in, which is the order the interpreter looks in.
    /// </para>
    /// </summary>
    internal enum Compilation
    {
        /// <summary>Regions, and loop-heavy regions compiled on to methods (see FastBlocks.Trees).</summary>
        Full,
        /// <summary>Regions, kept in the first tier.</summary>
        Regions,
        /// <summary>Compiled, with every variable in scopes.</summary>
        Scopes,
        Off,
    }

    internal sealed partial class FastBlocks
    {
        /// <summary>KSCRIPT_INTERPRET=1 turns compilation off, to compare against the interpreter.</summary>
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable(EnvironmentVariables.Interpret) != "1";

        /// <summary>KSCRIPT_NO_REGIONS=1 keeps every variable in scopes, to compare the two compiled forms.</summary>
        internal static readonly bool Regions = Environment.GetEnvironmentVariable(EnvironmentVariables.NoRegions) != "1";

        /// <summary>Where a compiled statement runs: its scope, and in a region the region's slots.</summary>
        internal readonly struct Env
        {
            public Env(Scope scope, Cell[] slots)
            {
                Scope = scope;
                Slots = slots;
            }

            public readonly Scope Scope;
            public readonly Cell[] Slots;
        }

        /// <summary>
        /// One variable of a region. A plain number is kept as the number itself, in <see cref="D"/>, with
        /// <see cref="O"/> set to <see cref="Number"/>, so a loop that only counts and adds makes no objects.
        /// </summary>
        internal struct Cell
        {
            public object O;
            public double D;

            /// <summary>The variable's value, or <see cref="Unset"/>.</summary>
            public readonly object Value
            {
                // Read for every variable a compiled body names: a call for each cost more than the read.
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                get => O == Number ? Boxes.Of(D) : O is ScopeVariables.OwnedList or ScopeVariables.OwnedText or ScopeVariables.OwnedNumber or SplitFields ? ScopeVariables.Read(O) : O;
            }
        }

        /// <summary>In a <see cref="Cell"/>: the value is the number beside it.</summary>
        internal static readonly object Number = new object();

        private static Cell[] Frame(int slots)
        {
            if (slots == 0) return Array.Empty<Cell>();
            var frame = new Cell[slots];
            for (int i = 0; i < frame.Length; i++) frame[i].O = Unset;
            return frame;
        }

        internal delegate bool? Statement(Env env, bool? chain);
        internal delegate object Expr(Env env);

        /// <summary>A slot that holds no variable: the name isn't declared in that block (yet).</summary>
        private static readonly object Unset = new object();

        private readonly Interpreter it;
        private readonly Module module;
        private readonly BlockTable blocks;
        private readonly BlockTable regions;
        private readonly BlockTable functions;

        internal FastBlocks(Interpreter interpreter, Module module)
        {
            it = interpreter;
            this.module = module;
            bool shared = interpreter.Options.Scripts != null;
            blocks = new BlockTable(shared);
            regions = new BlockTable(shared);
            functions = new BlockTable(shared);
            if (shared) ownedLambdas = new Dictionary<LambdaNode, LambdaBody>(ReferenceEqualityComparer.Instance);
            else weakLambdas = new ConditionalWeakTable<LambdaNode, LambdaBody>();
        }

        /// <summary>A lambda's <c>=&gt; value</c>, compiled for the place it was written (see <see cref="Lambda"/>).</summary>
        internal sealed record LambdaBody(DecodedText Origin, Expr Body, int Slots = -1)
        {
            public object Run(Scope scope) => Body(new Env(scope, null));

            // fn(n) => $n * 3, fn(n) => $n % 2 == 0: the body worked out on typed nodes when given a number (see FastBlocks.Numbers).
            internal NumberNode Number;
            internal TestNode Test;
            // With only its parameter, constants and operators, a numeric lambda needs no call frame or scope.
            internal bool ParameterOnly;
            // fn(n) => { id: $n, name: "Item {$n}" }: a map made straight from the item (see ItemMap).
            internal ItemMap Map;
            private int misses;
            // fn(a, b) => $a + $b == 10 given the items of one pick from ->combinations() or ->permutations(): the
            // comparison worked out on typed nodes, when it reads only its parameters, constants and operators.
            internal TestNode PickTest;
            private int pickMisses;

            /// <summary>
            /// The body's answer for one pick of numbers, with no frame and nothing made: false (having done nothing
            /// that shows) when the typed nodes can't answer, and the usual call then gives the answer or the error.
            /// </summary>
            public bool TryTestPick(ReadOnlySpan<double> values, out bool matched)
            {
                matched = false;
                if (PickTest == null || pickMisses > NumberMissesAllowed) return false;
                var env = new NumberEnv { Args = values };
                try
                {
                    matched = PickTest.Eval(ref env);
                    return true;
                }
                catch (NumberBail)
                {
                    pickMisses++;
                    return false;
                }
            }

            /// <summary>
            /// Whether a call's frame can be used again by the next call: 1 when nothing in the body can keep hold of
            /// it (no lambda inside captures it), -1 when something can, 0 until asked. Kept here, with the compiled
            /// body, so a lambda made again for each request doesn't look through its body again.
            /// </summary>
            internal int FrameKept;

            /// <summary>The body given one number, run typed: false (having done nothing) when the typed nodes can't answer.</summary>
            public bool TryNumber(Interpreter interpreter, Scope closure, double value, out object result)
            {
                result = null;
                if (misses > NumberMissesAllowed || Number == null && Test == null) return false;
                var env = new NumberEnv { Args = new ReadOnlySpan<double>(in value), Scope = closure, Depth = interpreter.CurrentDepth, Run = NewRun() };
                try
                {
                    result = Number != null ? Boxes.Of(Number.Eval(ref env)) : Test.Eval(ref env) ? Boxes.True : Boxes.False;
                    return true;
                }
                catch (NumberBail)
                {
                    misses++;
                    return false;
                }
            }

            /// <summary>Whether the body keeps its parameters in slots, so a call runs it with <see cref="RunWith"/> and makes no scope.</summary>
            public bool Slotted => Slots >= 0;

            /// <summary>
            /// A call of a body that keeps its parameters in slots: the values go into them, and the body runs with the
            /// closure as its scope. The call's own scope is made only if something asks for it (see CallerScope).
            /// </summary>
            public object RunWith(Scope closure, object[] values)
            {
                Cell[] frame = Frame(Slots);
                for (int i = 0; i < values.Length; i++) frame[i].O = values[i];
                frame[Slots - 1].O = null;
                return Body(new Env(closure, frame));
            }

            /// <summary>A call whose parameters' values are already in <paramref name="frame"/>, the rest of it unset.</summary>
            public object RunFrame(Scope closure, Cell[] frame)
            {
                frame[Slots - 1].O = null;
                return Body(new Env(closure, frame));
            }

            /// <summary>
            /// As <see cref="RunWith"/> for a call that gave <paramref name="args"/> as they are: the first
            /// <paramref name="parameters"/> fill the parameters, a missing one is null and any more are left out.
            /// </summary>
            public object RunArgs(Scope closure, object[] args, int parameters)
            {
                Cell[] frame = Frame(Slots);
                for (int i = 0; i < parameters; i++) frame[i].O = i < args.Length ? args[i] : null;
                frame[Slots - 1].O = null;
                return Body(new Env(closure, frame));
            }
        }

        // Kept as the blocks are (see BlockTable): weakly, unless the parsed scripts outlive this interpreter.
        private readonly ConditionalWeakTable<LambdaNode, LambdaBody> weakLambdas;
        private readonly Dictionary<LambdaNode, LambdaBody> ownedLambdas;

        /// <summary>
        /// The body of <c>fn(...) =&gt; value</c>, compiled once for every lambda made from that node, to run in the
        /// scope a call makes (its parameters declared in a child of the closure). It does what the interpreter's
        /// Evaluate of the body does; the parts the compiler doesn't know still go to the interpreter.
        /// </summary>
        internal LambdaBody Lambda(LambdaNode node, EvalContext ctx)
        {
            LambdaBody known;
            if (weakLambdas != null)
            {
                if (weakLambdas.TryGetValue(node, out known) && ReferenceEquals(known.Origin, ctx.Origin)) return known;
            }
            else
            {
                lock (ownedLambdas)
                {
                    if (ownedLambdas.TryGetValue(node, out known) && ReferenceEquals(known.Origin, ctx.Origin)) return known;
                }
            }
            var made = SlottedLambda(node, ctx) ?? new LambdaBody(ctx.Origin, Compile(node.Body, ctx, null));
            if (weakLambdas != null) weakLambdas.AddOrUpdate(node, made);
            else lock (ownedLambdas) ownedLambdas[node] = made;
            return made;
        }

        /// <summary>A function's <c>=&gt; value</c>, compiled to run in the scope a call makes (see Interpreter.CompiledValue).</summary>
        internal LambdaBody Value(ExprNode node, EvalContext ctx) => new LambdaBody(ctx.Origin, Compile(node, ctx, null));

        /// <summary>
        /// <c>fn(a, b) =&gt; value</c> compiled with its parameters in slots of a region of its own, when the body
        /// is an expression that sets nothing and makes no lambda; null when it isn't, or the region can't hold it.
        /// </summary>
        private LambdaBody SlottedLambda(LambdaNode node, EvalContext ctx)
        {
            if (node.Body is FunctionBlockNode || it.Options.Compile is not (Compilation.Full or Compilation.Regions)) return null;
            string[] names = node.Parameters.Select(p => p.Name).ToArray();
            if (names.Length == 0 || names.Length > 8 || names.Distinct(StringComparer.Ordinal).Count() != names.Length) return null;
            if (node.Body.DescendantsAndSelf().Any(n => n is AssignmentNode or LambdaNode or FunctionBlockNode)) return null;
            var region = new Region();
            var root = new Lex(region, null);
            foreach (string name in names)
            {
                root.Declare(name);
                region.Assign(name);
            }
            region.Parameters = names;
            region.OwnCell = region.Count++;
            Expr body;
            try
            {
                body = Compile(node.Body, ctx, root);
            }
            catch (Exception)
            {
                return null;
            }
            if (region.Refused) return null;
            var made = new LambdaBody(ctx.Origin, body, region.Count);
            if (names.Length == 1)
            {
                // Only a number or a comparison of numbers: anything else gives what the usual way gives.
                try
                {
                    made.Number = TypedNumber(node.Body, ctx, root, 1);
                    if (made.Number == null && node.Body is BinaryNode { Operator: "<" or "<=" or ">" or ">=" or "==" or "!=" })
                        made.Test = TypedTest(node.Body, ctx, root, 1);
                }
                catch (Exception)
                {
                    made.Number = null;
                    made.Test = null;
                }
                made.ParameterOnly = (made.Number != null || made.Test != null)
                    && !node.Body.DescendantsAndSelf().Any(n => n is CommandCallNode);
                made.Map = ItemMap.For(node.Body, names[0]);
            }
            else if (node.Body is BinaryNode { Operator: "<" or "<=" or ">" or ">=" or "==" or "!=" }
                && !node.Body.DescendantsAndSelf().Any(n => n is CommandCallNode))
            {
                // A comparison of the picked items (see LambdaBody.PickTest): anything else gives what the usual way gives.
                try
                {
                    made.PickTest = TypedTest(node.Body, ctx, root, names.Length);
                }
                catch (Exception)
                {
                    made.PickTest = null;
                }
            }
            return made;
        }

        /// <summary>
        /// A type's method <c>fn name(a, b) =&gt; value</c> compiled with its parameters, the record it runs on
        /// (<c>this</c>) and the loop item its type sits in each in a slot of a region of its own, so a call needs no
        /// scope for the record's fields or for itself (see UserFunction.DirectValue). Only for a value that reads
        /// nothing by name but its parameters and <c>.field</c>: any other may read a field as a variable, which only
        /// the method's scope holds. Null for those, or when the region can't hold the value.
        /// </summary>
        internal LambdaBody MethodValue(ExprNode value, string[] names, EvalContext ctx)
        {
            if (it.Options.Compile is not (Compilation.Full or Compilation.Regions)) return null;
            if (names.Length > 6 || Array.IndexOf(names, "this") >= 0 || !ReadsOnlyItsRecord(value, names)) return null;
            var slots = new string[names.Length + 2];
            names.CopyTo(slots, 0);
            slots[names.Length] = "this";
            slots[names.Length + 1] = DotMembers.LoopItemVariable;
            var region = new Region();
            var root = new Lex(region, null);
            foreach (string name in slots)
            {
                root.Declare(name);
                region.Assign(name);
            }
            region.Parameters = slots;
            region.OwnCell = region.Count++;
            Expr body;
            try
            {
                body = Compile(value, ctx, root);
            }
            catch (Exception)
            {
                return null;
            }
            return region.Refused ? null : new LambdaBody(ctx.Origin, body, region.Count);
        }

        // Whether a method's value is made of its parameters, plain literals, .field of its record and operators on those.
        private static bool ReadsOnlyItsRecord(ExprNode node, string[] names) => node switch
        {
            LiteralNode { FenceTag: null, Template: null, Kind: LiteralKind.Number or LiteralKind.String or LiteralKind.Bool or LiteralKind.Null } => true,
            VariableNode v => Array.IndexOf(names, v.Name) >= 0,
            LambdaNode { DotName: not null } dot => DotField(dot) is (_, null),
            BinaryNode { Operator: "+" or "-" or "*" or "/" or "%" or "%%" or "~/" or "==" or "!=" or "<" or "<=" or ">" or ">=" or "and" or "or" } b =>
                ReadsOnlyItsRecord(b.Left, names) && ReadsOnlyItsRecord(b.Right, names),
            UnaryNode { Operator: "-" or "not" } u => ReadsOnlyItsRecord(u.Operand, names),
            ConditionalNode c => ReadsOnlyItsRecord(c.Condition, names) && ReadsOnlyItsRecord(c.WhenTrue, names) && ReadsOnlyItsRecord(c.WhenFalse, names),
            _ => false,
        };

        /// <summary>
        /// A lambda body that is a map literal of the parameter itself, plain text, true or false, and "text {$item}"
        /// or "{$item} text": each map is made straight from the item, as the compiled literal would make it (the same
        /// shared names, <see cref="Values.JoinText"/> for the text), without a frame, a closure for each value or a
        /// call. <c>(1..=100)-&gt;map(fn(n) =&gt; { id: $n, name: "Item {$n}" })</c> spent a third of each item on those.
        /// </summary>
        internal sealed class ItemMap
        {
            private enum Kind : byte { Item, Constant, TextFirst, TextLast }

            private readonly string[] keys;
            private readonly Kind[] kinds;
            private readonly object[] constants;

            private ItemMap(string[] keys, Kind[] kinds, object[] constants)
            {
                this.keys = keys;
                this.kinds = kinds;
                this.constants = constants;
            }

            /// <summary>Whether <see cref="Make"/> takes <paramref name="item"/>: one that sharing leaves as it is.</summary>
            public static bool Takes(object item) => item is double or string or bool;

            public ScriptMap Make(object item)
            {
                var values = new object[keys.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    values[i] = kinds[i] switch
                    {
                        Kind.Item => item,
                        Kind.TextFirst => Values.JoinText((string)constants[i], item, textFirst: true),
                        Kind.TextLast => Values.JoinText((string)constants[i], item, textFirst: false),
                        _ => constants[i],
                    };
                }
                return ScriptMap.WithSharedNames(keys, values);
            }

            public static ItemMap For(ExprNode body, string parameter)
            {
                if (body is not MapNode map || map.Entries.Count == 0) return null;
                int count = map.Entries.Count;
                var keys = new string[count];
                var kinds = new Kind[count];
                var constants = new object[count];
                for (int i = 0; i < count; i++)
                {
                    MapEntryNode entry = map.Entries[i];
                    if (entry.Key == null || entry.KeyExpr != null) return null;
                    // Interned, as the compiled literal's names are.
                    keys[i] = string.Intern(entry.Key);
                    switch (entry.Value)
                    {
                        case VariableNode v when v.Name == parameter:
                            kinds[i] = Kind.Item;
                            break;
                        case LiteralNode { Kind: LiteralKind.String, FenceTag: null, Template: null } text:
                            kinds[i] = Kind.Constant;
                            constants[i] = text.Value;
                            break;
                        case LiteralNode { Kind: LiteralKind.Bool, FenceTag: null } flag:
                            kinds[i] = Kind.Constant;
                            constants[i] = flag.Value == "true" ? Boxes.True : Boxes.False;
                            break;
                        case LiteralNode { Kind: LiteralKind.String, FenceTag: null, Template: Template { Segments.Count: 2 } template }:
                        {
                            TemplateSegment first = template.Segments[0], last = template.Segments[1];
                            if (first.Kind == TemplateSegmentKind.Text && last.Kind == TemplateSegmentKind.Interpolation && last.Node is VariableNode after && after.Name == parameter)
                            {
                                kinds[i] = Kind.TextFirst;
                                constants[i] = first.Text;
                            }
                            else if (last.Kind == TemplateSegmentKind.Text && first.Kind == TemplateSegmentKind.Interpolation && first.Node is VariableNode before && before.Name == parameter)
                            {
                                kinds[i] = Kind.TextLast;
                                constants[i] = last.Text;
                            }
                            else return null;
                            break;
                        }
                        default:
                            return null;
                    }
                }
                return keys.Distinct(StringComparer.Ordinal).Count() == count ? new ItemMap(keys, kinds, constants) : null;
            }
        }

        /// <summary>
        /// The compiled blocks of one interpreter, by the statements they were compiled from. A compiled block holds
        /// its interpreter. Kept weakly by default, so a block goes when its statements do (code a long script made
        /// and dropped). But a server's interpreters share their parsed scripts (<see cref="Dependencies.ScriptCache"/>),
        /// which outlive every request: a weak table keeps a value for as long as its key lives, so those statements
        /// would hold each request's blocks, and through them its interpreter and everything it made, for good. There
        /// the blocks are held by the table alone, and go with the interpreter.
        /// </summary>
        private sealed class BlockTable
        {
            private readonly ConditionalWeakTable<IReadOnlyList<MarkupNode>, Block> weak;
            private readonly Dictionary<IReadOnlyList<MarkupNode>, Block> owned;

            public BlockTable(bool sharedStatements)
            {
                if (sharedStatements) owned = new Dictionary<IReadOnlyList<MarkupNode>, Block>(ReferenceEqualityComparer.Instance);
                else weak = new ConditionalWeakTable<IReadOnlyList<MarkupNode>, Block>();
            }

            public bool TryGetValue(IReadOnlyList<MarkupNode> nodes, out Block block)
            {
                if (weak != null) return weak.TryGetValue(nodes, out block);
                lock (owned)
                {
                    return owned.TryGetValue(nodes, out block);
                }
            }

            /// <summary>The block kept for <paramref name="nodes"/>, compiled with <paramref name="compile"/> the first time.</summary>
            public Block GetValue(IReadOnlyList<MarkupNode> nodes, Func<IReadOnlyList<MarkupNode>, Block> compile)
            {
                if (weak != null) return weak.GetValue(nodes, list => compile(list));
                lock (owned)
                {
                    if (owned.TryGetValue(nodes, out Block known)) return known;
                }
                // Compiled outside the lock, as the weak table does: compiling a block can ask for the blocks inside it.
                Block made = compile(nodes);
                lock (owned)
                {
                    if (owned.TryGetValue(nodes, out Block known)) return known;
                    owned[nodes] = made;
                    return made;
                }
            }
        }

        #region Blocks

        /// <summary>What <see cref="Get"/> gave for a function's body, kept by the function.</summary>
        internal sealed record Compiled(FastBlocks Fast, Compilation Mode, Block Block);

        /// <summary>A block of statements, compiled.</summary>
        internal abstract class Block
        {
            public abstract ControlSignal Run(Scope scope);

            /// <summary>
            /// For a function's body: as <see cref="Run"/>, but a return may come back as its value with no signal
            /// (null then, and <paramref name="returned"/> set), saving the signal a call would make and drop.
            /// </summary>
            public virtual ControlSignal RunFunction(Scope scope, out object returned)
            {
                returned = null;
                return Run(scope);
            }

            /// <summary>
            /// A function's body for a call that gave every parameter: as <see cref="RunFunction"/> in a child of
            /// <paramref name="closure"/> that declares <paramref name="names"/> with <paramref name="values"/>. A
            /// compiled method makes that scope only when something could see it (see FastBlocks.Trees).
            /// </summary>
            public virtual ControlSignal RunCall(Scope closure, string[] names, object[] values, out object returned)
            {
                Scope scope = closure.Child();
                scope.DeclareFresh(names, values);
                return RunFunction(scope, out returned);
            }
        }

        private sealed class NotCompiled : Block
        {
            public static readonly NotCompiled Instance = new NotCompiled();
            public override ControlSignal Run(Scope scope) => throw new InvalidOperationException();
        }

        private static ControlSignal RunStatements(Statement[] all, Env env)
        {
            bool? chain = null;
            for (int i = 0; i < all.Length; i++)
            {
                chain = all[i](env, chain);
                if (Interpreter.Pending is ControlSignal signal)
                {
                    Interpreter.Pending = null;
                    return signal;
                }
            }
            return null;
        }

        /// <summary>Statements whose variables live in scopes, as the interpreter's do.</summary>
        private sealed class ScopeBlock : Block
        {
            private readonly Statement[] statements;

            public ScopeBlock(Statement[] statements) => this.statements = statements;

            public override ControlSignal Run(Scope scope) => RunStatements(statements, new Env(scope, null));
        }

        /// <summary>A region: the variables its blocks declare live in slots.</summary>
        private sealed class RegionBlock : Block
        {
            private readonly Statement[] statements;
            private readonly int slots;
            private readonly string[] parameters;

            public RegionBlock(Statement[] statements, int slots, string[] parameters = null)
            {
                this.statements = statements;
                this.slots = slots;
                this.parameters = parameters;
            }

            public override ControlSignal Run(Scope scope)
            {
                ControlSignal signal = RunStatements(statements, new Env(scope, Frame(slots)));
                return signal == Returning ? new ReturnSignal(TakeReturned()) : signal;
            }

            public override ControlSignal RunFunction(Scope scope, out object returned)
            {
                ControlSignal signal = RunStatements(statements, new Env(scope, Frame(slots)));
                return Taken(signal, out returned);
            }

            // The slots of the script's variables this copy of a loop borrows (see Borrowing), and of what is known of each.
            public int[] Borrowed;
            public int[] Facts;

            public ControlSignal RunBorrowing(Scope scope, Borrowing borrowing)
            {
                Cell[] frame = Frame(slots);
                string[] names = borrowing.Names;
                var owners = new Scope[names.Length];
                for (int i = 0; i < names.Length; i++)
                {
                    owners[i] = scope.TryBorrow(names[i], borrowing.Assigned[i], borrowing.Appends[i], out object stored, out bool constant, out string type);
                    if (owners[i] == null) continue;
                    frame[borrowing.Cells[i]].O = stored;
                    frame[borrowing.Facts[i]].O = new Lent { Owner = owners[i], Const = constant, Type = type };
                }
                ControlSignal signal;
                try
                {
                    signal = RunStatements(statements, new Env(scope, frame));
                }
                finally
                {
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (owners[i] == null || !borrowing.Assigned[i] && !borrowing.Changed[i]) continue;
                        Cell cell = frame[borrowing.Cells[i]];
                        // Given back already, part way (see RegionAssignment).
                        if (cell.O == Unset) continue;
                        owners[i].GiveBack(names[i], cell.O == Number ? Boxes.Of(cell.D) : cell.O);
                    }
                }
                return signal == Returning ? new ReturnSignal(TakeReturned()) : signal;
            }

            /// <summary>
            /// A call that gave every parameter: the values go straight into the parameters' slots and the statements run
            /// with the closure as their scope. The call's own scope is made only if something asks for it (see CallerScope).
            /// </summary>
            public override ControlSignal RunCall(Scope closure, string[] names, object[] values, out object returned)
            {
                if (parameters == null || !ReferenceEquals(names, parameters) && !names.AsSpan().SequenceEqual(parameters))
                    return base.RunCall(closure, names, values, out returned);
                Cell[] frame = Frame(slots);
                for (int i = 0; i < values.Length; i++) frame[i].O = values[i];
                // Null, not Unset: a call's scope that hasn't been made yet.
                frame[slots - 1].O = null;
                ControlSignal signal = RunStatements(statements, new Env(closure, frame));
                return Taken(signal, out returned);
            }

            public int Slots => slots;
            public string[] Parameters => parameters;

            /// <summary>The body run with numbers only, for a function's body that only works one out (see FastBlocks.Numbers).</summary>
            public NumberCode NumberBody;
            private int numberMisses;

            /// <summary>A call <see cref="NumberBody"/> gave back: after a few, the body runs the usual way only.</summary>
            public void Missed()
            {
                if (++numberMisses > NumberMissesAllowed) NumberBody = null;
            }

            /// <summary>A call whose parameters' values are already in the first slots of <paramref name="frame"/> (see <see cref="RunCall"/>).</summary>
            public ControlSignal RunFrame(Scope closure, Cell[] frame, out object returned)
            {
                // Null, not Unset: a call's scope that hasn't been made yet.
                frame[slots - 1].O = null;
                ControlSignal signal = RunStatements(statements, new Env(closure, frame));
                return Taken(signal, out returned);
            }

            private static ControlSignal Taken(ControlSignal signal, out object returned)
            {
                if (signal == Returning)
                {
                    returned = TakeReturned();
                    return null;
                }
                returned = null;
                return signal;
            }
        }

        /// <summary>Whether a call can put the values of <paramref name="names"/> straight into <paramref name="block"/>'s slots (see UserFunction.Direct).</summary>
        internal static bool TakesFrame(Block block, string[] names, out int slots)
        {
            slots = 0;
            if (block is not RegionBlock { Parameters: string[] parameters } region || !names.AsSpan().SequenceEqual(parameters)) return false;
            slots = region.Slots;
            return true;
        }

        /// <summary>Runs a block <see cref="TakesFrame"/> allowed with the call's own frame.</summary>
        internal static ControlSignal RunFrame(Block block, Scope closure, Cell[] frame, out object returned) =>
            ((RegionBlock)block).RunFrame(closure, frame, out returned);

        /// <summary>A frame for a call: every slot unset.</summary>
        internal static Cell[] NewFrame(int slots) => Frame(slots);

        /// <summary>
        /// A frame for a call that sets the first <paramref name="given"/> slots itself: only the rest are made unset,
        /// as every write of a reference pays for the collector's barrier.
        /// </summary>
        private static Cell[] FrameFor(int slots, int given)
        {
            var frame = new Cell[slots];
            // The last slot is the call's scope, which RunFrame sets to null itself.
            for (int i = given; i < frame.Length - 1; i++) frame[i].O = Unset;
            return frame;
        }

        /// <summary>A frame made ready to be used again: every slot unset, as <see cref="NewFrame"/> makes it.</summary>
        internal static void Clear(Cell[] frame)
        {
            for (int i = 0; i < frame.Length; i++)
            {
                frame[i].O = Unset;
                frame[i].D = 0;
            }
        }

        private static object TakeReturned()
        {
            object value = ReturnedValue;
            ReturnedValue = null;
            return value;
        }

        /// <summary>
        /// The scope a region's code hands to what it calls: the call's own scope, with its parameters, for a function's
        /// body run without one (see RegionBlock.RunCall), made the first time it is asked for; else the region's scope.
        /// </summary>
        private static Scope CallerScope(Env env, Lex lex)
        {
            if (lex == null) return env.Scope;
            Region region = lex.Region;
            if (region.Parameters == null) return env.Scope;
            Cell[] cells = env.Slots;
            object held = cells[region.OwnCell].O;
            if (held is Scope made) return made;
            if (held != null) return env.Scope;
            string[] names = region.Parameters;
            var values = new object[names.Length];
            for (int i = 0; i < values.Length; i++) values[i] = cells[i].Value;
            Scope scope = env.Scope.Child();
            scope.DeclareFresh(names, values);
            cells[region.OwnCell].O = scope;
            return scope;
        }

        /// <summary>
        /// The block, compiled; null when it declares functions or types, which the interpreter hoists.
        /// <paramref name="scratch"/> says the scope is the block's own and is thrown away after it, so the block may
        /// be a region.
        /// </summary>
        internal Block Get(IReadOnlyList<MarkupNode> nodes, bool scratch)
        {
            // Looked up before GetValue, which would make a new delegate on every call of a function.
            if (scratch && it.Options.Compile is Compilation.Full or Compilation.Regions)
            {
                if (!regions.TryGetValue(nodes, out Block region)) region = regions.GetValue(nodes, CompileRegion);
                if (region is not NotCompiled) return region;
            }
            if (!blocks.TryGetValue(nodes, out Block block)) block = blocks.GetValue(nodes, list => CompileBlock(list) ?? NotCompiled.Instance);
            return block is NotCompiled ? null : block;
        }

        /// <summary>
        /// <see cref="Get"/> with scratch for the body of a function whose parameters are <paramref name="names"/>
        /// (null when they can't be declared together): its method can run a call before the call's scope is made.
        /// </summary>
        internal Block GetFunction(IReadOnlyList<MarkupNode> nodes, string[] names)
        {
            if (names == null || it.Options.Compile is not (Compilation.Full or Compilation.Regions)) return Get(nodes, scratch: true);
            if (!functions.TryGetValue(nodes, out Block function))
                function = functions.GetValue(nodes, list => CompileFunctionRegion(list, names));
            return function is NotCompiled ? Get(nodes, scratch: true) : function;
        }

        private Block CompileBlock(IReadOnlyList<MarkupNode> nodes)
        {
            if (!Plain(nodes)) return null;
            var statements = new List<Statement>();
            MarkupElement[] elements = nodes.OfType<MarkupElement>().ToArray();
            for (int i = 0; i < elements.Length; i++)
            {
                MarkupElement e = elements[i];
                // An <else> after a <for> reads whether it looped, which a loop region doesn't hand back.
                bool chained = i + 1 < elements.Length && elements[i + 1].Name is "else" or "elif";
                statements.Add((chained ? null : LoopRegion(e)) ?? CompileStatement(e, null));
            }
            return new ScopeBlock(statements.ToArray());
        }

        /// <summary>
        /// A loop among statements whose variables live in scopes (a script's own top level, a page): the loop on its
        /// own is a region, since its scope, and every scope inside it, goes when it ends. Its variables then live in
        /// slots and the method tier can compile it, as it would in a function. Null when the loop can't be one.
        /// </summary>
        private Statement LoopRegion(MarkupElement e)
        {
            if (e.Name is not ("for" or "while") || it.Options.Compile is not (Compilation.Full or Compilation.Regions)) return null;
            var nodes = new MarkupNode[] { e };
            Block region;
            try
            {
                region = regions.GetValue(nodes, CompileRegion);
            }
            catch (Exception)
            {
                return null;
            }
            if (region is NotCompiled) return null;
            Interpreter interpreter = it;
            // Loops that append stay in the region tier even under full compilation. They can
            // borrow the script's variables under the same safeguards as other region loops.
            Borrowing borrowing = region is RegionBlock ? Borrow(e, nodes) : null;
            // The loop's own statement in the region counts its step and places its errors, so this one doesn't.
            return (env, _) =>
            {
                GC.KeepAlive(nodes);
                ControlSignal signal = borrowing != null && interpreter.Options.Debugger == null && !interpreter.HasSpawned
                    && (borrowing.Calls == null || borrowing.CallsReachNothing(env.Scope))
                    ? borrowing.Block.RunBorrowing(env.Scope, borrowing)
                    : region.Run(env.Scope);
                if (signal != null) Interpreter.Pending = signal;
                return null;
            };
        }

        // The loops the interpreter runs among a script's statements, compiled as LoopRegion compiles them; NoLoop for
        // one that can't be.
        // Made when first used: a weak table costs to make, and most modules a server makes never need it.
        private ConditionalWeakTable<MarkupElement, Statement> topLoopsTable;
        private ConditionalWeakTable<MarkupElement, Statement> topLoops => LazyInitializer.EnsureInitialized(ref topLoopsTable);
        private static readonly Statement NoLoop = (_, _) => null;

        /// <summary>
        /// Runs a &lt;for&gt; or &lt;while&gt; among statements the interpreter runs itself (a script that declares
        /// functions or imports, whose statements aren't compiled together) as a compiled loop, as <see cref="LoopRegion"/>
        /// would among compiled ones. False, with nothing run, when it can't be one. A return, break or continue it
        /// gives is left in <see cref="Interpreter.Pending"/>, as the interpreter's own would be.
        /// </summary>
        internal bool TryRunLoop(MarkupElement e, Scope scope)
        {
            if (e.Name is not ("for" or "while")) return false;
            Statement loop = topLoops.GetValue(e, element => LoopRegion(element) ?? NoLoop);
            if (ReferenceEquals(loop, NoLoop)) return false;
            loop(new Env(scope, Array.Empty<Cell>()), null);
            return true;
        }

        /// <summary>
        /// A top-level loop's copy that keeps the script's variables it uses in its slots while it runs, rather than
        /// looking each up in the scope at every step: they are read in when it starts and the ones it sets are put
        /// back when it ends, however it ends. Only for a loop nothing else can look in on while it runs: no lambdas,
        /// no &lt;echo&gt;, nothing left to the interpreter, and (checked as it starts) no debugger or spawned
        /// function. Its only calls are of what a variable it never sets holds, <c>$add($t)</c>, and only while that is
        /// a lambda that reaches nothing the loop sets (see <see cref="CallsReachNothing"/>). A variable that is const,
        /// typed or a record's field, when the loop sets it, stays in the scope.
        /// </summary>
        private sealed class Borrowing
        {
            public RegionBlock Block;
            public string[] Names;
            public int[] Cells;
            public bool[] Assigned;
            // Changed through an item ($counts[$i] = v), which may copy it into its slot: given back too.
            public bool[] Changed;
            // Set only by += [...], so a list declared with a type of item can be borrowed (see Scope.TryBorrow).
            public bool[] Appends;
            // Where each one's Lent is kept, for an item set in it to be checked without asking the scope.
            public int[] Facts;
            // The variables the loop calls, $add(...), and how many values each call gives; null when it calls none.
            public string[] Calls;
            public int[] Given;
            // Every name the loop sets, its own items included: what a lambda it calls must not read.
            public HashSet<string> Set;
            // The lambda each call last found, already vetted: a loop run again asks only that it is the same one.
            private LambdaNode[] vetted;

            /// <summary>
            /// Whether every variable the loop calls holds, as it starts, a lambda that can't tell the loop's
            /// variables are in slots: one that takes exactly the values given, with no types to convert them, whose
            /// value is made of its parameters, plain literals, operators and variables the loop never sets. The
            /// loop never sets the variable either, so it holds that lambda until the loop ends.
            /// </summary>
            public bool CallsReachNothing(Scope scope)
            {
                vetted ??= new LambdaNode[Calls.Length];
                for (int i = 0; i < Calls.Length; i++)
                {
                    if (!scope.TryGet(Calls[i], out object held) || held is not Lambda lambda) return false;
                    LambdaNode node = lambda.Node;
                    if (ReferenceEquals(vetted[i], node)) continue;
                    if (node.DotName != null || node.Parameters.Count != Given[i] || node.Body is not ExprNode body || node.Body is FunctionBlockNode) return false;
                    var own = new string[node.Parameters.Count];
                    for (int p = 0; p < own.Length; p++)
                    {
                        if (node.Parameters[p].Type != null) return false;
                        own[p] = node.Parameters[p].Name;
                    }
                    if (!ReachesNothing(body, own, Set)) return false;
                    vetted[i] = node;
                }
                return true;
            }

            private static bool ReachesNothing(ExprNode node, string[] own, HashSet<string> set) => node switch
            {
                LiteralNode { FenceTag: null, Template: null, Kind: LiteralKind.Number or LiteralKind.String or LiteralKind.Bool or LiteralKind.Null } => true,
                VariableNode v => Array.IndexOf(own, v.Name) >= 0 || !set.Contains(v.Name),
                BinaryNode { Operator: "+" or "-" or "*" or "/" or "%" or "%%" or "~/" or "==" or "!=" or "<" or "<=" or ">" or ">=" or "and" or "or" } b =>
                    ReachesNothing(b.Left, own, set) && ReachesNothing(b.Right, own, set),
                UnaryNode { Operator: "-" or "not" } u => ReachesNothing(u.Operand, own, set),
                ConditionalNode c => ReachesNothing(c.Condition, own, set) && ReachesNothing(c.WhenTrue, own, set) && ReachesNothing(c.WhenFalse, own, set),
                _ => false,
            };
        }

        /// <summary>What a borrowed variable's scope says of it, asked once as the loop starts (see Borrowing).</summary>
        private sealed class Lent
        {
            public Scope Owner;
            public bool Const;
            public string Type;
        }

        private Borrowing Borrow(MarkupElement e, MarkupNode[] nodes)
        {
            if (it.Options.Scripts != null) return null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            var appended = new HashSet<string>(StringComparer.Ordinal);
            var changed = new HashSet<string>(StringComparer.Ordinal);
            var calls = new Dictionary<string, int>(StringComparer.Ordinal);
            var items = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                if (!Sealed(e, names, assigned, appended, changed, calls, items) || names.Count == 0) return null;
                // A variable the loop both calls and sets may come to hold anything.
                if (calls.Keys.Any(n => assigned.Contains(n) || appended.Contains(n) || changed.Contains(n) || items.Contains(n))) return null;
                string[] borrowed = names.ToArray();
                if (CompileRegion(nodes, null, borrowed) is not RegionBlock block || block.Borrowed == null) return null;
                return new Borrowing
                {
                    Block = block,
                    Names = borrowed,
                    Cells = block.Borrowed,
                    Assigned = borrowed.Select(n => assigned.Contains(n) || appended.Contains(n)).ToArray(),
                    Changed = borrowed.Select(n => changed.Contains(n)).ToArray(),
                    Appends = borrowed.Select(n => appended.Contains(n) && !assigned.Contains(n)).ToArray(),
                    Facts = block.Facts,
                    Calls = calls.Count == 0 ? null : calls.Keys.ToArray(),
                    Given = calls.Count == 0 ? null : calls.Values.ToArray(),
                    Set = new HashSet<string>(assigned.Concat(appended).Concat(changed).Concat(items), StringComparer.Ordinal),
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static readonly HashSet<string> SealedStatements = new HashSet<string>(StringComparer.Ordinal)
        {
            "do", "if", "elif", "else", "while", "for", "break", "continue",
        };

        // Whether the loop's code can only reach its own variables (see Borrowing), and the names it uses.
        private bool Sealed(MarkupElement e, HashSet<string> names, HashSet<string> assigned, HashSet<string> appended, HashSet<string> changed,
            Dictionary<string, int> calls, HashSet<string> items)
        {
            if (!SealedStatements.Contains(e.Name)) return false;
            foreach (MarkupAttribute attribute in e.Attributes)
            {
                if (attribute.Value == null) return false;
                if (e.Name == "for" && attribute.Name is "each" or "at")
                {
                    foreach (string item in attribute.ValueText.Split(',')) items.Add(item.Trim().TrimStart('$'));
                    continue;
                }
                if (!SealedCode(it.GetParse(module, attribute.Value, Interpreter.ParseMode.Expression), names, assigned, appended, changed, NoExtensions, calls)) return false;
            }
            if (e.Name == "do")
            {
                DecodedText content = it.ContentOf(module, e);
                if (content != null && content.Value.Trim().Length > 0
                    && !SealedCode(it.GetParse(module, content, Interpreter.ParseMode.Statements), names, assigned, appended, changed, NoExtensions, calls)) return false;
            }
            foreach (MarkupNode child in e.Children)
            {
                if (child is MarkupElement inner && !Sealed(inner, names, assigned, appended, changed, calls, items)) return false;
            }
            return true;
        }

        // No method of a module's extensions can stand in for a core one (see Interpreter.CoreMethod).
        private bool NoExtensions => module.Extensions.Count == 0 && (module.ProjectExtensions == null || module.ProjectExtensions.Modules.Count == 0);

        private static bool SealedCode(ParseResult parsed, HashSet<string> names, HashSet<string> assigned, HashSet<string> appended, HashSet<string> changed,
            bool counts, Dictionary<string, int> calls)
        {
            if (parsed.Errors.Count > 0) return false;
            foreach (ExprNode root in parsed.Nodes)
            {
                foreach (ExprNode node in root.DescendantsAndSelf())
                {
                    switch (node)
                    {
                        case LiteralNode { FenceTag: null, Template: null }:
                        case IndexNode or UnaryNode or BinaryNode or ListNode or MapNode or MapEntryNode or RangeNode or ConditionalNode:
                            break;
                        // "k{ $i % 50 }": text with values in it, each of them sealed too.
                        case LiteralNode { FenceTag: null, Template: Template template }:
                            foreach (TemplateSegment segment in template.Segments)
                            {
                                if (segment.Kind == TemplateSegmentKind.Text) continue;
                                if (segment.Kind != TemplateSegmentKind.Interpolation || segment.Expression == null
                                    || !SealedCode(segment.Expression, names, assigned, appended, changed, counts, calls)) return false;
                            }
                            break;
                        case VariableNode v:
                            names.Add(v.Name);
                            break;
                        // $add($t): a call of what a variable holds, vetted as the loop starts (see Borrowing.CallsReachNothing).
                        case CallNode { Callee: VariableNode callee, Arguments.Count: > 0 } call
                            when !calls.TryGetValue(callee.Name, out int given) || given == call.Arguments.Count:
                            calls[callee.Name] = call.Arguments.Count;
                            break;
                        case ArgumentNode { Name: null, Flag: false, Value: not null }:
                            break;
                        // $word->count() of a variable: the core method, which reaches nothing else.
                        case MethodCallNode { Name: "count", NullSafe: false, Arguments.Count: 0, Target: VariableNode } when counts:
                            break;
                        case AssignmentNode { Target: VariableNode or IdentifierNode } a:
                            names.Add(a.Name);
                            (a.Operator == "+=" && a.Value is ListNode ? appended : assigned).Add(a.Name);
                            break;
                        // $counts[$i] = v: a change may copy the list into the slot (see Ownership), so it is given back.
                        case AssignmentNode { Target: IndexNode } through when Root(through.Target) is VariableNode or IdentifierNode:
                            changed.Add(through.Name);
                            break;
                        default:
                            return false;
                    }
                }
            }
            return true;
        }

        private NumberCode TryNumberBody(IReadOnlyList<MarkupNode> nodes, Lex root, int count)
        {
            try
            {
                return NumberBody(nodes, root, count);
            }
            catch (Exception)
            {
                // Failure to specialize still leaves the ordinary statements available.
                return null;
            }
        }

        private Block CompileFunctionRegion(IReadOnlyList<MarkupNode> nodes, string[] names)
        {
            // Numeric calls pass their arguments in the region's slots. Try that representation
            // before building a method that would need an object array and a scope per call.
            if (it.Options.Compile == Compilation.Full && nodes.OfType<MarkupElement>().All(e => e.Name is "if" or "elif" or "else" or "return")
                && CompileRegion(nodes, names, numericOnly: true) is RegionBlock numeric)
                return numeric;
            return CompileRegion(nodes, names);
        }

        private static (int[] Cells, int[] Facts) BorrowedSlots(Lex root, string[] borrowed)
        {
            if (borrowed == null) return (null, null);
            Region region = root.Region;
            // Reserve slots for the script variables the loop borrows and their type facts.
            int[] cells = borrowed.Select(root.Declare).ToArray();
            region.Borrowed = new HashSet<string>(borrowed, StringComparer.Ordinal);
            int[] facts = borrowed.Select(_ => region.Count++).ToArray();
            region.Facts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < borrowed.Length; i++) region.Facts[borrowed[i]] = facts[i];
            return (cells, facts);
        }

        private Block CompileRegion(IReadOnlyList<MarkupNode> nodes) => CompileRegion(nodes, null);

        private Block CompileRegion(IReadOnlyList<MarkupNode> nodes, string[] parameters, string[] borrowed = null, bool numericOnly = false)
        {
            if (!Plain(nodes)) return NotCompiled.Instance;
            var region = new Region();
            var root = new Lex(region, null);
            // A slotted function's parameters are the region's first slots.
            bool slotted = parameters != null && (numericOnly || it.Options.Compile == Compilation.Regions)
                && parameters.Distinct(StringComparer.Ordinal).Count() == parameters.Length;
            if (numericOnly && !slotted) return NotCompiled.Instance;
            if (slotted)
            {
                foreach (string parameter in parameters)
                {
                    root.Declare(parameter);
                    region.Assign(parameter);
                }
            }
            try
            {
                if (!Declare(nodes, root)) return NotCompiled.Instance;
                // Loop compilers can import raw cells. Keep their text values materialized.
                if (region.Rejoined != null && HasLoop(nodes)) region.Rejoined = null;
                var (borrowedCells, factCells) = BorrowedSlots(root, borrowed);
                if (slotted)
                {
                    // A parameter the body sets again would part from the scope made for it, so such a body keeps scopes.
                    if (parameters.Any(p => region.Assigned[p] != 1)) return numericOnly ? NotCompiled.Instance : CompileRegion(nodes, null);
                    region.Parameters = parameters;
                    region.OwnCell = region.Count++;
                }
                NumberCode numbers = slotted ? TryNumberBody(nodes, root, parameters.Length) : null;
                if (numericOnly && numbers == null) return NotCompiled.Instance;
                var statements = new List<Statement>();
                foreach (MarkupNode node in nodes)
                {
                    if (node is MarkupElement e) statements.Add(CompileStatement(e, root));
                }
                if (region.Refused || borrowed != null && region.Opaque) return NotCompiled.Instance;
                var block = new RegionBlock(statements.ToArray(), region.Count, region.Parameters)
                {
                    Borrowed = borrowedCells, Facts = factCells, NumberBody = numbers
                };
                return numericOnly ? block : AddMethodTier(block, region, nodes, parameters);
            }
            catch (Exception)
            {
                return NotCompiled.Instance;
            }
        }

        private Block AddMethodTier(RegionBlock block, Region region, IReadOnlyList<MarkupNode> nodes, string[] parameters)
        {
            if (!RuntimeFeature.IsDynamicCodeCompiled || it.Options.Compile != Compilation.Full || region.Appends) return block;
            if (parameters != null) return new TieredBlock(block, region.Count, nodes, HasLoop(nodes), parameters, BuildFunction);
            return new TieredBlock(block, region.Count, nodes, HasLoop(nodes), BuildTree);
        }

        // No imports, functions or types: those the interpreter hoists before the statements run.
        private bool Plain(IReadOnlyList<MarkupNode> nodes)
        {
            foreach (MarkupNode node in nodes)
            {
                if (node is MarkupElement e && (e.Name is "import" or "fn" or "extend" or "type" or "enum" or "error" or "job" or "event"
                    || module.DefinitionOf(e)?.Hoisted == true)) return false;
            }
            return true;
        }

        /// <summary>A body: compiled when it can be, else run by the interpreter. It runs in a new child scope.</summary>
        private Func<Scope, ControlSignal> ScopeBody(MarkupElement e)
        {
            IReadOnlyList<MarkupNode> children = e.Children;
            Block block = Get(children, scratch: true);
            if (block != null) return block.Run;
            return scope => it.ExecuteNodesSignalled(children, scope, module, scratch: true);
        }

        #endregion

        #region Regions

        private sealed class Region
        {
            public int Count;
            // Set when something in the region needs its variables by name; the block is then compiled with scopes.
            public bool Refused;
            public readonly HashSet<string> Names = new HashSet<string>(StringComparer.Ordinal);
            // How many places set each name: a lambda may read a region's variable only when it is set in one place.
            public readonly Dictionary<string, int> Assigned = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly List<(LambdaNode Lambda, string[] Reads, HashSet<string> Visible)> Lambdas =
                new List<(LambdaNode, string[], HashSet<string>)>();
            // The lambdas that can keep a copy of the region's variables, made when they are: see Settle.
            public readonly HashSet<LambdaNode> SafeLambdas = new HashSet<LambdaNode>(ReferenceEqualityComparer.Instance);

            public void Assign(string name) => Assigned[name] = Assigned.TryGetValue(name, out int n) ? n + 1 : 1;

            // A function's body whose parameters are its first slots (see RegionBlock.RunCall): their names, and the cell
            // after the variables', which holds the call's scope once something has asked for it.
            public string[] Parameters;
            public int OwnCell = -1;

            // Whether <c>+=</c> gives a variable a list or text, which the first tier builds up in place (in a slot or in
            // the scope): the method tier, which keeps values in locals and reads them as it likes, would copy them each
            // time, so such a region stays in the first tier.
            public bool Appends;
            public HashSet<string> Rejoined;

            // Something in the region is left to the interpreter, which may look in the scope by name.
            public bool Opaque;

            // The script's variables this copy of a loop keeps in slots (see Borrowing): still the scope's, so a type
            // declared for one is still checked.
            public HashSet<string> Borrowed;
            public Dictionary<string, int> Facts;
        }

        /// <summary>The region's declarations, then which of its lambdas may keep a copy of its variables.</summary>
        private bool Declare(IReadOnlyList<MarkupNode> nodes, Lex root)
        {
            if (!Declarations(nodes, root)) return false;
            Region region = root.Region;
            // A lambda keeps the scope it was made in. In a region it gets a copy of the variables as they are then,
            // which is the same thing when each variable it reads is set once, before it, and never again: a loop's
            // body starts with fresh variables each time round, as a new scope would.
            foreach ((LambdaNode lambda, string[] reads, HashSet<string> visible) in region.Lambdas)
            {
                bool safe = reads.All(name => !region.Names.Contains(name)
                    || visible.Contains(name) && region.Assigned.TryGetValue(name, out int n) && n == 1);
                if (!safe) continue;
                foreach (LambdaNode inner in lambda.DescendantsAndSelf().OfType<LambdaNode>()) region.SafeLambdas.Add(inner);
            }
            return true;
        }

        private static void Vet(ExprNode node, Lex lex)
        {
            if (node == null) return;
            foreach (LambdaNode lambda in node.DescendantsAndSelf().OfType<LambdaNode>())
            {
                // A body of statements can set any variable, and what it reads isn't in the expression to be seen.
                if (lambda.DescendantsAndSelf().Any(n => n is AssignmentNode or FunctionBlockNode)) continue;
                string[] reads = lambda.DescendantsAndSelf()
                    .Select(n => n switch { VariableNode v => v.Name, IdentifierNode i => i.Name, _ => null })
                    .Where(n => n != null && lambda.Parameters.All(p => p.Name != n)).Distinct().ToArray();
                var visible = new HashSet<string>(StringComparer.Ordinal);
                for (Lex l = lex; l != null; l = l.Parent) visible.UnionWith(l.Slots.Keys);
                lex.Region.Lambdas.Add((lambda, reads, visible));
            }
        }

        private static void CountAssignments(ExprNode node, Region region)
        {
            foreach (AssignmentNode a in node.DescendantsAndSelf().OfType<AssignmentNode>())
            {
                if (a.Target is not (VariableNode or IdentifierNode)) continue;
                region.Assign(a.Name);
                if (PrefixSource(a.Value, out _) is string list)
                    (region.Rejoined ??= new(StringComparer.Ordinal)).Add(list);
                if (a.Operator == "+=" && a.Value is ListNode or LiteralNode { Kind: LiteralKind.String }) region.Appends = true;
            }
        }

        private static bool UnsafeLambda(ExprNode node, Lex lex) =>
            node.DescendantsAndSelf().Any(n => n is LambdaNode l && !lex.Region.SafeLambdas.Contains(l));

        /// <summary>A block inside a region, and the slots of the names it declares.</summary>
        private sealed class Lex
        {
            public Lex(Region region, Lex parent)
            {
                Region = region;
                Parent = parent;
            }

            public readonly Region Region;
            public readonly Lex Parent;
            public readonly Dictionary<string, int> Slots = new Dictionary<string, int>(StringComparer.Ordinal);
            // The blocks inside this one, in the order Declarations met them, for the compile pass to take in turn.
            public readonly Dictionary<MarkupElement, Lex> Children = new Dictionary<MarkupElement, Lex>();

            public int Declare(string name)
            {
                if (Slots.TryGetValue(name, out int slot)) return slot;
                Region.Names.Add(name);
                return Slots[name] = Region.Count++;
            }

            public int[] Own => Slots.Values.ToArray();

            /// <summary>The slots a name can be in from this block, innermost first.</summary>
            public int[] Candidates(string name)
            {
                var found = new List<int>();
                for (Lex l = this; l != null; l = l.Parent)
                {
                    if (l.Slots.TryGetValue(name, out int slot)) found.Add(slot);
                }
                return found.ToArray();
            }

            public Lex Child(MarkupElement e) => Children.TryGetValue(e, out Lex child) ? child : null;
        }

        private static readonly HashSet<string> RegionStatements = new HashSet<string>(StringComparer.Ordinal)
        {
            "do", "let", "set", "if", "elif", "else", "while", "for", "break", "continue", "return", "echo",
        };

        /// <summary>
        /// Finds the names each block of the region declares, and whether the region can be one at all. A .kscript
        /// <c>x = 1</c> declares x in its block when nothing outside has it; <c>let</c> always does; a <c>for</c>
        /// declares its names in its body.
        /// </summary>
        private bool Declarations(IReadOnlyList<MarkupNode> nodes, Lex lex)
        {
            foreach (MarkupNode node in nodes)
            {
                if (node is not MarkupElement e) continue;
                ElementDefinition def;
                try
                {
                    def = it.ResolveElement(module, e);
                    if (def.Handler == null || def.Package is not CorePackage || !RegionStatements.Contains(e.Name)) return false;
                    it.NormaliseArguments(module, e, def.Info);
                }
                catch (Exception)
                {
                    return false;
                }

                switch (e.Name)
                {
                    case "do":
                    case "let" when e.GetAttribute("name") == null:
                    case "set" when e.GetAttribute("name") == null:
                    {
                        if (e.Name != "do" && (e.GetAttribute("type") != null || e.GetAttribute("const") != null)) return false;
                        DecodedText content = it.ContentOf(module, e);
                        if (content == null || content.Value.Trim().Length == 0) break;
                        ParseResult parsed = it.GetParse(module, content, Interpreter.ParseMode.Statements);
                        bool declare = e.Name == "let";
                        bool declareNew = e.Name == "do" && module.IsCode;
                        foreach (ExprNode statement in parsed.Nodes)
                        {
                            if (statement is CallNode { Callee: IdentifierNode }) return false;
                            Vet(statement, lex);
                            CountAssignments(statement, lex.Region);
                            if (statement is AssignmentNode { Target: VariableNode or IdentifierNode } assignment
                                && (declare || declareNew && assignment.Operator == "="))
                                lex.Declare(assignment.Name);
                        }
                        break;
                    }
                    case "let":
                    {
                        if (e.GetAttribute("type") != null || e.GetAttribute("const") != null) return false;
                        string declared = new ElementRun(it, module, e, def, null, null).VariableName("name");
                        lex.Region.Assign(declared);
                        lex.Declare(declared);
                        break;
                    }
                    case "set":
                        if (e.GetAttribute("type") != null) return false;
                        lex.Region.Assign(new ElementRun(it, module, e, def, null, null).VariableName("name"));
                        break;
                    case "return" when !PlainReturn(e):
                        return false;
                    case "return":
                        VetAttribute(e, "value", lex);
                        break;
                    case "if" or "elif" or "else" or "while":
                    {
                        var body = new Lex(lex.Region, lex);
                        lex.Children[e] = body;
                        if (!Declarations(e.Children, body)) return false;
                        break;
                    }
                    case "for":
                    {
                        var body = new Lex(lex.Region, lex);
                        lex.Children[e] = body;
                        string each = e.GetAttribute("each")?.ValueText;
                        if (each == null || e.GetAttribute("in") == null) return false;
                        VetAttribute(e, "in", lex);
                        foreach (string name in each.Split(',').Select(n => n.Trim().TrimStart('$')).Where(n => n.Length > 0))
                        {
                            lex.Region.Assign(name);
                            body.Declare(name);
                        }
                        string at = e.GetAttribute("at")?.ValueText?.Trim().TrimStart('$');
                        if (!string.IsNullOrEmpty(at))
                        {
                            lex.Region.Assign(at);
                            body.Declare(at);
                        }
                        if (ReadsLoop(e))
                        {
                            lex.Region.Assign("loop");
                            body.Declare("loop");
                        }
                        // An <echo> runs in a scope made from the slots, and its text may read .name of the item;
                        // a .name in the body reads the item's member before the record's own (see DotMembers).
                        if (HasEcho(e) || ReadsDot(e)) body.Declare(DotMembers.LoopItemVariable);
                        if (!Declarations(e.Children, body)) return false;
                        break;
                    }
                }
            }
            return true;
        }

        private void VetAttribute(MarkupElement e, string name, Lex lex)
        {
            if (e.GetAttribute(name)?.Value is not { } text) return;
            try
            {
                Vet(it.GetParse(module, text, Interpreter.ParseMode.Expression).Root, lex);
            }
            catch (Exception)
            {
                // Not vetted: a lambda in it refuses the region, as before.
            }
        }

        private static bool HasEcho(MarkupElement e) => e.ChildElements.Any(c => c.Name == "echo" || HasEcho(c));

        // A return is plain unless it gives a component's template, style or source, which the interpreter builds.
        internal static bool PlainReturn(MarkupElement e)
        {
            MarkupElement fn = e.Ancestors().FirstOrDefault(a => a.Name == "fn");
            DecodedText origin = e.GetAttribute("value")?.Value;
            return ComponentScript.HtmlBlock(fn, origin) is not { Error: null } && ComponentScript.StyleBlock(fn, origin) is not { Error: null }
                && ComponentScript.SourceBlock(fn, origin) is not { Error: null };
        }

        /// <summary>True when the element's code may hold a leading-dot member (<c>.name</c>), which reads the loop's item.</summary>
        private bool ReadsDot(MarkupElement e)
        {
            string text = module.Source?.Text;
            if (text == null || e.Span.Start < 0 || e.Span.End > text.Length) return true;
            for (int i = e.Span.Start; i < e.Span.End - 1; i++)
            {
                if (text[i] != '.' || !(char.IsLetter(text[i + 1]) || text[i + 1] == '_')) continue;
                char before = i > 0 ? text[i - 1] : ' ';
                if (!(char.IsLetterOrDigit(before) || before is '_' or ')' or ']' or '}' or '\'' or '"' or '.')) return true;
            }
            return false;
        }

        private bool ReadsLoop(MarkupElement e)
        {
            string text = module.Source?.Text;
            return text == null || e.Span.Start < 0 || e.Span.End > text.Length
                || text.AsSpan(e.Span.Start, e.Span.Length).Contains("loop".AsSpan(), StringComparison.Ordinal);
        }

        /// <summary>
        /// A scope holding what a region block sees, for the things that need one by name: an expression the compiler
        /// leaves to the interpreter, an &lt;echo&gt;, an error message that suggests a name. Only read, never kept.
        /// </summary>
        private static Scope Materialize(Env env, Lex lex)
        {
            if (lex == null) return env.Scope;
            Scope scope = env.Scope.Child();
            var chain = new List<Lex>();
            for (Lex l = lex; l != null; l = l.Parent) chain.Add(l);
            // Outermost first, so an inner block's variable is declared over an outer one of the same name.
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                foreach (KeyValuePair<string, int> slot in chain[i].Slots)
                {
                    object value = env.Slots[slot.Value].Value;
                    if (value != Unset) scope.Declare(slot.Key, value);
                }
            }
            return scope;
        }

        private static void Reset(Cell[] slots, int[] own)
        {
            // Only where something is set: every write of a reference pays for the collector's barrier.
            for (int i = 0; i < own.Length; i++)
            {
                ref object o = ref slots[own[i]].O;
                if (o != Unset) o = Unset;
            }
        }

        #endregion

        #region Statements

        private Statement Interpreted(MarkupElement e, Lex lex)
        {
            if (lex == null) return (env, chain) => it.ExecuteElement(e, env.Scope, module, chain, signalled: true);
            return (env, chain) => it.ExecuteElement(e, Materialize(env, lex), module, chain, signalled: true);
        }

        private Statement CompileStatement(MarkupElement e, Lex lex)
        {
            ElementDefinition def;
            Statement compiled;
            try
            {
                def = it.ResolveElement(module, e);
                if (def.Handler == null || def.Package is not CorePackage) return Refuse(e, lex);
                it.NormaliseArguments(module, e, def.Info);
                compiled = e.Name switch
                {
                    "do" => Statements(e, lex, declare: false, declareNew: module.IsCode),
                    "let" => LetOrSet(e, def, lex, declare: true),
                    "set" => LetOrSet(e, def, lex, declare: false),
                    "if" => If(e, lex),
                    "elif" => Elif(e, lex),
                    "else" => Else(e, lex),
                    "while" => While(e, lex),
                    "for" => For(e, def, lex),
                    // One signal per statement, made once: a signal is an exception, and making one costs far more than the loop turn.
                    "break" => Leave(new BreakSignal { Module = module, Offset = e.Span.Start }),
                    "continue" => Leave(new ContinueSignal { Module = module, Offset = e.Span.Start }),
                    "return" => Return(e, lex),
                    _ => null,
                };
            }
            catch (Exception)
            {
                // Whatever is wrong with it, the interpreter reports it when the statement runs.
                return Refuse(e, lex);
            }
            return compiled == null ? Refuse(e, lex) : Guarded(e, compiled);
        }

        private static Statement Leave(ControlSignal signal) => (_, _) =>
        {
            Interpreter.Pending = signal;
            return null;
        };

        // Left to the interpreter. In a region only an <echo> may be: anything else could declare or keep variables.
        private Statement Refuse(MarkupElement e, Lex lex)
        {
            if (lex != null && e.Name != "echo") lex.Region.Refused = true;
            return Interpreted(e, lex);
        }

        /// <summary>
        /// The step count, and errors placed at the statement, as <see cref="Interpreter.ExecuteElement(MarkupElement, Scope, Module, bool?)"/> does.
        /// A step limit or a stop is placed at the statement that took the step, as the typed tier (FastBlocks.Numbers)
        /// and the method tier (FastBlocks.Trees) place it, so every compiled tier names the same statement.
        /// </summary>
        private Statement Guarded(MarkupElement e, Statement inner)
        {
            Interpreter interpreter = it;
            Module m = module;
            return (env, chain) =>
            {
                try
                {
                    interpreter.Step();
                    return inner(env, chain);
                }
                catch (KScriptException ex) when (!interpreter.Settled(ex))
                {
                    Interpreter.Pending = null;
                    throw interpreter.DebugThrown(Interpreter.Located(ex, m, e.Span.Start));
                }
                catch (ControlSignal)
                {
                    throw;
                }
                catch (OperationCanceledException) when (interpreter.Options.Cancellation.IsCancellationRequested)
                {
                    Interpreter.Pending = null;
                    throw Interpreter.Located(new KScriptException("The script was stopped.", ErrorTypes.Cancelled), m, e.Span.Start);
                }
                catch (Exception ex) when (ex is not KScriptException && Interpreter.Wrap(ex) is KScriptException wrapped)
                {
                    Interpreter.Pending = null;
                    throw interpreter.DebugThrown(Interpreter.Located(wrapped, m, e.Span.Start));
                }
            };
        }

        private ElementRun Run(MarkupElement e, Scope scope, bool? chain = null) =>
            new ElementRun(it, module, e, it.ResolveElement(module, e), scope, chain);

        /// <summary>An attribute as an expression; a bare attribute is true. Null when it isn't there.</summary>
        private Expr Attribute(MarkupElement e, string name, Lex lex)
        {
            MarkupAttribute a = e.GetAttribute(name);
            if (a == null) return null;
            if (a.Value == null) return _ => Boxes.True;
            return Text(a.Value, lex);
        }

        private Expr Text(DecodedText text, Lex lex)
        {
            ParseResult parsed = it.GetParse(module, text, Interpreter.ParseMode.Expression);
            return Compile(parsed.Root, new EvalContext(module, text), lex);
        }

        /// <summary>A nested block's statements, run in a child scope or, in a region, in the block's own slots.</summary>
        private Func<Env, ControlSignal> Body(MarkupElement e, Lex lex)
        {
            if (lex == null)
            {
                Func<Scope, ControlSignal> body = ScopeBody(e);
                return env => body(env.Scope.Child());
            }
            Lex inner = lex.Child(e) ?? throw new InvalidOperationException("A block the region didn't see.");
            Statement[] statements = e.Children.OfType<MarkupElement>().Select(child => CompileStatement(child, inner)).ToArray();
            int[] own = inner.Own;
            return env =>
            {
                Reset(env.Slots, own);
                return RunStatements(statements, env);
            };
        }

        // <do>, and <let>/<set> without a name: assignment statements and calls.
        private Statement Statements(MarkupElement e, Lex lex, bool declare, bool declareNew)
        {
            DecodedText content = it.ContentOf(module, e);
            if (content == null || content.Value.Trim().Length == 0)
            {
                // <let>/<set> with neither: the interpreter's error.
                return e.Name == "do" ? (_, _) => null : null;
            }
            ParseResult parsed = it.GetParse(module, content, Interpreter.ParseMode.Statements);
            var ctx = new EvalContext(module, content);
            var steps = new List<Action<Env>>();
            foreach (ExprNode node in parsed.Nodes)
            {
                if (node is AssignmentNode assignment) steps.Add(Assignment(assignment, ctx, lex, declare, declareNew));
                // locale(set: 'fr'): a call that may name a statement, which depends on the scope.
                else if (node is CallNode { Callee: IdentifierNode }) return null;
                else
                {
                    Expr expr = Compile(node, ctx, lex);
                    steps.Add(env => expr(env));
                }
            }
            Action<Env>[] all = steps.ToArray();
            if (all.Length == 1)
            {
                Action<Env> only = all[0];
                return (env, _) => { only(env); return null; };
            }
            return (env, _) =>
            {
                foreach (Action<Env> step in all) step(env);
                return null;
            };
        }

        private Action<Env> Assignment(AssignmentNode node, EvalContext ctx, Lex lex, bool declare, bool declareNew, Expr stored = null)
        {
            Interpreter interpreter = it;
            // What is put in a variable, a list or a map is held there as well as wherever it came from (see Ownership).
            Expr value = stored ?? Shared(node.Value, Compile(node.Value, ctx, lex));
            ExprNode target = node.Target;
            string name = node.Name;
            string op = node.Operator;
            string binary = op.Length == 2 && op[1] == '=' && op[0] != '?' ? op.Substring(0, 1) : null;
            bool plainTarget = target is VariableNode or IdentifierNode;
            bool mayDeclare = declareNew && op == "=" && plainTarget;

            if (plainTarget && lex != null)
            {
                if (stored == null && op == "=" && (declare || mayDeclare) && lex.Region.Rejoined != null
                    && lex.Region.Borrowed == null && it.Options.Compile == Compilation.Regions)
                    value = SplitAssignment(node, ctx, lex, value);
                return RegionAssignment(node, ctx, lex, value, declare, mayDeclare, binary);
            }

            if (plainTarget)
            {
                return env =>
                {
                    AssignVariable(env, interpreter, node, ctx, declare, mayDeclare, stored, value, target, name, op, binary);
                };
            }

            ExprNode root = Root(target);
            if (target is IndexNode or MemberNode && root is VariableNode or IdentifierNode && !(root is IdentifierNode { Name: "this", Span.Length: 0 }))
            {
                return IndexedAssignment(node, target, name, value, ctx, lex);
            }

            if (lex != null) lex.Region.Refused = true;
            return env => interpreter.AssignValue(node, value(env), env.Scope, ctx, declare);
        }

        private static void AssignVariable(Env env, Interpreter interpreter, AssignmentNode node, EvalContext ctx, bool declare,
            bool mayDeclare, Expr stored, Expr value, ExprNode target, string name, string op, string binary)
        {
            Scope scope = env.Scope;
            bool d = declare || (mayDeclare && !scope.Has(name));
            object v = d && stored == null && op == "=" && NumericList.TryStore(interpreter, scope, ctx, node.Value, true, out object packed)
                ? packed : value(env);
            if (d)
            {
                try
                {
                    scope.Declare(name, v);
                }
                catch (KScriptException ex) when (ex.Offset == null && !ex.HasLocation)
                {
                    ex.Offset = ctx.ToSource(Interpreter.PointAt(target, null, ctx.Origin?.Value));
                    ex.OffsetModule = ctx.Module;
                    throw;
                }
                return;
            }
            if (op == "=")
            {
                if (!scope.TryAssignPlain(name, v)) interpreter.AssignValue(node, v, scope, ctx, false);
                return;
            }
            if (op == "+=" && scope.TryAppend(name, v, interpreter, ctx.Module)) return;
            if (scope.TryGet(name, out object current))
            {
                object combined = binary != null && current is double x && v is double y
                    && Interpreter.PlainNumbers(binary, x, y) is object plain ? plain : interpreter.Combine(current, op, v, node, ctx);
                if (scope.TryAssignPlain(name, combined)) return;
            }
            interpreter.AssignValue(node, v, scope, ctx, false);
        }

        private Action<Env> IndexedAssignment(AssignmentNode node, ExprNode target, string name, Expr value, EvalContext ctx, Lex lex)
        {
            Expr container = WritableThrough(Interpreter.AssignedThrough(target is IndexNode i ? i.Target : ((MemberNode)target).Target), ctx, lex);
            Expr key = target is IndexNode index ? Compile(index.Index, ctx, lex) : null;
            // A variable of the region is never const.
            bool local = lex != null && lex.Candidates(name).Length > 0 && lex.Region.Borrowed?.Contains(name) != true;
            // $scores[0] = ... on a list declared int[]: a variable of the region has no declared type.
            string typedItems = !local && target is IndexNode { Target: VariableNode or IdentifierNode } ? name : null;
            Num keyNumber = target is IndexNode numbered ? CompileNumber(numbered.Index, lex) : null;
            int fact = lex?.Region.Facts != null && lex.Region.Facts.TryGetValue(name, out int at) ? at : -1;
            if (keyNumber != null || fact >= 0)
                return env => AssignThrough(env, value(env), node, target, container, key, local, typedItems, ctx, lex, keyNumber, fact);
            return env => AssignThrough(env, value(env), node, target, container, key, local, typedItems, ctx, lex);
        }

        /// <summary>
        /// A value an assignment stores, marked as held by one more place when it is a list, map, record or graph that
        /// had one holder (see <see cref="Ownership.Share"/>). A literal of text or a number never is, so it is left as compiled.
        /// </summary>
        private static Expr Shared(ExprNode node, Expr value) =>
            node is LiteralNode or UnaryNode or BinaryNode { Operator: "*" or "/" or "%" or "**" or "%%" or "~/" or "==" or "!=" or "<" or ">" or "<=" or ">=" }
                ? value : env => Ownership.Share(value(env));

        /// <summary>
        /// What <c>$grid[1][2] = v</c> sets an item of (<c>$grid[1]</c>), made changeable on the way down as
        /// Interpreter.WritableThrough makes it (see <see cref="Ownership"/>): a list, map, record or graph its variable,
        /// list, map or record doesn't own yet is copied into place first. A variable of the region is copied into its slot.
        /// </summary>
        private Expr WritableThrough(ExprNode through, EvalContext ctx, Lex lex)
        {
            Interpreter interpreter = it;
            switch (through)
            {
                case VariableNode v when v.Name != "this":
                {
                    string name = string.Intern(v.Name);
                    int[] candidates = lex?.Candidates(name) ?? Array.Empty<int>();
                    Expr read = Compile(v, ctx, lex);
                    return env =>
                    {
                        Cell[] slots = env.Slots;
                        foreach (int c in candidates)
                        {
                            object held = slots[c].O;
                            if (held == Unset) continue;
                            if (held == Number) return Boxes.Of(slots[c].D);
                            object value = ScopeVariables.Read(held);
                            if (Ownership.Copies(value) && !Ownership.Owns(Ownership.Variable, value))
                            {
                                value = Ownership.Writable(Ownership.Variable, value);
                                slots[c].O = value;
                            }
                            return value;
                        }
                        return env.Scope.WritableVariable(name, out object found) ? found : read(env);
                    };
                }
                case MemberNode member when !member.NullSafe:
                {
                    Expr parent = WritableThrough(member.Target, ctx, lex);
                    string name = member.Name;
                    return env =>
                    {
                        object p = parent(env);
                        if (p == null) return interpreter.GetMember(p, name, member, ctx);
                        interpreter.GuardPrivate(p, name, method: false, env.Scope, member, ctx);
                        return Ownership.WritableItem(Values.Unwrap(p), name) ?? interpreter.GetMember(p, name, member, ctx);
                    };
                }
                case IndexNode index:
                {
                    Expr parent = WritableThrough(index.Target, ctx, lex);
                    Expr key = Compile(index.Index, ctx, lex);
                    return env =>
                    {
                        object p = parent(env);
                        object k = key(env);
                        if (k is string field) interpreter.GuardPrivate(p, field, method: false, env.Scope, index, ctx);
                        return Ownership.WritableItem(Values.Unwrap(p), Values.Unwrap(k)) ?? interpreter.GetIndex(p, k, index, ctx);
                    };
                }
            }
            return Compile(through, ctx, lex);
        }

        /// <summary>$list[i] = v, $map.name = v: the container and key worked out, then set as the interpreter would.</summary>
        private void AssignThrough(Env env, object v, AssignmentNode node, ExprNode target, Expr container, Expr key, bool local, string typedItems,
            EvalContext ctx, Lex lex, Num keyNumber = null, int fact = -1, bool keyGiven = false, object keyValue = null)
        {
            // A borrowed variable's const and type, as the loop started (see Borrowing), else the scope's.
            Lent lent = fact >= 0 ? env.Slots[fact].O as Lent : null;
            if (!local && (lent?.Const ?? env.Scope.IsConst(node.Name)))
            {
                it.AssignValue(node, v, Materialize(env, lex), ctx, false);
                return;
            }
            try
            {
                object c = Values.Unwrap(container(env));
                if (key == null)
                {
                    SetMember(node, (MemberNode)target, c, v, env.Scope, ctx);
                    return;
                }
                // The usual case, an item of a list that is already there, of the type the list was declared with, if any:
                // first with a number key worked out unboxed, then with any key.
                if (!keyGiven && keyNumber != null && c is List<object> items && node.Operator == "=" && keyNumber(env, out double at))
                {
                    int i = (int)at;
                    if (i == at && i >= 0 && i < items.Count && ItemFits(env, typedItems, lent, v, ctx))
                    {
                        items[i] = v;
                        return;
                    }
                }
                object k = keyGiven ? keyValue : key(env);
                if (c is List<object> list && k is double d && node.Operator == "=")
                {
                    int i = (int)d;
                    if (i == d && i >= 0 && i < list.Count && ItemFits(env, typedItems, lent, v, ctx))
                    {
                        list[i] = v;
                        return;
                    }
                }
                SetIndex(node, (IndexNode)target, c, k, v, env.Scope, ctx, typedItems);
            }
            catch (KScriptException ex) when (ex.Offset == null && !ex.HasLocation)
            {
                // As the interpreter's statement does: an error without a place points at the assignment.
                ex.Offset = ctx.ToSource(Interpreter.PointAt(node, ex, ctx.Origin?.Value));
                ex.OffsetModule = ctx.Module;
                throw;
            }
        }

        // Whether v can go into the list as it is: the list's variable declares no type of item, or v is of it already.
        private static bool ItemFits(Env env, string typedItems, Lent lent, object v, EvalContext ctx) =>
            typedItems == null || (lent != null ? lent.Type : env.Scope.DeclaredType(typedItems)) is not string type
            || TypeDefaults.NoneNow(ctx.Module) && Scope.AlreadyItem(type, v);

        // x = v, x += v in a region: the innermost block that has x, else the scope the region started in, else (for a
        // declaring assignment) a new variable in this block, which is where the interpreter's scopes would put it.
        private Action<Env> RegionAssignment(AssignmentNode node, EvalContext ctx, Lex lex, Expr value, bool declare, bool mayDeclare, string binary,
            bool numbers = true)
        {
            Interpreter interpreter = it;
            string name = node.Name;
            string op = node.Operator;
            int[] candidates = lex.Candidates(name);
            int own = lex.Slots.TryGetValue(name, out int slot) ? slot : -1;

            if (declare)
            {
                return env => env.Slots[own].O = value(env);
            }

            // A number worked out without boxing, kept in the slot beside the Number mark: $total += $i * $i.
            Num number = !numbers ? null : op == "=" || binary != null && NumberOperator(binary) != 0 ? CompileNumber(node.Value, lex) : null;
            if (number != null && candidates.Length > 0)
            {
                int code = op == "=" ? 0 : NumberOperator(binary);
                Action<Env> slow = RegionAssignment(node, ctx, lex, value, false, mayDeclare, binary, numbers: false);
                return env =>
                {
                    AssignRegionNumber(env, candidates, number, code, slow);
                };
            }

            // A borrowed variable (see Borrowing) may have a declared type: what its Lent says.
            int fact = lex.Region.Facts != null && lex.Region.Facts.TryGetValue(name, out int at) ? at : -1;

            void Assign(Env env, object v)
            {
                Cell[] slots = env.Slots;
                foreach (int c in candidates)
                {
                    object held = slots[c].O;
                    if (held == Unset) continue;
                    // A typed list the loop borrowed goes back to its scope, which converts what is added as it always
                    // has, and stays there for the rest of the loop.
                    if (fact >= 0 && slots[fact].O is Lent { Type: not null } lent)
                    {
                        lent.Owner.GiveBack(name, held);
                        slots[c].O = Unset;
                        break;
                    }
                    if (op == "=") slots[c].O = v;
                    // $list += [...] and $text += '...' add to what the variable keeps to itself (see ScopeVariables.OwnedList).
                    else if (op == "+=" && ScopeVariables.Appended(held, v) is object appended) slots[c].O = appended;
                    else slots[c].O = Combined(slots[c].Value, v, binary, node, ctx);
                    return;
                }
                AssignOutside(env, v, node, ctx, lex, mayDeclare, own, binary);
            }

            // $list += [item]: the item added to the list the variable keeps to itself, with no list made for it, when it
            // is already of the type a borrowed list was declared with.
            if (op == "+=" && node.Value is ListNode { Items.Count: 1 } single && single.Items[0] is not IdentifierNode
                && !single.DescendantsAndSelf().Any(n => n is UnaryNode { Operator: "..." }))
            {
                return AppendItem(Compile(single.Items[0], ctx, lex), module);
            }

            return env => Assign(env, value(env));

            Action<Env> AppendItem(Expr item, Module where)
            {
                return env =>
                {
                    // As in a list literal, evaluate and share the item before looking up the assignment target.
                    object x = Ownership.Share(item(env));
                    Cell[] slots = env.Slots;
                    bool outside = true;
                    foreach (int c in candidates)
                    {
                        object held = slots[c].O;
                        if (held == Unset) continue;
                        outside = false;
                        if (held is not (ScopeVariables.OwnedList or List<object>)) break;
                        string type = fact >= 0 ? (slots[fact].O as Lent)?.Type : null;
                        if (type == null || TypeDefaults.NoneNow(where) && Scope.AlreadyItem(type, x))
                        {
                            if (held is ScopeVariables.OwnedList { Shared: false } owned && owned.List.Count < Interpreter.MaxJoinedItems)
                            {
                                owned.List.Add(x);
                                return;
                            }
                            // The first += on a list the variable shares: a copy it then owns, as + would make.
                            if (ScopeVariables.Appended(held, new List<object>(1) { x }) is object copied)
                            {
                                slots[c].O = copied;
                                return;
                            }
                        }
                        break;
                    }
                    if (outside && env.Scope.TryAppendItem(name, x, ctx.Module)) return;
                    Assign(env, new List<object>(1) { x });
                };
            }
        }

        private static void AssignRegionNumber(Env env, int[] candidates, Num number, int code, Action<Env> slow)
        {
            Cell[] slots = env.Slots;
            foreach (int c in candidates)
            {
                object held = slots[c].O;
                if (held == Unset) continue;
                if (number(env, out double by))
                {
                    // The mark is written only when it isn't there already: every write of a reference
                    // pays for the collector's barrier.
                    if (code == 0)
                    {
                        if (held != Number) slots[c].O = Number;
                        slots[c].D = by;
                        return;
                    }
                    double x;
                    if (held == Number) x = slots[c].D;
                    else if (held is double d) x = d;
                    else break;
                    double result;
                    if (code == 1 ? Math.Abs(result = x + by) < WholeNumbers.SafeLimit : NumberOp(code, x, by, out result))
                    {
                        if (held != Number) slots[c].O = Number;
                        slots[c].D = result;
                        return;
                    }
                }
                break;
            }
            slow(env);
        }

        /// <summary>x op= v once x's current value is known: plain numbers here, anything else as the interpreter does.</summary>
        private object Combined(object current, object v, string binary, AssignmentNode node, EvalContext ctx) =>
            binary != null && current is double x && v is double y && Interpreter.PlainNumbers(binary, x, y) is object plain
                ? plain : it.Combine(current, node.Operator, v, node, ctx);

        /// <summary>x = v in a region when no block of it holds x: a new variable of this block, or the scope's.</summary>
        private void AssignOutside(Env env, object v, AssignmentNode node, EvalContext ctx, Lex lex, bool mayDeclare, int own, string binary)
        {
            string name = node.Name;
            Scope scope = env.Scope;
            if (mayDeclare && own >= 0 && node.Operator == "=")
            {
                // One walk of the scopes both finds the variable and sets it: a loop at the top of a script sets its
                // script's variables on every turn.
                object outside = v is SplitFields or ScopeVariables.OwnedList ? ScopeVariables.Read(v) : v;
                switch (scope.AssignPlain(name, outside))
                {
                    case Scope.PlainAssign.Missing:
                        env.Slots[own].O = v;
                        return;
                    case Scope.PlainAssign.Assigned:
                        return;
                    default:
                        it.AssignValue(node, outside, Materialize(env, lex), ctx, false);
                        return;
                }
            }
            if (mayDeclare && own >= 0 && !scope.Has(name))
            {
                env.Slots[own].O = v;
                return;
            }
            // An outer variable may be typed. Only the region keeps deferred values.
            if (v is SplitFields or ScopeVariables.OwnedList) v = ScopeVariables.Read(v);
            if (node.Operator == "=")
            {
                if (!scope.TryAssignPlain(name, v)) it.AssignValue(node, v, Materialize(env, lex), ctx, false);
                return;
            }
            if (binary != null && v is double by && scope.TryUpdateNumber(name, binary, by)) return;
            if (node.Operator == "+=" && scope.TryAppend(name, v, it, ctx.Module)) return;
            if (scope.TryGet(name, out object outer))
            {
                object combined = Combined(outer, v, binary, node, ctx);
                if (scope.TryAssignKept(name, combined)) return;
            }
            it.AssignValue(node, v, Materialize(env, lex), ctx, false);
        }

        /// <summary>
        /// x = v when no block of the region holds x. True when x is new and belongs to this block, which the caller
        /// then sets; otherwise the scope's variable is set here.
        /// </summary>
        private bool AssignOutsideOrDeclare(Env env, object v, AssignmentNode node, EvalContext ctx, Lex lex, bool mayDeclare, string binary)
        {
            if (mayDeclare && !env.Scope.Has(node.Name)) return true;
            AssignOutside(env, v, node, ctx, lex, false, -1, binary);
            return false;
        }

        private static ExprNode Root(ExprNode node)
        {
            while (node is MemberNode or IndexNode) node = node is MemberNode m ? m.Target : ((IndexNode)node).Target;
            return node;
        }

        // The list and map cases of Interpreter.AssignValue, with the container and key worked out already.
        private void SetIndex(AssignmentNode node, IndexNode index, object container, object key, object value, Scope scope, EvalContext ctx, string typedItems)
        {
            key = Values.Unwrap(key);
            switch (container)
            {
                case List<object> list:
                {
                    int i = key is double d && d == Math.Floor(d) && d > int.MinValue && d < int.MaxValue ? (int)d : Values.ToInt(key, "A list index");
                    if (i < 0) i += list.Count;
                    if (i == list.Count && node.Operator == "=")
                    {
                        list.Add(Ownership.Share(typedItems == null ? value : it.KeepItemType(typedItems, value, scope, ctx.Module)));
                        return;
                    }
                    if (i < 0 || i >= list.Count)
                        throw it.Fail(index, ctx, $"Index {Values.ToStr(key)} is outside the list (it has {list.Count} items).", ErrorTypes.Index);
                    if (node.Operator != "=")
                    {
                        string op = node.Operator;
                        value = list[i] is double x && value is double y && op.Length == 2 && op[1] == '=' && op[0] != '?'
                            && Interpreter.PlainNumbers(op.Substring(0, 1), x, y) is object plain
                            ? plain : it.Combine(list[i], op, value, node, ctx);
                    }
                    list[i] = Ownership.Share(typedItems == null ? value : it.KeepItemType(typedItems, value, scope, ctx.Module));
                    return;
                }
                case ScriptMap map:
                {
                    string k = Values.ToStr(key);
                    it.GuardPrivate(map, k, method: false, scope, index, ctx);
                    if (node.Operator != "=") value = it.Combine(map.TryGetValue(k, out object cur) ? cur : null, node.Operator, value, node, ctx);
                    it.SetKey(map, k, value, index, ctx);
                    return;
                }
            }
            throw it.Fail(index, ctx, $"Only list items and map keys can be set, but {it.ReadSourceOf(index.Target, ctx)} is {Values.Describe(container)}.", ErrorTypes.Type);
        }

        // The member case of Interpreter.AssignValue.
        private void SetMember(AssignmentNode node, MemberNode member, object container, object value, Scope scope, EvalContext ctx)
        {
            if (container is not ScriptMap map)
                throw it.Fail(member, ctx, $"Only map fields can be set, but {it.ReadSourceOf(member.Target, ctx)} is {Values.Describe(container)}.", ErrorTypes.Type);
            it.GuardPrivate(map, member.Name, method: false, scope, member, ctx);
            if (node.Operator != "=") value = it.Combine(map.TryGetValue(member.Name, out object cur) ? cur : null, node.Operator, value, node, ctx);
            it.SetKey(map, member.Name, value, member, ctx);
        }

        // <let name="x" value="..."/>, <set name="x" op="+=" value="..."/>. A type or const goes to the interpreter.
        private Statement LetOrSet(MarkupElement e, ElementDefinition def, Lex lex, bool declare)
        {
            if (e.GetAttribute("name") == null) return Statements(e, lex, declare, declareNew: false);
            if (e.GetAttribute("type") != null || e.GetAttribute("const") != null) return null;
            string name = new ElementRun(it, module, e, def, null, null).VariableName("name");
            string op = e.GetAttribute("op")?.ValueText?.Trim();
            if (op != null && op.Contains('{')) return null;
            bool hasValue = e.GetAttribute("value") != null;
            Expr value = AssignedValue(e, lex, hasValue);
            bool update = op != null && op != "=";
            string binary = update && op.Length == 2 && op[1] == '=' && op[0] != '?' ? op.Substring(0, 1) : null;
            Interpreter interpreter = it;
            int[] candidates = lex?.Candidates(name) ?? Array.Empty<int>();
            int own = lex != null && lex.Slots.TryGetValue(name, out int slot) ? slot : -1;

            return (env, chain) =>
            {
                object v = value(env);
                if (declare && own >= 0)
                {
                    env.Slots[own].O = v;
                    return null;
                }
                // In a region, a variable of one of its blocks.
                foreach (int c in candidates)
                {
                    object held = env.Slots[c].Value;
                    if (held == Unset) continue;
                    if (update)
                    {
                        v = CombineAssignment(held, v, binary, op, interpreter);
                    }
                    env.Slots[c].O = v;
                    return null;
                }
                return AssignInScope(env, chain, e, lex, name, v, declare, update, binary, op, hasValue, interpreter);
            };
        }

        private bool? AssignInScope(Env env, bool? chain, MarkupElement e, Lex lex, string name, object v, bool declare, bool update,
            string binary, string op, bool hasValue, Interpreter interpreter)
        {
            Scope scope = env.Scope;
            if (update)
            {
                if (!scope.TryGet(name, out object current))
                    throw Run(e, Materialize(env, lex), chain).Error($"${name} is not defined, so op=\"{op}\" can't update it.", "name", ErrorTypes.Name);
                v = CombineAssignment(current, v, binary, op, interpreter);
            }
            if (!declare && scope.TryAssignPlain(name, v)) return null;
            if (!declare)
            {
                try
                {
                    v = interpreter.KeepDeclaredType(name, v, scope, module);
                }
                catch (KScriptException ex) when (hasValue && !update)
                {
                    throw Run(e, scope, chain).At(ex, "value");
                }
            }
            try
            {
                if (declare) scope.Declare(name, v, false, null);
                else (lex == null ? scope : Materialize(env, lex)).Assign(name, v);
            }
            catch (KScriptException ex)
            {
                throw Run(e, scope, chain).At(ex, "name");
            }
            return null;
        }

        private Expr AssignedValue(MarkupElement e, Lex lex, bool hasValue)
        {
            if (hasValue)
            {
                Expr attribute = Attribute(e, "value", lex);
                return env => Ownership.Share(attribute(env));
            }
            else
            {
                DecodedText content = it.ContentOf(module, e);
                return content == null || content.Value.Trim().Length == 0 ? _ => null : Text(content, lex);
            }
        }

        private static object CombineAssignment(object current, object v, string binary, string op, Interpreter interpreter)
        {
            return binary != null && current is double x && v is double y && Interpreter.PlainNumbers(binary, x, y) is object plain
                ? plain : interpreter.Combine(current, op, v);
        }

        private Statement If(MarkupElement e, Lex lex)
        {
            Expr test = Attribute(e, "test", lex);
            if (test == null) return null;
            Func<Env, ControlSignal> body = Body(e, lex);
            return (env, _) =>
            {
                bool ok = Values.Truthy(test(env));
                if (ok && body(env) is ControlSignal signal) Interpreter.Pending = signal;
                return ok;
            };
        }

        private Statement Elif(MarkupElement e, Lex lex)
        {
            Expr test = Attribute(e, "test", lex);
            if (test == null) return null;
            Func<Env, ControlSignal> body = Body(e, lex);
            Statement misplaced = Interpreted(e, lex);
            return (env, chain) =>
            {
                if (chain == null) return misplaced(env, chain);
                if (chain == true) return true;
                bool ok = Values.Truthy(test(env));
                if (ok && body(env) is ControlSignal signal) Interpreter.Pending = signal;
                return ok;
            };
        }

        private Statement Else(MarkupElement e, Lex lex)
        {
            Func<Env, ControlSignal> body = Body(e, lex);
            Statement misplaced = Interpreted(e, lex);
            return (env, chain) =>
            {
                if (chain == null) return misplaced(env, chain);
                if (chain == false && body(env) is ControlSignal signal) Interpreter.Pending = signal;
                return null;
            };
        }

        private Statement While(MarkupElement e, Lex lex)
        {
            Expr test = Attribute(e, "test", lex);
            if (test == null) return null;
            Func<Env, ControlSignal> body = Body(e, lex);
            Interpreter interpreter = it;
            Statement firstTier = (env, _) =>
            {
                while (true)
                {
                    interpreter.Step();
                    if (!Values.Truthy(test(env))) break;
                    ControlSignal signal;
                    try
                    {
                        signal = body(env);
                    }
                    catch (BreakSignal) { break; }
                    catch (ContinueSignal) { continue; }
                    if (signal is BreakSignal) break;
                    if (signal is ContinueSignal) continue;
                    if (signal != null)
                    {
                        Interpreter.Pending = signal;
                        break;
                    }
                }
                return null;
            };
            // The loop typed, where its test and its region allow (see FastBlocks.TypedLoops).
            TypedWhileStep typed = null;
            if (lex != null && !firstTierOnly)
            {
                MarkupElement around = StartTypedRoot(e);
                try
                {
                    typed = TypedWhile(e, lex, firstTier);
                }
                catch (Exception)
                {
                    typed = null;
                }
                finally
                {
                    typedRoot = around;
                }
            }
            return typed == null ? firstTier : (env, chain) => typed.RunStatement(env, firstTier, chain);
        }

        private Statement For(MarkupElement e, ElementDefinition def, Lex lex)
        {
            if (e.GetAttribute("each") == null || e.GetAttribute("in") == null) return null;
            Expr source = LoopSource(e, lex, out bool commandSource);
            // The names, checked once when they pass: the checks depend on nothing but the element.
            CorePackage.LoopNaming naming;
            try
            {
                naming = CorePackage.ForNames(new ElementRun(it, module, e, def, null, null));
            }
            catch (KScriptException)
            {
                naming = null;
            }
            if (lex == null)
            {
                Func<Scope, ControlSignal> body = ScopeBody(e);
                bool declareLoop = ReadsLoop(e);
                return (env, chain) =>
                {
                    var run = new ElementRun(it, module, e, def, env.Scope, chain);
                    return naming != null
                        ? CorePackage.ForLoop(run, naming, () => source(env), body, declareLoop)
                        : CorePackage.ForLoop(run, () => source(env), body, declareLoop);
                };
            }

            Lex inner = lex.Child(e) ?? throw new InvalidOperationException("A loop the region didn't see.");
            Statement[] statements = e.Children.OfType<MarkupElement>().Select(child => CompileStatement(child, inner)).ToArray();
            var binding = SlotsForLoop(e, lex, inner);
            Interpreter interpreter = it;
            FieldTotalStep sum = !firstTierOnly && commandSource && statements.Length == 1
                ? LoopTotal(e, inner, binding) : null;
            Statement firstTier = (env, chain) =>
            {
                IReadOnlyList<object> items;
                object[] keys = null;
                int count = binding.Count;
                object walked = naming != null ? source(env) : null;
                if (Ownership.IsPlainList(walked))
                {
                    // A list is copied here: the loop walks it as it was, whatever the body then does to it.
                    items = ((List<object>)walked).ToArray();
                }
                else if (walked is AsciiLines lines)
                {
                    items = lines;
                }
                else if (walked is NumberRange range)
                {
                    // A range of numbers, as ForItems gives it, without a scope made for its errors: it has none.
                    items = range;
                }
                else
                {
                    // The names, what to loop over and its items, with the interpreter's errors.
                    var run = new ElementRun(interpreter, module, e, def, Materialize(env, lex), chain);
                    (items, keys, count) = CorePackage.ForItems(run, naming != null ? () => walked : () => source(env));
                }
                Cell[] slots = env.Slots;
                if (items is NumberRange numbers && count == 1 && !binding.HasAuxiliarySlots)
                    return RunNumberRange(env, numbers, slots, binding.Own, binding.First, statements);
                return RunLoopItems(env, items, keys, count, binding, sum, statements);
            };
            // A loop over a range of numbers, typed (see FastBlocks.TypedLoops).
            TypedStep typed = TryTypedLoop(e, def, lex, firstTier);
            if (typed is TypedForStep counted) return (env, chain) => counted.RunStatement(env, firstTier, chain);
            if (typed is TypedForEachStep walked) return (env, chain) => walked.RunStatement(env, firstTier, chain);
            return firstTier;
        }

        private static bool RunNumberRange(Env env, NumberRange numbers, Cell[] slots, int[] own, int first, Statement[] statements)
        {
            // Counting: each number goes straight into its cell, with no box made for it.
            double start = numbers.Start, step = numbers.Step;
            int total = numbers.Count;
            for (int i = 0; i < total; i++)
            {
                Reset(slots, own);
                if (slots[first].O != Number) slots[first].O = Number;
                slots[first].D = start + i * step;
                ControlSignal signal;
                try
                {
                    signal = RunStatements(statements, env);
                }
                catch (BreakSignal) { break; }
                catch (ContinueSignal) { continue; }
                if (signal == null) continue;
                if (signal is BreakSignal) break;
                if (signal is ContinueSignal) continue;
                Interpreter.Pending = signal;
                break;
            }
            return total > 0;
        }

        private static object OuterLoopItem(Cell[] slots, int[] candidates)
        {
            foreach (int slot in candidates)
            {
                object value = slots[slot].Value;
                if (value != Unset) return value;
            }
            return null;
        }

        private static bool RunLoopItems(Env env, IReadOnlyList<object> items, object[] keys, int count, LoopSlots binding,
            FieldTotalStep sum, Statement[] statements)
        {
            Cell[] slots = env.Slots;
            var (own, _, first, second, atSlot, loopSlot, itemSlot, outerItems) = binding;
            var numbersEnv = new NumberEnv { Slots = slots, Scope = env.Scope };
            int startAt = sum?.AddRows(items, first, ref numbersEnv) ?? 0;
            for (int i = startAt; i < items.Count; i++)
            {
                Reset(slots, own);
                if (count == 2)
                {
                    slots[first].O = keys != null ? keys[i] : Boxes.Of((double)i);
                    slots[second].O = items[i];
                }
                else
                {
                    slots[first].O = items[i];
                }
                if (atSlot >= 0) slots[atSlot].O = Boxes.Of((double)i);
                if (itemSlot >= 0)
                {
                    object outer = OuterLoopItem(slots, outerItems);
                    if (outer == null) env.Scope.TryGet(DotMembers.LoopItemVariable, out outer);
                    slots[itemSlot].O = new DotMembers.LoopItem(items[i], outer as DotMembers.LoopItem);
                }
                if (loopSlot >= 0)
                {
                    slots[loopSlot].O = new ScriptMap
                    {
                        ["index"] = (double)i,
                        ["first"] = i == 0,
                        ["last"] = i == items.Count - 1,
                        ["count"] = (double)items.Count,
                    };
                }
                ControlSignal signal;
                try
                {
                    signal = RunStatements(statements, env);
                }
                catch (BreakSignal) { break; }
                catch (ContinueSignal) { continue; }
                if (signal is BreakSignal) break;
                if (signal is ContinueSignal) continue;
                if (signal != null)
                {
                    Interpreter.Pending = signal;
                    break;
                }
            }
            return items.Count > 0;
        }

        private TypedStep TryTypedLoop(MarkupElement e, ElementDefinition def, Lex lex, Statement firstTier)
        {
            TypedStep typed = null;
            if (!firstTierOnly)
            {
                MarkupElement around = StartTypedRoot(e);
                try
                {
                    typed = TypedFor(e, def, lex, firstTier);
                }
                catch (Exception)
                {
                    typed = null;
                }
                finally
                {
                    typedRoot = around;
                }
            }
            return typed;
        }

        // The loop about to be built typed is the outermost one unless another is being built around it (see
        // LoopSets): gives what to put back when it is built.
        private MarkupElement StartTypedRoot(MarkupElement e)
        {
            MarkupElement around = typedRoot;
            if (around == null)
            {
                typedRoot = e;
                typedRootAsked = false;
            }
            return around;
        }

        private static LoopSlots SlotsForLoop(MarkupElement e, Lex lex, Lex inner)
        {
            int[] own = inner.Own;
            string[] names = e.GetAttribute("each").ValueText.Split(',').Select(n => n.Trim().TrimStart('$')).Where(n => n.Length > 0).ToArray();
            int first = names.Length > 0 ? inner.Slots[names[0]] : -1;
            int second = names.Length > 1 ? inner.Slots[names[1]] : -1;
            string at = e.GetAttribute("at")?.ValueText?.Trim().TrimStart('$');
            int atSlot = !string.IsNullOrEmpty(at) && inner.Slots.TryGetValue(at, out int a) ? a : -1;
            int loopSlot = inner.Slots.TryGetValue("loop", out int l) ? l : -1;
            int itemSlot = inner.Slots.TryGetValue(DotMembers.LoopItemVariable, out int li) ? li : -1;
            int[] outerItems = lex.Candidates(DotMembers.LoopItemVariable);
            return new LoopSlots(own, names.Length, first, second, atSlot, loopSlot, itemSlot, outerItems);
        }

        private readonly record struct LoopSlots(int[] Own, int Count, int First, int Second,
            int At, int Loop, int Item, int[] OuterItems)
        {
            public bool HasAuxiliarySlots => At >= 0 || Item >= 0 || Loop >= 0;
        }

        private FieldTotalStep LoopTotal(MarkupElement e, Lex inner, LoopSlots binding)
        {
            if (binding.First < 0 || binding.Second >= 0 || binding.HasAuxiliarySlots) return null;
            foreach (int slot in binding.Own) if (slot != binding.First) return null;
            return LoopSteps(e, inner) is [FieldTotalStep total] ? total : null;
        }

        /// <summary>What a loop walks. For a range (<c>0..$n</c>) its numbers are made as the loop reaches them.</summary>
        private Expr LoopSource(MarkupElement e, Lex lex, out bool commandSource)
        {
            MarkupAttribute a = e.GetAttribute("in");
            ExprNode node = a.Value == null ? null : it.GetParse(module, a.Value, Interpreter.ParseMode.Expression).Root;
            commandSource = node is CommandCallNode { ArgumentList: not null };
            if (commandSource)
                return Compile(node, new EvalContext(module, a.Value), lex, iterate: true);
            if (node is not RangeNode { Start: not null, End: not null } range)
                return Attribute(e, "in", lex);
            var ctx = new EvalContext(module, a.Value);
            Expr from = Compile(range.Start, ctx, lex), to = Compile(range.End, ctx, lex);
            Expr by = range.Step != null ? Compile(range.Step, ctx, lex) : null;
            Interpreter interpreter = it;
            return env => interpreter.LoopRange(range, from(env), to(env), by?.Invoke(env), ctx);
        }

        private Statement Return(MarkupElement e, Lex lex)
        {
            if (!PlainReturn(e)) return null;
            // So the interpreter takes it as plain too, should it run this return.
            CorePackage.PlainReturns.AddOrUpdate(e, null);
            Expr value = Attribute(e, "value", lex) ?? (_ => null);
            if (lex == null)
            {
                return (env, _) =>
                {
                    Interpreter.Pending = new ReturnSignal(value(env));
                    return null;
                };
            }
            // In a region the value is left aside, as a compiled method's is: the region's block takes it (see RegionBlock).
            return (env, _) =>
            {
                ReturnedValue = value(env);
                Interpreter.Pending = Returning;
                return null;
            };
        }

        #endregion

        #region Expressions

        internal Expr RequestExpression(ExprNode node, EvalContext ctx) => Compile(node, ctx, null);

        /// <summary>An expression, compiled where its meaning is plain, else evaluated by the interpreter.</summary>
        private Expr Compile(ExprNode node, EvalContext ctx, Lex lex, bool iterate = false, string pickConsumer = null)
        {
            CheckLambdaCapture(node, lex);
            Expr core;
            try
            {
                core = CompileCore(node, ctx, lex, iterate, pickConsumer);
            }
            catch (Exception)
            {
                core = null;
            }
            Interpreter interpreter = it;
            if (core == null)
            {
                if (lex != null) lex.Region.Opaque = true;
                if (lex != null && UnsafeLambda(node, lex)) lex.Region.Refused = true;
                if (lex == null) return env => interpreter.Evaluate(node, env.Scope, ctx);
                return env => interpreter.Evaluate(node, Materialize(env, lex), ctx);
            }
            if (node is MethodCallNode { Name: "split" or "contains" } consumer && TextChain(consumer, ctx, lex, core) is { } text) return text;
            if (node is MethodCallNode { Name: "join" or "count" } method && RangeStringsCall(method, ctx, lex, core) is { } packed) return packed;
            if (node is MethodCallNode pipeline && NumericPipeline.Source(pipeline) is VariableNode input)
            {
                int[] slots = lex?.Candidates(input.Name) ?? Array.Empty<int>();
                return env => NumericPipeline.TryApply(it, ctx, pipeline, Stored(env, slots, input.Name), true, out object result)
                    ? result : core(env);
            }
            if (node is MethodCallNode call && NumericList.Source(call, out int receivers, out int callbacks) is VariableNode list)
            {
                int[] slots = lex?.Candidates(list.Name) ?? Array.Empty<int>();
                return env =>
                {
                    return RunNumericList(env, slots, list, call, ctx, receivers, callbacks, core);
                };
            }
            // Each compiled node puts its own errors in place (see Place), around the work that can fail.
            return core;
        }

        private object RunNumericList(Env env, int[] slots, VariableNode list, MethodCallNode call, EvalContext ctx, int receivers,
            int callbacks, Expr core)
        {
            NumericList numbers = null;
            bool local = false;
            foreach (int slot in slots)
            {
                object held = env.Slots[slot].O;
                if (held == Unset) continue;
                local = true;
                numbers = (held as ScopeVariables.OwnedList)?.Numbers;
                break;
            }
            if (!local) numbers = env.Scope.PeekNumbers(list.Name);
            return numbers != null && numbers.TryCall(it, call, ctx, receivers, callbacks, out object result) ? result : core(env);
        }

        private void CheckLambdaCapture(ExprNode node, Lex lex)
        {
            // A lambda keeps the scope it was made in, so a region's variables would have to be in one.
            if (lex != null && node is LambdaNode lambda && !(lambda.DotName != null && DotField(lambda) != null)
                && !lex.Region.SafeLambdas.Contains(node)) lex.Region.Refused = true;
        }

        // A read-only chain can use the original string directly when both calls resolve to the core
        // string methods. Keep evaluation, receiver ownership and traces on the usual path otherwise.
        private Expr TextChain(MethodCallNode use, EvalContext ctx, Lex lex, Expr fallback)
        {
            if (TextMethodChain.Source(use, out string transform, out string argument) is not VariableNode variable) return null;
            int[] slots = lex?.Candidates(variable.Name) ?? Array.Empty<int>();
            return env => TextMethodChain.TryApply(it, ctx.Module, transform, argument, Stored(env, slots, variable.Name), 0, out object result)
                ? result : fallback(env);
        }

        // As for MethodSite, adding methods or extensions invalidates the decision. A span
        // of text cannot be classified without materializing it, so require both dispatches.
        private int CoreStringBasis(Module module, string name) =>
            it.PlainMethod("x", name, module) is { Package: CorePackage, Receiver: "string" } method
                && method.Name == name && it.PlainMethod("1", name, module) == method ? module.Tables.MethodVersion : -1;

        private static bool StillCore(Module module, int basis) =>
            basis >= 0 && module.Tables.MethodVersion == basis && !Interpreter.HasExtensions(module);

        private Expr RangeStringsCall(MethodCallNode call, EvalContext ctx, Lex lex, Expr fallback)
        {
            if (call.Target is not VariableNode list || !RangeStrings.Call(call, out string separator, out string variable)) return null;
            int[] listSlots = lex?.Candidates(list.Name) ?? Array.Empty<int>();
            int countBasis = call.Name == "count" && it.PlainMethod(SplitFields.Sample, "count", ctx.Module)
                is { Package: CorePackage, Receiver: "list" } ? ctx.Module.Tables.MethodVersion : -1;
            int[] separatorSlots = variable == null ? null : lex?.Candidates(variable) ?? Array.Empty<int>();
            return env =>
            {
                object stored = Stored(env, listSlots, list.Name);
                if (call.Name == "count" && stored is ScopeVariables.OwnedList { Fields: not null }
                    && Timing.Timings.Recorder == null && StillCore(ctx.Module, countBasis)) return Boxes.Of(3d);
                if (stored is ScopeVariables.OwnedList { Texts: { } range }
                    && range.TryCall(it, call, ctx, variable == null ? separator : Stored(env, separatorSlots, variable), 0, out object result))
                    return result;
                return fallback(env);
            };
        }

        private static object Stored(Env env, int[] slots, string name)
        {
            foreach (int slot in slots)
                if (env.Slots[slot].O != Unset) return env.Slots[slot].O;
            return env.Scope.PeekStored(name);
        }

        // As Interpreter.Evaluate: an error that has no place yet is put at the innermost expression it came from.
        // Also notes the call in the error's call chain when the error is coming out of a function node called.
        private static bool NeedsPlace(Exception ex, ExprNode node, EvalContext ctx) =>
            !CallChain.Passing(ex, node, ctx) && (ex is KScriptException k ? k.Offset == null && !k.HasLocation
            : ex is not ControlSignal && Interpreter.Wrap(ex) != null);

        private static Exception Place(Exception ex, ExprNode node, EvalContext ctx)
        {
            if (ex is KScriptException k)
            {
                k.Offset = ctx.ToSource(Interpreter.PointAt(node, k, ctx.Origin?.Value));
                k.OffsetModule = ctx.Module;
                return k;
            }
            KScriptException wrapped = InternalErrors.Naming(Interpreter.Wrap(ex), node);
            wrapped.Offset = ctx.ToSource(Interpreter.PointAt(node, null, ctx.Origin?.Value));
            wrapped.OffsetModule = ctx.Module;
            return wrapped;
        }

        /// <summary>A variable no block of the region holds: the scope's, else the interpreter's answer (a type's name, an error).</summary>
        private Expr OuterVariable(VariableNode v, EvalContext ctx, Lex lex)
        {
            Interpreter interpreter = it;
            // Interned, as a function's parameters are, so the scope finds it by reference.
            string name = string.Intern(v.Name);
            // A number is never a declared type, and is the usual value: asked first, as the interface test is slow for it.
            // So is the value it gave last time, such as a function or a record a loop reads on every turn.
            object seen = null;
            return env =>
            {
                if (env.Scope.TryGet(name, out object value))
                {
                    if (value is double || ReferenceEquals(value, seen)) return value;
                    if (value is not IDeclaredType)
                    {
                        seen = value;
                        return value;
                    }
                }
                return interpreter.Evaluate(v, Materialize(env, lex), ctx);
            };
        }

        /// <summary>
        /// The method a place's <c>value->name()</c> found on a plain value: still the one to call while the value is
        /// of the same kind (text that reads as a number apart from other text), the script has the same methods and
        /// no extension methods.
        /// </summary>
        private sealed class MethodSite
        {
            public MethodSite(object target, Module module, MethodDefinition method, bool numberText, bool apart)
            {
                Type = target.GetType();
                NumberText = numberText;
                Apart = apart;
                Basis = module.Tables.MethodVersion;
                Method = method;
            }

            private readonly Type Type;
            private readonly bool NumberText, Apart;
            private readonly int Basis;
            public readonly MethodDefinition Method;

            public bool Fits(object target, Module module) =>
                target != null && target.GetType() == Type && module.Tables.MethodVersion == Basis && !Interpreter.HasExtensions(module)
                && (!Apart || Values.TryNumber((string)target, out _) == NumberText)
                && (target is not List<object> list || Interpreter.PlainReceiver(list));
        }

        /// <summary>
        /// The method a place's <c>$record->name(...)</c> found on a record of one type, to run straight from its
        /// value (see UserFunction.DirectValue): still the one to call for a record of that type while the script has
        /// no extension methods, the type no catches, and the method's parameters mean what they did.
        /// </summary>
        private sealed class RecordMethodSite
        {
            public RecordType Type;
            public UserFunction Declared;
            public UserFunction.ValueCall Way;
            // The scope the method's type was declared in, which the value runs in.
            public Scope Closure;
            // Whether the method sets a field of its record (see Ownership.ChangesReceiver).
            public bool Changes;
            // A frame a finished call left for the next one: nothing in such a value can keep hold of it.
            public Cell[] Spare;

            public bool Still(Interpreter interpreter, Module module) =>
                interpreter.Options.Debugger == null && !Interpreter.HasExtensions(module) && Type.Catches is not { Count: > 0 } && Declared.StillValue(Way);

            /// <summary>Null for a method a call can't run this way: a private one, one with catches, one DirectValue refuses.</summary>
            public static RecordMethodSite For(Interpreter interpreter, Record record, string name, int count)
            {
                RecordType type = record.Type;
                if (!type.OwnMethods.TryGetValue(name, out MarkupElement declaration) || type.PrivateOwner(name, method: true) != null
                    || type.Catches is { Count: > 0 }) return null;
                RecordType owner = type.MethodOwner(name, declaration);
                UserFunction declared = interpreter.DeclaredMethod(declaration, owner.Closure, owner.Module, type.Catches);
                if (declared.DirectValue(interpreter, count) is not { } way) return null;
                return new RecordMethodSite
                {
                    Type = type, Declared = declared, Way = way, Closure = owner.Closure, Changes = Ownership.ChangesReceiver(record, name),
                };
            }
        }

        // Each argument into the frame of a method's value, a number with no box where it is one. Every argument is
        // worked out; false when one isn't a value its parameter takes as it is, and the usual call then says what to do.
        private static bool FillValueFrame(Env env, Cell[] frame, PlainKind[] kinds, Expr[] args, Num[] numbers)
        {
            bool fits = true;
            for (int i = 0; i < args.Length; i++)
            {
                PlainKind kind = kinds[i];
                if (numbers[i] is Num n && kind is PlainKind.Number or PlainKind.Int or PlainKind.Any && n(env, out double x))
                {
                    frame[i].O = Number;
                    frame[i].D = x;
                    if (kind == PlainKind.Int && !(Math.Abs(x) < 4503599627370496.0 ? (double)(long)x == x : !double.IsNaN(x))) fits = false;
                    continue;
                }
                object v = args[i](env);
                frame[i].O = v;
                if (v is BareWord or BareList or LatePositional or DotMember || !kind.Holds(v)) fits = false;
            }
            return fits;
        }

        /// <summary>
        /// A variable read for a use that doesn't keep the value (an item of it, its count): as <see cref="Variable"/>,
        /// but a list the variable keeps to itself isn't handed out (see ScopeVariables.OwnedList), so a loop that reads
        /// <c>$list[$i]</c> while it adds to the list with <c>+=</c> still adds in place.
        /// </summary>
        private Expr Peek(VariableNode v, EvalContext ctx, Lex lex)
        {
            Expr read = Variable(v, ctx, lex);
            string name = string.Intern(v.Name);
            int[] candidates = lex?.Candidates(name) ?? Array.Empty<int>();
            return env =>
            {
                foreach (int c in candidates)
                {
                    object held = env.Slots[c].O;
                    if (held == Unset) continue;
                    return held is ScopeVariables.OwnedList owned ? owned.List : read(env);
                }
                return env.Scope.TryPeekList(name, out List<object> list) ? list : read(env);
            };
        }

        /// <summary>A name's value from the slots, else the scope, else null: for names that may not be there at all.</summary>
        private static Expr Lookup(string name, Lex lex)
        {
            int[] candidates = lex?.Candidates(name) ?? Array.Empty<int>();
            return env =>
            {
                foreach (int c in candidates)
                {
                    object value = env.Slots[c].Value;
                    if (value != Unset) return value;
                }
                return env.Scope.TryGet(name, out object found) ? found : null;
            };
        }

        /// <summary>The field a <c>.name</c> or <c>.name[...]</c> reads, and the index, when it is only that.</summary>
        private static (string, ExprNode)? DotField(LambdaNode dot) => dot.Body switch
        {
            MemberNode { NullSafe: false, Target: VariableNode { Name: ExpressionParser.ItemParameter } } m => (m.Name, null),
            IndexNode { Target: MemberNode { NullSafe: false, Target: VariableNode { Name: ExpressionParser.ItemParameter } } m } i => (m.Name, i.Index),
            _ => null,
        };

        private Expr Variable(VariableNode v, EvalContext ctx, Lex lex)
        {
            Interpreter interpreter = it;
            string name = v.Name;
            if (lex == null)
                return env => env.Scope.TryGet(name, out object value) && value is not IDeclaredType ? value : interpreter.Evaluate(v, env.Scope, ctx);
            int[] candidates = lex.Candidates(name);
            Expr outer = OuterVariable(v, ctx, lex);
            switch (candidates.Length)
            {
                case 0:
                    return outer;
                case 1:
                {
                    int c = candidates[0];
                    return env =>
                    {
                        // A number or text in its slot is the value itself: the usual read, asked nothing else.
                        object o = env.Slots[c].O;
                        return o is double or string ? o : SlotOrOuter(env, c, outer);
                    };
                }
                default:
                    return env =>
                    {
                        foreach (int c in candidates)
                        {
                            object value = env.Slots[c].Value;
                            if (value != Unset) return value;
                        }
                        return outer(env);
                    };
            }
        }

        private static object SlotOrOuter(Env env, int c, Expr outer) => env.Slots[c].Value is var value && value != Unset ? value : outer(env);

        /// <summary>"Text with { $values }", as the interpreter's FillIn: each part, made text, in turn.</summary>
        private Expr FillIn(Template template, EvalContext ctx, Lex lex)
        {
            if (template.Segments.Any(s => s.Kind != TemplateSegmentKind.Text && s.Node == null)) return null;
            string[] texts = template.Segments.Select(s => s.Kind == TemplateSegmentKind.Text ? s.Text : null).ToArray();
            Expr[] parts = template.Segments.Select(s => s.Kind == TemplateSegmentKind.Text ? null : Compile(s.Node, ctx, lex)).ToArray();
            if (parts.Length == 2)
            {
                // The usual shapes, "text { $x }" and "{ $x } text", without a builder.
                if (texts[0] != null && texts[1] == null)
                {
                    string first = texts[0];
                    Expr value = parts[1];
                    return env => Values.JoinText(first, value(env), textFirst: true);
                }
                if (texts[0] == null && texts[1] != null)
                {
                    string last = texts[1];
                    Expr value = parts[0];
                    return env => Values.JoinText(last, value(env), textFirst: false);
                }
                return env => string.Concat(texts[0] ?? Values.ToStr(parts[0](env)), texts[1] ?? Values.ToStr(parts[1](env)));
            }
            if (parts.Length == 3)
                return env => string.Concat(texts[0] ?? Values.ToStr(parts[0](env)), texts[1] ?? Values.ToStr(parts[1](env)), texts[2] ?? Values.ToStr(parts[2](env)));
            // Each part made text, then joined in one go: the length is known before the text is made.
            return env =>
            {
                var made = new string[parts.Length];
                for (int i = 0; i < parts.Length; i++) made[i] = texts[i] ?? Values.ToStr(parts[i](env));
                return string.Concat(made);
            };
        }

        private ScriptMap.ListLiteral LiteralListField(ExprNode node, EvalContext ctx, Lex lex, Expr compiled = null)
        {
            if (node is not ListNode list || list.Span.Length > 1024 || !list.Items.All(item =>
                item is LiteralNode { FenceTag: null, Template: null, Kind: LiteralKind.String or LiteralKind.Number or LiteralKind.Bool or LiteralKind.Null })) return null;
            Expr items = compiled ?? Compile(list, ctx, lex);
            return new ScriptMap.ListLiteral((List<object>)items(default));
        }

        private delegate object CredentialExpr(Env env, Span<byte> destination);

        // Normally the method produces a script value. Only a direct comparison
        // can consume its encoded bytes before the expression returns.
        private sealed class HmacExpression(CredentialExpr evaluate)
        {
            internal static readonly object Encoded = new();
            internal object Read(Env env) => evaluate(env, default);
            internal object ReadForComparison(Env env, Span<byte> buffer) => evaluate(env, buffer);
        }

        private Expr CompareHmac(HmacExpression left, Expr right, CommandCallNode command, CallSite site, EvalContext ctx, Lex lex)
        {
            int tail = command.Arguments[1].Value is IndexNode { Target: VariableNode list,
                Index: LiteralNode { Kind: LiteralKind.Number, Value: "2", FenceTag: null } }
                && lex?.Candidates(list.Name) is [int slot] ? slot : -1;
            return env =>
            {
                Span<byte> buffer = stackalloc byte[65];
                try
                {
                    object value = left.ReadForComparison(env, buffer);
                    SplitFields fields = tail >= 0 ? (env.Slots[tail].O as ScopeVariables.OwnedList)?.Fields : null;
                    object expected = fields == null ? right(env) : null;
                    try
                    {
                        // Resolve after both arguments, including any side effects.
                        object target = it.ResolveUndotted(command.Name, env.Scope, ctx, command);
                        if (ReferenceEquals(value, HmacExpression.Encoded))
                        {
                            if (target is CommandDefinition { Package: CorePackage, Name: "secure_equals" }
                                && Timing.Timings.Recorder == null)
                            {
                                if (fields != null) return Boxes.Of(CorePackage.SecureEquals(buffer, fields.Tail));
                                if (expected is string signature) return Boxes.Of(CorePackage.SecureEquals(buffer, signature));
                            }
                            value = System.Text.Encoding.ASCII.GetString(buffer.Slice(1, buffer[0]));
                        }
                        if (fields != null) expected = fields.Tail.ToString();
                        Scope scope = target is UserFunction ? env.Scope : CallerScope(env, lex);
                        return it.CallResolvedPlain(target, command.Name, new object[] { value, expected }, scope, ctx, command, site);
                    }
                    catch (Exception ex) when (NeedsPlace(ex, command, ctx)) { throw Place(ex, command, ctx); }
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); }
            };
        }

        private Expr CompileCore(ExprNode node, EvalContext ctx, Lex lex, bool iterate, string pickConsumer)
        {
            if (node is BinaryNode or MemberNode && Interpreter.MayBeCompound(node)) return null;
            switch (node)
            {
                case LiteralNode { FenceTag: not null }:
                    return null;
                case LiteralNode lit:
                    return CompileLiteral(lit, ctx, lex);
                case VariableNode v:
                    return Variable(v, ctx, lex);
                case CastNode { Value: VariableNode input } cast when TypeRef.Parse(cast.TypeName) is
                    { IsSimple: true, IsBuiltIn: true, SetItem: null, Graph: null } type:
                {
                    // A plain built-in cast needs only the live value, without
                    // copying every local into a scope to read one variable.
                    Expr read = Compile(input, ctx, lex);
                    return env =>
                    {
                        if (!type.IsBuiltIn || TypeDefaults.For(ctx.Module, type.Name) != null)
                            return it.Evaluate(cast, Materialize(env, lex), ctx);
                        object value = read(env);
                        try
                        {
                            if (value is DotMember)
                                return Shapes.Convert(it, value, type, "The value", Materialize(env, lex), ctx.Module);
                            return Values.ConvertTo(value, type.Name, "The value");
                        }
                        catch (Exception ex) when (NeedsPlace(ex, cast, ctx)) { throw Place(ex, cast, ctx); }
                    };
                }

                case ListNode list when list.Items.All(i => i is not IdentifierNode):
                    return CompileListLiteral(list, ctx, lex);
                case MapNode map:
                    return CompileMapLiteral(map, ctx, lex);
                case LambdaNode { DotName: not null } dot when DotField(dot) is (string field, var at):
                    return CompileDotField(dot, field, at, ctx, lex);
                case MemberNode member:
                    return CompileMember(member, ctx, lex);
                case IndexNode index:
                    return CompileIndex(index, ctx, lex);
                case MethodCallNode method:
                    return CompileMethodCall(method, ctx, lex, pickConsumer);
                case CommandCallNode { ArgumentList: not null } command:
                    return CompileCommandCall(command, ctx, lex, iterate);
                case CallNode { Callee: VariableNode } call:
                    return CompileValueCall(call, ctx, lex);
                case CallNode { Callee: IdentifierNode } named:
                    return CompileNamedCall(named, ctx, lex);
                case UnaryNode unary:
                    return CompileUnary(unary, ctx, lex);
                case BinaryNode binary:
                    return Binary(binary, ctx, lex);
                case ChainNode chain:
                    return CompileChain(chain, ctx, lex);
                case ConditionalNode conditional:
                    return CompileConditional(conditional, ctx, lex);
            }
            return null;
        }

        private Expr CompileLiteral(LiteralNode lit, EvalContext ctx, Lex lex)
        {
            switch (lit.Kind)
            {
                case LiteralKind.Number:
                {
                    object n = lit.Memo ??= WholeNumbers.ParseLiteral(lit.Value);
                    return _ => n;
                }
                case LiteralKind.String when lit.Template == null:
                {
                    string s = lit.Value;
                    return _ => s;
                }
                case LiteralKind.String:
                    return FillIn(lit.Template, ctx, lex);
                case LiteralKind.Bool:
                {
                    object b = Boxes.Of(lit.Value == "true");
                    return _ => b;
                }
                case LiteralKind.Null:
                    return _ => null;
            }
            return null;
        }

        private Expr CompileListLiteral(ListNode list, EvalContext ctx, Lex lex)
        {
            Expr[] items = list.Items.Select(i => Compile(i, ctx, lex)).ToArray();
            return env =>
            {
                var result = new List<object>(items.Length);
                // Each item is held by the list now as well (see Ownership).
                foreach (Expr item in items) result.Add(Ownership.Share(item(env)));
                return result;
            };
        }

        private Expr CompileMapLiteral(MapNode map, EvalContext ctx, Lex lex)
        {
            // Interned, so reading a field by a name written in the code finds it by reference.
            string[] keys = map.Entries.Select(entry => entry.Key == null ? null : string.Intern(entry.Key)).ToArray();
            Expr[] values = map.Entries.Select(entry => Compile(entry.Value, ctx, lex)).ToArray();
            if (map.Entries.Any(entry => entry.KeyExpr != null))
            {
                // { [$name]: 1 }: a computed key is worked out before its value, in the order written.
                MapEntryNode[] entries = map.Entries.ToArray();
                Expr[] computed = entries.Select(entry => entry.KeyExpr == null ? null : Compile(entry.KeyExpr, ctx, lex)).ToArray();
                return env =>
                {
                    var dict = new ScriptMap();
                    for (int i = 0; i < keys.Length; i++)
                    {
                        string key = computed[i] == null ? keys[i] : it.ComputedKey(entries[i], computed[i](env), ctx);
                        dict[key] = Ownership.Share(values[i](env));
                    }
                    return dict;
                };
            }
            if (keys.Length > 0 && keys.Distinct(StringComparer.Ordinal).Count() == keys.Length)
            {
                // A small list of constant scalars can be kept as a template for this field. The map
                // materializes its own mutable list on first read, or writes the template directly as JSON.
                bool listLiterals = false;
                for (int i = 0; i < values.Length; i++)
                {
                    if (LiteralListField(map.Entries[i].Value, ctx, lex, values[i]) is not { } literal) continue;
                    values[i] = _ => literal;
                    listLiterals = true;
                }
                // Every map this literal makes has the same names, so they share one array of them.
                return env =>
                {
                    var made = new object[keys.Length];
                    for (int i = 0; i < made.Length; i++) made[i] = Ownership.Share(values[i](env));
                    return ScriptMap.WithSharedNames(keys, made, listLiterals);
                };
            }
            return env =>
            {
                // Sized for its keys: growing from empty was a third of making a small map.
                var dict = new ScriptMap(keys.Length);
                for (int i = 0; i < keys.Length; i++) dict[keys[i]] = Ownership.Share(values[i](env));
                return dict;
            };
        }

        private Expr CompileDotField(LambdaNode dot, string field, ExprNode at, EvalContext ctx, Lex lex)
        {
            Interpreter interpreter = it;
            // .squares or .squares[$at] in a method or a loop: whose field it is comes from the loop items and
            // the record, read from the slots here. The interpreter's way (DotMembers.Resolve) needs a scope
            // with every slot copied into it, which made each read cost as much as a dozen statements.
            Expr loop = Lookup(DotMembers.LoopItemVariable, lex), self = Lookup("this", lex);
            Expr key = at == null ? null : Compile(at, ctx, lex);
            // Interned, as a type's field names are, so the record finds it by reference.
            field = string.Intern(field);
            if (key == null)
            {
                // .name alone: a plain map's value, or the field a record holds when reading it needs no more than
                // that (the record's own method reads it, or it isn't private).
                Expr general = env =>
                {
                    object me = self(env);
                    var item = loop(env) as DotMembers.LoopItem;
                    // With no loop item to ask first, a field the record holds is its own (see DotMembers.OwnerOf).
                    if (item == null && me is Record mine && mine.TryGetValue(field, out object own)) return own;
                    object owner = DotMembers.OwnerOf(interpreter, item, me, field);
                    if (owner is Record record)
                    {
                        if ((ReferenceEquals(owner, me) || record.Type.PrivateOwner(field, false) == null) && record.TryGetValue(field, out object held))
                            return held;
                    }
                    else if (Ownership.IsPlainMap(owner) && ((ScriptMap)owner).TryGetValue(field, out object value)) return value;
                    return interpreter.Evaluate(dot, lex == null ? env.Scope : Materialize(env, lex), ctx);
                };
                // In a method's value (see MethodValue) the record and the loop item each have the one slot: with no
                // loop item, the field the record holds, read with nothing asked of a scope.
                if (lex?.Candidates("this") is [int selfAt] && lex.Candidates(DotMembers.LoopItemVariable) is [int loopAt])
                {
                    return env =>
                    {
                        Cell[] cells = env.Slots;
                        return cells[loopAt].O == null && cells[selfAt].O is Record mine && mine.TryGetValue(field, out object own) ? own : general(env);
                    };
                }
                return general;
            }
            return env =>
            {
                object owner = DotMembers.OwnerOf(interpreter, loop(env) as DotMembers.LoopItem, self(env), field);
                if (owner is ScriptMap map && map.TryGetValue(field, out object value))
                {
                    if (key == null) return value;
                    object k = key(env);
                    if (value is List<object> list && k is double d && d == Math.Floor(d))
                    {
                        int i = d < 0 ? (int)d + list.Count : (int)d;
                        if (i >= 0 && i < list.Count) return list[i];
                    }
                }
                return interpreter.Evaluate(dot, lex == null ? env.Scope : Materialize(env, lex), ctx);
            };
        }

        private Expr CompileMember(MemberNode member, EvalContext ctx, Lex lex)
        {
            Expr target = Compile(member.Target, ctx, lex);
            // Interned like a map literal's names, so the field is found by reference.
            string name = member.Name == null ? null : string.Intern(member.Name);
            // Keep only a lookup key, never the native value or the handler.
            // Each invocation still reads the current module's field table.
            Tuple<string, string> nativeField = null;
            return env =>
            {
                object t = target(env);
                if (Ownership.IsPlainMap(t))
                    return ((ScriptMap)t).TryGetValue(name, out object found) ? found : null;
                if (t is NativeText native && ctx.Module != null)
                {
                    var lookup = nativeField ??= Tuple.Create(native.TypeName, native.TypeName + ":" + name);
                    if (lookup.Item1 == native.TypeName && ctx.Module.Fields.TryGetValue(lookup.Item2, out var field))
                    {
                        try { return field.Handler(native, it); }
                        catch (Exception ex) when (NeedsPlace(ex, member, ctx)) { throw Place(ex, member, ctx); }
                    }
                }
                return MemberSlow(t, env, member, ctx);
            };
        }

        private Expr CompileIndex(IndexNode index, EvalContext ctx, Lex lex)
        {
            if (SplitField(index, ctx, lex) is Expr field) return field;
            // $list[$i] reads an item, so the list stays its variable's own (see Peek).
            Expr target = index.Target is VariableNode held ? Peek(held, ctx, lex) : Compile(index.Target, ctx, lex);
            Expr key = Compile(index.Index, ctx, lex);
            // A list's item at a number worked out unboxed: $sieve[$i].
            if (CompileNumber(index.Index, lex) is Num at)
            {
                return env =>
                {
                    object t = target(env);
                    if (t is List<object> list && at(env, out double d))
                    {
                        int i = (int)d;
                        if (i == d)
                        {
                            if (i < 0) i += list.Count;
                            return i >= 0 && i < list.Count ? list[i] : null;
                        }
                    }
                    return ReadIndex(t, key(env), index, ctx, env);
                };
            }
            return env => ReadIndex(target(env), key(env), index, ctx, env);
        }

        private Expr WritableReceiver(MethodCallNode method, EvalContext ctx, Lex lex) =>
            Interpreter.IsPlace(method.Target) ? WritableThrough(Interpreter.AssignedThrough(method.Target), ctx, lex) : null;

        private Expr CompileMethodCall(MethodCallNode method, EvalContext ctx, Lex lex, string pickConsumer)
        {
            Interpreter interpreter = it;
            Expr target = Compile(method.Target, ctx, lex, pickConsumer: Interpreter.PickConsumer(method));
            if (pickConsumer != null)
            {
                Expr source = target;
                target = env => Interpreter.PickSource(source(env), method.Name, pickConsumer, ctx.Module);
            }
            string name = method.Name;
            Expr[] args = PlainArguments(method.Arguments, name, ctx, lex);
            // $roads->connect(a, b) changes the graph: one the variable doesn't own yet is copied into it first.
            Expr writable = WritableReceiver(method, ctx, lex);
            if (args == null)
            {
                bool nullSafe = method.NullSafe;
                // Only the key is positional. Resolve the format in the live
                // scope, since even a bare word can name a type or alias.
                Expr hmacKey = name == "hmac" && method.Arguments is
                    [var key, { Name: "format", Flag: false, Value: IdentifierNode { Name: "base64url" or "hex" } }]
                    && PlainArguments([key], name, ctx, lex) is [var read] ? read : null;
                string format = hmacKey == null ? null : ((IdentifierNode)method.Arguments[1].Value).Name;
                bool localFormat = format != null && lex?.Region.Names.Contains(format) == true;
                int hmacBasis = hmacKey != null && !localFormat ? CoreStringBasis(ctx.Module, name) : -1;
                int prefixSlot = hmacKey != null && method.Target is VariableNode variable
                    && lex?.Candidates(variable.Name) is [int slot] ? slot : -1;
                if (format == "base64url" && !localFormat) return new HmacExpression(EvaluateMethod).Read;
                return env => EvaluateMethod(env, default);

                object EvaluateMethod(Env env, Span<byte> credential)
                {
                    SplitFields prefix = prefixSlot >= 0 && !credential.IsEmpty && Timing.Timings.Recorder == null
                        ? env.Slots[prefixSlot].O as SplitFields : null;
                    object t = prefix == null ? target(env) : prefix;
                    if (t == null && nullSafe) return null;
                    if (prefix == null && writable != null && Ownership.ChangesReceiver(Values.Unwrap(t), name)) t = writable(env);
                    try
                    {
                        if (hmacKey != null && (prefix != null || t is string) && Timing.Timings.Recorder == null)
                        {
                            // A format that cannot name a slot can be resolved against
                            // the outer scope without copying every local in the frame.
                            object secret = hmacKey(env);
                            string message = t as string;
                            if (secret is string text && StillCore(ctx.Module, hmacBasis)
                                && Interpreter.IsBareIdentifier(format, env.Scope, ctx.Module))
                            {
                                if (credential.IsEmpty) return CorePackage.HmacText(message, text, "sha256", format, null);
                                CorePackage.WriteHmacCredential(prefix == null ? message.AsSpan() : prefix.Prefix, text, credential);
                                return HmacExpression.Encoded;
                            }
                            return interpreter.InvokeHmac(message ?? prefix.Prefix.ToString(), secret, Materialize(env, lex), ctx, method);
                        }
                        Scope scope = Materialize(env, lex);
                        (List<object> a, ScriptMap named) = interpreter.EvaluateArguments(method.Arguments, scope, ctx, name);
                        return interpreter.InvokeMethod(t, name, a, named, scope, ctx, method);
                    }
                    catch (Exception ex) when (NeedsPlace(ex, method, ctx))
                    {
                        throw Place(ex, method, ctx);
                    }
                }
            }
            int core = Interpreter.CoreMethodCode(name, args.Length);
            MethodSite found_ = null;
            // ->count() and the like read a list without keeping it, so it stays its variable's own (see Peek).
            Expr peek = core != 0 && method.Target is VariableNode held ? Peek(held, ctx, lex) : null;
            bool safe = method.NullSafe;
            // $point->dist(): a record's own method, run straight from its value where it can be (see RecordMethodSite).
            Num[] numbers = core == 0 ? method.Arguments.Select(a => CompileNumber(a.Value, lex)).ToArray() : null;
            RecordMethodSite recordSite = null;
            int recordMisses = 0;
            return env =>
            {
                object t = (peek ?? target)(env);
                // $user?->name(): null for a null user, without reading the arguments.
                if (t == null && safe) return null;
                List<object> a;
                bool writableNow = false;
                if (t is Record mine && recordSite is { } own && ReferenceEquals(mine.Type, own.Type) && own.Still(interpreter, ctx.Module))
                {
                    Cell[] frame = Interlocked.Exchange(ref own.Spare, null) ?? NewFrame(own.Way.Body.Slots);
                    if (FillValueFrame(env, frame, own.Way.Kinds, args, numbers))
                    {
                        if (own.Changes && writable != null)
                        {
                            t = writable(env);
                            writableNow = true;
                        }
                        if (t is Record receiver && ReferenceEquals(receiver.Type, own.Type))
                        {
                            try
                            {
                                if (interpreter.TryCallMethodValue(own.Declared, own.Way, own.Closure, receiver, frame, args.Length, out object value))
                                {
                                    Clear(frame);
                                    own.Spare = frame;
                                    return value;
                                }
                            }
                            catch (Exception ex) when (NeedsPlace(ex, method, ctx))
                            {
                                throw Place(ex, method, ctx);
                            }
                        }
                    }
                    // Not run: the usual call, with the values already worked out.
                    a = new List<object>(args.Length);
                    for (int i = 0; i < args.Length; i++) a.Add(frame[i].Value);
                    return Invoke(env, t, a, writableNow);
                }
                // Common compiled text operations can use the resolved handler
                // without building an argument list. Evaluate each argument once.
                if (t is string text && args.Length == 1 && found_ is MethodSite quickSite &&
                    quickSite.Method.Quick is QuickMethod quick && quickSite.Fits(t, ctx.Module) && Timing.Timings.Recorder == null)
                {
                    object value = args[0](env);
                    try
                    {
                        if (value is string { Length: 1 } by && quickSite.Method is { Name: "split", Receiver: "string", Package: CorePackage })
                            return SplitSingle(text, by);
                        object answer = quick(t, 1, value, null);
                        if (answer != Interpreter.NotCore) return answer;
                        return interpreter.InvokeFound(quickSite.Method, t, [value], CallerScope(env, lex), ctx);
                    }
                    catch (Exception ex) when (NeedsPlace(ex, method, ctx)) { throw Place(ex, method, ctx); }
                }
                a = new List<object>(args.Length);
                foreach (Expr arg in args) a.Add(arg(env));
                return Invoke(env, t, a, false);
            };

            object Invoke(Env env, object t, List<object> a, bool writableNow)
            {
                // ->count(), ->has(key), ->to_string() of a plain value, without binding (see CoreMethod).
                if (core != 0 && interpreter.CoreMethod(t, core, a.Count > 0 ? a[0] : null, ctx.Module) is var found && found != Interpreter.NotCore)
                    return found;
                // Any other method may keep the value, so the variable hands it out.
                if (peek != null) t = target(env);
                if (!writableNow && writable != null && Ownership.ChangesReceiver(Values.Unwrap(t), name)) t = writable(env);
                try
                {
                    // The method this place found last time, while the value is of the same kind and nothing could
                    // come before it (see Interpreter.PlainMethod).
                    if (found_ is MethodSite known && known.Fits(t, ctx.Module))
                        return interpreter.InvokeFound(known.Method, t, a, CallerScope(env, lex), ctx);
                    if (FindMethodSite(interpreter, t, name, ctx.Module) is MethodSite site)
                    {
                        found_ = site;
                        return interpreter.InvokeFound(site.Method, t, a, CallerScope(env, lex), ctx);
                    }
                    object result = interpreter.InvokeMethod(t, name, a, null, CallerScope(env, lex), ctx, method);
                    // Looked for on the first calls, then now and then: a method's first call works out what its
                    // parameters and its result take.
                    if (core == 0 && t is Record called && !ReferenceEquals(recordSite?.Type, called.Type)
                        && (recordMisses++ < 4 || (recordMisses & 1023) == 0)
                        && RecordMethodSite.For(interpreter, called, name, args.Length) is { } made)
                        recordSite = made;
                    return result;
                }
                catch (Exception ex) when (NeedsPlace(ex, method, ctx))
                {
                    throw Place(ex, method, ctx);
                }
            }
        }

        private static MethodSite FindMethodSite(Interpreter interpreter, object target, string name, Module module)
        {
            if (interpreter.PlainMethod(target, name, module) is not MethodDefinition plain) return null;
            // Only distinguish numeric text when it resolves to a different method from other text.
            bool numberText = target is string s && Values.TryNumber(s, out _);
            bool apart = target is string && !ReferenceEquals(interpreter.PlainMethod(numberText ? "x" : "0", name, module), plain);
            return new MethodSite(target, module, plain, numberText, apart);
        }

        private Expr CompileCommandCall(CommandCallNode command, EvalContext ctx, Lex lex, bool iterate)
        {
            Interpreter interpreter = it;
            string name = command.Name;
            Expr[] args = PlainArguments(command.Arguments, name, ctx, lex);
            var site = new CallSite(command, command.Arguments, ctx) { IsLoopSource = iterate };
            // @f(...) where f is one of the region's variables (a function kept in it) is found by name.
            bool local = lex != null && lex.Region.Names.Contains(name);
            if (args == null || local)
            {
                return env =>
                {
                    try
                    {
                        Scope scope = Materialize(env, lex);
                        (List<object> a, ScriptMap named) = interpreter.EvaluateArguments(command.Arguments, scope, ctx, name);
                        return interpreter.CallCommand(name, a, named, scope, ctx, command, site);
                    }
                    catch (Exception ex) when (NeedsPlace(ex, command, ctx))
                    {
                        throw Place(ex, command, ctx);
                    }
                };
            }
            if (name == "secure_equals" && args.Length == 2 && args[0].Target is HmacExpression hmac)
                return CompareHmac(hmac, args[1], command, site, ctx, lex);
            if (name == "env" && args is [var key])
            {
                return env =>
                {
                    object value = key(env);
                    try
                    {
                        // Look up both the command and the environment after evaluating the argument.
                        object target = interpreter.ResolveUndotted(name, env.Scope, ctx, command);
                        if (target is CommandDefinition { Package: CorePackage, Name: "env" }
                            && value is string variable && Timing.Timings.Recorder == null)
                            return CorePackage.ReadEnvironment(interpreter.Host, variable, null);
                        Scope scope = target is UserFunction ? env.Scope : CallerScope(env, lex);
                        return interpreter.CallResolvedPlain(target, name, new object[] { value }, scope, ctx, command, site);
                    }
                    catch (Exception ex) when (NeedsPlace(ex, command, ctx)) { throw Place(ex, command, ctx); }
                };
            }
            // As the method tier's CallCommand: the script function an undotted name found last time, while it still would.
            CallCache cache = name.Contains('.') ? null : new CallCache();
            // Each argument as a number with no box, where it is one (see CompileNumber).
            Num[] numbers = command.Arguments.Select(a => CompileNumber(a.Value, lex)).ToArray();
            return env =>
            {
                object[] a;
                int done = 0;
                // The function this site called last, while it still is the one the name finds: straight into
                // its body, the values checked into its frame as CallPlain would check them.
                if (cache?.Seen is { } quick && interpreter.Options.Debugger == null && env.Scope.SeenFunction(name, quick) is UserFunction direct)
                {
                    UserFunction.DirectCall way = DirectCallFor(cache, direct, interpreter, args.Length);
                    if (way != null && direct.StillDirect(way))
                    {
                        Cell[] frame = FrameFor(way.Slots, args.Length);
                        done = FillDirectFrame(env, frame, way.Kinds, args, numbers);
                        if (done == args.Length)
                        {
                            try
                            {
                                return RunDirectCall(interpreter, way, frame, args.Length);
                            }
                            catch (Exception ex) when (NeedsPlace(ex, command, ctx))
                            {
                                throw Place(ex, command, ctx);
                            }
                        }
                        // A value the parameter doesn't take as it is: the usual way, which converts it or says why
                        // not, with the values worked out so far (the one that stopped included).
                        a = new object[args.Length];
                        for (int i = 0; i <= done; i++) a[i] = frame[i].Value;
                        done++;
                    }
                    else a = new object[args.Length];
                }
                else a = new object[args.Length];
                for (int i = done; i < a.Length; i++) a[i] = args[i](env);
                try
                {
                    Scope scope = env.Scope;
                    object target;
                    if (cache == null) target = interpreter.ResolveCallable(name, scope, ctx, command);
                    else if (cache.Seen is { } seen && scope.SeenFunction(name, seen) is UserFunction known) target = known;
                    else
                    {
                        target = interpreter.ResolveUndotted(name, scope, ctx, command);
                        if (target is UserFunction && scope.SeeFunction(name) is { } found && ReferenceEquals(found.Function, target)) cache.Seen = found;
                    }
                    if (target is CommandDefinition { Package: CorePackage, Name: "secure_equals" }
                        && a is [string left, string right] && Timing.Timings.Recorder == null)
                        return Boxes.Of(CorePackage.SecureEquals(left, right));
                    // A script function doesn't look at the caller's scope; anything else is given the call's own.
                    if (target is not UserFunction) scope = CallerScope(env, lex);
                    return interpreter.CallResolvedPlain(target, name, a, scope, ctx, command, site);
                }
                catch (Exception ex) when (NeedsPlace(ex, command, ctx))
                {
                    throw Place(ex, command, ctx);
                }
            };
        }

        private static UserFunction.DirectCall DirectCallFor(CallCache cache, UserFunction direct, Interpreter interpreter, int count)
        {
            UserFunction.DirectCall way = cache.Direct;
            // Tried on the first calls, then now and then: a function's first call works out what its
            // parameters' types mean, and the body is compiled when it first runs.
            if (!ReferenceEquals(cache.DirectFor, direct) || way == null && (cache.DirectMisses < 4 || (cache.DirectMisses & 1023) == 0))
            {
                way = direct.Direct(interpreter, count);
                if (way == null) cache.DirectMisses++;
                else cache.DirectMisses = 0;
                cache.DirectFor = direct;
                cache.Direct = way;
            }
            else if (way == null) cache.DirectMisses++;
            return way;
        }

        // Return the first argument that needs conversion. Its value is already in the frame.
        private static int FillDirectFrame(Env env, Cell[] frame, PlainKind[] kinds, Expr[] args, Num[] numbers)
        {
            int done = 0;
            for (; done < args.Length; done++)
            {
                PlainKind kind = kinds[done];
                if (numbers[done] is Num n && kind is PlainKind.Number or PlainKind.Int or PlainKind.Any && n(env, out double x))
                {
                    frame[done].O = Number;
                    frame[done].D = x;
                    if (kind == PlainKind.Int && !(Math.Abs(x) < 4503599627370496.0 ? (double)(long)x == x : !double.IsNaN(x))) break;
                    continue;
                }
                object v = args[done](env);
                frame[done].O = v;
                if (v is BareWord or BareList or LatePositional or DotMember || !kind.Holds(v)) break;
            }
            return done;
        }

        /// <summary>
        /// <c>$f(1, 2)</c>: a call of the function a variable holds, with values in their places. The arguments are
        /// worked out first and the variable read after them, as the interpreter does; a lambda is then called with
        /// no context made (see Interpreter.TryCallLambdaPlain), and anything else, or a call that isn't plain, is
        /// called the way the interpreter calls it. Null for arguments that need the interpreter (names, bare words).
        /// </summary>
        private Expr CompileValueCall(CallNode call, EvalContext ctx, Lex lex)
        {
            Expr[] args = PlainArguments(call.Arguments, null, ctx, lex);
            if (args == null) return null;
            Expr callee = Compile(call.Callee, ctx, lex);
            Interpreter interpreter = it;
            int count = args.Length;
            string name = null;
            return env =>
            {
                // What the call runs may set any variable: typed code that kept one looks again (see LambdaCallNumber).
                interpreter.ValueCalls++;
                object first = null, second = null;
                object[] a = null;
                if (count > 2)
                {
                    a = new object[count];
                    for (int i = 0; i < count; i++) a[i] = args[i](env);
                }
                else
                {
                    if (count > 0) first = args[0](env);
                    if (count > 1) second = args[1](env);
                }
                object target = callee(env);
                try
                {
                    if (count > 0 && Values.Unwrap(target) is Lambda lambda && count <= lambda.Node.Parameters.Count
                        && (a == null ? interpreter.TryCallLambdaPlain(lambda, first, second, count, out object result)
                            : interpreter.TryCallLambdaPlain(lambda, a, out result)))
                        return result;
                    var given = new List<object>(count);
                    if (a != null) given.AddRange(a);
                    else
                    {
                        if (count > 0) given.Add(first);
                        if (count > 1) given.Add(second);
                    }
                    name ??= Interpreter.SourceOf(call.Callee, ctx);
                    return interpreter.CallResolved(target, name, given, null, CallerScope(env, lex), ctx, call.Callee);
                }
                catch (Exception ex) when (NeedsPlace(ex, call, ctx))
                {
                    throw Place(ex, call, ctx);
                }
            };
        }

        /// <summary>
        /// <c>Point($data)</c>, <c>slugify($title)</c>: a call of what a bare name finds (a type, a function, a
        /// command), with values in their places. The arguments are worked out here and the name is found when the
        /// call is made, as the interpreter finds it. Null for arguments that need the interpreter, and for a name
        /// one of the region's variables may hold, which only its scope can find.
        /// </summary>
        private Expr CompileNamedCall(CallNode call, EvalContext ctx, Lex lex)
        {
            var id = (IdentifierNode)call.Callee;
            if (lex != null && lex.Region.Names.Contains(id.Name)) return null;
            Expr[] args = PlainArguments(call.Arguments, id.Name, ctx, lex);
            if (args == null) return null;
            Interpreter interpreter = it;
            return env =>
            {
                var given = new List<object>(args.Length);
                for (int i = 0; i < args.Length; i++) given.Add(args[i](env));
                try
                {
                    return interpreter.CallIdentifier(call, id, given, CallerScope(env, lex), ctx);
                }
                catch (Exception ex) when (NeedsPlace(ex, call, ctx))
                {
                    throw Place(ex, call, ctx);
                }
            };
        }

        private static object RunDirectCall(Interpreter interpreter, UserFunction.DirectCall way, Cell[] frame, int count)
        {
            // A body that only works out a number: run with numbers only, unless it gives the call back.
            if (way.Compiled.Block is RegionBlock { NumberBody: { } numberBody } numberRegion && count <= MaxNumberArguments)
            {
                Span<double> values = stackalloc double[count];
                bool plain = true;
                for (int i = 0; i < count && plain; i++)
                {
                    plain = frame[i].O == Number;
                    values[i] = frame[i].D;
                }
                if (plain)
                {
                    if (interpreter.CallNumber(way, numberBody, values, out double result)) return Boxes.Of(result);
                    numberRegion.Missed();
                }
            }
            return interpreter.CallDirect(way, frame);
        }

        private Expr CompileUnary(UnaryNode unary, EvalContext ctx, Lex lex)
        {
            Expr operand = Compile(unary.Operand, ctx, lex);
            switch (unary.Operator)
            {
                case "not":
                    return env => Boxes.Of(!Values.Truthy(Values.Unwrap(operand(env))));
                case "-":
                    return env =>
                    {
                        object o = Values.Unwrap(operand(env));
                        if (o is double d && d != 0) return Boxes.Of(-d);
                        try
                        {
                            if (it.TryNegateRecord(o, unary, ctx, out object turned)) return turned;
                            if (NativeTypeRegistry.TryNegate(o, out object negated)) return negated;
                            if (o is System.Numerics.BigInteger big) return WholeNumbers.Settle(-big);
                            return -Values.ToNumber(o, $"'-'{Interpreter.Where(unary, ctx)}");
                        }
                        catch (Exception ex) when (NeedsPlace(ex, unary, ctx))
                        {
                            throw Place(ex, unary, ctx);
                        }
                    };
            }
            return null;
        }

        private Expr CompileChain(ChainNode chain, EvalContext ctx, Lex lex)
        {
            Interpreter interpreter = it;
            Expr[] operands = chain.Operands.Select(o => Compile(o, ctx, lex)).ToArray();
            return env =>
            {
                object left = operands[0](env);
                for (int i = 0; i < chain.Links.Count; i++)
                {
                    object right = operands[i + 1](env);
                    object holds;
                    try
                    {
                        holds = interpreter.Binary(chain.Links[i].Operator, left, right, chain.Links[i], ctx);
                    }
                    catch (Exception ex) when (NeedsPlace(ex, chain, ctx))
                    {
                        throw Place(ex, chain, ctx);
                    }
                    if (!Values.Truthy(holds)) return Boxes.False;
                    left = right;
                }
                return Boxes.True;
            };
        }

        private Expr CompileConditional(ConditionalNode conditional, EvalContext ctx, Lex lex)
        {
            Expr test = Compile(conditional.Condition, ctx, lex);
            Expr yes = Compile(conditional.WhenTrue, ctx, lex);
            Expr no = Compile(conditional.WhenFalse, ctx, lex);
            return env => Values.Truthy(test(env)) ? yes(env) : no(env);
        }

        // Rejoining adjacent fields with their original delimiter is a slice. Only defer
        // local splits that have such a consumer. Any ordinary list read or mutation
        // replaces the offsets in OwnedList with a fresh list, invalidating this shortcut.
        private static string PrefixSource(ExprNode node, out char separator)
        {
            separator = default;
            if (node is not BinaryNode { Operator: "+", Left: BinaryNode { Operator: "+",
                Left: IndexNode { Target: VariableNode a, Index: LiteralNode { Kind: LiteralKind.Number, Value: "0", FenceTag: null } },
                Right: LiteralNode { Kind: LiteralKind.String, Value.Length: 1, Template: null, FenceTag: null } by },
                Right: IndexNode { Target: VariableNode b, Index: LiteralNode { Kind: LiteralKind.Number, Value: "1", FenceTag: null } } }
                || a.Name != b.Name) return null;
            separator = by.Value[0];
            return a.Name;
        }

        private Expr SplitAssignment(AssignmentNode node, EvalContext ctx, Lex lex, Expr fallback)
        {
            if (PrefixSource(node.Value, out char by) is string list && lex.Candidates(list) is [int source])
                return env => env.Slots[source].O is ScopeVariables.OwnedList { Fields: { } fields }
                    && fields.Separator == by && fields.Prefix.Length <= Interpreter.MaxRepeatedLength
                    ? fields : fallback(env);

            if (!lex.Region.Rejoined.Contains(node.Name) || node.Value is not MethodCallNode
                { Name: "split", NullSafe: false, Target: VariableNode input, Arguments:
                    [{ Name: null, Flag: false, Value: LiteralNode { Kind: LiteralKind.String,
                        Value.Length: 1, FenceTag: null, Template: null } delimiter }] }) return fallback;
            int[] slots = lex.Candidates(input.Name);
            int splitBasis = CoreStringBasis(ctx.Module, "split");
            return env =>
            {
                if (Stored(env, slots, input.Name) is string text && Timing.Timings.Recorder == null
                    && StillCore(ctx.Module, splitBasis)
                    && SplitFields.TryCreate(text, delimiter.Value[0]) is { } fields)
                    return new ScopeVariables.OwnedList(fields);
                return fallback(env);
            };
        }

        // A three-part credential needs just three slots. Keep empty fields and
        // fall back to the general splitter for any other number of separators.
        private static List<object> SplitSingle(string text, string by)
        {
            ReadOnlySpan<char> source = text;
            char separator = by[0];
            int first = source.IndexOf(separator);
            if (first < 0) return [text];
            var rest = source[(first + 1)..];
            int second = rest.IndexOf(separator);
            if (second < 0) return [source[..first].ToString(), rest.ToString()];
            var tail = rest[(second + 1)..];
            if (tail.Contains(separator)) return CorePackage.SplitItems(text, by);
            return [source[..first].ToString(), rest[..second].ToString(), tail.ToString()];
        }

        private bool SplitAt(IndexNode index, EvalContext ctx, out MethodCallNode method, out string by, out int field)
        {
            method = index.Target as MethodCallNode;
            by = null;
            field = -1;
            if (method is not { Name: "split", NullSafe: false }
                || method.Arguments is not [{ Name: null, Flag: false, Value: LiteralNode { Kind: LiteralKind.String, FenceTag: null, Template: null } separator }]
                || index.Index is not LiteralNode { Kind: LiteralKind.Number, FenceTag: null } number
                || !int.TryParse(number.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out field))
                return false;

            if (CoreStringBasis(ctx.Module, "split") < 0) return false;
            by = separator.Value;
            return true;
        }

        /// <summary>A constant field of a split only needs the separators up to that field.</summary>
        private Expr SplitField(IndexNode index, EvalContext ctx, Lex lex)
        {
            if (!SplitAt(index, ctx, out MethodCallNode method, out string by, out int field)) return null;
            Module module = ctx.Module;
            int basis = module.Tables.MethodVersion;
            Expr receiver = Compile(method.Target, ctx, lex);
            Expr writable = WritableReceiver(method, ctx, lex);
            return env =>
            {
                object target = receiver(env);
                if (target is string text && module.Tables.MethodVersion == basis && !Interpreter.HasExtensions(module) && Timing.Timings.Recorder == null)
                    return CorePackage.SplitField(text, by, field);

                if (writable != null && Ownership.ChangesReceiver(Values.Unwrap(target), "split")) target = writable(env);
                object parts;
                try
                {
                    parts = it.InvokeMethod(target, "split", new List<object> { by }, null, CallerScope(env, lex), ctx, method);
                }
                catch (Exception ex) when (NeedsPlace(ex, method, ctx))
                {
                    throw Place(ex, method, ctx);
                }
                return ReadIndex(parts, (double)field, index, ctx, env);
            };
        }

        /// <summary>$x.name for anything but a plain map.</summary>
        private object MemberSlow(object t, Env env, MemberNode member, EvalContext ctx)
        {
            string name = member.Name;
            try
            {
                if (t == null)
                {
                    if (member.NullSafe) return null;
                    throw it.Fail(member, ctx, Interpreter.NullFieldMessage(name, Interpreter.SourceOf(member.Target, ctx)), ErrorTypes.Null);
                }
                it.GuardPrivate(t, name, method: false, env.Scope, member, ctx);
                if (t is RefinedValue placed && Neighbours.IsName(name)) it.GuardNeighbour(placed, member, env.Scope, ctx);
                if (t is EnumType words && !words.ContainsKey(name) && name.Length > 0)
                    throw it.Fail(member, ctx, EnumType.NoMember(words.Name, name, words.Keys.ToList()), ErrorTypes.Name);
                return it.GetMember(t, name, member, ctx);
            }
            catch (Exception ex) when (NeedsPlace(ex, member, ctx))
            {
                throw Place(ex, member, ctx);
            }
        }

        private object ReadIndex(object t, object k, IndexNode index, EvalContext ctx, Env env)
        {
            if (t is List<object> list && k is double d)
            {
                int i = (int)d;
                if (i == d)
                {
                    if (i < 0) i += list.Count;
                    return i >= 0 && i < list.Count ? list[i] : null;
                }
            }
            try
            {
                if (k is string field) it.GuardPrivate(t, field, method: false, env.Scope, index, ctx);
                return it.GetIndex(t, k, index, ctx);
            }
            catch (Exception ex) when (NeedsPlace(ex, index, ctx))
            {
                throw Place(ex, index, ctx);
            }
        }

        /// <summary>a op b for anything but two plain numbers, as the interpreter works it out.</summary>
        private object BinarySlow(string op, object a, object b, BinaryNode bin, EvalContext ctx)
        {
            try
            {
                return it.Binary(op, a, b, bin, ctx);
            }
            catch (Exception ex) when (NeedsPlace(ex, bin, ctx))
            {
                throw Place(ex, bin, ctx);
            }
        }

        private Expr Binary(BinaryNode bin, EvalContext ctx, Lex lex)
        {
            Interpreter interpreter = it;
            string op = bin.Operator;
            switch (op)
            {
                case "and":
                {
                    Expr l = Compile(bin.Left, ctx, lex), r = Compile(bin.Right, ctx, lex);
                    return env => Boxes.Of(Values.Truthy(l(env)) && Values.Truthy(r(env)));
                }
                case "or":
                {
                    Expr l = Compile(bin.Left, ctx, lex), r = Compile(bin.Right, ctx, lex);
                    return env => Boxes.Of(Values.Truthy(l(env)) || Values.Truthy(r(env)));
                }
                // As the interpreter: a variable or field on the left that isn't there is null, which the interpreter works out.
                case "??" when bin.Left is not (VariableNode or MemberNode):
                {
                    Expr l = Compile(bin.Left, ctx, lex), r = Compile(bin.Right, ctx, lex);
                    return env => l(env) ?? r(env);
                }
                case "??" or ".":
                    return null;
            }
            // Join two strings around a literal separator in one allocation.
            // Finish the first addition before reading the last operand whenever
            // it could invoke an operator, convert a value or raise a length error.
            if (op == "+" && bin.Left is BinaryNode { Operator: "+", Right: LiteralNode
                { Kind: LiteralKind.String, FenceTag: null, Template: null } separator } inner)
            {
                Expr first = Compile(inner.Left, ctx, lex), last = Compile(bin.Right, ctx, lex);
                string middle = separator.Value;
                return env =>
                {
                    object a = first(env);
                    if (a is string prefix && prefix.Length <= Interpreter.MaxRepeatedLength - middle.Length)
                    {
                        object b = last(env);
                        if (b is string suffix && suffix.Length <= Interpreter.MaxRepeatedLength - middle.Length - prefix.Length)
                            return string.Concat(prefix, middle, suffix);
                        return BinarySlow("+", prefix + middle, b, bin, ctx);
                    }
                    return BinarySlow("+", BinarySlow("+", a, middle, inner, ctx), last(env), bin, ctx);
                };
            }
            // $user.handle == @kyle: whether @kyle is a handle depends on the scope, so the interpreter decides.
            if (op is "==" or "!=" or "===" or "!==" && (bin.Left is CommandCallNode { ArgumentList: null } || bin.Right is CommandCallNode { ArgumentList: null }))
                return null;
            Expr left = Compile(bin.Left, ctx, lex), right = Compile(bin.Right, ctx, lex);
            Expr boxed = PlainBinary(op, left, right, bin, ctx) ?? (env =>
            {
                object a = left(env);
                object b = right(env);
                if (a is double x && b is double y && Interpreter.PlainNumbers(op, x, y) is object plain) return plain;
                return BinarySlow(op, a, b, bin, ctx);
            });
            // Numbers from slots and literals, worked out without boxing what is in between; anything else (text, a
            // number past the safe limit, a division by zero) takes the boxed way, which the number way never changes.
            if (NumberOperator(op) != 0 && CompileNumber(bin, lex) is Num whole)
                return env => whole(env, out double r) ? Boxes.Of(r) : boxed(env);
            if (op is "<" or "<=" or ">" or ">=" or "==" or "!=" && CompileNumber(bin.Left, lex) is Num nl && CompileNumber(bin.Right, lex) is Num nr)
            {
                return NumberComparison(op, nl, nr, boxed);
            }
            return boxed;
        }

        private static Expr NumberComparison(string op, Num nl, Num nr, Expr boxed)
        {
            return op switch
            {
                "<" => env => nl(env, out double x) && nr(env, out double y) ? Boxes.Of(x.CompareTo(y) < 0) : boxed(env),
                "<=" => env => nl(env, out double x) && nr(env, out double y) ? Boxes.Of(x.CompareTo(y) <= 0) : boxed(env),
                ">" => env => nl(env, out double x) && nr(env, out double y) ? Boxes.Of(x.CompareTo(y) > 0) : boxed(env),
                ">=" => env => nl(env, out double x) && nr(env, out double y) ? Boxes.Of(x.CompareTo(y) >= 0) : boxed(env),
                "==" => env => nl(env, out double x) && nr(env, out double y) ? Boxes.Of(x == y) : boxed(env),
                _ => env => nl(env, out double x) && nr(env, out double y) ? Boxes.Of(x != y) : boxed(env),
            };
        }

        /// <summary>A number worked out from a region's slots without boxing: false when it isn't a plain number.</summary>
        private delegate bool Num(Env env, out double value);

        // The operators Interpreter.PlainNumbers works out to a number, by code; 0 for any other.
        private static int NumberOperator(string op) => op switch
        {
            "+" => 1, "-" => 2, "*" => 3, "/" => 4, "%" => 5, "%%" => 6, "~/" => 7, _ => 0,
        };

        /// <summary>
        /// x % y for y != 0, as .NET gives it: whole numbers below 2^53 by whole-number division, which costs far less than
        /// the floating-point remainder (and gives the same, a zero keeping x's sign); anything else the usual way.
        /// </summary>
        private static double Remainder(double x, double y)
        {
            const double whole = 9007199254740992.0;
            if (Math.Abs(x) < whole && Math.Abs(y) < whole)
            {
                long a = (long)x, b = (long)y;
                if (a == x && b == y && b != 0)
                {
                    long r = a % b;
                    return r == 0 && double.IsNegative(x) ? -0.0 : r;
                }
            }
            return x % y;
        }

        /// <summary><see cref="Interpreter.PlainNumbers"/> for an operator of <see cref="NumberOperator"/>.</summary>
        private static bool NumberOp(int code, double x, double y, out double r)
        {
            const double limit = WholeNumbers.SafeLimit;
            switch (code)
            {
                case 1: r = x + y; return Math.Abs(r) < limit;
                case 2: r = x - y; return Math.Abs(r) < limit;
                case 3: r = x * y; return Math.Abs(r) < limit;
                case 4: r = y == 0 ? 0 : x / y; return y != 0;
                case 5:
                    if (y == 0)
                    {
                        r = 0;
                        return false;
                    }
                    r = Remainder(x, y);
                    return true;
                case 6:
                    if (y == 0)
                    {
                        r = 0;
                        return false;
                    }
                    r = Remainder(x, y);
                    if (r != 0 && (r < 0) != (y < 0)) r += y;
                    return true;
                case 7: r = y == 0 ? 0 : Math.Floor(x / y); return y != 0;
                default: r = 0; return false;
            }
        }

        /// <summary>
        /// An expression of numbers from a region's slots, number literals and the operators of <see cref="NumberOperator"/>,
        /// which reads nothing else and changes nothing, so the boxed way can be taken after it gives up. Null for anything else.
        /// </summary>
        private Num CompileNumber(ExprNode node, Lex lex)
        {
            if (lex == null) return null;
            switch (node)
            {
                case LiteralNode { Kind: LiteralKind.Number, FenceTag: null } lit:
                {
                    object n = lit.Memo ??= WholeNumbers.ParseLiteral(lit.Value);
                    if (n is not double d) return null;
                    return (Env _, out double value) =>
                    {
                        value = d;
                        return true;
                    };
                }
                case VariableNode v:
                {
                    int[] candidates = lex.Candidates(v.Name);
                    if (candidates.Length == 0) return null;
                    if (candidates.Length == 1)
                    {
                        int only = candidates[0];
                        return (Env env, out double value) =>
                        {
                            ref Cell cell = ref env.Slots[only];
                            object o = cell.O;
                            if (o == Number)
                            {
                                value = cell.D;
                                return true;
                            }
                            if (o is double d)
                            {
                                value = d;
                                return true;
                            }
                            value = 0;
                            return false;
                        };
                    }
                    return (Env env, out double value) =>
                    {
                        Cell[] slots = env.Slots;
                        foreach (int c in candidates)
                        {
                            object o = slots[c].O;
                            if (o == Unset) continue;
                            if (o == Number)
                            {
                                value = slots[c].D;
                                return true;
                            }
                            if (o is double d)
                            {
                                value = d;
                                return true;
                            }
                            break;
                        }
                        value = 0;
                        return false;
                    };
                }
                case BinaryNode bin when NumberOperator(bin.Operator) is int code && code != 0 && !Interpreter.MayBeCompound(bin):
                {
                    Num l = CompileNumber(bin.Left, lex), r = CompileNumber(bin.Right, lex);
                    if (l == null || r == null) return null;
                    return NumberBinary(code, l, r);
                }
                default:
                    return null;
            }
        }

        /// <summary>Two numbers combined with the operator <see cref="NumberOperator"/> gives <paramref name="code"/>.</summary>
        private static Num NumberBinary(int code, Num l, Num r)
        {
            return code switch
            {
                1 => (Env env, out double value) =>
                {
                    if (l(env, out double x) && r(env, out double y))
                    {
                        value = x + y;
                        return Math.Abs(value) < WholeNumbers.SafeLimit;
                    }
                    value = 0;
                    return false;
                },
                2 => (Env env, out double value) =>
                {
                    if (l(env, out double x) && r(env, out double y))
                    {
                        value = x - y;
                        return Math.Abs(value) < WholeNumbers.SafeLimit;
                    }
                    value = 0;
                    return false;
                },
                3 => (Env env, out double value) =>
                {
                    if (l(env, out double x) && r(env, out double y))
                    {
                        value = x * y;
                        return Math.Abs(value) < WholeNumbers.SafeLimit;
                    }
                    value = 0;
                    return false;
                },
                _ => (Env env, out double value) =>
                {
                    value = 0;
                    return l(env, out double x) && r(env, out double y) && NumberOp(code, x, y, out value);
                },
            };
        }

        /// <summary>
        /// The usual operators, written out for two numbers as <see cref="Interpreter.PlainNumbers"/> works them out,
        /// so a turn of a loop doesn't look the operator up again; anything else takes the slow path. Null for other
        /// operators.
        /// </summary>
        private Expr PlainBinary(string op, Expr left, Expr right, BinaryNode bin, EvalContext ctx)
        {
            const double limit = WholeNumbers.SafeLimit;
            switch (op)
            {
                case "+":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        if (a is double x && b is double y && Math.Abs(x + y) < limit) return Boxes.Of(x + y);
                        return BinarySlow(op, a, b, bin, ctx);
                    };
                case "-":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        if (a is double x && b is double y && Math.Abs(x - y) < limit) return Boxes.Of(x - y);
                        return BinarySlow(op, a, b, bin, ctx);
                    };
                case "*":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        if (a is double x && b is double y && Math.Abs(x * y) < limit) return Boxes.Of(x * y);
                        return BinarySlow(op, a, b, bin, ctx);
                    };
                case "<":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        return a is double x && b is double y ? Boxes.Of(x.CompareTo(y) < 0) : BinarySlow(op, a, b, bin, ctx);
                    };
                case "<=":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        return a is double x && b is double y ? Boxes.Of(x.CompareTo(y) <= 0) : BinarySlow(op, a, b, bin, ctx);
                    };
                case ">":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        return a is double x && b is double y ? Boxes.Of(x.CompareTo(y) > 0) : BinarySlow(op, a, b, bin, ctx);
                    };
                case ">=":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        return a is double x && b is double y ? Boxes.Of(x.CompareTo(y) >= 0) : BinarySlow(op, a, b, bin, ctx);
                    };
                case "==":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        return a is double x && b is double y ? Boxes.Of(x == y) : BinarySlow(op, a, b, bin, ctx);
                    };
                case "!=":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        return a is double x && b is double y ? Boxes.Of(x != y) : BinarySlow(op, a, b, bin, ctx);
                    };
                case "%":
                    return env =>
                    {
                        object a = left(env), b = right(env);
                        return a is double x && b is double y && y != 0 ? Boxes.Of(Remainder(x, y)) : BinarySlow(op, a, b, bin, ctx);
                    };
            }
            return null;
        }

        /// <summary>
        /// Arguments that are only positional values with nothing a parameter could read differently (bare words,
        /// .name, @handles, text kept as written); null for any other call, which the interpreter's binder handles.
        /// </summary>
        private Expr[] PlainArguments(IReadOnlyList<ArgumentNode> arguments, string callName, EvalContext ctx, Lex lex)
        {
            if (lex != null && arguments.Any(a => a.Value != null && UnsafeLambda(a.Value, lex))) lex.Region.Refused = true;
            var result = new Expr[arguments.Count];
            for (int i = 0; i < arguments.Count; i++)
            {
                ArgumentNode a = arguments[i];
                if (a.Name != null || a.Flag || a.Value == null) return null;
                if (Interpreter.TextAsWritten(a.Value, callName) != null) return null;
                // A method's result is already a value. Names such as the format
                // in @check($text->encode(format: ...)) bind inside that method,
                // so they cannot be bare words of the enclosing call.
                bool plain = a.Value is MethodCallNode
                    ? a.Value.DescendantsAndSelf().All(n => n is not (LambdaNode or ErrorNode))
                    : a.Value.DescendantsAndSelf().All(n => n is not (IdentifierNode or LambdaNode or ErrorNode
                        or CommandCallNode { ArgumentList: null } or BinaryNode { Operator: "." } or MemberNode { DottedName: not null }));
                if (!plain) return null;
                result[i] = Compile(a.Value, ctx, lex);
            }
            return result;
        }

        #endregion
    }
}
