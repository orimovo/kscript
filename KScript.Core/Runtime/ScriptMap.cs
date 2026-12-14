using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace KScript
{
    /// <summary>
    /// A KScript map: names to values, kept in the order they were added. A small map (most are: a row, a request, a
    /// record's fields) is two arrays looked through in order, which is quicker to make and to read than a hash table
    /// and half the memory. Past <see cref="IndexFrom"/> entries a hash index is added once the map is read often, so
    /// a big map stays quick.
    /// Removing a name keeps the others in their order, and a name added later goes at the end.
    /// </summary>
    [DebuggerDisplay("Count = {Count}")]
    public class ScriptMap : IDictionary<string, object>, IReadOnlyDictionary<string, object>
    {
        /// <summary>How many entries a map holds before it keeps a hash index beside its arrays.</summary>
        internal const int IndexFrom = 16;

        private string[] keys;
        private object storage;
        private bool inlineRow;
        private object[] values
        {
            get => (object[])storage;
            set => storage = value;
        }
        private int count;
        private int version;

        /// <summary>
        /// Lookups made by looking through the arrays while the map is past <see cref="IndexFrom"/>: the index is built
        /// only once a big map is read often, so one made and read a few times (a request, a row) never pays for it.
        /// </summary>
        private int scans;

        // A map needs just two references besides its names. For an inline row,
        // they are the first and second values. For a regular map they hold the
        // values array and optional comparer. A large map keeps its comparer
        // on its index instead, restoring it when the index is dropped.
        private object lookup;
        private sealed class NameIndex(int capacity, IEqualityComparer<string> custom)
            : Dictionary<string, int>(capacity, custom)
        {
            internal readonly IEqualityComparer<string> Custom = custom;
        }

        private NameIndex index => inlineRow ? null : lookup as NameIndex;
        private IEqualityComparer<string> comparer => inlineRow ? null :
            lookup switch
            {
                null => null,
                NameIndex names => names.Custom,
                var custom => (IEqualityComparer<string>)custom,
            };

        internal static ScriptMap WithInlineRow(string[] names, object first, object second = null)
        {
            Debug.Assert(names.Length is 1 or 2);
            return new ScriptMap(names, null, names.Length) { inlineRow = true, storage = first, lookup = second };
        }

        private void PromoteRow(int capacity)
        {
            var array = new object[capacity];
            array[0] = storage;
            if (count == 2) array[1] = lookup;
            lookup = null;
            inlineRow = false;
            values = array;
        }

        public ScriptMap()
        {
            keys = Array.Empty<string>();
            values = Array.Empty<object>();
        }

        public ScriptMap(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(capacity);
            keys = capacity == 0 ? Array.Empty<string>() : new string[capacity];
            values = capacity == 0 ? Array.Empty<object>() : new object[capacity];
        }

        /// <summary>
        /// A map of these distinct names and values that shares the names array with every other map made from it (a
        /// map literal's names are the same each time it runs). The array is never written while shared: adding a name
        /// grows into a new one, and removing or clearing takes a copy first.
        /// </summary>
        internal static ScriptMap WithSharedNames(string[] names, object[] values) => new ScriptMap(names, values, names.Length);

        internal static ScriptMap WithSharedNames(string[] names, object[] values, bool listLiterals) =>
            new ScriptMap(names, values, names.Length) { deferredValues = listLiterals };

        /// <summary>
        /// A map holding the first <paramref name="count"/> of <paramref name="names"/>, sharing the array: the names
        /// after them are the ones it is expected to be given next, in order, so adding them writes nothing to the array
        /// (the server's request map: the fields it fills later are always the same). <paramref name="values"/> is as
        /// long as <paramref name="names"/>.
        /// </summary>
        internal static ScriptMap WithSharedNames(string[] names, object[] values, int count, bool deferredValues = false) =>
            new ScriptMap(names, values, count) { deferredValues = deferredValues };

        /// <summary>
        /// A copy that shares this map's names array (neither writes it again: a change to the names takes a copy
        /// first). For a map copied on every request, such as a route's details.
        /// </summary>
        internal ScriptMap CopySharingNames()
        {
            if (comparer != null || index != null) return new ScriptMap(this, comparer);
            if (inlineRow) return WithInlineRow(keys, storage, lookup);
            namesShared = true;
            object[] copied = new object[keys.Length];
            CopyValuesTo(copied, 0);
            return new ScriptMap(keys, copied, count);
        }

        private ScriptMap(string[] names, object[] values, int count)
        {
            keys = names;
            this.values = values;
            this.count = count;
            namesShared = true;
        }

        /// <summary>True while <see cref="keys"/> is another map's or a literal's (see <see cref="WithSharedNames"/>).</summary>
        private bool namesShared;
        private bool deferredValues;

        /// <summary>
        /// The names array while this map shares it (see <see cref="WithSharedNames"/>), else null. Every map that
        /// shares it holds each name at the same place, so a reader that found a name once (a loop drawing a row for
        /// each map a literal made) reads the rest with <see cref="SharedValue"/> and no search.
        /// </summary>
        internal string[] SharedNames => namesShared ? keys : null;

        /// <summary>The value at <paramref name="at"/> in <see cref="SharedNames"/>: null when this map doesn't hold that name (yet).</summary>
        internal object SharedValue(int at) => (uint)at < (uint)count ? ValueAt(at) : null;

        /// <summary>Share a complete set of column names with subsequent rows, copying on mutation.</summary>
        internal string[] ShareColumnNames()
        {
            if (count != keys.Length || comparer != null) return null;
            namesShared = true;
            return keys;
        }

        /// <summary>Gives the map names it may write, before an in-place change to them.</summary>
        private void OwnNames()
        {
            if (!namesShared) return;
            keys = (string[])keys.Clone();
            namesShared = false;
        }

        public ScriptMap(IEqualityComparer<string> comparer) : this() => lookup = Plain(comparer) ? null : comparer;

        public ScriptMap(int capacity, IEqualityComparer<string> comparer) : this(capacity) => lookup = Plain(comparer) ? null : comparer;

        public ScriptMap(IEnumerable<KeyValuePair<string, object>> entries) : this(entries, null)
        {
        }

        public ScriptMap(IEnumerable<KeyValuePair<string, object>> entries, IEqualityComparer<string> comparer)
            : this(entries is ICollection<KeyValuePair<string, object>> known ? known.Count : 0, comparer)
        {
            ArgumentNullException.ThrowIfNull(entries);
            if (entries is ScriptMap other && other.comparer == this.comparer)
            {
                // Its names are already distinct under this comparer: the arrays are copied as they are (an index is built again if needed).
                Array.Copy(other.keys, keys, other.count);
                other.CopyValuesTo(values, 0);
                count = other.count;
                return;
            }
            foreach (KeyValuePair<string, object> entry in entries)
            {
                Add(entry.Key, entry.Value);
            }
        }

        /// <summary>True for the comparers that mean plain ordinal names, which the map compares without one.</summary>
        private static bool Plain(IEqualityComparer<string> comparer) =>
            comparer == null || ReferenceEquals(comparer, StringComparer.Ordinal) || ReferenceEquals(comparer, EqualityComparer<string>.Default);

        /// <summary>How names are compared: ordinal unless another comparer was given.</summary>
        public IEqualityComparer<string> Comparer => comparer ?? EqualityComparer<string>.Default;

        public int Count => count;

        public bool IsReadOnly => false;

        public object this[string key]
        {
            get
            {
                int at = Find(key);
                if (at < 0) throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");
                return ValueAt(at);
            }
            set
            {
                int at = Find(key);
                StoreAt(at, key, value);
            }
        }

        /// <summary>Where <paramref name="key"/> is in the arrays, or -1.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Find(string key)
        {
            if (key == null) ThrowNullKey();
            if (index != null) return index.TryGetValue(key, out int found) ? found : -1;
            if (count > IndexFrom && ++scans > IndexFrom)
            {
                BuildIndex();
                return index.TryGetValue(key, out int built) ? built : -1;
            }
            string[] names = keys;
            int n = count;
            // The name a shared array expects next isn't among the names before it (a shared array's names are distinct).
            if (namesShared && n < names.Length && (object)names[n] == key) return -1;
            if (comparer == null)
            {
                // Names are mostly the same interned strings, so a quick pass on references finds most before any text is compared.
                for (int i = 0; i < n; i++)
                {
                    if ((object)names[i] == key) return i;
                }
                for (int i = 0; i < n; i++)
                {
                    string name = names[i];
                    if (name.Length == key.Length && string.Equals(name, key)) return i;
                }
                return -1;
            }
            for (int i = 0; i < n; i++)
            {
                if (comparer.Equals(names[i], key)) return i;
            }
            return -1;
        }

        [DoesNotReturn]
        private static void ThrowNullKey() => throw new ArgumentNullException("key");

        internal void StoreAt(int at, string key, object value)
        {
            if (at < 0) Append(key, value);
            else if (!inlineRow) values[at] = value;
            else if (at == 0) storage = value;
            else lookup = value;
        }

        private void Append(string key, object value)
        {
            if (namesShared && count < keys.Length && (object)keys[count] != key) OwnNames();
            if (count == keys.Length) Grow(count + 1);
            if (!namesShared) keys[count] = key;
            values[count] = value;
            if (index != null) index[key] = count;
            count++;
            version++;
        }

        private void Grow(int needed)
        {
            int size = Math.Max(needed, keys.Length == 0 ? 4 : keys.Length * 2);
            if (count == 0)
            {
                // Nothing to carry over (a map made empty): new arrays, without Resize's copy.
                keys = new string[size];
                values = new object[size];
                namesShared = false;
                return;
            }
            Array.Resize(ref keys, size);
            if (inlineRow) PromoteRow(size);
            else ResizeValues(size);
            namesShared = false;
        }

        private void ResizeValues(int size)
        {
            var array = values;
            Array.Resize(ref array, size);
            values = array;
        }

        private void BuildIndex()
        {
            var built = new NameIndex(Math.Max(count * 2, IndexFrom * 2), comparer);
            for (int i = 0; i < count; i++) built[keys[i]] = i;
            lookup = built;
        }

        public void Add(string key, object value)
        {
            if (Find(key) >= 0) throw new ArgumentException($"An item with the same key has already been added. Key: {key}", nameof(key));
            Append(key, value);
        }

        /// <summary>Adds the entry unless the name is already there (then false, and the map is unchanged).</summary>
        public bool TryAdd(string key, object value)
        {
            if (Find(key) >= 0) return false;
            Append(key, value);
            return true;
        }

        public bool ContainsKey(string key) => Find(key) >= 0;

        public bool ContainsValue(object value)
        {
            for (int i = 0; i < count; i++)
            {
                if (Equals(ValueAt(i), value)) return true;
            }
            return false;
        }

        public bool TryGetValue(string key, out object value)
        {
            int at = Find(key);
            if (at >= 0)
            {
                value = ValueAt(at);
                return true;
            }
            value = null;
            return false;
        }

        /// <summary>Reads an interpolated key while it is still in the caller's buffer. A missing key gives null.</summary>
        internal object ReadKey(ReadOnlySpan<char> key)
        {
            if (index == null && count > IndexFrom && ++scans > IndexFrom) BuildIndex();
            if (index != null && index.TryGetAlternateLookup<ReadOnlySpan<char>>(out var lookup))
                return lookup.TryGetValue(key, out int at) ? ValueAt(at) : null;
            if (comparer != null)
                return TryGetValue(key.ToString(), out object value) ? value : null;
            for (int i = 0; i < count; i++)
            {
                if (key.SequenceEqual(keys[i])) return ValueAt(i);
            }
            return null;
        }

        public bool Remove(string key) => Remove(key, out _);

        public bool Remove(string key, out object value)
        {
            int at = Find(key);
            if (at < 0)
            {
                value = null;
                return false;
            }
            value = ValueAt(at);
            RemoveAt(at);
            return true;
        }

        private void RemoveAt(int at)
        {
            if (inlineRow) PromoteRow(keys.Length);
            OwnNames();
            string key = keys[at];
            count--;
            if (at < count)
            {
                Array.Copy(keys, at + 1, keys, at, count - at);
                Array.Copy(values, at + 1, values, at, count - at);
            }
            keys[count] = null;
            values[count] = null;
            version++;
            if (index == null) return;
            if (count <= IndexFrom)
            {
                lookup = comparer;
                return;
            }
            index.Remove(key);
            for (int i = at; i < count; i++) index[keys[i]] = i;
        }

        public void Clear()
        {
            if (count == 0) return;
            if (namesShared)
            {
                if (inlineRow)
                {
                    lookup = null;
                    inlineRow = false;
                }
                keys = Array.Empty<string>();
                values = Array.Empty<object>();
                namesShared = false;
            }
            else
            {
                Array.Clear(keys, 0, count);
                Array.Clear(values, 0, count);
            }
            count = 0;
            lookup = comparer;
            version++;
        }

        /// <summary>Makes room for <paramref name="capacity"/> entries without growing again, and says how many fit.</summary>
        public int EnsureCapacity(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(capacity);
            if (capacity > keys.Length) Grow(capacity);
            return keys.Length;
        }

        /// <summary>Lets go of the room past the entries the map holds.</summary>
        public void TrimExcess()
        {
            if (count == keys.Length) return;
            Array.Resize(ref keys, count);
            ResizeValues(count);
        }

        /// <summary>The name and the value at a place in the map's order (for callers that walk it by position).</summary>
        internal string KeyAt(int at) => keys[at];

        internal abstract class DeferredValue
        {
            internal abstract object Materialize();
        }

        // A nested field can be read without publishing the mutable map.
        // Only the interpreter and trusted request readers see the snapshot.
        internal abstract class DeferredMap : DeferredValue
        {
            internal abstract object ReadField(string name);
        }

        internal object MemberReceiver(string name)
        {
            int at = Find(name);
            if (at < 0) return null;
            if (deferredValues && values[at] is DeferredMap map) return map;
            return ValueAt(at);
        }

        private sealed class EmptyMapTemplate : DeferredMap
        {
            internal override object ReadField(string name) => null;
            internal override ScriptMap Materialize() => new ScriptMap();
        }

        internal static readonly DeferredValue EmptyMap = new EmptyMapTemplate();

        internal void SetDeferred(string key, DeferredValue template)
        {
            if (inlineRow) PromoteRow(keys.Length);
            deferredValues = true;
            this[key] = template;
        }

        // Request binding can skip an untouched empty map when it only needs to inspect its entries.
        internal object ReadUnlessEmptyMap(string key, object empty = null)
        {
            int at = Find(key);
            if (at < 0) throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");
            return deferredValues && ReferenceEquals(values[at], EmptyMap) ? empty : ValueAt(at);
        }

        // Each row of a compiled map literal can refer to the same list of constant scalar values until
        // a caller reads the field. Public reads always return a separate, stable list for each map.
        internal sealed class ListLiteral(List<object> template) : DeferredValue
        {
            private string json;
            internal override List<object> Materialize() => new List<object>(template);

            // An empty string means the compact writer needs its usual fallback (for example, to escape text).
            internal string CompactJson => json ??= Runtime.Values.CompactListFragment(template) ?? string.Empty;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal object ValueAt(int at)
        {
            if (inlineRow)
            {
                if ((uint)at >= (uint)count) throw new IndexOutOfRangeException();
                return at == 0 ? storage : lookup;
            }
            ref object slot = ref values[at];
            object value = slot;
            return deferredValues && value is DeferredValue literal ? Materialize(ref slot, literal) : value;
        }

        private static object Materialize(ref object slot, DeferredValue literal)
        {
            object made = literal.Materialize();
            object seen = Interlocked.CompareExchange(ref slot, made, literal);
            return ReferenceEquals(seen, literal) ? made : seen;
        }

        private void CopyValuesTo(object[] array, int at)
        {
            if (inlineRow)
            {
                ArgumentNullException.ThrowIfNull(array);
                ArgumentOutOfRangeException.ThrowIfNegative(at);
                if (array.Length - at < count) throw new ArgumentException("The array is too small.", nameof(array));
                array[at] = storage;
                if (count == 2) array[at + 1] = lookup;
                return;
            }
            // A shallow copy must share the original map's materialized fields, including through the .NET API.
            if (deferredValues)
                for (int i = 0; i < count; i++) _ = ValueAt(i);
            Array.Copy(values, 0, array, at, count);
        }

        public KeyView Keys => new KeyView(this);

        public ValueView Values => new ValueView(this);

        ICollection<string> IDictionary<string, object>.Keys => Keys;

        ICollection<object> IDictionary<string, object>.Values => Values;

        IEnumerable<string> IReadOnlyDictionary<string, object>.Keys => Keys;

        IEnumerable<object> IReadOnlyDictionary<string, object>.Values => Values;

        void ICollection<KeyValuePair<string, object>>.Add(KeyValuePair<string, object> item) => Add(item.Key, item.Value);

        bool ICollection<KeyValuePair<string, object>>.Contains(KeyValuePair<string, object> item)
        {
            int at = Find(item.Key);
            return at >= 0 && EqualityComparer<object>.Default.Equals(ValueAt(at), item.Value);
        }

        bool ICollection<KeyValuePair<string, object>>.Remove(KeyValuePair<string, object> item)
        {
            int at = Find(item.Key);
            if (at < 0 || !EqualityComparer<object>.Default.Equals(ValueAt(at), item.Value)) return false;
            RemoveAt(at);
            return true;
        }

        public void CopyTo(KeyValuePair<string, object>[] array, int arrayIndex)
        {
            ArgumentNullException.ThrowIfNull(array);
            if (arrayIndex < 0 || arrayIndex > array.Length || array.Length - arrayIndex < count) throw new ArgumentException("The array is too small.", nameof(array));
            for (int i = 0; i < count; i++) array[arrayIndex + i] = new KeyValuePair<string, object>(keys[i], ValueAt(i));
        }

        public Enumerator GetEnumerator() => new Enumerator(this);

        // Only serialization can consume a ListLiteral without materializing the mutable field.
        internal Enumerator JsonEnumerator() => new Enumerator(this, forJson: true);

        IEnumerator<KeyValuePair<string, object>> IEnumerable<KeyValuePair<string, object>>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private void ThrowIfChanged(int seen)
        {
            if (seen != version) throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
        }

        /// <summary>Walks the entries in order. Changing the map's names while walking it is an error, as with a Dictionary.</summary>
        public struct Enumerator : IEnumerator<KeyValuePair<string, object>>
        {
            private readonly ScriptMap map;
            private readonly int version;
            private int at;
            private KeyValuePair<string, object> current;

            private readonly bool forJson;

            internal Enumerator(ScriptMap map, bool forJson = false)
            {
                this.forJson = forJson;
                this.map = map;
                version = map.version;
                at = 0;
                current = default;
            }

            public bool MoveNext()
            {
                map.ThrowIfChanged(version);
                if (at < map.count)
                {
                    current = new KeyValuePair<string, object>(map.keys[at], forJson && map.deferredValues && map.values[at] is ListLiteral list ? list : map.ValueAt(at));
                    at++;
                    return true;
                }
                at = map.count + 1;
                current = default;
                return false;
            }

            public KeyValuePair<string, object> Current => current;

            object IEnumerator.Current => current;

            public void Reset()
            {
                map.ThrowIfChanged(version);
                at = 0;
                current = default;
            }

            public void Dispose()
            {
            }
        }

        /// <summary>The map's names, in order: a view, not a copy.</summary>
        public readonly struct KeyView : ICollection<string>, IReadOnlyCollection<string>
        {
            private readonly ScriptMap map;

            internal KeyView(ScriptMap map) => this.map = map;

            public int Count => map.count;

            public bool IsReadOnly => true;

            public bool Contains(string item) => map.ContainsKey(item);

            public void CopyTo(string[] array, int arrayIndex) => Array.Copy(map.keys, 0, array, arrayIndex, map.count);

            public KeyEnumerator GetEnumerator() => new KeyEnumerator(map);

            IEnumerator<string> IEnumerable<string>.GetEnumerator() => GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            void ICollection<string>.Add(string item) => throw new NotSupportedException();

            void ICollection<string>.Clear() => throw new NotSupportedException();

            bool ICollection<string>.Remove(string item) => throw new NotSupportedException();
        }

        public struct KeyEnumerator : IEnumerator<string>
        {
            private readonly ScriptMap map;
            private readonly int version;
            private int at;

            internal KeyEnumerator(ScriptMap map)
            {
                this.map = map;
                version = map.version;
                at = -1;
            }

            public bool MoveNext()
            {
                map.ThrowIfChanged(version);
                return ++at < map.count;
            }

            public string Current => map.keys[at];

            object IEnumerator.Current => Current;

            public void Reset() => at = -1;

            public void Dispose()
            {
            }
        }

        /// <summary>The map's values, in order: a view, not a copy.</summary>
        public readonly struct ValueView : ICollection<object>, IReadOnlyCollection<object>
        {
            private readonly ScriptMap map;

            internal ValueView(ScriptMap map) => this.map = map;

            public int Count => map.count;

            public bool IsReadOnly => true;

            public bool Contains(object item) => map.ContainsValue(item);

            public void CopyTo(object[] array, int arrayIndex) => map.CopyValuesTo(array, arrayIndex);

            public ValueEnumerator GetEnumerator() => new ValueEnumerator(map);

            IEnumerator<object> IEnumerable<object>.GetEnumerator() => GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            void ICollection<object>.Add(object item) => throw new NotSupportedException();

            void ICollection<object>.Clear() => throw new NotSupportedException();

            bool ICollection<object>.Remove(object item) => throw new NotSupportedException();
        }

        public struct ValueEnumerator : IEnumerator<object>
        {
            private readonly ScriptMap map;
            private readonly int version;
            private int at;

            internal ValueEnumerator(ScriptMap map)
            {
                this.map = map;
                version = map.version;
                at = -1;
            }

            public bool MoveNext()
            {
                map.ThrowIfChanged(version);
                return ++at < map.count;
            }

            public object Current => map.ValueAt(at);

            object IEnumerator.Current => Current;

            public void Reset() => at = -1;

            public void Dispose()
            {
            }
        }
    }
}

namespace KScript
{
    /// <summary>Makes a <see cref="ScriptMap"/> from a sequence, as ToDictionary makes a Dictionary.</summary>
    public static class ScriptMapExtensions
    {
        public static ScriptMap ToScriptMap<T>(this IEnumerable<T> source, Func<T, string> key, Func<T, object> value, IEqualityComparer<string> comparer = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            var map = new ScriptMap(source is ICollection<T> known ? known.Count : 0, comparer);
            foreach (T item in source)
            {
                map.Add(key(item), value(item));
            }
            return map;
        }

        public static ScriptMap ToScriptMap(this IEnumerable<KeyValuePair<string, object>> source, IEqualityComparer<string> comparer = null) =>
            new ScriptMap(source, comparer);
    }
}
