# Cache

A cache keeps values you'd rather not work out or fetch again, such as an API's answer or a slow report, under a key and for as long as you say. `$cache` is the one every script gets once it imports `KScript.Cache`: it lives in memory for as long as kscript runs, and in `kscript serve` every request shares it. `@cache(file)` and `@cache(database)` give stores that survive a restart, with the same methods. [Caching](../cache.md) shows when to use which.

Keys are text, and a value can be anything: text, numbers, lists, maps and records. A `ttl:` such as `30s`, `10m` or `1d` says how long a value is kept; without one it stays until it is removed.

## ->clear()

`->clear()` removes every key in the store and gives how many there were. It suits a "start fresh" button, or a test that needs an empty cache. A group's `->clear()` only empties the group, which is how the example keeps its count to itself:

```kscript
import KScript.Cache

$basket = $cache->group('basket')
$basket->set('apples', 3)
$basket->set('pears', 2)
echo $basket->clear()         // 2 because the basket held two keys
echo $basket->keys()          // [] because clearing removed both
```

## ->clear_group()

`->clear_group(name)` empties one [group](#-group) by its name, without needing the group itself, and gives how many keys it removed. Use it when something changes that a whole group was built from, such as clearing every cached user page after the users table is changed:

```kscript
import KScript.Cache

$users = $cache->group('users')
$users->set('7', 'Joan')
$users->set('8', 'Ade')
$cache->set('site-name', 'Bakery')
echo $cache->clear_group('users')     // 2 because the users group held two keys
echo $cache->get('site-name')         // 'Bakery' because keys outside the group stay
```

## ->get()

`->get(key, default?)` gives the value kept under a key. When nothing is there, or the value has run out, it gives `default`, which is `null` unless you pass one. It is the plain read; [`->remember()`](#-remember) reads and fills in one step:

```kscript
import KScript.Cache

$cache->set('greeting', 'Hello')
echo $cache->get('greeting')                          // 'Hello' because it was just kept
echo $cache->get('farewell', default: 'Goodbye')      // 'Goodbye' because nothing is kept under farewell
echo $cache->get('farewell')                          // null because there is no default
```

## ->group()

`->group(name)` gives a cache of its own inside the store: the same methods, with keys kept apart from the rest. Two parts of an app can then both use the key `'7'` without one overwriting the other, and [`->clear_group()`](#-clear_group) empties one part at once:

```kscript
import KScript.Cache

$users = $cache->group('users')
$users->set('7', 'Joan')
echo $users->get('7')                                 // 'Joan' because the group keeps it
echo $cache->get('7', default: 'not out here')        // 'not out here' because the group's keys are kept apart
```

## ->has()

`->has(key)` is true when a value is kept under the key and hasn't run out. Use it to ask without reading the value, such as whether a sign-in token is still good; to read it, `->get()` with a default is shorter:

```kscript
import KScript.Cache

$cache->set('reset-token:ann', 'k3y', ttl: 15m)
echo $cache->has('reset-token:ann')       // true because it was kept for 15 minutes
echo $cache->has('reset-token:bo')        // false because nothing was kept for bo
```

## ->increment()

`->increment(key, by?, ttl?)` adds to the number under a key and gives the new number. A missing key counts as 0, so the first call gives 1. It suits counters, such as page views, and `by:` adds more than one or takes away with a negative number:

```kscript
import KScript.Cache

echo $cache->increment('views:home')              // 1 because a missing key starts at 0
echo $cache->increment('views:home', by: 2)       // 3 because 2 more were added
echo $cache->increment('views:home', by: -1)      // 2 because a negative by takes one away
```

## ->keys()

`->keys()` lists the keys that are kept and haven't run out, sorted A to Z. It helps when you look into what a store holds, such as on an admin page; a group lists only its own keys:

```kscript
import KScript.Cache

$prices = $cache->group('prices')
$prices->set('tea', 3)
$prices->set('milk', 1)
echo $prices->keys()          // ['milk', 'tea'] because both are kept, and keys come sorted
```

## ->lock()

`->lock(key, ttl:, work:, wait?)` runs `work` while holding a lock no other request or worker using the store can hold, and gives what `work` gives. It stops two requests from building the same slow report at once. `ttl` is the longest the lock is held, in case the process stops; when someone else holds it, the result is `null`, at once or after waiting up to `wait`:

```kscript
import KScript.Cache

$report = $cache->lock('monthly-report', ttl: 1m, work: fn() => 'built once')
echo $report      // 'built once' because no one else held the lock, so work ran
```

## ->pull()

`->pull(key, default?)` gives the value under a key and removes it, in one step. It suits values that may be used only once, such as a code sent to someone's phone; a second pull finds nothing:

```kscript
import KScript.Cache

$cache->set('sms-code:ann', 4821, ttl: 5m)
echo $cache->pull('sms-code:ann')                     // 4821 because the code was there
echo $cache->pull('sms-code:ann', default: 'used')    // 'used' because the first pull removed it
```

## ->remember()

`->remember(key, compute, ttl?)` gives the value under a key, and when there isn't one, calls `compute`, keeps what it gives and gives that. It is the usual way to cache something slow: the first call does the work and later calls read the kept value until `ttl` runs out:

```kscript
import KScript.Cache

$squares = $cache->remember('squares', fn() => [1, 2, 3]->map(fn(number) => $number * $number), ttl: 10m)
echo $squares         // [1, 4, 9] because compute ran and its value was kept
$again = $cache->remember('squares', fn() => [], ttl: 10m)
echo $again           // [1, 4, 9] because the kept value was found, so compute didn't run
```

## ->remove()

`->remove(key)` takes a key out of the store and is true when it was there. Use it when the thing a value was built from changes, such as removing a cached profile after the person edits it, so the next read builds it fresh:

```kscript
import KScript.Cache

$cache->set('profile:7', { name: 'Joan' })
echo $cache->remove('profile:7')      // true because the key was there
echo $cache->remove('profile:7')      // false because the first call removed it
```

## ->set()

`->set(key, value, ttl?)` keeps a value under a key, replacing what was there. `ttl` is how long, such as `30s`, `10m`, `2h` or `1d`; without it the value is kept until it is removed. It gives back the value, so you can keep and use it in one line:

```kscript
import KScript.Cache

$cache->set('user:7', { name: 'Joan', plan: 'pro' }, ttl: 10m)
echo $cache->get('user:7').plan                   // 'pro' because the whole map was kept
echo $cache->set('theme', 'dark')                 // 'dark' because set gives back the value it kept
```

## ->set_if_absent()

`->set_if_absent(key, value, ttl?)` keeps a value only when the key is missing or has run out, and is true when this call kept it. Since only one caller can win, it makes a simple "first one in" check, such as making sure a welcome email is sent only once:

```kscript
import KScript.Cache

echo $cache->set_if_absent('welcome-sent:ann', true, ttl: 1d)     // true because nothing was there yet
echo $cache->set_if_absent('welcome-sent:ann', true, ttl: 1d)     // false because the first call already kept it
```

## ->ttl()

`->ttl(key)` gives how long until a key runs out, as a duration, or `null` when it never runs out or isn't there. Use it to tell someone how long a code stays good:

```kscript
import KScript.Cache

$cache->set('login-code', 1234, ttl: 1m)
echo $cache->ttl('login-code') <= 1m      // true because the minute has started counting down
$cache->set('site-name', 'Bakery')
echo $cache->ttl('site-name')             // null because a value kept without ttl never runs out
```
