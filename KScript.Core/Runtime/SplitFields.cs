namespace KScript.Runtime;

// The offsets are immutable. A rejoined prefix can still use them after the
// source list has been handed out, changed or replaced.
internal sealed class SplitFields(string text, int first, int second)
{
    internal static readonly List<object> Sample = [string.Empty];
    internal char Separator => text[first];
    internal ReadOnlySpan<char> Prefix => text.AsSpan(0, second);
    internal ReadOnlySpan<char> Tail => text.AsSpan(second + 1);
    internal List<object> Box() => [text[..first], text[(first + 1)..second], Tail.ToString()];

    internal static SplitFields TryCreate(string text, char separator)
    {
        int first = text.IndexOf(separator);
        if (first < 0) return null;
        int second = text.IndexOf(separator, first + 1);
        return second >= 0 && text.IndexOf(separator, second + 1) < 0
            ? new SplitFields(text, first, second) : null;
    }
}
