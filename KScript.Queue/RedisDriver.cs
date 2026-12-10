using System.Globalization;

using KScript.Data;
using KScript.Projects;
using KScript.Runtime;

namespace KScript.Queueing
{
    /// <summary>
    /// Jobs in a Redis or Valkey server, so workers on every server share the queues. Each job's JSON is kept in one
    /// hash by id; a queue is a sorted set of ids ordered by when each job is due, the running jobs a sorted set
    /// ordered by when their lease ends, and the failed jobs one ordered by when they failed. A worker takes the next
    /// due job in one script that runs on the server, so only one worker ever gets it, and a job whose worker stopped
    /// goes back on its queue once its lease runs out. Every key of a connection shares one hash tag, so they would
    /// all sit on one node of a cluster.
    /// </summary>
    public sealed partial class RedisDriver : IQueueDriver, IBatchStore
    {
        private readonly RedisClient client;
        private readonly string jobs, attempts, running, failed, queues;

        /// <summary>What every key of this connection starts with.</summary>
        private readonly string key;

        internal RedisDriver(string name, RedisClient client, string key)
        {
            Name = name;
            this.client = client;
            this.key = key;
            jobs = key + "jobs";
            attempts = key + "attempts";
            running = key + "running";
            failed = key + "failed";
            queues = key + "queues";
        }

        /// <summary>The driver for a queue connection: its redis connection (redis.connections), or the default one.</summary>
        internal static RedisDriver For(QueueContext context, QueueSettings.Connection connection)
        {
            RedisSettings settings = RedisSettings.Resolve(context.ConfigHost, context.Directory ?? Directory.GetCurrentDirectory(), connection.Database);
            return new RedisDriver(connection.Name, RedisClient.For(settings), settings.Prefix + "{" + context.AppName + ":queue:" + connection.Name + "}:");
        }

        public string Kind => "redis";

        public string Name { get; }

        /// <summary>Where the jobs are, for kscript queue status: the server.</summary>
        public string Where => client.Where;

        private string WaitingKey(string queue) => key + "waiting:" + queue;

        private string LockKey(string name) => key + "lock:" + name;

        private static string Ms(DateTime time) => RedisClient.Ms(time);

        private static string N(long n) => n.ToString(CultureInfo.InvariantCulture);

        // KEYS: jobs, attempts, waiting, queues. ARGV: id, json, attempts, due, queue.
        private static readonly RedisScript PushScript = new RedisScript("""
            redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
            redis.call('HSET', KEYS[2], ARGV[1], ARGV[3])
            redis.call('ZADD', KEYS[3], ARGV[4], ARGV[1])
            redis.call('SADD', KEYS[4], ARGV[5])
            return 1
            """);

        public void Push(QueuedJob job) =>
            client.Run(PushScript, new[] { jobs, attempts, WaitingKey(job.Queue), queues }, job.Id, job.ToJson(), N(job.Attempts), Ms(job.AvailableAt), job.Queue);

        // KEYS: jobs, attempts, running, queues. ARGV: now, the key prefix, the lease margin in seconds, then the queues
        // in the order they are checked. Jobs whose lease ran out wait again first, due now.
        private static readonly RedisScript ReserveScript = new RedisScript("""
            local now = tonumber(ARGV[1])
            local lost = redis.call('ZRANGEBYSCORE', KEYS[3], '-inf', now)
            for _, id in ipairs(lost) do
              redis.call('ZREM', KEYS[3], id)
              local json = redis.call('HGET', KEYS[1], id)
              if json then
                local queue = cjson.decode(json)['queue']
                if type(queue) ~= 'string' then queue = 'default' end
                redis.call('ZADD', ARGV[2] .. 'waiting:' .. queue, now, id)
                redis.call('SADD', KEYS[4], queue)
              end
            end
            for i = 4, #ARGV do
              local waiting = ARGV[2] .. 'waiting:' .. ARGV[i]
              local ids = redis.call('ZRANGEBYSCORE', waiting, '-inf', now, 'LIMIT', 0, 1)
              local id = ids[1]
              if id then
                redis.call('ZREM', waiting, id)
                local json = redis.call('HGET', KEYS[1], id)
                if json then
                  local timeout = tonumber(cjson.decode(json)['timeout']) or 60
                  local tries = redis.call('HINCRBY', KEYS[2], id, 1)
                  local ends = now + math.floor((timeout + tonumber(ARGV[3])) * 1000)
                  redis.call('ZADD', KEYS[3], ends, id)
                  return {id, json, tries, ends}
                end
              end
            end
            return nil
            """);

