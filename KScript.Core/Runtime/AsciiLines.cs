using System.Collections;
using System.Text;

namespace KScript.Runtime;

/// <summary>A file already read for a loop, with one string made per line only when the body needs it.</summary>
internal sealed class AsciiLines : IReadOnlyList<object>
{
    private readonly byte[] bytes;
    private int[] starts;

    internal AsciiLines(byte[] bytes)
    {
        this.bytes = bytes;
        ReadOnlySpan<byte> rest = bytes;
        if (rest.IsEmpty) return;
        Count = rest.Count((byte)'\n') + (rest[^1] is (byte)'\r' or (byte)'\n' ? 0 : 1);
        int cr;
        while ((cr = rest.IndexOf((byte)'\r')) >= 0)
        {
            rest = rest[(cr + 1)..];
            if (rest.IsEmpty || rest[0] != '\n') Count++;
        }
    }

    public int Count { get; }

    internal ReadOnlySpan<byte> Next(scoped ref int start)
    {
        ReadOnlySpan<byte> rest = bytes.AsSpan(start);
        int end = rest.IndexOfAny((byte)'\r', (byte)'\n');
        if (end < 0)
        {
            start = bytes.Length;
            return rest;
        }
        start += end + 1;
        if (rest[end] == '\r' && start < bytes.Length && bytes[start] == '\n') start++;
        return rest[..end];
    }

    internal string AtOffset(int at) => Encoding.ASCII.GetString(Next(ref at));

    public object this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            if (starts == null)
            {
                var offsets = new int[Count];
                for (int i = 0, at = 0; i < offsets.Length; i++)
                {
                    offsets[i] = at;
                    Next(ref at);
                }
                starts = offsets;
            }
            return AtOffset(starts[index]);
        }
    }

    public IEnumerator<object> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
