using System.Runtime.CompilerServices;

using KScript.Runtime;

namespace KScript.Data
{
    /// <summary>
    /// The statements a run has sent, newest last, for <c>@queries()</c>: the last <see cref="Limit"/> of them. In a
    /// test it is the test's own statements, so a test can check how many queries a page makes.
    /// </summary>
    internal sealed class QueryLog
    {
        public const int Limit = 1000;

        private static readonly ConditionalWeakTable<Interpreter, QueryLog> Logs = new ConditionalWeakTable<Interpreter, QueryLog>();

        // Keep a snapshot of the bindings, but only construct script maps if @queries() is called.
        // Store one or two bindings inline. Either can be null. Snapshot never returns an object[].
        private static readonly object Missing = new();
        private readonly record struct Entry(string Sql, string Database, object First, object Second)
        {
            internal List<object> Values()
            {
                if (First is not object[] many)
                    return Second == Missing ? new List<object>(1) { Shown(First) }
                        : new List<object>(2) { Shown(First), Shown(Second) };
                var result = new List<object>(many.Length);
                foreach (object value in many) result.Add(Shown(value));
                return result;
            }
        }

        // Only immutable scalar values can wait for conversion until @queries() is read.
        private static object Snapshot(object value) => value is long or int or short or byte or decimal or float
            ? value : Shown(value);
        // Three four-reference entries fit the original initial budget of twelve references.
        private readonly Queue<Entry> entries = new(3);

        /// <summary>True once the running test has started its own list.</summary>
        private bool inTest;

        public static void Note(Interpreter interpreter, Database database, SqlStatement statement)
        {
            if (interpreter == null) return;
            QueryLog log = For(interpreter);
            int count = statement.ParameterCount;
            object first, second = Missing;
            if (count == 0) first = Array.Empty<object>();
            else if (count <= 2)
            {
                first = Snapshot(statement.ParameterAt(0));
                if (count == 2) second = Snapshot(statement.ParameterAt(1));
            }
            else
            {
                var many = new object[count];
                for (int i = 0; i < many.Length; i++) many[i] = Snapshot(statement.ParameterAt(i));
                first = many;
            }
            lock (log.entries)
            {
                if (log.entries.Count == Limit) log.entries.Dequeue();
                log.entries.Enqueue(new Entry(statement.Text, database.Name, first, second));
            }
        }

        /// <summary>A parameter as a script sees it: numbers as numbers, dates and blobs as text.</summary>
        internal static object Shown(object value) => value switch
        {
            null => null,
            string or bool or double => value,
            long or int or short or byte or decimal or float => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture),
            byte[] bytes => Convert.ToBase64String(bytes),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
        };

        /// <summary>The statements so far, oldest first.</summary>
        public static List<object> Of(Interpreter interpreter)
        {
            QueryLog log = For(interpreter);
            lock (log.entries)
            {
                var result = new List<object>(log.entries.Count);
                foreach (Entry entry in log.entries)
                    result.Add(new ScriptMap(3)
                    {
                        ["sql"] = entry.Sql,
                        ["bindings"] = entry.Values(),
                        ["database"] = entry.Database,
                    });
                return result;
            }
        }

        private static QueryLog For(Interpreter interpreter)
        {
            QueryLog log = Logs.GetValue(interpreter, static _ => new QueryLog());
            KScriptHost host = interpreter.Host;
            if (host.TestRunning && !log.inTest) log.StartTest(host);
            return log;
        }

        // Keep the test cleanup callback off the per-statement allocation path.
        private void StartTest(KScriptHost host)
        {
            lock (entries)
            {
                if (inTest) return;
                entries.Clear();
                inTest = true;
            }
            host.AfterTest.Add(() =>
            {
                lock (entries)
                {
                    entries.Clear();
                    inTest = false;
                }
            });
        }
    }
}