        public QueuedJob Reserve(IReadOnlyList<string> names, DateTime now)
        {
            if (names.Count == 0) return null;
            var args = new List<string> { Ms(now), key, QueueRuntime.LeaseMargin.ToString("R", CultureInfo.InvariantCulture) };
            args.AddRange(names);
            if (client.Run(ReserveScript, new[] { jobs, attempts, running, queues }, args.ToArray()) is not object[] reply) return null;
            QueuedJob job = QueuedJob.FromJson(RedisClient.Text(reply[1]));
            job.Attempts = (int)RedisClient.Number(reply[2]);
            job.ReservedUntil = RedisClient.Time(RedisClient.Number(reply[3]));
            return job;
        }

        // KEYS: jobs, attempts, running. ARGV: id.
        private static readonly RedisScript CompleteScript = new RedisScript("""
            redis.call('ZREM', KEYS[3], ARGV[1])
            redis.call('HDEL', KEYS[1], ARGV[1])
            redis.call('HDEL', KEYS[2], ARGV[1])
            return 1
            """);

        public void Complete(QueuedJob job) => client.Run(CompleteScript, new[] { jobs, attempts, running }, job.Id);

        // KEYS: jobs, attempts, running, waiting, queues. ARGV: id, json, attempts, due, queue.
        private static readonly RedisScript ReleaseScript = new RedisScript("""
            redis.call('ZREM', KEYS[3], ARGV[1])
            redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
            redis.call('HSET', KEYS[2], ARGV[1], ARGV[3])
            redis.call('ZADD', KEYS[4], ARGV[4], ARGV[1])
            redis.call('SADD', KEYS[5], ARGV[5])
            return 1
            """);

        public void Release(QueuedJob job)
        {
            QueuedJob copy = job.Copy();
            copy.ReservedUntil = null;
            client.Run(ReleaseScript, new[] { jobs, attempts, running, WaitingKey(copy.Queue), queues }, copy.Id, copy.ToJson(), N(copy.Attempts), Ms(copy.AvailableAt), copy.Queue);
        }

        // KEYS: jobs, attempts, running, failed. ARGV: id, json, attempts, failed at.
        private static readonly RedisScript FailScript = new RedisScript("""
            redis.call('ZREM', KEYS[3], ARGV[1])
            redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
            redis.call('HSET', KEYS[2], ARGV[1], ARGV[3])
            redis.call('ZADD', KEYS[4], ARGV[4], ARGV[1])
            return 1
            """);

        public void Fail(QueuedJob job)
        {
            QueuedJob copy = job.Copy();
            copy.ReservedUntil = null;
            client.Run(FailScript, new[] { jobs, attempts, running, failed }, copy.Id, copy.ToJson(), N(copy.Attempts), Ms(copy.FailedAt ?? QueueRuntime.Clock()));
        }

