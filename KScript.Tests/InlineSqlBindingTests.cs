using KScript.Data;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class InlineSqlBindingTests : DataFixture
{
    [Fact]
    public void RebindingDoesNotChangePriorStatementsOrLogSnapshots()
    {
        var host = KScriptHost.ForText(new StringWriter());
        var interpreter = new Interpreter(host);
        var module = interpreter.CreateModule(null, new[] { "KScript.Data" });
        var scope = new Scope();
        scope.Declare("a", null);
        scope.Declare("b", null);
        var call = new CallContext(interpreter, "sql", null, scope: scope, module: module);
        SqlStatement Bind() => DataPackage.Bind(call, "select {$a}, {$b}", PostgresDialect.Instance);
        var db = Database.For(host, Project, null);
        var single = DataPackage.Bind(call, "select {$a}", PostgresDialect.Instance);
        Assert.Equal(1, single.ParameterCount);
        Assert.Null(single.ParameterAt(0));
        QueryLog.Note(interpreter, db, single);
        var pair = Bind();
        Assert.Equal(2, pair.ParameterCount);
        Assert.Null(pair.ParameterAt(1));
        QueryLog.Note(interpreter, db, pair);
        scope.Assign("a", 7d);
        scope.Assign("b", new List<object> { "one", "two" });
        var expanded = Bind();
        Assert.Equal("select @p1, (@p2, @p3)", expanded.Text);
        Assert.Null(expanded.PositionalText);
        Assert.Equal(new object[] { 7L, "one", "two" }, expanded.Parameters);
        scope.Assign("a", new List<object>());
        scope.Assign("b", "later");
        var empty = Bind();
        Assert.Equal("select (NULL), @p1", empty.Text);
        Assert.Equal("later", empty.ParameterAt(0));
        scope.Assign("a", 8d);
        var rebound = Bind();
        Assert.Equal("select $1, $2", rebound.PositionalText);
        Assert.Equal(new object[] { 8L, "later" }, rebound.Parameters);
        QueryLog.Note(interpreter, db, rebound);
        Assert.Null(Assert.Single(single.Parameters));
        Assert.Equal(new object[] { null, null }, pair.Parameters);
        var log = QueryLog.Of(interpreter);
        List<object> Bindings(int i) => (List<object>)((ScriptMap)log[i])["bindings"];
        Assert.Null(Assert.Single(Bindings(0)));
        Assert.Equal(new object[] { null, null }, Bindings(1));
        Assert.Equal(new object[] { 8d, "later" }, Bindings(2));
    }

    [Fact]
    public void RepeatedBindingsInTransactionRespectRollback()
    {
        Assert.Equal(new[] { "first", "second", "0" }, Lines("""
            @sql('create table items (id integer primary key, title text)')
            try {
              transaction {
                for id in [1, 2] {
                  $title = ['first', 'second'][$id - 1]
                  @sql('insert into items values ({$id}, {$title})')
                  echo @sql('select title from items where id = {$id}')[0].title
                }
                throw Conflict(message: 'undo')
              }
            } catch Conflict {
              echo @sql('select count(*) as n from items')[0].n
            }
            """));
    }
}
