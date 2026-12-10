using System.Globalization;

using KScript.Auth;
using KScript.Caching;
using KScript.Data;
using KScript.Projects;
using KScript.Queueing;
using KScript.Runtime;

namespace KScript.Tests;

/// <summary>The Redis server the Redis tests run on (KSCRIPT_TEST_REDIS_URL), or null; Valkey serves the same tests.</summary>
public static class RedisServer
{
    public static readonly string Url = Environment.GetEnvironmentVariable("KSCRIPT_TEST_REDIS_URL") is string url && url.Length > 0 ? url : null;

    /// <summary>
    /// A project's config pointing its main redis connection at the test server, with more settings beside it:
    /// ", \"config\": { ... }".
    /// </summary>
    public static string Config(string extra = "") =>
        ", \"config\": { \"redis\": { \"connections\": { \"main\": { \"url\": \"" + (Url ?? RedisSettings.DefaultUrl) + "\" } } }" + extra + " }";
}

/// <summary>
/// Redis and Valkey: connection settings and the kscript.json words for the redis drivers run without a server. The
/// rest need one (KSCRIPT_TEST_REDIS_URL) and pass at once without it; the CI databases job runs them on Redis and on
/// Valkey.
/// </summary>
public sealed class RedisTests : StorageFixture
{
    private readonly string app = "redis" + Guid.NewGuid().ToString("N").Substring(0, 8);

    private DateTime now = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

    public RedisTests()
    {
        QueueRuntime.Clock = () => now;
        QueueContext.ForgetProjects();
        FileOf("kscript.json", "{ \"name\": \"" + app + "\"" + RedisServer.Config() + " }");
    }

    protected override void OnDispose()
    {
        QueueRuntime.Clock = () => DateTime.UtcNow;
        QueueContext.ForgetProjects();
        RedisClient.CloseAll();
    }

    private string Code(string code)
    {
        FileOf("main.kscript", code);
        var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var host = KScriptHost.ForText(output);
        host.WorkingDirectory = Project;
        new Interpreter(host).RunFile(Path.Combine(Project, "main.kscript"));
        return output.ToString();
    }

    private KScriptHost Host() => new KScriptHost(null) { WorkingDirectory = Project };

    // ---- settings, no server needed ----------------------------------------------------------------------------------

    [Fact]
    public void UrlsGiveTheServerTheUserAndTheDatabase()
    {
        RedisSettings s = RedisSettings.Parse("main", "redis://worker:p%40ss@cache.internal:6380/2");
        Assert.Equal(("cache.internal", 6380, "worker", "p@ss", 2, false), (s.Host, s.Port, s.Username, s.Password, s.Database, s.Tls));
        Assert.Equal("cache.internal:6380/2", s.Where);

        RedisSettings plain = RedisSettings.Parse("main", "redis://localhost");
        Assert.Equal((6379, (string)null, (string)null, 0), (plain.Port, plain.Username, plain.Password, plain.Database));

        RedisSettings secret = RedisSettings.Parse("main", "rediss://:only-a-password@valkey.example.com");
        Assert.True(secret.Tls);
        Assert.Null(secret.Username);
        Assert.Equal("only-a-password", secret.Password);
        Assert.Equal("rediss://valkey.example.com:6379", secret.Where);
        Assert.True(RedisSettings.Parse("main", "valkeys://valkey.example.com").Tls);
        Assert.False(RedisSettings.Parse("main", "valkey://valkey.example.com").Tls);
    }

    [Fact]
    public void BadUrlsSayWhatOneLooksLikeWithoutShowingThePassword()
    {
        var bad = Assert.Throws<KScriptException>(() => RedisSettings.Parse("cache", "http://user:hunter2@example.com"));
        Assert.Contains("should look like redis://localhost:6379", bad.Message);
        Assert.DoesNotContain("hunter2", bad.Message);
        Assert.Contains("ends with a database number", Assert.Throws<KScriptException>(() => RedisSettings.Parse("main", "redis://localhost/cache")).Message);
    }

    [Fact]
    public void ConnectionsCanBeGivenPartByPart()
    {
        RedisSettings s = RedisSettings.FromOptions("main", new ScriptMap { ["host"] = "redis", ["port"] = 6390d, ["password"] = "secret", ["database"] = 1d, ["tls"] = true });
        Assert.Equal(("redis", 6390, "secret", 1, true), (s.Host, s.Port, s.Password, s.Database, s.Tls));
        Assert.Contains("from 1 to 65535", Assert.Throws<KScriptException>(() => RedisSettings.FromOptions("main", new ScriptMap { ["port"] = 0d })).Message);
    }

