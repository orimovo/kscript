# Dates

A date is a moment in time: when an order was placed, when a meeting starts, when a password reset runs out. `'2026-11-30'->to_date()` reads one from text, `@now()` and `@today()` give the current one, and a Unix timestamp becomes one with `->to_date()` as well.

A date's calendar facts are fields, read with a dot: `.year`, `.month`, `.day`, `.weekday`, `.hour`, `.minute`, `.quarter`, `.week` and `.days_in_month`, with `.is_past`, `.is_future`, `.is_today` and `.is_weekend` for comparing it with now. A date moves by a duration, `$date + 3d` or `$date - 2h`, and one date minus another is the duration between them. The methods below do the rest: calendar arithmetic, the start and end of a month, and writing the date out. [Dates and durations](../dates.md) explains how they fit together.

## ->add()

`->add(years?, months?, weeks?, days?)` gives the date that many calendar units later. Months and years keep the day of the month where they can, so 31 January plus a month is the last day of February, not a date in March. For hours and minutes, add a duration instead: `$date + 2h30m`:

```kscript
$ordered = '2026-11-30'->to_date()
echo $ordered->add(days: 3)->format()              // '2026-12-03' because three days on from 30 November is 3 December
echo $ordered->add(months: 1, days: 2)->format()   // '2027-01-01' because a month on is 30 December, then two more days
echo '2026-01-31'->to_date()->add(months: 1)->format()   // '2026-02-28' because February has no 31st, so it keeps to the last day
```

[`->subtract()`](#-subtract) goes the other way.

## ->date()

`->date()` gives the same day at midnight, dropping the time of day. Use it to group times by the day they fall on, or to compare two times as days:

```kscript
$arrived = '2026-11-19 14:30'->to_date()
echo $arrived->date()->format('yyyy-MM-dd HH:mm')   // '2026-11-19 00:00' because the time of day is dropped
echo $arrived->date() == '2026-11-19'->to_date()    // true because both are midnight on 19 November
```

## ->end_of()

`->end_of(unit, week_start?)` gives the last moment of the `day`, `week`, `month`, `quarter` or `year` the date is in, one second before the next one starts. Together with [`->start_of()`](#-start_of) it gives the two ends of a report, such as this month's orders. A week ends on the day before the locale's first day, or before the one `week_start:` names:

```kscript
$now = '2026-11-19 14:30'->to_date()
echo $now->end_of(month)->format('yyyy-MM-dd HH:mm:ss')   // '2026-11-30 23:59:59' because November has 30 days
echo $now->end_of(week, week_start: monday)->format()     // '2026-11-22' because a week from Monday ends on Sunday the 22nd
echo $now->end_of(year)->format()                         // '2026-12-31' because the year ends on 31 December
```

## ->format()

`->format(pattern?)` writes the date the way a pattern says, `yyyy-MM-dd` unless you give another. `yyyy` is the year, `MM` the month as a number and `MMMM` its name, `dd` the day, `dddd` the weekday's name, and `HH:mm` the time on a 24-hour clock. Names come in the current locale's language:

```kscript
$talk = '2026-11-19 14:30'->to_date()
echo $talk->format()                          // '2026-11-19' because yyyy-MM-dd is the default
echo $talk->format('d MMMM yyyy')             // '19 November 2026' because MMMM writes the month's name
echo $talk->format('dddd, HH:mm')             // 'Thursday, 14:30' because dddd is the weekday's name
```

A pattern can be a `date_format` value too, which checks it is a real pattern: see [date_format](date_format.md).

## ->is_same()

`->is_same(other, unit?)` is true when both dates fall in the same `day` (the default), `week`, `month`, `quarter` or `year`. It answers "is this today's post?" or "was this order placed this month?" without working out the start and end yourself:

```kscript
$posted = '2026-11-19 09:00'->to_date()
echo $posted->is_same('2026-11-19 22:15'->to_date())          // true because both are on 19 November
echo $posted->is_same('2026-11-30'->to_date(), month)          // true because both are in November
echo $posted->is_same('2026-12-01'->to_date(), month)          // false because 1 December is in the next month
```

## ->iso()

`->iso()` writes the date in ISO 8601, the format APIs, JSON files and other programs read without being told the pattern. It keeps the time zone's offset, so another program reads the same moment:

```kscript
$talk = '2026-11-19 14:30'->to_date()
echo $talk->iso()->starts_with('2026-11-19T14:30:00')   // true because ISO 8601 writes the date, a T, then the time
```

## ->since()

`->since(other, in:)` counts the whole `days`, `weeks`, `months` or `years` from `other` to this date, the way a birthday counts. It is negative when `other` is later. For the exact time between two dates, hours and minutes included, subtract them: `$finish - $start` is a duration:

```kscript
$born = '1990-12-01'->to_date()
$today = '2026-11-19'->to_date()
echo $today->since($born, in: years)    // 35 because the 36th birthday is still to come on 1 December
echo $today->since('2026-11-01'->to_date(), in: weeks)   // 2 because 18 days is two whole weeks
echo $born->since($today, in: years)    // -35 because the other date is later
```

## ->start_of()

`->start_of(unit, week_start?)` gives the first moment of the `day`, `week`, `month`, `quarter` or `year` the date is in. A week starts on the locale's first day (Monday in `en-GB`, Sunday in `en-US`) unless `week_start:` names another:

```kscript
$now = '2026-11-19 14:30'->to_date()
echo $now->start_of(month)->format('yyyy-MM-dd HH:mm')   // '2026-11-01 00:00' because November starts on the 1st at midnight
echo $now->start_of(week, week_start: monday)->format()  // '2026-11-16' because the 19th is a Thursday and Monday was the 16th
echo $now->start_of(quarter)->format()                   // '2026-10-01' because October starts the last quarter
```

## ->subtract()

`->subtract(years?, months?, weeks?, days?)` gives the date that many calendar units earlier, keeping the day of the month where it can, as [`->add()`](#-add) does. Use it for "the last 7 days" or "a year ago today". For hours and minutes, take away a duration: `$date - 30m`:

```kscript
$today = '2026-11-19'->to_date()
echo $today->subtract(weeks: 2)->format()    // '2026-11-05' because two weeks is fourteen days
echo $today->subtract(years: 1)->format()    // '2025-11-19' because a year ago keeps the same day
echo '2026-03-31'->to_date()->subtract(months: 1)->format()   // '2026-02-28' because February has no 31st
```

## ->timestamp()

`->timestamp()` gives the date as a Unix timestamp: the whole seconds since 1 January 1970 in UTC. Many APIs and databases store times this way; `->to_date()` on the number reads it back:

```kscript
$launch = '2026-11-30'->to_date()
echo $launch->timestamp()                  // 1795996800 because that many seconds have passed since 1970
echo 1795996800->to_date()->format()       // '2026-11-30' because ->to_date() reads the timestamp back
```
