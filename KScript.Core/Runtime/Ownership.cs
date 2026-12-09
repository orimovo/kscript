using System.Runtime.CompilerServices;
using KScript.Syntax.Text;
using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    /// <summary>
    /// A value a script can change in place: a list or map made by a copy (see <see cref="Ownership"/>), a record or a
    /// graph. <see cref="Owner"/> says who holds it: null while nothing has claimed it, <see cref="Ownership.Variable"/>
    /// for a variable, the list, map or record it is an item of, or <see cref="Ownership.Shared"/> once two may hold it.
    /// </summary>
    internal interface IOwned
    {
        object Owner { get; set; }

        /// <summary>True once an item of this one is owned by it (see <see cref="Ownership.WritableItem"/>).</summary>
        bool Holds { get; set; }
    }

    /// <summary>
    /// A list a change copied, so that it has one holder. It is a list like any other: only <see cref="Ownership"/>
    /// reads <see cref="Owner"/>.
    /// </summary>
    public sealed class WritableList : List<object>, IOwned
    {
        internal WritableList(int capacity) : base(capacity)
        {
        }

        internal WritableList(IEnumerable<object> items) : base(items)
        {
        }

        internal object Owner;
        internal bool Holds;

        object IOwned.Owner
        {
            get => Owner;
            set => Owner = value;
        }

        bool IOwned.Holds
        {
            get => Holds;
            set => Holds = value;
        }
    }

    /// <summary>A map a change copied, so that it has one holder (see <see cref="WritableList"/>).</summary>
    public sealed class WritableMap : ScriptMap, IOwned
    {
        internal WritableMap(ScriptMap from) : base(from, from.Comparer)
        {
        }

        internal object Owner;
        internal bool Holds;

        object IOwned.Owner
        {
            get => Owner;
            set => Owner = value;
        }

        bool IOwned.Holds
        {
            get => Holds;
            set => Holds = value;
        }
    }

    /// <summary>
    /// Lists, maps, records and graphs are values: <c>$b = $a</c> then <c>$b[0] = 9</c> leaves <c>$a</c> as it was,
    /// and so does a change to a function's parameter, a loop's item or a record's field read into a variable.
    /// <para>
    /// Nothing is copied when it is shared. A change is made in place only when the thing changed has one holder:
    /// a variable (<see cref="Variable"/>) or the list, map or record it is an item of. Anything else (a list a method
    /// made, one two variables hold) is copied by the change, and the copy, which has one holder, goes where it was
    /// read from; the next change is made in place. So a loop setting <c>$counts[$i]</c> copies the list at most once.
    /// </para>
    /// <para>
    /// Only the copy a change makes has an owner: nothing else is ever changed in place, so a list a built-in made,
    /// or one it keeps hold of, is never changed under it. Putting an owned value anywhere else (another variable, a
    /// list, a record's field) or handing it to a function or a built-in marks it <see cref="Shared"/>
    /// (<see cref="Share"/>), after which a change through any holder copies it again.
    /// </para>
    /// </summary>
    internal static class Ownership
    {
        /// <summary>The owner of what one variable holds.</summary>
        internal static readonly object Variable = new object();

        /// <summary>The owner of what more than one place may hold: changing it copies it.</summary>
        internal static readonly object Shared = new object();

        /// <summary>
        /// A value put somewhere new (a variable, a list, a map, a record's field) or handed to a function or a built-in:
        /// whoever held it may no longer be the only holder, so the next change, through either, copies it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static object Share(object value)
        {
            // Numbers, text and flags first: asking an object for an interface it lacks walks its interfaces.
            if (value is double or string or bool) return value;
            // A plain map or list owns nothing either, and the exact type is one compare where the interface is a walk.
            if (value != null && (value.GetType() == typeof(ScriptMap) || value.GetType() == typeof(List<object>))) return value;
            if (value is IOwned owned && owned.Owner != null) owned.Owner = Shared;
            return value;
        }

        /// <summary>Each item of a new list, which holds them as well as wherever they came from.</summary>
        internal static void ShareItems(IReadOnlyList<object> items)
        {
            for (int i = 0; i < items.Count; i++) Share(items[i]);
        }

        /// <summary>The graph methods that change the graph they are called on (see GraphValue.Become), unless given new.</summary>
        internal static readonly HashSet<string> GraphChanges = new HashSet<string>(StringComparer.Ordinal) { "add", "connect", "disconnect", "remove" };

        // A record method's declaration and whether it sets a field of the record (see ChangesReceiver).
        private static readonly ConditionalWeakTable<MarkupElement, object> setsFields = new ConditionalWeakTable<MarkupElement, object>();

        // .name = v, .name[i] += v, .name.inner = v, and .other(...) (a method of the record's own, which may set one).
        private static readonly System.Text.RegularExpressions.Regex FieldChange = new System.Text.RegularExpressions.Regex(
            @"(?<![\w$)\]}'""])\.[A-Za-z_]\w*(?:\s*\[[^\]\n]*\]|\.[A-Za-z_]\w*)*\s*(?:(?:[-+*/%]|\*\*|%%|~/|\?\?)?=(?!=)|\()",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// True when <c>value-&gt;name()</c> changes <paramref name="value"/> itself, so that a variable that doesn't
        /// own it yet takes a copy first (see Interpreter.WritableThrough): a graph's add, connect, disconnect and
        /// remove, and a method of a record's own type that sets one of its fields.
        /// </summary>
        internal static bool ChangesReceiver(object value, string name)
        {
            switch (value)
            {
                case GraphValue:
                    return GraphChanges.Contains(name);
                case Record record when record.Type.OwnMethods.TryGetValue(name, out MarkupElement method):
                {
                    object known = setsFields.GetValue(method, declaration =>
                    {
                        string text = record.Type.MethodOwner(name, declaration).Module?.Source?.Text;
                        TextSpan span = declaration.Span;
                        bool sets = text == null || span.Start < 0 || span.End > text.Length
                            || FieldChange.IsMatch(text.Substring(span.Start, span.Length));
                        return sets ? Boxes.True : Boxes.False;
                    });
                    return ReferenceEquals(known, Boxes.True);
                }
            }
            return false;
        }

        /// <summary>
        /// After a built-in method ran on <paramref name="target"/>: what it was given may be kept in what it gave back
        /// (<c>-&gt;push($row)</c>), and so may the target's own items (<c>-&gt;filter()</c> gives some of them back in a
        /// new list), or the target itself.
        /// </summary>
        internal static void AfterMethod(object target, CallContext call, object result)
        {
            // A graph's add or connect gives back the graph it changed, which stays where it is.
            if (target is IOwned owned && (ReferenceEquals(result, target) && !(target is GraphValue && GraphChanges.Contains(call.Name))
                || owned.Holds && result is List<object> or ScriptMap or IKObject or SetValue))
                Share(target);
            AfterCall(call);
        }

        /// <summary>After a built-in command or function: what it was given may be kept.</summary>
        internal static void AfterCall(CallContext call)
        {
            if (call == null) return;
            IReadOnlyList<object> args = call.Args;
            for (int i = 0; i < args.Count; i++) Share(args[i]);
            if (call.Named.Count == 0) return;
            foreach (object value in call.Named.Values) Share(value);
        }

        /// <summary>
        /// True when <paramref name="value"/> can be changed in place by <paramref name="holder"/>: a variable
        /// (<see cref="Variable"/>), or the list, map or record it is an item of.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Owns(object holder, object value) => value is IOwned owned && ReferenceEquals(owned.Owner, holder);

        /// <summary>A list as plain as a script makes one: its own, or a copy a change made.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsPlainList(object value) => value != null && (value.GetType() == typeof(List<object>) || value.GetType() == typeof(WritableList));

        /// <summary>A map as plain as a script makes one: its own, or a copy a change made.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsPlainMap(object value) => value != null && (value.GetType() == typeof(ScriptMap) || value.GetType() == typeof(WritableMap));

        /// <summary>True for a value a change copies when it isn't owned: a list, a plain map, a record or a graph.</summary>
        internal static bool Copies(object value) => value switch
        {
            Record record => !record.Type.IsHandle,
            WritableList or WritableMap or GraphValue => true,
            List<object> list => list.GetType() == typeof(List<object>) || list is Arrangement,
            ScriptMap map => map.GetType() == typeof(ScriptMap),
            _ => false,
        };

        /// <summary>
        /// <paramref name="value"/> as <paramref name="holder"/> may change it: itself when it owns it, else a copy it
        /// owns, which the caller puts where <paramref name="value"/> was read from. Anything that isn't a list, map,
        /// record or graph comes back as it is.
        /// </summary>
        internal static object Writable(object holder, object value)
        {
            if (value is IOwned owned && ReferenceEquals(owned.Owner, holder) || !Copies(value)) return value;
            object copy = CopyOf(value);
            if (copy is IOwned made) made.Owner = holder;
            return copy;
        }

        /// <summary>One level of <paramref name="value"/> copied; the items are the same items, which the copy doesn't own.</summary>
        internal static object CopyOf(object value)
        {
            switch (value)
            {
                case Record record:
                    return record.ShallowCopy();
                case GraphValue graph:
                    return graph.Copy();
                case List<object> list when list.GetType() == typeof(List<object>) || list is WritableList or Arrangement:
                {
                    var copy = new WritableList(Math.Max(4, list.Count));
                    copy.AddRange(list);
                    if (list.Count == 0) ListFilters.RememberEmptyType(copy, ListFilters.DeclaredElementType(list));
                    return copy;
                }
                case ScriptMap map when map.GetType() == typeof(ScriptMap) || map is WritableMap:
                    return new WritableMap(map);
                default:
                    return value;
            }
        }

        /// <summary>
        /// The item at <paramref name="key"/> of <paramref name="container"/> (which its holder may change), as the
        /// container may change it: copied into place first when the container doesn't own it. Null when there is
        /// no such item, or it isn't a list, map, record or graph, which the caller reads the usual way.
        /// </summary>
        internal static object WritableItem(object container, object key)
        {
            object item;
            switch (container)
            {
                case List<object> list:
                {
                    if (key is not double d || d != Math.Floor(d)) return null;
                    int i = d < 0 ? (int)d + list.Count : (int)d;
                    if (i < 0 || i >= list.Count) return null;
                    item = list[i];
                    if (!Copies(item) || Owns(container, item)) return item;
                    object copy = Writable(container, item);
                    list[i] = copy;
                    if (container is IOwned listHolder) listHolder.Holds = true;
                    return copy;
                }
                case ScriptMap map:
                {
                    if (key is not string name || !map.TryGetValue(name, out item)) return null;
                    if (!Copies(item) || Owns(container, item)) return item;
                    object copy = Writable(container, item);
                    map[name] = copy;
                    if (container is IOwned mapHolder) mapHolder.Holds = true;
                    return copy;
                }
            }
            return null;
        }
    }
}
