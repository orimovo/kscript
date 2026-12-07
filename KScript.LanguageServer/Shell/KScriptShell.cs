using System.Text;
using KScript.Debugging;
using KScript.Output;
using KScript.Runtime;

namespace KScript.Shell
{
    /// <summary>
    /// kscript shell: KScript typed a line at a time. Each entry runs as soon as it is whole (a block waits for its
    /// closing brace), sees what the entries before it declared, and prints its value when it is a single expression.
    /// At a terminal, lines are edited with the arrow keys, Up recalls earlier ones (kept between shells) and Tab
    /// finishes a name. With input piped in, it reads the lines without prompts.
    /// </summary>
    public sealed class KScriptShell
    {
        private readonly ScriptSession session;
        private readonly InterpreterOptions options;
        private readonly TextReader input;
        private readonly TextWriter output;
        private readonly TextWriter error;
        private readonly IKeyInput keys;
        private readonly CliStyle style;
        private readonly string historyFile;
        private CancellationTokenSource running;

        /// <summary>The prompt before an entry, and before each further line of one.</summary>
        public const string Prompt = "ks> ", More = "... ";

        /// <param name="session">Where the entries run.</param>
        /// <param name="options">The session's interpreter options: each entry gets its own cancellation, for Ctrl+C.</param>
        /// <param name="input">Lines to read when there are no <paramref name="keys"/> (piped input).</param>
        /// <param name="output">Where values (and, at a terminal, the prompt) go.</param>
        /// <param name="error">Where mistakes go.</param>
        /// <param name="keys">The terminal's keys, or null to read lines from <paramref name="input"/> without prompts.</param>
        /// <param name="historyFile">The file earlier lines are kept in between shells, or null to keep none.</param>
        public KScriptShell(ScriptSession session, InterpreterOptions options, TextReader input, TextWriter output, TextWriter error, IKeyInput keys = null, string historyFile = null)
        {
            this.session = session;
            this.options = options;
            this.input = input;
            this.output = output;
            this.error = error;
            this.keys = keys;
            this.historyFile = historyFile;
            style = keys != null ? CliStyle.For(output) : CliStyle.Plain;
        }

        /// <summary>The file the shell keeps its history in, in kscript's state folder.</summary>
        public static string DefaultHistoryFile => Path.Combine(AppFolders.Folder("kscript", "state"), "shell_history");

        /// <summary>
        /// Reads and runs entries until the input ends, Ctrl+D, or <c>exit</c>. Returns exit's code, else 0, or (with
        /// piped input) 3 when an entry failed.
        /// </summary>
        public int Run()
        {
            List<string> history = keys != null ? LoadHistory() : new List<string>();
            var editor = keys != null ? new LineEditor(keys, output, history, Complete) : null;
            if (keys != null)
            {
                output.WriteLine(style.Bold(("KScript " + Version).TrimEnd()) + style.Gray(" shell. A line that is a value prints it; exit or Ctrl+D leaves."));
            }

            bool failed = false;
            int lineNumber = 0;
            while (true)
            {
                var entry = new StringBuilder();
                int firstLine = lineNumber + 1;
                bool ended = false;
                while (true)
                {
                    string line;
                    if (editor != null)
                    {
                        bool first = entry.Length == 0;
                        string prompt = first ? style.Green(Prompt) : style.Gray(More);
                        (LineEnd end, string text) = editor.Read(prompt, Prompt.Length);
                        if (end == LineEnd.EndOfInput && first)
                        {
                            ended = true;
                            break;
                        }
                        if (end != LineEnd.Line)
                        {
                            entry.Clear();
                            break;
                        }
                        line = text;
                    }
                    else
                    {
                        line = input.ReadLine();
                        if (line == null)
                        {
                            ended = entry.Length == 0;
                            break;
                        }
                    }
                    lineNumber++;
                    if (entry.Length > 0) entry.Append('\n');
                    entry.Append(line);
                    if (!EntryReader.NeedsMore(entry.ToString())) break;
                }
                if (entry.ToString().Trim().Length > 0)
                {
                    if (RunEntry(entry.ToString(), firstLine) is int exit)
                    {
                        SaveHistory(history);
                        return exit;
                    }
                    failed |= lastFailed;
                }
                if (ended) break;
                if (editor != null) SaveHistory(history);
            }
            SaveHistory(history);
            return failed && keys == null ? ExitCodes.ScriptError : ExitCodes.Ok;
        }

