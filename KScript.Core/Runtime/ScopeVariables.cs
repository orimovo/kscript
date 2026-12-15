using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Collections;
using System.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// A scope's own variables. Most scopes (a loop iteration, a function call) hold a handful, so they are kept in two
    /// short arrays and found by walking them, which is quicker than hashing; past a few, a dictionary takes over.
    /// Reading takes no lock: a change to the set of names publishes a new <see cref="Table"/>, so a reader on another
    /// thread sees the old one or the new one whole. Writers still hold the scope's lock.
    /// </summary>
    internal sealed class ScopeVariables : IEnumerable<KeyValuePair<string, object>>
    {
        private const int Small = 8;

        /// <summary>
        /// How many names <see cref="TryFill"/> keeps in arrays: a call's or a route's arguments are filled once and
        /// mostly read, so a few more than <see cref="Small"/> are still quicker walked than hashed.
        /// </summary>
        private const int FilledSmall = 16;

        private class Table
        {
            public static readonly Table Empty = new Table(null, null, 0, null);

            public Table(string[] names, object[] values, int count, Dictionary<string, object> map)
            {
                Names = names;
                Values = values;
                Count = count;
                Map = map;
            }

            public readonly string[] Names;
            public readonly object[] Values;
            public readonly int Count;
            // Never changed once published, except for the value of a name it already holds.
            public readonly Dictionary<string, object> Map;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref object ValueAt(int index)
            {
                if (Values != null) return ref Values[index];
                return ref ((Single)this).Value;
            }
        }

        // A forwarded call can keep one value here without retaining the
        // caller's temporary argument array. Growing this table copies it out.
        private sealed class Single(string[] names, object value) : Table(names, null, 1, null)
        {
            public object Value = value;
        }

        internal void FillSingle(string[] names, object value)
        {
            System.Diagnostics.Debug.Assert(table == Table.Empty && names.Length == 1);
            Version++;
            Volatile.Write(ref table, new Single(names, value));
        }

        private Table table = Table.Empty;

        /// <summary>
        /// A list only its variable holds, made by <c>$x += [...]</c> (see <see cref="Scope.TryAppend"/>), so the next
        /// <c>+=</c> can add to it in place rather than copy it. Reading the variable hands the list out, after which
        /// it is shared: the next <c>+=</c> copies it, as <c>+</c> always does, and owns the copy.
        /// </summary>
        internal sealed class OwnedList
        {
            public OwnedList(List<object> list) => storage = list;
            public OwnedList(NumericList numbers) => storage = numbers;
            public OwnedList(RangeStrings texts) => storage = texts;
            public OwnedList(SplitFields fields) => storage = fields;
            public SplitFields Fields => Volatile.Read(ref storage) as SplitFields;
            public RangeStrings Texts => Volatile.Read(ref storage) as RangeStrings;

            private object storage;
            public NumericList Numbers => Volatile.Read(ref storage) as NumericList;
            public List<object> List
            {
                get
                {
                    if (Volatile.Read(ref storage) is List<object> list) return list;
                    lock (this)
                    {
                        if (storage is NumericList numbers) Volatile.Write(ref storage, numbers.Box());
                        else if (storage is SplitFields fields) Volatile.Write(ref storage, fields.Box());
                        else if (storage is RangeStrings texts) Volatile.Write(ref storage, texts.Box());
                        return (List<object>)storage;
                    }
                }
            }
            public volatile bool Shared;

            public List<object> HandOut()
            {
                Shared = true;
                return List;
            }
        }

        /// <summary>
        /// Text only its variable holds, built by <c>$text += '...'</c> (see <see cref="Scope.TryAppend"/>). It is made
        /// into a string when the variable is read, and kept until the next <c>+=</c>; a string never changes, so one
        /// handed out stays as it was.
        /// </summary>
        internal sealed class OwnedText
        {
            public OwnedText(string start, string more)
            {
                MemoryGuard.Before(((long)start.Length + more.Length) * 2 * sizeof(char));
                Builder = new StringBuilder(start, Math.Max(16, (start.Length + more.Length) * 2));
                Builder.Append(more);
            }

            public readonly StringBuilder Builder;
            private string made;

            // A flag set with one compare-and-swap rather than a lock: `$text += piece` in a loop takes it on every turn,
            // and a monitor or a Lock, which look up the thread they are on each time, cost about a tenth of such a
            // loop. Nothing here takes it twice, and it is held only for an append or a ToString.
            private int busy;

            private void Enter()
            {
                if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) Wait();
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            private void Wait()
            {
                var spin = new SpinWait();
                while (Interlocked.CompareExchange(ref busy, 1, 0) != 0) spin.SpinOnce();
            }

            private void Leave() => Volatile.Write(ref busy, 0);

            public StringBuilder BeginBatch()
            {
                Enter();
                made = null;
                return Builder;
            }

            public void EndBatch() => Leave();

            public int Length
            {
                get
                {
                    Enter();
                    try
                    {
                        return Builder.Length;
                    }
                    finally
                    {
                        Leave();
                    }
                }
            }

            /// <summary>
            /// The length without the lock, for a check against the limit before an append: another thread's append in
            /// between can only have made it longer than read, by one piece at most.
            /// </summary>
            public int LengthRoughly => Builder.Length;

            public void Append(string more)
            {
                Enter();
                try
                {
                    Builder.Append(more);
                    made = null;
                }
                finally
                {
                    Leave();
                }
            }

            public string Value
            {
                get
                {
                    Enter();
                    try
                    {
                        if (made == null) MemoryGuard.Before((long)Builder.Length * sizeof(char));
                        return made ??= Builder.ToString();
                    }
                    finally
                    {
                        Leave();
                    }
                }
            }
        }

        /// <summary>
        /// A number only its variable holds, made by <c>$x += n</c> (see <see cref="Scope.TryUpdateNumber"/>), so the next
        /// <c>+= n</c> changes it in place rather than making a new boxed number. Reading the variable gives the number.
        /// </summary>
        internal sealed class OwnedNumber
        {
            public OwnedNumber(double value) => Value = value;

            public double Value;
        }

        /// <summary>
        /// The items <c>list += value</c> adds: a plain list's own items, or the value alone. Null for a list of
        /// another kind, which the long way joins.
        /// </summary>
        internal static List<object> ItemsOf(object value)
        {
            if (Ownership.IsPlainList(value)) return (List<object>)value;
            if (Values.Unwrap(value) is List<object>) return null;
            return new List<object>(1) { value };
        }

        /// <summary>The text <c>text += value</c> adds, for text or a number; null for anything else.</summary>
        internal static string TextOf(object value) => value switch
        {
            string text => text,
            double number => Values.ToStr(number),
            _ => null,
        };

        /// <summary>
        /// What a variable holding <paramref name="stored"/> holds after <c>+= items</c>, as <c>$x = $x + items</c> would
        /// leave it: an owned list the items were added to in place, or a copy it now owns. Null when the long way must
        /// do it: a list of another kind, or past the limits <c>+</c> has.
        /// </summary>
        internal static object Appended(object stored, List<object> items)
        {
            if (stored is OwnedList owned && !owned.Shared)
            {
                if ((long)owned.List.Count + items.Count > Interpreter.MaxJoinedItems) return null;
                if (items.Count == 1 && items.GetType() == typeof(List<object>)) owned.List.Add(items[0]);
                else owned.List.AddRange(items);
                return owned;
            }
            // A copy the variable owns (see Ownership) takes the items in place too.
            if (stored is WritableList own && Ownership.Owns(Ownership.Variable, own))
            {
                if ((long)own.Count + items.Count > Interpreter.MaxJoinedItems) return null;
                own.AddRange(items);
                return own;
            }
            List<object> current = stored is OwnedList shared ? shared.List : stored as List<object>;
            if (current == null || !Ownership.IsPlainList(current) || (long)current.Count + items.Count > Interpreter.MaxJoinedItems) return null;
            MemoryGuard.Before(((long)current.Count + items.Count) * 2 * IntPtr.Size);
            var grown = new List<object>(Math.Max(4, (current.Count + items.Count) * 2));
            grown.AddRange(current);
            grown.AddRange(items);
            return new OwnedList(grown);
        }

        /// <summary>As <see cref="Appended"/> for text: the text built up in place, or a new one; null past the limit.</summary>
        internal static object AppendedText(object stored, string more)
        {
            if (stored is OwnedText built)
            {
                if ((long)built.Length + more.Length > Interpreter.MaxRepeatedLength) return null;
                built.Append(more);
                return built;
            }
            if (stored is not string start || (long)start.Length + more.Length > Interpreter.MaxRepeatedLength) return null;
            return new OwnedText(start, more);
        }

        /// <summary>
        /// <c>stored += value</c> done in place where it can be, for a variable with no declared type: the value to keep,
        /// or null when the long way must do it.
        /// </summary>
        internal static object Appended(object stored, object value) => stored switch
        {
            OwnedList or List<object> => ItemsOf(value) is { } items ? Appended(stored, items) : null,
            OwnedText or string => TextOf(value) is { } more ? AppendedText(stored, more) : null,
            _ => null,
        };

        /// <summary>What a stored value reads as: an owned list or text is handed out as a plain one.</summary>
        internal static object Read(object stored) => stored switch
        {
            OwnedList list => list.HandOut(),
            OwnedText text => text.Value,
            SplitFields prefix => prefix.Prefix.ToString(),
            OwnedNumber number => Boxes.Of(number.Value),
            _ => stored,
        };

        /// <summary>The value as stored, owned list or text included.</summary>
        public bool TryGetStored(string name, out object value) => TryGetRaw(name, out value);

        /// <summary>
        /// Moves on before a script function held here is set to something else, and when the set is cleared or filled:
        /// a call that remembers finding a function here can tell the name still holds it without looking it up again
        /// (see <see cref="Scope.SeenFunction"/>). Adding a name or setting one that held anything else can't change it.
        /// </summary>
        internal long Version;

        public int Count
        {
            get
            {
                Table t = Volatile.Read(ref table);
                return t.Map?.Count ?? t.Count;
            }
        }

        public bool TryGetValue(string name, out object value)
        {
            if (!TryGetRaw(name, out value)) return false;
            value = Read(value);
            return true;
        }

        // Takes no lock, and leaves an owned value as it is.
        private bool TryGetRaw(string name, out object value)
        {
            Table t = Volatile.Read(ref table);
            if (t.Map != null) return t.Map.TryGetValue(name, out value);
            string[] names = t.Names;
            for (int i = 0; i < t.Count; i++)
            {
                string n = names[i];
                if (ReferenceEquals(n, name) || n.Length == name.Length && n.Length != 0 && n[0] == name[0] && string.Equals(n, name, StringComparison.Ordinal))
                {
                    value = t.ValueAt(i);
                    return true;
                }
            }
            value = null;
            return false;
        }

        public bool ContainsKey(string name) => TryGetRaw(name, out _);

        /// <summary>
        /// Where a name already here keeps its value, to read and set with one look; a null reference when it isn't
        /// here (see <see cref="Unsafe.IsNullRef"/>). The caller holds the lock, and sets only a plain value through it.
        /// </summary>
        internal ref object Place(string name)
        {
            Table t = table;
            if (t.Map != null) return ref CollectionsMarshal.GetValueRefOrNullRef(t.Map, name);
            string[] names = t.Names;
            for (int i = 0; i < t.Count; i++)
            {
                string n = names[i];
                if (ReferenceEquals(n, name) || n.Length == name.Length && n.Length != 0 && n[0] == name[0] && string.Equals(n, name, StringComparison.Ordinal)) return ref t.ValueAt(i);
            }
            return ref Unsafe.NullRef<object>();
        }

        /// <summary>
        /// <see cref="TryGetValue"/> for a name kept by reference (interned), asking first at <paramref name="hint"/>,
        /// which is set to where it was found: the names are distinct, so the one found there is the one.
        /// </summary>
        public bool TryGetValueAt(string name, ref int hint, out object value)
        {
            Table t = Volatile.Read(ref table);
            if (t.Map == null)
            {
                int at = hint;
                if ((uint)at < (uint)t.Count && ReferenceEquals(t.Names[at], name))
                {
                    value = Read(t.ValueAt(at));
                    return true;
                }
                string[] names = t.Names;
                for (int i = 0; i < t.Count; i++)
                {
                    string n = names[i];
                    if (ReferenceEquals(n, name) || n.Length == name.Length && n.Length != 0 && n[0] == name[0] && string.Equals(n, name, StringComparison.Ordinal))
                    {
                        hint = i;
                        value = Read(t.ValueAt(i));
                        return true;
                    }
                }
                value = null;
                return false;
            }
            if (!t.Map.TryGetValue(name, out value)) return false;
            value = Read(value);
            return true;
        }

        /// <summary>Sets a variable. The caller holds the scope's lock.</summary>
        public object this[string name]
        {
            set
            {
                Table t = table;
                if (t.Map != null)
                {
                    if (t.Map.TryGetValue(name, out object old))
                    {
                        if (old is UserFunction) Version++;
                        t.Map[name] = value;
                        return;
                    }
                    var grown = new Dictionary<string, object>(t.Map, StringComparer.Ordinal) { [name] = value };
                    Volatile.Write(ref table, new Table(null, null, 0, grown));
                    return;
                }
                for (int i = 0; i < t.Count; i++)
                {
                    if (string.Equals(t.Names[i], name, StringComparison.Ordinal))
                    {
                        if (t.ValueAt(i) is UserFunction) Version++;
                        t.ValueAt(i) = value;
                        return;
                    }
                }
                if (t.Count >= Small)
                {
                    var map = new Dictionary<string, object>(Math.Max(Small * 2, t.Count + 1), StringComparer.Ordinal);
                    for (int i = 0; i < t.Count; i++) map[t.Names[i]] = t.ValueAt(i);
                    map[name] = value;
                    Volatile.Write(ref table, new Table(null, null, 0, map));
                    return;
                }
                string[] names = t.Names;
                object[] values = t.Values;
                if (names == null)
                {
                    names = new string[4];
                    values = new object[4];
                }
                else if (t.Count == names.Length)
                {
                    Array.Resize(ref names, Small);
                    Array.Resize(ref values, Small);
                    if (t is Single single) values[0] = single.Value;
                }
                // Past the published count, so no reader looks at these slots until the new table is out.
                names[t.Count] = name;
                values[t.Count] = value;
                Volatile.Write(ref table, new Table(names, values, t.Count + 1, null));
            }
        }

        public void Clear()
        {
            Version++;
            Volatile.Write(ref table, Table.Empty);
        }

        /// <summary>
        /// Fills an empty set with distinct names and their values in one go. The names array is shared and never
        /// written: it is exactly as long as the count, so a name added later copies it first.
        /// </summary>
        public bool TryFill(string[] names, object[] values)
        {
            if (table.Count != 0 || table.Map != null || names.Length == 0) return false;
            if (names.Length > FilledSmall)
            {
                // Past a few, straight into the dictionary they would end up in one by one.
                var map = new Dictionary<string, object>(names.Length, StringComparer.Ordinal);
                for (int i = 0; i < names.Length; i++) map.Add(names[i], values[i]);
                Version++;
                Volatile.Write(ref table, new Table(null, null, 0, map));
                return true;
            }
            Version++;
            Volatile.Write(ref table, new Table(names, values, names.Length, null));
            return true;
        }

        public IEnumerable<string> Keys => this.Select(entry => entry.Key);

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator()
        {
            Table t = Volatile.Read(ref table);
            if (t.Map != null)
            {
                foreach (KeyValuePair<string, object> entry in t.Map) yield return new KeyValuePair<string, object>(entry.Key, Read(entry.Value));
                yield break;
            }
            for (int i = 0; i < t.Count; i++) yield return new KeyValuePair<string, object>(t.Names[i], Read(t.ValueAt(i)));
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
