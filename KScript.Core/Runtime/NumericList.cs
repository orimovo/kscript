using KScript.Syntax;

namespace KScript.Runtime
{
    // An unshared variable can build ordinary numeric values without boxing each addition.
    // Any escape or mutation through the ordinary list API materializes the list once.
    internal sealed class NumericList(int capacity)
    {
        private double[] values = new double[capacity];
        internal double this[int index] => values[index];
        public int Count { get; private set; }
        public int Remaining => values.Length - Count;
        private bool typedEmpty;

        public void Add(double n) => values[Count++] = n;

        public void AddRange(double first, double every, int offset, int count)
        {
            Span<double> batch = values.AsSpan(Count, count);
            for (int j = 0; j < count; j++) batch[j] = first + (offset + j) * every;
            Count += count;
        }

        public void Repeat(double n, int count)
        {
            values.AsSpan(Count, count).Fill(n);
            Count += count;
        }

        public List<object> Box()
        {
            MemoryGuard.Before(32L * Count);
            var result = new List<object>(Count);
            for (int i = 0; i < Count; i++) result.Add(Boxes.Of(values[i]));
            if (typedEmpty && Count == 0) ListFilters.RememberEmptyType(result, "number");
            return result;
        }

        internal static VariableNode Source(MethodCallNode call, out int receivers, out int callbacks)
        {
            receivers = callbacks = 0;
            ExprNode source = call;
            while (source is MethodCallNode method)
            {
                if (method.ArgumentList == null) return null;
                receivers++;
                if (method.Name is "filter" or "reject" or "map")
                {
                    if (method.Arguments.Count != 1 || method.Arguments[0] is not { Name: null, Flag: false, Value: LambdaNode
                        { ItemShorthand: false, Parameters.Count: 1 } fn } || fn.Parameters[0].Type != null) return null;
                    callbacks++;
                }
                else if (!ReferenceEquals(call, method) || method.Arguments.Count != 0 || method.Name is not ("count" or "sum" or "min" or "max"))
                    return null;
                source = method.Target;
            }
            return source as VariableNode;
        }

        // A new variable owns the result until something asks for an ordinary list. A single
        // reduction can consume the packed values directly, and a second read still sees a snapshot.
        internal static bool TryStore(Interpreter interpreter, Scope scope, EvalContext ctx, ExprNode value, bool compiled, out object stored)
        {
            stored = null;
            return value is MethodCallNode { Name: "map" or "filter" or "reject" } call
                && Source(call, out int receivers, out int callbacks) is VariableNode source
                && scope.PeekNumbers(source.Name) is NumericList numbers
                && numbers.TryCall(interpreter, call, ctx, receivers, callbacks + (compiled ? 0 : receivers + 1), out stored, keepPacked: true);
        }

        private static readonly List<object> NumberSample = new() { 0d };

        internal bool TryCall(Interpreter interpreter, MethodCallNode call, EvalContext ctx, int length, int steps, out object result, bool keepPacked = false)
        {
            result = null;
            // Ordinary evaluation charges a step for each receiver expression and lambda literal. A compiled
            // call evaluates only its lambda arguments through the interpreter. A due check stays at its original
            // expression, including its location, timeout, cancellation and any partially evaluated chain.
            if (interpreter.Options.Debugger != null || Timing.Timings.Recorder != null || Interpreter.HasExtensions(ctx.Module)
                || steps >= interpreter.stepStop - interpreter.steps) return false;
            try
            {
                if (length == 1)
                {
                    if (!Apply(interpreter, call, ctx, out result)) return false;
                }
                else
                {
                    var chain = new MethodCallNode[length];
                    for (int i = length - 1; i >= 0; i--)
                    {
                        chain[i] = call;
                        call = call.Target as MethodCallNode;
                    }
                    result = this;
                    foreach (MethodCallNode method in chain)
                    {
                        if (result is not NumericList receiver || !receiver.Apply(interpreter, method, ctx, out result)) return false;
                    }
                }
                if (result is NumericList items) result = keepPacked ? new ScopeVariables.OwnedList(items) : items.Box();
                interpreter.steps += steps;
                return true;
            }
            catch (FastBlocks.NumberBail)
            {
                // Pure numeric expressions have no effects to repeat. The ordinary call supplies wide integers,
                // coercions and the exact expression location for errors.
                return false;
            }
        }

        private bool Apply(Interpreter interpreter, MethodCallNode call, EvalContext ctx, out object result)
        {
            result = null;
            // Numbers have no native-list receiver. Look up this module's actual handler before taking the shortcut.
            if (interpreter.PlainMethod(NumberSample, call.Name, ctx.Module) is not { Package: CorePackage, Receiver: "list" }) return false;
            if (call.Arguments.Count == 0)
            {
                switch (call.Name)
                {
                    case "count":
                        result = Boxes.Of((double)Count);
                        return true;
                    case "min":
                    case "max":
                        if (Count == 0) return true;
                        bool max = call.Name == "max";
                        double best = values[0];
                        for (int i = 1; i < Count; i++)
                        {
                            double n = values[i];
                            int order = n.CompareTo(best);
                            if (max ? order > 0 : order < 0) best = n;
                        }
                        result = Boxes.Of(best);
                        return true;
                    case "sum":
                        double sum = 0;
                        for (int i = 0; i < Count; i++)
                        {
                            sum += values[i];
                            if (!(Math.Abs(sum) < WholeNumbers.SafeLimit)) return false;
                        }
                        result = Boxes.Of(sum);
                        return true;
                }
            }
            var fn = (LambdaNode)call.Arguments[0].Value;
            if (interpreter.CompiledLambda(fn, ctx) is not { ParameterOnly: true } body) return false;
            bool map = call.Name == "map", keep = call.Name == "filter";
            if (map ? body.Number == null : body.Test == null) return false;
            if (map) MemoryGuard.Before((long)Count * sizeof(double));
            var next = new NumericList(map ? Count : 0);
            next.typedEmpty = !map && (Count != 0 || typedEmpty);
            double argument = 0;
            var env = new FastBlocks.NumberEnv { Args = new ReadOnlySpan<double>(in argument) };
            for (int i = 0; i < Count; i++)
            {
                argument = values[i];
                if (map) next.Add(body.Number.Eval(ref env));
                else if (body.Test.Eval(ref env) == keep)
                {
                    if (next.Remaining == 0)
                        Array.Resize(ref next.values, Math.Min(Count, Math.Max(4, next.Count * 2)));
                    next.Add(argument);
                }
            }
            result = next;
            return true;
        }
    }
}
