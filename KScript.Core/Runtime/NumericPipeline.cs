using System.Globalization;
using KScript.Syntax;

namespace KScript.Runtime;

// Fuse a numeric filter and map into their immediate consumer. Ordinary lists still
// observe errors in the tail. An explicit lazy chain qualifies only for a full sum.
internal static class NumericPipeline
{
    internal static VariableNode Source(MethodCallNode use)
    {
        if (use.NullSafe || use.ArgumentList == null) return null;
        if (use.Name == "take")
        {
            if (use.Arguments is not [{ Name: null, Flag: false, Value: LiteralNode { Kind: LiteralKind.Number, FenceTag: null } }])
                return null;
        }
        else if (use.Name is not ("first" or "sum") || use.Arguments.Count != 0) return null;

        if (use.Target is not MethodCallNode { Name: "filter" or "map" } last || !Unary(last)) return null;
        ExprNode source = last.Target;
        if (last.Name == "map" && source is MethodCallNode { Name: "filter" } filter && Unary(filter))
            source = filter.Target;
        if (use.Name == "sum" && source is MethodCallNode { Name: "lazy", NullSafe: false, ArgumentList: not null, Arguments.Count: 0 } lazy)
            source = lazy.Target;
        return source is VariableNode variable && variable.Name.Length > 0 && !char.IsDigit(variable.Name[0])
            && variable.Name != "this" ? variable : null;

        static bool Unary(MethodCallNode method) => !method.NullSafe && method.Arguments is
            [{ Name: null, Flag: false, Value: LambdaNode { ItemShorthand: false, IsBlock: false, Parameters: [{ Type: null }] } }];
    }

    // As in NumericList, plain numbers never add a native receiver method.
    private static readonly List<object> NumberSample = new() { 0d };

    internal static bool TryApply(Interpreter interpreter, EvalContext ctx, MethodCallNode use, object held, bool compiled, out object result)
    {
        result = null;
        var last = (MethodCallNode)use.Target;
        var map = last.Name == "map" ? last : null;
        var filter = map == null ? last : last.Target is MethodCallNode { Name: "filter" } stage ? stage : null;
        bool lazy = (filter ?? map).Target is MethodCallNode;
        // Compiled calls charge for lambda literals only. The interpreter also charges for
        // every receiver expression and (for take) the numeric literal.
        int callbacks = map != null && filter != null ? 2 : 1;
        int steps = compiled ? callbacks : 2 * callbacks + 1 + use.Arguments.Count + (lazy ? 1 : 0);
        if (interpreter.Options.Debugger != null || Timing.Timings.Recorder != null || Interpreter.HasExtensions(ctx.Module)
            || steps >= interpreter.stepStop - interpreter.steps) return false;

        var packed = (held as ScopeVariables.OwnedList)?.Numbers;
        var list = held is ScopeVariables.OwnedList { Numbers: null, Texts: null } owned ? owned.List : held as List<object>;
        if (packed == null && (list is not { Count: > 0 } || !Ownership.IsPlainList(list) || list[0] is not double)) return false;
        if (!CorePipeline(interpreter, ctx, lazy, filter, map, use)) return false;

        int take = 0;
        if (use.Name == "take" && !int.TryParse(((LiteralNode)use.Arguments[0].Value).Value,
            NumberStyles.None, CultureInfo.InvariantCulture, out take)) return false;

        return ApplyCallbacks(interpreter, ctx, filter, map, use, packed, list, take, callbacks, steps, lazy, out result);
    }

    private static bool CorePipeline(Interpreter interpreter, EvalContext ctx, bool lazy, MethodCallNode filter, MethodCallNode map,
        MethodCallNode use)
    {
        if (lazy && interpreter.PlainMethod(NumberSample, "lazy", ctx.Module) is not { Package: CorePackage, Receiver: "list" }) return false;
        if ((filter != null && !Core("filter")) || (map != null && !Core("map")) || !Core(use.Name)) return false;
        return true;

        bool Core(string name) => lazy ? interpreter.CoreSequenceMethod(name, ctx.Module)
            : interpreter.PlainMethod(NumberSample, name, ctx.Module) is { Package: CorePackage, Receiver: "list" };
    }

