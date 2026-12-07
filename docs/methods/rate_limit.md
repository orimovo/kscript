# Rate limits

A rate limit counts attempts at something, such as signing in or running a costly search, and says no once there have been too many in a window of time. `@rate_limit(key, limit:, per:)` from `KScript.Cache` gives one: `limit` attempts every `per`, such as 5 a minute. The key says whose attempts are counted, so put the person or address in it (`'login:ann'`), and limits with the same key share their count. [Caching](../cache.md#rate-limits) shows a sign-in form that uses one.

## ->attempt()

`->attempt(work)` counts an attempt and runs `work`, giving what it gives. Once the limit is used up, `work` doesn't run: the call stops with a `TooManyRequests` error whose `retry_after` says when to try again, which `kscript serve` answers with a 429 page. It is the one-line way to guard an action:

```kscript
import KScript.Cache

$exports = @rate_limit('export:ann', limit: 2, per: 1h)
echo $exports->attempt(fn() => 'report.csv')      // 'report.csv' because the first attempt is allowed
echo $exports->remaining()                        // 1 because one of the two attempts is used
```

## ->available_in()

`->available_in()` gives how long until attempts are allowed again, as a duration, and `0s` while some are left. Show it to the person who was turned away, so they know how long to wait:

```kscript
import KScript.Cache

$search = @rate_limit('search:bo', limit: 1, per: 1m)
echo $search->available_in() == 0s        // true because the one attempt is still unused
$search->hit()
echo $search->available_in() > 0s         // true because the attempt is used until the minute is up
```

## ->clear()

`->clear()` forgets every attempt counted under the key, so the full limit is there again. Call it when the reason for counting has gone, such as after someone signs in with the right password, so their earlier mistakes don't count against them later:

```kscript
import KScript.Cache

$login = @rate_limit('login:joan', limit: 5, per: 15m)
$login->hit()
$login->hit()
echo $login->remaining()      // 3 because two failed sign-ins were counted
$login->clear()
echo $login->remaining()      // 5 because clearing forgot both
```

## ->hit()

`->hit()` counts an attempt without running anything and gives how many are left. Use it when the thing to count isn't a function call, such as a failed sign-in, and check [`->is_limited()`](#-is_limited) before the next try:

```kscript
import KScript.Cache

$login = @rate_limit('login:ade', limit: 3, per: 1m)
echo $login->hit()        // 2 because one of the three attempts is now used
echo $login->hit()        // 1 because a second attempt was counted
```

## ->is_limited()

`->is_limited()` is true when the attempts are used up for now. Check it before doing the work yourself, such as showing a "too many tries" message instead of the sign-in form, when [`->attempt()`](#-attempt) stopping with an error isn't what you want:

```kscript
import KScript.Cache

$codes = @rate_limit('sms:07700900123', limit: 1, per: 10m)
echo $codes->is_limited()     // false because no code has been sent yet
$codes->hit()
echo $codes->is_limited()     // true because the one code allowed per 10 minutes is sent
```

## ->remaining()

`->remaining()` gives how many attempts are left in the current window, without counting one. Show it to people as a warning, such as "2 tries left", or send it in an API's response headers:

```kscript
import KScript.Cache

$api = @rate_limit('api:key-42', limit: 100, per: 1h)
echo $api->remaining()        // 100 because nothing has been counted yet
$api->hit()
echo $api->remaining()        // 99 because one call was counted
```
