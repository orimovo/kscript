using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using KScript.Data;
using KScript.Runtime;
using KScript.Runtime.Timing;
using Xunit.Abstractions;

namespace KScript.Tests;

public sealed class NativeDataAuthTests(ITestOutputHelper output)
{
    [Fact]
    public void KeyAndTextRowsPreserveNullsAndBoundCapacityHints()
    {
        var table = new DataTable();
        table.Columns.Add("key", typeof(int));
        table.Columns.Add("label", typeof(string));
        table.Rows.Add(-3, DBNull.Value);
        table.Rows.Add(DBNull.Value, "café & tea");
        using var reader = table.CreateDataReader();
        var plan = new SqlRowPlan(reader);
        Assert.True(reader.Read());
        var first = plan.Read(reader);
        Assert.True(reader.Read());
        var second = plan.Read(reader);
        Assert.Equal(-3d, first["key"]);
        Assert.Null(first["label"]);
        Assert.Null(second["key"]);
        Assert.Equal("café & tea", second["label"]);
        plan.ObserveCount(int.MaxValue);
        Assert.Equal(256, plan.Capacity);
        plan.ObserveCount(0);
        Assert.Equal(0, plan.Capacity);
    }

    [Fact]
    public void LiteralPostgresQueriesKeepTheReaderPlanWithoutBindingValues()
    {
        const string sql = "select 1 as n";
        var literal = DataPackage.Bind(null, sql, PostgresDialect.Instance);
        Assert.NotNull(literal.Template);
        Assert.Same(literal, DataPackage.Bind(null, sql, PostgresDialect.Instance));
        Assert.Equal(sql, literal.Text);
        Assert.Null(literal.PositionalText);
        Assert.Empty(literal.Parameters);
        Assert.Null(DataPackage.Bind(null, sql, SqliteDialect.Instance).Template);
        Assert.Equal("select '{}'", DataPackage.Bind(null, "select '{{}}'", PostgresDialect.Instance).Text);
    }

    [Fact]
    public void PlansShareLayoutButNeverValuesAndRecheckSchema()
    {
        var table = new DataTable();
        table.Columns.Add("id", typeof(int));
        table.Columns.Add("amount", typeof(decimal));
        table.Columns.Add("name", typeof(string));
        table.Columns.Add("total", typeof(long));
        table.Columns.Add("small", typeof(short));
        table.Columns.Add("flag", typeof(bool));
        table.Rows.Add(42, 1.25m, "Ada", 12345678901L, -3, true);
        table.Rows.Add(43, null, null, null, null, false);
        using var reader = table.CreateDataReader();
        var template = new SqlTemplate("select 1", PostgresDialect.Instance);
        var plan = template.ResultPlan(reader);
        Assert.True(reader.Read());
        var first = plan.Read(reader);
        for (int i = 0; i < reader.FieldCount; i++)
            Assert.Equal(Rows.Plain(reader.GetValue(i)), first[reader.GetName(i)]);
        Assert.True(reader.Read());
        Assert.Same(plan, template.ResultPlan(reader));
        first.Remove("id");
        first["changed"] = true;
        var second = plan.Read(reader);
        Assert.Equal(43d, second["id"]);
        Assert.False(second.ContainsKey("changed"));
        foreach (string key in new[] { "amount", "name", "total", "small" }) Assert.Null(second[key]);
        var scalar = new DataTable();
        scalar.Columns.Add("id", typeof(int));
        scalar.Rows.Add(12);
        using var other = scalar.CreateDataReader();
        Assert.True(other.Read());
        var single = template.ResultPlan(other);
        Assert.NotSame(plan, single);
        Assert.Equal(12d, Assert.Single(single.Read(other)).Value);
        var changed = new DataTable();
        changed.Columns.Add("id", typeof(string));
        using var differentType = changed.CreateDataReader();
        Assert.False(single.Matches(differentType));
        var renamed = new DataTable();
        renamed.Columns.Add("key", typeof(int));
        using var differentName = renamed.CreateDataReader();
        Assert.False(single.Matches(differentName));
    }

