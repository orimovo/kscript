using KScript.Runtime;

using static KScript.Tests.ScriptRunner;

namespace KScript.Tests;

/// <summary>Packages: imports, and the Terminal, Math, IO, Markdown and Net packages.</summary>
public class PackageTests
{
    [Theory]
    [InlineData(128, 256)]
    [InlineData(129, 257)]
    public void HmacUsesTheWholeUtf8KeyAndPayload(int keyLength, int length)
    {
        string key = new string('東', keyLength);
        string payload = new string('é', length);
        var utf8 = System.Text.Encoding.UTF8;
        byte[] expected = System.Security.Cryptography.HMACSHA256.HashData(utf8.GetBytes(key), utf8.GetBytes(payload));
        Assert.Equal(Convert.ToHexStringLower(expected), Eval($"'{payload}'->hmac('{key}')"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(4096)]
    public void SecureEqualsHandlesShortAndLongUtf8Inputs(int length)
    {
        string value = new string('東', length);
        Assert.Equal("true", Eval($"@secure_equals('{value}', '{value}')"));
        Assert.Equal("false", Eval($"@secure_equals('{value}', '{value}a')"));
    }

    [Fact]
    public void SecureEqualsPreservesUtf8AndDistinguishesPaddingAtTheDigestBoundary()
    {
        string[] texts = ["", "\0", "a", "a\0", "\0a", "a\0b", "\uFFFD", "\uD800",
            new('x', 63), new('x', 64), new('x', 65), new('é', 32), new('é', 33), new('東', 22)];
        foreach (string left in texts)
        foreach (string right in texts)
        {
            var utf8 = System.Text.Encoding.UTF8;
            Assert.Equal(utf8.GetBytes(left).SequenceEqual(utf8.GetBytes(right)), CorePackage.SecureEquals(left, right));
        }
    }

    [Theory]
    [InlineData("sha1", "2f3902cd1626fa7fdfb67e93109f50412ad71531", "LzkCzRYm-n_ftn6TEJ9QQSrXFTE")]
    [InlineData("sha256", "5d98b45c90a207fa998ce639fea6f02ecc8cc3f36fef81d694fb856b4d0a28ca", "XZi0XJCiB_qZjOY5_qbwLsyMw_Nv74HWlPuFa00KKMo")]
    [InlineData("sha512", "185beceee65a5ed7e43f7cc98530bfab1b0d00679488a47225255d04594fd7f17ed6908e7a08df57ac14c9e56c2fdef83ee9adaf9df2ff9f61465898c5d78c00", "GFvs7uZaXtfkP3zJhTC_qxsNAGeUiKRyJSVdBFlP1_F-1pCOegjfV6wUyeVsL974Pumtr53y_59hRliYxdeMAA")]
    public void HmacSupportsUnpaddedBase64UrlAndDefaultsToHex(string algorithm, string hex, string encoded)
    {
        Assert.Equal(hex, Eval($"'payload'->hmac('key', {algorithm})"));
        Assert.Equal(encoded, Eval($"'payload'->hmac('key', {algorithm}, base64url)"));
        if (algorithm == "sha256")
            Assert.Equal(encoded, Eval("'payload'->hmac('key', format: base64url)"));
    }

    [Fact]
    public void ConcurrentReadersShareTheSameCoreParameters()
    {
        var split = new CorePackage().Methods.Single(m => m.Receiver == "string" && m.Name == "split").Info.Signatures[0];
        var parameters = new KScript.Metadata.ParameterInfo[32];
        Parallel.For(0, parameters.Length, i => parameters[i] = split.Parameters[0]);
        Assert.All(parameters, p => Assert.Same(split.Parameters[0], p));
    }

    [Fact]
    public void Deferred_core_bindings_match_the_host_catalog_and_share_the_first_lookup()
    {
        var registry = new PackageRegistry();
        var eager = new Interpreter(packages: registry).LoadText("<kscript><echo>ready</echo></kscript>");
        registry = new PackageRegistry();
        var lazy = new Interpreter(packages: registry, options: new InterpreterOptions { DeferCoreBindings = true })
            .LoadText("<kscript><echo>ready</echo></kscript>");

        Assert.Equal(eager.Elements.Keys, lazy.Elements.Keys);
        Assert.Equal(eager.Variables.Keys, lazy.Variables.Keys);
        Assert.Equal(eager.EchoFormats.Keys, lazy.EchoFormats.Keys);
        var first = new MethodDefinition[16];
        Parallel.For(0, first.Length, i => first[i] = lazy.Methods["string:upper"]);
        Assert.All(first, m => Assert.Same(first[0], m));
        Assert.Equal(eager.Methods.Keys, lazy.Methods.Keys);
        Assert.Equal(eager.Commands.Keys, lazy.Commands.Keys);
        Assert.Equal(eager.Fields.Keys, lazy.Fields.Keys);
        Assert.Same(registry.Core.Commands["range"], lazy.Commands["range"]);
    }

    [Fact]
    public void A_package_import_can_override_a_deferred_core_method()
    {
        var registry = new PackageRegistry();
        registry.Register(new UpperPackage());
        var output = new StringWriter();
        var interpreter = new Interpreter(KScriptHost.ForText(output), registry, new InterpreterOptions { DeferCoreBindings = true });
        interpreter.RunText("<kscript><import package=\"Upper\" /><echo>{ 'hello'->upper() }</echo></kscript>");
        Assert.Equal("custom", output.ToString().Trim());
    }

    private sealed class UpperPackage : KScriptPackage
    {
        public override string Name => "KScript.Upper";
        public override string Description => "A host-supplied text method.";
        protected override void Register(PackageBuilder p) =>
            p.Method("string", "upper", "", "The host's uppercase text.", "string", (_, _) => "custom");
    }

    #region Imports

    [Fact]
    public void PackageElementsNeedAnImport()
    {
        KScriptException ex = Fails("<input into=\"x\">?</input>");
        Assert.Equal("Import", ex.Type);
        Assert.Contains("<import package=\"KScript.Terminal\" />", ex.Message);
    }

    [Fact]
    public void PackageCommandsNeedAnImport()
    {
        KScriptException ex = Fails("<echo>{ @sqrt(4) }</echo>");
        Assert.Contains("KScript.Math", ex.Message);
    }

    [Fact]
    public void ImportsWithAndWithoutPrefix()
    {
        Assert.Equal("2\n", RunBody("<echo>{ @sqrt(4) }</echo>", "", "KScript.Math"));
        Assert.Equal("3 3\n", Run("<kscript><import package=\"Math\" as=\"math\" /><echo>{ @math.sqrt(9) } { math.sqrt(9) }</echo></kscript>"));
    }

    [Fact]
    public void APrefixedImportKeepsCommandsUnderThePrefix()
    {
        Assert.Throws<KScriptException>(() => Run("<kscript><import package=\"KScript.Math\" as=\"m\" /><echo>{ @sqrt(9) }</echo></kscript>"));
    }

    [Fact]
    public void UnknownPackagesSuggestTheClosest()
    {
        KScriptException ex = Assert.Throws<KScriptException>(() => Run("<kscript><import package=\"KScript.Termnal\" /></kscript>"));
        Assert.Contains("KScript.Terminal", ex.Message);
    }

    [Fact]
    public void ImportsGoAtTheTop()
    {
        Assert.Throws<KScriptException>(() => Run("<kscript><if test=\"true\"><import package=\"KScript.Math\" /></if></kscript>"));
    }

    [Fact]
    public void DefaultPackagesComeFromOptions()
    {
        var options = new InterpreterOptions();
        options.DefaultPackages.Add("KScript.Math");
        Assert.Equal("2\n", Run("<kscript><echo>{ @sqrt(4) }</echo></kscript>", options: options));
    }

    [Fact]
    public void ScriptImports()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kscript-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "lib.ks.xml"), "<kscript><fn name=\"double\" params=\"n\" value=\"$n * 2\" /><let name=\"limit\" value=\"10\" const=\"yes\" /></kscript>");
            string main = Path.Combine(dir, "main.ks.xml");
            Assert.Equal("8 10 6\n", Run("<kscript><import path=\"lib.ks.xml\" as=\"lib\" /><import path=\"lib.ks.xml\" names=\"double\" /><echo>{ lib.double(4) } { lib.limit } { @double(3) }</echo></kscript>", path: main));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PackageRegistryLoadsLazily()
    {
        var registry = PackageRegistry.Default;
        Assert.True(registry.IsKnown("Terminal"));
        Assert.Equal("KScript.Terminal", PackageRegistry.Normalise("terminal".Replace("t", "T", StringComparison.Ordinal)[..1] + "erminal"));
        Assert.NotNull(registry.Get("KScript.Terminal"));
        Assert.Null(registry.Get("KScript.Nothing"));
    }

