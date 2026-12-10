using System.Text;
using System.Text.RegularExpressions;

using KScript.Docs;
using KScript.Language.Catalog;
using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// docs/methods/&lt;type&gt;.md explains every built-in method of a type with worked examples, and these tests make
/// sure it does, so a method can't ship without its docs. Every method in the catalog, from every package, needs a
/// <c>## -&gt;name()</c> section in its type's guide, and every section has to teach it: a sentence or two on what it
/// is for, a <c>kscript</c> example that runs, and at least one line that shows the value it gives in a comment that
/// says why (<c>echo $list-&gt;first() // 'tea' because tea was added first</c>). Each of those results is checked by
/// running the example. A method a guide doesn't cover yet is listed in <see cref="Pending"/>, which may only shrink.
/// </summary>
public class MethodGuideTests
{
    /// <summary>Every type that has built-in methods, from every package.</summary>
    private static readonly Lazy<Dictionary<string, List<string>>> Methods = new(() =>
        LanguageCatalog.Default.Methods.Where(m => !m.Planned).GroupBy(m => m.ReceiverType, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Name).Distinct().ToList(), StringComparer.Ordinal));

    /// <summary>
    /// Methods whose guide section hasn't been written yet, as type-&gt;name. Nothing may be added here: a new method
    /// gets its section when it is added. When a section is written, its line comes out (the test says so).
    /// </summary>
    public static readonly HashSet<string> Pending = new(StringComparer.Ordinal)
    {
        // PENDING-START
        // PENDING-END
    };

    public static IEnumerable<object[]> Types() => MethodGuide.Types.OrderBy(t => t, StringComparer.Ordinal).Select(t => new object[] { t });

    private static MethodGuide Guide(string type) => MethodGuide.For(type) ?? throw new Xunit.Sdk.XunitException($"docs/methods/{MethodGuide.FileName(type)} isn't built into KScript.Docs.");

    [Fact]
    public void Every_built_in_method_has_a_guide_section()
    {
        var missing = new List<string>();
        var written = new List<string>();
        foreach ((string type, List<string> names) in Methods.Value.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            MethodGuide guide = MethodGuide.For(type);
            foreach (string name in names.OrderBy(n => n, StringComparer.Ordinal))
            {
                bool has = guide?.Sections.ContainsKey(name) == true;
                bool pending = Pending.Contains($"{type}->{name}");
                if (!has && !pending) missing.Add($"{type}->{name}() needs a '## ->{name}()' section in docs/methods/{MethodGuide.FileName(type)}");
                if (has && pending) written.Add($"{type}->{name}() has its section now: take it out of MethodGuideTests.Pending");
            }
        }
        Assert.True(missing.Count == 0, "Methods without docs:\n" + string.Join("\n", missing));
        Assert.True(written.Count == 0, string.Join("\n", written));
        var gone = Pending.Where(p => !Methods.Value.TryGetValue(p.Split("->")[0], out var names) || !names.Contains(p.Split("->")[1])).ToList();
        Assert.True(gone.Count == 0, "MethodGuideTests.Pending lists methods that don't exist: " + string.Join(", ", gone));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Every_section_is_a_method_of_the_type_in_order(string type)
    {
        MethodGuide guide = Guide(type);
        List<string> methods = Methods.Value.GetValueOrDefault(type) ?? new List<string>();
        Assert.Empty(guide.Sections.Keys.Where(k => !methods.Contains(k)).Select(k => $"docs/methods/{MethodGuide.FileName(type)} has a section for ->{k}(), which {type} doesn't have."));
        Assert.Empty(guide.OtherHeadings.Select(h => $"docs/methods/{MethodGuide.FileName(type)}: '{h}' isn't a method heading. Write ## ->name(), once per method."));
        Assert.Equal(guide.Sections.Keys.OrderBy(k => k, StringComparer.Ordinal), guide.Sections.Keys);
        Assert.True(guide.Intro.Length > 0, $"docs/methods/{MethodGuide.FileName(type)} needs an introduction before its first method: what a {type} is and what it's for.");
    }

    /// <summary>The words outside code that a section needs at least, so it says what the method is for and not only its name.</summary>
    public const int ExplanationLength = 100;

    [Theory]
    [MemberData(nameof(Types))]
    public void Every_section_explains_with_an_example(string type)
    {
        var problems = new List<string>();
        foreach ((string name, string section) in Guide(type).Sections)
        {
            string where = $"->{name}() in docs/methods/{MethodGuide.FileName(type)}";
            var fences = Fence.Matches(section).Cast<Match>().Where(f => !f.Groups[0].Value.Split('\n')[0].Contains(" file=", StringComparison.Ordinal)).ToList();
            if (fences.Count == 0) problems.Add($"{where} has no kscript example.");
            // `->find(id)`, or with what it is called on: `Book->find(id)`.
            if (!Regex.IsMatch(section, $@"`[A-Za-z_$]*->{name}\(")) problems.Add($"{where} should open by naming the method, such as `->{name}(...)`.");
            string prose = Regex.Replace(Regex.Replace(section, @"^(`{3,}).*?^\1[ \t]*$", string.Empty, RegexOptions.Multiline | RegexOptions.Singleline), @"`[^`]*`", "x");
            if (prose.Trim().Length < ExplanationLength) problems.Add($"{where} needs a sentence or two on what the method is for and when to use it.");
            var claims = fences.SelectMany(f => f.Groups[2].Value.Split('\n')).Select(l => Claim.Match(l)).Where(m => m.Success && ValueStart.IsMatch(Expected(m))).ToList();
            if (claims.Count == 0) problems.Add($"{where} should show the value a step gives in a comment: echo ... // 'value' because ...");
            else if (!claims.Any(m => m.Groups["claim"].Value.Contains(" because ", StringComparison.Ordinal))) problems.Add($"{where} should say why a value comes out as it does: // 'value' because ...");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static string Expected(Match claim) => Regex.Split(claim.Groups["claim"].Value, " because ")[0].Trim();

    [Theory]
    [MemberData(nameof(Types))]
    public void Every_example_gives_what_its_comments_say(string type)
    {
        var problems = new List<string>();
        int claims = 0;
        MethodGuide guide = Guide(type);
        foreach ((string name, string section) in guide.Sections)
        {
            // A fence marked file=path, of any language, is a file of the project the examples run in, such as a page
            // that @visit() opens. It is written before each example runs, and isn't run itself. One in the guide's
            // introduction is there for every section's examples.
            var files = ProjectFile.Matches(guide.Intro + "\n" + section).Cast<Match>().Select(f => (Path: f.Groups[2].Value, Text: StandIn(type, f.Groups[3].Value))).ToList();
            foreach (Match fence in Fence.Matches(section))
            {
                if (fence.Groups[0].Value.Split('\n')[0].Contains(" file=", StringComparison.Ordinal)) continue;
                (string code, List<string> lines) = Claims(fence.Groups[2].Value);
                code = StandIn(type, code);
                // Each example runs in a folder of its own, app folders included, and as an app of its own (the app is
                // named after the script), so the files, databases, memory queues and caches it makes don't meet
                // another's or the computer's own. KScript.Tests runs one test at a time, so the variable
                // can't leak into another test.
                string output;
                try
                {
                    output = RunExample(code, files);
                }
                catch (KScriptException e)
                {
                    problems.Add($"->{name}(): the example stops with {e.Message}");
                    continue;
                }
                foreach (Match m in Result.Matches(output))
                {
                    claims++;
                    if (m.Groups[2].Value != m.Groups[3].Value)
                        problems.Add($"->{name}(): {lines[int.Parse(m.Groups[1].Value) - 1]}\n    gives {m.Groups[2].Value}");
                }
            }
        }
        Assert.Empty(problems);
        Assert.True(claims > 0, $"docs/methods/{MethodGuide.FileName(type)} has no checked results.");
    }

    /// <summary>
    /// Every example of every guide, as it runs: the type and method it is under, its code, and the project files
    /// (fences marked file=path) written beside it. <see cref="BuiltInBudgetTests"/> times them.
    /// </summary>
    internal static IEnumerable<(string Type, string Method, string Code, List<(string Path, string Text)> Files)> RunnableExamples()
    {
        foreach (string type in MethodGuide.Types.OrderBy(t => t, StringComparer.Ordinal))
        {
            MethodGuide guide = MethodGuide.For(type);
            if (guide == null) continue;
            foreach ((string name, string section) in guide.Sections)
            {
                var files = ProjectFile.Matches(guide.Intro + "\n" + section).Cast<Match>().Select(f => (Path: f.Groups[2].Value, Text: StandIn(type, f.Groups[3].Value))).ToList();
                foreach (Match fence in Fence.Matches(section))
                {
                    if (fence.Groups[0].Value.Split('\n')[0].Contains(" file=", StringComparison.Ordinal)) continue;
                    string code = StandIn(type, fence.Groups[2].Value);
                    yield return (type, name, code, files);
                }
            }
        }
    }

    /// <summary>
    /// The example with the services it talks to swapped for local stand-ins: an echo service for a local JSON Lines
    /// service on port 8765, and <see cref="FakeS3"/> for MinIO at localhost:9000 (with its uploads bucket, empty).
    /// </summary>
    private static string StandIn(string type, string text)
    {
        if (type.StartsWith("loopback_json", StringComparison.Ordinal)) return text.Replace("8765", EchoService.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        if (type == KScript.Metadata.KType.Bucket) return text.Replace(FakeS3.DocsEndpoint, FakeS3.Shared.Value.Endpoint, StringComparison.Ordinal);
        return text;
    }

    /// <summary>Runs one example as <see cref="Every_example_gives_what_its_comments_say"/> does: in a folder and app of its own.</summary>
    internal static string RunExample(string code, List<(string Path, string Text)> files)
    {
        string id = Guid.NewGuid().ToString("N");
        string folder = Path.Combine(Path.GetTempPath(), "kscript-method-guides", id);
        Directory.CreateDirectory(folder);
        foreach ((string file, string text) in files)
        {
            string path = Path.Combine(folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }
        string storage = Environment.GetEnvironmentVariable(AppFolders.RootVariable);
        Environment.SetEnvironmentVariable(AppFolders.RootVariable, Path.Combine(folder, "apps"));
        if (FakeS3.Shared.IsValueCreated) FakeS3.Shared.Value.Reset();
        try
        {
            return ScriptRunner.Run(code, path: Path.Combine(folder, $"guide-{id}.kscript"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppFolders.RootVariable, storage);
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static readonly Regex Fence = new Regex(@"^(`{3,})kscript[^\n]*\n(.*?)^\1[ \t]*$", RegexOptions.Multiline | RegexOptions.Singleline);
    /// <summary>
    /// The port of a JSON Lines service on loopback that answers each line it is sent with
    /// <c>{ "status": "ok", "got": &lt;the line&gt; }</c>, for the loopback_json examples.
    /// </summary>
    private static readonly Lazy<int> EchoService = new(() =>
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        new Thread(() =>
        {
            while (true)
            {
                var client = listener.AcceptTcpClient();
                new Thread(() =>
                {
                    using (client)
                    using (var stream = client.GetStream())
                    using (var reader = new StreamReader(stream))
                    using (var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\n" })
                    {
                        try
                        {
                            while (reader.ReadLine() is string line) writer.WriteLine("{\"status\":\"ok\",\"got\":" + line + "}");
                        }
                        catch (IOException) { }
                    }
                }) { IsBackground = true }.Start();
            }
        }) { IsBackground = true }.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    });

    private static readonly Regex ProjectFile = new Regex(@"^(`{3,})[a-z]*[^\n]* file=([^\s]+)[^\n]*\n(.*?)^\1[ \t]*$", RegexOptions.Multiline | RegexOptions.Singleline);
    private static readonly Regex Claim = new Regex(@"^(?<indent>[ \t]*)(?:echo (?<expr>.+?)|\$(?<name>[a-z_][a-z0-9_]*) = (?<value>.+?))[ \t]+// (?<claim>.+)$");
    private static readonly Regex ValueStart = new Regex(@"^([\[\{'\-0-9]|true\b|false\b|null\b)");
    internal static readonly Regex Result = new Regex(@"@@(\d+)@@(.*?)@@(.*?)@@", RegexOptions.Singleline);

    /// <summary>
    /// The example with each line whose comment opens with a value (<c>// [1, 2] because ...</c>) turned into a check:
    /// the line's value and the comment's, both as JSON, printed side by side.
    /// </summary>
    internal static (string Code, List<string> Lines) Claims(string example)
    {
        var code = new StringBuilder();
        var lines = new List<string>();
        foreach (string line in example.Split('\n'))
        {
            Match m = Claim.Match(line);
            string expected = m.Success ? Regex.Split(m.Groups["claim"].Value, " because ")[0].Trim() : null;
            if (expected == null || !ValueStart.IsMatch(expected))
            {
                code.Append(line).Append('\n');
                continue;
            }
            lines.Add(line.Trim());
            int n = lines.Count;
            string indent = m.Groups["indent"].Value;
            if (m.Groups["expr"].Success)
            {
                code.Append($"{indent}$claim_got_{n} = [{m.Groups["expr"].Value}]->convert(to: json)\n");
            }
            else
            {
                code.Append($"{indent}${m.Groups["name"].Value} = {m.Groups["value"].Value}\n");
                code.Append($"{indent}$claim_got_{n} = [${m.Groups["name"].Value}]->convert(to: json)\n");
            }
            code.Append($"{indent}$claim_want_{n} = [{expected}]->convert(to: json)\n");
            code.Append($"{indent}echo \"@@{n}@@{{ $claim_got_{n} }}@@{{ $claim_want_{n} }}@@\"\n");
        }
        return (code.ToString(), lines);
    }
}
