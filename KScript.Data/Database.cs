using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;

using KScript.Metadata;
using KScript.Projects;
using KScript.Runtime;
using KScript.Syntax.Text;

namespace KScript.Data
{
    /// <summary>
    /// Where one named connection goes, from <c>database.connections.&lt;name&gt;</c> in the project's config. With no
    /// config, <c>main</c> is SQLite in data/app.sqlite in the project folder.
    /// </summary>
    internal sealed class DatabaseSettings
    {
        public string Name { get; init; }

        public Dialect Dialect { get; init; }

        public string ConnectionString { get; init; }

        // Reuse the hash across pool lookups without retaining a pool that
        // ClearPools may have removed. Equal settings still share a pool.
        internal ConnectionKey SourceKey => field ??= new ConnectionKey(ConnectionString);
        internal sealed class ConnectionKey(string text) : IEquatable<ConnectionKey>
        {
            internal string Text { get; } = text;
            private readonly int hash = StringComparer.Ordinal.GetHashCode(text);
            public override int GetHashCode() => hash;
            public bool Equals(ConnectionKey other) => ReferenceEquals(this, other) || Text == other?.Text;
            public override bool Equals(object other) => other is ConnectionKey key && Equals(key);
        }

        // Server settings are reused across requests. Build their lookup key only once.
        internal ConnectionKey PoolKey => field ??= new ConnectionKey(Dialect.Name + "|" + ConnectionString);

        /// <summary>Where the database is, for messages: a file path, or "memory".</summary>
        public string Where { get; init; }

        /// <summary>The file of a SQLite database, or null.</summary>
        public string File { get; init; }

        /// <summary>True for a SQLite database in memory, which lasts while one connection to it is open.</summary>
        public bool Memory { get; init; }

        /// <summary>Where a server database is, or null for SQLite.</summary>
        public ServerAddress Address { get; init; }

        public const string DefaultName = "main";

        public const string DefaultFile = "data/app.sqlite";

        /// <summary>The folder relative paths start from: the one with kscript.json, or the script's.</summary>
        public static string ProjectFolder(string scriptFolder)
        {
            string config = ProjectConfig.Find(scriptFolder);
            return config != null ? Path.GetDirectoryName(config) : scriptFolder;
        }

        // Config copies retain the same immutable URL string across requests. Never retain
        // old credentials after a reload, or cache relative SQLite paths across projects.
        private static readonly ConditionalWeakTable<string, DatabaseSettings> ServerUrls = new();

        /// <summary>The settings of a connection, read from the config of the script in <paramref name="folder"/>.</summary>
        public static DatabaseSettings Resolve(KScriptHost host, string folder, string name)
        {
            ScriptMap config = ConfigValue.For(host, folder).Values.GetValueOrDefault("database") as ScriptMap;
            string wanted = name ?? (config?.GetValueOrDefault("default") is object d && d != null ? Values.ToStr(d) : DefaultName);
            var connections = config?.GetValueOrDefault("connections") as ScriptMap;
            ScriptMap options = connections?.GetValueOrDefault(wanted) as ScriptMap;
            if (options == null)
            {
                if (connections != null && connections.Count > 0 || wanted != DefaultName)
                {
                    IEnumerable<string> known = connections?.Keys ?? Enumerable.Empty<string>();
                    string close = Spelling.Closest(wanted, known);
                    throw new KScriptException($"There is no database connection called '{wanted}'." + (close != null ? $" Did you mean {close}?" : string.Empty)
                        + $" Add it to your config under database.connections.{wanted}, with a url such as sqlite:data/{wanted}.sqlite.", ErrorTypes.Config);
                }
                string env = Environment.GetEnvironmentVariable("DATABASE_URL");
                options = new ScriptMap { ["url"] = string.IsNullOrWhiteSpace(env) ? "sqlite:" + DefaultFile : env };
            }
            string url = options.GetValueOrDefault("url") as string;
            if (url != null && ServerUrls.TryGetValue(url, out var cached) && cached.Name == wanted)
                return cached;
            var settings = FromOptions(wanted, options, ProjectFolder(folder));
            if (url != null && settings.Address != null) ServerUrls.TryAdd(url, settings);
            return settings;
        }

        internal static IEnumerable<string> LocalFiles(string folder, ConfigValue settings = null)
        {
            string root = ProjectFolder(folder);
            // Also keep a previous default database private after an app changes or relocates its connection.
            yield return Path.Combine(root, DefaultFile);
            yield return AppFolders.ProjectDataPath(root, DefaultFile);
            var config = (settings ?? ConfigValue.For(KScriptHost.ForText(new StringWriter()), folder)).Values.GetValueOrDefault("database") as ScriptMap;
            var connections = config?.GetValueOrDefault("connections") as ScriptMap;
            if (connections == null || connections.Count == 0)
                connections = new() { [DefaultName] = new ScriptMap { ["url"] = Environment.GetEnvironmentVariable("DATABASE_URL") } };

            foreach (var (name, value) in connections)
            {
                if (value is not ScriptMap options) continue;
                // Server connections remain lazy. Looking up private paths never opens a database.
                var (driver, address, _) = Location(name, options);
                if (driver is not ("sqlite" or "sqlite3")) continue;
                string file = string.IsNullOrWhiteSpace(address) ? DefaultFile : address.Trim();
                if (file == ":memory:") continue;
                yield return Path.GetFullPath(file, root);
                yield return AppFolders.ProjectDataPath(root, file);
            }
        }

