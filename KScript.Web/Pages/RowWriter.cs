using System;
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

        /// <summary>One row of a loop for a plain map item: the same text as rendering the row's plan with the item in scope.</summary>
        public void Row(PageRenderer.Row row, ScriptMap item)
        {
            string[] texts = row.Texts, fields = row.Fields;
            bool[] html = row.Html;
            // A loop's items are mostly maps one literal made, which share its names: a field is then at the same place
            // in each of them, found once for the row rather than looked for in every item.
            int[] at = null;
            string[] names = item.SharedNames;
            if (names != null)
            {
                PageRenderer.RowSlots slots = row.Slots;
                if (slots == null || slots.Names != names) row.Slots = slots = Locate(fields, names);
                at = slots.At;
            }
            Text(texts[0]);
            for (int i = 0; i < fields.Length; i++)
            {
                string field = fields[i];
                object value = field == null ? item
                    : at != null ? item.SharedValue(at[i])
                    : item.TryGetValue(field, out object found) ? found : null;
                Value(value, html[i]);
                Text(texts[i + 1]);
            }
        }

        private static PageRenderer.RowSlots Locate(string[] fields, string[] names)
        {
            var at = new int[fields.Length];
            for (int i = 0; i < fields.Length; i++) at[i] = fields[i] == null ? -1 : Array.IndexOf(names, fields[i]);
            return new PageRenderer.RowSlots(names, at);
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

        /// <summary>A value as <see cref="Values.AppendText"/> writes it.</summary>
        private void Value(object value, bool html)
        {
            switch (value)
            {
                case string text:
                    if (html && Values.NeedsEscape(text)) Escaped(text);
                    else Text(text);
                    return;
                case double d:
                    // A whole number has only digits and a sign: nothing to escape. (long)d == d is false for NaN and
                    // anything out of range, which go the usual way below.
                    long whole = (long)d;
                    if (whole == d && Math.Abs(d) < 9007199254740992d)
                    {
                        if (Values.WholeText(whole) is string known)
                        {
                            Text(known);
                            return;
                        }
                        if (buffer.Length - length < 24) Grow(24);
                        whole.TryFormat(buffer.AsSpan(length), out int written, default, CultureInfo.InvariantCulture);
                        length += written;
                        return;
                    }
                    break;
            }
            string other = Values.ToStr(value);
            Text(html ? Values.HtmlEscape(other) : other);
        }

        private void Escaped(string text)
        {
            foreach (char c in text)
            {
                string entity = c switch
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
                if (length == buffer.Length) Grow(1);
                buffer[length++] = c;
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
