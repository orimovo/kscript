using System.Runtime.CompilerServices;
using System.Text.Json;

namespace KScript.Runtime
{
    public static partial class Values
    {
        /// <summary>The size from which the fast reader splits an array of rows between threads.</summary>
        internal const int ParallelJsonRowsFrom = 1024 * 1024;

        // Large, compact ASCII documents can be read from their string without transcoding it
        // or decoding every field name. The ordinary JSON reader handles all other documents.
        private ref struct PlainJsonReader(string text)
        {
            private readonly string source = text;
            private JsonRead read = new JsonRead(text.Length);
            private int at;
            private int smallStart, smallLength;
            private List<object> smallItems;
            private ScriptMap.ListLiteral smallField;

            public static bool TryRead(string text, out object result, int rowsFrom = ParallelJsonRowsFrom)
            {
                result = null;
                if (text == null || text.Length < 4096 || text[0] is not ('[' or '{')
                    || text.Contains('\\') || text.AsSpan().ContainsAnyExceptInRange(' ', '~')) return false;

                if (TryReadRows(text, rowsFrom, out List<object> rows) is bool finished)
                {
                    result = rows;
                    return finished;
                }
                var reader = new PlainJsonReader(text);
                try
                {
                    object value = reader.Value(0);
                    reader.SkipSpaces();
                    if (reader.at != text.Length) return false;
                    result = value;
                    return true;
                }
                catch (Exception ex) when (ex is NotPlain or JsonException or FormatException or InvalidOperationException)
                {
                    result = null;
                    return false;
                }
            }

            private static int readingRows;

            // Each piece must parse as a complete sequence of top-level array items. A proposed
            // boundary inside quoted text or a nested value fails that check and the serial reader takes over.
            private static bool? TryReadRows(string text, int rowsFrom, out List<object> rows)
            {
                rows = null;
                if (text.Length < rowsFrom || text[0] != '[' || text[^1] != ']' || text[1] is not ('{' or '[')) return null;
                int count = Math.Min(4, Environment.ProcessorCount);
                if (count < 2 || Interlocked.CompareExchange(ref readingRows, 1, 0) != 0) return null;
                try
                {
                    var starts = new int[count + 1];
                    starts[0] = 1;
                    starts[count] = text.Length;
                    string boundary = text[1] == '{' ? "},{" : "],[";
                    for (int i = 1; i < count; i++)
                    {
                        int near = (int)((long)text.Length * i / count);
                        int split = text.IndexOf(boundary, near, Math.Min(text.Length - near, 4096), StringComparison.Ordinal);
                        if (split < 0) return null;
                        starts[i] = split + 2;
                    }
                    var pieces = new List<object>[count];
                    Parallel.For(0, count, i =>
                    {
                        var part = new PlainJsonReader(text) { at = starts[i] };
                        var items = new List<object>();
                        try
                        {
                            do
                            {
                                items.Add(part.Value(1));
                            }
                            while (part.at < starts[i + 1] - 1 && part.Take(','));
                            if (part.at == starts[i + 1] - 1) pieces[i] = items;
                        }
                        catch (Exception ex) when (ex is NotPlain or JsonException or FormatException or InvalidOperationException or KScriptException)
                        {
                            // The serial reader checks the complete document and reports any error.
                        }
                    });
                    if (pieces.Any(piece => piece == null)) return false;
                    rows = new List<object>(pieces.Sum(piece => piece.Count));
                    foreach (List<object> piece in pieces) rows.AddRange(piece);
                    return true;
                }
                finally
                {
                    Volatile.Write(ref readingRows, 0);
                }
            }

            private sealed class NotPlain : Exception { }

            private void SkipSpaces()
            {
                while ((uint)at < (uint)source.Length && source[at] == ' ') at++;
            }

            private bool Take(char c)
            {
                if ((uint)at < (uint)source.Length && source[at] == ' ') SkipSpaces();
                if ((uint)at >= (uint)source.Length || source[at] != c) return false;
                at++;
                return true;
            }

            private object Value(int depth)
            {
                if ((uint)at < (uint)source.Length && source[at] == ' ') SkipSpaces();
                if ((uint)at >= (uint)source.Length) throw new NotPlain();
                char c = source[at++];
                switch (c)
                {
                    case '{' when depth < 64: return Object(depth);
                    case '[' when depth < 64: return Array(depth);
                    case '"': return String();
                    case 'n' when Rest("ull"): return null;
                    case 't' when Rest("rue"): return Boxes.True;
                    case 'f' when Rest("alse"): return Boxes.False;
                    default:
                        if (c == '-' || char.IsAsciiDigit(c)) return Number(c);
                        throw new NotPlain();
                }
            }

            private bool Rest(string suffix)
            {
                if (!source.AsSpan(at).StartsWith(suffix, StringComparison.Ordinal)) return false;
                at += suffix.Length;
                return true;
            }

            // The initial scan excluded escapes and control characters, so the next quote ends this value.
            private string String()
            {
                int begin = at;
                int end = source.IndexOf('"', begin);
                if (end < 0) throw new NotPlain();
                at = end + 1;
                ReadOnlySpan<char> chars = source.AsSpan(begin, end - begin);
                if (chars.IsEmpty) return string.Empty;
                if (chars.Length > 24) return chars.ToString();
                int slot = (chars.Length * 31 + chars[0] * 7 + chars[^1]) & (JsonNames - 1);
                string kept = read.Names[slot];
                if (chars.SequenceEqual(kept)) return kept;
                return read.Names[slot] = chars.ToString();
            }

            private object Number(char first)
            {
                int start = at - 1;
                bool negative = first == '-';
                if (negative)
                {
                    if ((uint)at >= (uint)source.Length || !char.IsAsciiDigit(source[at])) throw new NotPlain();
                    first = source[at++];
                }
                long number = first - '0';
                if (number != 0)
                {
                    int digits = 1;
                    while ((uint)at < (uint)source.Length && char.IsAsciiDigit(source[at]))
                    {
                        if (++digits > 15) return ReadOtherNumber(start);
                        number = number * 10 + (source[at++] - '0');
                    }
                }
                if ((uint)at < (uint)source.Length && source[at] is '.' or 'E' or 'e') return ReadOtherNumber(start);
                return Boxes.Of(negative ? -(double)number : number);
            }

            // Keep the existing reader's exact big-integer, fractional and exponential semantics.
            private object ReadOtherNumber(int start)
            {
                while ((uint)at < (uint)source.Length && source[at] is (>= '0' and <= '9') or '+' or '-' or '.' or 'e' or 'E') at++;
                int length = at - start;
                Span<byte> token = length <= 64 ? stackalloc byte[length] : new byte[length];
                System.Text.Ascii.FromUtf16(source.AsSpan(start, length), token, out _);
                var reader = new Utf8JsonReader(token);
                if (!reader.Read() || reader.TokenType != JsonTokenType.Number || reader.BytesConsumed != length) throw new NotPlain();
                return ReadJson(ref reader, ref read, 0);
            }

            private bool SameSmallArray(int start) =>
                smallItems != null && source.AsSpan(start).StartsWith(source.AsSpan(smallStart, smallLength), StringComparison.Ordinal);

            private List<object> Array(int depth)
            {
                // Repeated fields such as flags often contain the very same short array. Only
                // immutable scalars are shared; each occurrence still gets its own writable list.
                int start = at;
                if (SameSmallArray(at))
                {
                    at += smallLength;
                    return new List<object>(smallItems);
                }
                if (Take(']')) return new List<object>();
                var list = new List<object>(read.LastArrayDepth == depth ? read.LastArraySize : 4);
                do
                {
                    list.Add(Value(depth + 1));
                }
                while (Take(','));
                if (!Take(']')) throw new NotPlain();
                read.LastArrayDepth = depth;
                read.LastArraySize = Math.Min(4, list.Count);
                if (list.Count <= 8 && at - start <= 64 && list.TrueForAll(static v => v is not (ScriptMap or List<object>)))
                {
                    smallStart = start;
                    smallLength = at - start;
                    smallItems = list;
                    smallField = null;
                }
                return list;
            }

            private object FieldValue(int depth, ref bool listLiterals)
            {
                if (depth < 64 && (uint)at < (uint)source.Length && source[at] == '[' && SameSmallArray(at + 1))
                {
                    at += smallLength + 1;
                    listLiterals = true;
                    // The first list was returned to its caller. The template must own a separate copy.
                    return smallField ??= new ScriptMap.ListLiteral(new List<object>(smallItems));
                }
                return Value(depth);
            }

            private ScriptMap Object(int depth)
            {
                if (Take('}')) return new ScriptMap();
                string[] shape = depth < MaxShapeDepth ? read.Shapes[depth] : null;
                object[] values = shape == null ? null : new object[shape.Length];
                ScriptMap map = null;
                bool listLiterals = false;
                int n = 0;
                do
                {
                    if (!Take('"')) throw new NotPlain();
                    if (map == null && shape != null && n < shape.Length && TakeName(shape[n]))
                    {
                        values[n++] = FieldValue(depth + 1, ref listLiterals);
                    }
                    else
                    {
                        string name = String();
                        if (!Take(':')) throw new NotPlain();
                        map ??= Started(shape, values, n);
                        map[name] = Value(depth + 1);
                    }
                }
                while (Take(','));
                if (!Take('}')) throw new NotPlain();
                if (map == null && n == shape.Length) return ScriptMap.WithSharedNames(shape, values, listLiterals);
                map ??= Started(shape, values, n);
                if (depth < MaxShapeDepth && map.Count is > 0 and <= 32)
                {
                    var names = new string[map.Count];
                    for (int i = 0; i < names.Length; i++) names[i] = map.KeyAt(i);
                    read.Shapes[depth] = names;
                }
                return map;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private bool TakeName(string name)
            {
                int end = at + name.Length;
                if ((uint)end >= (uint)(source.Length - 1) || source[end] != '"' || source[end + 1] != ':'
                    || !source.AsSpan(at, name.Length).SequenceEqual(name)) return false;
                at = end + 2;
                return true;
            }
        }
    }
}
