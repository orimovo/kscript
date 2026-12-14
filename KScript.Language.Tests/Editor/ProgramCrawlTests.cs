using System.Diagnostics;
using KScript.Language.Analysis;
using KScript.Language.Features;
using KScript.Language.Rules;
using KScript.Syntax;
using KScript.Syntax.Text;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// Crawls the whole programs in samples/programs as someone writing them would, and checks what the editor shows:
    /// <list type="bullet">
    /// <item>at each member after <c>.</c> and <c>-&gt;</c>, each <c>$variable</c>, each <c>@function</c> and each
    /// named argument inside a call's <c>( )</c>, the name written there is offered, both with nothing typed yet (just
    /// after the trigger character) and with its first letter typed;</item>
    /// <item>the same again with the member or argument moved to the other kind of line: a chain written on its own
    /// lines is tried joined onto one, and one written on one line is tried with the member on a new line;</item>
    /// <item>after <c>-&gt;</c> only methods are offered, and after a value's <c>.</c> only its members;</item>
    /// <item>a line cut short after an operator, a comma, an opening bracket or a colon, and a file missing one of its
    /// closing brackets, each give an error, and no cut throws;</item>
    /// <item>each request is quick: the slowest analysis plus completion stays under <see cref="SlowestMs"/>.</item>
    /// </list>
    /// A member, method or argument is only asked about when the editor can hover it as written: a member of a plain
    /// <c>map</c> or of an untyped function's item isn't known, so it can't be expected in the list either. Each file
    /// is crawled in parts, so every test stays short and a failure names the file and part.
    /// </summary>
    public class ProgramCrawlTests : IClassFixture<EditorWarmUp>
    {
        /// <summary>
        /// The most one analysis and completion request may take, so typing in a program's file stays quick. The
        /// slowest takes well under 100 ms on a developer's machine; CI machines are several times slower and run many
        /// tests at once, which this leaves room for.
        /// </summary>
        internal const int SlowestMs = 500;

        // Coverlet instruments the code being timed. Keep the crawl's correctness checks in that run.
        internal static readonly bool CheckTiming = Environment.GetEnvironmentVariable("KSCRIPT_TEST_COVERAGE") != "1";

        /// <summary>
        /// How long an editor request takes, in <see cref="Stopwatch"/> ticks, given the first timing of it. A request
        /// over <see cref="SlowestMs"/> is timed twice more and the quickest counts: a garbage collection, or a busy CI
        /// machine, pausing one request isn't what the edit costs. Each retry adds a space to the end of the text, which
        /// changes nothing it means, so what the editor kept from the first look (kept by text) doesn't serve it.
        /// </summary>
        internal static long QuickestTicks(long first, string text, Action<string> request)
        {
            if (!CheckTiming) return first;
            long quickest = first;
            long limit = SlowestMs * Stopwatch.Frequency / 1000;
            for (int retry = 1; retry <= 2 && quickest > limit; retry++)
            {
                long start = Stopwatch.GetTimestamp();
                request(text + new string(' ', retry));
                quickest = Math.Min(quickest, Stopwatch.GetTimestamp() - start);
            }
            return quickest;
        }

        internal static readonly string Root = Path.Combine(AppContext.BaseDirectory, "samples", "programs");

        /// <summary>How many names one part of the suggestion crawl asks about, and how many lines one part of the broken-line crawl cuts, so each test stays short.</summary>
        internal const int NamesPerPart = 15, LinesPerPart = 25;

        private static IEnumerable<string> FileNames() =>
            Directory.EnumerateFiles(Root, "*.kscript", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(Root, p).Replace('\\', '/'))
                .OrderBy(p => p, StringComparer.Ordinal);

        public static IEnumerable<object[]> NameParts() =>
            FileNames().SelectMany(f => Enumerable.Range(0, Math.Max(1, (UniqueSites(Read(f)).Count + NamesPerPart - 1) / NamesPerPart)).Select(part => new object[] { f, part + 1 }));

        public static IEnumerable<object[]> LineParts() =>
            FileNames().SelectMany(f => Enumerable.Range(0, (Read(f).Split('\n').Length + LinesPerPart - 1) / LinesPerPart).Select(part => new object[] { f, part + 1 }));

        /// <summary>Each name once by its kind: a name used again (`$point.row` on many lines) is asked about once, so the crawl stays quick.</summary>
        private static List<Site> UniqueSites(string text) =>
            Sites(text).GroupBy(site => site.Kind + " " + site.Word, StringComparer.Ordinal).Select(g => g.First()).ToList();


        internal static string Read(string file) => File.ReadAllText(Path.Combine(Root, file)).Replace("\r\n", "\n", StringComparison.Ordinal);

        /// <summary>One place a name is written: what kind it is, where the name starts, the name and the trigger VS Code sends just before it.</summary>
        internal sealed record Site(string Kind, int Start, string Word, string Trigger, int Operator, bool OneLine = false);

        /// <summary>Every member, method, variable, function and named argument written in the text, outside comments and strings.</summary>
        internal static List<Site> Sites(string text)
        {
            List<Token> tokens = Tokens(text);
            var sites = new List<Site>();
            // What each open bracket is: a call's ( (after a name), or anything else.
            var brackets = new Stack<(string Open, bool Call, bool Declares, bool OneLine)>();
            for (int i = 0; i < tokens.Count; i++)
            {
                Token t = tokens[i];
                Token next = i + 1 < tokens.Count ? tokens[i + 1] : default;
                Token previous = i > 0 ? tokens[i - 1] : default;
                bool touches = next.Kind == TokenKind.Identifier && next.Span.Start == t.Span.End;
                if (t.Is(".") && touches && !Number(previous, t))
                    sites.Add(new Site("member", next.Span.Start, next.Text, ".", t.Span.Start));
                else if (t.Is("->") && touches)
                    sites.Add(new Site("method", next.Span.Start, next.Text, ">", t.Span.Start));
                else if (t.Kind == TokenKind.Variable && t.Text.Length > 1 && t.Text[0] == '$' && t.Text.Skip(1).All(Lexer.IsIdentChar))
                    sites.Add(new Site("variable", t.Span.Start + 1, t.Text.Substring(1), "$", t.Span.Start));
                else if (t.Kind == TokenKind.Command && text[t.Span.Start] == '@' && t.Span.Length > 1)
                    sites.Add(new Site("function", t.Span.Start + 1, text.Substring(t.Span.Start + 1, t.Span.Length - 1).TrimStart('@'), "@", t.Span.Start));

                if (t.Is("(") || t.Is("[") || t.Is("{"))
                {
                    bool call = t.Is("(") && (previous.Kind is TokenKind.Identifier or TokenKind.Command) && previous.Span.End == t.Span.Start;
                    // fn name(a: int) and fn(a) declare names rather than pass them.
                    bool declares = call && (previous.IsWord("fn") || i >= 2 && tokens[i - 2].IsWord("fn"));
                    // A type's arguments (name: string(max: 80)) are written on the one line.
                    bool oneLine = call && previous.Kind == TokenKind.Identifier && char.IsLower(previous.Text[0]) && i >= 2 && tokens[i - 2].Is(":");
                    brackets.Push((t.Text, call, declares, oneLine));
                }
                else if ((t.Is(")") || t.Is("]") || t.Is("}")) && brackets.Count > 0)
                {
                    brackets.Pop();
                }
                else if (t.Kind == TokenKind.Identifier && next.Is(":") && brackets.Count > 0 && brackets.Peek() is { Call: true, Declares: false }
                    && (previous.Is("(") || previous.Is(",")))
                {
                    sites.Add(new Site("argument", t.Span.Start, t.Text, previous.Is("(") ? "(" : " ", previous.Span.Start, brackets.Peek().OneLine));
                }
            }
            return sites;
        }

        /// <summary>True for the dot in a number such as 1.5.</summary>
        private static bool Number(Token previous, Token dot) => previous.Kind == TokenKind.Number && previous.Span.End == dot.Span.Start;

        /// <summary>The code's tokens, lexed line by line with comments, strings and text blocks left out.</summary>
        internal static List<Token> Tokens(string text)
        {
            var tokens = new List<Token>();
            var lexer = new Lexer(text);
            while (true)
            {
                Token t;
                try { t = lexer.Next(); }
                catch (Exception) { break; }
                if (t.Kind == TokenKind.EndOfInput) break;
                tokens.Add(t);
            }
            return tokens;
        }

        private sealed class Opened
        {
            public Opened(string path, string text)
            {
                var files = new OverlayFiles(SnapshotFiles.Shared, path, text);
                Service = new LanguageService(files: files);
                Analysis = Service.Analyze(text, path, rules: DocumentRules.ForProject(Root, files));
            }

            public LanguageService Service { get; }
            public DocumentAnalysis Analysis { get; }
        }

        /// <summary>
        /// The name a label offers: <c>$name</c>, <c>@name</c>, <c>name:</c> and <c>name(...)</c> all offer
        /// <c>name</c>, and a package's <c>KScript.Data</c> offers <c>Data</c> after <c>KScript.</c>.
        /// </summary>
        private static string Offers(string label)
        {
            int cut = label.IndexOfAny(new[] { '(', ':', ' ' });
            string name = (cut < 0 ? label : label.Substring(0, cut)).TrimStart('$', '@', '.');
            return name.Substring(name.LastIndexOf('.') + 1);
        }

        private sealed class Crawl
        {
            public readonly List<string> Problems = new List<string>();
            public long SlowestTicks;
            public string Slowest;
            public int Requests;

            public List<CompletionItem> Ask(string path, string text, int caret, string trigger, string what, out Opened opened)
            {
                long start = Stopwatch.GetTimestamp();
                opened = null;
                List<CompletionItem> items;
                try
                {
                    opened = new Opened(path, text);
                    items = opened.Service.GetCompletions(opened.Analysis, caret, trigger);
                }
                catch (Exception e)
                {
                    Problems.Add($"{what}: threw {e.GetType().Name}: {e.Message}");
                    return new List<CompletionItem>();
                }
                long took = QuickestTicks(Stopwatch.GetTimestamp() - start, text, again =>
                {
                    var retimed = new Opened(path, again);
                    retimed.Service.GetCompletions(retimed.Analysis, caret, trigger);
                });
                Requests++;
                if (took > SlowestTicks)
                {
                    SlowestTicks = took;
                    Slowest = what;
                }
                return items;
            }

            public double SlowestMs => SlowestTicks * 1000.0 / Stopwatch.Frequency;
        }

        private static string Where(string text, int offset)
        {
            int line = 1, column = 1;
            for (int i = 0; i < offset && i < text.Length; i++)
            {
                if (text[i] == '\n') { line++; column = 1; }
                else column++;
            }
            int lineStart = text.LastIndexOf('\n', Math.Max(0, Math.Min(offset, text.Length) - 1)) + 1;
            int lineEnd = text.IndexOf('\n', lineStart);
            string shown = text.Substring(lineStart, (lineEnd < 0 ? text.Length : lineEnd) - lineStart).Trim();
            return $"{line}:{column} `{(shown.Length > 70 ? shown.Substring(0, 70) + "..." : shown)}`";
        }

        [Theory]
        [MemberData(nameof(NameParts))]
        public void Each_name_written_is_suggested_where_it_is_typed(string file, int part)
        {
            string path = Path.Combine(Root, file);
            string text = Read(file);
            var crawl = new Crawl();
            var whole = new Opened(path, text);
            foreach (Site site in UniqueSites(text).Skip((part - 1) * NamesPerPart).Take(NamesPerPart))
            {
                // Only names the editor knows as written: one it can't hover (a member of a plain map, an untyped
                // fn's item) it can't be expected to suggest either.
                if (site.Kind is "member" or "method" or "argument" && string.IsNullOrEmpty(whole.Service.GetHover(whole.Analysis, site.Start + 1)?.Markdown)) continue;
                foreach ((string variant, string written, int caret, string trigger) in Variants(text, site))
                {
                    string what = $"{Where(text, site.Start)} {site.Kind} {site.Word} ({variant})";
                    List<CompletionItem> items = crawl.Ask(path, written, caret, trigger, what, out _);
                    List<string> shown = Expect.ShownInEditor(written, caret, items);
                    if (!shown.Any(label => Offers(label) == site.Word))
                        crawl.Problems.Add($"{what}: {site.Word} is not offered; shown [{string.Join(", ", shown.Take(10))}{(shown.Count > 10 ? ", ..." : string.Empty)}]");
                    if (site.Kind == "method")
                    {
                        string[] wrong = items.Where(i => shown.Contains(i.Label) && i.Kind is not (CompletionKind.Method or CompletionKind.Function or CompletionKind.Snippet)).Select(i => $"{i.Label} ({i.Kind})").Take(6).ToArray();
                        if (wrong.Length > 0) crawl.Problems.Add($"{what}: after -> offers what is not a method: {string.Join(", ", wrong)}");
                    }
                }
            }
            Assert.True(crawl.Problems.Count == 0, $"{file} (part {part}): {crawl.Problems.Count} problem(s) in {crawl.Requests} requests\n" + string.Join("\n", crawl.Problems.Distinct().Take(60)));
            if (CheckTiming)
                Assert.True(crawl.SlowestMs < SlowestMs, $"{file}: the slowest request took {crawl.SlowestMs:0} ms, over {SlowestMs} ms: {crawl.Slowest}");
        }

        /// <summary>The tokens after which a line can't end, when the next line doesn't carry it on.</summary>
        internal static readonly HashSet<string> Unfinished = new HashSet<string>(StringComparer.Ordinal)
        {
            "+", "-", "*", "/", "%", "==", "!=", "<", "<=", ">", ">=", "=", "+=", "-=", "=>", "->", ".", ",", ":", "(", "[", "??", "and", "or",
        };

        /// <summary>The characters VS Code sends as the trigger of a completion request (the server's triggerCharacters).</summary>
        private const string Triggers = "<$@>!.\"'/{(,[ ";

        /// <summary>
        /// The ways a site is typed: just after its trigger character with the name not yet written (when the character
        /// before it is one VS Code asks on), with its first letter written, and (for methods and named arguments) with
        /// its first letter written on the other kind of line: on a new line when written on the same line, on the
        /// same line when written on a new one. A member's dot is not moved, since a dot that starts a line is the
        /// record's own member rather than the value's.
        /// </summary>
        private static IEnumerable<(string Variant, string Text, int Caret, string Trigger)> Variants(string text, Site site)
        {
            string before = text.Substring(0, site.Start), after = text.Substring(site.Start + site.Word.Length);
            char typed = before.Length > 0 ? before[^1] : '\n';
            // Enter and the indent after it ask for nothing, so a name starting a line is only asked about once typed.
            bool startsLine = before.Substring(before.LastIndexOf('\n') + 1).Trim().Length == 0;
            if (Triggers.Contains(typed) && !startsLine) yield return ("nothing typed", before + after, before.Length, typed.ToString());
            yield return ("first letter typed", before + site.Word.Substring(0, 1) + after, before.Length + 1, null);
            if (site.Kind is not ("method" or "argument") || site.OneLine) yield break;
            int gapEnd = site.Kind == "argument" ? site.Start : site.Operator;
            int gapStart = gapEnd;
            while (gapStart > 0 && text[gapStart - 1] is ' ' or '\t' or '\n') gapStart--;
            if (gapStart == 0) yield break;
            string gap = text.Substring(gapStart, gapEnd - gapStart);
            string relaid;
            if (gap.Contains('\n'))
            {
                // A comment at the end of the line above would swallow the joined code.
                int lineStart = text.LastIndexOf('\n', gapStart - 1) + 1;
                if (text.Substring(lineStart, gapStart - lineStart).Contains("//", StringComparison.Ordinal)) yield break;
                relaid = site.Kind == "argument" && text[gapStart - 1] != '(' ? " " : string.Empty;
            }
            else
            {
                int lineStart = text.LastIndexOf('\n', gapStart - 1) + 1;
                int indent = 0;
                while (lineStart + indent < text.Length && text[lineStart + indent] == ' ') indent++;
                relaid = "\n" + new string(' ', indent + 2);
            }
            string head = text.Substring(0, gapStart) + relaid + text.Substring(gapEnd, site.Start - gapEnd) + site.Word.Substring(0, 1);
            yield return (gap.Contains('\n') ? "joined onto one line" : "on a new line", head + after, head.Length, null);
        }
    }

    /// <summary>
    /// The broken-line half of <see cref="ProgramCrawlTests"/>, a class of its own: CI splits the suite across machines
    /// by class (TestShards in TimeLimitFramework.cs), and as one class the two crawls took about a minute on one.
    /// </summary>
    public class ProgramBrokenLineTests : IClassFixture<EditorWarmUp>
    {
        [Theory]
        [MemberData(nameof(ProgramCrawlTests.LineParts), MemberType = typeof(ProgramCrawlTests))]
        public void A_line_cut_short_or_a_missing_bracket_is_an_error(string file, int part)
        {
            string path = Path.Combine(ProgramCrawlTests.Root, file);
            string text = ProgramCrawlTests.Read(file);
            string[] lines = text.Split('\n');
            var problems = new List<string>();
            long slowest = 0;
            string slowestWhat = null;
            int lineStart = 0;
            bool inBlock = false;
            List<Token> all = ProgramCrawlTests.Tokens(text);
            // The editor has the file open, and analysed, before a line of it is broken: that first look (the imports,
            // the project's types, the code it runs for the first time) isn't the cost of an edit, so it isn't timed.
            var opened = new OverlayFiles(SnapshotFiles.Shared, path, text);
            new LanguageService(files: opened).Analyze(text, path, rules: DocumentRules.ForProject(ProgramCrawlTests.Root, opened));
            for (int n = 0; n < lines.Length; lineStart += lines[n].Length + 1, n++)
            {
                string line = lines[n];
                // A ``` block's lines are text, which any cut leaves right.
                if (line.Contains("```", StringComparison.Ordinal))
                {
                    if (line.Split("```").Length % 2 == 0) inBlock = !inBlock;
                    continue;
                }
                string code = line.Trim();
                if (n < (part - 1) * ProgramCrawlTests.LinesPerPart || n >= part * ProgramCrawlTests.LinesPerPart) continue;
                if (inBlock || code.Length == 0 || code.StartsWith("//", StringComparison.Ordinal)) continue;
                // The file's tokens on this line, lexed with the whole file so text in quotes stays text.
                List<Token> tokens = all.Where(t => t.Span.Start >= lineStart && t.Span.End <= lineStart + line.Length)
                    .Select(t => new Token(t.Kind, t.Text, new TextSpan(t.Span.Start - lineStart, t.Span.Length))).ToList();
                int indent = line.Length - line.TrimStart().Length;
                // Only where the next line can't carry the cut line on: a block's closing brace, a new statement that
                // starts with a keyword, or the end of the file. (`$total =` and then `$a + $b` on the next line is
                // one statement, as is a list's item ending in + over two lines.)
                int next = n + 1;
                while (next < lines.Length && lines[next].Trim().Length == 0) next++;
                string following = next < lines.Length ? lines[next].TrimStart() : string.Empty;
                string firstWord = new string(following.TakeWhile(Lexer.IsIdentChar).ToArray());
                bool carriesOn = !(following.Length == 0 || following.StartsWith('}')
                    || firstWord is "for" or "if" or "return" or "echo" or "fn" or "type" or "while" or "test" or "expect" or "budget" or "throw" or "const" or "import");
                var cuts = new List<(string What, string Text)>();
                Token last = tokens.LastOrDefault(t => (t.Kind == TokenKind.Punctuation || t.Kind == TokenKind.Identifier) && ProgramCrawlTests.Unfinished.Contains(t.Text)
                    && t.Span.End < line.TrimEnd().Length);
                if (!carriesOn && last.Text != null)
                    cuts.Add(($"cut after '{last.Text}'", text.Substring(0, lineStart + last.Span.End) + text.Substring(lineStart + line.Length)));
                int close = line.LastIndexOfAny(new[] { ')', ']', '}' });
                if (close >= 0 && tokens.Any(t => t.Kind == TokenKind.Punctuation && t.Span.Start == close))
                    cuts.Add(($"'{line[close]}' left out", text.Remove(lineStart + close, 1)));
                foreach ((string what, string broken) in cuts)
                {
                    string where = $"{n + 1}: `{(code.Length > 60 ? code.Substring(0, 60) + "..." : code)}` {what}";
                    // What the editor asks for as the line is retyped must not throw either.
                    int caret = Math.Min(lineStart + Math.Min(line.Length, broken.Length - lineStart), broken.Length);
                    DocumentAnalysis Recheck(string edited)
                    {
                        var files = new OverlayFiles(SnapshotFiles.Shared, path, edited);
                        var service = new LanguageService(files: files);
                        DocumentAnalysis analysis = service.Analyze(edited, path, rules: DocumentRules.ForProject(ProgramCrawlTests.Root, files));
                        service.GetCompletions(analysis, caret, null);
                        service.GetHover(analysis, Math.Max(0, caret - 1));
                        return analysis;
                    }
                    long start = Stopwatch.GetTimestamp();
                    bool threw = false;
                    try
                    {
                        if (!Recheck(broken).Errors.Any()) problems.Add($"{where}: no error");
                    }
                    catch (Exception e)
                    {
                        threw = true;
                        problems.Add($"{where}: threw {e.GetType().Name}: {e.Message}");
                    }
                    long took = Stopwatch.GetTimestamp() - start;
                    if (!threw) took = ProgramCrawlTests.QuickestTicks(took, broken, again => Recheck(again));
                    if (took > slowest)
                    {
                        slowest = took;
                        slowestWhat = where;
                    }
                }
            }
            Assert.True(problems.Count == 0, $"{file} (part {part}): {problems.Count} problem(s)\n" + string.Join("\n", problems.Take(40)));
            if (!ProgramCrawlTests.CheckTiming) return;
            double ms = slowest * 1000.0 / Stopwatch.Frequency;
            Assert.True(ms < ProgramCrawlTests.SlowestMs, $"{file}: the slowest broken line took {ms:0} ms, over {ProgramCrawlTests.SlowestMs} ms: {slowestWhat}");
        }
    }
}