    #endregion

    #region Terminal

    [Fact]
    public void InputConvertsAndRetries()
    {
        Assert.Equal("Age: \nPlease enter a whole number.\nAge: \n43\n", RunBody("<input into=\"age\" type=\"int\">Age: </input><echo>{ $age + 1 }</echo>", "abc\n42\n", "KScript.Terminal"));
    }

    [Fact]
    public void InputDefault()
    {
        Assert.EndsWith("Kyle\n", RunBody("<input into=\"name\" default=\"'Kyle'\">Name? </input><echo>$name</echo>", "\n", "KScript.Terminal"));
    }

    [Fact]
    public void InputWithNoMoreInputIsAnError()
    {
        Assert.Throws<KScriptException>(() => RunBody("<input into=\"name\">Name? </input>", "", "KScript.Terminal"));
    }

    [Fact]
    public void MenuPicksByNumberOrLabel()
    {
        Assert.EndsWith("Exit 1\n", RunBody("<menu into=\"choice\" at=\"i\" options=\"['Settings', 'Exit']\">Next?</menu><echo>$choice $i</echo>", "2\n", "KScript.Terminal"));
        Assert.EndsWith("Settings\n", RunBody("<menu into=\"choice\" options=\"['Settings', 'Exit']\" /><echo>$choice</echo>", "settings\n", "KScript.Terminal"));
    }

