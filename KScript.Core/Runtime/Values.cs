using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;

namespace KScript.Runtime
{
    /// <summary>
    /// A value a package adds to the language, such as a file or an HTTP response. It has a type name (shown by
    /// <c>->type()</c>), fields read with <c>.name</c>, and methods called with <c>->name()</c>.
    /// </summary>
    public interface IKObject
    {
        string TypeName { get; }

        bool TryGetMember(string name, out object value);

        bool TryCallMethod(CallContext call, string name, out object result);

        /// <summary>The value as text, used by <c>{ }</c> and <c>echo</c>.</summary>
        string ToText();
    }

    /// <summary>
    /// KScript values are plain .NET objects: null, bool, double, string, DateTime, List&lt;object&gt; (lists),
    /// Dictionary&lt;string, object&gt; (maps), <see cref="ICallable"/> (functions) and <see cref="IKObject"/>
    /// (values a package adds). These helpers convert, compare and print them.
    /// </summary>
    public static partial class Values
    {
        /// <summary>Text parts as a list of items, made at its size (Cast and ToList grow it as they go).</summary>
        internal static List<object> ToItems(this string[] parts)
        {
            var items = new List<object>(parts.Length);
            foreach (string part in parts) items.Add(part);
            return items;
        }

        /// <summary>The underlying value for operations on the refinement's base type.</summary>
        public static object Unwrap(object value) => value is RefinedValue refined ? refined.Value : value;

        public static string TypeOf(object value) => Unwrap(value) switch
        {
            null => "null",
            bool => "bool",
            double => "number",
            System.Numerics.BigInteger => "number",
            string => "string",
            DateTime => "date",
            List<object> => "list",
            ScriptMap => "map",
            ICallable => "fn",
            IKObject o => o.TypeName,
            var other => other.GetType().Name,
        };

        /// <summary>Converts a value from .NET code (ints, arrays, dictionaries, JSON) into a KScript value.</summary>
        public static object From(object value)
        {
            switch (value)
            {
                case null: return null;
                case string or bool or double or DateTime or ICallable or IKObject or RefinedValue: return value;
                case System.Numerics.BigInteger big: return WholeNumbers.Settle(big);
                case int i: return (double)i;
                case long l: return Math.Abs((double)l) < WholeNumbers.SafeLimit ? (double)l : WholeNumbers.Settle(l);
                case float f: return (double)f;
                case decimal d: return (double)d;
                case short s: return (double)s;
                case byte b: return (double)b;
                case uint ui: return (double)ui;
                case ulong ul: return ul < (ulong)WholeNumbers.SafeLimit ? (double)ul : WholeNumbers.Settle(ul);
                case char c: return c.ToString();
                case DateTimeOffset dto: return dto.LocalDateTime;
                case TimeSpan ts: return ts.TotalSeconds;
                case JsonElement json: return FromJson(json);
                case ScriptMap map: return map;
                case List<object> list: return list;
                case IDictionary<string, string> smap: return smap.ToScriptMap(kv => kv.Key, kv => (object)kv.Value);
                case IDictionary<string, object> omap: return omap.ToScriptMap(kv => kv.Key, kv => From(kv.Value));
                case IDictionary dict:
                {
                    var map = new ScriptMap();
                    foreach (DictionaryEntry e in dict) map[Convert.ToString(e.Key, CultureInfo.InvariantCulture)] = From(e.Value);
                    return map;
                }
                case IEnumerable items: return items.Cast<object>().Select(From).ToList();
                default: return value.ToString();
            }
        }

        #region JSON

        /// <summary>
        /// Reads strict JSON (no comments or trailing commas) straight into lists and maps. False when the reader
        /// refuses it; the caller then asks a document, so the error is the document's.
        /// </summary>
        /// <summary>Whether <paramref name="text"/> is strict JSON (see <see cref="TryReadStrictJson"/>), read through with nothing made.</summary>
        internal static bool IsStrictJson(string text)
        {
            try
            {
                text ??= string.Empty;
                Span<byte> bytes = text.Length <= 256 ? stackalloc byte[768] : new byte[Encoding.UTF8.GetByteCount(text)];
                var reader = new Utf8JsonReader(bytes[..Encoding.UTF8.GetBytes(text, bytes)]);
                if (!reader.Read()) return false;
                reader.Skip();
                return !reader.Read();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                return false;
            }
        }

        internal static bool TryReadStrictJson(string text, out object value) =>
            PlainJsonReader.TryRead(text, out value) || TryReadOrdinaryStrictJson(text, out value);

        /// <summary>
        /// The fast reader for large plain documents on its own: false when it declines the text (see PlainJsonReader).
        /// <paramref name="rowsFrom"/> lets tests split a smaller array of rows between threads.
        /// </summary>
        internal static bool TryReadPlainJson(string text, out object value, int rowsFrom = ParallelJsonRowsFrom) =>
            PlainJsonReader.TryRead(text, out value, rowsFrom);

        /// <summary>Strict JSON through the ordinary reader alone, never the fast one, so tests can hold the two to the same answers.</summary>
        internal static bool TryReadOrdinaryStrictJson(string text, out object value)
        {
            value = null;
            try
            {
                text ??= string.Empty;
                Span<byte> bytes = text.Length <= 256 ? stackalloc byte[768] : new byte[Encoding.UTF8.GetByteCount(text)];
                var reader = new Utf8JsonReader(bytes[..Encoding.UTF8.GetBytes(text, bytes)]);
                if (!reader.Read()) return false;
                value = ReadJson(ref reader, text.Length);
                if (reader.Read()) return false;
                return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                value = null;
                return false;
            }
        }

