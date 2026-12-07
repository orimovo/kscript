# Time zones

A `timezone` is a place's time zone, written as its IANA name such as `'Europe/London'` or `'America/New_York'`. It knows the place's offset from UTC on any date, summer time included, so a meeting at 9:00 in London is shown at the right hour in New York on every day of the year.

Times in KScript are in the project's time zone (Europe/London unless the `timezone` setting says otherwise). The methods below give the same moment in another zone, and say what the zone's offset and summer time are.

## ->convert()

`->convert(time)` gives the same moment as the local time in this zone. The moment doesn't change, only the clock it is read on, so 12:00 UTC is 13:00 in London in July:

```kscript
$london: timezone = 'Europe/London'
$noon = '2026-07-01T12:00:00Z'->to_date()
echo $london->convert($noon)->format('HH:mm')   // '13:00' because London is an hour ahead of UTC in summer
$tokyo: timezone = 'Asia/Tokyo'
echo $tokyo->convert($noon)->format('HH:mm')    // '21:00' because Tokyo is nine hours ahead of UTC
```

## ->is_dst()

`->is_dst(at?)` is true when summer time (daylight saving time) is in effect in this zone, now or on the date given. It explains why a meeting moves by an hour for people in another country twice a year:

```kscript
$london: timezone = 'Europe/London'
echo $london->is_dst('2026-01-15'->to_date())   // false because January is winter time
echo $london->is_dst('2026-07-15'->to_date())   // true because the clocks have gone forward in July
```

## ->now()

`->now()` gives the time now in this zone. Use it to show someone the time where they are, or to check whether a shop in another country is open:

```kscript
$tokyo: timezone = 'Asia/Tokyo'
echo $tokyo->now()->type()                 // 'date' because the time now is a date like any other
echo $tokyo->now()->is_same(@now(), year)  // true because it's the same moment, read on Tokyo's clock
```

## ->offset()

`->offset(at?)` gives the zone's offset from UTC, such as `+01:00`, now or on the date given. Offsets change with summer time, so give the date you mean:

```kscript
$london: timezone = 'Europe/London'
echo $london->offset('2026-01-01'->to_date())   // '+00:00' because London is on UTC in winter
echo $london->offset('2026-07-01'->to_date())   // '+01:00' because summer time puts it an hour ahead
```