    [Fact]
    public void TheConfigNamesConnectionsAndWhichStoresMoveToRedis()
    {
        FileOf("kscript.json", """
            { "name": "shop", "config": {
              "redis": {
                "connections": { "main": { "url": "redis://cache:6379" }, "jobs": { "host": "jobs", "port": 6380 } },
                "prefix": "shop:"
              },
              "cache": { "store": "redis" },
              "queue": { "default": "redis" },
              "auth": { "sessions": "Redis" }
            } }
            """);
        Assert.Equal("cache", RedisSettings.Resolve(Host(), Project).Host);
        RedisSettings jobs = RedisSettings.Resolve(Host(), Project, "jobs");
        Assert.Equal(("jobs", 6380, "shop:"), (jobs.Host, jobs.Port, jobs.Prefix));
        Assert.Contains("Did you mean jobs?", Assert.Throws<KScriptException>(() => RedisSettings.Resolve(Host(), Project, "job")).Message);
        Assert.Equal("redis", StoreChoice.Get(Host(), Project, "cache.store", CachePackage.Kinds));
        Assert.Equal("redis", StoreChoice.Get(Host(), Project, "auth.sessions", AuthSettings.SessionStores));
        Assert.Null(StoreChoice.Get(Host(), Project, "cache.ttl"));
    }

    [Fact]
    public void AStoreTheConfigCantUseIsAConfigError()
    {
        FileOf("kscript.json", "{ \"name\": \"" + app + "\", \"config\": { \"cache\": { \"store\": \"disk\" } } }");
        var error = Assert.Throws<KScriptException>(() => Code("import KScript.Cache\necho $cache.kind"));
        Assert.Equal(ErrorTypes.Config, error.Type);
        Assert.Contains("$config.cache.store is 'disk', which isn't one of memory, file, database, redis", error.Message);
    }

    [Fact]
    public void CacheStoreMovesTheAppsCacheToAnotherStore()
    {
        FileOf("kscript.json", "{ \"name\": \"" + app + "\", \"config\": { \"cache\": { \"store\": \"file\" } } }");
        Assert.Equal("file\nfile\nmemory\n", Code("import KScript.Cache\necho $cache.kind\necho @cache().kind\necho @cache(memory).kind"));
    }

    [Fact]
    public void WithNoConfigTheMainConnectionIsRedisUrlOrLocalhost()
    {
        FileOf("kscript.json", "{ \"name\": \"plain\" }");
        string saved = Environment.GetEnvironmentVariable("REDIS_URL");
        try
        {
            Environment.SetEnvironmentVariable("REDIS_URL", null);
            Assert.Equal("localhost:6379", RedisSettings.Resolve(Host(), Project).Where);
            Environment.SetEnvironmentVariable("REDIS_URL", "redis://elsewhere:7000");
            Assert.Equal("elsewhere:7000", RedisSettings.Resolve(Host(), Project).Where);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REDIS_URL", saved);
        }
    }

    [Fact]
    public void KscriptJsonAcceptsRedisForQueuesSessionsAndThrottling()
    {
        ProjectConfig config = ProjectConfig.Parse("""
            {
              "queue": { "default": "jobs", "connections": { "jobs": { "driver": "redis", "connection": "queue" }, "old": { "driver": "redis", "url_env": "REDIS_URL" } } },
              "http": { "auth": { "sessions": "redis" }, "throttle": { "store": "redis" } }
            }
            """, Path.Combine(Project, "kscript.json"));
        Assert.Equal("redis", config.Queue.Connections["jobs"].Driver);
        Assert.Equal("queue", config.Queue.Connections["jobs"].Database);
        Assert.Equal("redis", config.Queue.Connections["redis"].Driver);
        Assert.Equal("redis", config.Http.Auth.Sessions);
        Assert.Equal("redis", config.Http.ThrottleStore);
        Assert.Contains(config.Warnings, w => w.Contains("url_env was retired") && w.Contains("redis.connections"));
    }

    [Fact]
    public void AnUnreachableServerIsAConnectionErrorThatSaysWhere()
    {
        FileOf("kscript.json", "{ \"name\": \"" + app + "\", \"config\": { \"redis\": { \"connections\": { \"main\": { \"url\": \"redis://127.0.0.1:1\" } } } } }");
        var error = Assert.Throws<KScriptException>(() => Code("import KScript.Cache\n@cache(redis)->get('x')"));
        Assert.Equal(ErrorTypes.Connection, error.Type);
        Assert.Contains("Can't reach Redis at 127.0.0.1:1", error.Message);
    }