        public static object ParseJson(string text)
        {
            text ??= string.Empty;
            if (PlainJsonReader.TryRead(text, out object plain)) return plain;
            Span<byte> bytes = text.Length <= 256 ? stackalloc byte[768] : new byte[Encoding.UTF8.GetByteCount(text)];
            if (TryReadJson(bytes[..Encoding.UTF8.GetBytes(text, bytes)], out object result)) return result;
            // Let the document parser decide borderline cases and supply the original error.
            try
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                return FromJson(doc.RootElement);
            }
            // A document holds a lone surrogate escape (such as "\ud800") until its text is asked for, which then fails.
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new KScriptException($"Not valid JSON: {ex.Message}", ErrorTypes.Json);
            }
        }

        // Input must already be valid UTF-8. The caller falls back to text on failure.
        internal static bool TryReadJson(ReadOnlySpan<byte> bytes, out object value)
        {
            try
            {
                // Checking for comments on every token is costly. Only a slash can start one.
                var options = new JsonReaderOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = bytes.Contains((byte)'/') ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow,
                };
                var reader = new Utf8JsonReader(bytes, options);
                reader.Read();
                value = ReadJson(ref reader, bytes.Length);
                // Nothing but comments may follow the value.
                reader.Read();
                return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                value = null;
                return false;
            }
        }

        /// <summary>The value the reader is at, as <see cref="FromJson"/> makes it from a document, leaving the reader at its end.</summary>
        // How many short strings a read keeps to give again (see JsonString): a power of two.
        private const int JsonNames = 64;

        /// <summary>
        /// The string the reader is at. A short one is kept and given again the next time the same text comes: JSON
        /// writes every record's keys again ("id", "name", ...), and often the same short values, so a list of records
        /// made a string for each key of each record. Strings never change, so sharing one is safe.
        /// </summary>
        private static string JsonString(ref Utf8JsonReader reader, string[] names)
        {
            if (names == null || reader.ValueIsEscaped || reader.HasValueSequence) return reader.GetString();
            ReadOnlySpan<byte> text = reader.ValueSpan;
            if (text.Length == 0) return string.Empty;
            if (text.Length > 24) return reader.GetString();
            int at = (text.Length * 31 + text[0] * 7 + text[^1]) & (JsonNames - 1);
            string kept = names[at];
            // Ascii.Equals is true only when both are the same ASCII text, so a name with other letters is never mistaken.
            if (kept != null && kept.Length == text.Length && System.Text.Ascii.Equals(text, kept)) return kept;
            string made = reader.GetString();
            names[at] = made;
            return made;
        }

        /// <summary>What one read keeps as it goes: the short strings it made (see JsonString), and the names of the last object at each depth (see ReadJson).</summary>
        private struct JsonRead(int length)
        {
            // Small request bodies rarely repeat names. A root object has no sibling
            // to reuse its shape, so allocate shape storage only for nested maps.
            public readonly string[] Names = length > 256 ? new string[JsonNames] : null;
            public string[][] Shapes = length > 256 ? new string[MaxShapeDepth][] : null;
            // A repeated short array (for example the tags on each record) can use exactly as many slots as its predecessor.
            public int LastArrayDepth = -1;
            public int LastArraySize;
        }

        // Objects nested deeper than this are read without looking for names shared with the one before.
        private const int MaxShapeDepth = 16;

        // JWT parts are strict JSON. Do not inherit the script reader's comments
        // or trailing comma options, and reject any data after the root object.
        internal static object ReadStrictObject(ReadOnlySpan<byte> bytes)
        {
            var reader = new Utf8JsonReader(bytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            object value = ReadJson(ref reader, bytes.Length);
            if (reader.Read()) throw new JsonException();
            return value;
        }

        private static object ReadJson(ref Utf8JsonReader reader, int length)
        {
            // Keep small JSON responses entirely free of heap-allocated parser state.
            var read = new JsonRead(length);
            return ReadJson(ref reader, ref read, 0);
        }

        private static object ReadJson(ref Utf8JsonReader reader, ref JsonRead read, int depth)
        {
            string[] names = read.Names;
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                {
                    // A list of records names the same keys in the same order in each one: while an object's names are
                    // the last one's at this depth, its values are kept by place and it shares the names array, as the
                    // maps a literal makes share theirs (see ScriptMap.WithSharedNames). A name out of turn reads the
                    // rest the usual way, as the indexer sets them, so a repeated name is still the last one's.
                    string[] shape = depth < MaxShapeDepth ? read.Shapes?[depth] : null;
                    object[] values = shape == null ? null : new object[shape.Length];
                    int n = 0;
                    ScriptMap map = null;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        string name = JsonString(ref reader, names);
                        reader.Read();
                        object value = ReadJson(ref reader, ref read, depth + 1);
                        if (map == null && values != null && n < shape.Length && string.Equals(shape[n], name))
                        {
                            values[n++] = value;
                            continue;
                        }
                        map ??= Started(shape, values, n);
                        map[name] = value;
                    }
                    if (map == null)
                    {
                        if (values != null && n == shape.Length) return ScriptMap.WithSharedNames(shape, values);
                        map = Started(shape, values, n);
                    }
                    // The names of this one, for the next object at this depth.
                    if (depth is > 0 and < MaxShapeDepth && map.Count is > 0 and <= 32)
                    {
                        var kept = new string[map.Count];
                        for (int i = 0; i < kept.Length; i++) kept[i] = map.KeyAt(i);
                        (read.Shapes ??= new string[MaxShapeDepth][])[depth] = kept;
                    }
                    return map;
                }
                case JsonTokenType.StartArray:
                {
                    if (!reader.Read() || reader.TokenType == JsonTokenType.EndArray) return new List<object>();
                    var list = new List<object>(read.LastArrayDepth == depth ? read.LastArraySize : 4);
                    do
                    {
                        list.Add(ReadJson(ref reader, ref read, depth + 1));
                    }
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray);
                    read.LastArrayDepth = depth;
                    read.LastArraySize = Math.Min(4, list.Count);
                    return list;
                }
                case JsonTokenType.Number:
                    // Fewer than 16 characters is never past the numbers a double keeps whole (see WholeNumbers.TryParseBig).
                    // The reader is over one array, so the value is always in ValueSpan.
                    if (reader.ValueSpan.Length >= 16 && WholeNumbers.TryParseBig(Encoding.UTF8.GetString(reader.ValueSpan), out object big))
                        return big;
                    // Most JSON numbers are small positive integers. Read their digits without
                    // setting up the floating-point parser. It still handles -0, fractions and exponents.
                    ReadOnlySpan<byte> digits = reader.ValueSpan;
                    if (digits.Length <= 9)
                    {
                        int number = 0;
                        foreach (byte digit in digits)
                        {
                            if ((uint)(digit - '0') > 9) return Boxes.Of(reader.GetDouble());
                            number = number * 10 + digit - '0';
                        }
                        return Boxes.Of(number);
                    }
                    return Boxes.Of(reader.GetDouble());
                case JsonTokenType.True:
                    return true;
                case JsonTokenType.False:
                    return false;
                case JsonTokenType.String:
                    return JsonString(ref reader, names);
                case JsonTokenType.Null:
                    return null;
                default:
                    throw new InvalidOperationException("Not a JSON value.");
            }
        }

        /// <summary>A map of the first <paramref name="count"/> names of <paramref name="shape"/> and their values.</summary>
        private static ScriptMap Started(string[] shape, object[] values, int count)
        {
            var map = new ScriptMap(Math.Max(count, 4));
            for (int i = 0; i < count; i++)
                map[shape[i]] = values[i] is ScriptMap.ListLiteral literal ? literal.Materialize() : values[i];
            return map;
        }

        public static object FromJson(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var map = new ScriptMap(e.GetPropertyCount());
                    foreach (var p in e.EnumerateObject()) map[p.Name] = FromJson(p.Value);
                    return map;
                case JsonValueKind.Array:
                {
                    var list = new List<object>(e.GetArrayLength());
                    foreach (JsonElement item in e.EnumerateArray()) list.Add(FromJson(item));
                    return list;
                }
                case JsonValueKind.Number:
                    return WholeNumbers.TryParseBig(e.GetRawText(), out object big) ? big : e.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.String:
                    return e.GetString();
                default:
                    return null;
            }
        }

        internal static string CompactListFragment(List<object> items) => PlainJson.TryWrite(items);

        public static string ToJson(object value, bool indented = false)
        {
            if (!indented && PlainJson.TryWrite(value) is string plain) return plain;
            using var stream = new MemoryStream();
            WriteJson(stream, value, indented);
            MemoryGuard.Before(stream.Length * sizeof(char));
            string json = Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
            // The writer ends lines the way the computer does. Line breaks inside strings are escaped, so every
            // carriage return here is layout: the text is the same on every computer without them.
            return indented ? json.Replace("\r\n", "\n") : json;
        }

        /// <summary>
        /// JSON written straight into text for the usual values (maps, lists, plain ASCII text, whole numbers, true,
        /// false and null), which is most of what an API answers: Utf8JsonWriter and its stream cost far more than the
        /// text for a small value. Anything else (text that needs escaping, a fraction, a date) gives null, and the
        /// writer below does the whole value, so the two never differ.
        /// </summary>
        private static class PlainJson
        {
            [ThreadStatic]
            private static char[] cached;

            // The most a value is written in one go, in an array grown as needed. A longer one is measured first and written
            // straight into a string of its length (see Long): growing an array for megabytes of JSON made one large array
            // after another, and each could set off a collection of the whole heap, the value being written included.
            private const int GrownUpTo = 64 * 1024;

            public static string TryWrite(object value)
            {
                char[] start = cached ?? new char[256];
                cached = null;
                var text = new Chars(start);
                string json;
                try
                {
                    json = Write(ref text, value, 0) ? new string(text.Buffer[..text.Length]) : null;
                }
                catch (TooLong)
                {
                    json = Long(value);
                }
                if (text.Array.Length <= 16 * 1024) cached = text.Array;
                return json;
            }

            /// <summary>Thrown when a value is past <see cref="GrownUpTo"/>, or past the length measured for it.</summary>
            private sealed class TooLong : Exception
            {
                public static readonly TooLong Instance = new TooLong();
            }

            /// <summary>A long value: its length worked out first, then written into a string of that length.</summary>
            private static string Long(object value)
            {
                long length = Measure(value, 0);
                if (length < 0) return null;
                MemoryGuard.Before(length * sizeof(char));
                if (length > Array.MaxLength) return null;
                try
                {
                    return string.Create((int)length, value, static (span, v) =>
                    {
                        var text = new Chars(span);
                        if (!Write(ref text, v, 0) || text.Length != span.Length) throw TooLong.Instance;
                    });
                }
                catch (TooLong)
                {
                    // Changed while it was written (another thread's): the long way writes it.
                    return null;
                }
            }

            // Each literal or decoded row of the same shape uses the same immutable field names.
            // Cache only the punctuation and validated keys for the lifetime of the shared layout.
            private sealed class RowKeys(string[] names, string[] prefixes, int width)
            {
                public readonly string[] Names = names;
                public readonly string[] Prefixes = prefixes;
                public readonly int Width = width;

                private static readonly ConditionalWeakTable<string[], RowKeys> layouts = new();

                public static RowKeys For(List<object> list)
                {
                    if (list.Count < 8 || list[0] is not ScriptMap first || list[1] is not ScriptMap next
                        || first is Record || next is Record || first.SharedNames is not { Length: > 0 and <= 32 } names || !ReferenceEquals(names, next.SharedNames)
                        || first.Count != names.Length || next.Count != names.Length) return null;
                    return layouts.GetValue(names, static keys => Create(keys));
                }

                private static RowKeys Create(string[] names)
                {
                    foreach (string name in names)
                        if (name.Length > 128 || !Plain(name)) return null;
                    int width = 2; // The opening and closing braces.
                    var prefixes = new string[names.Length];
                    for (int i = 0; i < names.Length; i++)
                    {
                        prefixes[i] = (i == 0 ? "\"" : ",\"") + names[i] + "\":";
                        width += prefixes[i].Length;
                    }
                    return new RowKeys(names, prefixes, width);
                }

                public bool Matches(ScriptMap map) => map is not Record && ReferenceEquals(Names, map.SharedNames) && Names.Length == map.Count;
            }

            /// <summary>The length <see cref="Write"/> writes, or -1 when it would give up.</summary>
            private static long Measure(object value, int depth, RowKeys rows = null)
            {
                if (depth > 64) return -1;
                switch (Unwrap(value))
                {
                    case ScriptMap.ListLiteral literal:
                        return depth < 64 && literal.CompactJson is { Length: > 0 } json ? json.Length : -1;
                    case null: return 4;
                    case bool b: return b ? 4 : 5;
                    case double d when IsWhole(d):
                    {
                        long n = (long)d;
                        return n < 0 ? 1 + Digits((ulong)-n) : Digits((ulong)n);
                    }
                    case string s: return Plain(s) ? s.Length + 2 : -1;
                    case List<object> list:
                    {
                        RowKeys keys = RowKeys.For(list);
                        long total = 2 + Math.Max(0, list.Count - 1);
                        for (int i = 0; i < list.Count; i++)
                        {
                            long item = Measure(list[i], depth + 1, keys);
                            if (item < 0) return -1;
                            total += item;
                        }
                        return total;
                    }
                    case ScriptMap map:
                    {
                        HashSet<string> hidden = (map as Record)?.Type.Unlisted;
                        if (rows != null && rows.Matches(map))
                        {
                            long width = rows.Width;
                            var entries = map.JsonEnumerator();
                            while (entries.MoveNext())
                            {
                                long item = Measure(entries.Current.Value, depth + 1);
                                if (item < 0) return -1;
                                width += item;
                            }
                            return width;
                        }
                        long total = 2;
                        bool first = true;
                        var pairs = map.JsonEnumerator();
                        while (pairs.MoveNext())
                        {
                            var kv = pairs.Current;
                            if (hidden != null && hidden.Contains(kv.Key)) continue;
                            if (!first) total++;
                            first = false;
                            if (!Plain(kv.Key)) return -1;
                            long item = Measure(kv.Value, depth + 1);
                            if (item < 0) return -1;
                            total += kv.Key.Length + 3 + item;
                        }
                        return total;
                    }
                    default: return -1;
                }
            }

            private static int Digits(ulong n)
            {
                int digits = 1;
                while (n >= 10)
                {
                    n /= 10;
                    digits++;
                }
                return digits;
            }

            /// <summary>
            /// The text written so far: an array grown as needed up to <see cref="GrownUpTo"/>, cheaper a piece than a
            /// StringBuilder, or a string's own characters, of the length measured (see Long).
            /// </summary>
            private ref struct Chars
            {
                public Span<char> Buffer;
                // The array Buffer is, while it may grow; null for a string's characters, which never do.
                public char[] Array;
                public int Length;

                public Chars(char[] array)
                {
                    Array = array;
                    Buffer = array;
                }

                public Chars(Span<char> fixedLength) => Buffer = fixedLength;

                public void Add(char c)
                {
                    if (Length == Buffer.Length) Grow(1);
                    Buffer[Length++] = c;
                }

                public void Add(string s)
                {
                    if (Buffer.Length - Length < s.Length) Grow(s.Length);
                    s.CopyTo(Buffer[Length..]);
                    Length += s.Length;
                }

                /// <summary>"<paramref name="s"/>", quotes and all.</summary>
                public void Quoted(string s)
                {
                    if (Buffer.Length - Length < s.Length + 2) Grow(s.Length + 2);
                    Buffer[Length] = '"';
                    s.CopyTo(Buffer[(Length + 1)..]);
                    Length += s.Length + 2;
                    Buffer[Length - 1] = '"';
                }

                public void Add(long n)
                {
                    if (!n.TryFormat(Buffer[Length..], out int written, default, CultureInfo.InvariantCulture))
                    {
                        Grow(20);
                        n.TryFormat(Buffer[Length..], out written, default, CultureInfo.InvariantCulture);
                    }
                    Length += written;
                }

                private void Grow(int more)
                {
                    long size = Math.Max((long)Buffer.Length * 2, (long)Length + more);
                    if (Array == null || Length + more > GrownUpTo) throw TooLong.Instance;
                    char[] grown = new char[Math.Min(size, GrownUpTo)];
                    Buffer[..Length].CopyTo(grown);
                    Array = grown;
                    Buffer = grown;
                }
            }

            private static bool Write(ref Chars text, object value, int depth, RowKeys rows = null)
            {
                if (depth > 64) return false;
                switch (Unwrap(value))
                {
                    case ScriptMap.ListLiteral literal:
                        if (depth >= 64 || literal.CompactJson is not { Length: > 0 } json) return false;
                        text.Add(json);
                        return true;
                    case null: text.Add("null"); return true;
                    case bool b: text.Add(b ? "true" : "false"); return true;
                    case double d when IsWhole(d):
                        text.Add((long)d);
                        return true;
                    case string s: return Text(ref text, s);
                    case List<object> list:
                        RowKeys keys = RowKeys.For(list);
                        text.Add('[');
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (i > 0) text.Add(',');
                            if (!Write(ref text, list[i], depth + 1, keys)) return false;
                        }
                        text.Add(']');
                        return true;
                    case ScriptMap map:
                        HashSet<string> hidden = (map as Record)?.Type.Unlisted;
                        text.Add('{');
                        if (rows != null && rows.Matches(map))
                        {
                            int at = 0;
                            var entries = map.JsonEnumerator();
                            while (entries.MoveNext())
                            {
                                var pair = entries.Current;
                                if (at >= rows.Names.Length || !ReferenceEquals(pair.Key, rows.Names[at])) return false;
                                text.Add(rows.Prefixes[at++]);
                                if (!Write(ref text, pair.Value, depth + 1)) return false;
                            }
                            if (at != rows.Names.Length) return false;
                            text.Add('}');
                            return true;
                        }
                        bool first = true;
                        var pairs = map.JsonEnumerator();
                        while (pairs.MoveNext())
                        {
                            var kv = pairs.Current;
                            if (hidden != null && hidden.Contains(kv.Key)) continue;
                            if (!first) text.Add(',');
                            first = false;
                            if (!Text(ref text, kv.Key)) return false;
                            text.Add(':');
                            if (!Write(ref text, kv.Value, depth + 1)) return false;
                        }
                        text.Add('}');
                        return true;
                    default: return false;
                }
            }

            // Printable ASCII other than a quote and a backslash is written as it is by both writers.
            private static readonly System.Buffers.SearchValues<char> AsIs = System.Buffers.SearchValues.Create(
                " !#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_`abcdefghijklmnopqrstuvwxyz{|}~");

            private static bool Text(ref Chars text, string s)
            {
                if (!Plain(s)) return false;
                text.Quoted(s);
                return true;
            }

            /// <summary>
            /// True when every character of <paramref name="s"/> is in <see cref="AsIs"/>. Most JSON names and values
            /// are short, where a plain loop is quicker than a search: each character is one range test and two compares.
            /// </summary>
            internal static bool Plain(string s)
            {
                if (s.Length > 32) return s.AsSpan().IndexOfAnyExcept(AsIs) < 0;
                foreach (char c in s)
                    if ((uint)(c - ' ') > '~' - ' ' || c == '"' || c == '\\') return false;
                return true;
            }
        }

        /// <summary>Writes KScript's JSON representation, optionally bounding the UTF-8 payload while building it.</summary>
        public static void WriteJson(Stream stream, object value, bool indented = false, int? maxBytes = null)
        {
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            WriteJson(writer, value, 0, maxBytes);
        }

        private static void WriteJson(Utf8JsonWriter w, object value, int depth, int? maxBytes)
        {
            // Each UTF-16 code unit needs at least one UTF-8 byte in the finished JSON. Check
            // individual strings before the writer reserves space, then measure their escaped form.
            void CheckSize(int additional)
            {
                if (maxBytes.HasValue && w.BytesCommitted + w.BytesPending + additional > maxBytes.Value)
                    throw new KScriptException($"The JSON value exceeds {maxBytes.Value} bytes.", ErrorTypes.Argument);
            }
            if (depth > 200) throw new KScriptException("The value is nested too deeply (or contains itself) to turn into JSON.");
            value = Unwrap(value);
            switch (value)
            {
                case null: w.WriteNullValue(); break;
                case bool b: w.WriteBooleanValue(b); break;
                case double d when double.IsNaN(d) || double.IsInfinity(d): w.WriteNullValue(); break;
                case double d when IsWhole(d): w.WriteNumberValue((long)d); break;
                case double d: w.WriteNumberValue(d); break;
                case System.Numerics.BigInteger big: w.WriteRawValue(WholeNumbers.Format(big), skipInputValidation: true); break;
                case string s: CheckSize(s.Length); w.WriteStringValue(s); break;
                case DateTime dt: w.WriteStringValue(dt.ToString("o", CultureInfo.InvariantCulture)); break;
                case List<object> list:
                    w.WriteStartArray();
                    foreach (var item in list) WriteJson(w, item, depth + 1, maxBytes);
                    w.WriteEndArray();
                    break;
                // JSON has no sets: a set is written as the list of its items.
                case SetValue set:
                    w.WriteStartArray();
                    foreach (var item in set) WriteJson(w, item, depth + 1, maxBytes);
                    w.WriteEndArray();
                    break;
                // A graph is written as { directed, nodes, edges, positions }, which `as graph` reads back.
                case GraphValue graph: WriteJson(w, graph.ToData(), depth, maxBytes); break;
                case GraphEdge edge: WriteJson(w, edge.ToData(), depth, maxBytes); break;
                case GraphPath path: WriteJson(w, path.ToData(), depth, maxBytes); break;
                case ScriptMap map:
                    w.WriteStartObject();
                    HashSet<string> hidden = (map as Record)?.Type.Unlisted;
                    foreach (var kv in map)
                    {
                        if (hidden != null && hidden.Contains(kv.Key)) continue;
                        CheckSize(kv.Key.Length);
                        w.WritePropertyName(kv.Key);
                        WriteJson(w, kv.Value, depth + 1, maxBytes);
                    }
                    w.WriteEndObject();
                    break;
                default:
                    string text = ToStr(value);
                    CheckSize(text.Length);
                    w.WriteStringValue(text);
                    break;
            }
            CheckSize(0);
        }

        #endregion

        #region Text and numbers

        public static string ToStr(object value) => Unwrap(value) switch
        {
            null => string.Empty,
            string s => s,
            bool b => b ? "true" : "false",
            double d => FormatNumber(d),
            System.Numerics.BigInteger big => WholeNumbers.Format(big),
            DateTime dt => dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            List<object> list => string.Join(", ", list.Select(ToStr)),
            ScriptMap map => ToJson(map),
            IKObject o => o.ToText(),
            ICallable fn => fn.ToString(),
            var other => other.ToString(),
        };

        /// <summary>Below this (2 to the power 53) every whole number is held exactly, so it is written digit for digit.</summary>
        private const double ExactWhole = 9007199254740992d;

        /// <summary>
        /// True when <paramref name="d"/> is a whole number written without an exponent (below 2^53 either way), as
        /// <c>d == Math.Floor(d)</c> with the range check, without the call: AOT code doesn't inline Math.Floor.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static bool IsWhole(double d) => (long)d == d && Math.Abs(d) < ExactWhole;

        /// <summary>
        /// A number as text: always plain digits, never an exponent. A fraction shows 15 significant digits, which
        /// hides the noise of binary arithmetic (0.1 + 0.2 reads 0.3); a number of 1e15 and above shows the shortest
        /// digits that read back as the same number, so a 16 digit id keeps every digit.
        /// </summary>
        public static string FormatNumber(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return d.ToString(CultureInfo.InvariantCulture);
            if (IsWhole(d)) return WholeText((long)d) ?? ((long)d).ToString(CultureInfo.InvariantCulture);
            return Plain(d.ToString(Math.Abs(d) < 1e15 ? "G15" : "R", CultureInfo.InvariantCulture));
        }

        // The text of each small whole number, made the first time it is written: ids and counts in a page or a
        // template are mostly small, and each was formatted again every time.
        // They live in a class of their own: Values has statics the AOT compiler can't set up ahead of time, so reading
        // any of its static fields first checks it was set up, a call each time. This one has only the array.
        private static class WholeTexts
        {
            internal static readonly string[] Known = new string[4096];
        }

        /// <summary>The text of <paramref name="n"/> when it is from 0 to 4095, else null.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static string WholeText(long n)
        {
            string[] known = WholeTexts.Known;
            return (ulong)n < (ulong)known.Length ? known[n] ?? KnowWhole(known, n) : null;
        }

        // An unsigned integer's default decimal format is plain ASCII digits in every culture.
        private static string KnowWhole(string[] known, long n) => known[n] = ((ulong)n).ToString();

        /// <summary>Rewrites a number .NET wrote with an exponent (1.5E-07, 1E+20) as plain digits (0.00000015).</summary>
        private static string Plain(string text)
        {
            int e = text.IndexOf('E');
            if (e < 0) return text;
            int exponent = int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            bool negative = text[0] == '-';
            string mantissa = text.Substring(negative ? 1 : 0, e - (negative ? 1 : 0));
            int dot = mantissa.IndexOf('.');
            string digits = dot < 0 ? mantissa : mantissa.Remove(dot, 1);
            int point = (dot < 0 ? mantissa.Length : dot) + exponent;
            string plain = point <= 0 ? "0." + new string('0', -point) + digits
                : point >= digits.Length ? digits + new string('0', point - digits.Length)
                : digits.Insert(point, ".");
            return negative ? "-" + plain : plain;
        }

        // A bool, the usual condition, is told apart before the interface tests below.
        public static bool Truthy(object value) => value is bool flag ? flag : TruthyOf(value);

        private static bool TruthyOf(object value) => Unwrap(value) switch
        {
            null => false,
            IKObject native when NativeTypeRegistry.TryFalsy(native, out bool falsy) => !falsy,
            bool b => b,
            double d => d != 0 && !double.IsNaN(d),
            System.Numerics.BigInteger big => !big.IsZero,
            string s => s.Length > 0,
            List<object> list => list.Count > 0,
            ScriptMap map => map.Count > 0,
            SetValue set => set.Count > 0,
            GraphValue graph => graph.NodeCount > 0,
            _ => true,
        };

        public static bool TryNumber(object value, out double number)
        {
            switch (Unwrap(value))
            {
                case double d: number = d; return true;
                case System.Numerics.BigInteger big: number = (double)big; return true;
                // 'NaN' and 'Infinity' are words, not numbers.
                case string s when KScript.Syntax.Text.NumberText.TryRead(s, out double parsed):
                    number = parsed; return true;
                default: number = 0; return false;
            }
        }

        public static double ToNumber(object value, string context)
        {
            if (TryNumber(value, out double d)) return d;
            throw new KScriptException($"{context} needs a number, but got {Describe(value)}.", ErrorTypes.Type);
        }

        /// <summary>The whole-number part, kept within what an int holds (a position past either end of any list).</summary>
        public static int ToInt(object value, string context)
        {
            double number = Math.Truncate(ToNumber(value, context));
            return double.IsNaN(number) ? 0 : (int)Math.Clamp(number, int.MinValue, int.MaxValue);
        }

        /// <summary>Text as a date. A plain number such as '1.5' is not one.</summary>
        public static bool TryDate(string text, out DateTime date)
        {
            date = default;
            return Dates.TryRead(text, out date);
        }

        /// <summary>
        /// Why <c>$date + 1</c> stops: a plain number is seconds everywhere else, so a date never moves by one and the
        /// unit is always written. The runtime and the editor say it in these words.
        /// </summary>
        public const string DatePlusNumber = "A date moves by a duration ($date + 1d, $date - 2h) or by calendar units ($date->add(days: 1)), not by a plain number.";

        /// <summary>$date + true, $date - [1]: a date moves only by a duration. A number reads as <see cref="DatePlusNumber"/>.</summary>
        public static string DateMovesOnlyByDuration(string what) =>
            $"A date moves by a duration ($date + 1d, $date - 2h) or by calendar units ($date->add(days: 1)), not by {what}.";

        /// <summary>Moves a date, or says so when the result is outside the years a date can hold.</summary>
        public static DateTime ShiftDate(Func<DateTime> shift)
        {
            try
            {
                return shift();
            }
            catch (ArgumentOutOfRangeException)
            {
                throw new KScriptException("That is outside the dates KScript can hold (the years 1 to 9999).", ErrorTypes.Argument);
            }
        }

        /// <summary>yes/no, true/false, on/off and 1/0, as written in attributes like <c>const="yes"</c>.</summary>
        public static bool? ParseBool(string text) => KScript.Syntax.Text.FlagText.Read(text);

        public static string Describe(object value) => Unwrap(value) switch
        {
            null => "null",
            string s => $"the string '{Shorten(s)}'",
            ICallable => "a function",
            _ => $"a {TypeOf(value)} ({Shorten(ToStr(value))})",
        };

        private static string Shorten(string s) => s.Length > 40 ? s.Substring(0, 40) + "…" : s;

        #endregion

        #region Comparison

        /// <summary>Strict equality (<c>===</c>): same type and same value. Lists and maps compare deeply.</summary>
        public static bool StrictEquals(object a, object b)
        {
            a = Unwrap(a);
            b = Unwrap(b);
            if (a == null || b == null) return a == null && b == null;
            if (a is PasswordValue || b is PasswordValue) throw PasswordValue.CompareError();
            // A record (a map made by a <type>) equals a plain map with the same keys and values, and a pick from
            // ->combinations() a plain list with the same items.
            if (a.GetType() != b.GetType() && !(a is ScriptMap && b is ScriptMap) && !(a is List<object> && b is List<object>)) return false;
            switch (a)
            {
                case List<object> la:
                    var lb = (List<object>)b;
                    return la.Count == lb.Count && la.Zip(lb, StrictEquals).All(x => x);
                case ScriptMap ma:
                    var mb = (ScriptMap)b;
                    return ma.Count == mb.Count && ma.All(kv => mb.TryGetValue(kv.Key, out var v) && StrictEquals(kv.Value, v));
                case ICallable:
                    return ReferenceEquals(a, b);
                default:
                    return a.Equals(b);
            }
        }

        /// <summary>
        /// Loose equality (<c>==</c>): numbers and numeric strings compare as numbers, bools compare with
        /// 'true'/'false', everything else compares by its text. null only equals null.
        /// </summary>
        public static bool LooseEquals(object a, object b)
        {
            a = Unwrap(a);
            b = Unwrap(b);
            if (a == null || b == null) return a == null && b == null;
            if (a is PasswordValue || b is PasswordValue) throw PasswordValue.CompareError();
            if (NativeTypeRegistry.TryEquals(a, b, out bool same)) return same;
            // An email or a handle equals text that means the same once normalised: 'Kyle@Example.com' == 'Kyle@example.com'.
            if (a is ISemanticText ta && b is string tb) return SemanticTypes.TryConvert(ta.TypeName, tb, out object nb, out _) && ta.Equals(nb);
            if (b is ISemanticText && a is string) return LooseEquals(b, a);
            if (a is List<object> || b is List<object> || a is ScriptMap || b is ScriptMap || a is ICallable || b is ICallable)
                return StrictEquals(a, b);
            return ValueEquality(a, b);
        }

        private static bool ValueEquality(object a, object b)
        {
            // Two sets are equal when they hold the same items, in any order. A set never equals a list.
            if (a is SetValue || b is SetValue) return a is SetValue leftSet && leftSet.Equals(b);
            // Two graphs are equal when they hold the same nodes and the same edges with equal values.
            if (a is GraphValue || b is GraphValue) return a is GraphValue leftGraph && leftGraph.Equals(b);
            if (WholeNumbers.TryCompare(a, b, out int order)) return order == 0;
            if ((a is double || b is double) && TryNumber(a, out double x) && TryNumber(b, out double y)) return x == y;
            // Two dates are equal when they are the same moment: their text leaves the seconds out.
            if (a is DateTime da && b is DateTime db) return da == db;
            if (a is string sa && b is string sb && TryNumber(sa, out double nx) && TryNumber(sb, out double ny)) return nx == ny;
            return string.Equals(ToStr(a), ToStr(b), StringComparison.Ordinal);
        }

        public static int Compare(object a, object b, string op) => Compare(a, b, op, allowUnordered: false).Value;

        internal static int? CompareRelation(object a, object b, string op) => Compare(a, b, op, allowUnordered: true);

        private static int? Compare(object a, object b, string op, bool allowUnordered)
        {
            // Two numbers, the usual case (->max(), ->sort()), before the tests for wrapped and native values.
            if (a is double p && b is double q) return p.CompareTo(q);
            a = Unwrap(a);
            b = Unwrap(b);
            if (a is PasswordValue || b is PasswordValue) throw PasswordValue.CompareError();
            if (NativeTypeRegistry.TryCompare(a, b, op, out int native)) return native;
            if (WholeNumbers.TryCompare(a, b, out int order)) return order;
            if (TryNumber(a, out double x) && TryNumber(b, out double y)) return x.CompareTo(y);
            return CompareNonNumeric(a, b, op, allowUnordered);
        }

        private static int? CompareNonNumeric(object a, object b, string op, bool allowUnordered)
        {
            // true < 3 is what 1 < 2 < 3 comes to: a mistake, not a comparison.
            if (allowUnordered && ((a is bool && b is double or System.Numerics.BigInteger) || (a is double or System.Numerics.BigInteger && b is bool)))
                throw new KScriptException($"Can't compare {Describe(a)} with {Describe(b)} using '{op}'.", ErrorTypes.Type);
            if (allowUnordered && ((a is double && b is string) || (a is string && b is double))) return null;
            if (a is DateTime da && b is DateTime db) return da.CompareTo(db);
            if (a == null || b == null)
                throw new KScriptException($"Can't compare {Describe(a)} with {Describe(b)} using '{op}'.", ErrorTypes.Type);
            // Lists item by item, as ->sort(by: fn(row) => [$row.score, $row.name]) needs: [9, 'b'] before [10, 'a'], and
            // [-18, 'b'] before [-12, 'a']. Compared as text they went '10' < '9'. A list that runs out first is smaller.
            if (a is List<object> left && b is List<object> right)
            {
                for (int i = 0; i < Math.Min(left.Count, right.Count); i++)
                {
                    int? item = Compare(left[i], right[i], op, allowUnordered);
                    if (item != 0) return item;
                }
                return left.Count.CompareTo(right.Count);
            }
            return string.Compare(ToStr(a), ToStr(b), StringComparison.Ordinal);
        }

        public static IComparer<object> Comparer(string op) => Comparer<object>.Create((a, b) => Compare(a, b, op));

        #endregion

        #region Conversion for type="..."

        /// <summary>The types a <c>type</c> attribute or a parameter can declare.</summary>
        public static IReadOnlyList<string> DeclarableTypes =>
            BasicTypes.Concat(KScript.Metadata.NativeTypes.Names.Where(n => !BasicTypes.Contains(n))).Append("any").ToList();

        private static IReadOnlyList<string> BasicTypes => KScript.Metadata.KType.BasicNames;

        /// <summary>
        /// True for a built-in type name. The basic types and the first native ones (email, handle, ...) ignore case; the
        /// newer native types don't, so a script's own Color or Duration type is never taken for color or duration.
        /// </summary>
        public static bool IsDeclarable(string name) =>
            KScript.Metadata.KType.IsBuiltInName(name);

        /// <summary>Converts a value to a declared type, or fails with a clear message.</summary>
        public static object ConvertTo(object value, string type, string what)
        {
            // The usual case, a value that is already its type, without reading the type's name again.
            switch (type)
            {
                case "number" or "float" when value is double:
                case "int" when value is double whole && Math.Truncate(whole) == whole:
                case "string" when value is string:
                case "bool" when value is bool:
                case "map" when value is ScriptMap:
                case "list" when value is List<object>:
                case "any":
                    return value;
            }
            string name = (type ?? "any").Trim().ToLowerInvariant();
            if (name is "any" or "") return value;
            value = Unwrap(value);
            switch (name)
            {
                case "string":
                    return value is string ? value : ToStr(value);
                case "int":
                    if (value is System.Numerics.BigInteger) return value;
                    if (value is string bigText && WholeNumbers.TryParseBig(bigText.Trim(), out object bigInt)) return bigInt;
                    if (TryNumber(value, out double i)) return Math.Truncate(i);
                    break;
                case "float":
                case "number":
                    if (value is System.Numerics.BigInteger) return value;
                    if (TryNumber(value, out double f)) return f;
                    break;
                case "bool":
                    if (value is bool) return value;
                    if (value is string s && ParseBool(s) is bool parsed) return parsed;
                    if (value is double d) return d != 0;
                    break;
                case "markdown" or "latex" or "formatted_file" or "document":
                    if (TypeOf(value) == name) return value;
                    break;
                case "list":
                    if (value is List<object>) return value;
                    if (value is SetValue setItems) return setItems.ToList();
                    if (value is GraphPath route) return route.NodeList.ToList();
                    break;
                case "set":
                    if (value is SetValue) return value;
                    if (value is List<object> listItems) return SetValue.Of(listItems);
                    break;
                case "graph":
                    if (value is GraphValue) return value;
                    // Text reads as a ```graph block does: 'a -- b' as graph.
                    if (value is string graphText)
                        return GraphValue.FromText(graphText, out string textProblem)
                            ?? throw new KScriptException($"This text isn't a graph: {textProblem}.", ErrorTypes.Format);
                    return GraphValue.FromValue(value, directed: false, listNodes: false, out string graphProblem)
                        ?? throw new KScriptException($"{what ?? Describe(value)} can't be a graph: {graphProblem}.", ErrorTypes.Type);
                case "map":
                    if (value is ScriptMap) return value;
                    break;
                case "fn":
                    if (value is ICallable) return value;
                    break;
                case "date":
                    if (value is DateTime) return value;
                    if (value is string ds && TryDate(ds, out var dt)) return dt;
                    break;
                case "email":
                case "password":
                case "handle":
                case "uuid":
                case "regex":
                {
                    string semantic = type.Trim().ToLowerInvariant();
                    if (SemanticTypes.TryConvert(semantic, value, out object converted, out string reason)) return converted;
                    throw new KScriptException($"{what} {SemanticTypes.Mismatch(semantic, value, reason)}.", ErrorTypes.Type);
                }
                default:
                    if (SemanticTypes.IsSemantic(type.Trim()))
                    {
                        string native = type.Trim();
                        if (SemanticTypes.TryConvert(native, value, out object converted, out string reason)) return converted;
                        throw new KScriptException($"{what} {SemanticTypes.Mismatch(native, value, reason)}.", ErrorTypes.Type);
                    }
                    throw new KScriptException($"Unknown type '{type}' for {what}. Use one of: {string.Join(", ", DeclarableTypes)}.", ErrorTypes.Type);
            }
            throw new KScriptException($"{what} must be {Article(type)} {type}, but got {Describe(value)}.", ErrorTypes.Type);
        }

        private static string Article(string word) => "aeiou".IndexOf(char.ToLowerInvariant(word[0])) >= 0 ? "an" : "a";

        #endregion

        #region Escaping

        private static readonly System.Buffers.SearchValues<char> HtmlSpecials = System.Buffers.SearchValues.Create("<>&\"'");
        private const ulong HtmlSpecialBits = 1UL << '<' | 1UL << '>' | 1UL << '&' | 1UL << '"' | 1UL << '\'';

        /// <summary><see cref="HtmlEscape"/> as one delegate, so a caller can tell it apart from other escapes.</summary>
        public static readonly Func<string, string> HtmlEscaper = HtmlEscape;

        public static string HtmlEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            // Most text has nothing to escape: give it back as it is, without copying it.
            if (s.AsSpan().IndexOfAny(HtmlSpecials) < 0) return s;
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '&': sb.Append("&amp;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&#39;"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Writes <paramref name="value"/> as text into <paramref name="sb"/>, HTML-escaped when <paramref name="html"/>
        /// is true: the same text as <see cref="ToStr"/> then <see cref="HtmlEscape"/>, without the copies between.
        /// </summary>
        // A short value (a name, a title) is checked in one or two compares of a whole vector: from 4 to 16 characters,
        // two loads from the start and to the end (they overlap) cover every character, with no loop and no search set
        // up. A row of a page asks this for every value it writes.
        internal static bool NeedsEscape(string text)
        {
            int n = text.Length;
            if (n > 16) return text.AsSpan().IndexOfAny(HtmlSpecials) >= 0;
            ref ushort at = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(text.AsSpan()));
            if (n >= 8 && Vector128.IsHardwareAccelerated)
                return (HtmlSpecialLanes(Vector128.LoadUnsafe(ref at)) | HtmlSpecialLanes(Vector128.LoadUnsafe(ref at, (nuint)(n - 8)))) != Vector128<ushort>.Zero;
            if (n >= 4 && Vector128.IsHardwareAccelerated)
            {
                ulong head = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref at));
                ulong tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref at, n - 4)));
                return HtmlSpecialLanes(Vector128.Create(head, tail).AsUInt16()) != Vector128<ushort>.Zero;
            }
            // All five are below 64, so one bit test a character.
            for (int i = 0; i < n; i++)
            {
                char c = text[i];
                if (c < 64 && (HtmlSpecialBits >> c & 1) != 0) return true;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> HtmlSpecialLanes(Vector128<ushort> chars) =>
            Vector128.Equals(chars, Vector128.Create((ushort)'<')) | Vector128.Equals(chars, Vector128.Create((ushort)'>'))
             | Vector128.Equals(chars, Vector128.Create((ushort)'&')) | Vector128.Equals(chars, Vector128.Create((ushort)'"'))
             | Vector128.Equals(chars, Vector128.Create((ushort)'\''));

        public static void AppendText(StringBuilder sb, object value, bool html)
        {
            switch (value)
            {
                case string text:
                    if (!html || !NeedsEscape(text)) sb.Append(text);
                    else sb.Append(HtmlEscape(text));
                    return;
                case double d when IsWhole(d):
                    // A whole number has only digits and a sign: nothing to escape.
                    if (WholeText((long)d) is string whole)
                    {
                        sb.Append(whole);
                        return;
                    }
                    Span<char> digits = stackalloc char[24];
                    ((long)d).TryFormat(digits, out int written, default, CultureInfo.InvariantCulture);
                    sb.Append(digits[..written]);
                    return;
                default:
                    string other = ToStr(value);
                    sb.Append(html ? HtmlEscape(other) : other);
                    return;
            }
        }

        /// <summary>
        /// <c>"text {$x}"</c> (or <c>"{$x} text"</c> when <paramref name="textFirst"/> is false): the text and the value's
        /// text joined, as <c>text + ToStr(value)</c>. A whole number is written straight into the new string, so only
        /// one string is made.
        /// </summary>
        public static string JoinText(string text, object value, bool textFirst)
        {
            // The usual case, "Item {$n}" for a small whole number, alone here: the rest's room for digits on the
            // stack was set up on every call, more work than the joining.
            if (value is double d && IsWhole(d) && WholeText((long)d) is string whole)
                return textFirst ? Join(text, whole) : Join(whole, text);
            return JoinOther(text, value, textFirst);
        }

        // Fill one allocation by doubling the written prefix. Both * and ->repeat
        // validate their language limit before getting here.
        internal static string Repeat(string text, int count)
        {
            long length = (long)count * text.Length;
            if (count <= 0 || text.Length == 0) return string.Empty;
            if (count == 1) return text;
            if (length > int.MaxValue) throw new KScriptException("The repeated text is too long.", ErrorTypes.Limit);
            MemoryGuard.Before(length * sizeof(char));
            if (text.Length == 1) return new string(text[0], count);
            return string.Create((int)length, text, static (output, value) =>
            {
                value.AsSpan().CopyTo(output);
                int written = value.Length;
                while (written < output.Length)
                {
                    int take = Math.Min(written, output.Length - written);
                    output[..take].CopyTo(output[written..]);
                    written += take;
                }
            });
        }

        /// <summary>
        /// <paramref name="first"/> then <paramref name="second"/> as one string. Short ones ("Item 57") are copied here
        /// with <see cref="CopyChars"/>: string.Concat's two general copies were three quarters of joining them.
        /// </summary>
        internal static string Join(string first, string second)
        {
            int a = first.Length, b = second.Length;
            if (a > 16 || b > 16 || a == 0 || b == 0)
            {
                if (a != 0 && b != 0) MemoryGuard.Before(((long)a + b) * sizeof(char));
                return string.Concat(first, second);
            }
            // A new string of nothing but '\0' isn't filled first, and is written only here, before anyone sees it.
            string joined = new string('\0', a + b);
            ref char to = ref MemoryMarshal.GetReference(joined.AsSpan());
            CopyChars(ref to, ref MemoryMarshal.GetReference(first.AsSpan()), a);
            CopyChars(ref Unsafe.Add(ref to, a), ref MemoryMarshal.GetReference(second.AsSpan()), b);
            return joined;
        }

        /// <summary>
        /// Copies <paramref name="count"/> characters. Up to 16 take two copies of the same width, from the start and to
        /// the end (they overlap in the middle), so no length needs a loop: the short texts of a page row or a joined
        /// string cost a fraction of a call to copy memory.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyChars(ref char into, ref char from, int count)
        {
            ref byte to = ref Unsafe.As<char, byte>(ref into);
            ref byte source = ref Unsafe.As<char, byte>(ref from);
            int bytes = count * 2;
            if (count >= 8)
            {
                if (count <= 16)
                {
                    Vector128<byte> head = Vector128.LoadUnsafe(ref source), tail = Vector128.LoadUnsafe(ref source, (nuint)(bytes - 16));
                    head.StoreUnsafe(ref to);
                    tail.StoreUnsafe(ref to, (nuint)(bytes - 16));
                }
                else
                {
                    Unsafe.CopyBlockUnaligned(ref to, ref source, (uint)bytes);
                }
            }
            else if (count >= 4)
            {
                ulong head = Unsafe.ReadUnaligned<ulong>(ref source), tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, bytes - 8));
                Unsafe.WriteUnaligned(ref to, head);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, bytes - 8), tail);
            }
            else if (count >= 2)
            {
                uint head = Unsafe.ReadUnaligned<uint>(ref source), tail = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, bytes - 4));
                Unsafe.WriteUnaligned(ref to, head);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, bytes - 4), tail);
            }
            else if (count == 1)
            {
                into = from;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string JoinOther(string text, object value, bool textFirst)
        {
            if (value is double d && IsWhole(d))
            {
                Span<char> digits = stackalloc char[24];
                ((long)d).TryFormat(digits, out int written, default, CultureInfo.InvariantCulture);
                ReadOnlySpan<char> number = digits[..written];
                return textFirst ? string.Concat(text.AsSpan(), number) : string.Concat(number, text.AsSpan());
            }
            string other = ToStr(value);
            return textFirst ? string.Concat(text, other) : string.Concat(other, text);
        }

        #endregion

        /// <summary>Words as a list for a sentence: "a", "a or b", "a, b or c".</summary>
        public static string OrList(IReadOnlyList<string> words) =>
            words.Count <= 1 ? string.Concat(words) : string.Join(", ", words.Take(words.Count - 1)) + " or " + words[words.Count - 1];
    }
}
