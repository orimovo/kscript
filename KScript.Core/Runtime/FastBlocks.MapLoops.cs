using System.Globalization;
using KScript.Syntax.Markup;

namespace KScript.Runtime
{
    internal sealed partial class FastBlocks
    {
        // Numeric keys in a range often occupy consecutive map entries. Learn only positions whose actual
        // names match the template. Other keys still use the map's ordinary lookup and insertion order.
        private sealed record NumberedKey(string Prefix, string Suffix, int Modulo)
        {
            internal bool Parse(string key, out int number)
            {
                number = 0;
                int length = key.Length - Prefix.Length - Suffix.Length;
                if (length <= 0 || !key.StartsWith(Prefix, StringComparison.Ordinal) || !key.EndsWith(Suffix, StringComparison.Ordinal)) return false;
                ReadOnlySpan<char> digits = key.AsSpan(Prefix.Length, length);
                if (digits[0] == '+' || (digits[0] == '0' && length > 1) || (digits[0] == '-' && (length < 2 || digits[1] == '0'))) return false;
                return int.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)
                    && digits.IndexOf('\0') < 0;
            }
        }

        private struct NumberedEntries
        {
            private readonly ScriptMap map;
            private readonly NumberedKey pattern;
            private int first, known;

            internal NumberedEntries(ScriptMap map, NumberedKey pattern)
            {
                this.map = map;
                this.pattern = pattern;
                if (map.Count > 0 && pattern.Parse(map.KeyAt(0), out first)) known = 1;
            }

            internal int Find(int n, out string key)
            {
                long offset = (long)n - first;
                if ((ulong)offset < (uint)known)
                {
                    key = map.KeyAt((int)offset);
                    return (int)offset;
                }
                if (offset == known && known < map.Count && pattern.Parse(map.KeyAt(known), out int next) && next == n)
                {
                    key = map.KeyAt(known);
                    return known++;
                }
                key = string.Concat(pattern.Prefix, n.ToString(CultureInfo.InvariantCulture), pattern.Suffix);
                return known == map.Count ? -1 : map.Find(key);
            }

            internal void Appended(int n)
            {
                if (map.Count == 1) { first = n; known = 1; }
                else if (known == map.Count - 1 && (long)n - first == known) known++;
            }
        }

        // Numeric map totals and histogram updates: the only calls in these bodies are arithmetic on a range
        // index and a constant. This keeps the key-to-position information local to one uninterrupted loop.
        private sealed class NumberedMapLoop(NumberedKey key, int mapSlot, NumberSetStep totalStep, TextSetStep keyStep,
            MapSetStep write, double initial, int operation, double operand)
        {
            internal static NumberedMapLoop Create(LoopStep[] body, int[] own, int loopSlot)
            {
                if (own.Length == 0 && body is [NumberSetStep { Code: 1, Value: MapNumber get } sum] && sum.Only >= 0 && sum.Only != loopSlot
                    && get.Entry.Key is FilledText read && read.NumberKey(loopSlot) is { } lookup)
                    return new(lookup, get.Entry.Slot, sum, null, null, 0, 0, 0);
                // The key can be written in the subscript or assigned to a local first.
                TextSetStep text = body.Length == 2 ? body[0] as TextSetStep : null;
                if (text == null ? body.Length != 1 || own.Length != 0 : own.Length != 1 || text.Local != own[0]) return null;
                var set = (body[^1] is ItemOrMapSetStep both ? both.MapStep : body[^1]) as MapSetStep;
                if (set == null) return null;
                NumberedKey pattern = (text == null ? set.Key as FilledText : text.Template)?.NumberKey(loopSlot);
                if (pattern == null || text != null && (set.Key is not SlotText target || target.First != text.Local)) return null;
                return CreateUpdate(text, set, pattern, loopSlot);
            }

            private static NumberedMapLoop CreateUpdate(TextSetStep text, MapSetStep set, NumberedKey pattern, int loopSlot)
            {
                (int op, NumberNode left, NumberNode right) = set.Value switch
                {
                    AddNumber add => (1, add.left.Node, add.right.Node),
                    SubtractNumber sub => (2, sub.left.Node, sub.right.Node),
                    MultiplyNumber mul => (3, mul.left.Node, mul.right.Node),
                    _ => (0, null, null),
                };
                if (left is not MapNumberOr { Default: ConstantNumber start } old || right is not ConstantNumber change
                    || old.Entry.Slot != set.Slot) return null;
                bool sameKey = text == null ? (old.Entry.Key as FilledText)?.NumberKey(loopSlot) == pattern
                    : old.Entry.Key is SlotText source && source.First == text.Local;
                if (!sameKey) return null;
                return new(pattern, set.Slot, null, text, set, start.Value, op, change.Value);
            }

            internal int Turns(Interpreter interpreter, Module module, ref NumberEnv env, int loopSlot, double first, double step, int total)
            {
                double last = first + (total - 1) * step;
                Cell[] cells = env.Slots;
                if (first != (int)first || step != (int)step || last != (int)last || cells[mapSlot].O is not ScriptMap map
                    || !Ownership.IsPlainMap(map) || !ReferenceEquals(map.Comparer, EqualityComparer<string>.Default)) return 1;
                if (write != null && (map is not WritableMap owned || !ReferenceEquals(owned.Owner, Ownership.Variable)
                    || !write.CanWrite(cells) || keyStep != null && !keyStep.IsLocal(ref env))) return 1;
                if (totalStep != null && cells[totalStep.Only].O != Number) return 1;
                return RunEntries(interpreter, module, cells, map, loopSlot, first, step, total);
            }

            private int RunEntries(Interpreter interpreter, Module module, Cell[] cells, ScriptMap map, int loopSlot, double first, double step, int total)
            {
                var entries = new NumberedEntries(map, key);
                int cursor = (int)(first + step);
                for (int i = 1; i < total; i++, cursor += (int)step)
                {
                    int n = key.Modulo == 0 ? cursor : cursor % key.Modulo;
                    int pos = entries.Find(n, out string name);
                    object old = pos < 0 ? null : map.ValueAt(pos);
                    if (totalStep != null)
                    {
                        if (old is not double d || !NumberOp(1, cells[totalStep.Only].D, d, out double next)) return i;
                        cells[loopSlot].D = cursor;
                        Step(interpreter, module, totalStep.Element);
                        cells[totalStep.Only].D = next;
                    }
                    else
                    {
                        if (old != null && old is not double) return i;
                        if (!NumberOp(operation, old is double d ? d : initial, operand, out double next)) return i;
                        cells[loopSlot].D = cursor;
                        if (keyStep != null)
                        {
                            cells[keyStep.Local].O = Unset;
                            Step(interpreter, module, keyStep.Site);
                            cells[keyStep.Local].O = name;
                        }
                        Step(interpreter, module, write.Site);
                        map.StoreAt(pos, name, Boxes.Of(next));
                        if (pos < 0) entries.Appended(n);
                    }
                }
                return total;
            }
        }
    }
}
