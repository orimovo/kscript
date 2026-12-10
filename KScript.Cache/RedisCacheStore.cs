using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using KScript.Data;
using KScript.Runtime;

namespace KScript.Caching
{
    /// <summary>
    /// A cache in a Redis or Valkey server: every server of an app that uses it shares the values, counts, locks and
    /// rate limits, and the server ends each key on time by itself. <c>@cache(redis)</c>, or every cache once the
    /// config's <c>redis.use</c> lists cache. Each value is its JSON under one key, and every step that reads and
    /// writes (increment, a rate limit's hit, a lock's release) runs on the server in one go.
    /// </summary>
    public sealed class RedisCacheStore : CacheStore
    {
        private readonly RedisClient client;

        /// <summary>What every key of this store starts with; the key itself follows.</summary>
        private readonly string scope;

        public RedisCacheStore(string name, RedisClient client, string scope) : base(name)
        {
            this.client = client;
            this.scope = scope;
        }

        /// <summary>The store for an app: its project's redis connection, keys kept apart by app and name.</summary>
        public static RedisCacheStore For(KScriptHost host, string folder, string app, string name)
        {
            RedisSettings settings = RedisSettings.Resolve(host, folder);
            return new RedisCacheStore(name, RedisClient.For(settings), settings.Prefix + app + ":cache:" + name + ":k:");
        }

        public override string Kind => "redis";

        /// <summary>Where the values are, for messages: the server.</summary>
        public string Where => client.Where;

        private string K(string key) => scope + key;

        private static string Ms(DateTime? time) => time is DateTime t ? RedisClient.Ms(t) : string.Empty;

        private static object Read(string json) => Values.ParseJson(json);

        /// <summary>A group's keys sit under a hash of its name, so no group's keys ever start like the store's own.</summary>
        public override CacheStore Group(string name) =>
            new RedisCacheStore(name, client, scope.Substring(0, scope.Length - 2) + "g:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..16].ToLowerInvariant() + ":k:");

        // A value and its end in one round trip.
        private static readonly RedisScript GetScript = new RedisScript("""
            local v = redis.call('GET', KEYS[1])
            if not v then return nil end
            return {v, redis.call('PTTL', KEYS[1])}
            """);

        public override bool TryGet(string key, out object value, out DateTime? expires)
        {
            object[] reply = client.Run(GetScript, new[] { K(key) }) as object[];
            value = reply != null ? Read(RedisClient.Text(reply[0])) : null;
            long ttl = reply != null ? RedisClient.Number(reply[1]) : -1;
            expires = ttl >= 0 ? Clock().AddMilliseconds(ttl) : null;
            return reply != null;
        }

        private static string[] Set(string key, object value, DateTime? expires, bool onlyIfAbsent)
        {
            var command = new List<string> { "SET", key, Values.ToJson(value) };
            if (expires is DateTime end) command.AddRange(new[] { "PX", Remaining(end) });
            if (onlyIfAbsent) command.Add("NX");
            return command.ToArray();
        }

        /// <summary>Milliseconds until a time, at least 1, so a limit that has all but run out still sets one.</summary>
        private static string Remaining(DateTime end) =>
            Math.Max(1, (long)Math.Ceiling((end - Clock()).TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);

        public override void Put(string key, object value, DateTime? expires) => client.Call(Set(K(key), value, expires, false));

        public override bool PutIfAbsent(string key, object value, DateTime? expires) => client.Call(Set(K(key), value, expires, true)) != null;

        // ARGV: by, the new end in ms (empty keeps the key's own). Errors when the value isn't a number.
        private static readonly RedisScript AddScript = new RedisScript("""
            local v = redis.call('GET', KEYS[1])
            local n = 0
            if v then
              n = tonumber(v)
              if n == nil then return redis.error_reply('NOTNUMBER') end
            end
            n = n + tonumber(ARGV[1])
            local text = string.format('%.17g', n)
            if ARGV[2] ~= '' then
              redis.call('SET', KEYS[1], text, 'PX', ARGV[2])
            else
              redis.call('SET', KEYS[1], text, 'KEEPTTL')
            end
            return text
            """);

        public override double Add(string key, double by, DateTime? expires)
        {
            try
            {
                string text = RedisClient.Text(client.Run(AddScript, new[] { K(key) }, by.ToString("R", CultureInfo.InvariantCulture), expires is DateTime end ? Remaining(end) : string.Empty));
                return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            catch (RedisError ex) when (ex.Says("NOTNUMBER"))
            {
                TryGet(key, out object current, out _);
                return Number(key, current);
            }
        }

        // ARGV: ms until a new key's end. A key that is there keeps its end.
        private static readonly RedisScript HitScript = new RedisScript("""
            local v = redis.call('GET', KEYS[1])
            if not v then
              redis.call('SET', KEYS[1], '1', 'PX', ARGV[1])
              return {'1', tonumber(ARGV[1])}
            end
            local n = tonumber(v)
            if n == nil then return redis.error_reply('NOTNUMBER') end
            local text = string.format('%.17g', n + 1)
            redis.call('SET', KEYS[1], text, 'KEEPTTL')
            return {text, redis.call('PTTL', KEYS[1])}
            """);

        public override (double Count, DateTime? Expires) Hit(string key, DateTime expiresIfNew)
        {
            object[] reply;
            try
            {
                reply = (object[])client.Run(HitScript, new[] { K(key) }, Remaining(expiresIfNew));
            }
            catch (RedisError ex) when (ex.Says("NOTNUMBER"))
            {
                TryGet(key, out object current, out _);
                return (Number(key, current), null);
            }
            long ttl = RedisClient.Number(reply[1]);
            return (double.Parse(RedisClient.Text(reply[0]), NumberStyles.Float, CultureInfo.InvariantCulture), ttl >= 0 ? Clock().AddMilliseconds(ttl) : null);
        }

        private static readonly RedisScript ForgetIfScript = new RedisScript("""
            if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
            return 0
            """);

        public override bool ForgetIf(string key, object expected) =>
            RedisClient.Number(client.Run(ForgetIfScript, new[] { K(key) }, Values.ToJson(expected))) == 1;

        private static readonly RedisScript PullScript = new RedisScript("""
            local v = redis.call('GET', KEYS[1])
            if v then redis.call('DEL', KEYS[1]) end
            return v
            """);

        public override bool Pull(string key, out object value)
        {
            string json = RedisClient.Text(client.Run(PullScript, new[] { K(key) }));
            value = json != null ? Read(json) : null;
            return json != null;
        }

        public override bool Forget(string key) => RedisClient.Number(client.Call("DEL", K(key))) == 1;

        private List<string> All() => client.Keys(RedisClient.Glob(scope) + "*");

        public override int Flush()
        {
            List<string> keys = All();
            int removed = 0;
            foreach (string[] batch in keys.Chunk(500))
                removed += (int)RedisClient.Number(client.Call(new[] { "UNLINK" }.Concat(batch).ToArray()));
            return removed;
        }

        public override IEnumerable<string> Keys() => All().Select(k => k.Substring(scope.Length)).ToList();
    }
}
