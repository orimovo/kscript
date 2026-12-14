using KScript.Data;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class PostgresLeaseTests : DataFixture
{
    [Fact]
    public async Task ReopeningResetsTheServerSessionAndClearingRetiresActiveWrappers()
    {
        if (Server?.StartsWith("postgres", StringComparison.Ordinal) != true) return;
        var settings = DatabaseSettings.FromOptions("main", new ScriptMap { ["url"] = Server }, Project);
        var dialect = settings.Dialect;
        var first = await dialect.OpenAsync(settings, default);
        await using (first)
        {
            await using var command = first.Connection.CreateCommand();
            command.CommandText = "set application_name = 'kscript_lease_test'";
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(System.Data.ConnectionState.Closed, first.Connection.State);

        await using (var second = await dialect.OpenAsync(settings, default))
        {
            Assert.Same(first.Connection, second.Connection);
            await using var command = second.Connection.CreateCommand();
            command.CommandText = "show application_name";
            Assert.NotEqual("kscript_lease_test", await command.ExecuteScalarAsync());
            dialect.ClearPools();
        }
        await using var next = await dialect.OpenAsync(settings, default);
        Assert.NotSame(first.Connection, next.Connection);
    }

    [Fact]
    public async Task CancellationAndConcurrentCommandsKeepBindingsIndependent()
    {
        if (Server?.StartsWith("postgres", StringComparison.Ordinal) != true) return;
        Environment.SetEnvironmentVariable("DATABASE_URL", Server);
        var host = KScriptHost.ForText(new StringWriter());
        var db = Database.For(host, Project, null);
        var interpreter = new Interpreter(host);
        using var cancel = new CancellationTokenSource();
        interpreter.Options.Cancellation = cancel.Token;
        var waiting = db.RunAsync(interpreter, new SqlStatement("select pg_sleep(10)", [])).AsTask();
        cancel.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async n =>
        {
            var it = new Interpreter(host);
            for (int i = 0; i < 12; i++)
            {
                long id = n * 100 + i;
                var query = new SqlStatement("select @p1 as id", [id], "select $1 as id");
                var rows = Assert.IsType<List<object>>(await db.RunAsync(it, query));
                Assert.Equal((double)id, Assert.IsType<ScriptMap>(Assert.Single(rows))["id"]);
            }
            Assert.Equal(12, QueryLog.Of(it).Count);
        }));
    }

    [Fact]
    public async Task AFailedCommandAndCancellationDoNotChangeLaterBindingsOrTheQueryLog()
    {
        if (Server?.StartsWith("postgres", StringComparison.Ordinal) != true) return;
        Environment.SetEnvironmentVariable("DATABASE_URL", Server);
        var host = KScriptHost.ForText(new StringWriter());
        var it = new Interpreter(host);
        var db = Database.For(host, Project, null);
        async Task<object> Read(object value)
        {
            var rows = Assert.IsType<List<object>>(await db.RunAsync(it,
                new SqlStatement("select @p1 as value", [value], "select $1 as value")));
            return Assert.IsType<ScriptMap>(Assert.Single(rows))["value"];
        }
        Assert.Equal("first", await Read("first"));
        await Assert.ThrowsAsync<KScriptException>(() => db.RunAsync(it,
            new SqlStatement("select 1/@p1", [0L], "select 1/$1")).AsTask());
        using var cancel = new CancellationTokenSource();
        it.Options.Cancellation = cancel.Token;
        var wait = db.RunAsync(it, new SqlStatement("select pg_sleep(@p1)", [10d], "select pg_sleep($1)")).AsTask();
        cancel.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        it.Options.Cancellation = default;
        for (int i = 0; i < 8; ++i)
        {
            Assert.Equal("next" + i, await Read("next" + i));
            Assert.Equal((double)i, await Read((long)i));
            Assert.Equal(true, await Read(true));
            Assert.Equal(i + 0.5, await Read(i + 0.5));
        }
        var log = QueryLog.Of(it);
        Assert.Equal(35, log.Count);
        Assert.Equal("first", Assert.Single(Assert.IsType<List<object>>(Assert.IsType<ScriptMap>(log[0])["bindings"])));
    }
}