    // ---- on a server ---------------------------------------------------------------------------------------------------

    [Fact]
    public void TheRedisCacheKeepsValuesCountsAndLocks()
    {
        if (RedisServer.Url == null) return;
        string output = Code("""
            import KScript.Cache

            $shared = @cache(redis, name: 'shared')
            $shared->set('user', { name: 'Joan' }, ttl: 1m)
            echo $shared->get('user').name
            echo $shared->ttl('user')
            echo $shared->get('missing', default: 'none')
            echo $shared->increment('visits')
            echo $shared->increment('visits', by: 2.5)
            echo $shared->set_if_absent('lock', 'me')
            echo $shared->set_if_absent('lock', 'you')
            echo $shared->pull('lock')
            echo $shared->has('lock')
            echo $shared->lock('report', ttl: 10s, work: fn() => 'built once')
            $users = $shared->group('users')
            $users->set('1', 'Joan')
            echo $shared->keys()
            echo $users->keys()
            echo $shared->clear_group('users')
            echo $shared.kind
            echo $shared->clear()
            echo $shared->keys()->count()
            """);
        Assert.Equal("Joan\n1m\nnone\n1\n3.5\ntrue\nfalse\nme\nfalse\nbuilt once\nuser, visits\n1\n1\nredis\n2\n0\n", output);
    }

    [Fact]
    public void ARateLimitCountsInRedis()
    {
        if (RedisServer.Url == null) return;
        string output = Code("""
            import KScript.Cache

            $limit = @rate_limit('login:ann', limit: 2, per: 1m, store: @cache(redis))
            echo $limit->hit()
            echo $limit->hit()
            echo $limit->is_limited()
            echo $limit->available_in() > 0s
            """);
        Assert.Equal("1\n0\ntrue\ntrue\n", output);
    }

    [Fact]
    public void CacheStoreRedisKeepsTheAppsCacheInRedis()
    {
        if (RedisServer.Url == null) return;
        FileOf("kscript.json", "{ \"name\": \"" + app + "\"" + RedisServer.Config(", \"cache\": { \"store\": \"redis\" }") + " }");
        Assert.Equal("redis\nredis\nmemory\n", Code("import KScript.Cache\necho $cache.kind\necho @cache().kind\necho @cache(memory).kind"));
        Code("import KScript.Cache\n$cache->set('kept', 'between runs')");
        Assert.Equal("between runs\n", Code("import KScript.Cache\necho $cache->get('kept')"));
    }

    [Fact]
    public void SessionRecordsEndOnTheServer()
    {
        if (RedisServer.Url == null) return;
        var client = RedisClient.For(RedisSettings.Parse("main", RedisServer.Url));
        var store = new RedisRecordStore(client, "kscript:" + app + ":auth:sessions:");
        Assert.True(store.EndsOnItsOwn);
        store.Put("abc", new ScriptMap { ["user_id"] = "1", ["expires"] = AuthApp.Now() + 60 });
        store.Put("old", new ScriptMap { ["user_id"] = "2", ["expires"] = AuthApp.Now() - 1 });
        store.Put("token", new ScriptMap { ["user_id"] = "3" });
        Assert.Equal("1", store.Get("abc")["user_id"]);
        Assert.Null(store.Get("old"));
        Assert.InRange(RedisClient.Number(client.Call("PTTL", "kscript:" + app + ":auth:sessions:abc")), 50_000, 60_000);
        Assert.Equal(-1, RedisClient.Number(client.Call("PTTL", "kscript:" + app + ":auth:sessions:token")));
        Assert.Equal(new[] { "abc", "token" }, store.All().Select(kv => kv.Key));
        Assert.Equal(2, store.Count());
        Assert.Equal("1", store.Take("abc")["user_id"]);
        Assert.Null(store.Take("abc"));
        Assert.True(store.Delete("token"));
        Assert.False(store.Delete("token"));
    }

    private RedisDriver Driver(string connection = "redis") =>
        (RedisDriver)new QueueContext(ProjectConfig.FindAndLoad(Project), Project, null).Driver(connection);

    private QueuedJob Job(string queue = "mail", double timeout = 5) => new QueuedJob
    {
        Id = QueuedJob.NewId(),
        Job = "Welcome",
        Queue = queue,
        Timeout = timeout,
        DispatchedAt = now,
        AvailableAt = now,
        Fields = new ScriptMap(StringComparer.Ordinal) { ["user_id"] = 1d },
    };

