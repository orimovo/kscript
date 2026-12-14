using KScript.Data;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class SqlAutocommitTests : DataFixture
{
    [Fact]
    public void PostgresPositionalParametersKeepStorageTypesAndOrder()
    {
        using var command = new Npgsql.NpgsqlCommand();
        var date = new DateTime(2026, 1, 1);
        var id = Guid.NewGuid();
        object[] values = [long.MaxValue, 2, 2.5d, "text", false, date, id, null];
        var parameters = command.Parameters;
        Database.BindPositional(parameters, new SqlStatement("", values, "select $1,$2,$3,$4,$5,$6,$7,$8"));
        Assert.All(parameters.Cast<Npgsql.NpgsqlParameter>(), p => Assert.Empty(p.ParameterName));
        Assert.Equal(long.MaxValue, Assert.IsType<Npgsql.NpgsqlParameter<long>>(parameters[0]).TypedValue);
        Assert.Equal(2, Assert.IsType<Npgsql.NpgsqlParameter<int>>(parameters[1]).TypedValue);
        Assert.Equal(2.5d, Assert.IsType<Npgsql.NpgsqlParameter<double>>(parameters[2]).TypedValue);
        Assert.Equal("text", Assert.IsType<Npgsql.NpgsqlParameter<string>>(parameters[3]).TypedValue);
        Assert.False(Assert.IsType<Npgsql.NpgsqlParameter<bool>>(parameters[4]).TypedValue);
        Assert.Equal(date, Assert.IsType<Npgsql.NpgsqlParameter<DateTime>>(parameters[5]).TypedValue);
        Assert.Equal(id, parameters[6].Value);
        Assert.Same(DBNull.Value, parameters[7].Value);
    }

    [Fact]
    public void SourceKeysShareOnlyIdenticalConnectionStrings()
    {
        var settings = new DatabaseSettings { ConnectionString = "Database=test" };
        var same = new DatabaseSettings { ConnectionString = new string("Database=test".ToCharArray()) };
        var different = new DatabaseSettings { ConnectionString = "Database=Test" };
        Assert.Same(settings.SourceKey, settings.SourceKey);
        var pools = new HashSet<DatabaseSettings.ConnectionKey> { settings.SourceKey };
        Assert.Contains(same.SourceKey, pools);
        Assert.DoesNotContain(different.SourceKey, pools);
    }

    [Fact]
    public async Task WritesDistinguishAffectedCountsFromReturnedRows()
    {
        if (Server != null) DatabaseServer.Reset(Server);
        var host = KScriptHost.ForText(new StringWriter());
        var it = new Interpreter(host);
        var db = Database.For(host, Project, null);
        if (db.Dialect is not (PostgresDialect or SqliteDialect)) return;
        db.Execute(null, new SqlStatement("create table notes (id integer primary key)", []));
        ValueTask<object> Run(string sql) => db.RunAsync(it, DataPackage.Bind(null, sql, db.Dialect));

        Assert.Equal(2d, await Run("insert into notes values (1),(2)"));
        Assert.Equal(0d, await Run("delete from notes where id = 3"));
        var rows = Assert.IsType<List<object>>(await Run("delete from notes where id = 1 returning id"));
        Assert.Equal(1d, Assert.IsType<ScriptMap>(Assert.Single(rows))["id"]);
        Assert.Empty(Assert.IsType<List<object>>(await Run("delete from notes where id = 1 returning id")));
        Assert.Equal(1d, await Run("delete from notes"));
        Assert.Equal(5, QueryLog.Of(it).Count);
    }

    [Fact]
    public async Task EachAsyncStatementIsVisibleToAnIndependentConnection()
    {
        if (Server != null) DatabaseServer.Reset(Server);
        var host = KScriptHost.ForText(new StringWriter());
        var it = new Interpreter(host);
        var db = Database.For(host, Project, null);
        db.Execute(null, new SqlStatement("create table notes (id integer primary key, title text)", []));
        using var observer = db.OpenConnection();
        using var read = observer.CreateCommand();
        read.CommandText = "select title from notes where id = 7";
        Task<object> Run(string sql) => db.RunAsync(it, DataPackage.Bind(null, sql, db.Dialect)).AsTask();

        await Run("select 7 as id");
        Assert.Equal(1d, await Run("insert into notes values (7, 'first')"));
        Assert.Equal("first", read.ExecuteScalar());
        Assert.Equal(1d, await Run("update notes set title = 'second' where id = 7"));
        Assert.Equal("second", read.ExecuteScalar());
        var rows = Assert.IsType<List<object>>(await Run(read.CommandText));
        Assert.Equal("second", Assert.IsType<ScriptMap>(Assert.Single(rows))["title"]);
        Assert.Equal(1d, await Run("delete from notes where id = 7"));
        Assert.Null(read.ExecuteScalar());
        Assert.Equal(5, QueryLog.Of(it).Count);
    }

    [Fact]
    public async Task FailedStatementPreservesEarlierCommitsAndBindingSnapshots()
    {
        if (Server != null) DatabaseServer.Reset(Server);
        var host = KScriptHost.ForText(new StringWriter());
        var interpreter = new Interpreter(host);
        var db = Database.For(host, Project, null);
        db.Execute(null, new SqlStatement("create table notes (id integer primary key, title text)", Array.Empty<object>()));

        using var observer = db.OpenConnection();
        object[] pair = { 1, "first" };
        var insert = new SqlStatement("insert into notes (id, title) values (@p1, @p2)", pair);
        Assert.Equal(1d, await db.RunAsync(interpreter, insert));
        pair[1] = "changed";
        Assert.Equal(1d, await db.RunAsync(interpreter, new SqlStatement("update notes set title = @p2 where id = @p1", pair)));
        pair[1] = null;
        var error = await Assert.ThrowsAsync<KScriptException>(() => db.RunAsync(interpreter, insert).AsTask());
        Assert.Equal("UniqueViolation", error.Type);
        pair[0] = 2;
        pair[1] = "next";

        using (var read = observer.CreateCommand())
        {
            read.CommandText = "select title from notes where id = 1";
            Assert.Equal("changed", read.ExecuteScalar());
        }
        Assert.Equal(1d, await db.RunAsync(interpreter, insert));
        var log = QueryLog.Of(interpreter);
        Assert.Equal(4, log.Count);
        List<object> Bindings(int at) => (List<object>)((ScriptMap)log[at])["bindings"];
        Assert.Equal(new object[] { 1d, "first" }, Bindings(0));
        Assert.Equal(new object[] { 1d, "changed" }, Bindings(1));
        Assert.Equal(new object[] { 1d, null }, Bindings(2));
        Assert.Equal(new object[] { 2d, "next" }, Bindings(3));
    }
}