    [Fact]
    public void TypedReaderPreservesNullsAndFloatingPointValues()
    {
        var table = new DataTable();
        table.Columns.Add("flag", typeof(bool));
        table.Columns.Add("ratio", typeof(float));
        table.Columns.Add("weight", typeof(double));
        table.Columns.Add("label", typeof(string));
        table.Rows.Add(true, 0.25f, -0d, "");
        table.Rows.Add(false, 42f, 7d, "label");
        table.Rows.Add(DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
        using var reader = table.CreateDataReader();
        var plan = new SqlRowPlan(reader);
        while (reader.Read())
        {
            var row = plan.Read(reader);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                object expected = Rows.Plain(reader.GetValue(i));
                object actual = row[reader.GetName(i)];
                if (expected is double number)
                    Assert.Equal(BitConverter.DoubleToInt64Bits(number), BitConverter.DoubleToInt64Bits(Assert.IsType<double>(actual)));
                else Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void RepeatedRowsAllocateLessThanGenericMaterialization()
    {
        var table = new DataTable();
        table.Columns.Add("id", typeof(int));
        table.Columns.Add("name", typeof(string));
        table.Rows.Add(42, "Ada");
        using var reader = table.CreateDataReader();
        Assert.True(reader.Read());
        var plan = new SqlRowPlan(reader);
        ScriptMap Generic()
        {
            var row = new ScriptMap(reader.FieldCount);
            for (int i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = Rows.Plain(reader.GetValue(i));
            return row;
        }
        long Measure(Func<ScriptMap> read)
        {
            for (int i = 0; i < 100; i++) read();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) GC.KeepAlive(read());
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        long generic = Measure(Generic), planned = Measure(() => plan.Read(reader));
        output.WriteLine($"Bytes per 1000 rows generic={generic}, planned={planned}");
        Assert.True(planned < generic);
    }

    [Fact]
    public void JwtParsesFreshMapsAndPreservesBearerText()
    {
        var parser = new JwtType();
        string header = Base64Url.EncodeToString("""{"alg":"RS256","typ":"JWT"}"""u8);
        string body = Base64Url.EncodeToString("""{"sub":"Ada","exp":4102444800}"""u8);
        string token = $"{header}.{body}.sig";
        var first = Assert.IsType<NativeText>(parser.Parse($"  bEaReR   {token}  ").Value);
        Assert.Equal(token, first.Text);
        Assert.IsType<ScriptMap>(first.Part("header")).Remove("alg");
        Assert.IsType<ScriptMap>(first.Part("claims"))["sub"] = "changed";
        var second = Assert.IsType<NativeText>(parser.Parse(token).Value);
        Assert.Equal("RS256", Assert.IsType<ScriptMap>(second.Part("header"))["alg"]);
        Assert.Equal("Ada", Assert.IsType<ScriptMap>(second.Part("claims"))["sub"]);

        for (int i = 0; i < 100; i++) parser.Parse(token);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) GC.KeepAlive(parser.Parse(token).Value);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"Bytes per 1000 JWTs={bytes}");
    }

    [Theory]
    [InlineData("e30.e30", "it needs three parts separated by dots (header.payload.signature)")]
    [InlineData("e30.!.sig", "its header and payload must be base64url JSON")]
    [InlineData("W10.e30.sig", "its header and payload must be JSON objects")]
    [InlineData("e30.bnVsbA.sig", "its header and payload must be JSON objects")]
    public void JwtPreservesMalformedTokenErrors(string token, string reason)
    {
        var parsed = new JwtType().Parse(token);
        Assert.Null(parsed.Value);
        Assert.Equal(reason, parsed.Reason);
    }

    [Fact]
    public void JwtSharesOnlyStandardNamesAndChecksTheLayoutOnEveryRead()
    {
        var parser = new JwtType();
        (ScriptMap Header, ScriptMap Claims) Read(string header, string body)
        {
            string Encode(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
            var token = Assert.IsType<NativeText>(parser.Parse($"{Encode(header)}.{Encode(body)}.sig").Value);
            return (Assert.IsType<ScriptMap>(token.Part("header")), Assert.IsType<ScriptMap>(token.Part("claims")));
        }

        const string header = """{"alg":"HS256","typ":"JWT"}""";
        var first = Read(header, """{"sub":"Ada","exp":1}""");
        var second = Read("""{"alg":"RS256","typ":"JWT"}""", """{"sub":"Ben","exp":null}""");
        Assert.NotNull(first.Header.SharedNames);
        Assert.NotNull(first.Claims.SharedNames);
        Assert.Same(first.Header.SharedNames, second.Header.SharedNames);
        Assert.Same(first.Claims.SharedNames, second.Claims.SharedNames);
        first.Header.Clear();
        first.Claims.Remove("exp");
        first.Claims["sub"] = "changed";
        Assert.Equal("RS256", second.Header["alg"]);
        Assert.Equal("Ben", second.Claims["sub"]);
        Assert.Null(second.Claims["exp"]);

        var changed = Read("""{"alg":"none"}""", """{"exp":2,"sub":"first","s\u0075b":"last"}""");
        Assert.Equal(new[] { "alg" }, changed.Header.Keys);
        Assert.Equal(new[] { "exp", "sub" }, changed.Claims.Keys);
        Assert.Equal("last", changed.Claims["sub"]);
        var custom = Read(header, """{"sub":"Cy","private":true}""");
        Assert.Null(custom.Claims.SharedNames);
        Assert.True(Assert.IsType<bool>(custom.Claims["private"]));
        var fresh = Read(header, """{"sub":"Dee","exp":3}""");
        Assert.Same(second.Claims.SharedNames, fresh.Claims.SharedNames);
        Assert.Equal(3d, fresh.Claims["exp"]);
        Assert.Equal("Ben", second.Claims["sub"]);
    }

    [Theory]
    [InlineData("HS256", "42", "4102444800", "true")]
    [InlineData("HS256", "42", "1", "false")]
    [InlineData("HS256", "42", "null", "false")]
    [InlineData("HS256", "42", "\"4102444800\"", "false")]
    [InlineData("HS256", "43", "4102444800", "false")]
    [InlineData("none", "42", "4102444800", "false")]
    public void JwtFieldsDriveMiddlewareClaimChecks(string algorithm, string subject, string expiry, string expected)
    {
        string header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($$"""{"alg":"{{algorithm}}","typ":"JWT"}"""));
        string body = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($$"""{"sub":"{{subject}}","exp":{{expiry}}}"""));
        string code = $"""
            $token = '{header}.{body}.sig' as jwt
            echo $token.header.alg == 'HS256' and $token.expires != null and not $token.is_expired and $token.claims.sub == '42'
            """;
        Assert.Equal(expected, ScriptRunner.Run(code, path: Path.Combine(Path.GetTempPath(), "jwt-fields.kscript")).Trim());
    }

    [Fact]
    public void JwtExpiryFollowsMutableClaimsAndPreservesRangeErrors()
    {
        var token = Assert.IsType<NativeText>(new JwtType().Parse("e30.e30.sig").Value);
        var claims = Assert.IsType<ScriptMap>(token.Part("claims"));
        var fields = new CorePackage().Fields.Where(field => field.Receiver == "jwt").ToDictionary(field => field.Name);
        bool Expired() => Assert.IsType<bool>(fields["is_expired"].Handler(token, null));

        claims["exp"] = 4102444800d;
        Assert.IsType<DateTime>(fields["expires"].Handler(token, null));
        Assert.False(Expired());
        claims["exp"] = 1.5d;
        Assert.True(Expired());
        claims["exp"] = "1";
        Assert.False(Expired());
        claims.Remove("exp");
        Assert.False(Expired());
        foreach (long edge in new[] { DateTimeOffset.MinValue.ToUnixTimeSeconds(), DateTimeOffset.MaxValue.ToUnixTimeSeconds() })
        {
            claims["exp"] = (double)edge;
            Assert.Equal(edge < 0, Expired());
            claims["exp"] = (double)(edge + Math.Sign(edge));
            Assert.Throws<ArgumentOutOfRangeException>(() => Expired());
        }
    }

    [Fact]
    public async Task CompiledSplitKeepsEmptyFieldsExtraPartsAndFreshLists()
    {
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        interpreter.Options.Compile = Compilation.Full;
        var module = interpreter.LoadText("""
            fn parts(raw: string) {
              return $raw->split('.')
            }
            """, "split-fields.kscript");
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("parts", out object target));
        var handler = Assert.IsType<UserFunction>(target);
        foreach (string raw in new[] { "a.b.c", "a.b.c", "", ".", "..", "a..", ".b.c", "a.b.c.", "a.b.c.d.e", "Zoë.👋.sig", "a.b.c" })
        {
            interpreter.BeginRequest(default);
            object[] args = [raw];
            Assert.True(handler.CanCallPlain(args));
            var parts = Assert.IsType<List<object>>(await interpreter.CallPlainAsync(handler, args));
            Assert.Equal(raw.Split('.').Cast<object>(), parts);
            parts.Clear();
        }
    }

