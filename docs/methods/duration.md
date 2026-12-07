# Durations

A duration is a length of time: how long a cache entry lasts, how long to wait before trying again, how long a job took. It is written without quotes as a number and a unit, `500ms`, `30s`, `10m`, `2h`, `1d` or `1w`, joined for more (`1h30m`), and `y` and `mo` for calendar years and months. Its fields, such as `.hours`, `.minutes` and `.seconds`, read it in one unit.

Durations add and subtract with `+` and `-`, and move a date: `$date + 3d`. The methods below say the same in words, and turn a duration into a time before or after a date. [Dates and durations](../dates.md) explains how they fit together.

## ->add()

`->add(other)` gives the two lengths added together, the same as `+`. It reads well at the end of a chain, such as adding a grace period to a timeout:

```kscript
$trip = 1h30m
echo $trip->add(45m)              // 2h15m because an hour and a half plus 45 minutes is 2 hours 15
echo 30s->add(30s)->add(1m)       // 2m because 30 and 30 seconds make a minute, plus one more
```

## ->after()

`->after(time?)` gives the moment this long after a date, or after now when you give none. It reads like a sentence, such as "an hour after the meeting starts", and suits expiry times:

```kscript
$starts = '2026-11-21 09:00'->to_date()
echo 1h30m->after($starts)->format('HH:mm')   // '10:30' because an hour and a half after 9:00 is 10:30
echo 2d->after($starts)->format()             // '2026-11-23' because two days after the 21st is the 23rd
```

## ->before()

`->before(time?)` gives the moment this long before a date, or before now when you give none. Use it for reminders and deadlines that count back, such as a reminder a day before a booking:

```kscript
$booking = '2026-11-21 09:00'->to_date()
echo 1d->before($booking)->format('yyyy-MM-dd HH:mm')   // '2026-11-20 09:00' because a day before is the same time on the 20th
echo 15m->before($booking)->format('HH:mm')             // '08:45' because 15 minutes before 9:00 is 8:45
```

## ->iso()

`->iso()` writes the length in ISO 8601, such as `PT1H30M`, the form APIs and calendar files expect. `P` starts the length and `T` the part made of hours, minutes and seconds:

```kscript
echo 1h30m->iso()   // 'PT1H30M' because an hour and a half is written as 1 hour and 30 minutes
echo 2d->iso()      // 'P2D' because days come before the T
```

## ->subtract()

`->subtract(other)` takes the second length away from this one, the same as `-`. Use it to work out what's left, such as the time remaining on a timer:

```kscript
$timer = 1h30m
echo $timer->subtract(45m)          // 45m because 90 minutes take away 45 leaves 45
echo 10m->subtract(90s)             // 8m30s because ten minutes less a minute and a half is 8 and a half
```