        private static (string Driver, string Address, string Url) Location(string name, ScriptMap options)
        {
            string url = Text(options, "url");
            string driver = Text(options, "driver")?.ToLowerInvariant();
            string file = Text(options, "file") ?? Text(options, "database");
            if (url != null)
            {
                int colon = url.IndexOf(':');
                if (colon <= 0) throw new KScriptException($"The url of the '{name}' database connection should start with the database, such as sqlite:data/app.sqlite or postgres://user:password@localhost/app, not '{url}'.", ErrorTypes.Config);
                driver = url.Substring(0, colon).ToLowerInvariant();
                file = url.Substring(colon + 1);
                if (file.StartsWith("//", StringComparison.Ordinal)) file = file.Substring(2);
            }
            return (driver ?? "sqlite", file, url);
        }

        internal static DatabaseSettings FromOptions(string name, ScriptMap options, string root)
        {
            var (driver, file, url) = Location(name, options);
            switch (driver)
            {
                case "sqlite":
                case "sqlite3":
                    return Sqlite(name, string.IsNullOrWhiteSpace(file) ? DefaultFile : file.Trim(), root);
                case "postgres":
                case "postgresql":
                case "pgsql":
                    return Server(name, PostgresDialect.Instance, url != null ? ServerAddress.Parse(name, file, 5432) : ServerAddress.From(name, options, 5432));
                case "mysql":
                    return Server(name, MySqlDialect.MySql, url != null ? ServerAddress.Parse(name, file, 3306) : ServerAddress.From(name, options, 3306));
                case "mariadb":
                    return Server(name, MySqlDialect.MariaDb, url != null ? ServerAddress.Parse(name, file, 3306) : ServerAddress.From(name, options, 3306));
                default:
                    string close = Spelling.Closest(driver, new[] { "sqlite", "postgres", "mysql", "mariadb" });
                    throw new KScriptException($"'{driver}' isn't a database KScript.Data knows." + (close != null ? $" Did you mean {close}?" : string.Empty)
                        + " Use sqlite, postgres, mysql or mariadb, with a url such as sqlite:data/app.sqlite or postgres://user:password@localhost/app.", ErrorTypes.Config);
            }
        }