    [Fact]
    public async Task CompiledEnvironmentReadsObserveRotationAndConfigFallback()
    {
        var host = KScriptHost.ForText(new StringWriter());
        host.HideEnvironment = true;
        host.ConfigEnvironment = new Dictionary<string, string> { ["TEST_KEY"] = "configured" };
        var interpreter = new Interpreter(host);
        interpreter.Options.Compile = Compilation.Regions;
        var module = interpreter.LoadText("""
            fn sign(message: string) {
              return $message->hmac(@env('TEST_KEY'), format: base64url)
            }
            """, "signed.kscript");
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("sign", out object target));
        var handler = Assert.IsType<UserFunction>(target);
        foreach (string key in new[] { "configured", "first", "second", "configured" })
        {
            host.EnvironmentOverrides = key == "configured" ? null : new Dictionary<string, string> { ["TEST_KEY"] = key };
            interpreter.BeginRequest(default);
            object[] args = ["payload"];
            Assert.True(handler.CanCallPlain(args));
            string expected = Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), "payload"u8));
            Assert.Equal(expected, await interpreter.CallPlainAsync(handler, args));
        }
    }

    private sealed class SigningPackage : KScriptPackage
    {
        public override string Name => "KScript.Signing";
        public override string Description => "A host-supplied signing method.";
        protected override void Register(PackageBuilder p) =>
            p.Method("string", "hmac", "key, format?: 'hex'|base64url", "The host signature.", "string", (_, _) => "custom");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WarmSigningSitesRespectChangesInDispatch(bool ownTables)
    {
        var host = KScriptHost.ForText(new StringWriter());
        host.EnvironmentOverrides = new Dictionary<string, string> { ["TEST_KEY"] = "first" };
        var interpreter = new Interpreter(host);
        interpreter.Options.Compile = Compilation.Regions;
        var module = interpreter.LoadText("""
            fn replacement(name) => 'second'
            fn sign(message: string) {
              return $message->hmac(@env('TEST_KEY'), format: base64url)
            }
            """, "warm-sign.kscript");
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("sign", out object target));
        var handler = Assert.IsType<UserFunction>(target);
        Assert.True(handler.CanCallPlain(["payload"]));

        string Sign()
        {
            interpreter.BeginRequest(default);
            return Assert.IsType<string>(interpreter.CallPlain(handler, ["payload"]));
        }

        Assert.Equal(Base64Url.EncodeToString(HMACSHA256.HashData("first"u8, "payload"u8)), Sign());
        var recorder = new TimingRecorder();
        var saved = Timings.Recorder;
        try
        {
            Timings.Recorder = recorder;
            Sign();
        }
        finally { Timings.Recorder = saved; }
        Assert.Contains(recorder.Totals(), t => t.Name == "@env");
        Assert.Contains(recorder.Totals(), t => t.Name == "string->hmac");

        Assert.True(module.Globals.TryGetFunction("replacement", out object replacement));
        module.Globals.DeclareFunction("env", replacement);
        Assert.Equal(Base64Url.EncodeToString(HMACSHA256.HashData("second"u8, "payload"u8)), Sign());

        if (ownTables) module.OwnTables();
        int count = module.Tables.Methods.Count;
        module.Tables = module.Tables.With(new SigningPackage(), commands: false);
        Assert.Equal(count, module.Tables.Methods.Count);
        Assert.Equal("custom", Sign());

        var custom = interpreter.LoadText("""
            extend string {
              override fn hmac(key, format) => 'custom-' + $key
            }
            """, "custom-sign.kscript");
        interpreter.RunModule(custom);
        Extensions.Import(module, custom);
        // The extension's plain format parameter rejects the built-in's bare word.
        Assert.Contains("Unknown name 'base64url'", Assert.Throws<KScriptException>(() => Sign()).Message);
    }

    [Fact]
    public void SplitPrefixUsesExactTextAndCurrentSignature()
    {
        var host = KScriptHost.ForText(new StringWriter());
        host.HideEnvironment = true;
        var interpreter = new Interpreter(host);
        interpreter.Options.Compile = Compilation.Regions;
        var module = interpreter.LoadText("""
            fn verify(raw: string) {
              $fields = $raw->split('|')
              if $fields->count() != 3 => return false
              $joined = $fields[0] + '|' + $fields[1]
              return @secure_equals($joined->hmac(@env('SIGN_KEY'), format: base64url), $fields[2])
            }
            """, "split-signature.kscript");
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("verify", out object target));
        var handler = Assert.IsType<UserFunction>(target);
        Assert.True(handler.CanCallPlain(["a.b.c"]));

        bool Verify(string raw, string key)
        {
            host.EnvironmentOverrides = new Dictionary<string, string> { ["SIGN_KEY"] = key };
            interpreter.BeginRequest(default);
            return Assert.IsType<bool>(interpreter.CallPlain(handler, [raw]));
        }

        foreach (string prefix in new[] { "|", "Zoë|👋", "a|", "|b", new string('x', 400) + "|abc" })
        {
            const string key = "clé";
            string signature = Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(prefix)));
            string raw = prefix + "|" + signature;
            Assert.True(Verify(raw, key));
            Assert.False(Verify(raw, "rotated"));
            Assert.False(Verify(prefix, key));
            Assert.False(Verify(raw + "|", key));
            Assert.False(Verify(raw + "=", key));
            Assert.False(Verify(raw + "\0", key));
            Assert.False(Verify(prefix + "|" + new string('x', 200), key));
        }
    }

    [Fact]
    public void SplitPrefixIsASnapshotAndListMutationInvalidatesOffsets()
    {
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        interpreter.Options.Compile = Compilation.Regions;
        var module = interpreter.LoadText("""
            fn change(raw: string) {
              $parts = $raw->split('.')
              $before = $parts[0] + '.' + $parts[1]
              $parts[0] = 'new'
              $other = $parts[0] + ':' + $parts[1]
              $after = $parts[0] + '.' + $parts[1]
              return [$before, $other, $after, $parts]
            }
            """, "split-mutation.kscript");
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("change", out object target));
        var handler = Assert.IsType<UserFunction>(target);
        Assert.True(handler.CanCallPlain(["a.b.c"]));
        foreach (string raw in new[] { "a.b.c", "a.b.c.d", "a.b.c" })
        {
            interpreter.BeginRequest(default);
            var result = Assert.IsType<List<object>>(interpreter.CallPlain(handler, [raw]));
            Assert.Equal("a.b", result[0]);
            Assert.Equal("new:b", result[1]);
            Assert.Equal("new.b", result[2]);
            var parts = Assert.IsAssignableFrom<List<object>>(result[3]);
            Assert.Equal(raw.Split('.').Cast<object>().Skip(1).Prepend("new"), parts);
            parts.Clear();
        }
    }

    [Fact]
    public async Task ConsecutiveRequestsVerifyTheCurrentKeyAndExpiryBeforeReturningClaims()
    {
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        interpreter.Options.Compile = Compilation.Full;
        var module = interpreter.LoadText("""
            fn verified(raw: string, key: string) {
              $parts = $raw->split('.')
              $message = $parts[0] + '.' + $parts[1]
              if not @secure_equals($message->hmac($key, format: base64url), $parts[2]) => return false
              $token = $raw as jwt
              if $token.header.alg != 'HS256' or $token.expires == null or $token.is_expired => return false
              return $token.claims.sub
            }
            """, "jwt-requests.kscript");
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("verified", out object target));
        var handler = Assert.IsType<UserFunction>(target);

        string Token(string subject, long expiry, string key)
        {
            string header = Base64Url.EncodeToString("""{"alg":"HS256","typ":"JWT"}"""u8);
            string payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($$"""{"sub":"{{subject}}","exp":{{expiry}}}"""));
            string message = $"{header}.{payload}";
            byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(message));
            return $"{message}.{Base64Url.EncodeToString(signature)}";
        }
        async Task<object> Request(string token, string key)
        {
            interpreter.BeginRequest(default);
            object[] args = [token, key];
            Assert.True(handler.CanCallPlain(args));
            return await interpreter.CallPlainAsync(handler, args);
        }

        string first = Token("Ada", 4102444800, "one");
        Assert.Equal("Ada", await Request(first, "one"));
        Assert.False(Assert.IsType<bool>(await Request(first, "two")));
        Assert.Equal("Ben", await Request(Token("Ben", 4102444800, "two"), "two"));
        Assert.False(Assert.IsType<bool>(await Request(Token("Ben", 1, "two"), "two")));
        Assert.Equal("Cy", await Request(Token("Cy", 4102444800, "two"), "two"));
    }

    [Theory]
    [InlineData("HS512", "JWT")]
    [InlineData("PS384", "jwt")]
    [InlineData("ES256", "custom")]
    [InlineData("RS25X", "JWT")]
    [InlineData("custom", "application/jwt")]
    public void JwtHeaderStringsPreserveCaseAndCustomValues(string algorithm, string type)
    {
        var parser = new JwtType();
        string header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($$"""{"alg":"{{algorithm}}","typ":"{{type}}"}"""));
        var token = Assert.IsType<NativeText>(parser.Parse($"{header}.e30.sig").Value);
        var fields = Assert.IsType<ScriptMap>(token.Part("header"));
        Assert.Equal(algorithm, fields["alg"]);
        Assert.Equal(type, fields["typ"]);
    }

    [Fact]
    public void JwtReadsUnicodeAndUsesLastDuplicateClaim()
    {
        string payload = Base64Url.EncodeToString("""{"sub":"first","sub":"Zoë 👋"}"""u8);
        var jwt = Assert.IsType<NativeText>(new JwtType().Parse($"e30.{payload}.sig").Value);
        Assert.Equal("Zoë 👋", Assert.IsType<ScriptMap>(jwt.Part("claims"))["sub"]);
    }

    [Theory]
    [InlineData("{/*comment*/}")]
    [InlineData("{\"sub\":42,}")]
    [InlineData("{}{}")]
    [InlineData("[]")]
    public void JwtRequiresOneStrictObject(string body)
    {
        string payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(body));
        Assert.Null(new JwtType().Parse($"e30.{payload}.sig").Value);
    }
}