        private bool lastFailed;

        /// <summary>Runs one entry and prints its value or its mistake. Returns the exit code when it ran exit.</summary>
        private int? RunEntry(string code, int firstLine)
        {
            lastFailed = false;
            using var cancel = new CancellationTokenSource();
            running = cancel;
            options.Cancellation = cancel.Token;
            ConsoleCancelEventHandler stop = (_, e) =>
            {
                e.Cancel = true;
                running?.Cancel();
            };
            if (keys != null) Console.CancelKeyPress += stop;
            try
            {
                SessionResult result = session.Run(code);
                output.Flush();
                if (result.ExitCode is int exit) return exit;
                if (result.HasValue && result.Value != null)
                {
                    output.WriteLine(DebugVariables.Preview(result.Value) + style.Gray("  " + DebugVariables.TypeName(result.Value)));
                }
            }
            catch (Exception ex) when (cancel.IsCancellationRequested && (ex is OperationCanceledException || ex is KScriptException { Type: "Cancelled" }))
            {
                output.Flush();
                new CliOutput(error).Warn("Stopped.");
            }
            catch (KScriptException ex)
            {
                output.Flush();
                lastFailed = true;
                Report(ex, code, firstLine);
            }
            finally
            {
                running = null;
                if (keys != null) Console.CancelKeyPress -= stop;
            }
            return null;
        }

        /// <summary>
        /// A mistake in the entry: at a terminal, a mark under where it is in a one-line entry, else the line it is on
        /// (counted from the entry's first line, or with piped input from the input's).
        /// </summary>
        private void Report(KScriptException ex, string code, int firstLine)
        {
            bool here = ex.File != null && string.Equals(Path.GetFullPath(ex.File), session.ScriptPath, StringComparison.Ordinal) && ex.Line > 0;
            string where = null;
            if (here)
            {
                bool oneLine = !code.Contains('\n');
                if (keys != null && oneLine && ex.Column > 0)
                    error.WriteLine(new string(' ', Prompt.Length + ex.Column - 1) + style.Red("^"));
                else if (keys == null)
                    where = $"line {firstLine + ex.Line - 1}" + (ex.Column > 0 ? $":{ex.Column}" : string.Empty);
                else
                    where = $"line {ex.Line}" + (ex.Column > 0 ? $":{ex.Column}" : string.Empty);
                ex.File = null;
                ex.Line = 0;
                ex.Column = 0;
            }
            string report = ErrorReport.Format(ex);
            ErrorReport.WriteMessage(error, where != null ? where + ": " + report : report, keys != null ? style.Enabled : null);
        }

        /// <summary>The names that can finish <paramref name="word"/>: what the session declared, then KScript's own words.</summary>
        private IEnumerable<string> Complete(string word)
        {
            if (word.StartsWith('$')) return session.Names.Select(n => "$" + n);
            return session.Names.Concat(Keywords);
        }

        private static readonly string[] Keywords =
        {
            "echo", "if", "else", "for", "while", "fn", "return", "match", "try", "catch", "finally", "throw", "import", "const",
            "type", "enum", "error", "break", "continue", "exit", "true", "false", "null", "in",
        };

        /// <summary>The kscript version the banner names.</summary>
        public string Version { get; init; } = string.Empty;

        private List<string> LoadHistory()
        {
            if (historyFile == null) return new List<string>();
            try
            {
                return File.Exists(historyFile) ? File.ReadAllLines(historyFile).TakeLast(LineEditor.HistoryLimit).ToList() : new List<string>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }

        private void SaveHistory(List<string> history)
        {
            if (historyFile == null || keys == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(historyFile)!);
                File.WriteAllLines(historyFile, history);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // History is a convenience: a folder that can't be written to only means it isn't kept.
            }
        }
    }
}
