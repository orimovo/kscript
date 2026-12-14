using System.Data.Common;
using KScript.Runtime;

namespace KScript.Data;

// Only the immutable result layout is reusable. PostgreSQL has fixed column types
// within a result set. SQLite can change types from row to row.
internal sealed class SqlRowPlan
{
    private readonly string[] names;
    private readonly Type[] types;
    private readonly bool unique;
    private readonly bool integerAndText;

    // A size hint only. Never retain a row, and bound the cost of a later small result.
    private int capacity;
    internal int Capacity => Volatile.Read(ref capacity);
    internal void ObserveCount(int count)
    {
        int next = Math.Min(count, 256);
        if (Capacity != next) Volatile.Write(ref capacity, next);
    }

    internal SqlRowPlan(DbDataReader reader)
    {
        int count = reader.FieldCount;
        names = new string[count];
        types = new Type[count];
        unique = true;
        var seen = count > 1 ? new HashSet<string>(count, StringComparer.Ordinal) : null;
        for (int i = 0; i < count; i++)
        {
            names[i] = reader.GetName(i);
            types[i] = reader.GetFieldType(i);
            if (seen != null && !seen.Add(names[i])) unique = false;
        }
        integerAndText = unique && count == 2 && types[0] == typeof(int) && types[1] == typeof(string);
    }

    // Revalidate even for prepared SQL. A view, a search path or the types of
    // bound parameters can change the result of an otherwise identical query.
    internal bool Matches(DbDataReader reader)
    {
        if (reader.FieldCount != names.Length) return false;
        for (int i = 0; i < names.Length; i++)
            if (reader.GetName(i) != names[i] || reader.GetFieldType(i) != types[i]) return false;
        return true;
    }

    internal ScriptMap Read(DbDataReader reader)
    {
        // Resolve this common key/value layout once per result, including
        // the provider types. Both columns may still be null on any row.
        if (integerAndText)
            return ScriptMap.WithInlineRow(names, reader.IsDBNull(0) ? null : Boxes.Of((double)reader.GetInt32(0)),
                reader.GetValue(1) as string);
        if (!unique)
        {
            var map = new ScriptMap(names.Length);
            for (int i = 0; i < names.Length; i++) map[names[i]] = ReadValue(reader, i);
            return map;
        }
        // A scalar result still has its column name and still lives in a list.
        if (names.Length == 1) return ScriptMap.WithInlineRow(names, ReadValue(reader, 0));
        if (names.Length == 2) return ScriptMap.WithInlineRow(names, ReadValue(reader, 0), ReadValue(reader, 1));
        var values = new object[names.Length];
        for (int i = 0; i < names.Length; i++) values[i] = ReadValue(reader, i);
        return ScriptMap.WithSharedNames(names, values);
    }

    private object ReadValue(DbDataReader reader, int i)
    {
        // Avoid boxing a provider integer only to unbox it and box a script number.
        Type type = types[i];
        if (type == typeof(int)) return reader.IsDBNull(i) ? null : Boxes.Of((double)reader.GetInt32(i));
        if (type == typeof(long)) return reader.IsDBNull(i) ? null : Boxes.Of((double)reader.GetInt64(i));
        if (type == typeof(short)) return reader.IsDBNull(i) ? null : Boxes.Of((double)reader.GetInt16(i));
        // Text already is a reference. GetValue handles DBNull in one provider read.
        if (type == typeof(string)) return reader.GetValue(i) as string;
        if (type == typeof(decimal)) return reader.IsDBNull(i) ? null : Boxes.Of((double)reader.GetDecimal(i));
        if (type == typeof(bool)) return reader.IsDBNull(i) ? null : Boxes.Of(reader.GetBoolean(i));
        if (type == typeof(float)) return reader.IsDBNull(i) ? null : Boxes.Of((double)reader.GetFloat(i));
        if (type == typeof(double)) return reader.IsDBNull(i) ? null : Boxes.Of(reader.GetDouble(i));
        return Rows.Plain(reader.GetValue(i));
    }
}
