using KScript.Metadata;

namespace KScript.Runtime
{
    // Store the recipe, never a live enumerator. Each terminal operation starts a fresh traversal.
    internal sealed class SequenceValue(IEnumerable<object> items, int depth = 0, int? pickWidth = null, bool containsPicks = false, bool automatic = false) : IKObject
    {
        internal IEnumerable<object> Items { get; } = items;
        internal bool Automatic { get; } = automatic;
        internal bool ContainsPicks { get; } = containsPicks;
        internal int? PickWidth { get; } = pickWidth;
        internal Func<object> CountPicks { get; init; }
        internal object Count() => CountPicks?.Invoke() ?? (double)Items.LongCount();

        internal SequenceValue Then(IEnumerable<object> next, int? width = null, bool picks = false, Func<object> countPicks = null)
        {
            // An arbitrarily long chain built in a loop would otherwise nest MoveNext calls until the stack runs out.
            if (depth >= 256) throw new KScriptException("Too many lazy steps. Use ->to_list() before starting another sequence.", ErrorTypes.Limit);
            return new SequenceValue(next, depth + 1, width, ContainsPicks || picks, Automatic) { CountPicks = countPicks };
        }

        internal List<object> Collect()
        {
            if (!ContainsPicks) return Items.ToList();
            var result = new List<object>();
            foreach (object item in Items)
            {
                if (result.Count >= CorePackage.MaxArrangements)
                    throw new KScriptException("A list can hold at most 1,000,000 generated picks. Use ->take() or ->find() first.", ErrorTypes.Limit);
                result.Add(item);
            }
            return result;
        }

        public string TypeName => KType.Sequence;
        public string ToText() => TypeName;
        public bool TryGetMember(string name, out object value) { value = null; return false; }
        public bool TryCallMethod(CallContext call, string name, out object result) { result = null; return false; }
    }

