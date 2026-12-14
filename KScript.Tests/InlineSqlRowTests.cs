using System.Data;
using KScript.Data;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class InlineSqlRowTests
{
    [Fact]
    public void SharedRowsStayIndependentThroughCopiesUpdatesAndPromotion()
    {
        using var table = new DataTable();
        table.Columns.Add("id", typeof(int));
        table.Columns.Add("title", typeof(string));
        table.Rows.Add(1, DBNull.Value);
        table.Rows.Add(DBNull.Value, "next");
        using var reader = table.CreateDataReader();
        var plan = new SqlRowPlan(reader);
        Assert.True(reader.Read());
        var row = Assert.IsType<ScriptMap>(plan.Read(reader));
        Assert.True(reader.Read());
        var sibling = plan.Read(reader);
        Assert.Same(row.SharedNames, sibling.SharedNames);
        Assert.Equal("""{"id":1,"title":null}""", Values.ToJson(row));
        var copy = new ScriptMap(row);
        var shared = row.CopySharingNames();
        var values = new object[3];
        row.Values.CopyTo(values, 1);
        Assert.Equal(new object[] { null, 1d, null }, values);

        var walker = row.GetEnumerator();
        row.StoreAt(0, "id", 3d);
        row["title"] = "updated";
        Assert.True(walker.MoveNext());
        Assert.Equal(3d, walker.Current.Value);
        Assert.Equal("updated", row.SharedValue(1));
        Assert.Equal("updated", row.ReadKey("title"));
        Assert.False(row.TryAdd("id", 0d));
        row.Add("extra", true);
        Assert.Throws<InvalidOperationException>(() => walker.MoveNext());
        Assert.Equal("""{"id":3,"title":"updated","extra":true}""", Values.ToJson(row));
        Assert.True(shared.Remove("id", out object removed));
        Assert.Equal(1d, removed);
        shared.Add("id", 4d);
        Assert.Equal(new[] { "title", "id" }, shared.Keys);
        Assert.Equal("""{"id":1,"title":null}""", Values.ToJson(copy));
        Assert.Equal("""{"id":null,"title":"next"}""", Values.ToJson(sibling));
    }

    [Fact]
    public void NullScalarAndOtherColumnTypesPreserveOrderAndCapacityChanges()
    {
        using var table = new DataTable();
        table.Columns.Add("amount", typeof(decimal));
        table.Rows.Add(DBNull.Value);
        using (var reader = table.CreateDataReader())
        {
            Assert.True(reader.Read());
            var scalar = new SqlRowPlan(reader).Read(reader);
            Assert.Null(Assert.Single(scalar).Value);
            scalar.Clear();
            scalar.Add("reused", 1d);
            Assert.Equal("reused", Assert.Single(scalar).Key);
        }
        table.Columns.Add("active", typeof(bool));
        table.Rows.Add(2.5m, true);
        using var pair = table.CreateDataReader();
        Assert.True(pair.Read());
        Assert.True(pair.Read());
        var row = new SqlRowPlan(pair).Read(pair);
        row.TrimExcess();
        Assert.Equal(new object[] { 2.5d, true }, row.Values);
        row.EnsureCapacity(40);
        for (int i = 0; i < 30; i++) row.Add("key" + i, i);
        for (int i = 0; i < 30; i++) Assert.Equal(i, row["key" + i]);
        Assert.Equal(2.5d, row["amount"]);
        Assert.Equal(true, row["active"]);
    }
}
