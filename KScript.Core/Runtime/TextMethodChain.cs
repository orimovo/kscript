using System.Text;
using KScript.Syntax;

namespace KScript.Runtime;

// These string consumers can read their immediate input without allocating a transformed string.
internal static class TextMethodChain
{
    internal static VariableNode Source(MethodCallNode use, out string transform, out string argument)
    {
        transform = argument = null;
        if (use.NullSafe || use.Target is not MethodCallNode { NullSafe: false, Arguments.Count: 0, Target: VariableNode variable } source
            || use.Arguments is not [{ Name: null, Flag: false, Value: LiteralNode { Kind: LiteralKind.String, FenceTag: null, Template: null } literal }])
            return null;
        if (variable.Name.Length == 0 || char.IsDigit(variable.Name[0]) || variable.Name == "this") return null;
        if (!(use.Name == "split" && source.Name == "trim" || use.Name == "contains" && source.Name is "upper" or "lower")) return null;
        transform = source.Name;
        argument = literal.Value;
        return variable;
    }

    internal static bool TryApply(Interpreter interpreter, Module module, string transform, string argument, object held, int steps, out object result)
    {
        result = null;
        if (interpreter.Options.Debugger != null || Timing.Timings.Recorder != null || steps >= interpreter.stepStop - interpreter.steps) return false;
        string text = held is ScopeVariables.OwnedText built ? built.Value : held as string;
        if (text == null || text.Length < 256) return false;
        bool split = transform == "trim";
        if (!Core(transform) || !Core(split ? "split" : "contains")) return false;
        if (split) result = CorePackage.SplitItems(text, argument, trim: true);
        else
        {
            // ASCII has the same one-to-one mapping with invariant casing on every platform.
            // Other text uses the method's ordinary Unicode casing, including its context rules.
            if (!Ascii.IsValid(text)) return false;
            bool upper = transform == "upper";
            bool cased = Ascii.IsValid(argument) && argument.AsSpan().IndexOfAnyInRange(upper ? 'a' : 'A', upper ? 'z' : 'Z') < 0;
            result = cased && text.Contains(argument, StringComparison.OrdinalIgnoreCase);
        }
        interpreter.steps += steps;
        return true;

        bool Core(string name)
        {
            MethodDefinition found = interpreter.PlainMethod("x", name, module);
            return found?.Package is CorePackage && found.Receiver == "string" && interpreter.PlainMethod("1", name, module) == found;
        }
    }
}
