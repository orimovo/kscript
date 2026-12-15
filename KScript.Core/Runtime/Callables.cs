using KScript.Metadata;
using KScript.Syntax.Text;
using KScript.Syntax;
using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    /// <summary>A function value: a lambda, a &lt;fn&gt; function, or a command or method passed as a value.</summary>
    public interface ICallable
    {
        string Name { get; }

        object Call(CallContext call);
    }

    /// <summary>One parameter of a &lt;fn&gt;: <c>who</c>, <c>count: int = 1</c>.</summary>
    public sealed class Parameter
    {
        public Parameter(string name, string type, ExprNode defaultValue, string defaultText = null)
        {
            Name = name;
            Type = type;
            Default = defaultValue;
            DefaultText = defaultText;
        }

        public string Name { get; }
        public string Type { get; }
        public ExprNode Default { get; }

        /// <summary>The default as written. A typed parameter's default can be raw text for its type (size: Size = 1920x1080), which needn't parse.</summary>
        public string DefaultText { get; }

        public bool HasDefault => Default != null || DefaultText != null;

        public override string ToString() => Name + (Type != null ? ": " + Type : string.Empty) + (Default != null ? " = …" : string.Empty);

        /// <summary>A list as it is declared, with groups written as groups.</summary>
        public static string Label(IReadOnlyList<Parameter> parameters) =>
            ParameterList.Label(parameters, p => p.Group, p => p.GroupOptional, p => p.Name, p => p.Type, p => p.ToString());

        /// <summary>
        /// Which one-of group the parameter is in, or -1 (<c>add|remove: file</c>: a caller passes exactly one of them,
        /// by name). Members not passed are null.
        /// </summary>
        public int Group { get; init; } = -1;

        /// <summary>True when the group may be left out altogether: <c>at|after?: date</c>.</summary>
        public bool GroupOptional { get; init; }

        public bool InGroup => Group >= 0;

        /// <summary>The type parameter this parameter is declared as, <c>T</c> for <c>item: T</c> in <c>fn keep&lt;T&gt;</c>; null otherwise.</summary>
        public string TypeParameter { get; init; }

        /// <summary>Parses <c>who, greeting = 'Hello'</c>, <c>count: int = 1</c> or a group, <c>add|remove: file</c>.</summary>
        public static List<Parameter> ParseList(string text, out string error, IReadOnlyList<string> generics = null)
        {
            error = null;
            var result = new List<Parameter>();
            if (string.IsNullOrWhiteSpace(text)) return result;

            var problems = new List<ParameterProblem>();
            List<ParameterEntry> entries = ParameterList.Read(text, problems);
            if (problems.Count > 0)
            {
                error = problems[0].Message;
                return result;
            }
            foreach (ParameterEntry entry in entries)
            {
                string written = text.Substring(entry.Start, entry.Length).Trim();
                ExprNode defaultValue = null;
                string defaultText = entry.Default;
                if (defaultText != null)
                {
                    ParseResult parsed = ExpressionParser.ParseExpression(defaultText);
                    // A typed parameter's default that isn't an expression may be raw text for its type, checked when it is used.
                    if (!parsed.Success && entry.Type == null)
                    {
                        error = $"The default value of '{entry.Name}' isn't a valid expression: {parsed.Errors[0].Message}";
                        return result;
                    }
                    defaultValue = parsed.Success ? parsed.Root : null;
                }

                string type = entry.Type;
                // fn first<T>(items: T[]): T: a type parameter is any type when the value is checked; a call keeps it to one.
                string typeParameter = Generics.Bare(type, generics);
                type = Generics.Erase(type, generics);
                // Any other name is an <enum> or a <type>, looked up when the function is called.
                if (type != null && TypeRef.Parse(type) == null)
                {
                    error = $"Unknown type '{type}' for parameter '{entry.Name}'. Use one of: {string.Join(", ", Values.DeclarableTypes)}, or the name of an <enum> or <type> (with [] for a list and ? to allow null).";
                    return result;
                }

                string name = entry.Name.TrimStart('$');
                if (entry.Optional || name.Length == 0 || !Lexer.IsIdentStart(name[0]) || !name.All(Lexer.IsIdentChar))
                {
                    error = $"'{written}' isn't a parameter name. Write names like who, count: int, or greeting = 'Hello'.";
                    return result;
                }
                result.Add(new Parameter(name, type, defaultValue, defaultText) { Group = entry.Group, GroupOptional = entry.GroupOptional, TypeParameter = typeParameter });
            }
            return result;
        }

        /// <summary>The members of each group, in order.</summary>
        public static IEnumerable<List<Parameter>> Groups(IReadOnlyList<Parameter> parameters) =>
            parameters.Where(p => p.InGroup).GroupBy(p => p.Group).Select(g => g.ToList());

        /// <summary>
        /// The error for a call that passed more than one member of a group, or none of a required one; null when the
        /// call is fine. <paramref name="passed"/> says whether a member was given.
        /// </summary>
        public static string GroupProblem(string display, IReadOnlyList<Parameter> parameters, Func<Parameter, bool> passed) =>
            Groups(parameters).Select(g => ParameterList.GroupProblem(display, g.Select(p => p.Name).ToList(), g[0].GroupOptional, g.Count(passed)))
                .FirstOrDefault(problem => problem != null);

        internal static IEnumerable<string> SplitTopLevel(string text, char separator) => KScript.Syntax.Text.TopLevel.Split(text, separator);
    }

    /// <summary><c>fn(x) => expression</c>, closed over the scope it was written in.</summary>
    public sealed class Lambda : ICallable
    {
        internal Lambda(LambdaNode node, Scope closure, EvalContext context, string source)
        {
            Node = node;
            Closure = closure;
            Context = context;
            Source = source;
        }

        public string Name => "fn";
        internal LambdaNode Node { get; }

        /// <summary><c>$f(1, 2)</c> when <c>$f = fn(a) =&gt; $a</c>: the run and the check say this.</summary>
        public static string TooManyArguments(string written, int takes, int given) =>
            $"{written} takes {takes} argument{(takes == 1 ? string.Empty : "s")} but was given {given}.";
        internal Scope Closure { get; }
        internal EvalContext Context { get; }
        public string Source { get; }

        public IReadOnlyList<string> Parameters => Shape.Names;

        /// <summary>The names and the positional signature of a lambda's parameters: worked out once for each place one is written.</summary>
        internal sealed class ParameterShape(LambdaNode node)
        {
            public readonly string[] Names = node.Parameters.Select(p => p.Name).ToArray();
            public Signature Signature => signature ??= new Signature(Names.Select(name => new ParameterInfo(name)).ToArray());
            private Signature signature;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LambdaNode, ParameterShape> ParameterShapes = new();

        /// <summary>See <see cref="ParameterShape"/>: asked by every built-in a lambda is given to, for each call.</summary>
        internal ParameterShape Shape => shape ??= ParameterShapes.GetValue(Node, static node => new ParameterShape(node));
        private ParameterShape shape;

        // The parameters' names when they can be declared together (distinct, and few enough), else empty.
        private string[] names;

        // The parameters' written types (fn(n: int) => ...), by position, or empty when none has one.
        private TypeRef[] types;

        /// <summary>An argument for a typed parameter, converted to its type as a function's would be, or the run stops.</summary>
        private object Typed(Interpreter interpreter, int index, object value)
        {
            if (types.Length == 0 || types[index] is not TypeRef type) return value;
            return Shapes.Convert(interpreter, value, type, $"The '{Node.Parameters[index].Name}' argument", Closure, Context.Module);
        }

        public object Call(CallContext call)
        {
            try
            {
                return Ownership.Share(CallShared(call));
            }
            // Never true: notes the call in the error's call chain.
            catch (Exception ex) when (CallChain.Leaving(ex, this)) { throw; }
        }

        private object CallShared(CallContext call)
        {
            // What the function is given may stay with it (see Ownership), and so may what it gives back.
            Ownership.AfterCall(call);
            IReadOnlyList<object> args = call.Named.Count == 0 && !Unbound(call.Args) ? call.Args : ArgumentBinder.BindByName(call, Parameters, out _, lenient: true);
            int count = Node.Parameters.Count;
            names ??= Node.Parameters.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == count && count <= 8
                ? Node.Parameters.Select(p => p.Name).ToArray() : Array.Empty<string>();
            types ??= Node.Parameters.Any(p => p.Type != null) ? Node.Parameters.Select(p => p.Type == null ? null : TypeRef.Parse(p.Type)).ToArray() : Array.Empty<TypeRef>();
            object[] values = null;
            if (count > 0 && names.Length == count)
            {
                values = new object[count];
                for (int i = 0; i < count; i++) values[i] = Typed(call.Interpreter, i, i < args.Count ? args[i] : null);
            }
            FastBlocks.LambdaBody compiled = Node.Body is FunctionBlockNode ? null : call.Interpreter.CompiledLambda(Node, Context);
            Scope scope = null;
            if (compiled is not { Slotted: true } || values == null)
            {
                scope = Closure.Child();
                if (values != null) scope.DeclareFresh(names, values);
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        scope.Declare(Node.Parameters[i].Name, Typed(call.Interpreter, i, i < args.Count ? args[i] : null));
                    }
                }
            }
            Timing.TimingFrame timing = Timing.Timings.Recorder?.EnterCall(Timing.TimingKind.Lambda, this, Timing.TimingNames.Lambda, Node);
            try
            {
                if (Node.Body is FunctionBlockNode block)
                {
                    return RunBlock(call.Interpreter, block, scope);
                }
                if (scope == null) return compiled.RunWith(Closure, values);
                return compiled != null ? compiled.Run(scope) : call.Interpreter.Evaluate(Node.Body, scope, Context);
            }
            finally
            {
                timing?.Leave();
            }
        }

        // The compiled body a plain call last used, and the interpreter it was compiled by (see TryCallPlain).
        private FastBlocks.LambdaBody plainBody;
        private Interpreter plainFor;

        /// <summary>
        /// A call from a built-in (->map(fn), ->filter(fn), ...) with values in their places, done as <see cref="Call"/>
        /// would do it but with no context made: for a lambda whose body keeps its parameters in slots and whose
        /// parameters have no types. False (and nothing run) for anything else, which takes <see cref="Call"/>.
        /// </summary>
        internal bool TryCallPlain(Interpreter interpreter, object[] args, out object result)
        {
            try
            {
                return TryCallPlainCore(interpreter, args, out result);
            }
            // Never true: notes the call in the error's call chain.
            catch (Exception ex) when (CallChain.Leaving(ex, this)) { throw; }
        }

        private bool TryCallPlainCore(Interpreter interpreter, object[] args, out object result)
        {
            result = null;
            if (interpreter.Options.Debugger != null || Timing.Timings.Recorder != null) return false;
            FastBlocks.LambdaBody body = plainBody;
            if (body is null || !ReferenceEquals(plainFor, interpreter))
            {
                if (Node.Body is FunctionBlockNode || AnyTyped(Node.Parameters)
                    || interpreter.CompiledLambda(Node, Context) is not { Slotted: true } made) return false;
                plainBody = body = made;
                plainFor = interpreter;
            }
            if (Unbound(args)) return false;
            Ownership.ShareItems(args);
            result = Ownership.Share(body.RunArgs(Closure, args, Node.Parameters.Count));
            return true;
        }

        // Whether a parameter has a written type: a loop, as this is asked once per request for each lambda.
        private static bool AnyTyped(List<ParameterNode> parameters)
        {
            for (int i = 0; i < parameters.Count; i++)
                if (parameters[i].Type != null) return true;
            return false;
        }

        // A frame a finished plain call left behind for the next one (see TryCallPlain below), when nothing in the body
        // could keep hold of it: no lambda inside it captures the frame.
        private FastBlocks.Cell[] spareFrame;

        /// <summary>
        /// <see cref="TryCallPlain(Interpreter, object[], out object)"/> with one or two values and no array: a built-in
        /// calling fn(item) or fn(item, index) for each item of a list. The frame is used again by the next call.
        /// </summary>
        internal bool TryCallPlain(Interpreter interpreter, object first, object second, int count, out object result)
        {
            try
            {
                return TryCallPlainCore(interpreter, first, second, count, out result);
            }
            // Never true: notes the call in the error's call chain.
            catch (Exception ex) when (CallChain.Leaving(ex, this)) { throw; }
        }

        private bool TryCallPlainCore(Interpreter interpreter, object first, object second, int count, out object result)
        {
            result = null;
            if (interpreter.Options.Debugger != null || Timing.Timings.Recorder != null) return false;
            FastBlocks.LambdaBody body = plainBody;
            if (body is null || !ReferenceEquals(plainFor, interpreter))
            {
                if (Node.Body is FunctionBlockNode || AnyTyped(Node.Parameters)
                    || interpreter.CompiledLambda(Node, Context) is not { Slotted: true } made) return false;
                plainBody = body = made;
                plainFor = interpreter;
            }
            if (first is BareWord or BareList or LatePositional || count > 1 && second is BareWord or BareList or LatePositional) return false;
            if (count == 1 && first is double number && body.TryNumber(interpreter, Closure, number, out result)) return true;
            int frameKept = body.FrameKept;
            if (frameKept == 0) body.FrameKept = frameKept = Node.Body.DescendantsAndSelf().Any(n => n is LambdaNode) ? -1 : 1;
            int parameters = Node.Parameters.Count;
            FastBlocks.Cell[] frame = (frameKept > 0 ? Interlocked.Exchange(ref spareFrame, null) : null) ?? FastBlocks.NewFrame(body.Slots);
            if (parameters > 0) frame[0].O = Ownership.Share(first);
            if (parameters > 1) frame[1].O = count > 1 ? Ownership.Share(second) : null;
            for (int i = 2; i < parameters; i++) frame[i].O = null;
            result = Ownership.Share(body.RunFrame(Closure, frame));
            if (frameKept > 0)
            {
                // A frame of one number and nothing else set holds nothing to let go of: the next call sets it again.
                if (parameters != 1 || frame.Length != 2 || frame[0].O is not double || frame[1].O != null) FastBlocks.Clear(frame);
                spareFrame = frame;
            }
            return true;
        }

        /// <summary>
        /// The calls a built-in makes for each item of a list (->map(fn)), with what <see cref="TryCallPlain(Interpreter,
        /// object, object, int, out object)"/> asks of every call asked once: null when this lambda can't be called
        /// plainly, and then each item takes <see cref="Call"/>. One frame serves every call of the run.
        /// </summary>
        internal PlainRun StartPlainRun(Interpreter interpreter)
        {
            if (interpreter.Options.Debugger != null || Timing.Timings.Recorder != null) return null;
            FastBlocks.LambdaBody body = plainBody;
            if (body is null || !ReferenceEquals(plainFor, interpreter))
            {
                if (Node.Body is FunctionBlockNode || AnyTyped(Node.Parameters)
                    || interpreter.CompiledLambda(Node, Context) is not { Slotted: true } made) return null;
                plainBody = body = made;
                plainFor = interpreter;
            }
            if (body.FrameKept == 0) body.FrameKept = Node.Body.DescendantsAndSelf().Any(n => n is LambdaNode) ? -1 : 1;
            return new PlainRun(this, interpreter, body);
        }

        /// <summary>See <see cref="StartPlainRun"/>.</summary>
        internal sealed class PlainRun
        {
            private readonly Lambda lambda;
            private readonly Interpreter interpreter;
            private readonly FastBlocks.LambdaBody body;
            private readonly int parameters;
            // The frame every call uses, when nothing in the body can keep hold of it; and whether a call can leave
            // anything in it besides the parameters (a variable the body declares), so it is cleared after each.
            private readonly FastBlocks.Cell[] frame;
            private readonly bool clear;
            private readonly bool numbers;

            internal PlainRun(Lambda lambda, Interpreter interpreter, FastBlocks.LambdaBody body)
            {
                this.lambda = lambda;
                this.interpreter = interpreter;
                this.body = body;
                parameters = lambda.Node.Parameters.Count;
                if (body.FrameKept > 0) frame = FastBlocks.NewFrame(body.Slots);
                clear = body.Slots > parameters + 1;
                numbers = body.Number != null || body.Test != null;
            }

            /// <summary>
            /// Apply a numeric map or predicate to consecutive numbers. A different item type or arithmetic that
            /// needs the ordinary evaluator resumes at that item, keeping the results already produced.
            /// </summary>
            public int CopyNumbers(List<object> items, List<object> result, bool? keep)
            {
                if (!body.ParameterOnly || (keep.HasValue ? body.Test == null : body.Number == null)) return 0;
                double argument = 0;
                var env = new FastBlocks.NumberEnv { Args = new ReadOnlySpan<double>(in argument) };
                int i = 0;
                try
                {
                    for (; i < items.Count && items[i] is double number; i++)
                    {
                        argument = number;
                        if (!keep.HasValue) result.Add(Boxes.Of(body.Number.Eval(ref env)));
                        else if (body.Test.Eval(ref env) == keep.Value) result.Add(items[i]);
                    }
                }
                catch (FastBlocks.NumberBail)
                {
                    // Call handles this item with the usual frame and error location.
                }
                return i;
            }

            /// <summary>How many parameters the lambda names.</summary>
            public int Parameters => parameters;

            /// <summary>Whether <see cref="TryTestPick"/> can answer for picks of numbers.</summary>
            public bool TestsPicks => body.PickTest != null;

            /// <summary>The lambda's answer for one pick of numbers, when its body is a comparison of them (see LambdaBody.TryTestPick).</summary>
            public bool TryTestPick(ReadOnlySpan<double> values, out bool matched) => body.TryTestPick(values, out matched);

            /// <summary>
            /// The lambda given the items of one pick, one for each parameter, as CorePackage.Apply gives them: the
            /// items at <paramref name="picked"/> go straight into the frame, with no list or array made for the pick.
            /// </summary>
            public object CallPick(List<object> items, int[] picked)
            {
                try
                {
                    FastBlocks.Cell[] cells = frame ?? FastBlocks.NewFrame(body.Slots);
                    for (int i = 0; i < picked.Length; i++) cells[i].O = Ownership.Share(items[picked[i]]);
                    object result = Ownership.Share(body.RunFrame(lambda.Closure, cells));
                    if (clear && frame != null) FastBlocks.Clear(frame);
                    return result;
                }
                // Never true: notes the call in the error's call chain.
                catch (Exception ex) when (CallChain.Leaving(ex, lambda)) { throw; }
            }

            /// <summary>Whether <paramref name="item"/> is called here: false for one that takes <see cref="Call"/> (see CorePackage.Apply).</summary>
            public static bool Takes(object item) =>
                item is double or string or bool
                || item is not (BareWord or BareList or LatePositional) && Values.Unwrap(item) is not Arrangement;

            /// <summary>The lambda given <paramref name="item"/> (and its index, when it names one), as TryCallPlain gives it.</summary>
            public object Call(object item, int index)
            {
                try
                {
                    if (numbers && parameters < 2 && item is double number && body.TryNumber(interpreter, lambda.Closure, number, out object counted))
                        return counted;
                    if (body.Map != null && FastBlocks.ItemMap.Takes(item)) return body.Map.Make(item);
                    FastBlocks.Cell[] cells = frame ?? FastBlocks.NewFrame(body.Slots);
                    if (parameters > 0) cells[0].O = Ownership.Share(item);
                    if (parameters > 1) cells[1].O = Boxes.Of((double)index);
                    for (int i = 2; i < parameters; i++) cells[i].O = null;
                    object result = Ownership.Share(body.RunFrame(lambda.Closure, cells));
                    if (clear && frame != null) FastBlocks.Clear(frame);
                    return result;
                }
                // Never true: notes the call in the error's call chain.
                catch (Exception ex) when (CallChain.Leaving(ex, lambda)) { throw; }
            }
        }

        private static bool Unbound(IReadOnlyList<object> args)
        {
            for (int i = 0; i < args.Count; i++)
                if (args[i] is BareWord or BareList or LatePositional) return true;
            return false;
        }

        /// <summary>
        /// <c>fn(n) { statements }</c>: runs the block's statements in the function's own scope. Its result is what
        /// <c>return</c> gives, or null when it ends without one.
        /// </summary>
        /// <summary>The statements of a block function (<c>fn(n) { ... }</c>), or null for <c>fn(n) =&gt; value</c> or a block it can't find.</summary>
        internal MarkupElement BlockBody =>
            Node.Body is FunctionBlockNode block && Context.ToSource(block.Span.Start) is int at ? Context.Module?.Document?.FunctionBlockAt(at) : null;

        private object RunBlock(Interpreter interpreter, FunctionBlockNode block, Scope scope) => RunStatements(interpreter, BlockBody, scope, Context.Module);

        /// <summary>
        /// Runs a block's statements (a block function's, or a match arm's: <c>_ =&gt; { ... }</c>) in a scope of its own
        /// under <paramref name="scope"/>. Its result is what <c>return</c> gives, or null when it ends without one.
        /// </summary>
        internal static object RunStatements(Interpreter interpreter, MarkupElement body, Scope scope, Module module)
        {
            if (body == null)
            {
                throw new KScriptException(BlockFunctions.OnlyInCode, ErrorTypes.Syntax);
            }
            try
            {
                // A return is handed back rather than thrown, which costs far more than the call.
                ControlSignal signal = interpreter.ExecuteNodesSignalled(body.Children, scope.Child(), module);
                if (signal is ReturnSignal r) return r.Value;
                // Anything else is taken below, as when it was thrown.
                if (signal != null) throw signal;
                return null;
            }
            catch (ReturnSignal r) { return r.Value; }
            // A break or continue acts on a loop in this function, never on the one that called it.
            catch (ControlSignal signal) when (signal is BreakSignal or ContinueSignal) { throw Interpreter.OutsideLoop(signal, module); }
        }

        public override string ToString() => Source ?? "fn(" + string.Join(", ", Parameters) + ") => …";
    }

    /// <summary>A function declared with &lt;fn name params&gt;, called as <c>@name(args)</c>.</summary>
    public sealed partial class UserFunction : ICallable
    {
        internal UserFunction(string name, List<Parameter> parameters, MarkupElement element, ExprNode value, EvalContext valueContext, Scope closure, Module module, string description)
        {
            Name = name;
            Parameters = parameters;
            Element = element;
            ValueExpression = value;
            ValueContext = valueContext;
            Closure = closure;
            Module = module;
            Description = description;
            catches = element.ChildElements.Where(e => e.Name == "catch").ToArray();
            body = catches.Length == 0 ? element.Children : element.Children.Where(n => n is not MarkupElement { Name: "catch" }).ToArray();
        }

        /// <summary>
        /// What a function works out about itself on its first calls: kept apart so a method bound afresh to each
        /// record it runs on (see <see cref="Rebound"/>) shares it rather than working it out again on every call.
        /// </summary>
        private sealed class Learned
        {
            public string returns;
            public IReadOnlyList<string> generics;
            public string returnsParameter;
            public bool returnsRead;
            // For a return type Values.ConvertTo handles alone (int, string, ...), the values it gives back unchanged.
            public PlainKind returnKind;
            public bool plainValue;
            // The plain value compiled, and the module's compiler that made it (see Interpreter.CompiledValue).
            public FastBlocks.LambdaBody valueBody;
            public FastBlocks valueFast;
            public ParameterPlan parameterPlan;
            // "The 'n' argument of @f()" for each parameter, for errors: written once rather than on every call.
            public string[] argumentWords;
            public FastBlocks.Compiled compiledBody;
        }

        private readonly Learned shared = new Learned();

        /// <summary>
        /// This function's declaration over another closure and receiver: a type's method bound to the record or value it
        /// is called on. It shares what this one has learned (its parameters' plan, its return type, its compiled body),
        /// which hold for every receiver, since each is the same declaration in the same type.
        /// </summary>
        internal UserFunction Rebound(Scope closure, object receiver) =>
            new UserFunction(this, closure, receiver);

        private UserFunction(UserFunction declared, Scope closure, object receiver)
        {
            Name = declared.Name;
            Parameters = declared.Parameters;
            Element = declared.Element;
            ValueExpression = declared.ValueExpression;
            ValueContext = declared.ValueContext;
            Closure = closure;
            Module = declared.Module;
            Description = declared.Description;
            catches = declared.catches;
            body = declared.body;
            TypeCatches = declared.TypeCatches;
            Receiver = receiver;
            shared = declared.shared;
        }

        public string Name { get; }
        public IReadOnlyList<Parameter> Parameters { get; }
        public Signature PositionalSignature => new Signature(Parameters.Select(p => new ParameterInfo(p.Name, optional: p.HasDefault || p.InGroup, type: p.Type) { Group = p.Group, GroupOptional = p.GroupOptional }).ToArray());
        public string Description { get; }
        internal MarkupElement Element { get; }
        internal ExprNode ValueExpression { get; }
        internal EvalContext ValueContext { get; }
        internal Scope Closure { get; }
        public Module Module { get; }
        private readonly MarkupElement[] catches;
        private readonly IReadOnlyList<MarkupNode> body;
        internal IReadOnlyList<TypeCatch> TypeCatches { get; init; }
        internal object Receiver { get; init; }

        /// <summary>A default written as raw text for the parameter's type: who: handle = @guest, size: Size = medium.</summary>
        private string RawDefault(Parameter p)
        {
            string kind = Shapes.RawTextKind(TypeRef.Parse(p.Type), Closure, Module);
            if (kind == null || p.DefaultText == null) return null;
            return p.Default == null || Interpreter.IsRawWord(p.Default, kind, Closure, Module, typed: true) || Interpreter.LooksRaw(p.DefaultText, kind) ? p.DefaultText : null;
        }

        public object Call(CallContext call) => Call(call.Interpreter, call, null);

        /// <summary>
        /// Whether a call with these values in their places and nothing else can skip the binding (see
        /// <see cref="CallPlain"/>). False until a call has worked out what the parameters' types mean.
        /// </summary>
        internal bool TakesPlain(object[] args)
        {
            ParameterPlan plan = shared.parameterPlan;
            if (plan is null || !plan.Plain || plan.TypesVersion != KScript.Metadata.NativeTypes.Version || args.Length > Parameters.Count) return false;
            for (int i = 0; i < args.Length; i++)
                if (args[i] is BareWord or BareList or LatePositional or DotMember) return false;
            return true;
        }

        internal bool TakesPlain(List<object> args)
        {
            ParameterPlan plan = shared.parameterPlan;
            if (plan is null || !plan.Plain || plan.TypesVersion != KScript.Metadata.NativeTypes.Version || args.Count > Parameters.Count) return false;
            for (int i = 0; i < args.Count; i++)
                if (args[i] is BareWord or BareList or LatePositional or DotMember) return false;
            return true;
        }

        /// <summary>A call <see cref="TakesPlain"/> allowed: as <see cref="Call(CallContext)"/> with no context made.</summary>
        internal object CallPlain(Interpreter interpreter, object[] args)
        {
            // Once a call has read the function's return type and compiled its body, a function with nothing but its
            // parameters and that body skips the layers between.
            if (catches.Length == 0 && TypeCatches is not { Count: > 0 } && ValueExpression == null && shared.returnsRead && (shared.returns == null || shared.returnKind != PlainKind.None)
                && shared.parameterPlan is { Names: string[] names } plan && args.Length == names.Length && plan.TypesVersion == KScript.Metadata.NativeTypes.Version
                && interpreter.CompiledBody(body, Module, shared.compiledBody) is FastBlocks.Block block)
                return CallCompiled(interpreter, args, plan, block);
            return Call(interpreter, null, args);
        }

        /// <summary>
        /// <see cref="Call(Interpreter, CallContext, object[])"/> for a plain call of every parameter (vetted by
        /// <see cref="TakesPlain"/> against <paramref name="plan"/>) to a function with no catches, no return type and
        /// no value expression, whose body <paramref name="block"/> is: the same steps, in the same order.
        /// </summary>
        private object CallCompiled(Interpreter interpreter, object[] values, ParameterPlan plan, FastBlocks.Block block)
        {
            Dependencies.DependencyTrace.Reached(Module, Element.Span.Start);
            Timing.TimingFrame timing = Timing.Timings.Recorder?.EnterCall(Timing.TimingKind.Function, this, Timing.TimingNames.Function);
            try
            {
                CheckPlain(interpreter, values, plan);
                // What the function is given may stay with it (see Ownership), and so may what it gives back.
                Ownership.ShareItems(values);
                // The scope is the closure's child with the parameters declared, made when something could see it.
                ControlSignal signal = block.RunCall(Closure, plan.Names, values, out object returned);
                if (signal == null) return Ownership.Share(Returned(returned));
                if (signal is ReturnSignal result) return Ownership.Share(Returned(result.Value));
                throw signal;
            }
            catch (ReturnSignal r) { return Ownership.Share(Returned(r.Value)); }
            // A break or continue acts on a loop in this function, never on the caller's.
            catch (ControlSignal signal) when (signal is BreakSignal or ContinueSignal) { throw Interpreter.OutsideLoop(signal, Module); }
            // Never true: notes the call in the error's call chain.
            catch (Exception ex) when (CallChain.Leaving(ex, this)) { throw; }
            finally { timing?.Leave(); }
        }

        /// <summary>
        /// What a call site needs to call this function straight into its compiled body: the body, how many slots it
        /// keeps, and what each parameter takes as it is. Made by <see cref="Direct"/>, and good while
        /// <see cref="StillDirect"/> says so.
        /// </summary>
        internal sealed class DirectCall
        {
            public UserFunction Function;
            public FastBlocks.Compiled Compiled;
            public int Slots;
            // For each parameter, the values it takes unchanged: Any for one with no type.
            public PlainKind[] Kinds;
            public int TypesVersion;
            // Whether a project default for a type could change what a parameter or the result takes.
            public bool Typed;
            // What the result takes unchanged: Any when the function has no return type.
            public PlainKind Result;
        }

        /// <summary>
        /// A way for a call that gives <paramref name="count"/> values in their places, and nothing else, to skip the
        /// layers of <see cref="CallPlain"/>: the same checks, worked out once. Null when the function needs more than
        /// its parameters and body (catches, a value expression, a type Shapes converts) or hasn't been called yet.
        /// </summary>
        internal DirectCall Direct(Interpreter interpreter, int count)
        {
            if (interpreter.Options.Debugger != null || Timing.Timings.Recorder != null) return null;
            // A recursive function is called many times over before its first call has returned and read the type.
            ReadReturns();
            if (catches.Length != 0 || TypeCatches is { Count: > 0 } || ValueExpression != null || (shared.returns != null && shared.returnKind == PlainKind.None)) return null;
            if (shared.parameterPlan is not { Plain: true, Names: string[] names } plan || names.Length != count || plan.TypesVersion != KScript.Metadata.NativeTypes.Version) return null;
            var kinds = new PlainKind[count];
            bool typed = shared.returns != null;
            for (int i = 0; i < count; i++)
            {
                if (Parameters[i].Type == null) kinds[i] = PlainKind.Any;
                else if (plan.BuiltIn[i] != null && plan.Kinds[i] != PlainKind.None)
                {
                    kinds[i] = plan.Kinds[i];
                    typed = true;
                }
                else return null;
            }
            FastBlocks.Compiled compiled = shared.compiledBody;
            if (compiled == null || interpreter.CompiledBody(body, Module, compiled) is not FastBlocks.Block block || !FastBlocks.TakesFrame(block, names, out int slots)) return null;
            return new DirectCall
            {
                Function = this, Compiled = compiled, Slots = slots, Kinds = kinds, TypesVersion = plan.TypesVersion, Typed = typed,
                Result = shared.returns == null ? PlainKind.Any : shared.returnKind,
            };
        }

        /// <summary>Whether <paramref name="direct"/> still calls this function as <see cref="CallPlain"/> would.</summary>
        internal bool StillDirect(DirectCall direct) =>
            ReferenceEquals(shared.compiledBody, direct.Compiled) && direct.TypesVersion == KScript.Metadata.NativeTypes.Version
            && Timing.Timings.Recorder == null && (!direct.Typed || TypeDefaults.NoneNow(Module));

        /// <summary>
        /// A call <see cref="StillDirect"/> allowed, with the parameters' values already checked into the body's
        /// <paramref name="frame"/>: as <see cref="CallCompiled"/>.
        /// </summary>
        internal object RunDirect(DirectCall direct, FastBlocks.Cell[] frame)
        {
            Dependencies.DependencyTrace.Reached(Module, Element.Span.Start);
            // What the function is given may stay with it (see Ownership), and so may what it gives back.
            for (int i = 0; i < direct.Kinds.Length; i++) Ownership.Share(frame[i].O);
            try
            {
                ControlSignal signal = FastBlocks.RunFrame(direct.Compiled.Block, Closure, frame, out object returned);
                if (signal == null) return Ownership.Share(ReturnedDirect(returned));
                if (signal is ReturnSignal result) return Ownership.Share(ReturnedDirect(result.Value));
                throw signal;
            }
            catch (ReturnSignal r) { return Ownership.Share(ReturnedDirect(r.Value)); }
            // A break or continue acts on a loop in this function, never on the caller's.
            catch (ControlSignal signal) when (signal is BreakSignal or ContinueSignal) { throw Interpreter.OutsideLoop(signal, Module); }
            // Never true: notes the call in the error's call chain.
            catch (Exception ex) when (CallChain.Leaving(ex, this)) { throw; }
        }

        /// <summary>
        /// What a call site needs to run a type's method <c>fn name(a) =&gt; value</c> straight from its value, with no
        /// scope made for the record or the call: the value compiled over a frame of the parameters and the record,
        /// and what each parameter takes as it is. Made by <see cref="DirectValue"/>, and good while
        /// <see cref="StillValue"/> says so.
        /// </summary>
        internal sealed class ValueCall
        {
            public FastBlocks.LambdaBody Body;
            // For each parameter, the values it takes unchanged: Any for one with no type.
            public PlainKind[] Kinds;
            public int TypesVersion;
            // Whether a project default for a type could change what a parameter or the result takes.
            public bool Typed;
        }

        /// <summary>
        /// For a type's method as it is declared (see Interpreter.DeclaredMethod): a way for a call that gives
        /// <paramref name="count"/> values in their places, and nothing else, to run its value with no scope. Null
        /// when the method needs more than that (catches, a body of statements, a type Shapes converts, a value that
        /// reads more than its parameters and its record's fields) or hasn't been called yet.
        /// </summary>
        internal ValueCall DirectValue(Interpreter interpreter, int count)
        {
            if (interpreter.Options.Debugger != null || Timing.Timings.Recorder != null) return null;
            if (catches.Length != 0 || TypeCatches is { Count: > 0 } || ValueExpression == null || !shared.plainValue || !shared.returnsRead) return null;
            if (shared.returns != null && (shared.returnKind == PlainKind.None || shared.returnsParameter != null)) return null;
            if (Parameters.Count != count || shared.parameterPlan is not { Plain: true } plan || plan.TypesVersion != KScript.Metadata.NativeTypes.Version) return null;
            string[] names = count == 0 ? Array.Empty<string>() : plan.Names;
            if (names == null) return null;
            var kinds = new PlainKind[count];
            bool typed = shared.returns != null;
            for (int i = 0; i < count; i++)
            {
                if (Parameters[i].Type == null) kinds[i] = PlainKind.Any;
                else if (plan.BuiltIn[i] != null && plan.Kinds[i] != PlainKind.None)
                {
                    kinds[i] = plan.Kinds[i];
                    typed = true;
                }
                else return null;
            }
            if (interpreter.CompiledMethodValue(ValueExpression, ValueContext, names) is not { } body) return null;
            return new ValueCall { Body = body, Kinds = kinds, TypesVersion = plan.TypesVersion, Typed = typed };
        }

        /// <summary>Whether <paramref name="way"/> still runs this method as a call of it would.</summary>
        internal bool StillValue(ValueCall way) =>
            way.TypesVersion == KScript.Metadata.NativeTypes.Version && Timing.Timings.Recorder == null && (!way.Typed || TypeDefaults.NoneNow(Module));

        /// <summary>
        /// A call <see cref="StillValue"/> allowed, of this method as it is declared, on <paramref name="record"/>: the
        /// parameters' values are already checked into <paramref name="frame"/>, the record and the loop item its
        /// type sits in go after them, and the value runs in the type's <paramref name="closure"/>. As
        /// <see cref="Call(CallContext)"/> on the method bound to the record, which is made only for an error or a
        /// result the return type has to convert.
        /// </summary>
        internal object RunValue(ValueCall way, Scope closure, Record record, FastBlocks.Cell[] frame, int count)
        {
            Dependencies.DependencyTrace.Reached(Module, Element.Span.Start);
            // What the method is given may stay with it (see Ownership), and so may what it gives back.
            for (int i = 0; i < count; i++) Ownership.Share(frame[i].O);
            try
            {
                frame[count].O = record;
                frame[count + 1].O = closure.TryGet(DotMembers.LoopItemVariable, out object loop) ? loop : null;
                object value = way.Body.RunFrame(closure, frame);
                if (shared.returns != null && (value is DotMember || !shared.returnKind.Holds(value)))
                    value = Rebound(CatchClauses.BindReceiver(closure, record, recordFields: true), record).CheckReturn(value, null);
                return Ownership.Share(value);
            }
            // Never true: notes the call in the error's call chain.
            catch (Exception ex) when (CallChain.Leaving(ex, Rebound(closure, record))) { throw; }
        }

        /// <summary>Whether a typed body's number is one the return type takes as it is; anything else the usual way checks.</summary>
        internal bool ReturnsNumber(double value) =>
            shared.returns == null || shared.returnKind is PlainKind.Number or PlainKind.Any
            || shared.returnKind == PlainKind.Int && FastBlocks.IsWhole(value);

        /// <summary>
        /// <see cref="Returned"/> for a call <see cref="StillDirect"/> allowed: it found no project default for any type
        /// as the call began, so a value already of the built-in return type is given back as it is.
        /// </summary>
        private object ReturnedDirect(object value) =>
            shared.returns == null || shared.returnKind.Holds(value) && value is not DotMember ? value : CheckReturn(value, null);

        private object Call(Interpreter interpreter, CallContext call, object[] plain)
        {
            Dependencies.DependencyTrace.Reached(Module, Element.Span.Start);
            Scope scope = Closure.Child();
            Timing.TimingFrame timing = Timing.Timings.Recorder?.EnterCall(Timing.TimingKind.Function, this, Timing.TimingNames.Function);
            try
            {
                try
                {
                    // What the function is given may stay with it (see Ownership), and so may what it gives back.
                    if (plain != null) Ownership.ShareItems(plain);
                    else Ownership.AfterCall(call);
                    return Ownership.Share(CheckReturn(InvokeWithFunctionCatches(interpreter, call, plain, scope), scope));
                }
                catch (KScriptException error) when (TypeCatches is { Count: > 0 })
                {
                    foreach (var handler in TypeCatches)
                    {
                        Scope receiverScope = CatchClauses.BindReceiver(handler.Closure, Receiver, handler.RecordFields);
                        CatchClauses.HandleDeclaration(interpreter, handler.Clause, receiverScope, handler.Module, error);
                    }
                    throw;
                }
            }
            catch (ReturnSignal r) { return CheckReturn(r.Value, scope); }
            // A break or continue acts on a loop in this function, never on the caller's.
            catch (ControlSignal signal) when (signal is BreakSignal or ContinueSignal) { throw Interpreter.OutsideLoop(signal, Module); }
            // Never true: notes the call in the error's call chain.
            catch (Exception ex) when (CallChain.Leaving(ex, this)) { throw; }
            finally { timing?.Leave(); }
        }

        // The result of a call CallCompiled ran, which has a return type only when it is one of returnKind's.
        private object Returned(object value) => shared.returns == null ? value : CheckReturn(value, null);

        /// <summary>The type a call gave a type parameter: that of the first argument declared with it, and that argument's name.</summary>
        private (string Type, string From)? BoundType(string typeParameter, Scope scope)
        {
            foreach (Parameter p in Parameters)
                if (p.TypeParameter == typeParameter && scope.TryGet(p.Name, out object given) && given != null)
                    return (Values.TypeOf(given), p.Name);
            return null;
        }

        private static string Article(string type) => (type.Length > 0 && "aeiou".Contains(char.ToLowerInvariant(type[0])) ? "an " : "a ") + type;

        /// <summary>Reads the return type, once.</summary>
        private void ReadReturns()
        {
            if (shared.returnsRead) return;
            shared.returns = Element.GetAttributeValue("returns")?.Trim();
            shared.generics = Generics.Names(Element.GetAttributeValue("generics"), out _);
            shared.returnsParameter = Generics.Bare(shared.returns, shared.generics);
            shared.returns = Generics.Erase(shared.returns, shared.generics);
            TypeRef parsed = shared.returns != null && shared.returnsParameter == null ? TypeRef.Parse(shared.returns) : null;
            shared.returnKind = parsed is { IsSimple: true, IsBuiltIn: true, SetItem: null, Graph: null } ? PlainKinds.Of(parsed.Name) : PlainKind.None;
            shared.returnsRead = true;
        }

        private object CheckReturn(object value, Scope scope)
        {
            ReadReturns();
            string type = shared.returns;
            if (type == null) return value;
            // Already of its built-in type, with no project default for it: every check below would give it back as it is.
            if (shared.returnKind != PlainKind.None && value is not DotMember && shared.returnKind.Holds(value)
                && (TypeDefaults.NoneNow(Module) || TypeDefaults.For(Module, shared.returns) == null)) return value;
            if (shared.returnsParameter != null && value != null && BoundType(shared.returnsParameter, scope) is (string bound, string from) && Values.TypeOf(value) != bound)
                throw new KScriptException($"@{Name}() returns {shared.returnsParameter}, and this call made {shared.returnsParameter} {Article(bound)} ('{from}' is one), but it returned {Values.Describe(value)}.", ErrorTypes.Type);
            if (type == ComponentScript.Contract)
                return value is ComponentTemplate ? value : throw new KScriptException($"{Name} must return a fenced HTML Component.", ErrorTypes.Type);
            if (type == ComponentScript.StyleContract)
                return value is ComponentStyle ? value : throw new KScriptException($"{Name} must return a CSS or KScript CSS fence (css or ks.css).", ErrorTypes.Type);
            Shapes.CheckText(value, type, $"The result of {Name}()");
            return Shapes.Convert(Module.Interpreter, value, type, $"The result of {Name}()", Closure, Module);
        }

        private object InvokeWithFunctionCatches(Interpreter interpreter, CallContext call, object[] plain, Scope scope)
        {
            try { return Invoke(interpreter, call, plain, scope); }
            catch (KScriptException error) when (catches.Length > 0)
            {
                Interpreter.Located(error, Module, Element.NameSpan.Start);
                foreach (var clause in catches)
                    CatchClauses.HandleDeclaration(interpreter, clause, scope, Module, error);
                throw;
            }
        }

        private object Invoke(Interpreter interpreter, CallContext call, object[] plain, Scope scope)
        {
            ParameterPlan plan = shared.parameterPlan;
            if (plan is null || plan.TypesVersion != KScript.Metadata.NativeTypes.Version) shared.parameterPlan = plan = PlanParameters();
            Dictionary<string, EnumType> enums = plan.Enums, enumLists = plan.EnumLists;
            Dictionary<string, string> rawItems = plan.RawItems;
            IReadOnlyList<object> args;
            Given given;
            // A plain call made without a context was vetted by TakesPlain against this same plan.
            if (plain != null) (args, given) = (plain, new Given(null, plain.Length));
            else if (IsPlainCall(call, plan, Parameters.Count))
            {
                // Values in their places and nothing else (the usual call): each lands on its parameter as it is.
                args = call.Args;
                given = new Given(null, call.Args.Count);
            }
            else if (BindNamedPlain(call, plan) is (object[] byName, HashSet<int> set))
            {
                // Values in their places, then values by name (@move(from, by: 2)): each name lands on its parameter.
                (args, given) = (byName, new Given(set, 0));
            }
            else
            {
                (object[] bound, HashSet<int> named) = BindArguments(call, plan);
                (args, given) = (bound, new Given(named, 0));
            }
            if (plain != null && plan.Names != null && plain.Length == plan.Names.Length && catches.Length == 0)
                return RunPlain(scope, interpreter, plain, plan);
            return Run(scope, interpreter, args, given, enums, plan.Types);
        }

        /// <summary>
        /// <see cref="Run"/> for a plain call that gave every parameter, of a function with no type parameters and no
        /// catches: nothing can look at the scope before the body runs, so the values are checked first and declared
        /// together.
        /// </summary>
        private object RunPlain(Scope scope, Interpreter interpreter, object[] values, ParameterPlan plan)
        {
            CheckPlain(interpreter, values, plan);
            scope.DeclareFresh(plan.Names, values);
            return RunBody(scope, interpreter);
        }

        /// <summary>The values of a plain call that gave every parameter, checked and converted in place (see <see cref="RunPlain"/>).</summary>
        private void CheckPlain(Interpreter interpreter, object[] values, ParameterPlan plan)
        {
            bool noDefaults = TypeDefaults.NoneNow(Module);
            // The values are the call's own, and become the scope's.
            for (int i = 0; i < values.Length; i++)
            {
                object value = values[i];
                // Already of its built-in type, with no project defaults for it: every check below would pass it as it is.
                if (plan.BuiltIn[i] is string simple && plan.Kinds[i].Holds(value) && (noDefaults || TypeDefaults.For(Module, simple) == null)) continue;
                Parameter p = Parameters[i];
                if (p.Type != null)
                {
                    try
                    {
                        string what = (shared.argumentWords ??= Parameters.Select(q => $"The '{q.Name}' argument of {Shown}").ToArray())[i];
                        TypeRef declared = plan.Types[i] ?? throw new KScriptException($"'{p.Type}' isn't a type. Write a name such as string, int or Repo, with [] for a list and ? to allow null.", ErrorTypes.Type);
                        Shapes.CheckText(value, declared, what);
                        // As Shapes.Convert, which asks the same of a built-in type before anything else; a value that
                        // is already of the type is one Values.ConvertTo gives back as it is.
                        if (plan.BuiltIn[i] is not string builtIn || TypeDefaults.For(Module, builtIn) != null)
                            value = Shapes.Convert(interpreter, value, declared, what, Closure, Module);
                        else if (!plan.Kinds[i].Holds(value))
                            value = Values.ConvertTo(value, builtIn, what);
                    }
                    catch (KScriptException e)
                    {
                        e.Argument = new ArgumentPlace(p.Name, i, false);
                        throw;
                    }
                }
                values[i] = value;
            }
        }

        private sealed record ParameterPlan(Dictionary<string, EnumType> Enums, Dictionary<string, EnumType> EnumLists, Dictionary<string, string> RawItems, bool HasGroups)
        {
            // No groups, enums or raw text: a call with only values in their places needs no binding.
            public bool Plain { get; } = !HasGroups && Enums.Count == 0 && EnumLists.Count == 0 && RawItems == null;

            // The parameters' names, when they can be declared together (see RunPlain); else null.
            public string[] Names { get; init; }

            // For each parameter of a built-in type that Shapes.Convert hands straight to Values.ConvertTo, its name.
            public string[] BuiltIn { get; init; }

            // For each parameter, the values Values.ConvertTo gives back unchanged for its type.
            public PlainKind[] Kinds { get; init; }

            // Each parameter's type, parsed (null when it has none), for the native types registered when the plan was made.
            public TypeRef[] Types { get; init; }
            public int TypesVersion { get; init; }

            // The binding order (one-of group members last) and the slots BindArguments binds by, made on first use.
            public int[] Order;
            public IReadOnlyList<ArgumentBinder.Slot> Slots;
        }

        // What the parameters' types mean doesn't change between calls (the closure is fixed), so it is worked out once.

        private ParameterPlan PlanParameters()
        {
            var enums = new Dictionary<string, EnumType>();
            var enumLists = new Dictionary<string, EnumType>();
            Dictionary<string, string> rawItems = null;
            foreach (Parameter p in Parameters.Where(p => p.Type != null))
            {
                TypeRef t = TypeRef.Parse(p.Type);
                if (t.ListDepth == 1 && Shapes.RawTextKind(t.Item, Closure, Module) is string itemKind)
                    (rawItems ??= new Dictionary<string, string>())[p.Name] = itemKind;
                if (t.ListDepth == 1 && !t.Optional && !t.IsBuiltIn && t.Inline == null)
                {
                    // sizes: Size[] takes [large, small] with bare values.
                    try
                    {
                        if (Shapes.Resolve(t.Item, Closure, Module) is EnumType item) enumLists[p.Name] = item;
                    }
                    catch (KScriptException)
                    {
                        // Reported when the argument is converted below.
                    }
                    continue;
                }
                if (!t.IsSimple || t.IsBuiltIn || t.Args != null && !t.IsDerived) continue;
                // Mask is built in: any type that extends it (ShapeMapper checks the argument).
                if (t.Name == MaskContract.Contract && !Closure.TryGet(t.Name, out _)) continue;
                object declared;
                try
                {
                    declared = Shapes.Resolve(t, Closure, Module);
                }
                catch (KScriptException ex)
                {
                    (string was, string now) = ($"Unknown type '{t.Name}'.", $"Unknown type '{t.Name}' for a parameter of @{Name}().");
                    throw new KScriptException(new Wording(ex.Words.Xml.Replace(was, now), ex.Words.Code.Replace(was, now)), ex.Type);
                }
                if (declared is EnumType e) enums[p.Name] = e;
            }
            TypeRef[] types = Parameters.Select(p => p.Type == null ? null : TypeRef.Parse(p.Type)).ToArray();
            // Interned, as compiled code's names are, so a read finds its parameter by reference.
            string[] names = Parameters.Select(p => string.Intern(p.Name)).ToArray();
            bool together = names.Length > 0 && names.Distinct(StringComparer.Ordinal).Count() == names.Length
                && Parameters.All(p => p.TypeParameter == null && !p.InGroup);
            return new ParameterPlan(enums, enumLists, rawItems, Parameters.Any(p => p.InGroup))
            {
                Types = types,
                TypesVersion = KScript.Metadata.NativeTypes.Version,
                Names = together ? names : null,
                BuiltIn = types.Select(t => t is { IsSimple: true, IsBuiltIn: true, SetItem: null } ? t.Name : null).ToArray(),
                Kinds = types.Select(t => PlainKinds.Of(t?.Name)).ToArray(),
            };
        }

        /// <summary>
        /// A call of values in their places and values by name, and nothing else, to a function whose parameters take
        /// values as they are (<see cref="ParameterPlan.Plain"/>): each value on its parameter, without the binder that
        /// handles bare words, groups and the rest. Null when anything else is there, or a name isn't a parameter or
        /// gives one twice, so the binder runs and says what is wrong.
        /// </summary>
        private (object[] Args, HashSet<int> Given)? BindNamedPlain(CallContext call, ParameterPlan plan)
        {
            if (!plan.Plain || call.Skipped.Count > 0 || call.Named.Count == 0 || call.Args.Count > Parameters.Count) return null;
            var args = new object[Parameters.Count];
            var given = new HashSet<int>();
            for (int i = 0; i < call.Args.Count; i++)
            {
                if (call.Args[i] is BareWord or BareList or LatePositional or DotMember) return null;
                args[i] = call.Args[i];
                given.Add(i);
            }
            foreach (KeyValuePair<string, object> pair in call.Named)
            {
                if (pair.Value is BareWord or BareList or LatePositional or DotMember) return null;
                int at = -1;
                for (int i = 0; i < Parameters.Count; i++)
                    if (Parameters[i].Name == pair.Key) { at = i; break; }
                if (at < 0 || !given.Add(at)) return null;
                args[at] = pair.Value;
            }
            return (args, given);
        }

        private static bool IsPlainCall(CallContext call, ParameterPlan plan, int parameterCount)
        {
            if (plan.HasGroups || plan.Enums.Count > 0 || plan.EnumLists.Count > 0 || plan.RawItems != null || call.Named.Count > 0 || call.Skipped.Count > 0 || call.Args.Count > parameterCount) return false;
            for (int i = 0; i < call.Args.Count; i++)
                if (call.Args[i] is BareWord or BareList or LatePositional or DotMember) return false;
            return true;
        }

        private (object[] Args, HashSet<int> Given) BindArguments(CallContext call, ParameterPlan plan)
        {
            // Members of a one-of group are named only: they bind after the others, so a positional argument never lands on one.
            int[] order = plan.Order ??= Enumerable.Range(0, Parameters.Count).OrderBy(i => Parameters[i].InGroup ? 1 : 0).ToArray();
            // What each parameter takes depends only on the plan, so the slots are made once, not on every call.
            IReadOnlyList<ArgumentBinder.Slot> slots = plan.Slots ??= order.Select(i => Parameters[i]).Select(p => new ArgumentBinder.Slot(p.Name, false,
                    Values: plan.Enums.TryGetValue(p.Name, out EnumType e) ? e.Names : null,
                    TypeName: e?.Noun ?? plan.EnumLists.GetValueOrDefault(p.Name)?.Noun, ItemValues: plan.EnumLists.GetValueOrDefault(p.Name)?.Names,
                    RawText: p.Type == null || e != null ? null : Shapes.RawTextKind(TypeRef.Parse(p.Type), Closure, Module))
                    { RawItemText = plan.RawItems?.GetValueOrDefault(p.Name), NamedOnly = p.InGroup }).ToList();
            IReadOnlyList<object> bound = ArgumentBinder.BindByName(call, slots, out HashSet<int> boundGiven);
            var args = new object[Parameters.Count];
            var given = new HashSet<int>();
            for (int k = 0; k < order.Length; k++)
            {
                if (k < bound.Count) args[order[k]] = bound[k];
                if (boundGiven.Contains(k) && !(Parameters[order[k]].InGroup && bound[k] == null)) given.Add(order[k]);
            }
            if (Parameter.GroupProblem($"@{Name}()", Parameters, p => given.Contains(IndexOf(p))) is string problem)
                throw new KScriptException(problem, ErrorTypes.Argument)
                    .AtArgument(Parameters.Where(p => p.InGroup && given.Contains(IndexOf(p))).Skip(1).FirstOrDefault()?.Name, atName: true);
            return (args, given);
        }

        /// <summary>How errors name the function: @name(), or operator + for a type's operator.</summary>
        private string Shown => Name.Length > 0 && !KScript.Syntax.Lexer.IsIdentStart(Name[0]) ? $"operator {Name}" : $"@{Name}()";

        /// <summary>Which parameters the call gave: the first <c>Count</c> of a plain call, otherwise those in <c>Set</c>.</summary>
        private readonly record struct Given(HashSet<int> Set, int Count)
        {
            public bool Contains(int i) => Set?.Contains(i) ?? i < Count;
        }

        private object Run(Scope scope, Interpreter interpreter, IReadOnlyList<object> args, Given given, Dictionary<string, EnumType> enums, TypeRef[] types)
        {
            for (int i = 0; i < Parameters.Count; i++)
            {
                Parameter p = Parameters[i];
                object value;
                if (p.InGroup && !given.Contains(i))
                {
                    // The members of a group the caller didn't pass are null.
                    scope.Declare(p.Name, null);
                    continue;
                }
                if (given.Contains(i)) value = args[i];
                else if (p.HasDefault && p.Type != null && RawDefault(p) is string raw) value = raw;
                else if (p.Default != null) value = interpreter.Evaluate(p.Default, scope, new EvalContext(Module, null));
                else if (p.DefaultText != null) throw new KScriptException($"The default of '{p.Name}' in @{Name}() isn't a value or a {p.Type}: {p.DefaultText}.", ErrorTypes.Syntax);
                else throw new KScriptException($"@{Name}() needs a value for '{p.Name}'.", ErrorTypes.Argument);
                if (value is DotMember && p.Type != null) value = DotMembers.ForType(value, TypeRef.Parse(p.Type), Closure, Module);
                else if (value is DotMember { OnThis: true } own) value = own.Resolve();
                try
                {
                    if (enums.TryGetValue(p.Name, out EnumType type)) value = type.Check(value, $"The '{p.Name}' argument of {Shown}");
                    else if (p.Type != null)
                    {
                        string what = (shared.argumentWords ??= Parameters.Select(q => $"The '{q.Name}' argument of {Shown}").ToArray())[i];
                        TypeRef declared = types[i] ?? throw new KScriptException($"'{p.Type}' isn't a type. Write a name such as string, int or Repo, with [] for a list and ? to allow null.", ErrorTypes.Type);
                        Shapes.CheckText(value, declared, what);
                        value = Shapes.Convert(interpreter, value, declared, what, Closure, Module);
                    }
                }
                catch (KScriptException e) when (given.Contains(i))
                {
                    // The error is about the value the caller wrote for p: point there.
                    e.Argument = new ArgumentPlace(p.Name, i, false);
                    throw;
                }
                // fn same<T>(a: T, b: T): one call gives T one type.
                if (p.TypeParameter != null && value != null && BoundType(p.TypeParameter, scope) is (string bound, string from) && Values.TypeOf(value) != bound)
                    throw new KScriptException($"@{Name}() takes one type for {p.TypeParameter}: '{from}' is {Article(bound)}, so '{p.Name}' must be too, but it is {Values.Describe(value)}.", ErrorTypes.Type)
                    { Argument = given.Contains(i) ? new ArgumentPlace(p.Name, i, false) : null };
                scope.Declare(p.Name, value);
            }

            return RunBody(scope, interpreter);
        }


        private object RunBody(Scope scope, Interpreter interpreter)
        {
            if (ValueExpression != null)
            {
                if (shared.plainValue)
                {
                    // fn dist() => .x * .x + .y * .y: compiled once, as a lambda's value is, for every call and every record.
                    return interpreter.CompiledValue(ValueExpression, ValueContext, ref shared.valueBody, ref shared.valueFast) is { } compiled
                        ? compiled.Run(scope) : interpreter.Evaluate(ValueExpression, scope, ValueContext);
                }
                var origin = Element.GetAttribute("value").Value;
                if (ComponentScript.HtmlBlock(Element, origin) is { Error: null } html)
                    return new ComponentTemplate(html, scope, Module, origin);
                if (ComponentScript.StyleBlock(Element, origin) is { Error: null } style)
                    return new ComponentStyle(style.Value, style.Language, Module);
                if (ComponentSource.From(Element, origin, scope, Module) is ComponentSource source) return source;
                // An ordinary expression (fn id(v) => $v): later calls skip the questions above.
                shared.plainValue = true;
                return interpreter.Evaluate(ValueExpression, scope, ValueContext);
            }

            ControlSignal signal = interpreter.ExecuteBody(body, scope, Module, ref shared.compiledBody, out object returned, shared.parameterPlan?.Names);
            if (signal == null) return returned;
            if (signal is ReturnSignal result) return result.Value;
            throw signal;
        }

        private int IndexOf(Parameter p)
        {
            for (int i = 0; i < Parameters.Count; i++)
                if (ReferenceEquals(Parameters[i], p)) return i;
            return -1;
        }

        public override string ToString() => $"fn {Name}({Parameter.Label(Parameters)})";
    }

    /// <summary>The values <see cref="Values.ConvertTo"/> hands back as they are, for a type's name.</summary>
    internal enum PlainKind { None, Number, String, Bool, Map, List, Any, Int }

    internal static class PlainKinds
    {
        /// <summary>As the first switch of <see cref="Values.ConvertTo"/>.</summary>
        public static PlainKind Of(string type) => type switch
        {
            "number" or "float" => PlainKind.Number,
            "int" => PlainKind.Int,
            "string" => PlainKind.String,
            "bool" => PlainKind.Bool,
            "map" => PlainKind.Map,
            "list" => PlainKind.List,
            "any" => PlainKind.Any,
            _ => PlainKind.None,
        };

        public static bool Holds(this PlainKind kind, object value) => kind switch
        {
            PlainKind.Number => value is double,
            // A whole number, which Values.ConvertTo gives back as the same number.
            // Below 2^52 by a cast (Math.Truncate is a call), and every double past it is whole (infinity too, as Truncate has it).
            PlainKind.Int => value is double d && (Math.Abs(d) < 4503599627370496.0 ? (double)(long)d == d : !double.IsNaN(d)),
            PlainKind.String => value is string,
            PlainKind.Bool => value is bool,
            PlainKind.Map => value is ScriptMap,
            PlainKind.List => value is List<object>,
            PlainKind.Any => true,
            _ => false,
        };
    }

    /// <summary>A command or method used as a value (<c>$people->map(@greet)</c>), or a function written in C#.</summary>
    public sealed class NativeFunction : ICallable
    {
        private readonly Func<CallContext, object> body;
        internal Func<CallContext, ValueTask<object>> AsyncHandler { get; init; }

        public NativeFunction(string name, Func<CallContext, object> body)
        {
            Name = name;
            this.body = body;
        }

        public string Name { get; }

        public object Call(CallContext call)
        {
            object result = body(call);
            // What it was given may stay with what it gave back (see Ownership).
            Ownership.AfterCall(call);
            return result;
        }

        public override string ToString() => "@" + Name;
    }

    /// <summary>
    /// Everything a command, method or function call sees: the arguments, the interpreter, and helpers that convert
    /// arguments and report errors with the call's name.
    /// </summary>
    public sealed class CallContext
    {
        private static readonly IReadOnlyDictionary<string, object> NoNamed = new ScriptMap();

        public CallContext(Interpreter interpreter, string name, IReadOnlyList<object> args, IReadOnlyDictionary<string, object> named = null,
            Scope scope = null, Module module = null, bool isMethod = false, IReadOnlyCollection<int> skipped = null)
        {
            Skipped = skipped ?? Array.Empty<int>();
            Interpreter = interpreter;
            Name = name;
            Args = args ?? Array.Empty<object>();
            Named = named ?? NoNamed;
            Scope = scope;
            Module = module;
            IsMethod = isMethod;
        }

        public Interpreter Interpreter { get; }

        /// <summary>For a method, the value it was called on; null for a command.</summary>
        public object Target { get; init; }

        public string Name { get; }
        public IReadOnlyList<object> Args { get; }
        public IReadOnlyDictionary<string, object> Named { get; }

        /// <summary>The scope of the caller, when known.</summary>
        public Scope Scope { get; }

        /// <summary>The script the call is in, when known.</summary>
        public Module Module { get; }

        public bool IsMethod { get; }

        /// <summary>
        /// Optional positions left empty because a later parameter was given by name (<c>@cmd('a', third: 3)</c>
        /// skips the second). They read as null, and <see cref="Has(int)"/> is false for them, so fallbacks apply.
        /// </summary>
        public IReadOnlyCollection<int> Skipped { get; }

        /// <summary>The parameter names of the signature the arguments were bound to, when known (for error messages).</summary>
        public IReadOnlyList<string> ParameterNames { get; init; }

        /// <summary>Where a command was called, as written in the script, or null when that isn't known (a command passed as a value).</summary>
        public CallSite Site { get; internal set; }

        public int Count => Args.Count;
        public KScriptHost Host => Interpreter.Host;

        /// <summary>How the call is shown in errors: @name() or ->name().</summary>
        public string Display => display ??= Name.Length > 0 && !KScript.Syntax.Lexer.IsIdentStart(Name[0]) ? $"operator {Name}"
            : IsMethod ? $"->{Name}()" : $"@{Name}()";
        private string display;

        public object Arg(int i) => i < Args.Count ? Args[i] : null;

        /// <summary>A positional argument, or the named argument of that name.</summary>
        public object Arg(int i, string name) => Has(i) ? Args[i] : Named.TryGetValue(name, out object v) ? v : null;

        public bool Has(int i) => i < Args.Count && (Skipped.Count == 0 || !Skipped.Contains(i));

        public bool Has(int i, string name) => Has(i) || Named.ContainsKey(name);

        public string Str(int i) => Values.ToStr(Arg(i));

        public string Str(int i, string fallback) => Has(i) ? Values.ToStr(Arg(i)) : fallback;

        public double Num(int i) => Values.ToNumber(Need(i), $"Argument {i + 1} of {Display}");

        public double Num(int i, double fallback) => Has(i) && Arg(i) != null ? Values.ToNumber(Arg(i), $"Argument {i + 1} of {Display}") : fallback;

        public int Int(int i)
        {
            double number = Math.Truncate(Num(i));
            if (double.IsNaN(number) || number < int.MinValue || number > int.MaxValue)
                throw Error($"Argument {i + 1} of {Display} is too large: it must be a whole number between {int.MinValue} and {int.MaxValue}, but got {Values.FormatNumber(number)}.", ErrorTypes.Argument);
            return (int)number;
        }

        public int Int(int i, int fallback) => Has(i) && Arg(i) != null ? Int(i) : fallback;

        public bool Bool(int i, bool fallback = false) => Has(i) ? Values.Truthy(Arg(i)) : fallback;

        public ICallable Fn(int i) => Values.Unwrap(Need(i)) as ICallable ?? throw Error($"{Display} needs a function like fn(x) => ... as argument {i + 1}, but got {Values.Describe(Arg(i))}.");

        public List<object> List(int i) => Values.Unwrap(Need(i)) as List<object> ?? throw Error($"{Display} needs a list as argument {i + 1}, but got {Values.Describe(Arg(i))}.");

        public ScriptMap Map(int i) => Values.Unwrap(Need(i)) as ScriptMap ?? throw Error($"{Display} needs a map as argument {i + 1}, but got {Values.Describe(Arg(i))}.");

        public object Need(int i)
        {
            if (i >= Args.Count) throw Error($"{Display} needs at least {i + 1} argument{(i == 0 ? string.Empty : "s")}.", ErrorTypes.Argument);
            if (Skipped.Contains(i))
                throw Error($"{Display} needs a value for {(ParameterNames != null && i < ParameterNames.Count ? $"'{ParameterNames[i]}'" : $"argument {i + 1}")}.", ErrorTypes.Argument);
            return Args[i];
        }

        /// <summary>Calls a function value with these arguments.</summary>
        public object Call(ICallable fn, params object[] args) =>
            fn is Lambda lambda && lambda.TryCallPlain(Interpreter, args, out object result) ? result : Interpreter.Call(fn, args, null, Scope, Module);

        public KScriptException Error(KScript.Syntax.Wording message, string type = "Error") => new KScriptException(message, type);
    }

    /// <summary>
    /// What <c>as="name"</c> gives an import: a package or script whose commands are called as <c>@name.cmd()</c>
    /// (or <c>name.cmd()</c>, as in <c>$title |&gt; str.slugify()</c>).
    /// </summary>
    public sealed class ImportNamespace
    {
        public ImportNamespace(string alias, KScriptPackage package)
        {
            Alias = alias;
            Package = package;
        }

        public ImportNamespace(string alias, Module module)
        {
            Alias = alias;
            Module = module;
        }

        public string Alias { get; }
        public KScriptPackage Package { get; }
        public Module Module { get; }

        public string Display => Package?.Name ?? Module?.DisplayName;

        public IEnumerable<string> Names => Package != null ? Package.Commands.Keys : Module.Exports.Keys;

        public bool TryGet(string name, out object value)
        {
            if (Package != null)
            {
                if (Package.Commands.TryGetValue(name, out CommandDefinition cmd))
                {
                    value = cmd;
                    return true;
                }
                if (Package.Variables.TryGetValue(name, out VariableDefinition v))
                {
                    value = v;
                    return true;
                }
            }
            else if (Module.Exports.TryGetValue(name, out value))
            {
                return true;
            }
            value = null;
            return false;
        }
    }
}
