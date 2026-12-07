using KScript.Runtime;
using KScript.Shell;

namespace KScript.Language.Tests
{
    /// <summary>
    /// kscript shell: entries that share their variables (<see cref="ScriptSession"/>), the check that waits for a whole
    /// entry (<see cref="EntryReader"/>), the line editor's keys (<see cref="LineEditor"/>) and the shell itself, both
    /// with piped lines and with typed keys.
    /// </summary>
    public sealed class ShellTests : IDisposable
    {
        private readonly string folder = Directory.CreateTempSubdirectory("kscript-shell-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }

        private (ScriptSession Session, StringWriter Output) NewSession()
        {
            var output = new StringWriter { NewLine = "\n" };
            var interpreter = new Interpreter(new KScriptHost(output, output, TextReader.Null));
            return (new ScriptSession(interpreter, Path.Combine(folder, "shell.kscript")), output);
        }

        [Fact]
        public void Each_entry_sees_what_the_ones_before_it_declared()
        {
            var (session, output) = NewSession();
            Assert.False(session.Run("$price = 4").HasValue);
            Assert.False(session.Run("fn twice(n: number) => $n * 2").HasValue);
            SessionResult doubled = session.Run("@twice($price)");
            Assert.True(doubled.HasValue);
            Assert.Equal(8, Convert.ToInt32(doubled.Value, System.Globalization.CultureInfo.InvariantCulture));
            session.Run("for n in [1, 2] {\n  $price += $n\n}");
            session.Run("echo \"price {$price}\"");
            Assert.Equal("price 7\n", output.ToString());
            Assert.Equal("'HELLO'", KScript.Debugging.DebugVariables.Preview(session.Run("'hello'->upper()").Value));
            Assert.Contains("price", session.Names);
            Assert.Contains("twice", session.Names);
        }

        [Fact]
        public void A_typed_variable_keeps_its_type_in_later_entries()
        {
            var (session, _) = NewSession();
            session.Run("$count: int = 1");
            var error = Assert.Throws<KScriptException>(() => session.Run("$count = 'abc'"));
            Assert.Contains("$count must be an int", error.Message);
            // The line is counted from the entry's own first line, not from the start of the session.
            Assert.Equal(1, error.Line);
            Assert.Equal(1, Convert.ToInt32(session.Run("$count").Value, System.Globalization.CultureInfo.InvariantCulture));
        }

        [Fact]
        public void A_mistake_the_check_finds_is_forgotten_and_one_that_happens_while_running_is_kept()
        {
            var (session, _) = NewSession();
            session.Run("$a = 1");
            var unfinished = Assert.Throws<KScriptException>(() => session.Run("$b = 2\n$c ="));
            Assert.Equal(2, unfinished.Line);
            Assert.DoesNotContain("$c", session.Source);
            // $b's line never ran, and isn't part of the session.
            Assert.Throws<KScriptException>(() => session.Run("$b"));

            var thrown = Assert.Throws<KScriptException>(() => session.Run("$d = 3\nthrow Error \"stop here\""));
            Assert.Equal(2, thrown.Line);
            Assert.Equal(3, Convert.ToInt32(session.Run("$d").Value, System.Globalization.CultureInfo.InvariantCulture));
        }

        [Fact]
        public void Exit_ends_the_session_with_its_code_and_return_or_break_on_their_own_are_mistakes()
        {
            var (session, _) = NewSession();
            Assert.Equal(4, session.Run("exit 4").ExitCode);
            Assert.Throws<KScriptException>(() => session.Run("break"));
            Assert.Throws<KScriptException>(() => session.Run("return 1"));
            Assert.False(session.Run("   ").HasValue);
        }

        [Fact]
        public void Imports_in_an_entry_are_found_from_the_session_folder()
        {
            Directory.CreateDirectory(Path.Combine(folder, "lib"));
            File.WriteAllText(Path.Combine(folder, "lib", "greet.kscript"), "fn greet(name: string) => \"Hi, {$name}\"\n");
            var (session, _) = NewSession();
            session.Run("import \"lib/greet.kscript\"");
            Assert.Equal("Hi, Ann", session.Run("@greet('Ann')").Value);
            session.Run("import KScript.Math");
            Assert.True(session.Run("@sqrt(16)").HasValue);
        }

        [Theory]
        [InlineData("$total = 1", false)]
        [InlineData("if $total > 1 {", true)]
        [InlineData("if $total > 1 {\n  echo 'big'\n}", false)]
        [InlineData("$list = [1,\n2", true)]
        [InlineData("@greet(", true)]
        [InlineData("echo '{ not a block'", false)]
        [InlineData("echo \"{ $total }\"", false)]
        [InlineData("// a comment with {", false)]
        [InlineData("/* a comment that goes on", true)]
        [InlineData("$text = ```\nline one", true)]
        [InlineData("$text = ```\nline one\n```", false)]
        [InlineData("$sum = 1 + \\", true)]
        public void An_entry_waits_for_its_closing_bracket(string typed, bool needsMore)
        {
            Assert.Equal(needsMore, EntryReader.NeedsMore(typed));
        }

        /// <summary>Keys a test types: text as its letters, and named keys.</summary>
        private sealed class TypedKeys : IKeyInput
        {
            private readonly Queue<ConsoleKeyInfo> keys = new Queue<ConsoleKeyInfo>();

            public int Width { get; set; } = 80;

            public TypedKeys Text(string text)
            {
                foreach (char c in text)
                {
                    ConsoleKey key = c == '\n' ? ConsoleKey.Enter : c == '\t' ? ConsoleKey.Tab : char.IsLetter(c) ? (ConsoleKey)char.ToUpperInvariant(c) : ConsoleKey.Oem1;
                    keys.Enqueue(new ConsoleKeyInfo(c, key, false, false, false));
                }
                return this;
            }

            public TypedKeys Key(ConsoleKey key, bool control = false)
            {
                char c = control ? (char)(key - ConsoleKey.A + 1) : '\0';
                keys.Enqueue(new ConsoleKeyInfo(c, key, false, false, control));
                return this;
            }

            public ConsoleKeyInfo ReadKey() => keys.Count > 0 ? keys.Dequeue() : new ConsoleKeyInfo('\u0004', ConsoleKey.D, false, false, true);
        }

        private static string Read(TypedKeys keys, List<string> history = null, Func<string, IEnumerable<string>> complete = null)
        {
            var screen = new StringWriter();
            (LineEnd end, string text) = new LineEditor(keys, screen, history ?? new List<string>(), complete).Read("> ", 2);
            return end == LineEnd.Line ? text : end.ToString();
        }

        [Fact]
        public void The_line_editor_moves_deletes_and_recalls_lines()
        {
            Assert.Equal("$total = 3", Read(new TypedKeys().Text("$total = 3\n")));
            // Left twice, then a letter goes in before the last two.
            Assert.Equal("abXcd", Read(new TypedKeys().Text("abcd").Key(ConsoleKey.LeftArrow).Key(ConsoleKey.LeftArrow).Text("X\n")));
            // Home (Ctrl+A) then Delete takes the first letter; Ctrl+E goes back to the end.
            Assert.Equal("bc!", Read(new TypedKeys().Text("abc").Key(ConsoleKey.A, control: true).Key(ConsoleKey.Delete).Key(ConsoleKey.E, control: true).Text("!\n")));
            // Ctrl+W deletes the word before the cursor, Ctrl+U everything before it.
            Assert.Equal("echo ", Read(new TypedKeys().Text("echo $total").Key(ConsoleKey.W, control: true).Text("\n")));
            Assert.Equal("new", Read(new TypedKeys().Text("old").Key(ConsoleKey.U, control: true).Text("new\n")));
            Assert.Equal("Cancelled", Read(new TypedKeys().Text("half typed").Key(ConsoleKey.C, control: true)));
            Assert.Equal("EndOfInput", Read(new TypedKeys().Key(ConsoleKey.D, control: true)));

            var history = new List<string> { "$a = 1", "$a + 1" };
            Assert.Equal("$a + 1", Read(new TypedKeys().Key(ConsoleKey.UpArrow).Text("\n"), history));
            Assert.Equal("$a = 1", Read(new TypedKeys().Key(ConsoleKey.UpArrow).Key(ConsoleKey.UpArrow).Key(ConsoleKey.UpArrow).Text("\n"), history));
            // Down past the newest line brings back what was being typed.
            Assert.Equal("draft", Read(new TypedKeys().Text("draft").Key(ConsoleKey.UpArrow).Key(ConsoleKey.DownArrow).Text("\n"), history));
            // Each line read is remembered, except one that is the same as the line before it.
            Assert.Equal(new[] { "$a = 1", "$a + 1", "$a = 1", "draft" }, history);
        }

        [Fact]
        public void Tab_finishes_a_name()
        {
            IEnumerable<string> Names(string word) => new[] { "$total", "$tax", "twice" };
            Assert.Equal("echo $total", Read(new TypedKeys().Text("echo $to\t\n"), complete: Names));
            Assert.Equal("@twice(", Read(new TypedKeys().Text("@tw\t(\n"), complete: Names));
            // Two names fit: Tab adds what they share, here nothing, so the line stays.
            Assert.Equal("$t", Read(new TypedKeys().Text("$t\t\n"), complete: Names));
            Assert.Equal("  x", Read(new TypedKeys().Text("\tx\n"), complete: Names));
        }

        private static (int Code, string Output, string Error) Shell(string piped)
        {
            var output = new StringWriter { NewLine = "\n" };
            var error = new StringWriter { NewLine = "\n" };
            var options = new InterpreterOptions();
            var interpreter = new Interpreter(new KScriptHost(output, error, TextReader.Null), options: options);
            var session = new ScriptSession(interpreter, Path.Combine(Path.GetTempPath(), "shell.kscript"));
            int code = new KScriptShell(session, options, new StringReader(piped), output, error).Run();
            return (code, output.ToString(), error.ToString());
        }

        [Fact]
        public void Piped_lines_run_one_entry_at_a_time_and_values_print_with_their_type()
        {
            var (code, output, error) = Shell("$price = 4\n$price * 2\n[1, 2, 3]->map(fn(n) => $n * 2)\nif $price > 2 {\n  echo 'dear'\n}\n'done'\n");
            Assert.True(code == 0, error);
            Assert.Equal("8  number\n[2, 4, 6]  list\ndear\n'done'  string\n", output);
        }

        [Fact]
        public void A_mistake_names_its_line_in_the_input_and_the_shell_goes_on()
        {
            var (code, output, error) = Shell("$a = 1\n\n$missing + 1\necho $a\n");
            Assert.Equal(ExitCodes.ScriptError, code);
            Assert.Contains("line 3:2: Name: $missing is not defined.", error);
            Assert.Equal("1\n", output);

            (code, output, _) = Shell("echo 'one'\nexit 5\necho 'two'\n");
            Assert.Equal(5, code);
            Assert.Equal("one\n", output);
        }

        [Fact]
        public void At_a_terminal_the_shell_prompts_and_marks_a_mistake_under_the_line()
        {
            var screen = new StringWriter { NewLine = "\n" };
            var options = new InterpreterOptions();
            var interpreter = new Interpreter(new KScriptHost(screen, screen, TextReader.Null), options: options);
            var session = new ScriptSession(interpreter, Path.Combine(folder, "shell.kscript"));
            var keys = new TypedKeys().Text("$total = 10\n$tot\t * 2\n$nope\nif $total > 5 {\necho 'big'\n}\n");
            string history = Path.Combine(folder, "state", "shell_history");
            int code = new KScriptShell(session, options, TextReader.Null, screen, screen, keys, history) { Version = "1.2.3" }.Run();
            string shown = screen.ToString();
            Assert.Equal(0, code);
            Assert.StartsWith("KScript 1.2.3 shell.", shown);
            Assert.Contains(KScriptShell.Prompt, shown);
            Assert.Contains(KScriptShell.More, shown);
            Assert.Contains("20  number", shown);
            Assert.Contains("\n     ^\n", shown);
            Assert.Contains("Name: $nope is not defined.", shown);
            Assert.Contains("big", shown);
            Assert.Equal(new[] { "$total = 10", "$total * 2", "$nope", "if $total > 5 {", "echo 'big'", "}" }, File.ReadAllLines(history));
        }
    }
}
