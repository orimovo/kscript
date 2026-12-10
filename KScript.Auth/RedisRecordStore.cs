using System.Globalization;

using KScript.Data;
using KScript.Runtime;

namespace KScript.Auth
{
    /// <summary>
    /// Records in a Redis or Valkey server (sessions: redis, or the config's redis.use listing sessions), so every
    /// server of an app shares them. Each record is its JSON under one key; a record with an <c>expires</c> time is
    /// given that end on the server, which then drops it by itself, so no sweep has to look for it.
    /// </summary>
    public sealed class RedisRecordStore : RecordStore
    {
        private readonly RedisClient client;
        private readonly string scope;

        public RedisRecordStore(RedisClient client, string scope)
        {
            this.client = client;
            this.scope = scope;
        }

        public override bool EndsOnItsOwn => true;

        private string K(string key) => scope + Check(key);

        private static ScriptMap Parse(object reply) => RedisClient.Text(reply) is string json ? Values.ParseJson(json) as ScriptMap : null;

        public override ScriptMap Get(string key) => Parse(client.Call("GET", K(key)));

        public override void Put(string key, ScriptMap record)
        {
            string json = Values.ToJson(record);
            if (record.GetValueOrDefault("expires") is double ends)
            {
                long ms = (long)Math.Ceiling((ends - AuthApp.Now()) * 1000);
                if (ms <= 0)
                {
                    client.Call("DEL", K(key));
                    return;
                }
                client.Call("SET", K(key), json, "PX", ms.ToString(CultureInfo.InvariantCulture));
                return;
            }
            client.Call("SET", K(key), json);
        }

        public override bool Delete(string key) => RedisClient.Number(client.Call("DEL", K(key))) == 1;

        private static readonly RedisScript TakeScript = new RedisScript("""
            local v = redis.call('GET', KEYS[1])
            if v then redis.call('DEL', KEYS[1]) end
            return v
            """);

        public override ScriptMap Take(string key) => Parse(client.Run(TakeScript, new[] { K(key) }));

        public override IEnumerable<KeyValuePair<string, ScriptMap>> All()
        {
            List<string> keys = client.Keys(RedisClient.Glob(scope) + "*").OrderBy(k => k, StringComparer.Ordinal).ToList();
            var records = new List<KeyValuePair<string, ScriptMap>>();
            foreach (string[] batch in keys.Chunk(200))
            {
                object[] values = RedisClient.List(client.Call(new[] { "MGET" }.Concat(batch).ToArray()));
                for (int i = 0; i < batch.Length; i++)
                {
                    if (Parse(values[i]) is ScriptMap record) records.Add(new KeyValuePair<string, ScriptMap>(batch[i].Substring(scope.Length), record));
                }
            }
            return records;
        }

        public override int Count() => client.Keys(RedisClient.Glob(scope) + "*").Count;
    }
}