    public sealed partial class CorePackage
    {
        private static void RegisterLazyMethods(PackageBuilder p)
        {
            const string s = KType.Sequence;
            p.Method(KType.List, "eager", "", "Force the next list operation to run eagerly.", KType.List, (t, c) => Ownership.Share(t));
            p.Method(KType.List, "lazy", "", "A sequence that runs only when read. Each read starts again. Use ->to_list() to save the result.", s,
                (t, c) => new SequenceValue(L(Ownership.Share(t)), pickWidth: L(t).FirstOrDefault() is Arrangement a ? a.Count : null));
            p.Method(s, "filter", "fn(item, index?)", "Keep matching items as they are read.", s, (t, c) =>
            {
                var source = (SequenceValue)t;
                return source.Then(Transform(source.Items, c, filter: true), source.PickWidth);
            });
            p.Method(s, "map", "fn(item, index?)", "Transform each item as it is read.", s, (t, c) =>
            {
                var source = (SequenceValue)t;
                return source.Then(Transform(source.Items, c, filter: false));
            });
            p.Method(s, "take", "count: number", "Read at most count items.", s, (t, c) =>
            {
                var source = (SequenceValue)t;
                var prefix = source.Then(source.Items.Take(c.Int(0)), source.PickWidth);
                return source.Automatic ? prefix.Collect() : prefix;
            });
            p.Method(s, "skip", "count: number", "Skip the first count items.", s, (t, c) =>
            {
                var source = (SequenceValue)t;
                return source.Then(source.Items.Skip(c.Int(0)), source.PickWidth);
            });
            p.Method(s, "sort", "compare?: fn(a, b), by?: fn(item), order?: asc|desc", "Read all items before giving them in sorted order.", s, (t, c) =>
            {
                var source = (SequenceValue)t;
                return source.Then(Sorted(source, c), source.PickWidth);
            });
            p.Method(s, "combinations", "size: number", "Generate each combination as needed.", s, (t, c) => Picks((SequenceValue)t, c, false));
            p.Method(s, "permutations", "size?: number", "Generate each permutation as needed.", s, (t, c) => Picks((SequenceValue)t, c, true));

            p.Method(s, "first", "", "The first item, or null.", KType.Any, (t, c) => ((SequenceValue)t).Items.FirstOrDefault());
            p.Method(s, "find", "fn(item, index?)", "Stop at the first matching item, or return null.", KType.Any,
                (t, c) => Transform(((SequenceValue)t).Items, c, filter: true).FirstOrDefault());
            p.Method(s, "any", "fn(item, index?)?", "True if any item matches, or if there are items when no function is given.", KType.Bool,
                (t, c) => c.Has(0) ? Transform(((SequenceValue)t).Items, c, filter: true).Any() : ((SequenceValue)t).Items.Any());
            p.Method(s, "count", "", "The number of items.", KType.Number, (t, c) => ((SequenceValue)t).Count());
            p.Method(s, "sum", "fn(item)?", "The total of the items (or of fn for each item).", KType.Number,
                (t, c) => Fold(((SequenceValue)t).Items, c, "+", 0.0));
            p.Method(s, "eager", "", "Save the items in a list and force the next operation to run eagerly.", KType.List, (t, c) => ((SequenceValue)t).Collect());
            p.Method(s, "to_list", "", "Read the sequence once and save its items in a list.", KType.List, (t, c) => ((SequenceValue)t).Collect());

            p.Examples(
                ("list->eager", "[1, 2, 3]->eager()"),
                ("sequence->eager", "[1, 2, 3]->lazy()->take(2)->eager()"),
                ("list->lazy", "[1, 2, 3]->lazy()->first()"),
                ("sequence->filter", "[1, 2, 3]->lazy()->filter(fn(n) => $n > 1)->to_list()"),
                ("sequence->map", "[1, 2, 3]->lazy()->map(fn(n) => $n * 2)->first()"),
                ("sequence->take", "[1, 2, 3]->lazy()->take(2)->to_list()"),
                ("sequence->skip", "[1, 2, 3]->lazy()->skip(1)->first()"),
                ("sequence->sort", "[3, 1, 2]->lazy()->sort()->first()"),
                ("sequence->combinations", "[1, 2, 3]->lazy()->combinations(2)->first()"),
                ("sequence->permutations", "[1, 2, 3]->lazy()->permutations()->first()"),
                ("sequence->first", "[1, 2, 3]->lazy()->first()"),
                ("sequence->find", "[1, 2, 3]->lazy()->find(fn(n) => $n > 1)"),
                ("sequence->any", "[1, 2, 3]->lazy()->any(fn(n) => $n > 1)"),
                ("sequence->count", "[1, 2, 3]->lazy()->count()"),
                ("sequence->sum", "[1, 2, 3]->lazy()->sum()"),
                ("sequence->to_list", "[1, 2, 3]->lazy()->take(2)->to_list()"));
        }

        private static SequenceValue Picks(SequenceValue source, CallContext c, bool permutations)
        {
            int? size = permutations && c.Arg(0) == null ? null : c.Int(0);
            if (size < 0) throw c.Error($"{c.Display} needs a size of 0 or more, not {size}.", ErrorTypes.Argument);
            // Only a direct list has a known length without running any earlier callbacks.
            int? length = (source.Items as List<object>)?.Count;
            return source.Then(new PickSequence(source.Items, size, permutations, c), size ?? length ?? -1, picks: true,
                countPicks: length is int n ? () => CountArrangements(n, size ?? n, permutations, c) : null);
        }

        private static IEnumerable<object> Sorted(SequenceValue source, CallContext c)
        {
            foreach (object item in SortItems(source.Collect(), c)) yield return item;
        }

        private static IEnumerable<object> Transform(IEnumerable<object> items, CallContext c, bool filter) =>
            filter && items is PickSequence picks ? picks.Matching(c) : TransformEach(items, c, filter, null, null);

        private static IEnumerable<object> TransformEach(IEnumerable<object> items, CallContext c, bool filter, ICallable fn, Lambda.PlainRun run)
        {
            fn ??= c.Fn(0);
            run ??= (fn as Lambda)?.StartPlainRun(c.Interpreter);
            int index = 0;
            foreach (object item in items)
            {
                c.Interpreter.Step();
                object result = run != null && Lambda.PlainRun.Takes(item) ? run.Call(item, index) : Apply(c, fn, item, index);
                index++;
                if (!filter) yield return result;
                else if (Values.Truthy(result)) yield return item;
            }
        }
    }
}