    [Fact]
    public void ConfirmAndPause()
    {
        Assert.EndsWith("true\n", RunBody("<confirm into=\"ok\">Sure?</confirm><echo>$ok</echo>", "y\n", "KScript.Terminal"));
        Assert.EndsWith("false\n", RunBody("<confirm into=\"ok\" default=\"no\">Sure?</confirm><echo>$ok</echo>", "\n", "KScript.Terminal"));
        Assert.StartsWith("Press enter", RunBody("<pause>Press enter</pause>", "\n", "KScript.Terminal"));
    }

    [Fact]
    public void ColoursArePlainWhenNotATerminal()
    {
        Assert.Equal("ok\n", RunBody("<echo>{ @color('ok', color: 'green') }</echo>", "", "KScript.Terminal"));
        Assert.Equal("false\n", RunBody("<echo>{ @is_terminal() }</echo>", "", "KScript.Terminal"));
    }

    [Fact]
    public void MarkdownEchoFormat()
    {
        string output = RunBody("<echo format=\"markdown\">\n  # Title\n  Some **bold** text\n  - one\n  - two\n</echo>", "", "KScript.Terminal");
        Assert.Equal("Title\n\nSome bold text\n\n• one\n• two\n", output);
    }

    [Fact]
    public void MarkdownEchoNeedsTerminal()
    {
        KScriptException ex = Fails("<echo format=\"markdown\">x</echo>");
        Assert.Contains("KScript.Terminal", ex.Message);
    }

    #endregion

    #region Math

