# Cron schedules

A `cron` value is a schedule in the five-field cron form: minute, hour, day of the month, month and day of the week. `'0 9 * * mon-fri'` is 9:00 on weekdays and `'*/15 * * * *'` every quarter of an hour. Declaring a value as `cron` checks the schedule when it is set. [Scheduling tasks](../scheduling.md) runs your own tasks on one.

## ->next()

`->next(after?)` gives the next time the schedule runs after a date, or after now when you give none. Use it to show when a report will next be sent, or to check a schedule says what you meant:

```kscript
$weekdays: cron = '0 9 * * mon-fri'
$saturday = '2026-11-21T10:00:00'->to_date()
echo $weekdays->next($saturday)->format('dddd HH:mm')   // 'Monday 09:00' because the schedule skips the weekend
```

## ->next_times()

`->next_times(count, after?)` gives the next few times the schedule runs, as a list of dates, after a date or after now. It is the quickest way to check a schedule you've just written:

```kscript
$quarter_hours: cron = '*/15 * * * *'
$start = '2026-11-21T10:05:00'->to_date()
echo $quarter_hours->next_times(3, $start)->map(.format('HH:mm'))   // ['10:15', '10:30', '10:45'] because */15 runs at every quarter of an hour
```