    private static bool ApplyCallbacks(Interpreter interpreter, EvalContext ctx, MethodCallNode filter, MethodCallNode map,
        MethodCallNode use, NumericList packed, List<object> list, int take, int callbacks, int steps, bool lazy, out object result)
    {
        result = null;
        var predicate = filter?.Arguments[0].Value as LambdaNode;
        var selector = map?.Arguments[0].Value as LambdaNode;
        var test = predicate == null ? null : interpreter.CompiledLambda(predicate, ctx);
        var transform = selector == null ? null : interpreter.CompiledLambda(selector, ctx);
        if (predicate != null && test is not { ParameterOnly: true, Test: not null }) return false;
        if (selector != null && transform is not { ParameterOnly: true, Number: not null }) return false;

        int count = packed?.Count ?? list.Count;
        // Lazy transforms charge one step per item reaching each stage. Only commit those
        // steps on success. Near the limit the ordinary path places the error at its call site.
        long maximum = (long)count * callbacks + steps;
        if (lazy && (maximum > int.MaxValue || interpreter.Options.MaxSteps is long limit && maximum > limit - interpreter.steps)) return false;
        if (!Accumulate(interpreter, use.Name, packed, list, take, count, lazy, predicate, selector, test, transform, out result, out int mapped)) return false;
        if (lazy) interpreter.Step(steps + count + (callbacks == 2 ? mapped : 0));
        else interpreter.steps += steps;
        return true;
    }

    private static bool Accumulate(Interpreter interpreter, string method, NumericList packed, List<object> list, int take, int count,
        bool lazy, LambdaNode predicate, LambdaNode selector, FastBlocks.LambdaBody test, FastBlocks.LambdaBody transform, out object result, out int mapped)
    {
        result = null;
        mapped = 0;
        var taken = method == "take" ? new List<object>(Math.Min(take, Math.Min(count, 64))) : null;
        bool sum = method == "sum";
        double argument = 0, total = 0;
        object first = null;
        var env = new FastBlocks.NumberEnv { Args = new ReadOnlySpan<double>(in argument) };
        try
        {
            // Each input can visit two lazy stages. Bound the time between resource checks
            // without adding another branch to the ordinary list loop.
            for (int i = 0; i < count;)
            {
                int end = lazy && count - i > 512 ? i + 512 : count;
                for (; i < end; i++)
                {
                    if (!TryNumber(packed, list, i, out argument)) return false;
                    if (test != null && !test.Test.Eval(ref env)) continue;
                    mapped++;
                    double value = transform == null ? argument : transform.Number.Eval(ref env);
                    if (sum)
                    {
                        total += value;
                        if (!(Math.Abs(total) < WholeNumbers.SafeLimit)) return false;
                    }
                    else if (taken == null || taken.Count < take)
                    {
                        Collect(taken, ref first, transform, list, i, value);
                        // A comparison and a single +, - or * of ordinary numbers cannot throw.
                        // Still check the tail for other types, which may require coercion.
                        if (CanStop(taken, take, predicate, selector))
                        {
                            if (packed == null && !NumericTail(list, i + 1, count)) return false;
                            break;
                        }
                    }
                }
                if (i < end) break;
                if (i < count) interpreter.CheckResources();
            }
        }
        catch (FastBlocks.NumberBail)
        {
            // The two expressions only read their argument. Fallback can safely repeat them
            // in the original order for exact arithmetic, coercion and error locations.
            return false;
        }
        result = sum ? Boxes.Of(total) : taken ?? first;
        return true;
    }

    private static bool NumericTail(List<object> list, int start, int count)
    {
        for (int j = start; j < count; j++)
            if (list[j] is not double) return false;
        return true;
    }

    private static bool Total(LambdaNode fn) => fn == null || fn.Body is VariableNode or LiteralNode
        or BinaryNode { Operator: "+" or "-" or "*" or "<" or "<=" or ">" or ">=" or "==" or "!=",
            Left: VariableNode or LiteralNode, Right: VariableNode or LiteralNode };

    private static bool TryNumber(NumericList packed, List<object> list, int i, out double argument)
    {
        if (packed != null) argument = packed[i];
        else if (list[i] is double n) argument = n;
        else { argument = default; return false; }
        return true;
    }

    private static bool CanStop(List<object> taken, int take, LambdaNode predicate, LambdaNode selector)
    {
        return (taken == null || taken.Count == take) && Total(predicate) && Total(selector);
    }

    private static void Collect(List<object> taken, ref object first, FastBlocks.LambdaBody transform, List<object> list, int i, double value)
    {
        object item = transform == null && list != null ? list[i] : Boxes.Of(value);
        if (taken == null) first ??= item;
        else taken.Add(item);
    }
}
