# Redis and Valkey

## Introduction

[Redis](https://redis.io) and [Valkey](https://valkey.io) are servers that keep keys and values in memory. Valkey began as a copy of Redis and speaks the same protocol, so KScript treats them the same: everything on this page works with either.

A Redis server suits an app that runs on more than one server, or that restarts often. The [cache](cache.md), the [queue](queues.md) and the [sessions](auth.md#sessions-on-several-servers) can all live in it, so every server sees the same values, jobs and sign-ins, and nothing is lost when one of them restarts. Redis ends keys on time by itself, so nothing has to sweep them.

```kscript
import KScript.Cache

$shared = @cache(redis)
$shared->increment('visits')
echo "{ $shared->get('visits') } visits" // 1 visits: every server counts in the same place
```

## Connecting

With no settings, KScript connects to the server in the `REDIS_URL` environment variable, or to `redis://localhost:6379`. To name the server yourself, add a `redis` section to the `config` section of `kscript.json`:

```jsonc
{
  "config": {
    "redis": {
      "connections": {
        "main": { "url": "redis://:secret@cache.internal:6379/0" }
      }
    }
  }
}
```

A url has the form `redis://user:password@host:port/database`. Leave out what you don't need: `redis://localhost` is port 6379 and database 0, and `redis://:secret@localhost` signs in with a password and no user. Use `rediss://` to connect over TLS, as most hosted servers ask.

A connection can also be given part by part, which suits settings read from separate environment variables:

```jsonc
{
  "config": {
    "redis": {
      "connections": {
        "main": { "host": "cache.internal", "port": 6380, "password": "secret", "database": 1, "tls": true }
      }
    }
  }
}
```

`main` is the connection everything uses unless it names another. Name more connections to keep the queue on one server and the cache on another, and `"default": "cache"` to make another the default.

### Keeping apps apart

Every key KScript writes starts with `kscript:` and the app's name, such as `kscript:shop:cache:default:k:visits`, so several apps can share one server without seeing each other's keys. Set `prefix` to start the keys with something else:

```jsonc
{ "config": { "redis": { "prefix": "shop-live:" } } }
```

## The cache

`@cache(redis)` is a cache store in the server. It has every method the other stores have, and its counts, locks and rate limits hold across every server that uses it:

```kscript
import KScript.Cache

$reports = @cache(redis, name: 'reports')
$report = $reports->lock('monthly', ttl: 5m, work: fn() => 'built') // 'built', on one server at a time
$limit = @rate_limit('reset:ann@example.com', limit: 5, per: 1h, store: $reports)
echo $limit->remaining() // 5 before the first attempt
```

To keep `$cache` itself in Redis, set the config's `cache.store`. `$cache`, `@cache()` with no store, and `@rate_limit()` with no store then use Redis, while `@cache(memory)` still names the memory store:

```jsonc
{ "config": { "cache": { "store": "redis" } } }
```

## Queues

The `redis` queue connection keeps jobs in the server, so workers on every server share the queues:

```jsonc
{ "queue": { "default": "redis" } }
```

A worker takes the next job in one step that runs on the server, so no two workers ever get the same job, and a job whose worker stopped waits again once its lease runs out. To use another Redis connection, name it with `connection`:

```jsonc
{ "queue": { "default": "jobs", "connections": { "jobs": { "driver": "redis", "connection": "queue" } } } }
```

See [Queues and jobs](queues.md#the-redis-driver) for how the driver keeps jobs.

## Sessions

To keep sessions, API tokens, password reset tokens and passkey challenges in the server, set `sessions` in `http.auth`:

```jsonc
{ "http": { "auth": { "sessions": "redis" } } }
```

A session ends on the server when it runs out, so a visitor who never came back leaves nothing behind.

## Throttling

The `throttle` middleware counts requests in this process by default. To count across every server, keep the counts in Redis:

```jsonc
{ "http": { "throttle": { "limit": 60, "seconds": 60, "store": "redis" } } }
```

## Moving stores from the config

`kscript.json` says where the cache, the queue and the sessions live for every run. The config can move them for one environment instead: `cache.store`, `queue.default` and `auth.sessions` in the config win over `kscript.json`. Put them in `kscript.production.json`, return them from `config.kscript`, or let a [run environment](environments.md) set them:

```jsonc
// kscript.production.json
{
  "config": {
    "redis": { "connections": { "main": { "url": "redis://redis:6379" } } },
    "cache": { "store": "redis" },
    "queue": { "default": "redis" },
    "auth": { "sessions": "redis" }
  }
}
```

Tests keep running jobs as they are dispatched: `queue.default` in the config doesn't apply under `kscript test`.

## In a run environment

The Redis and Valkey providers start a server beside your project and point it there. Add the one you want:

```sh
kscript provider add redis
kscript provider add valkey
```

Then provide it in an environment. By default it moves the cache, the queue and the sessions to the server; leave any out with `not`:

```kscript
import KScript.Run

/// Development in Docker, with Redis beside the site.
environment local(default) {
  fn build(setup: Setup) => $setup
    ->run(in: Docker(mount), as: site, port: 8080, reload)
    ->provide([Redis(not sessions)])
}
```

`kscript make deploy --redis` (or `--valkey`) writes a production environment with the server beside the site, and installs its provider. The password comes from `REDIS_PASSWORD` (or `VALKEY_PASSWORD`), so it isn't kept in the project (see [Deploying a project](projects.md#deploying-a-project)):

```sh
kscript make deploy --redis
```

## Errors

A server that can't be reached, or that refuses a step, is a `Connection` error, which answers 503 in `kscript serve`. The message says which server, and never shows its password:

```text
Connection: Can't reach Redis at cache.internal:6379: Connection refused
```

A worker that can't reach the server says so and tries again after a pause, rather than stopping.
