using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    /// <summary>
    /// The native tier: a typed function body (see FastBlocks.Numbers) that calls functions like it, fib's kind, made
    /// into x86-64 machine code on Linux and Intel macOS. The machine code does what the typed nodes do, with the same checks: each
    /// statement counts its step, a call counts its depth, a sum past the safe whole numbers or a value a parameter
    /// doesn't take gives the call back. It only reads and writes numbers on its own stack and in a
    /// <see cref="NativeContext"/> there, so the collector can run while it does.
    /// <para>
    /// A call into it first checks that every name its bodies call still finds the function it found when the code was
    /// made (see <see cref="Binding"/>). Anything it can't answer gives the whole call back, as a typed body does: the
    /// typed tier runs it again from the start, which is safe as these bodies set nothing. The checks a step falls due
    /// for now and then (the step limit, the time limit, a stop) are the interpreter's own, called back from the code.
    /// </para>
    /// </summary>
    internal sealed partial class FastBlocks
    {
        /// <summary>The state machine code keeps while it runs, on the calling thread's stack.</summary>
        [StructLayout(LayoutKind.Sequential)]
        internal unsafe struct NativeContext
        {
            public long Steps;      // 0: the interpreter's step count
            public long StepStop;   // 8: the step a check falls due at
            public long DepthLeft;  // 16: calls that may still be made before the call depth limit
            public long StackLimit; // 24: the lowest the stack may go (given as a budget of bytes)
            public long Failed;     // 32: 0 while it runs, 1 when it gave the call back, 2 when a check threw
            public IntPtr Check;    // 40: Native.Check, for a step that falls due for a check
            // For a loop (see Native.RunLoop):
            public double* Vars;    // 48: the numbers of the cells it reads and sets
            public long Total;      // 56: its turns
            public double First;    // 64: its first number
            public double Every;    // 72: what each turn adds
            public long Done;       // 80: the turn it gave back at
        }

        /// <summary>A loop made into machine code: where it starts, and the cells it keeps as numbers, in order.</summary>
        internal sealed class NativeLoop
        {
            public IntPtr Entry;
            public int[] Slots;
        }

        /// <summary>A body made into machine code: where it starts, and what each of its calls goes to.</summary>
        internal sealed class NativeCode
        {
            public IntPtr Entry;
            public CallNumber[] Sites;
            public NumberCode[] Targets;
            public PlainKind[][] Kinds;
            public PlainKind[] Results;
            public PlainKind[] Own;
            // The last binding a call checked, kept while every name still finds what it found.
            public Binding Bound;
        }

        /// <summary>A name a body calls, from the scope its function was made in, and what it found.</summary>
        internal readonly record struct Edge(Scope Scope, CallNumber Site, Scope.FunctionSeen Seen, UserFunction Function, UserFunction.DirectCall Way);

        /// <summary>What every call in a body's machine code found, starting from one function's scope.</summary>
        internal sealed class Binding(Scope root, Edge[] edges)
        {
            public Scope Root => root;

            public Edge[] Edges => edges;

            /// <summary>Whether every name still finds the function it found, and each can still be called straight.</summary>
            public bool Holds()
            {
                foreach (Edge e in edges)
                {
                    if (!ReferenceEquals(e.Scope.SeenFunction(e.Site.Name, e.Seen), e.Function) || !e.Function.StillDirect(e.Way)) return false;
                }
                return true;
            }
        }

        internal static unsafe class Native
        {
            /// <summary>Whether this x64 Unix process can run emitted machine code.</summary>
            public static readonly bool On = RuntimeInformation.ProcessArchitecture == Architecture.X64
                && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.X64)
                && Environment.GetEnvironmentVariable(EnvironmentVariables.NoNative) != "1" && Memory.Ready;

            // Below this many bytes of stack left the code gives the call back; each call takes a few dozen.
            private const long StackBudget = 64 * 1024;

            // Bodies whose making or binding failed this often run typed only.
            private const int MissesAllowed = 3;

            // The most bodies one call's machine code reaches.
            private const int MostBodies = 32;

            private static readonly object Gate = new object();

            private static IntPtr enter;

            /// <summary>How many calls machine code has answered, for tests.</summary>
            internal static long Runs;

            /// <summary>
            /// Runs a call of <paramref name="function"/> as machine code: false when it doesn't (the body can't be made
            /// into it, a name finds something else, or the code gave the call back), and the typed tier runs it.
            /// </summary>
            public static bool TryRun(Interpreter interpreter, UserFunction.DirectCall direct, NumberCode code, ReadOnlySpan<double> values, int depth, out double value)
            {
                value = 0;
                UserFunction function = direct.Function;
                NativeCode native = code.Native;
                if (native == null && code.NativeMisses > MissesAllowed) return false;
                Binding bound = native?.Bound;
                if (bound == null || !ReferenceEquals(bound.Root, function.Closure) || !bound.Holds())
                {
                    bound = Bind(interpreter, direct, code);
                    if (bound == null)
                    {
                        code.NativeMisses++;
                        return false;
                    }
                    native = code.Native;
                    native.Bound = bound;
                }
                foreach (Edge e in bound.Edges) Dependencies.DependencyTrace.Reached(e.Function.Module, e.Function.Element.Span.Start);
                if (values.Length > MaxNumberArguments || !Takes(native.Own, values)) return false;
                double* args = stackalloc double[MaxNumberArguments];
                for (int i = 0; i < values.Length; i++) args[i] = values[i];
                long from = interpreter.steps;
                NativeContext ctx = default;
                ctx.Steps = from;
                ctx.StepStop = interpreter.stepStop;
                ctx.DepthLeft = interpreter.Options.MaxCallDepth - depth;
                ctx.StackLimit = StackBudget;
                ctx.Check = (IntPtr)(delegate* unmanaged<NativeContext*, int, int>)&Check;
                Interpreter was = running;
                running = interpreter;
                double result;
                try
                {
                    result = ((delegate* unmanaged<NativeContext*, double*, IntPtr, double>)enter)(&ctx, args, native.Entry);
                }
                finally
                {
                    running = was;
                }
                if (ctx.Failed == 0)
                {
                    Interlocked.Increment(ref Runs);
                    interpreter.steps = ctx.Steps;
                    value = result;
                    return true;
                }
                if (ctx.Failed == 2)
                {
                    Exception thrown = Native.thrown;
                    Native.thrown = null;
                    ExceptionDispatchInfo.Capture(thrown).Throw();
                }
                // Given back: the typed tier counts the steps again from where the call began.
                interpreter.steps = from;
                return false;
            }

            /// <summary>
            /// Runs the turns of a typed loop whose body is one <see cref="NumberSetStep"/> as machine code: the turn the
            /// loop goes on from, which is <paramref name="total"/> when it ran them all and 0 when it ran none.
            /// </summary>
            public static int RunLoop(ref NativeLoop made, ref bool tried, LoopStep step, Cell[] slots, int loopSlot, double first, double every, int total)
            {
                var set = (NumberSetStep)step;
                if (made == null)
                {
                    if (tried) return 0;
                    tried = true;
                    lock (Gate) made = MakeLoop(set, loopSlot);
                    if (made == null) return 0;
                }
                int[] cells = made.Slots;
                Interpreter interpreter = set.Interpreter;
                double* vars = stackalloc double[cells.Length];
                // Every cell it reads holds a number now, kept beside it or boxed; the loop's is set each turn.
                for (int k = 0; k < cells.Length; k++)
                {
                    ref Cell cell = ref slots[cells[k]];
                    object held = cell.O;
                    if (held == Number) vars[k] = cell.D;
                    else if (held is double d) vars[k] = d;
                    else if (cells[k] != loopSlot) return 0;
                }
                NativeContext ctx = default;
                ctx.Steps = interpreter.steps;
                ctx.StepStop = interpreter.stepStop;
                ctx.Check = (IntPtr)(delegate* unmanaged<NativeContext*, int, int>)&Check;
                ctx.Vars = vars;
                ctx.Total = total;
                ctx.First = first;
                ctx.Every = every;
                Interpreter was = running;
                running = interpreter;
                try
                {
                    ((delegate* unmanaged<NativeContext*, double*, IntPtr, double>)enter)(&ctx, vars, made.Entry);
                }
                finally
                {
                    running = was;
                }
                // The turns it ran are done, given back or not: their numbers go to the cells.
                long ran = ctx.Failed == 0 ? total : ctx.Done;
                if (ran > 0 || ctx.Failed == 2)
                {
                    // Only the loop's cell and the one set change; the mark is written where it isn't there already.
                    foreach (int c in (ReadOnlySpan<int>)[loopSlot, set.Only])
                    {
                        ref Cell cell = ref slots[c];
                        if (cell.O != Number) cell.O = Number;
                        cell.D = vars[Array.IndexOf(cells, c)];
                    }
                }
                if (ctx.Failed == 2)
                {
                    Exception thrown = Native.thrown;
                    Native.thrown = null;
                    ExceptionDispatchInfo.Capture(thrown).Throw();
                }
                interpreter.steps = ctx.Steps;
                if (ctx.Failed == 0) Interlocked.Increment(ref Runs);
                return (int)ran;
            }

            private static NativeLoop MakeLoop(NumberSetStep set, int loopSlot)
            {
                if (set.Only < 0 || set.Only == loopSlot || set.Code is not (0 or 1) || !Plain(set.Value)) return null;
                var cells = new List<int> { loopSlot };
                if (!cells.Contains(set.Only)) cells.Add(set.Only);
                Cells(set.Value, cells);
                var asm = new X64();
                var writer = new BodyWriter(asm, null, null, null, null) { Cells = cells };
                if (!writer.WriteLoop(set, loopSlot)) return null;
                IntPtr at = Memory.Place(asm.Finish());
                return at == IntPtr.Zero ? null : new NativeLoop { Entry = at, Slots = cells.ToArray() };
            }

            // Numbers worked out from cells, numbers written in the script and the operators, with no call.
            private static bool Plain(NumberNode node) => node switch
            {
                ConstantNumber or SlotNumber => true,
                AddNumber n => Plain(n.left.Node) && Plain(n.right.Node),
                SubtractNumber n => Plain(n.left.Node) && Plain(n.right.Node),
                MultiplyNumber n => Plain(n.left.Node) && Plain(n.right.Node),
                RemainderNumber n => Plain(n.left.Node) && Plain(n.right.Node),
                RemainderByNumber n => Plain(n.left.Node),
                OperatorNumber { Code: 4 } n => Plain(n.Left) && Plain(n.Right),
                _ => false,
            };

            private static void Cells(NumberNode node, List<int> cells)
            {
                switch (node)
                {
                    case SlotNumber s: if (!cells.Contains(s.Slot)) cells.Add(s.Slot); break;
                    case AddNumber n: Cells(n.left.Node, cells); Cells(n.right.Node, cells); break;
                    case SubtractNumber n: Cells(n.left.Node, cells); Cells(n.right.Node, cells); break;
                    case MultiplyNumber n: Cells(n.left.Node, cells); Cells(n.right.Node, cells); break;
                    case RemainderNumber n: Cells(n.left.Node, cells); Cells(n.right.Node, cells); break;
                    case RemainderByNumber n: Cells(n.left.Node, cells); break;
                    case OperatorNumber n: Cells(n.Left, cells); Cells(n.Right, cells); break;
                }
            }

            [ThreadStatic] private static Interpreter running;
            [ThreadStatic] private static Exception thrown;

            /// <summary>A step that falls due for a check, called from the machine code: 0 to go on, 1 when the check threw.</summary>
            [UnmanagedCallersOnly]
            private static int Check(NativeContext* ctx, int site)
            {
                Interpreter interpreter = running;
                try
                {
                    (Module module, MarkupElement element) = Volatile.Read(ref sites)[site];
                    interpreter.steps = ctx->Steps;
                    StepChecked(interpreter, module, element);
                    ctx->Steps = interpreter.steps;
                    ctx->StepStop = interpreter.stepStop;
                    return 0;
                }
                catch (Exception ex)
                {
                    thrown = ex;
                    ctx->Failed = 2;
                    return 1;
                }
            }

            // The statements machine code counts steps for, by number, so a check knows where it is.
            private static (Module, MarkupElement)[] sites = new (Module, MarkupElement)[64];
            private static readonly Dictionary<MarkupElement, int> siteNumbers = new Dictionary<MarkupElement, int>(ReferenceEqualityComparer.Instance);

            private static int Site(Module module, MarkupElement element)
            {
                if (siteNumbers.TryGetValue(element, out int n)) return n;
                n = siteNumbers.Count;
                (Module, MarkupElement)[] all = sites;
                if (n == all.Length)
                {
                    var grown = new (Module, MarkupElement)[n * 2];
                    Array.Copy(all, grown, n);
                    all = grown;
                }
                all[n] = (module, element);
                Volatile.Write(ref sites, all);
                siteNumbers[element] = n;
                return n;
            }

            private sealed class Shape
            {
                public CallNumber[] Sites;
                public NumberCode[] Targets;
                public PlainKind[][] Kinds;
                public PlainKind[] Results;
                // What the body's own parameters take.
                public PlainKind[] Own;
                // Whether every number it returns is whole, taking each call that gives an int to give one.
                public bool ReturnsWhole;
            }

            /// <summary>
            /// Works out what every call reachable from <paramref name="code"/> finds, makes the bodies that have no machine
            /// code yet, and gives the binding: null when any of it can't be.
            /// </summary>
            private static Binding Bind(Interpreter interpreter, UserFunction.DirectCall direct, NumberCode code)
            {
                UserFunction function = direct.Function;
                if (!Takes(direct, direct.Kinds.Length)) return null;
                var own = new Dictionary<NumberCode, PlainKind[]>(ReferenceEqualityComparer.Instance) { [code] = direct.Kinds };
                var shapes = new Dictionary<NumberCode, Shape>(ReferenceEqualityComparer.Instance);
                var edges = new List<Edge>();
                var done = new HashSet<(NumberCode, Scope)>();
                var queue = new Queue<(NumberCode, Scope)>();
                queue.Enqueue((code, function.Closure));
                done.Add((code, function.Closure));
                while (queue.Count > 0)
                {
                    (NumberCode c, Scope scope) = queue.Dequeue();
                    if (done.Count > MostBodies) return null;
                    if (!shapes.TryGetValue(c, out Shape shape))
                    {
                        List<CallNumber> found = Calls(c);
                        if (found == null) return null;
                        shape = new Shape
                        {
                            Sites = found.ToArray(),
                            Targets = new NumberCode[found.Count],
                            Kinds = new PlainKind[found.Count][],
                            Results = new PlainKind[found.Count],
                        };
                        shapes[c] = shape;
                    }
                    for (int i = 0; i < shape.Sites.Length; i++)
                    {
                        CallNumber site = shape.Sites[i];
                        if (!site.Bind(scope, out Scope.FunctionSeen at, out UserFunction target, out UserFunction.DirectCall way, out NumberCode body)) return null;
                        if (!Takes(way, site.Args.Length)) return null;
                        if (own.TryGetValue(body, out PlainKind[] kinds) ? !kinds.AsSpan().SequenceEqual(way.Kinds) : !own.TryAdd(body, way.Kinds)) return null;
                        if (shape.Targets[i] == null)
                        {
                            shape.Targets[i] = body;
                            shape.Kinds[i] = (PlainKind[])way.Kinds.Clone();
                            shape.Results[i] = way.Result;
                        }
                        else if (!Same(shape, i, body, way)) return null;
                        edges.Add(new Edge(scope, site, at, target, way));
                        if (done.Add((body, target.Closure))) queue.Enqueue((body, target.Closure));
                    }
                }
                // A body that calls nothing is quick enough typed: the way in would cost more than it saves.
                if (edges.Count == 0)
                {
                    code.NativeMisses = MissesAllowed + 1;
                    return null;
                }
                return MakeBinding(function, edges, shapes, own);
            }

            private static Binding MakeBinding(UserFunction function, List<Edge> edges, Dictionary<NumberCode, Shape> shapes,
                Dictionary<NumberCode, PlainKind[]> own)
            {
                foreach ((NumberCode c, Shape shape) in shapes) shape.Own = (PlainKind[])own[c].Clone();
                // Taking every call that gives an int to give a whole one, as each either checks it or has this proved too.
                foreach ((NumberCode c, Shape shape) in shapes) shape.ReturnsWhole = Wholes.Returns(c, shape);
                lock (Gate)
                {
                    var making = new List<NumberCode>();
                    foreach ((NumberCode c, Shape shape) in shapes)
                    {
                        if (c.Native is { } made)
                        {
                            if (!made.Own.AsSpan().SequenceEqual(shape.Own)) return null;
                            for (int i = 0; i < shape.Sites.Length; i++)
                            {
                                if (!ReferenceEquals(made.Targets[i], shape.Targets[i]) || made.Results[i] != shape.Results[i] || !made.Kinds[i].AsSpan().SequenceEqual(shape.Kinds[i]))
                                    return null;
                            }
                        }
                        else making.Add(c);
                    }
                    if (making.Count > 0 && !Make(making, shapes)) return null;
                }
                return new Binding(function.Closure, edges.ToArray());
            }

            // The values a call's parameters and result take that the machine code checks: a number, or a whole one.
            private static bool Takes(UserFunction.DirectCall way, int count)
            {
                if (way.Kinds.Length != count || !Checkable(way.Result)) return false;
                foreach (PlainKind k in way.Kinds)
                {
                    if (!Checkable(k)) return false;
                }
                return true;
            }

            private static bool Takes(PlainKind[] kinds, ReadOnlySpan<double> values)
            {
                if (kinds.Length != values.Length) return false;
                for (int i = 0; i < values.Length; i++)
                {
                    if (kinds[i] == PlainKind.Int && !IsWhole(values[i])) return false;
                }
                return true;
            }

            private static bool Checkable(PlainKind kind) => kind is PlainKind.Any or PlainKind.Number or PlainKind.Int;

            private static bool Same(Shape shape, int i, NumberCode body, UserFunction.DirectCall way) =>
                ReferenceEquals(shape.Targets[i], body) && shape.Results[i] == way.Result && shape.Kinds[i].AsSpan().SequenceEqual(way.Kinds);

            /// <summary>The calls of a body in the order the machine code makes them, or null when it holds anything the code can't do.</summary>
            internal static List<CallNumber> Calls(NumberCode code)
            {
                var found = new List<CallNumber>();
                foreach (StepNode step in code.Steps)
                {
                    if (!CallsOf(step, found)) return null;
                }
                return found;
            }

            private static bool CallsOf(StepNode step, List<CallNumber> found)
            {
                switch (step)
                {
                    case ReturnStep r:
                        return CallsOf(r.Value, found);
                    case SingleIfStep s:
                        return CallsOf(s.Test, found) && CallsOf(s.Body, found);
                    case IfStep chain:
                        for (int i = 0; i < chain.Chain.Length; i++)
                        {
                            if (chain.Tests[i] != null && !CallsOf(chain.Tests[i], found)) return false;
                            foreach (StepNode inner in chain.Bodies[i])
                            {
                                if (!CallsOf(inner, found)) return false;
                            }
                        }
                        return true;
                    default:
                        return false;
                }
            }

            private static bool CallsOf(TestNode test, List<CallNumber> found) => test switch
            {
                LessTest t => CallsOf(t.left.Node, found) && CallsOf(t.right.Node, found),
                LessOrSameTest t => CallsOf(t.left.Node, found) && CallsOf(t.right.Node, found),
                SameTest t => CallsOf(t.left.Node, found) && CallsOf(t.right.Node, found),
                AndTest t => CallsOf(t.Left, found) && CallsOf(t.Right, found),
                OrTest t => CallsOf(t.Left, found) && CallsOf(t.Right, found),
                _ => false,
            };

            private static bool CallsOf(NumberNode node, List<CallNumber> found)
            {
                switch (node)
                {
                    case ConstantNumber:
                    case ParameterNumber:
                        return true;
                    case AddNumber n:
                        return CallsOf(n.left.Node, found) && CallsOf(n.right.Node, found);
                    case SubtractNumber n:
                        return CallsOf(n.left.Node, found) && CallsOf(n.right.Node, found);
                    case MultiplyNumber n:
                        return CallsOf(n.left.Node, found) && CallsOf(n.right.Node, found);
                    case RemainderNumber n:
                        return CallsOf(n.left.Node, found) && CallsOf(n.right.Node, found);
                    case RemainderByNumber n:
                        return CallsOf(n.left.Node, found);
                    case OperatorNumber { Code: 4 } n:
                        return CallsOf(n.Left, found) && CallsOf(n.Right, found);
                    case CallNumber call:
                        foreach (NumberNode a in call.Args)
                        {
                            if (!CallsOf(a, found)) return false;
                        }
                        found.Add(call);
                        return true;
                    default:
                        return false;
                }
            }

            /// <summary>Makes machine code for <paramref name="making"/>, all in one block of memory: false when it can't.</summary>
            private static bool Make(List<NumberCode> making, Dictionary<NumberCode, Shape> shapes)
            {
                var asm = new X64();
                var labels = new Dictionary<NumberCode, int>(ReferenceEqualityComparer.Instance);
                foreach (NumberCode c in making) labels[c] = asm.NewLabel();
                var starts = new int[making.Count];
                for (int i = 0; i < making.Count; i++)
                {
                    NumberCode c = making[i];
                    asm.Align();
                    starts[i] = asm.Length;
                    asm.Bind(labels[c]);
                    if (!new BodyWriter(asm, c, shapes[c], shapes, labels).Write()) return false;
                }
                byte[] bytes = asm.Finish();
                IntPtr at = Memory.Place(bytes);
                if (at == IntPtr.Zero) return false;
                for (int i = 0; i < making.Count; i++)
                {
                    Shape shape = shapes[making[i]];
                    var made = new NativeCode
                    {
                        Entry = at + starts[i],
                        Sites = shape.Sites,
                        Targets = shape.Targets,
                        Kinds = shape.Kinds,
                        Results = shape.Results,
                        Own = shape.Own,
                    };
                    Volatile.Write(ref making[i].Native, made);
                }
                return true;
            }

            /// <summary>Which numbers are whole without a check: an int parameter, a whole number written in the script,
            /// a sum, difference or product of whole ones (each kept below the safe whole numbers), a remainder, and a
            /// call that gives an int.</summary>
            private static class Wholes
            {
                public static bool Of(NumberNode node, Shape shape) => node switch
                {
                    ConstantNumber c => double.IsFinite(c.Value) && Math.Truncate(c.Value) == c.Value,
                    ParameterNumber p => p.Index < shape.Own.Length && shape.Own[p.Index] == PlainKind.Int,
                    AddNumber n => Of(n.left.Node, shape) && Of(n.right.Node, shape),
                    SubtractNumber n => Of(n.left.Node, shape) && Of(n.right.Node, shape),
                    MultiplyNumber n => Of(n.left.Node, shape) && Of(n.right.Node, shape),
                    RemainderNumber or RemainderByNumber => true,
                    CallNumber call => Array.IndexOf(shape.Sites, call) is int i && i >= 0 && shape.Results[i] == PlainKind.Int,
                    _ => false,
                };

                public static bool Returns(NumberCode code, Shape shape)
                {
                    foreach (StepNode step in code.Steps)
                    {
                        if (!Returns(step, shape)) return false;
                    }
                    return true;
                }

                private static bool Returns(StepNode step, Shape shape)
                {
                    switch (step)
                    {
                        case ReturnStep r: return Of(r.Value, shape);
                        case SingleIfStep s: return Returns(s.Body, shape);
                        case IfStep chain:
                            foreach (StepNode[] body in chain.Bodies)
                            {
                                foreach (StepNode inner in body)
                                {
                                    if (!Returns(inner, shape)) return false;
                                }
                            }
                            return true;
                        default: return false;
                    }
                }
            }

            /// <summary>
            /// Writes one body's machine code. Through every body: r15 points at the <see cref="NativeContext"/>, rbx holds
            /// the step count and r14 the step a check is due at, r13 the calls left, r12 the safe whole numbers' limit as bits.
            /// </summary>
            private sealed class BodyWriter(X64 asm, NumberCode code, Shape shape, Dictionary<NumberCode, Shape> shapes, Dictionary<NumberCode, int> labels)
            {
                private readonly List<(int Label, int Back, int Site)> slowSteps = new();
                private int arity, temps, mostTemps, bail, leave, fail, frameAt;

                // In a loop: the cells it keeps as numbers, by their place in ctx.Vars.
                public List<int> Cells;

                /// <summary>
                /// A loop's turns, from 0 to ctx.Total: the loop's number set first each turn, then the statement. A turn
                /// the numbers can't answer stops it before it sets anything, with ctx.Done at that turn. The turn is kept
                /// in r8, the loop's number in xmm6 and the number set in xmm7, and they go to ctx.Vars when it stops.
                /// </summary>
                public bool WriteLoop(NumberSetStep set, int loopSlot)
                {
                    loopAt = Cells.IndexOf(loopSlot);
                    setAt = Cells.IndexOf(set.Only);
                    arity = 4; // where a check keeps r8, xmm0, xmm6 and xmm7
                    bail = asm.NewLabel();
                    leave = asm.NewLabel();
                    fail = asm.NewLabel();
                    int top = asm.NewLabel(), end = asm.NewLabel(), stop = asm.NewLabel();
                    asm.Bytes(0x55);                                       // push rbp
                    asm.Bytes(0x48, 0x89, 0xE5);                           // mov rbp, rsp
                    asm.Bytes(0x48, 0x81, 0xEC);                           // sub rsp, imm32
                    frameAt = asm.Length;
                    asm.Int(0);
                    asm.Bytes(0x45, 0x31, 0xC0);                           // xor r8d, r8d
                    asm.Bytes(0x49, 0x8B, 0x47, 0x30);                     // mov rax, [r15+48]
                    asm.Bytes(0xF2, 0x0F, 0x10, 0xB8); asm.Int(8 * setAt); // movsd xmm7, [rax+set]
                    asm.Bytes(0xF2, 0x0F, 0x10, 0xB0); asm.Int(8 * loopAt);// movsd xmm6, [rax+loop]
                    asm.Bind(top);
                    asm.Bytes(0x4D, 0x3B, 0x47, 0x38);                     // cmp r8, [r15+56]
                    asm.Jcc(X64.GreaterOrEqual, end);
                    // As the typed loop works it out: first + i * every.
                    asm.Bytes(0x0F, 0x57, 0xF6);                           // xorps xmm6, xmm6
                    asm.Bytes(0xF2, 0x49, 0x0F, 0x2A, 0xF0);               // cvtsi2sd xmm6, r8
                    asm.Bytes(0xF2, 0x41, 0x0F, 0x59, 0x77, 0x48);         // mulsd xmm6, [r15+72]
                    asm.Bytes(0xF2, 0x41, 0x0F, 0x58, 0x77, 0x40);         // addsd xmm6, [r15+64]
                    if (!Number(set.Value)) return false;
                    if (set.Code == 1)
                    {
                        asm.Bytes(0x66, 0x0F, 0x28, 0xC8);                 // movapd xmm1, xmm0
                        asm.Bytes(0x66, 0x0F, 0x28, 0xC7);                 // movapd xmm0, xmm7
                        asm.Bytes(0xF2, 0x0F, 0x58, 0xC1);                 // addsd xmm0, xmm1
                        Limit();
                    }
                    // The step comes after the value is worked out and before it is set, as the typed step's does.
                    CountStep(set.Module, set.Element);
                    asm.Bytes(0x66, 0x0F, 0x28, 0xF8);                     // movapd xmm7, xmm0
                    asm.Bytes(0x49, 0xFF, 0xC0);                           // inc r8
                    asm.Jmp(top);
                    asm.Bind(end);
                    asm.Bytes(0xF8);                                       // clc
                    asm.Jmp(stop);
                    WriteSlowSteps();
                    asm.Bind(bail);
                    asm.Bytes(0x4D, 0x89, 0x47, 0x50);                     // mov [r15+80], r8
                    asm.Bytes(0x49, 0xC7, 0x47, 0x20); asm.Int(1);         // mov qword [r15+32], 1
                    asm.Bind(fail);
                    asm.Bytes(0xF9);                                       // stc
                    // However it stops: the two numbers to the cells, which leaves the carry as it is.
                    asm.Bind(stop);
                    asm.Bytes(0x49, 0x8B, 0x47, 0x30);                     // mov rax, [r15+48]
                    asm.Bytes(0xF2, 0x0F, 0x11, 0xB8); asm.Int(8 * setAt); // movsd [rax+set], xmm7
                    asm.Bytes(0xF2, 0x0F, 0x11, 0xB0); asm.Int(8 * loopAt);// movsd [rax+loop], xmm6
                    asm.Bytes(0xC9, 0xC3);                                 // leave; ret
                    asm.Constants();
                    asm.PatchInt(frameAt, ((arity + mostTemps) * 8 + 15) & ~15);
                    return true;
                }

                // In a loop: where the loop's cell and the one set are in ctx.Vars, held in xmm6 and xmm7 meanwhile.
                private int loopAt = -1, setAt = -1;

                /// <summary>movsd xmm, [ctx.Vars + 8k], or from the register that holds it.</summary>
                private void LoadCell(int xmm, int k)
                {
                    if (k == loopAt || k == setAt)
                    {
                        asm.Bytes(0x66, 0x0F, 0x28, (byte)(0xC0 | (xmm << 3) | (k == loopAt ? 6 : 7)));   // movapd xmm, xmm6/7
                        return;
                    }
                    asm.Bytes(0x49, 0x8B, 0x47, 0x30);                     // mov rax, [r15+48]
                    asm.Bytes(0xF2, 0x0F, 0x10, (byte)(0x80 | (xmm << 3))); // movsd xmm, [rax+disp32]
                    asm.Int(8 * k);
                }

                public bool Write()
                {
                    arity = Arity();
                    if (arity < 0) return false;
                    bail = asm.NewLabel();
                    leave = asm.NewLabel();
                    fail = asm.NewLabel();
                    asm.Bytes(0x55);                 // push rbp
                    asm.Bytes(0x48, 0x89, 0xE5);     // mov rbp, rsp
                    asm.Bytes(0x48, 0x81, 0xEC);     // sub rsp, imm32
                    frameAt = asm.Length;
                    asm.Int(0);
                    for (int i = 0; i < arity; i++) asm.StoreFrame(Slot(i), i);
                    foreach (StepNode step in code.Steps)
                    {
                        if (!Step(step)) return false;
                    }
                    // Ran off the end: the usual way gives back null.
                    asm.Jmp(bail);
                    WriteSlowSteps();
                    // A body returns with the carry flag clear, or set when the call is given back.
                    asm.Bind(bail);
                    asm.Bytes(0x49, 0xC7, 0x47, 0x20); asm.Int(1);   // mov qword [r15+32], 1
                    asm.Bind(fail);
                    asm.Bytes(0xF9, 0xC9, 0xC3);                     // stc; leave; ret
                    asm.Bind(leave);
                    asm.Bytes(0xF8, 0xC9, 0xC3);                     // clc; leave; ret
                    asm.Constants();
                    int frame = (arity + mostTemps) * 8;
                    asm.PatchInt(frameAt, (frame + 15) & ~15);
                    return true;
                }

                /// <summary>The checks steps fall due for, out of the way of the code that runs every time.</summary>
                private void WriteSlowSteps()
                {
                    foreach ((int label, int back, int site) in slowSteps)
                    {
                        asm.Bind(label);
                        // The step isn't counted yet: the interpreter's Step counts it, then checks.
                        asm.Bytes(0x48, 0xFF, 0xCB);                 // dec rbx
                        asm.Bytes(0x49, 0x89, 0x1F);                 // mov [r15], rbx
                        // In a loop, what its registers hold, which the call doesn't keep.
                        if (loopAt >= 0)
                        {
                            asm.Bytes(0x4C, 0x89, 0x45, 0xF8);       // mov [rbp-8], r8
                            asm.StoreFrame(Slot(1), 0);
                            asm.StoreFrame(Slot(2), 6);
                            asm.StoreFrame(Slot(3), 7);
                        }
                        asm.Bytes(0x4C, 0x89, 0xFF);                 // mov rdi, r15
                        asm.Bytes(0xBE); asm.Int(site);              // mov esi, site
                        asm.Bytes(0x49, 0x8B, 0x47, 0x28);           // mov rax, [r15+40]
                        asm.Bytes(0xFF, 0xD0);                       // call rax
                        asm.Bytes(0x49, 0x8B, 0x1F);                 // mov rbx, [r15]
                        asm.Bytes(0x4D, 0x8B, 0x77, 0x08);           // mov r14, [r15+8]
                        if (loopAt >= 0)
                        {
                            asm.Bytes(0x4C, 0x8B, 0x45, 0xF8);       // mov r8, [rbp-8]
                            asm.LoadFrame(0, Slot(1));
                            asm.LoadFrame(6, Slot(2));
                            asm.LoadFrame(7, Slot(3));
                        }
                        asm.Bytes(0x85, 0xC0);                       // test eax, eax
                        asm.Jcc(X64.NotEqual, fail);
                        asm.Jmp(back);
                    }
                }

                // The parameters a body reads: its callers give that many, which Bind checked.
                private int Arity()
                {
                    int most = 0;
                    var reads = new List<int>();
                    foreach (StepNode step in code.Steps) Parameters(step, reads);
                    foreach (int r in reads) most = Math.Max(most, r + 1);
                    return most > MaxNumberArguments ? -1 : most;
                }

                private static void Parameters(StepNode step, List<int> reads)
                {
                    switch (step)
                    {
                        case ReturnStep r: Parameters(r.Value, reads); break;
                        case SingleIfStep s: Parameters(s.Test, reads); Parameters(s.Body, reads); break;
                        case IfStep chain:
                            for (int i = 0; i < chain.Chain.Length; i++)
                            {
                                if (chain.Tests[i] != null) Parameters(chain.Tests[i], reads);
                                foreach (StepNode inner in chain.Bodies[i]) Parameters(inner, reads);
                            }
                            break;
                    }
                }

                private static void Parameters(TestNode test, List<int> reads)
                {
                    switch (test)
                    {
                        case LessTest t: Parameters(t.left.Node, reads); Parameters(t.right.Node, reads); break;
                        case LessOrSameTest t: Parameters(t.left.Node, reads); Parameters(t.right.Node, reads); break;
                        case SameTest t: Parameters(t.left.Node, reads); Parameters(t.right.Node, reads); break;
                        case AndTest t: Parameters(t.Left, reads); Parameters(t.Right, reads); break;
                        case OrTest t: Parameters(t.Left, reads); Parameters(t.Right, reads); break;
                    }
                }

                private static void Parameters(NumberNode node, List<int> reads)
                {
                    switch (node)
                    {
                        case ParameterNumber p: reads.Add(p.Index); break;
                        case AddNumber n: Parameters(n.left.Node, reads); Parameters(n.right.Node, reads); break;
                        case SubtractNumber n: Parameters(n.left.Node, reads); Parameters(n.right.Node, reads); break;
                        case MultiplyNumber n: Parameters(n.left.Node, reads); Parameters(n.right.Node, reads); break;
                        case RemainderNumber n: Parameters(n.left.Node, reads); Parameters(n.right.Node, reads); break;
                        case RemainderByNumber n: Parameters(n.left.Node, reads); break;
                        case OperatorNumber n: Parameters(n.Left, reads); Parameters(n.Right, reads); break;
                        case CallNumber c:
                            foreach (NumberNode a in c.Args) Parameters(a, reads);
                            break;
                    }
                }

                // Where a parameter or a value kept for later sits: below rbp.
                private static int Slot(int i) => -8 * (i + 1);

                private int Temp()
                {
                    int t = arity + temps++;
                    mostTemps = Math.Max(mostTemps, temps);
                    return Slot(t);
                }

                private void Free() => temps--;

                /// <summary>The statement's step: the count goes up, and a check that falls due is the interpreter's.</summary>
                private void CountStep(Module module, MarkupElement element)
                {
                    int site = Site(module, element);
                    int slow = asm.NewLabel(), back = asm.NewLabel();
                    asm.Bytes(0x48, 0xFF, 0xC3);                 // inc rbx
                    asm.Bytes(0x4C, 0x39, 0xF3);                 // cmp rbx, r14
                    asm.Jcc(X64.GreaterOrEqual, slow);
                    asm.Bind(back);
                    slowSteps.Add((slow, back, site));
                }

                private bool Step(StepNode step)
                {
                    switch (step)
                    {
                        case ReturnStep r:
                            CountStep(r.Module, r.Element);
                            if (!Number(r.Value)) return false;
                            asm.Jmp(leave);
                            return true;
                        case SingleIfStep s:
                        {
                            CountStep(s.Module, s.Element);
                            int next = asm.NewLabel();
                            if (!Test(s.Test, next) || !Step(s.Body)) return false;
                            asm.Bind(next);
                            return true;
                        }
                        case IfStep chain:
                        {
                            int end = asm.NewLabel();
                            for (int i = 0; i < chain.Chain.Length; i++)
                            {
                                CountStep(chain.Module, chain.Chain[i]);
                                int next = asm.NewLabel();
                                if (chain.Tests[i] != null && !Test(chain.Tests[i], next)) return false;
                                foreach (StepNode inner in chain.Bodies[i])
                                {
                                    if (!Step(inner)) return false;
                                }
                                // Every statement of the chain counts a step, run or passed over.
                                for (int j = i + 1; j < chain.Chain.Length; j++) CountStep(chain.Module, chain.Chain[j]);
                                asm.Jmp(end);
                                asm.Bind(next);
                            }
                            asm.Bind(end);
                            return true;
                        }
                        default:
                            return false;
                    }
                }

                /// <summary>Jumps to <paramref name="otherwise"/> when the test is false; NaN gives the call back.</summary>
                private bool Test(TestNode test, int otherwise)
                {
                    switch (test)
                    {
                        case LessTest t:
                            return Compare(t.left.Node, t.right.Node, X64.AboveOrEqual, otherwise);
                        case LessOrSameTest t:
                            return Compare(t.left.Node, t.right.Node, X64.Above, otherwise);
                        case SameTest t:
                            return Compare(t.left.Node, t.right.Node, t.Same ? X64.NotEqual : X64.Equal, otherwise);
                        case AndTest t:
                            return Test(t.Left, otherwise) && Test(t.Right, otherwise);
                        case OrTest t:
                        {
                            int yes = asm.NewLabel(), second = asm.NewLabel();
                            if (!Test(t.Left, second)) return false;
                            asm.Jmp(yes);
                            asm.Bind(second);
                            if (!Test(t.Right, otherwise)) return false;
                            asm.Bind(yes);
                            return true;
                        }
                        default:
                            return false;
                    }
                }

                private bool Compare(NumberNode l, NumberNode r, int whenFalse, int otherwise)
                {
                    if (!Pair(l, r)) return false;
                    asm.Bytes(0x66, 0x0F, 0x2E, 0xC1);           // ucomisd xmm0, xmm1
                    asm.Jcc(X64.Parity, bail);
                    asm.Jcc(whenFalse, otherwise);
                    return true;
                }

                /// <summary>Two numbers into xmm0 and xmm1.</summary>
                private bool Pair(NumberNode l, NumberNode r)
                {
                    if (r is ConstantNumber or ParameterNumber || r is SlotNumber && Cells != null)
                    {
                        if (!Number(l)) return false;
                        Load(r, 1);
                        return true;
                    }
                    if (!Number(l)) return false;
                    int t = Temp();
                    asm.StoreFrame(t, 0);
                    if (!Number(r)) return false;
                    asm.Bytes(0x66, 0x0F, 0x28, 0xC8);           // movapd xmm1, xmm0
                    asm.LoadFrame(0, t);
                    Free();
                    return true;
                }

                private void Load(NumberNode node, int xmm)
                {
                    if (node is ConstantNumber c) asm.LoadConstant(xmm, c.Value);
                    else if (node is SlotNumber s) LoadCell(xmm, Cells.IndexOf(s.Slot));
                    else asm.LoadFrame(xmm, Slot(((ParameterNumber)node).Index));
                }

                /// <summary>A number into xmm0.</summary>
                private bool Number(NumberNode node)
                {
                    switch (node)
                    {
                        case ConstantNumber or ParameterNumber:
                        case SlotNumber when Cells != null:
                            Load(node, 0);
                            return true;
                        case AddNumber n:
                            return Arithmetic(n.left.Node, n.right.Node, 0x58);
                        case SubtractNumber n:
                            return Arithmetic(n.left.Node, n.right.Node, 0x5C);
                        case MultiplyNumber n:
                            return Arithmetic(n.left.Node, n.right.Node, 0x59);
                        case OperatorNumber { Code: 4 } n:
                            if (!Pair(n.Left, n.Right)) return false;
                            // x / 0 is the usual way's to answer.
                            asm.Bytes(0x66, 0x48, 0x0F, 0x7E, 0xC8);   // movq rax, xmm1
                            asm.Bytes(0x48, 0xD1, 0xE0);               // shl rax, 1
                            asm.Jcc(X64.Equal, bail);
                            asm.Bytes(0xF2, 0x0F, 0x5E, 0xC1);         // divsd xmm0, xmm1
                            return true;
                        case RemainderByNumber n:
                            if (!Number(n.left.Node)) return false;
                            Whole(0, 0);
                            RemainderBy(n.By);
                            return true;
                        case RemainderNumber n:
                            if (!Pair(n.left.Node, n.right.Node)) return false;
                            Whole(0, 0);
                            Whole(1, 1);
                            // 0 is the usual way's to answer; long.MinValue % -1 overflows.
                            asm.Bytes(0x48, 0x85, 0xC9);               // test rcx, rcx
                            asm.Jcc(X64.Equal, bail);
                            asm.Bytes(0x48, 0x83, 0xF9, 0xFF);         // cmp rcx, -1
                            asm.Jcc(X64.Equal, bail);
                            Remainder();
                            return true;
                        case CallNumber call:
                            return Call(call);
                        default:
                            return false;
                    }
                }

                private bool Arithmetic(NumberNode l, NumberNode r, byte op)
                {
                    if (!Pair(l, r)) return false;
                    asm.Bytes(0xF2, 0x0F, op, 0xC1);                   // addsd/subsd/mulsd xmm0, xmm1
                    Limit();
                    return true;
                }

                private void Limit()
                {
                    // Past the safe whole numbers (or NaN): the usual way makes a big whole number.
                    // As bits, a number's size orders as it does, with NaN past every one: r12 holds the limit's.
                    asm.Bytes(0x66, 0x48, 0x0F, 0x7E, 0xC0);           // movq rax, xmm0
                    asm.Bytes(0x48, 0x0F, 0xBA, 0xF0, 0x3F);           // btr rax, 63
                    asm.Bytes(0x4C, 0x39, 0xE0);                       // cmp rax, r12
                    asm.Jcc(X64.AboveOrEqual, bail);
                }

                /// <summary>xmm[from] as a whole number into rax (0) or rcx (1); anything else gives the call back.</summary>
                private void Whole(int from, int into)
                {
                    asm.Bytes(0xF2, 0x48, 0x0F, 0x2C, (byte)(0xC0 | (into << 3) | from));   // cvttsd2si r, xmm[from]
                    asm.Bytes(0xF2, 0x48, 0x0F, 0x2A, (byte)(0xD0 | into));                  // cvtsi2sd xmm2, r
                    asm.Bytes(0x66, 0x0F, 0x2E, (byte)(0xC2 | (from << 3)));                 // ucomisd xmm[from], xmm2
                    asm.Jcc(X64.Parity, bail);
                    asm.Jcc(X64.NotEqual, bail);
                }

                /// <summary>rax % rcx into xmm0 as a number, with a zero keeping xmm0's sign as the typed tier does.</summary>
                private void Remainder()
                {
                    asm.Bytes(0x66, 0x48, 0x0F, 0x7E, 0xC6);           // movq rsi, xmm0
                    asm.Bytes(0x48, 0x99);                             // cqo
                    asm.Bytes(0x48, 0xF7, 0xF9);                       // idiv rcx
                    Rest();
                }

                /// <summary>
                /// rax % b into xmm0, xmm0 holding rax as a number: below 2^52 by multiplying by 1/b, whose quotient is
                /// off by one at most and put right; a division takes too long to wait for each turn.
                /// </summary>
                private void RemainderBy(long b)
                {
                    long by = Math.Abs(b);
                    int slow = asm.NewLabel(), negative = asm.NewLabel(), done = asm.NewLabel(), above = asm.NewLabel(), below = asm.NewLabel();
                    asm.Bytes(0x66, 0x48, 0x0F, 0x7E, 0xC6);           // movq rsi, xmm0
                    if (by <= int.MaxValue / 2)
                    {
                        asm.Bytes(0x66, 0x48, 0x0F, 0x7E, 0xC1);       // movq rcx, xmm0
                        asm.Bytes(0x48, 0x0F, 0xBA, 0xF1, 0x3F);       // btr rcx, 63
                        asm.Bytes(0x48, 0xBA); asm.Long(BitConverter.DoubleToInt64Bits(4503599627370496.0));   // mov rdx, 2^52's bits
                        asm.Bytes(0x48, 0x39, 0xD1);                   // cmp rcx, rdx
                        asm.Jcc(X64.AboveOrEqual, slow);
                        asm.Bytes(0x66, 0x0F, 0x28, 0xC8);             // movapd xmm1, xmm0
                        asm.MultiplyConstant(1, 1.0 / by);             // mulsd xmm1, [1/b]
                        asm.Bytes(0xF2, 0x48, 0x0F, 0x2C, 0xC9);       // cvttsd2si rcx, xmm1
                        asm.Bytes(0x48, 0x69, 0xC9); asm.Int((int)by); // imul rcx, rcx, b
                        asm.Bytes(0x48, 0x89, 0xC2);                   // mov rdx, rax
                        asm.Bytes(0x48, 0x29, 0xCA);                   // sub rdx, rcx
                        asm.Bytes(0x48, 0x85, 0xC0);                   // test rax, rax
                        asm.Jcc(X64.Sign, negative);
                        // a >= 0: the rest is in [0, b).
                        asm.Bytes(0x48, 0x85, 0xD2);                   // test rdx, rdx
                        asm.Jcc(X64.NotSign, above);
                        asm.Bytes(0x48, 0x81, 0xC2); asm.Int((int)by); // add rdx, b
                        asm.Bind(above);
                        asm.Bytes(0x48, 0x81, 0xFA); asm.Int((int)by); // cmp rdx, b
                        asm.Jcc(X64.Less, done);
                        asm.Bytes(0x48, 0x81, 0xEA); asm.Int((int)by); // sub rdx, b
                        asm.Jmp(done);
                        // a < 0: the rest is in (-b, 0].
                        asm.Bind(negative);
                        asm.Bytes(0x48, 0x85, 0xD2);                   // test rdx, rdx
                        asm.Jcc(X64.LessOrEqual, below);
                        asm.Bytes(0x48, 0x81, 0xEA); asm.Int((int)by); // sub rdx, b
                        asm.Bind(below);
                        asm.Bytes(0x48, 0x81, 0xFA); asm.Int((int)-by);// cmp rdx, -b
                        asm.Jcc(X64.Greater, done);
                        asm.Bytes(0x48, 0x81, 0xC2); asm.Int((int)by); // add rdx, b
                        asm.Jmp(done);
                    }
                    asm.Bind(slow);
                    asm.Bytes(0x48, 0xB9); asm.Long(b);                // mov rcx, b
                    asm.Bytes(0x48, 0x99);                             // cqo
                    asm.Bytes(0x48, 0xF7, 0xF9);                       // idiv rcx
                    asm.Bind(done);
                    Rest();
                }

                /// <summary>The remainder in rdx into xmm0, a zero keeping the sign of the number in rsi.</summary>
                private void Rest()
                {
                    int nonZero = asm.NewLabel(), done = asm.NewLabel();
                    asm.Bytes(0x48, 0x85, 0xD2);                       // test rdx, rdx
                    asm.Jcc(X64.NotEqual, nonZero);
                    asm.Bytes(0x48, 0x85, 0xF6);                       // test rsi, rsi
                    asm.Jcc(X64.NotSign, nonZero);
                    asm.LoadConstant(0, -0.0);
                    asm.Jmp(done);
                    asm.Bind(nonZero);
                    asm.Bytes(0xF2, 0x48, 0x0F, 0x2A, 0xC2);           // cvtsi2sd xmm0, rdx
                    asm.Bind(done);
                }

                private bool Call(CallNumber call)
                {
                    int index = Array.IndexOf(shape.Sites, call);
                    if (index < 0) return false;
                    NumberCode target = shape.Targets[index];
                    PlainKind[] kinds = shape.Kinds[index];
                    NumberNode[] args = call.Args;
                    var at = new int[args.Length];
                    for (int i = 0; i < args.Length; i++)
                    {
                        if (!Number(args[i])) return false;
                        if (kinds[i] == PlainKind.Int && !Wholes.Of(args[i], shape)) Whole(0, 0);
                        // The last stays where it is worked out.
                        if (i == args.Length - 1) break;
                        at[i] = Temp();
                        asm.StoreFrame(at[i], 0);
                    }
                    int last = args.Length - 1;
                    if (last > 0) asm.Bytes(0x66, 0x0F, 0x28, (byte)(0xC0 | (last << 3)));   // movapd xmm_last, xmm0
                    for (int i = 0; i < last; i++) asm.LoadFrame(i, at[i]);
                    for (int i = 0; i < last; i++) Free();
                    asm.Bytes(0x49, 0xFF, 0xCD);                       // dec r13
                    asm.Jcc(X64.Less, bail);
                    asm.Bytes(0x49, 0x3B, 0x67, 0x18);                 // cmp rsp, [r15+24]
                    asm.Jcc(X64.Below, bail);
                    if (labels.TryGetValue(target, out int label)) asm.Call(label);
                    else
                    {
                        asm.Bytes(0x48, 0xB8); asm.Long(target.Native.Entry);   // mov rax, entry
                        asm.Bytes(0xFF, 0xD0);                                  // call rax
                    }
                    asm.Jcc(X64.Below, fail);                          // given back: carry set
                    asm.Bytes(0x49, 0xFF, 0xC5);                       // inc r13
                    if (shape.Results[index] == PlainKind.Int && !shapes[target].ReturnsWhole) Whole(0, 0);
                    return true;
                }
            }

            /// <summary>
            /// The way in from managed code: <c>double Enter(NativeContext* ctx, double* args, void* body)</c>. It keeps
            /// the context in r15, turns the stack budget into the lowest address, loads eight parameters and calls the body.
            /// </summary>
            private static byte[] Entry()
            {
                var asm = new X64();
                asm.Bytes(0x55);                             // push rbp
                asm.Bytes(0x48, 0x89, 0xE5);                 // mov rbp, rsp
                asm.Bytes(0x41, 0x57);                       // push r15
                asm.Bytes(0x41, 0x56);                       // push r14
                asm.Bytes(0x41, 0x55);                       // push r13
                asm.Bytes(0x41, 0x54);                       // push r12
                asm.Bytes(0x53);                             // push rbx
                asm.Bytes(0x48, 0x83, 0xEC, 0x08);           // sub rsp, 8 (keeps the stack 16-aligned)
                asm.Bytes(0x49, 0x89, 0xFF);                 // mov r15, rdi
                asm.Bytes(0x48, 0x89, 0xE0);                 // mov rax, rsp
                asm.Bytes(0x49, 0x2B, 0x47, 0x18);           // sub rax, [r15+24]
                asm.Bytes(0x49, 0x89, 0x47, 0x18);           // mov [r15+24], rax
                asm.Bytes(0x49, 0x8B, 0x1F);                 // mov rbx, [r15]      steps
                asm.Bytes(0x4D, 0x8B, 0x77, 0x08);           // mov r14, [r15+8]    the step a check is due at
                asm.Bytes(0x4D, 0x8B, 0x6F, 0x10);           // mov r13, [r15+16]   calls left
                asm.Bytes(0x49, 0xBC); asm.Long(BitConverter.DoubleToInt64Bits(WholeNumbers.SafeLimit));   // mov r12, the limit's bits
                for (int i = 0; i < MaxNumberArguments; i++)
                    asm.Bytes(0xF2, 0x0F, 0x10, (byte)(0x46 | (i << 3)), (byte)(8 * i));   // movsd xmm_i, [rsi+8i]
                asm.Bytes(0xFF, 0xD2);                       // call rdx
                asm.Bytes(0x49, 0x89, 0x1F);                 // mov [r15], rbx
                asm.Bytes(0x48, 0x83, 0xC4, 0x08);           // add rsp, 8
                asm.Bytes(0x5B);                             // pop rbx
                asm.Bytes(0x41, 0x5C);                       // pop r12
                asm.Bytes(0x41, 0x5D);                       // pop r13
                asm.Bytes(0x41, 0x5E);                       // pop r14
                asm.Bytes(0x41, 0x5F);                       // pop r15
                asm.Bytes(0x5D);                             // pop rbp
                asm.Bytes(0xC3);                             // ret
                return asm.Finish();
            }

            /// <summary>Executable memory from the system: written, then made read-and-run only.</summary>
            private static class Memory
            {
                private static delegate* unmanaged<IntPtr, nuint, int, int, int, nint, IntPtr> mmap;
                private static delegate* unmanaged<IntPtr, nuint, int, int> mprotect;
                private static delegate* unmanaged<IntPtr, nuint, int> munmap;

                public static readonly bool Ready = Start();

                private static bool Start()
                {
                    try
                    {
                        IntPtr libc = IntPtr.Zero;
                        string[] libraries = OperatingSystem.IsMacOS() ? ["/usr/lib/libSystem.B.dylib"] : ["libc.so.6", "libc.so", "libc"];
                        foreach (string name in libraries)
                        {
                            if (NativeLibrary.TryLoad(name, out libc)) break;
                        }
                        if (libc == IntPtr.Zero || !NativeLibrary.TryGetExport(libc, "mmap", out IntPtr map) || !NativeLibrary.TryGetExport(libc, "mprotect", out IntPtr protect)
                            || !NativeLibrary.TryGetExport(libc, "munmap", out IntPtr unmap))
                            return false;
                        mmap = (delegate* unmanaged<IntPtr, nuint, int, int, int, nint, IntPtr>)map;
                        mprotect = (delegate* unmanaged<IntPtr, nuint, int, int>)protect;
                        munmap = (delegate* unmanaged<IntPtr, nuint, int>)unmap;
                        enter = PlaceWith(Entry());
                        return enter != IntPtr.Zero;
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                }

                public static IntPtr Place(byte[] code) => Ready ? PlaceWith(code) : IntPtr.Zero;

                private static IntPtr PlaceWith(byte[] code)
                {
                    const int Read = 1, Write = 2, Run = 4, Private = 2;
                    int anonymous = OperatingSystem.IsMacOS() ? 0x1000 : 0x20;
                    nuint size = (nuint)((code.Length + 4095) & ~4095);
                    IntPtr at = mmap(IntPtr.Zero, size, Read | Write, Private | anonymous, -1, 0);
                    if (at == IntPtr.Zero || at == (IntPtr)(-1)) return IntPtr.Zero;
                    Marshal.Copy(code, 0, at, code.Length);
                    if (mprotect(at, size, Read | Run) == 0) return at;
                    munmap(at, size);
                    return IntPtr.Zero;
                }
            }
        }

        /// <summary>The few x86-64 instructions the native tier writes, with labels for jumps and calls.</summary>
        private sealed class X64
        {
            public const int Below = 0x2, AboveOrEqual = 0x3, Equal = 0x4, NotEqual = 0x5, BelowOrEqual = 0x6, Above = 0x7,
                Sign = 0x8, NotSign = 0x9, Parity = 0xA, Less = 0xC, GreaterOrEqual = 0xD, LessOrEqual = 0xE, Greater = 0xF;

            private readonly List<byte> code = new();
            private readonly List<int> labels = new();
            private readonly List<(int At, int Label)> fixes = new();

            public int Length => code.Count;

            public void Bytes(params byte[] bytes) => code.AddRange(bytes);

            public void Int(int value)
            {
                for (int i = 0; i < 4; i++) code.Add((byte)(value >> (8 * i)));
            }

            public void Long(long value)
            {
                for (int i = 0; i < 8; i++) code.Add((byte)(value >> (8 * i)));
            }

            public void PatchInt(int at, int value)
            {
                for (int i = 0; i < 4; i++) code[at + i] = (byte)(value >> (8 * i));
            }

            public void Align()
            {
                while (code.Count % 16 != 0) code.Add(0xCC);
            }

            public int NewLabel()
            {
                labels.Add(-1);
                return labels.Count - 1;
            }

            public void Bind(int label) => labels[label] = code.Count;

            private void Fix(int label)
            {
                fixes.Add((code.Count, label));
                Int(0);
            }

            public void Jmp(int label)
            {
                code.Add(0xE9);
                Fix(label);
            }

            public void Jcc(int condition, int label)
            {
                code.Add(0x0F);
                code.Add((byte)(0x80 | condition));
                Fix(label);
            }

            public void Call(int label)
            {
                code.Add(0xE8);
                Fix(label);
            }

            /// <summary>movsd [rbp+offset], xmm</summary>
            public void StoreFrame(int offset, int xmm)
            {
                Bytes(0xF2, 0x0F, 0x11, (byte)(0x85 | (xmm << 3)));
                Int(offset);
            }

            /// <summary>movsd xmm, [rbp+offset]</summary>
            public void LoadFrame(int xmm, int offset)
            {
                Bytes(0xF2, 0x0F, 0x10, (byte)(0x85 | (xmm << 3)));
                Int(offset);
            }

            // The numbers the current body reads, placed after it.
            private readonly Dictionary<long, int> constants = new();

            /// <summary>movsd xmm, [rip+the number]</summary>
            public void LoadConstant(int xmm, double value)
            {
                long bits = BitConverter.DoubleToInt64Bits(value);
                if (!constants.TryGetValue(bits, out int label)) constants[bits] = label = NewLabel();
                Bytes(0xF2, 0x0F, 0x10, (byte)(0x05 | (xmm << 3)));
                Fix(label);
            }

            /// <summary>mulsd xmm, [rip+the number]</summary>
            public void MultiplyConstant(int xmm, double value)
            {
                long bits = BitConverter.DoubleToInt64Bits(value);
                if (!constants.TryGetValue(bits, out int label)) constants[bits] = label = NewLabel();
                Bytes(0xF2, 0x0F, 0x59, (byte)(0x05 | (xmm << 3)));
                Fix(label);
            }

            /// <summary>Places the numbers the body read, after it.</summary>
            public void Constants()
            {
                while (code.Count % 8 != 0) code.Add(0xCC);
                foreach ((long bits, int label) in constants)
                {
                    Bind(label);
                    Long(bits);
                }
                constants.Clear();
            }

            public byte[] Finish()
            {
                byte[] bytes = code.ToArray();
                foreach ((int at, int label) in fixes)
                {
                    int target = labels[label];
                    if (target < 0) throw new InvalidOperationException("A label was never placed.");
                    BitConverter.GetBytes(target - (at + 4)).CopyTo(bytes, at);
                }
                return bytes;
            }
        }
    }
}
