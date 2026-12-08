# Dates and durations

## Introduction

A date is a moment in time, such as when an order was placed, and a duration is a length of time, such as how long it took to ship. KScript writes durations without quotes (`30s`, `1h30m`, `2w`) and only lets a date move by a duration, so `$date + 3d` always means three days and never a number of seconds you have to remember. This page covers both.

## Durations

A length of time is a duration: a number and a unit with no quotes, such as `500ms`, `30s`, `10m`, `2h`, `1d` or `1w`, joined for more (`1h30m`). Everything that takes a length of time takes one: `wait(500ms)`, `@api($url, options: { timeout: 30s })`, `$cache->set(key, value, ttl: 10m)`. A plain number is always seconds.

Years and months are `y` and `mo` (`m` is minutes): `1y`, `6mo`, `5y10mo`. A month or a year has no fixed length, so these move dates by the calendar (`$date + 1mo` keeps the day of the month where it can) and are refused where a fixed length is needed, such as `wait(1mo)` or `1mo.hours`.

## Dates

A date's calendar facts are fields: `.year`, `.month`, `.day`, `.weekday`, `.quarter`, `.day_of_year`, `.week` (the ISO week number) and `.days_in_month`. `.is_past`, `.is_future`, `.is_today` and `.is_weekend` compare it with now, so they suit templates:

```kscript
$post = { title: 'Launch', published_at: '2030-01-01 09:00'->to_date() }
echo $post.published_at.is_future ? 'Coming soon' : $post.title
```

`->start_of(unit)` and `->end_of(unit)` give the first and last moment of the `day`, `week`, `month`, `quarter` or `year` a date is in, which is what a report of "this month's orders" needs. A week starts on the locale's first day (Monday in `en-GB`, Sunday in `en-US`), or the one `week_start:` names:

```kscript
$now = '2026-11-19 14:30'->to_date()
$from = $now->start_of(month)                      // 2026-11-01 00:00
$to = $now->end_of(month)                          // 2026-11-30 23:59:59
$monday = $now->start_of(week, week_start: monday) // 2026-11-16
```

Calendar arithmetic counts whole units. `$date + 1y6mo` moves a date by years and months, and so does `->add()`, which takes any mix of `years:`, `months:`, `weeks:` and `days:` (`->subtract()` moves it back). A month keeps the day of the month where it can, so 31 January plus a month is the last day of February. For hours and minutes, add or take away a duration:

```kscript
$due = '2026-11-30'->to_date()->add(months: 1, days: 2)   // 2027-01-01
$last_week = @today()->subtract(weeks: 1)
$renewal = '2026-01-31'->to_date() + 1y1mo                // 2027-02-28
$meeting = '2026-11-30 09:00'->to_date() + 1h30m          // 10:30
```

A date moves only by a duration. `$date + 1` is an error, because a plain number is seconds everywhere else, and so is adding a bool, a list or another date. Write the unit (`$date + 3d`). The one place a number stands for a date is a Unix timestamp, seconds since 1970, which `->to_date()` reads and `->timestamp()` gives back:

```kscript
$created = 1795996800->to_date()       // 2026-11-30 00:00 UTC
$seconds = $created->timestamp()       // 1795996800
```

Subtracting one date from another gives the exact time between them as a duration. `->since(other, in: unit)` counts whole days, weeks, months or years instead, the way a birthday does. `->is_same(other, unit)` asks whether two dates share a day (the default), week, month, quarter or year:

```kscript
$start = '2026-11-30 09:00'->to_date()
$took = '2026-11-30 10:30'->to_date() - $start         // 1h30m
$born = '1990-12-01'->to_date()
$age = '2026-11-19'->to_date()->since($born, in: years) // 35
$same = @today()->is_same(@now(), day)                  // true
```

Now comes from the computer's clock, so in tests `@with_clock(date, fn)` fixes it for `@now()`, `@today()`, the fields above and `@format_relative()`.
