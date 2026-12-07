# Date formats

A `date_format` is a pattern for writing and reading dates, such as `'dd MMM yyyy'` or `dd-MM-yyyy`. Declaring a value as `date_format` checks the pattern when it is set, so a typo such as `'yyy'` is an error at once rather than a wrong date later. `yyyy` is the year, `MM` the month's number, `MMM` and `MMMM` its short and long name, `dd` the day, `HH` the hour on a 24-hour clock and `mm` the minutes.

A pattern is most often given straight to a date's [`->format()`](date.md#-format). The methods below use it the other way round too, to read text written in that pattern.

## ->format()

`->format(date)` writes a date in this pattern. Keeping the pattern in one `date_format` value, such as a setting, means every page writes dates the same way:

```kscript
$long: date_format = 'dd MMM yyyy, HH:mm'
$talk = '2026-11-22T16:30:00'->to_date()
echo $long->format($talk)   // '22 Nov 2026, 16:30' because MMM writes the month's short name
$short: date_format = 'dd/MM/yy'
echo $short->format($talk)  // '22/11/26' because yy is the last two digits of the year
```

## ->parse()

`->parse(text)` reads text written in this pattern as a date. Use it for dates that aren't in ISO form, such as a spreadsheet's `22/11/2026`, where `->to_date()` couldn't tell the day from the month. Text that doesn't fit the pattern is an error:

```kscript
$uk: date_format = 'dd/MM/yyyy'
echo $uk->parse('07/03/2026')->format('d MMMM yyyy')   // '7 March 2026' because the pattern says the day comes first
$us: date_format = 'MM/dd/yyyy'
echo $us->parse('07/03/2026')->format('d MMMM yyyy')   // '3 July 2026' because this pattern puts the month first
```