    [Theory]
    [InlineData("@sqrt(16)", "4")]
    [InlineData("2 ** 8", "256")]
    [InlineData("@round(2.345, digits: 2)", "2.35")]
    [InlineData("@clamp(15, min: 0, max: 10)", "10")]
    [InlineData("@median(3, 1, 2, 10)", "2.5")]
    [InlineData("@average([2, 4])", "3")]
    [InlineData("@gcd(a: 12, b: 18)", "6")]
    [InlineData("@factorial(5)", "120")]
    [InlineData("$pi->round(digits: 4)", "3.1416")]
    [InlineData("[1, 2, 3]->median()", "2")]
    public void MathCommands(string expression, string expected)
    {
        Assert.Equal(expected, Eval(expression, "KScript.Math"));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(3, 4)]
    [InlineData(16, 22)]
    public void RandomBytesReturnTheRequestedEncoding(int count, int base64Length)
    {
        string hex = Eval($"@random_bytes({count})", "KScript.Math");
        Assert.Matches("^[0-9a-f]+$", hex);
        Assert.Equal(count, Convert.FromHexString(hex).Length);
        string url = Eval($"@random_bytes(format: 'base64url', count: {count})", "KScript.Math");
        Assert.Matches("^[A-Za-z0-9_-]+$", url);
        Assert.Equal(base64Length, url.Length);
        string padded = url.Replace('-', '+').Replace('_', '/').PadRight((url.Length + 3) / 4 * 4, '=');
        Assert.Equal(count, Convert.FromBase64String(padded).Length);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("65537")]
    [InlineData("16, format: 'text'")]
    public void RandomBytesRejectInvalidRequests(string arguments)
    {
        Assert.Equal("Argument", Fails($"<echo>{{ @random_bytes({arguments}) }}</echo>", "KScript.Math").Type);
    }

    [Fact]
    public void ASeededGeneratorGivesSfc32sNumbers()
    {
        // The numbers JavaScript's sfc32 gives for this seed, run 15 times first.
        string Run(string body) => ScriptRunner.RunBody(
            "<let name=\"r\" value=\"@random_generator('000102030405060708090a0b0c0d0e0f')\" />" + body, "", "KScript.Math").TrimEnd('\n');
        Assert.Equal("1700192633 4113955211 2246991127",
            Run("<echo value=\"[$r->next(), $r->next(), $r->next()]->join(' ')\" />"));
        Assert.Equal("1700192633,4113955211,2246991127,0.932252493221313,49,-4,30,1 5 4 2 3",
            Run("<echo value=\"[$r->next(), $r->next(), $r->next(), $r->float(), $r->int(1, 100), $r->int(-5, 5), $r->pick([10, 20, 30]), $r->shuffle([1, 2, 3, 4, 5])->join(' ')]->join(',')\" />"));
        Assert.Equal(Eval("@random_generator('a'->hmac('key'))->next()", "KScript.Math"), Eval("@random_generator('a'->hmac('key'))->next()", "KScript.Math"));
    }

    [Theory]
    [InlineData("'abc'")]
    [InlineData("'00112233'")]
    [InlineData("'zz0102030405060708090a0b0c0d0e0f'")]
    public void ASeedMustBeSixteenBytesOfHex(string seed)
    {
        Assert.Equal("Argument", Fails($"<echo>{{ @random_generator({seed})->next() }}</echo>", "KScript.Math").Type);
    }

    [Fact]
    public void ASeededIntNeedsLowAtMostHigh()
    {
        Assert.Equal("Argument", Fails("<echo>{ @random_generator('000102030405060708090a0b0c0d0e0f')->int(5, 1) }</echo>", "KScript.Math").Type);
        Assert.Equal("Argument", Fails("<echo>{ @random_generator('000102030405060708090a0b0c0d0e0f')->pick([]) }</echo>", "KScript.Math").Type);
    }

