using System.Text;

namespace KScript.Shell
{
    /// <summary>Where <see cref="LineEditor"/> reads keys from: the terminal, or keys a test types.</summary>
    public interface IKeyInput
    {
        /// <summary>The next key, waiting for one.</summary>
        ConsoleKeyInfo ReadKey();

        /// <summary>How many columns the terminal has.</summary>
        int Width { get; }
    }

    /// <summary>The terminal's keys, with Ctrl+C read as a key while a line is edited.</summary>
    public sealed class ConsoleKeys : IKeyInput
    {
        public ConsoleKeyInfo ReadKey()
        {
            bool before = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            try
            {
                return Console.ReadKey(intercept: true);
            }
            finally
            {
                Console.TreatControlCAsInput = before;
            }
        }

        public int Width
        {
            get
            {
                try
                {
                    return Console.WindowWidth > 0 ? Console.WindowWidth : 80;
                }
                catch (IOException)
                {
                    return 80;
                }
            }
        }
    }

    /// <summary>What <see cref="LineEditor.Read"/> gives back besides a line.</summary>
    public enum LineEnd
    {
        /// <summary>Enter: the line is done.</summary>
        Line,

        /// <summary>Ctrl+C: drop what was typed.</summary>
        Cancelled,

        /// <summary>Ctrl+D on an empty line: the input has ended.</summary>
        EndOfInput,
    }

    /// <summary>
    /// Reads one line at a terminal, as a shell does: arrows move and go through earlier lines, Home/End (Ctrl+A,
    /// Ctrl+E) jump, Ctrl+U/Ctrl+K/Ctrl+W delete, Ctrl+L clears the screen and Tab completes a name.
    /// </summary>
    public sealed class LineEditor
    {
        private readonly IKeyInput keys;
        private readonly TextWriter output;
        private readonly List<string> history;
        private readonly Func<string, IEnumerable<string>> complete;

        /// <param name="keys">Where keys come from.</param>
        /// <param name="output">The terminal the line is drawn on.</param>
        /// <param name="history">Earlier lines, oldest first. Up and Down go through them; each line read is added.</param>
        /// <param name="complete">Gives the names that can finish a word (the word as typed so far: <c>$to</c>, <c>gre</c>).</param>
        public LineEditor(IKeyInput keys, TextWriter output, List<string> history, Func<string, IEnumerable<string>> complete = null)
        {
            this.keys = keys;
            this.output = output;
            this.history = history;
            this.complete = complete;
        }

        /// <summary>The longest history kept.</summary>
        public const int HistoryLimit = 1000;