    [Fact]
    public void TheRedisQueueHandsEachJobToOneWorker()
    {
        if (RedisServer.Url == null) return;
        RedisDriver driver = Driver();
        Assert.Equal("redis", driver.Kind);
        QueuedJob first = Job(), second = Job(), later = Job("low");
        later.AvailableAt = now.AddMinutes(5);
        driver.Push(first);
        driver.Push(second);
        driver.Push(later);
        Assert.Equal(new[] { "low", "mail" }, driver.QueueNames());
        Assert.Equal(new[] { first.Id, second.Id, later.Id }, driver.Waiting(null).Select(j => j.Id));

        QueuedJob taken = driver.Reserve(new[] { "low", "mail" }, now);
        Assert.Equal(first.Id, taken.Id);
        Assert.Equal(1, taken.Attempts);
        Assert.Equal(now.AddSeconds(5 + 30), taken.ReservedUntil);
        Assert.Equal(first.Id, Assert.Single(driver.Running()).Id);
        driver.Complete(taken);
        Assert.Empty(driver.Running());

        // A worker that stops mid-job loses its lease, and the job waits again with its try counted.
        QueuedJob lost = driver.Reserve(new[] { "mail" }, now);
        Assert.Null(driver.Reserve(new[] { "mail" }, now));
        now = now.AddSeconds(36);
        QueuedJob again = driver.Reserve(new[] { "mail" }, now);
        Assert.Equal(lost.Id, again.Id);
        Assert.Equal(2, again.Attempts);

        // Released for later, then failed, retried and forgotten.
        again.AvailableAt = now.AddSeconds(10);
        driver.Release(again);
        Assert.Null(driver.Reserve(new[] { "mail" }, now));
        now = now.AddSeconds(10);
        QueuedJob third = driver.Reserve(new[] { "mail" }, now);
        Assert.Equal(3, third.Attempts);
        third.FailedAt = now;
        driver.Fail(third);
        Assert.Equal(third.Id, Assert.Single(driver.Failed()).Id);
        Assert.True(driver.Retry(third.Id));
        Assert.False(driver.Retry(third.Id));
        QueuedJob retried = driver.Reserve(new[] { "mail" }, now);
        Assert.Equal(1, retried.Attempts);
        retried.FailedAt = now;
        driver.Fail(retried);
        Assert.Equal(0, driver.Prune(now));
        Assert.Equal(1, driver.Prune(now.AddSeconds(1)));
        Assert.False(driver.Forget(retried.Id));

        Assert.Equal(1, driver.Clear(null));
        Assert.Empty(driver.QueueNames());
    }

    [Fact]
    public void RedisLocksFollowTheQueuesClock()
    {
        if (RedisServer.Url == null) return;
        RedisDriver driver = Driver();
        Assert.True(driver.Lock("SyncUser:1", now.AddMinutes(10), now));
        Assert.False(driver.Lock("SyncUser:1", now.AddMinutes(10), now.AddMinutes(1)));
        Assert.True(driver.Lock("SyncUser:1", now.AddMinutes(30), now.AddMinutes(11)));
        driver.Unlock("SyncUser:1");
        Assert.True(driver.Lock("SyncUser:1", now.AddMinutes(10), now));
    }

    [Fact]
    public void BatchesCountEveryWorkerOnce()
    {
        if (RedisServer.Url == null) return;
        RedisDriver driver = Driver();
        driver.SaveBatch(new BatchRecord { Id = "b1", Total = 40, CreatedAt = now });
        Parallel.For(0, 40, _ => driver.UpdateBatch("b1", b => b.Done++));
        Assert.Equal(40, driver.FindBatch("b1").Processed);
        Assert.Null(driver.UpdateBatch("missing", b => b.Done++));
        Assert.Null(driver.FindBatch("missing"));
    }

    [Fact]
    public void TheConfigsQueueDefaultWinsOutsideTests()
    {
        FileOf("kscript.json", "{ \"name\": \"" + app + "\", \"queue\": { \"default\": \"file\" }" + RedisServer.Config(", \"queue\": { \"default\": \"redis\" }") + " }");
        var config = ProjectConfig.FindAndLoad(Project);
        Assert.Equal("redis", new QueueContext(config, Project, null).DefaultConnection);
        Assert.Equal("sync", new QueueContext(config, Project, null, testing: true).DefaultConnection);
    }
}