    [Fact]
    public void MathKeepsWholeNumbersExactAtAnySize()
    {
        Assert.Equal("NaN 6 12 0", Eval("[@sign(@sqrt(-1)), @gcd(12, 18), @lcm(4, 6), @lcm(0, 5)]->join(' ')", "KScript.Math"));
        Assert.Equal("2", Eval("@gcd(-9223372036854775808, 2)", "KScript.Math"));
        Assert.Equal("12000000028000000000", Eval("@lcm(4000000000, 3000000007)", "KScript.Math"));
        Assert.Equal("51090942171709440000", Eval("@factorial(21)", "KScript.Math"));
        Assert.Equal("6", Eval("@gcd(12.9, -18.4)", "KScript.Math"));
        Assert.Contains("@random() works with whole numbers up to 9007199254740992", Fails("<echo>{ @random(1, 9223372036854775807) }</echo>", "KScript.Math").Message);
    }

    [Fact]
    public void ASeedBelongsToItsOwnRun()
    {
        // One run's seed leaves the next run's numbers alone: eight rolls of a million never repeat by chance.
        const string rolls = "<echo>{ [1, 2, 3, 4, 5, 6, 7, 8]->map(fn(i) => @random(1, 1000000))->join(' ') }</echo>";
        string seeded = RunBody("<do>@random_seed(7)</do>" + rolls, "", "KScript.Math");
        Assert.Equal(seeded, RunBody("<do>@random_seed(7)</do>" + rolls, "", "KScript.Math"));
        Assert.NotEqual(seeded, RunBody(rolls, "", "KScript.Math"));
        Assert.Equal("3", Eval("@shuffle([1, 2, 3])->count()", "KScript.Math"));
    }

    [Fact]
    public void RandomIsRepeatableWithASeed()
    {
        string a = RunBody("<do>@random_seed(7)</do><echo>{ @random(low: 1, high: 100) } { @random(low: 1, high: 100) }</echo>", "", "KScript.Math");
        string b = RunBody("<do>@random_seed(7)</do><echo>{ @random(low: 1, high: 100) } { @random(low: 1, high: 100) }</echo>", "", "KScript.Math");
        Assert.Equal(a, b);
    }

    #endregion

    #region IO