        /// <summary>Reads a line after <paramref name="prompt"/>. <paramref name="visiblePrompt"/> is its length on screen (without colour codes).</summary>
        public (LineEnd End, string Text) Read(string prompt, int visiblePrompt)
        {
            var line = new StringBuilder();
            int cursor = 0;
            int recalled = history.Count;
            string unsaved = string.Empty;
            bool listed = false;
            output.Write(prompt);
            output.Flush();

            void Redraw()
            {
                int width = Math.Max(10, keys.Width);
                // A line longer than the terminal shows the part around the cursor, so it never wraps.
                int room = Math.Max(5, width - visiblePrompt - 1);
                int first = cursor < room ? 0 : cursor - room + 1;
                string shown = line.ToString(first, Math.Min(room, line.Length - first));
                output.Write("\r" + prompt + shown + "\u001b[K");
                int back = shown.Length - (cursor - first);
                if (back > 0) output.Write($"\u001b[{back}D");
                output.Flush();
            }

            while (true)
            {
                ConsoleKeyInfo key = keys.ReadKey();
                bool control = (key.Modifiers & ConsoleModifiers.Control) != 0;
                bool tab = key.Key == ConsoleKey.Tab;
                if (!tab) listed = false;
                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                        output.WriteLine();
                        string text = line.ToString();
                        Remember(text);
                        return (LineEnd.Line, text);
                    case ConsoleKey.C when control:
                        output.WriteLine("^C");
                        return (LineEnd.Cancelled, line.ToString());
                    case ConsoleKey.D when control:
                        if (line.Length == 0)
                        {
                            output.WriteLine();
                            return (LineEnd.EndOfInput, string.Empty);
                        }
                        if (cursor < line.Length) line.Remove(cursor, 1);
                        break;
                    case ConsoleKey.Backspace:
                        if (cursor > 0) line.Remove(--cursor, 1);
                        break;
                    case ConsoleKey.Delete:
                        if (cursor < line.Length) line.Remove(cursor, 1);
                        break;
                    case ConsoleKey.LeftArrow:
                    case ConsoleKey.B when control:
                        if (cursor > 0) cursor--;
                        break;
                    case ConsoleKey.RightArrow:
                    case ConsoleKey.F when control:
                        if (cursor < line.Length) cursor++;
                        break;
                    case ConsoleKey.Home:
                    case ConsoleKey.A when control:
                        cursor = 0;
                        break;
                    case ConsoleKey.End:
                    case ConsoleKey.E when control:
                        cursor = line.Length;
                        break;
                    case ConsoleKey.U when control:
                        line.Remove(0, cursor);
                        cursor = 0;
                        break;
                    case ConsoleKey.K when control:
                        line.Length = cursor;
                        break;
                    case ConsoleKey.W when control:
                    {
                        int start = cursor;
                        while (start > 0 && line[start - 1] == ' ') start--;
                        while (start > 0 && line[start - 1] != ' ') start--;
                        line.Remove(start, cursor - start);
                        cursor = start;
                        break;
                    }
                    case ConsoleKey.L when control:
                        output.Write("\u001b[2J\u001b[H");
                        break;
                    case ConsoleKey.UpArrow:
                    case ConsoleKey.P when control:
                        if (recalled > 0)
                        {
                            if (recalled == history.Count) unsaved = line.ToString();
                            recalled--;
                            line.Clear().Append(history[recalled]);
                            cursor = line.Length;
                        }
                        break;
                    case ConsoleKey.DownArrow:
                    case ConsoleKey.N when control:
                        if (recalled < history.Count)
                        {
                            recalled++;
                            line.Clear().Append(recalled == history.Count ? unsaved : history[recalled]);
                            cursor = line.Length;
                        }
                        break;
                    case ConsoleKey.Tab:
                        listed = Complete(line, ref cursor, listed, prompt);
                        break;
                    default:
                        if (key.KeyChar >= ' ' && !control)
                        {
                            line.Insert(cursor, key.KeyChar);
                            cursor++;
                            // Typing at the end of a line that fits only needs the letter itself.
                            if (cursor == line.Length && visiblePrompt + line.Length < Math.Max(10, keys.Width) - 1)
                            {
                                output.Write(key.KeyChar);
                                output.Flush();
                                continue;
                            }
                        }
                        break;
                }
                Redraw();
            }
        }

        /// <summary>
        /// Tab: finishes the word before the cursor when one name fits, or as far as all the names that fit agree. A
        /// second Tab lists them. Returns whether they were listed. With nothing typed, a Tab is two spaces.
        /// </summary>
        private bool Complete(StringBuilder line, ref int cursor, bool listed, string prompt)
        {
            int start = cursor;
            while (start > 0 && IsWordChar(line[start - 1])) start--;
            if (start > 0 && line[start - 1] == '$') start--;
            string word = line.ToString(start, cursor - start);
            if (word.Length == 0 || complete == null)
            {
                line.Insert(cursor, "  ");
                cursor += 2;
                return false;
            }
            List<string> names = complete(word).Where(n => n.StartsWith(word, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
            if (names.Count == 0) return false;
            string common = names.Aggregate((a, b) => a.Substring(0, a.Zip(b).TakeWhile(p => p.First == p.Second).Count()));
            if (common.Length > word.Length || names.Count == 1)
            {
                string insert = (names.Count == 1 ? names[0] : common).Substring(word.Length);
                line.Insert(cursor, insert);
                cursor += insert.Length;
                return false;
            }
            if (!listed) return true;
            output.WriteLine();
            output.WriteLine(string.Join("  ", names));
            return true;
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        private void Remember(string text)
        {
            if (text.Trim().Length == 0 || (history.Count > 0 && history[^1] == text)) return;
            history.Add(text);
            if (history.Count > HistoryLimit) history.RemoveRange(0, history.Count - HistoryLimit);
        }
    }
}