        /// <summary>A database on a server: Postgres, MySQL or MariaDB.</summary>
        private static DatabaseSettings Server(string name, Dialect dialect, ServerAddress address)
        {
            var parts = new List<(string, string)>();
            bool mysql = dialect is MySqlDialect;
            parts.Add((mysql ? "Server" : "Host", address.Host));
            parts.Add(("Port", address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (address.Database != null) parts.Add(("Database", address.Database));
            if (address.User != null) parts.Add((mysql ? "User ID" : "Username", address.User));
            if (address.Password != null) parts.Add(("Password", address.Password));
            foreach (KeyValuePair<string, string> option in address.Options)
            {
                parts.RemoveAll(p => string.Equals(p.Item1, option.Key, StringComparison.OrdinalIgnoreCase));
                parts.Add((option.Key, option.Value));
            }
            return new DatabaseSettings
            {
                Name = name,
                Dialect = dialect,
                Address = address,
                ConnectionString = string.Join(";", parts.Select(p => p.Item1 + "=" + ConnectionValue(p.Item2))),
                Where = (address.User != null ? address.User + "@" : string.Empty) + address.Host + ":" + address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + (address.Database != null ? "/" + address.Database : string.Empty),
            };
        }

        /// <summary>A value in a connection string: quoted when it has a ; or a quote in it, or spaces at its ends.</summary>
        internal static string ConnectionValue(string value) =>
            value.IndexOfAny(new[] { ';', '"', '\'', '=' }) >= 0 || value.Trim() != value ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

        private static DatabaseSettings Sqlite(string name, string file, string root)
        {
            if (file == ":memory:")
            {
                // A shared in-memory database, kept while kscript runs: every connection to it sees the same tables.
                string memory = "kscript-" + name + "-" + Math.Abs(StringComparer.Ordinal.GetHashCode(root)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return new DatabaseSettings
                {
                    Name = name,
                    Dialect = SqliteDialect.Instance,
                    ConnectionString = "Data Source=" + memory + ";Mode=Memory;Cache=Shared",
                    Where = "memory",
                    Memory = true,
                };
            }
            return SqliteFile(name, AppFolders.ProjectDataPath(root, file));
        }

        private static DatabaseSettings SqliteFile(string name, string path) => new DatabaseSettings
        {
            Name = name,
            Dialect = SqliteDialect.Instance,
            ConnectionString = "Data Source=\"" + path.Replace("\"", "\"\"") + "\";Mode=ReadWriteCreate",
            Where = path,
            File = path,
        };

        /// <summary>
        /// The database a worker of a parallel <c>kscript test</c> uses instead of this one, so workers never share
        /// rows: <c>data/app_test_2.sqlite</c> beside <c>data/app.sqlite</c>, or <c>app_test_2</c> on the same server.
        /// Null for a database in memory, which is each process's own already.
        /// </summary>
        public DatabaseSettings ForTestWorker(int worker)
        {
            string suffix = "_test_" + worker.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (File != null)
                return SqliteFile(Name, Path.Combine(Path.GetDirectoryName(File), Path.GetFileNameWithoutExtension(File) + suffix + Path.GetExtension(File)));
            if (Address != null) return Server(Name, Dialect, Address.WithDatabase((Address.Database ?? "kscript") + suffix));
            return null;
        }

        // Connection strings are written by hand: SqliteConnectionStringBuilder brings in reflection that Native AOT warns about.

        private static string Text(ScriptMap options, string key) =>
            options.GetValueOrDefault(key) is object v && v != null && Values.ToStr(v).Trim().Length > 0 ? Values.ToStr(v).Trim() : null;
    }

    /// <summary>
    /// A database connection: <c>$db</c>, or <c>@db(connection: analytics)</c>. It opens connections as queries need
    /// them, and runs a script's statements inside its transaction while one is open.
    /// </summary>
    /// <summary>
    /// <c>$db</c>: the default connection of the script's project, worked out when it is first used, so a script that
    /// imports KScript.Data with no database set up only fails if it uses one.
    /// </summary>
    internal sealed class DefaultDatabase : IKObject
    {
        private readonly KScriptHost host;
        private readonly string folder;

        public DefaultDatabase(KScriptHost host, string folder)
        {
            this.host = host;
            this.folder = folder;
        }

        public Database Resolve() => Database.For(host, folder, null);

        public string TypeName => KType.Database;

        public string ToText() => Resolve().ToText();

        public override string ToString() => ToText();

        public override bool Equals(object obj) => Resolve().Equals(obj is DefaultDatabase d ? d.Resolve() : obj);

        public override int GetHashCode() => Resolve().GetHashCode();

        public bool TryGetMember(string name, out object value) => Resolve().TryGetMember(name, out value);

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }
    }

    internal sealed class Database : IKObject
    {
        private static readonly ConcurrentDictionary<DatabaseSettings.ConnectionKey, Database> Open = new();

        /// <summary>For in-memory databases: one connection kept open, so the data lasts while kscript runs.</summary>
        private DbConnection keeper;

        /// <summary>The transaction each running script has open on this database, if any.</summary>
        private readonly ConditionalWeakTable<Interpreter, TransactionState> transactions = new();
        private readonly ConditionalWeakTable<KScriptHost, TransactionState> testTransactions = new();

        private Database(DatabaseSettings settings) => Settings = settings;

        public DatabaseSettings Settings { get; }

        public Dialect Dialect => Settings.Dialect;

        public string Name => Settings.Name;

        /// <summary>The database a connection name means for a script in <paramref name="folder"/>: the same object for the same settings.</summary>
        public static Database For(KScriptHost host, string folder, string name)
        {
            if (host != null && (name == null || name == DatabaseSettings.DefaultName))
            {
                if (host.MemoryDatabase) return ForSandbox(host).InZoneOf(folder);
                KScriptHost testHost = AppFolders.TestHost ?? host;
                if (testHost.TestFile != null && ForTest(testHost, folder) is Database test) return test.InZoneOf(folder);
            }
            DatabaseSettings settings = DatabaseSettings.Resolve(host, folder, name);
            return Open.GetOrAdd(settings.PoolKey, static (_, config) => new Database(config), settings).InZoneOf(folder);
        }

        /// <summary>The time zone this database's dates are stored in: the project's (kscript.json "timezone").</summary>
        public TimeZoneInfo Zone { get; private set; }

        /// <summary>Makes this database's time zone the one dates are written and read in from here on.</summary>
        private Database InZoneOf(string folder)
        {
            Zone ??= ProjectConfig.FindAndLoad(folder)?.Zone ?? ProjectConfig.DefaultZone;
            StoredDates.Zone = Zone;
            return this;
        }

        /// <summary>The database of the script making a call (see <see cref="FolderOf"/>), with an optional connection name.</summary>
        public static Database For(CallContext call, string name = null) => For(call.Host, FolderOf(call.Interpreter, call.Module), name);

        /// <summary>
        /// The folder a script's database settings are read from: its own. With no kscript.json above it, the folder of
        /// the script that was run instead, so a model imported from models/ keeps its rows in the same database as the
        /// script that uses it, not in a models/data of its own.
        /// </summary>
        public static string FolderOf(Interpreter interpreter, Module module)
        {
            string folder = module?.Directory ?? interpreter.Host.WorkingDirectory;
            // Module.Directory already caches the directory of its immutable path.
            if (interpreter.EntryModule is { Path: not null } entry && folder != entry.Directory && ProjectConfig.Find(folder) == null)
                return entry.Directory;
            return folder;
        }

        /// <summary>
        /// Refuses database work while a migration file is read for its steps: that happens before any step runs (and
        /// for db status and db diff too), so the work belongs in a Run block, which runs at its place in the order.
        /// </summary>
        private static void ReadingMigration(KScriptHost host)
        {
            if (host == null) return;
            bool reading;
            lock (host.Items)
            {
                reading = host.Items.ContainsKey(Migrations.MigrationPlan.HostKey);
            }
            if (reading)
                throw new KScriptException("A migration uses the database inside Run { }. The rest of the file runs when kscript reads its steps, before any of them (and for db status and db diff too), so put this in a Run block where it should happen.", ErrorTypes.Migration);
        }

        /// <summary>The database a model's records live in.</summary>
        public static Database For(CallContext call, ModelInfo model)
        {
            Database db = For(call, model.Connection);
            if (model.AutoCreate) db.EnsureModelTable(call.Interpreter, model);
            return db;
        }

        private readonly object modelTables = new object();

        private void EnsureModelTable(Interpreter interpreter, ModelInfo model)
        {
            // A transaction may already own the database's write lock while another request waits for it.
            if (Current(interpreter) != null)
                Ensure();
            else
                lock (modelTables) Ensure();

            void Ensure()
            {
                var existing = Tables(interpreter).ToHashSet(StringComparer.Ordinal);
                Visit(model, new HashSet<string>(StringComparer.Ordinal), existing);
            }

            void Visit(ModelInfo current, HashSet<string> visiting, HashSet<string> existing)
            {
                if (existing.Contains(current.Table)) return;
                if (!visiting.Add(current.Table))
                    throw new KScriptException($"The models using '{current.Table}' reference one another. Create their tables with migrations.", ErrorTypes.Config);

                foreach (Relation relation in current.Relations.Values.Where(r => r.Kind == RelationKind.BelongsTo))
                {
                    ModelInfo target = relation.Target;
                    if (target.Table != current.Table && target.AutoCreate && target.Connection == current.Connection)
                        Visit(target, visiting, existing);
                }
                CreateModelTable(interpreter, current);
                visiting.Remove(current.Table);
                existing.Add(current.Table);
            }
        }

        internal bool CreateModelTable(Interpreter interpreter, ModelInfo model)
        {
            bool existed = Tables(interpreter).Contains(model.Table);
            foreach (string statement in Dialect.CreateTable(model, ifMissing: true))
            {
                Execute(interpreter, new SqlStatement(statement, Array.Empty<object>()), model.Table);
            }
            // A pivot table is made with the second of its two tables, so both are there for its foreign keys.
            List<string> tables = Tables(interpreter);
            foreach (Relation r in model.Relations.Values.Where(r => r.Kind == RelationKind.ManyToMany && tables.Contains(r.Target.Table) && !tables.Contains(r.Pivot)))
            {
                foreach (string statement in Dialect.CreatePivot(r, ifMissing: true))
                {
                    Execute(interpreter, new SqlStatement(statement, Array.Empty<object>()), r.Pivot);
                }
                tables.Add(r.Pivot);
            }
            return !existed;
        }

        /// <summary>Every statement run in this process, newest last, when logging is on (tests turn it on).</summary>
        internal static List<SqlStatement> Log { get; set; }

        public string TypeName => KType.Database;

        public string ToText() => $"{Dialect.Name} database '{Name}' ({Settings.Where})";

        public override string ToString() => ToText();

        public override bool Equals(object obj) => obj is DefaultDatabase d ? ReferenceEquals(d.Resolve(), this) : ReferenceEquals(obj, this);

        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

        public bool TryGetMember(string name, out object value)
        {
            value = name switch
            {
                "name" => Name,
                "driver" => Dialect.Name,
                "file" => Settings.File,
                _ => null,
            };
            return value != null || name == "file";
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }

        #region Running statements

        /// <summary>A new connection, for work that manages its own transactions, such as migrations.</summary>
        internal DbConnection OpenConnection() => Connect();

        private DbConnection Connect()
        {
            try
            {
                if (Settings.File != null) Directory.CreateDirectory(Path.GetDirectoryName(Settings.File));
                DbConnection connection = Dialect.Open(Settings);
                if (Settings.Memory && keeper == null)
                {
                    lock (Open)
                    {
                        keeper ??= Dialect.Open(Settings);
                    }
                }
                return connection;
            }
            catch (Exception ex) when (ex is DbException || ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException || ex is TimeoutException)
            {
                throw ConnectionError(ex);
            }
        }

        private KScriptException ConnectionError(Exception ex)
        {
            string message = ex is Npgsql.PostgresException pg ? pg.MessageText : ex.Message;
            return new KScriptException($"Can't open the {Dialect.Name} database '{Name}' ({Settings.Where}): {message.TrimEnd('.')}.", ErrorTypes.Connection, ex);
        }

        /// <summary>
        /// Runs work with a connection: the script's open transaction's, or a new one that is closed afterwards.
        /// Database errors become KScript errors (UniqueViolation, ForeignKeyViolation, Query).
        /// </summary>
        public T With<T>(Interpreter interpreter, string table, Func<DbConnection, DbTransaction, T> work) =>
            With(interpreter, table, work, guarded: true);

        private T With<T>(Interpreter interpreter, string table, Func<DbConnection, DbTransaction, T> work, bool guarded)
        {
            ReadingMigration(interpreter?.Host);
            // A database server is a wait; SQLite is a file read on this thread.
            if (Dialect is not SqliteDialect) KScript.Runtime.ServeLoad.Waiting();
            TransactionState open = Current(interpreter) ?? BeginTest(interpreter);
            DbConnection connection = open?.Connection ?? Connect();
            // Postgres ends a transaction at its first error, so in a test's transaction each statement is a
            // savepoint: a test can expect a UniqueViolation and go on.
            // A savepoint of the script's own ($db->transaction in a test) isn't wrapped: releasing the wrapper
            // would release the savepoint just made inside it.
            bool guard = guarded && open?.Test == true && Dialect is PostgresDialect;
            try
            {
                if (guard) Raw(connection, open.Transaction, "SAVEPOINT kscript_test_statement");
                T result = work(connection, open?.Transaction);
                if (guard) Raw(connection, open.Transaction, "RELEASE SAVEPOINT kscript_test_statement");
                return result;
            }
            catch (DbException ex)
            {
                if (guard) Raw(connection, open.Transaction, "ROLLBACK TO SAVEPOINT kscript_test_statement");
                throw Dialect.Translate(ex, table) ?? new KScriptException(ex.Message, ErrorTypes.Query, ex);
            }
            finally
            {
                if (open == null) connection.Dispose();
            }
        }

        private DbCommand Command(DbConnection connection, DbTransaction transaction, SqlStatement statement, Interpreter interpreter)
        {
            QueryLog.Note(interpreter, this, statement);
            DbCommand command = connection.CreateCommand();
            if (transaction != null) command.Transaction = transaction;
            command.CommandText = statement.PositionalText ?? statement.Text;
            int count = statement.ParameterCount;
            if (count != 0 && statement.PositionalText != null && command is Npgsql.NpgsqlCommand pg)
            {
                BindPositional(pg.Parameters, statement);
            }
            else if (count != 0)
            {
                var parameters = command.Parameters;
                for (int i = 0; i < count; i++)
                {
                    DbParameter p = command.CreateParameter();
                    if (statement.PositionalText == null) p.ParameterName = Dialect.Parameter(i + 1);
                    p.Value = statement.ParameterAt(i) ?? DBNull.Value;
                    parameters.Add(p);
                }
            }
            Log?.Add(statement);
            return command;
        }

        internal static void BindPositional(Npgsql.NpgsqlParameterCollection parameters, SqlStatement statement)
        {
            // Rows.ToDb has already chosen the storage type. Keep that exact type
            // through Npgsql's writer and leave nulls and other types to the provider.
            for (int i = 0; i < statement.ParameterCount; i++)
            {
                switch (statement.ParameterAt(i))
                {
                    case long n: parameters.Add(new Npgsql.NpgsqlParameter<long> { TypedValue = n }); break;
                    case int n: parameters.Add(new Npgsql.NpgsqlParameter<int> { TypedValue = n }); break;
                    case double n: parameters.Add(new Npgsql.NpgsqlParameter<double> { TypedValue = n }); break;
                    case string text: parameters.Add(new Npgsql.NpgsqlParameter<string> { TypedValue = text }); break;
                    case bool b: parameters.Add(new Npgsql.NpgsqlParameter<bool> { TypedValue = b }); break;
                    case DateTime date: parameters.Add(new Npgsql.NpgsqlParameter<DateTime> { TypedValue = date }); break;
                    case var other: parameters.AddWithValue(other ?? DBNull.Value); break;
                }
            }
        }

        private static void Raw(DbConnection connection, DbTransaction transaction, string sql)
        {
            using DbCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        /// <summary>Runs a statement that returns rows, as maps of column name to database value.</summary>
        public List<ScriptMap> Rows(Interpreter interpreter, SqlStatement statement, string table = null) =>
            With(interpreter, table, (connection, transaction) =>
            {
                using DbCommand command = Command(connection, transaction, statement, interpreter);
                using DbDataReader reader = command.ExecuteReader();
                return ReadAll(reader);
            });

        internal static List<ScriptMap> ReadAll(DbDataReader reader)
        {
            var rows = new List<ScriptMap>();
            while (reader.Read())
            {
                var row = new ScriptMap(StringComparer.Ordinal);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>Runs a statement and returns how many rows it changed.</summary>
        public int Execute(Interpreter interpreter, SqlStatement statement, string table = null) =>
            With(interpreter, table, (connection, transaction) =>
            {
                using DbCommand command = Command(connection, transaction, statement, interpreter);
                return command.ExecuteNonQuery();
            });

        /// <summary>
        /// Runs any statement: one that returns rows (SELECT, or anything with RETURNING) gives them, and one that doesn't
        /// gives how many rows it changed. For <c>@sql</c>.
        /// </summary>
        public object Run(Interpreter interpreter, SqlStatement statement) =>
            With(interpreter, null, (connection, transaction) =>
            {
                using DbCommand command = Command(connection, transaction, statement, interpreter);
                using DbDataReader reader = command.ExecuteReader();
                if (reader.FieldCount == 0) return Boxes.Of((double)reader.RecordsAffected);
                var rows = new PlainRows(reader, statement);
                while (reader.Read()) rows.Add(reader);
                return rows.Finish();
            });

        // Only independent server queries can use this path. The transaction path owns
        // its connection, including test savepoints, and SQLite performs synchronous I/O.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<object> RunAsync(Interpreter interpreter, SqlStatement statement, bool readsFirst = false)
        {
            CancellationToken token = interpreter.Options.Cancellation;
            token.ThrowIfCancellationRequested();
            if (Dialect is SqliteDialect || Current(interpreter) != null || (AppFolders.TestHost ?? interpreter.Host).TestRunning)
                return Run(interpreter, statement);

            ReadingMigration(interpreter.Host);
            Dialect.ConnectionLease lease;
            try
            {
                lease = await Dialect.OpenAsync(Settings, token);
            }
            catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                throw ConnectionError(ex);
            }

            await using (lease)
            {
                try
                {
                    await using DbCommand command = Command(lease.Connection, null, statement, interpreter);
                    // Use Npgsql's typed task directly, avoiding the DbDataReader
                    // adapter on each round trip. Writes can also return rows.
                    await using DbDataReader reader = command is Npgsql.NpgsqlCommand pg
                        ? await pg.ExecuteReaderAsync(token)
                        : await command.ExecuteReaderAsync(token);
                    if (reader.FieldCount == 0) return Boxes.Of((double)reader.RecordsAffected);
                    // A direct [0] needs no list. Still consume and convert every row
                    // so later errors and cancellation remain observable.
                    if (readsFirst && reader is Npgsql.NpgsqlDataReader && reader.FieldCount <= 64
                        && statement.Template?.ResultPlan(reader) is SqlRowPlan plan)
                    {
                        ScriptMap first = null;
                        while (await reader.ReadAsync(token))
                        {
                            var row = plan.Read(reader);
                            first ??= row;
                        }
                        return new KScript.Runtime.CallSite.FirstItem(first);
                    }
                    var rows = new PlainRows(reader, statement);
                    while (await reader.ReadAsync(token)) rows.Add(reader);
                    return rows.Finish();
                }
                catch (DbException ex)
                {
                    token.ThrowIfCancellationRequested();
                    throw Dialect.Translate(ex, null) ?? new KScriptException(ex.Message, ErrorTypes.Query, ex);
                }
            }
        }

        // @sql returns script values directly. Model queries still need the raw provider types.
        private struct PlainRows
        {
            private readonly int count;
            private readonly SqlRowPlan plan;
            private readonly List<object> Items;

            internal PlainRows(DbDataReader reader, SqlStatement statement)
            {
                count = reader.FieldCount;
                if (reader is Npgsql.NpgsqlDataReader && count <= 64)
                    plan = statement.Template?.ResultPlan(reader);
                Items = new List<object>(plan?.Capacity ?? 0);
            }

            internal List<object> Finish()
            {
                plan?.ObserveCount(Items.Count);
                return Items;
            }

            private string[] names;

            internal void Add(DbDataReader reader)
            {
                if (plan != null)
                {
                    Items.Add(plan.Read(reader));
                    return;
                }
                // Only multi-row results need shared column names.
                if (Items.Count == 1) names = ((ScriptMap)Items[0]).ShareColumnNames();
                if (names != null)
                {
                    var values = new object[count];
                    for (int i = 0; i < count; i++) values[i] = KScript.Data.Rows.Plain(reader.GetValue(i));
                    Items.Add(ScriptMap.WithSharedNames(names, values));
                }
                else
                {
                    // The first row and any rows with duplicate labels. The last value wins.
                    var row = new ScriptMap(count);
                    for (int i = 0; i < count; i++) row[reader.GetName(i)] = KScript.Data.Rows.Plain(reader.GetValue(i));
                    Items.Add(row);
                }
            }
        }

        /// <summary>The tables in the database.</summary>
        public List<string> Tables(Interpreter interpreter) =>
            Rows(interpreter, new SqlStatement(Dialect.TablesQuery, Array.Empty<object>())).Select(r => Values.ToStr(r.Values.First())).ToList();

        #endregion

        #region Transactions

        private sealed class TransactionState
        {
            public DbConnection Connection;
            public DbTransaction Transaction;
            public int Depth;

            /// <summary>True once a commit has been tried: the transaction is over, whether it worked or not.</summary>
            public bool Finished;

            /// <summary>True for the transaction a test runs in, which is undone when the test ends.</summary>
            public bool Test;
        }

        private TransactionState Current(Interpreter interpreter)
        {
            if (interpreter == null) return null;
            if (transactions.TryGetValue(interpreter, out TransactionState state) && state.Connection != null) return state;
            KScriptHost host = AppFolders.TestHost ?? interpreter.Host;
            return host.TestRunning && testTransactions.TryGetValue(host, out state) ? state : null;
        }

        /// <summary>
        /// Gives a script the connection and transaction something else has open (a migration's), so its queries run
        /// in that transaction until the returned object is disposed.
        /// </summary>
        internal IDisposable Lend(Interpreter interpreter, DbConnection connection, DbTransaction transaction)
        {
            transactions.AddOrUpdate(interpreter, new TransactionState { Connection = connection, Transaction = transaction });
            return new Lent(() => transactions.Remove(interpreter));
        }

        private sealed class Lent : IDisposable
        {
            private Action release;

            public Lent(Action release) => this.release = release;

            public void Dispose()
            {
                release?.Invoke();
                release = null;
            }
        }

        /// <summary>True while the script has a transaction open on this database.</summary>
        public bool InTransaction(Interpreter interpreter) => Current(interpreter) != null;

        /// <summary>
        /// Runs work in a transaction: committed when it finishes (return, break and continue finish it too), rolled
        /// back when it fails. Inside another transaction it is a savepoint, so only its own changes roll back.
        /// A deadlock or busy database is tried again, up to <paramref name="retries"/> more times.
        /// </summary>
        public T InTransaction<T>(Interpreter interpreter, Func<T> work, int retries = 0, IsolationLevel isolation = IsolationLevel.Unspecified)
        {
            // Only a whole transaction is tried again, not a savepoint in one. (Worked out first: an exception filter
            // runs before the finally blocks below it, while the failed transaction is still open.)
            bool outermost = Current(interpreter) == null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return Once(interpreter, work, isolation);
                }
                catch (KScriptException ex) when (outermost && attempt < retries && IsBusy(ex))
                {
                    Thread.Sleep(20 * (attempt + 1));
                }
            }
        }

        private bool IsBusy(KScriptException ex) => ex.InnerException != null && Dialect.IsBusy(ex.InnerException);

        /// <summary>Makes, releases or goes back to a savepoint of a transaction inside a transaction.</summary>
        private void Savepoint(Interpreter interpreter, string sql) =>
            With(interpreter, null, (connection, transaction) =>
            {
                using DbCommand command = Command(connection, transaction, new SqlStatement(sql, Array.Empty<object>()), interpreter);
                return command.ExecuteNonQuery();
            }, guarded: false);

        /// <summary>
        /// The work each open transaction of a run keeps for after it commits, innermost last. A savepoint that is
        /// released hands its work to the transaction around it; one that rolls back drops it.
        /// </summary>
        private static readonly ConditionalWeakTable<Interpreter, Stack<List<Action>>> afterCommit = new();

        /// <summary>
        /// Runs <paramref name="work"/> once the transactions open in this run have committed, on any connection, or
        /// drops it when they roll back. With none open it runs now. Returns true when it was kept for later. The
        /// transaction a test runs in, which is never committed, doesn't count. Queued jobs use it, so a job never
        /// runs before the rows it needs are saved.
        /// </summary>
        public static bool AfterCommit(Interpreter interpreter, Action work)
        {
            if (interpreter != null && afterCommit.TryGetValue(interpreter, out Stack<List<Action>> open) && open.Count > 0)
            {
                open.Peek().Add(work);
                return true;
            }
            work();
            return false;
        }

        /// <summary>True while a transaction a script opened (not a test's own) is open in this run, on any connection.</summary>
        public static bool InAnyTransaction(Interpreter interpreter) =>
            interpreter != null && afterCommit.TryGetValue(interpreter, out Stack<List<Action>> open) && open.Count > 0;

        private T Once<T>(Interpreter interpreter, Func<T> work, IsolationLevel isolation)
        {
            if (interpreter == null) return OnceIn(interpreter, work, isolation);
            Stack<List<Action>> frames = afterCommit.GetOrCreateValue(interpreter);
            frames.Push(new List<Action>());
            bool committed = false;
            try
            {
                T result = OnceIn(interpreter, work, isolation);
                committed = true;
                return result;
            }
            catch (Exception ex) when (Commits(ex))
            {
                committed = true;
                throw;
            }
            finally
            {
                List<Action> mine = frames.Pop();
                if (committed && frames.Count > 0) frames.Peek().AddRange(mine);
                else if (committed) foreach (Action later in mine) later();
            }
        }

        private T OnceIn<T>(Interpreter interpreter, Func<T> work, IsolationLevel isolation)
        {
            TransactionState open = Current(interpreter) ?? BeginTest(interpreter);
            if (open != null)
            {
                string savepoint = "kscript_" + (++open.Depth).ToString(System.Globalization.CultureInfo.InvariantCulture);
                Savepoint(interpreter, "SAVEPOINT " + savepoint);
                try
                {
                    T result = work();
                    Savepoint(interpreter, "RELEASE SAVEPOINT " + savepoint);
                    return result;
                }
                catch (Exception ex) when (Commits(ex))
                {
                    Savepoint(interpreter, "RELEASE SAVEPOINT " + savepoint);
                    throw;
                }
                catch
                {
                    Savepoint(interpreter, "ROLLBACK TO SAVEPOINT " + savepoint);
                    Savepoint(interpreter, "RELEASE SAVEPOINT " + savepoint);
                    throw;
                }
                finally
                {
                    open.Depth--;
                }
            }

            DbConnection connection = Connect();
            var state = new TransactionState { Connection = connection };
            try
            {
                state.Transaction = connection.BeginTransaction(isolation);
                transactions.AddOrUpdate(interpreter, state);
                try
                {
                    T result = work();
                    Commit(state);
                    return result;
                }
                catch (Exception ex) when (Commits(ex))
                {
                    Commit(state);
                    throw;
                }
                catch
                {
                    // A commit that failed has ended the transaction already (Postgres rolls it back itself).
                    if (!state.Finished) state.Transaction.Rollback();
                    throw;
                }
            }
            finally
            {
                transactions.Remove(interpreter);
                state.Transaction?.Dispose();
                connection.Dispose();
            }
        }

        private void Commit(TransactionState state)
        {
            state.Finished = true;
            try
            {
                state.Transaction.Commit();
            }
            catch (DbException ex)
            {
                throw Dialect.Translate(ex, null);
            }
        }

        /// <summary>
        /// While a test runs, the transaction it runs in: begun at its first statement and rolled back when it ends,
        /// so no test sees another's rows. Null outside a test.
        /// </summary>
        private TransactionState BeginTest(Interpreter interpreter)
        {
            KScriptHost host = interpreter == null ? null : AppFolders.TestHost ?? interpreter.Host;
            if (host == null || !host.TestRunning) return null;
            DbConnection connection = Connect();
            var state = new TransactionState { Connection = connection, Test = true };
            state.Transaction = connection.BeginTransaction();
            testTransactions.Add(host, state);
            host.AfterTest.Add(() =>
            {
                testTransactions.Remove(host);
                try
                {
                    state.Transaction.Rollback();
                }
                finally
                {
                    state.Transaction.Dispose();
                    connection.Dispose();
                }
            });
            return state;
        }

        #region Test databases

        private const string TestKey = "KScript.Data.TestDatabase";
        private const string TestBuiltFromKey = "KScript.Data.TestDatabase.BuiltFrom";

        /// <summary>
        /// The main database of a test file under kscript test: with test.database memory (the default), a new SQLite
        /// database in memory, made from the project's migrations (or from its models when it has none), that ends
        /// with the file. Null for test.database config.
        /// </summary>
        private static Database ForTest(KScriptHost host, string folder)
        {
            lock (host.Items)
            {
                if (host.Items.TryGetValue(TestKey, out object made))
                {
                    // Every test that uses the database depends on what made it, not only the one that made it.
                    if (host.Items.TryGetValue(TestBuiltFromKey, out object from)) KScript.Runtime.Dependencies.DependencyTrace.Current?.AddAll(from as KScript.Runtime.Dependencies.DependencySet);
                    return made as Database;
                }
                ProjectConfig project = ProjectConfig.FindAndLoad(folder);
                if (project?.Test.Database == "config")
                {
                    // A worker of a parallel run has a copy of its own, so workers never see each other's rows.
                    Database copy = TestWorker.Number is int worker ? ForWorker(host, folder, project, worker) : null;
                    host.Items[TestKey] = (object)copy ?? "config";
                    return copy;
                }
                Database db = InMemory(host, "memory, for " + Path.GetFileName(host.TestFile));
                host.Items[TestKey] = db;
                // What the database was made from (the migrations, or the models), so kscript test reruns the tests
                // that use it when one of those changes.
                var outer = KScript.Runtime.Dependencies.DependencyTrace.Current;
                var builtFrom = new KScript.Runtime.Dependencies.DependencySet();
                KScript.Runtime.Dependencies.DependencyTrace.Current = builtFrom;
                try
                {
                    new Migrations.Migrator(project?.Directory ?? folder, host, project).Build();
                }
                catch
                {
                    host.Items.Remove(TestKey);
                    throw;
                }
                finally
                {
                    KScript.Runtime.Dependencies.DependencyTrace.Current = outer;
                    outer?.AddAll(builtFrom);
                }
                host.Items[TestBuiltFromKey] = builtFrom;
                return db;
            }
        }

        /// <summary>The worker databases this process has made fresh for this run.</summary>
        private static readonly HashSet<string> WorkerDatabasesMade = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// For test.database config in a parallel run: the worker's own copy of the configured database (see
        /// <see cref="DatabaseSettings.ForTestWorker"/>), made fresh the first time the worker uses it and brought to the
        /// project's schema from its migrations (or its models), as a test file's database in memory is.
        /// </summary>
        private static Database ForWorker(KScriptHost host, string folder, ProjectConfig project, int worker)
        {
            DatabaseSettings configured = DatabaseSettings.Resolve(host, folder, null);
            DatabaseSettings mine = configured.ForTestWorker(worker);
            if (mine == null) return null;
            string key = mine.PoolKey.Text;
            Database db = Open.GetOrAdd(mine.PoolKey, static (_, config) => new Database(config), mine);
            lock (WorkerDatabasesMade)
            {
                if (WorkerDatabasesMade.Contains(key)) return db;
                Recreate(configured, mine);
                host.Items[TestKey] = db;
                try
                {
                    new Migrations.Migrator(project.Directory ?? folder, host, project).Build();
                }
                finally
                {
                    host.Items.Remove(TestKey);
                }
                WorkerDatabasesMade.Add(key);
            }
            return db;
        }

        /// <summary>Empties a worker's database: a new SQLite file, or the server database dropped and created again.</summary>
        private static void Recreate(DatabaseSettings configured, DatabaseSettings mine)
        {
            if (mine.File != null)
            {
                SqliteDialect.Instance.ClearPools();
                foreach (string end in new[] { string.Empty, "-wal", "-shm", "-journal" })
                {
                    if (System.IO.File.Exists(mine.File + end)) System.IO.File.Delete(mine.File + end);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(mine.File));
                return;
            }
            string name = mine.Dialect.Quote(mine.Address.Database);
            mine.Dialect.ClearPools();
            using DbConnection connection = configured.Dialect.Open(configured);
            foreach (string sql in new[] { "DROP DATABASE IF EXISTS " + name, "CREATE DATABASE " + name })
            {
                using DbCommand command = connection.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
        }

        /// <summary>A sandbox's main database (see <see cref="KScriptHost.MemoryDatabase"/>): empty, in memory, one per host.</summary>
        private static Database ForSandbox(KScriptHost host)
        {
            lock (host.Items)
            {
                if (host.Items.TryGetValue(TestKey, out object made) && made is Database db) return db;
                db = InMemory(host, "memory");
                host.Items[TestKey] = db;
                return db;
            }
        }

        /// <summary>A new SQLite database in memory, closed (and so gone) when the host's file or run ends.</summary>
        private static Database InMemory(KScriptHost host, string where)
        {
            var db = new Database(new DatabaseSettings
            {
                Name = DatabaseSettings.DefaultName,
                Dialect = SqliteDialect.Instance,
                ConnectionString = "Data Source=kscript-test-" + Guid.NewGuid().ToString("N") + ";Mode=Memory;Cache=Shared",
                Where = where,
                Memory = true,
            });
            host.AfterFile.Add(() =>
            {
                db.keeper?.Dispose();
                db.keeper = null;
            });
            return db;
        }

        #endregion

        /// <summary>Leaving the block with return, break or continue finishes the work, so it is kept.</summary>
        private static bool Commits(Exception ex) => ex is ReturnSignal || ex is BreakSignal || ex is ContinueSignal;

        #endregion

        /// <summary>Closes every connection (tests use it to delete database files).</summary>
        internal static void CloseAll()
        {
            foreach (Database db in Open.Values)
            {
                db.keeper?.Dispose();
                db.keeper = null;
            }
            Open.Clear();
            SqliteDialect.Instance.ClearPools();
            PostgresDialect.Instance.ClearPools();
            MySqlDialect.MySql.ClearPools();
        }

        /// <summary>
        /// Inserts a row and gives the value of its <paramref name="key"/> column: from RETURNING where the database has
        /// it, or else the number the database gave it (or the value the row was given).
        /// </summary>
        public object Insert(Interpreter interpreter, string table, List<(string Name, SqlExpr Value)> values, Column key)
        {
            if (Dialect.Returning) return Rows(interpreter, Query.InsertStatement(Dialect, table, values, key.Name), table)[0].Values.First();
            return With(interpreter, table, (connection, transaction) =>
            {
                using (DbCommand insert = Command(connection, transaction, Query.InsertStatement(Dialect, table, values, null), interpreter))
                {
                    insert.ExecuteNonQuery();
                }
                if (!key.AutoIncrement) return KeyValue(values.First(v => v.Name == key.Name).Value);
                using DbCommand last = Command(connection, transaction, new SqlStatement("SELECT LAST_INSERT_ID()", Array.Empty<object>()), null);
                return last.ExecuteScalar();
            });
        }

        private object KeyValue(SqlExpr value) => value is SqlValue v ? KScript.Data.Rows.ForColumn(v.Value, v.Column, Dialect) : null;
    }
}