    [Fact]
    public void FilesCanBeWrittenListedReadMovedAndDeleted()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kscript-io-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string script = """
                <kscript>
                  <import package="KScript.IO" />
                  <do>@write('out/a.txt', 'hello')</do>
                  <do>@write('out/a.txt', @char_of(10) + 'again', append)</do>
                  <do>@write('out/data.json', value: { n: 1 })</do>
                  <echo>{ @read('out/a.txt', as: lines)->count() } { @read('out/data.json').n }</echo>
                  <for each="f" in="@files('out', pattern: '*.txt')">
                    <echo>{ $f.name } { $f.extension } { $f.size gt 0 }</echo>
                  </for>
                  <do>@create_folder('moved')</do>
                  <do>@move('out/a.txt', 'moved')</do>
                  <do>@copy('moved/a.txt', 'moved/b.txt')</do>
                  <echo>{ @exists('out/a.txt') } { @is_file('moved/a.txt') } { @is_file('moved/b.txt') }</echo>
                  <do>@delete('moved')</do>
                  <echo>{ @is_folder('moved') }</echo>
                </kscript>
                """;
            Assert.Equal("2 1\na.txt txt true\nfalse true true\nfalse\n", Run(script, path: Path.Combine(dir, "io.ks.xml")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MissingFilesAreFileNotFound()
    {
        Assert.Equal("FileNotFound\n", RunBody("<try><echo>{ @read('/no/such/file.txt') }</echo><catch as=\"e\"><echo>$e.type</echo></catch></try>", "", "KScript.IO"));
    }

    [Fact]
    public void MoveDoesntOverwriteUnlessAsked()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kscript-mv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
            File.WriteAllText(Path.Combine(dir, "b.txt"), "b");
            string path = Path.Combine(dir, "s.ks.xml");
            Assert.Throws<KScriptException>(() => Run("<kscript><import package=\"KScript.IO\" /><do>@move('a.txt', 'b.txt')</do></kscript>", path: path));
            Run("<kscript><import package=\"KScript.IO\" /><do>@move('a.txt', 'b.txt', overwrite: true)</do></kscript>", path: path);
            Assert.Equal("a", File.ReadAllText(Path.Combine(dir, "b.txt")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    #endregion

    #region Markdown and Net

    [Fact]
    public void MarkdownToHtml()
    {
        Assert.Equal("Hi|<h1 id=\"hi\">Hi</h1>", Eval("@markdown('# Hi').title + '|' + @markdown('# Hi').html->trim()", "KScript.Markdown"));
        Assert.Equal("<p><em>x</em></p>", Eval("'*x*'->convert(from: markdown, to: html)->trim()", "KScript.Markdown"));
    }

    [Fact]
    public void Markdown_heading_ids_are_githubs()
    {
        string html = KScript.Markdown.MarkdownText.ToHtml("## 1. About us\n\n## Änderungen und Kontakt\n\n## The isolink.app community\n\n## About us");
        Assert.Contains("<h2 id=\"1-about-us\">", html);
        Assert.Contains("<h2 id=\"änderungen-und-kontakt\">", html);
        Assert.Contains("<h2 id=\"the-isolinkapp-community\">", html);
        Assert.Contains("<h2 id=\"about-us\">", html);
        Assert.Equal(html, KScript.Pages.PageMarkdown.ToHtml("## 1. About us\n\n## Änderungen und Kontakt\n\n## The isolink.app community\n\n## About us"));
    }

    [Fact]
    public void Markdown_links_a_bare_email_address()
    {
        string html = KScript.Markdown.MarkdownText.ToHtml("Email privacy@waggr.app. Or [write](mailto:a@b.co) to a@b.co, not `c@d.co`.");
        Assert.Equal("<p>Email <a href=\"mailto:privacy@waggr.app\">privacy@waggr.app</a>. Or <a href=\"mailto:a@b.co\">write</a> to <a href=\"mailto:a@b.co\">a@b.co</a>, not <code>c@d.co</code>.</p>", html.Trim());
    }

    [Fact]
    public void FrontMatterEndsAtALineOfThreeDashes()
    {
        // An empty block, with nothing between its two lines.
        Assert.Equal("0|body", Eval("@markdown('---' + @char_of(10) + '---' + @char_of(10) + 'body').meta->count() + '|' + @markdown('---' + @char_of(10) + '---' + @char_of(10) + 'body').text", "KScript.Markdown"));
        Assert.Equal("0|", Eval("@markdown('---' + @char_of(10) + '---').meta->count() + '|' + @markdown('---' + @char_of(10) + '---').text", "KScript.Markdown"));
        // Only a line that is exactly --- ends the block: not a value with dashes in it, and not ----.
        var (meta, body) = KScript.Markdown.MarkdownText.SplitFrontMatter("---\ntitle: A\nnote: --- x\n---\nbody\n---\nmore");
        Assert.Equal("A", meta["title"]);
        Assert.Equal("body\n---\nmore", body);
        Assert.Equal("---\ntitle: A\n----\nbody", KScript.Markdown.MarkdownText.SplitFrontMatter("---\ntitle: A\n----\nbody").Body);
    }

    [Fact]
    public void FrontMatter()
    {
        Assert.Equal("Post 3", Eval("@markdown('---\ntitle: Post\nn: 3\n---\nBody').title + ' ' + @markdown('---\ntitle: Post\nn: 3\n---\nBody').meta.n", "KScript.Markdown"));
    }

    [Fact]
    public void NetHelpers()
    {
        Assert.Equal("a=1&b=x%20y", Eval("@query_string({ a: 1, b: 'x y' })", "KScript.Net"));
        KScriptException ex = Fails("<echo>{ @api('ftp://example.com') }</echo>", "KScript.Net");
        Assert.Contains("http", ex.Message);
    }

    #endregion
}
