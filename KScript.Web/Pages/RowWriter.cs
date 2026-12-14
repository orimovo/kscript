using System;
using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using KScript.Runtime;

namespace KScript.Pages
{
    /// <summary>
    /// Where the rows of a loop (see <see cref="PageRenderer.Row"/>) are written before they go into the page, all at
    /// once: copying short texts into one array costs a fraction of a <see cref="StringBuilder"/> append each, and a
    /// loop of a hundred rows makes five hundred of them. Each thread keeps one, so a page makes none.
    /// </summary>
    internal sealed class RowWriter
    {
        [ThreadStatic] private static RowWriter spare;

        // Kept only while this small, so each thread holds at most this much between pages.
        private const int SpareChars = 64 * 1024;

        private char[] buffer = new char[4096];
        private int length;

        /// <summary>How many characters are written and not yet flushed.</summary>
        public int Length => length;

        /// <summary>Past this many characters a loop flushes what it has written (see PageRenderer.RenderFor).</summary>
        public const int FlushAt = 32 * 1024;

        /// <summary>This thread's writer, empty; give it back with <see cref="Give"/>.</summary>
        public static RowWriter Take()
        {
            RowWriter writer = spare ?? new RowWriter();
            spare = null;
            writer.length = 0;
            return writer;
        }

        public static void Give(RowWriter writer)
        {
            if (writer.buffer.Length <= SpareChars) spare = writer;
        }

        /// <summary>Moves what has been written into <paramref name="sb"/>.</summary>
        public void FlushTo(StringBuilder sb)
        {
            if (length == 0) return;
            MemoryGuard.Before(((long)sb.Length + length) * sizeof(char));
            sb.Append(buffer, 0, length);
            length = 0;
        }

        public void InsertInto(StringBuilder page, int offset) => page.Insert(offset, buffer, 0, length);

        // Copy the prefix, rows and suffix once each, without re-reading any map
        // values or charging the interpreter for another pass through the loop.
        public string FinishPage(StringBuilder page, int offset) =>
            string.Create(checked(page.Length + length), (page, offset, rows: this), static (output, state) =>
            {
                var (page, offset, rows) = state;
                page.CopyTo(0, output, offset);
                rows.buffer.AsSpan(0, rows.length).CopyTo(output[offset..]);
                page.CopyTo(offset, output[(offset + rows.length)..], page.Length - offset);
            });

        /// <summary>One row of a loop for a plain map item: the same text as rendering the row's plan with the item in scope.</summary>
        public void Row(PageRenderer.Row row, ScriptMap item)
        {
            var slots = row.Slots;
            Row(row, item, ref slots);
        }

        // Keep the resolved field positions local to a render. Concurrent requests can
        // have different column orders even when rendering the same compiled template.
        public void Row(PageRenderer.Row row, ScriptMap item, ref PageRenderer.RowSlots slots)
        {
            string[] texts = row.Texts, fields = row.Fields;
            bool[] html = row.Html;
            // A loop's items are mostly maps one literal made, which share its names: a field is then at the same place
            // in each of them, found once for the row rather than looked for in every item.
            int[] at = null;
            string[] names = item.SharedNames;
            if (names != null)
            {
                if (slots == null || slots.Names != names)
                {
                    // A new query produces a new names array. Reuse the compiled positions
                    // when the names still match, comparing only on a change of array.
                    int[] positions = slots != null && names.AsSpan().SequenceEqual(slots.Names)
                        ? slots.At : Locate(fields, names);
                    row.Slots = slots = new PageRenderer.RowSlots(names, positions);
                }
                at = slots.At;
            }
            Text(texts[0]);
            if (at != null)
            {
                for (int i = 0; i < at.Length; i++)
                {
                    int slot = at[i];
                    Value(slot == WholeItem ? item : item.SharedValue(slot), html[i], texts[i + 1]);
                }
                return;
            }
            for (int i = 0; i < fields.Length; i++)
            {
                string field = fields[i];
                Value(field == null ? item : item.TryGetValue(field, out object found) ? found : null, html[i], texts[i + 1]);
            }
        }

        // -1 denotes a field absent from the shared names.
        private const int WholeItem = -2;

        private static int[] Locate(string[] fields, string[] names)
        {
            var at = new int[fields.Length];
            for (int i = 0; i < fields.Length; i++) at[i] = fields[i] == null ? WholeItem : Array.IndexOf(names, fields[i]);
            return at;
        }

        // Short texts (most of a row: "<li>", ": ", a number, a name) are copied without a call (see Values.CopyChars).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Text(string text)
        {
            int count = text.Length;
            int at = length;
            if (buffer.Length - at < count) Grow(count);
            Values.CopyChars(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), at), ref MemoryMarshal.GetReference(text.AsSpan()), count);
            length = at + count;
        }

        // Copy a field and its trailing literal with one capacity check and cursor update.
        // Keep formatting and expanding entities off the common path.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Value(object value, bool html, string suffix)
        {
            string text;
            if (value is string str)
            {
                if (html && Values.NeedsEscape(str))
                {
                    Escaped(str);
                    Text(suffix);
                    return;
                }
                text = str;
            }
            else if (value is double d && Values.IsWhole(d) && Values.WholeText((long)d) is string digits)
                text = digits;
            else
            {
                OtherValue(value, html);
                Text(suffix);
                return;
            }

            int count = checked(text.Length + suffix.Length);
            int at = length;
            if (buffer.Length - at < count) Grow(count);
            ref char target = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), at);
            Values.CopyChars(ref target, ref MemoryMarshal.GetReference(text.AsSpan()), text.Length);
            Values.CopyChars(ref Unsafe.Add(ref target, text.Length), ref MemoryMarshal.GetReference(suffix.AsSpan()), suffix.Length);
            length = at + count;
        }

        private void OtherValue(object value, bool html)
        {
            if (value is double d && Values.IsWhole(d))
            {
                if (buffer.Length - length < 24) Grow(24);
                ((long)d).TryFormat(buffer.AsSpan(length), out int written, default, CultureInfo.InvariantCulture);
                length += written;
                return;
            }
            string text = Values.ToStr(value) ?? string.Empty;
            if (html && Values.NeedsEscape(text)) Escaped(text);
            else Text(text);
        }

        private static readonly SearchValues<char> Specials = SearchValues.Create("<>&\"'");

        private void Escaped(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                string entity = text[i] switch
                {
                    '<' => "&lt;",
                    '>' => "&gt;",
                    '&' => "&amp;",
                    '"' => "&quot;",
                    '\'' => "&#39;",
                    _ => null,
                };
                if (entity != null)
                {
                    Text(entity);
                    continue;
                }

                // Only search for a run after seeing an ordinary character.
                // Adjacent entities cost one switch each, even in a short string.
                ReadOnlySpan<char> rest = text.AsSpan(i);
                int next = rest[1..].IndexOfAny(Specials);
                int count = next < 0 ? rest.Length : next + 1;
                if (buffer.Length - length < count) Grow(count);
                rest[..count].CopyTo(buffer.AsSpan(length));
                length += count;
                i += count - 1;
            }
        }

        private void Grow(int needed)
        {
            int size = Math.Max(buffer.Length * 2, checked(length + needed));
            MemoryGuard.Before((long)size * sizeof(char));
            var bigger = new char[size];
            Array.Copy(buffer, bigger, length);
            buffer = bigger;
        }
    }
}
