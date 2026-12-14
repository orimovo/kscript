using KScript.Data;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class SqlPoolAndResultTests : DataFixture
{
    [Fact]
    public void PoolKeysIncludeDialectAndUseOrdinalEquality()
    {
        static DatabaseSettings Settings(Dialect dialect, string text) =>
            new() { Dialect = dialect, ConnectionString = text };
        var first = Settings(PostgresDialect.Instance, "Database=example");
        Assert.Same(first.PoolKey, first.PoolKey);
        var keys = new HashSet<DatabaseSettings.ConnectionKey> { first.PoolKey };
        Assert.Contains(Settings(PostgresDialect.Instance, new string("Database=example".ToCharArray())).PoolKey, keys);
        Assert.DoesNotContain(Settings(PostgresDialect.Instance, "Database=Example").PoolKey, keys);
        Assert.DoesNotContain(Settings(SqliteDialect.Instance, "Database=example").PoolKey, keys);
    }

    [Fact]
    public async Task ConcurrentPoolLookupsRespectClearing()
    {
        static Npgsql.NpgsqlDataSource Lookup() =>
            PostgresDialect.Source(new DatabaseSettings { ConnectionString = "Host=localhost;Database=phase24" });
        var sources = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(Lookup)));
        Assert.All(sources, source => Assert.Same(sources[0], source));
        PostgresDialect.Instance.ClearPools();
        Assert.NotSame(sources[0], Lookup());
    }

    [Fact]
    public async Task RepeatedReadsKeepNullsFirstRowAndLaterErrors()
    {
        if (Server?.StartsWith("postgres", StringComparison.Ordinal) != true) return;
        Environment.SetEnvironmentVariable("DATABASE_URL", Server);
        var host = KScriptHost.ForText(new StringWriter());
        var interpreter = new Interpreter(host);
        var db = Database.For(host, Project, null);
        ValueTask<object> Read(string sql, bool first = false) =>
            db.RunAsync(interpreter, DataPackage.Bind(null, sql, db.Dialect), first);

        const string sql = "select null::int as k, 'abc'::text as v union all select 2, null";
        for (int i = 0; i < 8; i++)
        {
            var rows = Assert.IsType<List<object>>(await Read(sql));
            Assert.Equal("""[{"k":null,"v":"abc"},{"k":2,"v":null}]""", Values.ToJson(rows));
            var first = Assert.IsType<CallSite.FirstItem>(await Read(sql, true));
            Assert.Equal("""{"k":null,"v":"abc"}""", Values.ToJson(first.Value));
        }
        Assert.Null(Assert.IsType<CallSite.FirstItem>(await Read("select 1 where false", true)).Value);
        await Assert.ThrowsAsync<KScriptException>(() => Read("select 1 / i from generate_series(1,0,-1) i", true).AsTask());
        Assert.Equal("""[{"k":2}]""", Values.ToJson(await Read("select 1 as k, 2 as k")));
        Assert.Equal(19, QueryLog.Of(interpreter).Count);
    }
}
