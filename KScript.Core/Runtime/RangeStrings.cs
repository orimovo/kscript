using KScript.Syntax;

namespace KScript.Runtime;

// An integer range interpolated into the same text each turn. Scripts that inspect the list get
// ordinary strings. Joining the range can instead write all the parts into their final destination.
internal sealed class RangeStrings(string[] parts, string prefix, int first, int step, int count)
{
    private static readonly List<object> Strings = [string.Empty];

    internal static bool Call(MethodCallNode call, out string literal, out string variable)
    {
        literal = ", ";
        variable = null;
        if (call.Name == "count") return call.Arguments.Count == 0;
        if (call.Name != "join") return false;
        if (call.Arguments.Count == 0) return true;
        if (call.Arguments is not [{ Name: null, Flag: false } arg]) return false;
        if (arg.Value is LiteralNode { Kind: LiteralKind.String, FenceTag: null, Template: null } text) literal = text.Value;
        else if (arg.Value is VariableNode v) variable = v.Name;
        else return false;
        return true;
    }

    internal bool TryCall(Interpreter interpreter, MethodCallNode call, EvalContext ctx, object separator, int steps, out object value)
    {
        value = null;
        if (separator is not string by || interpreter.Options.Debugger != null || Timing.Timings.Recorder != null
            || steps >= interpreter.stepStop - interpreter.steps
            || interpreter.PlainMethod(Strings, call.Name, ctx.Module) is not { Package: CorePackage, Receiver: "list" }) return false;
        if (call.Name == "count") value = Boxes.Of((double)(count + (prefix == null ? 0 : 1)));
        else if (!TryJoin(by, out value)) return false;
        interpreter.steps += steps;
        return true;
    }

    internal List<object> Box()
    {
        MemoryGuard.Before((long)count * IntPtr.Size);
        var result = new List<object>(count + (prefix == null ? 0 : 1));
        if (prefix != null) result.Add(prefix);
        Span<char> buffer = stackalloc char[128];
        int index = first;
        for (int i = 0; i < count; i++, index += step)
            result.Add(new string(buffer[..Format(parts, index, buffer)]));
        return result;
    }

    private bool TryJoin(string separator, out object result)
    {
        int repeats = 0, literals = 0;
        foreach (string part in parts)
            if (part == null) repeats++; else literals += part.Length;
        long digits = 0;
        for (int i = 0, index = first; i < count; i++, index += step)
            digits += Width(index);
        long length = (long)literals * count + repeats * digits + (prefix?.Length ?? 0)
            + (long)separator.Length * (count - (prefix == null ? 1 : 0));
        result = null;
        if (length > int.MaxValue) return false;
        MemoryGuard.Before(length * sizeof(char));
        result = string.Create((int)length, (rows: this, separator), static (span, state) => state.rows.Write(span, state.separator));
        return true;
    }

    private void Write(Span<char> output, string separator)
    {
        int at = 0;
        if (prefix != null) { prefix.CopyTo(output); at = prefix.Length; }
        for (int i = 0, index = first; i < count; i++, index += step)
        {
            if (i != 0 || prefix != null)
            {
                separator.CopyTo(output[at..]);
                at += separator.Length;
            }
            at += Format(parts, index, output[at..]);
        }
    }

    internal static int Format(string[] parts, int index, Span<char> buffer)
    {
        int length = 0, first = 0, digits = 0;
        foreach (string text in parts)
        {
            if (text != null)
            {
                text.CopyTo(buffer[length..]);
                length += text.Length;
            }
            else
            {
                if (digits == 0)
                {
                    first = length;
                    index.TryFormat(buffer[length..], out digits, default, System.Globalization.CultureInfo.InvariantCulture);
                }
                else buffer.Slice(first, digits).CopyTo(buffer[length..]);
                length += digits;
            }
        }
        return length;
    }

    private static int Width(int number)
    {
        uint n = (uint)(number < 0 ? -(long)number : number);
        int digits = 1;
        for (; n >= 10; n /= 10) digits++;
        return number < 0 ? digits + 1 : digits;
    }
}