        /// <summary>
        /// The jobs whose ids a sorted set holds, in its order, each with its tries so far and the set's score given to
        /// <paramref name="scored"/> (when it is due, its lease's end, or when it failed).
        /// </summary>
        private List<QueuedJob> Read(string set, Action<QueuedJob, DateTime> scored)
        {
            object[] pairs = RedisClient.List(client.Call("ZRANGE", set, "0", "-1", "WITHSCORES"));
            if (pairs.Length == 0) return new List<QueuedJob>();
            var ids = new string[pairs.Length / 2];
            var scores = new long[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = RedisClient.Text(pairs[i * 2]);
                scores[i] = (long)double.Parse(RedisClient.Text(pairs[i * 2 + 1]), NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            var result = new List<QueuedJob>(ids.Length);
            foreach (var chunk in ids.Select((id, i) => (id, i)).Chunk(500))
            {
                object[] replies = client.Pipeline(new[]
                {
                    new[] { "HMGET", jobs }.Concat(chunk.Select(c => c.id)).ToArray(),
                    new[] { "HMGET", attempts }.Concat(chunk.Select(c => c.id)).ToArray(),
                });
                object[] bodies = RedisClient.List(replies[0]), tries = RedisClient.List(replies[1]);
                for (int j = 0; j < chunk.Length; j++)
                {
                    if (RedisClient.Text(bodies[j]) is not string json) continue;
                    QueuedJob job;
                    try
                    {
                        job = QueuedJob.FromJson(json);
                    }
                    catch (KScriptException)
                    {
                        continue;
                    }
                    job.Attempts = (int)RedisClient.Number(tries[j]);
                    scored(job, RedisClient.Time(scores[chunk[j].i]));
                    result.Add(job);
                }
            }
            return result;
        }

        private List<string> KnownQueues() => RedisClient.List(client.Call("SMEMBERS", queues)).Select(RedisClient.Text).ToList();

        public List<QueuedJob> Waiting(string queue) =>
            (queue != null ? new List<string> { queue } : KnownQueues())
                .SelectMany(q => Read(WaitingKey(q), (job, due) => job.AvailableAt = due))
                .OrderBy(j => j.AvailableAt).ThenBy(j => j.Id, StringComparer.Ordinal).ToList();

        public List<QueuedJob> Running() => Read(running, (job, ends) => job.ReservedUntil = ends);

        public List<QueuedJob> Failed() => Read(failed, (job, at) => job.FailedAt ??= at);

        // KEYS: queues. ARGV: the key prefix. Forgets queues that have no jobs left, and lists the rest.
        private static readonly RedisScript NamesScript = new RedisScript("""
            local names = {}
            for _, queue in ipairs(redis.call('SMEMBERS', KEYS[1])) do
              if redis.call('ZCARD', ARGV[1] .. 'waiting:' .. queue) > 0 then
                table.insert(names, queue)
              else
                redis.call('SREM', KEYS[1], queue)
              end
            end
            return names
            """);

        public List<string> QueueNames() =>
            RedisClient.List(client.Run(NamesScript, new[] { queues }, key)).Select(RedisClient.Text).OrderBy(q => q, StringComparer.Ordinal).ToList();

        // KEYS: jobs, attempts, queues. ARGV: the key prefix, then the queues to empty. A cleared unique job no
        // longer holds its key, so it can be dispatched again.
        private static readonly RedisScript ClearScript = new RedisScript("""
            local removed = 0
            for i = 2, #ARGV do
              local waiting = ARGV[1] .. 'waiting:' .. ARGV[i]
              for _, id in ipairs(redis.call('ZRANGE', waiting, 0, -1)) do
                local json = redis.call('HGET', KEYS[1], id)
                if json then
                  local unique = cjson.decode(json)['unique_key']
                  if type(unique) == 'string' then redis.call('DEL', ARGV[1] .. 'lock:' .. unique) end
                end
                redis.call('HDEL', KEYS[1], id)
                redis.call('HDEL', KEYS[2], id)
                removed = removed + 1
              end
              redis.call('DEL', waiting)
              redis.call('SREM', KEYS[3], ARGV[i])
            end
            return removed
            """);

        public int Clear(string queue)
        {
            var args = new List<string> { key };
            args.AddRange(queue != null ? new List<string> { queue } : KnownQueues());
            return (int)RedisClient.Number(client.Run(ClearScript, new[] { jobs, attempts, queues }, args.ToArray()));
        }

        // KEYS: jobs, attempts, failed, waiting, queues. ARGV: id, json, due, queue. Only the caller that takes the
        // job off the failed list puts it back.
        private static readonly RedisScript RetryScript = new RedisScript("""
            if redis.call('ZREM', KEYS[3], ARGV[1]) == 0 then return 0 end
            redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
            redis.call('HSET', KEYS[2], ARGV[1], 0)
            redis.call('ZADD', KEYS[4], ARGV[3], ARGV[1])
            redis.call('SADD', KEYS[5], ARGV[4])
            return 1
            """);

        public bool Retry(string id)
        {
            if (client.Call("ZSCORE", failed, id) == null || RedisClient.Text(client.Call("HGET", jobs, id)) is not string json) return false;
            QueuedJob job = QueuedJob.FromJson(json);
            QueueRuntime.ResetForRetry(job);
            return RedisClient.Number(client.Run(RetryScript, new[] { jobs, attempts, failed, WaitingKey(job.Queue), queues }, id, job.ToJson(), Ms(job.AvailableAt), job.Queue)) == 1;
        }

        // KEYS: jobs, attempts, failed. ARGV: id.
        private static readonly RedisScript ForgetScript = new RedisScript("""
            if redis.call('ZREM', KEYS[3], ARGV[1]) == 0 then return 0 end
            redis.call('HDEL', KEYS[1], ARGV[1])
            redis.call('HDEL', KEYS[2], ARGV[1])
            return 1
            """);

        public bool Forget(string id) => RedisClient.Number(client.Run(ForgetScript, new[] { jobs, attempts, failed }, id)) == 1;

        // KEYS: the lock. ARGV: now, until, ms the server keeps it. The lock holds when it ends, so a lock that ended
        // by the queue's clock is free even before the server drops it.
        private static readonly RedisScript LockScript = new RedisScript("""
            local held = tonumber(redis.call('GET', KEYS[1]))
            if held and held > tonumber(ARGV[1]) then return 0 end
            redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])
            return 1
            """);

        public bool Lock(string name, DateTime until, DateTime now)
        {
            long ms = Math.Max(1, (long)Math.Ceiling((until - now).TotalMilliseconds));
            return RedisClient.Number(client.Run(LockScript, new[] { LockKey(name) }, Ms(now), Ms(until), N(ms))) == 1;
        }

        public void Unlock(string name) => client.Call("DEL", LockKey(name));

        // KEYS: jobs, attempts, failed. ARGV: before (ms, not included).
        private static readonly RedisScript PruneScript = new RedisScript("""
            local ids = redis.call('ZRANGEBYSCORE', KEYS[3], '-inf', '(' .. ARGV[1])
            for _, id in ipairs(ids) do
              redis.call('ZREM', KEYS[3], id)
              redis.call('HDEL', KEYS[1], id)
              redis.call('HDEL', KEYS[2], id)
            end
            return #ids
            """);

        public int Prune(DateTime before) => (int)RedisClient.Number(client.Run(PruneScript, new[] { jobs, attempts, failed }, Ms(before)));

        private string BatchKey(string id) => key + "batch:" + id;

        public void SaveBatch(BatchRecord batch) => client.Call("SET", BatchKey(batch.Id), batch.ToJson());

        public BatchRecord FindBatch(string id) =>
            RedisClient.Text(client.Call("GET", BatchKey(id))) is string json ? BatchRecord.FromJson(json) : null;

        /// <summary>
        /// Changes a batch in one step: the key is watched while the change is made, and the write goes through only
        /// if no other worker wrote it in between; otherwise the change is made again on what that worker wrote.
        /// </summary>
        public BatchRecord UpdateBatch(string id, Action<BatchRecord> change)
        {
            string batchKey = BatchKey(id);
            return client.With(connection =>
            {
                while (true)
                {
                    connection.Call("WATCH", batchKey);
                    if (RedisClient.Text(connection.Call("GET", batchKey)) is not string json)
                    {
                        connection.Call("UNWATCH");
                        return null;
                    }
                    BatchRecord batch = BatchRecord.FromJson(json);
                    change(batch);
                    object[] replies = connection.Pipeline(new[] { new[] { "MULTI" }, new[] { "SET", batchKey, batch.ToJson() }, new[] { "EXEC" } });
                    if (replies[2] != null) return batch;
                }
            });
        }
    }
}
