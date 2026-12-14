using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using KScript.Syntax;
using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    // Only a package that owns the handler can opt into binding a literal
    // once. The caller still resolves local overrides on every execution.
    internal interface IRequestSql
    {
        bool HandlesSql(CommandDefinition command);
    }

    internal interface IRequestForward : ICallable
    {
        ValueTask<object> ForwardAsync(object argument);
    }

    public sealed partial class Interpreter
    {
        // Plans belong to the interpreter that resolved the module. Never capture a request scope.
        private ConditionalWeakTable<IReadOnlyList<MarkupNode>, RequestPlan> requestPlans;
        private AsyncLocal<CallDepth> requestDepth;
        private delegate ValueTask<object> RequestValue<T>(T input);

        // Carry a direct return in the continuation itself. Even a null return
        // stops the plan. Only callers of the signal API need a ReturnSignal.
        internal readonly record struct RequestResult(ControlSignal Signal, bool Returned = false, object Value = null)
        {
            public bool Stops => Returned || Signal != null;
        }

        internal delegate ValueTask<RequestResult> RequestStep(Scope scope);

        internal sealed class RequestPlan
        {
            private readonly RequestStep[] steps;
            private RequestStep method;
            private int callsUntilCompilation;
            internal const int WarmThreshold = 64;
            internal bool IsCompiled => method != null;
            internal readonly string TailParameter;

            internal RequestPlan(RequestStep[] steps, InterpreterOptions options, string tailParameter)
            {
                this.steps = steps;
                TailParameter = tailParameter;
                if (options.Compile == Compilation.Full && RuntimeFeature.IsDynamicCodeCompiled)
                    method = Compile();
                // A server worker reuses its plans even though ShortLived suppresses
                // JIT for ordinary script regions. Only pay for hot multi-step bodies.
                else if (steps.Length > 1 && options.ShortLived && options.Compile == Compilation.Regions && FastBlocks.Trees)
                    callsUntilCompilation = WarmThreshold;
            }

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            internal async ValueTask<ControlSignal> Run(Scope scope)
            {
                RequestResult result = await RunBody(scope);
                return result.Returned ? new ReturnSignal(result.Value) : result.Signal;
            }

            internal ValueTask<RequestResult> RunBody(Scope scope)
            {
                if (method != null) return method(scope);
                // One step already is a delegate returning the final ValueTask.
                if (steps.Length == 1) return steps[0](scope);
                if (RuntimeFeature.IsDynamicCodeCompiled && callsUntilCompilation > 0 && Interlocked.Decrement(ref callsUntilCompilation) == 0)
                {
                    method = Compile();
                    return method(scope);
                }
                return Resume(default, scope, 0);
            }

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            private async ValueTask<RequestResult> Resume(ValueTask<RequestResult> pending, Scope scope, int next)
            {
                // Keep one continuation for the entire sequence of waits. Each step
                // observes the previous result before it can start another command.
                while (true)
                {
                    RequestResult signal = await pending;
                    if (signal.Stops || next == steps.Length) return signal;
                    pending = steps[next++](scope);
                }
            }

            // Completed steps fall through without starting an async frame.
            // The first suspension hands the rest of the plan to Resume.
            private RequestStep Compile()
            {
                var scope = Expression.Parameter(typeof(Scope), "scope");
                var pending = Expression.Variable(typeof(ValueTask<RequestResult>), "pending");
                var exit = Expression.Label(pending.Type);
                var completedSuccessfully = typeof(ValueTask<RequestResult>).GetProperty(nameof(ValueTask<RequestResult>.IsCompletedSuccessfully));
                var result = typeof(ValueTask<RequestResult>).GetProperty(nameof(ValueTask<RequestResult>.Result));
                var stops = typeof(RequestResult).GetProperty(nameof(RequestResult.Stops));
                var code = new List<Expression>();
                Func<ValueTask<RequestResult>, Scope, int, ValueTask<RequestResult>> resume = Resume;
                for (int i = 0; i < steps.Length; i++)
                {
                    var call = Expression.Invoke(Expression.Constant(steps[i]), scope);
                    if (i == steps.Length - 1)
                    {
                        code.Add(Expression.Label(exit, call));
                        break;
                    }
                    code.Add(Expression.Assign(pending, call));
                    code.Add(Expression.IfThen(Expression.Not(Expression.Property(pending, completedSuccessfully)),
                        Expression.Return(exit, Expression.Call(Expression.Constant(this), resume.Method, pending, scope, Expression.Constant(i + 1)))));
                    // Consume a ValueTask once, including when backed by IValueTaskSource.
                    var signal = Expression.Variable(typeof(RequestResult), "signal");
                    Func<RequestResult, ValueTask<RequestResult>> completed = ValueTask.FromResult;
                    code.Add(Expression.Block([signal],
                        Expression.Assign(signal, Expression.Property(pending, result)),
                        Expression.IfThen(Expression.Property(signal, stops),
                            Expression.Return(exit, Expression.Call(completed.Method, signal)))));
                }
                return Expression.Lambda<RequestStep>(
                    Expression.Block([pending], code), scope).Compile();
            }
        }

        internal ValueTask<ControlSignal> ExecuteNodesSignalledAsync(IReadOnlyList<MarkupNode> nodes, Scope scope, Module module, bool scratch = false) =>
            PlanFor(nodes, module)?.Run(scope) ?? ValueTask.FromResult(ExecuteNodesSignalled(nodes, scope, module, scratch));

        internal bool CanPlanRequest(Module module) =>
            ReferenceEquals(module.Interpreter, this) && Options.Debugger == null && Options.Compile != Compilation.Off && Timing.Timings.Recorder == null;

        internal RequestPlan PlanFor(IReadOnlyList<MarkupNode> nodes, Module module)
        {
            if (!CanPlanRequest(module)) return null;
            var plans = requestPlans ??= new();
            if (!plans.TryGetValue(nodes, out RequestPlan plan))
            {
                // Keep the callback's closure off the cache-hit path.
                Module owner = module;
                plan = plans.GetValue(nodes, list => owner.Interpreter.CompileRequest(list, owner));
            }
            return plan;
        }

        // An expression body has no return statement to step over. Suspend only
        // at a package command, optionally followed by a single field read.
        internal RequestPlan PlanExpression(ExprNode expression, EvalContext ctx)
        {
            var member = expression as MemberNode;
            if ((member?.Target ?? expression) is not CommandCallNode { ArgumentList: not null } command
                || command.Name.Contains('.') || !ctx.Module.Commands.TryGetValue(command.Name, out var builtin)
                || builtin.AsyncHandler == null) return null;
            var site = new CallSite(command, command.Arguments, ctx);
            return new RequestPlan([Run], Options, tailParameter: null);

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<RequestResult> Run(Scope scope)
            {
                Step();
                ExprNode at = expression;
                try
                {
                    if (member != null) Step();
                    at = command;
                    // As EvaluateCommandCall, bind in the live scope and resolve
                    // after all arguments, even if a local now shadows the command.
                    var (args, named) = EvaluateArguments(command.Arguments, scope, ctx, command.Name);
                    object target = ResolveUndotted(command.Name, scope, ctx, command);
                    object value;
                    if (target is CommandDefinition { AsyncHandler: { } handler } definition)
                    {
                        var call = BindRequestCommand(definition, args, named, scope, ctx.Module, site);
                        value = await handler(call);
                        Ownership.AfterCall(call);
                    }
                    else value = CallResolved(target, command.Name, args, named, scope, ctx, command, site);
                    if (member != null)
                    {
                        at = member;
                        value = value is ScriptMap.DeferredMap snapshot ? snapshot.ReadField(member.Name) : ReadMember(member, value, scope, ctx);
                    }
                    return new RequestResult(null, Returned: true, Value: value);
                }
                catch (Exception ex) when (RequestError(ex, at, ctx, out var wrapped)) { throw wrapped; }
            }
        }

        // A straight-line body can suspend at a command, including a command underneath
        // indexing, field access or another call. Declarations and loops stay in FastBlocks.
        private RequestPlan CompileRequest(IReadOnlyList<MarkupNode> nodes, Module module)
        {
            var steps = new List<RequestStep>();
            var synchronous = new List<MarkupNode>();
            string tail = null;
            void Flush()
            {
                if (synchronous.Count == 0) return;
                var fast = module.Fast ??= new FastBlocks(this, module);
                // A later continuation may read every local, so keep them in the request scope.
                var block = fast.Get(synchronous.ToArray(), scratch: false);
                steps.Add(scope => ValueTask.FromResult(new RequestResult(block.Run(scope))));
                synchronous.Clear();
            }
            foreach (MarkupNode node in nodes)
            {
                if (node is not MarkupElement element) continue;
                tail = null;
                if (module.DefinitionOf(element)?.Package is not CorePackage || element.Name is not ("return" or "do" or "if" or "elif" or "else"))
                    return null;
                bool returns = element.Name == "return";
                DecodedText text = returns ? element.GetAttribute("value")?.Value : element.Name == "do" ? ContentOf(module, element) : null;
                if (text != null && (!returns || FastBlocks.PlainReturn(element)))
                {
                    var parsed = GetParse(module, text, returns ? ParseMode.Expression : ParseMode.Statements);
                    if (parsed.Nodes.Count == 1)
                    {
                        var ctx = new EvalContext(module, text);
                        var assignment = parsed.Nodes[0] as AssignmentNode;
                        if ((assignment == null || assignment is { Operator: "=", Target: VariableNode or IdentifierNode })
                            && CompileOperand(assignment?.Value ?? parsed.Nodes[0], ctx) is { } value)
                        {
                            Flush();
                            if (returns && parsed.Nodes[0] is CallNode { Callee: VariableNode callee })
                                tail = callee.Name;
                            steps.Add(scope => RunStep(scope, module, element, value, assignment, ctx));
                            continue;
                        }
                    }
                }
                synchronous.Add(element);
            }
            Flush();
            return steps.Count == 0 ? null : new RequestPlan(steps.ToArray(), Options, tail);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<RequestResult> RunStep(Scope scope, Module module, MarkupElement e,
            RequestOperand<Scope> operand, AssignmentNode assignment, EvalContext context)
        {
            try
            {
                Step();
                bool declare = assignment != null && module.IsCode && !scope.Has(assignment.Name);
                // The command and its reads resume directly in the statement.
                // Only nested values need a separate continuation.
                Step();
                ExprNode at = operand.Node;
                object value;
                try
                {
                    if (operand.Forward != null && operand.Forward.TryResolve(scope, out var forward, out var argument))
                    {
                        // Both local reads are plain. Keep their step checks and
                        // the logical depth of next inside this continuation.
                        Step();
                        Step();
                        EnterRequestCall();
                        value = await forward.ForwardAsync(argument);
                        Ownership.Share(argument);
                    }
                    else value = await operand.Start(this, scope, ref at);
                    value = operand.Finish(scope, value, ref at);
                }
                catch (Exception ex) when (RequestError(ex, at, context, out var wrapped)) { throw wrapped; }
                if (e.Name == "return") return new RequestResult(null, Returned: true, Value: value);
                if (assignment != null) AssignValue(assignment, value, scope, context, declare);
                return default;
            }
            catch (KScriptException ex) when (!Settled(ex)) { throw Located(ex, module, e.Span.Start); }
            catch (OperationCanceledException) when (Options.Cancellation.IsCancellationRequested)
            {
                throw Located(new KScriptException("The script was stopped.", ErrorTypes.Cancelled), module, e.Span.Start);
            }
            catch (Exception ex) when (ex is not (ControlSignal or KScriptException) && Wrap(ex) is KScriptException wrapped)
            {
                throw Located(wrapped, module, e.Span.Start);
            }
        }

        // Indexing, member reads and ordinary method calls are synchronous once the
        // receiver is available. Run the whole chain in its receiver's continuation.
        private readonly record struct RequestRead<T>(ExprNode Node, Func<T, object, object> Apply);

        private sealed record RequestOperand<T>(ExprNode Node, RequestValue<T> Body, RequestRead<T>[] Reads = null)
        {
            internal readonly ForwardCall Forward = Reads == null && Node is CallNode
                { Callee: VariableNode callee, Arguments: [{ Value: VariableNode argument }] }
                ? new ForwardCall(callee.Name, argument.Name) : null;

            internal ValueTask<object> Start(Interpreter interpreter, T input, ref ExprNode at)
            {
                // Count outer reads first, keeping the location of each step-limit check.
                if (Reads != null)
                {
                    foreach (var read in Reads)
                    {
                        at = read.Node;
                        interpreter.Step();
                    }
                    at = Node;
                }
                return Body(input);
            }

            internal object Finish(T input, object value, ref ExprNode at)
            {
                if (Reads != null)
                    for (int i = Reads.Length - 1; i >= 0; i--)
                    {
                        at = Reads[i].Node;
                        value = Reads[i].Apply(input, value);
                    }
                return value;
            }
        }

        private sealed class ForwardCall(string callee, string parameter)
        {
            private int argumentSlot, functionSlot;

            internal bool TryResolve(Scope scope, out IRequestForward forward, out object argument)
            {
                forward = null;
                if (!scope.TryGetOwnPlain(parameter, ref argumentSlot, out argument) || argument is not ScriptMap
                    || !scope.TryGetOwnPlain(callee, ref functionSlot, out object target)
                    || target is not IRequestForward handler) return false;
                forward = handler;
                return true;
            }
        }

        private RequestValue<Scope> CompileValue(ExprNode node, EvalContext ctx)
            => CompileOperand(node, ctx) is { } operand ? GuardRequestValue(operand, ctx) : null;

        private RequestOperand<Scope> CompileOperand(ExprNode node, EvalContext ctx)
        {
            List<ExprNode> reads = null;
            RequestValue<Scope> body;
            while (true)
            {
                if (node is MethodCallNode { Name: "map", Arguments: [{ Name: null, Flag: false,
                    Value: LambdaNode { DotName: null } lambda }] } map && lambda.Parameters.Count is 1 or 2
                    && lambda.Parameters.All(p => p.Type == null)
                    && lambda.Parameters.Select(p => p.Name).Distinct().Count() == lambda.Parameters.Count
                    && CompileValue(lambda.Body, ctx) is RequestValue<Scope> callback)
                    body = CompileMap(map, lambda, callback, ctx);
                else if (node is CallNode { Callee: VariableNode, Arguments: [{ Name: null, Flag: false, Value: VariableNode }] } call)
                    body = scope => InvokeRequestCall(call, scope, ctx);
                else if (node is CommandCallNode { ArgumentList: not null } command)
                    body = CompileCommand(command, ctx, reads is { Count: > 0 } && reads[^1] is IndexNode
                        { Index: LiteralNode { Kind: LiteralKind.Number, Value: "0", FenceTag: null } });
                else
                {
                    ExprNode target = node switch
                    {
                        IndexNode index => index.Target,
                        MemberNode member => member.Target,
                        MethodCallNode method when !IsPlace(method.Target) => method.Target,
                        _ => null
                    };
                    if (target == null) return null;
                    (reads ??= []).Add(node);
                    node = target;
                    continue;
                }
                break;
            }
            return body == null ? null : new RequestOperand<Scope>(node, body, reads?.Select(n => CompileRead(n, ctx)).ToArray());
        }

        private RequestRead<Scope> CompileRead(ExprNode node, EvalContext ctx)
        {
            if (node is IndexNode index)
            {
                var keyOf = RequestExpression(index.Index, ctx);
                return new(index, (scope, target) =>
                {
                    object key = keyOf(new FastBlocks.Env(scope, null));
                    if (target is CallSite.FirstItem first) return first.Value;
                    if (key is string field) GuardPrivate(target, field, method: false, scope, index, ctx);
                    return GetIndex(target, key, index, ctx);
                });
            }
            if (node is MemberNode member)
                return new(member, (scope, target) => ReadMember(member, target, scope, ctx));
            var method = (MethodCallNode)node;
            return new(method, (scope, target) =>
            {
                if (target == null && method.NullSafe) return null;
                var (args, named) = EvaluateArguments(method.Arguments, scope, ctx, method.Name);
                return InvokeMethod(target, method.Name, args, named, scope, ctx, method);
            });
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<object> InvokeRequestCall(CallNode call, Scope scope, EvalContext ctx)
        {
            // CompileOperand accepts only a single positional variable here.
            // Preserve the language's argument-before-callee evaluation order.
            object argument = ArgumentValue(call.Arguments[0], null, scope, ctx, afterNamed: false);
            object callee = Evaluate(call.Callee, scope, ctx);
            if (callee is IRequestForward forward)
            {
                EnterRequestCall();
                object result = await forward.ForwardAsync(argument);
                Ownership.Share(argument);
                return result;
            }
            List<object> args = [argument];
            ScriptMap named = null;
            if (callee is NativeFunction { AsyncHandler: { } handler } fn)
            {
                EnterRequestCall();
                var context = new CallContext(this, fn.Name, args, named, scope, ctx.Module);
                object result = await handler(context);
                Ownership.AfterCall(context);
                return result;
            }
            return CallResolved(callee, SourceOf(call.Callee, ctx), args, named, scope, ctx, call.Callee);
        }

        private RequestValue<T> GuardRequestValue<T>(RequestOperand<T> operand, EvalContext ctx)
        {
            return Run;

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<object> Run(T input)
            {
                Step();
                ExprNode at = operand.Node;
                try
                {
                    object value = await operand.Start(this, input, ref at);
                    return operand.Finish(input, value, ref at);
                }
                catch (Exception ex) when (RequestError(ex, at, ctx, out var wrapped)) { throw wrapped; }
            }
        }

        private static bool RequestError(Exception ex, ExprNode at, EvalContext ctx, out KScriptException wrapped)
        {
            CallChain.Passing(ex, at, ctx);
            wrapped = null;
            if (ex is KScriptException error)
            {
                if (error.Offset == null && !error.HasLocation)
                {
                    error.Offset = ctx.ToSource(PointAt(at, error, ctx.Origin?.Value));
                    error.OffsetModule = ctx.Module;
                }
                return false;
            }
            if (ex is ControlSignal or OperationCanceledException || Wrap(ex) is not KScriptException found) return false;
            wrapped = InternalErrors.Naming(found, at);
            wrapped.Offset = ctx.ToSource(PointAt(at, null, ctx.Origin?.Value));
            wrapped.OffsetModule = ctx.Module;
            return true;
        }

        private FastBlocks.Expr RequestExpression(ExprNode node, EvalContext ctx) =>
            (ctx.Module.Fast ??= new FastBlocks(this, ctx.Module)).RequestExpression(node, ctx);

        private RequestValue<Scope> CompileMap(MethodCallNode map, LambdaNode node, RequestValue<Scope> callback, EvalContext ctx)
        {
            RequestValue<Scope> receiver = CompileValue(map.Target, ctx);
            var source = receiver == null ? RequestExpression(map.Target, ctx) : null;
            // @f and $item have separate namespaces. Only a plain script function can
            // skip the lambda scope, since a package command can inspect its caller.
            var forward = node.Parameters.Count == 1 && node.Body is CommandCallNode
                { Arguments: [{ Name: null, Flag: false, Value: VariableNode variable }] } command
                && variable.Name == node.Parameters[0].Name && !command.Name.Contains('.') ? command : null;
            var invoke = forward == null ? null : GuardRequestValue<(UserFunction Function, object[] Args)>(
                new(forward, call => CallPlainAsync(call.Function, call.Args, borrowSingle: true)), ctx);
            return Run;

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<object> Run(Scope scope)
            {
                object target = receiver == null ? source(new FastBlocks.Env(scope, null)) : await receiver(scope);
                if (target == null && map.NullSafe) return null;
                var (args, named) = EvaluateArguments(map.Arguments, scope, ctx, map.Name);
                if (target is not List<object> items || Extensions.TryFind(target, map.Name, ctx.Module, out _)
                    || !TryFindMethod(target, map.Name, ctx.Module, out var definition)
                    || definition is not { Package: CorePackage, Receiver: "list" }
                    || args[0] is not Lambda lambda)
                    return InvokeMethod(target, map.Name, args, named, scope, ctx, map);

                var call = new CallContext(this, map.Name, args, named, scope, ctx.Module, isMethod: true) { Target = target };
                var mapped = new List<object>(items.Count);
                var names = lambda.Shape.Names;
                var seen = forward == null || items.Count == 0 ? null : lambda.Closure.SeeFunction(forward.Name);
                // Only this map invocation borrows the buffer, sequentially.
                // A callee stores its checked value in its own scope before awaiting.
                object[] scratch = seen == null ? null : new object[1];
                for (int i = 0; i < items.Count; i++)
                {
                    object item = items[i];
                    if (!Lambda.PlainRun.Takes(item))
                    {
                        mapped.Add(CorePackage.Apply(call, lambda, item, i));
                        continue;
                    }
                    object shared = Ownership.Share(item);
                    try
                    {
                        // Recheck after each await. A synchronous fallback can retain
                        // its argument array, so only a request plan may borrow it.
                        if (scratch != null) scratch[0] = shared;
                        if (seen != null && item is not IDeclaredType
                            && lambda.Closure.SeenFunction(forward.Name, seen) is UserFunction fn
                            && fn.TakesPlain(scratch))
                            mapped.Add(Ownership.Share(await invoke((fn, scratch))));
                        else
                        {
                            object[] values = names.Length == 1 ? [shared] : [shared, Boxes.Of((double)i)];
                            Scope local = lambda.Closure.Child();
                            local.DeclareFresh(names, values);
                            mapped.Add(Ownership.Share(await callback(local)));
                        }
                    }
                    catch (Exception ex) when (CallChain.Leaving(ex, lambda)) { throw; }
                }
                Ownership.AfterMethod(target, call, mapped);
                return mapped;
            }
        }

        private CallContext BindRequestCommand(CommandDefinition definition, IReadOnlyList<object> args,
            ScriptMap named, Scope scope, Module module, CallSite site)
        {
            var call = ArgumentBinder.Bind(definition.Info, new CallContext(this, definition.Name, args, named, scope, module) { Site = site });
            call.Site = site;
            CallableInfoCheck(definition.Info, call);
            return call;
        }

        private RequestValue<Scope> CompileCommand(CommandCallNode command, EvalContext ctx, bool readsFirst)
        {
            string name = command.Name;
            var site = new CallSite(command, command.Arguments, ctx) { ReadsFirst = readsFirst };
            var nested = command.Arguments.Select(a => CompileValue(a.Value, ctx)).ToArray();
            ctx.Module.Commands.TryGetValue(name, out CommandDefinition builtin);
            if (builtin != null && builtin.AsyncHandler == null && nested.All(v => v == null)) return null;
            // Bind only unambiguous arguments here. Bare words, flags, named
            // arguments and other contextual values still use the language binder.
            var plain = nested.All(v => v == null) && command.Arguments.All(a => a.Name == null && !a.Flag
                && a.Value is VariableNode or LiteralNode) ? command.Arguments.Select(a =>
                    TextAsWritten(a.Value, name) is string raw ? (FastBlocks.Expr)(_ => raw) : RequestExpression(a.Value, ctx)).ToArray() : null;
            Scope.FunctionSeen seen = null;
            if (plain is { Length: 1 } && TextAsWritten(command.Arguments[0].Value, name) is string text
                && builtin?.Package is IRequestSql sql && sql.HandlesSql(builtin))
            {
                var handler = builtin.AsyncHandler;
                IReadOnlyList<object> arguments = Array.AsReadOnly<object>([text]);
                return scope =>
                {
                    if (!ReferenceEquals(handler, builtin.AsyncHandler) || scope.TryGetFunction(name, out _))
                        return Run(scope);
                    // @sql(text) has one immutable string and no named arguments.
                    // No ownership or binding work remains after the database wait.
                    var call = new CallContext(this, name, arguments, scope: scope, module: ctx.Module) { Site = site };
                    return handler(call);
                };
            }
            return Run;

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<object> Run(Scope scope)
            {
                List<object> args = null;
                ScriptMap named = null;
                object[] positional = null;
                if (plain != null)
                {
                    positional = plain.Length == 0 ? Array.Empty<object>() : new object[plain.Length];
                    var env = new FastBlocks.Env(scope, null);
                    for (int i = 0; i < plain.Length; i++) positional[i] = plain[i](env);
                }
                else
                {
                    args = new List<object>(nested.Length);
                    for (int i = 0; i < nested.Length; i++)
                    {
                        ArgumentNode a = command.Arguments[i];
                        object value = nested[i] == null ? ArgumentValue(a, name, scope, ctx, named != null) : await nested[i](scope);
                        AddArgument(a, value, args, ref named, ctx);
                    }
                }

                // A local function always wins over a package command. Validate the saved
                // function's scope and version before reusing it on another request.
                object target = seen == null ? null : scope.SeenFunction(name, seen);
                if (target == null)
                {
                    target = builtin != null
                        ? scope.TryGetFunction(name, out object local) ? local : builtin
                        : ResolveCallable(name, scope, ctx, command);
                    if (target is UserFunction && !name.Contains('.')) seen = scope.SeeFunction(name);
                }
                if (target is CommandDefinition { AsyncHandler: { } handler } definition)
                {
                    var call = BindRequestCommand(definition, (IReadOnlyList<object>)positional ?? args, named, scope, ctx.Module, site);
                    object result = await handler(call);
                    Ownership.AfterCall(call);
                    return result;
                }
                if (named == null && target is UserFunction fn)
                {
                    object[] values = positional ?? args.ToArray();
                    if (fn.CanCallPlain(values)) return await CallPlainAsync(fn, values);
                }
                return CallResolved(target, name, args ?? new List<object>(positional), named, scope, ctx, command, site);
            }
        }

        internal ValueTask<object> CallPlainAsync(UserFunction fn, object[] args) => CallPlainAsync(fn, args, borrowSingle: false);

        private ValueTask<object> CallPlainAsync(UserFunction fn, object[] args, bool borrowSingle)
        {
            if (fn.AsyncPlan(this, args) is not RequestPlan plan)
                return ValueTask.FromResult(CallPlain(fn, borrowSingle ? [args[0]] : args));
            return fn.RunRequest(this, args, plan, borrowSingle);
        }

        internal void EnterRequestCall()
        {
            // A continuation may resume on another worker thread. Give the logical call
            // its own depth, visible also to synchronous calls it makes after an await.
            int depth = Depth().Value + 1;
            if (depth > Options.MaxCallDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new KScriptException($"Too much recursion: more than {Math.Min(depth - 1, Options.MaxCallDepth)} function calls inside each other.", ErrorTypes.Limit);
            (requestDepth ??= new()).Value = new CallDepth { Value = depth };
        }
    }

    public sealed partial class UserFunction
    {
        internal bool CanCallPlain(object[] args)
        {
            if (shared.parameterPlan == null || shared.parameterPlan.TypesVersion != Metadata.NativeTypes.Version)
                shared.parameterPlan = PlanParameters();
            return TakesPlain(args);
        }

        // Only a single, final use of the continuation may suspend. Code that
        // stores, passes or invokes it earlier stays on the synchronous pipeline.
        private bool? tailOnly;
        internal Interpreter.RequestPlan NextPlan(Interpreter interpreter, object[] args)
        {
            if (Parameters.Count != 2 || !CanCallPlain(args) || AsyncPlan(interpreter, args) is not { TailParameter: string name } plan
                || name != Parameters[1].Name || !Module.IsCode) return null;
            tailOnly ??= !body.OfType<MarkupElement>().SkipLast(1).Any(e =>
                Module.Source.Text.AsSpan(e.Span.Start, e.Span.Length).Contains(name, StringComparison.OrdinalIgnoreCase));
            return tailOnly.Value ? plan : null;
        }

        // Expression-bodied functions can share an empty statement list. Cache
        // the plan on the function so each retains its own expression and origin.
        private Interpreter.RequestPlan expressionPlan;
        internal Interpreter.RequestPlan AsyncPlan(Interpreter interpreter, object[] args)
        {
            if (catches.Length != 0 || TypeCatches is { Count: > 0 }
                || !(Parameters.Count == 0 && args.Length == 0 || shared.parameterPlan?.Names is string[] names && args.Length == names.Length))
                return null;
            if (ValueExpression == null) return interpreter.PlanFor(body, Module);
            if (!interpreter.CanPlanRequest(Module)) return null;
            return expressionPlan ??= interpreter.PlanExpression(ValueExpression, ValueContext);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<object> RunRequest(Interpreter interpreter, object[] args, Interpreter.RequestPlan plan, bool borrowSingle = false)
        {
            interpreter.EnterRequestCall();
            Dependencies.DependencyTrace.Reached(Module, Element.Span.Start);
            Scope scope = Closure.Child();
            try
            {
                Ownership.ShareItems(args);
                ParameterPlan parameters = shared.parameterPlan;
                CheckPlain(interpreter, args, parameters);
                if (borrowSingle) scope.DeclareFreshSingle(parameters.Names, args[0]);
                else if (args.Length > 0) scope.DeclareFresh(parameters.Names, args);
                var result = await plan.RunBody(scope);
                if (result.Signal is { } signal && signal is not ReturnSignal) throw signal;
                return Ownership.Share(CheckReturn(result.Returned ? result.Value : (result.Signal as ReturnSignal)?.Value, scope));
            }
            catch (ReturnSignal r) { return CheckReturn(r.Value, scope); }
            catch (ControlSignal signal) when (signal is BreakSignal or ContinueSignal) { throw Interpreter.OutsideLoop(signal, Module); }
            catch (Exception ex) when (CallChain.Leaving(ex, this)) { throw; }
        }
    }
}
